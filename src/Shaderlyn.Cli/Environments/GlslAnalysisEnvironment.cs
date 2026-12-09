using System.Collections.Immutable;
using Shaderlyn.Configuration;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Cli.Environments;

// GLSL の環境。1 ファイルを 1 つの単位にし、意味解析のモデルを作る。
// 設定ファイルの symbols: を構成の軸にする (HLSL の環境と同じ書き方)。units: は読まない。
// ステージ・エントリポイント・言語のバージョンは、ファイルの拡張子と #version で決まる (GlslEnvironment)。
// ルールは、GLSL で確かめたものだけが働く (Semantics.Analysis.ShaderRuleAnalyzer.AnalyzesGlsl)。
// C 系の言語に共通のルール (CF) は働き、HLSL にしか無いルール (HL) は働かない。
// configuration は設定ファイルの内容。
internal sealed class GlslAnalysisEnvironment(ShaderlynConfiguration configuration) : IAnalysisEnvironment
{
    // GLSL のステージを表す拡張子と、取り込まれる側の .glsl。
    public static ImmutableArray<string> Extensions { get; } =
    [
        ".vert", ".frag", ".comp", ".geom", ".tesc", ".tese",
        ".mesh", ".task", ".rgen", ".rint", ".rahit", ".rchit", ".rmiss", ".rcall", ".glsl",
    ];

    private readonly GlslEnvironment _environment = new(GlslEnvironmentOptions.FromConfiguration(
        (configuration ?? throw new ArgumentNullException(nameof(configuration))).GlslTarget,
        configuration.GlslSpirv,
        HlslAnalysisEnvironment.BuildVariants(configuration, null)) with
    {
        AutoMapLocations = configuration.GlslAutoMapLocations,
        IncludeRequiresExtension = configuration.GlslCompiler == "glslang",
        AutoMapBindings = configuration.GlslAutoMapBindings,
    });

    public string Name => GlslEnvironment.EnvironmentName;

    public string DisplayName => "GLSL";

    public ImmutableArray<string> DefaultExtensions => Extensions;

    public IShaderEnvironment ShaderEnvironment => _environment;

    public PreparedFile Prepare(SourceText text, SemanticsOptions? semantics, AnalysisTimings? timings)
    {
        ArgumentNullException.ThrowIfNull(text);

        // 意味解析をしないときも、構文は読む (0.3.0 の構文だけの環境と同じ)。
        if (semantics is null)
        {
            CFamily.Syntax.ShaderSyntaxTree tree = Glsl.GlslSyntaxTree.Parse(text);
            return new PreparedFile(new AnalysisTarget(text, tree.Root, tree.Diagnostics), [], null);
        }

        long expandStart = AnalysisTimings.Now();
        ShaderCompilation compilation = ShaderCompilation.Create(
            text, [GlslEnvironment.WholeFile(text)], text, _environment, ShaderSourceInfo.None, semantics);
        timings?.Add(AnalysisStep.Expand, expandStart);

        long unitStart = AnalysisTimings.Now();
        AnalysisTarget target = compilation.CreateAnalysisTarget();
        timings?.Add(AnalysisStep.Target, unitStart);

        return new PreparedFile(target, compilation.AllIncludePaths, compilation);
    }
}
