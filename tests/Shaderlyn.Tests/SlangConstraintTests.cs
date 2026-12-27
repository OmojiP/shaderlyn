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
