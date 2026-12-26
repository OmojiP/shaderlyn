using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の利用者の演算子、property、__subscript、バッファの要素、ラムダ式、微分した関数、defer の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangMemberTypeTests
{
    private const string Globals = """
        enum E { A, B }
        struct N { int a; }
        struct D : N { int c; }
        struct V { float x; float y; }
        V operator+(V a, V b) { return a; }
        V operator*(V a, float b) { return a; }
        struct P { int _v; property int v { get { return _v; } set { _v = newValue; } } property w : float3 { get { return 1; } } }
        struct S { int a; __subscript(int i) -> int { get { return a; } set { a = newValue; } } }
        [Differentiable] float sq(float x) { return x * x; }
        [Differentiable] float mul2(float x, float y) { return x * y; }
        uniform int i; uniform float f; uniform bool b; uniform float2 f2; uniform float3 f3;
        static const int sk = 1;
        ByteAddressBuffer ba; RWByteAddressBuffer rb; StructuredBuffer<N> sb;
        AppendStructuredBuffer<N> ap; AppendStructuredBuffer<float3> a3; ConsumeStructuredBuffer<float3> c3;

        """;

    [Theory]
    [InlineData("V q = p + p;", null)]
    [InlineData("V q = p * i;", null)]
    [InlineData("V q = p + 1;", "SG0301")]
    [InlineData("V q = 2 * p;", "SG0301")]
    [InlineData("p += p;", "SG0301")]
    [InlineData("p = (p + p) * 2;", null)]
    [InlineData("float q = p + p;", "SG0392")]
    [InlineData("int q = n + n;", "SG0301")]
    public void 利用者の演算子が受け付ける型を検査する(string statement, string? expected) => AssertErrors(statement, expected);

    [Theory]
    [InlineData("P q; q.v = 1.5;", null)]
    [InlineData("P q; q.v = f3;", "SG0392")]
    [InlineData("P q; float3 r = q.w;", null)]
    [InlineData("P q; float2 r = q.w;", "SG0392")]
    [InlineData("S q; q[f] = 1;", null)]
    [InlineData("S q; q[0] = f3;", "SG0392")]
    [InlineData("S q; q[f3] = 1;", "SG0392")]
    [InlineData("Optional<int> q = none; int z = q.val;", "CF0312")]
    [InlineData("Tuple<int, float> q = makeTuple(1, 2.0); float z = q._1;", null)]
    [InlineData("Tuple<int, float> q = makeTuple(1, 2.0); int z = q._2;", "CF0312")]
    public void メンバーの型を検査する(string statement, string? expected) => AssertErrors(statement, expected);

    [Theory]
    [InlineData("ap.Append(n);", null)]
    [InlineData("ap.Append({ 1 });", null)]
    [InlineData("ap.Append(d);", null)]
    [InlineData("ap.Append(1);", "SG0392")]
    [InlineData("a3.Append(1);", null)]
    [InlineData("a3.Append(f2);", "SG0392")]
    [InlineData("float3 q = c3.Consume();", null)]
    [InlineData("float2 q = c3.Consume();", "SG0392")]
    [InlineData("N q = sb.Load(0);", null)]
    [InlineData("N q = sb.Load(f);", "SG0391")]
    [InlineData("N q = sb.Load();", "SG0391")]
    [InlineData("int q = ba.Load(f);", null)]
    [InlineData("N q = ba.Load<N>(f2);", "SG0391")]
    [InlineData("rb.Store(0, n);", null)]
    [InlineData("rb.Store(0);", "SG0391")]
    [InlineData("printf(\"%d\", i);", null)]
    [InlineData("printf(i);", "SG0391")]
    public void バッファの要素と位置の型を検査する(string statement, string? expected) => AssertErrors(statement, expected);

    [Theory]
    [InlineData("let g = (int x, float3 y) => x; int q = g(1, 1);", null)]
    [InlineData("let g = (int x, float3 y) => x; int q = g(1, f2);", "SG0392")]
    [InlineData("let g = (int x) => x; int q = g();", "CF0402")]
    [InlineData("let q = fwd_diff(sq)(diffPair(1.0, 1.0));", null)]
    [InlineData("let q = fwd_diff(sq)(1.0);", "SG0392")]
    [InlineData("let q = fwd_diff(mul2)(diffPair(1.0, 1.0));", "CF0402")]
    [InlineData("var q = diffPair(1.0); bwd_diff(sq)(q, 1.0);", null)]
    [InlineData("var q = diffPair(1.0); bwd_diff(sq)(q);", "CF0402")]
    [InlineData("sq(1) = 1;", "SG0309")]
    [InlineData("sin(f) = 1;", "SG0309")]
    public void 関数の値の呼び出しを検査する(string statement, string? expected) => AssertErrors(statement, expected);

    [Theory]
    [InlineData("defer i; return;", null)]
    [InlineData("defer { i; } return;", null)]
    [InlineData("defer return;", "SG0345")]
    [InlineData("defer { if (b) return; }", "SG0345")]
    [InlineData("for (int k = 0; k < 3; k++) { defer i; if (k == 1) break; }", null)]
    [InlineData("for (int k = 0; k < 3; k++) { defer { if (b) break; } }", "SG0345")]
    [InlineData("defer { switch (i) { default: break; } }", null)]
    [InlineData("static_assert(sk == 1, \"x\");", null)]
    [InlineData("static_assert(f3.x == 1, \"x\");", "SG0388")]
    public void defer_の外への移動と_static_assert_の条件を検査する(string statement, string? expected) => AssertErrors(statement, expected);

    private static void AssertErrors(string statement, string? expected)
    {
        SourceText text = SourceText.From($"{Globals}[shader(\"compute\")] [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID)\n{{\nN n = {{ 1 }}; D d; d.a = 1; d.c = 1; V p = {{ 1, 2 }};\n{statement}\n}}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        string[] ids = [.. diagnostics.Concat(compilation.Programs.SelectMany(p => p.Tree.Diagnostics)).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct()];
        Assert.Equal(expected is null ? [] : [expected], ids);
    }
}
