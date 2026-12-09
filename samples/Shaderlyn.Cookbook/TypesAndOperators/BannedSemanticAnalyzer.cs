using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Analysis;

namespace Shaderlyn.Cookbook;

// 使ってはいけないセマンティクスを報告する。
// register(t0) や packoffset(c0) も同じノードで表される。構文が「コロンと名前」で同一だからである。引数を伴うものはセマンティクスではないので外す。
// 大文字小文字は区別しない。SV_Target と SV_TARGET はどちらも書かれる。
public sealed class BannedSemanticAnalyzer(params string[] banned) : ShaderRuleAnalyzer
{
    private readonly ImmutableHashSet<string> _banned = banned.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.BannedSemantic];

    protected override void InitializeShader(ShaderAnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<SemanticSyntax>(c =>
        {
            if (c.Node.HasArguments || !_banned.Contains(c.Node.Name))
            {
                return;
            }

            if (!c.Compilation.IsReportable(c.Node.NameToken))
            {
                return;
            }

            c.ReportDiagnostic(CookbookRules.BannedSemantic, c.Node.NameToken.Span, c.Node.Name);
        });
    }
}
