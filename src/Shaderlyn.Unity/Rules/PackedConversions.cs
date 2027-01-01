using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Unity.Rules;

/// <summary><c>uint8_t4_packed</c> と <c>int8_t4_packed</c> の値が、変換できない型に変換される位置を判定する。</summary>
/// <remarks>Unity 6.3 以前に付属する DXC は、浮動小数と真偽値への変換と、シフトを SPIR-V に変換できない。2022.3 は、<c>uint</c> 以外の整数への変換もできない。</remarks>
internal sealed class PackedConversions(ShaderCompilation compilation, HlslAggregateTypes types, bool isOldest)
{
    /// <summary>式の値が、変換できない型に変換されるか。</summary>
    /// <param name="expression">型が <c>uint8_t4_packed</c> か <c>int8_t4_packed</c> の式。</param>
    /// <param name="function">式を含む関数。</param>
    public bool IsConverted(ExpressionSyntax expression, FunctionDeclarationSyntax function)
    {
        SyntaxNode value = expression;

        while (value.Parent is ParenthesizedExpressionSyntax)
        {
            value = value.Parent;
        }

        // 呼び出しの実引数は、引数の並びのノードを挟む。
        SyntaxNode? user = value.Parent;

        while (user is not null and not (ExpressionSyntax or StatementSyntax or VariableDeclaratorSyntax))
        {
            user = user.Parent;
        }

        return user switch
        {
            CastExpressionSyntax cast => IsRejected(cast.Type.Name),
            BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" } => true,
            BinaryExpressionSyntax { OperatorToken.Text: "<<" or ">>" } shift when ReferenceEquals(shift.Left, value) => true,
            BinaryExpressionSyntax binary => types.TypeOf(ReferenceEquals(binary.Left, value) ? binary.Right : binary.Left) is { IsArray: false } other && IsNotInteger(other.Name),
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "!" or "-" } => true,
            AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment when ReferenceEquals(assignment.Right, value) => types.TypeOf(assignment.Left) is { IsArray: false } target && IsRejected(target.Name),
            AssignmentExpressionSyntax { OperatorToken.Text: not "=" } compound => ReferenceEquals(compound.Left, value) || (types.TypeOf(compound.Left) is { IsArray: false } target && IsNotInteger(target.Name)),
            ConditionalExpressionSyntax conditional => ReferenceEquals(conditional.Condition, value),
            VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } => IsRejected(declaration.Type.Name),
            ReturnStatementSyntax => IsRejected(function.ReturnType.Name),
            IfStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax => true,
            ForStatementSyntax loop => ReferenceEquals(loop.Condition, value),
            InvocationExpressionSyntax call when !ReferenceEquals(call.Target, value) => IsConvertedArgument(call, value),
            _ => false,
        };
    }

    private bool IsConvertedArgument(InvocationExpressionSyntax call, SyntaxNode value)
    {
        if (call.TargetName is not { } name)
        {
            return false;
        }

        // 型の名前の場合は、コンストラクター。
        if (IsRejected(name) || name is "all" or "any" or "sin" or "cos" or "tan" or "sqrt" or "rsqrt" or "exp" or "exp2" or "log" or "log2" or "log10" or "pow" or "frac" or "floor" or "ceil" or "round" or "trunc" or "saturate" or "lerp" or "smoothstep" or "step" or "rcp" or "length" or "normalize" or "f32tof16")
        {
            return true;
        }

        int index = call.ArgumentExpressions.ToList().FindIndex(a => ReferenceEquals(a, value));
        return compilation.GetFunctionDeclarations(name) is [{ } declared] && index >= 0 && declared.ParameterList.ElementAtOrDefault(index) is { IsArray: false } parameter && IsRejected(parameter.Type.Name);
    }

    /// <summary>値を変換できない型か。2022.3 は、<c>uint</c> と、パックした型だけに変換できる。</summary>
    private bool IsRejected(string type)
        => IsNotInteger(type) || (isOldest && compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && !type.EndsWith("_packed", StringComparison.Ordinal) && shape.BaseName is not ("uint" or "uint32_t"));

    private bool IsNotInteger(string type)
        => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.BaseName is "bool" or "float" or "half" or "min16float" or "min10float" or "double" or "float16_t";
}
