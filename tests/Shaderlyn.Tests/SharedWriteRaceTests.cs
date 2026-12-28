namespace Shaderlyn.Tests;

/// <summary>すべてのスレッドによる同じ位置への書き込み (HL0416) の検証。</summary>
/// <remarks>期待値は、FXC 10.1 の X3694・X3695 の有無。</remarks>
public sealed class SharedWriteRaceTests
{
    [Theory]
    [InlineData("b[0] = id.x;", 1)]
    [InlineData("b[0] = 1;", 0)]
    [InlineData("b[0] = cf;", 0)]
    [InlineData("b[gid.x] = id.x;", 1)]
    [InlineData("b[c + gid.x] = id.x;", 1)]
    [InlineData("b[id.x] = id.y;", 0)]
    [InlineData("b[gid.x * 8 + tid.x] = id.x;", 0)]
    [InlineData("b[0]++;", 1)]
    [InlineData("b[0] = b[0] + 1;", 1)]
    [InlineData("t[gid.xy] = float4(id, 1);", 1)]
    [InlineData("g = id.x;", 1)]
    [InlineData("g = gid.x;", 0)]
    [InlineData("g += 1;", 1)]
    [InlineData("ga[gx] = id.x;", 0)]
    [InlineData("ga[c] = id.x;", 1)]
    [InlineData("InterlockedAdd(gi, 1);", 0)]
    public void 位置と値から判定する(string body, int expected) => Check(body, expected);

    [Theory]
    [InlineData("if (gx == 0) b[0] = id.x;", 0)]
    [InlineData("if (c == 0) b[0] = id.x;", 1)]
    [InlineData("if (c == 0) { if (gx == 1) b[0] = id.x; }", 0)]
    [InlineData("if (gx != 0) return; b[0] = id.x;", 0)]
    [InlineData("if (c != 0) return; b[0] = id.x;", 1)]
    [InlineData("for (uint i = 0; i < 4; i++) b[0] = id.x;", 0)]
    [InlineData("if (false) b[0] = id.x;", 0)]
    [InlineData("switch (c) { case 0: b[0] = id.x; break; }", 1)]
    [InlineData("switch (c) { case 0: if (gx == 1) break; b[0] = id.x; break; }", 0)]
    [InlineData("F(id.x, 3);", 0)]
    [InlineData("F(3, id.x);", 1)]
    [InlineData("if (gx == 0) F(3, id.x);", 0)]
    public void 実行する経路から判定する(string body, int expected) => Check(body, expected);

    [Theory]
    [InlineData("float v = id.x * 2; b[0] = v;", 1)]
    [InlineData("float v = id.x; v = 0; b[0] = v;", 0)]
    [InlineData("float v = 0; for (uint i = 0; i < 4; i++) v += id.x; b[0] = v;", 1)]
    [InlineData("b[0] = float2(id.x, 1).y;", 0)]
    [InlineData("b[0] = id.x - id.x;", 0)]
    [InlineData("ga[gx] = 1; GroupMemoryBarrierWithGroupSync(); float s = 0; for (uint i = 0; i < 64; i++) s += ga[i]; b[gid.x] = s;", 0)]
    public void 変数の値をたどる(string body, int expected) => Check(body, expected);

    [Fact]
    public void スレッドが1つの場合とDXCでは報告しない()
    {
        Assert.Equal(0, HlslFileAnalysis.Count(Code("b[0] = id.x;", "1, 1, 1"), "cs", fxc: true, "HL0416"));
        Assert.Equal(0, HlslFileAnalysis.Count(Code("b[0] = id.x;", "8, 8, 1"), "cs", fxc: false, "HL0416"));
    }

    private static void Check(string body, int expected) => Assert.Equal(expected, HlslFileAnalysis.Count(Code(body, "8, 8, 1"), "cs", fxc: true, "HL0416"));

    private static string Code(string body, string threads) => $$"""
        groupshared float g; groupshared float ga[64]; groupshared uint gi;
        RWStructuredBuffer<float> b; RWTexture2D<float4> t; cbuffer C { uint c; float cf; };
        void F(uint i, uint v) { b[i] = v; }
        [numthreads({{threads}})]
        void main(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID, uint gx : SV_GroupIndex) { {{body}} }
        """;
}
