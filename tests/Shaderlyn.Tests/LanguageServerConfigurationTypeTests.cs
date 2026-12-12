using System.Collections.Immutable;
using Shaderlyn.Core.Text;
using Shaderlyn.LanguageServer;
using Shaderlyn.Semantics;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>
/// 構成によって型が変わる値について、補完と定義へ移動が構成ごとの型を使用することの検証。
/// </summary>
/// <remarks>
/// <c>#ifdef _A</c> で <c>float3 c</c>、<c>#else</c> で <c>float4 c</c> と宣言すると、<c>c</c> の型は 1 つに決まらない。
/// 以前は型が不明として、補完の候補も定義の先も出さなかった。説明 (ホバー) はすでに構成ごとの型を並べている。
/// </remarks>
public sealed class LanguageServerConfigurationTypeTests
{
    [Fact]
    public void 構成によって型が変わる値のメンバーは構成ごとの候補を合わせて出す()
    {
        const string code = """
            #pragma multi_compile _ _A
            float4 main() : SV_Target
            {
            #ifdef _A
                float3 c = 1;
            #else
                float4 c = 1;
            #endif
                float r = c.x;
                return r;
            }
            """;

        ImmutableArray<CompletionItem> items = CompletionBuilder.Build(Compile(code), code.IndexOf("c.x", StringComparison.Ordinal) + 2);

        Assert.Equal("成分", Assert.Single(items, i => i.Label == "z").Detail);
        Assert.Equal("成分 — 構成：!_A のとき", Assert.Single(items, i => i.Label == "w").Detail);
    }

    [Fact]
    public void 構成によって構造体が変わる値のフィールドは構成ごとの宣言へ移動する()
    {
        const string code = """
            #pragma multi_compile _ _A
            struct SA { float3 color; };
            struct SB { float4 color; };
            float4 main() : SV_Target
            {
            #ifdef _A
                SA v = (SA)0;
            #else
                SB v = (SB)0;
            #endif
                return v.color.x;
            }
            """;

        IReadOnlyList<DefinitionTarget> targets = DefinitionBuilder.Build(Compile(code), code.IndexOf("v.color", StringComparison.Ordinal) + 3);

        Assert.Equal([1, 2], targets.Select(t => t.Range.Start.Line).Order().ToArray());
    }

    private static ShaderCompilation Compile(string code)
        => UnityCompilation.CreateForHlsl(SourceText.From(code, "Configuration.hlsl"));
}
