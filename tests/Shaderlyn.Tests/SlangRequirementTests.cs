using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>インターフェイスの要件 (SG0359)、継承の並びの型 (SG0347)、値の要件の型 (SG0101)、extension の対象の名前 (CF0310)、推論した型引数の制約 (SG0349) の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangRequirementTests
{
    private const string Globals = """
        struct N { int a; };
        struct N2 { int a; };
        enum EC { CA };
        interface IB { float g(int x); }
        struct B1 : IB { float g(int x) { return x; } }
        uniform int i;

        """;

    [Theory]
    // 仮引数の数と型
    [InlineData("float g(int x);", "static float g(int x) { return 1; }", 0)]
    [InlineData("static float g(int x);", "float g(int x) { return 1; }", 1)]
    [InlineData("float g(int x);", "", 1)]
    [InlineData("float g(int x);", "float g() { return 1; }", 1)]
    [InlineData("float g(int x);", "float g(int x, int y) { return 1; }", 1)]
    [InlineData("float g(int x);", "float g(int x, int y = 1) { return 1; }", 0)]
    [InlineData("float g(int x);", "float g() { return 1; } float g(int x, int y) { return 1; }", 1)]
    [InlineData("float g(int x);", "float g() { return 1; } float g(int x) { return 1; }", 0)]
    [InlineData("float g(float3 x);", "float g(float x) { return 1; }", 1)]
    [InlineData("float g(float x);", "float g(float3 x) { return 1; }", 0)]
    [InlineData("float g(N x);", "float g(N2 x) { return 1; }", 1)]
    [InlineData("float g(int x);", "float g(EC x) { return 1; }", 1)]
    [InlineData("float g(EC x);", "float g(int x) { return 1; }", 0)]
    [InlineData("float g(B1 x);", "float g(IB x) { return 1; }", 0)]
    [InlineData("float g(out float x);", "float g(out int x) { x = 1; return 1; }", 1)]
    [InlineData("float g(int x) { return 1; }", "", 0)]
    // 戻り値の型
    [InlineData("int g();", "float g() { return 1; }", 0)]
    [InlineData("float3 g();", "float g() { return 1; }", 0)]
    [InlineData("float g();", "float3 g() { return 1; }", 1)]
    [InlineData("void g();", "int g() { return 1; }", 1)]
    [InlineData("int g();", "void g() { }", 1)]
    [InlineData("N g();", "N2 g() { return {}; }", 1)]
    [InlineData("int g();", "EC g() { return EC.CA; }", 0)]
    [InlineData("This g();", "S g() { return this; }", 0)]
    [InlineData("This g();", "N g() { return {}; }", 1)]
    [InlineData("IB g();", "B1 g() { return {}; }", 0)]
    // property と __subscript
    [InlineData("property int v { get; }", "", 1)]
    [InlineData("property int v { get; }", "float v;", 0)]
    [InlineData("property int v { get; }", "N v;", 1)]
    [InlineData("property int v { get; }", "int v() { return 1; }", 1)]
    [InlineData("property int v { get; }", "property v : int { get { return 1; } }", 0)]
    [InlineData("property int v { get; set; }", "property int v { get { return 1; } }", 1)]
    [InlineData("property int v { get; set; }", "int v;", 0)]
    [InlineData("property int v { get; set; }", "static const int v = 1;", 1)]
    [InlineData("__subscript(int i) -> int { get; }", "", 1)]
    [InlineData("__subscript(int i) -> int { get; }", "__subscript(int i) -> int { get { return 1; } }", 0)]
    [InlineData("__subscript(int i) -> int { get; set; }", "__subscript(int i) -> int { get { return 1; } }", 1)]
    // static const
    [InlineData("static const int K;", "", 1)]
    [InlineData("static const int K;", "static const int K = 1;", 0)]
    [InlineData("static const int K;", "static const uint K = 1;", 1)]
    [InlineData("static const int K;", "int K;", 1)]
    // __init
    [InlineData("__init(int x);", "", 1)]
    [InlineData("__init(int x);", "__init(float x) { }", 0)]
    [InlineData("__init(int x);", "__init() { }", 1)]
    [InlineData("__init();", "__init(int x) { }", 0)]
    // 関連型
    [InlineData("associatedtype E;", "", 1)]
    [InlineData("associatedtype E;", "int E;", 1)]
    [InlineData("associatedtype E;", "typedef int E;", 0)]
    [InlineData("associatedtype E;", "typedef int E\nint data;", 0)]
    [InlineData("associatedtype E : IB;", "typealias E = N;", 1)]
    [InlineData("associatedtype E : IB;", "typealias E = B1;", 0)]
    [InlineData("associatedtype E : IB;", "struct E { int a; }", 1)]
    [InlineData("associatedtype E : IFloat;", "typealias E = int;", 1)]
    [InlineData("associatedtype E : IFloat;", "typealias E = float3;", 0)]
    // ジェネリックのメソッド
    [InlineData("T k<T>(T x);", "int k(int x) { return x; }", 1)]
    [InlineData("T k<T>(T x);", "U k<U>(U x) { return x; }", 0)]
    [InlineData("T k<T>(T x);", "T k<T, U>(T x) { return x; }", 1)]
    [InlineData("int k(int x);", "int k<T>(T x) { return 1; }", 0)]
    [InlineData("int k(int x);", "int k<T>(int x) { return 1; }", 1)]
    [InlineData("int k(int x);", "int k<let M : int = 1>(int x) { return 1; }", 0)]
    public void 構造体のメンバーが要件を満たすかを検査する(string requirement, string member, int expected)
        => Assert.Equal(expected, Count($"interface IC {{ {requirement} }}\nstruct S : IC {{ {member} }}\n", "SG0359"));

    [Theory]
    [InlineData("interface IC { int v(); }\nextension N : IC { }", 1)]
    [InlineData("interface IC { int v(); }\nextension N : IC { int v() { return a; } }", 0)]
    [InlineData("interface IC { int v(); }\nextension N : IC { float3 v() { return 1; } }", 1)]
    [InlineData("interface IC { property int a { get; } }\nextension N : IC { }", 0)]
    [InlineData("extension N : IB { }\nextension N { float g(int x) { return 1; } }", 0)]
    [InlineData("interface IC { int v(); }\nstruct S : IC { }\nextension S { int v() { return 1; } }", 0)]
    [InlineData("interface IC { int v(); }\nstruct S : IC { }\nextension S { int w() { return 1; } }", 1)]
    [InlineData("interface IC { int v(); }\nenum Q : IC { A }", 1)]
    [InlineData("interface IC { int v(); }\nenum Q : IC { A }\nextension Q { int v() { return 1; } }", 0)]
    [InlineData("interface IC { int v(); }\nextension float : IC { }", 1)]
    [InlineData("interface IC { This add(This other); }\nextension float : IC { }", 0)]
    [InlineData("interface IC { int v(); }\nextension<T : IB> T : IC { }", 1)]
    [InlineData("interface IC { int v(); }\nextension<T : IB> T : IC { int v() { return 1; } }", 0)]
    [InlineData("interface I0 { property int v { get; } }\ninterface IC : I0 { }\nstruct S : IC { }", 1)]
    [InlineData("interface IC { property int v { get; } }\nstruct P { int v; }\nstruct S : P, IC { }", 0)]
    [InlineData("interface IC { int v(); }\nstruct G<T> { T a; }\nextension G<int> : IC { }", 1)]
    [InlineData("interface IC { int v(); }\nstruct G<T> : IC { T a; }\nextension<T> G<T> { int v() { return 1; } }", 0)]
    public void extension_と列挙型と継承したインターフェイスの要件を検査する(string source, int expected)
        => Assert.Equal(expected, Count(source, "SG0359"));

    [Theory]
    [InlineData("struct S : int { }", 1)]
    [InlineData("struct S : Texture2D { }", 1)]
    [InlineData("struct S : EC { }", 1)]
    [InlineData("struct S : S { }", 1)]
    [InlineData("struct S1 : S2 { }\nstruct S2 : S1 { }", 1)]
    [InlineData("struct S : N { }", 0)]
    [InlineData("class S : int { }", 1)]
    [InlineData("interface S : N { }", 1)]
    [InlineData("interface S : S { }", 0)]
    [InlineData("enum Q : N { A }", 1)]
    [InlineData("enum Q : uint { A }", 0)]
    [InlineData("extension N : N2 { }", 1)]
    [InlineData("extension N : int { }", 1)]
    public void 継承の並びに書けない型を報告する(string source, int expected)
        => Assert.Equal(expected, Count(source, "SG0347"));

    [Theory]
    [InlineData("static const float K;", 1)]
    [InlineData("static const half K;", 1)]
    [InlineData("static const bool K;", 0)]
    [InlineData("static const EC K;", 0)]
    [InlineData("static int K;", 1)]
    public void 値の要件に使用できない型と修飾子を報告する(string requirement, int expected)
        => Assert.Equal(expected, Count($"interface IC {{ {requirement} }}\n", "SG0101"));

    [Theory]
    [InlineData("extension Q9 { }", 1)]
    [InlineData("extension N : Q9 { }", 1)]
    [InlineData("extension N { }", 0)]
    [InlineData("typealias A1 = N;\nextension A1 { }", 0)]
    [InlineData("extension float : IDifferentiable { }", 0)]
    public void 宣言が存在しない型の_extension_を報告する(string source, int expected)
        => Assert.Equal(expected, Count(source, "CF0310"));

    [Theory]
    [InlineData("IArithmetic", "true", 0)]
    [InlineData("__BuiltinFloatingPointType", "1", 0)]
    [InlineData("__BuiltinFloatingPointType", "i", 0)]
    [InlineData("IFloat", "i", 0)]
    [InlineData("IFloat", "true", 1)]
    [InlineData("IFloat", "int2(i)", 1)]
    [InlineData("IInteger", "1.0", 1)]
    [InlineData("IB", "i", 1)]
    public void 推論した型引数は制約に適合するスカラーに広がる(string constraint, string argument, int expected)
        => Assert.Equal(expected, Count($"void f<T : {constraint}>(T x) {{ }}\nvoid h() {{ f({argument}); }}\n", "SG0349"));

    private static int Count(string source, string id)
        => Diagnose(Globals + source).Count(d => d.Id == id);

    private static ImmutableArray<Diagnostic> Diagnose(string source)
    {
        SourceText text = SourceText.From($"{source}\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) {{ }}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }
}
