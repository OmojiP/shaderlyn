namespace Shaderlyn.Tests;

/// <summary>テクスチャとバッファの要素の型 (HL0367) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class ResourceElementTypeTests
{
    [Theory]
    [InlineData("Buffer<S> r;", 1, 0)]
    [InlineData("Texture2D<float2x2> r;", 1, 0)]
    [InlineData("Buffer<double3> r;", 1, 1)]
    [InlineData("Buffer<SamplerState> r;", 1, 1)]
    [InlineData("StructuredBuffer<SamplerState> r;", 1, 1)]
    [InlineData("StructuredBuffer<Texture2D<float4> > r;", 1, 1)]
    [InlineData("RWTexture2D r;", 1, 1)]
    [InlineData("StructuredBuffer r;", 1, 1)]
    [InlineData("Texture2DMS r;", 1, 1)]
    [InlineData("Buffer r;", 0, 0)]
    [InlineData("Texture2D r;", 0, 0)]
    [InlineData("TextureCubeArray r;", 0, 0)]
    [InlineData("Buffer<double2> r;", 0, 0)]
    [InlineData("Texture2D<bool> r;", 0, 0)]
    [InlineData("Texture2D<min16float4> r;", 0, 0)]
    [InlineData("StructuredBuffer<S> r;", 0, 0)]
    [InlineData("StructuredBuffer<float4x4> r;", 0, 0)]
    public void 使用できない要素の型を報告する(string declaration, int dxc, int fxc)
    {
        string code = "struct S { float2 a; float2 b; }; " + declaration + " [numthreads(1, 1, 1)] void main() { }";
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "cs", fxc: false, "HL0367"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "cs", fxc: true, "HL0367"));
    }
}
