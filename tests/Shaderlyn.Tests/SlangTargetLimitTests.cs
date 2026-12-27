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
