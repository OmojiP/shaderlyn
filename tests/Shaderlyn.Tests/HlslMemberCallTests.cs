namespace Shaderlyn.Tests;

/// <summary>構造体のメソッドと名前空間の関数の呼び出しと、<c>out</c>・<c>inout</c> の引数の型の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 (シェーダーモデル 6.0) と FXC 10.1 (5.0) の結果。</remarks>
public sealed class HlslMemberCallTests
{
    /// <summary>メソッドと名前空間の関数でも、実引数の数と型を検査する。</summary>
    [Theory]
    [InlineData("struct S { float f(float3 x) { return x.x; } };", "S s; return s.f(u);", "CF0401", 1)]
    [InlineData("struct S { static float f(float3 x) { return x.x; } };", "return S::f(u);", "CF0401", 1)]
    [InlineData("namespace n { float f(float3 x) { return x.x; } }", "return n::f(u);", "CF0401", 1)]
    [InlineData("struct S { float g(float3 x) { return x.x; } float f(float2 x) { return g(x); } };", "S s; return s.f(u);", "CF0401", 1)]
    [InlineData("namespace n { float f(float3 x) { return x.x; } }", "return n::f(u.xyx, 1);", "CF0402", 1)]
    [InlineData("struct S { float f(float2 x) { return x.x; } };", "S s; return s.f(u.x) + s.f(u.xyxy);", "CF0401", 0)]
    [InlineData("struct S { float f(float3 x) { return x.x; } float f(float2 x) { return x.x; } };", "S s; return s.f(u);", "CF0401", 0)]
    public void メソッドと名前空間の関数の実引数を検査する(string declarations, string body, string id, int expected)
    {
        Assert.Equal(expected, Count(declarations, body, fxc: false, id));
        Assert.Equal(expected, Count(declarations, body, fxc: true, id));
    }

    /// <summary><c>::</c> を付けた呼び出しは、同じ名前のメソッドではなく大域の関数を呼び出す。</summary>
    [Theory]
    [InlineData("::g(1, 1)", 0)]
    [InlineData("g(1, 1)", 1)]
    public void 大域の関数を指定した呼び出しをメソッドと比較しない(string call, int expected)
        => Assert.Equal(expected, Count($"float g(float a, float b) {{ return a; }} struct S {{ float g(float a) {{ return {call}; }} }};", "S s; return s.g(1);", fxc: false, "CF0402"));

    /// <summary>FXC は、メソッドと同じ名前の組み込み関数も呼び出しの候補にする。</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void メソッドと同じ名前の組み込み関数の呼び出しはFXCでは報告しない(bool fxc, int expected)
        => Assert.Equal(expected, Count("struct S { float dot(float a) { return a; } float h() { return dot(float2(1, 1), float2(1, 1)); } };", "S s; return s.h();", fxc, "CF0402"));

    /// <summary>メソッドの <c>out</c> に渡した変数でない値は、FXC ではすべて、DXC ではコード生成に失敗するものだけが誤りになる。</summary>
    [Theory]
    [InlineData("s.f(1.0);", 1, 1)]
    [InlineData("s.f(u.x + 1);", 0, 1)]
    [InlineData("float a; s.f(a);", 0, 0)]
    public void メソッドのoutに渡した変数でない値を検査する(string call, int dxc, int fxc)
    {
        const string declarations = "struct S { void f(out float x) { x = 1; } };";

        Assert.Equal(dxc, Count(declarations, $"S s; {call} return 0;", fxc: false, "CF0403"));
        Assert.Equal(fxc, Count(declarations, $"S s; {call} return 0;", fxc: true, "CF0403"));
    }

    /// <summary>メソッドの <c>out</c> に渡した <c>const</c> の変数は、FXC だけが誤りにする。</summary>
    [Fact]
    public void メソッドのoutに渡したconstの変数はFXCでだけ報告する()
    {
        const string declarations = "struct S { void f(out float x) { x = 1; } };";
        const string body = "S s; const float c = 1; s.f(c); return 0;";

        Assert.Equal(0, Count(declarations, body, fxc: false, "HL0365"));
        Assert.Equal(1, Count(declarations, body, fxc: true, "HL0365"));
    }

    /// <summary><c>out</c>・<c>inout</c> の成分の数が一致しない引数は、コンパイラによって扱いが異なる。</summary>
    [Theory]
    [InlineData("out float2", "float a; f(a); return a;", 0, 1)]
    [InlineData("out float", "float2 a = 0; f(a); return a.x;", 1, 1)]
    [InlineData("out float", "int2 a = 0; f(a); return a.x;", 1, 1)]
    [InlineData("out float", "int2 a = 0; f(a); return 0;", 0, 1)]
    [InlineData("inout float", "int2 a = 0; f(a); return 0;", 1, 1)]
    [InlineData("out uint", "int2 a = 0; f(a); return a.x;", 0, 1)]
    public void 書き戻す引数の成分の数を検査する(string parameter, string body, int dxc, int fxc)
    {
        Assert.Equal(dxc, Count($"void f({parameter} x) {{ x = 1; }}", body, fxc: false, "CF0401"));
        Assert.Equal(fxc, Count($"void f({parameter} x) {{ x = 1; }}", body, fxc: true, "CF0401"));
    }

    /// <summary>組み込み関数は、文字列を受け付けない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 組み込み関数に渡した文字列を報告する(bool fxc)
        => Assert.Equal(1, Count(string.Empty, "return saturate(\"a\");", fxc, "HL0361"));

    /// <summary>Interlocked の関数は、ビットフィールドを操作の対象にできない。</summary>
    [Theory]
    [InlineData("a", 1)]
    [InlineData("b", 0)]
    public void Interlockedに渡したビットフィールドを報告する(string field, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(
            $"struct B {{ uint a : 4; uint b; }}; RWStructuredBuffer<B> r; [numthreads(1, 1, 1)] void main() {{ InterlockedAdd(r[0].{field}, 1); }}", "cs_6_6", fxc: false, "HL0361"));

    /// <summary>符号なしの型に付けた <c>unsigned</c> は、FXC だけが誤りにする。</summary>
    [Theory]
    [InlineData("unsigned uint g;", 1)]
    [InlineData("unsigned int g;", 0)]
    public void 符号なしの型に付けたunsignedはFXCでだけ報告する(string declaration, int fxc)
    {
        Assert.Equal(0, Count(declaration, "return 0;", fxc: false, "HL0358"));
        Assert.Equal(fxc, Count(declaration, "return 0;", fxc: true, "HL0358"));
    }

    /// <summary>FXC は、呼び出されるメソッドと名前空間の関数だけで、値を返さない経路を誤りにする。</summary>
    [Theory]
    [InlineData("struct S { float f(float x) { if (x > 0) return 1; } };", "S s; return s.f(u.x);", 1)]
    [InlineData("struct S { float f(float x) { if (x > 0) return 1; } };", "return 0;", 0)]
    [InlineData("namespace n { float f(float x) { if (x > 0) return 1; } }", "return n::f(u.x);", 1)]
    [InlineData("namespace n { float f(float x) { if (x > 0) return 1; } }", "return 0;", 0)]
    public void FXCでは呼び出されるメソッドの値を返さない経路を報告する(string declarations, string body, int expected)
        => Assert.Equal(expected, Count(declarations, body, fxc: true, "CF0501"));

    private static int Count(string declarations, string body, bool fxc, string id)
        => HlslFileAnalysis.Count($"{declarations} float4 main(float2 u : T) : SV_Target {{ {body} }}", "ps", fxc, id);
}
