using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の <c>extension</c> の本体、型引数の推論、配列の別名の検証。</summary>
/// <remarks>期待値は slangc 2026.19 の結果。</remarks>
public sealed class SlangExtensionBodyTests
{
    [Theory]
    [InlineData("extension float { float t() { return zz; } }", "k.t();", "CF0310")]
    [InlineData("extension float3 { float t() { return x + this.y; } }", "v.t();", "CF0310")]
    [InlineData("extension float3 { float t() { for (int i = 0; i < 3; i++) {} return i; } }", "v.t();", "CF0310")]
    [InlineData("extension StructuredBuffer<float> { float t() { return zz; } }", "", "CF0310")]
    [InlineData("extension float3 { float t() { return this.w; } }", "v.t();", "CF0312")]
    [InlineData("extension float3x3 { float t() { return this._m33; } }", "", "CF0312")]
    [InlineData("extension float3 { float t() { return this; } }", "v.t();", "CF0411")]
    [InlineData("extension float3 { void t() { this.x = 1; } }", "float3 q = v; q.t();", "SG0309")]
    [InlineData("extension float3 { [mutating] void t() { this.x = 1; } }", "float3 q = v; q.t();", null)]
    [InlineData("extension float3 { float s() { return this.x + this.y; } float t() { return s(); } }", "v.t();", null)]
    [InlineData("extension float3 { static const float K = 2; float t(float a) { float b = a * K; return b; } }", "v.t(1);", null)]
    [InlineData("extension<T> StructuredBuffer<T> { T t(int i) { return Load(i); } }", "", null)]
    [InlineData("struct W<T> { T q; }\nextension<T> W<T> { T t() { return q; } }", "", null)]
    public void 数値の型などの_extension_の本体を検査する(string head, string statement, string? expected) => Check(head, statement, expected);

    [Theory]
    [InlineData("T pick<T>(T a, T b) { return a; }", "pick(v, v.xy);", "SG0363")]
    [InlineData("T pick<T>(T a, T b) { return a; }", "pick(v, m);", "SG0363")]
    [InlineData("T pick<T>(T a, T b) { return a; }", "pick(v, k); pick(k, v);", null)]
    [InlineData("float arr<let N : int>(float a[N]) { return a[0]; }", "arr(k);", "SG0363")]
    [InlineData("float arr<let N : int>(float a[N]) { return a[0]; }", "float a[2] = { 1, 2 }; arr(a);", null)]
    [InlineData("float vec<let N : int>(vector<float, N> a) { return a[0]; }", "vec(m);", "SG0363")]
    [InlineData("float vec<let N : int>(vector<float, N> a) { return a[0]; }", "vec(k); vec(v);", null)]
    [InlineData("float two<T>(T a[2], T b) { return 1; }", "float3 a[2]; a[0] = a[1] = v; two(a, v);", null)]
    [InlineData("float f<T>(T t) where U : IFloat { return 1; }", "", "CF0310")]
    public void 形の合わない値から型引数は決まらない(string head, string statement, string? expected) => Check(head, statement, expected);

    [Theory]
    [InlineData("typedef float A4[4];", "A4 a; a[0] = 1; float c = a;", "SG0392")]
    [InlineData("typedef float A4[4];", "A4 a = { 1, 2, 3, 4, 5 };", "CF0412")]
    [InlineData("typedef float[4] A4;", "A4 a = { 1, 2, 3, 4, 5 };", "CF0412")]
    [InlineData("typedef float A4[4]; float s(A4 a) { return a[3]; }", "A4 a = { 1, 2, 3, 4 }; A4 b[2]; b[1][3] = 1; s(a);", null)]
    [InlineData("typedef float3 V3\n", "V3 a = v; float c = a.x;", null)]
    [InlineData("using Nope;", "", "CF0310")]
    [InlineData("using linalg;", "", null)]
    [InlineData("interface I { associatedtype A; }\n__generic<typename T> T.A f(T v) where T : I where T.A == int { return 1; }", "", null)]
    [InlineData("namespace N { float q() { return 1; } } using namespace N;", "q();", null)]
    [InlineData("Tuple<float, int> t2() { return makeTuple(1.0f, 2); }", "float c = t2()._2;", "CF0312")]
    [InlineData("Tuple<float, int> t2() { return makeTuple(1.0f, 2); }", "float c = t2()._1;", null)]
    [InlineData("", "float c = atan(k, k);", "SG0391")]
    [InlineData("import glsl;", "float c = atan(k, k);", null)]
    public void 配列の別名と名前空間とタプルを検査する(string head, string statement, string? expected) => Check(head, statement, expected);

    private static void Check(string head, string statement, string? expected)
    {
        SourceText text = SourceText.From($"{head}\ncbuffer G {{ float3x3 m; float3 v; float k; }}\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {{ {statement} }}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        string[] errors = [.. new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "TOOL0001").Select(d => d.Id).Distinct()];
        Assert.Equal(expected is null ? [] : [expected], errors);
    }
}
