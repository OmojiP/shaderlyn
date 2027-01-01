using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang のジェネリックの制約と値の仮引数、名前空間の取り込みの検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangConstraintUseTests
{
    private static int Count(string code, string id)
    {
        SourceText text = SourceText.From(code + "\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Count(d => d.Id == id);
    }

    private static string Entry(string declarations, string body) => $"{declarations}\n[shader(\"compute\")][numthreads(1, 1, 1)]\nvoid main() {{ {body} }}";

    [Theory]
    [InlineData("IScalarFloatingPoint", "float", 0)]
    [InlineData("IScalarFloatingPoint", "float3", 1)]
    [InlineData("IFloatingPoint", "float3", 0)]
    [InlineData("INumeric", "float3x3", 0)]
    [InlineData("INumeric", "int2x2", 1)]
    [InlineData("INumeric", "bool", 1)]
    [InlineData("IDotProduct", "float3x3", 1)]
    [InlineData("IUnsignedIntegerType", "uint3", 0)]
    [InlineData("IUnsignedIntegerType", "int3", 1)]
    [InlineData("IBuiltinScalarTypeDispatchMarker", "E", 1)]
    [InlineData("IBuiltinScalarShapedType", "U", 1)]
    [InlineData("IScalarShapedType", "U", 0)]
    [InlineData("IScalarShapedType", "S", 1)]
    [InlineData("IFloat", "int", 1)]
    [InlineData("IMine", "float", 1)]
    [InlineData("IMine", "V", 0)]
    public void numericsモジュールのインターフェイスの適合を判定する(string requirement, string type, int expected)
        => Assert.Equal(expected, Count(Entry($$"""
            import slang.numerics;
            struct S { int x; };
            enum E { a };
            struct U : IScalarShapedType { typealias Scalar = This; typealias Mask = bool; static This fromScalar(This v) { return v; } };
            interface IMine { };
            struct V : IMine { int x; };
            void r<T : {{requirement}}>() { }
            """, $"r<{type}>();"), "SG0349"));

    [Fact]
    public void 利用者のextensionで適合が増える場合は判定しない()
        => Assert.Equal(0, Count(Entry("import slang.numerics;\ninterface IMine { };\nextension<T : IScalarFractional> T : IMine { }\nvoid r<T : IMine>() { }", "r<float>();"), "SG0349"));

    [Theory]
    [InlineData("struct A { int v; }; struct B { int v; };", 1)]
    [InlineData("struct A { int v; }; struct B { int v; __init(A a) { v = a.v; } };", 0)]
    [InlineData("struct A { int v; }; struct B { int v; __init(int a) { v = a; } };", 1)]
    [InlineData("struct A { int v; }; struct B { A v; };", 0)]
    [InlineData("struct A { int v; }; struct B { int v; }; extension B { static B make(A a) { return {}; } }", 0)]
    public void 型の仮引数どうしの変換の制約を検査する(string types, int expected)
        => Assert.Equal(expected, Count(Entry(types + "\nT convert<T, F>(F x) where T(F) { return {}; }", "A s = { 1 }; B t = convert<B, A>(s);"), "SG0349"));

    [Fact]
    public void 暗黙の変換の制約は明示的な初期化関数では満たさない()
        => Assert.Equal(1, Count(Entry("struct A { int v; }; struct B { int v; __init(A a) { v = a.v; } };\nT convert<T, F>(F x) where T(F) implicit { return {}; }",
            "A s = { 1 }; B t = convert<B, A>(s);"), "SG0349"));

    [Theory]
    [InlineData("struct P<each T> where nonempty(T) { int x; };", "P<> s;", 1)]
    [InlineData("struct P<each T> where nonempty(T) { int x; };", "P<int> s;", 0)]
    [InlineData("struct P<each T> { int x; };", "P<> s;", 0)]
    [InlineData("struct P<each T> where countof(T) == 2 { int x; };", "P<int> s;", 1)]
    [InlineData("struct P<each T> where countof(T) == 2 { int x; };", "P<int, int> s;", 0)]
    [InlineData("int g<each T>(expand each T a) where T == int { return __first(a); }", "g(1);", 1)]
    [InlineData("int g<each T>(expand each T a) where T == int where nonempty(T) { return __first(a); }", "g(1);", 0)]
    [InlineData("int g<each T>(expand each T a) where countof(T) == 1 + 1 { return 0; }", "g(1);", 1)]
    [InlineData("int g<each T>(expand each T a) where countof(T) == 2 { return 0; }", "g(1, 2);", 0)]
    [InlineData("int g<each T>(expand each T a) where countof(T) == 2 { return 0; }\nint g(int a) { return 1; }", "g(1);", 0)]
    [InlineData("void bar<let N : int, each I>() where countof(I) == N { }\nvoid q<let N : int, let M : int, each I>() where countof(I) == N { bar<M, I>(); }", "", 1)]
    [InlineData("void bar<let N : int, each I>() where countof(I) == N { }\nvoid q<let N : int, let M : int, each I>() where countof(I) == N { bar<N, I>(); }", "", 0)]
    [InlineData("void bar<let N : int, each I>() where countof(I) == N { }\nvoid q<each I>() { bar<countof(I), I>(); }", "", 0)]
    [InlineData("struct N { };\nstruct P<each T> where nonempty(T) { int x; };\nstruct Q<each T> { typealias R = __packBranch(T, N, P<T>); };", "Q<int> q;", 0)]
    [InlineData("struct N { };\nstruct P<each T> where nonempty(T) { int x; };\nstruct Q<each T> { typealias R = __packBranch(T, P<T>, N); };", "Q<int> q;", 1)]
    public void 並びの制約を検査する(string declarations, string body, int expected)
        => Assert.Equal(expected, Count(Entry(declarations, body), "SG0354"));

    [Theory]
    [InlineData("#lang 2026", "struct S { I a; int n = 0; };", "S s = {};", 1)]
    [InlineData("#lang 2025", "struct S { I a; int n = 0; };", "S s = {};", 0)]
    [InlineData("#lang 2026", "struct S { I a; int n = 0; };", "S s = { A() };", 0)]
    [InlineData("#lang 2026", "struct S { I a = A(); int n = 0; };", "S s = {};", 0)]
    [InlineData("#lang 2026", "struct S { Optional<I> a; int n = 0; };", "S s = {};", 0)]
    [InlineData("#lang 2026", "struct T { I a; }; struct S { T a; };", "S s = S();", 1)]
    [InlineData("#lang 2026", "struct S { I a; __init() { a = A(); } };", "S s = {};", 0)]
    [InlineData("#lang 2026", "", "I s = {};", 1)]
    public void 既定の値が存在しないインターフェイスの初期化を報告する(string directive, string declarations, string body, int expected)
        => Assert.Equal(expected, Count(Entry($"{directive}\ninterface I {{ float g(); }};\nstruct A : I {{ float v; float g() {{ return v; }} }};\n{declarations}", body), "SG0351"));

    [Theory]
    [InlineData("0", 1)]
    [InlineData("Mode.A", 0)]
    [InlineData("(Mode)0", 0)]
    [InlineData("Other.P", 1)]
    [InlineData("K", 1)]
    public void 列挙型の値の仮引数に渡す値を検査する(string argument, int expected)
        => Assert.Equal(expected, Count(Entry("enum Mode { A, B };\nenum Other { P, Q };\nstatic const int K = 1;\nint g<let m : Mode>(int v) { return v; }", $"g<{argument}>(1);"), "HL0347"));

    [Theory]
    [InlineData("BFloat16 q(float t) { return t; }", 1)]
    [InlineData("BFloat16 q(float t) { return BFloat16(t); }", 0)]
    [InlineData("float q(BFloat16 t) { float x = t; return x; }", 1)]
    [InlineData("BFloat16 q(BFloat16 t) { BFloat16 x = t; return x; }", 0)]
    [InlineData("BFloat16 q<T : IFloatingPointCoopElement>(T t) { return t; }", 1)]
    public void 小さい浮動小数点数の型の暗黙の変換を報告する(string code, int expected)
        => Assert.Equal(expected, Count(code, "SG0510"));

    [Theory]
    [InlineData("uint q() { return 1; }", "uint q() { return 2; }", "", "q();", 1)]
    [InlineData("uint q() { return 1; }", "uint q(int a) { return 2; }", "", "q();", 0)]
    [InlineData("uint q() { return 1; }", "uint q() { return 2; }", "uint q() { return 3; }", "q();", 0)]
    [InlineData("uint q() { return 1; }", "uint q() { return 2; }", "", "A::q();", 0)]
    [InlineData("uint q() { return 1; } namespace C { uint q() { return 3; } }", "uint r() { return 2; }", "", "using namespace A::C; q();", 0)]
    [InlineData("struct Q { int x; };", "struct Q { int x; };", "", "Q q;", 1)]
    [InlineData("static const uint q = 1;", "static const uint q = 2;", "", "uint v = q;", 1)]
    public void 複数の名前空間にある名前の使用を報告する(string first, string second, string outside, string body, int expected)
        => Assert.Equal(expected, Count(Entry($"namespace A {{ {first} }}\nnamespace B {{ {second} }}\n{outside}", "using namespace A; using namespace B; " + body), "SG0415"));

    /// <summary>名前空間ごとに宣言の種類が違う名前は、使用する位置に合う宣言を指す (slangc 2026.19 で確認)。</summary>
    [Theory]
    [InlineData("uint q() { return 1; }", "struct q { int x; };", "b[0] = q();")]
    [InlineData("uint q() { return 1; }", "struct q { int x; __init(int a) { x = a; } };", "b[0] = q();")]
    [InlineData("uint q() { return 1; }", "static const uint q = 1;", "b[0] = q();")]
    [InlineData("uint q() { return 1; }", "static const uint q = 1;", "b[0] = q;")]
    [InlineData("struct q { int x; };", "static const uint q = 1;", "b[0] = q;")]
    [InlineData("struct q { int x; };", "uint q() { return 1; }", "q v;")]
    [InlineData("namespace q { static const uint z = 1; }", "static const uint q = 1;", "b[0] = q.z;")]
    [InlineData("namespace q { static const uint z = 1; }", "enum q { K };", "b[0] = q.z;")]
    [InlineData("struct q<T> { T x; };", "typealias q = float;", "q v;")]
    public void 種類が違う同じ名前の宣言を取り違えない(string first, string second, string use)
    {
        foreach ((string a, string b) in new[] { (first, second), (second, first) })
        {
            SourceText text = SourceText.From(Entry($"namespace A {{ {a} }}\nnamespace B {{ {b} }}\nRWStructuredBuffer<uint> b;", "using namespace A; using namespace B; " + use) + "\n", "a.slang");
            ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
            Assert.DoesNotContain(new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()), d => d.Severity == DiagnosticSeverity.Error);
        }
    }

    [Theory]
    [InlineData("triangle", 1)]
    [InlineData("triangle_cw", 0)]
    public void shader属性のないハルシェーダーの出力の形を検査する(string topology, int expected)
        => Assert.Equal(expected, Count($$"""
            struct O { float4 p : SV_Position; };
            struct P { float e[3] : SV_TessFactor; float i : SV_InsideTessFactor; };
            P pc() { P o; o.e[0] = 1; o.e[1] = 1; o.e[2] = 1; o.i = 1; return o; }
            [domain("tri")] [partitioning("integer")] [outputtopology("{{topology}}")] [outputcontrolpoints(3)] [patchconstantfunc("pc")]
            O main(InputPatch<O, 3> p, uint i : SV_OutputControlPointID) { return p[i]; }
            """, "SG0304"));

    /// <summary>前の仮引数とその関連型を指す既定の型引数 (slangc 2026.19 の E38029)。</summary>
    [Theory]
    [InlineData(1, "void g<T : IElement = El, U : IData = T.DataType, V : IStrong = U>() { }", "g();")]
    [InlineData(1, "void g<T : IElement, V : IStrong = T.DataType>() { }", "g<El>();")]
    [InlineData(1, "void g<T : IElement, V : IStrong = T.DataType>(T t) { }", "El e; g(e);")]
    [InlineData(1, "void g<T : IMid = Mid, V : IStrong = T.E.DataType>() { }", "g();")]
    [InlineData(1, "void g<T : IElement = ElNested, V : IStrong = T.DataType>() { }", "g();")]
    [InlineData(1, "void h<T : IElement, V : IStrong = T.DataType>() { }\nvoid g<U : IElement>() { h<U>(); }", "g<ElS>();")]
    [InlineData(1, "void h<T : IData, V : IStrong = T>() { }\nvoid g<U : IData>() { h<U>(); }", "g<Strong>();")]
    [InlineData(1, "struct G<T : IElement, V : IStrong = T.DataType> { int x; }", "G<El> a;")]
    [InlineData(1, "struct G<T : IData = Good, V : IStrong = T> { int x; }", "G a;")]
    // 型引数を書かない型では、T の制約だけで判定する
    [InlineData(1, "struct G<T : IElement = ElS, V : IStrong = T.DataType> { int x; }", "G a;")]
    [InlineData(0, "struct G<T : IElement = ElS, V : IStrong = T.DataType> { int x; }", "G<ElS> a; G<El, Strong> b;")]
    [InlineData(0, "void g<T : IElement = ElS, U : IData = T.DataType, V : IStrong = U>() { }", "g(); g<ElS>(); g<El, Good, Strong>(); g<El, Strong>();")]
    [InlineData(0, "void g<T : IElement, V : IStrong = T.DataType>(T t) { }", "ElS e; g(e);")]
    [InlineData(0, "extension Good : IStrong { }\nvoid g<T : IElement = El, V : IStrong = T.DataType>() { }", "g();")]
    [InlineData(0, "void h<T : IElement, V : IStrong = T.DataType>() { }\nvoid g<U : IElement>() { h<U, Strong>(); }", "g<El>();")]
    [InlineData(0, "void h<T : IData, V : IData = T>() { }\nvoid g<U : IData>() { h<U>(); }", "g<Good>();")]
    public void 既定の型引数が指す型の制約を検査する(int expected, string declaration, string body)
        => Assert.Equal(expected, Count(Entry("""
            interface IData { }
            interface IStrong { }
            interface IElement { associatedtype DataType : IData; }
            interface IMid { associatedtype E : IElement; }
            struct Good : IData { }
            struct Strong : IData, IStrong { }
            struct El : IElement { typealias DataType = Good; }
            struct ElS : IElement { typealias DataType = Strong; }
            struct ElNested : IElement
            {
                struct DataType : IData { }
            }
            struct Mid : IMid { typealias E = El; }

            """ + declaration, body), "SG0349"));
}
