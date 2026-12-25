namespace Shaderlyn.Tests;

/// <summary>使用できる場所の限られた型 (HL0379) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 でコンパイルして確認したもの。</remarks>
public sealed class RestrictedTypePlacementTests
{
    private const string Declarations = "struct H { float a; dx::HitObject h; }; struct HD : H { }; struct L { vector<float, 8> v; }; template<typename T> struct W { T v; }; template<int N> struct VN { vector<float, N> v; }; ";

    private static bool Reports(string code) => HlslFileAnalysis.Count(Declarations + code, "lib", fxc: false, "HL0379") > 0;

    [Theory]
    [InlineData("dx::HitObject g;")]
    [InlineData("static dx::HitObject g;")]
    [InlineData("groupshared H g;")]
    [InlineData("cbuffer C { HD g; };")]
    [InlineData("W<dx::HitObject> g;")]
    [InlineData("StructuredBuffer<H> g;")]
    [InlineData("vector<float, 8> g;")]
    [InlineData("tbuffer C { L g; };")]
    [InlineData("VN<5> g;")]
    [InlineData("ConstantBuffer<L> g;")]
    [InlineData("[shader(\"pixel\")] float4 f(L x : A) : SV_Target { return 0; }")]
    [InlineData("[shader(\"vertex\")] vector<float, 5> f() : A { return 0; }")]
    [InlineData("[shader(\"raygeneration\")] void f() { H h; CallShader(0, h); }")]
    [InlineData("static __builtin_LinAlgMatrix ok; __builtin_LinAlgMatrix g;")]
    public void 使用できない場所の型を報告する(string code) => Assert.True(Reports(code));

    [Theory]
    [InlineData("void f(H x) { dx::HitObject h; }")]
    [InlineData("static vector<float, 8> g;")]
    [InlineData("groupshared L g;")]
    [InlineData("StructuredBuffer<L> g;")]
    [InlineData("vector<float, 4> g;")]
    [InlineData("VN<4> g;")]
    [InlineData("W<float> g;")]
    [InlineData("static __builtin_LinAlgMatrix g;")]
    [InlineData("struct Q { H h; };")]
    public void 使用できる場所の型は報告しない(string code) => Assert.False(Reports(code));

    [Theory]
    [InlineData("using X = dx::HitObject; X g;", true)]
    [InlineData("typedef dx::HitObject X; X g;", true)]
    [InlineData("using X = L; ConstantBuffer<X> g;", true)]
    [InlineData("using X = L; StructuredBuffer<X> g;", false)]
    [InlineData("using X = float4; X g;", false)]
    [InlineData("struct Q { using T = dx::HitObject; T t; }; Q g;", true)]
    [InlineData("struct Q { using T = float; T t; }; Q g;", false)]
    [InlineData("namespace A { struct Q { dx::HitObject t; }; } ConstantBuffer<A::Q> g;", true)]
    [InlineData("namespace A { struct Q { float t; }; } struct Q { dx::HitObject t; }; ConstantBuffer<A::Q> g;", false)]
    [InlineData("template<int I> struct Q { dx::HitObject t; }; template<> struct Q<1> { dx::HitObject t; }; ConstantBuffer<Q<2> > g;", true)]
    public void 別名と名前空間の型を調べる(string code, bool expected) => Assert.Equal(expected, Reports(code));

    [Theory]
    [InlineData("[shader(\"intersection\")] void F() { L l = (L)0; ReportHit(0, 0, l); }", true)]
    [InlineData("struct A { float2 b; }; [shader(\"intersection\")] void F() { A l = (A)0; ReportHit(0, 0, l); }", false)]
    [InlineData("[shader(\"raygeneration\")] void F() { dx::HitObject h = dx::HitObject::MakeNop(); L l; h.GetAttributes(l); }", true)]
    [InlineData("export float F(vector<float, 8> v) { return v.x; }", true)]
    [InlineData("export float F(vector<float, 8> v) { return v[0]; }", false)]
    [InlineData("export float F(vector<float, 4> v) { return v.x; }", false)]
    [InlineData("struct M { __builtin_LinAlgMatrix m; }; ByteAddressBuffer B; [shader(\"raygeneration\")] void F() { M m = B.Load<M>(0); }", true)]
    [InlineData("ByteAddressBuffer B; [shader(\"raygeneration\")] void F() { L m = B.Load<L>(0); }", false)]
    public void 関数に渡す値とスウィズルを調べる(string code, bool expected) => Assert.Equal(expected, Reports(code));

    [Theory]
    [InlineData("export float4 g(Texture2D t) { return 0; }", true)]
    [InlineData("Texture2D t; export Texture2D g() { return t; }", true)]
    [InlineData("struct S { Texture2D t; }; export float4 g(S s) { return 0; }", true)]
    [InlineData("float4 g(Texture2D t) { return 0; }", false)]
    [InlineData("export float4 g(Texture2D t);", false)]
    [InlineData("export float4 g(float4 t) { return t; }", false)]
    public void exportの関数で受け渡すリソースを報告する(string code, bool expected) => Assert.Equal(expected, Reports(code));
}
