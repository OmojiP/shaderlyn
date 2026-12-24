namespace Shaderlyn.Tests;

/// <summary>補間の修飾子 (HL0395) と、エントリポイントの属性・メッシュシェーダーの出力 (HL0369) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class InterpolationTests
{
    [Theory]
    [InlineData("nointerpolation uint v : V", false, false)]
    [InlineData("uint v : V", false, false)]
    [InlineData("linear uint v : V", true, false)]
    [InlineData("centroid uint v : V", true, true)]
    [InlineData("noperspective int2 v : V", true, true)]
    [InlineData("centroid float v : V", false, false)]
    [InlineData("nointerpolation float4 v : SV_Position", true, true)]
    [InlineData("noperspective float4 v : SV_Position", false, false)]
    public void ピクセルシェーダーの入力を検査する(string parameter, bool dxc, bool fxc)
    {
        string code = $"float4 main({parameter}) : SV_Target {{ return v.x; }}";
        Assert.Equal(dxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0395"));
        Assert.Equal(fxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0395"));
    }

    [Theory]
    [InlineData("centroid uint v : V;", true)]
    [InlineData("nointerpolation uint v : V;", false)]
    public void 頂点シェーダーの出力はDXCだけが検査する(string field, bool dxc)
    {
        string code = $"struct O {{ float4 p : SV_Position; {field} }}; O main() {{ O o; o.p = 0; o.v = 0; return o; }}";
        Assert.Equal(dxc ? 1 : 0, HlslFileAnalysis.Count(code, "vs", fxc: false, "HL0395"));
        Assert.Equal(0, HlslFileAnalysis.Count(code, "vs", fxc: true, "HL0395"));
    }

    [Theory]
    [InlineData("if (k) { SetMeshOutputCounts(3, 1); v[id].p = 0; }", 0)]
    [InlineData("SetMeshOutputCounts(3, 1); v[id].p = 0;", 0)]
    [InlineData("if (k) { SetMeshOutputCounts(3, 1); } v[id].p = 0;", 1)]
    public void 出力の数の指定と書き込みが同じ分岐の中にある場合は報告しない(string body, int expected)
    {
        string code = "struct V { float4 p : SV_Position; }; uint k; [numthreads(3, 1, 1)] [outputtopology(\"triangle\")]"
            + $" void main(uint id : SV_GroupIndex, out vertices V v[3], out indices uint3 t[1]) {{ {body} }}";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ms", fxc: false, "HL0369"));
    }

    [Fact]
    public void ノードの属性をほかのステージに付けると誤り()
        => Assert.Equal(1, HlslFileAnalysis.Count("[numthreads(1, 1, 1)] [nodeid(\"a\")] void main() { }", "cs_6_8", fxc: false, "HL0369"));
}
