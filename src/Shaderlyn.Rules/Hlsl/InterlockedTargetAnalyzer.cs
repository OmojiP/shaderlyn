using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Rules.Slang;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>InterlockedAdd</c> などの対象にできない変数 (FXC では定数バッファの変数を含む) と、複数の成分を持つ型付きのバッファ・テクスチャの成分を報告する (HL0513)。</summary>
/// <remarks>
/// 規則は、DXC 1.10 と FXC 10.1 の結果に基づく。どちらも、エントリポイントから到達する関数の、実行される可能性がある場所でだけ誤りにする。
/// 対象の型の誤りは HL0502 が報告する。
/// </remarks>
internal sealed class InterlockedTargetAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidInterlockedTarget;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } call
            || !name.StartsWith("Interlocked", StringComparison.Ordinal)
            || !scope.Compilation.TypeSystem.IsKnownFunction(name, scope.Program.Tree)
            || scope.Binder.CallsNonGlobalFunction(call, name)
            || !scope.Compilation.GetFunctionDeclarations(name).IsEmpty
            || call.ArgumentExpressions.FirstOrDefault() is not { } target
            || HlslConstantEvaluator.FunctionOf(call) is not { } function
            || scope.Compilation.GetReachableFunctions(scope.Program) is not { } reachable
            || !reachable.Contains(function)
            || IndexRangeAnalyzer.IsDead(call, scope.Constants, HlslConstantForm.Propagated)
            || Describe(target, name, scope) is not { } problem)
        {
            return;
        }

        scope.Report(call, target.DescendantTokens().First(), problem.Rejecting, problem.Message);
    }

    private static (string Message, HlslCompilerSet Rejecting)? Describe(ExpressionSyntax target, string name, Scope scope)
    {
        ExpressionSyntax current = target;
        bool isElement = false;

        while (current is ParenthesizedExpressionSyntax outer)
        {
            current = outer.Expression;
        }

        if (current is CastExpressionSyntax cast)
        {
            HlslCompilerSet converting = RejectsCast(cast, name, scope);
            (string Message, HlslCompilerSet Rejecting)? operand = Describe(cast.Operand, name, scope);
            return operand is { } inner && (inner.Rejecting | converting) == inner.Rejecting ? inner
                : converting == HlslCompilerSet.None ? null
                : ($"{name} の対象には、型変換した値を使用できません。変数の型を変更するか、型変換を削除してください", converting | (operand?.Rejecting ?? HlslCompilerSet.None));
        }

        if (current is LiteralExpressionSyntax
            || (current is InvocationExpressionSyntax { TargetName: { } called } && (scope.IsNumeric(called) || called is "asint" or "asuint" or "asfloat")
                && scope.Compilation.GetFunctionDeclarations(called).IsEmpty))
        {
            return ($"{name} の対象に、計算した値は使用できません。groupshared の変数か、RWStructuredBuffer・RWTexture2D などの要素を使用してください", HlslCompilerSet.Both);
        }

        while (true)
        {
            switch (current)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    current = parenthesized.Expression;
                    continue;

                case MemberAccessExpressionSyntax member:
                    current = member.Target;
                    continue;

                case ElementAccessExpressionSyntax element:
                    if (scope.Binder.GetEvaluatorFor(element).Evaluate(element.Target) is { } container && IsWritableResource(container))
                    {
                        return DescribeElement(target, element, container, scope);
                    }

                    isElement = true;
                    current = element.Target;
                    continue;

                case IdentifierExpressionSyntax identifier:
                    if (scope.Binder.ResolveName(identifier).Candidates is not { IsDefaultOrEmpty: false } candidates)
                    {
                        return null;
                    }

                    // DXC では、定数バッファの変数への書き込みとして HL0505 が報告する。
                    HlslCompilerSet rejecting = candidates.All(c => IsPrivate(c.Declarator, isElement, scope)) ? HlslCompilerSet.Both
                        : candidates.All(c => IsConstant(c.Declarator, scope)) ? HlslCompilerSet.Fxc
                        : HlslCompilerSet.None;
                    return ($"{name} の対象に、変数 '{identifier.Name}' は使用できません。groupshared の変数か、RWStructuredBuffer・RWTexture2D などの要素を使用してください", rejecting);

                default:
                    return null;
            }
        }
    }

    /// <summary>対象の型変換を誤りにするコンパイラ。DXC は型が変わる変換を、FXC は整数でない値の変換を誤りにする。</summary>
    private static HlslCompilerSet RejectsCast(CastExpressionSyntax cast, string name, Scope scope)
    {
        if (!cast.Type.ArrayRanks.IsDefaultOrEmpty
            || scope.Binder.GetEvaluatorFor(cast).Evaluate(cast.Operand) is not { } type
            || !scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape from)
            || !scope.Compilation.TypeSystem.TryDescribeNumeric(cast.Type.Name, out ShaderNumericShape to)
            || from.Kind != ShaderNumericKind.Scalar || to.Kind != ShaderNumericKind.Scalar
            || SlangConformanceModel.Canonical(from.BaseName) == SlangConformanceModel.Canonical(to.BaseName))
        {
            return HlslCompilerSet.None;
        }

        return from.BaseName is "float" && !name.Contains("Exchange", StringComparison.Ordinal) ? HlslCompilerSet.Both : HlslCompilerSet.Dxc;
    }

    /// <summary>複数の成分を持つ型付きのリソースの、1 つの成分を対象にしているか。成分を選んでいない場合は HL0502 が報告する。</summary>
    private static (string Message, HlslCompilerSet Rejecting)? DescribeElement(ExpressionSyntax target, ElementAccessExpressionSyntax element, string container, Scope scope)
    {
        ExpressionTypeEvaluator evaluator = scope.Binder.GetEvaluatorFor(element);

        return !container.Contains("Structured", StringComparison.Ordinal)
            && evaluator.Evaluate(element) is { } type && scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape is { Kind: ShaderNumericKind.Vector, Columns: > 1 }
            && evaluator.Evaluate(target) is { } selected && scope.Compilation.TypeSystem.TryDescribeNumeric(selected, out ShaderNumericShape component) && component.Kind == ShaderNumericKind.Scalar
                ? ($"{container.Split('<')[0]} の要素の型が {type} の場合、成分を不可分に操作することはできません。要素の型をスカラーにするか、RWStructuredBuffer を使用してください", HlslCompilerSet.Both)
                : null;
    }

    private static bool IsWritableResource(string type)
        => type.StartsWith("RW", StringComparison.Ordinal) || type.StartsWith("RasterizerOrdered", StringComparison.Ordinal);

    /// <summary>ほかのスレッドと共有されない変数か。仮引数は、groupshared の変数を渡した場合も複製になる。</summary>
    /// <remarks>構造体の変数の要素は、構造体が持つリソースの要素の可能性がある。</remarks>
    private static bool IsPrivate(Core.Syntax.SyntaxNode declarator, bool isElement, Scope scope)
        => declarator switch
        {
            ParameterSyntax parameter => IsPlain(parameter.Type, isElement, scope) && !parameter.ModifierTokens.Any(m => m.Text is "groupshared" or "ref"),
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => IsPlain(declaration.Type, isElement, scope) && !declaration.HasModifier("groupshared")
                && (declaration.HasModifier("static") || declaration.Ancestors().OfType<FunctionDeclarationSyntax>().Any()),
            _ => false,
        };

    /// <summary>定数バッファの変数か。</summary>
    private static bool IsConstant(Core.Syntax.SyntaxNode declarator, Scope scope)
        => declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration }
           && IsPlain(declaration.Type, isElement: true, scope) && !declaration.HasModifier("groupshared") && !declaration.HasModifier("static")
           && !declaration.Ancestors().Any(a => a is FunctionDeclarationSyntax or StructDeclarationSyntax);

    private static bool IsPlain(TypeSyntax type, bool isElement, Scope scope) => scope.IsNumeric(type.Name) || (!isElement && scope.Binder.IsStructType(type.Name));
}
