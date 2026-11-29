using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// マクロを展開したときのトークン列の形 (<see cref="MacroShape"/>) を求める。
/// </summary>
/// <remarks>
/// <para>
/// 条件領域を並べてよいか (<see cref="ConditionalRegionScanner"/>) は、括弧の釣り合いと文の切れ目で決める。
/// 書かれたトークンだけで見ると、<c>{</c> や <c>}</c> に展開されるマクロを使う分岐が閉じていないことになる。
/// </para>
/// <code>
/// #define LIGHT_LOOP_BEGIN(lightCount) for (uint lightIndex = 0u; lightIndex &lt; lightCount; ++lightIndex) {
/// #define LIGHT_LOOP_END }
///
/// #ifdef _ADDITIONAL_LIGHTS_VERTEX
///     LIGHT_LOOP_BEGIN(lightsCount)
///         …
///     LIGHT_LOOP_END            // 展開すると } で終わる
/// #endif
/// </code>
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>本体をたどる深さの上限。</summary>
    private const int MaxMacroShapeDepth = 16;

    /// <summary>
    /// マクロの名前ごとの形。マクロ表が変わったら捨てる (<see cref="SetMacro"/>)。
    /// </summary>
    /// <remarks>形は本体の中で使うマクロの今の定義にもよるので、どの定義が変わっても捨てる。</remarks>
    private readonly Dictionary<string, MacroShape?> _macroShapes = new(StringComparer.Ordinal);

    /// <summary>
    /// 名前が今の定義で展開されたときの形を求める。
    /// </summary>
    /// <param name="name">名前。</param>
    /// <returns>形。マクロでない場合や、形を求められない場合は <see langword="null"/>。</returns>
    private MacroShape? GetMacroShape(string name)
    {
        if (_macroShapes.TryGetValue(name, out MacroShape? cached))
        {
            return cached;
        }

        MacroShape? shape = ComputeMacroShape(name, []);
        _macroShapes[name] = shape;
        return shape;
    }

    /// <summary>
    /// マクロの本体をたどって形を求める。
    /// </summary>
    /// <param name="name">名前。</param>
    /// <param name="expanding">たどっている途中のマクロ。自分自身を参照する名前は展開されないので、識別子として扱う。</param>
    /// <returns>形。マクロでない場合や、深すぎる場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 本体の中のマクロも、同じように形を求めて足し合わせる。関数形式のマクロは、後ろに <c>(</c> が続くときだけ展開されるとみなし、
    /// 実引数は括弧が釣り合うところまでとする。
    /// </para>
    /// <para>
    /// 仮引数の位置は、実引数で置き換わるので種類が決まらない。識別子として扱い、文の切れ目とは見ない。
    /// 実引数に括弧の釣り合わないものを渡す書き方は扱わない (呼び出しの側の括弧は釣り合っている)。
    /// <c>#</c>・<c>##</c> の演算は、文字列か 1 つの名前になるので、識別子として扱う。
    /// </para>
    /// </remarks>
    private MacroShape? ComputeMacroShape(string name, ImmutableHashSet<string> expanding)
    {
        if (expanding.Count >= MaxMacroShapeDepth
            || expanding.Contains(name)
            || !_macros.TryGetValue(name, out MacroDefinition? definition))
        {
            return null;
        }

        ImmutableHashSet<string> inner = expanding.Add(name);
        ImmutableArray<ShaderSyntaxToken> body = definition.Body;
        int brace = 0;
        int paren = 0;
        int bracket = 0;
        ShaderSyntaxKind? first = null;
        ShaderSyntaxKind? last = null;

        void Note(ShaderSyntaxKind kind)
        {
            first ??= kind;
            last = kind;
        }

        for (int i = 0; i < body.Length; i++)
        {
            ShaderSyntaxToken token = body[i];

            if (token.Kind == ShaderSyntaxKind.IdentifierToken)
            {
                if (definition.Parameters.Contains(token.Text) || token.Text == MacroDefinition.VariadicArgumentName)
                {
                    Note(ShaderSyntaxKind.IdentifierToken);
                    continue;
                }

                if (ComputeMacroShape(token.Text, inner) is { } shape
                    && TrySkipBodyInvocation(body, i, shape, out int next))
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

                    i = next - 1;
                    continue;
                }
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

            Note(token.Kind is ShaderSyntaxKind.HashToken or ShaderSyntaxKind.HashHashToken
                ? ShaderSyntaxKind.IdentifierToken
                : token.Kind);
        }

        return new MacroShape(definition.IsFunctionLike, brace, paren, bracket, first, last);
    }

    /// <summary>
    /// 本体の中のマクロの呼び出しの終わりを求める。
    /// </summary>
    /// <param name="body">本体。</param>
    /// <param name="index">マクロの名前の位置。</param>
    /// <param name="shape">マクロの形。</param>
    /// <param name="next">呼び出しの次の位置。</param>
    /// <returns>展開される呼び出しであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 関数形式のマクロの名前で本体が終わる場合は、呼び出しの後ろのトークンで展開されることがある。
    /// その形は求めず、識別子として扱う。
    /// </remarks>
    private static bool TrySkipBodyInvocation(
        ImmutableArray<ShaderSyntaxToken> body,
        int index,
        MacroShape shape,
        out int next)
    {
        next = index + 1;

        if (!shape.IsFunctionLike)
        {
            return true;
        }

        if (next >= body.Length || body[next].Kind != ShaderSyntaxKind.OpenParenToken)
        {
            return false;
        }

        int depth = 0;

        for (int i = next; i < body.Length; i++)
        {
            switch (body[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    depth++;
                    break;
                case ShaderSyntaxKind.CloseParenToken when --depth == 0:
                    next = i + 1;
                    return true;
                default:
                    break;
            }
        }

        return false;
    }
}
