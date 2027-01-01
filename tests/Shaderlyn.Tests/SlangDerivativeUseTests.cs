using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の自動微分と、コンパイル先で使用できない宣言の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangDerivativeUseTests
{
    private const string Forward = "b[0] = fwd_diff(f)(diffPair(2.0f, 1.0f)).d;";
    private const string Backward = "var p = diffPair(2.0f, 0.0f); bwd_diff(f)(p, 1.0f); b[0] = p.d;";
    private const string ForwardFunction = "\nDifferentialPair<float> fw(DifferentialPair<float> x) { return x; }";

    private static int Count(string declarations, string body, string id, string? target = null)
    {
        string code = $"RWStructuredBuffer<float> b;\ngroupshared float g;\n{declarations}\n[shader(\"compute\")][numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID) {{ {body} }}\n";
        SourceText text = SourceText.From(code, "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(target: target), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Count(d => d.Id == id);
    }

    [Theory]
    [InlineData("g = x;", 1)]
    [InlineData("b[0] = x;", 1)]
    [InlineData("g += x * 2;", 1)]
    [InlineData("float y = x; g = y;", 1)]
    [InlineData("b[0] = sin(x);", 1)]
    [InlineData("float y = x; y = 0; g = y;", 0)]
    [InlineData("x = 0; g = x;", 0)]
    [InlineData("g = detach(x);", 0)]
    [InlineData("g = 1.0;", 0)]
    [InlineData("b[0] = floor(x);", 0)]
    [InlineData("int y = int(x); g = y;", 0)]
    [InlineData("float v[2]; v[0] = x;", 0)]
    public void 関数の外の変数への微分する値の書き込みを報告する(string statement, int expected)
        => Assert.Equal(expected, Count($"[Differentiable] float f(float x) {{ {statement} return x; }}", "", "SG0360"));

    [Theory]
    [InlineData("[Differentiable] float k(float x) { return x; }", "s = k(v);", 1)]
    [InlineData("[Differentiable] float k(no_diff float x) { return x; }", "s = k(1.0);", 1)]
    [InlineData("[Differentiable] float k<T : IFloat>(T x) { return 1; }", "s = k(v);", 1)]
    [InlineData("struct M { [Differentiable] static float k(float x) { return x; } }", "s = M.k(v);", 1)]
    [InlineData("[ForwardDifferentiable] float k(float x) { return x; }", "s = k(v);", 0)]
    [InlineData("[__readNone][Differentiable] float k(float x) { return x; }", "s = k(v);", 1)]
    [InlineData("[__readNone] void d(inout DifferentialPair<float> x, float y) { }\n[__readNone][BackwardDerivative(d)] float k(float x) { return x; }", "s = k(v);", 0)]
    [InlineData("[__readNone] void d(inout DifferentialPair<float> x, float y) { }\n[__readNone][BackwardDerivative(d)] float k(float x) { return x; }", "s = k(w);", 1)]
    [InlineData("void d(inout DifferentialPair<float> x, float y) { }\n[__readNone][BackwardDerivative(d)] float k(float x) { return x; }", "s = k(v);", 1)]
    [InlineData("float k(float x) { return x; }", "s = k(v);", 0)]
    [InlineData("[Differentiable] float k(float x) { return x; }", "s = no_diff k(v);", 0)]
    [InlineData("[Differentiable] float k(float x) { return x; }", "if (false) s = k(v);", 0)]
    [InlineData("", "s = sin(v);", 0)]
    [InlineData("", "s = length(float2(w, 1));", 1)]
    [InlineData("", "s += w;", 1)]
    [InlineData("", "s = detach(w);", 0)]
    [InlineData("", "s = round(w);", 0)]
    public void no_diffの出力の仮引数への微分する値の書き込みを報告する(string declarations, string statement, int expected)
        => Assert.Equal(expected, Count($"{declarations}\n[Differentiable] void f(no_diff float v, float w, no_diff inout float s) {{ {statement} }}", "", "SG0360"));

    [Theory]
    [InlineData("[Differentiable] float p(float v) { return v; }\n[Differentiable] float p(float2 v) { return v.x; }\n[PrimalSubstituteOf(p)] float q(float v) { return v; }", 1)]
    [InlineData("[Differentiable] float p(float v) { return v; }\nfloat p(float2 v) { return v.x; }\n[PrimalSubstituteOf(p)] float q(float2 v) { return v.x; }", 0)]
    [InlineData("[Differentiable] T p<T : IFloat>(T v) { return v; }\n" + VectorOverload + "__generic<T : __BuiltinFloatingPointType, let N : int>\n[PrimalSubstituteOf(p)][Differentiable] vector<T, N> q(vector<T, N> v) { return v; }", 1)]
    [InlineData(VectorOverload + "__generic<T : __BuiltinFloatingPointType, let N : int>\n[PrimalSubstituteOf(p)][Differentiable] vector<T, N> q(vector<T, N> v) { return v; }", 0)]
    public void 多重定義に対する微分の属性を検査する(string declarations, int expected)
        => Assert.Equal(expected, Count(declarations, "", "SG0360"));

    private const string VectorOverload = "__generic<T : __BuiltinFloatingPointType, let N : int>\n[Differentiable] vector<T, N> p(vector<T, N> v) { return v; }\n";

    [Theory]
    [InlineData("nope", "", 1)]
    [InlineData("nope<float>", "", 1)]
    [InlineData("k", "", 0)]
    [InlineData("sin", "", 0)]
    [InlineData("k<float>", "let x = fwd_diff(k<int>)(diffPair(3, 1));", 1)]
    [InlineData("k<float>", "let x = fwd_diff(k<float>)(diffPair(3.0, 1.0));", 0)]
    public void 微分を追加する対象の関数を検査する(string target, string body, int expected)
        => Assert.Equal(expected, Count($"T k<T : IArithmetic>(T x) {{ return x; }}\n__func_extension fwd_diff({target})(DifferentialPair<float> x) -> DifferentialPair<float> {{ return x; }}", body, "SG0360"));

    [Theory]
    [InlineData("inout P p", "float", Forward, 1)]
    [InlineData("P p", "float", Forward, 0)]
    [InlineData("inout P p", "float", "b[0] = f(1);", 0)]
    public void 微分するポインターの出力と微分する値の混在を報告する(string parameter, string type, string body, int expected)
        => Assert.Equal(expected, Count($"struct P : IDifferentiablePtrType {{ typealias Differential = P; uint o; }}\n[Differentiable] {type} m({parameter}, float x) {{ return x; }}\n"
            + "[Differentiable] float f(float x) { P p; p.o = 1; return m(p, x); }", body, "SG0360"));

    [Theory]
    [InlineData("let p = DifferentialPair<CoopVec<uint, 4>>(CoopVec<uint, 4>(1), CoopVec<uint, 4>(0));", 1)]
    [InlineData("let p = DifferentialPair<CoopVec<float, 4>>(CoopVec<float, 4>(1), CoopVec<float, 4>(0));", 0)]
    [InlineData("DifferentialPair<vector<int, 4>> p;", 1)]
    [InlineData("DifferentialPair<int[3]> p;", 1)]
    [InlineData("DifferentialPair<float[3]> p;", 0)]
    [InlineData("DifferentialPair<E> p;", 1)]
    [InlineData("DifferentialPair<F> p;", 0)]
    [InlineData("DifferentialPair<G> p;", 0)]
    public void DifferentialPairの型引数を検査する(string body, int expected)
        => Assert.Equal(expected, Count("struct E { int a; }\nstruct F : IDifferentiable { float a; }\nstruct G { int a; }\nextension G : IDifferentiable { }", body, "SG0349"));

    [Theory]
    [InlineData("int2 i = 1; let x = diffPair(i, i);", 1)]
    [InlineData("let x = diffPair(true);", 1)]
    [InlineData("let x = diffPair(3, 1);", 0)]
    [InlineData("int2 i = 1; let x = diffPair(float2(i), i);", 0)]
    public void diffPairに渡す整数のベクトルを報告する(string body, int expected)
        => Assert.Equal(expected, Count("", body, "SG0509"));

    [Theory]
    [InlineData("float f(float x) { return x; }", Forward, 1)]
    [InlineData("[ForwardDifferentiable] float f(float x) { return x; }", Forward, 0)]
    [InlineData("[ForwardDifferentiable] float f(float x) { return x; }", Backward, 1)]
    [InlineData("[ForwardDerivative(fw)] float f(float x) { return x; }" + ForwardFunction, Backward, 1)]
    [InlineData("[ForwardDerivative(fw)][Differentiable] float f(float x) { return x; }" + ForwardFunction, Backward, 0)]
    [InlineData("[TreatAsDifferentiable] float f(float x) { return x; }", Backward, 0)]
    [InlineData("[PrimalSubstitute(s)] float f(float x) { return x; }\n[Differentiable] float s(float x) { return x; }", Forward, 0)]
    [InlineData("float f(float x) { return x; }", "let k = fwd_diff(f);", 0)]
    [InlineData("float f(float x) { return x; }\n__func_extension fwd_diff(f)(DifferentialPair<float> x) -> DifferentialPair<float> { return x; }", Forward, 0)]
    [InlineData("T f<T : IArithmetic>(T x) { return x; }\n__func_extension<T : IFloat> fwd_diff(f<T>)(DifferentialPair<T> x) -> DifferentialPair<T> where T.Differential == T { return x; }", "b[0] = fwd_diff(f<float>)(diffPair(2.0f, 1.0f)).d;", 0)]
    public void 微分できない関数の微分を報告する(string declarations, string body, int expected)
        => Assert.Equal(expected, Count(declarations, body, "SG0360"));

    [Theory]
    [InlineData("[Differentiable] float f(float x) { if (x > 1.0) abort(\"a\"); return x; }", Backward, 1)]
    [InlineData("[Differentiable] float f(float x) { if (x > 1.0) abort(\"a\"); return x; }", Forward, 0)]
    [InlineData("void h() { abort(\"a\"); }\n[Differentiable] float f(float x) { no_diff h(); return x; }", Backward, 0)]
    [InlineData("[Differentiable] float h(float x) { abort(\"a\"); return x; }\n[Differentiable] float f(float x) { return h(x); }", Backward, 1)]
    public void 後ろ向きに微分する関数のabortを報告する(string declarations, string body, int expected)
        => Assert.Equal(expected, Count(declarations, body, "SG0360"));

    [Theory]
    [InlineData("float h<T>(T v) { return 1; }", "h(x)", 1)]
    [InlineData("T h<T>(T v) { return v; }", "h(x)", 1)]
    [InlineData("float h<let N : int>(float v) { return v; }", "h<3>(x)", 1)]
    [InlineData("float h<T>(int v) { return 1; }", "h<float>(int(x))", 0)]
    [InlineData("float h(int v) { return 1; }", "h(int(x))", 0)]
    [InlineData("float h<T>(no_diff T v) { return 1; }", "h(x)", 0)]
    [InlineData("float h<T>(T v) { return 1; }", "no_diff h(x)", 0)]
    [InlineData("int h<T>(T v) { return 1; }", "x * h(x)", 0)]
    public void 微分しないジェネリックな関数の呼び出しを報告する(string function, string call, int expected)
        => Assert.Equal(expected, Count($"{function}\n[Differentiable] float f(float x) {{ return {call}; }}", "", "SG0360"));

    [Theory]
    [InlineData("[ForwardDerivative(fw)] float f(float x) { return x; }\nDifferentialPair<float> fw<T : IDifferentiable>(DifferentialPair<float> x) { return x; }", 1)]
    [InlineData("[ForwardDerivative(fw)] float f(float x) { return x; }\nDifferentialPair<float> fw<let N : int = 2>(DifferentialPair<float> x) { return x; }", 0)]
    [InlineData("[ForwardDerivative(fw)] float f<let N : int>(float x) { return x; }\nDifferentialPair<float> fw<let N : int>(DifferentialPair<float> x) { return x; }", 0)]
    [InlineData("float f<let N : int>(float x) { return x; }\n[ForwardDerivativeOf(f)] DifferentialPair<float> fw<let N : int>(DifferentialPair<float> x) { return x; }", 1)]
    [InlineData("[Differentiable] T f<T : __BuiltinFloatingPointType>(T v) { return v; }\n[ForwardDerivativeOf(f)] DifferentialPair<T> fw<T : __BuiltinFloatingPointType>(DifferentialPair<T> v) { return v; }", 0)]
    public void 特定できない微分の関数の型引数を報告する(string declarations, int expected)
        => Assert.Equal(expected, Count(declarations, "", "SG0360"));

    [Theory]
    [InlineData("__func_extension sizeof(float)(float x) -> float { return x; }", "", 1)]
    [InlineData("float h(float x) { return x; }\n__func_extension __apply(h)(float x) -> float { return x; }", "", 1)]
    [InlineData("struct C { };\nfloat h(float x) { return x; }\n__func_extension __apply(h)(float x) -> Tuple<float, C> { return makeTuple(x, C()); }", "", 0)]
    [InlineData("float h(float x) { return x; }\n__func_extension fwd_diff((h))(DifferentialPair<float> x) -> DifferentialPair<float> { return x; }", "", 1)]
    [InlineData("float h(float x) { return x; }", "let q = __apply(h);", 0)]
    [InlineData("float h(float x) { return x; }\n__func_extension fwd_diff(h)(DifferentialPair<float> x) -> DifferentialPair<float> { return x; }", "let q = __apply(h);", 1)]
    [InlineData("float h(float x) { return x; }", "let q = __apply(h)(1.0);", 1)]
    public void func_extensionとapplyの書式を検査する(string declarations, string body, int expected)
        => Assert.Equal(expected, Count(declarations, body, "SG0360"));

    [Theory]
    [InlineData("float q(S.Differential x) { return x.a; }", "", 1)]
    [InlineData("float q(S.Differential x) { return x.zz; }", "", 1)]
    [InlineData("float q(S.Differential x) { return x.c; }", "", 0)]
    [InlineData("", "var d = S.Differential(1.0f, 2.0f);", 1)]
    [InlineData("", "var d = S.Differential(1.0f);", 0)]
    public void 作成されたDifferentialの型のメンバーを検査する(string declarations, string body, int expected)
        => Assert.Equal(expected, Count("struct S : IDifferentiable { no_diff float a; float c; };\n" + declarations, body, "SG0361"));

    [Theory]
    [InlineData(Forward, 1)]
    [InlineData("", 0)]
    public void 微分した関数の再帰を報告する(string body, int expected)
        => Assert.Equal(expected, Count("[Differentiable] float f(float x) { if (x <= 0) return 0.0; return x + f(x - 1); }", body, "SG0601"));

    [Theory]
    [InlineData("int", 1)]
    [InlineData("float", 0)]
    public void DifferentialPairのCoopVecの要素を検査する(string element, int expected)
        => Assert.Equal(expected, Count($"void q(DifferentialPair<CoopVec<{element}, 4>> p) {{ }}", "", "SG0349"));

    [Theory]
    [InlineData("I o = mk(id.x); b[0] = o.c(3.0);", 1)]
    [InlineData("I o = A(); if (id.x > 0) o = D(); b[0] = o.c(1);", 1)]
    [InlineData("I o; if (id.x == 0) o = A(); else o = A(); b[0] = o.c(1);", 0)]
    [InlineData("I o = D(); o = A(); b[0] = o.c(1);", 0)]
    [InlineData("I o = mk(id.x);", 0)]
    public void Specializeのインターフェイスの動的ディスパッチを報告する(string body, int expected)
        => Assert.Equal(expected, Count("[Specialize] interface I { float c(float x); }\nstruct A : I { float c(float x) { return x; } }\nstruct D : I { float c(float x) { return x * 2; } }\n"
            + "I mk(uint i) { if (i == 0) return A(); return D(); }", body, "SG0409"));

    [Theory]
    [InlineData("String s = \"a\"; b[0] = reinterpret<int>(s);", 1)]
    [InlineData("b[0] = reinterpret<int>(1.0f);", 0)]
    public void Stringのreinterpretを報告する(string body, int expected) => Assert.Equal(expected, Count("", body, "SG0409"));

    [Theory]
    [InlineData("spirv", "String s = \"a\"; b[0] = s.getLength();", 1)]
    [InlineData("cpp", "String s = \"a\"; b[0] = s.getLength();", 1)]
    [InlineData(null, "String s = \"a\"; b[0] = s.getLength();", 0)]
    public void StringのgetLengthを使用できないコンパイル先を報告する(string? target, string body, int expected)
        => Assert.Equal(expected, Count("", body, "SG0703", target));

    [Theory]
    [InlineData("hlsl", 1)]
    [InlineData("spirv", 0)]
    public void 微分の関数のコンパイル先を検査する(string target, int expected)
        => Assert.Equal(expected, Count("[ForwardDerivative(fw)] float f(float x) { return x; }\n[require(spirv)]" + ForwardFunction, Forward, "SG0703", target));

    [Theory]
    [InlineData("WTexture2D<float4> t;", "t[id.xy] = 1;", 1)]
    [InlineData("WTexture2D<float4> t;", "t.Store(id.xy, 1);", 0)]
    public void 書き込み専用のテクスチャの添字を報告する(string declarations, string body, int expected)
        => Assert.Equal(expected, Count(declarations, body, "SG0509"));

    [Theory]
    [InlineData("wgsl", "[format(\"rgba16f\")] RWTexture2D<float4> t;", "t[id.xy] = 1;", 1)]
    [InlineData("wgsl", "[format(\"rgba32f\")] RWTexture2D<float4> t;", "t[id.xy] = 1;", 0)]
    [InlineData("wgsl", "[format(\"rgba16f\")] RWTexture2D<float4> t;", "", 0)]
    [InlineData("wgsl", "", "b[0] = float(uint16_t(id.x));", 1)]
    [InlineData("wgsl", "", "uint16_t a = uint16_t(id.x);", 0)]
    [InlineData("wgsl", "", "uint16_t a = 3; b[0] = a;", 0)]
    [InlineData("wgsl", "StructuredBuffer<uint16_t> k;", "b[0] = k[0];", 1)]
    [InlineData("wgsl", "StructuredBuffer<uint16_t> k;", "", 0)]
    [InlineData("wgsl", "static const uint16_t K = 3;", "b[0] = K;", 0)]
    [InlineData("metal", "", "b[0] = float(double(b[1]) * 2);", 1)]
    [InlineData("spirv", "", "b[0] = float(double(b[1]) * 2);", 0)]
    [InlineData("metal", "RWTexture2D<uint2> k;", "InterlockedAdd(k[id.xy].x, 1);", 1)]
    [InlineData("metal", "RWTexture2D<uint> k;", "InterlockedAdd(k[id.xy], 1);", 0)]
    [InlineData("metal", "RWStructuredBuffer<uint2> k;", "InterlockedAdd(k[0].x, 1);", 0)]
    [InlineData("spirv", "[[vk::shader_record]] cbuffer A { uint x; }\n[[vk::shader_record]] cbuffer B { uint y; }", "", 1)]
    [InlineData("spirv", "[[vk::shader_record]] cbuffer A { uint x; }", "", 0)]
    public void コンパイル先で使用できない型と形式を報告する(string target, string declarations, string body, int expected)
        => Assert.Equal(expected, Count(declarations, body, "SG0411", target));

    [Theory]
    [InlineData("metal", "v[0].p = 1;", 1)]
    [InlineData("metal", "V o; o.p = 1; v[0] = o;", 0)]
    [InlineData("metal", "if (false) v[0].p = 1;", 0)]
    [InlineData("spirv", "v[0].p = 1;", 0)]
    public void Metalのメッシュシェーダーの出力の一部への書き込みを報告する(string target, string statement, int expected)
        => Assert.Equal(expected, Count("struct V { float4 p : SV_Position; };\n[shader(\"mesh\")][numthreads(1, 1, 1)][outputtopology(\"triangle\")]\n"
            + $"void ms(out vertices V v[3], out indices uint3 t[1]) {{ SetMeshOutputCounts(3, 1); {statement} t[0] = uint3(0, 1, 2); }}", "", "SG0411", target));
}
