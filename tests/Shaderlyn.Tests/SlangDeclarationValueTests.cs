using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の、関数の外の初期化子、別名、型の名前を通したメンバー、配列の範囲、値を返さない経路の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangDeclarationValueTests
{
    [Theory]
    [InlineData("static const float2 s = float3(1, 2, 3); float g() { return s.x; }", "CF0410")]
    [InlineData("static const float3 s = 1; float g() { return s.x; }", null)]
    [InlineData("static const float s[2] = { 1, 2, 3 }; float g() { return s[0]; }", "CF0412")]
    [InlineData("struct A { float3 x = float2(1, 2); };\nfloat g() { A a = {}; return a.x.x; }", "CF0410")]
    [InlineData("float h(float x, float3 y = float2(1, 2)) { return x; }\nfloat g() { return h(1); }", "CF0410")]
    [InlineData("float h(float x, float3 y = 1) { return x; }\nfloat g() { return h(1); }", null)]
    [InlineData("typealias F = float3;\nfloat g() { F q = float2(1, 2); return q.x; }", "CF0410")]
    [InlineData("typealias F = float3;\nfloat g() { F q = 1; return q.x; }", null)]
    [InlineData("typealias F = float3;\nstruct A { typealias F = float2; F v; };\nfloat g() { A a; a.v = float2(1, 2); return a.v.x; }", null)]
    public void 関数の外の値と別名の型を検査する(string code, string? expected) => AssertErrors(code, expected);

    [Theory]
    [InlineData("struct A { static const int N = 4; };\nfloat g() { return A.N + A::N; }", null)]
    [InlineData("struct A { static const int N = 4; };\nfloat g() { return A.M; }", "CF0312")]
    [InlineData("struct A { static float z() { return 1; } };\nfloat g() { return A::y(); }", "CF0312")]
    [InlineData("struct A { static float2 z() { return 1; } };\nfloat g() { float3 q = A.z(); return q.x; }", "SG0510")]
    [InlineData("float g() { return float.maxValue + float.getPi(); }", null)]
    [InlineData("float g() { return float.epsilon; }", "CF0312")]
    [InlineData("float g() { float x = 1; return x.trp(); }", "CF0312")]
    [InlineData("extension float { float dbl() { return this * 2; } }\nfloat g() { float x = 1; return x.dbl(); }", null)]
    [InlineData("extension float { float dbl() { return this * 2; } }\nfloat g() { float x = 1; return x.dbl(2); }", "CF0402")]
    [InlineData("extension float3 { float sum() { return this.x; } }\nfloat g() { float2 x = 1; return x.sum(); }", "CF0312")]
    [InlineData("interface I { float a(); property float p { get; } }\nfloat h<T : I>(T t) { return t.a() + t.p; }\nfloat g() { return 1; }", null)]
    [InlineData("interface I { float a(); }\nfloat h<T : I>(T t) { return t.a(1); }\nfloat g() { return 1; }", "CF0402")]
    [InlineData("interface I { property float p { get; } }\nfloat h<T : I>(T t) { return t.q; }\nfloat g() { return 1; }", "CF0312")]
    [InlineData("import slang.functional;\nfloat g() { float2 x = 1; return x.map((float v) => v + 1).x; }", "SG0362")]
    [InlineData("import slang.functional;\nfloat g() { int a[2] = { 1, 2 }; return a.map((int v) => v + 1)[0]; }", "SG0362")]
    public void 型の名前と制約を通したメンバーを検査する(string code, string? expected) => AssertErrors(code, expected);

    [Theory]
    [InlineData("float g() { bool c = true; c += 1; return c; }", "SG0301")]
    [InlineData("float g() { bool c = true; c++; return c; }", "SG0301")]
    [InlineData("float g() { bool c = true; c |= true; c &= 1; return c; }", null)]
    [InlineData("enum M { A, B }\nfloat g() { M m = M.A; m += M.B; return 1; }", "SG0301")]
    [InlineData("enum M { A, B }\nfloat g() { M m = M.A | M.B; int q = M.A | M.B; return 1; }", null)]
    [InlineData("enum M { A, B }\nfloat g() { return M.A | M.B; }", "HL0347")]
    [InlineData("enum M : uint { A, B }\nfloat g() { uint q = M.A | M.B; return q; }", null)]
    [InlineData("float h<let N : int>() { return N; }\nfloat g() { return h<float>(); }", "SG0358")]
    [InlineData("float h<int N>() { return N; }\nfloat g() { return h<3>(); }", null)]
    [InlineData("float h<T>() { return 1; }\nfloat g() { return h<3>(); }", "SG0358")]
    public void bool_と列挙型の演算と型引数の種類を検査する(string code, string? expected) => AssertErrors(code, expected);

    [Theory]
    [InlineData("static const int N = 3; static const float s[N] = { 1, 2, 3 }; float g() { return s[N]; }", "CF0510")]
    [InlineData("static const int N = 3; static const float s[N] = { 1, 2, 3 }; float g() { return s[N - 1]; }", null)]
    [InlineData("static const int N = 3; static const float s[N] = { 1, 2, 3 }; float g() { if (N > 3) return s[3]; return 1; }", null)]
    [InlineData("static const float s[] = { 1, 2, 3 }; float g() { return s[5]; }", "CF0510")]
    [InlineData("static const float3 s[] = { 1, 2, 3, 4, 5, 6 }; float g() { return s[1].x; }", null)]
    [InlineData("float g() { float s[2][3] = { { 1, 2, 3 }, { 4, 5, 6 } }; return s[1][3]; }", "CF0510")]
    [InlineData("struct A { float v[3]; };\nfloat g() { A a = {}; return a.v[3]; }", "CF0510")]
    [InlineData("float g() { float a[2][3] = { { 1, 2, 3 }, { 4, 5, 6 } }; float c[3] = a[1]; return c[0]; }", null)]
    [InlineData("float g() { float a[2][3] = { { 1, 2, 3 }, { 4, 5, 6 } }; float c[2] = a[1]; return c[0]; }", "SG0510")]
    public void 配列の長さと添字の範囲を検査する(string code, string? expected) => AssertErrors(code, expected);

    [Theory]
    [InlineData("float h(float x) { if (x > 1) return 1; }", "spirv", DiagnosticSeverity.Error)]
    [InlineData("float h(float x) { if (x > 1) return 1; }", "hlsl", DiagnosticSeverity.Warning)]
    [InlineData("float h(float x) { if (x > 1) return 1; }", null, DiagnosticSeverity.Warning)]
    [InlineData("float h(float x) { switch (int(x)) { case 0: return 1; } }", "wgsl", DiagnosticSeverity.Error)]
    [InlineData("float h(float x) { while (true) { if (x > 1) return 1; x += 1; } }", "spirv", null)]
    [InlineData("float h(float x) { for (int i = 0; i < 3; i++) { return 1; } }", "spirv", null)]
    [InlineData("float h(float x) { return x; } float k(float x) { }", "spirv", DiagnosticSeverity.Warning)]
    public void 値を返さない経路の重要度はコンパイル先によって変わる(string function, string? target, DiagnosticSeverity? expected)
    {
        Diagnostic[] found = [.. Analyze(function + "\nfloat g() { return h(1); }", target).Where(d => d.Id == "CF0501")];
        Assert.Equal(expected, found is [var only] ? only.Severity : null);
    }

    private static void AssertErrors(string code, string? expected)
        => Assert.Equal(expected is null ? [] : [expected], Analyze(code, null).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct());

    private static Diagnostic[] Analyze(string code, string? target)
    {
        SourceText text = SourceText.From($"{code}\nRWStructuredBuffer<float> o;\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {{ o[0] = g(); }}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(target: target), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        return [.. diagnostics.Concat(compilation.Programs.SelectMany(p => p.Tree.Diagnostics))];
    }
}
