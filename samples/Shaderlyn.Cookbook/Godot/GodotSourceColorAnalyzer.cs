using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Analysis;

namespace Shaderlyn.Cookbook;

// Godot の色のテクスチャ (名前に albedo・color などを含む uniform sampler2D) に、source_color のヒントが付いているかを検査する。
// Godot だけに当てる例である。 Languages を ShaderLanguages.Godot にすると、.gdshader・.gdshaderinc だけが渡ってくる。
// Godot 4 は、source_color の付いていないテクスチャを sRGB から線形に変換しない。色のテクスチャに付け忘れると、色が明るく褪せて見える。
// uniform sampler2D albedo_tex : source_color, filter_linear; のヒントは、宣言子の VariableDeclaratorSyntax.Semantics に 1 つずつ入る。
// 画面・深度・法線のテクスチャ (hint_screen_texture など) は、名前に color を含んでいても報告しない。
public sealed class GodotSourceColorAnalyzer : ShaderRuleAnalyzer
{
    // 色のテクスチャとみなす名前の一部。
    private static readonly ImmutableArray<string> ColorWords = ["albedo", "color", "colour", "diffuse", "base_col"];

    // エンジンが用意するテクスチャを指すヒント。
    private static readonly ImmutableHashSet<string> EngineTextureHints =
        ["hint_screen_texture", "hint_depth_texture", "hint_normal_roughness_texture"];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.GodotSourceColor];

    protected override ShaderLanguages Languages => ShaderLanguages.Godot;

    protected override void InitializeShader(ShaderAnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<VariableDeclarationSyntax>(c =>
        {
            if (!c.Node.HasModifier("uniform") || c.Node.Type.Name is not ("sampler2D" or "sampler2DArray"))
            {
                return;
            }

            foreach (VariableDeclaratorSyntax variable in c.Node.Variables)
            {
                string[] hints = [.. variable.Semantics.Select(s => s.Name)];

                if (c.Compilation.IsReportable(variable.NameToken)
                    && ColorWords.Any(w => variable.Name.Contains(w, StringComparison.OrdinalIgnoreCase))
                    && !hints.Contains("source_color")
                    && !hints.Any(EngineTextureHints.Contains))
                {
                    c.ReportDiagnostic(CookbookRules.GodotSourceColor, variable.NameToken.Span, variable.Name);
                }
            }
        });
    }
}
