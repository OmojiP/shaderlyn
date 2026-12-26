namespace Shaderlyn.Tests;

/// <summary>HLSL の、関数の外の変数の初期化子と、仮引数の既定値の型の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 (<c>/Gec</c>) の結果。</remarks>
public sealed class HlslOutsideFunctionValueTests
{
    [Theory]
    [InlineData("static const float3 s = float2(1, 2);", "CF0410", 1)]
    [InlineData("static const float2 s = float3(1, 2, 3);", "CF0410", 0)]
    [InlineData("static const float3 s = 1;", "CF0410", 0)]
    [InlineData("float4 s = float3(1, 2, 3);", "CF0410", 1)]
    [InlineData("namespace N { static const float3 s = float2(1, 2); }", "CF0410", 1)]
    [InlineData("static const float3 s = { 1, 2 };", "CF0412", 1)]
    [InlineData("static const float s[2] = { 1, 2, 3 };", "CF0412", 1)]
    [InlineData("static const float2 s[2] = { 1, 2, 3, 4 };", "CF0412", 0)]
    [InlineData("float f(float x, float3 y = float2(1, 2)) { return x; }", "CF0410", 1)]
    [InlineData("float f(float x, float2 y = float3(1, 2, 3)) { return x; }", "CF0410", 0)]
    public void 関数の外の値の型を検査する(string declaration, string id, int count)
    {
        string code = $"{declaration}\n[numthreads(1, 1, 1)] void main() {{ }}\n";
        Assert.Equal(count, HlslFileAnalysis.Count(code, "cs", fxc: false, id));
        Assert.Equal(count, HlslFileAnalysis.Count(code, "cs", fxc: true, id));
    }
}
