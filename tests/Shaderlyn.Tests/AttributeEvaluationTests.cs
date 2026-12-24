namespace Shaderlyn.Tests;

/// <summary><c>EvaluateAttribute*</c> の実引数 (HL0355) とステージ (HL0356) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class AttributeEvaluationTests
{
    private static int Count(string argument, bool fxc) => HlslFileAnalysis.Count(
        $$"""
        cbuffer C { float4 c; };
        struct S { float4 a : A; nointerpolation float4 b : B; };
        float4 main(float4 u : T, S s, nointerpolation float4 q : Q, int4 i : I, float4 pos : SV_Position, float2x4 m : M) : SV_Target
        {
            float4 same = u; float4 changed = u * 2; float4 later = u * 2; later = u; const float one = 1;
            return EvaluateAttributeAtSample({{argument}}, 1).x;
        }
        """, "ps", fxc, "HL0355");

    [Theory]
    [InlineData("u * 2")]
    [InlineData("-u")]
    [InlineData("1")]
    [InlineData("float4(u.xy, 0, 0)")]
    [InlineData("normalize(u)")]
    [InlineData("changed.xy")]
    [InlineData("c")]
    [InlineData("c.x")]
    [InlineData("q")]
    [InlineData("s.b")]
    [InlineData("i")]
    [InlineData("pos")]
    public void 補間する入力でない値を報告する(string argument)
    {
        Assert.Equal(1, Count(argument, fxc: false));
        Assert.Equal(1, Count(argument, fxc: true));
    }

    [Theory]
    [InlineData("u")]
    [InlineData("(u.yx)")]
    [InlineData("(float4)u")]
    [InlineData("s.a.xy")]
    [InlineData("m[1]")]
    [InlineData("same")]
    [InlineData("later")]
    [InlineData("float2(u.x, u.y)")]
    [InlineData("float4(u.xy, 0, 0).xy")]
    [InlineData("u * one")]
    public void 補間する入力は報告しない(string argument)
    {
        Assert.Equal(0, Count(argument, fxc: false));
        Assert.Equal(0, Count(argument, fxc: true));
    }

    [Theory]
    [InlineData("return EvaluateAttributeCentroid(u);", 1)]
    [InlineData("float4 r = EvaluateAttributeCentroid(u); return 0;", 0)]
    [InlineData("float4 r = 0; if (false) r = EvaluateAttributeCentroid(u); return r;", 0)]
    public void ピクセルシェーダー以外での使用を報告する(string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"float4 main(float4 u : T) : SV_Position {{ {body} }}", "vs", fxc: false, "HL0356"));
}
