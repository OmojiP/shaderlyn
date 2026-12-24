namespace Shaderlyn.Tests;

/// <summary>定数バッファの大きさの上限 (HL0380) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class ConstantBufferSizeTests
{
    [Theory]
    [InlineData("cbuffer C{float4 a[4096];};", "return a[i];", false, false)]
    [InlineData("cbuffer C{float4 a[4097];};", "return a[i];", true, true)]
    [InlineData("cbuffer C{float4 a[4097];};", "return 0;", false, true)]
    [InlineData("cbuffer C{float4 a[4097];};", "float4 q=a[i];return 0;", false, true)]
    [InlineData("cbuffer C{float4 a[4097];};", "float4 q=a[i];return q;", true, true)]
    [InlineData("cbuffer C{float4 a[4097];};", "return a[i]*0;", false, true)]
    [InlineData("cbuffer C{float4 a[4097];};", "if(false)return a[0];return 0;", false, true)]
    [InlineData("cbuffer C{float4 a[4096];float b;};", "return a[i];", true, false)]
    [InlineData("cbuffer C{float a[4096];float3 b;};", "return a[i];", false, false)]
    [InlineData("cbuffer C{float a[4096];float4 b;};", "return a[i];", true, false)]
    [InlineData("cbuffer C{float3 a[4096];float2 b;};", "return a[i].x;", true, false)]
    [InlineData("cbuffer C{float4x4 a[1025];};", "return a[i][0];", true, true)]
    [InlineData("cbuffer C{row_major float4x3 a[1366];};", "return a[i][0].x;", true, true)]
    [InlineData("cbuffer C{float a[64][65];};", "return a[i][1];", true, true)]
    [InlineData("cbuffer C{float4 a[4095];float b;double d;float e;};", "return a[i];", true, false)]
    [InlineData("cbuffer C{float4 a:packoffset(c4095);};", "return a;", false, false)]
    [InlineData("struct S{float4 p;float q;};cbuffer C{S a[2048];float z;};", "return a[i].p;", false, false)]
    [InlineData("struct S{float4 p;float q;};cbuffer C{S a[2049];};", "return a[i].p;", true, true)]
    [InlineData("struct S{float a;};struct T:S{float4 x;};cbuffer C{T t[2049];};", "return t[i].x;", true, true)]
    [InlineData("tbuffer C{float4 a[4097];};", "return a[i];", false, false)]
    [InlineData("float4 a[4000];float4 b[100];", "return a[i];", true, false)]
    [InlineData("float4 a[4096];static float4 q=1;Texture2D t;", "return a[i]+q;", false, false)]
    public void 上限を超える大きさを報告する(string declarations, string body, bool dxc, bool fxc)
    {
        string code = $"{declarations}\nfloat4 main(uint i:I):SV_Target{{{body}}}";

        Assert.Equal(dxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0380"));
        Assert.Equal(fxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0380"));
    }

    [Theory]
    [InlineData("return C.a[i];", 1)]
    [InlineData("return 0;", 0)]
    public void ConstantBuffer_の要素の大きさを検査する(string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"struct S{{float4 a[4097];}};ConstantBuffer<S> C;float4 main(uint i:I):SV_Target{{{body}}}", "ps", fxc: false, "HL0380"));
}
