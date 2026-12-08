using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Glsl.Syntax;
using Shaderlyn.Hlsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Semantics;

/// <summary>
/// 1 つの <c>.shader</c> について、ShaderLab と埋め込み HLSL を突き合わせた解析結果。
/// </summary>
/// <remarks>
/// <para>
/// <b>この型が M3 の中心である。</b>
/// ShaderLab の <c>Properties</c> と HLSL の uniform は別の言語で別々に書かれており、
/// 対応が取れているかは人間がレビューで見るしかなかった。
/// 両者を 1 つのモデルに載せることで、その対応をルールとして書けるようにする。
/// </para>
/// <para>
/// <b>構築は失敗しない。</b>
/// 構文エラーがあっても、include が解決できなくても、
/// 分かった範囲のモデルを作って返す。何が分からなかったかは
/// <see cref="HasCompleteDependencies"/> と <see cref="UnresolvedIncludes"/> で判別できる。
/// </para>
/// </remarks>
public sealed partial class ShaderCompilation
{
    private readonly Dictionary<string, List<UniformSymbol>> _uniformsByName;
    private readonly Dictionary<string, int> _declarationCounts;
    private readonly HashSet<string> _inactiveIdentifiers;
    private readonly FrozenSet<string> _functionLikeMacroNames;
    private Conditional.ConditionMap? _condition;
    private FrozenSet<string>? _declaredNames;

    /// <summary>関数の中の変数と仮引数としてしか宣言されていない名前。</summary>
    private FrozenSet<string>? _localOnlyNames;

    /// <summary>取り込んだヘッダの宣言に現れた名前。</summary>
    private FrozenSet<string>? _headerDeclaredNames;

    /// <summary>コードブロックごとの、取り込んだヘッダの宣言に現れた名前。</summary>
    private FrozenDictionary<(int Start, string? Kernel), FrozenSet<string>>? _headerDeclaredNamesByBlock;
    private FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>? _functionDeclarations;

    /// <summary>関数の宣言の位置から、それが現れたコードブロックへの対応。</summary>
    private Dictionary<(SourceText Source, int Start, string Shape), HashSet<(int Start, string? Kernel)>>? _functionBlocks;
    private Dictionary<AnalyzedProgram, ExpressionTypeBinder>? _binders;

    /// <summary>木ごとの、位置から関数の宣言への対応。同じ位置に条件の違う複製があれば、すべて持つ。</summary>
    private Dictionary<AnalyzedProgram, Dictionary<(SourceText Source, int Start, string Shape), List<FunctionDeclarationSyntax>>>? _ownFunctions;

    /// <summary>関数の宣言を見分ける鍵。先頭のトークンの位置と、名前と仮引数の型の並び。</summary>
    /// <param name="function">関数の宣言。</param>
    /// <param name="first">その先頭のトークン。</param>
    /// <returns>鍵。</returns>
    /// <remarks>
    /// <b>位置だけでは、同じマクロの展開から作られた多重定義を見分けられない。</b>
    /// 展開で生まれたトークンは呼び出し位置を持つので、
    /// <c>DEFINE_FOR_ALL(DEFINE_MIN)</c> が作る <c>min2(float2x2, …)</c> と <c>min2(float3x2, …)</c> は同じ位置になる。
    /// 位置だけで 1 つにまとめると最初の多重定義しか残らず、ほかの多重定義を呼ぶ正しい呼び出しを
    /// CF0401 と報告していた (Unreal Engine の DualPixelVectorization.ush の dpv_min など)。
    /// </remarks>
    private static (SourceText Source, int Start, string Shape) FunctionKey(FunctionDeclarationSyntax function, ShaderSyntaxToken first)
        => (first.Source, first.Span.Start, function.Name + "(" + string.Join(",", function.ParameterList.Select(p => p.Type.OverloadShape + new string('#', p.ArrayDimensions))) + ")");

    /// <summary>関数の宣言ごとの鍵 (<see cref="FunctionKey"/>)。</summary>
    /// <remarks>
    /// 呼び出しごとに候補の宣言を絞る (<see cref="GetFunctionDeclarations(string, AnalyzedProgram)"/>) ときに、
    /// 候補ごとに仮引数の型の文字列を作り直していた。1 つのファイルのルールは順に実行するので、ロックは必要ない。
    /// </remarks>
    private Dictionary<FunctionDeclarationSyntax, (SourceText Source, int Start, string Shape)>? _functionKeys;

    /// <summary>関数の宣言の鍵を、覚えておいたものから返す (<see cref="FunctionKey"/>)。</summary>
    /// <param name="function">関数の宣言。</param>
    /// <param name="first">その先頭のトークン。</param>
    /// <returns>鍵。</returns>
    private (SourceText Source, int Start, string Shape) CachedFunctionKey(FunctionDeclarationSyntax function, ShaderSyntaxToken first)
    {
        _functionKeys ??= new(ReferenceEqualityComparer.Instance);

        if (!_functionKeys.TryGetValue(function, out (SourceText Source, int Start, string Shape) key))
        {
            key = FunctionKey(function, first);
            _functionKeys[function] = key;
        }

        return key;
    }

    internal ShaderCompilation(
        SourceText text,
        Environments.ShaderSourceInfo source,
        Environments.IShaderEnvironment environment,
        ImmutableArray<AnalyzedProgram> programs,
        Dictionary<string, List<UniformSymbol>> uniformsByName,
        Dictionary<string, int> declarationCounts,
        HashSet<string> inactiveIdentifiers,
        HashSet<string> unanalyzedIdentifiers,
        ImmutableArray<string> allIncludePaths,
        ImmutableArray<string> unresolvedIncludes,
        SourceText codeText,
        ImmutableArray<ShaderSyntaxToken> codeTokens,
        ImmutableArray<AnalyzedProgram> symbolVariants,
        ImmutableArray<string> unexploredSymbols,
        ImmutableArray<SymbolCombination> unexploredSymbolCombinations)
    {
        SymbolVariants = symbolVariants;
        UnexploredSymbols = unexploredSymbols;
        UnexploredSymbolCombinations = unexploredSymbolCombinations;
        Text = text;
        Source = source;
        Environment = environment;
        Programs = programs;
        _uniformsByName = uniformsByName;
        _declarationCounts = declarationCounts;
        _inactiveIdentifiers = inactiveIdentifiers;
        UnanalyzedIdentifiers = unanalyzedIdentifiers.ToFrozenSet(StringComparer.Ordinal);
        AllIncludePaths = allIncludePaths;
        UnresolvedIncludes = unresolvedIncludes;
        CodeText = codeText;
        CodeTokens = codeTokens;
        _functionLikeMacroNames = BuildFunctionLikeMacroNames([.. programs, .. symbolVariants]);
    }

    /// <summary>
    /// シェーダーが自分で書いた HLSL のコードだけを残したテキスト。
    /// </summary>
    /// <remarks>
    /// 元の <c>.shader</c> と同じ長さ・同じ行構成を持つ。
    /// マクロ展開も include 解決もされていない、書かれたとおりのコードである。
    /// </remarks>
    public SourceText CodeText { get; }

    /// <summary>
    /// シェーダーが自分で書いた HLSL のコードを字句解析したトークン列。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>マクロ展開前のトークンである。</b>
    /// 「この識別子は使わない」という形のルールはこちらを見なければならない。
    /// <c>UNITY_MATRIX_MVP</c> のようなマクロは、展開後には名前が残らないためである。
    /// </para>
    /// <para>
    /// include されたファイルの中身は含まない。
    /// 使ってよい API の判断はプロジェクトが書いたコードに対して行うものであり、
    /// Unity のヘッダの中身を指摘しても直しようがない。
    /// </para>
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> CodeTokens { get; }

    /// <summary>
    /// 利用者が書いて取り込んだヘッダ (<see cref="IsUserFile"/>) のコードを字句解析したトークン列。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="CodeTokens"/> と同じくマクロ展開前のトークンで、ヘッダのファイルを指す。
    /// 「この識別子は使わない」という形のルールは、共通の <c>.hlsl</c> に書かれたものも見なければならない。
    /// <see cref="CodeTokens"/> だけを見ると、共通のヘッダに書いた非推奨の API は報告されない。
    /// </para>
    /// <para>
    /// 初めて引いたときに、取り込んだファイルを読み直して作る。引かないルールには費用が掛からない。
    /// </para>
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> UserIncludeCodeTokens => _userIncludeCodeTokens ??= LexUserIncludes();

    private ImmutableArray<ShaderSyntaxToken>? _userIncludeCodeTokens;

    /// <summary>利用者が書いて取り込んだヘッダを読み直し、字句解析する。</summary>
    /// <returns>ヘッダごとのトークンを、パスの順に並べたもの。</returns>
    private ImmutableArray<ShaderSyntaxToken> LexUserIncludes()
    {
        if (IsUserInclude is null)
        {
            return [];
        }

        ImmutableArray<ShaderSyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        foreach (string path in AllIncludePaths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (string.Equals(path, Text.FilePath, StringComparison.Ordinal) || !IsUserFile(path))
            {
                continue;
            }

            try
            {
                if (File.Exists(path))
                {
                    tokens.AddRange(new ShaderLexer(SourceText.Load(path)).Lex(out _));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 読めなかったヘッダは、取り込みの解決でも読めていない。検査しようがない。
            }
        }

        return tokens.ToImmutable();
    }

    /// <summary>解析対象の <c>.shader</c> のソーステキスト。</summary>
    public SourceText Text { get; }

    /// <summary>環境が解析した、ファイルそのものの情報 (ファイル全体の構文木と、その診断)。</summary>
    public Environments.ShaderSourceInfo Source { get; }

    /// <summary>このモデルを作った環境。</summary>
    /// <remarks>ルールとエディタ機能が、環境ごとの決まり (シンボルらしい名前など) を尋ねるのに使う。</remarks>
    public Environments.IShaderEnvironment Environment { get; }

    /// <summary>解析した言語の型システム (型と組み込み関数。環境の <see cref="Environments.IShaderEnvironment.TypeSystem"/>)。</summary>
    /// <remarks>ルールとエディタ機能は、型の名前・変換・組み込み関数をここから尋ねる。</remarks>
    public Symbols.ShaderTypeSystem TypeSystem => Environment.TypeSystem;

    /// <summary>GLSL のモデルか。</summary>
    /// <remarks>GLSL で確かめていないルールは、GLSL のモデルを調べない (<see cref="Analysis.ShaderRuleAnalyzer.AnalyzesGlsl"/>)。</remarks>
    internal bool IsGlsl => Environment is Environments.GlslEnvironment;

    /// <summary>Godot シェーダー言語のモデルか。</summary>
    /// <remarks>Godot で確かめていないルールは、Godot のモデルを調べない (<see cref="Analysis.ShaderRuleAnalyzer.AnalyzesGodot"/>)。</remarks>
    internal bool IsGodot => Environment is Environments.GodotEnvironment;

    /// <summary>Slang のモデルか。</summary>
    /// <remarks>Slang で確かめていないルールは、Slang のモデルを調べない (<see cref="Analysis.ShaderRuleAnalyzer.AnalyzesSlang"/>)。</remarks>
    internal bool IsSlang => Environment is Environments.SlangEnvironment;

    /// <summary>WGSL のモデルか。</summary>
    /// <remarks>WGSL で確かめていないルールは、WGSL のモデルを調べない (<see cref="Analysis.ShaderRuleAnalyzer.AnalyzesWgsl"/>)。</remarks>
    internal bool IsWgsl => Environment is Environments.WgslEnvironment;

    /// <summary>解析した言語。</summary>
    /// <remarks>
    /// 複数の言語に当てるルール (<see cref="Analysis.ShaderRuleAnalyzer.Languages"/>) は、これで言語ごとに判断を分ける。
    /// Unity・汎用の HLSL・Unreal Engine と独自エンジンの環境は <see cref="Analysis.ShaderLanguages.Hlsl"/>。
    /// </remarks>
    public Analysis.ShaderLanguages Language
        => IsGlsl ? Analysis.ShaderLanguages.Glsl
            : IsGodot ? Analysis.ShaderLanguages.Godot
            : IsSlang ? Analysis.ShaderLanguages.Slang
            : IsWgsl ? Analysis.ShaderLanguages.Wgsl
            : Analysis.ShaderLanguages.Hlsl;

    /// <summary>埋め込みコードブロックごとの解析結果。</summary>
    /// <remarks>
    /// 既定の構成 (どのシンボルも有効でない状態) のものだけを含む。
    /// ブロックごとに 1 件を前提にしているルールが多く、
    /// ここへシンボル構成を混ぜると同じ箇所を何度も報告することになる。
    /// </remarks>
    public ImmutableArray<AnalyzedProgram> Programs { get; }

    /// <summary>
    /// シンボルを 1 つ有効にした構成での解析結果。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>シンボルは C# からも切り替えられる。</b>
    /// 有効になっていない分岐のコードも「いつか通る」コードであり、
    /// そこに書かれた宣言も構文の誤りも、見なければ見つからない。
    /// </para>
    /// <para>
    /// ここに含まれる宣言は <see cref="Programs"/> のものと同じ索引に入っている。
    /// 「宣言が見つからない」を根拠にするルールは、
    /// シンボルで守られた宣言も見えている状態で判断する。
    /// </para>
    /// </remarks>
    public ImmutableArray<AnalyzedProgram> SymbolVariants { get; }

    /// <summary>
    /// 上限に達したために展開しなかったシンボル。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 何も伝えずに一部だけ調べると、調べていない箇所を「問題なし」と受け取られる。
    /// この事実は報告しなければならない。
    /// </para>
    /// <para>
    /// 1 つだけ有効にした構成を作らなかったシンボルである。
    /// 組として同時に有効にする構成を作らなかったものは <see cref="UnexploredSymbolCombinations"/> に入る。
    /// </para>
    /// </remarks>
    public ImmutableArray<string> UnexploredSymbols { get; }

    /// <summary>
    /// 上限に達したために展開しなかった、同時に有効にするシンボルの組。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>#ifdef _A</c> の中の <c>#ifdef _B</c> のように、組でしか通らない分岐のための構成である。
    /// 組の中のシンボルは 1 つずつなら調べていることがあるので、<see cref="UnexploredSymbols"/> とは分けている。
    /// 「<c>_A</c> を調べていない」と伝えると、読んでいる <c>_A</c> の分岐まで疑わせることになる。
    /// </para>
    /// <para>
    /// 組の中はシンボルの名前順に並ぶ。組どうしの並びも決まっている。
    /// 位置は、その組でしか通らない分岐を始めた指令を指す。
    /// </para>
    /// </remarks>
    public ImmutableArray<SymbolCombination> UnexploredSymbolCombinations { get; }

    /// <summary>
    /// どの構成でも解析されなかった非活性領域に現れた名前。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>SHADER_API_*</c> のような環境の条件は 1 通りにしか解かず、
    /// 上限を超えたシンボルは展開しない。その裏側に書かれた宣言や参照は、どの木にも載らない。
    /// 「見つからない」を根拠にする検査は、ここにある名前について判断を見送る。
    /// </para>
    /// <para>
    /// シンボルの <c>#ifdef</c> の中は、そのシンボルのバリアントが解析しているので含まない。
    /// 取り込んだヘッダの非活性領域は区別せず、すべて含む。
    /// </para>
    /// </remarks>
    public FrozenSet<string> UnanalyzedIdentifiers { get; }

    /// <summary>
    /// ノードがどのシンボルの組み合わせのもとで存在するかを引ける索引。
    /// </summary>
    /// <returns>出現条件の索引。</returns>
    /// <remarks>
    /// <para>
    /// <b>呼ばれたときに組み立てる。</b>
    /// 既定の構成とバリアントを突き合わせる費用は、条件を見るルールだけが負えばよい。
    /// 一度組み立てたら使い回す。セマンティックモデルは作られたあと変わらない。
    /// </para>
    /// <para>
    /// 条件を根拠に指摘を出すなら、
    /// <see cref="Conditional.ConditionMap.IsComplete"/> も見ること。
    /// 突き合わせられなかった箇所については、条件が分かっていない。
    /// </para>
    /// </remarks>
    public Conditional.ConditionMap GetConditionMap()
        => _condition ??= Conditional.ConditionMapBuilder.Build(Programs, SymbolVariants, IsUserInclude);

    /// <summary>
    /// <c>#include</c> に書かれていたパスと、解決できたファイルのパス。
    /// </summary>
    /// <remarks>
    /// 解決の成否にかかわらず両方を含む。
    /// どのパイプライン向けのシェーダーかを判定する根拠に使う。
    /// </remarks>
    public ImmutableArray<string> AllIncludePaths { get; }

    /// <summary>解決できなかった include のパス。</summary>
    public ImmutableArray<string> UnresolvedIncludes { get; }

    /// <summary>HLSL として解析できたコードブロックが 1 つでもあるかどうか。</summary>
    public bool HasHlslPrograms => !Programs.IsEmpty;

    /// <summary>
    /// 解析するプラットフォームではコンパイルされないので、読まなかった単位 (<see cref="Environments.ShaderCompilationUnit.NotCompiledReason"/>)。
    /// </summary>
    public ImmutableArray<Environments.ShaderCompilationUnit> NotCompiledUnits { get; init; } = [];

    /// <summary>
    /// 展開が <c>#error</c> に到達した構成。その構成はコンパイルできないので、宣言の有無を見る検査は考えない (<see cref="IsPossibleIn"/>)。
    /// </summary>
    public ImmutableArray<ErrorConfiguration> ErrorConfigurations { get; init; } = [];

    /// <summary>
    /// <c>#error</c> に到達した構成を表す条件を返す。
    /// </summary>
    /// <param name="configuration">対象の構成。</param>
    /// <returns>
    /// 既定の構成なら、その木が表す構成 (<see cref="GetTreeConfiguration"/>)。
    /// 構成ごとの木なら、有効にしたシンボルと、同じコードブロックのほかのシンボルを無効にした条件。
    /// </returns>
    public SymbolCondition GetErrorConfigurationCondition(ErrorConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        SymbolCondition branch = configuration.BranchCondition ?? SymbolCondition.Always;

        if (configuration.IsBaseline)
        {
            return Programs.FirstOrDefault(p => p.BlockKey == configuration.BlockKey) is { } baseline
                ? GetTreeConfiguration(baseline).And(branch)
                : SymbolCondition.Unknown;
        }

        SymbolCondition condition = branch;

        foreach (string symbol in configuration.EnabledSymbols)
        {
            condition = condition.And(SymbolCondition.Symbol(symbol));
        }

        foreach (string symbol in OtherSymbols(configuration.BlockKey, configuration.EnabledSymbols))
        {
            condition = condition.And(SymbolCondition.Symbol(symbol, isDefined: false));
        }

        return condition;
    }

    /// <summary>コードブロックで、構成ごとの木にしたシンボルと、調べきれなかったシンボルのうち、有効にしたもの以外。</summary>
    private IEnumerable<string> OtherSymbols((int Start, string? Kernel) block, ImmutableArray<string> enabled)
        => SymbolVariants
            .Where(v => v.BlockKey == block && !v.EnabledSymbols.IsDefault)
            .SelectMany(v => v.EnabledSymbols)
            .Concat(ErrorConfigurations.Where(e => e.BlockKey == block && !e.IsBaseline && e.BranchCondition is null).SelectMany(e => e.EnabledSymbols))
            .Concat(UnexploredSymbols)
            .Where(s => !enabled.Contains(s))
            .Distinct(StringComparer.Ordinal);

    /// <summary>コードブロックごとの、<c>#error</c> に到達しない構成の条件 (<see cref="IsPossibleIn"/>)。</summary>
    private Dictionary<(int Start, string? Kernel), SymbolCondition>? _compilableConditions;

    /// <summary>埋め込みコードの解析で出た診断。</summary>
    /// <remarks>
    /// include 先のヘッダで出たものも、Pass ごとに重複したものも、すべてそのまま含む。
    /// <b>診断として出力する用途には <see cref="ReportableHlslDiagnostics"/> を使うこと。</b>
    /// </remarks>
    public ImmutableArray<Diagnostic> HlslDiagnostics =>
        [.. Programs.SelectMany(p => p.Diagnostics)];

    /// <summary>
    /// 利用者へ報告してよい、埋め込みコードの解析で出た診断。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>構文エラーやプリプロセッサエラーは、それ自体が報告されなければならない。</b>
    /// 報告されないと、指摘は「検査を見送った」という <c>CF0101</c> のメッセージの中にしか現れず、
    /// 位置はファイルの先頭を指したまま、実際の箇所へは辿れない。
    /// </para>
    /// <para>
    /// そのまま出すのではなく、<see cref="HlslDiagnostics"/> に次の 2 つの選別を加えている。
    /// </para>
    /// <list type="number">
    ///   <item><description>
    ///     <b>利用者のファイル (<see cref="IsUserFile"/>) にある指摘だけを残す。</b>
    ///     Unity や外部パッケージのヘッダの中の問題は、利用者に直しようがない。
    ///     利用者が書いた共通の <c>.hlsl</c> の構文エラーは、取り込む側の文脈で見つけて報告する
    ///   </description></item>
    ///   <item><description>
    ///     <b>同じ位置の同じ指摘を 1 件にまとめる。</b>
    ///     共通コード片は Pass の数だけ解析し直されるため、
    ///     まとめないと 1 か所の誤りが Pass の数だけ並ぶ。
    ///     シンボル構成でも同じ箇所を何度も見ることになるため、同じ扱いにする
    ///   </description></item>
    /// </list>
    /// <para>
    /// 位置は元のファイルのソーステキストへ付け替えてある。
    /// マスクした複製の上では、ブロックの外の行が空白になっており
    /// 指摘箇所の周辺を表示できず、そこに書かれた抑制コメントも読み取れない。
    /// </para>
    /// </remarks>
    public ImmutableArray<Diagnostic> ReportableHlslDiagnostics
        => _reportableHlslDiagnostics ??= BuildReportableHlslDiagnostics([.. Programs, .. SymbolVariants]);

    private ImmutableArray<Diagnostic>? _reportableHlslDiagnostics;

    /// <summary>
    /// uniform の一覧が信頼できるかどうか。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>「宣言が見つからない」ことを根拠に診断を出すルールは、必ずこれを確認しなければならない。</b>
    /// include が解決できていない、あるいは HLSL の解析が途中で失敗している場合、
    /// uniform の一覧には抜けがある。その状態で「対応する uniform が無い」と報告すれば、
    /// 正しく書かれたシェーダーを誤りとして指摘することになる。
    /// </para>
    /// <para>
    /// 判断できないときに報告しないのは消極的な妥協ではない。
    /// 誤検出を出すルールは無効化され、そのルールが本当に見つけるはずだった不具合も
    /// あわせて見逃されるようになる。
    /// </para>
    /// <para>
    /// 検査を行わなかったこと自体は <c>CF0101</c> として報告されるので、
    /// 利用者が「検査された」と誤解することはない。
    /// </para>
    /// </remarks>
    public bool HasCompleteDependencies =>
        !IsIncludedFragment && UnresolvedIncludes.IsEmpty && !Programs.Any(p => p.Diagnostics.Any(BreaksAnalysis));

    /// <summary>
    /// 単体で解析した、取り込まれる断片 (GLSL の <c>.glsl</c>) か。
    /// </summary>
    /// <remarks>
    /// 断片は、取り込む側で宣言した名前 (<c>hitAttributeEXT vec2 attribs;</c> など) を使う。単体で解析しても、それは見えない。
    /// 「宣言が無い」ことを根拠にする検査は行わない (<see cref="HasCompleteDependencies"/> が偽になる)。
    /// </remarks>
    internal bool IsIncludedFragment
        => IsGlsl && !Programs.IsEmpty && Programs.All(p => p.Tree.Language is Glsl.GlslLanguageOptions { Stage: null });

    /// <summary>プリプロセスか構文解析の診断のうち、解析の結果を信用できなくするもの (既定の重要度がエラーのもの) か。</summary>
    /// <param name="diagnostic">診断。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
    /// <remarks>
    /// 警告 (<c>#ifdef A || B</c> の CF0003、マクロの定義し直しの CF0004) は、コンパイルも解析も止めない。
    /// これらでブロックの検査を止めると、正しく読めたコードの誤りまで見送ることになる。
    /// 利用者が重要度を変えても、解析が壊れているかどうかは変わらないので、既定の重要度で決める。
    /// GLSL の予約語 (CF0001 の <see cref="CFamily.ShaderDescriptors.ReservedWord"/>) と、構文木を壊さない構文の誤り
    /// (<see cref="CFamily.ShaderDescriptors.RecoverableSyntaxError"/>) は止めない。
    /// </remarks>
    public static bool BreaksAnalysis(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error
               && !ReferenceEquals(diagnostic.Descriptor, CFamily.ShaderDescriptors.ReservedWord)
               && !ReferenceEquals(diagnostic.Descriptor, CFamily.ShaderDescriptors.RecoverableSyntaxError);
    }

    /// <summary>
    /// 指定した名前の関数の多重定義が、見えていないかもしれないかを判定する。
    /// </summary>
    /// <param name="name">関数の名前。</param>
    /// <returns>
    /// 解析が途中で失敗しているか、解決できない取り込みのどれかがその名前の関数を宣言しうるなら <see langword="true"/>。
    /// </returns>
    /// <remarks>
    /// <see cref="HasCompleteDependencies"/> より緩い。解決できない取り込みが宣言する関数が分かっていれば
    /// (<see cref="Environments.IShaderEnvironment.GetFunctionsDeclaredIn"/>、Unreal の uniform buffer の宣言など)、
    /// ほかの名前の多重定義は欠けていない。呼び出しを多重定義と照らす検査 (CF0401 / CF0402) はこれを見る。
    /// 名前や型が宣言されているかを見る検査は、引き続き <see cref="HasCompleteDependencies"/> を見ること。
    /// </remarks>
    public bool MayLackOverloadsOf(string name)
        => Programs.Any(p => p.Diagnostics.Any(BreaksAnalysis))
           || UnresolvedIncludes.Any(path => Environment.GetFunctionsDeclaredIn(path) is not { } functions || functions.Contains(name));

    /// <summary>
    /// 呼び出しの位置で、指定した名前の関数の多重定義が見えていないかもしれないかを判定する。
    /// </summary>
    /// <param name="name">関数の名前。</param>
    /// <param name="at">呼び出し。</param>
    /// <returns>見えていないかもしれないなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <see cref="MayLackOverloadsOf(string)"/> に加えて、GLSL の構文の誤りより前の呼び出しは、見えている宣言で判断する
    /// (<see cref="IsBeforeFirstBreak"/>)。
    /// </remarks>
    internal bool MayLackOverloadsOf(string name, ShaderSyntaxNode at)
        => MayLackOverloadsOf(name) && !IsBeforeFirstBreak(at);

    /// <summary>
    /// その位置で、宣言が無いことを根拠にする検査ができるか。
    /// </summary>
    /// <param name="node">使っている位置。</param>
    /// <returns>できるなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <see cref="HasCompleteDependencies"/> に加えて、GLSL の構文の誤りより前の位置ではできる (<see cref="IsBeforeFirstBreak"/>)。
    /// </remarks>
    internal bool HasCompleteDependenciesAt(ShaderSyntaxNode node)
        => HasCompleteDependencies || IsBeforeFirstBreak(node);

    /// <summary>
    /// 解析を止める誤りがあっても、宣言が無いことを根拠にできる範囲の終わり (解析しているファイルの中の文字位置)。
    /// GLSL で、解析を止める誤りがどれも解析しているファイルにあり、取り込みをすべて解決できたときの、最初の誤りの位置。
    /// それ以外は <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// GLSL では、関数も変数も型も、使う位置より前に宣言しなければならない (glslang は前から順に読み、まだ宣言していない名前を誤りにする)。
    /// 構文の誤りより前の位置で使う名前は、その位置より前の宣言しか指せず、その宣言は読めている。
    /// glslang も、構文の誤りの位置まで読んだところの誤りを報告する。
    /// </para>
    /// <para>
    /// HLSL は、取り込んだヘッダとマクロが宣言を作ることが多く、位置で区切っても宣言が揃っているとは言えないので、区切らない。
    /// </para>
    /// </remarks>
    internal int? FirstBreakOffset
    {
        get
        {
            if (_firstBreakOffsetKnown)
            {
                return _firstBreakOffset;
            }

            int? offset = null;

            if (IsGlsl && !IsIncludedFragment && UnresolvedIncludes.IsEmpty)
            {
                foreach (Diagnostic diagnostic in Programs.SelectMany(p => p.Diagnostics).Where(BreaksAnalysis))
                {
                    if (!string.Equals(diagnostic.Location.FilePath, Text.FilePath, StringComparison.Ordinal))
                    {
                        offset = null;
                        break;
                    }

                    offset = Math.Min(offset ?? int.MaxValue, diagnostic.Location.Span.Start);
                }
            }

            _firstBreakOffset = offset;
            _firstBreakOffsetKnown = true;
            return offset;
        }
    }

    /// <summary><see cref="FirstBreakOffset"/> を求めた結果。</summary>
    private int? _firstBreakOffset;

    /// <summary><see cref="FirstBreakOffset"/> を求めたか。</summary>
    private bool _firstBreakOffsetKnown;

    /// <summary>
    /// 解析しているファイルの中で、解析を止める最初の誤りより前にある位置か (<see cref="FirstBreakOffset"/>)。
    /// </summary>
    /// <param name="node">位置。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
    /// <remarks>マクロを展開してできたトークンは、展開した位置の範囲を持つ。展開した位置で比べる。</remarks>
    internal bool IsBeforeFirstBreak(ShaderSyntaxNode node)
        => (FirstBreakOffset is { } end
            && node.FirstToken is { } first
            && ReferenceEquals(first.Source, Text)
            && node.Span.End <= end)
           || IsOutsideBrokenFunctions(node);

    /// <summary>
    /// 解析を止める誤りがあっても、宣言が無いことを根拠にできる位置があるか (GLSL の <see cref="FirstBreakOffset"/> か、HLSL と Slang の <see cref="BrokenFunctionSpans"/>)。
    /// </summary>
    internal bool HasAnalyzableRegions => FirstBreakOffset is not null || BrokenFunctionSpans is not null;

    /// <summary>
    /// HLSL と Slang で、解析を止める誤りがどれも、解析しているファイルの関数の本体の中にあるときの、誤りから関数の終わりまでの範囲。それ以外は <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Slang では関数の外の名前を宣言より前でも使え、HLSL では取り込んだヘッダとマクロが宣言を作るので、GLSL のように位置で区切れない。そのかわり、関数の本体の中の構文の誤りは、
    /// その本体の外の宣言 (関数・型・変数) を壊さない。本体の { と } が対応していれば、ほかの宣言はすべて読めている。
    /// そこで、誤りを含む関数の外では、宣言が無いことを根拠にする検査を続ける。関数の中も、局所変数は使う位置より前に宣言するので、最初の誤りより前は続ける。
    /// 見ないのは、最初の誤りを含む文 (本体の直下の文) の始まりから、その関数の終わりまでである。誤りを含む文は、誤りより前のトークンも読み違えていることがある。
    /// </para>
    /// <para>
    /// 誤りが関数の外にある (宣言そのものが壊れている) か、本体の { と } が対応しない (後ろの宣言を本体に飲み込んでいる) か、
    /// 取り込んだファイルに誤りがあるか、解決できない取り込みがあれば、区切らない。
    /// </para>
    /// </remarks>
    internal ImmutableArray<TextSpan>? BrokenFunctionSpans
    {
        get
        {
            if (!_brokenFunctionSpansKnown)
            {
                _brokenFunctionSpans = FindBrokenFunctionSpans();
                _brokenFunctionSpansKnown = true;
            }

            return _brokenFunctionSpans;
        }
    }

    private ImmutableArray<TextSpan>? _brokenFunctionSpans;

    private bool _brokenFunctionSpansKnown;

    /// <summary><see cref="BrokenFunctionSpans"/> を求める。</summary>
    private ImmutableArray<TextSpan>? FindBrokenFunctionSpans()
    {
        // GLSL は位置で区切る (FirstBreakOffset)。Godot と WGSL は構文木の作りが違うので見ない。
        if (IsGlsl || IsGodot || IsWgsl || IsIncludedFragment || !UnresolvedIncludes.IsEmpty)
        {
            return null;
        }

        List<Diagnostic> breaks = [.. Programs.SelectMany(p => p.Diagnostics).Where(BreaksAnalysis)];

        if (breaks.Count == 0 || breaks.Any(d => !string.Equals(d.Location.FilePath, Text.FilePath, StringComparison.Ordinal)))
        {
            return null;
        }

        // 関数ごとの、最初の誤りの位置。
        Dictionary<FunctionDeclarationSyntax, int> firstErrors = new(ReferenceEqualityComparer.Instance);

        // 構成 (プログラム) ごとに木が違うので、どの構成の木でも、誤りが対応の取れた関数の本体の中にあることを確かめる。
        foreach (AnalyzedProgram program in Programs)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            FunctionDeclarationSyntax[] functions = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
                .Where(f => f.Body is { } body && IsAnalyzedText(body.OpenBrace.Source) && !body.CloseBrace.IsMissing)];

            foreach (Diagnostic diagnostic in program.Diagnostics.Where(BreaksAnalysis))
            {
                int offset = diagnostic.Location.Span.Start;

                // 誤りを含む、いちばん内側の関数の本体。
                FunctionDeclarationSyntax? owner = functions
                    .Where(f => f.Body!.OpenBrace.Span.Start < offset && offset < f.Body.CloseBrace.Span.End)
                    .OrderBy(f => f.Body!.CloseBrace.Span.End - f.Body.OpenBrace.Span.Start)
                    .FirstOrDefault();

                if (owner is null || !BracesMatch(tokens, owner.Body!))
                {
                    return null;
                }

                // 誤りを含む文は、誤りより前のトークンも読み違えている (vArray[i] var c = 3; を宣言と読むなど)。本体の直下の、誤りを含む文の始まりから見ない。
                int start = owner.Body!.Statements.FirstOrDefault(s => s.Span.Start <= offset && offset <= s.Span.End) is { } statement
                    ? Math.Min(statement.Span.Start, offset)
                    : offset;
                firstErrors[owner] = Math.Min(firstErrors.GetValueOrDefault(owner, int.MaxValue), start);
            }
        }

        // 関数の中の局所変数は、使う位置より前に宣言する。最初の誤りより前の位置は、そこまでの宣言で判断できる。誤りから関数の終わりまでを見ない。
        return [.. firstErrors.Select(p => TextSpan.FromBounds(p.Value, p.Key.Body!.CloseBrace.Span.End)).Distinct()];
    }

    /// <summary>本体の { に、トークンの並びの上で対応する } が、構文木の本体の } か (後ろの宣言を本体に飲み込んでいないか)。</summary>
    private bool BracesMatch(ImmutableArray<ShaderSyntaxToken> tokens, BlockStatementSyntax body)
    {
        int depth = 0;
        bool started = false;

        foreach (ShaderSyntaxToken token in tokens)
        {
            if (!IsAnalyzedText(token.Source))
            {
                continue;
            }

            if (!started)
            {
                started = ReferenceEquals(token, body.OpenBrace);

                if (!started)
                {
                    continue;
                }
            }

            if (token.Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                depth++;
            }
            else if (token.Kind == ShaderSyntaxKind.CloseBraceToken && --depth == 0)
            {
                return ReferenceEquals(token, body.CloseBrace);
            }
        }

        return false;
    }

    /// <summary>
    /// 解析しているファイルのテキストか。Unity はコードブロックの外を空白にした同じ長さのテキスト (ProgramBlockExtractor) を読むので、
    /// 同じ物かではなく、同じファイルで同じ長さかで比べる (文字の位置は同じ)。
    /// </summary>
    private bool IsAnalyzedText(SourceText source)
        => ReferenceEquals(source, Text)
           || (source.Length == Text.Length && string.Equals(source.FilePath, Text.FilePath, StringComparison.Ordinal));

    /// <summary>誤りを含む関数 (<see cref="BrokenFunctionSpans"/>) の外にある、解析しているファイルの位置か。</summary>
    private bool IsOutsideBrokenFunctions(ShaderSyntaxNode node)
        => BrokenFunctionSpans is { } spans
           && node.FirstToken is { } first
           && IsAnalyzedText(first.Source)
           && !spans.Any(s => s.Start < node.Span.End && node.Span.Start < s.End);

    /// <summary>
    /// 名前から uniform を引く。
    /// </summary>
    /// <param name="name">uniform の名前。</param>
    /// <param name="uniform">見つかった uniform。</param>
    /// <returns>見つかった場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// 複数のブロックが同じ名前を宣言している場合は、最初に見つかったものを返す。
    /// Pass ごとに型が違う uniform を宣言するのは正当なコードではないため、
    /// 型を見る用途ならどれを返しても結果は変わらない。
    /// <b>宣言の置き場所を見る用途では <see cref="GetUniforms"/> を使うこと。</b>
    /// 定数バッファの内外は Pass ごとに違いうる。
    /// </remarks>
    public bool TryGetUniform(string name, [NotNullWhen(true)] out UniformSymbol? uniform)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (_uniformsByName.TryGetValue(name, out List<UniformSymbol>? found) && found.Count > 0)
        {
            uniform = found[0];
            return true;
        }

        uniform = null;
        return false;
    }

    /// <summary>
    /// 名前に対応するすべての uniform 宣言を返す。
    /// </summary>
    /// <param name="name">uniform の名前。</param>
    /// <returns>見つかった宣言。無ければ空。</returns>
    /// <remarks>
    /// 同じ名前が複数のブロックで宣言されるのは普通である
    /// (共通コード片が各 Pass へ差し込まれるため)。
    /// <b>SRP Batcher の検査では、1 つでも定数バッファの外にある宣言があれば
    /// そのシェーダーはバッチの対象から外れる</b>ため、すべてを見る必要がある。
    /// </remarks>
    public IReadOnlyList<UniformSymbol> GetUniforms(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _uniformsByName.TryGetValue(name, out List<UniformSymbol>? found) ? found : [];
    }

    /// <summary>
    /// 名前が、展開後のコードには現れないが別の場所には現れているかを判定する。
    /// </summary>
    /// <param name="name">調べる名前。</param>
    /// <returns>現れている場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>「見つからない」ことを根拠にする診断は、必ずこれを確認しなければならない。</b>
    /// 展開は単一構成でしか行わないため、
    /// 解析したコードに現れないことは「使われていない」ことを意味しない。
    /// </para>
    /// <para>
    /// 次の 2 か所を対象にしている。
    /// </para>
    /// <list type="number">
    ///   <item><description>
    ///     条件分岐の非活性領域のうち、どの構成でも解析されなかったもの (<see cref="UnanalyzedIdentifiers"/>)。
    ///     シンボルの <c>#ifdef</c> の中は、そのシンボルのバリアントが解析しているので含めない。
    ///     そこにある宣言や参照は、そのバリアントの索引に入っている
    ///   </description></item>
    ///   <item><description>
    ///     マクロ定義の本体。呼び出されなかったマクロの中身は展開後のコードに現れない。
    ///     URP の <c>LitInput.hlsl</c> は
    ///     <c>#define SAMPLE_METALLICSPECULAR(uv) SAMPLE_TEXTURE2D(_MetallicGlossMap, ...)</c>
    ///     のように、テクスチャの参照をマクロ定義の中だけに書く
    ///   </description></item>
    /// </list>
    /// </remarks>
    public bool AppearsOutsideAnalyzedCode(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _inactiveIdentifiers.Contains(name);
    }

    /// <summary>
    /// 名前が、そのコードブロックの展開後のコードには現れないが、そのブロックの別の場所には現れているかを判定する。
    /// </summary>
    /// <param name="name">調べる名前。</param>
    /// <param name="program">対象のコードブロック。そのバリアントも含めて見る。</param>
    /// <returns>現れている場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>Pass やカーネルごとに判定する検査は、こちらを使う。</b>
    /// <see cref="AppearsOutsideAnalyzedCode(string)"/> はシェーダー全体で集めるので、
    /// 別の Pass の読み飛ばした分岐に名前があるだけで、この Pass の検査まで見送ってしまう。
    /// Pass は別々にコンパイルされるので、別の Pass の構成でその名前が現れても、この Pass の話ではない。
    /// </para>
    /// <para>
    /// URP の TerrainLit.shader は、ある Pass で <c>_HeightTransition</c> を <c>UnityPerMaterial</c> の外に置いているのに、
    /// 別の Pass の読み飛ばした分岐に名前があるために <c>URP0001</c> を見送っていた。
    /// </para>
    /// </remarks>
    public bool AppearsOutsideAnalyzedCode(string name, AnalyzedProgram program)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(program);

        return InactiveIdentifiersByBlock.TryGetValue(program.BlockKey, out FrozenSet<string>? names)
            ? names.Contains(name)
            : _inactiveIdentifiers.Contains(name);
    }

    /// <summary>コードブロックごとの、解析したコードに現れない場所に現れた名前。</summary>
    internal FrozenDictionary<(int Start, string? Kernel), FrozenSet<string>> InactiveIdentifiersByBlock { get; init; } =
        FrozenDictionary<(int Start, string? Kernel), FrozenSet<string>>.Empty;

    /// <summary>
    /// 名前が関数形式マクロとして定義されているかどうかを判定する。
    /// </summary>
    /// <param name="name">調べる名前。</param>
    /// <returns>関数形式マクロであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>呼び出しを構文木で探せるかどうかの判断に使う。</b>
    /// マクロは構文解析の前に展開されて消えるため、構文木には呼び出しの形が残っていない。
    /// マクロを対象にするルールは、展開前のトークン列を見なければならない。
    /// </para>
    /// <para>
    /// 展開の完了時点で定義されていたものを見る。
    /// 途中で <c>#undef</c> されたマクロは含まれないが、
    /// その場合はマクロとして展開されていない呼び出しが構文木に残るため、
    /// 構文木側で見つかる。どちらの経路からも漏れることはない。
    /// </para>
    /// </remarks>
    public bool IsFunctionLikeMacro(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _functionLikeMacroNames.Contains(name);
    }

    /// <summary>
    /// 取り込んだファイルが利用者のものかを、パスから判定する。<see langword="null"/> なら取り込んだファイルは利用者のものではない。
    /// </summary>
    /// <remarks><see cref="SemanticsOptions.IsUserInclude"/> を受け取る。</remarks>
    internal Func<string, bool>? IsUserInclude { get; init; }

    /// <summary>構成を 1 つに固定した解析か (<see cref="SemanticsOptions.FixedSymbolConfiguration"/>)。</summary>
    internal bool IsFixedSymbolConfiguration { get; init; }

    /// <summary>解決できなかった include の理由を述べる文を作る (<see cref="SemanticsOptions.DescribeUnresolvedInclude"/>)。</summary>
    internal Func<IncludeReference, string?>? DescribeUnresolvedInclude { get; init; }

    /// <summary>パスごとの <see cref="IsUserFile"/> の結果。ルールから並列に引かれる。</summary>
    private readonly ConcurrentDictionary<string, bool> _userFiles = new(StringComparer.Ordinal);

    /// <summary>
    /// そのファイルが、利用者が書いて直せるファイルかどうかを判定する。
    /// </summary>
    /// <param name="filePath">判定するファイルのパス。</param>
    /// <returns>解析しているファイルか、利用者が書いたヘッダなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>指摘は利用者が直せる場所にだけ出す。</b>
    /// 解析しているファイルのほかに、利用者が書いて取り込んだ共通の <c>.hlsl</c> もそれに当たる。
    /// Unity や外部パッケージのヘッダは当たらない。どれがそうかは <see cref="SemanticsOptions.IsUserInclude"/> が決める。
    /// </para>
    /// <para>
    /// 指摘を出すかどうかの判定には、これを使う <see cref="IsReportable(ShaderSyntaxNode)"/> を使うこと。
    /// </para>
    /// </remarks>
    public bool IsUserFile(string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        if (string.Equals(filePath, Text.FilePath, StringComparison.Ordinal))
        {
            return true;
        }

        return IsUserInclude is { } isUserInclude
               && _userFiles.GetOrAdd(filePath, static (path, predicate) => predicate(path), isUserInclude);
    }

    /// <summary>
    /// トークンが、利用者がこのファイルに書いたものかどうかを判定する。
    /// </summary>
    /// <param name="token">判定するトークン。</param>
    /// <returns>このファイルに書かれたものであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>エディタの操作 (ホバー・定義へ移動・補完) が使う判定である。</b>
    /// カーソルは開いているスクリプトの中にしか無いので、そのスクリプトに書かれたかどうかで絞る。
    /// マクロ展開で生まれたトークンは位置が呼び出し側に重なっていて、
    /// カーソルの下にある語とは一致しない。
    /// </para>
    /// <para>
    /// <b>指摘を出すかどうかには <see cref="IsReportable(ShaderSyntaxToken)"/> を使うこと。</b>
    /// こちらは利用者が書いて取り込んだヘッダを含まない。
    /// </para>
    /// </remarks>
    public bool IsWrittenHere(ShaderSyntaxToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return IsWrittenIn(token, path => string.Equals(path, Text.FilePath, StringComparison.Ordinal));
    }

    /// <summary>
    /// 位置が、解析しているファイルの中かどうかを判定する。
    /// </summary>
    /// <param name="location">判定する位置。</param>
    /// <returns>このファイルの中であれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 構成の空間の宣言 (<see cref="VariantDeclaration.Location"/>) のように、位置だけを持つものに使う。
    /// 指令の行はマクロ展開を受けないので、トークンの判定 (<see cref="IsWrittenHere(ShaderSyntaxToken)"/>) と同じ答えになる。
    /// </remarks>
    public bool IsWrittenHere(Location location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return string.Equals(location.FilePath, Text.FilePath, StringComparison.Ordinal);
    }

    /// <summary>
    /// ノードが、利用者がこのファイルに書いたものかどうかを判定する。
    /// </summary>
    /// <param name="node">判定するノード。</param>
    /// <returns>このファイルに書かれたものであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 判定のしかたは <see cref="IsReportable(ShaderSyntaxNode)"/> と同じで、ファイルをこのファイルに限る点だけが違う。
    /// エディタの操作が使う。<b>指摘を出すかどうかには <see cref="IsReportable(ShaderSyntaxNode)"/> を使うこと。</b>
    /// </para>
    /// </remarks>
    public bool IsWrittenHere(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return IsWrittenIn(node, path => string.Equals(path, Text.FilePath, StringComparison.Ordinal));
    }

    /// <summary>
    /// ノードが、このファイルか利用者のヘッダが書いたマクロの本体から来たかどうかを判定する。
    /// </summary>
    /// <param name="node">判定するノード。</param>
    /// <returns>利用者のマクロが作ったものであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// Unity や外部パッケージのヘッダのマクロには印が付かない (<see cref="ShaderSyntaxToken.MacroDefinitionSpan"/>)。
    /// </remarks>
    public bool IsFromOwnMacro(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return node.FirstToken?.MacroDefinitionSpan is not null;
    }

    /// <summary>
    /// ノードを報告してよいかを判定する。
    /// </summary>
    /// <param name="node">判定するノード。</param>
    /// <returns>報告してよければ <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>利用者が直せるコードだけを報告する。</b>
    /// 利用者のファイル (<see cref="IsUserFile"/>: このファイルと、利用者が書いて取り込んだヘッダ) に書かれたコードと、
    /// それらのファイルが書いたマクロの本体から来たコードである。
    /// Unity や外部パッケージのヘッダのコードと、それらのマクロが作ったコードは対象外である。
    /// </para>
    /// <para>
    /// 判定はノードの先頭のトークンで代表させる。ノードは複数のファイルにまたがりうる。
    /// <b>先頭がヘッダのマクロの展開なら、展開でない最初のトークンで代表させる。</b>
    /// <c>HLSLSupport.cginc</c> は D3D11 で <c>#define fixed4 half4</c> と定義する。
    /// <c>fixed4 frag(v2f i) : SV_Target { ... }</c> の先頭の <c>fixed4</c> は展開の結果だが、
    /// 関数名の <c>frag</c> は利用者が書いたトークンである。
    /// </para>
    /// <para>
    /// マクロから来たコードの位置は、本体の位置になる
    /// (<see cref="ShaderSyntaxNode.GetLocation"/>)。
    /// そこが直す場所であり、同じマクロを何度使っても報告は 1 か所にまとまる。
    /// </para>
    /// </remarks>
    public bool IsReportable(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return IsWrittenIn(node, IsUserFile) || IsFromOwnMacro(node);
    }

    /// <summary>
    /// トークンを報告してよいかを判定する。
    /// </summary>
    /// <param name="token">判定するトークン。</param>
    /// <returns>報告してよければ <see langword="true"/>。</returns>
    /// <remarks>
    /// ノードの一部 (メンバー名のトークンなど) だけを報告するルールが使う。
    /// 判定の範囲は <see cref="IsReportable(ShaderSyntaxNode)"/> と同じである。
    /// </remarks>
    public bool IsReportable(ShaderSyntaxToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return IsWrittenIn(token, IsUserFile) || token.MacroDefinitionSpan is not null;
    }

    /// <summary>トークンが、条件を満たすファイルにそのまま書かれたものかを判定する。</summary>
    /// <param name="token">判定するトークン。</param>
    /// <param name="isTargetFile">対象のファイルかをパスから判定する。</param>
    /// <returns>書かれたものであれば <see langword="true"/>。</returns>
    private static bool IsWrittenIn(ShaderSyntaxToken token, Func<string, bool> isTargetFile)
        // マクロの実引数として書かれたトークンは、利用者が呼び出し位置に書いたものである
        // (ShaderSyntaxToken.MacroArgumentSpan)。
        => (!token.IsFromMacroExpansion || token.MacroArgumentSpan is not null)
           && isTargetFile(token.Source.FilePath);

    /// <summary>ノードが、条件を満たすファイルに書かれたものかを判定する。</summary>
    /// <param name="node">判定するノード。</param>
    /// <param name="isTargetFile">対象のファイルかをパスから判定する。</param>
    /// <returns>書かれたものであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>ふだんは覚えてある先頭のトークンを使う。</b>
    /// <c>DescendantTokens()</c> から取ると、判定 1 回につき列挙子が確保される。
    /// この判定はルールが宣言ごとに呼ぶので、
    /// 展開後の木の大きさに比例した数だけ実行される。
    /// 展開でないトークンを探すのは、先頭が展開の結果だったときだけにする。
    /// </para>
    /// <para>
    /// 実引数のトークンでは代表させない。ヘッダのマクロの本体が実引数を包んだ部分
    /// (<c>#define HEADER_ID(x) (x)</c> の括弧) まで、利用者が書いたことになる。
    /// ヘッダの関数形式マクロが作ったコードは、実引数も含めてすべて展開の結果になるので、この判定では拾わない。
    /// </para>
    /// </remarks>
    private static bool IsWrittenIn(ShaderSyntaxNode node, Func<string, bool> isTargetFile)
    {
        if (node.FirstToken is not { } first)
        {
            return false;
        }

        // 先頭がマクロの実引数として書かれたトークンなら、そのノードは呼び出し位置に書かれている。
        if (!first.IsFromMacroExpansion || first.MacroArgumentSpan is not null)
        {
            return IsWrittenIn(first, isTargetFile);
        }

        // 展開の呼び出し位置が対象のファイルでなければ、その外のコードである。
        if (!isTargetFile(first.Source.FilePath))
        {
            return false;
        }

        foreach (ShaderSyntaxToken token in node.DescendantTokens())
        {
            if (!token.IsFromMacroExpansion)
            {
                return IsWrittenIn(token, isTargetFile);
            }
        }

        return false;
    }

    /// <summary>
    /// 関数の宣言が 1 つでもあるかどうか。
    /// </summary>
    /// <remarks>関数を見ないシェーダーで、木を歩く前に抜けるために使う。</remarks>
    public bool HasFunctionDeclarations => FunctionDeclarations.Count > 0;

    /// <summary>
    /// 指定した名前で宣言されている関数を、その木の宣言で返す。
    /// </summary>
    /// <param name="name">関数の名前。</param>
    /// <param name="program">呼び出しがある木。</param>
    /// <returns>宣言。1 つも無ければ空。</returns>
    /// <remarks>
    /// <see cref="GetFunctionDeclarations(string)"/> と同じ宣言を、この木に同じ位置の宣言があればそれ (条件の違う複製があればそのすべて) に置き換えて返す。
    /// ヘッダの関数でも、仮引数の型がキーワードで書き分けたマクロ (<c>inout CTYPE color</c>) なら、木ごとに型が違う。
    /// 呼び出しと同じ木の宣言で比べないと、別の構成の仮引数の型で判定することになる。
    /// </remarks>
    public ImmutableArray<FunctionDeclarationSyntax> GetFunctionDeclarations(string name, AnalyzedProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);

        ImmutableArray<FunctionDeclarationSyntax> all = GetFunctionDeclarations(name);

        if (all.IsEmpty)
        {
            return all;
        }

        _ownFunctions ??= [];

        if (!_ownFunctions.TryGetValue(program, out Dictionary<(SourceText Source, int Start, string Shape), List<FunctionDeclarationSyntax>>? own))
        {
            own = [];

            // 同じ位置の宣言が 1 つの木に複数あることがある。マクロの定義を条件ごとに複製した宣言
            // (#if で RADIX を 2 と 8 に書き分けた Complex Local[2][RADIX]) は、どれも元の位置が同じで、条件が違う。
            // 1 つに寄せると、その構成の複製が消え、別の条件の複製とだけ比べていた (Unreal の GPUFastFourierTransform.usf)。
            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                if (declaration is FunctionDeclarationSyntax function && function.FirstToken is { } first)
                {
                    (SourceText Source, int Start, string Shape) key = CachedFunctionKey(function, first);

                    if (!own.TryGetValue(key, out List<FunctionDeclarationSyntax>? copies))
                    {
                        copies = [];
                        own[key] = copies;
                    }

                    copies.Add(function);
                }
            }

            _ownFunctions[program] = own;
        }

        // 別のコードブロック (Pass やカーネル) にしか現れない宣言は、このコードからは呼べない。
        // 別の Pass が取り込んだヘッダの関数を候補にすると、取り込み忘れを見落とす。
        return
        [
            .. all.Where(function => function.FirstToken is { } first
                                     && _functionBlocks is { } blocks
                                     && blocks.TryGetValue(CachedFunctionKey(function, first), out HashSet<(int Start, string? Kernel)>? inBlocks)
                                     && inBlocks.Contains(program.BlockKey))
                  .SelectMany(function => function.FirstToken is { } first
                                          && own.TryGetValue(CachedFunctionKey(function, first), out List<FunctionDeclarationSyntax>? mine)
                ? mine
                : [function]),
        ];
    }

    /// <summary>
    /// 指定した名前で宣言されている関数をすべて返す。
    /// </summary>
    /// <param name="name">関数の名前。</param>
    /// <returns>宣言。1 つも無ければ空。</returns>
    /// <remarks>
    /// <para>
    /// <b>取り込んだヘッダの宣言も含む。</b>
    /// 呼ばれる先がヘッダにあることは普通であり、
    /// 候補から外すと「その関数は無い」という誤った答えになる。
    /// </para>
    /// <para>
    /// プロトタイプと定義は別々の要素として並ぶ。
    /// 出現条件では絞っていない。構成ごとに違う宣言も含まれる。
    /// </para>
    /// <para>
    /// 同じ位置の宣言は 1 つにまとめ、最初に見つけた木のものを返す。
    /// 仮引数の型を見るなら <see cref="GetFunctionDeclarations(string, AnalyzedProgram)"/> を使うこと。
    /// </para>
    /// </remarks>
    public ImmutableArray<FunctionDeclarationSyntax> GetFunctionDeclarations(string name)
        => FunctionDeclarations.TryGetValue(name, out ImmutableArray<FunctionDeclarationSyntax> found)
            ? found
            : [];

    /// <summary>
    /// 呼び出しが、どの関数の宣言に解決されるかを求める。
    /// </summary>
    /// <param name="invocation">対象の呼び出し。</param>
    /// <param name="program">その呼び出しが属するコードブロック。</param>
    /// <returns>解決結果。</returns>
    /// <remarks>
    /// <para>
    /// <b>「どの関数が呼ばれたか」をルールから引くための入口である。</b>
    /// 名前だけで判定すると、多重定義された関数では答えが出せない。
    /// 出現条件で候補を絞り、実引数の型で渡せるものを選ぶ、という手順は
    /// 書き写すたびに食い違うので 1 か所に置く。
    /// </para>
    /// <para>
    /// <b>決められなかったことは、決められなかったと返す。</b>
    /// <see cref="OverloadResolution.Status"/> を見ずに
    /// <see cref="OverloadResolution.Declaration"/> の <see langword="null"/> だけを見ると、
    /// 「調べていない」を「呼ばれていない」と取り違える。
    /// </para>
    /// <para>
    /// 索引と型の評価器はファイルごとに 1 度だけ組み立てて使い回す。
    /// 呼び出しごとに組み立てると走査が二乗になる。
    /// </para>
    /// </remarks>
    public OverloadResolution ResolveCall(InvocationExpressionSyntax invocation, AnalyzedProgram program)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(program);

        return OverloadResolver.Resolve(this, invocation, GetExpressionTypeBinder(program));
    }

    /// <summary>
    /// コードブロックに対応する、式の型を求める仕組みを返す。
    /// </summary>
    /// <param name="program">対象のコードブロック。</param>
    /// <returns>型の束縛器。</returns>
    /// <remarks>
    /// <para>
    /// <b>ノードごとに <c>new ExpressionTypeBinder(...)</c> してはいけない。</b>
    /// 組み立てには宣言と構造体のフィールドの集め直しが要るため、
    /// 式ごとに作ると走査が二乗になる。
    /// ここで返すものはコードブロックごとに 1 度だけ作られ、使い回される。
    /// </para>
    /// <para>
    /// 1 つのセマンティックモデルは 1 つのスレッドからしか使われない
    /// (<see cref="GetConditionMap"/> と同じ前提)。
    /// </para>
    /// </remarks>
    public ExpressionTypeBinder GetExpressionTypeBinder(AnalyzedProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);

        _binders ??= [];

        if (!_binders.TryGetValue(program, out ExpressionTypeBinder? binder))
        {
            binder = new ExpressionTypeBinder(this, program);
            _binders[program] = binder;
        }

        return binder;
    }

    /// <summary>
    /// 関数の名前から宣言を引く索引。
    /// </summary>
    /// <remarks>
    /// <b>同じ宣言が Pass ごとに現れる。</b>
    /// 位置で 1 つに寄せる。先頭のトークンで判定するのは、
    /// 範囲を求めると部分木をたどることになり、
    /// ヘッダの関数すべてで行うと木を丸ごと歩くのと変わらない費用になるためである。
    /// </remarks>
    private FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>> FunctionDeclarations
    {
        get
        {
            if (_functionDeclarations is not null)
            {
                return _functionDeclarations;
            }

            Dictionary<string, List<FunctionDeclarationSyntax>> byName = new(StringComparer.Ordinal);
            HashSet<string> templates = new(StringComparer.Ordinal);
            HashSet<(SourceText Source, int Start, string Shape)> seen = [];
            Dictionary<(SourceText Source, int Start, string Shape), HashSet<(int Start, string? Kernel)>> blocks = [];

            foreach (AnalyzedProgram program in Programs.Concat(SymbolVariants))
            {
                foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
                {
                    if (declaration is TemplateDeclarationSyntax { Declaration: FunctionDeclarationSyntax template })
                    {
                        templates.Add(template.Name);
                        continue;
                    }

                    // 構造体の外で定義したメソッド (Wave::GetIndex) はグローバルな関数ではない。
                    if (declaration is not FunctionDeclarationSyntax function
                        || function.NameToken.IsMissing
                        || function.IsMethodDefinition
                        || function.FirstToken is not { } first)
                    {
                        continue;
                    }

                    // どのコードブロックの木に現れたかを覚える。別の Pass の関数は、そのコードからは呼べない。
                    (SourceText Source, int Start, string Shape) key = FunctionKey(function, first);

                    if (!blocks.TryGetValue(key, out HashSet<(int Start, string? Kernel)>? inBlocks))
                    {
                        inBlocks = [];
                        blocks[key] = inBlocks;
                    }

                    inBlocks.Add(program.BlockKey);

                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    if (!byName.TryGetValue(function.Name, out List<FunctionDeclarationSyntax>? found))
                    {
                        found = [];
                        byName[function.Name] = found;
                    }

                    found.Add(function);
                }
            }

            // template の関数と同じ名前の関数は載せない。どれが呼ばれるかは型引数の推論で決まり、
            // ふつうの関数の形だけで引数の個数や型を判定すると、template のほうを呼んだ正しいコードを指摘することになる。
            _functionDeclarations = byName.Where(p => !templates.Contains(p.Key)).ToFrozenDictionary(
                p => p.Key,
                p => (ImmutableArray<FunctionDeclarationSyntax>)[.. p.Value],
                StringComparer.Ordinal);
            _functionBlocks = blocks;

            return _functionDeclarations;
        }
    }

    /// <summary>
    /// 展開後の木すべてに現れる、宣言された名前。
    /// </summary>
    /// <remarks>
    /// 変数・仮引数・関数・構造体・定数バッファの名前を含む。
    /// マクロやシンボルは含まない。呼び出し側が足すこと。
    /// </remarks>
    public FrozenSet<string> AllDeclaredNames
    {
        get
        {
            ScanDeclarations();
            return _declaredNames!;
        }
    }

    /// <summary>
    /// 関数の中の変数と仮引数としてしか宣言されていない名前。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="AllDeclaredNames"/> のうち、関数の外の変数・関数・構造体・定数バッファ・構造体のフィールドとして
    /// どこにも宣言されていない名前である。
    /// </para>
    /// <para>
    /// こうした名前は、ある位置で「宣言されている」かどうかが範囲で決まる。
    /// 別の関数の局所変数は、その位置からは見えない。
    /// 位置ごとの判断は <see cref="Programs.ExpressionTypeBinder.ResolveName"/> で行う。
    /// </para>
    /// </remarks>
    public FrozenSet<string> LocalOnlyDeclaredNames
    {
        get
        {
            ScanDeclarations();
            return _localOnlyNames!;
        }
    }

    /// <summary>
    /// 取り込んだヘッダの宣言に現れた名前 (<see cref="AllDeclaredNames"/> のうち、ヘッダにあるもの)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 解析しているファイルに書いた宣言は、その Pass やカーネルのコードからしか見えない。
    /// ヘッダの宣言は、取り込んだどのコードブロックからも見えるものとして扱う
    /// (どのブロックが取り込んだかまでは区別しない)。
    /// </para>
    /// </remarks>
    public FrozenSet<string> HeaderDeclaredNames
    {
        get
        {
            ScanDeclarations();
            return _headerDeclaredNames!;
        }
    }

    /// <summary>
    /// 宣言を 1 度だけ走査して覚える。
    /// </summary>
    /// <remarks>
    /// 1 つのセマンティックモデルは 1 つのファイルのものであり、
    /// 1 つのスレッドからしか使われない (<see cref="GetConditionMap"/> と同じ前提)。
    /// </remarks>
    private void ScanDeclarations()
    {
        if (_declaredNames is not null)
        {
            return;
        }

        HashSet<string> names = new(StringComparer.Ordinal);
        HashSet<string> outside = new(StringComparer.Ordinal);
        HashSet<string> header = new(StringComparer.Ordinal);
        HashSet<string> headerOutside = new(StringComparer.Ordinal);

        // 同じヘッダの宣言が、コードブロックの数だけ現れる。
        // 位置で 1 度だけ見る。Pass が 9 つあるシェーダーでは走査が 9 分の 1 になる。
        //
        // 解析しているファイル自身の宣言はまとめない。
        // 既定の構成とバリアントは同じマスクしたテキストから作るので、同じ位置に始まる関数でも、
        // 中身は構成によって違う (#ifdef の中のローカル変数はバリアントの側にしか無い)。
        // ファイルはパスで見分ける (IsWrittenHere と同じ)。
        //
        // 位置には宣言している名前も添える (HeaderDeclarationKey)。マクロを変えて同じヘッダを何度も取り込むと、
        // 同じ位置から別の名前の宣言ができる。
        HashSet<(SourceText Source, int Start, string Name)> seenHeaderDeclarations = [];

        // ヘッダの宣言ごとの名前。コードブロックごとの集合へ足すときに使い回す。
        Dictionary<(SourceText Source, int Start, string Name), HashSet<string>> headerNamesAt = [];
        Dictionary<(int Start, string? Kernel), HashSet<string>> headerByBlock = [];
        HashSet<((int Start, string? Kernel) Block, SourceText Source, int Start, string Name)> addedToBlock = [];

        foreach (AnalyzedProgram program in Programs.Concat(SymbolVariants))
        {
            if (!headerByBlock.TryGetValue(program.BlockKey, out HashSet<string>? blockNames))
            {
                blockNames = new HashSet<string>(StringComparer.Ordinal);
                headerByBlock[program.BlockKey] = blockNames;
            }

            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                bool fromHeader = declaration.FirstToken is { } first
                                  && !string.Equals(first.Source.FilePath, Text.FilePath, StringComparison.Ordinal);

                if (fromHeader)
                {
                    (SourceText Source, int Start, string Name) at = HeaderDeclarationKey(declaration);

                    if (addedToBlock.Add((program.BlockKey, at.Source, at.Start, at.Name))
                        && headerNamesAt.TryGetValue(at, out HashSet<string>? seenNames))
                    {
                        blockNames.UnionWith(seenNames);
                    }

                    if (!seenHeaderDeclarations.Add(at))
                    {
                        // 利用者が書いたヘッダの関数は、構成によって本体が違う (#if の中の局所変数はその構成の木にしか無い)。
                        // 1 度だけ見ると、ほかの木の局所変数の名前が漏れ、関数の中の変数を大域の名前として探して
                        // 「宣言されていない」(CF0310) と報告していた (HDRP の SubpixelMorphologicalAntialiasing.hlsl)。
                        // Unity やパッケージのヘッダは報告しない場所なので、今までどおり 1 度だけ見る。
                        if (IsUserFile(at.Source.FilePath))
                        {
                            Absorb(declaration, names, outside);
                        }

                        continue;
                    }

                    HashSet<string> declared = new(StringComparer.Ordinal);
                    Absorb(declaration, declared, headerOutside);
                    headerNamesAt[at] = declared;
                    header.UnionWith(declared);
                    blockNames.UnionWith(declared);
                }

                Absorb(declaration, names, outside);
            }
        }

        _declaredNames = names.ToFrozenSet(StringComparer.Ordinal);
        _headerDeclaredNames = header.ToFrozenSet(StringComparer.Ordinal);
        _localOnlyNames = names.Except(outside).ToFrozenSet(StringComparer.Ordinal);
        _headerDeclaredNamesByBlock = headerByBlock.ToFrozenDictionary(
            p => p.Key,
            p => p.Value.ToFrozenSet(StringComparer.Ordinal));
    }

    /// <summary>ヘッダの宣言を見分ける鍵。先頭のトークンの位置と、宣言している名前。</summary>
    /// <param name="declaration">ヘッダの宣言。</param>
    /// <returns>鍵。</returns>
    /// <remarks>
    /// <b>位置だけでは、マクロを変えて同じヘッダを何度も取り込んだ宣言を見分けられない。</b>
    /// Unreal Engine の DoubleFloat.ush は、<c>DFConstructor</c> を <c>MakeDFScalar</c> / <c>MakeDFVector2</c> / … に変えながら
    /// <c>DoubleFloatOperations.ush</c> を取り込み、同じ位置から別の名前の関数を作る。
    /// 位置だけで 1 つにまとめると最初の名前しか残らず、ほかの名前を「どこにも宣言されていない」(CF0310) と報告していた。
    /// </remarks>
    private static (SourceText Source, int Start, string Name) HeaderDeclarationKey(DeclarationSyntax declaration)
        => (declaration.FirstToken!.Source,
            declaration.FirstToken.Span.Start,
            declaration switch
            {
                FunctionDeclarationSyntax function => function.Name,
                StructDeclarationSyntax structure => structure.Name,
                VariableDeclarationSyntax variable => string.Join(",", variable.Variables.Select(v => v.Name)),
                _ => string.Empty,
            });

    /// <summary>
    /// そのコードブロックが取り込んだヘッダの宣言に現れた名前を返す。
    /// </summary>
    /// <param name="block">コードブロック (<see cref="AnalyzedProgram.BlockKey"/>)。</param>
    /// <returns>名前。そのブロックの木が 1 つも無ければ空。</returns>
    /// <remarks>
    /// <b>別の Pass が取り込んだヘッダの宣言は、そのコードからは見えない。</b>
    /// シェーダー全体で集めた <see cref="HeaderDeclaredNames"/> を使うと、
    /// ヘッダの取り込みを忘れた Pass で、別の Pass が取り込んだヘッダの名前を使っても見落とす。
    /// </remarks>
    public FrozenSet<string> GetHeaderDeclaredNames((int Start, string? Kernel) block)
    {
        ScanDeclarations();
        return _headerDeclaredNamesByBlock!.TryGetValue(block, out FrozenSet<string>? names)
            ? names
            : FrozenSet<string>.Empty;
    }

    /// <summary>宣言 1 つ分を索引へ取り込む。</summary>
    /// <param name="declaration">対象の宣言。</param>
    /// <param name="names">名前を足す先。</param>
    /// <param name="outside">関数の中の変数と仮引数を除いた名前を足す先。</param>
    private static void Absorb(DeclarationSyntax declaration, HashSet<string> names, HashSet<string> outside)
    {
        foreach (SyntaxNode node in declaration.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case VariableDeclarationSyntax variableDeclaration:
                    bool local = IsInsideFunction(variableDeclaration);

                    foreach (VariableDeclaratorSyntax variable in variableDeclaration.Variables)
                    {
                        names.Add(variable.Name);

                        if (!local)
                        {
                            outside.Add(variable.Name);
                        }
                    }

                    break;

                case ParameterSyntax parameter:
                    names.Add(parameter.Name);
                    break;

                case FunctionDeclarationSyntax function:
                    names.Add(function.Name);
                    outside.Add(function.Name);
                    break;

                case StructDeclarationSyntax structure:
                    names.Add(structure.Name);
                    outside.Add(structure.Name);

                    // 構造体の宣言に続けて宣言した変数 (struct Light { ... } g_light;)。
                    foreach (VariableDeclaratorSyntax declarator in structure.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
                    {
                        names.Add(declarator.Name);

                        if (!structure.Ancestors().Any(a => a is FunctionDeclarationSyntax))
                        {
                            outside.Add(declarator.Name);
                        }
                    }

                    break;

                case ConstantBufferDeclarationSyntax buffer when buffer.NameToken is { } name:
                    names.Add(name.Text);
                    outside.Add(name.Text);
                    break;

                // GLSL のインスタンスの名前が無いブロック (uniform Block { … };)。メンバーは中の変数の宣言として数える。
                // ブロックの名前は型でも変数でもないので、式には書けない (glslang は「undeclared identifier」にする)。
                case InterfaceBlockDeclarationSyntax:
                    break;

                // enum の型の名前と、スコープの無い列挙子 (enum Mode { A } の A)。enum class の列挙子は Mode::A とだけ書くので足さない。
                case EnumDeclarationSyntax enumeration:
                    foreach (string enumName in DeclaredNamesOf(enumeration))
                    {
                        names.Add(enumName);
                        outside.Add(enumName);
                    }

                    break;

                // template の型引数 (T / N)。宣言の中でだけ見えるが、関数の中の名前と同じく、どこかで宣言された名前として扱う。
                case TemplateDeclarationSyntax template:
                    foreach (string parameterName in template.ParameterNames)
                    {
                        names.Add(parameterName);
                        outside.Add(parameterName);
                    }

                    break;

                default:
                    break;
            }
        }
    }

    /// <summary>
    /// <c>enum</c> の宣言が、外側に見せる名前を列挙する。
    /// </summary>
    /// <param name="enumeration">対象の宣言。</param>
    /// <returns>型の名前と、スコープの無い列挙子の名前。</returns>
    /// <remarks>
    /// スコープの無い列挙子 (<c>enum Mode { A }</c> の <c>A</c>) は、型の名前で修飾しなくても見える。
    /// <c>enum class</c> の列挙子は <c>Mode::A</c> とだけ書くので、名前としては見せない。
    /// </remarks>
    public static IEnumerable<string> DeclaredNamesOf(EnumDeclarationSyntax enumeration)
    {
        ArgumentNullException.ThrowIfNull(enumeration);

        if (enumeration.Name.Length > 0)
        {
            yield return enumeration.Name;
        }

        if (!enumeration.MembersNeedQualification)
        {
            foreach (EnumMemberSyntax member in enumeration.Members)
            {
                yield return member.Name;
            }
        }
    }

    /// <summary>変数の宣言が関数の中の変数かを判定する。</summary>
    /// <param name="declaration">対象の宣言。</param>
    /// <returns>
    /// 関数の中の変数なら <see langword="true"/>。
    /// 構造体のフィールドは、その構造体が関数の中にあっても変数ではないので <see langword="false"/>。
    /// </returns>
    private static bool IsInsideFunction(VariableDeclarationSyntax declaration)
    {
        foreach (SyntaxNode ancestor in declaration.Ancestors())
        {
            switch (ancestor)
            {
                case FunctionDeclarationSyntax:
                    return true;

                case StructDeclarationSyntax:
                    return false;

                default:
                    break;
            }
        }

        return false;
    }

    /// <summary>
    /// ルールが検査する宣言を、それが属する構成とともに列挙する。
    /// </summary>
    /// <returns>
    /// 既定の構成 (<see cref="Programs"/>) と各バリアント (<see cref="SymbolVariants"/>) の木にある、
    /// このファイルに書かれたトップレベルの宣言。この順に返す。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>どの構成の木も、その木の文脈で歩く。</b>
    /// 形は同じでも構成によって意味が変わるコードがある。
    /// 分岐ごとに同じマクロを違う中身で定義していれば、<c>PRECISE_VECTOR v = 0;</c> は
    /// 既定の木でもバリアントの木でも同じ形の宣言だが、型は構成ごとに違う。
    /// 突き合わせはこれを「同じ」と見るので、既定の木だけを歩くとバリアントの側の型では一度も検査されない。
    /// </para>
    /// <para>
    /// <b>突き合わせで既定の木へ足したノード (<see cref="Conditional.ConditionMap.GetInsertedChildren"/>) は返さない。</b>
    /// どれもバリアントの木にあり、そちらを歩けばその構成の文脈で渡る。
    /// 既定の木の子として渡すと、そのノードの属さない構成の文脈で型を求めることになる。
    /// 1 本の木として見せたい場合 (表示など) は <see cref="EnumerateOwnNodes"/> を使う。
    /// </para>
    /// <para>
    /// <b>既定の木に並べた分岐のうち、あるバリアントの構成でしか存在しないものは、そのバリアントの木で歩く。</b>
    /// 既定の木の宣言は既定の構成の中身で展開してある。
    /// <c>#if !defined(ENABLE_ALPHA)</c> で <c>CTYPE</c> を <c>float3</c> と <c>float4</c> に書き分けていれば、
    /// 既定の木の <c>CTYPE color</c> は <c>float3</c> である。
    /// そこに並べた <c>#ifdef ENABLE_ALPHA</c> の中の <c>color.w</c> を既定の木の文脈で見ると、誤りに見える。
    /// <c>ENABLE_ALPHA</c> を有効にしたバリアントの木には同じコードが正しい型で載っている。
    /// </para>
    /// <para>
    /// 同じ位置のコードは構成の数だけ現れる。報告の重複はルールの側で除くこと。
    /// ノードの出現条件は <see cref="GetEffectiveCondition"/> で求める。
    /// </para>
    /// </remarks>
    public IEnumerable<(DeclarationSyntax Declaration, AnalyzedProgram Program)> EnumerateRuleDeclarations()
        => EnumerateRuleDeclarations(includeRepeated: false);

    /// <summary>
    /// 規則が検査する、この解析が書いた宣言を列挙する。前のコードブロックの繰り返しも返すかを選べる。
    /// </summary>
    /// <param name="includeRepeated">
    /// 前のコードブロックと同じ文脈で同じに展開した宣言 (<see cref="IsRepeatedDeclaration"/>) も返すか。
    /// エントリポイントから届くかで結果の変わる検査 (コンパイル先の検査) は <see langword="true"/> にする。
    /// </param>
    /// <returns>宣言と、それを含むコードブロック。</returns>
    /// <remarks><see cref="EnumerateRuleDeclarations()"/> を見ること。</remarks>
    public IEnumerable<(DeclarationSyntax Declaration, AnalyzedProgram Program)> EnumerateRuleDeclarations(bool includeRepeated)
    {
        HashSet<ShaderSyntaxNode> covered = CoveredNodes;
        FrozenSet<DeclarationSyntax> repeated = includeRepeated ? FrozenSet<DeclarationSyntax>.Empty : RepeatedDeclarations;

        foreach (AnalyzedProgram program in Programs.Concat(SymbolVariants))
        {
            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                // このファイルが書いたマクロが作った宣言も歩く。本体は利用者が直せる。
                if (!repeated.Contains(declaration) && IsReportable(declaration) && !covered.Contains(declaration))
                {
                    yield return (declaration, program);
                }
            }
        }
    }

    /// <summary>
    /// 宣言が、前のコードブロックで同じ文脈のもとに同じトークンの並びへ展開した宣言の繰り返しかを判定する。
    /// </summary>
    /// <param name="declaration">最上位の宣言。</param>
    /// <returns>繰り返しなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>単位が多いと、同じヘッダを単位の数だけ検査していた。</b>
    /// Unreal のシェーダーは、1 つの <c>.usf</c> をエントリポイントとステージごとの単位で解析する。
    /// エンジンのヘッダも利用者のコードなので、規則は単位ごとにヘッダのすべての宣言を歩く。
    /// </para>
    /// <para>
    /// <b>繰り返しとみなすのは、検査の結果が変わりえないときだけである。</b>
    /// </para>
    /// <list type="number">
    ///   <item><description>
    ///   コードブロックの文脈が同じ。ターゲット、コンパイラと HLSL のバージョン、コンパイル先、有効なシンボル、
    ///   解析した構成、構成の軸が同じである (<see cref="ContextKey"/>)。
    ///   </description></item>
    ///   <item><description>前のコードブロックに、同じ位置から同じトークンの並びに展開した宣言がある。</description></item>
    ///   <item><description>
    ///   参照する名前の宣言が変わっていない。2 つのコードブロックで中身の違う宣言が宣言する名前を起点に、
    ///   その名前を使う宣言とそれが宣言する名前をたどり、どれも使わない宣言だけを繰り返しとする
    ///   (ヘッダが呼ぶ関数の定義がコードブロックで違えば、ヘッダの呼び出しは繰り返しではない)。
    ///   </description></item>
    /// </list>
    /// <para>
    /// コードブロックのエントリポイントは文脈に入れない。同じステージの単位でもエントリポイントは違い、入れると繰り返しが無くなる。
    /// エントリポイントで結果の変わる検査 (エントリ関数の引数の検査) は繰り返しも歩く (<see cref="EnumerateRuleDeclarations(bool)"/>)。
    /// </para>
    /// <para>
    /// <b>構成ごとの木 (バリアント) の宣言も、同じコードブロックの既定の木と比べて繰り返しを求める。</b>
    /// 構成ごとの木は、ヘッダの大半が既定の木と同じ宣言になる (UE 5.5 のエンジンで、構成ごとの木の関数の 99% が既定の木と同じ位置・同じトークンだった)。
    /// 同じ位置・同じトークンで、参照する名前の宣言とマクロも変わらない宣言は、どの構成でも検査の結果が同じなので、既定の木でだけ歩く。
    /// 2 と 3 の条件は単位どうしと同じである。省くと、UE 5.5 のエンジン全体 (パーミュテーションあり) でルールの時間が 4 割減り、報告は変わらなかった。
    /// </para>
    /// </remarks>
    public bool IsRepeatedDeclaration(DeclarationSyntax declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        return RepeatedDeclarations.Contains(declaration);
    }

    /// <summary>前のコードブロックの繰り返しの宣言 (<see cref="IsRepeatedDeclaration"/>)。</summary>
    private FrozenSet<DeclarationSyntax> RepeatedDeclarations
        => _repeatedDeclarations ??= FindRepeatedDeclarations();

    private FrozenSet<DeclarationSyntax>? _repeatedDeclarations;

    /// <summary>繰り返しの宣言を求める (<see cref="IsRepeatedDeclaration"/>)。</summary>
    /// <returns>繰り返しの宣言。</returns>
    private FrozenSet<DeclarationSyntax> FindRepeatedDeclarations()
    {
        if (Programs.Length < 2 && SymbolVariants.IsEmpty)
        {
            return FrozenSet<DeclarationSyntax>.Empty;
        }

        HashSet<DeclarationSyntax> repeated = [];
        Dictionary<string, AnalyzedProgram> firstByContext = new(StringComparer.Ordinal);
        Dictionary<AnalyzedProgram, Dictionary<DeclarationKey, DeclarationSyntax>> keysByProgram = [];

        foreach (AnalyzedProgram program in Programs)
        {
            string context = ContextKey(program);

            if (!firstByContext.TryGetValue(context, out AnalyzedProgram? earlier))
            {
                firstByContext[context] = program;
                continue;
            }

            AddRepeated(earlier, program, keysByProgram, repeated);
        }

        // 構成ごとの木は、同じコードブロックの既定の木と比べる。
        foreach (AnalyzedProgram variant in SymbolVariants)
        {
            if (Programs.FirstOrDefault(p => p.BlockKey == variant.BlockKey) is { } baseline)
            {
                AddRepeated(baseline, variant, keysByProgram, repeated);
            }
        }

        return repeated.ToFrozenSet();
    }

    /// <summary>
    /// 後の木の宣言のうち、前の木と同じ位置・同じトークンで、参照する名前の宣言も変わらないものを、繰り返しとして足す。
    /// </summary>
    /// <param name="earlier">前の木。</param>
    /// <param name="program">後の木。</param>
    /// <param name="keysByProgram">求めた宣言の鍵を覚える先。</param>
    /// <param name="repeated">繰り返しの宣言を足す先。</param>
    private static void AddRepeated(
        AnalyzedProgram earlier,
        AnalyzedProgram program,
        Dictionary<AnalyzedProgram, Dictionary<DeclarationKey, DeclarationSyntax>> keysByProgram,
        HashSet<DeclarationSyntax> repeated)
    {
        Dictionary<DeclarationKey, DeclarationSyntax> earlierKeys = KeysOf(earlier, keysByProgram);
        Dictionary<DeclarationKey, DeclarationSyntax> keys = KeysOf(program, keysByProgram);

        // 片方にしか無い宣言が宣言する名前から、影響を受ける名前を広げる。
        HashSet<string> changed = new(StringComparer.Ordinal);

        foreach ((DeclarationKey key, DeclarationSyntax declaration) in keys)
        {
            if (!earlierKeys.ContainsKey(key))
            {
                changed.UnionWith(DeclaredNames(declaration));
            }
        }

        foreach ((DeclarationKey key, DeclarationSyntax declaration) in earlierKeys)
        {
            if (!keys.ContainsKey(key))
            {
                changed.UnionWith(DeclaredNames(declaration));
            }
        }

        // マクロの定義が違う名前も変わった名前である。展開した並びが同じでも、残った名前の扱いが変わる
        // (括弧を付けずに書いた関数形式マクロの名前は、定義されていれば宣言されている)。
        changed.UnionWith(ChangedMacros(earlier.Tree.PreprocessResult.Macros, program.Tree.PreprocessResult.Macros));

        HashSet<DeclarationSyntax> affected = Affected(program.Tree.Root.Declarations, changed);

        foreach ((DeclarationKey key, DeclarationSyntax declaration) in keys)
        {
            if (earlierKeys.ContainsKey(key) && !affected.Contains(declaration))
            {
                repeated.Add(declaration);
            }
        }
    }

    /// <summary>2 つのマクロの表で、定義が違うか片方にしか無い名前を求める。</summary>
    /// <param name="left">一方の表。</param>
    /// <param name="right">もう一方の表。</param>
    /// <returns>名前。</returns>
    private static IEnumerable<string> ChangedMacros(ImmutableDictionary<string, MacroDefinition> left, ImmutableDictionary<string, MacroDefinition> right)
    {
        static string Shape(MacroDefinition definition)
            => (definition.IsFunctionLike ? "(" + string.Join(",", definition.Parameters) + (definition.IsVariadic ? "..." : string.Empty) + ")" : string.Empty)
               + string.Join(" ", definition.Body.Select(t => t.Text));

        foreach ((string name, MacroDefinition definition) in left)
        {
            if (!right.TryGetValue(name, out MacroDefinition? other) || Shape(definition) != Shape(other))
            {
                yield return name;
            }
        }

        foreach (string name in right.Keys.Where(name => !left.ContainsKey(name)))
        {
            yield return name;
        }
    }

    /// <summary>コードブロックの文脈 (<see cref="IsRepeatedDeclaration"/> の 1)。同じなら、同じ宣言の検査の結果は同じである。</summary>
    /// <param name="program">コードブロック。</param>
    /// <returns>文脈を表す文字列。</returns>
    private static string ContextKey(AnalyzedProgram program)
    {
        HlslLanguageOptions hlsl = program.Tree.Hlsl();

        return string.Join(
            "\u0001",
            program.Unit.Target?.ToString() ?? string.Empty,
            program.Unit.AllowsExternalDefinitions ? "external" : string.Empty,
            string.Join(",", hlsl.Dialects.Select(d => d.ToString())),
            string.Join(",", hlsl.CompileTargets.Select(t =>
                $"{t.Platform}/{t.Dialect}/{t.IsUsable}/{string.Join("+", t.WhenAnySymbol)}/{string.Join("+", t.UnlessAnySymbol)}")),
            program.EnabledSymbols.IsDefault ? string.Empty : string.Join(",", program.EnabledSymbols),
            program.AnalyzedCondition.ToString(),
            string.Join(",", program.Variants.Symbols.Order(StringComparer.Ordinal)));
    }

    /// <summary>宣言を見分ける鍵。位置と、展開したトークンの並び。</summary>
    /// <param name="File">先頭のトークンのファイル。</param>
    /// <param name="Start">先頭のトークンの位置。</param>
    /// <param name="Count">トークンの数。</param>
    /// <param name="Hash">トークンの文字の並びのハッシュ。</param>
    private readonly record struct DeclarationKey(string File, int Start, int Count, ulong Hash);

    /// <summary>コードブロックの最上位の宣言の鍵を求める。同じ鍵が 2 つある宣言は、どちらも入れない。</summary>
    /// <param name="program">コードブロック。</param>
    /// <param name="cache">求めた鍵を覚える先。</param>
    /// <returns>鍵から宣言。</returns>
    private static Dictionary<DeclarationKey, DeclarationSyntax> KeysOf(
        AnalyzedProgram program,
        Dictionary<AnalyzedProgram, Dictionary<DeclarationKey, DeclarationSyntax>> cache)
    {
        if (cache.TryGetValue(program, out Dictionary<DeclarationKey, DeclarationSyntax>? known))
        {
            return known;
        }

        Dictionary<DeclarationKey, DeclarationSyntax> keys = [];
        HashSet<DeclarationKey> duplicated = [];

        foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
        {
            if (declaration.FirstToken is not { } first)
            {
                continue;
            }

            ulong hash = 14695981039346656037UL;
            int count = 0;

            foreach (ShaderSyntaxToken token in declaration.DescendantTokens())
            {
                hash = (hash ^ (ulong)(uint)StringComparer.Ordinal.GetHashCode(token.Text)) * 1099511628211UL;
                count++;
            }

            // マクロが同じ位置に同じ宣言を 2 度作ると、鍵では見分けられない。どちらも繰り返しにしない。
            DeclarationKey key = new(first.Source.FilePath ?? string.Empty, first.Span.Start, count, hash);

            if (!keys.TryAdd(key, declaration))
            {
                duplicated.Add(key);
            }
        }

        foreach (DeclarationKey key in duplicated)
        {
            keys.Remove(key);
        }

        cache[program] = keys;
        return keys;
    }

    /// <summary>
    /// 変わった名前を使う宣言を、たどれる限り集める。使う宣言が宣言する名前も、変わった名前に加える。
    /// </summary>
    /// <param name="declarations">コードブロックの最上位の宣言。</param>
    /// <param name="changed">変わった名前。</param>
    /// <returns>影響を受ける宣言。</returns>
    private static HashSet<DeclarationSyntax> Affected(ImmutableArray<DeclarationSyntax> declarations, HashSet<string> changed)
    {
        HashSet<DeclarationSyntax> affected = [];

        if (changed.Count == 0)
        {
            return affected;
        }

        // 名前から、それを使う宣言。
        Dictionary<string, List<DeclarationSyntax>> users = new(StringComparer.Ordinal);

        foreach (DeclarationSyntax declaration in declarations)
        {
            HashSet<string> names = new(StringComparer.Ordinal);

            foreach (ShaderSyntaxToken token in declaration.DescendantTokens())
            {
                if (token.Kind == ShaderSyntaxKind.IdentifierToken && names.Add(token.Text))
                {
                    if (!users.TryGetValue(token.Text, out List<DeclarationSyntax>? list))
                    {
                        list = [];
                        users[token.Text] = list;
                    }

                    list.Add(declaration);
                }
            }
        }

        Queue<string> pending = new(changed);
        HashSet<string> seen = new(changed, StringComparer.Ordinal);

        while (pending.TryDequeue(out string? name))
        {
            if (!users.TryGetValue(name, out List<DeclarationSyntax>? list))
            {
                continue;
            }

            foreach (DeclarationSyntax user in list)
            {
                if (!affected.Add(user))
                {
                    continue;
                }

                foreach (string declared in DeclaredNames(user))
                {
                    if (seen.Add(declared))
                    {
                        pending.Enqueue(declared);
                    }
                }
            }
        }

        return affected;
    }

    /// <summary>
    /// 最上位の宣言が外へ見せる名前を求める。分からない種類の宣言は、含む識別子をすべて返す (多めに見る)。
    /// </summary>
    /// <param name="declaration">最上位の宣言。</param>
    /// <returns>名前。</returns>
    private static IEnumerable<string> DeclaredNames(DeclarationSyntax declaration)
    {
        switch (declaration)
        {
            case FunctionDeclarationSyntax function:
                return [function.Name];

            case StructDeclarationSyntax structure:
                return [structure.Name, .. structure.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>().Select(v => v.Name)];

            case VariableDeclarationSyntax variable:
                return variable.Variables.Select(v => v.Name);

            case ConstantBufferDeclarationSyntax buffer:
                return
                [
                    .. buffer.NameToken is { } name ? [name.Text] : Array.Empty<string>(),
                    .. buffer.Members.SelectMany(DeclaredNames),
                ];

            case InterfaceBlockDeclarationSyntax block:
                return [block.Name, .. block.Members.SelectMany(DeclaredNames)];

            case EnumDeclarationSyntax enumeration:
                return DeclaredNamesOf(enumeration);

            default:
                return declaration.DescendantTokens()
                    .Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken)
                    .Select(t => t.Text)
                    .Distinct(StringComparer.Ordinal);
        }
    }

    /// <summary>ルールが検査する宣言の中で、バリアントの木で検査するノード (<see cref="IsCoveredByVariant"/>)。</summary>
    private HashSet<ShaderSyntaxNode>? _coveredNodes;

    /// <summary><see cref="_coveredNodes"/> を求めたかどうか。</summary>
    private bool _coveredNodesComputed;

    /// <summary><see cref="_coveredNodes"/> を求めるときの排他。</summary>
    private object? _coveredNodesLock;

    /// <summary>
    /// ルールが検査する宣言 (前のコードブロックの繰り返しも含む) の中で、バリアントの木で検査するノード。
    /// </summary>
    /// <remarks>
    /// <b>どのルールも同じノードについて同じ判定をするので、最初に 1 回だけ求める。</b>
    /// ルールごとに判定すると、ルールは並列に走るので、ノードの条件を覚える表 (<c>ConditionMap</c>) への書き込みが競合した。
    /// HDRP の AxF.shader で、CompileTargetAnalyzer の時間の 4 割がその待ちだった。
    /// </remarks>
    private HashSet<ShaderSyntaxNode> CoveredNodes
        => LazyInitializer.EnsureInitialized(ref _coveredNodes, ref _coveredNodesComputed, ref _coveredNodesLock, ComputeCoveredNodes)!;

    /// <summary><see cref="CoveredNodes"/> を求める。</summary>
    /// <returns>バリアントの木で検査するノード。</returns>
    /// <remarks>
    /// 木ごとに並列に求める。求めている間、ほかのルールもこの結果を待つ (HDRP の AxF.shader では、1 つのスレッドで 4 秒かかった)。
    /// ノードはどれか 1 つの木にだけ属するので、木ごとの結果を合わせればよい。
    /// </remarks>
    private HashSet<ShaderSyntaxNode> ComputeCoveredNodes()
    {
        HashSet<ShaderSyntaxNode> nodes = new(ReferenceEqualityComparer.Instance);

        if (SymbolVariants.IsEmpty)
        {
            return nodes;
        }

        AnalyzedProgram[] programs = [.. Programs.Concat(SymbolVariants)];
        List<ShaderSyntaxNode>[] found = new List<ShaderSyntaxNode>[programs.Length];

        Parallel.For(0, programs.Length, i => found[i] = FindCoveredNodes(programs[i]));

        foreach (List<ShaderSyntaxNode> list in found)
        {
            nodes.UnionWith(list);
        }

        return nodes;
    }

    /// <summary>1 つの木の中で、バリアントの木で検査するノードを集める (<see cref="ComputeCoveredNodes"/>)。</summary>
    /// <param name="program">木。</param>
    /// <returns>ノード。</returns>
    private List<ShaderSyntaxNode> FindCoveredNodes(AnalyzedProgram program)
    {
        List<ShaderSyntaxNode> nodes = [];
        Dictionary<(SymbolCondition, AnalyzedProgram), bool> cache = [];

        foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
        {
            if (!IsReportable(declaration))
            {
                continue;
            }

            if (IsCoveredByVariant(declaration, program, cache))
            {
                // 宣言ごと渡らない (EnumerateRuleDeclarations)。中は見なくてよい。
                nodes.Add(declaration);
                continue;
            }

            foreach (SyntaxNode node in declaration.DescendantNodesAndSelf())
            {
                if (node is ShaderSyntaxNode hlsl && IsCoveredByVariant(hlsl, program, cache))
                {
                    nodes.Add(hlsl);
                }
            }
        }

        return nodes;
    }

    /// <summary>
    /// ノードが、その木では有効にしていないシンボルを要し、そのシンボルを有効にしたバリアントがあるかを判定する。
    /// </summary>
    /// <param name="node">対象のノード。</param>
    /// <param name="program">そのノードが属する木。</param>
    /// <param name="cache">条件と木ごとの判定結果。同じ分岐のノードは同じ条件を持つ。</param>
    /// <returns>
    /// 存在する条件が、同じコードブロックの別のバリアントの有効にしたシンボルをすべて含み、
    /// その中にこの木で有効にしていないシンボルがあれば <see langword="true"/>。
    /// 条件が分からないノードは <see langword="false"/>。
    /// </returns>
    /// <remarks>
    /// <para>
    /// そのバリアントの木は、残りのシンボルを無効にした構成である。
    /// 条件に含まれるほかのシンボルの分岐は、既定の木と同じ領域を並べてあるので、その木にも載っている。
    /// </para>
    /// <para>
    /// <b>バリアントの木にも同じことが言える。</b>
    /// <c>LOW_RESOLUTION</c> のバリアントの木も <c>#ifdef ENABLE_ALPHA</c> の分岐を並べていて、
    /// その中身は <c>ENABLE_ALPHA</c> を無効にした構成の型で展開してある。
    /// 両方を有効にした構成は作っていないので、その組み合わせでは検査しない。
    /// </para>
    /// </remarks>
    private bool IsCoveredByVariant(ShaderSyntaxNode node, AnalyzedProgram program, Dictionary<(SymbolCondition, AnalyzedProgram), bool> cache)
    {
        if (SymbolVariants.IsEmpty)
        {
            return false;
        }

        Conditional.ConditionMap map = GetConditionMap();
        SymbolCondition condition = map.GetCondition(node);

        if (condition.IsAlways || condition.IsUnknown)
        {
            return false;
        }

        if (!cache.TryGetValue((condition, program), out bool covered))
        {
            ImmutableArray<string> enabled = program.EnabledSymbols.IsDefault ? [] : program.EnabledSymbols;

            covered = SymbolVariants.Any(variant =>
                variant.CodeSpan.Start == program.CodeSpan.Start
                && string.Equals(variant.KernelName, program.KernelName, StringComparison.Ordinal)
                && (variant.IsPacked
                    ? IsCoveredByPacked(variant, enabled, condition, map)
                    : variant.EnabledSymbols.Any(symbol => !enabled.Contains(symbol))
                      && variant.EnabledSymbols.All(symbol => !map.IsPossible(condition.And(SymbolCondition.Symbol(symbol, false))))));

            cache[(condition, program)] = covered;
        }

        return covered;
    }

    /// <summary>
    /// キーワードをまとめて有効にしたバリアントの木に、そのノードがその構成の文脈で載っているかを判定する。
    /// </summary>
    /// <param name="variant">まとめた構成のバリアント。</param>
    /// <param name="enabled">ノードが属する木で有効にしたシンボル。</param>
    /// <param name="condition">ノードの存在する条件。</param>
    /// <param name="map">条件の索引。</param>
    /// <returns>載っていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// まとめた構成の違いは、どれか 1 つのキーワードのものである。
    /// ノードがそのうちの 1 つ (この木では有効にしていないもの) を要し、ほかのどれとも両立するなら、その木に載っている。
    /// </remarks>
    private static bool IsCoveredByPacked(
        AnalyzedProgram variant,
        ImmutableArray<string> enabled,
        SymbolCondition condition,
        Conditional.ConditionMap map)
        => variant.EnabledSymbols.Any(symbol => !enabled.Contains(symbol)
                                                && !map.IsPossible(condition.And(SymbolCondition.Symbol(symbol, false))))
           && variant.EnabledSymbols.All(symbol => map.IsPossible(condition.And(SymbolCondition.Symbol(symbol))));

    /// <summary>
    /// ルールが検査するノードを、それが属する構成とともに列挙する。
    /// </summary>
    /// <returns><see cref="EnumerateRuleDeclarations()"/> の宣言と、その中のノード。</returns>
    /// <remarks>
    /// 宣言の中にあってこのファイル由来でないノード (ヘッダのマクロが作った部分) も含まれる。
    /// 報告の直前に位置を確かめるルールは、その判定を省いてはならない。
    /// </remarks>
    public IEnumerable<(ShaderSyntaxNode Node, AnalyzedProgram Program)> EnumerateRuleNodes()
        => EnumerateRuleNodes(includeRepeated: false);

    /// <summary>規則が検査するノードを列挙する。前のコードブロックの繰り返しも返すかを選べる。</summary>
    /// <param name="includeRepeated">繰り返しの宣言 (<see cref="IsRepeatedDeclaration"/>) の中も返すか。</param>
    /// <returns>ノードと、それを含むコードブロック。</returns>
    /// <remarks><see cref="EnumerateRuleNodes()"/> を見ること。</remarks>
    public IEnumerable<(ShaderSyntaxNode Node, AnalyzedProgram Program)> EnumerateRuleNodes(bool includeRepeated)
    {
        HashSet<ShaderSyntaxNode> covered = CoveredNodes;

        foreach ((DeclarationSyntax declaration, AnalyzedProgram program) in EnumerateRuleDeclarations(includeRepeated))
        {
            foreach (SyntaxNode node in declaration.DescendantNodesAndSelf())
            {
                // バリアントの構成でしか存在しない分岐は、そのバリアントの木で渡る (EnumerateRuleDeclarations)。
                if (node is ShaderSyntaxNode hlsl && !covered.Contains(hlsl))
                {
                    yield return (hlsl, program);
                }
            }
        }
    }

    /// <summary>
    /// ノードが存在する条件を、それが属する構成を踏まえて求める。
    /// </summary>
    /// <param name="node">対象のノード。</param>
    /// <param name="program">そのノードが属するコードブロック。</param>
    /// <returns>存在する条件。追えなかった場合は <see cref="SymbolCondition.Unknown"/>。</returns>
    /// <remarks>
    /// <b>バリアントの木の中で「条件が付いていない」は「どの構成でも」を意味しない。</b>
    /// そのシンボルを有効にした構成の中での話である。
    /// 出現条件に、その木を解析した構成 (<see cref="AnalyzedProgram.AnalyzedCondition"/>) を掛け合わせる。
    /// </remarks>
    public SymbolCondition GetEffectiveCondition(ShaderSyntaxNode node, AnalyzedProgram program)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(program);

        return GetConditionMap().GetCondition(node).And(program.AnalyzedCondition);
    }

    /// <summary>
    /// その木が実際に表す構成のうち、木の中の出現条件では表されない部分を返す。
    /// </summary>
    /// <param name="program">木。</param>
    /// <returns>
    /// その木を解析した構成 (<see cref="AnalyzedProgram.AnalyzedCondition"/>) に、
    /// 同じコードブロックでバリアントになったシンボルと調べきれなかったシンボルのうち、
    /// その木で有効にしていないものを無効として掛け合わせた条件。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b><see cref="AnalyzedProgram.AnalyzedCondition"/> は、有効にしたシンボルしか表さない。</b>
    /// 既定の木は「常に」だが、実際にはバリアントになったシンボルをどれも無効にした構成である。
    /// <c>_A</c> のバリアントの木も、<c>_B</c> は無効にしている。
    /// そのまま使うと、どの木も解析していない組み合わせ (<c>_A &amp;&amp; _B</c>) についてまで結論を出してしまう。
    /// 複数の木の結果を条件で突き合わせるルールは、ノードの出現条件にこれを掛けて使うこと。
    /// </para>
    /// <para>
    /// 両方の分岐を 1 本の木に並べたシンボルは掛けない。並べた木はその両方の構成を表している。
    /// </para>
    /// <para>
    /// <b>値を持つシンボルの値は、単位ごとに違うことがある。</b>
    /// その木の単位に無い値の条件 (ほかの単位にだけある値) は、成り立たないとして掛ける。
    /// 掛けないと、値が 0 から 3 の単位の木を、ほかの単位にだけある 4 の構成についても見ていることになり、
    /// その単位では読まない <c>#else</c> (4 のときの宣言) が無いと報告していた
    /// (Unreal の <c>SSRTReflections.usf</c> で CF0310。ステンシルの単位の <c>SSR_QUALITY</c> は 0 から 3)。
    /// </para>
    /// <para>
    /// <b>その単位で値を持たない名前は、その木のマクロの値で決まっている。</b>
    /// ほかの単位がパーミュテーションにしている名前を、ヘッダが <c>#ifndef</c> で既定の値に定義していれば、その値の条件だけが成り立つ。
    /// 定義されていなければ、条件式と同じく 0 と読む。整数でない定義なら決めない。
    /// 決めないと、その木の宣言をほかの値の構成でも見ていることになり、ほかの値の分岐の宣言が無いと報告していた
    /// (Unreal の <c>DistanceFieldLightingShared.ush</c> の <c>OFFSET_DATA_STRUCT</c> で CF0310)。
    /// </para>
    /// </remarks>
    public SymbolCondition GetTreeConfiguration(AnalyzedProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);

        _treeConfigurations ??= [];

        if (_treeConfigurations.TryGetValue(program, out SymbolCondition cached))
        {
            return cached;
        }

        ImmutableArray<string> enabled = program.EnabledSymbols.IsDefault ? [] : program.EnabledSymbols;
        SymbolCondition condition = program.AnalyzedCondition;

        IEnumerable<string> others = SymbolVariants
            .Where(v => v.BlockKey == program.BlockKey && !v.EnabledSymbols.IsDefault)
            .SelectMany(v => v.EnabledSymbols)
            .Concat(UnexploredSymbols)
            .Concat(ErrorConfigurations.Where(e => e.BlockKey == program.BlockKey && !e.IsBaseline && e.BranchCondition is null).SelectMany(e => e.EnabledSymbols))
            .Where(s => !enabled.Contains(s))
            .Distinct(StringComparer.Ordinal);

        foreach (string symbol in others)
        {
            // 構成を固定した解析の木は、固定したシンボルを定義した構成である。それを無効とすると、
            // 必ずどれかが有効な組 (multi_compile MODE_A MODE_B) と矛盾し、その木の報告がすべて消えていた。
            bool defined = IsFixedSymbolConfiguration && program.Tree.PreprocessResult.Macros.ContainsKey(symbol);
            condition = condition.And(SymbolCondition.Symbol(symbol, isDefined: defined));
        }

        ImmutableDictionary<string, ImmutableArray<int>> own = program.Variants.ValueSymbols;

        foreach (string atom in AllValueAtoms)
        {
            if (!VariantValues.TryParseAtom(atom, out string? name, out int value))
            {
                continue;
            }

            if (own.TryGetValue(name, out ImmutableArray<int> values))
            {
                if (!values.Contains(value))
                {
                    condition = condition.And(SymbolCondition.Symbol(atom, isDefined: false));
                }
            }
            else if (MacroValue(program, name) is { } fixedValue)
            {
                condition = condition.And(SymbolCondition.Symbol(atom, isDefined: fixedValue == value));
            }
        }

        _treeConfigurations[program] = condition;
        return condition;
    }

    /// <summary>その木の構成として、条件の成り立つ構成がありうるかを判定する。</summary>
    /// <param name="program">木。</param>
    /// <param name="condition">条件。</param>
    /// <returns>ありうるなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 索引の制約 (<see cref="Conditional.ConditionMap.IsPossible"/>) に加えて、その木の単位の制約でも確かめる。
    /// </para>
    /// <para>
    /// <b>索引の制約は、どの単位でも成り立つものだけである。</b>
    /// 単位ごとに違う制約 (Unreal のクラスで、同時にはコンパイルされないパーミュテーションの値の組) は入っていない。
    /// それを使わないと、その単位では実在しない組み合わせで宣言が無いと報告していた
    /// (Unreal の SingleLayerWaterComposite.usf の GENERATE_FROXELS と USE_WATER_PRE_PASS_STENCIL)。
    /// </para>
    /// </remarks>
    public bool IsPossibleIn(AnalyzedProgram program, SymbolCondition condition)
    {
        ArgumentNullException.ThrowIfNull(program);

        // #error に到達する構成はコンパイルされない。その構成についての結論は出さない。
        if (!ErrorConfigurations.IsEmpty && CompilableCondition(program.BlockKey) is { IsAlways: false } compilable)
        {
            condition = condition.And(compilable);
        }

        return GetConditionMap().IsPossible(condition) && program.Variants.Constraints.IsPossible(condition);
    }

    /// <summary>コードブロックの、<c>#error</c> に到達しない構成の条件。</summary>
    private SymbolCondition CompilableCondition((int Start, string? Kernel) block)
    {
        _compilableConditions ??= [];

        lock (_compilableConditions)
        {
            if (_compilableConditions.TryGetValue(block, out SymbolCondition cached))
            {
                return cached;
            }
        }

        SymbolCondition compilable = SymbolCondition.Always;

        // 既定の木そのものが #error に到達したもの (どの分岐でもなく、木の構成全体) は除かない。
        // 解析のマクロの状態が実際と違うためのことが多く (CF0104)、除くとその木のどの検査も止まる。
        // 本当に値を返さない関数を報告しなくなっていた (別の関数の #else / #error に到達する木の CF0501)。
        foreach (ErrorConfiguration configuration in ErrorConfigurations.Where(e => e.BlockKey == block
                                                                                 && !(e.IsBaseline && e.BranchCondition is null)))
        {
            if (GetErrorConfigurationCondition(configuration) is { IsUnknown: false } excluded)
            {
                compilable = compilable.And(excluded.Negate());
            }
        }

        lock (_compilableConditions)
        {
            _compilableConditions[block] = compilable;
        }

        return compilable;
    }

    /// <summary>その木を展開し終えたときのマクロの、整数としての値。</summary>
    /// <param name="program">木。</param>
    /// <param name="name">マクロの名前。</param>
    /// <returns>値。定義されていなければ 0。整数のリテラル (括弧で囲んだものも) でなければ <see langword="null"/>。</returns>
    private static int? MacroValue(AnalyzedProgram program, string name)
    {
        if (!program.Tree.PreprocessResult.Macros.TryGetValue(name, out MacroDefinition? macro))
        {
            return 0;
        }

        ImmutableArray<ShaderSyntaxToken> body = macro.Body;

        if (body is [{ Kind: ShaderSyntaxKind.OpenParenToken }, var inner, { Kind: ShaderSyntaxKind.CloseParenToken }])
        {
            body = [inner];
        }

        return !macro.IsFunctionLike
               && body is [{ Kind: ShaderSyntaxKind.NumericLiteralToken } literal]
               && int.TryParse(literal.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value)
            ? value
            : null;
    }

    /// <summary>どれかの木の構成の空間にある、値の条件。</summary>
    private ImmutableArray<string> AllValueAtoms
        => _allValueAtoms ??=
        [
            .. Programs.Concat(SymbolVariants)
                .SelectMany(p => p.Variants.Symbols)
                .Where(symbol => VariantValues.TryParseAtom(symbol, out _, out _))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];

    private ImmutableArray<string>? _allValueAtoms;

    /// <summary><see cref="GetTreeConfiguration"/> の結果。</summary>
    private Dictionary<AnalyzedProgram, SymbolCondition>? _treeConfigurations;

    /// <summary><see cref="TryEnumerateConfigurations"/> が組み合わせを試すシンボルの上限。</summary>
    /// <remarks>組み合わせは 2 のこの数乗になる。超えたら数えずに見送る。</remarks>
    public const int MaxConfigurationSymbols = 12;

    /// <summary>
    /// ノードの出現条件に現れるシンボルの、実在する組み合わせを列挙する。
    /// </summary>
    /// <param name="nodes">対象のノード。どれも <paramref name="program"/> の木のもの (か、その木へ足したもの)。</param>
    /// <param name="program">ノードが属するコードブロック。その木を解析した構成に合う組み合わせだけを返す。</param>
    /// <param name="configurations">組み合わせごとの、存在するノード。</param>
    /// <returns>
    /// 列挙できれば <see langword="true"/>。条件が分からないノードがある場合と、
    /// シンボルが <see cref="MaxConfigurationSymbols"/> を超える場合は <see langword="false"/>。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>ノードを数えたり合計したりするルールは、これで構成ごとに数える。</b>
    /// 両方の分岐を並べた木には、同時には存在しないノードが並んでいる。木のノードをそのまま数えると、
    /// どの構成でも起きない数を報告する。構成ごとに数えた最大を上限と比べる。
    /// </para>
    /// <para>
    /// 同じ <c>#pragma</c> 行のシンボルを同時に有効にする組み合わせなど、実在しないものは含めない
    /// (<see cref="Conditional.ConditionMap.IsPossible"/>)。条件の付いたノードが無ければ、組み合わせは 1 つである。
    /// </para>
    /// <para>
    /// 列挙できないときに数えずに済ませるのは、分からないことを誤りにしないためである。
    /// </para>
    /// </remarks>
    public bool TryEnumerateConfigurations(
        IEnumerable<ShaderSyntaxNode> nodes,
        AnalyzedProgram program,
        out ImmutableArray<Conditional.NodeConfiguration> configurations)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(program);

        configurations = [];

        List<(ShaderSyntaxNode Node, SymbolCondition Condition)> conditioned = [];
        SortedSet<string> symbols = new(StringComparer.Ordinal);

        foreach (ShaderSyntaxNode node in nodes)
        {
            SymbolCondition condition = GetEffectiveCondition(node, program);

            if (condition.IsUnknown)
            {
                return false;
            }

            conditioned.Add((node, condition));
            symbols.UnionWith(condition.EnumerateSymbols());
        }

        symbols.UnionWith(program.AnalyzedCondition.EnumerateSymbols());

        if (symbols.Count > MaxConfigurationSymbols)
        {
            return false;
        }

        Conditional.ConditionMap map = GetConditionMap();
        string[] ordered = [.. symbols];
        ImmutableArray<Conditional.NodeConfiguration>.Builder builder =
            ImmutableArray.CreateBuilder<Conditional.NodeConfiguration>();

        // 同じ名前の値のシンボル (QUALITY==1 と QUALITY==2) は、同時には成り立たない。2 つ以上を有効にする組み合わせは試さない。
        // 試すと、組み合わせごとに論理積を作って成り立つかを判定することになる。Unreal の頂点ファクトリ (20 の値) を 1 本の木に並べると、
        // 値のシンボルだけで組み合わせが数千になり、値を返さない経路の検査 (CF0501) の時間の大半を占めていた。
        int[] exclusiveMasks =
        [
            .. ordered
                .Select((symbol, index) => (Name: VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : null, Bit: 1 << index))
                .Where(atom => atom.Name is not null)
                .GroupBy(atom => atom.Name, StringComparer.Ordinal)
                .Where(group => group.Skip(1).Any())
                .Select(group => group.Aggregate(0, (mask, atom) => mask | atom.Bit)),
        ];

        for (int mask = 0; mask < 1 << ordered.Length; mask++)
        {
            if (EnablesTwoValues(mask))
            {
                continue;
            }

            HashSet<string> enabled = new(StringComparer.Ordinal);
            SymbolCondition assignment = SymbolCondition.Always;

            for (int i = 0; i < ordered.Length; i++)
            {
                bool on = (mask & (1 << i)) != 0;

                if (on)
                {
                    enabled.Add(ordered[i]);
                }

                assignment = assignment.And(SymbolCondition.Symbol(ordered[i], on));
            }

            // 判定の処理は構成ごとに 1 度だけ作る。ノードごとにメソッドグループを渡すと、そのたびに確保する。
            Func<string, bool> isEnabled = enabled.Contains;

            if (!map.IsPossible(assignment) || !program.AnalyzedCondition.IsSatisfiedBy(isEnabled))
            {
                continue;
            }

            HashSet<ShaderSyntaxNode> present = [];

            foreach ((ShaderSyntaxNode node, SymbolCondition condition) in conditioned)
            {
                if (condition.IsSatisfiedBy(isEnabled))
                {
                    present.Add(node);
                }
            }

            builder.Add(new Conditional.NodeConfiguration([.. enabled], present));
        }

        configurations = builder.ToImmutable();
        return true;

        bool EnablesTwoValues(int mask)
        {
            foreach (int values in exclusiveMasks)
            {
                if (System.Numerics.BitOperations.PopCount((uint)(mask & values)) > 1)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// このファイルに書かれたコードのノードだけを、1 本の木として列挙する。
    /// </summary>
    /// <param name="program">対象のコードブロック。</param>
    /// <returns>このファイルに書かれた宣言と、その中のノード。突き合わせで足したノードも含む。</returns>
    /// <remarks>
    /// <para>
    /// <b>ルールが検査のために歩くなら <see cref="EnumerateRuleNodes()"/> を使う。</b>
    /// こちらはバリアントにしか無いノードを既定の木の子として返すので、
    /// そのノードの属さない構成の文脈で渡すことになる。1 本の木として見せる用途に向く。
    /// </para>
    /// <para>
    /// 展開後の木の大半は取り込んだヘッダのコードであり、
    /// そこを歩いても報告する場所は 1 つも見つからない。
    /// Unity 同梱の 109 件では展開後のトークンが 1,428 万個あり、
    /// **ルールの実行時間が全体の 7 割**を占めていた。
    /// </para>
    /// <para>
    /// <b>ノードごとに <see cref="IsWrittenHere(ShaderSyntaxNode)"/> を呼ぶより速い。</b>
    /// あの判定は最初のトークンを取り出すために列挙子を作る。
    /// 数百万ノードで呼ぶと、判定そのものが費用になる。
    /// 宣言の単位で 1 度だけ判定すれば、中のノードは見るまでもない。
    /// </para>
    /// <para>
    /// 宣言の中にあってこのファイル由来でないノード (ヘッダのマクロが作った部分) も
    /// 含まれる。**報告の直前に位置を確かめるルールは、その判定を省いてはならない。**
    /// </para>
    /// </remarks>
    public IEnumerable<SyntaxNode> EnumerateOwnNodes(AnalyzedProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);

        ConditionMap conditions = GetConditionMap();

        // バリアントの木にしか無い宣言 (マクロの定義を #ifdef で切り替えている場合など) は、
        // 木のルートに足すものとして記録されている。
        foreach (SyntaxNode node in EnumerateInserted(conditions, program.Tree.Root))
        {
            yield return node;
        }

        foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
        {
            // このファイルが書いたマクロが作った宣言も歩く。本体は利用者が直せる。
            if (!IsReportable(declaration))
            {
                continue;
            }

            foreach (SyntaxNode node in declaration.DescendantNodesAndSelf())
            {
                yield return node;

                // バリアントの木にしか無いノードも、1 本の木に足したものとして歩く。
                // 歩かないと、その中のコードだけ検査されない。
                if (node is not ShaderSyntaxNode hlsl)
                {
                    continue;
                }

                foreach (SyntaxNode inserted in EnumerateInserted(conditions, hlsl))
                {
                    yield return inserted;
                }
            }
        }
    }

    /// <summary>
    /// そのノードの子として足すノードを、中身ごと列挙する。
    /// </summary>
    /// <param name="conditions">ノードの出現条件。</param>
    /// <param name="node">足し先のノード。</param>
    /// <returns>足すノードとその中のノード。</returns>
    /// <remarks>
    /// このファイルが書いたものだけを返す。
    /// 取り込んだヘッダの中身は、バリアントの側にしか無くても利用者に直しようがない。
    /// </remarks>
    private IEnumerable<SyntaxNode> EnumerateInserted(ConditionMap conditions, ShaderSyntaxNode node)
    {
        foreach (ConditionalNode inserted in conditions.GetInsertedChildren(node))
        {
            if (!IsReportable(inserted.Node))
            {
                continue;
            }

            foreach (SyntaxNode child in inserted.Node.DescendantNodesAndSelf())
            {
                yield return child;
            }
        }
    }


    /// <summary>
    /// このモデルを添えた解析単位を作る。
    /// </summary>
    /// <returns>アナライザに渡せる解析単位。</returns>
    /// <remarks>
    /// <b>セマンティックモデルから解析単位を作る経路はここに一本化する。</b>
    /// ShaderLab の構文診断と埋め込み HLSL の診断は、どちらもアナライザに属さない
    /// 解析基盤の報告である。呼び出し側がその都度組み立てると、
    /// 片方を渡し忘れた経路で「解析はしているのに報告されない指摘」が生まれる。
    /// </remarks>
    public AnalysisTarget CreateAnalysisTarget()
        => new AnalysisTarget(
                Text,
                Source.Root,
                [
                    .. Source.Diagnostics,
                    .. ReportableHlslDiagnostics,
                ])
            .WithModel(this);

    /// <summary>
    /// 展開時に定義されていた関数形式マクロの名前を集める。
    /// </summary>
    /// <param name="programs">解析済みのコードブロック。</param>
    /// <returns>関数形式マクロの名前。</returns>
    /// <remarks>ブロックごとに定義が異なりうるため、すべてのブロック分を合わせる。</remarks>
    private static FrozenSet<string> BuildFunctionLikeMacroNames(ImmutableArray<AnalyzedProgram> programs)
    {
        HashSet<string> names = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram program in programs)
        {
            foreach ((string name, MacroDefinition macro) in program.Tree.PreprocessResult.Macros)
            {
                if (macro.IsFunctionLike)
                {
                    names.Add(name);
                }
            }
        }

        return names.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// 埋め込みコードの診断から、報告してよいものを選び出す。
    /// </summary>
    /// <param name="programs">解析済みのコードブロック。</param>
    /// <returns>元のファイルを指すよう付け替えた、重複の無い診断。</returns>
    /// <remarks>選別の理由は <see cref="ReportableHlslDiagnostics"/> を参照。</remarks>
    private ImmutableArray<Diagnostic> BuildReportableHlslDiagnostics(ImmutableArray<AnalyzedProgram> programs)
    {
        ImmutableArray<Diagnostic>.Builder reportable = ImmutableArray.CreateBuilder<Diagnostic>();
        HashSet<(string Id, string FilePath, TextSpan Span, string Message)> seen = [];

        foreach (AnalyzedProgram program in programs)
        {
            foreach (Diagnostic diagnostic in program.Diagnostics)
            {
                Location location = diagnostic.Location;
                bool own = string.Equals(location.FilePath, Text.FilePath, StringComparison.Ordinal);

                if (!own && !IsUserFile(location.FilePath))
                {
                    continue;
                }

                // マスクした複製は元のファイルと同じパス・同じ長さを持つ。
                // 長さの確認は、その前提が崩れたときに範囲外の位置を作らないための歯止めである。
                if (own && location.Span.End > Text.Length)
                {
                    continue;
                }

                if (!seen.Add((diagnostic.Id, location.FilePath, location.Span, diagnostic.GetMessage())))
                {
                    continue;
                }

                // 利用者のヘッダの指摘は、取り込んだヘッダのテキストをそのまま指している。
                reportable.Add(own ? diagnostic.WithLocation(Location.Create(Text, location.Span)) : diagnostic);
            }
        }

        return reportable.ToImmutable();
    }

    /// <summary>
    /// 名前が uniform として宣言された回数を返す。
    /// </summary>
    /// <param name="name">調べる名前。</param>
    /// <returns>宣言の数。既定の構成とバリアントのすべての木で数えた合計。</returns>
    /// <remarks>
    /// 同じ共通コード片が複数の Pass へ差し込まれると、宣言も Pass の数だけ増える。
    /// 「宣言だけで使われていない」を判定するときは、出現の数とこの数を比べる。
    /// </remarks>
    public int CountUniformDeclarations(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _declarationCounts.GetValueOrDefault(name);
    }

    /// <summary>
    /// 環境が切り出したコンパイル単位から、セマンティックモデルを作る。
    /// </summary>
    /// <param name="text">解析対象のソーステキスト。</param>
    /// <param name="units">解析するコンパイル単位。環境が作る。</param>
    /// <param name="codeText">
    /// 利用者が書いた HLSL だけを残したテキスト。元のファイルと同じ長さ・同じ行構成を持つ。
    /// HLSL だけのファイルなら <paramref name="text"/> そのもの。
    /// </param>
    /// <param name="environment">環境。構成の空間の読み方と、単位ごとの設定を与える。</param>
    /// <param name="source">環境が解析したファイルそのものの情報。</param>
    /// <param name="options">実行時設定。</param>
    /// <returns>構築されたセマンティックモデル。</returns>
    /// <remarks>
    /// <para>
    /// <b>環境ごとの作り方 (Unity なら <c>UnityCompilation</c>) は、これを呼ぶ。</b>
    /// 独自エンジンの環境も、単位を切り出してこれを呼べばよい。
    /// </para>
    /// <para>
    /// <b>このメソッドは入力がどれだけ壊れていても例外を投げない。</b>
    /// </para>
    /// </remarks>
    public static ShaderCompilation Create(
        SourceText text,
        ImmutableArray<Environments.ShaderCompilationUnit> units,
        SourceText codeText,
        Environments.IShaderEnvironment environment,
        Environments.ShaderSourceInfo source,
        SemanticsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(codeText);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(source);

        return ShaderCompilationBuilder.Build(text, units, codeText, options, environment, source);
    }
}
