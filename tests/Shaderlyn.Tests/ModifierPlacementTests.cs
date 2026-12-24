using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>宣言に使用できない修飾子と、一緒に使用できない修飾子の組 (HL0358) の検証。</summary>
/// <remarks>報告する例は DXC 1.10.2611 と FXC 10.1 が誤りにすることを、報告しない例は誤りにしないことを確かめたもの。</remarks>
public sealed class ModifierPlacementTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>どちらのコンパイラも誤りにする宣言を並べたコード。</summary>
    private const string Rejected = """
        RWBuffer<float> o;
        struct S {
          const float a;
          nointerpolation linear float b;
          extern float c;
          in float d;
        };
        float f(uniform out float x, static float y, inline float z) {
          groupshared float l0 = 0;
          uniform float l1 = 0;
          row_major float4 l2 = 0;
          snorm int l3 = 0;
          extern float l4 = 0;
          x = 0;
          return l0 + l1 + l2.x + l3 + l4;
        }
        static extern float g0;
        static uniform float g1;
        export float g2;
        column_major float2 g3;
        globallycoherent float4 g4;
        float p(point line float4 v[1], in inout float w, snorm unorm float u) { return 0; }
        [numthreads(1, 1, 1)] void main() { }
        """;

    /// <summary>DXC だけが誤りにする宣言を並べたコード。</summary>
    private const string DxcOnly = """
        nointerpolation float g0;
        float f(volatile float x) { return x; }
        groupshared float h() { return 0; }
        [numthreads(1, 1, 1)] void main() { linear float l = 0; }
        """;

    /// <summary>局所変数と typedef に付けたセマンティクスを報告する。</summary>
    [Theory]
    [InlineData("float4 main() : SV_Target { float a : S = 1; return a; }", true, true)]
    [InlineData("typedef float F : S; float4 main() : SV_Target { return 0; }", true, true)]
    [InlineData("float4 main() : SV_Target { float a : register(c0); return 0; }", false, true)]
    [InlineData("float4 main() : SV_Target { struct L { float a : S; } l; return 0; }", false, false)]
    [InlineData("static float4 g : S; float4 main(float a : S) : SV_Target { return 0; }", false, false)]
    public void 局所変数のセマンティクスを報告する(string code, bool dxc, bool fxc)
    {
        Assert.Equal(dxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0358"));
        Assert.Equal(fxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0358"));
    }

    /// <summary>どちらのコンパイラも誤りにする宣言を報告する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 使用できない修飾子を報告する(bool fxc)
    {
        Assert.Equal([3, 4, 5, 6, 8, 9, 10, 11, 12, 13, 17, 18, 19, 20, 21, 22], Lines(Analyze(Rejected, fxc)));
    }

    /// <summary>DXC と FXC が受け付ける修飾子は報告しない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 使用できる修飾子は報告しない(bool fxc)
    {
        const string code = """
            RWBuffer<float> o;
            globallycoherent RWBuffer<float> rw;
            row_major float4x4 m;
            snorm float4 sn;
            static const float k = 1;
            extern uniform float eu;
            groupshared float gs[4];
            struct S {
              static const float sk = 2;
              nointerpolation float a;
              precise float b;
            };
            cbuffer CB { float4 cv; };
            precise float f(in float x, out float y, inout float z, uniform float w, const float c) { y = 0; return x + z + w + c; }
            float4 g(nointerpolation float4 v : TEXCOORD0, triangle float4 t[3] : TEXCOORD1) : SV_Target { return v + t[0]; }
            [numthreads(1, 1, 1)] void main() { static float s = 0; const float c = 1; precise float p = 2; o[0] = s + c + p + k + m[0][0] + sn.x + eu + cv.x; gs[0] = o[1]; }
            """;

        Assert.Empty(Lines(Analyze(code, fxc)));
    }

    /// <summary>DXC だけが誤りにする修飾子は、DXC でコンパイルする場合だけ報告する。</summary>
    [Theory]
    [InlineData(false, new[] { 1, 2, 3, 4 })]
    [InlineData(true, new int[0])]
    public void DXCだけが誤りにする修飾子はDXCでだけ報告する(bool fxc, int[] expected)
    {
        Assert.Equal(expected, Lines(Analyze(DxcOnly, fxc)));
    }

    /// <summary>unsigned と signed を使用できる型は、コンパイラによって異なる。</summary>
    [Theory]
    [InlineData("unsigned int2 g;", false, false)]
    [InlineData("unsigned min16int3 g;", false, true)]
    [InlineData("unsigned min12int3 g;", true, true)]
    [InlineData("unsigned float2 g;", true, true)]
    [InlineData("signed int g;", true, true)]
    public void 符号の修飾子を使用できない型を報告する(string declaration, bool dxc, bool fxc)
    {
        string code = declaration + "\n[numthreads(1, 1, 1)] void main() { }\n";
        Assert.Equal(dxc, Lines(Analyze(code, fxc: false)).Length > 0);
        Assert.Equal(fxc, Lines(Analyze(code, fxc: true)).Length > 0);
    }

    /// <summary>HL0358 を報告した行。</summary>
    private static int[] Lines(ImmutableArray<Diagnostic> diagnostics)
        => [.. diagnostics.Where(d => d.Id == "HL0358").Select(d => d.Location.LineSpan.Start.Line + 1).Distinct().Order()];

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
