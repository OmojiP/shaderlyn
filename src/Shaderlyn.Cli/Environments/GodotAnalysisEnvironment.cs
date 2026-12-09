using System.Collections.Immutable;
using Shaderlyn.Configuration;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Cli.Environments;

// Godot シェーダー言語の環境。1 ファイルを 1 つの単位にし、意味解析のモデルを作る。
// 設定ファイルの symbols: を構成の軸にする (GLSL の環境と同じ書き方)。units: は読まない。シェーダーの種類はファイルの shader_type で決まる (GodotEnvironment)。
// ルールは、Godot で確かめたものだけが働く (Semantics.Analysis.ShaderRuleAnalyzer.AnalyzesGodot)。
// configuration は設定ファイルの内容。
internal sealed class GodotAnalysisEnvironment(ShaderlynConfiguration configuration) : IAnalysisEnvironment
{
    // Godot のシェーダーと、取り込まれる側の .gdshaderinc。
    public static ImmutableArray<string> Extensions { get; } = [".gdshader", ".gdshaderinc"];

    private readonly GodotEnvironment _environment = new(
        HlslAnalysisEnvironment.BuildVariants(configuration ?? throw new ArgumentNullException(nameof(configuration)), null),
        Godot.GodotRenderers.TryParse(configuration.GodotRenderer, out Godot.GodotRenderer renderer) ? renderer : null,
        configuration.GodotProjectPath);

    public string Name => GodotEnvironment.EnvironmentName;

    public string DisplayName => "Godot";

    public ImmutableArray<string> DefaultExtensions => Extensions;

    public IShaderEnvironment ShaderEnvironment => _environment;

    public PreparedFile Prepare(SourceText text, SemanticsOptions? semantics, AnalysisTimings? timings)
    {
        ArgumentNullException.ThrowIfNull(text);

        // 意味解析をしないときも、構文は読む。
        if (semantics is null)
        {
            CFamily.Syntax.ShaderSyntaxTree tree = Godot.GodotSyntaxTree.Parse(text, new CFamily.Preprocessing.PreprocessorOptions
            {
                Language = Godot.GodotLanguageOptions.Default with { Renderer = _environment.ResolveRenderer(text.FilePath) },
            });
            return new PreparedFile(new AnalysisTarget(text, tree.Root, tree.Diagnostics), [], null);
        }

        long expandStart = AnalysisTimings.Now();
        ShaderCompilation compilation = ShaderCompilation.Create(
            text, [GodotEnvironment.WholeFile(text)], text, _environment, ShaderSourceInfo.None, semantics);
        timings?.Add(AnalysisStep.Expand, expandStart);

        long unitStart = AnalysisTimings.Now();
        AnalysisTarget target = compilation.CreateAnalysisTarget();
        timings?.Add(AnalysisStep.Target, unitStart);

        return new PreparedFile(target, compilation.AllIncludePaths, compilation);
    }
}
