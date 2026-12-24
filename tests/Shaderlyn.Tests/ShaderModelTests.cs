namespace Shaderlyn.Tests;

/// <summary>シェーダーモデルが対応していない機能 (HL0394) と、FXC が宣言しない関数と型 (HL0003)、微分の条件 (HL0356) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class ShaderModelTests
{
    private const string Globals = """
        RWByteAddressBuffer A; RWStructuredBuffer<uint64_t> Q; uint k; float x; Texture2D T; SamplerState S; SamplerComparisonState C; static const bool Off = false;
        struct P { uint a; uint b; };
        uint Ignore(uint v) { return 1; } uint Use(uint v) { return v + 1; } void Write(uint v) { A.Store(4, v); } uint Select(uint v, bool b) { return b ? v : 0; }
        [numthreads(8, 8, 1)] void main(uint3 id : SV_DispatchThreadID) {
        """;

    /// <summary>命令で判定する関数は、結果を出力に使用する場合だけ誤りになる。</summary>
    [Theory]
    [InlineData("A.Store(0, @);", true)]
    [InlineData("A.Store(0, Use(@));", true)]
    [InlineData("Write(@);", true)]
    [InlineData("A.Store(0, Select(@, true));", true)]
    [InlineData("P p; p.a = @; p.b = 1; A.Store(0, p.a);", true)]
    [InlineData("uint v = 0; v += @; A.Store(0, v);", true)]
    [InlineData("uint v = @; if (k) v = 1; A.Store(0, v);", true)]
    [InlineData("switch (@) { case 1: A.Store(0, 1); break; }", true)]
    [InlineData("if (k) return; A.Store(0, @);", true)]
    [InlineData("A.Store(0, asuint(T.SampleLevel(S, @, 0).x));", true)]
    [InlineData("uint v = @;", false)]
    [InlineData("uint v = @; uint w = v;", false)]
    [InlineData("uint v = @; v = 1; A.Store(0, v);", false)]
    [InlineData("A.Store(0, Ignore(@));", false)]
    [InlineData("A.Store(0, Select(@, false));", false)]
    [InlineData("P p; p.a = @; p.b = 1; A.Store(0, p.b);", false)]
    [InlineData("uint2 v = uint2(@, 1); A.Store(0, v.y);", false)]
    [InlineData("A.Store(0, @ * 0);", false)]
    [InlineData("uint v = @; A.Store(0, v - v);", false)]
    [InlineData("A.Store(0, (@, 1));", false)]
    [InlineData("if (Off) A.Store(0, @);", false)]
    [InlineData("return; A.Store(0, @);", false)]
    [InlineData("if (true) return; A.Store(0, @);", false)]
    [InlineData("for (int i = 0; i < 0; i++) A.Store(0, @);", false)]
    [InlineData("if (@ > 1) { }", false)]
    public void 使用する結果だけを報告する(string statement, bool reported)
    {
        string code = Globals + statement.Replace("@", "pack_u8(uint4(k, k, k, k))", StringComparison.Ordinal) + " }";
        Assert.Equal(reported ? 1 : 0, HlslFileAnalysis.Count(code, "cs_6_5", fxc: false, "HL0394"));
        Assert.Equal(0, HlslFileAnalysis.Count(code, "cs_6_6", fxc: false, "HL0394"));
    }

    [Theory]
    [InlineData("Barrier(1, 1);", "cs_6_7", "cs_6_8")]
    [InlineData("if (false) Barrier(1, 1);", "cs_6_7", "cs_6_8")]
    [InlineData("DebugBreak();", "cs_6_9", "cs_6_10")]
    [InlineData("uint4 v = WaveMatch(k);", "cs_6_4", "cs_6_5")]
    [InlineData("InterlockedAdd(Q[0], 1);", "cs_6_5", "cs_6_6")]
    [InlineData("A.Store(0, asuint(T.SampleCmpLevel(C, x, x, 1)));", "cs_6_6", "cs_6_7")]
    [InlineData("A.Store(0, asuint(ddx(x * id.x)));", "cs_6_5", "cs_6_6")]
    [InlineData("ByteAddressBuffer b = ResourceDescriptorHeap[0]; A.Store(0, b.Load(0));", "cs_6_5", "cs_6_6")]
    public void 必要なシェーダーモデルより古い場合に報告する(string statement, string older, string supported)
    {
        Assert.Equal(1, HlslFileAnalysis.Count(Globals + statement + " }", older, fxc: false, "HL0394"));
        Assert.Equal(0, HlslFileAnalysis.Count(Globals + statement + " }", supported, fxc: false, "HL0394"));
    }

    [Theory]
    [InlineData("struct M { void f() { Barrier(1, 1); } }; [numthreads(1, 1, 1)] void main() { M m; m.f(); }", 1)]
    [InlineData("template<typename V> void f(V v) { Barrier(1, 1); } [numthreads(1, 1, 1)] void main() { f<uint>(1); }", 1)]
    [InlineData("void f() { Barrier(1, 1); } [numthreads(1, 1, 1)] void main() { }", 0)]
    [InlineData("void Barrier(uint a, uint b) { } [numthreads(1, 1, 1)] void main() { Barrier(1, 1); }", 0)]
    public void 到達する関数を検査する(string code, int count) => Assert.Equal(count, HlslFileAnalysis.Count(code, "cs_6_7", fxc: false, "HL0394"));

    [Theory]
    [InlineData("r = T.Gather(S, uv);", "ps_4_0", "ps_4_1")]
    [InlineData("r = T.GatherRed(S, uv);", "ps_4_1", "ps_5_0")]
    [InlineData("r = ddx_fine(uv.x);", "ps_4_1", "ps_5_0")]
    [InlineData("double d = uv.x; d *= 2; r = (float)d;", "ps_4_1", "ps_5_0")]
    [InlineData("W[uint2(0, 0)] = 1;", "ps_4_1", "ps_5_0")]
    [InlineData("r = T[NonUniformResourceIndex(0)].x;", "ps_5_0", "ps_5_1")]
    public void FXCの古いシェーダーモデルを検査する(string statement, string older, string supported)
    {
        string code = $"Texture2D T; SamplerState S; RWTexture2D<float4> W; float4 main(float2 uv : TEXCOORD0) : SV_Target {{ float4 r = 0; {statement} return r; }}";
        Assert.True(HlslFileAnalysis.Count(code, older, fxc: true, "HL0394") > 0);
        Assert.Equal(0, HlslFileAnalysis.Count(code, supported, fxc: true, "HL0394"));
    }

    /// <summary>FXC は、呼び出さない関数の中でも、宣言しない名前を誤りにする。</summary>
    [Theory]
    [InlineData("void f() { WaveActiveSum(1); }", 1)]
    [InlineData("float f(bool b) { return select(b, 1.0, 2.0); }", 1)]
    [InlineData("float select(bool b, float p, float q) { return b ? p : q; } float f(bool b) { return select(b, 1.0, 2.0); }", 0)]
    [InlineData("FeedbackTexture2D<0> F;", 1)]
    [InlineData("struct Z { uint a; }; ConstantBuffer<Z> B;", 1)]
    [InlineData("struct NodeOutput { uint a; }; NodeOutput f() { return (NodeOutput)0; }", 0)]
    public void FXCが宣言しない関数と型を報告する(string code, int count)
    {
        code += " float4 main() : SV_Target { return 0; }";
        Assert.Equal(count, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0003"));
        Assert.Equal(0, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0003"));
    }

    [Theory]
    [InlineData("1, 1, 1", true)]
    [InlineData("2, 1, 1", true)]
    [InlineData("4, 1, 2", true)]
    [InlineData("4, 3, 1", true)]
    [InlineData("4, 1, 1", false)]
    [InlineData("2, 2, 2", false)]
    [InlineData("8, 8, 1", false)]
    public void 微分に必要なスレッド数を検査する(string threads, bool reported)
        => Assert.Equal(
            reported ? 1 : 0,
            HlslFileAnalysis.Count($"RWByteAddressBuffer A; float x; [numthreads({threads})] void main(uint3 i : SV_DispatchThreadID) {{ A.Store(0, asuint(ddx(x * i.x))); }}", "cs_6_6", fxc: false, "HL0356"));

    /// <summary>FXC は、入力に依存しない値の微分を 0 に置き換える。</summary>
    [Theory]
    [InlineData("x", false)]
    [InlineData("x * 2", false)]
    [InlineData("s", false)]
    [InlineData("u", false)]
    [InlineData("x * i", true)]
    [InlineData("v", true)]
    [InlineData("w", true)]
    public void 入力に依存する値の微分だけを報告する(string argument, bool reported)
        => Assert.Equal(
            reported ? 1 : 0,
            HlslFileAnalysis.Count($"float x; static float s = 1; static float w; float4 main(uint i : SV_VertexID) : SV_Position {{ float u = x; float v = i; w = i; return ddx({argument}); }}", "vs", fxc: true, "HL0356"));

    [Theory]
    [InlineData("SV_Barycentrics", "float3", "ps_6_0", "ps_6_1")]
    [InlineData("SV_ViewID", "uint", "vs_6_0", "vs_6_1")]
    [InlineData("SV_ShadingRate", "uint", "ps_6_3", "ps_6_4")]
    [InlineData("SV_StartInstanceLocation", "uint", "vs_6_7", "vs_6_8")]
    public void セマンティクスが必要とするシェーダーモデルを検査する(string semantic, string type, string older, string supported)
    {
        string code = $"struct I {{ {type} a : {semantic}; }}; float4 main(I i) : {(older.StartsWith("ps", StringComparison.Ordinal) ? "SV_Target" : "SV_Position")} {{ return i.a.x; }}";
        Assert.Equal(1, HlslFileAnalysis.Count(code, older, fxc: false, "CF0302"));
        Assert.Equal(0, HlslFileAnalysis.Count(code, supported, fxc: false, "CF0302"));
    }
}
