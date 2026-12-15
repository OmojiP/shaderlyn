using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// 条件領域が、両方の分岐をそのまま並べられる形かどうか。
/// </summary>
internal enum ConditionalRegionLayout
{
    /// <summary>両方の分岐がコードだけで、そのまま並べても構文として成立する。</summary>
    Mergeable,

    /// <summary>取り込みを切り替えている。展開結果そのものが変わる。</summary>
    SwitchesIncludes,

    /// <summary>
    /// 形は並べられるが、分岐の中でマクロを定義している。
    /// </summary>
    /// <remarks>
    /// 並べると <c>#define</c> がどの構成でも効くことになる。
    /// 条件でしか使われないマクロなら、その定義がある条件として読めるので並べてよい
    /// (<c>ShaderPreprocessor.CanMergeDefinedMacros</c>)。
    /// </remarks>
    DefinesMacros,

    /// <summary>構文の単位で閉じていない。並べると構文として通らない。</summary>
    NotSelfContained,

    /// <summary>対応する <c>#endif</c> が見つからない。</summary>
    Unterminated,
}

/// <summary>
/// マクロを展開したときのトークン列の形。
/// </summary>
/// <param name="IsFunctionLike">関数形式マクロか。関数形式は、後ろに <c>(</c> が続くときだけ展開される。</param>
/// <param name="Brace">展開で増える <c>{</c> の数 (<c>}</c> の分を引いた数)。</param>
/// <param name="Paren">展開で増える <c>(</c> の数。</param>
/// <param name="Bracket">展開で増える <c>[</c> の数。</param>
/// <param name="First">展開した最初のトークンの種類。空に展開されるなら <see langword="null"/>。</param>
/// <param name="Last">展開した最後のトークンの種類。空に展開されるなら <see langword="null"/>。</param>
/// <remarks>
/// 実引数で置き換わる位置のトークンは、種類が決まらないので識別子として扱う (文の切れ目とは見ない)。
/// </remarks>
internal readonly record struct MacroShape(
    bool IsFunctionLike,
    int Brace,
    int Paren,
    int Bracket,
    ShaderSyntaxKind? First,
    ShaderSyntaxKind? Last);

/// <summary>
/// <c>#if</c> の領域を先読みして、両方の分岐を並べてよい形かを判定する。
/// </summary>
/// <remarks>
/// <para>
/// <b>両方の分岐を 1 本のトークン列に並べられるとは限らない。</b>
/// 文や宣言の単位で閉じていれば並べても通る。
/// </para>
/// <code>
/// // 並べると "return 1; return 2;" になり、文が 2 つとして通る
/// #ifdef A
///     return 1;
/// #else
///     return 2;
/// #endif
///
/// // 並べると "x = 1 x = 2 ;" になり、構文として通らない
/// #if A
///     x = 1
/// #else
///     x = 2
/// #endif
///     ;
/// </code>
/// <para>
/// <b>判定できないものは並べない側に倒す。</b>
/// 誤って並べると構文木が壊れ、その先のすべての判断が狂う。
/// 並べないほうへ倒しても、今までどおり構成ごとに展開し直すだけである。
/// </para>
/// </remarks>
internal static class ConditionalRegionScanner
{
    /// <summary>
    /// 条件領域の形を調べる。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start"><c>#if</c> の行の次のトークンの位置。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。<see langword="null"/> なら、書かれたトークンのまま見る。</param>
    /// <returns>領域の形。</returns>
    public static ConditionalRegionLayout Scan(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        Func<string, MacroShape?>? macros = null)
        => Scan(tokens, start, out _, macros);

    /// <summary>
    /// 条件領域の形を調べ、その領域が終わる位置も返す。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start"><c>#if</c> の行の次のトークンの位置。</param>
    /// <param name="end">対応する <c>#endif</c> の行の次のトークンの位置。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。<see langword="null"/> なら、書かれたトークンのまま見る。</param>
    /// <returns>領域の形。</returns>
    /// <remarks>
    /// <para>
    /// <b>入れ子は同じ規則で見る。</b>
    /// 内側が並べてよい形なら、内側の 2 つの分岐を連ねたものも
    /// 括弧が釣り合い、文の切れ目で終わる。
    /// つまり外側から見れば、内側は 1 つのまとまったコードとして扱ってよい。
    /// </para>
    /// <para>
    /// 終わる位置を返すのは、呼び出し側が領域の中身をもう一度見るためである。
    /// 形が整っていても、中で呼んでいるマクロが構成ごとに変わるなら並べられない。
    /// </para>
    /// <para>
    /// <b>括弧の数と文の切れ目は、マクロを展開したあとの形で見る</b> (<paramref name="macros"/>)。
    /// 展開すると <c>{</c> と <c>}</c> になるマクロ (URP の <c>LIGHT_LOOP_BEGIN(…)</c> / <c>LIGHT_LOOP_END</c>) を使う分岐は、
    /// 書かれたトークンでは識別子で終わり、閉じていないと判定していた。
    /// </para>
    /// </remarks>
    public static ConditionalRegionLayout Scan(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        out int end,
        Func<string, MacroShape?>? macros = null)
    {
        ConditionalRegionLayout layout = ScanRegion(tokens, start, out end, macros);

        // 初期化子の要素だけを書き分ける領域は、その場で並べてよい (IsInitializerElementRegion)。
        return layout == ConditionalRegionLayout.NotSelfContained && IsInitializerElementRegion(tokens, start, end, macros)
            ? ConditionalRegionLayout.Mergeable
            : layout;
    }

    /// <summary>
    /// 初期化子の <c>{ … }</c> の中で、要素だけを書き分ける領域かを判定する。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">領域の最初の分岐の先頭。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>その形であれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>要素の並びは、分岐をすべて並べても要素の並びのままである。</b>要素に分岐の条件が付き、初期化子の個数は条件ごとに数える (ValueConversionAnalyzer)。
    /// Unreal の NaniteShadeBinning.usf は <c>RWByteAddressBuffer CMaskExports[] = { OutCMaskBuffer_0, #if NUM_EXPORTS &gt; 1 / OutCMaskBuffer_1, / #endif … };</c> と書く。
    /// 以前は構文の単位で閉じていないとして、これを含む外側の <c>#if SHADING_BIN_COUNT || SHADING_BIN_SCATTER</c> まで並べなかった。
    /// 外側の領域が無い場合は文ごと複製していた (条件の違う 7 つの領域では、組み合わせの数だけ複製することになる)。
    /// </para>
    /// <para>
    /// 次の場合に限る: 領域を囲む開いた括弧が、<c>=</c> の後ろの <c>{</c> (入れ子の初期化子の <c>{</c> も含む) である。どの分岐も括弧が釣り合い、
    /// 括弧の外に <c>;</c> と、入れ子の <c>#if</c> 以外の指令が存在しない。分岐が 1 つか、空でない分岐がどれも <c>,</c> で終わる (どれも <c>,</c> で始まる) 。
    /// 2 つ以上の分岐の要素が区切りの <c>,</c> 無しで続くと、並べたときに要素の並びにならない。
    /// </para>
    /// </remarks>
    private static bool IsInitializerElementRegion(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, Func<string, MacroShape?>? macros)
    {
        if (end > tokens.Length || !IsInsideInitializer(tokens, start))
        {
            return false;
        }

        List<(int Start, int End)> branches = [];
        int branch = start;
        int nested = 0;

        for (int i = start; i < end; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                if (nested == 0 && tokens[i].Kind == ShaderSyntaxKind.SemicolonToken)
                {
                    return false;
                }

                continue;
            }

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                    nested++;
                    break;
                case "endif" when nested > 0:
                    nested--;
                    break;
                case "else" or "elif" or "endif" when nested == 0:
                    branches.Add((branch, i));
                    branch = SkipDirectiveLine(tokens, i);
                    break;
                case "else" or "elif":
                    break;
                default:
                    return false;
            }

            i = SkipDirectiveLine(tokens, i) - 1;
        }

        if (branches.Any(b => CountDepth(tokens, b.Start, b.End, macros) != (0, 0, 0)))
        {
            return false;
        }

        List<(ShaderSyntaxToken? First, ShaderSyntaxToken? Last)> edges = [.. branches.Select(b => Edges(b.Start, b.End)).Where(e => e.First is not null)];

        return edges.Count <= 1
               || edges.All(e => e.Last!.Kind == ShaderSyntaxKind.CommaToken)
               || edges.All(e => e.First!.Kind == ShaderSyntaxKind.CommaToken);

        // 分岐の、指令の行の外の最初と最後のトークン。空の分岐は両方 null。
        (ShaderSyntaxToken? First, ShaderSyntaxToken? Last) Edges(int from, int to)
        {
            ShaderSyntaxToken? first = null;
            ShaderSyntaxToken? last = null;

            for (int i = from; i < to; i++)
            {
                if (IsDirectiveStart(tokens, i, out _))
                {
                    i = SkipDirectiveLine(tokens, i) - 1;
                    continue;
                }

                first ??= tokens[i];
                last = tokens[i];
            }

            return (first, last);
        }
    }

    /// <summary>位置が、初期化子の <c>{ … }</c> の中 (入れ子の括弧の外) にあるかを判定する。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="index">位置 (領域の最初の分岐の先頭)。</param>
    /// <returns>初期化子の中であれば <see langword="true"/>。</returns>
    /// <remarks>前へ戻って、閉じていない最も内側の括弧を探す。指令の行は数えない。<c>=</c> の後ろの <c>{</c> か、その中の入れ子の <c>{</c> を初期化子とみなす。</remarks>
    private static bool IsInsideInitializer(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        int brace = 0;
        int paren = 0;
        int bracket = 0;
        int nestedInitializers = 0;

        for (int i = index - 1; i >= 0 && index - i <= MaxInitializerLookBack; i--)
        {
            if (IsInDirectiveLine(tokens, i))
            {
                continue;
            }

            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.CloseBraceToken: brace++; break;
                case ShaderSyntaxKind.CloseParenToken: paren++; break;
                case ShaderSyntaxKind.CloseBracketToken: bracket++; break;
                case ShaderSyntaxKind.OpenParenToken when paren-- == 0:
                    return false;
                case ShaderSyntaxKind.OpenBracketToken when bracket-- == 0:
                    return false;
                case ShaderSyntaxKind.SemicolonToken when brace == 0 && paren == 0 && bracket == 0:
                    return false;
                case ShaderSyntaxKind.OpenBraceToken when brace > 0:
                    brace--;
                    break;
                case ShaderSyntaxKind.OpenBraceToken:
                {
                    ShaderSyntaxToken? before = PreviousCodeToken(tokens, i);

                    if (before?.Kind == ShaderSyntaxKind.EqualsToken)
                    {
                        return true;
                    }

                    // 入れ子の初期化子 ({ { … }, { … } }) は、外側の { をさらに探す。
                    if (before?.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CommaToken) || ++nestedInitializers > 8)
                    {
                        return false;
                    }

                    break;
                }
                default:
                    break;
            }
        }

        return false;
    }

    /// <summary><see cref="IsInsideInitializer"/> が戻るトークンの数の上限。</summary>
    private const int MaxInitializerLookBack = 4096;

    /// <summary>トークンが指令の行にあるかを判定する。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="index">位置。</param>
    /// <returns>指令の行にあれば <see langword="true"/>。</returns>
    private static bool IsInDirectiveLine(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        int lineStart = index;

        while (lineStart > 0 && !tokens[lineStart].IsAtLineStart)
        {
            lineStart--;
        }

        return tokens[lineStart].Kind == ShaderSyntaxKind.HashToken;
    }

    /// <summary>前の、指令の行の外のトークンを返す。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="index">位置。</param>
    /// <returns>トークン。存在しなければ <see langword="null"/>。</returns>
    private static ShaderSyntaxToken? PreviousCodeToken(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        for (int i = index - 1; i >= 0; i--)
        {
            if (!IsInDirectiveLine(tokens, i))
            {
                return tokens[i];
            }
        }

        return null;
    }

    /// <summary>
    /// 条件領域の形を調べ、その領域が終わる位置も返す (<see cref="Scan(ImmutableArray{ShaderSyntaxToken}, int, out int, Func{string, MacroShape?}?)"/> の本体)。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start"><c>#if</c> の行の次のトークンの位置。</param>
    /// <param name="end">対応する <c>#endif</c> の行の次のトークンの位置。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>領域の形。</returns>
    private static ConditionalRegionLayout ScanRegion(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        out int end,
        Func<string, MacroShape?>? macros)
    {
        int branchStart = start;
        bool definesMacros = false;
        bool elseBranch = false;
        bool otherBranch = false;
        bool? allowed = null;
        bool BlockAllowed() => allowed ??= AllowsBlockBranch(tokens, start);
        Dictionary<int, ShiftingRegion>? shifting = null;
        end = tokens.Length;

        for (int i = start; i < tokens.Length; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                continue;
            }

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                {
                    // 前の領域と組で数えると決めた領域 (TryPairRegions)。
                    if (shifting is not null && shifting.TryGetValue(i, out ShiftingRegion? paired))
                    {
                        i = paired.End - 1;
                        break;
                    }

                    int innerStart = SkipDirectiveLine(tokens, i);
                    ConditionalRegionLayout inner = Scan(tokens, innerStart, out int innerEnd, macros);

                    if (inner == ConditionalRegionLayout.NotSelfContained)
                    {
                        if (!IsControlHeadRegion(tokens, innerStart, innerEnd, macros)
                            && !IsBodyAlternativeRegion(tokens, innerStart, innerEnd, macros)
                            && !IsInParenthesesRegion(tokens, branchStart, i, innerEnd, macros)
                            && TryReadShiftingRegion(tokens, i, innerEnd, macros) is { } shift)
                        {
                            // どの分岐を選んでも括弧の増え方は同じ。外側の分岐では、どれか 1 つの分岐の分だけ数える (ClassifyBranch)。
                            (shifting ??= [])[i] = shift;
                            i = innerEnd - 1;
                            break;
                        }

                        // 制御文の頭で始まる領域 (if (…) { … } else {) も、ブロックを開いたままの場合は、後ろの領域と組で数える。
                        if (TryPairRegions(tokens, i, innerEnd, macros) is { } pair)
                        {
                            // 後ろの同じ条件の領域と同じ分岐を選べば、括弧の増え方の合計はどの分岐でも同じ。それぞれ最初の分岐の分だけ数える。
                            shifting ??= [];
                            shifting[i] = pair.First;
                            shifting[pair.SecondHash] = pair.Second;
                            i = innerEnd - 1;
                            break;
                        }
                    }

                    if (inner is not (ConditionalRegionLayout.Mergeable or ConditionalRegionLayout.DefinesMacros)
                        && !(inner == ConditionalRegionLayout.NotSelfContained
                             && (IsControlHeadRegion(tokens, innerStart, innerEnd, macros)
                                 || IsBodyAlternativeRegion(tokens, innerStart, innerEnd, macros)
                                 || IsInParenthesesRegion(tokens, branchStart, i, innerEnd, macros))))
                    {
                        // 中身を並べられなくても、終わる位置は求めておく (#include の場合と同じ)。
                        end = FindRegionEnd(tokens, i);
                        return inner;
                    }

                    definesMacros |= inner == ConditionalRegionLayout.DefinesMacros;

                    // 内側は見終わった。ここから先は外側の分岐の続きである。
                    i = innerEnd - 1;
                    break;
                }

                case "define" or "undef":
                    // 並べると、この定義がどの構成でも効くことになる。呼び出し側が並べてよいかを決める。
                    definesMacros = true;
                    i = SkipDirectiveLine(tokens, i) - 1;
                    break;

                case "include":
                    // その先の展開結果そのものが変わる。並べても意味を成さない。
                    // 終わる位置は求めておく。呼び出し側は領域の中身をもう一度見る (取り込みを並べるかの判断)。
                    // 求めずに返すと、領域の後ろのコードまで領域の中身として読まれる。
                    end = FindRegionEnd(tokens, i);
                    return ConditionalRegionLayout.SwitchesIncludes;

                case "else" or "elif":
                    NoteBranchStart(tokens, branchStart, i, ref elseBranch, ref otherBranch);

                    if (ClassifyBranch(tokens, branchStart, i, BlockAllowed, macros, shifting) is { } branchShape)
                    {
                        // 分岐ごとに文を複製するとき (条件の巻き上げ) は、領域の後ろから文の切れ目を探す。
                        end = FindRegionEnd(tokens, i + 1);
                        return branchShape;
                    }

                    branchStart = SkipDirectiveLine(tokens, i);
                    break;

                case "endif":
                    end = SkipDirectiveLine(tokens, i);
                    NoteBranchStart(tokens, branchStart, i, ref elseBranch, ref otherBranch);

                    // else で始まる分岐は、領域の前の if 文の続きである (NoteBranchStart)。ほかの分岐の文の後ろに並べると、構文として通らない。
                    if (elseBranch && otherBranch)
                    {
                        return ConditionalRegionLayout.NotSelfContained;
                    }

                    return ClassifyBranch(tokens, branchStart, i, BlockAllowed, macros, shifting)
                        ?? (definesMacros ? ConditionalRegionLayout.DefinesMacros : ConditionalRegionLayout.Mergeable);

                default:
                    break;
            }
        }

        return ConditionalRegionLayout.Unterminated;
    }

    /// <summary>
    /// 分岐が <c>else</c> で始まるかを記録する。空の分岐は数えない。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">分岐の開始位置。</param>
    /// <param name="end">分岐の終了位置 (この位置は含まない)。</param>
    /// <param name="elseBranch"><c>else</c> で始まる分岐があったか。</param>
    /// <param name="otherBranch"><c>else</c> 以外で始まる分岐があったか。</param>
    /// <remarks>
    /// <para>
    /// <b><c>else</c> で始まる分岐は、領域の前の <c>if</c> 文の続きである。</b>
    /// ほかの分岐が文を持つと、並べたときにその文の後ろに <c>else</c> が続き、構文として通らない
    /// (HDRP の ShaderPassRaytracingVisibility.hlsl の <c>#if defined(TRANSPARENT_COLOR_SHADOW) &amp;&amp; defined(_SURFACE_TYPE_TRANSPARENT)</c> / <c>#else</c> / <c>else { … }</c>)。
    /// </para>
    /// <para>
    /// 文を持つ分岐が <c>else</c> で始まるものだけなら並べられる (<c>#ifdef _A</c> / <c>else if (b) { … }</c> / <c>#endif</c>)。
    /// 分岐ごとに見ると、この形まで並べなくなり、Unreal の HZB.usf などで構成ごとの展開が増えた。
    /// </para>
    /// </remarks>
    private static void NoteBranchStart(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, ref bool elseBranch, ref bool otherBranch)
    {
        for (int i = start; i < end; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                i = SkipDirectiveLine(tokens, i) - 1;
                continue;
            }

            if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i].TextIs("else"))
            {
                elseBranch = true;
            }
            else
            {
                otherBranch = true;
            }

            return;
        }
    }

    /// <summary>
    /// 分岐 1 つ分が、そのまま並べられる形かを調べる。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">分岐の開始位置。</param>
    /// <param name="end">分岐の終了位置 (この位置は含まない)。</param>
    /// <param name="blockAllowed"><c>{</c> で始まる分岐を並べてよいかを求める (<see cref="AllowsBlockBranch"/>)。前を数えるので、要るときだけ呼ぶ。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <param name="shifting">どの分岐でも括弧の増え方が同じ内側の領域。<c>#if</c> の <c>#</c> の位置で参照する (<see cref="TryReadShiftingRegion"/>)。</param>
    /// <returns>並べられない理由。並べられる場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 括弧が釣り合っていて、文か宣言の切れ目で終わっていることを見る。
    /// 空の分岐は何も足さないので、そのまま並べてよい。
    /// </para>
    /// <para>
    /// <b>指令の行は数えない。</b>
    /// 指令そのものは出力に残らないので、並べたときの構文には現れない。
    /// 内側の条件は <see cref="Scan(ImmutableArray{ShaderSyntaxToken}, int, Func{string, MacroShape?})"/> が別に見ており、
    /// 並べてよい形だと分かっているものだけがここまで来る。
    /// </para>
    /// <para>
    /// <b><c>{</c> で始まる分岐は、前のコードが文の切れ目で終わっているときだけ並べる</b> (<paramref name="blockAllowed"/>)。
    /// 関数の本体を値ごとに書き分けていると、並べた本体が 2 つ続いて構文として通らない (Unreal の HairStrandsCoverage.usf)。
    /// </para>
    /// <code>
    /// void MainCS(uint3 Id : SV_DispatchThreadID)
    /// #if PERMUTATION_INPUT_TYPE == 0
    /// { … }
    /// #endif
    /// #if PERMUTATION_INPUT_TYPE == 1
    /// { … }
    /// #endif
    /// </code>
    /// </remarks>
    private static ConditionalRegionLayout? ClassifyBranch(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        int end,
        Func<bool> blockAllowed,
        Func<string, MacroShape?>? macros,
        Dictionary<int, ShiftingRegion>? shifting = null)
    {
        int brace = 0;
        int paren = 0;
        int bracket = 0;
        ShaderSyntaxKind? first = null;
        ShaderSyntaxKind? last = null;

        for (int i = start; i < end; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                if (shifting is not null && shifting.TryGetValue(i, out ShiftingRegion? shift))
                {
                    // 最初の分岐の分だけ数える。最後のトークンは、分岐ごとに違えば文の切れ目とはみなさない (ShiftingRegion.Last)。
                    brace += shift.Brace;
                    paren += shift.Paren;
                    bracket += shift.Bracket;
                    first ??= shift.StartsWithBrace ? ShaderSyntaxKind.OpenBraceToken : ShaderSyntaxKind.IdentifierToken;

                    if (shift.Last is { } shiftLast)
                    {
                        last = shiftLast;
                    }

                    i = shift.End - 1;
                    continue;
                }

                i = SkipDirectiveLine(tokens, i) - 1;
                continue;
            }

            ShaderSyntaxToken token = tokens[i];

            if (token.Kind == ShaderSyntaxKind.IdentifierToken
                && macros?.Invoke(token.Text) is { } shape
                && TrySkipInvocation(tokens, i, end, shape, out int invocationEnd))
            {
                brace += shape.Brace;
                paren += shape.Paren;
                bracket += shape.Bracket;

                if (shape.First is { } shapeFirst)
                {
                    first ??= shapeFirst;
                }

                if (shape.Last is { } shapeLast)
                {
                    last = shapeLast;
                }

                i = invocationEnd - 1;
                continue;
            }

            switch (token.Kind)
            {
                case ShaderSyntaxKind.OpenBraceToken: brace++; break;
                case ShaderSyntaxKind.CloseBraceToken: brace--; break;
                case ShaderSyntaxKind.OpenParenToken: paren++; break;
                case ShaderSyntaxKind.CloseParenToken: paren--; break;
                case ShaderSyntaxKind.OpenBracketToken: bracket++; break;
                case ShaderSyntaxKind.CloseBracketToken: bracket--; break;
                default: break;
            }

            first ??= token.Kind;
            last = token.Kind;
        }

        if (brace != 0 || paren != 0 || bracket != 0
            || (first == ShaderSyntaxKind.OpenBraceToken && !blockAllowed()))
        {
            return ConditionalRegionLayout.NotSelfContained;
        }

        if (last is null)
        {
            // 空の分岐。並べても何も足さない。
            return null;
        }

        return last is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken
            ? null
            : ConditionalRegionLayout.NotSelfContained;
    }

    /// <summary>
    /// マクロの呼び出しの終わりを求める。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="index">マクロの名前の位置。</param>
    /// <param name="end">分岐の終了位置 (この位置は含まない)。</param>
    /// <param name="shape">マクロの形。</param>
    /// <param name="invocationEnd">呼び出しの次の位置。</param>
    /// <returns>展開される呼び出しであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 関数形式のマクロは、後ろに <c>(</c> が続くときだけ展開される。実引数は括弧が釣り合うところまでで、
    /// 置き換わったあとの形は <see cref="MacroShape"/> が識別子として見込んでいる。
    /// 実引数の途中に指令の行があるもの、分岐の中で閉じないものは扱わない (書かれたトークンのまま見る)。
    /// </remarks>
    private static bool TrySkipInvocation(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int index,
        int end,
        MacroShape shape,
        out int invocationEnd)
    {
        invocationEnd = index + 1;

        if (!shape.IsFunctionLike)
        {
            return true;
        }

        if (invocationEnd >= end
            || IsDirectiveStart(tokens, invocationEnd, out _)
            || tokens[invocationEnd].Kind != ShaderSyntaxKind.OpenParenToken)
        {
            return false;
        }

        int depth = 0;

        for (int i = invocationEnd; i < end; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                return false;
            }

            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    depth++;
                    break;
                case ShaderSyntaxKind.CloseParenToken when --depth == 0:
                    invocationEnd = i + 1;
                    return true;
                default:
                    break;
            }
        }

        return false;
    }

    /// <summary>
    /// 制御文の頭 (<c>if (…)</c> など) だけを書き分け、<c>#endif</c> の後ろに本体の文が続く領域かを判定する。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">領域の最初の分岐の先頭。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める (<see cref="SkipStatementAttributes"/>)。</param>
    /// <returns>その形であれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// この領域そのものは構文の単位で閉じていないが、処理するときに文の外へ <c>#if</c> を巻き上げて並べる
    /// (<c>ShaderPreprocessor.TryRewriteEnclosingUnit</c>)。外側の領域から見れば、並べられる形である。
    /// 外側まで並べないと、URP の Lighting.hlsl の <c>#if defined(_ADDITIONAL_LIGHTS)</c> が並ばず、中の <c>#ifdef _LIGHT_LAYERS</c> も並ばなかった。
    /// </para>
    /// <para>判定は書き換えるときと同じく、最初の分岐が <c>if</c> / <c>for</c> / <c>while</c> で始まるかで見る。本体は <c>{ … }</c> のブロックとは限らない (HDRP の BuiltinUtilities.hlsl の <c>#ifdef DEBUG_DISPLAY</c> / <c>if (…)</c> / <c>#endif</c> の後ろは関数の呼び出しの文)。</para>
    /// <para>
    /// <b>次の 2 つの形も、制御文の頭の領域とみなす。</b>書き換えると、どちらも文ごと分岐に複製される。
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// 閉じた文の後ろに制御文の頭を書く形 (Unreal の SSDSpatialAccumulation.usf の <c>#if CONFIG_SIGNAL_PROCESSING == SIGNAL_PROCESSING_VIRTUAL_SHADOW_MAP_MASK</c> /
    /// <c>bool bRefHasSamples = false; for (…) { … } BRANCH if (bRefHasSamples)</c> / <c>#endif</c> / <c>{ … }</c>)。
    /// </item>
    /// <item>
    /// 属性だけを書き分け、<c>#endif</c> の後ろに制御文が続く形 (Unreal の SSDSpatialKernel.ush の <c>#if 1</c> / <c>LOOP</c> / <c>#else</c> / <c>UNROLL</c> / <c>#endif</c> / <c>for (…)</c>)。
    /// 以前は、これを含む外側の <c>#if COMPILE_DISK_KERNEL</c> まで構文の単位で閉じていないとして並べなかった。
    /// </item>
    /// </list>
    /// </remarks>
    internal static bool IsControlHeadRegion(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, Func<string, MacroShape?>? macros)
    {
        // 制御文の前の属性は除いて判定する (SkipStatementAttributes)。
        int head = SkipStatementAttributes(tokens, start, end, macros);

        if (head < tokens.Length && IsDirectiveStart(tokens, head, out string? name) && name is not ("if" or "ifdef" or "ifndef"))
        {
            // 最初の分岐が属性だけ。#endif の後ろの文が制御文であればよい。
            if (head == start || name is not ("elif" or "else" or "endif"))
            {
                return false;
            }

            head = SkipStatementAttributes(tokens, end, tokens.Length, macros);

            // 関数の外では、#endif の後ろが宣言でもよい。宣言の頭の属性だけを書き分ける形で、書き換えると宣言ごと分岐に複製される
            // (Unreal の HairStrandsInterpolation.usf の #if PERMUTATION_WAVEOPS && COMPILER_SUPPORTS_WAVE_SIZE / WAVESIZE(32) / #endif / [numthreads(…)] void MainCS(…))。
            // 以前はこれを含む外側の #if PERMUTATION_POINT_PER_CURVE == TOTALMAXPOINTPERCURVE まで構文の単位で閉じていないとして並べなかった。
            return head < tokens.Length
                   && (IsControlKeyword(tokens[head])
                       || (!IsInBlock(tokens, start) && !IsDirectiveStart(tokens, head, out _) && tokens[head].Kind == ShaderSyntaxKind.IdentifierToken));
        }

        // 最初の分岐が閉じた文だけなら、後ろの分岐で判定する。HairStrandsInterpolation.usf の
        // #if PERMUTATION_USE_SINGLE_GUIDE == 1 / const uint K = 0; / #else / [unroll] for (…) / #endif / { … } は、2 つ目の分岐だけが制御文の頭で終わる。
        // 書き換えると、どの分岐にも後ろの文が複製される (const uint K = 0; { … } と for (…) { … })。
        // 以前はこれを含む外側の #if PERMUTATION_SIMULATION == 1 まで構文の単位で閉じていないとして並べなかった。
        if (!IsHeadBranch(tokens, start, end, macros) && !HasLaterHeadBranch(tokens, start, end, macros))
        {
            return false;
        }

        return end < tokens.Length
               && !IsDirectiveStart(tokens, end, out _)
               && tokens[end].Kind is not (ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.EndOfFileToken);
    }

    /// <summary>領域の 2 つ目以降の分岐に、制御文の頭で終わるものがあるかを判定する (<see cref="IsHeadBranch"/>)。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">領域の最初の分岐の先頭。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>あれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 書き換えるときは、単位を <c>#endif</c> の後ろの文まで延ばす (<c>ShaderPreprocessor.TryRewriteEnclosingUnit</c>)。
    /// 単位の終わりは最初の分岐で決めるので、最初の分岐が閉じた文だけだと <c>#endif</c> で切れ、制御文の頭だけの分岐が残る。
    /// </remarks>
    internal static bool HasLaterHeadBranch(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, Func<string, MacroShape?>? macros)
        => EnumerateLaterBranchStarts(tokens, start, end).Any(branch => IsHeadBranch(tokens, branch, end, macros));

    /// <summary>分岐が制御文の頭で始まるか、閉じた文の後ろに制御文の頭を書いて終わるかを判定する。分岐の先頭の入れ子の領域も、閉じた文として読み飛ばす。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="branch">分岐の先頭。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>そうであれば <see langword="true"/>。</returns>
    private static bool IsHeadBranch(ImmutableArray<ShaderSyntaxToken> tokens, int branch, int end, Func<string, MacroShape?>? macros)
    {
        int at = SkipStatementAttributes(tokens, branch, end, macros);

        if (at < tokens.Length && (IsDirectiveStart(tokens, at, out _) || !IsControlKeyword(tokens[at])))
        {
            if (FindLastStatementStart(tokens, branch, macros) is not { } last)
            {
                return false;
            }

            at = SkipStatementAttributes(tokens, last, end, macros);
        }

        return at < tokens.Length && !IsDirectiveStart(tokens, at, out _) && IsControlKeyword(tokens[at]);
    }

    /// <summary>領域の 2 つ目以降の分岐の先頭 (<c>#elif</c>・<c>#else</c> の行の次) を列挙する。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">領域の最初の分岐の先頭。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <returns>分岐の先頭。</returns>
    private static IEnumerable<int> EnumerateLaterBranchStarts(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end)
    {
        int depth = 0;

        for (int i = start; i < end && i < tokens.Length; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                continue;
            }

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                    depth++;
                    break;
                case "endif" when depth == 0:
                    yield break;
                case "endif":
                    depth--;
                    break;
                case "elif" or "else" when depth == 0:
                    yield return SkipDirectiveLine(tokens, i);
                    break;
                default:
                    break;
            }

            i = SkipDirectiveLine(tokens, i) - 1;
        }
    }

    /// <summary>トークンが、本体の文を後ろに続ける制御文のキーワード (<c>if</c> / <c>for</c> / <c>while</c>) かを判定する。</summary>
    /// <param name="token">対象のトークン。</param>
    /// <returns>そのキーワードであれば <see langword="true"/>。</returns>
    private static bool IsControlKeyword(ShaderSyntaxToken token)
        => token.Kind == ShaderSyntaxKind.IdentifierToken && token.Text is "if" or "for" or "while";

    /// <summary>
    /// 領域の最初の分岐で、閉じた文の後ろにある最後の文の先頭を求める。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">領域の最初の分岐の先頭。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。入れ子の領域の形を調べるのに使用する。</param>
    /// <returns>
    /// 最後の文の先頭。分岐の中に閉じた文が無いか、最後の文が無い (閉じた文で分岐が終わる) か、分岐の中に入れ子の領域以外の指令があれば <see langword="null"/>。
    /// </returns>
    /// <remarks>
    /// <para>文の切れ目は、括弧の外の <c>;</c> と、波括弧を閉じて深さ 0 に戻る <c>}</c> である。</para>
    /// <para>
    /// 括弧の外の入れ子の領域は、並べられる形 (<see cref="ConditionalRegionLayout.Mergeable"/>) なら閉じた文として読み飛ばす。
    /// HDRP の LayeredLitData.hlsl の <c>#if defined(_MAIN_LAYER_INFLUENCE_MODE)</c> は、分岐の先頭に <c>#ifdef _INFLUENCEMASK_MAP</c> の領域を書き、
    /// その後ろに <c>if (influenceMask &gt; 0.0f) { … } else</c> を書く。以前は入れ子の領域で打ち切り、外側を並べなかった。
    /// </para>
    /// </remarks>
    private static int? FindLastStatementStart(ImmutableArray<ShaderSyntaxToken> tokens, int start, Func<string, MacroShape?>? macros)
    {
        int brace = 0;
        int paren = 0;
        int bracket = 0;
        int? last = null;

        for (int i = start; i < tokens.Length; i++)
        {
            if (IsDirectiveStart(tokens, i, out string? name))
            {
                if (name is "if" or "ifdef" or "ifndef" && brace == 0 && paren == 0 && bracket == 0)
                {
                    if (Scan(tokens, SkipDirectiveLine(tokens, i), out int innerEnd, macros) != ConditionalRegionLayout.Mergeable)
                    {
                        return null;
                    }

                    last = innerEnd;
                    i = innerEnd - 1;
                    continue;
                }

                return name is "elif" or "else" or "endif" && last is { } found && found < i ? found : null;
            }

            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenBraceToken: brace++; break;
                case ShaderSyntaxKind.CloseBraceToken:
                    if (--brace == 0 && paren == 0 && bracket == 0 && (i + 1 >= tokens.Length || !tokens[i + 1].TextIs("else")))
                    {
                        last = i + 1;
                    }

                    break;
                case ShaderSyntaxKind.OpenParenToken: paren++; break;
                case ShaderSyntaxKind.CloseParenToken: paren--; break;
                case ShaderSyntaxKind.OpenBracketToken: bracket++; break;
                case ShaderSyntaxKind.CloseBracketToken: bracket--; break;
                case ShaderSyntaxKind.SemicolonToken when brace == 0 && paren == 0 && bracket == 0:
                    last = i + 1;
                    break;
                case ShaderSyntaxKind.EndOfFileToken:
                    return null;
                default:
                    break;
            }

            if (brace < 0 || paren < 0 || bracket < 0)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// 関数や制御文の頭の後ろで、本体の <c>{ … }</c> だけを書き分ける領域かを判定する。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">領域の最初の分岐の先頭。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>その形であれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <code>
    /// float GetSignalLuma4(FSSDSignalSample Sample, const uint Basis)
    /// #if COMPILE_SIGNAL_COLOR
    /// { … }
    /// #else
    /// { return 0; }
    /// #endif
    /// </code>
    /// <para>
    /// Unreal のデノイザー (SSDSignalFramework.ush など) は、関数の頭を 1 つだけ書き、本体を構成ごとに書き分ける。
    /// 並べると本体が 2 つ続いて構文として通らないので、処理するときに関数の頭を分岐ごとに複製して並べる
    /// (<c>ShaderPreprocessor.TryRewriteEnclosingUnit</c>)。複製した関数は、<c>#if</c> で書き分けた多重定義と同じ形になる。
    /// </para>
    /// <para>
    /// 頭は <c>)</c> か <c>else</c> で終わり、どの分岐も <c>{</c> で始まって釣り合った <c>}</c> で終わるものに限る。
    /// <c>else</c> の後ろの本体を書き分ける形は、Unreal の HairStrandsVisibilityTile.usf の <c>if (bForceOutputAllTiles) { … } else</c> /
    /// <c>#if PERMUTATION_INPUT_TYPE == 0</c> / <c>{ … }</c> / <c>#elif PERMUTATION_INPUT_TYPE == 1</c> / <c>{ … }</c> / <c>#endif</c> である。
    /// <c>#endif</c> の後ろが <c>{</c> で始まる場合は扱わない。
    /// </para>
    /// <para>
    /// 本体を別の <c>#if</c> で続けて書き分ける形 (Unreal の HairStrandsCoverage.usf の <c>#if PERMUTATION_INPUT_TYPE == 0</c> / <c>{ … }</c> / <c>#endif</c> /
    /// <c>#if PERMUTATION_INPUT_TYPE == 1</c> / <c>{ … }</c> / <c>#endif</c>) は、続く領域も合わせて 1 つの書き分けとみなす (<see cref="SkipFollowingBodyRegions"/>)。
    /// 書き換えるときは、続く領域までを単位にし、本体が 2 つ続く組や本体の無い組 (どの構成にも存在しない) は並べない。
    /// </para>
    /// </remarks>
    internal static bool IsBodyAlternativeRegion(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, Func<string, MacroShape?>? macros)
    {
        if (FindPreviousCodeToken(tokens, start) is not { } previous
            || !(tokens[previous].Kind == ShaderSyntaxKind.CloseParenToken || tokens[previous].TextIs("else")))
        {
            return false;
        }

        int next = SkipFollowingBodyRegions(tokens, end, macros);

        while (next < tokens.Length && IsDirectiveStart(tokens, next, out _))
        {
            next = SkipDirectiveLine(tokens, next);
        }

        if (next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.OpenBraceToken)
        {
            return false;
        }

        return HasOnlyBlockBranches(tokens, start, macros);
    }

    /// <summary>
    /// 本体の書き分け (<see cref="IsBodyAlternativeRegion"/>) の後ろに続く、どの分岐も本体の <c>{ … }</c> だけの領域を読み飛ばす。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="end">本体の書き分けの領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>続く領域の後ろの位置。続く領域が無ければ <paramref name="end"/>。</returns>
    internal static int SkipFollowingBodyRegions(ImmutableArray<ShaderSyntaxToken> tokens, int end, Func<string, MacroShape?>? macros)
    {
        int next = end;

        while (next < tokens.Length
               && IsDirectiveStart(tokens, next, out string? name)
               && name is "if" or "ifdef" or "ifndef")
        {
            int branchStart = SkipDirectiveLine(tokens, next);

            if (!HasOnlyBlockBranches(tokens, branchStart, macros))
            {
                break;
            }

            next = FindRegionEnd(tokens, branchStart);
        }

        return next;
    }

    /// <summary>領域のどの分岐も、本体の <c>{ … }</c> だけか空であり、本体のある分岐があるかを判定する。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">領域の最初の分岐の先頭。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>その形であれば <see langword="true"/>。</returns>
    private static bool HasOnlyBlockBranches(ImmutableArray<ShaderSyntaxToken> tokens, int start, Func<string, MacroShape?>? macros)
    {
        int branchStart = start;
        bool anyBlock = false;

        for (int i = start; i < tokens.Length; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                continue;
            }

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                    i = FindRegionEnd(tokens, SkipDirectiveLine(tokens, i)) - 1;
                    break;

                case "else" or "elif" or "endif":
                    if (!IsBlockBranch(tokens, branchStart, i, macros, out bool empty))
                    {
                        return false;
                    }

                    anyBlock |= !empty;

                    if (name == "endif")
                    {
                        return anyBlock;
                    }

                    branchStart = SkipDirectiveLine(tokens, i);
                    i = branchStart - 1;
                    break;

                default:
                    break;
            }
        }

        return false;
    }

    /// <summary>分岐が、<c>{</c> で始まり釣り合った <c>}</c> で終わる 1 つのブロックかを判定する。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">分岐の開始位置。</param>
    /// <param name="end">分岐の終了位置 (この位置は含まない)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <param name="empty">コードの無い分岐か。</param>
    /// <returns>そのような分岐か、コードの無い分岐であれば <see langword="true"/>。</returns>
    /// <remarks>
    /// コードの無い分岐も認める。Unreal の SSDSignalFramework.ush の <c>GetSignalWorldBluringRadius</c> は、最後の <c>#else</c> に <c>#error</c> だけを書く。
    /// </remarks>
    private static bool IsBlockBranch(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, Func<string, MacroShape?>? macros, out bool empty)
    {
        int first = start;
        empty = false;

        while (first < end && IsDirectiveStart(tokens, first, out _))
        {
            first = SkipDirectiveLine(tokens, first);
        }

        // コードの無い分岐 (#error だけの分岐など) は、その構成では関数が無いものとする (書き換えると頭だけが残り、宣言になる)。
        if (first >= end)
        {
            empty = true;
            return true;
        }

        if (tokens[first].Kind != ShaderSyntaxKind.OpenBraceToken)
        {
            return false;
        }

        // ブロックの } で分岐が終わるか。中の文の形は問わない (並べるかは書き換えた後に判定する)。
        int depth = 0;
        int? closed = null;

        for (int i = first; i < end; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                i = SkipDirectiveLine(tokens, i) - 1;
                continue;
            }

            if (closed is not null)
            {
                return false;
            }

            if (tokens[i].Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                depth++;
            }
            else if (tokens[i].Kind == ShaderSyntaxKind.CloseBraceToken && --depth == 0)
            {
                closed = i;
            }
        }

        return closed is not null && ClassifyBranch(tokens, start, end, () => true, macros) is null;
    }

    /// <summary>領域の <c>#if</c> の行より前にある、指令の行でない最後のトークンの位置を求める。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start"><c>#if</c> の行の次のトークンの位置。</param>
    /// <returns>位置。無ければ <see langword="null"/>。</returns>
    internal static int? FindPreviousCodeToken(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        // #if の行の # まで戻る。
        int i = start - 1;

        while (i >= 0 && !IsDirectiveStart(tokens, i, out _))
        {
            i--;
        }

        for (i--; i >= 0; i--)
        {
            int lineStart = i;

            while (lineStart > 0 && !tokens[lineStart].IsAtLineStart)
            {
                lineStart--;
            }

            if (IsDirectiveStart(tokens, lineStart, out _))
            {
                i = lineStart;
                continue;
            }

            return i;
        }

        return null;
    }

    /// <summary>領域の <c>#endif</c> の行より後ろで、指令の行でない最初のトークンが <c>else</c> かを判定する。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="end">領域の終了位置 (<c>#endif</c> の行の次)。</param>
    /// <returns><c>else</c> であれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 後ろの領域の指令の行も読み飛ばす。Unreal の ReflectionEnvironmentComposite.ush は、
    /// <c>#if REFLECTION_COMPOSITE_HAS_BOX_CAPTURES</c> の領域の後ろに <c>#if REFLECTION_COMPOSITE_HAS_SPHERE_CAPTURES</c> / <c>#if REFLECTION_COMPOSITE_HAS_BOX_CAPTURES</c> / <c>else</c> と続ける。
    /// </remarks>
    internal static bool IsFollowedByElse(ImmutableArray<ShaderSyntaxToken> tokens, int end)
    {
        for (int i = end; i < tokens.Length; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                i = SkipDirectiveLine(tokens, i) - 1;
                continue;
            }

            return tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i].TextIs("else");
        }

        return false;
    }

    /// <summary>対応する <c>)</c> の位置を求める。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="open"><c>(</c> の位置。</param>
    /// <param name="end">調べる範囲の終わり (この位置は含まない)。</param>
    /// <returns><c>)</c> の位置。範囲の中に無ければ <see langword="null"/>。</returns>
    private static int? FindCloseParen(ImmutableArray<ShaderSyntaxToken> tokens, int open, int end)
    {
        int depth = 0;

        for (int j = open; j < end && j < tokens.Length; j++)
        {
            if (IsDirectiveStart(tokens, j, out _))
            {
                return null;
            }

            if (tokens[j].Kind == ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (tokens[j].Kind == ShaderSyntaxKind.CloseParenToken && --depth == 0)
            {
                return j;
            }
        }

        return null;
    }

    /// <summary>
    /// 制御文の前に書く属性 (<c>[branch]</c> と、それに展開されるマクロ) の次の位置を求める。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">調べ始める位置。</param>
    /// <param name="end">調べる範囲の終わり (この位置は含まない)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。<see langword="null"/> の場合は、書かれた <c>[ … ]</c> だけを属性とみなす。</param>
    /// <returns>属性の次の位置。属性が無ければ <paramref name="start"/>。</returns>
    /// <remarks>
    /// Unreal は <c>BRANCH</c> (<c>[branch]</c> か空に展開される) を <c>if</c> の前に書く。
    /// TSRRejectShading.usf は <c>#if CONFIG_MOIRE_DETECTION</c> / <c>BRANCH if (…) { … } else</c> / <c>#endif</c> / <c>{ … }</c> の形で、
    /// 以前は最初のトークンが <c>if</c> でないので制御文の頭の領域と認識せず、構成ごとに展開していた。
    /// </remarks>
    internal static int SkipStatementAttributes(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, Func<string, MacroShape?>? macros)
    {
        int i = start;

        while (i < end && i < tokens.Length && !IsDirectiveStart(tokens, i, out _))
        {
            if (tokens[i].Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                int depth = 0;
                int j = i;

                for (; j < end && j < tokens.Length; j++)
                {
                    if (tokens[j].Kind == ShaderSyntaxKind.OpenBracketToken)
                    {
                        depth++;
                    }
                    else if (tokens[j].Kind == ShaderSyntaxKind.CloseBracketToken && --depth == 0)
                    {
                        break;
                    }
                }

                if (depth != 0)
                {
                    return i;
                }

                i = j + 1;
                continue;
            }

            if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken
                && macros?.Invoke(tokens[i].Text) is { IsFunctionLike: false, Brace: 0, Paren: 0, Bracket: 0 } shape
                && shape.First is null or ShaderSyntaxKind.OpenBracketToken
                && shape.Last is null or ShaderSyntaxKind.CloseBracketToken)
            {
                i++;
                continue;
            }

            // 属性に展開する関数形式のマクロの呼び出し (Unreal の WAVESIZE(32) は [WaveSize(32)] に展開する)。
            if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken
                && macros?.Invoke(tokens[i].Text) is { IsFunctionLike: true, Brace: 0, Paren: 0, Bracket: 0, First: ShaderSyntaxKind.OpenBracketToken, Last: ShaderSyntaxKind.CloseBracketToken }
                && i + 1 < end
                && i + 1 < tokens.Length
                && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken
                && FindCloseParen(tokens, i + 1, end) is { } close)
            {
                i = close + 1;
                continue;
            }

            break;
        }

        return i;
    }

    /// <summary>
    /// 外側の分岐の中で開いた括弧の中にあり、どの分岐も括弧が釣り合う領域かを判定する。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="branchStart">外側の分岐の先頭。</param>
    /// <param name="hash">内側の領域の <c>#if</c> の <c>#</c> の位置。</param>
    /// <param name="end">内側の領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>その形であれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 実引数の途中で分かれる領域 (HDRP の Lit.hlsl の <c>FillMaterialTransparencyData(…, #ifdef _REFRACTION_THIN … #endif …)</c>) は、
    /// 処理するときに文の外へ <c>#if</c> を巻き上げて並べる (<c>ShaderPreprocessor.TryRewriteEnclosingUnit</c>)。
    /// その文が外側の分岐の中で閉じていれば (外側の分岐を調べるときに見る)、外側から見て並べられる形である。
    /// </para>
    /// <para>書き換えは分岐ごとに括弧が釣り合うことを求めるので、ここでも同じく見る。</para>
    /// </remarks>
    private static bool IsInParenthesesRegion(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int branchStart,
        int hash,
        int end,
        Func<string, MacroShape?>? macros)
    {
        if (CountDepth(tokens, branchStart, hash, macros).Paren <= 0)
        {
            return false;
        }

        int regionStart = SkipDirectiveLine(tokens, hash);
        int branch = regionStart;
        int nested = 0;

        for (int i = regionStart; i < end; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                continue;
            }

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                    nested++;
                    break;
                case "endif" when nested > 0:
                    nested--;
                    break;
                case "else" or "elif" or "endif" when nested == 0:
                    if (CountDepth(tokens, branch, i, macros) != (0, 0, 0))
                    {
                        return false;
                    }

                    branch = SkipDirectiveLine(tokens, i);
                    break;
                default:
                    break;
            }

            i = SkipDirectiveLine(tokens, i) - 1;
        }

        return true;
    }

    /// <summary>
    /// 外側の分岐から、どれか 1 つの分岐の分だけ数える内側の領域。
    /// </summary>
    /// <param name="End">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="Brace">最初の分岐で増える <c>{</c> の数。</param>
    /// <param name="Paren">最初の分岐で増える <c>(</c> の数。</param>
    /// <param name="Bracket">最初の分岐で増える <c>[</c> の数。</param>
    /// <param name="StartsWithBrace"><c>{</c> で始まる分岐があるか。</param>
    /// <param name="Last">
    /// 領域の後ろで外側の分岐が終わるときの、最後のトークンの種類。どの分岐も文の切れ目で終わるとは限らなければ識別子とする。
    /// 空の分岐があり、ほかの分岐が文の切れ目で終わる場合は <see langword="null"/> (領域の前のトークンのまま)。
    /// </param>
    private sealed record ShiftingRegion(int End, int Brace, int Paren, int Bracket, bool StartsWithBrace, ShaderSyntaxKind? Last);

    /// <summary>領域の分岐 1 つ。</summary>
    /// <param name="Directive">分岐を始めた指令の <c>#</c> の位置。<c>#else</c> が存在しない領域の、どれも選ばれない場合の空の分岐は -1。</param>
    /// <param name="Start">分岐の先頭。</param>
    /// <param name="End">分岐の終わり (次の分岐の指令の <c>#</c> の位置)。</param>
    private readonly record struct RegionBranch(int Directive, int Start, int End);

    /// <summary>
    /// 内側の領域が、どの分岐でも括弧の増え方が同じで、その数が 0 でないかを調べる。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="hash">領域の <c>#if</c> の <c>#</c> の位置。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>その形であれば、括弧の増え方。そうでなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 呼び出す関数の名前だけを書き分ける領域 (HDRP の LitBuiltinData.hlsl の <c>#ifndef LAYERED_LIT_SHADER</c> / <c>ComputeLayerTexCoord(</c> /
    /// <c>#else</c> / <c>ComputeLayerTexCoord0(</c> / <c>#endif</c> の後ろに実引数が続く形) は、それだけでは構文の単位で閉じていない。
    /// どの分岐を選んでも <c>(</c> が 1 つ増えるので、外側の分岐が残りの実引数と <c>)</c> を含んでいれば、外側の分岐は閉じている。
    /// 以前は内側が閉じていないので外側も並べず (<c>#ifdef _EMISSIVE_COLOR_MAP</c>)、構成ごとに展開していた。
    /// </para>
    /// <para>
    /// 内側の領域そのものは、処理するときに、条件が構成によらない場合は分岐を 1 つ選び、構成による場合は文ごと複製して並べる (条件の巻き上げ)。
    /// </para>
    /// <para>
    /// 次のものは対象にしない: <c>#else</c> が存在しない (選ばれない場合は括弧が増えない)、括弧が増えない (分岐の中で文が切れているかを外側から判定できない)、
    /// 並べられない入れ子の条件や、<c>#define</c>・<c>#include</c> などの指令を含む (<see cref="ReadBranches"/>)。
    /// </para>
    /// </remarks>
    private static ShiftingRegion? TryReadShiftingRegion(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int hash,
        int end,
        Func<string, MacroShape?>? macros)
    {
        if (ReadBranches(tokens, hash, end, macros) is not { } branches)
        {
            return null;
        }

        (int Brace, int Paren, int Bracket) depth = CountDepth(tokens, branches[0].Start, branches[0].End, macros);

        if (depth == (0, 0, 0) || branches.Any(b => CountDepth(tokens, b.Start, b.End, macros) != depth))
        {
            return null;
        }

        return new ShiftingRegion(end, depth.Brace, depth.Paren, depth.Bracket, StartsWithBrace(tokens, branches), ShaderSyntaxKind.IdentifierToken);
    }

    /// <summary>
    /// 内側の領域と、同じ外側の分岐の後ろにある同じ条件の領域が、同じ分岐を選べば括弧の増え方の合計がどの分岐でも同じになるかを調べる。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="hash">前の領域の <c>#if</c> の <c>#</c> の位置。</param>
    /// <param name="end">前の領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>その形であれば、2 つの領域それぞれの数え方と、後ろの領域の <c>#</c> の位置。そうでなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 同じ条件の 2 つの領域で、ブロックの始まりと終わりを書き分ける形がある (HDRP の ShaderPassForward.hlsl の <c>Frag</c> の本体)。
    /// </para>
    /// <code>
    /// #ifdef DEBUG_DISPLAY
    ///     if (!viewMaterial)
    ///     {
    ///         …
    ///         else
    /// #endif
    ///         { … }
    /// #ifdef DEBUG_DISPLAY
    ///     }
    /// #endif
    /// </code>
    /// <para>
    /// どちらの領域も単独では閉じていないが、どの構成でも 2 つの領域では同じ分岐が選ばれる。その分岐の組ごとに括弧の増え方の合計が同じ場合は、
    /// 外側の分岐はどの構成でも同じ形で閉じる。以前は外側も並べられず、<c>Frag</c> の仮引数の <c>#if</c> を関数の外へ巻き上げる書き換えができなかった
    /// (書き換えた関数を囲む <c>#if</c> が並べられない)。仮引数の <c>MOTION_VECTOR_TARGET</c> などを構成ごとに展開し、
    /// その定義を書き分けた <c>_SURFACE_TYPE_TRANSPARENT</c> などを並べ直していた。
    /// </para>
    /// <para>
    /// 2 つの領域は、条件の行と、<c>#elif</c> の条件の行がトークンとして同じものに限る。間に <c>#define</c>・<c>#undef</c>・<c>#include</c> があれば
    /// 条件の値が変わりうるので対象にしない。2 つの領域そのものは、処理するときに今までどおり並べるかを判定する (並べられなければ構成ごとに展開する)。
    /// </para>
    /// </remarks>
    private static (ShiftingRegion First, int SecondHash, ShiftingRegion Second)? TryPairRegions(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int hash,
        int end,
        Func<string, MacroShape?>? macros)
    {
        if (ReadBranches(tokens, hash, end, macros) is not { } first)
        {
            return null;
        }

        for (int i = end; i < tokens.Length; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                continue;
            }

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                {
                    int regionEnd = FindRegionEnd(tokens, SkipDirectiveLine(tokens, i));

                    if (!IsSameDirectiveLine(tokens, hash, i))
                    {
                        i = regionEnd - 1;
                        break;
                    }

                    if (HasDefinitionDirective(tokens, end, i)
                        || ReadBranches(tokens, i, regionEnd, macros) is not { } second
                        || second.Count != first.Count)
                    {
                        return null;
                    }

                    (int Brace, int Paren, int Bracket)? total = null;

                    for (int k = 0; k < first.Count; k++)
                    {
                        if ((first[k].Directive < 0) != (second[k].Directive < 0)
                            || (k > 0 && first[k].Directive >= 0 && !IsSameDirectiveLine(tokens, first[k].Directive, second[k].Directive)))
                        {
                            return null;
                        }

                        (int Brace, int Paren, int Bracket) a = CountDepth(tokens, first[k].Start, first[k].End, macros);
                        (int Brace, int Paren, int Bracket) b = CountDepth(tokens, second[k].Start, second[k].End, macros);
                        (int, int, int) sum = (a.Brace + b.Brace, a.Paren + b.Paren, a.Bracket + b.Bracket);

                        if (total is { } expected && expected != sum)
                        {
                            return null;
                        }

                        total = sum;
                    }

                    (int Brace, int Paren, int Bracket) firstDepth = CountDepth(tokens, first[0].Start, first[0].End, macros);
                    (int Brace, int Paren, int Bracket) secondDepth = CountDepth(tokens, second[0].Start, second[0].End, macros);

                    return (
                        new ShiftingRegion(end, firstDepth.Brace, firstDepth.Paren, firstDepth.Bracket, StartsWithBrace(tokens, first), ShaderSyntaxKind.IdentifierToken),
                        i,
                        new ShiftingRegion(regionEnd, secondDepth.Brace, secondDepth.Paren, secondDepth.Bracket, StartsWithBrace(tokens, second), LastOfBranches(tokens, second, macros)));
                }

                case "else" or "elif" or "endif" or "define" or "undef" or "include":
                    // 外側の分岐が終わった。または、条件の値が変わりうる。
                    return null;

                default:
                    i = SkipDirectiveLine(tokens, i) - 1;
                    break;
            }
        }

        return null;
    }

    /// <summary>
    /// 領域の分岐を読み取る。<c>#else</c> が存在しなければ、どれも選ばれない場合の空の分岐を最後に加える。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="hash">領域の <c>#if</c> の <c>#</c> の位置。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>分岐。並べられない入れ子の条件や、条件以外の指令を含む場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 入れ子の条件は、そのまま並べられる形 (<see cref="ConditionalRegionLayout.Mergeable"/>) に限る。どの分岐も括弧が釣り合うので、
    /// 括弧の増え方を数えるときに、すべての分岐を数えても変わらない (<see cref="CountDepth"/>)。
    /// </remarks>
    private static List<RegionBranch>? ReadBranches(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int hash,
        int end,
        Func<string, MacroShape?>? macros)
    {
        List<RegionBranch> branches = [];
        int directive = hash;
        int branch = SkipDirectiveLine(tokens, hash);
        bool hasElse = false;

        for (int i = branch; i < end; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                continue;
            }

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                    if (Scan(tokens, SkipDirectiveLine(tokens, i), out int nestedEnd, macros) != ConditionalRegionLayout.Mergeable)
                    {
                        return null;
                    }

                    i = nestedEnd - 1;
                    break;

                case "else" or "elif" or "endif":
                    branches.Add(new RegionBranch(directive, branch, i));

                    if (name == "endif")
                    {
                        if (!hasElse)
                        {
                            branches.Add(new RegionBranch(-1, i, i));
                        }

                        return branches;
                    }

                    hasElse |= name == "else";
                    directive = i;
                    branch = SkipDirectiveLine(tokens, i);
                    i = branch - 1;
                    break;

                default:
                    return null;
            }
        }

        return null;
    }

    /// <summary>2 つの指令の行が、トークンとして同じかを判定する。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="left">1 つ目の指令の <c>#</c> の位置。</param>
    /// <param name="right">2 つ目の指令の <c>#</c> の位置。</param>
    /// <returns>同じ場合は <see langword="true"/>。</returns>
    private static bool IsSameDirectiveLine(ImmutableArray<ShaderSyntaxToken> tokens, int left, int right)
    {
        int leftEnd = SkipDirectiveLine(tokens, left);
        int rightEnd = SkipDirectiveLine(tokens, right);

        if (leftEnd - left != rightEnd - right)
        {
            return false;
        }

        for (int k = 1; left + k < leftEnd; k++)
        {
            if (tokens[left + k].Kind != tokens[right + k].Kind || tokens[left + k].Text != tokens[right + k].Text)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>範囲に <c>#define</c>・<c>#undef</c>・<c>#include</c> があるかを判定する。入れ子の条件の中も調べる。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">範囲の先頭。</param>
    /// <param name="end">範囲の終わり (この位置は含まない)。</param>
    /// <returns>ある場合は <see langword="true"/>。</returns>
    private static bool HasDefinitionDirective(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            if (IsDirectiveStart(tokens, i, out string? name) && name is "define" or "undef" or "include")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>{</c> で始まる分岐があるかを判定する。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="branches">分岐。</param>
    /// <returns>ある場合は <see langword="true"/>。</returns>
    private static bool StartsWithBrace(ImmutableArray<ShaderSyntaxToken> tokens, List<RegionBranch> branches)
        => branches.Any(b => FindCodeToken(tokens, b.Start, b.End, fromEnd: false) is { } first && tokens[first].Kind == ShaderSyntaxKind.OpenBraceToken);

    /// <summary>
    /// 領域の後ろで外側の分岐が終わるときの、最後のトークンの種類を求める (<see cref="ShiftingRegion.Last"/>)。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="branches">分岐。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>最後のトークンの種類。領域の前のトークンのままでよければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 最後のトークンは、マクロを展開したときの形で見る (<see cref="ClassifyBranch"/> と同じ)。
    /// 書かれたトークンのままでは、URP の Input.hlsl の <c>#ifndef LIGHT_SHADOWS_NO_CBUFFER</c> / <c>CBUFFER_END</c> / <c>#endif</c>
    /// (<c>CBUFFER_END</c> は <c>};</c> に展開する) を識別子で終わると数え、それを囲む <c>#if USE_CLUSTER_LIGHT_LOOP</c> を並べなかった。
    /// </remarks>
    private static ShaderSyntaxKind? LastOfBranches(ImmutableArray<ShaderSyntaxToken> tokens, List<RegionBranch> branches, Func<string, MacroShape?>? macros)
    {
        bool hasEmpty = false;

        foreach (RegionBranch branch in branches)
        {
            if (FindLastKind(tokens, branch.Start, branch.End, macros) is not { } last)
            {
                hasEmpty = true;
            }
            else if (last is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken))
            {
                return ShaderSyntaxKind.IdentifierToken;
            }
        }

        return hasEmpty ? null : ShaderSyntaxKind.CloseBraceToken;
    }

    /// <summary>範囲の中で、指令の行を除き、マクロを展開したときの最後のトークンの種類を求める。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">範囲の先頭。</param>
    /// <param name="end">範囲の終わり (この位置は含まない)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns>最後のトークンの種類。トークンが存在しない (空に展開するマクロだけの場合を含む) 場合は <see langword="null"/>。</returns>
    private static ShaderSyntaxKind? FindLastKind(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, Func<string, MacroShape?>? macros)
    {
        ShaderSyntaxKind? last = null;

        for (int i = start; i < end; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                i = SkipDirectiveLine(tokens, i) - 1;
                continue;
            }

            ShaderSyntaxToken token = tokens[i];

            if (token.Kind == ShaderSyntaxKind.IdentifierToken
                && macros?.Invoke(token.Text) is { } shape
                && TrySkipInvocation(tokens, i, end, shape, out int invocationEnd))
            {
                if (shape.Last is { } shapeLast)
                {
                    last = shapeLast;
                }

                i = invocationEnd - 1;
                continue;
            }

            last = token.Kind;
        }

        return last;
    }

    /// <summary>範囲の中で、指令の行を除いた最初または最後のトークンの位置を求める。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">範囲の先頭。</param>
    /// <param name="end">範囲の終わり (この位置は含まない)。</param>
    /// <param name="fromEnd">最後のトークンを求める場合は <see langword="true"/>。</param>
    /// <returns>トークンの位置。存在しなければ <see langword="null"/>。</returns>
    private static int? FindCodeToken(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, bool fromEnd)
    {
        int? found = null;

        for (int i = start; i < end; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                i = SkipDirectiveLine(tokens, i) - 1;
                continue;
            }

            if (!fromEnd)
            {
                return i;
            }

            found = i;
        }

        return found;
    }

    /// <summary>範囲の括弧の増減を数える。指令の行は数えない。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">範囲の先頭。</param>
    /// <param name="end">範囲の終わり (この位置は含まない)。</param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <returns><c>{</c>・<c>(</c>・<c>[</c> の増えた数。</returns>
    /// <remarks>入れ子の <c>#if</c> はどの分岐も数える。</remarks>
    private static (int Brace, int Paren, int Bracket) CountDepth(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        int end,
        Func<string, MacroShape?>? macros)
    {
        int brace = 0;
        int paren = 0;
        int bracket = 0;

        for (int i = start; i < end; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                i = SkipDirectiveLine(tokens, i) - 1;
                continue;
            }

            ShaderSyntaxToken token = tokens[i];

            if (token.Kind == ShaderSyntaxKind.IdentifierToken
                && macros?.Invoke(token.Text) is { } shape
                && TrySkipInvocation(tokens, i, end, shape, out int invocationEnd))
            {
                brace += shape.Brace;
                paren += shape.Paren;
                bracket += shape.Bracket;
                i = invocationEnd - 1;
                continue;
            }

            switch (token.Kind)
            {
                case ShaderSyntaxKind.OpenBraceToken: brace++; break;
                case ShaderSyntaxKind.CloseBraceToken: brace--; break;
                case ShaderSyntaxKind.OpenParenToken: paren++; break;
                case ShaderSyntaxKind.CloseParenToken: paren--; break;
                case ShaderSyntaxKind.OpenBracketToken: bracket++; break;
                case ShaderSyntaxKind.CloseBracketToken: bracket--; break;
                default: break;
            }
        }

        return (brace, paren, bracket);
    }

    /// <summary>
    /// <c>{</c> で始まる分岐を、ブロックの文として並べてよいかを判定する。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start"><c>#if</c> の行の次のトークンの位置。</param>
    /// <returns>
    /// <c>#if</c> より前のコード (指令の行を除く) が無いか、<c>;</c> か <c>{</c> で終わっていれば <see langword="true"/>。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <c>)</c> や <c>else</c> の後なら、分岐は関数の本体か文の一部である。
    /// </para>
    /// <para>
    /// <c>}</c> の後は、波括弧の中 (関数の中) にいるときだけ並べる。トップレベルの <c>{</c> は関数の本体であり、
    /// その <c>}</c> は前の <c>#if</c> で書き分けた本体の終わりかもしれない。
    /// 関数の中で <c>{ … }</c> のブロックを続けて書き分けるのはよくある書き方なので (URP の UberPost.shader)、
    /// 一律に並べないと、構成ごとの展開が増えて上限を超える。
    /// </para>
    /// </remarks>
    private static bool AllowsBlockBranch(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        // #if の行の # まで戻る。
        int i = start - 1;

        while (i >= 0 && !IsDirectiveStart(tokens, i, out _))
        {
            i--;
        }

        for (i--; i >= 0; i--)
        {
            int lineStart = i;

            while (lineStart > 0 && !tokens[lineStart].IsAtLineStart)
            {
                lineStart--;
            }

            if (IsDirectiveStart(tokens, lineStart, out _))
            {
                i = lineStart;
                continue;
            }

            return tokens[i].Kind switch
            {
                ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken => true,
                ShaderSyntaxKind.CloseBraceToken => BraceDepth(tokens, i) > 0,
                _ => false,
            };
        }

        return true;
    }

    /// <summary>その位置が波括弧の中 (関数の本体、構造体の本体など) かを判定する。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="index">対象の位置。</param>
    /// <returns>波括弧の中であれば <see langword="true"/>。</returns>
    /// <remarks>深さの数え方は <see cref="BraceDepth"/> と同じ。狂って 0 以下になれば、中ではないとする。</remarks>
    internal static bool IsInBlock(ImmutableArray<ShaderSyntaxToken> tokens, int index)
        => index > 0 && BraceDepth(tokens, index - 1) > 0;

    /// <summary>その位置の直後の、波括弧の深さを数える。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="index">数え終える位置 (含む)。</param>
    /// <returns>深さ。トップレベルなら 0。</returns>
    /// <remarks>
    /// 指令の行は数えない。<c>#if</c> の分岐はどれも数えるので、分岐ごとに開き方の違う書き方では狂う。
    /// 狂って 0 以下になれば、並べない側に倒れる。
    /// </remarks>
    private static int BraceDepth(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        int depth = 0;

        for (int i = 0; i <= index; i++)
        {
            if (IsDirectiveStart(tokens, i, out _))
            {
                i = SkipDirectiveLine(tokens, i) - 1;
                continue;
            }

            depth += tokens[i].Kind switch
            {
                ShaderSyntaxKind.OpenBraceToken => 1,
                ShaderSyntaxKind.CloseBraceToken => -1,
                _ => 0,
            };
        }

        return depth;
    }

    /// <summary>
    /// 領域のどれかの分岐が <c>else</c> で始まるかを調べる。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start"><c>#if</c> の行の次のトークンの位置。</param>
    /// <returns><c>else</c> で始まる分岐があれば <see langword="true"/>。</returns>
    /// <remarks>
    /// そのような領域は、領域の前の <c>if</c> 文の続きである (<see cref="NoteBranchStart"/>)。
    /// 並べてよいかは、前の <c>if</c> 文がどの構成でも同じ形かで変わる (<c>ShaderPreprocessor.FollowsUnmergedIfStatement</c>)。
    /// </remarks>
    public static bool StartsWithElse(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        bool elseBranch = false;
        bool otherBranch = false;
        int branchStart = start;

        for (int i = start; i < tokens.Length; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                continue;
            }

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                    i = FindRegionEnd(tokens, SkipDirectiveLine(tokens, i)) - 1;
                    break;

                case "else" or "elif":
                    NoteBranchStart(tokens, branchStart, i, ref elseBranch, ref otherBranch);
                    branchStart = SkipDirectiveLine(tokens, i);
                    i = branchStart - 1;
                    break;

                case "endif":
                    NoteBranchStart(tokens, branchStart, i, ref elseBranch, ref otherBranch);
                    return elseBranch;

                default:
                    break;
            }
        }

        return elseBranch;
    }

    /// <summary>
    /// その位置が指令の始まりかを判定し、指令の名前を取り出す。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="index">調べる位置。</param>
    /// <param name="name">取り出した指令の名前。</param>
    /// <returns>指令の始まりであれば <see langword="true"/>。</returns>
    private static bool IsDirectiveStart(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int index,
        out string? name)
    {
        name = null;

        if (tokens[index].Kind != ShaderSyntaxKind.HashToken || !tokens[index].IsAtLineStart)
        {
            return false;
        }

        if (index + 1 >= tokens.Length
            || tokens[index + 1].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return false;
        }

        name = tokens[index + 1].Text;
        return true;
    }

    /// <summary>
    /// 中身を調べずに、領域が終わる位置だけを求める。
    /// </summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">領域の中の位置。</param>
    /// <returns>対応する <c>#endif</c> の行の次のトークンの位置。見つからなければ末尾。</returns>
    private static int FindRegionEnd(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        int depth = 0;

        for (int i = start; i < tokens.Length; i++)
        {
            if (!IsDirectiveStart(tokens, i, out string? name))
            {
                continue;
            }

            if (name is "if" or "ifdef" or "ifndef")
            {
                depth++;
            }
            else if (name == "endif")
            {
                if (depth == 0)
                {
                    return SkipDirectiveLine(tokens, i);
                }

                depth--;
            }
        }

        return tokens.Length;
    }

    /// <summary>指令の行を読み飛ばした次の位置を返す。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="index">指令の <c>#</c> の位置。</param>
    /// <returns>次の行の先頭の位置。</returns>
    private static int SkipDirectiveLine(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        for (int i = index + 1; i < tokens.Length; i++)
        {
            if (tokens[i].IsAtLineStart)
            {
                return i;
            }
        }

        return tokens.Length;
    }
}
