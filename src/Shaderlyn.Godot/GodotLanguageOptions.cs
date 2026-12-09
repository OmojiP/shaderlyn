using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Godot.Parsing;

namespace Shaderlyn.Godot;

// Godot シェーダー言語の設定 (PreprocessorOptions.Language)。
// ShaderType はシェーダーの種類 (shader_type spatial; の spatial)。分からなければ null (取り込まれる断片など)。
internal sealed record GodotLanguageOptions(string? ShaderType = null) : ShaderLanguageOptions
{
    // 既定の設定 (シェーダーの種類が分からない。レンダラーは Forward+)。
    public static GodotLanguageOptions Default { get; } = new();

    // レンダラー。プリプロセッサの CURRENT_RENDERER と、レンダラーで変わる検査が使う。
    public GodotRenderer Renderer { get; init; } = GodotRenderer.ForwardPlus;

    public override string DescribeUnavailable() => "Godot";

    public override bool IsCompleteUnits(ImmutableArray<ShaderSyntaxToken> tokens) => GodotParser.IsCompleteUnits(tokens);

    // 字句の並びから、最初の shader_type の種類を読む。
    // tokens は展開する前の字句。
    // シェーダーの種類。無ければ null。
    public static string? ReadShaderType(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text == "shader_type" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                return tokens[i + 1].Text;
            }
        }

        return null;
    }
}
