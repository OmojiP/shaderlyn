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

    /// <summary>単位を書き換えた回数。</summary>
    private int _rewrittenUnits;

    /// <summary>単位の外へ巻き上げた <c>#if</c> の指令名のトークン (書き換えたトークンの中のもの)。</summary>
    private readonly HashSet<ShaderSyntaxToken> _rewrittenDirectives = new(ReferenceEqualityComparer.Instance);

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
    /// </remarks>
    private bool TryRewriteEnclosingUnit(ShaderSyntaxToken directive, int regionStart, SymbolCondition first)
    {
        if (!IsHoistingEnabled
            || !FixUnmergedSymbols(first).EnumerateSymbols().Any()
            || _hoisting
            || IsSkipping
            || !CurrentSource.IsFile
            || _unitAnchor is not { } anchor
            || !ReferenceEquals(anchor.Source, CurrentSource)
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

        if (FindDirectiveHash(tokens, directive, anchor.SourceIndex) is not { } hash
            || hash >= regionStart
            || FindRewriteUnitEnd(tokens, anchor.SourceIndex) is not { } unitEnd
            || unitEnd <= regionStart)
        {
            return false;
        }

        List<ShaderSyntaxToken> rewritten = [];
        int copies = 1;

        if (!RewriteUnit([.. tokens.Skip(anchor.SourceIndex).Take(unitEnd - anchor.SourceIndex)], rewritten, ref copies)
            || copies < 2
            || !CanMergeRewritten([.. rewritten], first))
        {
            return false;
        }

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
        _rewrittenUnits++;

        return true;
    }

    /// <summary>書き換えた単位を囲む <c>#if</c> を、並べられるかを判定する。</summary>
    /// <param name="rewritten">書き換えたトークン。先頭が囲む <c>#if</c> の行である。</param>
    /// <param name="first">最初の分岐に通る条件。</param>
    /// <returns>並べられない理由が無い場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// 前処理するときと同じ判定 (<see cref="FindDeclineReason"/>) を、書き換えたトークンを読む位置に置いて行う。判定は何も記録しない。
    /// </remarks>
    private bool CanMergeRewritten(ImmutableArray<ShaderSyntaxToken> rewritten, SymbolCondition first)
    {
        TokenSource probe = new(rewritten, IsFile: true, MacroName: null, IncludePath: null)
        {
            Index = SkipToNextLine(rewritten, 0),
        };

        _sources.Add(probe);

        try
        {
            ConditionalRegionLayout layout = ConditionalRegionScanner.Scan(rewritten, probe.Index, out int end, GetMacroShape);
            return FindDeclineReason(layout, end, rewritten[1], FixUnmergedSymbols(first)) is null;
        }
        finally
        {
            _sources.RemoveAt(_sources.Count - 1);
        }
    }

    /// <summary>
    /// 単位の終わりを探す。関数の頭の括弧が閉じた後の、本体の <c>}</c> か <c>;</c> の次である。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start">単位の始まり。</param>
    /// <returns>単位の次の位置。見つからなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>指令の行は数えない。書き分けた分岐の括弧も数えるので、分岐ごとに開き方の違う書き方では見つからない。</para>
    /// <para>
    /// <b>文の後ろに <c>else</c> が続くときは、<c>if</c> の文がまだ続いている。</b>
    /// HDRP の LightEvaluation.hlsl は、<c>if (…) { … } else</c> までを <c>#if</c> で書き分け、<c>#endif</c> の後ろに次の <c>if</c> の文を書く。
    /// 最初の <c>}</c> で切ると、単位が領域の途中で終わって書き換えられなかった。
    /// </para>
    /// </remarks>
    private static int? FindRewriteUnitEnd(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        int paren = 0;
        int brace = 0;
        bool opened = false;

        // 文が終わった位置。次のトークンが else なら、文は続く。
        int? ended = null;

        // #if の分岐は最初のものだけを数える。ほかの分岐には別の文が書かれていることがある
        // (#ifdef _A / if (y < b) / #else / y = d - y; if (y < d) / #endif / { … })。その ; で単位を切ると、領域の途中で終わる。
        Stack<bool> skipping = [];

        for (int i = start; i < tokens.Length && i - start < MaxRewrittenTokens; i++)
        {
            if (IsDirectiveLineAt(tokens, i))
            {
                switch (tokens[i + 1].Text)
                {
                    case "if" or "ifdef" or "ifndef":
                        skipping.Push(skipping.Count > 0 && skipping.Peek());
                        break;
                    case "elif" or "else" when skipping.Count > 0:
                        skipping.Pop();
                        skipping.Push(true);
                        break;
                    case "endif" when skipping.Count > 0:
                        skipping.Pop();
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

    /// <summary>
    /// 単位の頭にある最初の領域を外へ巻き上げ、分岐ごとに単位を並べる。並べた単位の中も同じく書き換える。
    /// </summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="output">書き換えたトークンを足す先。</param>
    /// <param name="copies">これまでに並べた組の数。上限と比較する。</param>
    /// <returns>書き換えられた場合は <see langword="true"/>。</returns>
    private bool RewriteUnit(List<ShaderSyntaxToken> unit, List<ShaderSyntaxToken> output, ref int copies)
    {
        if (FindHeaderRegion(unit) is not { } region)
        {
            AppendUnit(unit, output);
            return output.Count <= MaxRewrittenTokens;
        }

        if (ReadRewriteBranches(unit, region) is not { } branches)
        {
            return false;
        }

        bool hasElse = branches.Any(b => unit[b.Hash + 1].Text == "else");
        copies *= branches.Count + (hasElse ? 0 : 1);

        if (copies > MaxRewrittenCopies)
        {
            return false;
        }

        (int endifHash, int regionEnd) = (branches[^1].End, SkipToNextLine(unit, branches[^1].End));
        List<ShaderSyntaxToken> prefix = unit.GetRange(0, region);
        List<ShaderSyntaxToken> suffix = unit.GetRange(regionEnd, unit.Count - regionEnd);

        foreach ((int lineHash, int lineEnd, int end) in branches)
        {
            int lineStart = output.Count;
            AppendLine(unit, lineHash, lineEnd, output);

            // 巻き上げた #if の指令名 (複製したもの) を覚える。その分岐の範囲は、位置ではなくトークンで条件を引く (CloseBranchRange)。
            if (lineHash == region)
            {
                _rewrittenDirectives.Add(output[lineStart + 1]);
            }

            if (!RewriteUnit([.. prefix, .. unit.GetRange(lineEnd, end - lineEnd), .. suffix], output, ref copies))
            {
                return false;
            }
        }

        // #else が無ければ、どの分岐も通らない構成の単位を足す。
        if (!hasElse)
        {
            output.Add(unit[endifHash].Duplicate(isAtLineStart: true));
            output.Add(new ShaderSyntaxToken(ShaderSyntaxKind.IdentifierToken, unit[endifHash + 1].Source, unit[endifHash + 1].Span, "else"));

            if (!RewriteUnit([.. prefix, .. suffix], output, ref copies))
            {
                return false;
            }
        }

        AppendLine(unit, endifHash, regionEnd, output);
        return output.Count <= MaxRewrittenTokens;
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
    /// <returns>領域の <c>#</c> の位置。見つからなければ <see langword="null"/>。</returns>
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

    /// <summary>領域を分岐に分ける。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="hash">領域の <c>#if</c> の <c>#</c> の位置。</param>
    /// <returns>
    /// 分岐ごとの指令の行の <c>#</c> の位置、行の次の位置、分岐の終わり (次の指令の <c>#</c>)。
    /// 最後の分岐の終わりは <c>#endif</c> の <c>#</c> である。括弧の釣り合わない分岐があれば <see langword="null"/>。
    /// </returns>
    private static List<(int Hash, int LineEnd, int End)>? ReadRewriteBranches(List<ShaderSyntaxToken> unit, int hash)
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
                    if (balance != 0)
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
