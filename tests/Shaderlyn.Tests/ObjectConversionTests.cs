namespace Shaderlyn.Tests;

/// <summary>リソース・文字列・関数の名前の変換 (HL0381) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class ObjectConversionTests
{
    private const string Declarations = """
        struct S{float a;}; struct O{Texture2D t;}; Texture2D tx; Texture2D<float4> tx4; Texture2D<unorm float4> txu; Texture2D<float> tx1; Texture3D t3; Texture2D ta[2];
        SamplerState sm; SamplerComparisonState sc; StructuredBuffer<S> sb; O ob; static S s;
        float fn(){return 1;} void ff(float x){} void ft(Texture2D t){} void fS(S s){} void ov(float x){} void ov(Texture2D t){} Texture2D gt(){return tx;}

        """;

    [Theory]
    [InlineData("float q=tx;")]
    [InlineData("float q=(tx);")]
    [InlineData("float q;q=tx;")]
    [InlineData("float q=(float)tx;")]
    [InlineData("S q=(S)tx;")]
    [InlineData("O q=(O)0;")]
    [InlineData("O q=(O)s;")]
    [InlineData("Texture2D q=t3;")]
    [InlineData("Texture2D q=tx1;")]
    [InlineData("Texture2D q=(Texture2D)0;")]
    [InlineData("Texture3D q=ob.t;")]
    [InlineData("Texture3D q=ta[0];")]
    [InlineData("Texture3D q=gt();")]
    [InlineData("SamplerComparisonState q=sm;")]
    [InlineData("sampler q=tx;")]
    [InlineData("float q=\"x\";")]
    [InlineData("float q=fn;")]
    [InlineData("ff(tx);")]
    [InlineData("ff(fn);")]
    [InlineData("ft(t3);")]
    [InlineData("ft(1);")]
    [InlineData("fS(sb);")]
    [InlineData("ov(t3);")]
    [InlineData("float4 q=float4(tx,1,1,1);")]
    public void 変換できない値を報告する(string body) => AssertReports(body, 1, 1);

    [Theory]
    [InlineData("Texture2D q=tx4;")]
    [InlineData("Texture2D<float4> q=tx;")]
    [InlineData("Texture2D q=ob.t;")]
    [InlineData("Texture2D q=ta[1];")]
    [InlineData("Texture2D q=gt();")]
    [InlineData("Texture2D q=(Texture2D)ob;")]
    [InlineData("O q=(O)tx;")]
    [InlineData("sampler q=sm;")]
    [InlineData("ft(tx);")]
    [InlineData("ft(ob.t);")]
    [InlineData("ov(tx);")]
    [InlineData("float q=fn();")]
    [InlineData("float4 q=tx.Load(0);")]
    [InlineData("S q=(S)0;")]
    public void 変換できる値は報告しない(string body) => AssertReports(body, 0, 0);

    [Fact]
    public void unorm_の有無だけが違う要素は_FXC_だけが誤りにする() => AssertReports("Texture2D q=txu;", 0, 1);

    private static void AssertReports(string body, int dxc, int fxc)
    {
        string code = $"{Declarations}float4 main():SV_Target{{{body}return 0;}}";

        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0381"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0381"));
    }
}
