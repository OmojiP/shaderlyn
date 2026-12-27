using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の <c>where</c> の制約、SPIR-V の機能の指定、ディスクリプターヒープの変換の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangConstraintTests
{
    private const string Types = """
        interface IA {}
        struct Yes : IA { int q; }
        struct No { int q; }
        struct Wide { double d; }
        struct Same { int d; }
        struct Made { double d; __init(int x) { d = x; } }
        struct Foo<A, B> { int v = 0; }
        struct Pack<each A> { int v = 0; }

        """;

    private static int Count(string code, string id, string? target = null, ImmutableArray<string> capabilities = default)
    {
        SourceText text = SourceText.From(code + "\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(target: target, capabilities: capabilities), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Count(d => d.Id == id);
    }

    private static string Entry(string declarations, string body, string require = "")
        => $"RWStructuredBuffer<float> b;\n{declarations}\n{require}[shader(\"compute\")][numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID) {{ {body} }}";

    [Theory]
    [InlineData("<A, B> Foo<A, B> where int(A)", "Foo<float, int>", 0)]
    [InlineData("<A, B> Foo<A, B> where int(A)", "Foo<No, int>", 1)]
    [InlineData("<A, B> Foo<A, B> where Wide(B)", "Foo<float, int>", 1)]
    [InlineData("<A, B> Foo<A, B> where Same(B)", "Foo<float, int>", 0)]
    [InlineData("<A, B> Foo<A, B> where Made(B)", "Foo<float, int>", 0)]
    [InlineData("<A, B> Foo<A, B> where int(A) where Wide(B)", "Foo<float, int>", 1)]
    [InlineData("<A, B> Foo<A, B> where A == float where B == int", "Foo<float, int>", 0)]
    [InlineData("<A, B> Foo<A, B> where A == float where B == float", "Foo<float, int>", 1)]
    [InlineData("<A, B> Foo<A, B> where A : IFloat", "Foo<float, int>", 0)]
    [InlineData("<A, B> Foo<A, B> where B : IFloat", "Foo<float, int>", 1)]
    [InlineData("<A : IA, B> Foo<A, B>", "Foo<Yes, int>", 0)]
    [InlineData("<A : IA, B> Foo<A, B>", "Foo<No, int>", 1)]
    [InlineData("<each A> Pack<A> where A == int", "Pack<int, int>", 0)]
    [InlineData("<each A> Pack<A> where A == int", "Pack<int, float>", 1)]
    public void 制約を満たさないextensionのメンバーを報告する(string extension, string type, int expected)
        => Assert.Equal(expected, Count(Entry($"{Types}extension{extension} {{ int g() {{ return 1; }} }}", $"{type} x; b[0] = x.g();"), "CF0312"));

    [Theory]
    [InlineData("where A == B", "Foo<float, int>", 1)]
    [InlineData("where A == B", "Foo<int, int>", 0)]
    [InlineData("where A == B", "Foo<int32_t, int>", 0)]
    [InlineData("where A : IA", "Foo<No, int>", 1)]
    [InlineData("where A : IA", "Foo<Yes, int>", 0)]
    public void 構造体の型引数が関数の制約を満たさない呼び出しを報告する(string where, string type, int expected)
        => Assert.Equal(expected, Count(Entry($"{Types}int q<A, B>(Foo<A, B> x) {where} {{ return 1; }}", $"{type} x; b[0] = q(x);"), "SG0349"));

    [Theory]
    [InlineData("spvShaderNonUniform", "spirv, shaderclock", 1)]
    [InlineData("spvShaderClockKHR", "spirv, shaderclock", 0)]
    [InlineData("spvShaderNonUniform", "spirv, spvShaderNonUniform", 0)]
    [InlineData("spvGroupNonUniform", "spirv, sm_6_6", 0)]
    [InlineData("subgroup_basic", "spirv, subgroup_arithmetic", 1)]
    [InlineData("spvAtomicFloat32AddEXT", "spirv, atomicfloat", 0)]
    public void 呼び出す関数に必要なSpirvの機能がない指定を報告する(string required, string declared, int expected)
        => Assert.Equal(expected, Count(Entry($"[require({required})] int q() {{ return 1; }}", "b[0] = q();", $"[require({declared})]"), "SG0374"));

    [Theory]
    [InlineData("spvDeviceGroup", "spvBindlessTextureNV", 1)]
    [InlineData("spvDeviceGroup", "spirv", 0)]
    [InlineData("spirv_1_4", "spirv_1_5", 0)]
    public void 両立しないcaseを報告する(string first, string second, int expected)
        => Assert.Equal(expected, Count(Entry($"void s() {{ __target_switch {{ case {first}: b[0] = 1; break; case {second}: b[0] = 2; break; }} }}", "s();"), "SG0374"));

    [Theory]
    [InlineData("int[3] a", "int[2] a", 0)]
    [InlineData("int a[3]", "int a[2]", 0)]
    [InlineData("int a[]", "int a[2]", 0)]
    [InlineData("int a[2][3]", "int[3] a[2]", 1)]
    [InlineData("int a[N]", "int a[3]", 1)]
    [InlineData("int a[1 + 2]", "int a[3]", 1)]
    public void 配列の長さが異なる関数は別の多重定義になる(string first, string second, int expected)
        => Assert.Equal(expected, Count(Entry($"static const int N = 3;\nint o({first}) {{ return 1; }}\nint o({second}) {{ return 2; }}", ""), "CF0314"));

    [Theory]
    [InlineData("int o(int3 a) { return 1; }\nint o(int4 a) { return 2; }", "o({1, 2, 3})", 1)]
    [InlineData("int o(int3 a) { return 1; }\nint o(int3 a, int c = 2) { return 2; }", "o({1, 2, 3})", 1)]
    [InlineData("int o(int3 a) { return 1; }\nint o(int2 a, int c) { return 2; }", "o({1, 2, 3})", 0)]
    [InlineData("int o(int3 a, int c) { return 1; }\nint o(int2 a, float c) { return 2; }", "o({1, 2}, id.x)", 0)]
    [InlineData("int o(int3 a) { return 1; }\nint o<T>(T a) { return 2; }", "o({1, 2, 3})", 0)]
    [InlineData("[OverloadRank(1)] int o(int3 a) { return 1; }\nint o(int4 a) { return 2; }", "o({1, 2, 3})", 0)]
    public void 初期化子の並びで決まらない多重定義を報告する(string functions, string call, int expected)
        => Assert.Equal(expected, Count(Entry(functions, $"b[0] = {call};"), "HL0378"));

    [Theory]
    [InlineData("float c = 1; b[0] = t((int x) => c);", 1)]
    [InlineData("b[0] = t((int x) => float(id.x));", 1)]
    [InlineData("float c = 1; b[0] = t((int x) => { return c; });", 1)]
    [InlineData("float c = 1; b[0] = t((int x) => { float c = 2; return c; });", 0)]
    [InlineData("float x = 1; b[0] = t((int x) => float(x));", 0)]
    [InlineData("b[0] = t((int x) => sg);", 0)]
    [InlineData("float c = 1; b[0] = ti((int x) => c);", 0)]
    public void 局所変数を取り込むラムダ式の受け渡しを報告する(string body, int expected)
        => Assert.Equal(expected, Count(Entry("static float sg = 1;\nfloat t(functype(int) -> float f) { return f(2); }\nfloat ti(IFunc<float, int> f) { return f(2); }", body), "SG0392"));

    [Theory]
    [InlineData("Se<int, float> s; s.f(1, 2.0);", 0)]
    [InlineData("Se<int, float> s; s.f(1);", 1)]
    [InlineData("Se<int, float> s; s.f();", 1)]
    public void 並びを受け取るメソッドの引数の数を検査する(string body, int expected)
        => Assert.Equal(expected, Count(Entry("struct Se<each T> { void f(expand each T v) {} void g(expand each T d) { f(expand each d); f(d); } }", body), "SG0354"));

    [Theory]
    [InlineData("hlsl", "", "Sampler2D s = ResourceDescriptorHeap[id.x];", 1)]
    [InlineData("hlsl", "", "Sampler2D.Handle s = ResourceDescriptorHeap[1];", 1)]
    [InlineData("hlsl", "", "DescriptorHandle<Sampler2D> s = ResourceDescriptorHeap[1];", 1)]
    [InlineData("hlsl", "", "Texture2D<float> t = ResourceDescriptorHeap[1];", 0)]
    [InlineData("hlsl", "", "Texture2D<float>.Handle t = ResourceDescriptorHeap[1];", 0)]
    [InlineData("hlsl", "", "if (false) { Sampler2D s = ResourceDescriptorHeap[1]; }", 0)]
    [InlineData("spirv", "", "Sampler2D s = ResourceDescriptorHeap[1];", 0)]
    [InlineData("spirv", "spvDescriptorHeapEXT", "Sampler2D s = ResourceDescriptorHeap[1];", 1)]
    [InlineData("spirv", "spvBindlessTextureNV", "Sampler2D s = ResourceDescriptorHeap[1];", 0)]
    [InlineData("spirv", "spvBindlessTextureNV", "Texture2D<float>.Handle t = ResourceDescriptorHeap[1];", 1)]
    [InlineData("spirv", "spvBindlessTextureNV", "SamplerState.Handle t = SamplerDescriptorHeap[1];", 1)]
    [InlineData("spirv", "spvBindlessTextureNV", "RWStructuredBuffer<float>.Handle t = ResourceDescriptorHeap[1];", 0)]
    public void ヒープの1つの添字から作成できない型を報告する(string target, string capability, string body, int expected)
        => Assert.Equal(expected, Count(Entry("", body), "SG0388", target, capability.Length == 0 ? [] : [capability]));
}
