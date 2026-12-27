using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の関数の型に渡すラムダ式、<c>Optional</c> どうしの変換、実引数の並び、特殊化した後の検査の検証。</summary>
/// <remarks>期待値は slangc 2026.19 の結果。</remarks>
public sealed class SlangFunctionValueTests
{
    [Theory]
    [InlineData("float t(functype(int, int)->float f) { return f(2, 3); }", "t((int x, int y) => x + y);", null)]
    [InlineData("float t(functype(int, int)->float f) { return f(2, 3); }", "t((int x, float y) => 1.0f);", "SG0392")]
    [InlineData("float t(functype(int, int)->float f) { return f(2, 3); }", "t((int x) => 1.0f);", "SG0392")]
    [InlineData("typealias Fl = float; float t(functype(Fl)->float f) { return f(2); }", "t((float x) => x);", null)]
    [InlineData("float t(functype(vector<float, 3>)->float f) { return f(2); }", "t((float3 x) => x.x);", null)]
    [InlineData("float t(functype(int32_t, uint)->float f) { return f(2, 3); }", "t((int x, uint32_t y) => 1.0f);", null)]
    [InlineData("float t(IFunc<float, int> f) { return f(1); }", "t((int x) => 1.0f);", null)]
    [InlineData("float t(IFunc<float, int> f) { return f(1); }", "t((float x) => 1.0f);", "SG0392")]
    [InlineData("float t(IFunc<float> f) { return f(); }", "t(() => 1.0f);", null)]
    [InlineData("float t(functype(int)->float f, float z) { return f(2) + z; }", "t((int x) => 1.0f + (k > 1 ? 1 : 2), k > 2 ? 1 : 0);", null)]
    [InlineData("float f<int N, int M>() { return N + M; } float t(functype(int, int)->float f) { return f(2, 3); }", "", null)]
    public void 関数の型にはラムダ式の仮引数の型を一致させる(string head, string statement, string? expected) => Check(head, statement, expected);

    [Theory]
    [InlineData("Optional<IBar> q(Optional<SF> a) { return a; }", "SG0392")]
    [InlineData("Optional<IFoo> q(Optional<SF> a) { return a; }", null)]
    [InlineData("Optional<IFoo> q(SF a) { return a; }", "SG0392")]
    [InlineData("Optional<S0> q(Optional<SF> a) { return a; }", null)]
    [InlineData("Optional<S0> q(Optional<S1> a) { return a; }", "SG0392")]
    [InlineData("Optional<float> q(Optional<int> a) { return a; }", null)]
    [InlineData("Optional<float2> q(Optional<float3> a) { return a; }", "SG0392")]
    [InlineData("extension S0 : IFoo { } Optional<IFoo> q(Optional<S0> a) { return a; }", null)]
    public void Optional_どうしの変換を検査する(string declaration, string? expected)
        => Check($"interface IFoo {{ }}\ninterface IBar {{ }}\nstruct SF : IFoo {{ }}\nstruct S0 {{ }}\nstruct S1 {{ }}\n{declaration}", "", expected);

    [Theory]
    [InlineData("IP<float> o = PF();", null)]
    [InlineData("IP<float> o = PF(); o = PI();", "SG0392")]
    [InlineData("IP<float> o = PB();", null)]
    [InlineData("IP<float> o = PN();", "SG0392")]
    [InlineData("IP<Fl> o = PF();", null)]
    [InlineData("IP<float32_t> o = PF();", null)]
    [InlineData("IP<float> o = PD();", null)]
    [InlineData("IP<int> o = PI(); IP<float> q = o;", "SG0392")]
    [InlineData("PI a; one(a);", "SG0392")]
    [InlineData("PF a; one(a);", null)]
    [InlineData("IO<float> o = PO();", null)]
    [InlineData("int* p = __getAddress(gs[1]);", "SG0392")]
    [InlineData("int* p = __getAddress(ri[1]);", null)]
    [InlineData("let p = __getAddress(gs[1]);", null)]
    [InlineData("Ptr<int, Access::ReadWrite, AddressSpace::GroupShared> p = __getAddress(gs[1]);", null)]
    public void ジェネリックのインターフェイスとポインターへの変換を検査する(string statement, string? expected) => Check("""
        typealias Fl = float;
        interface IP<T> { T p(T i); }
        interface IQ<T> : IP<T> { }
        interface IO<T, U = int> { T p(T i); }
        struct PF : IP<float> { float p(float i) { return i; } }
        struct PI : IP<int> { int p(int i) { return i; } }
        struct PB : IP<int>, IP<float> { int p(int i) { return i; } float p(float i) { return i; } }
        struct PD : IQ<float> { float p(float i) { return i; } }
        struct PO : IO<float> { float p(float i) { return i; } }
        struct PN { }
        float one(IP<float> z) { return z.p(1); }
        groupshared int gs[4];
        RWStructuredBuffer<int> ri;
        """, statement, expected);

    [Theory]
    [InlineData("extern const int c;", "SG0102")]
    [InlineData("extern static const int c;", null)]
    [InlineData("[push_constant] static const int c = 2;", "SG0102")]
    [InlineData("[vk::constant_id(1)] const int c[2] = { 1, 2 };", "SG0407")]
    [InlineData("[vk::constant_id(1)] const int c = 2;", null)]
    public void リンク時の定数と特殊化定数の宣言を検査する(string declaration, string? expected) => Check(declaration, "", expected);

    [Theory]
    [InlineData("uint q = select(k > 0, E.B, 0u);", "SG0301")]
    [InlineData("uint q = select(k > 0, E.B, 0);", null)]
    [InlineData("E q = select(k > 0, E.B, E.A);", null)]
    [InlineData("uint q = select(k > 0, U.C, 0u);", null)]
    public void select_の列挙型の値を検査する(string statement, string? expected) => Check("enum E { A, B }\nenum U : uint { C, D }", statement, expected);

    [Theory]
    [InlineData("h({ v.xy, v.xy });", "CF0412")]
    [InlineData("h({ 1, 2, 3, 4 });", "CF0412")]
    [InlineData("h({ 1, 2, 3 }); h({ v.xy, 1 }); h({ v }); h({ 1, 2 }); h({ });", null)]
    public void 実引数の並びの要素の数を検査する(string statement, string? expected) => Check("float h(float3 a) { return a.x; }", statement, expected);

    [Theory]
    [InlineData("struct M { __init() { static_assert(false, \"x\"); } }", "M m;", "SG0388")]
    [InlineData("struct M<T> { __init() { static_assert(false, \"x\"); } }", "M<float> m;", "SG0388")]
    [InlineData("struct M { __init() { static_assert(false, \"x\"); } }", "M m = M();", "SG0388")]
    [InlineData("struct M { __init() { static_assert(false, \"x\"); } __init(int a) { } }", "M m = M(1);", null)]
    [InlineData("struct M { __init() { static_assert(false, \"x\"); } }", "", null)]
    [InlineData("void s<T>() { static_assert(T is float, \"x\"); }", "s<int>();", "SG0388")]
    [InlineData("void s<let N : int, T>() { static_assert(T is float, \"x\"); }", "s<3, int>();", "SG0388")]
    [InlineData("__generic<T> void s() { static_assert(T is float, \"x\"); }", "s<int>();", "SG0388")]
    [InlineData("void s<T>() { static_assert(T is float, \"x\"); }", "s<float>();", null)]
    [InlineData("void s<T>() { static_assert(T is uint32_t, \"x\"); }", "s<uint>();", null)]
    [InlineData("void s<T>() { if (T is float) return; static_assert(T is int, \"x\"); }", "s<float>();", null)]
    [InlineData("int s<int N, int M>() { int a[N / M]; a[0] = 1; return a[0]; }", "s<10, 0>();", "SG0387")]
    [InlineData("int s<int N, int M>() { int a[N / M]; a[0] = 1; return a[0]; }", "s<10, 2>();", null)]
    public void 特殊化した後の誤りを検査する(string head, string statement, string? expected) => Check(head, statement, expected);

    [Theory]
    [InlineData("struct Z {\nfloat f(float a);\n{\nreturn 1;\n}\n}", 2)]
    [InlineData("float f(float a);\n{\nreturn 1;\n}", 1)]
    [InlineData("static int x;\n{\n}", 2)]
    public void セミコロンの後ろの本体は宣言の行に報告する(string head, int line)
    {
        Diagnostic error = Assert.Single(Analyze(head, ""), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(("CF0001", line), (error.Id, error.Location.LineSpan.Start.Line + 1));
    }

    [Theory]
    [InlineData("r(1);", "SG0341")]
    [InlineData("r(1.0f);", null)]
    public void 取り除かれた多重定義の呼び出しを報告する(string statement, string? expected)
        => Check("[RemovedSince(-1, \"x\")] float r(int a) { return 1; }\nfloat r(float a) { return 1; }", statement, expected);

    private static void Check(string head, string statement, string? expected)
        => Assert.Equal(expected is null ? [] : [expected], Analyze(head, statement).Where(d => d.Severity == DiagnosticSeverity.Error || d.Id.StartsWith("TOOL", StringComparison.Ordinal)).Select(d => d.Id).Distinct());

    private static Diagnostic[] Analyze(string head, string statement)
    {
        SourceText text = SourceText.From($"{head}\ncbuffer G {{ float3 v; float k; }}\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {{ {statement} }}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        return [.. new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget())];
    }
}
