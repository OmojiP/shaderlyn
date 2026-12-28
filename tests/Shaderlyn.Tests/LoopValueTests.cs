namespace Shaderlyn.Tests;

/// <summary>ループと分岐を経由する値の検査 (HL0355・HL0373・HL0376) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 の結果。</remarks>
public sealed class LoopValueTests
{
    [Theory]
    [InlineData("for (uint x = 0; x < n; x++) for (uint y = 0; y < 2; y++) r += t.Sample(s, uv, int2(x + y, x - y));", 1)]
    [InlineData("for (uint x = 0; x < n; x++) for (uint y = 0; y < 2; y++) r += t.Sample(s, uv, int2(y, y));", 0)]
    [InlineData("for (int x = 0; x < n; x++) r += t.Sample(s, uv, int2(x - x, 0));", 0)]
    [InlineData("for (int x = 0; x < n; x++) r += t.Sample(s, uv, x > 2 ? int2(1, 0) : int2(0, 1));", 1)]
    [InlineData("for (int x = 0; x < n; x++) r += t.Sample(s, uv, x == -1 ? int2(1, 0) : int2(0, 1));", 0)]
    [InlineData("int x = 0; while (x < n) { r += t.Sample(s, uv, int2(x, 0)); x++; }", 1)]
    [InlineData("int x = 0; while (x < 3) { r += t.Sample(s, uv, int2(x, 0)); x++; }", 0)]
    [InlineData("int x = 0; while (x < n) { r += t.Sample(s, uv, int2(x, 0)); x++; if (x > 3) break; }", 0)]
    [InlineData("int x = 0; do { r += t.Sample(s, uv, int2(x, 0)); x++; } while (x < n);", 1)]
    public void ループの変数を使用したオフセット(string body, int expected) => Check("float4 r = 0; " + body + " return r;", "HL0376", expected);

    [Theory]
    [InlineData("if (n > 2) { if (n < k) a = B; return a.Load(0); } return 0;", 1)]
    [InlineData("if (n > 2) { if (n > 2) a = B; return a.Load(0); } return 0;", 0)]
    public void 範囲の決まった変数との比較(string body, int expected) => Check("Texture2D a = A; " + body, "HL0373", expected);

    [Theory]
    [InlineData("float2 v = 0; if (n > 1) v = uv; return EvaluateAttributeCentroid(v).xyxy;", 1)]
    [InlineData("float2 v = 0; if (n > 1) v = uv; else v = uv; return EvaluateAttributeCentroid(v).xyxy;", 0)]
    [InlineData("float2 v = 0; if (n > 1) { v = uv; return EvaluateAttributeCentroid(v).xyxy; } return 0;", 0)]
    [InlineData("float2 v = 0; if (n > 1) v = uv; else return 1; return EvaluateAttributeCentroid(v).xyxy;", 0)]
    [InlineData("float2 v = 0; if (true) v = uv; return EvaluateAttributeCentroid(v).xyxy;", 0)]
    [InlineData("float2 v = n > 1 ? uv : 0; return EvaluateAttributeCentroid(v).xyxy;", 1)]
    public void 条件によって異なる値の補間(string body, int expected) => Check(body, "HL0355", expected);

    private static void Check(string body, string id, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(
            "SamplerState s; Texture2D<float4> t; Texture2D A; Texture2D B; cbuffer C { int n; int k; }; float4 main(float2 uv : TEXCOORD0) : SV_Target { " + body + " }", "ps", fxc: false, id));
}
