namespace Shaderlyn.Tests;

/// <summary>値の決まった変数による、定数バッファの範囲外の添字 (CF0510) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class ConstantBufferIndexTests
{
    [Theory]
    [InlineData("float4 foo;", "uint x = 4; return foo[x];", 1)]
    [InlineData("float4 foo;", "uint x = 3; return foo[x];", 0)]
    [InlineData("float4 foo;", "uint x = 4; float r = 0; if (x < 10) r += foo[x]; return r;", 1)]
    [InlineData("float4 foo;", "uint x = 4; float r = 0; if (x > 10) r += foo[x]; return r;", 0)]
    [InlineData("float foo[3];", "uint x = 3; return foo[x];", 1)]
    [InlineData("float foo[3]; float4 rest[2];", "uint x = 3; return foo[x];", 0)]
    public void DXC_が誤りにする添字を報告する(string member, string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"cbuffer K {{ {member} }} float4 main() : SV_Target {{ {body} }}", "ps", fxc: false, "CF0510"));

    [Theory]
    [InlineData("uint", 0)]
    [InlineData("int", 1)]
    public void 負の値は変数の型に合わせて扱う(string type, int expected)
        => Assert.Equal(
            expected,
            HlslFileAnalysis.Count($"float4 foo; float4 main() : SV_Target {{ {type} x = -1; float r = 0; if (x < 10) r += foo[x]; return r; }}", "ps", fxc: true, "CF0510"));

    /// <summary>1 回も繰り返さないループの負の回数は、FXC だけが誤りにする。</summary>
    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(4, 1, 1)]
    public void 負の展開の回数を報告する(int count, int dxc, int fxc)
    {
        string code = $"float4 main(float4 v : V) : SV_Target {{ float r = 0; [unroll(-1)] for (int k = 0; k < {count}; k++) r += sin(v.x + k); return r; }}";
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0385"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0385"));
    }

    /// <summary>パッチ定数関数も、ハルシェーダーとして検査する。</summary>
    [Theory]
    [InlineData("ddx(i[0].p.x)", 1)]
    [InlineData("i[0].p.x", 0)]
    public void パッチ定数関数のステージを検査する(string value, int expected)
    {
        string code = $$"""
            struct A { float4 p : P; };
            struct T { float e[3] : SV_TessFactor; float i : SV_InsideTessFactor; };
            T pf(InputPatch<A, 3> i) { T t; t.e[0] = {{value}}; t.e[1] = 1; t.e[2] = 1; t.i = 1; return t; }
            [domain("tri")] [partitioning("integer")] [outputtopology("triangle_cw")] [outputcontrolpoints(3)] [patchconstantfunc("pf")]
            A main(InputPatch<A, 3> i, uint id : SV_OutputControlPointID) { return i[id]; }
            """;
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "hs", fxc: false, "HL0356"));
    }
}
