using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang のファイルで使用した GLSL だけの名前と、GLSL の書き方を有効にした場合の演算子の検証。</summary>
/// <remarks>期待値は slangc 2026.19 の結果。</remarks>
public sealed class SlangGlslNameTests
{
    [Theory]
    [InlineData("o[0] = mix(o[1], 1.0, 0.5);", "CF0310")]
    [InlineData("vec3 c = float3(1); o[0] = c.x;", "CF0310")]
    [InlineData("o[0] = inversesqrt(o[1]);", "CF0310")]
    [InlineData("o[0] = gl_FragCoord.x;", "CF0310")]
    [InlineData("o[0] = fract(o[1]) + acosh(o[1]) + degrees(o[1]);", null)]
    [InlineData("float mix = 1; o[0] = mix;", null)]
    [InlineData("bool c = float2(1, 2) == float2(1, 2); o[0] = c ? 1 : 0;", "CF0410")]
    public void GLSL_だけの名前は書き方を有効にした場合だけ使用できる(string statement, string? expected)
    {
        Assert.Equal(expected is null ? [] : [expected], Errors(string.Empty, statement, allowGlsl: false));
        Assert.Empty(Errors("import glsl;\n", statement, allowGlsl: false));
        Assert.Empty(Errors("#version 450\n", statement, allowGlsl: false));
        Assert.Empty(Errors(string.Empty, statement, allowGlsl: true));
    }

    [Theory]
    [InlineData("float mix(float a, float b, float t) { return a; }\n", "o[0] = mix(o[1], 1.0, 0.5);")]
    [InlineData("typedef float3 vec3;\n", "vec3 c = vec3(1, 2, 3); o[0] = c.x;")]
    [InlineData("typealias vec3 = float3;\n", "vec3 c = vec3(1, 2, 3); o[0] = c.x;")]
    [InlineData("", "typedef float3 vec3; vec3 c = vec3(1, 2, 3); o[0] = c.x;")]
    [InlineData("import \"glsl\";\n", "o[0] = mix(o[1], 1.0, 0.5);")]
    public void 宣言した名前と_import_した名前は報告しない(string head, string statement)
        => Assert.Empty(Errors(head, statement, allowGlsl: false));

    private static string[] Errors(string head, string statement, bool allowGlsl)
    {
        SourceText text = SourceText.From($"{head}RWStructuredBuffer<float> o;\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {{ {statement} }}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(allowGlsl: allowGlsl), ShaderSourceInfo.None);
        return [.. new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "TOOL0001").Select(d => d.Id).Distinct()];
    }
}
