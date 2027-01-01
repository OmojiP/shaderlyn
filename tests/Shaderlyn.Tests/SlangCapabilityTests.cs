using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の <c>[require(…)]</c> の指定の比較 (SG0702) と、構文木に残らない部分の構造体の定義 (SG0101) の検証。</summary>
/// <remarks>期待値は slangc 2026.19 の結果。</remarks>
public sealed class SlangCapabilityTests
{
    [Theory]
    [InlineData("[require(hlsl, sm_6_6)] float g() { return 1; }\n[require(hlsl, sm_6_0)] float f() { return g(); }", true)]
    [InlineData("[require(hlsl, sm_6_0)] float g() { return 1; }\n[require(hlsl, sm_6_6)] float f() { return g(); }", false)]
    [InlineData("[require(sm_6_9)] float g() { return 1; }\n[require(sm_6_10)] float f() { return g(); }", false)]
    [InlineData("[require(sm_6_10)] float g() { return 1; }\n[require(sm_6_9)] float f() { return g(); }", true)]
    [InlineData("[require(sm_6_0)] float g() { return 1; }\n[require(hlsl)] float f() { return g(); }", true)]
    [InlineData("[require(sm_6_6)] float g() { return 1; }\n[require(sm_latest)] float f() { return g(); }", false)]
    [InlineData("[require(spirv, spirv_1_5)] float g() { return 1; }\n[require(spirv, spirv_1_3)] float f() { return g(); }", true)]
    [InlineData("[require(hlsl, sm_6_0)] [require(spirv)] float g() { return 1; }\n[require(hlsl, sm_6_6)] [require(spirv)] float f() { return g(); }", false)]
    [InlineData("[require(sm_6_6)] float g() { return 1; }\nfloat h() { return g(); }\n[require(sm_6_0)] float f() { return h(); }", true)]
    [InlineData("[require(sm_6_6)] float g() { return 1; }\nfloat f() { return g(); }", false)]
    [InlineData("[require(sm_6_6)] struct Q { int a; }\n[require(sm_6_0)] float f(Q q) { return 1; }", true)]
    [InlineData("[require(hlsl)] struct Q { int a; }\n[require(hlsl)] [require(glsl)] void f(Q q) { }", true)]
    [InlineData("[require(hlsl)] struct Q { int a; }\n[require(hlsl)] void f(Q q) { }", false)]
    [InlineData("[require(sm_4_0)] interface I { }\n[require(sm_5_0)] struct S : I { }", true)]
    [InlineData("[require(sm_5_0)] interface I { }\n[require(sm_4_0)] struct S : I { }", false)]
    [InlineData("public interface I { [require(glsl)] [require(hlsl)] public void a(); }\npublic struct S : I { [require(glsl)] public void a() { } }", true)]
    [InlineData("interface I { [require(glsl)] [require(hlsl)] void a(); }\nstruct S : I { [require(glsl)] void a() { } }", false)]
    [InlineData("public interface I { [require(sm_5_0)] public void a(); }\npublic struct S : I { [require(sm_6_0)] public void a() { } }", true)]
    [InlineData("public interface I { public void a(); }\npublic struct S : I { [require(hlsl)] public void a() { } }", false)]
    [InlineData("[require(spirv)] float s() { __target_switch { case glsl: return 1; case spirv: return 2; } return 0; }", true)]
    [InlineData("[require(hlsl)] [require(spirv)] float s() { __target_switch { case spirv: return 1; } return 0; }", true)]
    [InlineData("[require(hlsl)] [require(spirv)] float s() { __target_switch { case spirv: return 1; default: return 2; } return 0; }", false)]
    [InlineData("float s() { __target_switch { case glsl: return 1; } return 0; }\n[require(spirv)] float u() { return s(); }", true)]
    [InlineData("float s() { __target_switch { case glsl: return 1; default: return 1; } return 0; }\n[require(spirv)] float u() { return s(); }", false)]
    public void require_の指定を比較する(string source, bool isReported) => Check(source, isReported ? "SG0702" : null);

    [Theory]
    [InlineData("__target_switch", "compute", true)]
    [InlineData("__target_switch", "sm_6_6", true)]
    [InlineData("__target_switch", "raytracing", true)]
    [InlineData("__target_switch", "NoSuchTarget", true)]
    [InlineData("__target_switch", "_sm_6_6", false)]
    [InlineData("__target_switch", "spirv_1_5", false)]
    [InlineData("__target_switch", "spirv_1_9", false)]
    [InlineData("__target_switch", "SPV_KHR_ray_query", false)]
    [InlineData("__target_switch", "hlsl_nvapi", false)]
    [InlineData("__stage_switch", "hlsl", true)]
    [InlineData("__stage_switch", "pixel", true)]
    [InlineData("__stage_switch", "NoSuchStage", true)]
    [InlineData("__stage_switch", "fragment", false)]
    public void case_に書ける名前を検査する(string keyword, string name, bool isReported)
        => Check($"float s() {{ {keyword} {{ case {name}: return 1; default: return 2; }} return 0; }}", isReported ? "SG0702" : null);

    [Theory]
    [InlineData("func f<T>() -> int\n    where T : struct X { }\n{ return 0; }")]
    [InlineData("semantic X\n{\n    get : struct Y;\n}")]
    [InlineData("attribute_syntax [A(p : struct X { })] : B;")]
    public void 型を書く位置の構造体の定義を報告する(string source) => Assert.Contains("SG0101", Errors(source));

    private static void Check(string source, string? expected) => Assert.Equal(expected is null ? [] : [expected], Errors(source));

    private static string[] Errors(string source)
    {
        SourceText text = SourceText.From(source + "\nRWStructuredBuffer<float> o;\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() { o[0] = 1; }\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        return [.. new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "TOOL0001").Select(d => d.Id).Distinct()];
    }
}
