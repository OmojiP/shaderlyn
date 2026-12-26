using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang のメソッドの実引数、ジェネリックの型の値、関数でない値の呼び出しと添字の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangCallAndGenericTests
{
    private const string Globals = """
        enum E { A, B }
        enum F { C }
        struct O { int b; }
        struct D : O { int d; }
        struct S
        {
            int a;
            int z(int q) { return q; }
            int w(float3 v) { return 1; }
            int o(O x) { return 1; }
            int e(E x) { return 1; }
            int df(int x, int y = 2) { return x; }
            void ou(out int x) { x = 1; }
            int ov(int x) { return 1; }
            int ov(float3 x) { return 1; }
            T gen<T>(T x) { return x; }
            static int st(float2 p) { return 1; }
        }
        struct G<T> { T v; int get(int i) { return i; } [mutating] void put(T x) { v = x; } }
        T id<T>(T x) { return x; }
        T two<T, U>(T x, U y) { return x; }
        uniform int i; uniform float3 f3; uniform float c3[3];

        """;

    [Theory]
    [InlineData("z(1)", null)]
    [InlineData("z(1.5)", null)]
    [InlineData("z(f3)", "CF0401")]
    [InlineData("z(1, 2)", "CF0402")]
    [InlineData("z()", "CF0402")]
    [InlineData("w(f3.xy)", "CF0401")]
    [InlineData("w(1)", null)]
    [InlineData("o(1)", "CF0401")]
    [InlineData("e(E.A)", null)]
    [InlineData("e(F.C)", "HL0347")]
    [InlineData("df(1)", null)]
    [InlineData("df(1, 2, 3)", "CF0402")]
    [InlineData("ov(f3)", null)]
    [InlineData("ov(f3.xy)", "CF0401")]
    [InlineData("gen(f3)", null)]
    [InlineData("ou(1)", "CF0403")]
    [InlineData("ou(i)", "SG0309")]
    [InlineData("st(f3)", "CF0401")]
    public void メソッドの実引数を検査する(string call, string? expected)
    {
        AssertErrors($"void t() {{ S s = {{}}; s.{call}; }}", expected);
        AssertErrors($"extension S {{ void t() {{ {call}; }} }}", expected);
    }

    [Theory]
    // 同じ名前のグローバル関数・組み込み関数・extension の関数・インターフェイスの既定の実装は、候補に加わる。
    [InlineData("int z(float3 v) { return 1; }\nstruct M { int z(int q) { return q; } int t() { return z(f3); } }", null)]
    [InlineData("struct M { float dot(int q) { return q; } float t() { return dot(f3, f3); } }", null)]
    [InlineData("extension S { int z(float3 v) { return 2; } }\nvoid t() { S s = {}; s.z(f3); }", null)]
    [InlineData("interface I { int z(float3 v) { return 2; } }\nstruct M : I { int z(int q) { return q; } }\nvoid t() { M m = {}; m.z(f3); }", null)]
    [InlineData("interface I { int z(int q); }\nextension<T : I> T { int z(float3 v) { return 2; } }\nstruct M : I { int z(int q) { return q; } }\nvoid t() { M m = {}; m.z(f3); }", null)]
    [InlineData("struct T { int c; }\nstruct M<T> { int z(T q) { return 1; } }\nvoid t() { M<int> m = {}; m.z(1); }", null)]
    [InlineData("void t() { S.st(f3); }", "CF0401")]
    [InlineData("void t() { S.st(f3.xy); }", null)]
    [InlineData("void t() { S.z(1); }", "SG0344")]
    [InlineData("namespace Q { int z(int q) { return 1; } }\nvoid t() { Q.z(f3); }", "CF0401")]
    [InlineData("void t() { G<int> g = {}; g.put(1); g.get(1); }", null)]
    [InlineData("void t() { G<int> g = {}; g.put(f3); }", "SG0392")]
    [InlineData("void t() { G<int> g = {}; g.get(f3); }", "CF0401")]
    public void 呼び出し先の候補を特定する(string source, string? expected) => AssertErrors(source, expected);

    [Theory]
    [InlineData("return 0;", "SG0392")]
    [InlineData("return f3;", "SG0392")]
    [InlineData("return true;", "SG0392")]
    [InlineData("T y = 0; return x;", "SG0392")]
    [InlineData("int q = x; return x;", "CF0410")]
    [InlineData("int q = (int)x; return x;", "SG0392")]
    [InlineData("return x + 1;", "SG0301")]
    [InlineData("x += 1; return x;", "SG0301")]
    [InlineData("float q = x[0]; return x;", "SG0301")]
    [InlineData("float q = x.y; return x;", "CF0312")]
    [InlineData("T y = x; T u[2]; u[0] = y; return u[0];", null)]
    [InlineData("T y = x + x; y = y * T(2); return y;", null)]
    public void ジェネリックの型の値を検査する(string body, string? expected)
        => AssertErrors($"T t<T : IArithmetic>(T x) {{ {body} }}", expected);

    [Theory]
    [InlineData("id<int>(1.5)", null)]
    [InlineData("id<int>(f3)", "SG0392")]
    [InlineData("id<int>(o)", "SG0392")]
    [InlineData("id<O>(d)", null)]
    [InlineData("id<O>(1)", "SG0392")]
    [InlineData("id<E>(1)", "SG0392")]
    [InlineData("two<int, O>(1, o)", null)]
    [InlineData("two<int, O>(o, 1)", "SG0392")]
    [InlineData("two<int>(1, o)", null)]
    [InlineData("float3(o)", "SG0392")]
    [InlineData("(S)o", "SG0392")]
    [InlineData("o[0]", "SG0301")]
    [InlineData("i[0]", "SG0301")]
    [InlineData("f3()", "HL0410")]
    [InlineData("o.b()", "SG0301")]
    [InlineData("f3.rx", null)]
    [InlineData("float(c3)", "SG0392")]
    [InlineData("c3[0]", null)]
    public void 型引数を書いた呼び出しと値の使い方を検査する(string expression, string? expected)
        => AssertErrors($"void t() {{ O o = {{}}; D d; d.d = 1; d.b = 1; let q = {expression}; }}", expected);

    [Theory]
    [InlineData("struct M { int v; __subscript(int k) -> int { get { return v; } } }\nvoid t() { M m = {}; int q = m[0]; }")]
    [InlineData("struct M { int operator()(int x) { return x; } }\nvoid t() { M m; int q = m(1); }")]
    [InlineData("int t<T>(T x) where T == int { return x; }")]
    [InlineData("int t<T : IArray<int>>(T x) { return x[0]; }")]
    [InlineData("typealias A3 = int[3];\nvoid t() { A3 a = { 1, 2, 3 }; a[0] = 1; }")]
    [InlineData("typedef int A2[2];\ntypedef int[3] A3;\nvoid t() { A2 a; a[0] = 1; A3 b; b[0] = 1; }")]
    [InlineData("void t() { float1x1 m = 1; float q = m[0][0]; }")]
    [InlineData("interface IM<T> { }\nstruct M<int N, T : IM<float[1 + N]>> { float f(float x) { float y = x * 2.0; return x * float(1 + N); } }")]
    [InlineData("interface IC<T> { T get(int i); }\nfloat t<C : IC<float>>(C c) { float q = 0.0; q += c.get(1); return q; }")]
    [InlineData("int t<int N>() { return 5 / N; }")]
    [InlineData("void t(functype(int) -> int g) { g(1); }")]
    public void 宣言された使い方を報告しない(string source) => AssertErrors(source, null);

    private static void AssertErrors(string source, string? expected)
    {
        SourceText text = SourceText.From($"{Globals}{source}\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) {{ }}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        string[] ids = [.. diagnostics.Concat(compilation.Programs.SelectMany(p => p.Tree.Diagnostics)).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct()];
        Assert.Equal(expected is null ? [] : [expected], ids);
    }
}
