using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.ShaderLab.Syntax;

namespace Shaderlyn.Cookbook;

// 1 つの SubShader に置ける Pass の数を制限する。
public sealed class PassCountLimitAnalyzer(int maximum) : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.TooManyPasses];

    public override void Initialize(AnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<SubShaderSyntax>(c =>
        {
            int passes = c.Node.DescendantNodesAndSelf().OfType<PassSyntax>().Count();

            if (passes > maximum)
            {
                c.ReportDiagnostic(CookbookRules.TooManyPasses, c.Node.Keyword.Span, passes, maximum);
            }
        });
    }
}
