namespace Shaderlyn.Tests;

/// <summary>HLSL の、宣言されていない型の名前 (CF0310) と、設定によって使用できない型 (HL0003) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class HlslTypeNameTests
{
    private const string Head = "struct K { float a; }; typedef K KT; namespace NS { struct In { float a; }; }\n";
    private const string Main = "\n[numthreads(1, 1, 1)] void main() { }\n";

    private static int Count(string code, bool fxc, string id = "CF0310") => HlslFileAnalysis.Count(Head + code + Main, "cs", fxc, id);

    /// <summary>どちらのコンパイラも誤りにする型の名前。</summary>
    [Theory]
    [InlineData("Foo g;")]
    [InlineData("struct S { Foo m; };")]
    [InlineData("struct S : Foo { float m; };")]
    [InlineData("Foo f();")]
    [InlineData("void f(inout Foo p) { }")]
    [InlineData("Buffer<Foo> b;")]
    [InlineData("cbuffer C { Foo m; }")]
    [InlineData("typedef Foo F;")]
    [InlineData("void f() { const Foo z = 1; }")]
    [InlineData("void f() { float x = (Foo)1; }")]
    [InlineData("void f() { vector<Foo, 2> v; }")]
    [InlineData("void f() { for (Foo i = 0; i < 1; i++) { } }")]
    [InlineData("void f() { In z; }")]
    [InlineData("void f() { NS::Out z; }")]
    [InlineData("void f() { NS2::Out z; }")]
    [InlineData("void f() { Late l; } struct Late { float a; };")]
    [InlineData("struct Self { Self s; };")]
    [InlineData("void f() { Float3 v; }")]
    [InlineData("void f() { float5 v; }")]
    [InlineData("void f() { ulong v; }")]
    [InlineData("void f() { fixed4 v; }")]
    public void 宣言されていない型を報告する(string code)
    {
        Assert.Equal(1, Count(code, fxc: false));
        Assert.Equal(1, Count(code, fxc: true));
    }

    /// <summary>どちらのコンパイラも受け付ける型の名前。</summary>
    [Theory]
    [InlineData("void f() { K k; KT t; NS::In n; }")]
    [InlineData("namespace NS { In g() { In z = (In)0; return z; } }")]
    [InlineData("struct S { float a; S get(); static float b; };")]
    [InlineData("void f() { struct L { float a; }; L l; }")]
    [InlineData("void f() { float1 a; bool1x1 b; min16float4x4 c; vector d; matrix e; matrix<float, 2, 2> g; dword h; }")]
    [InlineData("BlendState b; PixelShader p; Texture t; sampler s; DepthStencilView v;")]
    public void 使用できる型は報告しない(string code)
    {
        Assert.Equal(0, Count(code, fxc: false));
        Assert.Equal(0, Count(code, fxc: true));
    }

    /// <summary>DXC が受け付ける、組み込みの型・取り込んだ名前空間の型・前方宣言を兼ねる仮引数の型。</summary>
    [Theory]
    [InlineData("void f() { BuiltInTrianglePositions p; CLUSTER_ID_CONSTANTS c; }")]
    [InlineData("using namespace dx; void f() { HitObject h; }")]
    [InlineData("void f(struct Later p); void g(Later p); struct Later { float a; };")]
    public void DXCで使用できる型は報告しない(string code) => Assert.Equal(0, Count(code, fxc: false));

    /// <summary>コンパイラによって使用できるかが異なる型。</summary>
    [Theory]
    [InlineData("void f() { FLOAT v; }", "CF0310", true, false)]
    [InlineData("texture2D t;", "CF0310", true, false)]
    [InlineData("void f() { RayDesc r; }", "CF0310", false, true)]
    [InlineData("void f() { dword2 v; }", "CF0310", false, true)]
    [InlineData("void f() { int64_t v; }", "HL0003", false, true)]
    [InlineData("void f() { float32_t3 v; }", "HL0003", false, true)]
    [InlineData("void f() { float16_t v; }", "HL0003", true, true)]
    public void コンパイラによって使用できない型を報告する(string code, string id, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, Count(code, fxc: false, id) > 0);
        Assert.Equal(fxc, Count(code, fxc: true, id) > 0);
    }
}
