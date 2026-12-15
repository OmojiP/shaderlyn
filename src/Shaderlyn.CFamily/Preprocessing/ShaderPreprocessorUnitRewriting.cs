using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// 関数や文の頭で分かれる <c>#if</c> を、関数や文の全体の外へ巻き上げて並べ替える。
/// </summary>
/// <remarks>
/// <para>
/// <code>
/// void Encode(float4 color                #if defined(_A)
///     , out float4 out0                    void Encode(float4 color, out float4 out0, out float4 out1) { … }
/// #if defined(_A)                    →    #else
///     , out float4 out1                    void Encode(float4 color, out float4 out0) { … }
/// #endif                                   #endif
/// ) { … }
/// </code>
/// <b>仮引数の並びの中の <c>#if</c> を、関数の全体を囲む <c>#if</c> に書き換える。</b>
/// どの構成でも、通る側の関数は元と同じトークンの並びになるので、書き換えても意味は変わらない。
/// 書き換えたトークンは、元のファイルの続きとしてもう一度前処理する。囲んだ <c>#if</c> を並べるか、
/// 関数の本体の中の <c>#if</c> をどう扱うかは、今までと同じ処理が決める。
/// 意味の検査も、<c>#if</c> で書き分けた多重定義と同じ形として扱える (仮引数の条件を見なくて済む)。
/// </para>
/// <para>
/// 並びの中の <c>#if</c> が複数あれば、書き換えた関数の中でもう一度書き換える (条件の組ごとに関数が並ぶ)。
/// 組の数が <see cref="MaxRewrittenCopies"/> を、トークンの数が <see cref="MaxRewrittenTokens"/> を超える場合は書き換えない。
/// 以前は構文の単位で閉じていない領域として並べず (RegionNotSelfContained)、構成ごとに展開していた
/// (URP の DBuffer.hlsl の <c>EncodeIntoDBuffer</c>、HDRP のパスの <c>Frag</c>)。
/// </para>
/// <para>
/// 対象は、最初の <c>{</c> より前 (関数や文の頭) にある <c>#if</c> である。本体の中の <c>#if</c> はそのまま残す。
/// 括弧の外の <c>#if</c> は、構文の単位で閉じていないものだけを書き換える。<c>if</c> の頭だけを分ける形がこれにあたる
/// (URP の Lighting.hlsl の <c>#ifdef _LIGHT_LAYERS</c> / <c>if (IsMatchingLightLayer(…))</c> / <c>#endif</c> / <c>{ … }</c>。
/// <c>if</c> 付きの文と <c>if</c> なしのブロックが並ぶ)。
/// 1 つの文の中で閉じる形は、先に文の複製 (<see cref="TryHoistRegion"/>) が扱う。
/// </para>
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>1 つの単位を書き換えたときに並ぶ、条件の組の数の上限。</summary>
    private const int MaxRewrittenCopies = 16;

    /// <summary>1 つの単位を書き換えたトークンの数の上限。</summary>
    private const int MaxRewrittenTokens = 65536;

    /// <summary>
    /// 書き換えた単位を並べられなかった理由と、書き換える前の領域を始めた指令名のトークン (<see cref="CanMergeRewritten"/>)。
    /// 同じ指令の並べるかの判定 (<see cref="FindDeclineReason"/>) が、構文の単位で閉じていない理由の代わりに使用する。
    /// </summary>
    private (ShaderSyntaxToken Directive, BothBranchDeclineReason Reason)? _rewriteDecline;

    /// <summary>単位を書き換えた回数。</summary>
    private int _rewrittenUnits;

    /// <summary>単位の外へ巻き上げた <c>#if</c> の指令名のトークン (書き換えたトークンの中のもの)。</summary>
    private readonly HashSet<ShaderSyntaxToken> _rewrittenDirectives = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// 書き換えの目印。文の切れ目に置き、並べない領域の指令をまたいでも消さない。
    /// </summary>
    /// <remarks>
    /// 巻き上げの目印 (<see cref="_unitAnchor"/>) は、文のトークンを出した後の指令で消える。
    /// 仮引数の並びの途中に値の決まった <c>#if</c> があると (HDRP の ShaderPassDepthOnly.hlsl の <c>Frag</c> の
    /// <c>#if defined(SCENESELECTIONPASS)</c>。パスごとに値が決まる)、その後ろの <c>#if</c> では関数の始まりが不明になり、書き換えられなかった。
    /// </remarks>
    private RewriteAnchor? _rewriteAnchor;

    /// <summary>
    /// 書き換えの目印が並べない領域を開く指令をまたいで進んだときの、またぐ前の目印。またいだのが開く指令だけなら残す (<see cref="MoveUnitAnchorPastDirective"/>)。
    /// </summary>
    /// <remarks>
    /// 関数の頭の全体を並べない領域で書き分け、その分岐の中の仮引数の並びに <c>#if</c> がある形では、今の目印は領域の内側にある
    /// (URP の TerrainLitPasses.hlsl の <c>#ifdef TERRAIN_GBUFFER</c> / … / <c>#else</c> / <c>void SplatmapFragment(</c> … <c>#ifdef _WRITE_RENDERING_LAYERS</c> … <c>)</c> / <c>#endif</c> / <c>{ … }</c>)。
    /// そこから書き換えると、単位の途中に領域の <c>#else</c> と <c>#endif</c> が入る。領域の外の目印から書き換えれば、領域は通った分岐だけを残す。
    /// </remarks>
    private RewriteAnchor? _rewriteAnchorBeforeFixed;

    /// <summary><see cref="_rewriteAnchorBeforeFixed"/> を残したときの条件ブロックの数。これより減れば、閉じる指令をまたいだ。</summary>
    private int _rewriteMoveDepth;

    /// <summary>
    /// 単位を前処理し直すと二重に起きる処理の回数。並べた分岐の範囲の開閉と、マクロの定義・削除を数える。
    /// 書き換えの目印を置いてから増えていれば、その目印から前処理し直さない。
    /// </summary>
    private int _unrepeatableEvents;

    /// <summary>
    /// 書き換えの目印から後ろで閉じた、並べない領域の、通った分岐。キーは <c>#if</c> の指令名のトークン、値は通った分岐の指令名のトークン (どれも通らなければ <see langword="null"/>)。
    /// </summary>
    private readonly Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> _closedFixedBranches = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// 閉じた、並べない領域の通った分岐 (書き換えの目印によらず、すべて)。キーと値は <see cref="_closedFixedBranches"/> と同じ。
    /// </summary>
    /// <remarks>
    /// <c>else</c> で始まる領域を、前の <c>if</c> 文の始まりから書き換えるときに使用する (<see cref="FixedSelectionsBetween"/>)。
    /// <see cref="_closedFixedBranches"/> は文の目印を置くたびに捨てるので、<c>if</c> 文の中の領域は残っていない。
    /// </remarks>
    private readonly Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> _fixedBranchHistory = new(ReferenceEqualityComparer.Instance);

    /// <summary>書き換えの目印。</summary>
    /// <param name="Source">文を読むトークンソース。</param>
    /// <param name="SourceIndex">文の始まりの位置。</param>
    /// <param name="OutputIndex">文の始まりの出力の位置。</param>
    /// <param name="Depth">目印を置いたときの条件ブロックの数。これより内側のブロックは、目印から後ろで開いたものである。</param>
    /// <param name="Outer">目印を置いたときの、いちばん内側の条件ブロック。</param>
    /// <param name="Events">目印を置いたときの <see cref="_unrepeatableEvents"/>。</param>
    private readonly record struct RewriteAnchor(TokenSource Source, int SourceIndex, int OutputIndex, int Depth, ConditionalState? Outer, int Events);

    /// <summary>
    /// 書き換えの目印が無いときに、指令の後ろへ目印を置き直してよい出力の位置。この位置から何も出していなければ置き直す。-1 なら置き直さない。
    /// </summary>
    /// <remarks>
    /// マクロの展開の中で文が終わると、目印は置けない (切れ目がファイルのトークンでない)。次の文の頭に指令があれば、その後ろが文の始まりである。
    /// 置き直さないと、HDRP の ShaderPassForward.hlsl の <c>Frag</c> (手前の文がマクロで終わる) で、書き換えの目印を使用できなかった。
    /// </remarks>
    private int _rewriteResumeOutput = -1;

    /// <summary>書き換えの目印を置く。目印から後ろで閉じた領域の記録は捨てる。</summary>
    /// <param name="anchor">巻き上げの目印。<see langword="null"/> なら、書き換えの目印も使用しない。</param>
    /// <param name="resumeAt">目印を使用しないときに、置き直してよい出力の位置 (<see cref="_rewriteResumeOutput"/>)。</param>
    private void PlaceRewriteAnchor((TokenSource Source, int SourceIndex, int OutputIndex)? anchor, int resumeAt = -1)
    {
        _rewriteResumeOutput = anchor is null ? resumeAt : -1;
        _rewriteAnchorBeforeFixed = null;
        _rewriteAnchor = anchor is { } a
            ? new RewriteAnchor(a.Source, a.SourceIndex, a.OutputIndex, _conditionals.Count, _conditionals.Count > 0 ? _conditionals[^1] : null, _unrepeatableEvents)
            : null;

        if (_closedFixedBranches.Count > 0)
        {
            _closedFixedBranches.Clear();
        }
    }

    /// <summary>
    /// 波括弧で開いたブロックごとの、ブロックを開いた文の始まりの書き換えの目印 (無ければ <see langword="null"/>) と、<c>{</c> の出力の位置。
    /// </summary>
    /// <remarks>
    /// 書き換えや複製で出力を戻すと、戻した範囲の <c>{</c> の記録は古くなる。記録を使う前に、出力から消えた <c>{</c> の記録を捨てる。
    /// </remarks>
    private readonly List<(RewriteAnchor? Anchor, int Brace)> _blockStatementAnchors = [];

    /// <summary>
    /// 直前に閉じた <c>if</c> 文 (<c>else</c> の連なりを含む) の始まりの書き換えの目印と、閉じた <c>}</c> の次の出力の位置。
    /// </summary>
    /// <remarks>
    /// 分岐が <c>else</c> で始まる領域は、領域の前の <c>if</c> 文の続きである。その領域は、<c>if</c> 文の始まりから書き換える (<see cref="TryRewriteEnclosingUnit"/>)。
    /// ブロックを開くと文の始まりの目印はブロックの中へ進むので、ブロックを開いた文の始まりは別に覚えておく。
    /// </remarks>
    private (RewriteAnchor Anchor, int OutputEnd)? _closedIfStatement;

    /// <summary>ブロックを開閉する記号から、直前に閉じた <c>if</c> 文を覚える (<see cref="_closedIfStatement"/>)。</summary>
    /// <param name="token">これから出力へ足す、文の切れ目の記号 (<c>;</c> / <c>{</c> / <c>}</c>)。</param>
    private void NoteClosedIfStatement(ShaderSyntaxToken token)
    {
        while (_blockStatementAnchors.Count > 0 && _blockStatementAnchors[^1].Brace >= _output.Count)
        {
            _blockStatementAnchors.RemoveAt(_blockStatementAnchors.Count - 1);
        }

        if (token.Kind == ShaderSyntaxKind.OpenBraceToken)
        {
            _blockStatementAnchors.Add((_rewriteAnchor, _output.Count));
            return;
        }

        if (token.Kind != ShaderSyntaxKind.CloseBraceToken || _blockStatementAnchors.Count == 0)
        {
            _closedIfStatement = null;
            return;
        }

        RewriteAnchor? opened = _blockStatementAnchors[^1].Anchor;
        _blockStatementAnchors.RemoveAt(_blockStatementAnchors.Count - 1);

        // 閉じた } の次が、if 文の続き (else) か次の文の始まりである。
        int end = _output.Count + 1;
        // 文の前の属性 (BRANCH など) は除いて判定する。MotionBlurApply.usf の BRANCH / if (bSkip) { … } の後ろに、else で始まる領域が続く。
        string? first = opened is { } o
            ? FirstCodeToken(o.Source.Tokens, ConditionalRegionScanner.SkipStatementAttributes(o.Source.Tokens, o.SourceIndex, o.Source.Tokens.Length, GetMacroShape))?.Text
            : null;

        _closedIfStatement = (first, opened, _closedIfStatement) switch
        {
            ("if", { } anchor, _) => (anchor, end),
            ("else", { } anchor, { } previous) when previous.OutputEnd == anchor.OutputIndex => (previous.Anchor, end),
            _ => null,
        };
    }

    /// <summary>指令の行を除いて、その位置から最初のトークンを返す。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="index">調べ始める位置。</param>
    /// <returns>最初のトークン。存在しない場合は <see langword="null"/>。</returns>
    private static ShaderSyntaxToken? FirstCodeToken(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        for (int i = index; i < tokens.Length; i++)
        {
            if (IsDirectiveLineAt(tokens, i))
            {
                i = SkipToNextLine(tokens, i) - 1;
                continue;
            }

            return tokens[i];
        }

        return null;
    }

    /// <summary>閉じた条件ブロックが並べない領域なら、通った分岐を覚える。</summary>
    /// <param name="state">閉じた条件ブロック。</param>
    private void NoteClosedFixedRegion(ConditionalState state)
    {
        if (state.Folded || state.KeptCondition is not null || state.IsParentSkipping)
        {
            return;
        }

        _fixedBranchHistory[state.Directive] = state.TakenBranch;

        if (_rewriteAnchor is not null)
        {
            _closedFixedBranches[state.Directive] = state.TakenBranch;
        }
    }

    /// <summary>
    /// 範囲の中の指令がどれも閉じた並べない領域のものなら、その領域の通った分岐を返す (<see cref="_fixedBranchHistory"/>)。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start">範囲の先頭。</param>
    /// <param name="end">範囲の終わり (この位置は含まない)。</param>
    /// <returns>領域の <c>#if</c> の指令名のトークンから、通った分岐。覚えていない領域やほかの指令があれば <see langword="null"/>。</returns>
    /// <remarks>通らなかった分岐の中の領域は処理していないので、覚えていなくてよい。</remarks>
    private Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?>? FixedSelectionsBetween(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end)
    {
        Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections = new(ReferenceEqualityComparer.Instance);

        // 開いている領域ごとの、通った分岐、外側が通らない分岐か、今の分岐を通らないか。
        Stack<(ShaderSyntaxToken? Taken, bool ParentSkipping, bool Skipping)> open = [];

        for (int i = start; i < end && i < tokens.Length; i++)
        {
            if (!IsDirectiveLineAt(tokens, i))
            {
                continue;
            }

            ShaderSyntaxToken name = tokens[i + 1];
            bool parentSkipping = open.Count > 0 && open.Peek().Skipping;

            switch (name.Text)
            {
                case "if" or "ifdef" or "ifndef" when parentSkipping:
                    open.Push((null, true, true));
                    break;
                case "if" or "ifdef" or "ifndef":
                    if (!_fixedBranchHistory.TryGetValue(name, out ShaderSyntaxToken? taken))
                    {
                        return null;
                    }

                    selections[name] = taken;
                    open.Push((taken, false, !ReferenceEquals(taken, name)));
                    break;
                case "elif" or "else" when open.Count > 0:
                {
                    (ShaderSyntaxToken? branch, bool parent, _) = open.Pop();
                    open.Push((branch, parent, parent || !ReferenceEquals(branch, name)));
                    break;
                }
                case "endif" when open.Count > 0:
                    open.Pop();
                    break;
                default:
                    return null;
            }

            i = SkipToNextLine(tokens, i) - 1;
        }

        return open.Count == 0 ? selections : null;
    }

    /// <summary>単位を書き換える始まりを決める。</summary>
    /// <returns>始まり。決められなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 書き換えの目印は、目印から後ろの処理をすべて単位の中でやり直せる場合だけ使用する。
    /// 並べた分岐の範囲を開閉していない、マクロを定義・削除していない、目印より外側の条件ブロックが変わっていない、
    /// 目印から後ろで開いたブロックがどれも並べない領域で、分岐を通っている、の 4 つである。
    /// </para>
    /// <para>使用できなければ、今までどおり巻き上げの目印から書き換える。</para>
    /// </remarks>
    private RewriteAnchor? FindRewriteStart()
    {
        if (_rewriteAnchor is { } rewrite && IsUsableRewriteAnchor(rewrite))
        {
            return rewrite;
        }

        return _unitAnchor is { } anchor && ReferenceEquals(anchor.Source, CurrentSource)
            ? new RewriteAnchor(anchor.Source, anchor.SourceIndex, anchor.OutputIndex, _conditionals.Count, _conditionals.Count > 0 ? _conditionals[^1] : null, _unrepeatableEvents)
            : null;
    }

    /// <summary>書き換えの目印から後ろの処理を、すべて単位の中でやり直せるかを判定する (<see cref="FindRewriteStart"/>)。</summary>
    /// <param name="rewrite">書き換えの目印。</param>
    /// <returns>やり直せる場合は <see langword="true"/>。</returns>
    private bool IsUsableRewriteAnchor(RewriteAnchor rewrite)
        => ReferenceEquals(rewrite.Source, CurrentSource)
           && rewrite.Events == _unrepeatableEvents
           && _conditionals.Count >= rewrite.Depth
           && ReferenceEquals(rewrite.Depth > 0 ? _conditionals[rewrite.Depth - 1] : null, rewrite.Outer)
           && _conditionals.Skip(rewrite.Depth).All(state => !state.Folded && state.KeptCondition is null && state.TakenBranch is not null && state.IsBranchActive);

    /// <summary>
    /// 関数や文の頭で分かれる領域なら、その単位の外へ条件を巻き上げて並べ替え、続きとして前処理する。
    /// </summary>
    /// <param name="directive">領域を始めた指令名のトークン (<c>if</c> / <c>ifdef</c> / <c>ifndef</c>)。</param>
    /// <param name="regionStart">領域の最初の分岐の先頭。</param>
    /// <param name="first">最初の分岐に通る条件。</param>
    /// <returns>書き換えた場合は <see langword="true"/>。呼び出し側は、この指令の処理をやめる。</returns>
    /// <remarks>
    /// <b>書き換えた単位を囲む <c>#if</c> を並べられる場合だけ書き換える。</b>
    /// 並べられないと、本体の中の <c>#if</c> がどれも外側を並べていない (OuterNotMerged) ことになり、
    /// 書き換える前は並べていた本体の領域まで並べなくなる (Unreal の NaniteRasterizer.usf の <c>HWRasterizePS</c>。
    /// シンボルを固定したバリアントの木で、仮引数の <c>#if NANITE_MESH_SHADER</c> を書き換えていた)。
    /// <para>
    /// <b>目印から後ろで処理した並べない領域は、通った分岐だけを残す</b> (<see cref="FindRewriteStart"/>)。
    /// 巻き上げると、通らない分岐の複製が組の数に入る。まだ閉じていない領域のブロックは、書き換えた単位の中に指令が残らないので、ここで閉じる。
    /// </para>
    /// </remarks>
    private bool TryRewriteEnclosingUnit(ShaderSyntaxToken directive, int regionStart, SymbolCondition first)
    {
        if (!IsHoistingEnabled
            || !FixUnmergedSymbols(first).EnumerateSymbols().Any()
            || _hoisting
            || IsSkipping
            || !CurrentSource.IsFile
            || FindRewriteStart() is not { } anchor
            || _conditionals.Any(state => state.KeptCondition is null && state.IsConfigurationDependent)
            || (_options.MergeOnlyRegions is { } allowed
                && !allowed.Contains(new MergedRegion(directive.Source.FilePath, directive.Span.Start))))
        {
            return false;
        }

        TokenSource source = CurrentSource;
        ImmutableArray<ShaderSyntaxToken> tokens = source.Tokens;

        // 括弧の外の領域は、制御文の頭 (if / for / while) で始まり、構文の単位で閉じていないものだけを書き換える。閉じていれば今までどおり並べる。
        // それ以外の形は、展開する前のトークンから単位の終わりを決められない。URP の LightingUtility.hlsl の
        // #if USE_SHAPE_LIGHT_TYPE_0 / SHAPE_LIGHT(0) / #endif は、展開した本体が ; で終わるが、書かれたトークンは ) で終わる。
        // 単位の終わりを後ろの構造体の } まで探し、構造体の ; の手前で切っていた。
        // else で始まる領域は、前の if の文の続きである。else から先だけを複製すると、if が別の #if の中にあるとき、
        // if の無い構成の木に else だけが残る (Unreal の ReflectionEnvironmentComposite.ush の #if REFLECTION_COMPOSITE_HAS_BOX_CAPTURES / else / #endif)。
        // 制御文の前の属性 (BRANCH など) は除き、その次のトークンで判定する (ConditionalRegionScanner.SkipStatementAttributes)。
        // 閉じた文の後ろに制御文の頭を書く形と、属性だけを書き分ける形も同じく扱う (ConditionalRegionScanner.IsControlHeadRegion)。
        // 関数や制御文の頭の後ろで本体の { … } だけを書き分ける形は、頭を分岐ごとに複製する (ConditionalRegionScanner.IsBodyAlternativeRegion)。
        // 決まった形と判定できない領域も、次の場所では形によらず書き換えを試す。複製した単位が閉じていなければ並べない (CanMergeRewritten)。
        // 分岐ごとに括弧が釣り合わなくてよい。単位の中の同じ条件の領域は同じ分岐を選ぶ (SelectPairedBranches)。
        // - 波括弧の中 (関数の本体の文など)。両方の分岐で if 文のブロックを開く形 (Unreal の SceneCullingBuildExplicitBounds.usf の #if DO_FULL_REBUILD) や、
        //   2 つの領域でブロックを開閉する形 (HDRP の ShaderPassForward.hlsl の #ifdef DEBUG_DISPLAY) は、ブロックが閉じるところまでを複製する。
        //   決まった形 (制御文の頭など) と判定した領域も、その形で書き換えられなければ試す。
        // - 関数の外の、宣言の始まりにある領域で、分岐が { で始まらないもの。関数の頭や属性だけを書き分け、#endif の後ろに本体が続く形である
        //   (URP の CopyDepthPass.hlsl の SV_Depth / SV_Target、HDRP の ShaderPassFullScreenDebug.hlsl の [earlydepthstencil])。
        //   関数の頭の後ろの領域は、本体の書き分け (IsBodyAlternativeRegion) として扱う。
        bool known = true;
        bool inBlock = false;
        bool declarationStart = false;

        // 目印から後ろで処理した並べない領域の、通った分岐。閉じていないブロックは、今の分岐を通っている。
        Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections = new(_closedFixedBranches, ReferenceEqualityComparer.Instance);
        List<ConditionalState> open = [.. _conditionals.Skip(anchor.Depth)];

        foreach (ConditionalState state in open)
        {
            selections[state.Directive] = state.TakenBranch;
        }

        // 文の目印 (波括弧の中の文の始まり、関数の外の宣言の始まり)。形によらず書き換える単位は、ここから始める。
        // 書き換えの目印が関数の頭やファイルの始まりにあると、関数の全体やファイルの始まりからを単位にしてしまう。
        // 目印から後ろで開いた領域が無い場合だけ使用する (開いた領域の分岐を選べない)。
        RewriteAnchor? statement = _unitAnchor is { } unitAnchor
                                   && ReferenceEquals(unitAnchor.Source, source)
                                   && unitAnchor.OutputIndex >= anchor.OutputIndex
                                   && open.Count == 0
            ? new RewriteAnchor(unitAnchor.Source, unitAnchor.SourceIndex, unitAnchor.OutputIndex, _conditionals.Count, _conditionals.Count > 0 ? _conditionals[^1] : null, _unrepeatableEvents)
            : null;

        if (_unitParenDepth <= 0)
        {
            int head = ConditionalRegionScanner.SkipStatementAttributes(tokens, regionStart, tokens.Length, GetMacroShape);

            // 閉じた領域でも、後ろに else が続けば、領域の中の if 文は閉じていない。else の領域までを単位にして書き換える
            // (Unreal の ReflectionEnvironmentComposite.ush の #if REFLECTION_COMPOSITE_HAS_BOX_CAPTURES / #if …SPHERE… / BRANCH if (…) / #endif / { … } / #endif の後ろに、
            // #if …SPHERE… / #if …BOX… / else / #endif / { … } / #endif が続く)。以前は後ろの領域を並べず、SPHERE の値ごとの木を作っていた。
            ConditionalRegionLayout layout = ConditionalRegionScanner.Scan(tokens, regionStart, out int regionEnd, GetMacroShape);

            if (layout != ConditionalRegionLayout.NotSelfContained
                && !(layout == ConditionalRegionLayout.Mergeable && ConditionalRegionScanner.IsFollowedByElse(tokens, regionEnd)))
            {
                return false;
            }

            known = (head < tokens.Length && tokens[head].Text is "if" or "for" or "while")
                    || ConditionalRegionScanner.IsControlHeadRegion(tokens, regionStart, regionEnd, GetMacroShape)
                    || ConditionalRegionScanner.IsBodyAlternativeRegion(tokens, regionStart, regionEnd, GetMacroShape);

            inBlock = ConditionalRegionScanner.IsInBlock(tokens, regionStart);
            declarationStart = !inBlock
                               && statement is { } start
                               && FindDirectiveHash(tokens, directive, start.SourceIndex) == start.SourceIndex
                               && regionStart < tokens.Length
                               && tokens[regionStart].Kind != ShaderSyntaxKind.OpenBraceToken;

            if (!known && !inBlock && !declarationStart)
            {
                return false;
            }
        }

        RewriteAnchor chosen = anchor;
        List<ShaderSyntaxToken> rewritten = [];
        int unitEnd = -1;
        List<(ShaderSyntaxToken? Next, ShaderSyntaxToken Endif)>? ends = null;

        // else の後ろの本体を書き分ける形 (IsBodyAlternativeRegion) は、else から先を複製すると 1 本の木に else が続く。前の if 文の始まりから単位にする (下の else の扱い)。
        bool afterElse = ConditionalRegionScanner.FindPreviousCodeToken(tokens, regionStart) is { } previousCode && tokens[previousCode].TextIs("else");
        bool blockContext = ConditionalRegionScanner.IsInBlock(tokens, regionStart);
        bool built = (known || inBlock) && !afterElse && TryBuild(pairing: !known, anchor, out rewritten, out unitEnd, out ends);

        if (!built
            && !afterElse
            && statement is { } statementAnchor
            && (declarationStart || (inBlock && ConditionalRegionScanner.IsInBlock(tokens, statementAnchor.SourceIndex))))
        {
            chosen = statementAnchor;
            built = TryBuild(pairing: true, chosen, out rewritten, out unitEnd, out ends);
        }

        // 分岐が else で始まる領域は、領域の前の if 文の続きである。if 文の始まりから単位にする。
        // HDRP の ShaderPassRaytracingVisibility.hlsl は、if (!isVisible) { … } の後ろの #if defined(TRANSPARENT_COLOR_SHADOW) && defined(_SURFACE_TYPE_TRANSPARENT) の
        // #else を else { … } で始める。以前は並べず (RegionNotSelfContained)、_SURFACE_TYPE_TRANSPARENT の値ごとの木を作っていた。
        // if 文の中の指令は、閉じた並べない領域のものに限る。その領域は通った分岐を選んで書き換える (FixedSelectionsBetween)。
        // Unreal の MotionBlurApply.usf は、構成によらない #if DEBUG_OVERLAY_SAMPLES を中に含む if 文の後ろに、
        // #if DIM_TILE_CLASSIFICATION == … / else / #else / else if (bFastPath) / #endif / { … } と書く。以前は扱わず、DIM_TILE_CLASSIFICATION の値ごとの木を作っていた。
        if (!built
            && inBlock
            && open.Count == 0
            && _closedIfStatement is { } closedIf
            && closedIf.OutputEnd == _output.Count - (afterElse ? 1 : 0)
            && closedIf.Anchor.Depth == _conditionals.Count
            && IsUsableRewriteAnchor(closedIf.Anchor)
            && (afterElse || ConditionalRegionScanner.StartsWithElse(tokens, regionStart))
            && FindDirectiveHash(tokens, directive, closedIf.Anchor.SourceIndex) is { } ifHash
            && FixedSelectionsBetween(tokens, closedIf.Anchor.SourceIndex, ifHash) is { } fixedSelections)
        {
            foreach ((ShaderSyntaxToken region, ShaderSyntaxToken? taken) in fixedSelections)
            {
                selections[region] = taken;
            }

            chosen = closedIf.Anchor;
            built = TryBuild(pairing: true, chosen, out rewritten, out unitEnd, out ends, endFromRegion: true);
        }

        // どの分岐も、領域の前で開いたブロックを閉じる。そのブロックを開いた文の始まりから、領域の終わりまでを単位にする。
        // Unreal の DistanceFieldShadowingShared.ush の RayTraceHeightfieldLocal は、for 文の本体の途中の #if DF_SHADOW_QUALITY == 2 / #else の
        // どちらの分岐でも、for 文の } を閉じて return まで書く。以前は並べず、DF_SHADOW_QUALITY の値ごとの木を作っていた。
        if (!built
            && inBlock
            && open.Count == 0
            && _blockStatementAnchors.Count > 0
            && _blockStatementAnchors[^1].Anchor is { } blockStart
            && blockStart.Depth == _conditionals.Count
            && IsUsableRewriteAnchor(blockStart)
            && ConditionalRegionScanner.Scan(tokens, regionStart, out int closingEnd, GetMacroShape) == ConditionalRegionLayout.NotSelfContained
            && EveryBranchClosesBlock(tokens, FindDirectiveHash(tokens, directive, blockStart.SourceIndex), closingEnd))
        {
            chosen = blockStart;
            built = TryBuild(pairing: true, chosen, out rewritten, out unitEnd, out ends, endFromRegion: true, endAtRegion: true);
        }

        // 目印が、関数の頭の全体を書き分ける並べない領域の内側にある。領域の外の目印から書き換える (_rewriteAnchorBeforeFixed)。
        if (!built
            && (known || inBlock)
            && _rewriteAnchorBeforeFixed is { } outer
            && outer.Depth < anchor.Depth
            && IsUsableRewriteAnchor(outer))
        {
            open = [.. _conditionals.Skip(outer.Depth)];
            selections = new(_closedFixedBranches, ReferenceEqualityComparer.Instance);

            foreach (ConditionalState state in open)
            {
                selections[state.Directive] = state.TakenBranch;
            }

            chosen = outer;
            built = TryBuild(pairing: !known, chosen, out rewritten, out unitEnd, out ends);
        }

        if (!built)
        {
            return false;
        }

        CloseOpenFixedRegions(open, ends!);

        // 単位の始まりから出し直す。出した手前の部分と、数えた括弧の深さは捨てる (始まりでは深さ 0 である)。
        _output.RemoveRange(chosen.OutputIndex, _output.Count - chosen.OutputIndex);
        _unitParenDepth = 0;
        _unitBracketDepth = 0;
        _unitInitializerDepth = 0;
        _conditionalRangeStart = Math.Min(_conditionalRangeStart, _output.Count);

        source.Index = unitEnd;

        // 波括弧の中の単位は、書き換えたトークンの前に出力しない { を置き、領域の形を判定するときにブロックの中だと分かるようにする (CanMergeRewritten)。
        int skipped = blockContext ? 1 : 0;
        TokenSource unit = new(blockContext ? [OpenBraceBefore(rewritten), .. rewritten] : [.. rewritten], IsFile: true, MacroName: null, IncludePath: null)
        {
            IsRewrittenUnit = true,
            Index = skipped,
        };

        _sources.Add(unit);
        _unitAnchor = (unit, skipped, _output.Count);
        PlaceRewriteAnchor(_unitAnchor);
        _rewrittenUnits++;

        return true;

        // 単位の終わりを決めて書き換え、並べられるかを確かめる。
        // endFromRegion: 単位の終わりを、目印ではなく領域の始まりから探す。目印が領域の前の if 文の始まりの場合である (if 文はその } で終わる)。
        // endAtRegion: 単位を領域の終わり (#endif の行の次) で終える。どの分岐も領域の前で開いたブロックを閉じる場合である。
        bool TryBuild(
            bool pairing,
            RewriteAnchor anchor,
            out List<ShaderSyntaxToken> rewritten,
            out int unitEnd,
            out List<(ShaderSyntaxToken? Next, ShaderSyntaxToken Endif)>? ends,
            bool endFromRegion = false,
            bool endAtRegion = false)
        {
            rewritten = [];
            unitEnd = -1;
            ends = null;

            // else で始まる単位は、前の if 文の続きである。複製すると else が続く (形によらない書き換えだけ確かめる。決まった形は今までどおり)。
            if (pairing && StartsWithElse(tokens, anchor.SourceIndex))
            {
                return false;
            }

            if (FindDirectiveHash(tokens, directive, anchor.SourceIndex) is not { } hash
                || hash >= regionStart
                || (endAtRegion || (endFromRegion && afterElse) ? FindScannedRegionEnd() : FindRewriteUnitEnd(tokens, endFromRegion ? hash : anchor.SourceIndex, directive, selections)) is not { } foundEnd
                || (pairing ? ExtendToRegionEnd(tokens, endFromRegion ? hash : anchor.SourceIndex, foundEnd) : foundEnd) is not { } extended
                || (endAtRegion ? extended : ExtendPastHeadBranch(extended)) is not { } end
                || end <= regionStart
                || FindOpenRegionEnds(tokens, regionStart, end, open.Count) is not { } found)
            {
                return false;
            }

            // まず、どの分岐も並べて書き換える。並べられなければ、どの構成でも成り立たない組の分岐を除いて書き換え直す
            // (関数の本体を 2 つの領域で書き分ける形。RewriteUnit)。除くのは並べられない場合だけにする。除くと、
            // 書き換えた単位の中の領域の形が変わり、並べていた形でも読み方が変わることがある (HDRP の FinalPass.shader が取り込む FSRCommon.hlsl の ApplyRCAS)。
            List<ShaderSyntaxToken> unitTokens = [.. tokens.Skip(anchor.SourceIndex).Take(end - anchor.SourceIndex)];
            int headerFrom = endFromRegion ? hash - anchor.SourceIndex : 0;

            if (!TryRewrite(rewritten, context: null))
            {
                rewritten = [];

                if (!TryRewrite(rewritten, context: SymbolCondition.Always))
                {
                    return false;
                }
            }

            bool TryRewrite(List<ShaderSyntaxToken> output, SymbolCondition? context)
            {
                int copies = 0;
                return RewriteUnit(unitTokens, output, ref copies, selections, pairing, headerFrom, context)
                       && copies >= 2
                       && CanMergeRewritten([.. output], directive, first, blockContext);
            }

            unitEnd = end;
            ends = found;
            return true;
        }

        // 単位が書き換える領域の #endif で終わり、後ろの分岐が制御文の頭で終わる場合は、#endif の後ろの文まで延ばす (ConditionalRegionScanner.HasLaterHeadBranch)。
        // 単位の終わりは最初の分岐で決める。Unreal の HairStrandsInterpolation.usf の #if PERMUTATION_USE_SINGLE_GUIDE == 1 / const uint K = 0; / #else /
        // [unroll] for (…) / #endif / { … } は、最初の分岐の文が領域の中で終わり、for の頭だけの分岐に ; を足して、本体の { … } を for から切り離していた。
        int? ExtendPastHeadBranch(int end)
        {
            if (ConditionalRegionScanner.Scan(tokens, regionStart, out int regionEnd, GetMacroShape) is not ConditionalRegionLayout.NotSelfContained
                || end != regionEnd)
            {
                return end;
            }

            // 関数の頭の後ろで本体を書き分け、続く領域でも本体を書き分ける形は、続く領域までを単位にする (ConditionalRegionScanner.SkipFollowingBodyRegions)。
            if (ConditionalRegionScanner.IsBodyAlternativeRegion(tokens, regionStart, regionEnd, GetMacroShape))
            {
                return ConditionalRegionScanner.SkipFollowingBodyRegions(tokens, regionEnd, GetMacroShape);
            }

            if (!ConditionalRegionScanner.HasLaterHeadBranch(tokens, regionStart, regionEnd, GetMacroShape))
            {
                return end;
            }

            // 本体が { … } のブロックなら、対応する } まで。FindRewriteUnitEnd は ( の無い { を文の始まりとみなさない (初期化子と区別できない)。
            return end < tokens.Length && tokens[end].Kind == ShaderSyntaxKind.OpenBraceToken
                ? FindBlockEnd(end)
                : FindRewriteUnitEnd(tokens, end, directive, selections);
        }

        // 書き換える領域の終わり (#endif の行の次)。else の後ろの本体の書き分けは、領域の中で本体が閉じる。
        // FindRewriteUnitEnd は ( の無い { を文の始まりとみなさない (初期化子と区別できない) ので使用しない。
        int? FindScannedRegionEnd()
        {
            ConditionalRegionScanner.Scan(tokens, regionStart, out int regionEnd, GetMacroShape);
            return regionEnd;
        }

        // { から対応する } の次の位置を求める。指令の行は数えない。
        int? FindBlockEnd(int open)
        {
            int depth = 0;

            for (int i = open; i < tokens.Length && i - open < MaxRewrittenTokens; i++)
            {
                if (IsDirectiveLineAt(tokens, i))
                {
                    i = SkipToNextLine(tokens, i) - 1;
                    continue;
                }

                if (tokens[i].Kind == ShaderSyntaxKind.OpenBraceToken)
                {
                    depth++;
                }
                else if (tokens[i].Kind == ShaderSyntaxKind.CloseBraceToken && --depth == 0)
                {
                    return i + 1;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// 文の始まりの目印が並べない領域の指令で消えたかを判定する。
    /// 書き換えの目印から後ろで、並べない領域だけを処理していれば <see langword="true"/> (<see cref="TryRewriteThroughFixedRegions"/>)。
    /// </summary>
    /// <returns>書き換えの目印から前処理し直せて、目印から後ろに並べない領域があれば <see langword="true"/>。</returns>
    private bool HasFixedRegionsAfterRewriteAnchor()
        => FindFixedRewriteAnchor() is not null;

    /// <summary>
    /// 後ろで並べない領域だけを処理した、前処理し直せる書き換えの目印を返す (<see cref="TryRewriteThroughFixedRegions"/>)。
    /// </summary>
    /// <returns>目印。無ければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 今の目印が並べない領域の内側にあり、その領域を閉じた後なら、領域の外の目印 (<see cref="_rewriteAnchorBeforeFixed"/>) を使用する。
    /// NaniteRasterizer.usf の <c>#if WORKGRAPH_NODE</c> / <c>[Shader("node")]</c> … / <c>#endif</c> / <c>[numthreads(THREADGROUP_SIZE, 1, 1)]</c> がこの形である。
    /// </remarks>
    private RewriteAnchor? FindFixedRewriteAnchor()
    {
        foreach (RewriteAnchor? candidate in (ReadOnlySpan<RewriteAnchor?>)[_rewriteAnchor, _rewriteAnchorBeforeFixed])
        {
            if (candidate is { } rewrite
                && (_conditionals.Count > rewrite.Depth || _closedFixedBranches.Count > 0)
                && IsUsableRewriteAnchor(rewrite))
            {
                return rewrite;
            }
        }

        return null;
    }

    /// <summary>
    /// 条件で中身が変わるマクロを使用する単位の途中に並べない領域の指令があれば、その領域を通った分岐だけにして単位を書き換え、続きとして前処理する。
    /// </summary>
    /// <returns>書き換えた場合は <see langword="true"/>。呼び出し側は、今のトークンの処理をやめる (書き換えた単位の中でもう一度読む)。</returns>
    /// <remarks>
    /// <para>
    /// 巻き上げの目印 (<see cref="_unitAnchor"/>) は、文のトークンを出した後の指令で消える。HDRP の ShaderPassDecal.hlsl の <c>Frag</c> は、
    /// 仮引数の並びの途中の <c>#if (SHADERPASS == SHADERPASS_DBUFFER_PROJECTOR) || …</c> (パスごとに値が決まる) の中で <c>OUTPUT_DBUFFER(outDBuffer)</c>
    /// (<c>DECALS_4RT</c> で書き分ける) を使用する。目印が無いので複製できず、<c>DECALS_4RT</c> を並べ直していた。
    /// </para>
    /// <para>
    /// <b>関数の頭の書き換え (<see cref="TryRewriteEnclosingUnit"/>) と同じく、書き換えの目印から単位を書き換える。</b>
    /// 目印から後ろで処理した並べない領域は、通った分岐だけを残す。書き換えた単位には指令が残らないので、まだ閉じていない領域のブロックはここで閉じる。
    /// 書き換えた単位を前処理し直すと、そのマクロの位置では目印が単位の始まりにあり、今までどおり複製する。
    /// まだ処理していない領域は、そのまま残す (前処理し直すときに処理する)。
    /// Unreal の NaniteRasterizer.usf の <c>MicropolyRasterize</c> は、<c>#if WORKGRAPH_NODE</c> の中で属性を書き、
    /// <c>[numthreads(THREADGROUP_SIZE, 1, 1)]</c> (<c>NANITE_VERT_REUSE_BATCH</c> で書き分ける) の後ろの仮引数の並びにも <c>#if WORKGRAPH_NODE</c> がある。
    /// </para>
    /// </remarks>
    private bool TryRewriteThroughFixedRegions()
    {
        if (_hoisting
            || IsSkipping
            || !CurrentSource.IsFile
            || FindFixedRewriteAnchor() is not { } anchor
            || _conditionals.Any(state => state.KeptCondition is null && state.IsConfigurationDependent))
        {
            return false;
        }

        TokenSource source = CurrentSource;
        ImmutableArray<ShaderSyntaxToken> tokens = source.Tokens;
        int position = source.Index;
        List<ConditionalState> open = [.. _conditionals.Skip(anchor.Depth)];
        Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections = new(_closedFixedBranches, ReferenceEqualityComparer.Instance);

        foreach (ConditionalState state in open)
        {
            selections[state.Directive] = state.TakenBranch;
        }

        List<ShaderSyntaxToken> rewritten = [];

        // 書き換える領域は無い。単位の終わりを探すときの領域の指令名には、指令でないトークンを渡す。
        if (FindRewriteUnitEnd(tokens, anchor.SourceIndex, tokens[position], selections) is not { } end
            || end <= position
            || FindOpenRegionEnds(tokens, position, end, open.Count, depth: 0) is not { } ends
            || SelectFixedBranches([.. tokens.Skip(anchor.SourceIndex).Take(end - anchor.SourceIndex)], selections) is not { } selected)
        {
            return false;
        }

        AppendUnit(selected, rewritten);

        CloseOpenFixedRegions(open, ends);

        // 単位の始まりから出し直す (TryRewriteEnclosingUnit と同じ)。
        _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);
        _unitParenDepth = 0;
        _unitBracketDepth = 0;
        _unitInitializerDepth = 0;
        _conditionalRangeStart = Math.Min(_conditionalRangeStart, _output.Count);

        source.Index = end;

        TokenSource unit = new([.. rewritten], IsFile: true, MacroName: null, IncludePath: null) { IsRewrittenUnit = true };
        _sources.Add(unit);
        _unitAnchor = (unit, 0, _output.Count);
        PlaceRewriteAnchor(_unitAnchor);
        _rewrittenUnits++;

        return true;
    }

    /// <summary>単位の中の、処理した並べない領域を、通った分岐の中身に置き換える。ほかの領域はそのまま残す。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="selections">処理した並べない領域の、通った分岐 (<see cref="TryRewriteEnclosingUnit"/>)。</param>
    /// <returns>置き換えたトークン。領域を分岐に分けられなければ <see langword="null"/>。</returns>
    private static List<ShaderSyntaxToken>? SelectFixedBranches(List<ShaderSyntaxToken> unit, Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections)
    {
        List<ShaderSyntaxToken> result = [];

        for (int i = 0; i < unit.Count; i++)
        {
            if (!IsDirectiveLineAt(unit, i)
                || unit[i + 1].Text is not ("if" or "ifdef" or "ifndef")
                || !selections.TryGetValue(unit[i + 1], out ShaderSyntaxToken? taken))
            {
                result.Add(unit[i]);
                continue;
            }

            if (ReadRewriteBranches(unit, i, requireBalanced: false) is not { } branches)
            {
                return null;
            }

            if (taken is not null)
            {
                int index = branches.FindIndex(b => ReferenceEquals(unit[b.Hash + 1], taken));

                if (index < 0
                    || SelectFixedBranches(unit.GetRange(branches[index].LineEnd, branches[index].End - branches[index].LineEnd), selections) is not { } body)
                {
                    return null;
                }

                result.AddRange(body);
            }

            i = SkipToNextLine(unit, branches[^1].End) - 1;
        }

        return result;
    }

    /// <summary>書き換えた単位を囲む <c>#if</c> を、並べられるかを判定する。</summary>
    /// <param name="rewritten">書き換えたトークン。先頭が囲む <c>#if</c> の行である。</param>
    /// <param name="directive">書き換える前の領域を始めた指令名のトークン。</param>
    /// <param name="first">最初の分岐に通る条件。</param>
    /// <param name="inBlock">書き換える前の領域が波括弧の中 (関数の本体など) にあるか。</param>
    /// <returns>並べられない理由が無い場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>前処理するときと同じ判定 (<see cref="FindDeclineReason"/>) を、書き換えたトークンを読む位置に置いて行う。</para>
    /// <para>
    /// <b>波括弧の中の単位は、判定するトークンの前に <c>{</c> を置く。</b>
    /// 書き換えたトークンだけでは、中の領域が <c>}</c> の後ろに <c>{ … }</c> のブロックを書き分ける形を、関数の中のブロックか関数の本体か区別できない
    /// (ConditionalRegionScanner の AllowsBlockBranch)。Unreal の ReflectionEnvironmentComposite.ush の BOX と SPHERE の 2 つの領域を合わせて書き換えると、
    /// BOX の分岐の中に <c>#if …SPHERE…</c> / <c>if (…) { … } else { … }</c> / <c>#else</c> / <c>{ … }</c> / <c>#endif</c> ができる。
    /// </para>
    /// <para>
    /// <b>並べられない理由は、書き換える前の領域の理由として報告する</b> (<see cref="_rewriteDecline"/>)。
    /// 書き換える前の領域は構文の単位で閉じていないので、そのまま判定すると RegionNotSelfContained になる。
    /// 実際の理由は、書き換えた単位の中で構成によって定義の変わるマクロを使用することである場合が多い
    /// (HDRP の ShaderPassDepthOnly.hlsl の <c>Frag</c> の仮引数のセマンティクス <c>SV_TARGET_DECAL</c>)。
    /// </para>
    /// </remarks>
    private bool CanMergeRewritten(ImmutableArray<ShaderSyntaxToken> rewritten, ShaderSyntaxToken directive, SymbolCondition first, bool inBlock)
    {
        int hash = inBlock ? 1 : 0;

        if (inBlock)
        {
            rewritten = rewritten.Insert(0, OpenBraceBefore(rewritten));
        }

        TokenSource probe = new(rewritten, IsFile: true, MacroName: null, IncludePath: null)
        {
            Index = SkipToNextLine(rewritten, hash),
        };

        _sources.Add(probe);

        try
        {
            ConditionalRegionLayout layout = ConditionalRegionScanner.Scan(rewritten, probe.Index, out int end, GetMacroShape);
            BothBranchDeclineReason? reason = FindDeclineReason(layout, end, rewritten[hash + 1], FixUnmergedSymbols(first));
            _rewriteDecline = reason is { } found ? (directive, found) : null;
            return reason is null;
        }
        finally
        {
            _sources.RemoveAt(_sources.Count - 1);
        }
    }

    /// <summary>領域のどの分岐も、領域の前で開いたブロックをちょうど 1 つ閉じるかを判定する。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="hash">領域の <c>#if</c> の <c>#</c> の位置。</param>
    /// <param name="end">領域の終了位置 (<c>#endif</c> の行の次)。</param>
    /// <returns>どの分岐も <c>}</c> が <c>{</c> より 1 つ多ければ <see langword="true"/>。分岐の中に指令があれば <see langword="false"/>。</returns>
    private static bool EveryBranchClosesBlock(ImmutableArray<ShaderSyntaxToken> tokens, int? hash, int end)
    {
        if (hash is not { } start || start >= end)
        {
            return false;
        }

        int depth = 0;
        bool any = false;

        for (int i = SkipToNextLine(tokens, start); i < end; i++)
        {
            if (IsDirectiveLineAt(tokens, i))
            {
                // 分岐の終わり。入れ子の領域は扱わない。
                if (tokens[i + 1].Text is not ("elif" or "else" or "endif") || depth != -1)
                {
                    return false;
                }

                any = true;
                depth = 0;
                i = SkipToNextLine(tokens, i) - 1;
                continue;
            }

            if (tokens[i].Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                depth++;
            }
            else if (tokens[i].Kind == ShaderSyntaxKind.CloseBraceToken)
            {
                depth--;
            }
        }

        return any;
    }

    /// <summary>書き換えたトークンの前に置く、出力しない <c>{</c> を作る。</summary>
    /// <param name="rewritten">書き換えたトークン。</param>
    /// <returns>先頭のトークンの位置を持つ <c>{</c>。</returns>
    private static ShaderSyntaxToken OpenBraceBefore(IReadOnlyList<ShaderSyntaxToken> rewritten)
        => new(ShaderSyntaxKind.OpenBraceToken, rewritten[0].Source, rewritten[0].Span, "{");

    /// <summary>目印から後ろで開いた、並べない領域の続きの指令を探す。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="regionStart">書き換える領域の最初の分岐の先頭。</param>
    /// <param name="unitEnd">単位の次の位置。</param>
    /// <param name="count">開いたブロックの数。</param>
    /// <param name="depth">数え始める位置で開いている、書き換える領域のブロックの数。書き換える領域の中から数え始めるなら 1 である。</param>
    /// <returns>
    /// 内側のブロックから順に、今の分岐の次の分岐の指令名のトークン (無ければ <see langword="null"/>) と、<c>#endif</c> の指令名のトークン。
    /// 単位の中で閉じないブロックがあれば <see langword="null"/>。
    /// </returns>
    private static List<(ShaderSyntaxToken? Next, ShaderSyntaxToken Endif)>? FindOpenRegionEnds(
        ImmutableArray<ShaderSyntaxToken> tokens, int regionStart, int unitEnd, int count, int depth = 1)
    {
        List<(ShaderSyntaxToken? Next, ShaderSyntaxToken Endif)> ends = [];
        ShaderSyntaxToken? next = null;

        // 書き換える領域の中から数え始めるなら、その #endif で 0 になる。

        for (int i = regionStart; i < unitEnd && ends.Count < count; i++)
        {
            if (!IsDirectiveLineAt(tokens, i))
            {
                continue;
            }

            ShaderSyntaxToken name = tokens[i + 1];

            switch (name.Text)
            {
                case "if" or "ifdef" or "ifndef":
                    depth++;
                    break;
                case "endif" when depth > 0:
                    depth--;
                    break;
                case "endif":
                    ends.Add((next, name));
                    next = null;
                    break;
                case "elif" or "else" when depth == 0:
                    next ??= name;
                    break;
                default:
                    break;
            }
        }

        return ends.Count == count ? ends : null;
    }

    /// <summary>
    /// 目印から後ろで開いた、並べない領域のブロックを閉じる。書き換えた単位には、その領域の指令が残らない。
    /// </summary>
    /// <param name="open">開いたブロック (外側から順)。</param>
    /// <param name="ends">内側のブロックから順の、続きの指令 (<see cref="FindOpenRegionEnds"/>)。</param>
    /// <remarks>
    /// <c>#endif</c> を処理したときと同じく、今の分岐より後ろの分岐を非活性の範囲として記録し、領域を記録する。
    /// </remarks>
    private void CloseOpenFixedRegions(List<ConditionalState> open, List<(ShaderSyntaxToken? Next, ShaderSyntaxToken Endif)> ends)
    {
        for (int i = 0; i < ends.Count; i++)
        {
            ConditionalState state = open[^(i + 1)];
            (ShaderSyntaxToken? next, ShaderSyntaxToken endif) = ends[i];

            if (next is not null)
            {
                state.IsBranchActive = false;
                StartInactiveBranch(state, next);
            }

            EndInactiveBranch(state, endif);
            RecordKeywordRegion(state, endif);
            _conditionals.RemoveAt(_conditionals.Count - 1);
        }
    }

    /// <summary>
    /// 単位の終わりを探す。関数の頭の括弧が閉じた後の、本体の <c>}</c> か <c>;</c> の次である。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start">単位の始まり。</param>
    /// <param name="directive">書き換える領域を始めた指令名のトークン。</param>
    /// <param name="selections">処理した並べない領域の、通った分岐 (<see cref="TryRewriteEnclosingUnit"/>)。その領域は、通った分岐だけを数える。</param>
    /// <returns>単位の次の位置。見つからなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>指令の行は数えない。書き分けた分岐の括弧も数えるので、分岐ごとに開き方の違う書き方では見つからない。</para>
    /// <para>
    /// <b>文の後ろに <c>else</c> が続くときは、<c>if</c> の文がまだ続いている。</b>
    /// HDRP の LightEvaluation.hlsl は、<c>if (…) { … } else</c> までを <c>#if</c> で書き分け、<c>#endif</c> の後ろに次の <c>if</c> の文を書く。
    /// 最初の <c>}</c> で切ると、単位が領域の途中で終わって書き換えられなかった。
    /// </para>
    /// <para>
    /// <b>書き換える領域の中で文が終わっても、その領域の <c>#endif</c> までは単位を切らない。</b>
    /// 関数の本体だけを書き分ける形 (<c>f(…)</c> / <c>#if A</c> / <c>{ … }</c> / <c>#else</c> / <c>{ … }</c> / <c>#endif</c>) は、最初の分岐の <c>}</c> で関数が終わる。
    /// 閉じた文の後ろに制御文の頭を書く形 (<c>#if A</c> / <c>x = 0; if (x)</c> / <c>#endif</c> / <c>{ … }</c>) は、最初の分岐の中に文の切れ目がある。
    /// どちらも、そこで切ると単位が領域の途中で終わる。領域の中で文が続けば (後ろにコードがあれば)、切れ目は取り消す。
    /// ほかの領域の中の切れ目は今までどおりに切る。後ろの別の <c>#if</c> の中で文が終わる形 (Unreal の ReflectionEnvironmentComposite.ush) は、
    /// その領域の途中で切ったまま書き換え、残りの指令は元のファイルの続きとして処理する。
    /// </para>
    /// </remarks>
    private static int? FindRewriteUnitEnd(
        ImmutableArray<ShaderSyntaxToken> tokens, int start, ShaderSyntaxToken directive, Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections)
    {
        int paren = 0;
        int brace = 0;
        bool opened = false;

        // 文が終わった位置。次のトークンが else なら、文は続く。
        int? ended = null;

        // 書き換える領域の中で文が終わったときの、領域の数。その領域の #endif まで切れ目を待つ。-1 なら待っていない。
        int deferred = -1;

        // 書き換える領域を開いたときの領域の数。開いていなければ -1。
        int rewritten = -1;

        // #if の分岐は最初のものだけを数える。ほかの分岐には別の文が書かれていることがある
        // (#ifdef _A / if (y < b) / #else / y = d - y; if (y < d) / #endif / { … })。その ; で単位を切ると、領域の途中で終わる。
        Stack<bool> skipping = [];

        // 領域ごとの、通った分岐を覚えているか、通った分岐の指令名のトークン、外側が数えない分岐か。
        Stack<(bool Selected, ShaderSyntaxToken? Taken, bool ParentSkipping)> regions = [];

        for (int i = start; i < tokens.Length && i - start < MaxRewrittenTokens; i++)
        {
            if (IsDirectiveLineAt(tokens, i))
            {
                ShaderSyntaxToken name = tokens[i + 1];

                switch (name.Text)
                {
                    case "if" or "ifdef" or "ifndef":
                    {
                        bool parent = skipping.Count > 0 && skipping.Peek();
                        bool selected = selections.TryGetValue(name, out ShaderSyntaxToken? taken);
                        regions.Push((selected, taken, parent));

                        if (ReferenceEquals(name, directive))
                        {
                            rewritten = regions.Count;
                        }

                        skipping.Push(parent || (selected && !ReferenceEquals(taken, name)));
                        break;
                    }

                    case "elif" or "else" when skipping.Count > 0:
                    {
                        (bool selected, ShaderSyntaxToken? taken, bool parent) = regions.Peek();
                        skipping.Pop();
                        skipping.Push(parent || !selected || !ReferenceEquals(taken, name));
                        break;
                    }

                    case "endif" when skipping.Count > 0:
                        skipping.Pop();
                        regions.Pop();

                        if (deferred >= 0 && regions.Count < deferred)
                        {
                            ended = SkipToNextLine(tokens, i);
                            deferred = -1;
                        }

                        if (regions.Count < rewritten)
                        {
                            rewritten = -1;
                        }

                        break;
                    default:
                        break;
                }

                i = SkipToNextLine(tokens, i) - 1;
                continue;
            }

            if (skipping.Count > 0 && skipping.Peek())
            {
                continue;
            }

            if (ended is { } end)
            {
                if (tokens[i].Text != "else")
                {
                    return end;
                }

                ended = null;
                continue;
            }

            // 領域の中で文が続く。待っていた切れ目は取り消す。
            deferred = -1;

            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    paren++;
                    opened = true;
                    break;
                case ShaderSyntaxKind.CloseParenToken:
                    paren--;
                    break;
                // else と do の後ろの { は文のブロックである (初期化子ではない)。両方の分岐が else で始まる領域 (MotionBlurApply.usf の
                // #if … / else / #else / else if (bFastPath) / #endif / { … }) を if 文の始まりから書き換えるとき、最初の分岐は else だけである。
                case ShaderSyntaxKind.IdentifierToken when paren == 0 && brace == 0 && tokens[i].Text is "else" or "do":
                    opened = true;
                    break;
                case ShaderSyntaxKind.OpenBraceToken when paren == 0:
                    if (!opened)
                    {
                        return null;
                    }

                    brace++;
                    break;
                case ShaderSyntaxKind.CloseBraceToken when paren == 0:
                    brace--;

                    if (brace == 0)
                    {
                        EndStatement(i + 1);
                    }

                    if (brace < 0)
                    {
                        return null;
                    }

                    break;
                case ShaderSyntaxKind.SemicolonToken when paren == 0 && brace == 0:
                    // 単位の中で開いた領域の中の文 (閉じた文の後ろに制御文の頭を書く形) は、括弧が無くてもよい。その中の入れ子の領域の文も同じである。
                    if (!opened && !InRewrittenRegion())
                    {
                        return null;
                    }

                    EndStatement(i + 1);
                    break;
                case ShaderSyntaxKind.EndOfFileToken:
                    return ended;
                default:
                    break;
            }

            if (paren < 0)
            {
                return null;
            }
        }

        return ended;

        // 書き換える領域の中 (その中の入れ子の領域を含む) なら、書き換える領域の #endif まで待つ。
        // HDRP の LayeredLitData.hlsl の #if defined(_MAIN_LAYER_INFLUENCE_MODE) は、分岐の先頭の #ifdef _INFLUENCEMASK_MAP の中に文を書く。
        void EndStatement(int position)
        {
            if (InRewrittenRegion())
            {
                deferred = rewritten;
            }
            else
            {
                ended = position;
            }
        }

        bool InRewrittenRegion() => rewritten >= 0 && regions.Count >= rewritten;
    }

    /// <summary>
    /// 単位の頭にある最初の領域を外へ巻き上げ、分岐ごとに単位を並べる。並べた単位の中も同じく書き換える。
    /// </summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="output">書き換えたトークンを足す先。</param>
    /// <param name="copies">これまでに並べた単位の数 (条件の組の数)。上限と比較する。</param>
    /// <param name="selections">処理した並べない領域の、通った分岐。その領域は巻き上げず、通った分岐だけを残す。</param>
    /// <param name="pairing">
    /// 最初の領域の分岐ごとに括弧が釣り合うことを求めず、後ろの同じ条件の領域で同じ分岐を選ぶか (<see cref="SelectPairedBranches"/>)。
    /// 波括弧の中で形によらず書き換える場合だけ使用する。複製した単位が閉じているかは、呼び出し側が確認する。
    /// 並べた単位の中の領域を書き換えるときも同じく選ぶ。Unreal の ReflectionEnvironmentComposite.ush の BOX と SPHERE の 2 つの領域を合わせて書き換えると、
    /// BOX の分岐の中の <c>#if …SPHERE…</c> の後ろに、同じ条件の SPHERE の領域が続く。選ばないと、<c>else</c> で始まる領域が残った。
    /// </param>
    /// <param name="headerFrom">最初の領域を探し始める位置 (<see cref="FindHeaderRegion"/>)。</param>
    /// <param name="context">
    /// 外側で選んだ分岐の条件。指定すると、どの構成でも成り立たない組の分岐は中身を並べない。
    /// <see langword="null"/> なら、どの分岐も並べる (今までどおり)。
    /// </param>
    /// <returns>書き換えられた場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>外側で選んだ分岐と合わせて成り立たない分岐は、指令の行だけを残し、中身を並べない。</b>
    /// Unreal の HairStrandsCoverage.usf は、関数の頭の後ろで本体を <c>#if PERMUTATION_INPUT_TYPE == 0</c> / <c>{ … }</c> / <c>#endif</c> /
    /// <c>#if PERMUTATION_INPUT_TYPE == 1</c> / <c>{ … }</c> / <c>#endif</c> と 2 つの領域で書き分ける (値は 0 と 1 だけ)。
    /// 本体が 2 つ続く組と本体の無い組はどの構成にも存在しないが、並べると構文として通らず、単位を並べられない (<see cref="CanMergeRewritten"/>)。
    /// </para>
    /// <para>
    /// <b>組の数は、並べた単位を 1 つずつ数える。</b>
    /// 分岐の数を掛け合わせると、兄弟の分岐の中でも同じ数を掛けるので、実際の組の数より大きくなる。
    /// HDRP の ShaderPassForward.hlsl の <c>Frag</c> は 16 組だが、32 と数えて上限を超え、書き換えなかった。
    /// </para>
    /// </remarks>
    private bool RewriteUnit(
        List<ShaderSyntaxToken> unit,
        List<ShaderSyntaxToken> output,
        ref int copies,
        Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections,
        bool pairing = false,
        int headerFrom = 0,
        SymbolCondition? context = null)
    {
        bool prune = context is not null;
        SymbolCondition chosen = context ?? SymbolCondition.Always;

        if (FindHeaderRegion(unit, headerFrom) is not { } region)
        {
            if (++copies > MaxRewrittenCopies)
            {
                return false;
            }

            AppendUnit(prune ? RemoveImpossibleBranches(unit, chosen) : unit, output);
            return output.Count <= MaxRewrittenTokens;
        }

        if (ReadRewriteBranches(unit, region, requireBalanced: !pairing && !selections.ContainsKey(unit[region + 1])) is not { } branches)
        {
            return false;
        }

        (int endifHash, int regionEnd) = (branches[^1].End, SkipToNextLine(unit, branches[^1].End));
        List<ShaderSyntaxToken> prefix = unit.GetRange(0, region);
        List<ShaderSyntaxToken> suffix = unit.GetRange(regionEnd, unit.Count - regionEnd);

        // 処理した並べない領域は、通った分岐だけを残す。
        if (selections.TryGetValue(unit[region + 1], out ShaderSyntaxToken? taken))
        {
            List<ShaderSyntaxToken> body = [];

            if (taken is not null)
            {
                int index = branches.FindIndex(b => ReferenceEquals(unit[b.Hash + 1], taken));

                if (index < 0)
                {
                    return false;
                }

                body = unit.GetRange(branches[index].LineEnd, branches[index].End - branches[index].LineEnd);
            }

            return RewriteUnit([.. prefix, .. body, .. suffix], output, ref copies, selections, context: context);
        }

        bool hasElse = branches.Any(b => unit[b.Hash + 1].Text == "else");
        SymbolCondition? remaining = SymbolCondition.Always;

        for (int index = 0; index < branches.Count; index++)
        {
            (int lineHash, int lineEnd, int end) = branches[index];
            int lineStart = output.Count;
            AppendLine(unit, lineHash, lineEnd, output);

            // 巻き上げた #if の指令名 (複製したもの) を覚える。その分岐の範囲は、位置ではなくトークンで条件を引く (CloseBranchRange)。
            if (lineHash == region)
            {
                _rewrittenDirectives.Add(output[lineStart + 1]);
            }

            SymbolCondition? branch = ReadRewriteBranchCondition(unit, lineHash, lineEnd, ref remaining);

            if (prune && branch is { } written && IsImpossibleRewriteBranch(chosen.And(written)))
            {
                continue;
            }

            List<ShaderSyntaxToken> rest = pairing ? SelectPairedBranches(suffix, unit, branches, index) : suffix;

            if (!RewriteUnit(TerminateHeader([.. prefix, .. unit.GetRange(lineEnd, end - lineEnd), .. rest]), output, ref copies, selections, pairing, context: !prune ? null : branch is { } known ? chosen.And(known) : chosen))
            {
                return false;
            }
        }

        // #else が無ければ、どの分岐も通らない構成の単位を足す。どの構成にも存在しなければ足さない。
        if (!hasElse && !(prune && remaining is { } none && IsImpossibleRewriteBranch(chosen.And(none))))
        {
            output.Add(unit[endifHash].Duplicate(isAtLineStart: true));
            output.Add(new ShaderSyntaxToken(ShaderSyntaxKind.IdentifierToken, unit[endifHash + 1].Source, unit[endifHash + 1].Span, "else"));

            List<ShaderSyntaxToken> rest = pairing ? SelectPairedBranches(suffix, unit, branches, branches.Count) : suffix;

            if (!RewriteUnit(TerminateHeader([.. prefix, .. rest]), output, ref copies, selections, pairing, context: !prune ? null : remaining is { } rest2 ? chosen.And(rest2) : chosen))
            {
                return false;
            }
        }

        AppendLine(unit, endifHash, regionEnd, output);
        return output.Count <= MaxRewrittenTokens;
    }

    /// <summary>
    /// 単位の中の領域で、外側で選んだ分岐と合わせて成り立たない分岐の中身を除く (<see cref="RewriteUnit"/>)。指令の行は残す。
    /// </summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="context">外側で選んだ分岐の条件。</param>
    /// <returns>中身を除いた単位。</returns>
    /// <remarks>
    /// 単位の頭より後ろの領域は、分岐ごとに単位を並べない (<see cref="FindHeaderRegion"/>)。
    /// 関数の本体を 2 つの領域で書き分ける形 (Unreal の HairStrandsCoverage.usf) では、1 つ目の領域の分岐を選んだ単位に、2 つ目の領域がそのまま残る。
    /// 2 つ目の領域の分岐はその単位の中では成り立たないので、中身を除かないと本体が 2 つ続く。
    /// </remarks>
    private List<ShaderSyntaxToken> RemoveImpossibleBranches(List<ShaderSyntaxToken> unit, SymbolCondition context)
    {
        List<ShaderSyntaxToken> result = [];

        for (int i = 0; i < unit.Count; i++)
        {
            if (!IsDirectiveLineAt(unit, i)
                || unit[i + 1].Text is not ("if" or "ifdef" or "ifndef")
                || ReadRewriteBranches(unit, i, requireBalanced: false) is not { } branches)
            {
                result.Add(unit[i]);
                continue;
            }

            SymbolCondition? remaining = SymbolCondition.Always;

            foreach ((int hash, int lineEnd, int end) in branches)
            {
                result.AddRange(unit.GetRange(hash, lineEnd - hash));

                if (ReadRewriteBranchCondition(unit, hash, lineEnd, ref remaining) is not { } branch || !IsImpossibleRewriteBranch(context.And(branch)))
                {
                    result.AddRange(unit.GetRange(lineEnd, end - lineEnd));
                }
            }

            int regionEnd = SkipToNextLine(unit, branches[^1].End);
            result.AddRange(unit.GetRange(branches[^1].End, regionEnd - branches[^1].End));
            i = regionEnd - 1;
        }

        return result;
    }

    /// <summary>書き換える単位の分岐に通る条件を読む (<see cref="RewriteUnit"/>)。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="lineHash">分岐の指令の行の <c>#</c> の位置。</param>
    /// <param name="lineEnd">指令の行の次の位置。</param>
    /// <param name="remaining">前の分岐がどれも成り立たない条件。読めなければ <see langword="null"/>。この分岐の分を除いて返す。</param>
    /// <returns>この分岐に通る条件。読めなければ <see langword="null"/>。</returns>
    private SymbolCondition? ReadRewriteBranchCondition(List<ShaderSyntaxToken> unit, int lineHash, int lineEnd, ref SymbolCondition? remaining)
    {
        SymbolCondition? before = remaining;

        switch (unit[lineHash + 1].Text)
        {
            case "else":
                remaining = SymbolCondition.Never;
                return before;

            case "if" or "elif"
                when TryReadCondition([.. unit.GetRange(lineHash + 2, lineEnd - lineHash - 2)], new ConditionReading(_options.BothBranchSymbols, Record: false, UseMacroConditions: true))
                    is { IsUnknown: false } written:
                remaining = before?.And(written.Negate());
                return before?.And(written);

            case "ifdef" or "ifndef"
                when lineEnd == lineHash + 3 && _options.BothBranchSymbols.Contains(unit[lineHash + 2].Text):
                SymbolCondition symbol = SymbolCondition.Symbol(unit[lineHash + 2].Text, unit[lineHash + 1].Text == "ifdef");
                remaining = before?.And(symbol.Negate());
                return before?.And(symbol);

            default:
                remaining = null;
                return null;
        }
    }

    /// <summary>書き換える単位の分岐の組が、どの構成でも成り立たないかを判定する (<see cref="RewriteUnit"/>)。</summary>
    /// <param name="condition">外側で選んだ分岐の条件と、その分岐の条件の積。</param>
    /// <returns>今の位置の条件と合わせて成り立たない場合は <see langword="true"/>。</returns>
    private bool IsImpossibleRewriteBranch(SymbolCondition condition)
        => !condition.IsUnknown
           && !CurrentCondition.IsUnknown
           && !_options.SymbolConstraints.IsPossible(FixUnmergedSymbols(CurrentCondition.And(condition)));

    /// <summary>指令の行を除いて、その位置から最初のトークンが <c>else</c> かを判定する。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="index">調べ始める位置。</param>
    /// <returns><c>else</c> であれば <see langword="true"/>。</returns>
    private static bool StartsWithElse(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        for (int i = index; i < tokens.Length; i++)
        {
            if (IsDirectiveLineAt(tokens, i))
            {
                i = SkipToNextLine(tokens, i) - 1;
                continue;
            }

            return tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i].TextIs("else");
        }

        return false;
    }

    /// <summary>
    /// 単位の終わりが領域の途中にあれば、その領域の <c>#endif</c> の行の次まで延ばす。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start">単位の始まり。</param>
    /// <param name="end">単位の次の位置 (<see cref="FindRewriteUnitEnd"/>)。</param>
    /// <returns>延ばした位置。<c>#endif</c> が見つからなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 2 つの領域でブロックを開閉する形 (HDRP の ShaderPassForward.hlsl の <c>#ifdef DEBUG_DISPLAY</c> / <c>if (!viewMaterial) {</c> … <c>#ifdef DEBUG_DISPLAY</c> / <c>}</c> / <c>#endif</c>) は、
    /// 後ろの領域の <c>}</c> で文が終わる。後ろの領域で同じ分岐を選ぶには、その領域を単位に含める必要がある (<see cref="SelectPairedBranches"/>)。
    /// </remarks>
    private static int? ExtendToRegionEnd(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end)
    {
        int depth = 0;

        for (int i = start; i < tokens.Length && i - start < MaxRewrittenTokens; i++)
        {
            if (i >= end && depth == 0)
            {
                return i;
            }

            if (!IsDirectiveLineAt(tokens, i))
            {
                continue;
            }

            switch (tokens[i + 1].Text)
            {
                case "if" or "ifdef" or "ifndef":
                    depth++;
                    break;
                case "endif":
                    depth--;
                    break;
                default:
                    break;
            }

            if (depth < 0)
            {
                return null;
            }

            i = SkipToNextLine(tokens, i) - 1;
        }

        // 単位がファイルの終わりまで続く場合。
        return depth == 0 && end <= tokens.Length ? end : null;
    }

    /// <summary>
    /// 単位の残りの中の、巻き上げた領域と同じ条件の領域で、同じ分岐を選ぶ。
    /// </summary>
    /// <param name="suffix">巻き上げた領域の後ろのトークン。</param>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="branches">巻き上げた領域の分岐 (<see cref="ReadRewriteBranches"/>)。</param>
    /// <param name="index">選んだ分岐の番号。分岐の数と同じなら、どの分岐も通らない構成 (<c>#else</c> の無い領域)。</param>
    /// <returns>同じ条件の領域を選んだ分岐の中身に置き換えたトークン。</returns>
    /// <remarks>
    /// <para>
    /// 同じ条件の領域は、条件の行と、<c>#elif</c> / <c>#else</c> の行がトークンとして同じものに限る (<c>ConditionalRegionScanner.TryPairRegions</c> と同じ)。
    /// どの構成でも、2 つの領域では同じ分岐が選ばれる。
    /// </para>
    /// <para>間に <c>#define</c>・<c>#undef</c>・<c>#include</c> があれば条件の値が変わりうるので、そこから先は置き換えない。</para>
    /// </remarks>
    private static List<ShaderSyntaxToken> SelectPairedBranches(
        List<ShaderSyntaxToken> suffix,
        List<ShaderSyntaxToken> unit,
        List<(int Hash, int LineEnd, int End)> branches,
        int index)
    {
        List<ShaderSyntaxToken> result = [];

        for (int i = 0; i < suffix.Count; i++)
        {
            if (!IsDirectiveLineAt(suffix, i))
            {
                result.Add(suffix[i]);
                continue;
            }

            string name = suffix[i + 1].Text;
            int lineEnd = SkipToNextLine(suffix, i);

            if (name is "define" or "undef" or "include")
            {
                result.AddRange(suffix.Skip(i));
                return result;
            }

            if (name is "if" or "ifdef" or "ifndef"
                && IsSameLine(suffix, i, unit, branches[0].Hash)
                && ReadRewriteBranches(suffix, i, requireBalanced: false) is { } paired
                && paired.Count == branches.Count
                && Enumerable.Range(1, paired.Count - 1).All(k => IsSameLine(suffix, paired[k].Hash, unit, branches[k].Hash)))
            {
                if (index < paired.Count)
                {
                    result.AddRange(suffix.GetRange(paired[index].LineEnd, paired[index].End - paired[index].LineEnd));
                }

                i = SkipToNextLine(suffix, paired[^1].End) - 1;
                continue;
            }

            result.AddRange(suffix.GetRange(i, lineEnd - i));
            i = lineEnd - 1;
        }

        return result;
    }

    /// <summary>2 つの指令の行が、トークンとして同じかを判定する。</summary>
    /// <param name="a">1 つ目のトークン列。</param>
    /// <param name="hashA">1 つ目の行の <c>#</c> の位置。</param>
    /// <param name="b">2 つ目のトークン列。</param>
    /// <param name="hashB">2 つ目の行の <c>#</c> の位置。</param>
    /// <returns>同じであれば <see langword="true"/>。</returns>
    private static bool IsSameLine(List<ShaderSyntaxToken> a, int hashA, List<ShaderSyntaxToken> b, int hashB)
    {
        int endA = SkipToNextLine(a, hashA);
        int endB = SkipToNextLine(b, hashB);

        if (endA - hashA != endB - hashB)
        {
            return false;
        }

        for (int k = 0; k < endA - hashA; k++)
        {
            if (a[hashA + k].Kind != b[hashB + k].Kind || a[hashA + k].Text != b[hashB + k].Text)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>単位が関数や制御文の頭で終わっていれば、宣言として読めるように <c>;</c> を足す。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <returns>同じリスト。</returns>
    /// <remarks>
    /// 本体だけを書き分ける形 (<see cref="ConditionalRegionScanner.IsBodyAlternativeRegion"/>) では、#else の無い構成と、
    /// #error だけを書いた分岐の構成で、頭だけが残る。元のコードでも構文の誤りになる構成である。
    /// </remarks>
    private static List<ShaderSyntaxToken> TerminateHeader(List<ShaderSyntaxToken> unit)
    {
        int? last = null;

        for (int i = 0; i < unit.Count; i++)
        {
            if (IsDirectiveLineAt(unit, i))
            {
                i = SkipToNextLine(unit, i) - 1;
                continue;
            }

            last = i;
        }

        if (last is { } index && unit[index].Kind == ShaderSyntaxKind.CloseParenToken)
        {
            ShaderSyntaxToken close = unit[index];
            unit.Add(new ShaderSyntaxToken(ShaderSyntaxKind.SemicolonToken, close.Source, close.Span, ";").Duplicate(isAtLineStart: true));
        }

        return unit;
    }

    /// <summary>単位のトークンを複製して足す。最初のトークンは行の先頭にする (指令の行の続きとして読まれない)。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="output">足す先。</param>
    private static void AppendUnit(List<ShaderSyntaxToken> unit, List<ShaderSyntaxToken> output)
    {
        for (int i = 0; i < unit.Count; i++)
        {
            output.Add(unit[i].Duplicate(isAtLineStart: i == 0 || unit[i].IsAtLineStart));
        }
    }

    /// <summary>指令の行を複製して足す。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="hash">行の <c>#</c> の位置。</param>
    /// <param name="end">行の次の位置。</param>
    /// <param name="output">足す先。</param>
    private static void AppendLine(List<ShaderSyntaxToken> unit, int hash, int end, List<ShaderSyntaxToken> output)
    {
        for (int i = hash; i < end; i++)
        {
            output.Add(unit[i].Duplicate(isAtLineStart: i == hash));
        }
    }

    /// <summary>単位の頭 (最初の <c>{</c> より前) にある最初の領域を探す。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="from">探し始める位置。領域の前の <c>if</c> 文から始めた単位では、領域の位置である (その前の <c>{</c> は if 文の本体)。</param>
    /// <returns>領域の <c>#</c> の位置。見つからなければ <see langword="null"/>。</returns>
    private static int? FindHeaderRegion(List<ShaderSyntaxToken> unit, int from = 0)
    {
        int paren = 0;

        for (int i = from; i < unit.Count; i++)
        {
            if (IsDirectiveLineAt(unit, i))
            {
                if (unit[i + 1].Text is "if" or "ifdef" or "ifndef")
                {
                    return i;
                }

                i = SkipToNextLine(unit, i) - 1;
                continue;
            }

            switch (unit[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken: paren++; break;
                case ShaderSyntaxKind.CloseParenToken: paren--; break;
                case ShaderSyntaxKind.OpenBraceToken when paren == 0: return null;
                default: break;
            }
        }

        return null;
    }

    /// <summary>領域を分岐に分ける。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="hash">領域の <c>#if</c> の <c>#</c> の位置。</param>
    /// <param name="requireBalanced">分岐ごとに括弧が釣り合うことを求めるか。通った分岐だけを残す領域では求めない。</param>
    /// <returns>
    /// 分岐ごとの指令の行の <c>#</c> の位置、行の次の位置、分岐の終わり (次の指令の <c>#</c>)。
    /// 最後の分岐の終わりは <c>#endif</c> の <c>#</c> である。括弧の釣り合わない分岐があれば <see langword="null"/>。
    /// </returns>
    private static List<(int Hash, int LineEnd, int End)>? ReadRewriteBranches(List<ShaderSyntaxToken> unit, int hash, bool requireBalanced)
    {
        List<(int Hash, int LineEnd, int End)> branches = [];
        int depth = 0;
        int current = hash;
        int balance = 0;

        for (int i = SkipToNextLine(unit, hash); i < unit.Count; i++)
        {
            if (IsDirectiveLineAt(unit, i))
            {
                string name = unit[i + 1].Text;

                if (name is "if" or "ifdef" or "ifndef")
                {
                    depth++;
                }
                else if (depth > 0 && name == "endif")
                {
                    depth--;
                }
                else if (depth == 0 && name is "elif" or "else" or "endif")
                {
                    if (requireBalanced && balance != 0)
                    {
                        return null;
                    }

                    branches.Add((current, SkipToNextLine(unit, current), i));

                    if (name == "endif")
                    {
                        return branches;
                    }

                    current = i;
                }

                i = SkipToNextLine(unit, i) - 1;
                continue;
            }

            balance += unit[i].Kind switch
            {
                ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.OpenBraceToken => 1,
                ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken or ShaderSyntaxKind.CloseBraceToken => -1,
                _ => 0,
            };
        }

        return null;
    }

    /// <summary>その位置が指令の始まりかを判定する。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="index">位置。</param>
    /// <returns>行の先頭の <c>#</c> の次に名前が続けば <see langword="true"/>。</returns>
    private static bool IsDirectiveLineAt(IReadOnlyList<ShaderSyntaxToken> tokens, int index)
        => tokens[index].Kind == ShaderSyntaxKind.HashToken
           && tokens[index].IsAtLineStart
           && index + 1 < tokens.Count
           && tokens[index + 1].Kind == ShaderSyntaxKind.IdentifierToken;

    /// <summary>次の行の先頭の位置を返す。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="index">今の位置。</param>
    /// <returns>次の行の先頭の位置。</returns>
    private static int SkipToNextLine(List<ShaderSyntaxToken> tokens, int index)
    {
        for (int i = index + 1; i < tokens.Count; i++)
        {
            if (tokens[i].IsAtLineStart)
            {
                return i;
            }
        }

        return tokens.Count;
    }
}
