namespace Shaderlyn.Tests;

/// <summary>ライブラリの static のグローバル変数 (HL0421) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 の結果。</remarks>
public sealed class LibraryStaticTests
{
    private const string Resources = "Texture2D<float4> t; RWTexture2D<float4> u; ";

    [Theory]
    [InlineData("static Texture2D<float4> g = t; export float4 F() { return g.Load(0); }", 1)]
    [InlineData("static const Texture2D<float4> g = t; export float4 F() { return g.Load(0); }", 1)]
    [InlineData("static Texture2D<float4> g = t; float4 H() { return g.Load(0); } export float4 F() { return H(); }", 1)]
    [InlineData("static Texture2D<float4> g = t; float4 H() { return g.Load(0); } export float4 F() { return 1; }", 0)]
    [InlineData("struct S { Texture2D<float4> x; float v; }; static S g = { t, 2 }; export float4 F() { return g.x.Load(0); }", 1)]
    [InlineData("struct S { Texture2D<float4> x; float v; }; static S g = { t, 2 }; export float4 F() { return g.v; }", 0)]
    [InlineData("static Texture2D<float4> g = t; [shader(\"raygeneration\")] void R() { u[uint2(0, 0)] = g.Load(0); }", 0)]
    [InlineData("static float4 g = t.Load(0); export float4 F() { return g; }", 0)]
    public void エクスポートする関数のstaticのリソースを報告する(string code, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(Resources + code, "lib_6_6", fxc: false, "HL0421"));

    [Theory]
    [InlineData("float foo(); static float g = foo(); export float F() { return g; }", 1)]
    [InlineData("float foo(); static float g = foo();", 1)]
    [InlineData("float foo(); float bar() { return foo(); } static float g = bar();", 1)]
    [InlineData("float foo(); static float g = foo(); float foo() { return 1; }", 0)]
    [InlineData("float foo(); float g = foo();", 0)]
    [InlineData("float foo(); export float F() { static float g = foo(); return g; }", 0)]
    public void 定義の存在しない関数による初期値を報告する(string code, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(code, "lib_6_6", fxc: false, "HL0421"));
}
