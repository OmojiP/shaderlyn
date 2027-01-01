using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>複数の成分を持つ、型付きの書き込み可能なリソースの要素の、一部の成分だけへの書き込みを報告する (HL0611)。</summary>
/// <remarks>FXC だけが、エントリポイントから到達する関数の、実行される場所で誤りにする。規則は FXC 10.1 の結果に基づく。</remarks>
internal sealed class PartialElementWriteAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.PartialElementWrite;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        foreach (ExpressionSyntax written in WriteTargetAnalyzer.FindWritten(scope.Compilation, scope.Program, node))
        {
            if (FindElement(written, scope) is not { } found
                || IsInterlockedTarget(node, written)
                || HlslConstantEvaluator.FunctionOf(node) is not { } function
                || scope.Compilation.GetReachableFunctions(scope.Program) is not { } reachable
                || !reachable.Contains(function)
                || IndexRangeAnalyzer.IsDead(node, scope.Constants, HlslConstantForm.Propagated))
            {
                continue;
            }

            scope.Report(
                node,
                written.DescendantTokens().First(),
                HlslCompilerSet.Fxc,
                $"{found.Container.Split('<')[0]} の要素 ({found.Element}) は、一部の成分だけを書き込めません。すべての成分の値を用意して、要素全体に代入してください");
        }
    }

    /// <summary>書き込む式が、リソースの要素の一部の成分を選んでいる場合に、リソースと要素の型を求める。</summary>
    private static (string Container, string Element)? FindElement(ExpressionSyntax written, Scope scope)
    {
        for (ExpressionSyntax current = written; ;)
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
                    ExpressionTypeEvaluator evaluator = scope.Binder.GetEvaluatorFor(element);

                    if (evaluator.Evaluate(element.Target) is { } container && IsTypedWritable(container))
                    {
                        return evaluator.Evaluate(element) is { } type
                            && CountComponents(type) is { } all
                            && evaluator.Evaluate(written) is { } selected
                            && CountComponents(selected) is { } count
                            && count < all
                                ? (container, type)
                                : null;
                    }

                    current = element.Target;
                    continue;

                default:
                    return null;
            }
        }

        int? CountComponents(string type)
            => scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind is ShaderNumericKind.Scalar or ShaderNumericKind.Vector ? shape.Columns : null;
    }

    private static bool IsTypedWritable(string type)
        => (type.StartsWith("RWTexture", StringComparison.Ordinal)
                || type.StartsWith("RWBuffer", StringComparison.Ordinal)
                || type.StartsWith("RasterizerOrderedTexture", StringComparison.Ordinal)
                || type.StartsWith("RasterizerOrderedBuffer", StringComparison.Ordinal));

    /// <summary>Interlocked の関数の操作の対象か。HL0513 が報告する。</summary>
    private static bool IsInterlockedTarget(ShaderSyntaxNode node, ExpressionSyntax written)
        => node is InvocationExpressionSyntax { TargetName: { } name } call
           && name.StartsWith("Interlocked", StringComparison.Ordinal)
           && call.ArgumentExpressions.FirstOrDefault() == written;
}
