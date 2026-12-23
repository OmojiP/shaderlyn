using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>ペイロードのアクセス修飾子の誤り (HL0362) の検証。</summary>
/// <remarks>報告する例は DXC 1.10.2611 が誤りにすることを、報告しない例は誤りにしないことを確かめたもの。</remarks>
public sealed class PayloadAccessQualifierTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>値を書き込むステージか読み取るステージが存在しない組み合わせと、重複・誤ったステージを報告する。</summary>
    [Fact]
    public void 誤った組み合わせを報告する()
    {
        const string code = """
            struct [raypayload] P {
              float a : write(caller) : read(closesthit);
              float b : write(caller, closesthit) : read(caller);
              float c : read();
              float d : write(anyhit) : read(anyhit, miss);
              float e : write(caller anyhit) : read(caller);
              float f : read(miss);
              float g : write(miss) : read(closesthit);
              float h : write(caller);
              float i : read(caller);
              float j : write(caller) : read(anyhit) : read(miss);
              float k : read(raygen);
              float l : write(closesthit) : read(miss);
            };
            struct Plain {
              float m : write(caller) : read(caller);
              float n : read(miss);
            };
            [shader("miss")] void main(inout P p) { p.a = 1; }
            """;

        Assert.Equal([7, 8, 9, 10, 11, 12, 13, 17], Lines(Analyze(code, HlslCompiler.Dxc)));
    }

    /// <summary>FXC は修飾子を受け付けないので、FXC だけでコンパイルするコードは検査しない。</summary>
    [Fact]
    public void FXCだけでコンパイルするコードは検査しない()
    {
        const string code = """
            struct P { float f : read(miss); };
            [numthreads(1, 1, 1)] void main() { }
            """;

        Assert.Empty(Lines(Analyze(code, HlslCompiler.Fxc)));
    }

    /// <summary>HL0362 を報告した行。</summary>
    private static int[] Lines(ImmutableArray<Diagnostic> diagnostics)
        => [.. diagnostics.Where(d => d.Id == "HL0362").Select(d => d.Location.LineSpan.Start.Line + 1).Distinct().Order()];

    /// <summary>汎用の HLSL 環境で解析する。</summary>
    private ImmutableArray<Diagnostic> Analyze(string code, HlslCompiler compiler)
    {
        SourceText text = SourceText.From(code, "shader.hlsl");
        HlslEnvironmentOptions options = new() { Compiler = compiler };
        ShaderCompilation compilation = ShaderCompilation.Create(text, [HlslEnvironment.WholeFile(text)], text, new HlslEnvironment(options), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        return diagnostics;
    }
}
