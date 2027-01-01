using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>リソースか <c>groupshared</c> の変数への代入式の値を、FXC が命令に変換できない形で使用している箇所を報告する (HL0424)。</summary>
/// <remarks>
/// FXC は、代入式と、その値を使用する計算を 1 つの命令にまとめようとして失敗する (X4532・X8000・internal error)。
/// 失敗するかは、もう一方の被演算子の種類で決まる。規則は FXC 10.1 の実測に基づく。
/// </remarks>
internal sealed class FxcFailureAnalyzer : HlslNodeAnalyzer
{
    private const string Advice = "代入を別の文に分け、計算した値を変数に入れてから使用してください";

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.CompilerFailure;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (!scope.Compilers.HasFlag(HlslCompilerSet.Fxc) || node is not FunctionDeclarationSyntax { Body: { } body } function || !scope.IsUsed(function))
        {
            return;
        }

        foreach (AssignmentExpressionSyntax assignment in body.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Where(a => a.Parent is not ExpressionStatementSyntax))
        {
            if (TargetOf(assignment.Left, scope) is not { } target || StageRestrictedFeatureAnalyzer.MayBeRemoved(assignment, body, scope.Constants)
                || new HlslUnusedValue(scope.Constants, scope.Program).IsUnused(assignment, body))
            {
                continue;
            }

            if (OperandWith(assignment) is { } other && IsMerged(assignment, other, target, scope))
            {
                scope.Report(assignment, assignment.OperatorToken, HlslCompilerSet.Fxc, $"'{target.Name}' への代入式の値を、続けて計算に使用すると、FXC がコンパイルに失敗します。{Advice}");
            }
            else if (target.IsTyped && IsWidened(assignment, function, body, scope))
            {
                scope.Report(assignment, assignment.OperatorToken, HlslCompilerSet.Fxc, $"'{target.Name}' への代入式の値を、成分の多いベクトルに変換すると、FXC がコンパイルに失敗します。{Advice}");
            }
        }
    }

    /// <summary>代入先のリソースか <c>groupshared</c> の変数。</summary>
    private static (string Name, bool IsShared, bool IsTyped)? TargetOf(ExpressionSyntax left, Scope scope)
    {
        if (HlslWrite.RootOf(left) is not { } root || scope.Binder.ResolveName(root) is not { Kind: DeclaredNameKind.Global, Candidates: [{ } declared] })
        {
            return null;
        }

        string type = declared.Type.TypeName;
        bool isTyped = type == "RWBuffer" || type.StartsWith("RWTexture", StringComparison.Ordinal);

        return isTyped || type == "RWStructuredBuffer" ? (root.Name, false, isTyped)
            : declared.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } && declaration.HasModifier("groupshared") ? (root.Name, true, false)
            : null;
    }

    /// <summary>括弧を除いて、代入式の値を直接使用する二項演算と、もう一方の被演算子。</summary>
    private static (ExpressionSyntax Operation, string Operator, ExpressionSyntax Value)? OperandWith(AssignmentExpressionSyntax assignment)
        => Outermost(assignment) is var value && value.Parent switch
        {
            BinaryExpressionSyntax { OperatorToken.Text: not ("," or "&&" or "||") } binary => (binary, binary.OperatorToken.Text, binary.Left == value ? binary.Right : binary.Left),
            AssignmentExpressionSyntax { OperatorToken.Text: not "=" } compound when compound.Right == value => (compound, compound.OperatorToken.Text[..^1], compound.Left),
            _ => ((ExpressionSyntax, string, ExpressionSyntax)?)null,
        } is { } found ? found : null;

    private static ExpressionSyntax Outermost(ExpressionSyntax expression)
    {
        while (expression.Parent is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized;
        }

        return expression;
    }

    private static bool IsMerged(AssignmentExpressionSyntax assignment, (ExpressionSyntax Operation, string Operator, ExpressionSyntax Value) other, (string Name, bool IsShared, bool IsTyped) target, Scope scope)
    {
        ExpressionSyntax operand = WithoutParentheses(other.Value);

        // 2 倍は、同じ値の加算に変わる。
        if (target.IsShared)
        {
            return operand is LiteralExpressionSyntax && !(other.Operator == "*" && scope.Constants.Evaluate(operand) is { Value: 2 });
        }

        if (scope.Types.TypeOf(assignment) is not { IsArray: false } type || scope.Types.Describe(type) is not { } stored)
        {
            return false;
        }

        // 代入式の値に型の変換が必要な場合は、別の命令になる。
        if (operand is LiteralExpressionSyntax literal)
        {
            return other.Operator != "*" || scope.Constants.Evaluate(literal) is not { Value: 0 }
                ? !IsInteger(stored.BaseName) || literal.Token.Text.IndexOfAny(['.', 'f', 'F']) < 0
                : false;
        }

        while (operand is CastExpressionSyntax cast)
        {
            operand = WithoutParentheses(cast.Operand);
        }

        return scope.Types.TypeOf(other.Value) is { IsArray: false } right && scope.Types.Describe(right) is { } shape
            && (shape.BaseName == stored.BaseName || !IsInteger(stored.BaseName)) && shape.Rows * shape.Columns <= stored.Rows * stored.Columns
            && IsRegister(operand, scope);
    }

    /// <summary>レジスターに置かれる値か。定数バッファーの値と、計算の結果は含まない。</summary>
    private static bool IsRegister(ExpressionSyntax value, Scope scope)
    {
        if (value is AssignmentExpressionSyntax)
        {
            return true;
        }

        if (value is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: var method } })
        {
            return method.StartsWith("Sample", StringComparison.Ordinal);
        }

        if (value is not (IdentifierExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
            || HlslWrite.RootOf(value) is not { } root || (scope.Binder.ResolveName(root).Kind == DeclaredNameKind.Local && scope.Constants.Evaluate(value) is not null))
        {
            return false;
        }

        NameResolution resolved = scope.Binder.ResolveName(root);

        return resolved.Kind == DeclaredNameKind.Local
            || (resolved is { Kind: DeclaredNameKind.Global, Candidates: [{ } declared] }
                && (declared.Type.TypeName.StartsWith("RW", StringComparison.Ordinal)
                    || (declared.Declarator.Parent is VariableDeclarationSyntax declaration && declaration.HasModifier("static") && !declaration.HasModifier("const"))));
    }

    /// <summary>型付きのリソースへの代入式の値を、要素より成分の多いベクトルに変換して使用しているか。</summary>
    private static bool IsWidened(AssignmentExpressionSyntax assignment, FunctionDeclarationSyntax function, BlockStatementSyntax body, Scope scope)
    {
        ExpressionSyntax value = Outermost(assignment);

        if (CountOf(assignment, scope) is not { } count)
        {
            return false;
        }

        return value.Parent switch
        {
            MemberAccessExpressionSyntax swizzle => swizzle.Name.Length > count && scope.Types.TypeOf(swizzle) is { } && !IsNarrowed(swizzle),
            CastExpressionSyntax cast => CountOf(cast, scope) > count && !IsNarrowed(cast),
            BinaryExpressionSyntax { OperatorToken.Text: not ("," or "&&" or "||") } binary => CountOf(binary, scope) > count && CountOf(binary.Left == value ? binary.Right : binary.Left, scope) > count && !IsNarrowed(binary),
            ConditionalExpressionSyntax conditional when conditional.Condition != value => CountOf(conditional, scope) > count && !IsNarrowed(conditional),
            InvocationExpressionSyntax { TargetName: { } name } call when call.Target != value => IsWidenedArgument(call, name),
            AssignmentExpressionSyntax stored when stored.Right == value => CountOf(stored.Left, scope) > count && (HlslWrite.RootOf(stored.Left) is not { } root || IsReadWhole(root.Name, stored)),
            VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } variable => CountOfType(declaration.Type.Name, scope) > count && IsReadWhole(variable.Name, variable),
            ReturnStatementSyntax => CountOfType(function.ReturnType.Name, scope) > count,
            _ => false,
        };

        bool IsWidenedArgument(InvocationExpressionSyntax call, string name)
        {
            int index = call.ArgumentExpressions.ToList().IndexOf(value);

            return scope.Compilation.GetFunctionDeclarations(name, scope.Program) is { IsEmpty: false } declared
                ? declared is [{ } callee] && callee.ParameterList.ElementAtOrDefault(index) is { } parameter && CountOfType(parameter.Type.Name, scope) > count
                : name is "lerp" or "max" or "min" or "clamp" or "pow" or "step" or "smoothstep" or "fmod" or "atan2" or "mad" && CountOf(call, scope) > count && !IsNarrowed(call);
        }

        // リソースに格納する場合と、最初の成分以外も読み取る場合だけ、すべての成分が必要になる。
        bool IsReadWhole(string name, ShaderSyntaxNode after)
            => (after is AssignmentExpressionSyntax written && TargetOf(written.Left, scope) is not null)
               || body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == name && i.Span.Start > after.Span.End && !IsNarrowed(i)
                   && !(i.Parent is AssignmentExpressionSyntax { OperatorToken.Text: "=" } next && next.Left == i));
    }

    /// <summary>値の 1 つの成分だけを参照しているか。</summary>
    private static bool IsNarrowed(ExpressionSyntax value)
        => Outermost(value).Parent switch
        {
            MemberAccessExpressionSyntax { Name.Length: 1 } or ElementAccessExpressionSyntax => true,
            BinaryExpressionSyntax { OperatorToken.Text: not ("," or "&&" or "||") } binary => IsNarrowed(binary),
            _ => false,
        };

    private static int? CountOf(ExpressionSyntax value, Scope scope)
        => scope.Types.TypeOf(value) is { IsArray: false } type ? CountOfType(type.Name, scope) : null;

    private static int? CountOfType(string type, Scope scope)
        => scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind != ShaderNumericKind.Matrix ? shape.Rows * shape.Columns : null;

    private static bool IsInteger(string type) => type is "int" or "uint" or "bool" or "min16int" or "min16uint" or "min12int";

    private static ExpressionSyntax WithoutParentheses(ExpressionSyntax expression)
        => expression is ParenthesizedExpressionSyntax parenthesized ? WithoutParentheses(parenthesized.Expression) : expression;
}
