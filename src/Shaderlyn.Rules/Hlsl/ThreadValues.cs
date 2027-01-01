using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Rules;

/// <summary>コンピュートシェーダーのスレッドの番号と定数だけで決まる式の値を、番号ごとに求める。</summary>
/// <param name="entry">エントリポイント。</param>
/// <param name="threads"><c>[numthreads]</c> の値。</param>
/// <param name="constants">定数を評価する仕組み。</param>
/// <param name="isUniform">スカラーの <c>float</c> の、定数バッファーの変数か。値が変わるかを調べるために、仮の値を使用する。</param>
internal sealed class ThreadValues(FunctionDeclarationSyntax entry, long[] threads, HlslConstantEvaluator constants, Func<IdentifierExpressionSyntax, bool> isUniform)
{
    /// <summary>定数バッファーの変数に使用する仮の値。</summary>
    private const double UniformValue = 0.371;

    private const int MaxSamples = 1024;
    private const int MaxDepth = 16;

    /// <summary>グループの数が決まらない <c>SV_DispatchThreadID</c> に使用する値。</summary>
    private static readonly double[] Unbounded = [0, 1, 2, 3, 4, 5, 7, 8, 15, 16, 31, 32, 63, 64, 127, 128, 1023, 1024, 65535, 65536, 1048576];

    /// <summary>番号ごとの式の値。番号と定数以外を使用する式と、2 つ以上の番号を使用する式では <see langword="null"/>。</summary>
    public double[]? ValuesOf(ExpressionSyntax expression)
    {
        string? used = null;

        foreach (IdentifierExpressionSyntax identifier in expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
        {
            if (entry.ParameterList.FirstOrDefault(p => p.Name == identifier.Name) is null || (identifier.Parent is InvocationExpressionSyntax call && call.Target == identifier))
            {
                continue;
            }

            string name = identifier.Parent is MemberAccessExpressionSyntax { Name: { } component } member && member.Target == identifier ? $"{identifier.Name}.{component}" : identifier.Name;

            if (used is not null && used != name)
            {
                return null;
            }

            used = name;
        }

        if (used is null || RangeOf(used) is not { } range || entry.Body?.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => HlslWrite.RootOf(a.Left)?.Name == used.Split('.')[0]) == true)
        {
            return null;
        }

        double?[] values = [.. range.Select(v => Evaluate(expression, v, 0))];
        return values.All(v => v is not null) ? [.. values.Select(v => v!.Value)] : null;
    }

    private double[]? RangeOf(string name)
    {
        string[] parts = name.Split('.');
        ParameterSyntax parameter = entry.ParameterList.First(p => p.Name == parts[0]);
        int axis = parts.Length == 1 ? 0 : parts[1] switch { "x" or "r" => 0, "y" or "g" => 1, "z" or "b" => 2, _ => -1 };
        bool isScalar = parameter.Type.Name is "uint" or "int";

        if (axis < 0 || isScalar != (parts.Length == 1) || parameter.Type.Name is not ("uint" or "uint2" or "uint3" or "int" or "int2" or "int3"))
        {
            return null;
        }

        return parameter.Semantics.FirstOrDefault()?.Name.ToUpperInvariant() switch
        {
            "SV_GROUPINDEX" when isScalar => Count(threads.Aggregate(1L, (a, b) => a * b)),
            "SV_GROUPTHREADID" => Count(threads[axis]),
            "SV_DISPATCHTHREADID" => Unbounded,
            _ => null,
        };

        static double[] Count(long count) => [.. Enumerable.Range(0, (int)Math.Min(count, MaxSamples)).Select(i => (double)i)];
    }

    private double? Evaluate(ExpressionSyntax expression, double thread, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Next(parenthesized.Expression);

            case CastExpressionSyntax { Type: { Name: "uint" or "int" or "float", ArrayRanks.IsEmpty: true } type } cast:
                return Next(cast.Operand) is { } converted ? type.Name == "float" ? converted : Math.Truncate(converted) : null;

            case IdentifierExpressionSyntax or MemberAccessExpressionSyntax when HlslWrite.RootOf(expression) is { } root && entry.ParameterList.Any(p => p.Name == root.Name):
                return thread;

            case IdentifierExpressionSyntax uniform when isUniform(uniform):
                return UniformValue;

            case LiteralExpressionSyntax or IdentifierExpressionSyntax:
                return constants.Evaluate(expression) is { } constant ? (double)constant.Value : null;

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "!" } negation:
                return Next(negation.Operand) is { } negated ? negated == 0 ? 1 : 0 : null;

            case ConditionalExpressionSyntax conditional:
                return Next(conditional.Condition) is { } condition ? Next(condition != 0 ? conditional.WhenTrue : conditional.WhenFalse) : null;

            case BinaryExpressionSyntax binary when Next(binary.Left) is { } left && Next(binary.Right) is { } right:
                return Calculate(binary.OperatorToken.Text, left, right, IsInteger(binary.Left) && IsInteger(binary.Right));

            case InvocationExpressionSyntax { TargetName: "min" or "max" or "clamp" or "saturate" or "step" } call when call.ArgumentExpressions.Select(a => Next(a)).ToArray() is var arguments && arguments.All(a => a is not null):
                return (call.TargetName, arguments) switch
                {
                    ("min", [{ } a, { } b]) => Math.Min(a, b),
                    ("max", [{ } a, { } b]) => Math.Max(a, b),
                    ("clamp", [{ } a, { } low, { } high]) => Math.Min(Math.Max(a, low), high),
                    ("saturate", [{ } a]) => Math.Clamp(a, 0, 1),
                    ("step", [{ } edge, { } a]) => a >= edge ? 1 : 0,
                    _ => null,
                };

            default:
                return null;
        }

        double? Next(ExpressionSyntax inner) => Evaluate(inner, thread, depth + 1);
    }

    /// <summary>整数の式か。</summary>
    private static bool IsInteger(ExpressionSyntax expression)
        => !expression.DescendantNodesAndSelf().Any(n => n is LiteralExpressionSyntax literal && literal.Token.Text.IndexOfAny(['.', 'f', 'F']) >= 0 && !literal.Token.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || n is CastExpressionSyntax { Type.Name: "float" } or InvocationExpressionSyntax { TargetName: "saturate" or "step" });

    private static double? Calculate(string text, double left, double right, bool isInteger)
    {
        switch (text)
        {
            case "+": return left + right;
            case "*": return left * right;
            case "/": return right == 0 ? null : isInteger ? Math.Truncate(left / right) : left / right;
            case "%": return right == 0 ? null : left % right;
            case "<": return left < right ? 1 : 0;
            case ">": return left > right ? 1 : 0;
            case "<=": return left <= right ? 1 : 0;
            case ">=": return left >= right ? 1 : 0;
            case "==": return left == right ? 1 : 0;
            case "!=": return left != right ? 1 : 0;
            case "&&": return left != 0 && right != 0 ? 1 : 0;
            case "||": return left != 0 || right != 0 ? 1 : 0;

            // 符号なし整数の引き算は、0 より小さくならない。
            case "-": return isInteger && left < right ? left - right + 4294967296 : left - right;
            case "&": return isInteger ? (long)left & (long)right : null;
            case "|": return isInteger ? (long)left | (long)right : null;
            case "^": return isInteger ? (long)left ^ (long)right : null;
            case "<<": return isInteger ? (uint)((long)left << ((int)right & 31)) : null;
            case ">>": return isInteger ? (long)left >> ((int)right & 31) : null;
            default: return null;
        }
    }
}
