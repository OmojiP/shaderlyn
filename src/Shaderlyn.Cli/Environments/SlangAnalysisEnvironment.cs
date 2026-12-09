using System.Collections.Immutable;
using Shaderlyn.Configuration;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Cli.Environments;

// Slang の環境。1 ファイルを 1 つの単位にし、意味解析のモデルを作る。
// 設定ファイルの symbols: を構成の軸にする (GLSL の環境と同じ書き方)。
// units: は、エントリポイントの名前 (entry) とステージ (stage) だけを読む(slangc の -entry と -stage)。
// ファイル全体を 1 つの単位にすることは変わらない (当てはまる単位のエントリポイントをすべて持つ)。
// import で取り込むモジュールは、取り込みと同じ探し方 (ファイルのフォルダー、include-paths) で探す (SlangEnvironment)。
// ルールは、Slang で確かめたものだけが働く (Semantics.Analysis.ShaderRuleAnalyzer.AnalyzesSlang)。
// configuration は設定ファイルの内容。
internal sealed class SlangAnalysisEnvironment(ShaderlynConfiguration configuration) : IAnalysisEnvironment
{
    // Slang のファイル。
    public static ImmutableArray<string> Extensions { get; } = [".slang"];

    private readonly SlangEnvironment _environment = new(
        HlslAnalysisEnvironment.BuildVariants(configuration ?? throw new ArgumentNullException(nameof(configuration)), null),
        configuration.SlangTarget,
        configuration.SlangUnscopedEnums,
        configuration.SlangExperimentalFeatures,
        configuration.SlangGenericEntryPoints);

    public string Name => SlangEnvironment.EnvironmentName;

    public string DisplayName => "Slang";

    public ImmutableArray<string> DefaultExtensions => Extensions;

    public IShaderEnvironment ShaderEnvironment => _environment;

    // 設定ファイルの units: のうち、このファイルに当てはまるもののエントリポイント。
    private ImmutableArray<ShaderEntryPoint> EntryPointsOf(SourceText text)
        => string.IsNullOrEmpty(text.FilePath)
            ? []
            : [.. configuration.Units
                .Where(unit => unit.Entry is not null && unit.Matches(text.FilePath))
                .Select(unit => new ShaderEntryPoint(unit.Entry!, "設定ファイルの entry", Stage: StageOf(unit.Stage)))];

    // slangc の -stage の名前に当たるステージ。レイトレーシングのステージと、書いていない場合は null。
    private static HlslShaderStage? StageOf(string? stage) => stage switch
    {
        "vertex" => HlslShaderStage.Vertex,
        "fragment" or "pixel" => HlslShaderStage.Pixel,
        "compute" => HlslShaderStage.Compute,
        "geometry" => HlslShaderStage.Geometry,
        "hull" => HlslShaderStage.Hull,
        "domain" => HlslShaderStage.Domain,
        "mesh" => HlslShaderStage.Mesh,
        "amplification" => HlslShaderStage.Amplification,
        _ => null,
    };

    public PreparedFile Prepare(SourceText text, SemanticsOptions? semantics, AnalysisTimings? timings)
    {
        ArgumentNullException.ThrowIfNull(text);

        // 意味解析をしないときも、構文は読む。
        if (semantics is null)
        {
            CFamily.Syntax.ShaderSyntaxTree tree = Slang.SlangSyntaxTree.Parse(text);
            return new PreparedFile(new AnalysisTarget(text, tree.Root, tree.Diagnostics), [], null);
        }

        long expandStart = AnalysisTimings.Now();
        ShaderCompilation compilation = ShaderCompilation.Create(
            text, [SlangEnvironment.WholeFile(text) with { EntryPoints = EntryPointsOf(text) }], text, _environment, ShaderSourceInfo.None, semantics);
        timings?.Add(AnalysisStep.Expand, expandStart);

        long unitStart = AnalysisTimings.Now();
        AnalysisTarget target = compilation.CreateAnalysisTarget();
        timings?.Add(AnalysisStep.Target, unitStart);

        return new PreparedFile(target, compilation.AllIncludePaths, compilation);
    }
}
