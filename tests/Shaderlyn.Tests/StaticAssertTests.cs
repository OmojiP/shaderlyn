namespace Shaderlyn.Tests;

/// <summary><c>_Static_assert</c> (HL0396)、テンプレートと名前空間の再帰 (HL0366)、<c>ConstantBuffer&lt;T&gt;</c> の変換 (HL0381) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class StaticAssertTests
{
    private const string Main = "float4 main(uint k : K) : SV_Target { return 0; }";

    [Theory]
    [InlineData("", "1 == 2", true)]
    [InlineData("", "1 == 1", false)]
    [InlineData("", "0.5", false)]
    [InlineData("static const int A = 2;", "A == 3", true)]
    [InlineData("static const int A = 2;", "A == 2", false)]
    [InlineData("static const int A = 2; int g;", "A == 1 && g == 1", true)]
    [InlineData("static const int A = 2; int g;", "A == 2 || g == 1", false)]
    [InlineData("static const int A = 2; int g;", "g == 1 || A == 2", true)]
    [InlineData("static const int A = 2; int g;", "A == 1 ? g : 1", false)]
    [InlineData("const int A = 2;", "A == 2", true)]
    [InlineData("static int A = 2;", "A == 2", true)]
    [InlineData("static const float A = 2;", "A == 2", true)]
    [InlineData("static const int2 A = 2;", "A.x == 2", true)]
    [InlineData("static const int A[1] = { 1 };", "A[0] == 1", true)]
    [InlineData("static const float F = 1; static const int A = F;", "A == 1", true)]
    [InlineData("int f() { return 1; }", "f() == 1", true)]
    [InlineData("", "abs(1)", true)]
    [InlineData("", "min(1, 2) == 1", false)]
    [InlineData("", "asuint(1.0)", false)]
    [InlineData("static const uint A = 3;", "A - 4 > 0", false)]
    [InlineData("static const uint A = -1;", "A > 5", false)]
    [InlineData("", "0u - 1u > 5", false)]
    [InlineData("", "sizeof(float3x4) == 48", false)]
    [InlineData("", "sizeof(float3x4) == 64", true)]
    [InlineData("struct S { float a[3]; float3 b; };", "sizeof(S) == 24", false)]
    [InlineData("struct S { float a[3]; float3 b; };", "sizeof(S) == 32", true)]
    [InlineData("struct S { uint a : 4; uint b : 4; };", "sizeof(S) == 4", false)]
    [InlineData("static const float v[] = { 1, 2, 3 };", "sizeof(v) / sizeof(v[0]) == 3", false)]
    [InlineData("enum E { X = 1, Y };", "Y == 2", false)]
    [InlineData("enum E { X = 1, Y };", "Y == 3", true)]
    public void 条件の値を検査する(string globals, string condition, bool reported)
    {
        Assert.Equal(reported ? 1 : 0, HlslFileAnalysis.Count($"{globals} _Static_assert({condition}, \"m\"); {Main}", "ps", fxc: false, "HL0396"));
        Assert.Equal(reported ? 1 : 0, HlslFileAnalysis.Count($"{globals} void unused() {{ _Static_assert({condition}, \"m\"); }} {Main}", "ps", fxc: false, "HL0396"));
    }

    [Theory]
    [InlineData("_Static_assert(1 == 1, 1);", true)]
    [InlineData("_Static_assert(1 == 1);", false)]
    [InlineData("struct S { int a; _Static_assert(1 == 2, \"m\"); };", true)]
    [InlineData("static const int N = 3; struct S { static const int N = 2; _Static_assert(N == 2, \"m\"); };", false)]
    [InlineData("template<typename T> void f() { _Static_assert(1 == 2, \"m\"); }", true)]
    [InlineData("template<typename T> void f() { _Static_assert(sizeof(T) == 2, \"m\"); }", false)]
    [InlineData("template<int N> void f() { const int M = N; _Static_assert(M == 2, \"m\"); }", false)]
    [InlineData("void f(int x) { const int A = x; _Static_assert(A == 2, \"m\"); }", true)]
    public void 表明の書き方と場所を検査する(string code, bool reported)
        => Assert.Equal(reported ? 1 : 0, HlslFileAnalysis.Count($"{code} {Main}", "ps", fxc: false, "HL0396"));

    [Fact]
    public void 使用できない環境の表明を報告する()
    {
        Assert.Equal(1, HlslFileAnalysis.Count($"_Static_assert(1, \"m\"); {Main}", "ps", fxc: true, "HL0003"));
        Assert.Equal(0, HlslFileAnalysis.Count($"_Static_assert(1, \"m\"); {Main}", "ps", fxc: false, "HL0003"));
        Assert.Equal(1, HlslFileAnalysis.Count($"static_assert(1, \"m\"); {Main}", "ps", fxc: false, "HL0003"));
    }

    [Theory]
    [InlineData("template<int N> int f() { return N > 0 ? f<N - 1>() : 0; } template<> int f<0>() { return 0; }")]
    [InlineData("template<int N> int f() { return f<(N > 1)>() + f<N / 2>(); }")]
    public void 本体の中で自分の名前を型引数付きで呼び出せる(string code)
        => Assert.Equal(0, HlslFileAnalysis.Count($"{code} {Main}", "ps", fxc: false, "CF0001"));

    [Theory]
    [InlineData("namespace N { int f(int x) { return x > 0 ? f(x - 1) : 0; } }", "N::f(k)", 1)]
    [InlineData("namespace N { int f(int x) { return x > 0 ? N::f(x - 1) : 0; } }", "N::f(k)", 1)]
    [InlineData("int f(int x) { return x; } namespace N { int f(int x) { return ::f(x - 1); } }", "N::f(k)", 0)]
    [InlineData("namespace P { int f(int x) { return x; } } namespace N { int f(int x) { return P::f(x - 1); } }", "N::f(k)", 0)]
    [InlineData("struct S { static int f(int x) { return x > 0 ? S::f(x - 1) : 0; } };", "S::f(k)", 1)]
    [InlineData("struct S { static int f(int x) { return x; } }; struct T { static int f(int x) { return S::f(x); } };", "T::f(k)", 0)]
    [InlineData("template<typename T> T f(T x) { return x > 0 ? f<T>(x - 1) : x; }", "f<int>(k)", 1)]
    [InlineData("template<typename T> T f(T x) { return f<T>(x); }", "0", 0)]
    [InlineData("template<int N> int f(int x) { return f<N>(x - 1); }", "f<3>(k)", 1)]
    [InlineData("template<int N> int f(int x) { return f<N - 1>(x); } template<> int f<0>(int x) { return x; }", "f<3>(k)", 0)]
    public void 名前空間と静的なメソッドとテンプレートの再帰を報告する(string functions, string call, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"{functions} float4 main(uint k : K) : SV_Target {{ return {call}; }}", "ps", fxc: false, "HL0366"));

    [Theory]
    [InlineData("A s = c;", false, false)]
    [InlineData("A s = (A)c;", false, false)]
    [InlineData("float s = c.a;", false, false)]
    [InlineData("A2 s = c;", true, false)]
    [InlineData("A2 s = (A2)c;", true, false)]
    [InlineData("B s = c;", true, true)]
    [InlineData("float s = c;", true, true)]
    [InlineData("float s = (float)c;", true, false)]
    [InlineData("float4 s = float4(f);", true, false)]
    [InlineData("float4 s = f;", true, true)]
    [InlineData("g(c);", true, false)]
    public void ConstantBufferの変換を検査する(string statement, bool dxc, bool fxc)
    {
        string code = "struct A { float a; float b; }; struct A2 { float a; float b; }; struct B { float3 a; }; struct F { float4 a; };"
            + $" ConstantBuffer<A> c; ConstantBuffer<F> f; void g(A2 x) {{ }} float4 main() : SV_Target {{ {statement} return 0; }}";
        Assert.Equal(dxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0381"));
        Assert.Equal(fxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps_5_1", fxc: true, "HL0381"));
    }

    [Theory]
    [InlineData("c + 1", "HL0357")]
    [InlineData("c == 1", "HL0357")]
    [InlineData("c.a + 1", null)]
    public void ConstantBufferへの演算子を報告する(string expression, string? id)
    {
        string code = $"struct A {{ float a; }}; ConstantBuffer<A> c; float4 main() : SV_Target {{ return {expression}; }}";
        Assert.Equal(id is null ? 0 : 1, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0357"));
        Assert.Equal(id is null ? 0 : 1, HlslFileAnalysis.Count(code, "ps_5_1", fxc: true, "HL0357"));
    }
}
