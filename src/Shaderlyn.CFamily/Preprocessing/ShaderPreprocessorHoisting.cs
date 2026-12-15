using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// 条件によって中身が変わるマクロを使っている文を、定義ごとに複製する (条件の巻き上げ)。
/// </summary>
/// <remarks>
/// <para>
/// <b>マクロ表は 1 つしかなく、展開も 1 回しか行わない。</b>
/// そのため <c>#ifdef _A</c> で <c>#define CTYPE float3</c>、<c>#else</c> で <c>float4</c> と定義したマクロは、
/// どちらか 1 つの構成の値でしか展開できない。
/// </para>
/// <para>
/// SuperC は、この状況を「その場に条件分岐が書かれていたのと同じ」と見なし、
/// 条件を使用箇所の外へ<b>巻き上げて</b>トークン列を分ける (Gazzillo &amp; Grimm, PLDI 2012)。
/// ここではそれを<b>文・宣言の単位</b>で行う。
/// 単位ごと複製すれば、並べた分岐と同じ形に収まり、構文解析もそのまま通る。
/// </para>
/// <code>
/// CTYPE color = Load(uv);
///
/// // 巻き上げた後 (それぞれに条件が付く)
/// float3 color = Load(uv);   // _A
/// float4 color = Load(uv);   // !_A
/// </code>
/// <para>
/// <b>単位を取り違えると構文木が壊れる。</b>
/// そのため、同じファイルのトークンだけで文の切れ目が見つかり、
/// その間に指令が 1 つも無い場合に限って行う。
/// </para>
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>複製する定義の数の上限。</summary>
    /// <remarks>
    /// <para>定義が多いマクロを複製すると、同じ文が何本も並ぶ。読み手にも解析にも重い。</para>
    /// <para>
    /// ただし、複製しないとそのシンボルを並べ直し、構成ごとに解析することになる。そのほうが重い。
    /// 以前は 4 通りまでで、HDRP の LayeredLitData.hlsl の <c>SAMPLER_NORMALMAP_IDX</c>
    /// (層ごとのキーワードで 16 通りに書き分け、使用する位置の条件で絞っても 5〜14 通り残る) を複製できず、
    /// 層のキーワードを並べ直していた。16 通りにすると、どの構成でも解析されない行が URP で 325 → 139、HDRP で 561 → 399 に減った。
    /// </para>
    /// </remarks>
    private const int MaxHoistedBranches = 16;

    /// <summary>複製する文の長さの上限 (トークン数)。</summary>
    private const int MaxHoistedUnitTokens = 512;

    /// <summary>試す切れ目の数の上限。</summary>
    /// <remarks>
    /// 切れ目を外すたびに、分岐の数だけ展開し直す。
    /// 当たりやすい順に並べてあるので、何度も外すならその形は諦めたほうが安い。
    /// </remarks>
    private const int MaxUnitEndCandidates = 4;

    /// <summary>巻き上げのために展開し直している最中かどうか。</summary>
    private bool _hoisting;

    /// <summary>今、定義ごとに複製しているマクロの名前。組み合わせごとに複製しているときは 2 つ以上。</summary>
    private readonly HashSet<string> _hoistingMacros = new(StringComparer.Ordinal);

    /// <summary>
    /// 並べなかった <c>#if</c>・<c>#elif</c> の条件を評価している間の、その指令と、連なりの状態を積んだか (<c>#elif</c> は積んである)。
    /// 本体を通して読んだ並べた分岐のマクロも、条件に書かれた名前と同じく扱う (<see cref="NoteMergedMacroUse"/>)。
    /// </summary>
    /// <remarks>
    /// Unreal の DualPixelVectorization.ush の <c>#if PLATFORM_SUPPORT_16BITS_DPV</c> (本体は <c>(PLATFORM_SUPPORTS_REAL_TYPES)</c>) は、
    /// 関数の定義を並べるマクロだけを書き分ける領域である。Platform.ush は並べた <c>#ifndef PLATFORM_SUPPORTS_REAL_TYPES</c> で既定の値を与える。
    /// 本体を通した名前だけをすぐ並べ直しにしていたので、補えた領域なのに PLATFORM_SUPPORTS_REAL_TYPES の値ごとの木を作っていた。
    /// </remarks>
    private (ShaderSyntaxToken Directive, bool Pushed)? _conditionRegion;

    /// <summary>今展開している複製の条件。</summary>
    private SymbolCondition _hoistingCondition = SymbolCondition.Always;

    /// <summary>
    /// 定義ごとに複製している最中に、並べ直すと決めたシンボル。どの複製も文になったときだけ確定する。
    /// </summary>
    /// <remarks>
    /// 文にならなかった複製は取り消して、別の切れ目か単位ごとの複製で展開し直す。そのときに改めて判断する。
    /// 取り消した試みの判断を残すと、展開し直した側では要らない並べ直しになる。
    /// </remarks>
    private readonly HashSet<string> _pendingHoistConflicts = new(StringComparer.Ordinal);

    /// <summary>
    /// 組み合わせごとに複製するときの、複製の数の上限。成り立たない組み合わせは数えない。
    /// </summary>
    /// <remarks>
    /// 1 つのマクロの上限 (<see cref="MaxHoistedBranches"/>) 以上にする。
    /// 2 通りのマクロを 2 つ使えば 4、3 つなら 8、4 通りのマクロを 2 つなら 16 になる。
    /// </remarks>
    private const int MaxHoistedCombinations = 16;

    /// <summary>
    /// 定義するマクロがコードで使われるために並べなかったシンボルと、その領域で定義したマクロ。
    /// </summary>
    /// <remarks>
    /// 使う箇所がすべて巻き上げられたなら、構成ごとに展開し直す必要は無い (<see cref="RestoreHoistedDeclines"/>)。
    /// </remarks>
    private readonly Dictionary<string, HashSet<string>> _hoistableDeclines = new(StringComparer.Ordinal);

    /// <summary><see cref="_hoistableDeclines"/> のどれかの領域で定義したマクロの名前。</summary>
    private readonly HashSet<string> _hoistableMacros = new(StringComparer.Ordinal);

    /// <summary>巻き上げ以外で展開された、<see cref="_hoistableMacros"/> のマクロ。</summary>
    private readonly HashSet<string> _unhoistedMacros = new(StringComparer.Ordinal);

    /// <summary>巻き上げでは補えない理由でも並べなかったシンボル。</summary>
    private readonly HashSet<string> _firmDeclines = new(StringComparer.Ordinal);

    /// <summary>巻き上げで補えない理由で並べなかったシンボルと、並べなかった指令の位置 (<see cref="ChooseByDefinitionCondition"/>)。</summary>
    private readonly HashSet<(string? File, int Start, string Symbol)> _firmDeclineSites = [];

    /// <summary>巻き上げで補えるかもしれない領域の、開始の指令と、その条件のシンボル。</summary>
    private readonly Dictionary<ShaderSyntaxToken, ImmutableArray<string>> _hoistableRegions = [];

    /// <summary>
    /// 巻き上げで補えるかもしれない領域 (開始の指令) が定義するマクロ。
    /// 同じ領域の <c>#elif</c> のシンボルも、このマクロの巻き上げで補えたかで決める。
    /// </summary>
    private readonly Dictionary<ShaderSyntaxToken, ImmutableArray<string>> _hoistableRegionMacros = [];

    /// <summary>
    /// 巻き上げで補えるかもしれない領域で求めた、同時に有効にする組。補えなかった場合にだけ記録する。
    /// </summary>
    /// <remarks>
    /// <c>multi_compile _A _B</c> の <c>#ifdef _A</c> の <c>#else</c> は、<c>_B</c> を有効にした構成でしか通らない。
    /// 補えたなら、その構成を作ってもどの木にも新しいものは載らない。
    /// </remarks>
    private readonly List<DeferredCombination> _deferredCombinations = [];

    /// <summary>
    /// 巻き上げで補えるかもしれない領域の条件で読んだ、並べた分岐で定義したマクロ。補えなかった場合にだけ並べ直す (<see cref="NoteMergedMacroConditionUse"/>)。
    /// </summary>
    private readonly List<DeferredConflict> _deferredConflicts = [];

    /// <summary>定義ごとに複製した回数。</summary>
    private int _hoistedUnits;

    /// <summary>文の切れ目を読み直した回数。</summary>
    private int _hoistRetries;

    /// <summary>どの切れ目でも文にならず、複製を諦めた回数。</summary>
    private int _hoistGiveUps;

    /// <summary>
    /// 巻き上げを行うかどうか。
    /// </summary>
    /// <remarks>
    /// <b>並べる相手がいなければ巻き上げない。</b>
    /// 複製した文はそれぞれ条件付きの領域になる。1 本の木に並べる経路でしか受け取れない形である。
    /// 構成を固定した解析 (<c>SemanticsOptions.FixedSymbolConfiguration</c>) や
    /// 構成ごとに展開する経路では、その構成の値で 1 通りに展開しなければならない。
    /// </remarks>
    private bool IsHoistingEnabled
        => _options.HoistConditionalMacros && !_options.BothBranchSymbols.IsEmpty;

    /// <summary>出力に出した丸括弧の深さ。文の切れ目を見分けるのに使う。</summary>
    private int _unitParenDepth;

    /// <summary>出力に出した角括弧の深さ。</summary>
    private int _unitBracketDepth;

    /// <summary>出力に出した、初期化の波括弧の深さ。</summary>
    private int _unitInitializerDepth;

    /// <summary>
    /// 文の始まりの目印。巻き上げるときに、この位置から展開し直す。
    /// </summary>
    /// <remarks>
    /// <see langword="null"/> は「今の文がどこから始まったか分からない」ことを表す。
    /// 取り込みや指令をまたいだ場合がそれにあたる。
    /// </remarks>
    private (TokenSource Source, int SourceIndex, int OutputIndex)? _unitAnchor;

    /// <summary>文の切れ目を覚える。</summary>
    /// <param name="token">これから出力へ足すトークン。</param>
    /// <remarks>
    /// <c>;</c> と波括弧で区切る。次の文はこの位置から始まる。
    /// マクロ展開の途中や、条件を付けている途中では目印を置かない。
    /// </remarks>
    private void NoteUnitBoundary(ShaderSyntaxToken token)
    {
        if (!IsHoistingEnabled)
        {
            return;
        }

        switch (token.Kind)
        {
            case ShaderSyntaxKind.OpenParenToken: _unitParenDepth++; break;
            case ShaderSyntaxKind.CloseParenToken: _unitParenDepth--; break;
            case ShaderSyntaxKind.OpenBracketToken: _unitBracketDepth++; break;
            case ShaderSyntaxKind.CloseBracketToken: _unitBracketDepth--; break;

            // 初期化の波括弧 (float4 c = { 1, 2, 3, 4 };) は文の途中にある。切れ目にしない。
            // 切れ目にすると、条件で足した要素を含む文を、波括弧の内側からしか複製できない。
            case ShaderSyntaxKind.OpenBraceToken
                when _unitInitializerDepth > 0
                     || (_output.Count > 0 && _output[^1].Kind is ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.CommaToken):
                _unitInitializerDepth++;
                return;

            case ShaderSyntaxKind.CloseBraceToken when _unitInitializerDepth > 0:
                _unitInitializerDepth--;
                return;

            default: break;
        }

        // 括弧の中の ; は文の切れ目ではない。for (uint i = 0; i < N; i++) がその形である。
        if (_unitParenDepth != 0
            || _unitBracketDepth != 0
            || token.Kind is not (ShaderSyntaxKind.SemicolonToken
                or ShaderSyntaxKind.OpenBraceToken
                or ShaderSyntaxKind.CloseBraceToken))
        {
            return;
        }

        NoteClosedIfStatement(token);

        TokenSource source = CurrentSource;

        // 目印はこの記号の「次」である。まだ出力へ足していないので、どちらも 1 つ進める。
        _unitAnchor = source.IsFile
            ? (source, source.Index + 1, _output.Count + 1)
            : null;
        PlaceRewriteAnchor(_unitAnchor, resumeAt: _output.Count + 1);
    }

    /// <summary>
    /// 指令の行の後ろへ、文の始まりの目印を進める。
    /// </summary>
    /// <remarks>
    /// <b>その文のトークンをまだ 1 つも出していないときだけ進める。</b>
    /// 文の途中に指令があると、指令より後ろだけを複製することになり、複製した断片が文にならない。
    /// </remarks>
    private void MoveUnitAnchorPastDirective()
    {
        if (!IsHoistingEnabled)
        {
            return;
        }

        if (_unitAnchor is { } anchor && anchor.OutputIndex != _output.Count)
        {
            _unitAnchor = null;
            return;
        }

        TokenSource source = CurrentSource;

        _unitAnchor = source.IsFile && !IsSkipping
            ? (source, source.Index, _output.Count)
            : null;

        // 書き換えの目印は、文のトークンをまだ出していないときだけ進める (指令をまたいでも消さない)。
        // 並べない領域を開く指令をまたぐときは、またぐ前の目印も覚える (_rewriteAnchorBeforeFixed)。
        // その領域の #else・#elif をまたいでも残す (前の分岐は読み飛ばして、何も出していない)。閉じる指令 (条件ブロックが減る) をまたいだら捨てる。
        // 閉じた領域の通った分岐の記録 (_closedFixedBranches) は、目印を置くたびに捨てるので、残すと単位の中で両方の分岐を数える。
        if (_rewriteAnchor is { } rewrite ? rewrite.OutputIndex == _output.Count : _rewriteResumeOutput == _output.Count)
        {
            RewriteAnchor? outer = _rewriteAnchorBeforeFixed is { } kept && kept.OutputIndex == _output.Count && _conditionals.Count >= _rewriteMoveDepth
                ? kept
                : _rewriteAnchor;
            bool insideFixed = outer is { } start
                               && _conditionals.Count > start.Depth
                               && _conditionals.Skip(start.Depth).All(state => state is { Folded: false, KeptCondition: null });

            PlaceRewriteAnchor(_unitAnchor, resumeAt: _output.Count);
            _rewriteAnchorBeforeFixed = insideFixed ? outer : null;
            _rewriteMoveDepth = _conditionals.Count;
        }
    }

    /// <summary>
    /// 取り込んだファイルを読み終えたので、取り込んだ側の今の位置へ、文の始まりの目印を置く。
    /// </summary>
    /// <remarks>
    /// <b>ヘッダは文の切れ目で終わる。</b>
    /// 置かずにいると、目印はヘッダの中に残り、<c>#include</c> の直後の文は、条件で中身が変わるマクロを使用していても複製されない。
    /// 取り込みの結果を使い回したときも同じである (目印が消える)。
    /// 括弧が閉じていなければ置かない。
    /// </remarks>
    private void MoveUnitAnchorPastInclude()
    {
        if (!IsHoistingEnabled || _sources.Count == 0)
        {
            return;
        }

        TokenSource source = CurrentSource;

        _unitAnchor = source.IsFile && !IsSkipping && _unitParenDepth == 0 && _unitBracketDepth == 0 && _unitInitializerDepth == 0
            ? (source, source.Index, _output.Count)
            : null;

        // 文の途中で取り込んだ場合は、書き換えの目印も使用しない。単位を前処理し直すと、もう一度取り込む。
        PlaceRewriteAnchor(_unitAnchor);
    }

    /// <summary>
    /// マクロの展開を読み終えてファイルへ戻ったとき、展開が文の切れ目で終わっていれば、ファイルの今の位置へ文の始まりの目印を置く。
    /// </summary>
    /// <remarks>
    /// 展開から出た <c>;</c> と <c>{</c> では目印を置かない (<see cref="NoteUnitBoundary"/>。ファイルの位置が無い)。
    /// 置かずにいると、<c>CBUFFER_START(UnityTerrain)</c> (<c>cbuffer UnityTerrain {</c> に展開する) の直後のメンバーは、
    /// 条件で中身が変わるマクロを使用していても複製されない (HDRP の TerrainLitData.hlsl の <c>UNITY_TERRAIN_CB_VARS</c>。
    /// _TERRAIN_8_LAYERS で書き分けたメンバーの並びを 1 通りで展開し、_TERRAIN_8_LAYERS を並べ直していた)。
    /// <para>
    /// <c>}</c> では、ファイルの次のトークンが <c>else</c>・<c>while</c> 以外の名前の場合だけ置く。初期化の波括弧を閉じたのなら、次は <c>;</c> か <c>,</c> である。
    /// Unreal の DualPixelVectorization.ush は、関数の定義を並べるマクロの呼び出しを続けて書く
    /// (<c>DEFINE_DPV_FUNCTION_FOR_FLOAT_VECTORS(DEFINE_DPV_FUNCTION_VECTOR)</c> / <c>DEFINE_DPV_FUNCTION_FOR_HALF_VECTORS(DEFINE_DPV_FUNCTION_VECTOR)</c>)。
    /// 置かないと、2 つ目の呼び出し (PLATFORM_SUPPORTS_REAL_TYPES で中身が変わる) を複製できず、PLATFORM_SUPPORTS_REAL_TYPES の値ごとの木を作っていた。
    /// </para>
    /// </remarks>
    private void MoveUnitAnchorPastExpansion()
    {
        if (!IsHoistingEnabled
            || _hoisting
            || _sources.Count == 0
            || !CurrentSource.IsFile
            || IsSkipping
            || _output.Count == 0
            || !(_output[^1].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken
                 || (_output[^1].Kind == ShaderSyntaxKind.CloseBraceToken && StartsStatementAfterBrace(CurrentSource)))
            || _unitParenDepth != 0
            || _unitBracketDepth != 0
            || _unitInitializerDepth != 0)
        {
            return;
        }

        TokenSource source = CurrentSource;
        _unitAnchor = (source, source.Index, _output.Count);

        static bool StartsStatementAfterBrace(TokenSource source)
            => source.Index < source.Tokens.Length
               && source.Tokens[source.Index] is { Kind: ShaderSyntaxKind.IdentifierToken } next
               && !next.TextIs("else")
               && !next.TextIs("while");
    }

    /// <summary>
    /// 条件によって中身が変わるマクロなら、その文を定義ごとに複製する。
    /// </summary>
    /// <returns>複製した場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 複製できない形 (文の切れ目が見つからない、間に指令がある、定義が多すぎる) では何もしない。
    /// その場合は今までどおり 1 つの構成の値で展開する。
    /// </para>
    /// <para>
    /// <b>並べた分岐の中でも複製する。</b>
    /// 複製の条件は、分岐の条件と定義の条件の論理積にする。分岐の条件と同時に成り立たない定義は複製しない。
    /// 以前は並べた分岐の中では複製せず、ヘッダが並べた分岐で書き分けたマクロをそこで使用すると、
    /// そのシンボルを並べ直して構成ごとに展開していた。
    /// </para>
    /// </remarks>
    private bool TryHoistConditionalMacro()
    {
        if (!IsHoistingEnabled || _hoisting)
        {
            return false;
        }

        ShaderSyntaxToken nameToken = PeekToken()!;

        // 目印が並べない領域の指令で消えた単位は、その領域を通った分岐だけにして書き換えてから複製する (TryRewriteThroughFixedRegions)。
        bool anchored = _unitAnchor is { } unitAnchor && ReferenceEquals(unitAnchor.Source, CurrentSource);

        if ((_conditionalMacros.Count == 0 && _headerDefinitions.RawCount == 0)
            || (!anchored && !HasFixedRegionsAfterRewriteAnchor()))
        {
            return false;
        }

        // 文に書かれた名前そのものが条件で中身の変わるマクロでなくても、
        // その本体を通して参照していれば、そのマクロの定義ごとに複製する (#define APPLY BODY の APPLY)。
        // 関数形式マクロの実引数に書かれていても同じである (SAMPLE_TEXTURE2D(_MaskMap, SAMPLER_MASKMAP_IDX, uv))。
        string? hoisted = GetHoistableDefinitions(nameToken.Text, anyCount: true) is not null
            ? nameToken.Text
            : FindHoistableThroughMacros(nameToken.Text) ?? FindHoistableInArguments(nameToken.Text);

        // 条件ごとの定数のマクロ (どの定義も整数のリテラル 1 つ) は、文を複製せずにリテラルに残す (ConstantChoicesOf)。
        // 複製すると、複製した宣言どうし (float w[3] と float w[5]) を同じ名前の別の宣言として扱い、値を見る判定 (配列の長さの比較) が抜ける。
        if (hoisted is not null && _macros.TryGetValue(hoisted, out MacroDefinition? constant) && !ConstantChoicesOf(constant).IsDefault)
        {
            return false;
        }

        // 並べた分岐の中の場合は、分岐の条件と同時に成り立つ定義だけを複製する。上限もその数と比較する。
        // 並べた分岐の中で取り込んだヘッダの中 (一番内側はインクルードガード) も、並べた分岐の中として範囲を区切る (IsInsideKeptBranch)。
        // 区切らないと、複製の後ろへ範囲の始まりだけが進み、複製の手前のトークン (関数の頭) に分岐の条件が付かなかった
        // (HDRP の FinalPass.shader が #if defined(HDR_ENCODING) の中で取り込む HDROutput.hlsl で、値を返さない経路があると報告した)。
        bool inKeptBranch = IsInsideKeptBranch;
        SymbolCondition enclosing = CurrentCondition;

        // 単位ごとの複製で定義を差し替えている最中のマクロは、分岐の条件の下の定義になっている。複製し直さない。
        if (hoisted is null
            || IsUnitHoisting(hoisted)
            || GetHoistableDefinitions(hoisted, checkCallForm: hoisted == nameToken.Text, within: enclosing) is not { } branches)
        {
            return false;
        }

        if (_unitAnchor is not { } anchor || !anchored)
        {
            return TryRewriteThroughFixedRegions();
        }

        ImmutableArray<int> candidates = [.. EnumerateUnitEnds(anchor.Source, anchor.SourceIndex)];

        // 文の途中に指令があれば、単位ごと複製する。
        if (candidates.IsEmpty)
        {
            return TryHoistUnitWithDirectives(anchor, hoisted, branches, enclosing, nameToken);
        }

        // 並べた分岐の中の場合は、文の手前までを分岐の条件の範囲として閉じる。複製はそれぞれの条件の範囲になる。
        if (inKeptBranch)
        {
            CloseConditionalRangeAt(anchor.OutputIndex);
        }

        int regionCount = _conditionalRegions.Count;
        int diagnosticCount = _diagnostics.Count;

        foreach (int unitEnd in candidates)
        {
            // ここまでに出した分は、分岐ごとに出し直す。
            _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);
            anchor.Source.Index = unitEnd;

            ImmutableArray<ShaderSyntaxToken> unit = TakeUnit(anchor, unitEnd);
            List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> combined =
                ExcludeUnchosen(WithinCondition(CombineWithOtherMacros(hoisted, branches, unit, enclosing), enclosing));

            if (combined.Count == 0)
            {
                break;
            }

            if (TryExpandBranches(unit, combined))
            {
                _hoistedUnits++;
                MoveUnitAnchorPastUnit(anchor.Source);
                _conditionalRangeStart = _output.Count;

                if (inKeptBranch)
                {
                    SplitEnclosingBranchRanges();
                }

                return true;
            }

            _hoistRetries++;

            // どこかの分岐が文にならなかった。切れ目の見当が違う。
            // 記号の数え方で決めた切れ目は、マクロが括弧や ; を作ると当てにならない。
            // 取り消して、次の切れ目で読み直す。
            _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);
            _conditionalRegions.RemoveRange(regionCount, _conditionalRegions.Count - regionCount);
            _diagnostics.RemoveRange(diagnosticCount, _diagnostics.Count - diagnosticCount);
        }

        // どの切れ目でも文にならなかった。指令の手前で切ったか、マクロが括弧を開いている (LIGHT_LOOP_BEGIN)。単位ごと複製する。
        _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);

        if (TryHoistUnitWithDirectives(anchor, hoisted, branches, enclosing, nameToken))
        {
            return true;
        }

        // 並べるのを諦め、1 通りで展開する。
        // 並べた分岐の中の場合は、展開したトークンは分岐の条件の範囲に入れたままにする。
        _hoistGiveUps++;
        _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);
        anchor.Source.Index = candidates[0];
        ExpandTokensAsUnit(TakeUnit(anchor, candidates[0]));

        MoveUnitAnchorPastUnit(anchor.Source);

        if (!inKeptBranch)
        {
            _conditionalRangeStart = _output.Count;
        }

        return true;
    }

    /// <summary>複製する分岐を、囲む条件の下で成り立つものに絞り、条件に囲む条件を掛ける。</summary>
    /// <param name="branches">複製する分岐。</param>
    /// <param name="enclosing">囲む並べた分岐の条件。並べた分岐の外の場合は「常に」。</param>
    /// <returns>絞った分岐。</returns>
    private List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> WithinCondition(
        List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> branches,
        SymbolCondition enclosing)
    {
        if (enclosing.IsAlways)
        {
            return branches;
        }

        List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> within = [];

        foreach ((SymbolCondition condition, ImmutableArray<(string Name, MacroDefinition? Definition)> definitions) in branches)
        {
            SymbolCondition both = _options.SymbolConstraints.Apply(enclosing.And(condition));

            if (!both.IsNever && (both.IsUnknown || _options.SymbolConstraints.IsPossible(both)))
            {
                within.Add((both, definitions));
            }
        }

        return within;
    }

    /// <summary>
    /// 並べずに分岐を選んだ囲む領域の中では、通らない複製を外す (<see cref="FixChosenSymbols"/>)。
    /// </summary>
    /// <param name="branches">複製する分岐。</param>
    /// <returns>外した分岐。</returns>
    /// <remarks>
    /// 複製する箇所でだけ外す。領域を並べるかの判定 (<see cref="IsCoveredByHoisting"/>) で外すと、
    /// 定義が 1 つに決まったマクロを「複製で補えない」と数え、領域を並べなくなる (URP の Lit.shader で、ヘッダの領域を並べず、構成の上限を超えた)。
    /// </remarks>
    private List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> ExcludeUnchosen(
        List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> branches)
        => [.. branches.Where(b => !FixChosenSymbols(b.Condition).IsNever)];

    /// <summary>条件付きの範囲を、出力のその位置までで閉じる。</summary>
    /// <param name="end">閉じる位置 (この位置は含まない)。</param>
    private void CloseConditionalRangeAt(int end)
    {
        if (end > _conditionalRangeStart)
        {
            _conditionalRegions.Add(
                new ConditionalTokenRange(
                    _conditionalRangeStart,
                    end - _conditionalRangeStart,
                    _options.SymbolConstraints.Apply(LocatedCondition)));
        }

        _conditionalRangeStart = end;
    }

    /// <summary>
    /// 囲む並べた分岐の範囲が、複製で区切られたことを覚える。分岐全体の範囲も記録させる (<see cref="CloseBranchRange"/>)。
    /// </summary>
    /// <remarks>入れ子の <c>#if</c> が区切ったときと同じである。分岐をまたぐノード (複製を含む関数) にも条件が付く。</remarks>
    private void SplitEnclosingBranchRanges()
    {
        foreach (ConditionalState state in _conditionals)
        {
            state.BranchSplit |= state.BranchStart is not null;
        }
    }

    /// <summary>
    /// 展開し直した文の次へ、文の始まりの目印を置く。
    /// </summary>
    /// <param name="source">文を読んだトークンソース。読み終えた位置を指している。</param>
    /// <remarks>
    /// <b>次の文もそこから始まる。</b>
    /// 展開し直した文のトークンは積んだソースから出すので、切れ目の目印は置かれない
    /// (<see cref="NoteUnitBoundary"/> はファイルのトークンにだけ置く)。
    /// 置かずにいると、続けて書いた次の文は、条件で中身が変わるマクロを使っていても複製されない
    /// (<c>CTYPE d = 1; VTYPE e = 1;</c> の 2 つ目)。
    /// </remarks>
    private void MoveUnitAnchorPastUnit(TokenSource source)
    {
        _unitAnchor = (source, source.Index, _output.Count);
        PlaceRewriteAnchor(_unitAnchor);

        // 文は括弧が閉じたところで終わっている。展開し直した分を数えた深さは捨てる。
        // 手前の部分は 1 度出してから分岐ごとに出し直すので、数えたままだと深さがずれる。
        _unitParenDepth = 0;
        _unitBracketDepth = 0;
        _unitInitializerDepth = 0;
    }

    /// <summary>目印からその位置までのトークンを取り出す。</summary>
    /// <param name="anchor">文の始まりの目印。</param>
    /// <param name="end">終わりの位置 (この位置は含まない)。</param>
    /// <returns>取り出したトークン。</returns>
    private static ImmutableArray<ShaderSyntaxToken> TakeUnit(
        (TokenSource Source, int SourceIndex, int OutputIndex) anchor,
        int end)
        => [.. anchor.Source.Tokens.Skip(anchor.SourceIndex).Take(end - anchor.SourceIndex)];

    /// <summary>
    /// 文の中にある、ほかの条件で中身の変わるマクロも含めて、定義の組み合わせごとの分岐を作る。
    /// </summary>
    /// <param name="hoisted">複製のきっかけになったマクロ。</param>
    /// <param name="branches">そのマクロの分岐。</param>
    /// <param name="unit">複製する文のトークン。</param>
    /// <param name="enclosing">囲む並べた分岐の条件。ほかのマクロの定義も、この条件と同時に成り立つものに絞る。</param>
    /// <returns>分岐ごとの条件と、そのとき使う各マクロの定義。</returns>
    /// <remarks>
    /// <para>
    /// <b>1 つの文に条件で中身の変わるマクロが 2 つあれば、定義の組み合わせごとに複製する。</b>
    /// <code>
    /// VTYPE n = SCALE * v;   // VTYPE は _NORMALMAP で、SCALE は _DETAIL で変わる
    /// </code>
    /// 1 つだけ複製すると、もう一方はどれか 1 つの構成の値で展開される。
    /// そのシンボルは構成ごとの展開に回り、名前 (<c>_DetailScale</c>) と数値 (<c>1.0</c>) のように
    /// 同じ位置が別の種類の式になると、木の対応が取れず CF0103 になっていた。
    /// </para>
    /// <para>
    /// 組み合わせの条件は各定義の条件の論理積で、宣言の制約で成り立たない組み合わせは作らない。
    /// </para>
    /// <para>
    /// <b>上限を超えるマクロだけを組み合わせから外す。</b>
    /// 加えると組み合わせが <see cref="MaxHoistedCombinations"/> を超えるマクロは加えず、
    /// 残りのマクロで組み合わせる (外したマクロは今までどおり構成ごとの展開に回る)。
    /// 以前は 1 つでも超えると、きっかけのマクロだけを複製し、上限に収まるほかのマクロも構成ごとの展開に回していた
    /// (Unreal の SSDSpatialAccumulation.usf の <c>OutputMultiplexedSignal(SignalOutput_UAVs_0, …, SignalOutput_UAVs_3, CONFIG_SIGNAL_OUTPUT_LAYOUT, …)</c>。
    /// 条件の分け方が 4 つあり、<c>SignalOutput_UAVs_2</c>・<c>SignalOutput_UAVs_3</c> の定義の条件のシンボルを並べ直していた)。
    /// </para>
    /// <para>
    /// <b>上限は、成り立つ組み合わせの数だけで比較する。</b>
    /// 同じ領域で書き分けたマクロ (定義の条件の分け方が同じ) は、組み合わせても成り立つ組み合わせが増えない
    /// (Unity の EntityLighting.hlsl は 1 つの <c>#if</c> で TEXTURE2D_LIGHTMAP_PARAM・LIGHTMAP_EXTRA_ARGS・SAMPLE_TEXTURE2D_LIGHTMAP などを書き分ける)。
    /// 以前は分け方の数も 3 までに限り、HDRP の TerrainLit_Splatmap.hlsl の深度のパスの <c>SampleResults(0, blendMasks0.x);</c>
    /// (<c>OVERRIDE_SPLAT_SAMPLER_NAME</c>・<c>sampler_Splat0</c>・_NORMALMAP・_MASKMAP の 4 つの分け方) で、_MASKMAP で書き分けたマクロを 1 通りで展開していた。
    /// </para>
    /// </remarks>
    private List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> CombineWithOtherMacros(
        string hoisted,
        List<(SymbolCondition Condition, MacroDefinition? Definition)> branches,
        ImmutableArray<ShaderSyntaxToken> unit,
        SymbolCondition enclosing)
    {
        List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> single =
            [.. branches.Select(b => (b.Condition, ImmutableArray.Create<(string Name, MacroDefinition? Definition)>((hoisted, b.Definition))))];

        List<string> others = [.. CollectHoistableMacros(unit).Where(name => !string.Equals(name, hoisted, StringComparison.Ordinal))];

        if (others.Count == 0)
        {
            return single;
        }

        List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> combined = single;

        foreach (string other in others)
        {
            if (GetHoistableDefinitions(other, checkCallForm: false, within: enclosing) is not { } otherBranches)
            {
                continue;
            }

            List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> next = [];

            foreach ((SymbolCondition condition, ImmutableArray<(string Name, MacroDefinition? Definition)> definitions) in combined)
            {
                foreach ((SymbolCondition otherCondition, MacroDefinition? otherDefinition) in otherBranches)
                {
                    SymbolCondition both = _options.SymbolConstraints.Apply(condition.And(otherCondition));

                    if (both.IsNever || (!both.IsUnknown && !_options.SymbolConstraints.IsPossible(both)))
                    {
                        continue;
                    }

                    next.Add((both, definitions.Add((other, otherDefinition))));
                }
            }

            if (next.Count > MaxHoistedCombinations)
            {
                continue;
            }

            combined = next;
        }

        return combined;
    }

    /// <summary>
    /// 関数形式マクロの呼び出しで、本体の <c>##</c> が実引数をつないで作る名前を集める。
    /// </summary>
    /// <param name="macro">呼び出すマクロ。</param>
    /// <param name="tokens">呼び出しを含むトークン列。</param>
    /// <param name="open">呼び出しの開き括弧の位置。</param>
    /// <returns>つないで作る識別子。1 つの識別子か数値ではない実引数や、マクロの名前の実引数をつなぐものは含めない。</returns>
    /// <remarks>
    /// <para>
    /// 書かれた実引数のトークンをそのままつなぐ。FXC は展開した実引数をつなぐので (C の規則では展開しない)、
    /// 実引数がマクロの名前の場合は、つないだ名前を決めずに含めない。
    /// </para>
    /// <para>
    /// HDRP の LayeredLitData.hlsl は <c>#define ADD_IDX(Name) Name##0</c> と定義し、LitDataIndividualLayer.hlsl の
    /// <c>ADD_IDX(_SmoothnessRemapMin)</c> から、DOTS_INSTANCING_ON で書き分けた <c>_SmoothnessRemapMin0</c> を作る。
    /// 文に書かれた名前にも実引数にも書き分けたマクロが現れないので、見ないと文を複製せずに 1 通りで展開し、DOTS_INSTANCING_ON を並べ直していた。
    /// </para>
    /// </remarks>
    private List<string> CollectPastedNames(MacroDefinition macro, ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        List<string> names = [];
        ImmutableArray<ShaderSyntaxToken> body = macro.Body;

        if (!macro.IsFunctionLike || !body.Any(t => t.Kind == ShaderSyntaxKind.HashHashToken))
        {
            return names;
        }

        int index = open + 1;

        if (ReadArgumentsFromList(tokens, ref index) is not { } arguments)
        {
            return names;
        }

        for (int i = 0; i + 2 < body.Length; i++)
        {
            if (body[i + 1].Kind != ShaderSyntaxKind.HashHashToken)
            {
                continue;
            }

            System.Text.StringBuilder text = new();
            bool pastable = Append(body[i], text);

            while (i + 2 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.HashHashToken)
            {
                pastable &= Append(body[i + 2], text);
                i += 2;
            }

            if (pastable && text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_'))
            {
                names.Add(text.ToString());
            }
        }

        return names;

        bool Append(ShaderSyntaxToken token, System.Text.StringBuilder text)
        {
            int parameter = token.Kind == ShaderSyntaxKind.IdentifierToken ? macro.Parameters.IndexOf(token.Text) : -1;

            if (parameter < 0)
            {
                if (token.Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken
                    && token.Text != MacroDefinition.VariadicArgumentName)
                {
                    text.Append(token.Text);
                    return true;
                }

                return false;
            }

            ImmutableArray<ShaderSyntaxToken> argument = parameter < arguments.Length ? arguments[parameter] : [];

            if (argument.IsEmpty)
            {
                return true;
            }

            if (argument.Length == 1
                && argument[0].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken
                && !_macros.ContainsKey(argument[0].Text))
            {
                text.Append(argument[0].Text);
                return true;
            }

            return false;
        }
    }

    /// <summary>文のトークンに現れる、条件で中身の変わるマクロを集める。本体を通して参照するものも含める。</summary>
    /// <param name="unit">文のトークン。</param>
    /// <returns>見つかったマクロの名前。現れた順。</returns>
    private List<string> CollectHoistableMacros(ImmutableArray<ShaderSyntaxToken> unit)
    {
        List<string> found = [];
        HashSet<string> visited = new(StringComparer.Ordinal);

        for (int i = 0; i < unit.Length; i++)
        {
            ShaderSyntaxToken token = unit[i];

            if (token.Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            // 関数形式マクロは、呼び出しの形で書かれていなければ展開されない。
            bool isCall = i + 1 < unit.Length && unit[i + 1].Kind == ShaderSyntaxKind.OpenParenToken;

            if (!visited.Add(token.Text))
            {
                // 同じマクロでも、呼び出しごとにつなぐ実引数が違う (ADD_IDX(_SmoothnessRemapMin) と ADD_IDX(_SmoothnessRemapMax))。
                if (isCall && _macros.TryGetValue(token.Text, out MacroDefinition? again) && again.IsFunctionLike)
                {
                    AddPasted(again, i + 1);
                }

                continue;
            }

            if (GetHoistableDefinitions(token.Text, checkCallForm: false, anyCount: true) is { } definitions)
            {
                found.Add(token.Text);
                WalkDefinitions(definitions, depth: 1);
                continue;
            }

            if (_macros.TryGetValue(token.Text, out MacroDefinition? macro) && (!macro.IsFunctionLike || isCall))
            {
                if (macro.IsFunctionLike)
                {
                    AddPasted(macro, i + 1);
                }

                Walk(macro, depth: 1);
            }
        }

        return found;

        // 本体の ## が実引数をつないで作る名前も、展開されて文に現れる (CollectPastedNames)。
        void AddPasted(MacroDefinition macro, int open)
        {
            foreach (string pasted in CollectPastedNames(macro, unit, open))
            {
                if (!visited.Add(pasted))
                {
                    continue;
                }

                if (GetHoistableDefinitions(pasted, checkCallForm: false, anyCount: true) is { } definitions)
                {
                    found.Add(pasted);
                    WalkDefinitions(definitions, depth: 1);
                }
                else if (_macros.TryGetValue(pasted, out MacroDefinition? inner))
                {
                    Walk(inner, depth: 1);
                }
            }
        }

        void Walk(MacroDefinition macro, int depth)
        {
            if (depth > MaxHoistLookupDepth)
            {
                return;
            }

            foreach (ShaderSyntaxToken token in macro.Body)
            {
                if (token.Kind != ShaderSyntaxKind.IdentifierToken || !visited.Add(token.Text))
                {
                    continue;
                }

                if (GetHoistableDefinitions(token.Text, checkCallForm: false, anyCount: true) is { } definitions)
                {
                    found.Add(token.Text);
                    WalkDefinitions(definitions, depth + 1);
                }
                else if (_macros.TryGetValue(token.Text, out MacroDefinition? inner))
                {
                    Walk(inner, depth + 1);
                }
            }
        }

        // 書き分けたマクロは、どの定義の本体も見る。マクロ表の定義の本体だけを見ると、ほかの定義の本体で使用する書き分けたマクロを組み合わせに加えず、
        // その複製の中の展開で並べ直していた (URP の LIGHT_LOOP_BEGIN は _CLUSTER_LIGHT_LOOP の側の本体だけが CLUSTER_LIGHT_LOOP_SUBTRACTIVE_LIGHT_CHECK を使用する)。
        void WalkDefinitions(List<(SymbolCondition Condition, MacroDefinition? Definition)> definitions, int depth)
        {
            foreach ((_, MacroDefinition? definition) in definitions)
            {
                if (definition is not null)
                {
                    Walk(definition, depth);
                }
            }
        }
    }

    /// <summary>
    /// 定義ごとに展開し、どれも文になったかを返す。
    /// </summary>
    /// <param name="unit">展開するトークン。</param>
    /// <param name="branches">複製する分岐。分岐ごとの条件と、そのとき使う各マクロの定義。</param>
    /// <returns>どの分岐も文になった場合は <see langword="true"/>。</returns>
    private bool TryExpandBranches(
        ImmutableArray<ShaderSyntaxToken> unit,
        List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> branches)
    {
        bool complete = true;

        // 元の定義は、展開し終えたら戻す。
        List<(string Name, MacroDefinition? Definition)> saved =
            [.. branches[0].Definitions.Select(d => (d.Name, _macros.GetValueOrDefault(d.Name)))];

        _hoisting = true;
        _hoistingMacros.Clear();
        _hoistingMacros.UnionWith(saved.Select(s => s.Name));
        _pendingHoistConflicts.Clear();

        foreach ((SymbolCondition condition, ImmutableArray<(string Name, MacroDefinition? Definition)> definitions) in branches)
        {
            foreach ((string name, MacroDefinition? definition) in definitions)
            {
                SetMacro(name, definition, recordCondition: false);
            }

            _hoistingCondition = condition;


            // 複製ごとに別のトークンを使う。同じインスタンスを並べると、
            // どのノードがどの複製のものかを、位置からもトークンからも引けなくなる。
            int start = _output.Count;
            int diagnostics = _diagnostics.Count;
            ExpandTokensAsUnit([.. unit.Select(t => t.Duplicate())]);

            if (_output.Count > start)
            {
                _conditionalRegions.Add(
                    new ConditionalTokenRange(start, _output.Count - start, condition) { IsHoisted = true });
            }

            // 展開で誤りが出た複製 (引数の個数が定義と合わない呼び出しなど) は、その構成では文にならない。
            // 定義の条件を追い切れていないことが多い (呼ぶ側も同じ条件で引数を書き分けている)。複製をやめ、今までどおり展開する。
            complete &= IsSelfContained(start, _output.Count) && _diagnostics.Count == diagnostics;
        }

        _hoisting = false;
        _hoistingMacros.Clear();
        _hoistingCondition = SymbolCondition.Always;

        if (complete && _pendingHoistConflicts.Count > 0)
        {
            AddMergedMacroConflicts([.. _pendingHoistConflicts]);
        }

        _pendingHoistConflicts.Clear();

        foreach ((string name, MacroDefinition? definition) in saved)
        {
            SetMacro(name, definition, recordCondition: false);
        }

        return complete;
    }

    /// <summary>
    /// 出力のその範囲が、文・宣言として閉じているかを判定する。
    /// </summary>
    /// <param name="start">範囲の開始位置。</param>
    /// <param name="end">範囲の終了位置 (この位置は含まない)。</param>
    /// <returns>閉じていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>複製してよかったかは、複製してみるまで分からない。</b>
    /// 展開前のトークンで文の切れ目を探しているので、マクロの本体が括弧を開いたまま終わっていると
    /// (<c>#define BEGIN struct Foo {</c> のような書き方)、複製した断片は文にならない。
    /// 崩れていれば巻き上げを取り消す。
    /// </para>
    /// <para>
    /// <b>判定は構文解析に任せる。</b>
    /// 括弧の数と末尾の記号では足りない。
    /// <c>float v = ;</c> は括弧が釣り合い末尾も <c>;</c> だが、文ではない
    /// (<see cref="ShaderLanguageOptions.IsCompleteUnits"/>)。
    /// 言語 (<see cref="PreprocessorOptions.Language"/>) が無ければ判定できないので、巻き上げを取り消す。
    /// </para>
    /// </remarks>
    private bool IsSelfContained(int start, int end)
        => _options.Language?.IsCompleteUnits([.. _output.Skip(start).Take(end - start)]) == true;

    /// <summary>
    /// その名前が、定義ごとに複製すべきマクロかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>複製する分岐。複製しない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 条件付きで覚えた定義が 2 つ以上あり、中身が違い、条件が分かっている場合に複製する。
    /// 定義がどの構成も覆っていなければ、「どの定義も無い」分岐も作る。
    /// </para>
    /// <para>
    /// <b>関数形式マクロも複製する。</b>
    /// 引数は文の単位の中に入っているので、分岐ごとに展開し直せば、その定義の引数として読まれる。
    /// ただし、どの定義も関数形式で、次が <c>(</c> でなければ展開されない。
    /// そのときはどの分岐も同じトークン列になるので、複製しない。
    /// </para>
    /// <para>
    /// 別のマクロの本体を通して参照しているときは、呼び出しの形かを確かめない (<paramref name="checkCallForm"/>)。
    /// 次のトークンは外側のマクロの後ろであり、内側のマクロの後ろではない。
    /// </para>
    /// <para>
    /// <b>複製の数の上限 (<see cref="MaxHoistedBranches"/>) は、使用する位置の条件で絞ってから比較する</b> (<paramref name="within"/>)。
    /// HDRP の LayeredLitData.hlsl は、層ごとのサンプラーを <c>#if</c>・<c>#elif</c> で 4 つ以上に書き分け、
    /// LitDataIndividualLayer.hlsl はそれを層のキーワードの <c>#ifdef</c> の中で使用する。
    /// 分岐の条件と同時に成り立つ定義は、多くの場合、上限より少ない。
    /// <paramref name="within"/> を渡さない場合は、絞らずに上限と比較する。
    /// 複製のきっかけを探すときだけは、上限と比較しない (<paramref name="anyCount"/>)。きっかけが見つかってから、使用する位置の条件で絞って比較する。
    /// </para>
    /// <para>
    /// <b>領域を並べるかを決める判定 (<see cref="IsCoveredByHoisting"/>) では、上限と比較する。</b>
    /// その時点では使用する位置が不明なので、絞れるかも不明である。
    /// 比較しないと、上限を超えるマクロを定義する領域も並べ、使用する位置で複製できずに並べ直しになる
    /// (URP の Shadows.hlsl の <c>SAMPLE_SHADOWMASK</c>)。
    /// </para>
    /// </remarks>
    /// <param name="checkCallForm">関数形式マクロが呼び出しの形で書かれているかを確かめるかどうか。</param>
    /// <param name="anyCount">定義の数を上限と比較しないかどうか。<paramref name="within"/> を渡した場合は使用しない。</param>
    /// <param name="within">使用する位置の条件 (囲む並べた分岐の条件)。渡した場合は、この条件と同時に成り立つ分岐に絞り、条件を掛け合わせて返す。</param>
    /// <param name="inCondition">
    /// <c>#if</c> の条件を読むために求めるかどうか。その場合は、解析しているファイルの条件付きの 1 つだけの定義を返さない (ヘッダの定義は返す)。
    /// </param>
    private List<(SymbolCondition Condition, MacroDefinition? Definition)>? GetHoistableDefinitions(
        string name,
        bool checkCallForm = true,
        SymbolCondition? within = null,
        bool anyCount = false,
        bool inCondition = false)
    {
        // 解析しているファイルと利用者のヘッダの定義を先に見る。利用者のヘッダの定義は、どちらの記録にもある。
        bool fromHeader = false;

        // 利用者のヘッダが並べた分岐の中で書いた定義だけで、本体が 1 通りの場合は、ヘッダの記録を見る (IsWholeInHeaderRecord)。ヘッダの記録には、取り込みごとの定義の条件が入っている。
        // ヘッダの記録は、条件付きの 1 つだけの定義も返す (定義が存在する構成と存在しない構成に複製する)。
        // Unreal の SceneData.ush は、頂点ファクトリで値の変わる USE_INSTANCE_CULLING の分岐の中でだけ USE_DITHERED_LOD_TRANSITION を定義し、
        // LocalVertexFactoryCommon.ush の NEEDS_PER_INSTANCE_PARAMS の本体が参照する。以前はその条件を読めず、頂点ファクトリを並べ直していた。
        if (!_conditionalMacros.TryGetValue(name, out List<ConditionalMacro>? recorded)
            || (recorded.Select(d => d.Body).Distinct(StringComparer.Ordinal).Count() < 2
                && IsWholeInHeaderRecord(name, recorded)))
        {
            recorded = GetHoistableHeaderDefinitions(name);
            fromHeader = true;

            if (recorded is null)
            {
                return null;
            }
        }

        // 並べずに展開しているキーワードの値は決まっている。この構成では通らない定義は複製しない。
        // バリアントで _A を有効にしたなら、#ifdef _A ... #else の側の定義は無い。
        List<ConditionalMacro> definitions =
        [
            .. recorded
                .Select(d => d with { Condition = FixUnmergedSymbols(d.Condition) })
                .Where(d => !d.Condition.IsNever),
        ];

        // どの記録も単独では「常に」でないか (下の「常に」の 1 つの定義の判定で使用する)。
        bool covers = definitions.Count >= 2 && !definitions.Exists(d => d.Condition.IsAlways || d.Condition.IsUnknown);

        // 本体が同じ定義は、条件の論理和で 1 つの分岐にする。展開は同じトークン列になる。
        // Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush は、MANUAL_VERTEX_FETCH を頂点ファクトリの値ごとに同じ 1 と定義する。
        // 分けたままだと、値の数だけ分岐ができて複製の上限を超えていた。
        // 下の「1 つだけ」の判定より前にまとめる。並べた分岐で 2 度取り込んだヘッダは、同じ本体の定義を 2 つ持つ
        // (URP の GlobalIllumination.hlsl の #define _REFLECTION_PROBE_BLENDING 0)。
        definitions =
        [
            .. definitions
                .GroupBy(d => d.Body, StringComparer.Ordinal)
                .Select(group => group.First() with
                {
                    Condition = group.Skip(1).Aggregate(group.First().Condition, (condition, d) => condition.Or(d.Condition)),
                }),
        ];

        // 定義が条件付きの 1 つだけの場合は、定義が存在する構成と存在しない構成に複製する。
        // 解析しているファイルの定義も同じである。Unreal の SSDSpatialAccumulation.usf は、
        // #if CONFIG_INPUT_TEXTURE_COUNT > 1 / FSSDTexture2D SignalInput_Textures_1; / #else / #define SignalInput_Textures_1 SignalInput_Textures_0 / #endif と書く。
        // 以前はヘッダの定義だけを複製し、この名前を使用する文のために、定義の条件のシンボルを並べ直していた。
        // ただし #if の条件を読む場合は、今までどおりヘッダの定義だけにする。Unreal の DiffuseIndirectComposite.usf は
        // CONFIG_SIGNAL_PROCESSING を DIM_APPLY_DIFFUSE_INDIRECT の値ごとの領域 (並べない) でだけ定義し、並べた #if DIM_APPLY_DIFFUSE_INDIRECT の中で
        // 取り込む SSDSignalFramework.ush が #if CONFIG_SIGNAL_PROCESSING == … で関数の本体を書き分ける。定義ごとに条件を読むと、既定の木では
        // どの分岐も成り立たずに #error の分岐を通り、本体の無い関数が残って構文の誤りになった。
        // 並べた分岐で定義したマクロは、定義の条件がどの構成にも当てはまるので、#if の条件を読む場合も返す。
        // HDRP の FinalPass.shader の #if ENABLE_ALPHA / #define FSR_ENABLE_ALPHA 1 と、FSRCommon.hlsl の #if FSR_ENABLE_ALPHA。返さないと、
        // 条件をその場の値で読み、並べた分岐で定義したマクロを条件で使用したとして ENABLE_ALPHA を並べ直していた。
        // 巻き上げで補えるかもしれない領域 (#define だけの領域) で定義したマクロも返す。並べた分岐の中では、外側の条件の下で値の決まる条件は
        // 構成によらない条件として読む (DecideUnderEnclosing) ので、上の CONFIG_SIGNAL_PROCESSING も #if DIM_APPLY_DIFFUSE_INDIRECT の中では分岐が決まる。
        // 同じファイルは SIGNAL_ARRAY_SIZE をどの値でも 1 と定義し、SSDSignalBufferEncoding.ush が #if … && SIGNAL_ARRAY_SIZE >= 2 / else if (…) と書く。
        // 返さないと条件を読めずにその領域を並べず、後ろの else if で始まる領域も並べられず、DIM_APPLY_DIFFUSE_INDIRECT を並べ直していた。
        bool single = definitions.Count == 1 && (fromHeader || !inCondition || _mergedMacros.ContainsKey(name) || _hoistableMacros.Contains(name));

        // 条件を読む場合は、どの構成でも同じ本体の 1 つの定義 (条件が「常に」) も返す。条件は 1 通りに決まる。
        // Unreal の SSDTemporalAccumulation.usf は CONFIG_SIGNAL_OUTPUT_TEXTURE_TYPE を信号の種類 0 の分岐でだけ SIGNAL_TEXTURE_TYPE_FLOAT4 と定義し、
        // 取り込む SSDSignalBufferEncoding.ush が #ifndef で同じ値を与えるので、記録をまとめると「常に」の 1 つの定義になる。
        // どの構成でもその定義なら、今のマクロ表 (既定の構成) の定義とも同じである。違えば記録の条件が実際より広い (IsSameAsCurrent)。
        // 別々の条件の記録を合わせて「常に」になった場合に限る。1 つの記録が「常に」なのは、条件付きでない定義か、経路の条件を読んでいない定義である
        // (以前どおり返さない。返すと HDRP の TerrainLit.shader で GBUFFERMATERIAL_COUNT などの読み方が変わり、CF0103 が増えた)。
        if (inCondition && covers && definitions is [{ Condition.IsAlways: true } always] && IsSameAsCurrent(name, always.Definition))
        {
            return [(always.Condition, always.Definition)];
        }

        if ((definitions.Count < 2 && !single)
            || definitions.Any(d => d.Condition.IsUnknown || d.Condition.IsAlways)
            || (!single && definitions.Select(d => d.Body).Distinct(StringComparer.Ordinal).Count() < 2))
        {
            return null;
        }

        // 関数形式マクロは、呼び出しの形になっていなければ展開されない。
        // 展開されないなら、どの分岐も同じトークン列になる。複製する意味が無い。
        if (checkCallForm && definitions.All(d => d.Definition.IsFunctionLike) && !NextNonExhaustedTokenIsOpenParen())
        {
            return null;
        }

        List<(SymbolCondition, MacroDefinition?)> branches = [];
        SymbolCondition covered = SymbolCondition.Never;

        foreach (ConditionalMacro definition in definitions)
        {
            branches.Add((definition.Condition, definition.Definition));
            covered = covered.Or(definition.Condition);
        }

        // どの定義も無い構成があるなら、その分岐も作る。名前がそのまま残る。
        // #if A / #elif B / #else の 3 通りの書き分けは、条件を足し合わせると「常に」になるが、
        // 論理和の形のままでは「常に」と分からない。成り立たない分岐を作ると、名前の残った文が文にならず、
        // 複製を諦めて方法 B に回り、文の種類が構成で変わる箇所は CF0103 になっていた。
        if (!covered.IsAlways && !covered.IsUnknown)
        {
            SymbolCondition rest = _options.SymbolConstraints.Apply(covered.Negate());

            if (!rest.IsNever && _options.SymbolConstraints.IsPossible(rest))
            {
                branches.Add((rest, null));
            }
        }

        // 条件を読む場合は、どの構成も覆う 1 つの分岐も返す。どの定義も同じ本体なら、条件は定義ごとに読むまでもなく 1 通りに決まる。
        // Unreal の SSDSpatialAccumulation.usf は CONFIG_SIGNAL_OUTPUT_TEXTURE_TYPE を信号の種類と段階の分岐で同じ SIGNAL_TEXTURE_TYPE_FLOAT4 に定義し、
        // 取り込む SSDSignalBufferEncoding.ush が #ifndef で同じ既定の値を与え、#if CONFIG_SIGNAL_OUTPUT_TEXTURE_TYPE == SIGNAL_TEXTURE_TYPE_FLOAT4 で関数の本体を書き分ける。
        // 以前は 1 つの分岐を返さずに条件を読めず、その中の領域をどれも並べられなかった (OuterNotMerged)。
        if (within is not { } enclosing)
        {
            return (branches.Count >= 2 || (inCondition && branches is [(_, { } only)] && IsSameAsCurrent(name, only)))
                   && (anyCount || branches.Count <= MaxHoistedBranches)
                ? branches
                : null;
        }

        // 分岐の条件の下で 1 つの定義しか成り立たなくても複製する。マクロ表には既定の構成の定義が入っており、その定義とは限らない。
        List<(SymbolCondition Condition, MacroDefinition? Definition)> live = enclosing.IsAlways
            ? branches
            : [.. WithinCondition([.. branches.Select(b => (b.Item1, ImmutableArray.Create<(string Name, MacroDefinition? Definition)>((name, b.Item2))))], enclosing)
                .Select(b => (b.Condition, b.Definitions[0].Definition))];

        return live.Count >= (enclosing.IsAlways ? 2 : 1) && live.Count <= MaxHoistedBranches ? live : null;
    }

    /// <summary>条件を読むときに、どの構成も覆う 1 つの定義として返す定義が、今のマクロ表の定義と同じかを判定する (<see cref="GetHoistableDefinitions"/>)。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="definition">記録の定義。</param>
    /// <returns>同じ本体の場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// 経路の条件は、シンボルを含まない条件や読めない条件を含まない。そうした分岐の定義の記録は、条件が実際より広い
    /// (Unreal の HairStrandsForwardRaster.usf の <c>#if !SHADER_RASTERCOMPUTE_DEBUG &amp;&amp; … &amp;&amp; !SHADER_RASTERCOMPUTE_DEPTH_GRID</c> の中の
    /// <c>#define SHADER_RASTERCOMPUTE_RASTER 1</c> は、その分岐を通らないクラスでも「常に」の条件で記録される)。
    /// 広い条件の和は、実際には定義の無い構成まで覆うことがある。どの構成でもその定義なら、既定の構成のマクロ表の定義とも同じはずなので、それを確かめる。
    /// </remarks>
    private bool IsSameAsCurrent(string name, MacroDefinition definition)
        => _macros.TryGetValue(name, out MacroDefinition? current) && IsSameDefinition(name, definition, current);

    /// <summary>
    /// 取り込んだヘッダが並べた分岐で書き分けたマクロの定義を、複製に使用する形で返す。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>条件付きの定義。複製に使用できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>記録が今のマクロ表と一致する場合に限る</b> (<see cref="IsCurrent"/>)。
    /// ヘッダの定義の記録は、ヘッダの <c>#define</c> と <c>#undef</c> で更新する。
    /// 解析しているファイルが再定義したときや、<c>#undef</c> したときは更新しない。
    /// そのとき記録とマクロ表が一致しないので、古い記録で複製せず、今までどおり展開する (並べ直しになる)。
    /// </para>
    /// <para>
    /// 定義が条件付きの 1 つだけの名前 (並べた分岐でだけ定義した、並べた分岐で <c>#undef</c> した) も返す。使用する文は、定義が存在する構成と存在しない構成に複製する。
    /// </para>
    /// </remarks>
    private List<ConditionalMacro>? GetHoistableHeaderDefinitions(string name)
    {
        if (!_headerDefinitions.TryGetValue(name, out ConditionalDefinitions? recorded)
            || recorded.Definitions.IsEmpty
            || !IsCurrent(name, recorded))
        {
            return null;
        }

        return
        [
            .. recorded.Definitions.Select(d => new ConditionalMacro(
                HashMacro(name, d.Definition).ToString(System.Globalization.CultureInfo.InvariantCulture),
                d.Condition,
                d.Definition)),
        ];
    }

    /// <summary>本体をたどる深さの上限。</summary>
    private const int MaxHoistLookupDepth = 8;

    /// <summary>
    /// マクロの定義ごとに、その本体を通して参照する、条件で中身の変わるマクロ。
    /// </summary>
    /// <remarks>
    /// 答えは条件付きで覚えた定義によって変わるので、それが変わったら捨てる (<see cref="ForgetHoistLookups"/>)。
    /// 識別子のたびに本体をたどると、ヘッダのマクロを使うたびに同じ走査を繰り返すことになる。
    /// </remarks>
    private readonly Dictionary<MacroDefinition, string?> _hoistLookups = new(ReferenceEqualityComparer.Instance);

    /// <summary><see cref="_hoistLookups"/> と同じ。定義の数を複製の上限と比較せずに探した結果。</summary>
    private readonly Dictionary<MacroDefinition, string?> _hoistLookupsAnyCount = new(ReferenceEqualityComparer.Instance);

    /// <summary>本体をたどった結果を捨てる。条件付きで覚えた定義が変わったときに呼ぶ。</summary>
    private void ForgetHoistLookups()
    {
        _hoistLookups.Clear();
        _hoistLookupsAnyCount.Clear();
        _everyConfigurationLookups.Clear();
    }

    /// <summary>
    /// マクロの本体を通して参照している、条件で中身の変わるマクロを探す。
    /// </summary>
    /// <param name="name">文に書かれたマクロの名前。</param>
    /// <returns>参照しているマクロ。2 つ以上ある場合は、本体に先に現れるもの。存在しない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>2 つ以上を参照していれば、最初のものを複製のきっかけにする。</b>
    /// ほかは組み合わせの複製に加わる (<see cref="CombineWithOtherMacros"/>)。
    /// 以前は 1 つだけの場合に限って複製し、HDRP の TerrainLit_Splatmap.hlsl の <c>SampleResults(0, blendMasks0.x);</c>
    /// (本体が、_NORMALMAP で書き分けた <c>SampleNormal</c> と _MASKMAP で書き分けた <c>SampleMasks</c> を使用する) を 1 通りで展開し、
    /// _NORMALMAP と _MASKMAP を並べ直していた。
    /// </para>
    /// <para>
    /// 関数形式マクロは、呼び出しの形で書かれていなければ展開されないので探さない。
    /// </para>
    /// </remarks>
    private string? FindHoistableThroughMacros(string name)
    {
        if (!_macros.TryGetValue(name, out MacroDefinition? outer)
            || (outer.IsFunctionLike && !NextNonExhaustedTokenIsOpenParen()))
        {
            return null;
        }

        return FindHoistableInBody(name, outer, anyCount: true);
    }

    /// <summary>
    /// 関数形式マクロの呼び出しの実引数に書かれた、条件で中身の変わるマクロを探す。
    /// </summary>
    /// <param name="name">文に書かれたマクロの名前。今のトークンである。</param>
    /// <returns>最初に見つかったマクロ。存在しない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>実引数の中のマクロは、外側のマクロを展開する途中で展開される。</b>
    /// そこは文の途中なので、その名前を処理する時点では複製できない。
    /// 外側のマクロの名前を処理する時点で、実引数のトークンを調べておく。
    /// 見つからなければ、そのマクロは 1 つの構成の値でしか展開されず、使用したシンボルを並べ直すことになる
    /// (HDRP の LitDataIndividualLayer.hlsl の <c>SAMPLE_UVMAPPING_TEXTURE2D(ADD_IDX(_MaskMap), SAMPLER_MASKMAP_IDX, ...)</c>)。
    /// </para>
    /// <para>
    /// 2 つ以上見つかった場合も、最初のものを返す。ほかは組み合わせの複製に加わる (<see cref="CombineWithOtherMacros"/>)。
    /// 閉じ括弧が見つからない呼び出しと、途中に指令がある呼び出しは調べない。
    /// </para>
    /// </remarks>
    private string? FindHoistableInArguments(string name)
    {
        TokenSource source = CurrentSource;
        ImmutableArray<ShaderSyntaxToken> tokens = source.Tokens;
        int open = source.Index + 1;

        if (!_macros.TryGetValue(name, out MacroDefinition? macro)
            || !macro.IsFunctionLike
            || open >= tokens.Length
            || tokens[open].Kind != ShaderSyntaxKind.OpenParenToken)
        {
            return null;
        }

        foreach (string pasted in CollectPastedNames(macro, tokens, open))
        {
            if (GetHoistableDefinitions(pasted, checkCallForm: false, anyCount: true) is not null)
            {
                return pasted;
            }
        }

        int depth = 0;

        for (int i = open; i < tokens.Length && i - open < MaxHoistedUnitTokens; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            if (token.Kind == ShaderSyntaxKind.HashToken && token.IsAtLineStart)
            {
                return null;
            }

            if (token.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (token.Kind == ShaderSyntaxKind.CloseParenToken && --depth == 0)
            {
                List<string> found = CollectHoistableMacros([.. tokens.Skip(open + 1).Take(i - open - 1)]);
                return found.Count > 0 ? found[0] : null;
            }
        }

        return null;
    }

    /// <summary>
    /// その名前を使用する文を、定義ごとに複製できるかを判定する。
    /// </summary>
    /// <param name="name">構成によって定義が変わるマクロの名前。</param>
    /// <param name="within">使用する位置の条件。分かっていれば、定義をこの条件で絞ってから複製の上限と比較する。</param>
    /// <returns>定義を条件付きですべて覚えている (本体を通して参照するマクロも含む) 場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// 並べるかを決める時点では、使用する位置の形 (呼び出しの形か) は不明なので確認しない。
    /// 複製できなかったら、展開のときに並べ直す (<see cref="NoteMergedMacroUse"/>)。
    /// </remarks>
    private bool IsCoveredByHoisting(string name, SymbolCondition? within = null)
        => IsHoistingEnabled
           && (GetHoistableDefinitions(name, checkCallForm: false, within: within) is not null
               || (_macros.TryGetValue(name, out MacroDefinition? macro) && FindHoistableInBody(name, macro) is not null));

    /// <summary>マクロの本体を通して参照している、条件で中身の変わるマクロを探す。</summary>
    /// <param name="name">文に書かれたマクロの名前。</param>
    /// <param name="outer">その定義。</param>
    /// <param name="anyCount">定義の数を複製の上限と比較しないかどうか (<see cref="GetHoistableDefinitions"/>)。</param>
    /// <returns>参照しているマクロ。2 つ以上ある場合は、本体に先に現れるもの。存在しない場合は <see langword="null"/>。</returns>
    private string? FindHoistableInBody(string name, MacroDefinition outer, bool anyCount = false)
    {
        Dictionary<MacroDefinition, string?> lookups = anyCount ? _hoistLookupsAnyCount : _hoistLookups;

        if (lookups.TryGetValue(outer, out string? cached))
        {
            return cached;
        }

        HashSet<string> visited = new(StringComparer.Ordinal) { name };
        List<string> found = [];

        Walk(outer, depth: 1);

        string? result = found.Count > 0 ? found[0] : null;
        lookups[outer] = result;

        return result;

        void Walk(MacroDefinition macro, int depth)
        {
            if (depth > MaxHoistLookupDepth)
            {
                return;
            }

            foreach (ShaderSyntaxToken token in macro.Body)
            {
                if (token.Kind != ShaderSyntaxKind.IdentifierToken || !visited.Add(token.Text))
                {
                    continue;
                }

                if (GetHoistableDefinitions(token.Text, checkCallForm: false, anyCount: anyCount) is not null)
                {
                    found.Add(token.Text);
                }
                else if (_macros.TryGetValue(token.Text, out MacroDefinition? inner))
                {
                    Walk(inner, depth + 1);
                }
            }
        }
    }

    /// <summary>
    /// 文の終わりになりうる位置を、近いものから並べる。
    /// </summary>
    /// <param name="source">対象のトークンソース。</param>
    /// <param name="start">文の始まりの位置。</param>
    /// <returns>文の次の位置。見つからなければ空。</returns>
    /// <remarks>
    /// <para>
    /// <b>ここで決めるのは候補までである。</b>
    /// 展開前のトークンにはマクロ名しか無く、記号を数えても本当の切れ目は分からない。
    /// <c>#define BEGIN struct Foo \{</c> のように、マクロが括弧や <c>;</c> を作ることがあるためである。
    /// どれが本当の切れ目かは、展開してから構文解析に決めさせる
    /// (<see cref="TryHoistConditionalMacro"/>)。
    /// </para>
    /// <para>
    /// 括弧の釣り合いを見ているのは、当たりやすい順に並べるためである。
    /// 最初の候補が当たれば展開は 1 回で済む。
    /// </para>
    /// <para>
    /// 間に指令があれば、そこで打ち切る。複製すると指令まで 2 度処理することになる。
    /// </para>
    /// <para>
    /// <b>マクロ自身が文を閉じていることがある。</b>
    /// <c>if (v &gt; 0) BODY</c> の <c>BODY</c> が <c>{ v = 1; }</c> や <c>v = 2;</c> なら、
    /// 文は <c>BODY</c> で終わっており、展開前のトークンには <c>;</c> も <c>}</c> も無い。
    /// 指令の手前と、外側のブロックを閉じる <c>}</c> の手前も候補にする。
    /// 入れなければ、後ろに <c>#ifdef</c> が続くだけで候補が無くなり、複製を諦めていた。
    /// </para>
    /// <para>
    /// <b>文の後ろに <c>else</c> が続くときは、<c>if</c> の文がまだ続いている</b> (関数の頭の書き換えの <see cref="FindRewriteUnitEnd"/> と同じ)。
    /// Unreal の DOFBokehLUT.usf は <c>if (BOKEH_SHAPE == BOKEH_SHAPE_CIRCLE) { … } else if (BOKEH_SHAPE == BOKEH_SHAPE_STRAIGHT_BLADES) { … }</c> と書く。
    /// 以前は最初の <c>}</c> で切り、<c>else</c> から後ろを 1 通りで展開して、<c>DIM_ROUND_BLADES</c> の値ごとの木を作っていた。
    /// </para>
    /// </remarks>
    private static IEnumerable<int> EnumerateUnitEnds(TokenSource source, int start)
    {
        int brace = 0;
        int paren = 0;
        int bracket = 0;
        int found = 0;
        int last = start;

        for (int i = start; i < source.Tokens.Length && i - start < MaxHoistedUnitTokens; i++)
        {
            ShaderSyntaxToken token = source.Tokens[i];

            if (token.Kind == ShaderSyntaxKind.HashToken && token.IsAtLineStart)
            {
                if (i > last && brace == 0 && paren == 0 && bracket == 0)
                {
                    yield return i;
                }

                yield break;
            }

            bool boundary = false;

            switch (token.Kind)
            {
                case ShaderSyntaxKind.OpenBraceToken: brace++; break;
                case ShaderSyntaxKind.OpenParenToken: paren++; break;
                case ShaderSyntaxKind.OpenBracketToken: bracket++; break;
                case ShaderSyntaxKind.CloseParenToken: paren--; break;
                case ShaderSyntaxKind.CloseBracketToken: bracket--; break;

                // 外側のブロックを閉じる } なら、文はその手前で終わっているかもしれない。
                case ShaderSyntaxKind.CloseBraceToken when brace == 0 && paren == 0 && bracket == 0 && i > last:
                    last = i;
                    yield return i;

                    if (++found >= MaxUnitEndCandidates)
                    {
                        yield break;
                    }

                    boundary = true;
                    break;

                case ShaderSyntaxKind.CloseBraceToken:
                    brace--;
                    boundary = brace <= 0 && paren == 0 && bracket == 0;

                    // 開く側をマクロが作っていると、閉じる側だけが数に入る。
                    // 負のままにすると、その後ろの ; を切れ目と見なせなくなる。
                    brace = Math.Max(brace, 0);
                    break;

                case ShaderSyntaxKind.SemicolonToken:
                    boundary = brace == 0 && paren == 0 && bracket == 0;
                    break;

                default:
                    break;
            }

            if (!boundary || (i + 1 < source.Tokens.Length && source.Tokens[i + 1].Text == "else"))
            {
                continue;
            }

            last = i + 1;
            yield return i + 1;

            // 閉じ括弧が余っていても打ち切らない。
            // マクロが波括弧を開いていれば、数え方のほうがずれている
            // (#define BEGIN struct Foo { を使うと、閉じる側だけが数に入る)。
            if (++found >= MaxUnitEndCandidates)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// 並べなかった領域が、巻き上げで補える形かを調べる。
    /// </summary>
    /// <param name="start">領域の開始位置 (最初の分岐の先頭)。</param>
    /// <param name="end">領域の終了位置 (<c>#endif</c> の行の次)。</param>
    /// <returns>補えるなら、その領域が定義するマクロの名前。補えなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>どの分岐にも <c>#define</c> しか無い領域だけを補える。</b>
    /// 並べなかった領域は、既定の構成の分岐しか展開されない。
    /// コードがあれば、もう一方の分岐のコードはどの木にも載らない。
    /// <c>#define</c> だけなら、どの分岐の定義も条件付きで覚えてあり (<see cref="RecordConditionalDefinition"/>)、
    /// 使う文を定義ごとに複製すれば、どの構成の展開も 1 本の木に載る。
    /// </para>
    /// <para>
    /// <c>#elif</c> の分岐は扱う。その分岐の定義は、それまでの分岐がすべて偽という条件付きで覚えている。
    /// <c>#undef</c> も扱う。それまでの定義の条件を縮める (<see cref="ForgetConditionalDefinitions"/>)。
    /// 入れ子の <c>#if</c> は扱わない。条件の組み立てが別に要る。
    /// </para>
    /// <para>
    /// <b>パッケージのヘッダの領域も扱う。</b>その領域の定義は、並べていない分岐の条件も掛け合わせた定義の条件で記録する
    /// (<see cref="ConditionalState.RecordsDefinitions"/>)。以前は扱わず、ヘッダの中で使用するマクロを書き分けた領域のシンボルは、構成ごとに展開していた
    /// (HDRP の ShaderPassDepthOnly.hlsl の <c>SV_TARGET_DECAL</c> を、同じファイルの <c>Frag</c> の仮引数のセマンティクスに使用する)。
    /// </para>
    /// <para>
    /// <b>利用者が書いたヘッダの領域も扱う。</b>読んでいる分岐の定義は、別の表 (<see cref="_conditionalMacros"/>) にも同じ定義の条件で記録する
    /// (<see cref="RecordConditionalDefinition"/>)。以前は扱わず、パッケージをプロジェクトの Packages フォルダーに置いた場合 (Unity の Graphics リポジトリなど) と
    /// Unreal のエンジンのヘッダ (どちらも利用者のファイルになる) では、HDRP の Lit.hlsl の <c>#if HAS_REFRACTION</c> の中で書き分けた <c>REFRACTION_MODEL</c> などを補えず、
    /// キーワードごとに展開し直していた。
    /// </para>
    /// </remarks>
    private ImmutableArray<string>? FindHoistableDefinitions(int start, int end)
    {
        TokenSource source = CurrentSource;

        if (!IsHoistingEnabled
            || start >= source.Tokens.Length
            || (!IsInRootSource(source.Tokens[start]) && source.Tokens[start].Source.FilePath is null))
        {
            return null;
        }

        ImmutableArray<ShaderSyntaxToken> tokens = source.Tokens;
        List<string> defined = [];

        for (int i = start; i < end && i < tokens.Length; i = SkipToNextLine(tokens, i))
        {
            if (tokens[i].Kind == ShaderSyntaxKind.EndOfFileToken)
            {
                break;
            }

            if (tokens[i].Kind != ShaderSyntaxKind.HashToken
                || !tokens[i].IsAtLineStart
                || i + 1 >= tokens.Length
                || tokens[i + 1].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                return null;
            }

            switch (tokens[i + 1].Text)
            {
                case "define" when i + 2 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.IdentifierToken:
                    defined.Add(tokens[i + 2].Text);
                    break;

                // #elif で 3 通り以上に書き分けた定義も、使う文を定義ごとに複製して補える。
                // 定義の条件は「それまでの分岐がすべて偽、かつ自分の条件」で覚えている (EnterPathBranch)。
                // 入れ子の #if も、定義の条件は外側と掛け合わせた経路の条件で覚えている。
                case "if" or "ifdef" or "ifndef" or "elif" or "else" or "endif":
                    break;

                // #error はトークンを出さない。その分岐に至る条件は、誤りの構成として別に覚える (NoteSkippedHoistableError)。
                // Unreal の TemporalAA.usf は、パスの種類で書き分けた定義の残りの #else に #error を書く。
                case "error":
                    break;

                // #undef してから定義し直す形も、#undef がそれまでの定義の条件を縮める (ForgetConditionalDefinitions)。
                case "undef" when i + 2 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.IdentifierToken:
                    defined.Add(tokens[i + 2].Text);
                    break;

                default:
                    return null;
            }
        }

        return defined.Count > 0 ? [.. defined] : null;
    }

    /// <summary>
    /// 巻き上げで補えるかもしれない理由で並べなかったシンボルを覚える。
    /// </summary>
    /// <param name="symbol">並べなかったシンボル。</param>
    /// <param name="macros">その領域が定義するマクロ。</param>
    private void NoteHoistableDecline(string symbol, ImmutableArray<string> macros)
    {
        if (!_hoistableDeclines.TryGetValue(symbol, out HashSet<string>? names))
        {
            names = new HashSet<string>(StringComparer.Ordinal);
            _hoistableDeclines[symbol] = names;
        }

        names.UnionWith(macros);
        _hoistableMacros.UnionWith(macros);

        if (_recordings.Count > 0)
        {
            Record(recording =>
            {
                if (!recording.HoistableDeclines.TryGetValue(symbol, out HashSet<string>? recorded))
                {
                    recorded = new HashSet<string>(StringComparer.Ordinal);
                    recording.HoistableDeclines[symbol] = recorded;
                }

                recorded.UnionWith(macros);
            });
        }
    }

    /// <summary>
    /// 定義を定義の条件で記録する領域 (<see cref="ConditionalState.RecordsDefinitions"/>) の分岐を選ぶ条件か、どの構成でも成り立たない <c>#elif</c> を評価している間だけ立てる。
    /// </summary>
    /// <remarks>
    /// <para>
    /// その評価での展開は、複製できなかった展開に数えない (<see cref="NoteUnhoistedExpansion"/>)。
    /// 記録する領域の定義は、選んだ分岐によらず定義の条件で記録するので、使用する文は記録から複製できる。
    /// 条件を読めなければ記録をやめ、領域を補えないものにする (<see cref="AbandonDefinitionRecording"/>)。
    /// </para>
    /// <para>
    /// HDRP の MaterialGBufferMacros.hlsl は、<c>#elif GBUFFERMATERIAL_COUNT == 5</c> などで <c>OUTPUT_GBUFFER</c> を書き分ける。
    /// <c>GBUFFERMATERIAL_COUNT</c> は、キーワードで値を書き分けた <c>GBUFFERMATERIAL_SHADOWMASK</c> などの和である。
    /// 数えると、分岐を選ぶ評価のために、そのキーワードを構成ごとに展開していた。
    /// </para>
    /// </remarks>
    private bool _choosingRecordedBranch;

    /// <summary>
    /// マクロがコードとして展開されたことを、巻き上げで補えたかどうかと合わせて覚える。
    /// </summary>
    /// <param name="name">展開したマクロの名前。</param>
    /// <remarks>
    /// <para>
    /// 定義ごとに複製している最中の、そのマクロ自身の展開だけが補えた展開である。
    /// 複製を諦めて 1 通りで展開したもの、別のマクロの本体や取り込んだヘッダの中で展開されたもの、
    /// 同じ文で別のマクロを複製している最中の展開は、どれか 1 つの構成の値でしかない。
    /// </para>
    /// <para>
    /// <b>どの構成でも同じ定義になるマクロの展開は、補えた展開と同じく数えない。</b>
    /// Unreal の TemporalAA.usf は、<c>AA_MANUALLY_CLAMP_HISTORY_UV</c> を <c>TAA_PASS_CONFIG</c> のどの値の分岐でも <c>1</c> と定義する。
    /// 以前は、それを書き分けた領域 (ほかのマクロも書き分けている) を補えなかったと数え、パスの種類を構成ごとに展開していた。
    /// </para>
    /// <para>
    /// <b>使用する位置の条件の下で定義が 1 つに決まり、それがマクロ表の定義なら、その展開も補えた展開と同じく数えない。</b>
    /// 使用する位置の条件は、並べた分岐の条件と、複製している最中なら複製の条件である (並べ直しの判断の <see cref="NoteMergedMacroUse"/> と同じ)。
    /// Unreal の DOFSetup.usf は <c>#if DIM_OUTPUT_RES_DIVISOR == 0</c> で <c>GROUP_BORDER_SIZE</c> を書き分け、
    /// 同じ条件の分岐の中の <c>[numthreads(GROUP_BORDER_SIZE, GROUP_BORDER_SIZE, 1)]</c> で使用する。
    /// 以前は補えなかったと数え、<c>DIM_OUTPUT_RES_DIVISOR</c> の値ごとの木を作っていた。
    /// </para>
    /// <para>
    /// 取り込みの結果を使い回すときのために、補える対象かによらず名前を記録する。
    /// 使い回す時点で補える対象になっていれば、そのとき数える (<see cref="ReplayHoistableDeclines"/>)。
    /// 使用する位置で定義が決まった展開も記録する。使い回す位置の条件は違うことがある。
    /// </para>
    /// </remarks>
    /// <param name="atExpansion">展開したその場で呼んでいるか。条件を読むときや、使い回したときは <see langword="false"/> で、使用する位置の条件で定義を決めない。</param>
    private void NoteUnhoistedExpansion(string name, bool atExpansion = false)
    {
        if ((_hoisting && _hoistingMacros.Contains(name)) || IsUnitHoisting(name) || (_expandingCondition && _choosingRecordedBranch))
        {
            return;
        }

        // 条件ごとの定数のマクロとして残す展開は、値を構成ごとに判定するので、どの構成の展開としても正しい (ConstantChoicesOf)。
        // 使い回した取り込みでも同じ判断になる (取り込みの結果を使い回す鍵は、マクロ表と設定が同じこと)。記録もしない。
        if (_constantExpansion == name)
        {
            return;
        }

        // どの構成でも同じ定義になるマクロの展開は、どの構成の展開としても正しい (IsSameInEveryConfiguration)。
        if (_hoistableMacros.Contains(name) && !IsSameInEveryConfiguration(name) && !(atExpansion && IsDeterminedAtUse(name)))
        {
            _unhoistedMacros.Add(name);
        }

        if (_recordings.Count > 0)
        {
            Record(recording => recording.UnhoistedExpansions.Add(name));
        }
    }

    /// <summary>使用する位置の条件の下で、マクロの定義が 1 つに決まり、それが今のマクロ表の定義かを判定する (<see cref="NoteUnhoistedExpansion"/>)。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>決まれば <see langword="true"/>。</returns>
    private bool IsDeterminedAtUse(string name)
    {
        SymbolCondition where = _hoisting ? CurrentCondition.And(_hoistingCondition) : CurrentCondition;
        return IsDeterminedWithin(name, where) && !DependsOnUnmergedChoice(name, where);
    }

    /// <summary>
    /// 使い回した取り込みの結果から、巻き上げで補えたかの判断に使う記録を当て直す。
    /// </summary>
    /// <param name="expansion">使い回した展開結果。</param>
    /// <remarks>
    /// 補えるかもしれない理由で並べなかったシンボルを先に足し、その後で巻き上げ以外の展開を数える。
    /// 取り込みの中で、補える対象になる前に展開した名前も数えることになるが、補えなかった側 (構成ごとの展開) に倒れるだけである。
    /// </remarks>
    private void ReplayHoistableDeclines(IncludeExpansion expansion)
    {
        _firmDeclines.UnionWith(expansion.FirmDeclines);

        foreach ((string symbol, ImmutableArray<string> macros) in expansion.HoistableDeclines)
        {
            NoteHoistableDecline(symbol, macros);
        }

        foreach (string name in expansion.UnhoistedExpansions)
        {
            if (_hoistableMacros.Contains(name))
            {
                _unhoistedMacros.Add(name);
            }
        }

        _deferredCombinations.AddRange(expansion.DeferredCombinations);
        _deferredConflicts.AddRange(expansion.DeferredConflicts);

        if (_recordings.Count > 0)
        {
            Record(recording =>
            {
                recording.FirmDeclines.UnionWith(expansion.FirmDeclines);
                recording.UnhoistedExpansions.UnionWith(expansion.UnhoistedExpansions);
                recording.DeferredCombinations.AddRange(expansion.DeferredCombinations);
                recording.DeferredConflicts.AddRange(expansion.DeferredConflicts);
            });
        }
    }

    /// <summary>
    /// 使う箇所がすべて巻き上げられたシンボルを、並べたものとして数え直す。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>巻き上げで済んだなら、構成ごとに展開し直してはならない。</b>
    /// 展開し直した木には複製の片方しか無く、既定の木の複製とは位置が同じなので、
    /// 突き合わせでどちらの複製と対応するかが決まらない。
    /// 取り違えると、ある構成に存在する宣言が「その構成には無い」ことになる。
    /// </para>
    /// <para>
    /// 展開を終えてから決める。並べるかを決める時点では、マクロがどこで使われるかが分からない。
    /// </para>
    /// </remarks>
    private void RestoreHoistedDeclines()
    {
        HashSet<string> restored = new(StringComparer.Ordinal);

        foreach ((string symbol, HashSet<string> macros) in _hoistableDeclines)
        {
            if (_firmDeclines.Contains(symbol) || macros.Overlaps(_unhoistedMacros))
            {
                continue;
            }

            restored.Add(symbol);
            _declinedBothBranchSymbols.Remove(symbol);
            _bothBranchDeclines.RemoveWhere(d => string.Equals(d.Symbol, symbol, StringComparison.Ordinal));
            _mergedSymbols.Add(symbol);
        }

        // 補えなかった領域の組は、構成ごとの展開にまだ要る。
        foreach ((ImmutableArray<string> symbols, ImmutableArray<string> combination, ShaderSyntaxToken directive) in _deferredCombinations)
        {
            if (!symbols.All(restored.Contains))
            {
                AddRequiredCombination(combination, directive);
            }
        }

        // 補えなかった領域の条件が読んだ、並べた分岐のマクロは、並べ直す (NoteMergedMacroConditionUse)。
        foreach ((ImmutableArray<string> regionSymbols, ImmutableArray<string> conflicts) in _deferredConflicts)
        {
            if (!regionSymbols.All(restored.Contains))
            {
                _mergedMacroConflicts.UnionWith(conflicts);
            }
        }
    }

    /// <summary>
    /// 1 つの単位のトークンを、今のマクロ表で展開して出力へ足す。
    /// </summary>
    /// <param name="unit">展開するトークン。</param>
    /// <remarks>
    /// 主ループと同じ処理を、積んだソースを読み終えるまで回す。
    /// 指令は含まれていない (<see cref="EnumerateUnitEnds"/> が確かめている)。
    /// </remarks>
    private void ExpandTokensAsUnit(ImmutableArray<ShaderSyntaxToken> unit)
    {
        int depth = _sources.Count;
        PushExpansionSource(unit, "<巻き上げ>");

        while (_sources.Count > depth)
        {
            if (CurrentSource.IsExhausted)
            {
                PopSource();
                continue;
            }

            ProcessNextToken();
        }
    }
}
