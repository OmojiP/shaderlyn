using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Analysis;

namespace Shaderlyn.Cookbook;

// 制御構造の入れ子の深さを制限する。
// else if は同じ段として数える。構文木の上では「else の中に if がある」形になっているため、素朴に親を辿ると 5 連の else if が 5 段に見える。
// 上限を超えた最初の段でだけ報告する。深いところすべてで報告すると、1 つの入れ子に何件も出る。
public sealed class NestingDepthLimitAnalyzer(int maxDepth) : ShaderRuleAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.NestingTooDeep];

    protected override void InitializeShader(ShaderAnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<StatementSyntax>(c =>
        {
            if (!IsNesting(c.Node) || ShaderSyntaxFacts.GetKeyword(c.Node) is not { } keyword)
            {
                return;
            }

            // else if の側は連なりの先頭と同じ段にある。先頭が数えるのでここでは見ない。
            if (c.Node.Parent is IfStatementSyntax head && ReferenceEquals(head.ElseStatement, c.Node))
            {
                return;
            }

            int depth = 1;
            SyntaxNode child = c.Node;

            for (SyntaxNode? node = c.Node.Parent; node is not null; child = node, node = node.Parent)
            {
                if (node is FunctionDeclarationSyntax)
                {
                    break;
                }

                if (node is IfStatementSyntax parent && ReferenceEquals(parent.ElseStatement, child))
                {
                    continue;
                }

                if (node is StatementSyntax statement && IsNesting(statement))
                {
                    depth++;
                }
            }

            if (depth == maxDepth + 1)
            {
                c.ReportDiagnostic(CookbookRules.NestingTooDeep, keyword.Span, depth, maxDepth);
            }
        });
    }

    // 段を作る文かどうかを判定する。
    // statement は対象の文。
    // 段を作る文であれば true。
    private static bool IsNesting(StatementSyntax statement)
        => statement is IfStatementSyntax
            or ForStatementSyntax
            or WhileStatementSyntax
            or DoWhileStatementSyntax
            or SwitchStatementSyntax;
}
