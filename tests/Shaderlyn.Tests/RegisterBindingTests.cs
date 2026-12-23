using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>register の指定 (HL0359) と packoffset の指定 (HL0360) の検証。</summary>
/// <remarks>報告する例は DXC 1.10.2611 と FXC 10.1 が誤りにすることを、報告しない例は誤りにしないことを、1 行ずつ確認したもの。</remarks>
public sealed class RegisterBindingTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>どちらのコンパイラも、どのターゲットでも誤りにする宣言を並べたコード。1 から 14 行目が register、15 から 23 行目が packoffset。</summary>
    private const string Rejected = """
        SamplerState s0 : register(c1);
        Texture2D t0 : register(u1);
        Buffer<float4> b0 : register(s1);
        RWBuffer<float4> u0 : register(t1);
        StructuredBuffer<float4> sb0 : register(u2);
        cbuffer CB1 : register(t3) { float c1; }
        tbuffer TB1 : register(b3) { float c2; }
        cbuffer CB2 : register(ps, b4) { float c3; }
        SamplerState s1 : register(s2) : register(s3);
        Texture2D t1 : register(f1);
        Texture2D t2 : register(t0, splice);
        Texture2D t3 : register();
        SamplerState s2 : register(ps, 3);
        Texture2D t4 : register(t5, spacez);
        cbuffer PA { float4 a0 : packoffset(c0.y); }
        cbuffer PB { float2 a1 : packoffset(c1.w); }
        cbuffer PC { float a2[2] : packoffset(c2.y); }
        cbuffer PD { float2x2 a3 : packoffset(c4.z); }
        cbuffer PE { float4 a4 : packoffset(t5); }
        cbuffer PF { float4 a5 : packoffset(c6.xy); }
        cbuffer PG { float4 a6 : packoffset(c4.1); }
        float4 g0 : packoffset(c0);
        struct PS0 { float4 f : packoffset(c0); };
        [numthreads(1, 1, 1)] void main() { }
        """;

    /// <summary>DXC が誤りにし、FXC のシェーダーモデル 5.1 が誤りにしない宣言を並べたコード。</summary>
    private const string DxcOnly = """
        float4 n0 : register(t1);
        float4 n1 : register(space1);
        Texture2D t0 : register(t4294967296);
        Texture2D t1 : register(t[-1]);
        float4 n2 : register(c1) : register(ps, c2);
        float4 n3 : register(f1);
        cbuffer PO { float4 o0 : packoffset(c0); float2 o1 : packoffset(c0.z); }
        [numthreads(1, 1, 1)] void main() { }
        """;

    /// <summary>FXC のシェーダーモデル 5.1 が誤りにし、DXC が誤りにしない宣言を並べたコード。</summary>
    private const string FxcOnly = """
        SamplerState s0 : register(t1);
        Texture2D t0 : register(s1);
        cbuffer CB : register(space1) { float a; }
        float4 g : register(ps_6_0, c1);
        cbuffer PM { float4 m0 : packoffset(c0); float m1; }
        [numthreads(1, 1, 1)] void main() { }
        """;

    /// <summary>どちらのコンパイラも誤りにする register と packoffset を報告する。</summary>
    [Theory]
    [InlineData("cs_6_0")]
    [InlineData("cs_5_0")]
    [InlineData("cs_5_1")]
    public void 誤ったregisterとpackoffsetを報告する(string target)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(Rejected, target);

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14], Lines(diagnostics, "HL0359"));
        Assert.Equal([15, 16, 17, 18, 19, 20, 21, 22, 23], Lines(diagnostics, "HL0360"));
    }

    /// <summary>片方のコンパイラだけが誤りにするものは、そのコンパイラでコンパイルする場合だけ報告する。</summary>
    [Theory]
    [InlineData("cs_6_0", new[] { 1, 2, 3, 4, 5, 6, 7 }, new int[0])]
    [InlineData("cs_5_1", new int[0], new[] { 1, 2, 3, 4, 5 })]
    [InlineData("cs_5_0", new[] { 2 }, new[] { 3, 4, 5 })]
    public void 片方のコンパイラだけが誤りにするものはそのコンパイラでだけ報告する(string target, int[] dxcOnly, int[] fxcOnly)
    {
        Assert.Equal(dxcOnly, Lines(Analyze(DxcOnly, target), "HL0359", "HL0360"));
        Assert.Equal(fxcOnly, Lines(Analyze(FxcOnly, target), "HL0359", "HL0360"));
    }

    /// <summary>DXC と FXC が受け付ける register と packoffset は報告しない。</summary>
    [Theory]
    [InlineData("cs_6_0")]
    [InlineData("cs_5_0")]
    [InlineData("cs_5_1")]
    public void 正しいregisterとpackoffsetは報告しない(string target)
    {
        const string code = """
            Texture2D t0 : register(t0);
            Texture2D t1 : register(T1);
            Texture2D t2 : register(ps, t2);
            Texture2D t3[4] : register(t3);
            SamplerState s0 : register(s0);
            SamplerState s1 : register(ps_5_0, s1);
            RWBuffer<float> u0 : register(u0);
            cbuffer CB : register(b0) { float4 c : packoffset(c0); float d : packoffset(c1.w); float3 e : packoffset(c2.y); float4 f : packoffset(c3.r); }
            float4 g : register(c1) : register(b1);
            float4 h : register(vs, c2) : register(ps, c3);
            float4 k : register(c4) : register(c4);
            struct S { float a; };
            S st : register(c5);
            float4 v : register(i1);
            static float4 w = 0;
            [numthreads(1, 1, 1)] void main() { u0[0] = t0.Load(int3(0, 0, 0)).x + t1.Load(int3(0, 0, 0)).x + t2.Load(int3(0, 0, 0)).x + t3[0].Load(int3(0, 0, 0)).x + t0.SampleLevel(s0, 0, 0).x + t0.SampleLevel(s1, 0, 0).x + c.x + d + e.x + f.x + g.x + h.x + k.x + st.a + v.x + w.x; }
            """;

        Assert.Empty(Lines(Analyze(code, target), "HL0359", "HL0360", "CF0001"));
    }

    /// <summary>括弧を伴う注釈は register・packoffset・read・write だけで、名前は小文字だけを受け付ける (DXC と FXC の構文の誤り)。</summary>
    [Theory]
    [InlineData("RWStructuredBuffer<float4> g : registers(u3);")]
    [InlineData("Texture2D g : REGISTER(t0);")]
    [InlineData("float4 g : FOO(c0);")]
    [InlineData("Texture2D g : register;")]
    [InlineData("cbuffer CB { float4 a : packoffset; }")]
    public void 括弧の誤った注釈を構文の誤りとして報告する(string declaration)
    {
        Assert.Equal([1], Lines(Analyze($"{declaration}\n[numthreads(1, 1, 1)] void main() {{ }}", "cs_6_0"), "CF0001"));
    }

    /// <summary>レイトレーシングのペイロードのアクセス修飾子 (read・write) の括弧は報告しない。</summary>
    [Fact]
    public void ペイロードのアクセス修飾子は報告しない()
    {
        const string code = """
            struct [raypayload] Payload
            {
                float4 color : read(caller) : write(closesthit, miss);
            };
            [numthreads(1, 1, 1)] void main() { }
            """;

        Assert.Empty(Lines(Analyze(code, "cs_6_6"), "CF0001"));
    }

    /// <summary>指定した規則を報告した行。</summary>
    private static int[] Lines(ImmutableArray<Diagnostic> diagnostics, params string[] ids)
        => [.. diagnostics.Where(d => ids.Contains(d.Id)).Select(d => d.Location.LineSpan.Start.Line + 1).Distinct().Order()];

    /// <summary>汎用の HLSL 環境で、コンピュートシェーダーの main をエントリポイントにして解析する。シェーダーモデル 6 は DXC、5 は FXC でコンパイルする。</summary>
    private ImmutableArray<Diagnostic> Analyze(string code, string targetName)
    {
        Assert.True(HlslShaderTarget.TryParse(targetName, out HlslShaderTarget? target));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with
        {
            Target = target,
            EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry")],
        };

        HlslEnvironmentOptions options = new() { Compiler = target!.Value.Major >= 6 ? HlslCompiler.Dxc : HlslCompiler.Fxc };
        ShaderCompilation compilation = ShaderCompilation.Create(text, [unit], text, new HlslEnvironment(options), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        return diagnostics;
    }
}
