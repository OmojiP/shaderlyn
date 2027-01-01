namespace Shaderlyn.Tests;

/// <summary>HLSL の値を返さない経路 (CF0501) と、メソッドの中の値の変換の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class HlslReturnFlowTests
{
    private const string Declarations = "static const int N = 4; static const bool T = true;\n";

    private const string Main = "\nfloat4 main(float a : A, nointerpolation int b : B) : SV_Target { return f(a, b); }\n";

    /// <summary>関数の本体と、DXC・FXC が誤りにするか。</summary>
    public static TheoryData<string, bool, bool> Bodies => new()
    {
        { "while (x > 0) { return 1; }", true, true },
        { "while (x > 0) { x -= 1; }", true, true },
        { "while (x > 0) { if (x > 1) return 1; x -= 1; }", true, true },
        { "while (true) { if (x > 0) return 1; x++; }", false, false },
        { "while (true) { if (x > 0) break; x++; }", true, true },
        { "while (true) { return 1; }", false, false },
        { "while (1) { if (x > 0) return 1; x++; }", false, false },
        { "while (T) { if (x > 0) return 1; x++; }", false, false },
        { "while (!false) { if (x > 0) return 1; x++; }", false, false },
        { "for (int i = 0; i < 4; i++) { return 1; }", true, false },
        { "for (int i = 0; i < 4; i++) { x++; }", true, true },
        { "for (int i = 0; i < 4; i++) { if (x > i) return 1; }", true, true },
        { "for (int i = 0; i < n; i++) { return 1; }", true, true },
        { "for (int i = 0; i < n; i++) { if (x > i) return 1; }", true, true },
        { "for (int i = 0; i < 4; i++) { if (i == 2) return 1; }", true, false },
        { "for (int i = 0; i < 4; i++) { if (x > 0) return 1; else return 2; }", true, false },
        { "for (int i = 0; i < 4; i++) { if (i == 3) return 1; else x++; }", true, false },
        { "for (int i = 0; i < 4; i++) { if (x > 0) break; return 1; }", true, true },
        { "for (;;) { if (x > 0) return 1; x++; }", false, false },
        { "for (;;) { if (x > 0) break; x++; }", true, true },
        { "for (int i = 0; ; i++) { if (x > i) return 1; }", false, false },
        { "for (int i = 0; true; i++) { if (x > i) return 1; }", false, false },
        { "do { return 1; } while (x > 0);", false, false },
        { "do { x -= 1; } while (x > 0);", true, true },
        { "do { if (x > 1) return 1; x -= 1; } while (x > 0);", true, true },
        { "do { if (x > 1) break; return 1; } while (x > 0);", true, true },
        { "do { if (x > 1) return 1; x += 1; } while (true);", false, false },
        { "do { x += 1; continue; return 1; } while (x < 0);", true, true },
        { "do { if (x > 1) continue; return 1; } while (x < 0);", true, true },
        { "do { x += 1; } while (false);", true, true },
        { "do { return 1; } while (false);", false, false },
        { "while (true) { if (x > 0) { while (x > 1) { x--; break; } return 1; } x++; }", false, false },
        { "while (true) { for (;;) { break; } if (x > 0) return 1; x++; }", false, false },
        { "switch (n) { case 0: return 1; }", true, true },
        { "switch (n) { case 0: return 1; default: return 2; }", false, false },
        { "switch (n) { case 0: break; default: return 2; }", true, true },
        { "switch (n) { case 0: case 1: return 2; default: return 3; }", false, false },
        { "switch (n) { case 0: return 1; default: break; }", true, true },
        { "switch (n) { case 0: x = 1; break; case 1: x = 2; break; }", true, true },
        { "switch (n) { default: return 1; case 0: return 2; }", false, false },
        { "switch (n) { default: x++; return 1; case 0: x--; return 2; }", false, false },
        { "switch (n) { case 0: if (x > 0) return 1; else return 2; default: return 3; }", false, false },
        { "switch (n) { case 0: if (x > 0) break; return 2; default: return 3; }", true, true },
        { "switch (n) { case 0: { return 1; } default: { return 2; } }", false, false },
        { "switch (n) { case 0: { break; } default: { return 2; } }", true, true },
        { "switch (n) { default: return 1; }", false, false },
        { "switch (n) { case 0: for (int i = 0; i < 4; i++) { if (x > i) break; } return 1; default: return 2; }", false, false },
        { "switch (0) { case 0: return 1; }", false, false },
        { "if (true) return 1;", false, false },
        { "if (false) x++; else return 1;", false, false },
        { "if (1) return 1;", false, false },
        { "if (T) return 1;", false, false },
        { "if (N > 3) return 1;", false, false },
        { "if (N == 4) return 1;", false, false },
        { "if (N) return 1;", false, false },
        { "if (false) return 1;", true, true },
        { "if (true) x++; else return 1;", true, true },
        { "if (!false) return 1;", false, false },
        { "if (true && true) return 1;", false, false },
        { "if (x > 0 || true) return 1;", false, false },
        { "if (true || x > 0) return 1;", false, false },
        { "if (N < 3) return 1;", true, true },
        { "if (0.5) return 1;", false, false },
        { "const bool c = true; if (c) return 1;", false, false },
        { "bool c = true; if (c) return 1;", true, false },
        { "if (x > 0) return 1; if (x <= 0) return 2;", true, true },
        { "{ return 1; }", false, false },
        { "{ if (x > 0) return 1; } { return 2; }", false, false },
        { "if (x > 0) { return 1; } else if (x < 0) { return 2; }", true, true },
        { "if (x > 0) { return 1; } else if (x < 0) { return 2; } else { return 3; }", false, false },
        { "return 1; x++;", false, false },
        { "if (x > 0) { while (true) { if (x > 0) return 1; x++; } } else return 2;", false, false },
        { "[unroll] for (int i = 0; i < 4; i++) { return 1; }", true, false },
        { "[loop] for (int i = 0; i < 4; i++) { return 1; }", true, false },
        { "for (int i = 0; i < N; i++) { return 1; }", true, false },
        { "for (uint i = 0; i < 4; ++i) { x += i; if (x > 3) return x; }", true, true },
        { "int i = 0; while (i < 4) { i++; return 1; }", true, false },
        { "for (int i = 3; i >= 0; i--) { return i; }", true, false },
    };

    [Theory]
    [MemberData(nameof(Bodies))]
    public void 値を返さない経路をコンパイラと同じ場合に報告する(string body, bool dxc, bool fxc)
    {
        string code = Declarations + "float f(float x, int n) { " + body + " }" + Main;
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "ps", fxc: false, "CF0501") > 0);
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "ps", fxc: true, "CF0501") > 0);
    }

    /// <summary>FXC は、呼び出しが渡す定数と、書き換えない変数の値を展開してから判定する。</summary>
    [Theory]
    [InlineData("float g(float x, int n) { if (n == 4) return 1; }", "g(x, 4)", false)]
    [InlineData("float g(float x, int n) { if (n == 4) return 1; }", "g(x, n)", true)]
    [InlineData("static bool B = true; float g(float x) { if (B) return 1; }", "g(x)", false)]
    [InlineData("bool B; float g(float x) { if (B) return 1; }", "g(x)", true)]
    [InlineData("bool t() { return true; } float g(float x) { if (t()) return 1; }", "g(x)", false)]
    [InlineData("bool B; bool t() { return B; } float g(float x) { if (t()) return 1; }", "g(x)", true)]
    [InlineData("float g(float x) { bool h = false; h = x > 0; if (h) return 1; }", "g(x)", true)]
    public void FXCが展開する値は定数かもしれないものとして扱う(string function, string call, bool fxc)
    {
        string code = function + " float f(float x, int n) { return " + call + "; }" + Main;
        Assert.Equal(1, HlslFileAnalysis.Count(code, "ps", fxc: false, "CF0501"));
        Assert.Equal(fxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: true, "CF0501"));
    }

    [Theory]
    [InlineData("struct S { float m(float x) { if (x > 0) return 1; } };", "CF0501")]
    [InlineData("namespace A { float m(float x) { } }", "CF0501")]
    [InlineData("template<typename T> float m(T x) { } float c() { return m(1.0f); }", "CF0501")]
    [InlineData("template<typename T> vector<T, 2> m(T x) { } float2 c() { return m(1.0f); }", "CF0501")]
    [InlineData("template<typename T> float m(T x) { }", null)]
    [InlineData("template<typename T> T m() { } void c() { m<void>(); }", null)]
    [InlineData("struct S { float3 m(float2 p) { return p; } };", "CF0411")]
    [InlineData("void g(float x) { } void f(float x) { return g(x); }", null)]
    [InlineData("float g(float x) { return x; } void f(float x) { return g(x); }", "CF0411")]
    [InlineData("struct S { float2 v; float3 m() { return v; } };", "CF0411")]
    [InlineData("struct S { float2 v; float3 m() { float3 r = v; return r; } };", "CF0410")]
    [InlineData("struct S { float2 v; float3 m(); }; float3 S::m() { return v; }", "CF0411")]
    [InlineData("float3 v; struct B { float2 v; }; struct S : B { float3 m() { return v; } };", "CF0411")]
    [InlineData("float2 v; struct S { float3 m() { return v; } };", "CF0411")]
    [InlineData("float2 v; struct S { float3 v; float3 m() { return v; } };", null)]
    [InlineData("struct S { float2 v; float3 m() { float3 v = 0; return v; } };", null)]
    [InlineData("template<typename T> struct S { T v; float3 m() { return v; } };", null)]
    public void メソッドと名前空間の中の関数も検査する(string declarations, string? id)
    {
        string[] reported = [.. HlslFileAnalysis.Analyze(declarations + "\nfloat4 main() : SV_Target { return 0; }", "ps", fxc: false).Select(d => d.Id).Where(i => i.StartsWith("CF0", StringComparison.Ordinal))];
        Assert.Equal(id is null ? [] : [id], reported);
    }
}
