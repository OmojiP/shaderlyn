namespace Shaderlyn.Tests;

/// <summary>宣言の重複 (CF0314)、宣言どうしの不一致 (HL0392)、組み込み関数の引数の形 (HL0361) と初期化リストのリソース (HL0381) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 (シェーダーモデル 6.0、HLSL 2021) と FXC 10.1 (5.0) の結果。</remarks>
public sealed class DeclarationConflictTests
{
    /// <summary>関数の外の変数・関数・<c>cbuffer</c> のメンバーは、同じ名前の空間にある。</summary>
    [Theory]
    [InlineData("cbuffer A { float a; }; cbuffer B { float a; };", true, true)]
    [InlineData("cbuffer A { float a; float a; };", true, true)]
    [InlineData("cbuffer A { float a; }; static float a;", true, true)]
    [InlineData("Texture2D a; tbuffer A { float a; };", true, true)]
    [InlineData("float f() { return 1; } cbuffer C { float f; };", true, true)]
    [InlineData("float f(int a) { return 1; } float f;", true, true)]
    [InlineData("float f(int a); float f;", true, true)]
    [InlineData("typedef float f; float f;", true, true)]
    [InlineData("typedef float f; struct f { int a; };", true, true)]
    [InlineData("typedef float f; typedef float f;", false, true)]
    [InlineData("struct f { int a; }; float f;", false, true)]
    [InlineData("struct f { int a; }; f f;", false, true)]
    [InlineData("float f() { return 1; } struct f { int a; };", false, true)]
    [InlineData("cbuffer A { float a; }; cbuffer A { float b; };", false, false)]
    [InlineData("cbuffer A { float A; };", false, false)]
    [InlineData("Texture2D f; cbuffer f { float q; };", false, false)]
    [InlineData("struct f { int a; }; float h(float f) { return f; }", false, false)]
    public void 関数の外の名前の重複を報告する(string declarations, bool dxc, bool fxc) => AssertReported("CF0314", declarations, "return 0;", dxc, fxc);

    /// <summary>構造体のメンバーの名前と、関数の形の重複。</summary>
    [Theory]
    [InlineData("struct A { int a; float a; };", true, true)]
    [InlineData("struct A { int a; int a() { return 1; } };", true, true)]
    [InlineData("struct A { int a() { return 1; } int a() { return 1; } };", true, true)]
    [InlineData("struct A { int a() { return 1; } int a(int b) { return 1; } };", false, false)]
    [InlineData("struct B { int a; }; struct A : B { int a; };", false, false)]
    [InlineData("struct A { int f(); }; int A::f() { return 1; } float f;", false, false)]
    [InlineData("int f() { return 1; } int f(void) { return 1; }", true, true)]
    [InlineData("float f(uint x) { return 1; } float f(dword x) { return 1; }", true, true)]
    [InlineData("typedef float F; float f(float x) { return 1; } float f(F x) { return 1; }", true, false)]
    [InlineData("typedef float F; float f(F x) { return 1; } float f(F x) { return 1; }", true, true)]
    public void メンバーと関数の重複を報告する(string declarations, bool dxc, bool fxc) => AssertReported("CF0314", declarations, "return 0;", dxc, fxc);

    /// <summary>DXC では <c>for</c> の変数の範囲はループの中だけで、FXC では囲むブロックに続く。</summary>
    [Theory]
    [InlineData("for (int i = 0; i < 2; i++) { } int i = 1; return i;", false, true)]
    [InlineData("for (int i = 0; i < 2; i++) { int i = 0; } return 0;", true, false)]
    [InlineData("for (int i = 0; i < 2; i++) { { int i = 0; } } return 0;", false, false)]
    [InlineData("for (int i = 0; i < 2; i++) { for (int i = 0; i < 2; i++) { } } return 0;", false, false)]
    public void forの変数の範囲はコンパイラによって異なる(string body, bool dxc, bool fxc) => AssertReported("CF0314", string.Empty, body, dxc, fxc);

    /// <summary>FXC は、定義より後の宣言を検査しない。</summary>
    [Theory]
    [InlineData("int f(int a); float f(int a) { return a; }", true, true)]
    [InlineData("half f(int a); float f(int a) { return a; }", true, true)]
    [InlineData("float f(int a) { return a; } int f(int a);", true, false)]
    [InlineData("float4 f(int a); vector<float, 4> f(int a) { return a; }", false, false)]
    [InlineData("float f(int a); static float f(int a) { return a; }", true, true)]
    [InlineData("static float f(int a); float f(int a) { return a; }", false, true)]
    [InlineData("int f(int a = 3); int f(int a = 3) { return a; }", true, true)]
    [InlineData("int f(int a); int f(int a = 3) { return a; }", false, true)]
    [InlineData("int f(int a = 3); int f(int a) { return a; }", false, false)]
    [InlineData("int f(int a) { return a; } int f(int a = 3);", false, false)]
    [InlineData("int f(int a); float f(float a) { return a; }", false, false)]
    [InlineData("int f(int a); int f(int b) { return b; }", false, false)]
    public void 宣言どうしの不一致を報告する(string declarations, bool dxc, bool fxc) => AssertReported("HL0392", declarations, "return 0;", dxc, fxc);

    /// <summary>DXC は、既定値を複数の宣言に分けて指定することを認める。</summary>
    [Fact]
    public void 前の宣言の既定値を考慮する()
    {
        const string declarations = "int f(int a, int b = 1); int f(int a = 2, int b) { return a; }";
        AssertReported("CF0316", declarations, "return 0;", dxc: false, fxc: true);
    }

    /// <summary>組み込み関数は、引数の形を関数ごとに決めている。</summary>
    [Theory]
    [InlineData("cross(v2, v2)", true, true)]
    [InlineData("cross(v3, v4)", false, false)]
    [InlineData("transpose(v4)", true, true)]
    [InlineData("transpose(m)", false, false)]
    [InlineData("normalize(m)", true, true)]
    [InlineData("dot(v3, m)", true, true)]
    [InlineData("dot(v3, v2)", false, false)]
    [InlineData("max(m, v3)", true, true)]
    [InlineData("max(m, 1)", false, false)]
    [InlineData("lerp(v3, v3, m)", true, true)]
    [InlineData("refract(v3, v3, v3)", true, false)]
    [InlineData("refract(v3, v3, 1)", false, false)]
    [InlineData("lit(v3, 1, 1)", true, true)]
    [InlineData("dst(v2, v2)", true, true)]
    [InlineData("sin(T)", true, true)]
    [InlineData("abs(S)", true, true)]
    [InlineData("saturate(z)", true, true)]
    [InlineData("mul(m, ar)", true, true)]
    [InlineData("sin(ar[0])", false, false)]
    [InlineData("sin(z.a)", false, false)]
    public void 組み込み関数の引数の形を検査する(string call, bool dxc, bool fxc)
        => AssertReported("HL0361", "Texture2D T; SamplerState S; struct Z { float a; }; float2 v2; float3 v3; float4 v4; float4x4 m; Z z; float ar[2];", $"{call}; return 0;", dxc, fxc);

    /// <summary>FXC は、初期化リストの中のリソースを誤りにしない。</summary>
    [Theory]
    [InlineData("float2 q = { T, 0.1 };", true)]
    [InlineData("float q[2] = { T, 1 };", true)]
    [InlineData("float2 q = { { T, 1 } };", true)]
    [InlineData("Z q = { 1, T };", true)]
    [InlineData("Y q = { T, 1 };", false)]
    [InlineData("float2 q = { T[uint2(0, 0)].x, 1 };", false)]
    public void 初期化リストのリソースを報告する(string statement, bool dxc)
        => AssertReported("HL0381", "Texture2D T; struct Z { float a; float b; }; struct Y { Texture2D t; float b; };", statement + " return 0;", dxc, fxc: false);

    private static void AssertReported(string id, string declarations, string body, bool dxc, bool fxc)
    {
        string code = $"{declarations} float4 main() : SV_Target {{ {body} }}";
        Assert.Equal(dxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: false, id));
        Assert.Equal(fxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: true, id));
    }
}
