using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>変換できない形の型への明示的な型変換 (HL0363) の検証。</summary>
/// <remarks>報告する例は DXC 1.10.2611 と FXC 10.1 が誤りにすることを、報告しない例は誤りにしないことを確かめたもの。</remarks>
public sealed class CastShapeTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>型変換を 1 行に 1 つ並べたコード。4〜8 行目と 19 行目は誤り、5 行目と 18 行目は FXC だけが到達する関数の中で誤りにする。</summary>
    private const string Code = """
        RWBuffer<float> o;
        float f(float2 a, float3 b, float2x2 m, int2 i, float4x4 w) {
          float r = 0;
          r += ((float4)a).x;
          r += ((float2x1)b)._11;
          r += ((float2)m).x;
          r += ((int4)a).x;
          r += ((float1x4)m)._11;
          r += ((float3x3)w)._11;
          r += ((float4)m).x;
          r += ((float2)b).x;
          r += ((float4)1).x + ((float3)a.x).y + ((float3)i.x).z;
          r += ((float1x2)b)._12;
          return r;
        }
        float unused(float3 b) {
          float r = 0;
          r += ((float2x1)b)._11;
          r += ((float4)b.xy).x;
          return r;
        }
        [numthreads(1, 1, 1)] void main() { o[0] = f(o[0], o[1], o[2], o[3], o[4]); }
        """;

    /// <summary>DXC は、成分を増やす変換と、形の合わないベクトルと行列の間の変換を誤りにする。</summary>
    [Fact]
    public void DXCでは変換できない形への型変換を報告する()
    {
        Assert.Equal([4, 6, 7, 8, 19], Lines(Analyze(Code, fxc: false)));
    }

    /// <summary>FXC は、長いベクトルから列が 1 つの行列への変換も、到達する関数の中では誤りにする。</summary>
    [Fact]
    public void FXCでは到達する関数の中の列が1つの行列への変換も報告する()
    {
        Assert.Equal([4, 5, 6, 7, 8, 19], Lines(Analyze(Code, fxc: true)));
    }

    /// <summary>HL0363 を報告した行。</summary>
    private static int[] Lines(ImmutableArray<Diagnostic> diagnostics)
        => [.. diagnostics.Where(d => d.Id == "HL0363").Select(d => d.Location.LineSpan.Start.Line + 1).Order()];

    /// <summary>汎用の HLSL 環境で、コンピュートシェーダーの main をエントリポイントにして解析する。</summary>
    private ImmutableArray<Diagnostic> Analyze(string code, bool fxc)
    {
        Assert.True(HlslShaderTarget.TryParse(fxc ? "cs_5_0" : "cs_6_0", out HlslShaderTarget? target));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with
        {
            Target = target,
            EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry")],
        };

        HlslEnvironmentOptions options = new() { Compiler = fxc ? HlslCompiler.Fxc : HlslCompiler.Dxc };
        ShaderCompilation compilation = ShaderCompilation.Create(text, [unit], text, new HlslEnvironment(options), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        return diagnostics;
    }
}
