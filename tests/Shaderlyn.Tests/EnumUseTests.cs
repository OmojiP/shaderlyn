namespace Shaderlyn.Tests;

/// <summary>列挙型の値と名前 (HL0408・CF0314) と、<c>enum</c> を付けた型の構文の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 の結果。</remarks>
public sealed class EnumUseTests
{
    private const string Pixel = " float4 main(float4 v : V, uint n : N) : SV_Target { ";
    private const string Constants = "uint g; static const int SC = 3; static const float SF = 2; static const int2 V2 = { 1, 2 }; int fn(int a) { return a; } enum class C { CA, CB }; ";

    [Theory]
    [InlineData("1", 0, 0)]
    [InlineData("SC * 2", 0, 0)]
    [InlineData("true", 0, 0)]
    [InlineData("A + 1", 0, 0)]
    [InlineData("(int)1.5", 0, 0)]
    [InlineData("SC > 2 ? 1 : 2", 0, 0)]
    [InlineData("(int)C::CB", 0, 0)]
    [InlineData("(uint)SF", 0, 1)]
    [InlineData("1.5", 1, 1)]
    [InlineData("SF", 1, 1)]
    [InlineData("g", 1, 1)]
    [InlineData("B", 1, 1)]
    [InlineData("C::CA", 1, 1)]
    [InlineData("V2.x", 1, 1)]
    [InlineData("fn(1)", 1, 1)]
    [InlineData("1 / 0", 1, 1)]
    public void 列挙子の値を検査する(string value, int plain, int scoped)
    {
        Assert.Equal(plain, HlslFileAnalysis.Count($"{Constants}enum M {{ A, X = {value}, B }};{Pixel}return v; }}", "ps", fxc: false, "HL0408"));
        Assert.Equal(scoped, HlslFileAnalysis.Count($"{Constants}enum class M {{ A, X = {value}, B }};{Pixel}return v; }}", "ps", fxc: false, "HL0408"));
    }

    [Theory]
    [InlineData("enum M", "4294967295", 0)]
    [InlineData("enum M", "2147483647", 0)]
    [InlineData("enum M : uint", "-1", 1)]
    [InlineData("enum M : uint", "2147483647", 0)]
    [InlineData("enum class M", "2147483647", 1)]
    [InlineData("enum class M", "4294967295", 0)]
    public void 値を省略した列挙子の範囲を検査する(string type, string value, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"{type} {{ X = {value}, Y }};{Pixel}return v; }}", "ps", fxc: false, "HL0408"));

    [Theory]
    [InlineData("enum M { A, B };", "switch ((M)n) { case A: v = 0; break; }", 0)]
    [InlineData("enum M { A, B };", "switch ((M)n) { case 0: v = 0; break; }", 1)]
    [InlineData("enum M { A, B };", "switch (n) { case A: v = 0; break; }", 0)]
    [InlineData("enum class M { A, B };", "switch (n) { case M::A: v = 0; break; }", 1)]
    [InlineData("enum M { A }; enum O { X };", "switch ((M)n) { case X: v = 0; break; }", 1)]
    [InlineData("enum class M { A = 1 };", "float x[2] = { 1, 2 }; v.x = x[M::A];", 1)]
    [InlineData("enum M { A = 1 };", "float x[2] = { 1, 2 }; v.x = x[A];", 0)]
    [InlineData("enum class M { A = 2 };", "float x[M::A];", 1)]
    [InlineData("enum class M { A = 2 };", "float x[(int)M::A];", 0)]
    [InlineData("enum M { A };", "int m = M.A;", 1)]
    [InlineData("enum M { A };", "int m = M::A;", 0)]
    [InlineData("enum M { A };", "enum M m = A;", 0)]
    [InlineData("enum M { A };", "enum K m;", 1)]
    public void 列挙型の値を使用できない場所を報告する(string declaration, string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"{declaration}{Pixel}{body} return v; }}", "ps", fxc: false, "HL0408"));

    [Theory]
    [InlineData("enum M { A, A };", 1)]
    [InlineData("enum M { A }; enum N2 { A };", 1)]
    [InlineData("enum M { A }; static int A = 1;", 1)]
    [InlineData("enum M { A }; void A() { }", 1)]
    [InlineData("enum M { A }; enum M { B };", 1)]
    [InlineData("enum class M { A, A };", 1)]
    [InlineData("enum class M { A }; enum N2 { A };", 0)]
    [InlineData("enum M { A }; struct A { int x; };", 0)]
    [InlineData("enum M { A }; float4 h(float A) { return A; }", 0)]
    [InlineData("enum M { M };", 0)]
    [InlineData("namespace N1 { enum M { A }; } enum M2 { A };", 0)]
    public void 列挙型の名前の重複を報告する(string declaration, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"{declaration}{Pixel}return v; }}", "ps", fxc: false, "CF0314"));

    [Theory]
    [InlineData("enum M { A } m;", "int x = m;")]
    [InlineData("enum M { A }; enum M f() { return A; }", "enum M m = f();")]
    [InlineData("enum M { A }; void f(enum M m) { }", "f(A);")]
    [InlineData("enum M { A }; static enum M m = A;", "const enum M k = A;")]
    [InlineData("enum class M { A }; struct S { enum M m; };", "enum M m = M::A;")]
    [InlineData("enum M { A };", "int i = (enum M)1;")]
    [InlineData("", "enum M { A } m = A; int x = m;")]
    public void enumを付けた型の名前を受け付ける(string declaration, string body)
        => Assert.Empty(HlslFileAnalysis.Analyze($"{declaration}{Pixel}{body} return v; }}", "ps", fxc: false).Where(d => d.Severity == Core.Diagnostics.DiagnosticSeverity.Error));
}
