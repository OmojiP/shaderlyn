using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>あいまいな呼び出し (HL0378) と、値を渡す向きの違う多重定義 (CF0314) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class AmbiguousCallTests
{
    private static bool Reports(string declarations, string statement, bool fxc)
    {
        ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze(
            $"RWBuffer<float> O; {declarations} [numthreads(1, 1, 1)] void main() {{ bool b = true; int i = 1; uint u = 1; half h = 1; float v = 1; float3 v3 = 1; float4 v4 = 1; float2x2 m = 1; {statement} O[0] = v; }}\n",
            "cs",
            fxc);
        Assert.All(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), d => Assert.Equal("HL0378", d.Id));
        return diagnostics.Any(d => d.Id == "HL0378");
    }

    /// <summary>2 つの多重定義の、仮引数の型と実引数。</summary>
    [Theory]
    // リテラル
    [InlineData("half x", "float x", "0.5", true)]
    [InlineData("half x", "float x", "0.5f", false)]
    [InlineData("half x", "float x", "(1.0 / 3)", true)]
    [InlineData("half x", "float x", "sqrt(2.0)", true)]
    [InlineData("half x", "float x", "b ? 1.0 : 2.0", true)]
    [InlineData("half3 x", "float3 x", "0.5", true)]
    [InlineData("int x", "uint x", "1", true)]
    [InlineData("int x", "uint x", "-1", true)]
    [InlineData("int x", "uint x", "~1", true)]
    [InlineData("int x", "uint x", "1u", false)]
    [InlineData("int x", "uint x", "(int)1", false)]
    [InlineData("int x", "float x", "1", false)]
    // 変数
    [InlineData("int x", "uint x", "b", true)]
    [InlineData("int x", "uint x", "v", true)]
    [InlineData("int x", "float x", "u", false)]
    [InlineData("half x", "float x", "i", false)]
    [InlineData("int x", "min16float x", "h", true)]
    // 最小精度
    [InlineData("min10float x", "float x", "h", false)]
    [InlineData("min10float x", "min16float x", "v", true)]
    [InlineData("min12int x", "int x", "u", false)]
    [InlineData("min12int x", "min16int x", "i", true)]
    [InlineData("min10float x", "min12int x", "1.0", false)]
    // 形
    [InlineData("float4 x", "float2x2 x", "v4", true)]
    [InlineData("float x", "float2 x", "v3", true)]
    [InlineData("float x", "float2 x", "v", false)]
    [InlineData("float3 x", "float4 x", "v", true)]
    // 複数の引数の費用の和
    [InlineData("float x, int y", "int x, float y", "i, i", true)]
    [InlineData("float x, int y", "int x, float y", "v, v", true)]
    [InlineData("float x, int y", "int x, float y", "v, i", false)]
    [InlineData("half x, half y", "float x, int y", "h, h", false)]
    // 値を渡す向き
    [InlineData("float x", "inout float x", "v", true)]
    [InlineData("inout int x", "inout uint x", "v", true)]
    [InlineData("uint x", "inout uint x", "v", false)]
    // 既定値
    [InlineData("float x", "float x, float y = 0", "v", true)]
    [InlineData("float x", "float x, float y = 0", "v, v", false)]
    public void Compares_conversion_costs(string first, string second, string arguments, bool ambiguous)
    {
        string declarations = $"float f({first}) {{ return 1; }} float f({second}) {{ return 2; }}";
        Assert.Equal(ambiguous, Reports(declarations, $"v = f({arguments});", fxc: false));
        Assert.Equal(ambiguous, Reports(declarations, $"v = f({arguments});", fxc: true));
    }

    [Theory]
    [InlineData("float f(const float x); float f(float x) { return 2; }", "v = f(v);")]
    [InlineData("float f(precise float x); float f(float x) { return 2; }", "v = f(v);")]
    [InlineData("float f(row_major float2x2 x); float f(float2x2 x) { return 2; }", "v = f(m);")]
    public void Modifiers_distinguish_functions_only_in_fxc(string declarations, string statement)
    {
        Assert.True(Reports(declarations, statement, fxc: true));
        Assert.False(Reports(declarations, statement, fxc: false));
    }

    [Theory]
    // 後の宣言は候補にならない
    [InlineData("float f(half x) { return 1; } float t() { return f(0.5); } float f(float x) { return 2; }", false)]
    [InlineData("float f(half x) { return 1; } float f(float x) { return 2; } static float s = f(0.5);", true)]
    // より優先される候補がある
    [InlineData("float f(int x) { return 1; } float f(uint x) { return 2; } float f(bool x) { return 3; } float t(bool b) { return f(b); }", false)]
    // 候補の間で同じ型の仮引数
    [InlineData("struct A { float a; }; float f(A x, half y) { return 1; } float f(A x, float y) { return 2; } float t() { A a = (A)0; return f(a, 0.5); }", true)]
    // メソッドは、宣言の順序に関係なく候補になる
    [InlineData("struct Q { float k() { return g(1); } float g(int a) { return 1; } float g(uint a) { return 2; } };", true)]
    [InlineData("struct Q { float g(int a) { return 1; } float g(uint a) { return 2; } }; float t() { Q q; return q.g(1); }", true)]
    [InlineData("struct Q { float g(int a) { return 1; } }; struct R : Q { float g(uint a) { return 2; } }; float t() { R q; return q.g(1); }", false)]
    public void Finds_candidates(string declarations, bool ambiguous)
    {
        Assert.Equal(ambiguous, Reports(declarations, string.Empty, fxc: false));
        Assert.Equal(ambiguous, Reports(declarations, string.Empty, fxc: true));
    }

    [Fact]
    public void Conditional_overloads_are_ambiguous_only_when_both_exist()
    {
        const string Exclusive = "\n#ifdef LOW\nfloat f(half x) { return 1; }\n#else\nfloat f(float x) { return 2; }\n#endif\n";
        Assert.False(Reports(Exclusive, "v = f(0.5);", fxc: false));
    }

    [Theory]
    [InlineData("float f(float x) { return 1; } float f(inout float x) { return 2; }", false, false)]
    [InlineData("float f(float x) { return 1; } float f(in float x) { return 2; }", true, true)]
    [InlineData("float f(float x) { return 1; } float f(const float x) { return 2; }", true, false)]
    public void Direction_distinguishes_definitions(string declarations, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, Has("CF0314", declarations, fxc: false));
        Assert.Equal(fxc, Has("CF0314", declarations, fxc: true));
    }

    [Fact]
    public void Number_is_not_accepted_as_array()
    {
        const string Code = "float f(float x[2]) { return x[0]; } float t() { float2 v = 1; return f(v); }";
        Assert.True(Has("CF0405", Code, fxc: false));
        Assert.True(Has("CF0405", Code, fxc: true));
    }

    private static bool Has(string id, string code, bool fxc)
        => HlslFileAnalysis.Analyze(code + " [numthreads(1, 1, 1)] void main() { }\n", "cs", fxc).Any(d => d.Id == id);
}
