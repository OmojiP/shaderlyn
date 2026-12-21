using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>構成の軸になるシンボルの名前を、条件ではなくコードに書いた場合の検証。</summary>
public sealed class SymbolNameInCodeTests
{
    private const string Functions = "float Use(float3 v) { return v.x; }\n";

    private static string[] AnalyzeUnity(string pragma, string body)
    {
        SourceText text = SourceText.From($$"""
            Shader "Test/Symbol"
            {
                SubShader
                {
                    Pass
                    {
                        HLSLPROGRAM
                        #pragma vertex vert
                        #pragma fragment frag
                        {{pragma}}
                        float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                        {{Functions}}
                        float4 frag() : SV_Target { float2 b = float2(1, 2); {{body}} }
                        ENDHLSL
                    }
                }
            }
            """, Path.Combine("Assets", "Test.shader"));

        return Report(UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text)));
    }

    private static string[] AnalyzeHlsl(string code)
    {
        SourceText text = SourceText.From(code, "test.hlsl");
        VariantSpace variants = new([new VariantDeclaration("_A", VariantSymbolKind.Compiled, null)], []);

        return Report(ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text)],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = variants }),
            ShaderSourceInfo.None));
    }

    private static string[] Report(ShaderCompilation compilation)
    {
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        return [.. diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => $"{d.Id}: {d.GetMessage()}")];
    }

    [Theory]
    [InlineData("#pragma multi_compile _ _A")]
    [InlineData("#pragma shader_feature _A")]
    [InlineData("#pragma dynamic_branch _ _A")]
    public void Unityではキーワードの名前をintとして検査する(string pragma)
    {
        Assert.StartsWith("CF0312", Assert.Single(AnalyzeUnity(pragma, "return (b * _A).z;")), StringComparison.Ordinal);
        Assert.StartsWith("CF0401", Assert.Single(AnalyzeUnity(pragma, "return Use(_A + b);")), StringComparison.Ordinal);
        Assert.StartsWith("CF0312", Assert.Single(AnalyzeUnity(pragma, "return _A.xyz.x;")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("#pragma multi_compile _ _A")]
    [InlineData("#pragma dynamic_branch _ _A")]
    public void Unityでは正しいキーワードの使用に指摘を出さない(string pragma)
        => Assert.Empty(AnalyzeUnity(pragma, "if (_A) { b *= _A; } return (b * _A).y + _A;"));

    [Fact]
    public void キーワードと同じ名前の変数は有効な構成の構文エラーになる()
    {
        string error = Assert.Single(AnalyzeUnity("#pragma multi_compile _ _A", "float _A = 2; return _A;"));

        Assert.StartsWith("CF0001", error, StringComparison.Ordinal);
        Assert.Contains("構成：_A のとき", error, StringComparison.Ordinal);
    }

    [Fact]
    public void キーワードと同じ名前の変数は無効な構成だけにあれば指摘を出さない()
    {
        Assert.Empty(AnalyzeUnity("#pragma multi_compile _ _A", "\n#ifndef _A\nfloat _A = 2; b.x = _A;\n#endif\nreturn b.x;"));
        Assert.Empty(AnalyzeUnity("#pragma dynamic_branch _ _A", "float _A = 2; return _A;"));
    }

    [Fact]
    public void Unity以外では無効な構成で宣言されていない名前として報告する()
    {
        Assert.Equal(
            "CF0310: '_A' は 構成：!_A のとき宣言されていません。",
            Assert.Single(AnalyzeHlsl("float4 main() : SV_Target { return _A; }")));

        Assert.Empty(AnalyzeHlsl("float4 main() : SV_Target {\n#ifdef _A\nreturn _A;\n#else\nreturn 0;\n#endif\n}"));
        Assert.Empty(AnalyzeHlsl("#ifndef _A\n#define _A 0\n#endif\nfloat4 main() : SV_Target { return _A; }"));
    }
}
