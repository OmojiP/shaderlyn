using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の組み込みの機能の使い方 (SG0304・SG0366・SG0502・SG0503) の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangBuiltinUseTests
{
    private static int Count(string code, string id)
    {
        SourceText text = SourceText.From(code + "\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Count(d => d.Id == id);
    }

    [Theory]
    [InlineData("verts[t].set(1);", 1)]
    [InlineData("verts[t].get();", 1)]
    [InlineData("verts[t].pos = 1;", 0)]
    [InlineData("V v; v.set(1); verts[t] = v;", 0)]
    public void メッシュシェーダーの出力に対するメソッドの呼び出しを報告する(string body, int expected)
        => Assert.Equal(expected, Count("""
            struct V { float4 pos : SV_Position; [mutating] void set(float4 v) { pos = v; } void get() { } }
            [outputtopology("triangle")] [numthreads(3, 1, 1)] [shader("mesh")]
            void main(uint t : SV_GroupIndex, OutputIndices<uint3, 1> tri, OutputVertices<V, 3> verts)
            {
                SetMeshOutputCounts(3, 1);
            """ + body + " }", "SG0502"));

    [Theory]
    [InlineData("abort(id.x > 1 ? \"a\" : \"b\");", "SG0503", 1)]
    [InlineData("abort(true ? \"a\" : \"b\");", "SG0503", 1)]
    [InlineData("abort(\"a=%u\", id.x);", "SG0503", 0)]
    [InlineData("__requireCapability(SM_6_0);", "SG0304", 1)]
    [InlineData("__requireCapability(sm_6_0);", "SG0304", 0)]
    [InlineData("__requireCapability(spirv, glsl);", "SG0304", 0)]
    public void 組み込みの機能の引数を検査する(string body, string id, int expected)
        => Assert.Equal(expected, Count("[shader(\"compute\")] [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) { " + body + " }", id));

    [Theory]
    [InlineData("202c", 1)]
    [InlineData("2026", 0)]
    [InlineData("latest", 0)]
    public void 新しいバージョンでのglslの取り込みを報告する(string version, int expected)
        => Assert.Equal(expected, Count($"#language slang {version}\nimport glsl;\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {{ }}", "SG0366"));
}
