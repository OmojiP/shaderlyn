namespace Shaderlyn.Tests;

/// <summary>書いた場所で使用できない型 (HL0379)、接尾辞 (HL0386)、使用しない微分 (HL0356) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class TypeUseTests
{
    private const string Pixel = "Texture2D T; struct Q { Texture2D t; }; struct B { uint a : 4; uint c; }; float4 main(float4 v : V, uint n : N) : SV_Target { ";

    [Theory]
    [InlineData("void f(void a) { } ", "return v; }", 1, 1)]
    [InlineData("void f(int a, void) { } ", "return v; }", 1, 1)]
    [InlineData("void f(const void) { } ", "return v; }", 1, 1)]
    [InlineData("void f(void) { } ", "f(); return v; }", 0, 0)]
    [InlineData("struct S { void a; }; ", "return v; }", 1, 1)]
    [InlineData("struct S { typedef float U; float a; }; ", "return v; }", 1, 1)]
    [InlineData("", "void x; return v; }", 1, 0)]
    [InlineData("", "(void)n; return v; }", 0, 1)]
    [InlineData("", "return sizeof(float4); }", 0, 1)]
    [InlineData("", "return sizeof(v); }", 0, 1)]
    [InlineData("", "return sizeof(Texture2D); }", 1, 1)]
    [InlineData("", "return sizeof(Q); }", 1, 1)]
    [InlineData("", "return sizeof(T); }", 1, 1)]
    public void 使用できない場所の型を報告する(string declaration, string body, int dxc, int fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(declaration + Pixel + body, "ps", fxc: false, "HL0379"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(declaration + Pixel + body, "ps", fxc: true, "HL0379"));
    }

    [Theory]
    [InlineData("void f(void) { } ", "f(); return v; }")]
    [InlineData("float4 f(void); float4 f(void) { return 1; } ", "return f(); }")]
    public void 仮引数のない関数の呼び出しを報告しない(string declaration, string body)
        => Assert.Equal(0, HlslFileAnalysis.Count(declaration + Pixel + body, "ps", fxc: false, "CF0402"));

    [Theory]
    [InlineData("1.0f16", 1, 1)]
    [InlineData("1.0f32", 0, 1)]
    [InlineData("1.0f", 0, 0)]
    public void ビット数を表す接尾辞を検査する(string literal, int dxc, int fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(Pixel + $"return {literal}; }}", "ps", fxc: false, "HL0386"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(Pixel + $"return {literal}; }}", "ps", fxc: true, "HL0386"));
    }

    [Theory]
    [InlineData("float2 G(float2 t) { return ddx(t); } ", "float2 o = G(a); return 0;", 0)]
    [InlineData("float2 G(float2 t) { return ddx(t); } ", "float2 o = G(a); return o.xyxy;", 1)]
    [InlineData("void G(float2 t, out float2 r) { r = ddx(t); } ", "float2 o; G(a, o); return 0;", 0)]
    [InlineData("void G(float2 t, out float2 r) { r = ddx(t); } ", "float2 o; G(a, o); o = 1; return o.xyxy;", 0)]
    [InlineData("void G(float2 t, out float2 r) { r = ddx(t); } ", "float2 o, q; G(a, o); G(a * 2, q); return q.xyxy;", 1)]
    public void 呼び出し元で使用しない微分は報告しない(string function, string body, int expected)
    {
        string code = function + "float4 main(float2 a : A) : SV_Position { " + body + " }";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "vs", fxc: false, "HL0356"));
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "vs", fxc: true, "HL0356"));
    }
}
