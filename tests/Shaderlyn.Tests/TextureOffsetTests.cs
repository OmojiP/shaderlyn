using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>テクスチャのメソッドのオフセット (HL0376) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class TextureOffsetTests
{
    private const string Head = """
        Texture2D t; Texture1D t1; Texture2DArray ta; Texture2DMS<float4> ms; Buffer<int> b; SamplerState S; SamplerComparisonState C; int2 co; int ci; static const int2 so = int2(1, 2);
        float4 F(float2 uv, int2 o) { return t.Sample(S, uv, o); }
        float4 main(float2 uv : UV, nointerpolation int2 v : V) : SV_Target { int2 i2 = int2(uv); const int2 k = int2(1, 2); const int2 kv = v; float4 r = 0;

        """;

    private static ImmutableArray<Diagnostic> Analyze(string statement, bool fxc)
        => HlslFileAnalysis.Analyze(Head + statement + "\nreturn r; }\n", "ps", fxc);

    [Theory]
    [InlineData("r += t.Sample(S, uv, v);")]
    [InlineData("r += t.SampleBias(S, uv, 0, v);")]
    [InlineData("r += t.SampleGrad(S, uv, uv, uv, v);")]
    [InlineData("r += t.SampleLevel(S, uv, 0, co);")]
    [InlineData("r += t.SampleCmp(C, uv, 0, v);")]
    [InlineData("r += t.Load(int3(i2, 0), v);")]
    [InlineData("r += ms.Load(i2, 0, v);")]
    [InlineData("r += t1.Load(i2, v.x);")]
    [InlineData("r += ta.Sample(S, uv.xyy, v);")]
    [InlineData("r += t.Sample(S, uv, kv);")]
    [InlineData("r += t.Sample(S, uv, i2);")]
    [InlineData("r += t.Sample(S, uv, int2(1, v.x));")]
    [InlineData("r += t.Sample(S, uv, b[0]);")]
    [InlineData("r += t.Sample(S, uv, ci > 0 ? 1 : 2);")]
    [InlineData("int2 off[2] = { int2(1, 1), int2(2, 2) }; r += t.Sample(S, uv, off[ci]);")]
    [InlineData("r += t.Sample(S, uv, 8);")]
    [InlineData("r += t.Sample(S, uv, int2(0, -9));")]
    [InlineData("r += F(uv, v);")]
    [InlineData("r += F(uv, int2(v.x, 0));")]
    [InlineData("r += F(uv, 9);")]
    [InlineData("r += F(uv, int2(0, -9));")]
    [InlineData("const int2 o = int2(0, 9); r += t.Sample(S, uv, o);")]
    [InlineData("float4 q = t.Sample(S, uv, v); r += q;")]
    [InlineData("r += t.Sample(S, uv, ci > 0 ? int2(1, 1) : int2(1, 2));")]
    [InlineData("[loop] for (int i = 0; i < 3; i++) r += t.SampleLevel(S, uv, 0, int2(i, 1));")]
    [InlineData("[loop] for (int i = 0; i < 3; i++) r += t.SampleLevel(S, uv, 0, -i * 2 + 1);")]
    [InlineData("for (int i = 0; i < ci; i++) r += t.SampleLevel(S, uv, 0, int2(i, 1));")]
    public void 定数でないか範囲外のオフセットを報告する(string statement)
    {
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == "HL0376");
        Assert.Single(Analyze(statement, fxc: true), d => d.Id == "HL0376");
    }

    [Theory]
    [InlineData("r += t.Sample(S, uv, so) + t.Sample(S, uv, k) + t.Sample(S, uv, int2(1, 1 + 1)) + t.SampleLevel(S, uv, 0, int2(-8, 7)) + F(uv, 1);")]
    [InlineData("r += t.Gather(S, uv, v) + t.GatherRed(S, uv, v, v, v, v) + t.GatherCmp(C, uv, 0, v) + t.GatherRed(S, uv, 32);")]
    [InlineData("r += t.Sample(S, uv, v - v) + t.Sample(S, uv, v * 0) + t.Sample(S, uv, v & 0);")]
    [InlineData("for (int i = 0; i < 3; i++) r += t.Sample(S, uv, int2(i, 1));")]
    [InlineData("if (false) r += t.Sample(S, uv, v);")]
    [InlineData("r += t.Sample(S, uv, ci > 0 ? int2(1, 1) : 1);")]
    [InlineData("[loop] for (int i = 0; i < 3; i++) r += t.SampleLevel(S, uv, 0, int2(i * 0, 1));")]
    [InlineData("float4 q = t.Sample(S, uv, v);")]
    [InlineData("r += t.Sample(S, uv, v) * 0;")]
    [InlineData("r += r * t.Sample(S, uv, v);")]
    [InlineData("r *= t.Sample(S, uv, v);")]
    [InlineData("int2 w = int2(v.x, 1); r += t.Sample(S, uv, w.y);")]
    [InlineData("r += t.Sample(S, uv, 0xFFFFFFFF);")]
    [InlineData("r = lerp(r, t.Sample(S, uv, v), 0);")]
    public void コンパイラが受け付けるオフセットは報告しない(string statement)
    {
        Assert.DoesNotContain(Analyze(statement, fxc: false), d => d.Id == "HL0376");
        Assert.DoesNotContain(Analyze(statement, fxc: true), d => d.Id == "HL0376");
    }
}
