namespace Shaderlyn.Tests;

/// <summary>システム値の型 (CF0302)、入出力の決まり (HL0369)、代入していない出力 (HL0390) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class EntryPointValueTests
{
    private const string Varyings = "struct V { float4 p : SV_Position; float2 uv : TEXCOORD0; }; ";
    private const string Hull = "struct C { float3 p : POSITION; }; [domain(\"tri\")] [partitioning(\"integer\")] [outputtopology(\"triangle_cw\")] [outputcontrolpoints(3)] [patchconstantfunc(\"K\")] C main(InputPatch<C, 3> i, uint id : SV_OutputControlPointID) { return i[id]; } ";

    [Theory]
    [InlineData("vs", "float4 main(uint id : SV_VertexID) : SV_Position { return id; }", 0, 0)]
    [InlineData("vs", "float4 main(int id : SV_VertexID) : SV_Position { return id; }", 1, 1)]
    [InlineData("vs", "float4 main(bool id : SV_VertexID) : SV_Position { return id; }", 1, 0)]
    [InlineData("vs", "float3 main() : SV_Position { return 0; }", 1, 1)]
    [InlineData("ps", "void main(out float2 d : SV_Depth) { d = 0; }", 1, 1)]
    [InlineData("ps", "float4 main(int f : SV_IsFrontFace) : SV_Target { return f; }", 0, 1)]
    [InlineData("cs", "RWBuffer<float> O; [numthreads(1, 1, 1)] void main(float id : SV_GroupIndex) { O[0] = id; }", 1, 1)]
    [InlineData("cs", "RWBuffer<float> O; [numthreads(1, 1, 1)] void main(float id : SV_GroupIndex) { O[0] = 1; }", 0, 1)]
    public void 使用できない型のシステム値を報告する(string stage, string code, int dxc, int fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, stage, fxc: false, "CF0302"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, stage, fxc: true, "CF0302"));
    }

    [Theory]
    [InlineData("ps", "float4 main() : TEXCOORD0 { return 0; }", 1, 1)]
    [InlineData("ps", "float4 main() : SV_Target7 { return 0; }", 0, 0)]
    [InlineData("ps", "float4 main() : SV_Target8 { return 0; }", 1, 1)]
    [InlineData("ps", "float4 main(double d : TEXCOORD0) : SV_Target { return (float)d; }", 1, 1)]
    [InlineData("ps", "void main(float4 p : SV_Position, out float d : SV_DepthGreaterEqual) { d = p.z; }", 1, 1)]
    [InlineData("ps", "void main(linear noperspective centroid float4 p : SV_Position, out float d : SV_DepthGreaterEqual) { d = p.z; }", 0, 0)]
    [InlineData("hs", Hull + "struct K0 { float e[3] : SV_TessFactor; float i : SV_InsideTessFactor; }; K0 K() { K0 o; o.e[0] = o.e[1] = o.e[2] = 1; o.i = 1; return o; }", 0, 0)]
    [InlineData("hs", Hull + "struct K0 { float e[4] : SV_TessFactor; float i : SV_InsideTessFactor; }; K0 K() { K0 o; o.e[0] = o.e[1] = o.e[2] = o.e[3] = 1; o.i = 1; return o; }", 1, 1)]
    [InlineData("hs", Hull + "struct K0 { float e[3] : SV_TessFactor; }; K0 K() { K0 o; o.e[0] = o.e[1] = o.e[2] = 1; return o; }", 1, 1)]
    public void ステージの決まりに合わない入出力を報告する(string stage, string code, int dxc, int fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, stage, fxc: false, "HL0369"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, stage, fxc: true, "HL0369"));
    }

    [Theory]
    [InlineData("vs", Varyings + "V main() { V o; o.uv = 0; return o; }", 1, 1)]
    [InlineData("vs", Varyings + "V main() { V o; o.p.xyz = 0; o.uv = 0; return o; }", 1, 1)]
    [InlineData("vs", Varyings + "V main() { V o; o.p = 0; return o; }", 0, 0)]
    [InlineData("vs", Varyings + "V main() { V o = (V)0; return o; }", 0, 0)]
    [InlineData("vs", Varyings + "V main(float a : A) { V o; o.uv = 0; if (a > 0) o.p = 0; return o; }", 0, 0)]
    [InlineData("vs", Varyings + "V main() { V o; o.uv = 0; if (false) o.p = 0; return o; }", 1, 1)]
    [InlineData("ps", "void main(out float d : SV_Depth) { }", 1, 1)]
    [InlineData("ps", "void main(out float d : SV_DepthGreaterEqual) { }", 1, 0)]
    public void 値を代入していないシステム値の出力を報告する(string stage, string code, int dxc, int fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, stage, fxc: false, "HL0390"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, stage, fxc: true, "HL0390"));
    }

    [Theory]
    [InlineData("vs", "return R[0];", 1)]
    [InlineData("vs", "float x = R[0]; return 0;", 0)]
    [InlineData("vs", "R[0] = 1; return 0;", 1)]
    [InlineData("ps", "return R[0];", 0)]
    public void ピクセルシェーダー以外でのROVの読み取りを報告する(string stage, string body, int expected)
    {
        string code = "RasterizerOrderedBuffer<float> R : register(u1); float4 main() : " + (stage == "ps" ? "SV_Target" : "SV_Position") + " { " + body + " }";

        Assert.Equal(expected, HlslFileAnalysis.Count(code, stage, fxc: false, "HL0356"));
    }
}
