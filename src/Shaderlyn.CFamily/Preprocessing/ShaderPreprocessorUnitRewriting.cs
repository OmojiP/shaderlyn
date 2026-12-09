using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>関数や文の頭で分かれる <c>#if</c> を、関数や文の全体の外へ巻き上げて並べ替える。</summary>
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
/// 仮引数の並びの中の <c>#if</c> を、関数の全体を囲む <c>#if</c> に書き換える。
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
    // 1 つの単位を書き換えたときに並ぶ、条件の組の数の上限。
    private const int MaxRewrittenCopies = 16;

    // 1 つの単位を書き換えたトークンの数の上限。
    private const int MaxRewrittenTokens = 65536;

    // 書き換えた単位を並べられなかった理由と、書き換える前の領域を始めた指令名のトークン (CanMergeRewritten)。
    // 同じ指令の並べるかの判定 (FindDeclineReason) が、構文の単位で閉じていない理由の代わりに使用する。
    private (ShaderSyntaxToken Directive, BothBranchDeclineReason Reason)? _rewriteDecline;

    // 単位を書き換えた回数。
    private int _rewrittenUnits;

    // 単位の外へ巻き上げた #if の指令名のトークン (書き換えたトークンの中のもの)。
    private readonly HashSet<ShaderSyntaxToken> _rewrittenDirectives = new(ReferenceEqualityComparer.Instance);

    // 書き換えの目印。文の切れ目に置き、並べない領域の指令をまたいでも消さない。
    // 巻き上げの目印 (_unitAnchor) は、文のトークンを出した後の指令で消える。
    // 仮引数の並びの途中に値の決まった #if があると (HDRP の ShaderPassDepthOnly.hlsl の Frag の#if defined(SCENESELECTIONPASS)。
    // パスごとに値が決まる)、その後ろの #if では関数の始まりが不明になり、書き換えられなかった。
    private RewriteAnchor? _rewriteAnchor;

    // 単位を前処理し直すと二重に起きる処理の回数。並べた分岐の範囲の開閉と、マクロの定義・削除を数える。書き換えの目印を置いてから増えていれば、その目印から前処理し直さない。
    private int _unrepeatableEvents;

    // 書き換えの目印から後ろで閉じた、並べない領域の、通った分岐。キーは #if の指令名のトークン、値は通った分岐の指令名のトークン (どれも通らなければ null)。
    private readonly Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> _closedFixedBranches = new(ReferenceEqualityComparer.Instance);

    // 書き換えの目印。
    // Source は文を読むトークンソース。
    // SourceIndex は文の始まりの位置。
    // OutputIndex は文の始まりの出力の位置。
    // Depth は目印を置いたときの条件ブロックの数。これより内側のブロックは、目印から後ろで開いたものである。
    // Outer は目印を置いたときの、いちばん内側の条件ブロック。
    // Events は目印を置いたときの _unrepeatableEvents。
    private readonly record struct RewriteAnchor(TokenSource Source, int SourceIndex, int OutputIndex, int Depth, ConditionalState? Outer, int Events);

    // 書き換えの目印が無いときに、指令の後ろへ目印を置き直してよい出力の位置。この位置から何も出していなければ置き直す。-1 なら置き直さない。
    // マクロの展開の中で文が終わると、目印は置けない (切れ目がファイルのトークンでない)。次の文の頭に指令があれば、その後ろが文の始まりである。
    // 置き直さないと、HDRP の ShaderPassForward.hlsl の Frag (手前の文がマクロで終わる) で、書き換えの目印を使用できなかった。
    private int _rewriteResumeOutput = -1;

    // 書き換えの目印を置く。目印から後ろで閉じた領域の記録は捨てる。
    // anchor は巻き上げの目印。null なら、書き換えの目印も使用しない。
    // resumeAt は目印を使用しないときに、置き直してよい出力の位置 (_rewriteResumeOutput)。
    private void PlaceRewriteAnchor((TokenSource Source, int SourceIndex, int OutputIndex)? anchor, int resumeAt = -1)
    {
        _rewriteResumeOutput = anchor is null ? resumeAt : -1;
        _rewriteAnchor = anchor is { } a
            ? new RewriteAnchor(a.Source, a.SourceIndex, a.OutputIndex, _conditionals.Count, _conditionals.Count > 0 ? _conditionals[^1] : null, _unrepeatableEvents)
            : null;

        if (_closedFixedBranches.Count > 0)
        {
            _closedFixedBranches.Clear();
        }
    }

    // 閉じた条件ブロックが並べない領域なら、通った分岐を覚える。
    // state は閉じた条件ブロック。
    private void NoteClosedFixedRegion(ConditionalState state)
    {
        if (_rewriteAnchor is not null && !state.Folded && state.KeptCondition is null && !state.IsParentSkipping)
        {
            _closedFixedBranches[state.Directive] = state.TakenBranch;
        }
    }

    // 単位を書き換える始まりを決める。
    // 始まり。決められなければ null。
    // 書き換えの目印は、目印から後ろの処理をすべて単位の中でやり直せる場合だけ使用する。
    // 並べた分岐の範囲を開閉していない、マクロを定義・削除していない、目印より外側の条件ブロックが変わっていない、目印から後ろで開いたブロックがどれも並べない領域で、分岐を通っている、の 4 つである。
    // 使用できなければ、今までどおり巻き上げの目印から書き換える。
    private RewriteAnchor? FindRewriteStart()
    {
        if (_rewriteAnchor is { } rewrite
            && ReferenceEquals(rewrite.Source, CurrentSource)
            && rewrite.Events == _unrepeatableEvents
            && _conditionals.Count >= rewrite.Depth
            && ReferenceEquals(rewrite.Depth > 0 ? _conditionals[rewrite.Depth - 1] : null, rewrite.Outer)
            && _conditionals.Skip(rewrite.Depth).All(state => !state.Folded && state.KeptCondition is null && state.TakenBranch is not null && state.IsBranchActive))
        {
            return rewrite;
        }

        return _unitAnchor is { } anchor && ReferenceEquals(anchor.Source, CurrentSource)
            ? new RewriteAnchor(anchor.Source, anchor.SourceIndex, anchor.OutputIndex, _conditionals.Count, _conditionals.Count > 0 ? _conditionals[^1] : null, _unrepeatableEvents)
            : null;
    }

    // 関数や文の頭で分かれる領域なら、その単位の外へ条件を巻き上げて並べ替え、続きとして前処理する。
    // directive は領域を始めた指令名のトークン (if / ifdef / ifndef)。
    // regionStart は領域の最初の分岐の先頭。
    // first は最初の分岐に通る条件。
    // 書き換えた場合は true。呼び出し側は、この指令の処理をやめる。
    // 書き換えた単位を囲む #if を並べられる場合だけ書き換える。
    // 並べられないと、本体の中の #if がどれも外側を並べていない (OuterNotMerged) ことになり、書き換える前は並べていた本体の領域まで並べなくなる (Unreal の NaniteRasterizer.usf の HWRasterizePS。
    // シンボルを固定したバリアントの木で、仮引数の #if NANITE_MESH_SHADER を書き換えていた)。
    // 目印から後ろで処理した並べない領域は、通った分岐だけを残す (FindRewriteStart)。巻き上げると、通らない分岐の複製が組の数に入る。
    // まだ閉じていない領域のブロックは、書き換えた単位の中に指令が残らないので、ここで閉じる。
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
        if (_unitParenDepth <= 0
            && (regionStart >= tokens.Length
                || tokens[regionStart].Text is not ("if" or "for" or "while")
                || ConditionalRegionScanner.Scan(tokens, regionStart, GetMacroShape) != ConditionalRegionLayout.NotSelfContained))
        {
            return false;
        }

        // 目印から後ろで処理した並べない領域の、通った分岐。閉じていないブロックは、今の分岐を通っている。
        Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections = new(_closedFixedBranches, ReferenceEqualityComparer.Instance);
        List<ConditionalState> open = [.. _conditionals.Skip(anchor.Depth)];

        foreach (ConditionalState state in open)
        {
            selections[state.Directive] = state.TakenBranch;
        }

        if (FindDirectiveHash(tokens, directive, anchor.SourceIndex) is not { } hash
            || hash >= regionStart
            || FindRewriteUnitEnd(tokens, anchor.SourceIndex, selections) is not { } unitEnd
            || unitEnd <= regionStart
            || FindOpenRegionEnds(tokens, regionStart, unitEnd, open.Count) is not { } ends)
        {
            return false;
        }

        List<ShaderSyntaxToken> rewritten = [];
        int copies = 0;

        if (!RewriteUnit([.. tokens.Skip(anchor.SourceIndex).Take(unitEnd - anchor.SourceIndex)], rewritten, ref copies, selections)
            || copies < 2
            || !CanMergeRewritten([.. rewritten], directive, first))
        {
            return false;
        }

        CloseOpenFixedRegions(open, ends);

        // 単位の始まりから出し直す。出した手前の部分と、数えた括弧の深さは捨てる (始まりでは深さ 0 である)。
        _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);
        _unitParenDepth = 0;
        _unitBracketDepth = 0;
        _unitInitializerDepth = 0;
        _conditionalRangeStart = Math.Min(_conditionalRangeStart, _output.Count);

        source.Index = unitEnd;

        TokenSource unit = new([.. rewritten], IsFile: true, MacroName: null, IncludePath: null) { IsRewrittenUnit = true };
        _sources.Add(unit);
        _unitAnchor = (unit, 0, _output.Count);
        PlaceRewriteAnchor(_unitAnchor);
        _rewrittenUnits++;

        return true;
    }

    // 書き換えた単位を囲む #if を、並べられるかを判定する。
    // rewritten は書き換えたトークン。先頭が囲む #if の行である。
    // directive は書き換える前の領域を始めた指令名のトークン。
    // first は最初の分岐に通る条件。
    // 並べられない理由が無い場合は true。
    // 前処理するときと同じ判定 (FindDeclineReason) を、書き換えたトークンを読む位置に置いて行う。
    // 並べられない理由は、書き換える前の領域の理由として報告する (_rewriteDecline)。
    // 書き換える前の領域は構文の単位で閉じていないので、そのまま判定すると RegionNotSelfContained になる。
    // 実際の理由は、書き換えた単位の中で構成によって定義の変わるマクロを使用することである場合が多い(HDRP の ShaderPassDepthOnly.hlsl の Frag の仮引数のセマンティクス SV_TARGET_DECAL)。
    private bool CanMergeRewritten(ImmutableArray<ShaderSyntaxToken> rewritten, ShaderSyntaxToken directive, SymbolCondition first)
    {
        TokenSource probe = new(rewritten, IsFile: true, MacroName: null, IncludePath: null)
        {
            Index = SkipToNextLine(rewritten, 0),
        };

        _sources.Add(probe);

        try
        {
            ConditionalRegionLayout layout = ConditionalRegionScanner.Scan(rewritten, probe.Index, out int end, GetMacroShape);
            BothBranchDeclineReason? reason = FindDeclineReason(layout, end, rewritten[1], FixUnmergedSymbols(first));
            _rewriteDecline = reason is { } found ? (directive, found) : null;
            return reason is null;
        }
        finally
        {
            _sources.RemoveAt(_sources.Count - 1);
        }
    }

    // 目印から後ろで開いた、並べない領域の続きの指令を探す。
    // regionStart は書き換える領域の最初の分岐の先頭。
    // unitEnd は単位の次の位置。
    // count は開いたブロックの数。
    // 内側のブロックから順に、今の分岐の次の分岐の指令名のトークン (無ければ null) と、#endif の指令名のトークン。単位の中で閉じないブロックがあれば null。
    private static List<(ShaderSyntaxToken? Next, ShaderSyntaxToken Endif)>? FindOpenRegionEnds(
        ImmutableArray<ShaderSyntaxToken> tokens, int regionStart, int unitEnd, int count)
    {
        List<(ShaderSyntaxToken? Next, ShaderSyntaxToken Endif)> ends = [];
        ShaderSyntaxToken? next = null;

        // 書き換える領域の中から数え始める。その #endif で 0 になる。
        int depth = 1;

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

    // 目印から後ろで開いた、並べない領域のブロックを閉じる。書き換えた単位には、その領域の指令が残らない。
    // open は開いたブロック (外側から順)。
    // ends は内側のブロックから順の、続きの指令 (FindOpenRegionEnds)。
    // #endif を処理したときと同じく、今の分岐より後ろの分岐を非活性の範囲として記録し、領域を記録する。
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

    // 単位の終わりを探す。関数の頭の括弧が閉じた後の、本体の } か ; の次である。
    // start は単位の始まり。
    // selections は処理した並べない領域の、通った分岐 (TryRewriteEnclosingUnit)。その領域は、通った分岐だけを数える。
    // 単位の次の位置。見つからなければ null。
    // 指令の行は数えない。書き分けた分岐の括弧も数えるので、分岐ごとに開き方の違う書き方では見つからない。
    // 文の後ろに else が続くときは、if の文がまだ続いている。
    // HDRP の LightEvaluation.hlsl は、if (…) { … } else までを #if で書き分け、#endif の後ろに次の if の文を書く。
    // 最初の } で切ると、単位が領域の途中で終わって書き換えられなかった。
    private static int? FindRewriteUnitEnd(
        ImmutableArray<ShaderSyntaxToken> tokens, int start, Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections)
    {
        int paren = 0;
        int brace = 0;
        bool opened = false;

        // 文が終わった位置。次のトークンが else なら、文は続く。
        int? ended = null;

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

            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    paren++;
                    opened = true;
                    break;
                case ShaderSyntaxKind.CloseParenToken:
                    paren--;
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
                        ended = i + 1;
                    }

                    if (brace < 0)
                    {
                        return null;
                    }

                    break;
                case ShaderSyntaxKind.SemicolonToken when paren == 0 && brace == 0:
                    if (!opened)
                    {
                        return null;
                    }

                    ended = i + 1;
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
    }

    // 単位の頭にある最初の領域を外へ巻き上げ、分岐ごとに単位を並べる。並べた単位の中も同じく書き換える。
    // unit は単位のトークン。
    // output は書き換えたトークンを足す先。
    // copies はこれまでに並べた単位の数 (条件の組の数)。上限と比較する。
    // selections は処理した並べない領域の、通った分岐。その領域は巻き上げず、通った分岐だけを残す。
    // 書き換えられた場合は true。
    // 組の数は、並べた単位を 1 つずつ数える。分岐の数を掛け合わせると、兄弟の分岐の中でも同じ数を掛けるので、実際の組の数より大きくなる。
    // HDRP の ShaderPassForward.hlsl の Frag は 16 組だが、32 と数えて上限を超え、書き換えなかった。
    private bool RewriteUnit(
        List<ShaderSyntaxToken> unit,
        List<ShaderSyntaxToken> output,
        ref int copies,
        Dictionary<ShaderSyntaxToken, ShaderSyntaxToken?> selections)
    {
        if (FindHeaderRegion(unit) is not { } region)
        {
            if (++copies > MaxRewrittenCopies)
            {
                return false;
            }

            AppendUnit(unit, output);
            return output.Count <= MaxRewrittenTokens;
        }

        if (ReadRewriteBranches(unit, region, requireBalanced: !selections.ContainsKey(unit[region + 1])) is not { } branches)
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

            return RewriteUnit([.. prefix, .. body, .. suffix], output, ref copies, selections);
        }

        bool hasElse = branches.Any(b => unit[b.Hash + 1].Text == "else");

        foreach ((int lineHash, int lineEnd, int end) in branches)
        {
            int lineStart = output.Count;
            AppendLine(unit, lineHash, lineEnd, output);

            // 巻き上げた #if の指令名 (複製したもの) を覚える。その分岐の範囲は、位置ではなくトークンで条件を引く (CloseBranchRange)。
            if (lineHash == region)
            {
                _rewrittenDirectives.Add(output[lineStart + 1]);
            }

            if (!RewriteUnit([.. prefix, .. unit.GetRange(lineEnd, end - lineEnd), .. suffix], output, ref copies, selections))
            {
                return false;
            }
        }

        // #else が無ければ、どの分岐も通らない構成の単位を足す。
        if (!hasElse)
        {
            output.Add(unit[endifHash].Duplicate(isAtLineStart: true));
            output.Add(new ShaderSyntaxToken(ShaderSyntaxKind.IdentifierToken, unit[endifHash + 1].Source, unit[endifHash + 1].Span, "else"));

            if (!RewriteUnit([.. prefix, .. suffix], output, ref copies, selections))
            {
                return false;
            }
        }

        AppendLine(unit, endifHash, regionEnd, output);
        return output.Count <= MaxRewrittenTokens;
    }

    // 単位のトークンを複製して足す。最初のトークンは行の先頭にする (指令の行の続きとして読まれない)。
    // unit は単位のトークン。
    // output は足す先。
    private static void AppendUnit(List<ShaderSyntaxToken> unit, List<ShaderSyntaxToken> output)
    {
        for (int i = 0; i < unit.Count; i++)
        {
            output.Add(unit[i].Duplicate(isAtLineStart: i == 0 || unit[i].IsAtLineStart));
        }
    }

    // 指令の行を複製して足す。
    // unit は単位のトークン。
    // hash は行の # の位置。
    // end は行の次の位置。
    // output は足す先。
    private static void AppendLine(List<ShaderSyntaxToken> unit, int hash, int end, List<ShaderSyntaxToken> output)
    {
        for (int i = hash; i < end; i++)
        {
            output.Add(unit[i].Duplicate(isAtLineStart: i == hash));
        }
    }

    // 単位の頭 (最初の { より前) にある最初の領域を探す。
    // unit は単位のトークン。
    // 領域の # の位置。見つからなければ null。
    private static int? FindHeaderRegion(List<ShaderSyntaxToken> unit)
    {
        int paren = 0;

        for (int i = 0; i < unit.Count; i++)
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

    // 領域を分岐に分ける。
    // unit は単位のトークン。
    // hash は領域の #if の # の位置。
    // requireBalanced は分岐ごとに括弧が釣り合うことを求めるか。通った分岐だけを残す領域では求めない。
    // 分岐ごとの指令の行の # の位置、行の次の位置、分岐の終わり (次の指令の #)。最後の分岐の終わりは #endif の # である。括弧の釣り合わない分岐があれば null。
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

    // その位置が指令の始まりかを判定する。
    // index は位置。
    // 行の先頭の # の次に名前が続けば true。
    private static bool IsDirectiveLineAt(IReadOnlyList<ShaderSyntaxToken> tokens, int index)
        => tokens[index].Kind == ShaderSyntaxKind.HashToken
           && tokens[index].IsAtLineStart
           && index + 1 < tokens.Count
           && tokens[index + 1].Kind == ShaderSyntaxKind.IdentifierToken;

    // 次の行の先頭の位置を返す。
    // index は今の位置。
    // 次の行の先頭の位置。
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
