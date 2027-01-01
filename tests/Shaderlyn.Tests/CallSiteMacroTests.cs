using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>設定で指定したマクロと、<c>##</c> で連結した名前の誤りを報告する位置の検証。</summary>
public sealed class CallSiteMacroTests
{
    private static ImmutableArray<Diagnostic> Analyze(string code, bool perUnit, string value)
    {
        Assert.True(HlslShaderTarget.TryParse("vs_6_0", out HlslShaderTarget? target));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ImmutableDictionary<string, string> defines = ImmutableDictionary<string, string>.Empty.Add("FETCH", value);
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with
        {
            Target = target,
            EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry", Stage: target.Value.Stage)],
            ExtraMacros = perUnit ? defines : ImmutableDictionary<string, string>.Empty,
        };
        HlslEnvironmentOptions options = new() { Compiler = HlslCompiler.Dxc };
        ShaderCompilation compilation = ShaderCompilation.Create(text, [unit], text, new HlslEnvironment(options), ShaderSourceInfo.None, new SemanticsOptions { PredefinedMacros = perUnit ? ImmutableDictionary<string, string>.Empty : defines });
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 設定で指定したマクロの誤りを使用した位置に報告する(bool perUnit)
    {
        const string code = "Texture2D T; SamplerState S;\nfloat4 main(float2 uv : A) : SV_Position\n{\n    return FETCH;\n}\n";

        Diagnostic diagnostic = Assert.Single(Analyze(code, perUnit, "T.Sample(S, uv)"), d => d.Id == "HL0356");
        Assert.Equal(3, diagnostic.Location.LineSpan.Start.Line);
        Assert.DoesNotContain(Analyze(code, perUnit, "T.SampleLevel(S, uv, 0)"), d => d.Id == "HL0356");
    }
}
