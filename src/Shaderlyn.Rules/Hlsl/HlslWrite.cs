using System.Collections.Frozen;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Rules;

/// <summary>変数に値を書き込む可能性のある式。</summary>
/// <param name="Node">書き込む式。</param>
/// <param name="Target">書き込み先。</param>
internal readonly record struct HlslWrite(ExpressionSyntax Node, ExpressionSyntax Target)
{
    private static readonly FrozenSet<string> ReadOnlyIntrinsics = FrozenSet.ToFrozenSet(
        [
            "abs", "all", "any", "atan2", "ceil", "clamp", "clip", "cos", "cross", "ddx", "ddy", "degrees", "determinant", "distance", "dot", "dst", "exp", "exp2",
            "faceforward", "floor", "fmod", "frac", "fwidth", "ldexp", "length", "lerp", "lit", "log", "log2", "mad", "max", "min", "mul", "normalize", "pow", "radians",
            "rcp", "reflect", "refract", "round", "rsqrt", "saturate", "sign", "sin", "smoothstep", "sqrt", "step", "tan", "trunc",
        ],
        StringComparer.Ordinal);

    /// <summary>引数を演算に使用し、書き込まない組み込み関数の名前か。同じ名前の利用者の関数があるかは調べない。</summary>
    public static bool IsReadOnlyIntrinsicName(string name) => ReadOnlyIntrinsics.Contains(name);

    /// <summary>引数を演算に使用し、書き込まない組み込み関数か。</summary>
    public static bool IsReadOnlyIntrinsic(string name, HlslNodeAnalyzer.Scope scope)
        => ReadOnlyIntrinsics.Contains(name) && scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsEmpty;

    /// <summary>ノードの中の書き込みを、書いた順に列挙する。</summary>
    /// <remarks>呼び出しの引数は、読み取るだけの仮引数に渡すことが明らかでない限り、書き込み先に含める。</remarks>
    public static IEnumerable<HlslWrite> Enumerate(ShaderSyntaxNode root, HlslNodeAnalyzer.Scope scope)
    {
        foreach (ExpressionSyntax node in root.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            switch (node)
            {
                case AssignmentExpressionSyntax assignment:
                    yield return new HlslWrite(node, assignment.Left);
                    break;

                case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } unary:
                    yield return new HlslWrite(node, unary.Operand);
                    break;

                case PostfixUnaryExpressionSyntax unary:
                    yield return new HlslWrite(node, unary.Operand);
                    break;

                case InvocationExpressionSyntax invocation:
                    int index = 0;

                    foreach (ExpressionSyntax argument in invocation.ArgumentExpressions)
                    {
                        if (!IsInput(invocation, index++, scope))
                        {
                            yield return new HlslWrite(node, argument);
                        }
                    }

                    // メソッドは、呼び出した値のフィールドを書き換えることがある。
                    if (invocation.Target is MemberAccessExpressionSyntax method)
                    {
                        yield return new HlslWrite(node, method.Target);
                    }

                    break;
            }
        }
    }

    /// <summary>書き込み先の変数。変数を特定できない場合は <see langword="null"/>。</summary>
    public static IdentifierExpressionSyntax? RootOf(ExpressionSyntax target) => target switch
    {
        IdentifierExpressionSyntax identifier => identifier,
        ParenthesizedExpressionSyntax parenthesized => RootOf(parenthesized.Expression),
        CastExpressionSyntax cast => RootOf(cast.Operand),
        MemberAccessExpressionSyntax member => RootOf(member.Target),
        ElementAccessExpressionSyntax element => RootOf(element.Target),
        _ => null,
    };

    /// <summary>引数を、値を読み取るだけの仮引数に渡すか。</summary>
    private static bool IsInput(InvocationExpressionSyntax invocation, int index, HlslNodeAnalyzer.Scope scope)
    {
        if (invocation.TargetName is not { } name)
        {
            return false;
        }

        if (scope.IsNumeric(name) || IsReadOnlyIntrinsic(name, scope))
        {
            return true;
        }

        FunctionDeclarationSyntax[] declarations = [.. scope.Compilation.GetFunctionDeclarations(name, scope.Program)];

        return declarations.Length > 0
               && declarations.All(d => d.ParameterList.ElementAtOrDefault(index) is { } parameter && !parameter.ModifierTokens.Any(m => m.Text is "out" or "inout"));
    }
}
