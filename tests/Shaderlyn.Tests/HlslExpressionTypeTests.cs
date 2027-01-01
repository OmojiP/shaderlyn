using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Tests;

/// <summary>HLSL の式の型の検証。多重定義の期待値は、FXC と DXC 1.8 で測定した結果である。</summary>
public sealed class HlslExpressionTypeTests
{
    private static string? TypeOf(string declarations, string expression)
    {
        SourceText text = SourceText.From(
            $$"""
            {{declarations}}
            float4 main(float4 v : TEXCOORD0) : SV_Target
            {
                half h = v.x; float f = v.x; min16float m = v.x; int i = v.x; uint u = v.x;
                half3 h3 = v.xyz; float3 f3 = v.xyz; int2 i2 = v.xy;
                Probe({{expression}});
                return 0;
            }
            """,
            "test.hlsl");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [HlslEnvironment.WholeFile(text)], text, new HlslEnvironment(), ShaderSourceInfo.None);
        AnalyzedProgram program = compilation.Programs.Single();
        InvocationExpressionSyntax probe = program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Single(c => c.TargetName == "Probe");

        return compilation.GetExpressionTypeBinder(program).GetEvaluatorFor(probe).Evaluate(probe.ArgumentExpressions.Single());
    }

    /// <summary>仮引数 2 つが同じ型の関数を、型ごとに宣言する。</summary>
    private static string Overloads(string types)
        => string.Join('\n', types.Split(' ').Select(t => $"{t} F({t} a, {t} b) {{ return a; }}"));

    [Theory]
    [InlineData("~u", "uint")]
    [InlineData("~i2", "int2")]
    [InlineData("~0x2", "int")]
    [InlineData("~f", null)]
    [InlineData("i++", "int")]
    [InlineData("f3--", "float3")]
    [InlineData("++i2", "int2")]
    [InlineData("--f", "float")]
    [InlineData("RAY_FLAG_NONE", "uint")]
    [InlineData("HIT_KIND_TRIANGLE_FRONT_FACE", "uint")]
    public void 単項演算と定義済みの定数の型を求める(string expression, string? expected)
        => Assert.Equal(expected, TypeOf(string.Empty, expression));

    [Theory]
    // 接尾辞のない数値は、ほかの引数で決まる。
    [InlineData("min16float min16float3 float float3", "F(f3, 2.2)", "float3")]
    [InlineData("min16float min16float3 float float3", "F(f3, 1.0 / 2.2)", "float3")]
    [InlineData("min16float min16float3 float float3", "F(f, -1)", "float")]
    // half は min16float より float を優先する。
    [InlineData("min16float min16float3 float float3", "F(h3, 2.2)", "float3")]
    [InlineData("min16float float int uint", "F(h, h)", "float")]
    [InlineData("half float", "F(m, m)", "float")]
    // int と uint は、互いの型を浮動小数点数より優先する。
    [InlineData("uint float", "F(i, 1)", "uint")]
    [InlineData("half float", "F(i, u)", "float")]
    // 引数の間で優劣が分かれる場合は、変換の種類ごとの個数で決まる。
    [InlineData("half float", "F(h, i)", "float")]
    // どちらのコンパイラも「曖昧」とするもの。
    [InlineData("min16float float", "F(i, i)", null)]
    public void 変換の優先順位から多重定義を選ぶ(string types, string expression, string? expected)
        => Assert.Equal(expected, TypeOf(Overloads(types), expression));
}
