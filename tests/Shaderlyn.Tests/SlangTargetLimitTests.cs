using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang のコンパイル先ごとの、ポインター・関数型・ヒットの属性・能力の指定の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangTargetLimitTests
{
    private const string Functions = "int one(int x) { return x + 1; }\nint two(int x) { return x + 2; }\nint ap(functype(int) -> int f, int x) { return f(x); }\n";

    private static int Count(string code, string id, string? target = null)
    {
        SourceText text = SourceText.From(code + "\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(target: target), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Count(d => d.Id == id);
    }

    private static string Entry(string declarations, string body)
        => $"RWStructuredBuffer<float> b;\n{declarations}\n[shader(\"compute\")][numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID) {{ {body} }}";

    // 呼び出しの経路は 12 の 10 乗個ある。経路ごとに調べると終わらない。
    [Fact(Timeout = 60_000)]
    public async Task 呼び出しの多い関数の解析が終わる()
    {
        string functions = "float f0(float x) { return x; }\n" + string.Concat(Enumerable.Range(1, 10)
            .Select(i => $"float f{i}(float x) {{ return {string.Join(" + ", Enumerable.Repeat($"f{i - 1}(x)", 12))}; }}\n"));

        Assert.Equal(0, await Task.Run(() => Count(Entry(functions, "b[0] = id.x > 0 && id.y > 0 ? f10(1.0f) : 0.0f;"), "SG0376", "spirv")));
    }

    [Theory]
    [InlineData("int* p = &b[0]; if (id.x == 0) p = u; o[0] = *p;", 1)]
    [InlineData("int* p = &b[0]; if (id.x == 0) p = (int*)(0x1000ull); o[0] = *p;", 1)]
    [InlineData("int* p = id.x == 0 ? &b[0] : u; o[0] = *p;", 1)]
    [InlineData("int* p = &b[0]; if (id.x == 0) p = u; *p = 1;", 1)]
    [InlineData("int* p = &b[0]; if (id.x == 0) p = &o[1]; o[0] = *p;", 0)]
    [InlineData("int* p = &b[0]; p = u; o[0] = *p;", 0)]
    [InlineData("int* p = &b[0]; if (id.x == 0) p = u;", 0)]
    [InlineData("int* p = &b[0]; if (false) p = u; o[0] = *p;", 0)]
    [InlineData("int* p = &b[0]; if (id.x == 0) p = u; else p = u + 1; o[0] = *p;", 0)]
    [InlineData("int* p = &b[0]; if (id.x == 0) { p = u; return; } o[0] = *p;", 0)]
    public void アドレス空間が混在するポインターを報告する(string body, int expected)
        => Assert.Equal(expected, Count($"RWStructuredBuffer<int> b;\nRWStructuredBuffer<int> o;\nuniform int* u;\n[shader(\"compute\")][numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID) {{ {body} }}", "SG0384", "spirv"));

    [Theory]
    [InlineData("uniform int u[];", "b[0] = k(u);", 1)]
    [InlineData("uniform int u[];\nint j(int a[]) { return k(a); }", "b[0] = j(u);", 1)]
    [InlineData("uniform int u[4];", "b[0] = k(u);", 0)]
    [InlineData("", "int l[3]; b[0] = k(l);", 0)]
    [InlineData("uniform int u[];", "", 0)]
    public void 大きさのない配列を渡した関数のgetCountを報告する(string declarations, string body, int expected)
        => Assert.Equal(expected, Count(Entry("int k(int a[]) { return a.getCount(); }\n" + declarations, body), "SG0308"));

    [Theory]
    [InlineData("b[0] = a(s(id.x), 1);", 1)]
    [InlineData("I p = A(); if (id.x > 0) p = B(); b[0] = a(p, 1);", 1)]
    [InlineData("b[0] = a(A(), 1) + a(B(), 1);", 0)]
    [InlineData("I p = A(); b[0] = a(p, 1);", 0)]
    [InlineData("", 0)]
    public void Specializeのインターフェイスの仮引数の動的ディスパッチを報告する(string body, int expected)
        => Assert.Equal(expected, Count(Entry("[Specialize]\ninterface I { float r(float x); }\nstruct A : I { float r(float x) { return x; } }\nstruct B : I { float r(float x) { return x * 2; } }\n"
            + "float a(I p, float v) { return p.r(v); }\nI s(uint i) { if (i == 0) return A(); return B(); }", body), "SG0375"));

    [Theory]
    [InlineData("spirv", 1)]
    [InlineData("hlsl", 1)]
    [InlineData("cpp", 0)]
    [InlineData(null, 0)]
    public void NativeStringのgetLengthを使用できないコンパイル先を報告する(string? target, int expected)
        => Assert.Equal(expected, Count(Entry("", "NativeString s = \"123\"; b[0] = s.getLength();"), "SG0380", target));

    [Theory]
    [InlineData("hlsl", 0)]
    [InlineData("wgsl", 1)]
    public void 関数型のstaticの変数を使用できないコンパイル先を報告する(string target, int expected)
        => Assert.Equal(expected, Count(Entry(Functions + "static functype(int) -> int g;", "g = (id.y > 0) ? one : two; b[0] = ap(g, 1);"), "SG0376", target));

    [Theory]
    [InlineData("spirv", "[5]", "[2]", 1)]
    [InlineData("glsl", "[4]", "[3]", 1)]
    [InlineData("spirv", "[5]", "[3]", 2)]
    [InlineData("spirv", "[4]", "[2]", 0)]
    [InlineData("spirv", "[3]", "", 0)]
    [InlineData("hlsl", "[5]", "[3]", 0)]
    [InlineData(null, "[5]", "[3]", 0)]
    public void 大きすぎるテッセレーション係数の配列を報告する(string? target, string edges, string insides, int expected)
        => Assert.Equal(expected, Count($"struct H {{ float4 p : SV_Position; }}\nstruct C {{ float e{edges} : SV_TessFactor; float i{insides} : SV_InsideTessFactor; }}\n"
            + "[domain(\"quad\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(4)][patchconstantfunc(\"pc\")][shader(\"hull\")]\n"
            + "H main(InputPatch<H, 4> p, uint i : SV_OutputControlPointID) { return p[i]; }\nC pc() { C c; c = {}; return c; }", "SG0384", target));

    [Theory]
    [InlineData("Ptr<int> p = __getAddress(g[1]);", 1)]
    [InlineData("Ptr<int, Access::ReadWrite, AddressSpace::GroupShared> p = __getAddress(g[1]);", 0)]
    [InlineData("let p = __getAddress(g[1]);", 0)]
    public void groupsharedのアドレスをデバイスのポインターに代入するコードを報告する(string body, int expected)
        => Assert.Equal(expected, Count(Entry("groupshared int g[4];", body), "CF0410"));

    [Theory]
    [InlineData("out groupshared T[4] v", 1)]
    [InlineData("T* v", 0)]
    public void groupsharedの仮引数のアドレスの代入を検査する(string parameter, int expected)
        => Assert.Equal(expected, Count(Entry($"void k<T : __BuiltinIntegerType>({parameter}) {{ T* p = __getAddress(v[1]); }}", ""), "CF0410"));

    [Theory]
    [InlineData("R::__subscript::get(0);", "SG0344", 1)]
    [InlineData("R r; r.v = 1; b[0] = r[0];", "SG0344", 0)]
    [InlineData("b[0] = L::__subscript();", "SG0344", 0)]
    [InlineData("b[0] = L::__subscript();", "SG0348", 0)]
    public void 型の名前からの添字の呼び出しを報告する(string body, string id, int expected)
        => Assert.Equal(expected, Count(Entry("struct R { float v; __subscript(int i) -> float { get { return v; } } }\nstruct L { static int __subscript() { return 1; } }", body), id));

    [Theory]
    [InlineData("zz", 1)]
    [InlineData("__subscript::zz", 1)]
    [InlineData("m", 0)]
    [InlineData("__subscript::get", 0)]
    public void 微分を追加する対象のメンバーを検査する(string member, int expected)
        => Assert.Equal(expected, Count($"struct R {{ __subscript(int i) -> float {{ get {{ return 1; }} }}\nint m() {{ return 1; }} }}\n__func_extension fwd_diff(R::{member})() -> void {{ }}", "SG0360"));

    [Theory]
    [InlineData("hlsl", "int k = 1; int* p = &k; b[0] = *p;", 1)]
    [InlineData("wgsl", "int k = 1; int* p = &k; b[0] = *p;", 1)]
    [InlineData("spirv", "int k = 1; int* p = &k; b[0] = *p;", 0)]
    [InlineData("cuda", "int k = 1; int* p = &k; b[0] = *p;", 0)]
    [InlineData("hlsl", "b[0] = id.x & 3;", 0)]
    [InlineData(null, "int k = 1; int* p = &k; b[0] = *p;", 0)]
    public void アドレスの取得を使用できないコンパイル先を報告する(string? target, string body, int expected)
        => Assert.Equal(expected, Count(Entry("", body), "SG0380", target));

    [Theory]
    [InlineData("functype(int) -> int l = (id.x > 0) ? one : two; b[0] = ap(l, 4);", 0)]
    [InlineData("b[0] = ap((id.x > 0) ? one : two, 4);", 0)]
    [InlineData("let l = (id.x > 0) ? one : two;", 0)]
    [InlineData("let l = (id.x > 0) ? one : two; b[0] = l(1);", 2)]
    [InlineData("int l = (id.x > 0) ? one : two;", 2)]
    [InlineData("b[0] = (id.x > 0) ? one : two;", 2)]
    public void 条件演算子で選んだ関数の値の使用を検査する(string body, int expected)
        => Assert.Equal(expected, Count(Entry(Functions, body), "HL0410", "hlsl"));

    [Theory]
    [InlineData("spirv", "b[0] = ap((id.x > 0) ? one : two, 4);", 1)]
    [InlineData("hlsl", "b[0] = ap((id.x > 0) ? one : two, 4);", 0)]
    [InlineData("cuda", "g = one; b[0] = ap(g, 1);", 1)]
    [InlineData("hlsl", "g = one; b[0] = ap(g, 1);", 0)]
    [InlineData("spirv", "b[0] = ap(one, 4);", 0)]
    public void コンパイル時に決まらない関数の受け渡しを報告する(string target, string body, int expected)
        => Assert.Equal(expected, Count(Entry(Functions + "groupshared functype(int) -> int g;", body), "SG0376", target));

    [Theory]
    [InlineData("cuda", "struct T { float v[9]; };", 1)]
    [InlineData("cuda", "struct T { float v[8]; };", 0)]
    [InlineData("cuda", "struct T { float3 a; float4 c; };", 0)]
    [InlineData("cuda", "struct T { half v; };", 1)]
    [InlineData("cuda", "struct T { int64_t v; };", 1)]
    [InlineData("spirv", "struct T { half v; };", 0)]
    public void OptiXのReportHitの属性を検査する(string target, string type, int expected)
        => Assert.Equal(expected, Count($"{type}\n[shader(\"intersection\")]\nvoid main() {{ T a = {{}}; ReportHit(1.0f, 1u, a); }}", "SG0384", target));

    [Theory]
    [InlineData("cuda", "RWBuffer<float>", 1)]
    [InlineData("compute", "RWBuffer<float>", 1)]
    [InlineData("cpp_cuda_glsl_hlsl_metal_spirv", "RWBuffer<float>", 1)]
    [InlineData("glsl_spirv", "RWBuffer<float>", 0)]
    [InlineData("hlsl", "RWBuffer<float>", 0)]
    [InlineData("cuda", "float", 0)]
    public void 型付きバッファーを使用できないコンパイル先を許す指定を報告する(string capability, string type, int expected)
        => Assert.Equal(expected, Count(Entry($"[require({capability})] struct S {{ {type} t; }};", ""), "SG0374"));

    [Theory]
    [InlineData("String", 1)]
    [InlineData("float", 0)]
    public void Stringを含む構造体のreinterpretを報告する(string type, int expected)
        => Assert.Equal(expected, Count(Entry("struct G<T> { T p; }", $"G<{type}> v; b[0] = reinterpret<int>(v);"), "SG0375"));

    [Fact]
    public void 別名のCoopMatをabortに渡す呼び出しを報告する()
        => Assert.Equal(1, Count(Entry("typealias Z = linalg::CoopMat<float, MemoryScope::Subgroup, 1, 1, linalg::CoopMatMatrixUse::MatrixA>;", "Z m = Z(1.0); abort(\"m=%f\", m);"), "SG0369", "spirv"));
}
