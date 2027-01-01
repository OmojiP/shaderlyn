using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>形を一致させられない値どうしの二項演算 (HL0504) と、形の違う値どうしの演算の型の検証。</summary>
/// <remarks>報告する例は DXC 1.10.2611 と FXC 10.1 が誤りにすることを、報告しない例は誤りにしないことを確かめたもの。</remarks>
public sealed class OperandShapeTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>演算を 1 行に 1 つ並べたコード。4〜7 行目と 19 行目は誤り、8 行目と 18 行目は FXC だけが到達する関数の中で誤りにする。</summary>
    private const string Code = """
        RWBuffer<float> o;
        float f(float2 uv, float4 color, float2x2 m, float1x2 row, float2x1 column, float3 n, int2 i, int2x2 im) {
          float r = 0;
          r += (uv + m)[0];
          r += (row + column)._11;
          r += (uv < m)[0];
          r += (i & im)[0];
          r += (n + column)._11;
          r += (color * m).x;
          r += (uv + row).x;
          r += (color.xy + uv).x;
          r += (uv + m[0]).x + (row[0] + column._11_21).x;
          r += (color + uv).x + (n * 2).x;
          return r;
        }
        float unused(float3 n, float2x1 column, float2 uv, float2x2 m) {
          float r = 0;
          r += (n + column)._11;
          r += (uv * m)[0];
          return r;
        }
        [numthreads(1, 1, 1)] void main() { o[0] = f(o[0], o[1], o[2], o[3], o[4], o[5], o[6], o[7]); }
        """;

    /// <summary>DXC は、形を一致させられないベクトルと行列の演算を誤りにする。</summary>
    [Fact]
    public void DXCでは形を一致させられない演算を報告する()
    {
        Assert.Equal([4, 5, 6, 7, 19], Lines(Analyze(Code, fxc: false), "HL0504"));
    }

    /// <summary>FXC は、長いベクトルと列が 1 つの行列の演算も、到達する関数の中では誤りにする。</summary>
    [Fact]
    public void FXCでは到達する関数の中の列が1つの行列との演算も報告する()
    {
        Assert.Equal([4, 5, 6, 7, 8, 19], Lines(Analyze(Code, fxc: true), "HL0504"));
    }

    /// <summary>形の違う値どうしの演算は、成分の少ないほうの形になる。代入先より成分が少なければ CF0410 になる。</summary>
    [Fact]
    public void 形の違う値どうしの演算は成分の少ないほうの形になる()
    {
        const string code = """
            RWBuffer<float> o;
            [numthreads(1, 1, 1)] void main() {
              float4 color = o[0]; float2 uv = o[1]; float2x2 m = (float2x2)o[2]; float4x4 w = (float4x4)o[3]; float3x3 n = (float3x3)o[4];
              float2 a = color + uv;
              float4 b = color * m;
              float3x3 c = w + n;
              float4 d = color + uv;
              float4x4 e = w * n;
              o[0] = a.x + b.x + c._11 + d.x + e._11;
            }
            """;

        Assert.Equal([7, 8], Lines(Analyze(code, fxc: false), "CF0410"));
    }

    /// <summary>指定したルールを報告した行。</summary>
    private static int[] Lines(ImmutableArray<Diagnostic> diagnostics, string id)
        => [.. diagnostics.Where(d => d.Id == id).Select(d => d.Location.LineSpan.Start.Line + 1).Order()];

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
