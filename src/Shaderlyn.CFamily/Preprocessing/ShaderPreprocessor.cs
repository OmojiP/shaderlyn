using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

// HLSL のプリプロセッサ。指令を解釈し、マクロを展開し、include を取り込む。
// これが無いと実用的な Unity シェーダーは 1 つも解析できない。
// URP のシェーダーは TEXTURE2D(_BaseMap) や CBUFFER_START(UnityPerMaterial) のような関数形式マクロに依存しており、展開しなければ構文として成立しないためである。
// 実装はトークンソースのスタックを中心に据えている。ファイルの取り込みもマクロの展開も「新しいトークン列をスタックへ積む」操作として表現され、積まれた列を読み終えたら 1 つ外側へ戻る。
// 指令の解釈をファイル由来のトークンに限定できるのがこの構成の要点で、マクロ展開の結果に現れた # を指令と誤認しない。
// このクラスは入力がどれだけ壊れていても例外を投げない。未終端の条件分岐も、循環 include も、解決できないマクロも診断として報告し、可能な限り処理を継続する。
internal sealed partial class ShaderPreprocessor
{
    private readonly PreprocessorOptions _options;
    private readonly ImmutableArray<Diagnostic>.Builder _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
    private readonly ImmutableArray<PragmaDirective>.Builder _pragmas = ImmutableArray.CreateBuilder<PragmaDirective>();

    // 展開の順番とともに覚える指令 (GLSL の #version と #extension)。
    private readonly ImmutableArray<RecordedDirective>.Builder _recordedDirectives = ImmutableArray.CreateBuilder<RecordedDirective>();

    // 条件式で評価した、定義されていないマクロ (GLSL ES)。
    private readonly ImmutableArray<UndefinedConditionIdentifier>.Builder _undefinedConditionIdentifiers = ImmutableArray.CreateBuilder<UndefinedConditionIdentifier>();

    // 条件で参照された名前。シンボルの検査に使う。
    private readonly List<ShaderSyntaxToken> _conditionalIdentifiers = [];
    private readonly ImmutableArray<ShaderSyntaxToken>.Builder _output = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

    private readonly TrackedTable<MacroDefinition> _macros = new();

    // 本体での位置を付けたマクロの本体。展開のたびに作り直さないために覚える。
    private readonly Dictionary<MacroDefinition, ImmutableArray<ShaderSyntaxToken>> _markedBodies = [];

    // マクロ表の内容を表すハッシュ。定義を足し引きするたびに差分で更新する。
    // 取り込みの展開結果を使い回してよいかの鍵である (IncludeCache)。1 つの定義の追加・削除を排他的論理和で足し引きするので、表がどれだけ大きくても更新も比較も定数時間で済む。
    private ulong _macroTableHash;

    // マクロ 1 つ分のハッシュ。_macros と同じ名前を持つ。
    // 読んだ名前で展開結果を照合するたびに本体を数え直すと、照合が本体の長さに比例して高くつく。
    private readonly Dictionary<string, ulong> _macroHashes = new(StringComparer.Ordinal);

    // 条件の中で定義されたマクロの名前。
    // この名前は、構成が変われば別のものになりうる。URP の SAMPLE_GI は 8 通りに定義され、引数の数まで違う。
    // こういう名前を呼んでいる領域は、両方の分岐を並べられない(ChooseKeptCondition(SymbolCondition?, ShaderSyntaxToken, int?))。
    private readonly TrackedNameSet _conditionallyDefinedMacros = new();

    // _conditionallyDefinedMacros の中身のハッシュ。取り込みの展開結果を使い回す鍵に入れる。
    // 同じマクロ表でも、どのマクロが構成によって変わるかが違えば、並べる分岐が変わる。
    private ulong _conditionallyDefinedHash;

    // _conditionallyDefinedMacros のうち、並べなかった領域の中だけで定義・削除した名前と、その領域の条件が見ているシンボル。
    // 並べなかった領域は、木ごとにどれか 1 つの分岐を選ぶ。その中だけで定義したマクロは、木の中では 1 通りに決まっている。
    // 呼ぶ側の領域を並べても、条件にそのシンボルが現れなければ、どちらの分岐の展開もその木の定義で正しい(IsDecidedByUnmergedRegions)。
    // 並べた分岐の中の定義、本体が構成で変わる名前を参照する定義、どのキーワードで変わるのか分からない領域の中の定義が 1 つでもあれば、ここから外す。
    private readonly Dictionary<string, ImmutableHashSet<string>> _unmergedDefinitionSymbols = new(StringComparer.Ordinal);

    // マクロの名前と、そのマクロを定義・削除した位置を囲む、構成で変わる条件のうち並べなかった領域の条件のシンボル。どのキーワードで変わるのか分からない領域があれば null。
    // ヘッダの定義の記録 (_headerDefinitions) の条件は、並べた分岐の条件だけで書く。並べなかった領域で選んだ定義は、記録の上ではどの構成でも同じ定義に見える。
    // 記録から「その条件の下で定義が 1 つに決まる」と判断するときは、ここにあるシンボルが条件に現れないことも確認する(DependsOnUnmergedChoice)。
    // _unmergedDefinitionSymbols と違い、並べた分岐の中の定義があっても残す。
    private readonly Dictionary<string, ImmutableHashSet<string>?> _unmergedChoiceSymbols = new(StringComparer.Ordinal);
    private readonly List<TokenSource> _sources = [];
    private readonly List<ConditionalState> _conditionals = [];

    // 到達した、読んでいる #error の位置 (NoteErrorDirective)。
    private readonly List<Location> _reachedErrorDirectives = [];

    // 並べた分岐の中で到達した #error の位置と、その分岐の条件 (NoteErrorDirective)。
    private readonly List<KeyValuePair<Location, SymbolCondition>> _conditionalErrorDirectives = [];
    private readonly HashSet<string> _activeIncludePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _resolvedIncludes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _unresolvedIncludes = new(StringComparer.Ordinal);

    // 現れた #include と、その解決結果。
    // 集合ではなく並びで持つ。同じヘッダを 2 か所で取り込んでいる場合、どちらの行の話かを示せなければ利用者は直しようがない。
    private readonly List<IncludeReference> _includes = [];

    // ファイルを初めて取り込んだときの記録 (NoteSkippedReinclude)。
    private readonly Dictionary<string, FirstInclusion> _firstInclusions = new(StringComparer.OrdinalIgnoreCase);

    // 2 度目の取り込みを飛ばしたファイルと、そのときの条件 (NoteSkippedReinclude)。
    private readonly List<KeyValuePair<string, SymbolCondition>> _skippedReincludes = [];

    // ファイルから、そのファイルの定義を記録した名前 (解析しているファイルの記録とヘッダの記録)。
    // 飛ばした 2 度目の取り込みの条件を、そのファイルの定義の記録に足すために引く (ExtendSkippedReincludeDefinitions)。名前は消さない (引いたあとで記録を確かめる)。
    private readonly Dictionary<string, HashSet<string>> _recordedNamesByFile = new(StringComparer.OrdinalIgnoreCase);

    // 解析しているファイルそのもの。
    // 取り込んだヘッダの書き方は利用者に直しようがない。ヘッダだけを見て報告する検査は、このファイルかどうかで絞る。
    private SourceText? _rootSource;

    // 条件付きで残したトークンの範囲。
    private readonly List<ConditionalTokenRange> _conditionalRegions = [];

    // 今 1 つの取り込みを記録している最中なら、その記録。
    // 入れ子の取り込みは、外側のものだけを記録する。外側の記録に内側の展開結果も丸ごと入るので、取りこぼしにはならない。
    private readonly List<IncludeRecording> _recordings = [];

    // 取り込みを 1 つ記録している最中の状態。
    // Key は覚えるときの鍵。
    // FilePath は記録しているファイルのパス。
    // OutputStart は記録を始めたときの出力の長さ。
    // PragmaStart は記録を始めたときの #pragma の数。
    // DiagnosticStart は記録を始めたときの診断の数。
    // ConditionalRegionStart は記録を始めたときの条件付き範囲の数。
    // ConditionalIdentifierStart は記録を始めたときの条件で参照された名前の数。
    // IncludeStart は記録を始めたときの #include の数。
    // SkippedIdentifiers は記録を始めたときの非活性領域の名前。
    // ExpandedRootMacros はこの展開の中で使われた、解析しているファイルが定義したマクロの名前。取り込みの結果を使い回したときも、並べてよかったかを判断できるようにするために覚える。
    // DeclinedBothBranchSymbols は記録を始めたときの残せなかったシンボル。
    // BothBranchDeclines はこの展開の中で残せなかった理由。
    // MergedSymbols はこの展開の中で並べた条件のシンボル。
    // MergedRegions はこの展開の中で並べた領域。
    // KeywordRegions はこの展開の中で閉じた、構成によって結果が変わる連なり。
    // MacroAffectingSymbols はこの展開の中で、分岐でマクロ表か取り込みを変えたキーワード。
    // MacroKeywordChanges はこの展開の中で覚えた、マクロとそれを分岐で定義・削除したキーワードの組。
    // UnknownMacroSources はこの展開の中で、どのキーワードで変わるのか分からない連なりで定義・削除されたマクロ。
    // CodeIdentifiers はこの展開の中で、コードに現れた識別子。
    // HeaderDefinitionChanges はこの展開の中で変えた、ヘッダの条件付きの定義。null は削除。
    // MergedMacros はこの展開の中で、並べた分岐で定義したマクロと、その条件のシンボル。
    // MergedMacroConflicts はこの展開の中で、並べた分岐のマクロがコードで使われたシンボル。
    // ResolvedIncludes は記録を始めたときの解決できた取り込み。
    // UnresolvedIncludes は記録を始めたときの解決できなかった取り込み。
    // ConditionallyDefined は記録を始めたときの条件の中で定義された名前。
    // MacroChanges はこの取り込みが変えたマクロ。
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
        // この展開の中で、利用者が書いたヘッダの非活性領域に現れた識別子。位置を持つ。
        public List<ShaderSyntaxToken> SkippedUserIdentifiers { get; } = [];

        // この展開の中で初めて取り込んだファイルと、取り込んだ側のファイルと、そのときの条件。
        public List<FirstInclusion> FirstInclusions { get; } = [];

        // この展開の中で、2 度目の取り込みを飛ばしたファイルと、そのときの条件。
        public List<KeyValuePair<string, SymbolCondition>> SkippedReincludes { get; } = [];

        // この展開の中で到達した、読んでいる #error の位置。
        public List<Location> ReachedErrorDirectives { get; } = [];

        // この展開の中で、並べた分岐の中で到達した #error の位置と、その分岐の条件。
        public List<KeyValuePair<Location, SymbolCondition>> ConditionalErrorDirectives { get; } = [];

        // この展開を覚えてはいけないか。利用者が書いたヘッダを取り込んだときと、循環を見つけたときに立てる。
        public bool Uncacheable { get; set; }

        // この展開が、書く前に読んだマクロの名前と、読んだときの状態。
        public Dictionary<string, ulong> MacroReads { get; } = new(StringComparer.Ordinal);

        // この展開が、書く前に読んだ「条件の中で定義された名前」と、読んだときの状態。
        public Dictionary<string, ulong> ConditionallyDefinedReads { get; } = new(StringComparer.Ordinal);

        // この展開が、書く前に読んだヘッダの定義の名前と、読んだときの状態。
        public Dictionary<string, ulong> HeaderDefinitionReads { get; } = new(StringComparer.Ordinal);

        // この展開が書いたマクロの名前。以後の読みは外の状態によらない。
        public HashSet<string> MacroWrites { get; } = new(StringComparer.Ordinal);

        // この展開が書いた「条件の中で定義された名前」。
        public HashSet<string> ConditionallyDefinedWrites { get; } = new(StringComparer.Ordinal);

        // この展開が書いたヘッダの定義の名前。
        public HashSet<string> HeaderDefinitionWrites { get; } = new(StringComparer.Ordinal);

        // この展開が変えたマクロの、条件付きのマクロ表の最後の状態。条件付きで覚えていない名前は null。
        public Dictionary<string, ImmutableArray<ConditionalTableDefinition>?> ConditionalTableChanges { get; } = new(StringComparer.Ordinal);

        // この展開の中で、巻き上げでは補えない理由で並べなかったシンボル。
        public HashSet<string> FirmDeclines { get; } = new(StringComparer.Ordinal);

        // この展開の中で、巻き上げで補えるかもしれない理由で並べなかったシンボルと、その領域で定義したマクロ。
        public Dictionary<string, HashSet<string>> HoistableDeclines { get; } = new(StringComparer.Ordinal);

        // この展開の中で、巻き上げ以外で展開したマクロの名前。使い回すときに、その時点で補える対象のマクロだけを数える。
        public HashSet<string> UnhoistedExpansions { get; } = new(StringComparer.Ordinal);

        // この展開の中で、補えたかが決まるまで記録を待った組。
        public List<DeferredCombination> DeferredCombinations { get; } = [];

        // この展開の中で「条件の中で定義された名前」に加えた名前と、並べなかった領域の条件のシンボル (_unmergedDefinitionSymbols)。並べなかった領域の外でも加えた名前は null。
        public Dictionary<string, ImmutableHashSet<string>?> UnmergedDefinitionSymbols { get; } = new(StringComparer.Ordinal);

        // この展開の中で覚えた、マクロを定義・削除した位置を囲む並べなかった領域の条件のシンボル (_unmergedChoiceSymbols)。
        public Dictionary<string, ImmutableHashSet<string>?> UnmergedChoiceSymbols { get; } = new(StringComparer.Ordinal);
    }

    // 今の条件付き範囲が、出力のどこから始まっているか。
    private int _conditionalRangeStart;

    // 残すつもりだったが、領域の形のせいで残せなかったシンボル。
    // 1 つのシンボルが複数の領域を守っていることがある。1 か所でも残せなかったなら、そのシンボルはまだ構成ごとの展開が要る。
    private readonly SortedSet<string> _declinedBothBranchSymbols = new(StringComparer.Ordinal);

    // 残せなかった理由。計測のために残す。
    private readonly HashSet<BothBranchDecline> _bothBranchDeclines = [];

    // 1 つずつ有効にしただけでは通らない、条件に書かれたシンボルの組。
    // #if defined(_A) && defined(_B) の中は、どちらか一方だけの構成には現れない。構成ごとの展開が要る領域では、この組をそのまま 1 つの構成として作る必要がある。鍵で重複を除く。
    // 同じ組が何度書かれていても構成は 1 つでよい。
    private readonly Dictionary<string, SymbolCombination> _requiredSymbolCombinations =
        new(StringComparer.Ordinal);

    // 解析しているファイルで定義されたマクロの、名前ごとの定義。
    // 読み飛ばした分岐の #define も覚える。別々の分岐で同じ名前を違う中身で定義すると、両方が有効な構成では再定義になる。
    // 単一構成の展開ではどちらか一方しか通らないので、条件を持たないと気づけない(RecordConditionalDefinition)。
    private readonly Dictionary<string, List<ConditionalMacro>> _conditionalMacros = new(StringComparer.Ordinal);

    // 解析しているファイルに書かれた #define と、その条件。#undef されても消さない。
    private readonly List<(MacroDefinition Definition, SymbolCondition Condition)> _writtenDefinitions = [];

    // トークン列ごとに、条件以外の場所に現れる名前。
    // マクロを定義する分岐を並べてよいかの判定に使う。
    private readonly Dictionary<ImmutableArray<ShaderSyntaxToken>, HashSet<string>> _namesUsedInCode = [];

    // トークン列ごとの、#define した回数を名前ごとに数えたもの。
    private readonly Dictionary<ImmutableArray<ShaderSyntaxToken>, Dictionary<string, int>> _defineCounts = [];

    // 並べた分岐で定義したマクロの、定義がある条件と定義の数。
    // 定義が 1 つだけで、使う位置の条件がその条件を含んでいれば、並べたままでもその位置の展開は正しい。取り込みの結果を使い回したときは当て直さない。そのときは使う位置の条件が分からないので、並べ直す側へ倒す。
    private readonly Dictionary<string, (SymbolCondition Condition, int Count)> _mergedMacroDefinitions = new(StringComparer.Ordinal);

    // 並べた分岐の中で定義したマクロと、その分岐の条件が見ているシンボル。
    // 並べた分岐の #define はどの構成でも効く。条件の中でしか使われない前提で並べている。コードとして展開されたら前提が崩れるので、そのシンボルを並べ直しの対象として記録する。
    private readonly Dictionary<string, ImmutableArray<string>> _mergedMacros = new(StringComparer.Ordinal);

    // 取り込んだヘッダが、並べた分岐の中で定義したマクロと、その定義がある条件。
    // ヘッダの分岐も、条件の中でしか使わないマクロを定義しているだけなら並べられる。
    // 並べるとマクロ表ではどの構成でも定義されたことになるので、定義がある条件をここに覚え、後の #if defined(...) をその条件として読む (GetDefinedCondition)。
    // 解析しているファイルの定義は _conditionalMacros が持つ。そちらは再定義の食い違いの報告にも使い、ヘッダの定義を入れるとヘッダ同士の差し替えまで報告してしまう。
    private readonly TrackedTable<ConditionalDefinitions> _headerDefinitions = new();

    // _headerDefinitions の中身のハッシュ。取り込みの展開結果を使い回す鍵に入れる。
    private ulong _headerDefinitionsHash;

    // 並べた分岐で定義したマクロがコードとして展開されたときの、そのシンボル。
    private readonly SortedSet<string> _mergedMacroConflicts = new(StringComparer.Ordinal);

    // 両方の分岐を並べた領域の、指令名のトークンの位置。
    private readonly HashSet<MergedRegion> _mergedRegions = [];

    // 構成によって結果が変わった #if の連なりの範囲。
    private readonly List<KeywordRegion> _keywordRegions = [];

    // 分岐の中でマクロを定義・削除するか、ヘッダを取り込むキーワード。
    private readonly SortedSet<string> _macroAffectingSymbols = new(StringComparer.Ordinal);

    // マクロの名前と、そのマクロを分岐の中で定義・削除したキーワード。読み飛ばした分岐の分も含む。
    private readonly Dictionary<string, HashSet<string>> _macroKeywords = new(StringComparer.Ordinal);

    // どのキーワードで変わるのか分からない連なりの中で定義・削除されたマクロの名前。
    private readonly HashSet<string> _unknownMacroSources = new(StringComparer.Ordinal);

    // 両方の分岐を並べた条件に現れたシンボル。中身が空の分岐も含む。
    private readonly SortedSet<string> _mergedSymbols = new(StringComparer.Ordinal);

    // 非活性領域にのみ現れた識別子。誤検出を防ぐためにルール側が参照する。
    private readonly HashSet<string> _skippedIdentifiers = new(StringComparer.Ordinal);

    // 取り込んだファイルの非活性領域に現れた識別子。
    private readonly HashSet<string> _skippedIncludedIdentifiers = new(StringComparer.Ordinal);

    // 解析しているファイル自身の非活性領域に現れた識別子。位置を持つ。
    private readonly List<ShaderSyntaxToken> _skippedRootIdentifiers = [];

    // 利用者が書いたヘッダの非活性領域に現れた識別子。位置を持つ。
    private readonly List<ShaderSyntaxToken> _skippedUserHeaderIdentifiers = [];

    // このファイルの中で、条件が外れて読み飛ばした分岐。エディタの表示に使う。
    private readonly List<InactiveRegion> _inactiveRegions = [];

    // プリプロセッサを生成する。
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

    // ソーステキストをプリプロセスする。
    // 展開済みトークン列と、検出した問題。
    // 先頭に差し込むコード (PreprocessorOptions.Prelude) が指定されている場合、それを対象ファイルより先に処理する。
    // トークンソースはスタックであり後挿入先出しで読まれるため、対象ファイルを先に積み、先頭に差し込むコードを後から積むことで先頭に差し込むコードが先に処理される。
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
            HoistedUnits = _hoistedUnits,
            HoistRetries = _hoistRetries,
            HoistGiveUps = _hoistGiveUps,
            WrittenDefinitions = [.. _writtenDefinitions],
            NeverTrueConditions = [.. _neverTrueConditions],
            ReachedErrorDirectives = [.. _reachedErrorDirectives.Distinct()],
            ConditionalErrorDirectives = [.. _conditionalErrorDirectives.Distinct()],
        };
    }

    // 展開を終えたときのマクロ表を、結果として返す形にする。
    // 名前と定義。
    // ヘッダが並べた分岐で書き分けた名前は、既定の構成で有効な定義にする。並べた分岐はどれも実行されるので、マクロ表には最後に実行した分岐の定義が残っている。
    // 補完やホバー、宣言されていない名前の検査はこの表を見るので、既定の構成 (並べたキーワードがどれも無効) の定義にそろえる。以前は、こうした名前は並べ直しで既定の構成として展開し直していたので、同じ値になる。
    // #pragma once の目印の名前は除く。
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

    // 主ループ。トークンを 1 つずつ取り出し、指令・マクロ・通常のトークンへ振り分ける。
    private void Run()
    {
        while (ProcessNextToken())
        {
        }
    }

    // トークンを 1 つ処理する。
    // 処理するトークンがあれば true。
    // 巻き上げは、積んだソースを読み終えるまでこれを回す (ExpandTokensAsUnit)。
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

            _output.Add(TakeToken());
            return true;
        }
    }

    // プラグマ演算子のどこまでを読み飛ばしたか (0 なら読んでいない、1 は _Pragma、2 は (、3 は文字列)。
    private int _pragmaOperatorState;

    // 展開した後のトークンが、プラグマ演算子 _Pragma("…") の一部なら、読み飛ばすことにする。
    // token は次に出力するトークン。
    // 読み飛ばすなら true。
    // トークンは 1 つずつ届くので、どこまで読んだかを覚える。形が崩れていれば、そこで読み飛ばすのをやめ、そのトークンからは普通に出力する (構文の誤りとして報告される)。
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

    // 2 つのトークンが空白を挟まず隣接しているかを判定する。
    // left は左のトークン。
    // right は右のトークン。
    // 隣接している場合は true。
    private static bool IsAdjacent(ShaderSyntaxToken left, ShaderSyntaxToken right)
        => ReferenceEquals(left.Source, right.Source) && left.Span.End == right.Span.Start;

    // 利用者のファイル (解析しているファイルと、利用者が書いたヘッダ) かを判定した結果。
    private readonly Dictionary<string, bool> _userFiles = new(StringComparer.Ordinal);

    // そのパスが、利用者が書いて直せるファイルかを判定する。
    // filePath は判定するファイルのパス。
    // 解析しているファイルか、利用者のヘッダなら true。
    // 判定は PreprocessorOptions.IsUserInclude に任せる。展開ではトークンごとに呼ぶので、パスごとに 1 度だけ判定する。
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

    // トークンが、利用者のファイルにそのまま書かれたものかを判定する。
    // マクロの展開でなく、利用者のファイルにあれば true。
    private bool IsWrittenInUserFile(ShaderSyntaxToken token)
        => !token.IsFromMacroExpansion && IsUserFile(token.Source.FilePath);

    // 合成トークンを作る。
    // kind はトークンの種別。
    // text はトークンのテキスト。
    // location は位置の基準とするトークン。
    // 作成したトークン。
    private ShaderSyntaxToken CreateSyntheticToken(ShaderSyntaxKind kind, string text, ShaderSyntaxToken? location = null)
    {
        SourceText source = location?.Source ?? SourceText.From(string.Empty, "<合成>");
        TextSpan span = location?.Span ?? new TextSpan(0, 0);
        return new ShaderSyntaxToken(kind, source, span, text, isMissing: true);
    }

    // 数値リテラルのトークンを作る。
    // location は位置の基準とするトークン。
    // value は数値。
    // 作成したトークン。
    private static ShaderSyntaxToken CreateNumericToken(ShaderSyntaxToken location, int value)
        => new(ShaderSyntaxKind.NumericLiteralToken, location.Source, location.Span,
            value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // 文字列リテラルのトークンを作る。
    // value は文字列の中身。
    // location は位置の基準とするトークン。
    // 作成したトークン。
    private static ShaderSyntaxToken CreateStringToken(string value, ShaderSyntaxToken location)
        => new(ShaderSyntaxKind.StringLiteralToken, location.Source, location.Span, $"\"{value}\"",
            valueText: value);

    // 指令の行から診断の位置を求める。
    // line は指令の行のトークン。
    // directiveToken は指令名のトークン。行が空 (#define だけ) なら、ここを指す。
    // 診断の位置。
    private static Location GetDirectiveLocation(ImmutableArray<ShaderSyntaxToken> line, ShaderSyntaxToken directiveToken)
        => line.IsEmpty ? directiveToken.GetLocation() : line[0].GetLocation();

    // 診断を記録する。
    // location は報告位置。
    // arguments はメッセージ書式へ埋め込む引数。
    private void Report(DiagnosticDescriptor descriptor, Location location, params object?[] arguments)
        => _diagnostics.Add(Diagnostic.Create(descriptor, location, arguments));
}
