using System.Collections.Concurrent;
using System.Collections.Immutable;
using Shaderlyn.Cli;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;
using Shaderlyn.Cli.Environments;

namespace Shaderlyn.LanguageServer;

// 解析の段。
internal enum AnalysisDepth
{
    // ShaderLab 単体で完結する検査だけ。入力のたびに走らせられる。
    Syntax,

    // 意味解析を伴う検査も含む。保存時に走らせる。
    Full,
}

// 1 つのワークスペースに対する解析の設定を保持する。
// 2 つの実行器を持ち分けるのがこの型の要点である。意味解析を省いた検査は 0〜2ms で終わるが、意味解析を伴う検査は Pass の数に比例して数百 ms かかる。同じ頻度で走らせることはできない。
// include の解決器とトークンキャッシュは実行器が抱えたまま生き続ける。取り込んだヘッダを解析のたびに読み直さないためであり、これが常駐する意味そのものである。
internal sealed class AnalysisSession
{
    private readonly ImmutableArray<DiagnosticAnalyzer> _analyzers;
    private readonly AnalyzerOptions? _analyzerOptions;
    private readonly AnalysisRunner _syntaxOnly;
    private readonly AnalysisRunner _full;
    private readonly SemanticsOptions _semantics;
    private readonly IAnalysisEnvironment _environment;

    // 意味解析に渡す HLSL の環境。宣言されたシンボルを、解析せずに読むのに使う。
    public Semantics.Environments.IShaderEnvironment? ShaderEnvironment => _environment.ShaderEnvironment;

    // モデルを使う機能 (ホバー・定義へ移動・補完など) が働くか。構文だけを読む環境 (Godot など) では作らず、働かない。
    public bool HasSemanticModel => _environment.ShaderEnvironment is not null;

    // 解析する環境が、設定が無いときに解析する拡張子。
    public ImmutableArray<string> DefaultExtensions => _environment.DefaultExtensions;

    // 環境を決めているか (設定ファイルの environment か、別に使う環境の名前がある)。
    // 決めていなければ、.usf・.ush を Unreal Engine の環境で解析する (AnalysisSettings.EnvironmentForOpenedFile)。
    public bool EnvironmentChosen { get; }

    // 定義済みにするシンボルの組み合わせごとの、意味解析の設定と実行器。
    // 解析は受信とは別のスレッドで走るため、同時に引かれる。組み合わせは利用者が選んだ数しか生まれないので、捨てずに持ち続ける。
    private readonly ConcurrentDictionary<string, (SemanticsOptions Semantics, AnalysisRunner Full)> _withSymbols =
        new(StringComparer.Ordinal);

    // 組み込みルールで解析の設定を組み立てる。
    // workspaceDirectory はワークスペースのルート。設定ファイルの探索に使う。
    public AnalysisSession(string? workspaceDirectory)
        : this(workspaceDirectory, BuiltInAnalyzers.All)
    {
    }

    // 解析の設定を組み立てる。
    // workspaceDirectory はワークスペースのルート。設定ファイルの探索に使う。
    // analyzers は実行するアナライザ。
    // アナライザを受け取るのは、自作ルールをエディタでも働かせるためである。CLI は Program.RunAsync で一覧を差し替えられる。
    // ここを固定すると、同じルールが CI では落ちるのに編集中は出ないという食い違いが残る (docs/custom-rules/tutorial.md)。
    public AnalysisSession(string? workspaceDirectory, IEnumerable<DiagnosticAnalyzer> analyzers)
        : this(workspaceDirectory, analyzers, [])
    {
    }

    // 独自エンジンの環境を足して、解析の設定を組み立てる。
    // workspaceDirectory はワークスペースのルート。設定ファイルの探索に使う。
    // analyzers は実行するアナライザ。
    // environments は自前のホストが足した環境。
    // environmentName は設定ファイルの環境の代わりに使う環境の名前 (--environment)。GLSL などの拡張子のファイルを、CLI と同じくその言語の環境で解析するのに使う。
    // unrealSearch は設定ファイルに書いていない Unreal Engine のエンジンとプロジェクトを探し始めるファイルと、それより上へたどらないフォルダー(開いたファイルとワークスペースのルート)。
    // null ならワークスペースから止めずに探す。
    public AnalysisSession(
        string? workspaceDirectory,
        IEnumerable<DiagnosticAnalyzer> analyzers,
        ImmutableArray<HostEnvironment> environments,
        string? environmentName = null,
        (string Start, string? Stop)? unrealSearch = null)
    {
        ArgumentNullException.ThrowIfNull(analyzers);

        WorkspaceDirectory = workspaceDirectory;

        ImmutableArray<DiagnosticAnalyzer> all = [.. analyzers];

        CommandLineOptions options = BuildOptions(workspaceDirectory, environmentName);
        options.UnrealSearchStart = unrealSearch?.Start;
        options.UnrealSearchStop = unrealSearch?.Stop;
        EffectiveSettings settings = EffectiveSettings.Create(options, environments);
        UnrealLocations = settings.UnrealLocations;
        EnvironmentName = settings.Environment;

        // rules: に書いた知らない ID も伝える (CLI と同じ)。ルールの一覧は、この言語サーバーで動かすアナライザから決まる。
        ConfigurationDiagnostics = settings.ConfigurationDiagnostics.AddRange(
            settings.FindUnknownRules(new HashSet<string>(RuleCatalog.GetAllRules([.. analyzers]).Select(d => d.Id), StringComparer.OrdinalIgnoreCase)));
        UnrealGeneratedDirectory = settings.Environment == Unreal.UnrealOptions.EnvironmentName
            ? SemanticsSetup.CreateUnreal(settings).GeneratedDirectory
            : null;
        UnityProjectPath = options.UnityProjectPath;
        UnityGeneratedDirectory = options.UnityGeneratedDirectory;
        EnvironmentChosen = environmentName is not null || settings.EnvironmentInConfiguration;

        _analyzers = all;
        _analyzerOptions = settings.AnalyzerOptions;
        _semantics = SemanticsSetup.Create(options, settings);
        // 知らない環境の名前は、設定の問題として編集中のファイルにも出る (EffectiveSettings)。
        // エディタは止めずに、既定の環境 (Unity) で解析を続ける。
        _environment = AnalysisEnvironments.TryCreate(settings, out IAnalysisEnvironment? environment)
            ? environment
            : new UnityAnalysisEnvironment(SemanticsSetup.CreateUnity(settings));
        _syntaxOnly = new AnalysisRunner(all, settings.AnalyzerOptions, environment: _environment);
        _full = new AnalysisRunner(all, settings.AnalyzerOptions, _semantics, environment: _environment);
    }

    // セマンティックモデルを組み立てる。
    // 組み立てたセマンティックモデル。
    // カーソルの下の式の型を答えるために使う。診断のために組み立てたものを使い回さないのは、編集のたびにモデルが古くなり、位置が合わなくなるためである。呼び出し側がバージョンとあわせて覚えておくこと。
    public ShaderCompilation CreateModel(SourceText text) => CreateModel(text, []);

    // 指定したシンボルを定義済みにして、セマンティックモデルを組み立てる。
    // definedSymbols は定義済みにするシンボル。
    // 組み立てたセマンティックモデル。
    public ShaderCompilation CreateModel(SourceText text, IReadOnlyCollection<string> definedSymbols)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(definedSymbols);

        return Build(text, ForSymbols(definedSymbols).Semantics);
    }

    // 選んだシンボルだけを有効にした、1 つの構成のセマンティックモデルを組み立てる。
    // enabledSymbols は有効にするシンボル。シンボルも含む。
    // 組み立てたセマンティックモデル。
    // 「効いていない範囲」を利用者が選んだ構成で表示するためだけに使う。指摘は出さない。
    // シンボルの両方の分岐を 1 つの木に並べない。並べると、選ばなかったシンボルの分岐も効いている側に残る。バリアントも展開しない。選ばなかったシンボルを有効にした構成は、利用者が見たいものではない。
    // 取り込みのキャッシュは両方の分岐を並べるシンボルも鍵に含むので、通常の解析で作った展開結果がここへ混ざることはない。
    public ShaderCompilation CreateConfigurationModel(SourceText text, IReadOnlyCollection<string> enabledSymbols)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(enabledSymbols);

        SemanticsOptions semantics = DefineSymbols(enabledSymbols) with
        {
            BothBranchSymbols = ImmutableHashSet<string>.Empty,
            MaxSymbolVariants = 0,
            FixedSymbolConfiguration = true,
        };

        return Build(text, semantics);
    }

    // テキストを、拡張子に合った言語としてセマンティックモデルにする。
    // semantics は意味解析の設定。
    // 組み立てたセマンティックモデル。
    private ShaderCompilation Build(SourceText text, SemanticsOptions semantics)
    {
        DateTime started = DateTime.UtcNow;

        // どの言語として読むかは環境が決める。CLI と同じ口を通す。片方だけ別に判定すると、
        // 「CLI では見るのにエディタでは見ない」という食い違いが生まれる。
        ShaderCompilation compilation = DeepStack.Run(() => _environment.Prepare(text, semantics, timings: null)).Compilation
            ?? throw new InvalidOperationException($"環境 '{_environment.Name}' は HLSL のセマンティックモデルを作りません。");

        Reads.Record(compilation, started);
        return compilation;
    }

    // 取り込みで読み込んだファイル。保存のときに、取り込みのキャッシュを捨てるかを決めるのに使う。
    public IncludeReadLog Reads { get; } = new();

    // ワークスペースのルート。
    public string? WorkspaceDirectory { get; }

    // 設定ファイルに書いていない Unreal Engine のエンジンとプロジェクトを探した結果。書いてあるか、Unreal Engine の環境でなければ null (探していない)。
    public Unreal.UnrealLocations? UnrealLocations { get; }

    // 設定の環境の名前 (unity・unreal など)。
    public string EnvironmentName { get; }

    // 見つかった Unity プロジェクトのルート。無い場合は null。
    public string? UnityProjectPath { get; }

    // Unreal の環境で使う生成物のフォルダー。Unreal の環境でなければ null。
    public string? UnrealGeneratedDirectory { get; }

    // --unity-generate で書き出したフォルダー (unity: generated)。Unity の環境で書いていなければ null。
    public string? UnityGeneratedDirectory { get; }

    // 設定ファイルの読み込みで見つかった問題。
    // キーのスペルミスで設定が効かないまま運用されるのが最も避けたい失敗であるため、エディタでも、何も伝えずに捨てることはしない。
    public ImmutableArray<Diagnostic> ConfigurationDiagnostics { get; }

    // スクリプトを解析する。
    // text は解析対象のテキスト。
    // stage は走らせる段。
    // 検出した診断。
    public ImmutableArray<Diagnostic> Analyze(
        SourceText text,
        AnalysisDepth stage,
        CancellationToken cancellationToken = default)
        => Analyze(text, stage, [], cancellationToken);

    // 指定したシンボルを定義済みにして、スクリプトを解析する。
    // text は解析対象のテキスト。
    // stage は走らせる段。
    // definedSymbols は定義済みにするシンボル。ShaderLab 単体の段は展開を行わないので使わない。
    // 検出した診断。
    public ImmutableArray<Diagnostic> Analyze(
        SourceText text,
        AnalysisDepth stage,
        IReadOnlyCollection<string> definedSymbols,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(definedSymbols);

        if (stage != AnalysisDepth.Full)
        {
            return _syntaxOnly.Analyze(text, cancellationToken);
        }

        return Analyze(PrepareWith(text, [.. definedSymbols]), cancellationToken);
    }

    // 指摘・効いていない範囲・カーソルの下を答えるのに共通の、解析単位とセマンティックモデルを組み立てる。
    // definedSymbols は利用者が定義済みにしたシンボル。このファイルが宣言したシンボルは除く (ConditionSymbols.ExcludeDeclaredSymbols)。
    // 組み立てたもの。
    // 文書のバージョンごとに 1 度だけ組み立てて使い回す。 時間の大半はここで、ルールは残りの 2 割ほどである(URP の Lit.shader で、組み立て 1.1 秒・ルール 0.3 秒)。
    // 以前は指摘・効いていない範囲・ホバーで別々に組み立てていた。
    // 構文木を歩く処理は木の深さだけ再帰するので、大きなスタックを持つスレッドで組み立てる (DeepStack)。
    // 組み立てたモデルは、複数のスレッドから同時に使えない。 中で覚える索引 (関数の宣言や式の型) を、普通の辞書に入れている。使う側で 1 つずつ使う (DocumentModel)。
    public PreparedModel Prepare(SourceText text, ImmutableArray<string> definedSymbols)
    {
        ArgumentNullException.ThrowIfNull(text);

        return PrepareWith(text, ConditionSymbols.ExcludeDeclaredSymbols(text, definedSymbols, ShaderEnvironment));
    }

    // シンボルをそのまま定義済みにして、解析単位とセマンティックモデルを組み立てる。
    // symbols は定義済みにするシンボル。
    // 組み立てたもの。
    private PreparedModel PrepareWith(SourceText text, ImmutableArray<string> symbols)
    {
        SemanticsOptions semantics = ForSymbols(symbols).Semantics;
        DateTime started = DateTime.UtcNow;

        // どの言語として読むかは環境が決める。CLI と同じ口を通す。
        PreparedFile prepared = DeepStack.Run(() => _environment.Prepare(text, semantics, timings: null));

        if (prepared.Compilation is { } compilation)
        {
            Reads.Record(compilation, started);
        }

        return new PreparedModel(prepared, symbols);
    }

    // 組み立てた解析単位にルールを当てる。
    // model はこのセッションの Prepare で組み立てたもの。
    // 検出した診断。
    public ImmutableArray<Diagnostic> Analyze(PreparedModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);

        return ForSymbols(model.Symbols).Full.AnalyzePrepared(model.File, cancellationToken);
    }

    // シンボルの組み合わせに対応する設定と実行器を返す。
    // definedSymbols は定義済みにするシンボル。
    // 設定と、意味解析まで行う実行器。
    // シンボルは #define 名前 1 と同じ扱いにする。CLI の --define と同じ意味である。
    // 字句解析と取り込みのキャッシュは元の設定と共有する。取り込みのキャッシュはマクロの表の状態を鍵に含むので、定義を足した構成の結果が、足していない構成へ混ざることはない。
    private (SemanticsOptions Semantics, AnalysisRunner Full) ForSymbols(IReadOnlyCollection<string> definedSymbols)
    {
        if (definedSymbols.Count == 0)
        {
            return (_semantics, _full);
        }

        string key = string.Join("\n", definedSymbols.Order(StringComparer.Ordinal));

        return _withSymbols.GetOrAdd(key, _ =>
        {
            SemanticsOptions semantics = DefineSymbols(definedSymbols);
            return (semantics, new AnalysisRunner(_analyzers, _analyzerOptions, semantics, environment: _environment));
        });
    }

    // シンボルを #define 名前 1 として足した設定を返す。
    // symbols は足すシンボル。値の条件 (QUALITY==2) は、その値で定義する。
    // 足した設定。
    private SemanticsOptions DefineSymbols(IReadOnlyCollection<string> symbols)
    {
        ImmutableDictionary<string, string> macros = _semantics.PredefinedMacros ?? ImmutableDictionary<string, string>.Empty;

        foreach (string symbol in symbols)
        {
            macros = VariantValues.TryParseAtom(symbol, out string? name, out int value)
                ? macros.SetItem(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : macros.SetItem(symbol, "1");
        }

        return _semantics with { PredefinedMacros = macros };
    }

    // ワークスペースから解析の設定を組み立てる。
    // workspaceDirectory はワークスペースのルート。
    // environment は設定ファイルの環境の代わりに使う環境の名前。無ければ null。
    // 組み立てた設定。
    // Unity プロジェクトのルートは Assets と ProjectSettings の両方があるフォルダーを上へ辿って探す。指定が無いと対応検査が働かず CF0101 だらけになるため、推定を試みる価値がある。
    private static CommandLineOptions BuildOptions(string? workspaceDirectory, string? environment)
    {
        List<string> arguments = [];

        if (environment is not null)
        {
            arguments.Add("--environment");
            arguments.Add(environment);
        }

        if (FindUnityProject(workspaceDirectory) is { } unityProject)
        {
            arguments.Add("--unity-project");
            arguments.Add(unityProject);
        }

        if (workspaceDirectory is not null)
        {
            arguments.Add(workspaceDirectory);
        }

        return CommandLineOptions.TryParse([.. arguments], out CommandLineOptions? options, out _)
            ? options
            : CommandLineOptions.TryParse([], out CommandLineOptions? fallback, out _)
                ? fallback
                : throw new InvalidOperationException("引数の解析に失敗しました。");
    }

    // Unity プロジェクトのルートを探す。
    // startDirectory は探索を始めるフォルダー。
    // 見つかったルート。無い場合は null。
    private static string? FindUnityProject(string? startDirectory)
    {
        for (DirectoryInfo? current = startDirectory is null ? null : new DirectoryInfo(startDirectory);
             current is not null;
             current = current.Parent)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "Assets"))
                && Directory.Exists(Path.Combine(current.FullName, "ProjectSettings")))
            {
                return current.FullName;
            }
        }

        return null;
    }
}
