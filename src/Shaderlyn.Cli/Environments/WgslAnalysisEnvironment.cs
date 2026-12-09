using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Cli.Environments;

// WGSL の環境。1 ファイルを 1 つの単位にし、意味解析のモデルを作る。
// WGSL にはプリプロセッサも取り込みも無いので、設定ファイルの symbols: と units: は読まない。
// ルールは、WGSL で確かめたものだけが働く (Semantics.Analysis.ShaderRuleAnalyzer.AnalyzesWgsl)。
internal sealed class WgslAnalysisEnvironment : IAnalysisEnvironment
{
    // WGSL のファイル。
    public static ImmutableArray<string> Extensions { get; } = [".wgsl"];

    private readonly WgslEnvironment _environment = new();

    public string Name => WgslEnvironment.EnvironmentName;

    public string DisplayName => "WGSL";

    public ImmutableArray<string> DefaultExtensions => Extensions;

    public IShaderEnvironment ShaderEnvironment => _environment;

    public PreparedFile Prepare(SourceText text, SemanticsOptions? semantics, AnalysisTimings? timings)
    {
        ArgumentNullException.ThrowIfNull(text);

        // 意味解析をしないときも、構文は読む。
        if (semantics is null)
        {
            CFamily.Syntax.ShaderSyntaxTree tree = Wgsl.WgslSyntaxTree.Parse(text);
            return new PreparedFile(new AnalysisTarget(text, tree.Root, tree.Diagnostics), [], null);
        }

        long expandStart = AnalysisTimings.Now();
        ShaderCompilation compilation = ShaderCompilation.Create(
            text, [WgslEnvironment.WholeFile(text)], text, _environment, ShaderSourceInfo.None, semantics);
        timings?.Add(AnalysisStep.Expand, expandStart);

        long unitStart = AnalysisTimings.Now();
        AnalysisTarget target = compilation.CreateAnalysisTarget();
        timings?.Add(AnalysisStep.Target, unitStart);

        return new PreparedFile(target, compilation.AllIncludePaths, compilation);
    }
}
