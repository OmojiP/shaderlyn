using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Rules;

/// <summary>条件が常に真で、抜ける文も存在しないループを報告する (HL0389)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 の結果に基づく。<c>discard</c> は、ループを抜ける文として扱われない。</remarks>
internal sealed class EndlessLoopAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.EndlessLoop;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (HlslLoop.Create(node) is not { } loop
            || (loop.Condition is { } condition && scope.Constants.Evaluate(condition) is not { Value: not 0 })
            || (loop.Condition is null && node is not ForStatementSyntax)
            || !loop.IsReached(scope)
            || loop.Exits(scope).Any())
        {
            return;
        }

        // FXC は、出力に影響しないループを取り除き、[unroll(n)] のループは n 回だけ繰り返す。
        bool hasEffect = loop.Body.DescendantNodesAndSelf().Any(n => n is AssignmentExpressionSyntax or PostfixUnaryExpressionSyntax or JumpStatementSyntax { Keyword.Text: "discard" });
        bool isUnrolled = loop.Attributes.Any(a => a.Name == "unroll" && !a.ArgumentTokens.IsEmpty && a.ArgumentTokens is not [{ Text: "0" }]);
        scope.Report(node, loop.Keyword, hasEffect && !isUnrolled ? HlslCompilerSet.Both : HlslCompilerSet.Dxc, "ループの条件が常に真で、break も return も存在しないため、ループが終わりません");
    }
}
