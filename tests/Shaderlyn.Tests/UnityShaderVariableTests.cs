using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>Unity が値を設定できない変数と入力 (UN0302〜UN0304)・対応していない機能 (UN0305・HL0394) の検証。期待する結果は、Unity 2022.3・6.3・6.6 のコンパイル結果による。</summary>
public sealed class UnityShaderVariableTests
{
    private const string Texture = "Texture2D _T; Texture2D _U; ";

    [Theory]
    [InlineData("sampler_T", false)]
    [InlineData("sampler__T", false)]
    [InlineData("sampler_t", true)]
    [InlineData("SAMPLER_T", true)]
    [InlineData("samplerT", true)]
    [InlineData("sampler_U", true)]
    [InlineData("g_sam", true)]
    [InlineData("my_linear_clamp", false)]
    [InlineData("LINEAR_REPEAT", false)]
    [InlineData("s_point_mirroronce", false)]
    [InlineData("s_trilinear_repeat", false)]
    [InlineData("s_repeatU_clampV_point", false)]
    [InlineData("s_point_repeatU_clamp", false)]
    [InlineData("s_linear_wrap", true)]
    [InlineData("point_only", true)]
    [InlineData("aniso4_clamp", true)]
    [InlineData("linear_clamp_aniso4", false)]
    [InlineData("linear_clamp_aniso16x", false)]
    [InlineData("linear_clamp_aniso3", true)]
    [InlineData("linear_clamp_anisotropic", true)]
    [InlineData("s_linear_point_clamp", true)]
    [InlineData("s_pointclamp_repeat", true)]
    public void サンプラーの名前を検査する(string name, bool reported)
        => Assert.Equal(reported, Reports("UN0302", Texture + "SamplerState " + name + ";", "return _T.Sample(" + name + ", i.p.xy);"));

    [Theory]
    [InlineData("SamplerState sampler_U;", "return _T.Sample(sampler_U, i.p.xy) + _U.Load(0);", false)]
    [InlineData("SamplerState g;", "return _T.Load(0);", false)]
    [InlineData("SamplerState g[2];", "return _T.Sample(g[1], i.p.xy);", true)]
    [InlineData("sampler g;", "return _T.Sample(g, i.p.xy);", true)]
    [InlineData("sampler sampler_T;", "return _T.Sample(sampler_T, i.p.xy);", false)]
    [InlineData("sampler g;", "return tex2D(g, i.p.xy);", false)]
    [InlineData("SamplerState g; float4 f(Texture2D t, SamplerState s, float2 u) { return t.Sample(s, u); }", "return f(_T, g, i.p.xy);", true)]
    [InlineData("SamplerState g; float4 f(Texture2D t, SamplerState s, float2 u) { return t.Load(0); }", "return f(_T, g, i.p.xy);", false)]
    [InlineData("Texture2D _A[3]; SamplerState sampler_A;", "return _A[1].Sample(sampler_A, i.p.xy);", true)]
    [InlineData("Texture2D _A[3]; SamplerState sampler_A;", "return _A[1].Sample(sampler_A, i.p.xy);", false, "#pragma use_dxc")]
    public void 使用するサンプラーだけを報告する(string declarations, string statement, bool reported, string pragma = "")
        => Assert.Equal(reported, Reports("UN0302", Texture + declarations, statement, pragma: pragma));

    [Fact]
    public void サンプラーは同じステージで使用するテクスチャの名前と照合する()
        => Assert.True(Reports("UN0302", Texture + "SamplerState sampler_T;", "return _T.Load(0);", vertex: "o.p = _U.SampleLevel(sampler_T, p.xy, 0);"));

    [Theory]
    [InlineData("TEXCOORD7", false)]
    [InlineData("TEXCOORD8", true)]
    [InlineData("texcoord2", false)]
    [InlineData("COLOR", false)]
    [InlineData("COLOR1", true)]
    [InlineData("POSITION1", false)]
    [InlineData("POSITION2", true)]
    [InlineData("NORMAL1", true)]
    [InlineData("BLENDWEIGHTS", false)]
    [InlineData("BLENDWEIGHT", true)]
    [InlineData("BLENDINDICES", false)]
    [InlineData("BINORMAL", true)]
    [InlineData("INTERP0", true)]
    [InlineData("SV_VertexID", false)]
    public void 頂点の入力のセマンティクスを検査する(string semantic, bool reported)
        => Assert.Equal(reported, Reports("UN0303", "", "return 1;", input: "float4 x : " + semantic));

    [Theory]
    [InlineData("float4x4 x : TEXCOORD4", false)]
    [InlineData("float4x4 x : TEXCOORD6", true)]
    public void 行列の入力は続きの番号を使用する(string input, bool reported)
        => Assert.Equal(reported, Reports("UN0303", "", "return 1;", input: input));

    [Fact]
    public void Vulkanだけの場合は頂点の入力と構造体を報告しない()
    {
        Assert.False(Reports("UN0303", "", "return 1;", input: "float4 x : FOO", apis: "vulkan"));
        Assert.False(Reports("UN0304", "struct M { float4 a; }; M m;", "return m.a;", apis: "vulkan"));
    }

    [Theory]
    [InlineData("cbuffer C { M m; };", "return m.a;", true)]
    [InlineData("cbuffer C { M m; float4 q; };", "return q;", false)]
    [InlineData("M m;", "return m.a;", true)]
    [InlineData("cbuffer C { M m[4]; };", "return m[2].b;", true)]
    [InlineData("cbuffer UnityInstancing_P { M m[4]; };", "return m[2].b;", false)]
    [InlineData("cbuffer MyUnityInstancing_P { M m; };", "return m.b;", true)]
    [InlineData("static M m;", "return m.a;", false)]
    [InlineData("M m; static M s = m;", "return s.a;", true)]
    [InlineData("M m; static M s = m;", "return 1;", false)]
    [InlineData("M m; static M s = m;", "s.a = 1; return s.a;", false)]
    [InlineData("Texture1D r;", "return r.Load(int2(1, 0));", true)]
    [InlineData("Texture1D r;", "return 1;", false)]
    [InlineData("tbuffer B { float4 q; };", "return q;", true)]
    [InlineData("StructuredBuffer<M> r;", "return r[0].a;", false)]
    public void 値を設定できない変数を報告する(string declarations, string statement, bool reported)
        => Assert.Equal(reported, Reports("UN0304", "struct M { float4 a; float4 b; }; " + declarations, statement));

    [Fact]
    public void ジオメトリシェーダーの変数も検査する()
        => Assert.True(Reports(
            "UN0304",
            "struct V2G { float4 p : SV_POSITION; }; Texture1D r;\n"
            + "[maxvertexcount(3)] void geom(triangle V2G i[3], inout TriangleStream<V2G> s) { V2G o = i[0]; o.p = r.Load(int2(0, 0)); s.Append(o); }",
            "return 1;",
            pragma: "#pragma geometry geom"));

    [Theory]
    [InlineData("2022.3", true)]
    [InlineData("6.3", true)]
    [InlineData("6.4", false)]
    [InlineData("6.6", false)]
    [InlineData(null, false)]
    public void 構造体の変数は確認したバージョンでだけ報告する(string? version, bool reported)
        => Assert.Equal(reported, Reports("UN0304", "struct M { float4 a; }; M m;", "return m.a;", version: version));

    [Theory]
    [InlineData("struct { float4 a; } m;", "return m.a;", true)]
    [InlineData("struct A { float4 a; }; struct B : A { float4 b; }; B m;", "return m.b;", true)]
    [InlineData("cbuffer C { static const float2 v[2] = { float2(0, 1), float2(1, 0) }; float4 q; };", "return q + v[1].xyxy;", false)]
    [InlineData("double d;", "return (float)d;", true)]
    [InlineData("double d; float4 q;", "return q;", false)]
    [InlineData("Texture2D t : register(t0, space1);", "return t.Load(0);", true)]
    [InlineData("Texture2D t : register(t0, space0);", "return t.Load(0);", false)]
    [InlineData("cbuffer C : register(b0, space1) { float4 c; };", "return c;", true)]
    public void DXCでコンパイルする場合の変数を検査する(string declarations, string statement, bool reported)
        => Assert.Equal(reported, Reports("UN0304", declarations, statement, pragma: "#pragma use_dxc"));

    [Theory]
    [InlineData("S i2 : FOO", true)]
    [InlineData("S i2 : TEXCOORD", false)]
    [InlineData("in out float4 x : FOO", true)]
    public void 構造体と入出力の仮引数のセマンティクスを検査する(string input, bool reported)
        => Assert.Equal(reported, Reports("UN0303", "struct S { float2 a; float2 b; };", "return 1;", input: input));

    [Theory]
    [InlineData("", "return WaveActiveSum(i.p.x);", "", true)]
    [InlineData("", "return WaveActiveSum(i.p.x);", "WaveBasic", false)]
    [InlineData("", "return QuadReadAcrossX(i.p);", "QuadShuffle", false)]
    [InlineData("float f(float a) { return WaveActiveSum(a); }", "return 1;", "", false)]
    [InlineData("", "if (false) return WaveActiveSum(i.p.x); return 1;", "", false)]
    [InlineData("", "return IsHelperLane();", "", true)]
    [InlineData("", "return isnormal(i.p.x);", "", true)]
    [InlineData("bool isnormal(float a) { return a > 0; }", "return isnormal(i.p.x);", "", false)]
    [InlineData("int4x4 m;", "return 1;", "", true)]
    [InlineData("row_major int4x4 m;", "return 1;", "", false)]
    [InlineData("int1x4 m;", "return 1;", "", false)]
    [InlineData("static int4x4 m;", "return 1;", "", false)]
    [InlineData("struct S { int2x2 m; }; StructuredBuffer<S> b;", "return 1;", "", true)]
    [InlineData("StructuredBuffer<float4> b;", "uint s; float4 r = b.Load(0, s); return r + s;", "", true)]
    [InlineData("Texture2D b;", "uint s; float4 r = b.Load(0, 0, s); return r + s;", "", false)]
    [InlineData("cbuffer C { float4 a : packoffset(c1); float4 b : packoffset(c0); };", "return 1;", "", true)]
    [InlineData("cbuffer C { float4 a : packoffset(c0); float4 b : packoffset(c1); };", "return 1;", "", false)]
    [InlineData("struct S { Texture2D t; float4 c; }; S s;", "return 1;", "", true)]
    [InlineData("struct S { Texture2D t; }; S s;", "return 1;", "", false)]
    [InlineData("sampler s;", "return tex2D(s, i.p.xy);", "", true)]
    [InlineData("sampler2D s;", "return tex2D(s, i.p.xy);", "", false)]
    public void DXCが対応していない機能を報告する(string declarations, string statement, string require, bool reported)
        => Assert.Equal(reported, Reports("UN0305", declarations, statement, pragma: "#pragma use_dxc\n" + (require.Length > 0 ? "#pragma require " + require : "")));

    [Theory]
    [InlineData("return dot2add((half2)i.p.xy, (half2)i.p.zw, 1);", "6.3", true)]
    [InlineData("return dot2add((half2)i.p.xy, (half2)i.p.zw, 1);", "6.6", false)]
    [InlineData("return dot2add((half2)i.p.xy, (half2)i.p.zw, 1);", null, false)]
    [InlineData("return QuadAny(i.p.x > 1);", "2022.3", true)]
    [InlineData("return QuadAny(i.p.x > 1);", "6.6", false)]
    [InlineData("return GetRenderTargetSampleCount();", null, true)]
    public void 対応していない機能はバージョンで変わる(string statement, string? version, bool reported)
        => Assert.Equal(reported, Reports("UN0305", "", statement, pragma: "#pragma use_dxc\n#pragma require WaveBasic", version: version));

    [Theory]
    [InlineData("", "return vk::ReadClock(1);", "#pragma use_dxc", "dx12", true)]
    [InlineData("", "return vk::ReadClock(1);", "#pragma use_dxc", "vulkan", false)]
    [InlineData("", "return vk::ReadClock(1);", "", "vulkan", true)]
    [InlineData("uint g() { return vk::DeviceScope; }", "return 1;", "#pragma use_dxc", "dx12", true)]
    [InlineData("", "uint k = 0;\n#ifdef SHADER_API_VULKAN\nk = vk::DeviceScope;\n#endif\nreturn k;", "#pragma use_dxc", "dx11,dx12,vulkan", false)]
    public void vkの名前空間はDXCのVulkanでだけ使用できる(string declarations, string statement, string pragma, string apis, bool reported)
        => Assert.Equal(reported, Reports("UN0305", declarations, statement, pragma: pragma, apis: apis));

    [Theory]
    [InlineData("return (float)((double)i.p.x * 2);", "dx11,dx12,vulkan", true)]
    [InlineData("return (float)((double)i.p.x * 2);", "dx11,dx12", false)]
    [InlineData("double d = (double)i.p.x; return i.p;", "dx11,dx12,vulkan", false)]
    public void FXCのVulkanではdoubleの計算を報告する(string statement, string apis, bool reported)
        => Assert.Equal(reported, Reports("UN0305", "", statement, pragma: "#pragma target 5.0", apis: apis));

    [Theory]
    [InlineData("", true)]
    [InlineData("#pragma target 4.0", true)]
    [InlineData("#pragma target 4.5", false)]
    [InlineData("#pragma require geometry", true)]
    [InlineData("#pragma require compute", false)]
    [InlineData("#pragma multi_compile _ A\n#pragma target 5.0 A", true)]
    [InlineData("#pragma multi_compile A\n#pragma target 5.0 A", false)]
    [InlineData("#pragma use_dxc", false)]
    public void FXCのシェーダーモデルをpragmaから求める(string pragma, bool reported)
        => Assert.Equal(reported, Reports("HL0394", Texture + "SamplerState sampler_T;", "return _T.GatherGreen(sampler_T, i.p.xy);", pragma: pragma));

    [Theory]
    [InlineData("return pack_u8((uint4)i.p);", "", true)]
    [InlineData("return pack_u8((uint4)i.p);", "WaveMultiPrefix", true)]
    [InlineData("return pack_u8((uint4)i.p);", "Int64BufferAtomics", false)]
    [InlineData("return WaveMatch(i.p.x);", "WaveBasic", true)]
    [InlineData("return WaveMatch(i.p.x);", "WaveMultiPrefix", false)]
    public void DXCのシェーダーモデルをrequireから求める(string statement, string require, bool reported)
        => Assert.Equal(reported, Reports("HL0394", "", statement, pragma: "#pragma use_dxc\n#pragma target 5.0\n" + (require.Length > 0 ? "#pragma require " + require : "")));

    [Theory]
    [InlineData("uint v : SV_ViewID", "", true)]
    [InlineData("uint v : SV_ViewID", "Barycentrics", false)]
    [InlineData("uint v : SV_InstanceID", "", false)]
    public void システム値が必要とするシェーダーモデルを検査する(string input, string require, bool reported)
        => Assert.Equal(reported, Reports("HL0394", "", "return 1;", input: input, pragma: "#pragma use_dxc\n" + (require.Length > 0 ? "#pragma require " + require : "")));

    [Theory]
    [InlineData("Buffer", "2022.3", false)]
    [InlineData("Buffer", "6.3", false)]
    [InlineData("Buffer", "6.6", true)]
    [InlineData("Texture2D", "6.3", true)]
    public void バッファの要素の構造体はバージョンで変わる(string resource, string version, bool reported)
        => Assert.Equal(reported, Reports("HL0367", "struct E { float2 a; }; " + resource + "<E> _B;", "return _B[0].a.xyxy;", pragma: "#pragma use_dxc", version: version));

    private static bool Reports(
        string id, string declarations, string statement, string input = "", string vertex = "o.p = p;", string pragma = "", string apis = "dx11,dx12,vulkan", string? version = "6.3")
    {
        string source = $$"""
            Shader "Test"
            {
                SubShader
                {
                    Pass
                    {
                        HLSLPROGRAM
                        #pragma vertex vert
                        #pragma fragment frag
                        {{pragma}}
                        {{declarations}}
                        struct V2F { float4 p : SV_POSITION; };
                        V2F vert(float4 p : POSITION{{(input.Length > 0 ? ", " + input : "")}}) { V2F o; {{vertex}} return o; }
                        float4 frag(V2F i) : SV_Target { {{statement}} }
                        ENDHLSL
                    }
                }
            }
            """;
        UnityOptions options = new()
        {
            EditorVersion = version,
            GraphicsApis = [.. apis.Split(',').Select(name => UnityGraphicsApis.TryParse(name, out UnityGraphicsApi api) ? api : throw new ArgumentException(name))],
        };
        SourceText text = SourceText.From(source, Path.Combine("Assets", "Test.shader"));
        ShaderCompilation compilation = UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), new SemanticsOptions(), options);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        return diagnostics.Any(d => d.Id == id);
    }
}
