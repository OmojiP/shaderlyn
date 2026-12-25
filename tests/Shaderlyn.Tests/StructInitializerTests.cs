namespace Shaderlyn.Tests;

/// <summary>構造体の値を含む初期化子と、構造体を指定した <c>Load</c> の値の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class StructInitializerTests
{
    [Theory]
    [InlineData("S q = { s };", false)]
    [InlineData("S q = { s, 1 };", true)]
    [InlineData("S2 q = { s, s };", false)]
    [InlineData("S2 q = { s, v.xyz };", false)]
    [InlineData("S2 q = { s, v };", true)]
    [InlineData("S2 q = { s, 0.1, 0.2 };", true)]
    public void 構造体を含む初期化子の成分を数える(string declaration, bool expected)
    {
        string code = $"struct S {{ float2 a; float b; }}; struct S2 {{ S x; S y; }}; float4 main(float4 v : V) : SV_Target {{ S s; s.a = 1; s.b = 1; {declaration} return v; }}";
        Assert.Equal(expected, HlslFileAnalysis.Analyze(code, "ps", fxc: false).Any(d => d.Severity == Shaderlyn.Core.Diagnostics.DiagnosticSeverity.Error));
        Assert.Equal(expected, HlslFileAnalysis.Analyze(code, "ps", fxc: true).Any(d => d.Severity == Shaderlyn.Core.Diagnostics.DiagnosticSeverity.Error));
    }

    [Theory]
    [InlineData("r += B.Load<S>(16);", true)]
    [InlineData("r = B.Load<S>(16);", true)]
    [InlineData("float4 q = B.Load<S>(16);", true)]
    [InlineData("r = B.Load<float[2]>(16);", true)]
    [InlineData("S q = B.Load<S>(16); r += q.b;", false)]
    [InlineData("r += B.Load<S>(16).b;", false)]
    [InlineData("r += B.Load<float4>(16);", false)]
    public void 構造体を指定した_Load_の値を検査する(string body, bool expected)
    {
        string code = $"struct S {{ float2 a; float b; }}; ByteAddressBuffer B; RWStructuredBuffer<float4> O : register(u1); [numthreads(1, 1, 1)] void main() {{ float4 r = 0; {body} O[0] = r; }}";
        Assert.Equal(expected, HlslFileAnalysis.Analyze(code, "cs_6_2", fxc: false).Any(d => d.Severity == Shaderlyn.Core.Diagnostics.DiagnosticSeverity.Error));
    }
}
