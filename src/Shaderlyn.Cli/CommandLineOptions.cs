using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Unity.Profiles;

namespace Shaderlyn.Cli;

// 診断の出力形式。
internal enum OutputFormat
{
    // 人間が読むための整形テキスト。既定値。
    Text,

    // 機械処理向けの JSON。
    Json,

    // GitHub Code Scanning へアップロードするための SARIF 2.1.0。
    Sarif,

    // GitHub Actions のワークフローコマンド形式。Code Scanning を有効化していないリポジトリでも、PR にインライン注釈が表示される。
    GitHub,
}

// 修正の適用のしかた (--fix / --fix-dry-run)。
[Flags]
internal enum FixMode
{
    // 修正しない。既定値。
    None = 0,

    // 修正をファイルに書き込み、書き込んだ後のファイルを解析し直して報告する。
    Write = 1,

    // 書き込まずに、適用する修正の差分を表示する。
    DryRun = 2,
}

// コマンドライン引数の解析結果。
// 解析は失敗しうるので、コンストラクタではなく TryParse を通す。引数の誤りは例外ではなくエラーメッセージとして返し、呼び出し側がExitCode.ToolError で終了できるようにしている。
internal sealed class CommandLineOptions
{
    // 既定の設定で作る。外からは TryParse を通す。
    private CommandLineOptions()
    {
    }

    // 適用するレンダーパイプラインプロファイルの名前。指定が無い場合は null。
    // 指定が無い場合は設定ファイルの値を使い、それも無ければ既定値を使う。
    public string? Profile { get; private set; }

    // 解析する環境の名前 (--environment)。指定が無い場合は null。
    // 指定が無い場合は設定ファイルの environment を使い、それも無ければ unity。
    public string? Environment { get; private set; }

    // 解析の内容を表示する HTML ビューアーの出力先。指定が無い場合は null。
    // 構文木・トークン・解決した型を 1 つの HTML にまとめて出力する。
    public string? InspectOutputPath { get; private set; }

    // Unreal の C++ から生成される取り込み (uniform buffer の宣言など) を作成して出力するフォルダー (--unreal-generate)。指定が無い場合は null。
    public string? UnrealGenerateOutputPath { get; private set; }

    // 設定ファイルに書いていない Unreal Engine のエンジンとプロジェクトを、探し始める場所 (言語サーバーは開いたファイル)。null なら最初の解析対象から探す (Unreal.UnrealLocator)。
    internal string? UnrealSearchStart { get; set; }

    // エンジンとプロジェクトを探すとき、これより上のフォルダーへたどらない (言語サーバーはワークスペースのルート)。null なら止めない (CLI)。
    internal string? UnrealSearchStop { get; set; }

    // Unity プロジェクトの Library と Unity Editor から、解析に必要なヘッダを出力するフォルダー (--unity-generate)。指定が無い場合は null。
    public string? UnityGenerateOutputPath { get; private set; }

    // --unity-generate の実行前の確認に応答せず、「はい」と回答する (--yes)。
    public bool AssumeYes { get; private set; }

    // 設定ファイルのパス。指定が無い場合は null。
    public string? ConfigPath { get; private set; }

    // 設定ファイルを探さない場合 true。
    public bool NoConfig { get; private set; }

    // 出力するファイルパスを相対化する基点。
    // SARIF と GitHub 形式では、これが正しくないと指摘が表示されない。GitHub はリポジトリのルートからの相対パスでファイルを特定するため、絶対パスのままではリポジトリ内のファイルへ対応づけられない。
    // 対応づかない指摘は何も伝えられずに捨てられ、「アップロードは成功したのに結果が表示されない」という分かりにくい失敗になる。
    // 省略時は現在の作業フォルダーを使う。GitHub Actions では既定でリポジトリのルートになる。
    public string? BasePath { get; private set; }

    // 出力形式とは別に、ワークフローコマンドによる注釈も標準出力へ書くかどうか。
    // --format sarif --output <パス> --annotate という使い方を想定している。
    // SARIF をファイルへ出力しながら、PR に注釈をすぐに表示するという 2 つの目的を1 回の解析で果たすためのものである。
    public bool Annotate { get; private set; }

    // 解析の内訳を標準エラーへ出力するかどうか。
    // 速さを測るためのもの。標準出力ではなく標準エラーへ出力するのは、JSON や SARIF の出力へ混ぜないためである。
    public bool ReportTimings { get; private set; }

    // 実行のあいだで結果を持ち越すキャッシュファイルのパス。
    // 指定時にのみ有効になる。
    public string? CachePath { get; private set; }

    // 照合に使うベースラインファイルのパス。
    public string? BaselinePath { get; private set; }

    // ベースラインの出力先パス。
    // 指定された場合、解析結果をベースラインとして出力する。既存の指摘を凍結して導入するための操作であり、このとき指摘があっても終了コードは 0 になる。
    public string? WriteBaselinePath { get; private set; }

    // Unity プロジェクトのルートフォルダー。
    // 利用者に明示的に指定してもらうものである。
    // URP のシェーダーは Packages/com.unity.render-pipelines.universal/... の形でヘッダを参照しており、パッケージの実体はプロジェクト配下にある。
    // 指定が無い場合に解決できるのは、インストール済みの Editor に同梱されたパッケージだけになる。
    // どちらからも解決できなければ uniform の一覧が不完全になり、誤検出を避けるためにルールが自ら検査を見送る (CF0101)。
    // #include を 1 つも解決できなかった場合は TOOL0004 のエラーになる。
    public string? UnityProjectPath { get; private set; }

    // Unity Editor のデータフォルダー。
    // Unity 同梱のヘッダ (CGIncludes) と、Editor に同梱されたURP / HDRP のパッケージ (BuiltInPackages) はここから解決する。
    // 省略した場合、UnityProjectPath のProjectSettings/ProjectVersion.txt から推定を試み、プロジェクトの指定も無ければインストール済みで最も新しいものを使う。
    public string? UnityEditorDataPath { get; private set; }

    // --unity-generate で生成したフォルダー (設定ファイルの unity: generated)。指定が無い場合は null。
    // プロジェクトの Library/PackageCache と、プロジェクトと同じバージョンの Unity Editor が見つからないときに、代わりに読み込む。コマンドラインでは指定しない (設定ファイルに書く)。
    internal string? UnityGeneratedDirectory { get; private set; }

    // コマンドラインで指定されていない Unity のパスを、設定ファイルの値で埋める。
    // projectPath は設定ファイルの unity: project。
    // editorDataPath は設定ファイルの unity: editor。
    // generatedDirectory は設定ファイルの unity: generated。
    // コマンドラインの指定が優先される。 設定ファイルはリポジトリの既定で、コマンドラインは実行時の指定である。
    // ここで補完すると、パスを参照する側 (include の解決、環境の表示、キャッシュの鍵) は出どころを区別する必要がない。
    internal void UseConfigurationDefaults(string? projectPath, string? editorDataPath, string? generatedDirectory = null)
    {
        UnityProjectPath ??= projectPath;
        UnityEditorDataPath ??= editorDataPath;
        UnityGeneratedDirectory ??= generatedDirectory;
    }

    // Unity だけの指定 (--profile / --unity-project / --unity-editor) を外す。
    // Unity 以外の環境で、Unity のプロジェクトのパスが探索パスに混ざらないようにする。
    // CLI は外す前に指定を覚えておき、エラーにする (EffectiveSettings.UnityOnlyCommandLineOptions)。
    // 言語サーバーはワークスペースから推定した --unity-project を渡すため、この処理で通知せずに解除される。
    internal void ClearUnityOptions()
    {
        Profile = null;
        UnityProjectPath = null;
        UnityEditorDataPath = null;
        UnityGeneratedDirectory = null;
    }

    // 使う設定ファイルと環境を決めた写しを作る。ファイルを (設定ファイル, 環境) ごとに分けて解析するためにある。
    // configPath は使う設定ファイル。null なら設定ファイルを使わない。
    // environment は環境の名前。null なら変えない (コマンドラインか設定ファイルの指定)。
    // 写し。
    // 設定を作る処理 (EffectiveSettings.Create(CommandLineOptions, ImmutableArray{HostEnvironment})) は指定を書き換える(UseConfigurationDefaults / ClearUnityOptions)。
    // 書き換える前の指定から写しを作ること。書き換えた後から作ると、ほかの設定ファイルの値がコマンドラインの指定として残る。
    internal CommandLineOptions For(string? configPath, string? environment)
    {
        CommandLineOptions copy = Clone();
        copy.ConfigPath = configPath;
        copy.NoConfig = configPath is null;

        if (environment is not null)
        {
            copy.Environment = environment;
        }

        return copy;
    }

    // そのままの写しを作る。設定を作る処理が書き換える前の指定を残すために使う。
    // 写し。
    internal CommandLineOptions Clone() => (CommandLineOptions)MemberwiseClone();

    // #include の探索パス。
    public ImmutableArray<string> IncludePaths { get; private set; } = [];

    // 解析時に定義済みとするマクロ。NAME または NAME=VALUE の形。
    // 展開は単一構成でしか行わないため、どの構成で解析するかをここで選ぶ。
    public ImmutableArray<string> Defines { get; private set; } = [];

    // 展開するシンボルバリアントの上限。省略した場合は既定値。
    // 上げると見落としは減り、解析時間は伸びる。宣言されたシンボルはどれも C# から切り替えられるため、展開しなかった経路は一度も読まれない。調べきれなかったことは CF0102 として報告する。
    public int? MaxSymbolVariants { get; private set; }

    // 解析対象のファイルまたはフォルダーのパス。
    public ImmutableArray<string> InputPaths { get; private set; } = [];

    // 診断の出力形式。
    public OutputFormat Format { get; private set; }

    // この重要度以上の指摘があれば ExitCode.DiagnosticsFound を返す、という閾値。
    public DiagnosticSeverity ErrorOn { get; private set; } = DiagnosticSeverity.Warning;

    // 出力対象とする指摘の最低重要度 (--min-severity)。設定ファイルの report: min-severity より優先する。
    // 出力対象を絞り込みますが、終了コードは ErrorOn に従い、すべての指摘を基に決定する。表示を絞ったことで CI の合否が変わらないようにするためである。
    public DiagnosticSeverity? MinSeverity { get; private set; }

    // ヘッダ内の指摘に、どのシェーダーから取り込んだかの経路をどこまで表示するか (--include-trace)。設定ファイルの report: include-trace より優先する。指定が無ければ null。
    public Reporting.IncludeTraceMode? IncludeTrace { get; private set; }

    // 出力先ファイルのパス。null の場合は標準出力へ書く。
    public string? OutputPath { get; private set; }

    // 実装されている全ルールを一覧表示するかどうか。
    public bool ListRules { get; private set; }

    // 解析はせずに、解析が使う環境 (設定ファイル・Unity のインストール先・パッケージの解決先) を表示するかどうか。
    public bool ShowEnvironment { get; private set; }

    // 使い方を表示するかどうか。
    public bool ShowHelp { get; private set; }

    // 修正をファイルに書き込むか、差分を表示するか (--fix / --fix-dry-run)。
    public FixMode Fix { get; private set; }

    // 修正するルールの ID (--fix-rule)。空ならすべてのルール。
    // 指定したルールは、既定の候補でない修正も、候補が 1 つだけなら適用する (Fixing.FixPlan)。
    public ImmutableArray<string> FixRuleIds { get; private set; } = [];

    // バージョンを表示するかどうか。
    public bool ShowVersion { get; private set; }

    // 値を取らないオプションと、それが立てる設定。
    private static readonly FrozenDictionary<string, Action<CommandLineOptions>> Flags =
        new Dictionary<string, Action<CommandLineOptions>>(StringComparer.Ordinal)
        {
            ["-h"] = o => o.ShowHelp = true,
            ["--help"] = o => o.ShowHelp = true,
            ["--version"] = o => o.ShowVersion = true,
            ["--list-rules"] = o => o.ListRules = true,
            ["--no-config"] = o => o.NoConfig = true,
            ["--annotate"] = o => o.Annotate = true,
            ["--timings"] = o => o.ReportTimings = true,
            ["--env"] = o => o.ShowEnvironment = true,
            ["--yes"] = o => o.AssumeYes = true,
            ["--fix"] = o => o.Fix |= FixMode.Write,
            ["--fix-dry-run"] = o => o.Fix |= FixMode.DryRun,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    // 値を取るオプションと、その値の受け取り方。
    // 受け取り方は、値が不正ならエラーメッセージを、受け取れたら null を返す。値が無いことは表を引く側で先に判定するので、ここに来る値は必ずある。
    private static readonly FrozenDictionary<string, Func<CommandLineOptions, string, string?>> ValueOptions =
        new Dictionary<string, Func<CommandLineOptions, string, string?>>(StringComparer.Ordinal)
        {
            ["--format"] = ReadFormat,
            ["--error-on"] = ReadErrorOn,
            ["--min-severity"] = ReadMinSeverity,
            ["--include-trace"] = ReadIncludeTrace,
            ["-o"] = (o, v) => Set(() => o.OutputPath = v),
            ["--output"] = (o, v) => Set(() => o.OutputPath = v),
            ["--profile"] = ReadProfile,
            ["--environment"] = (o, v) => Set(() => o.Environment = v),
            ["--max-symbol-variants"] = ReadMaxSymbolVariants,
            ["--unity-project"] = (o, v) => Set(() => o.UnityProjectPath = v),
            ["--unity-editor"] = (o, v) => Set(() => o.UnityEditorDataPath = v),
            ["--include-path"] = (o, v) => Set(() => o.IncludePaths = o.IncludePaths.Add(v)),
            ["--define"] = (o, v) => Set(() => o.Defines = o.Defines.Add(v)),
            ["--config"] = (o, v) => Set(() => o.ConfigPath = v),
            ["--baseline"] = (o, v) => Set(() => o.BaselinePath = v),
            ["--write-baseline"] = (o, v) => Set(() => o.WriteBaselinePath = v),
            ["--base-path"] = (o, v) => Set(() => o.BasePath = v),
            ["--cache"] = (o, v) => Set(() => o.CachePath = v),
            ["--inspect"] = (o, v) => Set(() => o.InspectOutputPath = v),
            ["--unreal-generate"] = (o, v) => Set(() => o.UnrealGenerateOutputPath = v),
            ["--unity-generate"] = (o, v) => Set(() => o.UnityGenerateOutputPath = v),
            ["--fix-rule"] = ReadFixRules,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    // コマンドライン引数を解析する。
    // args は解析する引数。
    // options は解析に成功した場合の結果。
    // error は解析に失敗した場合のエラーメッセージ。
    // 解析に成功した場合は true。
    // オプションは表 (Flags / ValueOptions) を参照する。
    // 値の取り出しと失敗したときの後始末をオプションごとに書くと、オプションを追加するたびに同じ手順を記述することになり、記述漏れのあるオプションだけが機能しなくなる。
    public static bool TryParse(
        string[] args,
        [NotNullWhen(true)] out CommandLineOptions? options,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        CommandLineOptions parsed = new() { ShowHelp = args.Length == 0 };

        error = Read(parsed, args) ?? CheckFixOptions(parsed);

        if (error is null
            && parsed.InputPaths.IsEmpty
            && !parsed.ShowHelp
            && !parsed.ShowVersion
            && !parsed.ListRules
            && !parsed.ShowEnvironment
            && parsed.UnrealGenerateOutputPath is null
            && parsed.UnityGenerateOutputPath is null)
        {
            error = "解析対象のパスが指定されていません。ファイルまたはフォルダーを 1 つ以上指定してください。";
        }

        options = error is null ? parsed : null;
        return error is null;
    }

    // 引数を先頭から読み、設定に反映する。
    // parsed は反映する先。
    // args は全引数。
    // エラーメッセージ。読み切れた場合は null。
    private static string? Read(CommandLineOptions parsed, string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (Flags.TryGetValue(arg, out Action<CommandLineOptions>? flag))
            {
                flag(parsed);
                continue;
            }

            if (ValueOptions.TryGetValue(arg, out Func<CommandLineOptions, string, string?>? read))
            {
                if (i + 1 >= args.Length)
                {
                    return $"オプション '{arg}' には値が必要です。";
                }

                if (read(parsed, args[++i]) is { } invalid)
                {
                    return invalid;
                }

                continue;
            }

            if (arg.StartsWith('-'))
            {
                return $"不明なオプション '{arg}' が指定されました。--help で使用方法を確認してください。";
            }

            parsed.InputPaths = parsed.InputPaths.Add(arg);
        }

        return null;
    }

    // そのまま受け取る値を反映する。
    // assign は反映する操作。
    // 常に null (受け取れた)。
    private static string? Set(Action assign)
    {
        assign();
        return null;
    }

    // --fix-rule の値を読む。カンマで区切って複数を書ける。
    // parsed は反映する先。
    // エラーメッセージ。受け取れた場合は null。
    private static string? ReadFixRules(CommandLineOptions parsed, string value)
    {
        string[] ids = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (ids.Length == 0)
        {
            return "--fix-rule にはルール ID を指定してください (例: --fix-rule SG0102,GD0101)。";
        }

        parsed.FixRuleIds = parsed.FixRuleIds.AddRange(ids.Select(id => id.ToUpperInvariant()));
        return null;
    }

    // 修正のオプションの組み合わせを確認する。
    // parsed は解析した指定。
    // エラーメッセージ。問題が無ければ null。
    // ファイルを書き換える指定なので、ほかの動作と組み合わせたときの意味が決まらないものはエラーにする。例えば --write-baseline と組み合わせると、修正の前と後のどちらの指摘を記録するのかが決まらない。
    private static string? CheckFixOptions(CommandLineOptions parsed)
    {
        if (parsed.Fix == (FixMode.Write | FixMode.DryRun))
        {
            return "--fix と --fix-dry-run は同時に指定できません。";
        }

        if (parsed.Fix == FixMode.None)
        {
            return parsed.FixRuleIds.IsEmpty ? null : "--fix-rule は --fix か --fix-dry-run と一緒に指定してください。";
        }

        string option = parsed.Fix == FixMode.Write ? "--fix" : "--fix-dry-run";
        string? conflicting =
            parsed.WriteBaselinePath is not null ? "--write-baseline"
            : parsed.InspectOutputPath is not null ? "--inspect"
            : parsed.ShowEnvironment ? "--env"
            : parsed.UnityGenerateOutputPath is not null ? "--unity-generate"
            : parsed.UnrealGenerateOutputPath is not null ? "--unreal-generate"
            : null;

        return conflicting is null ? null : $"{option} は {conflicting} と同時に指定できません。";
    }

    // --format の値を読む。
    // parsed は反映する先。
    // エラーメッセージ。受け取れた場合は null。
    private static string? ReadFormat(CommandLineOptions parsed, string value)
    {
        if (!Enum.TryParse(value, ignoreCase: true, out OutputFormat format))
        {
            return $"--format の値 '{value}' は不正です。text, json, sarif, github のいずれかを指定してください。";
        }

        parsed.Format = format;
        return null;
    }

    // --error-on の値を読む。
    // parsed は反映する先。
    // エラーメッセージ。受け取れた場合は null。
    private static string? ReadErrorOn(CommandLineOptions parsed, string value)
    {
        if (!Enum.TryParse(value, ignoreCase: true, out DiagnosticSeverity severity)
            || severity == DiagnosticSeverity.None)
        {
            return $"--error-on の値 '{value}' は不正です。info, warning, error のいずれかを指定してください。";
        }

        parsed.ErrorOn = severity;
        return null;
    }

    // --min-severity の値を読む。
    // parsed は反映する先。
    // エラーメッセージ。受け取れた場合は null。
    private static string? ReadMinSeverity(CommandLineOptions parsed, string value)
    {
        if (!Enum.TryParse(value, ignoreCase: true, out DiagnosticSeverity severity)
            || severity == DiagnosticSeverity.None)
        {
            return $"--min-severity の値 '{value}' は不正です。info, warning, error のいずれかを指定してください。";
        }

        parsed.MinSeverity = severity;
        return null;
    }

    // --include-trace の値を読む。
    // parsed は反映する先。
    // エラーメッセージ。受け取れた場合は null。
    private static string? ReadIncludeTrace(CommandLineOptions parsed, string value)
    {
        if (Reporting.IncludeTraceModes.TryParse(value) is not { } mode)
        {
            return $"--include-trace の値 '{value}' は不正です。none, first, all のいずれかを指定してください。";
        }

        parsed.IncludeTrace = mode;
        return null;
    }

    // --profile の値を読む。
    // parsed は反映する先。
    // エラーメッセージ。受け取れた場合は null。
    private static string? ReadProfile(CommandLineOptions parsed, string value)
    {
        if (!RenderPipelineProfiles.TryGet(value, out _))
        {
            return $"--profile の値 '{value}' は不正です。"
                + $"{RenderPipelineProfiles.GetAvailableNames()} のいずれかを指定してください。";
        }

        parsed.Profile = value;
        return null;
    }

    // --max-symbol-variants の値を読む。
    // parsed は反映する先。
    // エラーメッセージ。受け取れた場合は null。
    // 負の数は「上限なし」に見えるが、そうは動かない。意図と挙動がずれる指定は、何も伝えずに丸めることはせず断る。
    private static string? ReadMaxSymbolVariants(CommandLineOptions parsed, string value)
    {
        if (!int.TryParse(value, out int count) || count < 0)
        {
            return $"--max-symbol-variants の値 '{value}' は不正です。0 以上の整数を指定してください。";
        }

        parsed.MaxSymbolVariants = count;
        return null;
    }

    // 使い方の説明文を返す。
    // 標準出力へ表示する説明文。
    public static string GetUsage() =>
        """
        shaderlyn - シェーダーの静的解析ツール (Unity ShaderLab / HLSL・Unreal Engine・GLSL)

        使い方:
          shaderlyn <パス...> [オプション]

        引数:
          <パス...>              解析対象のファイルまたはフォルダー。
                                 フォルダーを指定すると再帰的に探索し、環境のファイル
                                 (unity は .shader と .compute、hlsl は .hlsl、unreal は .usf) と、
                                 GLSL (.vert / .frag など)・Godot・Slang・WGSL のファイルを解析します。
                                 Unity の .hlsl と .cginc は単体では成立しない断片であることが多いため
                                 探索しません。明示的に指定した場合は解析します。

        オプション:
          --environment <名前>   解析する環境: unity (既定), hlsl, unreal, glsl。設定ファイルの environment より優先します。
          --format <形式>        出力形式: text (既定), json, sarif, github
          --error-on <重要度>    この重要度以上の指摘で終了コード 1 を返す: info, warning (既定), error
          --min-severity <重要度>
                                 この重要度以上の指摘だけを出力する: info (既定), warning, error。
                                 設定ファイルの report: min-severity より優先します。
                                 終了コードは出力しなかった指摘も含めて --error-on で決めます。
          --include-trace <範囲> ヘッダの中の指摘に、どのシェーダーのどの Pass から、どの #include をたどって
                                 取り込んだかを添える: first (既定。1 本と残りの本数), all, none。
                                 json / sarif は none でなければ、すべての経路を出力します。
                                 設定ファイルの report: include-trace より優先します。
          -o, --output <パス>    出力先ファイル。省略時は標準出力へ書きます。
          --base-path <パス>     出力するパスを相対化する基点。省略時は現在のフォルダー。
                                 sarif / github 形式では、これがリポジトリのルートを指していないと
                                 GitHub 上で指摘がファイルに対応づきません。
          --annotate             出力形式とは別に、ワークフローコマンドによる注釈も標準出力へ書きます。
                                 --format sarif --output <パス> --annotate とすることで、
                                 1 回の解析で SARIF の生成と PR への注釈を同時に行えます。
          --fix                  既定の候補の修正をファイルに書き込み、書き込んだ後のファイルを解析し直して報告します。
                                 修正するのは解析の対象のファイルだけで、取り込んだヘッダは書き換えません。
                                 BOM・エンコーディング・改行の書き方は変えません。
          --fix-dry-run          書き込まずに、--fix で適用する修正を unified diff で表示します。
                                 適用する修正があれば終了コード 1 を返します。
          --fix-rule <ID[,ID…]>  修正するルールを絞ります。複数回指定できます。
                                 指定したルールは、既定の候補でない修正 (SL1003 の型の修正など) も、
                                 候補が 1 つだけなら適用します。
          --timings              解析の内訳 (構文解析・展開・ルール) を標準エラーへ出します。
                                 どの処理に時間がかかっているかを測定するための機能です。
          --list-rules           実装されている全ルールを一覧表示します。
          --version              バージョンを表示します。
          -h, --help             このヘルプを表示します。

        意味解析のオプション:
          --unity-project <パス> Unity プロジェクトのルート。パッケージ配下のヘッダを解決するために使います (Unity の環境だけ)。
                                 明示的に指定してください (推定はしません)。
          --unity-editor <パス>  Unity Editor のデータフォルダー。Unity 同梱のヘッダを解決します (Unity の環境だけ)。
                                 省略時は ProjectSettings/ProjectVersion.txt から推定し、
                                 --unity-project も無ければインストール済みの最新バージョンを使います。
          --include-path <パス>  #include の追加探索パス。複数回指定できます。
          --profile <名前>       レンダーパイプライン: urp (既定), brp, hdrp (Unity の環境だけ)
          --define <名前[=値]>   定義済みマクロ。複数回指定できます。
          --max-symbol-variants <数>
                                 #pragma shader_feature / multi_compile で宣言された
                                 シンボルを 1 つずつ有効にして解析する上限 (既定 8)。
                                 上限を増やすと見落としは減り、解析時間は長くなります。
                                 調べきれなかった経路は CF0102 として報告されます。

        設定ファイルとベースライン:
          --config <パス>        設定ファイル。省略時は解析対象から上へ .shaderlyn.yaml を探します。
          --no-config            設定ファイルを探しません。
          --baseline <パス>      ベースラインに記録済みの指摘を除外します。
          --write-baseline <パス>
                                 現在の指摘をベースラインとして出力します。
                                 既存プロジェクトへ導入する際に、既存の指摘を凍結する操作です。

        解析を高速化する:
          --cache <パス>         前回の結果をこのファイルに保存し、次回の解析で再利用します。
                                 シェーダー自身と、それが取り込んだヘッダのすべてが
                                 前回と同じ内容の場合に限り、結果を再利用します。
                                 設定・ルール・このツール自体が変われば全件を解析し直します。
                                 指定しなければ何も作りません。消せば必ず元の挙動に戻ります。
                                 マシンごとのものなので、バージョン管理へは入れないでください。

        解析の中身を見る:
          --env                  解析はせずに、解析が使う環境を表示します。
                                 見つけた設定ファイル、Unity Editor とその決め方、#include を探す順序、
                                 パッケージの解決先、解析対象に書かれた #include を解決できるかを確かめます。
                                 指摘が報告されない場合に、ヘッダを読み込めていないのかを切り分けるための機能です。
          --inspect <パス>       構文木・トークン・解決した型を 1 つの HTML に出力します。
                                 対象は 1 ファイルに限ります。指摘は出力しません。
                                 誤検出の原因が構文解析・マクロ展開・型判定のどれかを
                                 切り分けるための機能です。

        Unity:
          --unity-generate <フォルダー>
                                 解析はせずに、Unity のプロジェクトの Library/PackageCache と
                                 Unity Editor から、解析に必要なヘッダ (パッケージの .hlsl、
                                 UnityCG.cginc など) とライセンス表示だけをこのフォルダーに出力します。
                                 設定ファイルの unity: generated にこのフォルダーを指定すると、
                                 Library や Editor の無いマシン (GitHub のホストランナーなど) でも
                                 解析できます。出力前にパッケージとライセンスの一覧を表示して確認します。
          --yes                  --unity-generate の確認プロンプトを表示せず、「はい」と回答します。
                                 入力待ちができない環境 (CI など) で出力するときに指定します。

        Unreal Engine:
          --unreal-generate <フォルダー>
                                 解析はせずに、設定ファイルの unreal: engine と project の C++ を読み、
                                 ビルド時に生成される取り込み (uniform buffer の宣言など) を
                                 このフォルダーに出力します。設定ファイルの unreal: generated に
                                 このフォルダーを指定すると、/Engine/Generated の宣言を読み込んで解析します。
                                 エンジンやプロジェクトの C++ を変更した場合は再生成してください。

        プロパティと HLSL の対応検査 (SL1001 / SL1003 など) は、埋め込みコードの
        依存関係を解決できて初めて働きます。見送ったことは CF0101 として報告されます。
        --unity-project の指定が無く Unity Editor も見つからないなど、ヘッダを
        1 つも解決できない場合は TOOL0004 のエラーになります。

        指摘を個別に抑制するには、コードにコメントを書きます。
          // shaderlyn-disable-next-line SL1003
          half _Color; // shaderlyn-disable-line SL1003
          // shaderlyn-disable SL1003  …  // shaderlyn-enable SL1003
          // shaderlyn-disable-file SL1003
        ルール ID を省略すると、すべてのルールが対象になります。

        終了コード:
          0  閾値以上の指摘なし
          1  閾値以上の指摘あり
          2  ツールの実行に失敗 (引数の誤り、ファイル読み込み失敗など)
        """;
}
