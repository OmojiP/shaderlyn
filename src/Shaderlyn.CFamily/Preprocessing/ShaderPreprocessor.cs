using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// HLSL のプリプロセッサ。指令を解釈し、マクロを展開し、include を取り込む。
/// </summary>
/// <remarks>
/// <para>
/// <b>これが無いと実用的な Unity シェーダーは 1 つも解析できない。</b>
/// URP のシェーダーは <c>TEXTURE2D(_BaseMap)</c> や <c>CBUFFER_START(UnityPerMaterial)</c> のような
/// 関数形式マクロに依存しており、展開しなければ構文として成立しないためである。
/// </para>
/// <para>
/// 実装はトークンソースのスタックを中心に据えている。
/// ファイルの取り込みもマクロの展開も「新しいトークン列をスタックへ積む」操作として表現され、
/// 積まれた列を読み終えたら 1 つ外側へ戻る。
/// 指令の解釈をファイル由来のトークンに限定できるのがこの構成の要点で、
/// マクロ展開の結果に現れた <c>#</c> を指令と誤認しない。
/// </para>
/// <para>
/// <b>このクラスは入力がどれだけ壊れていても例外を投げない。</b>
/// 未終端の条件分岐も、循環 include も、解決できないマクロも診断として報告し、
/// 可能な限り処理を継続する。
/// </para>
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    private readonly PreprocessorOptions _options;
    private readonly ImmutableArray<Diagnostic>.Builder _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
    private readonly ImmutableArray<PragmaDirective>.Builder _pragmas = ImmutableArray.CreateBuilder<PragmaDirective>();

    /// <summary>展開の順番とともに覚える指令 (GLSL の <c>#version</c> と <c>#extension</c>)。</summary>
    private readonly ImmutableArray<RecordedDirective>.Builder _recordedDirectives = ImmutableArray.CreateBuilder<RecordedDirective>();

    /// <summary>条件式で評価した、定義されていないマクロ (GLSL ES)。</summary>
    private readonly ImmutableArray<UndefinedConditionIdentifier>.Builder _undefinedConditionIdentifiers = ImmutableArray.CreateBuilder<UndefinedConditionIdentifier>();

    /// <summary>条件で参照された名前。シンボルの検査に使う。</summary>
    private readonly List<ShaderSyntaxToken> _conditionalIdentifiers = [];
    private readonly ImmutableArray<ShaderSyntaxToken>.Builder _output = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

    private readonly TrackedTable<MacroDefinition> _macros = new();

    /// <summary>本体での位置を付けたマクロの本体。展開のたびに作り直さないために覚える。</summary>
    private readonly Dictionary<MacroDefinition, ImmutableArray<ShaderSyntaxToken>> _markedBodies = [];

    /// <summary>
    /// マクロ表の内容を表すハッシュ。定義を足し引きするたびに差分で更新する。
    /// </summary>
    /// <remarks>
    /// <b>取り込みの展開結果を使い回してよいかの鍵である (<see cref="IncludeCache"/>)。</b>
    /// 1 つの定義の追加・削除を排他的論理和で足し引きするので、
    /// 表がどれだけ大きくても更新も比較も定数時間で済む。
    /// </remarks>
    private ulong _macroTableHash;

    /// <summary>マクロ 1 つ分のハッシュ。<see cref="_macros"/> と同じ名前を持つ。</summary>
    /// <remarks>
    /// 読んだ名前で展開結果を照合するたびに本体を数え直すと、照合が本体の長さに比例して高くつく。
    /// </remarks>
    private readonly Dictionary<string, ulong> _macroHashes = new(StringComparer.Ordinal);

    /// <summary>
    /// 条件の中で定義されたマクロの名前。
    /// </summary>
    /// <remarks>
    /// <b>この名前は、構成が変われば別のものになりうる。</b>
    /// URP の <c>SAMPLE_GI</c> は 8 通りに定義され、引数の数まで違う。
    /// こういう名前を呼んでいる領域は、両方の分岐を並べられない
    /// (<see cref="ChooseKeptCondition(SymbolCondition?, ShaderSyntaxToken, int?)"/>)。
    /// </remarks>
    private readonly TrackedNameSet _conditionallyDefinedMacros = new();

    /// <summary>
    /// <see cref="_conditionallyDefinedMacros"/> の中身のハッシュ。取り込みの展開結果を使い回す鍵に入れる。
    /// </summary>
    /// <remarks>
    /// 同じマクロ表でも、どのマクロが構成によって変わるかが違えば、並べる分岐が変わる。
    /// </remarks>
    private ulong _conditionallyDefinedHash;

    /// <summary>
    /// <see cref="_conditionallyDefinedMacros"/> のうち、並べなかった領域の中だけで定義・削除した名前と、その領域の条件が見ているシンボル。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>並べなかった領域は、木ごとにどれか 1 つの分岐を選ぶ。その中だけで定義したマクロは、木の中では 1 通りに決まっている。</b>
    /// 呼ぶ側の領域を並べても、条件にそのシンボルが現れなければ、どちらの分岐の展開もその木の定義で正しい
    /// (<see cref="IsDecidedByUnmergedRegions"/>)。
    /// </para>
    /// <para>
    /// 並べた分岐の中の定義、本体が構成で変わる名前を参照する定義、どのキーワードで変わるのか分からない領域の中の定義が 1 つでもあれば、ここから外す。
    /// </para>
    /// </remarks>
    private readonly Dictionary<string, ImmutableHashSet<string>> _unmergedDefinitionSymbols = new(StringComparer.Ordinal);

    /// <summary>
    /// マクロの名前と、そのマクロを定義・削除した位置を囲む、構成で変わる条件のうち並べなかった領域の条件のシンボル。
    /// どのキーワードで変わるのか分からない領域があれば <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ヘッダの定義の記録 (<see cref="_headerDefinitions"/>) の条件は、並べた分岐の条件だけで書く。</b>
    /// 並べなかった領域で選んだ定義は、記録の上ではどの構成でも同じ定義に見える。
    /// 記録から「その条件の下で定義が 1 つに決まる」と判断するときは、ここにあるシンボルが条件に現れないことも確認する
    /// (<see cref="DependsOnUnmergedChoice"/>)。
    /// </para>
    /// <para>
    /// <see cref="_unmergedDefinitionSymbols"/> と違い、並べた分岐の中の定義があっても残す。
    /// </para>
    /// </remarks>
    private readonly Dictionary<string, ImmutableHashSet<string>?> _unmergedChoiceSymbols = new(StringComparer.Ordinal);
    private readonly List<TokenSource> _sources = [];
    private readonly List<ConditionalState> _conditionals = [];

    /// <summary>到達した、読んでいる <c>#error</c> の位置 (<see cref="NoteErrorDirective"/>)。</summary>
    private readonly List<Location> _reachedErrorDirectives = [];

    /// <summary>並べた分岐の中で到達した <c>#error</c> の位置と、その分岐の条件 (<see cref="NoteErrorDirective"/>)。</summary>
    private readonly List<KeyValuePair<Location, SymbolCondition>> _conditionalErrorDirectives = [];
    private readonly HashSet<string> _activeIncludePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _resolvedIncludes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _unresolvedIncludes = new(StringComparer.Ordinal);

    /// <summary>現れた #include と、その解決結果。</summary>
    /// <remarks>
    /// 集合ではなく並びで持つ。同じヘッダを 2 か所で取り込んでいる場合、
    /// どちらの行の話かを示せなければ利用者は直しようがない。
    /// </remarks>
    private readonly List<IncludeReference> _includes = [];

    /// <summary>ファイルを初めて取り込んだときの記録 (<see cref="NoteSkippedReinclude"/>)。</summary>
    private readonly Dictionary<string, FirstInclusion> _firstInclusions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>2 度目の取り込みを飛ばしたファイルと、そのときの条件 (<see cref="NoteSkippedReinclude"/>)。</summary>
    private readonly List<KeyValuePair<string, SymbolCondition>> _skippedReincludes = [];

    /// <summary>
    /// ファイルから、そのファイルの定義を記録した名前 (解析しているファイルの記録とヘッダの記録)。
    /// 飛ばした 2 度目の取り込みの条件を、そのファイルの定義の記録に足すために引く (<see cref="ExtendSkippedReincludeDefinitions"/>)。
    /// 名前は消さない (引いたあとで記録を確かめる)。
    /// </summary>
    private readonly Dictionary<string, HashSet<string>> _recordedNamesByFile = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 解析しているファイルそのもの。
    /// </summary>
    /// <remarks>
    /// 取り込んだヘッダの書き方は利用者に直しようがない。
    /// ヘッダだけを見て報告する検査は、このファイルかどうかで絞る。
    /// </remarks>
    private SourceText? _rootSource;

    /// <summary>条件付きで残したトークンの範囲。</summary>
    private readonly List<ConditionalTokenRange> _conditionalRegions = [];

    /// <summary>
    /// 今 1 つの取り込みを記録している最中なら、その記録。
    /// </summary>
    /// <remarks>
    /// 入れ子の取り込みは、外側のものだけを記録する。
    /// 外側の記録に内側の展開結果も丸ごと入るので、取りこぼしにはならない。
    /// </remarks>
    private readonly List<IncludeRecording> _recordings = [];

    /// <summary>取り込みを 1 つ記録している最中の状態。</summary>
    /// <param name="Key">覚えるときの鍵。</param>
    /// <param name="FilePath">記録しているファイルのパス。</param>
    /// <param name="OutputStart">記録を始めたときの出力の長さ。</param>
    /// <param name="PragmaStart">記録を始めたときの <c>#pragma</c> の数。</param>
    /// <param name="DiagnosticStart">記録を始めたときの診断の数。</param>
    /// <param name="ConditionalRegionStart">記録を始めたときの条件付き範囲の数。</param>
    /// <param name="ConditionalIdentifierStart">記録を始めたときの条件で参照された名前の数。</param>
    /// <param name="IncludeStart">記録を始めたときの <c>#include</c> の数。</param>
    /// <param name="SkippedIdentifiers">記録を始めたときの非活性領域の名前。</param>
    /// <param name="ExpandedRootMacros">
    /// この展開の中で使われた、解析しているファイルが定義したマクロの名前。
    /// 取り込みの結果を使い回したときも、並べてよかったかを判断できるようにするために覚える。
    /// </param>
    /// <param name="DeclinedBothBranchSymbols">記録を始めたときの残せなかったシンボル。</param>
    /// <param name="BothBranchDeclines">この展開の中で残せなかった理由。</param>
    /// <param name="MergedSymbols">この展開の中で並べた条件のシンボル。</param>
    /// <param name="MergedRegions">この展開の中で並べた領域。</param>
    /// <param name="KeywordRegions">この展開の中で閉じた、構成によって結果が変わる連なり。</param>
    /// <param name="MacroAffectingSymbols">この展開の中で、分岐でマクロ表か取り込みを変えたキーワード。</param>
    /// <param name="MacroKeywordChanges">この展開の中で覚えた、マクロとそれを分岐で定義・削除したキーワードの組。</param>
    /// <param name="UnknownMacroSources">この展開の中で、どのキーワードで変わるのか分からない連なりで定義・削除されたマクロ。</param>
    /// <param name="CodeIdentifiers">この展開の中で、コードに現れた識別子。</param>
    /// <param name="HeaderDefinitionChanges">この展開の中で変えた、ヘッダの条件付きの定義。<see langword="null"/> は削除。</param>
    /// <param name="MergedMacros">この展開の中で、並べた分岐で定義したマクロと、その条件のシンボル。</param>
    /// <param name="MergedMacroConflicts">この展開の中で、並べた分岐のマクロがコードで使われたシンボル。</param>
    /// <param name="ResolvedIncludes">記録を始めたときの解決できた取り込み。</param>
    /// <param name="UnresolvedIncludes">記録を始めたときの解決できなかった取り込み。</param>
    /// <param name="ConditionallyDefined">記録を始めたときの条件の中で定義された名前。</param>
    /// <param name="MacroChanges">この取り込みが変えたマクロ。</param>
    private sealed record IncludeRecording(
        IncludeCacheKey Key,
        string FilePath,
        int OutputStart,
        int PragmaStart,
        int DiagnosticStart,
        int ConditionalRegionStart,
        int ConditionalIdentifierStart,
        int IncludeStart,
        HashSet<string> SkippedIdentifiers,
        HashSet<string> ExpandedRootMacros,
        HashSet<string> DeclinedBothBranchSymbols,
        HashSet<BothBranchDecline> BothBranchDeclines,
        HashSet<string> MergedSymbols,
        HashSet<MergedRegion> MergedRegions,
        List<KeywordRegion> KeywordRegions,
        HashSet<string> MacroAffectingSymbols,
        List<KeyValuePair<string, string>> MacroKeywordChanges,
        HashSet<string> UnknownMacroSources,
        HashSet<string> CodeIdentifiers,
        List<KeyValuePair<string, ConditionalDefinitions?>> HeaderDefinitionChanges,
        Dictionary<string, ImmutableArray<string>> MergedMacros,
        HashSet<string> MergedMacroConflicts,
        HashSet<string> ResolvedIncludes,
        HashSet<string> UnresolvedIncludes,
        HashSet<string> ConditionallyDefined,
        Dictionary<string, MacroDefinition?> MacroChanges)
    {
        /// <summary>この展開の中で、利用者が書いたヘッダの非活性領域に現れた識別子。位置を持つ。</summary>
        public List<ShaderSyntaxToken> SkippedUserIdentifiers { get; } = [];

        /// <summary>この展開の中で初めて取り込んだファイルと、取り込んだ側のファイルと、そのときの条件。</summary>
        public List<FirstInclusion> FirstInclusions { get; } = [];

        /// <summary>この展開の中で、2 度目の取り込みを飛ばしたファイルと、そのときの条件。</summary>
        public List<KeyValuePair<string, SymbolCondition>> SkippedReincludes { get; } = [];

        /// <summary>この展開の中で到達した、読んでいる <c>#error</c> の位置。</summary>
        public List<Location> ReachedErrorDirectives { get; } = [];

        /// <summary>この展開の中で、並べた分岐の中で到達した <c>#error</c> の位置と、その分岐の条件。</summary>
        public List<KeyValuePair<Location, SymbolCondition>> ConditionalErrorDirectives { get; } = [];

        /// <summary>この展開を覚えてはいけないか。利用者が書いたヘッダを取り込んだときと、循環を見つけたときに立てる。</summary>
        public bool Uncacheable { get; set; }

        /// <summary>この展開が、書く前に読んだマクロの名前と、読んだときの状態。</summary>
        public Dictionary<string, ulong> MacroReads { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開が、書く前に読んだ「条件の中で定義された名前」と、読んだときの状態。</summary>
        public Dictionary<string, ulong> ConditionallyDefinedReads { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開が、書く前に読んだヘッダの定義の名前と、読んだときの状態。</summary>
        public Dictionary<string, ulong> HeaderDefinitionReads { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開が書いたマクロの名前。以後の読みは外の状態によらない。</summary>
        public HashSet<string> MacroWrites { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開が書いた「条件の中で定義された名前」。</summary>
        public HashSet<string> ConditionallyDefinedWrites { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開が書いたヘッダの定義の名前。</summary>
        public HashSet<string> HeaderDefinitionWrites { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開が変えたマクロの、条件付きのマクロ表の最後の状態。条件付きで覚えていない名前は <see langword="null"/>。</summary>
        public Dictionary<string, ImmutableArray<ConditionalTableDefinition>?> ConditionalTableChanges { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開の中で、巻き上げでは補えない理由で並べなかったシンボル。</summary>
        public HashSet<string> FirmDeclines { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開の中で、巻き上げで補えるかもしれない理由で並べなかったシンボルと、その領域で定義したマクロ。</summary>
        public Dictionary<string, HashSet<string>> HoistableDeclines { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開の中で、巻き上げ以外で展開したマクロの名前。使い回すときに、その時点で補える対象のマクロだけを数える。</summary>
        public HashSet<string> UnhoistedExpansions { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開の中で、補えたかが決まるまで記録を待った組。</summary>
        public List<DeferredCombination> DeferredCombinations { get; } = [];

        /// <summary>この展開の中で、補えたかが決まるまで並べ直しを待った読み取り。</summary>
        public List<DeferredConflict> DeferredConflicts { get; } = [];

        /// <summary>この展開の中で、値の出どころが付いたリテラルとしてコードに出したシンボル。</summary>
        public HashSet<string> ValueConstantSymbols { get; } = new(StringComparer.Ordinal);

        /// <summary>条件ごとの定数のマクロとしてリテラルに残したマクロ。</summary>
        public HashSet<string> ConstantMacros { get; } = new(StringComparer.Ordinal);

        /// <summary>条件ごとの定数のマクロを展開したリテラルを <c>##</c> でつないだか <c>#</c> で文字列にした、そのマクロ。</summary>
        public HashSet<string> PastedConstantMacros { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開の中で、値の出どころが付いたリテラルを <c>##</c> でつないだか <c>#</c> で文字列にしたシンボル。</summary>
        public HashSet<string> PastedValueSymbols { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// この展開の中で「条件の中で定義された名前」に加えた名前と、並べなかった領域の条件のシンボル (<see cref="_unmergedDefinitionSymbols"/>)。
        /// 並べなかった領域の外でも加えた名前は <see langword="null"/>。
        /// </summary>
        public Dictionary<string, ImmutableHashSet<string>?> UnmergedDefinitionSymbols { get; } = new(StringComparer.Ordinal);

        /// <summary>この展開の中で覚えた、マクロを定義・削除した位置を囲む並べなかった領域の条件のシンボル (<see cref="_unmergedChoiceSymbols"/>)。</summary>
        public Dictionary<string, ImmutableHashSet<string>?> UnmergedChoiceSymbols { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>今の条件付き範囲が、出力のどこから始まっているか。</summary>
    private int _conditionalRangeStart;

    /// <summary>残すつもりだったが、領域の形のせいで残せなかったシンボル。</summary>
    /// <remarks>
    /// 1 つのシンボルが複数の領域を守っていることがある。
    /// 1 か所でも残せなかったなら、そのシンボルはまだ構成ごとの展開が要る。
    /// </remarks>
    private readonly SortedSet<string> _declinedBothBranchSymbols = new(StringComparer.Ordinal);

    /// <summary>残せなかった理由。計測のために残す。</summary>
    private readonly HashSet<BothBranchDecline> _bothBranchDeclines = [];

    /// <summary>
    /// 1 つずつ有効にしただけでは通らない、条件に書かれたシンボルの組。
    /// </summary>
    /// <remarks>
    /// <c>#if defined(_A) &amp;&amp; defined(_B)</c> の中は、どちらか一方だけの構成には現れない。
    /// 構成ごとの展開が要る領域では、この組をそのまま 1 つの構成として作る必要がある。
    /// 鍵で重複を除く。同じ組が何度書かれていても構成は 1 つでよい。
    /// </remarks>
    private readonly Dictionary<string, SymbolCombination> _requiredSymbolCombinations =
        new(StringComparer.Ordinal);

    /// <summary>
    /// 解析しているファイルで定義されたマクロの、名前ごとの定義。
    /// </summary>
    /// <remarks>
    /// <b>読み飛ばした分岐の <c>#define</c> も覚える。</b>
    /// 別々の分岐で同じ名前を違う中身で定義すると、両方が有効な構成では再定義になる。
    /// 単一構成の展開ではどちらか一方しか通らないので、条件を持たないと気づけない
    /// (<see cref="RecordConditionalDefinition"/>)。
    /// </remarks>
    private readonly Dictionary<string, List<ConditionalMacro>> _conditionalMacros = new(StringComparer.Ordinal);

    /// <summary>解析しているファイルに書かれた <c>#define</c> と、その条件。<c>#undef</c> されても消さない。</summary>
    private readonly List<(MacroDefinition Definition, SymbolCondition Condition)> _writtenDefinitions = [];

    /// <summary>トークン列ごとに、条件以外の場所に現れる名前。</summary>
    /// <remarks>マクロを定義する分岐を並べてよいかの判定に使う。</remarks>
    private readonly Dictionary<ImmutableArray<ShaderSyntaxToken>, HashSet<string>> _namesUsedInCode = [];

    /// <summary>トークン列ごとの、<c>#define</c> した回数を名前ごとに数えたもの。</summary>
    private readonly Dictionary<ImmutableArray<ShaderSyntaxToken>, Dictionary<string, int>> _defineCounts = [];

    /// <summary>
    /// 並べた分岐で定義したマクロの、定義がある条件と定義の数。
    /// </summary>
    /// <remarks>
    /// 定義が 1 つだけで、使う位置の条件がその条件を含んでいれば、並べたままでもその位置の展開は正しい。
    /// 取り込みの結果を使い回したときは当て直さない。そのときは使う位置の条件が分からないので、並べ直す側へ倒す。
    /// </remarks>
    private readonly Dictionary<string, (SymbolCondition Condition, int Count)> _mergedMacroDefinitions = new(StringComparer.Ordinal);

    /// <summary>並べた分岐の中で定義したマクロと、その分岐の条件が見ているシンボル。</summary>
    /// <remarks>
    /// 並べた分岐の <c>#define</c> はどの構成でも効く。条件の中でしか使われない前提で並べている。
    /// コードとして展開されたら前提が崩れるので、そのシンボルを並べ直しの対象として記録する。
    /// </remarks>
    private readonly Dictionary<string, ImmutableArray<string>> _mergedMacros = new(StringComparer.Ordinal);

    /// <summary>
    /// 取り込んだヘッダが、並べた分岐の中で定義したマクロと、その定義がある条件。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ヘッダの分岐も、条件の中でしか使わないマクロを定義しているだけなら並べられる。</b>
    /// 並べるとマクロ表ではどの構成でも定義されたことになるので、定義がある条件をここに覚え、
    /// 後の <c>#if defined(...)</c> をその条件として読む (<see cref="GetDefinedCondition"/>)。
    /// </para>
    /// <para>
    /// 解析しているファイルの定義は <see cref="_conditionalMacros"/> が持つ。
    /// そちらは再定義の食い違いの報告にも使い、ヘッダの定義を入れるとヘッダ同士の差し替えまで報告してしまう。
    /// </para>
    /// </remarks>
    private readonly TrackedTable<ConditionalDefinitions> _headerDefinitions = new();

    /// <summary><see cref="_headerDefinitions"/> の中身のハッシュ。取り込みの展開結果を使い回す鍵に入れる。</summary>
    private ulong _headerDefinitionsHash;

    /// <summary>並べた分岐で定義したマクロがコードとして展開されたときの、そのシンボル。</summary>
    private readonly SortedSet<string> _mergedMacroConflicts = new(StringComparer.Ordinal);

    /// <summary>両方の分岐を並べた領域の、指令名のトークンの位置。</summary>
    private readonly HashSet<MergedRegion> _mergedRegions = [];

    /// <summary>構成によって結果が変わった <c>#if</c> の連なりの範囲。</summary>
    private readonly List<KeywordRegion> _keywordRegions = [];

    /// <summary>分岐の中でマクロを定義・削除するか、ヘッダを取り込むキーワード。</summary>
    private readonly SortedSet<string> _macroAffectingSymbols = new(StringComparer.Ordinal);

    /// <summary>マクロの名前と、そのマクロを分岐の中で定義・削除したキーワード。読み飛ばした分岐の分も含む。</summary>
    private readonly Dictionary<string, HashSet<string>> _macroKeywords = new(StringComparer.Ordinal);

    /// <summary>どのキーワードで変わるのか分からない連なりの中で定義・削除されたマクロの名前。</summary>
    private readonly HashSet<string> _unknownMacroSources = new(StringComparer.Ordinal);

    /// <summary>両方の分岐を並べた条件に現れたシンボル。中身が空の分岐も含む。</summary>
    private readonly SortedSet<string> _mergedSymbols = new(StringComparer.Ordinal);

    /// <summary>コード (条件式の外) で展開した、値を持つシンボルの名前 (<see cref="PreprocessResult.CodeValueSymbols"/>)。</summary>
    private readonly SortedSet<string> _codeValueSymbols = new(StringComparer.Ordinal);

    /// <summary>条件ごとの定数のマクロとしてリテラルに残したマクロの名前 (<see cref="PreprocessResult.ConstantMacros"/>)。</summary>
    private readonly SortedSet<string> _constantMacros = new(StringComparer.Ordinal);

    /// <summary>条件ごとの定数のマクロを展開したリテラルを <c>##</c> でつないだか <c>#</c> で文字列にした、そのマクロ (<see cref="PreprocessResult.PastedConstantMacros"/>)。</summary>
    private readonly SortedSet<string> _pastedConstantMacros = new(StringComparer.Ordinal);

    /// <summary>条件ごとの定数のマクロとして展開している最中のマクロの名前 (<see cref="ConstantChoicesOf"/>)。補えなかった使用に数えない。</summary>
    private string? _constantExpansion;

    /// <summary>値の出どころが付いたリテラルとしてコードに出した、値を持つシンボルの名前 (<see cref="PreprocessResult.ValueConstantSymbols"/>)。</summary>
    private readonly SortedSet<string> _valueConstantSymbols = new(StringComparer.Ordinal);

    /// <summary>非活性領域にのみ現れた識別子。誤検出を防ぐためにルール側が参照する。</summary>
    private readonly HashSet<string> _skippedIdentifiers = new(StringComparer.Ordinal);

    /// <summary>取り込んだファイルの非活性領域に現れた識別子。</summary>
    private readonly HashSet<string> _skippedIncludedIdentifiers = new(StringComparer.Ordinal);

    /// <summary>解析しているファイル自身の非活性領域に現れた識別子。位置を持つ。</summary>
    private readonly List<ShaderSyntaxToken> _skippedRootIdentifiers = [];

    /// <summary>利用者が書いたヘッダの非活性領域に現れた識別子。位置を持つ。</summary>
    private readonly List<ShaderSyntaxToken> _skippedUserHeaderIdentifiers = [];

    /// <summary>このファイルの中で、条件が外れて読み飛ばした分岐。エディタの表示に使う。</summary>
    private readonly List<InactiveRegion> _inactiveRegions = [];

    /// <summary>
    /// プリプロセッサを生成する。
    /// </summary>
    /// <param name="options">実行時設定。</param>
    public ShaderPreprocessor(PreprocessorOptions? options = null)
    {
        _options = options ?? PreprocessorOptions.Default;

        if (_options.IncludeCache is not null)
        {
            _macros.OnRead = NoteMacroRead;
            _conditionallyDefinedMacros.OnRead = NoteConditionallyDefinedRead;
            _headerDefinitions.OnRead = NoteHeaderDefinitionRead;
        }
    }

    /// <summary>
    /// ソーステキストをプリプロセスする。
    /// </summary>
    /// <param name="text">対象のソーステキスト。</param>
    /// <returns>展開済みトークン列と、検出した問題。</returns>
    /// <remarks>
    /// 先頭に差し込むコード (<see cref="PreprocessorOptions.Prelude"/>) が指定されている場合、
    /// それを対象ファイルより先に処理する。
    /// トークンソースはスタックであり後挿入先出しで読まれるため、
    /// <b>対象ファイルを先に積み、先頭に差し込むコードを後から積む</b>ことで先頭に差し込むコードが先に処理される。
    /// </remarks>
    public PreprocessResult Preprocess(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);

        _rootSource = text;

        DefinePredefinedMacros();
        PushFileSource(text);

        if (_options.LeadingText is not null)
        {
            PushFileSource(_options.LeadingText);
        }

        if (_options.Prelude is not null)
        {
            PushFileSource(_options.Prelude);
        }

        Run();

        ReportUnterminatedConditionals();
        RestoreHoistedDeclines();
        AddSkippedReincludeRanges();

        (ImmutableArray<PragmaDirective> pragmas, ImmutableArray<PragmaDirective> ignoredPragmas) = PartitionPragmas();

        return new PreprocessResult(
            _output.ToImmutable(),
            _diagnostics.ToImmutable(),
            pragmas,
            [.. _resolvedIncludes],
            [.. _unresolvedIncludes],
            FinalMacros(),
            [.. _skippedIdentifiers],
            [.. _conditionalIdentifiers],
            [.. _includes],
            [.. _conditionalRegions],
            [.. _declinedBothBranchSymbols])
        {
            InactiveRegions = [.. _inactiveRegions],
            IgnoredPragmas = ignoredPragmas,
            RecordedDirectives = _recordedDirectives.ToImmutable(),
            UndefinedConditionIdentifiers = _undefinedConditionIdentifiers.ToImmutable(),
            BothBranchDeclines =
            [
                .. _bothBranchDeclines
                    .OrderBy(d => d.FilePath, StringComparer.Ordinal)
                    .ThenBy(d => d.Symbol, StringComparer.Ordinal)
                    .ThenBy(d => d.Reason)
                    .ThenBy(d => d.DirectiveSpan?.Start ?? -1),
            ],
            RequiredSymbolCombinations = [.. _requiredSymbolCombinations.Values],
            SkippedIncludedIdentifiers = [.. _skippedIncludedIdentifiers],
            SkippedRootIdentifiers = [.. _skippedRootIdentifiers],
            SkippedUserHeaderIdentifiers = [.. _skippedUserHeaderIdentifiers],
            MergedMacroConflicts = [.. _mergedMacroConflicts],
            MergedRegions = [.. _mergedRegions.OrderBy(r => r.FilePath, StringComparer.Ordinal).ThenBy(r => r.Start)],
            KeywordRegions = [.. _keywordRegions],
            MacroAffectingSymbols = [.. _macroAffectingSymbols],
            MergedSymbols = [.. _mergedSymbols],
            CodeValueSymbols = [.. _codeValueSymbols],
            ValueConstantSymbols = [.. _valueConstantSymbols],
            ConstantMacros = [.. _constantMacros],
            PastedConstantMacros = [.. _pastedConstantMacros],
            HoistedUnits = _hoistedUnits,
            HoistRetries = _hoistRetries,
            HoistGiveUps = _hoistGiveUps,
            WrittenDefinitions = [.. _writtenDefinitions],
            NeverTrueConditions = [.. _neverTrueConditions],
            ReachedErrorDirectives = [.. _reachedErrorDirectives.Distinct()],
            ConditionalErrorDirectives = [.. _conditionalErrorDirectives.Distinct()],
        };
    }

    /// <summary>展開を終えたときのマクロ表を、結果として返す形にする。</summary>
    /// <returns>名前と定義。</returns>
    /// <remarks>
    /// <para>
    /// <b>ヘッダが並べた分岐で書き分けた名前は、既定の構成で有効な定義にする。</b>
    /// 並べた分岐はどれも実行されるので、マクロ表には最後に実行した分岐の定義が残っている。
    /// 補完やホバー、宣言されていない名前の検査はこの表を見るので、既定の構成 (並べたキーワードがどれも無効) の定義にそろえる。
    /// 以前は、こうした名前は並べ直しで既定の構成として展開し直していたので、同じ値になる。
    /// </para>
    /// <para><c>#pragma once</c> の目印の名前は除く。</para>
    /// </remarks>
    private ImmutableDictionary<string, MacroDefinition> FinalMacros()
    {
        ImmutableDictionary<string, MacroDefinition>.Builder macros = _macros.ToImmutableDictionary().ToBuilder();
        macros.RemoveRange(macros.Keys.Where(name => name.StartsWith(OnceMarkerPrefix, StringComparison.Ordinal)).ToList());

        foreach ((string name, ConditionalDefinitions recorded) in _headerDefinitions.ToImmutableDictionary())
        {
            if (recorded.Definitions.Any(d => d.Condition.IsUnknown) || !IsCurrent(name, recorded))
            {
                continue;
            }

            MacroDefinition? fallback = recorded.Definitions
                .FirstOrDefault(d => FixUnmergedSymbols(d.Condition).IsSatisfiedBy(symbol => IsPredefined(symbol) == true)).Definition;

            if (fallback is null)
            {
                macros.Remove(name);
            }
            else
            {
                macros[name] = fallback;
            }
        }

        return macros.ToImmutable();
    }

    /// <summary>
    /// 主ループ。トークンを 1 つずつ取り出し、指令・マクロ・通常のトークンへ振り分ける。
    /// </summary>
    private void Run()
    {
        while (ProcessNextToken())
        {
        }
    }

    /// <summary>
    /// トークンを 1 つ処理する。
    /// </summary>
    /// <returns>処理するトークンがあれば <see langword="true"/>。</returns>
    /// <remarks>巻き上げは、積んだソースを読み終えるまでこれを回す (<see cref="ExpandTokensAsUnit"/>)。</remarks>
    private bool ProcessNextToken()
    {
        {
            ShaderSyntaxToken? token = PeekToken();
            if (token is null)
            {
                return false;
            }

            // 指令として扱ってよいのはファイル由来のトークンだけである。
            // マクロ展開の結果に現れた # を指令と誤認すると、
            // 文字列化演算子を含むマクロで解析が崩れる。
            if (token.Kind == ShaderSyntaxKind.HashToken && token.IsAtLineStart && CurrentSource.IsFile)
            {
                ProcessDirective();
                MoveUnitAnchorPastDirective();
                return true;
            }

            // GLSL は行の頭の ## も指令の始まりとして読む (glslang の「invalid directive」)。
            if (_options.GlslRules && token.Kind == ShaderSyntaxKind.HashHashToken && token.IsAtLineStart && CurrentSource.IsFile)
            {
                TakeToken();

                if (!IsSkipping)
                {
                    Report(ShaderDescriptors.PreprocessorError, token.GetLocation(), "不明なプリプロセッサ指令です: '##'");
                }

                SkipDirectiveLine();
                MoveUnitAnchorPastDirective();
                return true;
            }

            // GLSL は行の途中の # を誤りにする (glslang の「preprocessor directive cannot be preceded by another token」)。
            if (_options.GlslRules && !IsSkipping && token.Kind == ShaderSyntaxKind.HashToken && !token.IsAtLineStart && CurrentSource.IsFile)
            {
                Report(ShaderDescriptors.PreprocessorError, token.GetLocation(), "行の途中に # を書けません (プリプロセッサ指令の前には字句を書けません)。");
            }

            if (IsSkipping)
            {
                ShaderSyntaxToken skipped = TakeToken();

                // 非活性領域の識別子を覚えておく。
                // 単一構成での展開では「別の構成でのみ宣言される uniform」が見えないため、
                // 「宣言が見つからない」ことを根拠に診断を出すルールが誤検出を起こす。
                // ここで名前を残しておけば、ルール側がその誤検出を避けられる。
                if (skipped.Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    AddSkippedIdentifier(skipped);
                }

                return true;
            }

            // キーワードで定義の変わるマクロがコードに現れたら、そのキーワードは連なりの外のトークンも変える。
            // 取り込みの記録には名前を残す。使い回したときに、その時点のマクロの記録で数え直す。
            if (token.Kind == ShaderSyntaxKind.IdentifierToken)
            {
                NoteMacroUseInCode(token.Text);

                if (_recordings.Count > 0)
                {
                    string used = token.Text;
                    Record(recording => recording.CodeIdentifiers.Add(used));
                }
            }

            if (token.Kind == ShaderSyntaxKind.IdentifierToken && TryHoistConditionalMacro())
            {
                return true;
            }

            if (token.Kind == ShaderSyntaxKind.IdentifierToken && TryExpandMacro())
            {
                return true;
            }

            // プラグマ演算子 (_Pragma("dxc diagnostic push")) は #pragma と同じで、コードには残らない。
            // Unreal は警告の抑制をこれで書いたマクロ (SHADER_PUSH_WARNINGS_STATE) にしている。残すと構文の誤りになる。
            if (TrySkipPragmaOperator(token))
            {
                TakeToken();
                return true;
            }

            NoteUnitBoundary(token);

            // キーワードの名前がコードに残るなら、そのキーワードは連なりの外のトークンも変える
            // (有効にすると 1 に展開される)。まとめた構成に入れない (MacroAffectingSymbols)。
            if (token.Kind == ShaderSyntaxKind.IdentifierToken && _options.ConfigurationSymbols.Contains(token.Text))
            {
                _macroAffectingSymbols.Add(token.Text);
                Record(recording => recording.MacroAffectingSymbols.Add(token.Text));
            }

            // 値の出どころが付いたリテラルをコードに出した (条件ごとの定数)。
            if (token.ValueSymbol is { } valueSymbol)
            {
                _valueConstantSymbols.Add(valueSymbol);
                Record(recording => recording.ValueConstantSymbols.Add(valueSymbol));
            }

            // 条件ごとの定数のマクロを展開したリテラルをコードに出した。
            if (token.ConstantMacro is { } constantMacro)
            {
                _constantMacros.Add(constantMacro);
                Record(recording => recording.ConstantMacros.Add(constantMacro));
            }

            _output.Add(TakeToken());
            return true;
        }
    }

    /// <summary>プラグマ演算子のどこまでを読み飛ばしたか (0 なら読んでいない、1 は <c>_Pragma</c>、2 は <c>(</c>、3 は文字列)。</summary>
    private int _pragmaOperatorState;

    /// <summary>
    /// 展開した後のトークンが、プラグマ演算子 <c>_Pragma("…")</c> の一部なら、読み飛ばすことにする。
    /// </summary>
    /// <param name="token">次に出力するトークン。</param>
    /// <returns>読み飛ばすなら <see langword="true"/>。</returns>
    /// <remarks>
    /// トークンは 1 つずつ届くので、どこまで読んだかを覚える。形が崩れていれば、そこで読み飛ばすのをやめ、
    /// そのトークンからは普通に出力する (構文の誤りとして報告される)。
    /// </remarks>
    private bool TrySkipPragmaOperator(ShaderSyntaxToken token)
    {
        (bool matches, int next) = _pragmaOperatorState switch
        {
            0 => (token.Kind == ShaderSyntaxKind.IdentifierToken && token.Text == "_Pragma", 1),
            1 => (token.Kind == ShaderSyntaxKind.OpenParenToken, 2),
            2 => (token.Kind == ShaderSyntaxKind.StringLiteralToken, 3),
            _ => (token.Kind == ShaderSyntaxKind.CloseParenToken, 0),
        };

        _pragmaOperatorState = matches ? next : 0;
        return matches;
    }

    // --------------------------------------------------------------------
    // 補助
    // --------------------------------------------------------------------

    /// <summary>2 つのトークンが空白を挟まず隣接しているかを判定する。</summary>
    /// <param name="left">左のトークン。</param>
    /// <param name="right">右のトークン。</param>
    /// <returns>隣接している場合は <see langword="true"/>。</returns>
    private static bool IsAdjacent(ShaderSyntaxToken left, ShaderSyntaxToken right)
        => ReferenceEquals(left.Source, right.Source) && left.Span.End == right.Span.Start;

    /// <summary>利用者のファイル (解析しているファイルと、利用者が書いたヘッダ) かを判定した結果。</summary>
    private readonly Dictionary<string, bool> _userFiles = new(StringComparer.Ordinal);

    /// <summary>そのパスが、利用者が書いて直せるファイルかを判定する。</summary>
    /// <param name="filePath">判定するファイルのパス。</param>
    /// <returns>解析しているファイルか、利用者のヘッダなら <see langword="true"/>。</returns>
    /// <remarks>
    /// 判定は <see cref="PreprocessorOptions.IsUserInclude"/> に任せる。
    /// 展開ではトークンごとに呼ぶので、パスごとに 1 度だけ判定する。
    /// </remarks>
    private bool IsUserFile(string filePath)
    {
        if (_rootSource is not null && string.Equals(filePath, _rootSource.FilePath, StringComparison.Ordinal))
        {
            return true;
        }

        if (_options.IsUserInclude is not { } isUserInclude)
        {
            return false;
        }

        if (!_userFiles.TryGetValue(filePath, out bool user))
        {
            user = isUserInclude(filePath);
            _userFiles[filePath] = user;
        }

        return user;
    }

    /// <summary>トークンが、利用者のファイルにそのまま書かれたものかを判定する。</summary>
    /// <param name="token">判定するトークン。</param>
    /// <returns>マクロの展開でなく、利用者のファイルにあれば <see langword="true"/>。</returns>
    private bool IsWrittenInUserFile(ShaderSyntaxToken token)
        => !token.IsFromMacroExpansion && IsUserFile(token.Source.FilePath);

    /// <summary>合成トークンを作る。</summary>
    /// <param name="kind">トークンの種別。</param>
    /// <param name="text">トークンのテキスト。</param>
    /// <param name="location">位置の基準とするトークン。</param>
    /// <returns>作成したトークン。</returns>
    private ShaderSyntaxToken CreateSyntheticToken(ShaderSyntaxKind kind, string text, ShaderSyntaxToken? location = null)
    {
        SourceText source = location?.Source ?? SourceText.From(string.Empty, "<合成>");
        TextSpan span = location?.Span ?? new TextSpan(0, 0);
        return new ShaderSyntaxToken(kind, source, span, text, isMissing: true);
    }

    /// <summary>数値リテラルのトークンを作る。</summary>
    /// <param name="location">位置の基準とするトークン。</param>
    /// <param name="value">数値。</param>
    /// <returns>作成したトークン。</returns>
    private static ShaderSyntaxToken CreateNumericToken(ShaderSyntaxToken location, int value)
        => new(ShaderSyntaxKind.NumericLiteralToken, location.Source, location.Span,
            value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>文字列リテラルのトークンを作る。</summary>
    /// <param name="value">文字列の中身。</param>
    /// <param name="location">位置の基準とするトークン。</param>
    /// <returns>作成したトークン。</returns>
    private static ShaderSyntaxToken CreateStringToken(string value, ShaderSyntaxToken location)
        => new(ShaderSyntaxKind.StringLiteralToken, location.Source, location.Span, $"\"{value}\"",
            valueText: value);

    /// <summary>指令の行から診断の位置を求める。</summary>
    /// <param name="line">指令の行のトークン。</param>
    /// <param name="directiveToken">指令名のトークン。行が空 (<c>#define</c> だけ) なら、ここを指す。</param>
    /// <returns>診断の位置。</returns>
    private static Location GetDirectiveLocation(ImmutableArray<ShaderSyntaxToken> line, ShaderSyntaxToken directiveToken)
        => line.IsEmpty ? directiveToken.GetLocation() : line[0].GetLocation();

    /// <summary>診断を記録する。</summary>
    /// <param name="descriptor">報告するルール。</param>
    /// <param name="location">報告位置。</param>
    /// <param name="arguments">メッセージ書式へ埋め込む引数。</param>
    private void Report(DiagnosticDescriptor descriptor, Location location, params object?[] arguments)
        => _diagnostics.Add(Diagnostic.Create(descriptor, location, arguments));
}
