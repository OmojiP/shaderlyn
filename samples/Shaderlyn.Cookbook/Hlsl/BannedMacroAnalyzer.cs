using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;

namespace Shaderlyn.Cookbook;

// 使ってはいけないマクロを報告する。
// マクロは展開後の構文木には残らない。UNITY_MATRIX_MVP は展開されて跡形も無く消えるので、構文木を歩いても見つからない。展開前のトークン列を見る。
public sealed class BannedMacroAnalyzer(params string[] banned) : DiagnosticAnalyzer
{
    private readonly ImmutableHashSet<string> _banned = [.. banned];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.BannedMacro];

    public override void Initialize(AnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterSyntaxTreeAction(c =>
        {
            if (c.Unit.GetModel<ShaderCompilation>() is not { } compilation)
            {
                return;
            }

            foreach (ShaderSyntaxToken token in compilation.CodeTokens)
            {
                if (token.Kind == ShaderSyntaxKind.IdentifierToken && _banned.Contains(token.Text))
                {
                    c.ReportDiagnostic(CookbookRules.BannedMacro, token.Span, token.Text);
                }
            }

            // 利用者が書いて取り込んだヘッダ (共通の .hlsl) も、展開前のトークンを見る。
            // これらのトークンはヘッダを指すので、位置はトークンから作る。
            foreach (ShaderSyntaxToken token in compilation.UserIncludeCodeTokens)
            {
                if (token.Kind == ShaderSyntaxKind.IdentifierToken && _banned.Contains(token.Text))
                {
                    c.ReportDiagnostic(Diagnostic.Create(CookbookRules.BannedMacro, token.GetLocation(), token.Text));
                }
            }
        });
    }
}
