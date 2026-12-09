using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

// 取り込まれる前提の断片 (.hlsl など) を単体で解析したときの検証。
// 断片だけでは判断できないことを報告しない。シェーダーステージの #pragma やシンボルの宣言は、取り込む側の .shader に書かれる。
// .compute は 1 ファイルで完結するので、今までどおり検査する。断片と同じ扱いにすると、コンピュートシェーダーの宣言漏れが見えなくなる。
public sealed class StandaloneHlslRuleTests
{
    // ステージの指定も、シンボルの宣言も持たない HLSL。
    private const string Fragment = """
        #ifdef _FOO
        float4 InFoo() { return 1; }
        #endif

        float4 Always() { return 0; }
        """;

    // HLSL 単体として解析して診断を得る。
    // source は解析するソース。
    // fileName はファイル名。拡張子で断片かどうかが決まる。
    // 検出した診断。
    private static ImmutableArray<Diagnostic> Analyze(string source, string fileName)
    {
        SourceText text = SourceText.From(source, Path.Combine("Assets", fileName));
        AnalysisTarget unit = UnityCompilation.CreateForHlsl(text, new SemanticsOptions()).CreateAnalysisTarget();

        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(unit);
    }

    [Theory]
    [InlineData("Common.hlsl")]
    [InlineData("Common.cginc")]
    [InlineData("Common.hlslinc")]
    public void 断片ではステージの指定が無いことを報告しない(string fileName)
        => Assert.DoesNotContain(Analyze(Fragment, fileName), d => d.Id == "UN0301");

    [Theory]
    [InlineData("Common.hlsl")]
    [InlineData("Common.cginc")]
    [InlineData("Common.hlslinc")]
    public void 断片では宣言されていないシンボルを報告しない(string fileName)
        => Assert.DoesNotContain(Analyze(Fragment, fileName), d => d.Id == "CF0201");

    [Fact]
    public void computeではステージの指定が無いことを報告する()
        => Assert.Contains(Analyze(Fragment, "Kernel.compute"), d => d.Id == "UN0301");

    [Fact]
    public void computeでは宣言されていないシンボルを報告する()
        => Assert.Contains(Analyze(Fragment, "Kernel.compute"), d => d.Id == "CF0201");
}
