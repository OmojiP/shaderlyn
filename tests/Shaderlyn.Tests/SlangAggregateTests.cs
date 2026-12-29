using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の構造体・配列・行列の作成と初期化子の要素の型、ジェネリックの構造体のフィールド、組み込み関数の成分の型の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangAggregateTests
{
    private const string Globals = """
        enum E { A, B }
        struct N { int a; }
        struct O { int b; }
        struct D : N { int c; }
        struct P { float3 p; float w; }
        struct M { float3 p; float2 u; float w; float z; }
        struct R { float v[2]; int k; }
        struct EF { float e; int i; }
        struct IN { int a; __init(int x) { a = x; } }
        struct IB { int a; __init(int x, int y = 1) { a = x; } __init(float3 v) { a = 1; } }
        struct H { IN n; int k; }
        struct G<T> { T v; int k; }
        ConstantBuffer<P> cb;
        uniform int i; uniform float f; uniform bool b; uniform float2 f2; uniform float3 f3; uniform float4 f4;
        uniform float2x2 m2; uniform float3x3 m3; uniform float4x4 m4; uniform float3x4 m34;

        """;

    [Theory]
    [InlineData("P q = P(f3, 1);", null)]
    [InlineData("P q = P(1, 1);", null)]
    [InlineData("P q = P(f3);", null)]
    [InlineData("P q = P(f2, 1);", "SG0510")]
    [InlineData("P q = P(n, 1);", "SG0510")]
    [InlineData("P q = P({ 1, 2 }, 4);", null)]
    [InlineData("P q = P(cb);", null)]
    [InlineData("D q = D(1, 2);", null)]
    [InlineData("D q = D(n, 2);", "SG0510")]
    [InlineData("N q = N(d);", null)]
    [InlineData("H q = H(1);", null)]
    [InlineData("H q = H(1, 2);", "SG0510")]
    [InlineData("EF q = EF(1, E.A);", null)]
    [InlineData("EF q = EF(E.A, 1);", "SG0510")]
    [InlineData("IN q = IN(1.5);", null)]
    [InlineData("IN q = IN(f3);", "SG0510")]
    [InlineData("IN q = IN();", "SG0511")]
    [InlineData("IN q = IN(1, 2);", "SG0511")]
    [InlineData("IN q = IN(IN(1));", null)]
    [InlineData("IN q = 1;", "SG0510")]
    [InlineData("IB q = IB(f3);", null)]
    [InlineData("IB q = IB(f2);", "SG0510")]
    [InlineData("G<int> q = G<int>(1, 2);", null)]
    [InlineData("G<int> q = G<int>(f3, 2);", "SG0510")]
    public void 構造体の作成に渡す値の型を検査する(string statement, string? expected) => AssertErrors(statement, expected);

    [Theory]
    [InlineData("P q = { 1, 2, 3 };", null)]
    [InlineData("P q = { f, f, f, f };", null)]
    [InlineData("P q = { f3, 1 };", null)]
    [InlineData("P q = { f2, f };", "SG0510")]
    [InlineData("P q = { f, f2, f };", "SG0510")]
    [InlineData("P q = { { f2, 1 }, 4 };", null)]
    [InlineData("P q; q = { f2, 1 };", "SG0510")]
    [InlineData("M q = { 1, 1, 1, f2 };", null)]
    [InlineData("M q = { 1, f2 };", null)]
    [InlineData("R q = { 1, 2, 3 };", null)]
    [InlineData("R q = { f2, 3 };", "SG0510")]
    [InlineData("N q[2] = { n, 1 };", null)]
    [InlineData("N q[2] = { n, o };", "SG0510")]
    [InlineData("float3 q[2] = { 1, 2, 3, 4, 5, 6 };", null)]
    [InlineData("float3 q[2] = { f3, f2 };", "SG0510")]
    [InlineData("int q[2][2] = { 1, 2, 3, 4 };", null)]
    [InlineData("E q[2] = { E.A, 1 };", "SG0510")]
    [InlineData("float3 q = { f2, f };", null)]
    [InlineData("float3 q = { f2 };", "SG0510")]
    [InlineData("float3 q = { n, 1, 1 };", "SG0510")]
    [InlineData("G<int> q = { 1, 2 };", null)]
    [InlineData("G<int> q = { f3, 2 };", "SG0510")]
    public void 初期化子の要素の型を検査する(string statement, string? expected) => AssertErrors(statement, expected);

    [Theory]
    [InlineData("float3x3 q = float3x3(1, 2);", null)]
    [InlineData("float3x3 q = float3x3(1, 2, 3, 4);", "CF0404")]
    [InlineData("float3x3 q = float3x3(f3, f3, f3);", null)]
    [InlineData("float3x3 q = float3x3(f3, f3);", "CF0404")]
    [InlineData("float4x4 q = float4x4(m34, f4);", null)]
    [InlineData("float4x4 q = float4x4(f3, 1, f3, 1, f3, 1, f3, 1);", "CF0404")]
    [InlineData("float2x2 q = float2x2(f2, 1);", null)]
    [InlineData("float3x3 q = { m4 };", null)]
    [InlineData("float3x3 q = { m2 };", "SG0510")]
    [InlineData("float3x3 q = { f3, 1, 1, 1 };", null)]
    [InlineData("float3x3 q = { f3, f3 };", "SG0510")]
    [InlineData("float2x2 q = { f4 };", null)]
    [InlineData("float2x2 q = { f2, f, f };", null)]
    [InlineData("float2x2 q = { f, f2, f };", "SG0510")]
    public void 行列の作成に渡す値の形を検査する(string statement, string? expected) => AssertErrors(statement, expected);

    [Theory]
    [InlineData("G<int> q; q.v = 1;", null)]
    [InlineData("G<int> q; q.v = f3;", "SG0510")]
    [InlineData("G<N> q; q.v = n;", null)]
    [InlineData("G<N> q; q.v = 1;", "SG0510")]
    [InlineData("G<N> q; int r = q.v;", "SG0510")]
    [InlineData("G<float2> q; q.v.z = 1;", "CF0312")]
    [InlineData("G<int> q; G<float> r = q;", "CF0410")]
    [InlineData("float q = cb.w;", null)]
    [InlineData("float q = cb;", "SG0510")]
    [InlineData("float q = cb.zz;", "CF0312")]
    [InlineData("float q[2]; int z = q.getCount();", null)]
    [InlineData("float q[2]; int z = q.length;", "CF0312")]
    [InlineData("float q = f3[1.5];", null)]
    [InlineData("float q = f3[f2];", "SG0510")]
    [InlineData("float3 q = m3[n];", "SG0510")]
    [InlineData("float q = m3[0][1][2];", "SG0301")]
    [InlineData("N<int> q;", "SG0358")]
    public void フィールドと添字を検査する(string statement, string? expected) => AssertErrors(statement, expected);

    [Theory]
    [InlineData("sin(i)", null)]
    [InlineData("sin(b)", "SG0509")]
    [InlineData("sin(n)", "SG0509")]
    [InlineData("abs(E.A)", "SG0509")]
    [InlineData("countbits(i)", null)]
    [InlineData("countbits(f)", "SG0509")]
    [InlineData("min(f3, i)", null)]
    [InlineData("min(f3, f2)", "SG0509")]
    [InlineData("select(b, f3, 1)", null)]
    [InlineData("select(b, n, n)", null)]
    [InlineData("select(b, f3, f2)", "SG0509")]
    [InlineData("select(b, n, o)", "SG0509")]
    [InlineData("ddx(f3)", null)]
    [InlineData("WaveActiveSum(n)", "SG0509")]
    [InlineData("WaveActiveBitOr(f)", "SG0509")]
    public void 組み込み関数の成分の型を検査する(string call, string? expected) => AssertErrors($"let q = {call};", expected);

    [Fact]
    public void glsl_のモジュールを取り込む場合は配列の_length_を使用できる() => AssertErrors("float q[2]; int z = q.length();", null, "import glsl;\n");

    private static void AssertErrors(string statement, string? expected, string prefix = "")
    {
        SourceText text = SourceText.From($"{prefix}{Globals}[shader(\"compute\")] [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID)\n{{\nN n = {{ 1 }}; O o = {{ 1 }}; D d; d.a = 1; d.c = 1;\n{statement}\n}}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        string[] ids = [.. diagnostics.Concat(compilation.Programs.SelectMany(p => p.Tree.Diagnostics)).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct()];
        Assert.Equal(expected is null ? [] : [expected], ids);
    }
}
