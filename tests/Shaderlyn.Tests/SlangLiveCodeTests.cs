using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の、生成するコードに残る配列の添字と、資源・条件演算子・アトミック操作の値の検証。</summary>
/// <remarks>期待値は slangc 2026.19 の結果。</remarks>
public sealed class SlangLiveCodeTests
{
    private const string Prelude = "struct L { float r; float w[2]; float bad() { return w[2]; } }\nstruct Cam { float4x4 vp; float3 eye; }\n"
        + "RWStructuredBuffer<float> rf; RWStructuredBuffer<int> ri; RWStructuredBuffer<uint> ru; StructuredBuffer<L> ls; Texture2D tex[4]; SamplerState ss; ConstantBuffer<Cam> cam;\n"
        + "cbuffer G { float3 dir; int n; float2x2 m2; }\nfloat same(float x) { return x; }\nvoid put(float x) { rf[0] = x; }\nvoid set(out float x) { x = 1; }\n";

    [Theory]
    [InlineData("", "float a[2] = { 1, 2 }; rf[0] = a[2];", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; float c = a[2];", DiagnosticSeverity.Info)]
    [InlineData("", "float a[2] = { 1, 2 }; float c = a[2]; float d = c; rf[0] = d;", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; float c = a[2]; c = 1; rf[0] = c;", DiagnosticSeverity.Info)]
    [InlineData("", "float a[2] = { 1, 2 }; a[2] = 1;", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; set(a[2]);", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; same(a[2]);", DiagnosticSeverity.Info)]
    [InlineData("", "float a[2] = { 1, 2 }; rf[0] = same(a[2]);", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; put(a[2]);", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; if (n > 0) rf[0] = a[2];", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; if (a[2] > 0) rf[0] = 1;", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; if (a[2] > 0) { }", DiagnosticSeverity.Info)]
    [InlineData("", "float a[2] = { 1, 2 }; for (int i = 0; i < 2; i++) rf[i] = a[2];", DiagnosticSeverity.Error)]
    [InlineData("", "float a[2] = { 1, 2 }; if (false) rf[0] = a[2];", null)]
    [InlineData("", "float a[2] = { 1, 2 }; return; rf[0] = a[2];", null)]
    [InlineData("", "float4 c = tex[4].SampleLevel(ss, float2(1, 2), 0);", DiagnosticSeverity.Info)]
    [InlineData("", "rf[0] = tex[4].SampleLevel(ss, float2(1, 2), 0).x;", DiagnosticSeverity.Error)]
    [InlineData("float f() { float a[2] = { 1, 2 }; return a[2]; }", "", DiagnosticSeverity.Info)]
    [InlineData("float f() { float a[2] = { 1, 2 }; return a[2]; }", "f();", DiagnosticSeverity.Info)]
    [InlineData("float f() { float a[2] = { 1, 2 }; return a[2]; }", "rf[0] = f();", DiagnosticSeverity.Error)]
    [InlineData("export float f() { float a[2] = { 1, 2 }; return a[2]; }", "", DiagnosticSeverity.Error)]
    [InlineData("void f() { float a[2] = { 1, 2 }; rf[0] = a[2]; }", "f();", DiagnosticSeverity.Error)]
    public void 範囲外の添字の重要度は値の使用方法で変わる(string function, string statement, DiagnosticSeverity? expected)
    {
        // 前提の L.bad は呼び出さないので、情報になる。
        Diagnostic[] found = [.. Analyze(function, statement).Where(d => d.Id == "CF0510" && d.Location.LineSpan.Start.Line > 0)];
        Assert.Equal(expected, found is [var only] ? only.Severity : null);
    }

    [Fact]
    public void 呼び出したメソッドのフィールドの添字を検査する()
        => Assert.Contains(Analyze(string.Empty, "rf[0] = ls[0].bad();"), d => d.Id == "CF0510" && d.Severity == DiagnosticSeverity.Error);

    [Theory]
    [InlineData("float4 c = mul(cam.vp, cam.eye);", "SG0509")]
    [InlineData("float4 c = mul(cam.vp, float4(cam.eye, 1));", null)]
    [InlineData("float3 c = cam.eye * cam.vp;", "SG0301")]
    [InlineData("float c = dir > 0 ? 1 : 0;", "CF0410")]
    [InlineData("float3 c = dir > 0 ? 1 : 0;", null)]
    [InlineData("float2 c = dir > 0 ? float2(1, 2) : 0;", "SG0301")]
    [InlineData("float2x2 c = m2 ? 1 : 0;", "SG0301")]
    [InlineData("float2x2 c = m2 ? m2 : m2;", null)]
    [InlineData("int o; InterlockedAdd(ri[0], 1, o);", null)]
    [InlineData("uint o; InterlockedAdd(ri[0], 1, o);", "SG0509")]
    [InlineData("int o; InterlockedAdd(ru[0], 1, o);", null)]
    [InlineData("InterlockedAdd(ri[0], 1, n);", "SG0509")]
    [InlineData("InterlockedMax(ri[0], 1, 2);", "SG0509")]
    [InlineData("int o; InterlockedExchange(ri[0], 1, o);", null)]
    [InlineData("float o; InterlockedExchange(ri[0], 1, o);", "SG0509")]
    [InlineData("int o; InterlockedCompareExchange(ri[0], 1, 2, o);", null)]
    [InlineData("uint o; InterlockedCompareExchange(ri[0], 1, 2, o);", "SG0509")]
    [InlineData("float4 c = tex.SampleLevel(ss, float2(1, 2), 0);", "CF0312")]
    [InlineData("int c = tex.getCount();", null)]
    public void 資源と条件演算子とアトミック操作の値を検査する(string statement, string? expected)
        => Assert.Equal(expected is null ? [] : [expected], Analyze(string.Empty, statement).Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "TOOL0001").Select(d => d.Id).Distinct());

    private static ImmutableArray<Diagnostic> Analyze(string function, string statement)
    {
        SourceText text = SourceText.From($"{Prelude}{function}\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {{ {statement} }}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(target: null), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }
}
