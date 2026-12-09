using System.Collections.Immutable;
using System.Text;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Analysis;

namespace Shaderlyn.Cookbook;

// WGSL の関数の名前が小文字と _ だけ (snake_case) で書かれているかを検査する。
// WGSL だけに当てる例である。 Languages を ShaderLanguages.Wgsl にすると、.wgsl だけが渡ってくる。
// HLSL や GLSL では camelCase の名前が普通なので、言語を絞らないと誤検出になる。
// WGSL の fn は、ほかの言語の関数と同じ FunctionDeclarationSyntax として渡ってくる。
// @vertex・@fragment などの属性は FunctionDeclarationSyntax.Attributes に入る。
public sealed class WgslFunctionNamingAnalyzer : ShaderRuleAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.WgslFunctionNaming];

    protected override ShaderLanguages Languages => ShaderLanguages.Wgsl;

    protected override void InitializeShader(ShaderAnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<FunctionDeclarationSyntax>(c =>
        {
            string name = c.Node.Name;

            if (c.Compilation.IsReportable(c.Node.NameToken) && name.Any(char.IsUpper))
            {
                c.ReportDiagnostic(CookbookRules.WgslFunctionNaming, c.Node.NameToken.Span, name, ToSnakeCase(name));
            }
        });
    }

    // shadeSurface を shade_surface にする。
    // 小文字と _ の名前。
    private static string ToSnakeCase(string name)
    {
        StringBuilder builder = new();

        for (int i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0 && name[i - 1] != '_' && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.ToString();
    }
}
