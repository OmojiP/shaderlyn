namespace Shaderlyn.Tests;

/// <summary>型名の後ろと型引数の修飾子 (HL0358) と、初期値か定義が存在しない変数 (HL0397) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class TypeModifierTests
{
    private const string Main = "float4 main() : SV_Target { return 0; }";

    [Theory]
    [InlineData("row_major column_major float2x3 x;", true, true)]
    [InlineData("void f(column_major row_major float2x3 x) { }", true, true)]
    [InlineData("typedef row_major float2x3 R; column_major R x;", true, true)]
    [InlineData("typedef row_major float2x3 R; row_major R x;", false, false)]
    [InlineData("typedef float2 R; snorm R x;", false, true)]
    [InlineData("typedef float2x3 R; typedef snorm R X;", false, true)]
    [InlineData("row_major Texture2D x;", true, true)]
    [InlineData("struct Q { float2x2 a; }; row_major Q x;", true, true)]
    [InlineData("vector<row_major float, 2> x;", true, true)]
    [InlineData("matrix<snorm float, 2, 3> x;", false, false)]
    [InlineData("Texture2D<snorm int4> x;", true, true)]
    [InlineData("Texture2D<snorm unorm float4> x;", true, true)]
    [InlineData("StructuredBuffer<row_major float2x2> x;", false, true)]
    [InlineData("Texture2D<const float4> x;", false, true)]
    [InlineData("RWTexture2D<unorm float4> x;", false, false)]
    [InlineData("void f() { float2x2 x = (row_major column_major float2x2)1; }", true, true)]
    [InlineData("nointerpolation linear float x;", true, true)]
    [InlineData("struct S { nointerpolation center float x; };", true, false)]
    [InlineData("precise const float f() { return 1; }", false, true)]
    [InlineData("groupshared uniform float x;", false, true)]
    public void 修飾子の組と型引数の修飾子を検査する(string code, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count($"{code} {Main}", "ps", fxc: false, "HL0358") > 0);
        Assert.Equal(fxc, HlslFileAnalysis.Count($"{code} {Main}", "ps", fxc: true, "HL0358") > 0);
    }

    [Theory]
    [InlineData("static float const x = 1;", false)]
    [InlineData("float const static x = 1;", false)]
    [InlineData("static Texture2D<float4> const x;", false)]
    [InlineData("void f(float const x) { }", false)]
    [InlineData("float const f() { return 1; }", false)]
    [InlineData("void f() { for (int const i = 0; i < 1;) { break; } }", false)]
    [InlineData("void f() { float x = (float const)1; }", false)]
    [InlineData("typedef float2 const X;", false)]
    [InlineData("float2x3 row_major x;", true)]
    [InlineData("void f(float2 out x) { x = 0; }", true)]
    [InlineData("typedef float2x3 row_major X;", true)]
    public void 型名の後ろの修飾子はconstなどのほかを誤りにする(string code, bool dxc)
    {
        Assert.Equal(dxc ? ["HL0358"] : [], HlslFileAnalysis.Analyze($"{code} {Main}", "ps", fxc: false).Where(d => d.Id is "HL0358" or "HL0387" or "CF0001").Select(d => d.Id));
        Assert.NotEqual(0, HlslFileAnalysis.Count($"{code} {Main}", "ps", fxc: true, "HL0358"));
    }

    [Fact]
    public void 型名の後ろのconstも書き込みを禁止する()
        => Assert.Equal(1, HlslFileAnalysis.Count($"void f() {{ float const x = 1; x = 2; }} {Main}", "ps", fxc: false, "CF0405") + HlslFileAnalysis.Count($"void f() {{ float const x = 1; x = 2; }} {Main}", "ps", fxc: false, "HL0365"));

    [Theory]
    [InlineData("void f() { const float x; }", false, true)]
    [InlineData("void f() { const float x = 1; }", false, false)]
    [InlineData("void f() { static const float x; }", false, false)]
    [InlineData("static const float x;", false, false)]
    [InlineData("static const SamplerState x;", false, true)]
    [InlineData("groupshared const float x;", false, true)]
    [InlineData("struct S { static float x; };", false, true)]
    [InlineData("struct S { static float x; }; static float S::x = 1;", false, false)]
    [InlineData("struct S { static float x, y; }; static float S::x = 1;", false, true)]
    [InlineData("namespace N { struct S { static float x; }; } static float N::S::x = 1;", false, false)]
    [InlineData("struct S { static const float x = 1; };", false, false)]
    [InlineData("struct S { static const float2 x = 1; };", true, false)]
    [InlineData("struct S { static const int x[2] = { 1, 2 }; };", true, false)]
    [InlineData("struct S { static float x = 1; };", true, true)]
    public void 初期値と定義を検査する(string code, bool dxc, bool fxc)
    {
        Assert.Equal(dxc ? 1 : 0, HlslFileAnalysis.Count($"{code} {Main}", "ps", fxc: false, "HL0397"));
        Assert.Equal(fxc ? 1 : 0, HlslFileAnalysis.Count($"{code} {Main}", "ps", fxc: true, "HL0397"));
    }
}
