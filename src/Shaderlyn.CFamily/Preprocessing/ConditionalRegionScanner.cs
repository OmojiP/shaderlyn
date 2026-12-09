using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

// 条件領域が、両方の分岐をそのまま並べられる形かどうか。
internal enum ConditionalRegionLayout
{
    // 両方の分岐がコードだけで、そのまま並べても構文として成立する。
    Mergeable,

    // 取り込みを切り替えている。展開結果そのものが変わる。
    SwitchesIncludes,

    // 形は並べられるが、分岐の中でマクロを定義している。
    // 並べると #define がどの構成でも効くことになる。条件でしか使われないマクロなら、その定義がある条件として読めるので並べてよい(ShaderPreprocessor.CanMergeDefinedMacros)。
    DefinesMacros,

    // 構文の単位で閉じていない。並べると構文として通らない。
    NotSelfContained,

    // 対応する #endif が見つからない。
    Unterminated,
}

// マクロを展開したときのトークン列の形。
// IsFunctionLike は関数形式マクロか。関数形式は、後ろに ( が続くときだけ展開される。
// Brace は展開で増える { の数 (} の分を引いた数)。
// Paren は展開で増える ( の数。
// Bracket は展開で増える [ の数。
// First は展開した最初のトークンの種類。空に展開されるなら null。
// Last は展開した最後のトークンの種類。空に展開されるなら null。
// 実引数で置き換わる位置のトークンは、種類が決まらないので識別子として扱う (文の切れ目とは見ない)。
internal readonly record struct MacroShape(
    bool IsFunctionLike,
    int Brace,
    int Paren,
    int Bracket,
    ShaderSyntaxKind? First,
    ShaderSyntaxKind? Last);

/// <summary><c>#if</c> の領域を先読みして、両方の分岐を並べてよい形かを判定する。</summary>
/// <remarks>
/// <para>
/// 両方の分岐を 1 本のトークン列に並べられるとは限らない。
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
/// 判定できないものは並べない側に倒す。
/// 誤って並べると構文木が壊れ、その先のすべての判断が狂う。
/// 並べないほうへ倒しても、今までどおり構成ごとに展開し直すだけである。
/// </para>
/// </remarks>
internal static class ConditionalRegionScanner
{
    // 条件領域の形を調べる。
    // start は#if の行の次のトークンの位置。
    // macros はマクロの名前から、展開したときの形を求める。null なら、書かれたトークンのまま見る。
    // 領域の形。
    public static ConditionalRegionLayout Scan(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        Func<string, MacroShape?>? macros = null)
        => Scan(tokens, start, out _, macros);

    // 条件領域の形を調べ、その領域が終わる位置も返す。
    // start は#if の行の次のトークンの位置。
    // end は対応する #endif の行の次のトークンの位置。
    // macros はマクロの名前から、展開したときの形を求める。null なら、書かれたトークンのまま見る。
    // 領域の形。
    // 入れ子は同じ規則で見る。内側が並べてよい形なら、内側の 2 つの分岐を連ねたものも括弧が釣り合い、文の切れ目で終わる。つまり外側から見れば、内側は 1 つのまとまったコードとして扱ってよい。
    // 終わる位置を返すのは、呼び出し側が領域の中身をもう一度見るためである。形が整っていても、中で呼んでいるマクロが構成ごとに変わるなら並べられない。
    // 括弧の数と文の切れ目は、マクロを展開したあとの形で見る (macros)。
    // 展開すると { と } になるマクロ (URP の LIGHT_LOOP_BEGIN(…) / LIGHT_LOOP_END) を使う分岐は、書かれたトークンでは識別子で終わり、閉じていないと判定していた。
    public static ConditionalRegionLayout Scan(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        out int end,
        Func<string, MacroShape?>? macros = null)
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
                        if (!IsControlHeadRegion(tokens, innerStart, innerEnd)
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
                             && (IsControlHeadRegion(tokens, innerStart, innerEnd)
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

    // 分岐が else で始まるかを記録する。空の分岐は数えない。
    // start は分岐の開始位置。
    // end は分岐の終了位置 (この位置は含まない)。
    // elseBranch はelse で始まる分岐があったか。
    // otherBranch はelse 以外で始まる分岐があったか。
    // else で始まる分岐は、領域の前の if 文の続きである。
    // ほかの分岐が文を持つと、並べたときにその文の後ろに else が続き、構文として通らない(HDRP の ShaderPassRaytracingVisibility.hlsl の #if defined(TRANSPARENT_COLOR_SHADOW) && defined(_SURFACE_TYPE_TRANSPARENT) / #else / else { … })。
    // 文を持つ分岐が else で始まるものだけなら並べられる (#ifdef _A / else if (b) { … } / #endif)。
    // 分岐ごとに見ると、この形まで並べなくなり、Unreal の HZB.usf などで構成ごとの展開が増えた。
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

    /// <summary>分岐 1 つ分が、そのまま並べられる形かを調べる。</summary>
    /// <param name="tokens">走査するトークン列。</param>
    /// <param name="start">分岐の開始位置。</param>
    /// <param name="end">分岐の終了位置 (この位置は含まない)。</param>
    /// <param name="blockAllowed">
    /// <c>{</c> で始まる分岐を並べてよいかを求める (<see cref="AllowsBlockBranch"/>)。前を数えるので、要るときだけ呼ぶ。
    /// </param>
    /// <param name="macros">マクロの名前から、展開したときの形を求める。</param>
    /// <param name="shifting">
    /// どの分岐でも括弧の増え方が同じ内側の領域。<c>#if</c> の <c>#</c> の位置で参照する (<see cref="TryReadShiftingRegion"/>)。
    /// </param>
    /// <returns>並べられない理由。並べられる場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 括弧が釣り合っていて、文か宣言の切れ目で終わっていることを見る。
    /// 空の分岐は何も足さないので、そのまま並べてよい。
    /// </para>
    /// <para>
    /// 指令の行は数えない。
    /// 指令そのものは出力に残らないので、並べたときの構文には現れない。
    /// 内側の条件は <see cref="Scan(ImmutableArray{ShaderSyntaxToken}, int, Func{string, MacroShape?})"/> が別に見ており、
    /// 並べてよい形だと分かっているものだけがここまで来る。
    /// </para>
    /// <para>
    /// <c>{</c> で始まる分岐は、前のコードが文の切れ目で終わっているときだけ並べる (<paramref name="blockAllowed"/>)。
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

    // マクロの呼び出しの終わりを求める。
    // index はマクロの名前の位置。
    // end は分岐の終了位置 (この位置は含まない)。
    // shape はマクロの形。
    // invocationEnd は呼び出しの次の位置。
    // 展開される呼び出しであれば true。
    // 関数形式のマクロは、後ろに ( が続くときだけ展開される。実引数は括弧が釣り合うところまでで、置き換わったあとの形は MacroShape が識別子として見込んでいる。
    // 実引数の途中に指令の行があるもの、分岐の中で閉じないものは扱わない (書かれたトークンのまま見る)。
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

    // 制御文の頭 (if (…) など) だけを書き分け、#endif の後ろに本体の文が続く領域かを判定する。
    // start は領域の最初の分岐の先頭。
    // end は領域の終わり (#endif の行の次)。
    // その形であれば true。
    // この領域そのものは構文の単位で閉じていないが、処理するときに文の外へ #if を巻き上げて並べる(ShaderPreprocessor.TryRewriteEnclosingUnit)。
    // 外側の領域から見れば、並べられる形である。
    // 外側まで並べないと、URP の Lighting.hlsl の #if defined(_ADDITIONAL_LIGHTS) が並ばず、中の #ifdef _LIGHT_LAYERS も並ばなかった。
    // 判定は書き換えるときと同じく、最初の分岐が if / for / while で始まるかで見る。
    // 本体は { … } のブロックとは限らない (HDRP の BuiltinUtilities.hlsl の #ifdef DEBUG_DISPLAY / if (…) / #endif の後ろは関数の呼び出しの文)。
    private static bool IsControlHeadRegion(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end)
    {
        if (start >= tokens.Length
            || IsDirectiveStart(tokens, start, out _)
            || tokens[start].Text is not ("if" or "for" or "while"))
        {
            return false;
        }

        return end < tokens.Length
               && !IsDirectiveStart(tokens, end, out _)
               && tokens[end].Kind is not (ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.EndOfFileToken);
    }

    // 外側の分岐の中で開いた括弧の中にあり、どの分岐も括弧が釣り合う領域かを判定する。
    // branchStart は外側の分岐の先頭。
    // hash は内側の領域の #if の # の位置。
    // end は内側の領域の終わり (#endif の行の次)。
    // macros はマクロの名前から、展開したときの形を求める。
    // その形であれば true。
    // 実引数の途中で分かれる領域 (HDRP の Lit.hlsl の FillMaterialTransparencyData(…, #ifdef _REFRACTION_THIN … #endif …)) は、処理するときに文の外へ #if を巻き上げて並べる (ShaderPreprocessor.TryRewriteEnclosingUnit)。
    // その文が外側の分岐の中で閉じていれば (外側の分岐を調べるときに見る)、外側から見て並べられる形である。
    // 書き換えは分岐ごとに括弧が釣り合うことを求めるので、ここでも同じく見る。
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

    // 外側の分岐から、どれか 1 つの分岐の分だけ数える内側の領域。
    // End は領域の終わり (#endif の行の次)。
    // Brace は最初の分岐で増える { の数。
    // Paren は最初の分岐で増える ( の数。
    // Bracket は最初の分岐で増える [ の数。
    // StartsWithBrace は{ で始まる分岐があるか。
    // Last は領域の後ろで外側の分岐が終わるときの、最後のトークンの種類。どの分岐も文の切れ目で終わるとは限らなければ識別子とする。
    // 空の分岐があり、ほかの分岐が文の切れ目で終わる場合は null (領域の前のトークンのまま)。
    private sealed record ShiftingRegion(int End, int Brace, int Paren, int Bracket, bool StartsWithBrace, ShaderSyntaxKind? Last);

    // 領域の分岐 1 つ。
    // Directive は分岐を始めた指令の # の位置。#else が存在しない領域の、どれも選ばれない場合の空の分岐は -1。
    // Start は分岐の先頭。
    // End は分岐の終わり (次の分岐の指令の # の位置)。
    private readonly record struct RegionBranch(int Directive, int Start, int End);

    // 内側の領域が、どの分岐でも括弧の増え方が同じで、その数が 0 でないかを調べる。
    // hash は領域の #if の # の位置。
    // end は領域の終わり (#endif の行の次)。
    // macros はマクロの名前から、展開したときの形を求める。
    // その形であれば、括弧の増え方。そうでなければ null。
    // 呼び出す関数の名前だけを書き分ける領域 (HDRP の LitBuiltinData.hlsl の #ifndef LAYERED_LIT_SHADER / ComputeLayerTexCoord( / #else / ComputeLayerTexCoord0( / #endif の後ろに実引数が続く形) は、それだけでは構文の単位で閉じていない。
    // どの分岐を選んでも ( が 1 つ増えるので、外側の分岐が残りの実引数と ) を含んでいれば、外側の分岐は閉じている。
    // 以前は内側が閉じていないので外側も並べず (#ifdef _EMISSIVE_COLOR_MAP)、構成ごとに展開していた。
    // 内側の領域そのものは、処理するときに、条件が構成によらない場合は分岐を 1 つ選び、構成による場合は文ごと複製して並べる (条件の巻き上げ)。
    // 次のものは対象にしない: #else が存在しない (選ばれない場合は括弧が増えない)、括弧が増えない (分岐の中で文が切れているかを外側から判定できない)、並べられない入れ子の条件や、#define・#include などの指令を含む (ReadBranches)。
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

    /// <summary>内側の領域と、同じ外側の分岐の後ろにある同じ条件の領域が、同じ分岐を選べば括弧の増え方の合計がどの分岐でも同じになるかを調べる。</summary>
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
                        new ShiftingRegion(regionEnd, secondDepth.Brace, secondDepth.Paren, secondDepth.Bracket, StartsWithBrace(tokens, second), LastOfBranches(tokens, second)));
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

    // 領域の分岐を読み取る。#else が存在しなければ、どれも選ばれない場合の空の分岐を最後に加える。
    // hash は領域の #if の # の位置。
    // end は領域の終わり (#endif の行の次)。
    // macros はマクロの名前から、展開したときの形を求める。
    // 分岐。並べられない入れ子の条件や、条件以外の指令を含む場合は null。
    // 入れ子の条件は、そのまま並べられる形 (ConditionalRegionLayout.Mergeable) に限る。
    // どの分岐も括弧が釣り合うので、括弧の増え方を数えるときに、すべての分岐を数えても変わらない (CountDepth)。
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

    // 2 つの指令の行が、トークンとして同じかを判定する。
    // left は1 つ目の指令の # の位置。
    // right は2 つ目の指令の # の位置。
    // 同じ場合は true。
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

    // 範囲に #define・#undef・#include があるかを判定する。入れ子の条件の中も調べる。
    // start は範囲の先頭。
    // end は範囲の終わり (この位置は含まない)。
    // ある場合は true。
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

    // { で始まる分岐があるかを判定する。
    // branches は分岐。
    // ある場合は true。
    private static bool StartsWithBrace(ImmutableArray<ShaderSyntaxToken> tokens, List<RegionBranch> branches)
        => branches.Any(b => FindCodeToken(tokens, b.Start, b.End, fromEnd: false) is { } first && tokens[first].Kind == ShaderSyntaxKind.OpenBraceToken);

    // 領域の後ろで外側の分岐が終わるときの、最後のトークンの種類を求める (ShiftingRegion.Last)。
    // branches は分岐。
    // 最後のトークンの種類。領域の前のトークンのままでよければ null。
    private static ShaderSyntaxKind? LastOfBranches(ImmutableArray<ShaderSyntaxToken> tokens, List<RegionBranch> branches)
    {
        bool hasEmpty = false;

        foreach (RegionBranch branch in branches)
        {
            if (FindCodeToken(tokens, branch.Start, branch.End, fromEnd: true) is not { } last)
            {
                hasEmpty = true;
            }
            else if (tokens[last].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken))
            {
                return ShaderSyntaxKind.IdentifierToken;
            }
        }

        return hasEmpty ? null : ShaderSyntaxKind.CloseBraceToken;
    }

    // 範囲の中で、指令の行を除いた最初または最後のトークンの位置を求める。
    // start は範囲の先頭。
    // end は範囲の終わり (この位置は含まない)。
    // fromEnd は最後のトークンを求める場合は true。
    // トークンの位置。存在しなければ null。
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

    // 範囲の括弧の増減を数える。指令の行は数えない。
    // start は範囲の先頭。
    // end は範囲の終わり (この位置は含まない)。
    // macros はマクロの名前から、展開したときの形を求める。
    // {・(・[ の増えた数。
    // 入れ子の #if はどの分岐も数える。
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

    // { で始まる分岐を、ブロックの文として並べてよいかを判定する。
    // start は#if の行の次のトークンの位置。
    // #if より前のコード (指令の行を除く) が無いか、; か { で終わっていれば true。
    // ) や else の後なら、分岐は関数の本体か文の一部である。
    // } の後は、波括弧の中 (関数の中) にいるときだけ並べる。トップレベルの { は関数の本体であり、その } は前の #if で書き分けた本体の終わりかもしれない。
    // 関数の中で { … } のブロックを続けて書き分けるのはよくある書き方なので (URP の UberPost.shader)、一律に並べないと、構成ごとの展開が増えて上限を超える。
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

    // その位置の直後の、波括弧の深さを数える。
    // index は数え終える位置 (含む)。
    // 深さ。トップレベルなら 0。
    // 指令の行は数えない。#if の分岐はどれも数えるので、分岐ごとに開き方の違う書き方では狂う。狂って 0 以下になれば、並べない側に倒れる。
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

    // 領域のどれかの分岐が else で始まるかを調べる。
    // start は#if の行の次のトークンの位置。
    // else で始まる分岐があれば true。
    // そのような領域は、領域の前の if 文の続きである (NoteBranchStart)。
    // 並べてよいかは、前の if 文がどの構成でも同じ形かで変わる (ShaderPreprocessor.FollowsUnmergedIfStatement)。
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

    // その位置が指令の始まりかを判定し、指令の名前を取り出す。
    // index は調べる位置。
    // name は取り出した指令の名前。
    // 指令の始まりであれば true。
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

    // 中身を調べずに、領域が終わる位置だけを求める。
    // start は領域の中の位置。
    // 対応する #endif の行の次のトークンの位置。見つからなければ末尾。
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

    // 指令の行を読み飛ばした次の位置を返す。
    // index は指令の # の位置。
    // 次の行の先頭の位置。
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
