using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;

namespace Shaderlyn.Tests;

/// <summary>1 本の木からどの構成を取り出しても、構成を固定して前処理した結果と一致することを検証する。</summary>
/// <remarks>キーワードは <c>_A</c>・<c>_B</c>・<c>_C</c>、値を持つシンボルは <c>Q</c> (0・1・2)。すべての組み合わせを比較する。</remarks>
public sealed class MergedTreeOracleTests
{
    /// <summary>コードと、<c>--- ファイル名</c> の行で区切って続けたヘッダを分ける。</summary>
    private static (string Code, Dictionary<string, string> Headers) Split(string source)
    {
        string[] parts = source.ReplaceLineEndings("\n").Split("--- ");

        return (parts[0], parts.Skip(1).ToDictionary(p => p[..p.IndexOf('\n')], p => p[(p.IndexOf('\n') + 1)..], StringComparer.Ordinal));
    }

    /// <summary>分岐や定義の書き方ごとの例。</summary>
    public static TheoryData<string, string> Shapes => new()
    {
        {
            "分岐ごとに構造体の頭だけを書く",
            """
            #ifdef _A
            struct S { float a;
            #else
            struct S { float b;
            #endif
            float c; };
            """
        },
        {
            "分岐ごとに定数バッファの頭だけを書く",
            """
            #ifdef _A
            cbuffer X {
            #else
            cbuffer Y {
            #endif
            float c; }
            """
        },
        {
            "波括弧を開くマクロと閉じるマクロの間に指令がある",
            """
            #ifdef _A
            #define BEGIN for (int i = 0; i < 2; i++) {
            #define END }
            #else
            #define BEGIN
            #define END
            #endif
            float F() { float r = 0;
            BEGIN
            #ifdef _B
            r += 1;
            #endif
            END
            return r; }
            """
        },
        {
            "文の途中で取り込む",
            """
            #ifdef _A
            #define V p.x
            #else
            #define V p.y
            #endif
            float F(float2 p) { float r = V +
            #include "value.hlsl"
            ; return r; }
            --- value.hlsl
            1.0

            """
        },
        {
            "文の途中で取り込むファイルを切り替える",
            """
            float F() { float r =
            #ifdef _A
            #include "a.hlsl"
            #else
            #include "b.hlsl"
            #endif
            ; return r; }
            --- a.hlsl
            1.0
            --- b.hlsl
            2.0

            """
        },
        {
            "実引数の途中に指令がある",
            """
            #ifdef _A
            #define T float3
            #else
            #define T float4
            #endif
            float4 F() { T e = T(
            #undef ONE
            1, 2, 3
            #ifndef _A
            , 4
            #endif
            ); return e.xxxx; }
            """
        },
        {
            "仮引数を書き分ける",
            """
            float F(float a
            #ifdef _A
            , float b
            #endif
            #if Q == 1
            , float c
            #endif
            ) { return a; }
            """
        },
        {
            "制御文の頭を書き分ける",
            """
            float F(float a) {
            #ifdef _A
            if (a < 1)
            #else
            for (int i = 0; i < 2; i++)
            #endif
            { a += 1; }
            return a; }
            """
        },
        {
            "else の有無を書き分ける",
            """
            float F(float a) {
            if (a < 1) { a = 1; }
            #ifdef _A
            else if (a < 2) { a = 2; }
            #endif
            #ifdef _B
            else { a = 3; }
            #endif
            return a; }
            """
        },
        {
            "関数の本体だけを書き分ける",
            """
            float F(float a)
            #ifdef _A
            { return a; }
            #elif Q == 2
            { return a * 2; }
            #else
            { return 0; }
            #endif
            """
        },
        {
            "引数の個数が違う定義を、同じキーワードで呼び分ける",
            """
            #ifdef _B
            #ifdef _A
            #define SAMPLE(lm, sh, n) Lightmap(lm, n)
            #else
            #define SAMPLE(sh, n) Probe(sh, n)
            #endif
            #else
            #ifdef _A
            #define SAMPLE(lm, sh, n) Dynamic(lm, n)
            #else
            #define SAMPLE(sh, n) Probe(sh, n)
            #endif
            #endif
            #ifdef _A
            static float4 a = SAMPLE(uv, sh, n);
            #else
            static float4 b = SAMPLE(sh, n);
            #endif
            """
        },
        {
            "別のマクロの本体を通して、構成で変わるマクロを呼ぶ",
            """
            #include "Lightmap.hlsl"
            #ifdef _A
            static float4 a = SAMPLE(t, s, uv);
            #endif
            --- Lightmap.hlsl
            #ifdef _B
            #ifdef _A
            #define ENABLED
            #endif
            #endif
            #if defined(ENABLED)
            #define SAMPLE_LM(t, s, uv) SampleArray(t, s, uv, 0)
            #else
            #define SAMPLE_LM(t, s, uv) Sample(t, s, uv)
            #endif
            #define SAMPLE(t, s, uv) SAMPLE_LM(t, s, uv)

            """
        },
        {
            "定義が分岐ごとに違う値を、大小で比較する",
            """
            #ifdef _B
            #define LEVEL 2
            #else
            #define LEVEL 0
            #endif
            #if defined(_A) && (LEVEL >= 1)
            float4 both;
            #endif
            """
        },
        {
            "ガードのあるヘッダを、別の構成でもう一度取り込む",
            """
            #ifndef _A
            #include "guarded.hlsl"
            #endif
            #include "guarded.hlsl"
            #include "guarded.hlsl"
            --- guarded.hlsl
            #ifndef GUARD
            #define GUARD
            static float g = 7;
            #endif

            """
        },
        {
            "2 度目の取り込みで、ヘッダが参照するマクロの値が違う",
            """
            #if Q == 0
            #define DATA 1
            #include "once.hlsl"
            #else
            #define DATA 0
            #include "once.hlsl"
            #endif
            --- once.hlsl
            #pragma once
            #if DATA
            float Load(uint i) { return i; }
            #else
            float Constant() { return 0; }
            #endif

            """
        },
        {
            "前の分岐で定義したマクロを elif で参照する",
            """
            #ifdef _A
            #undef N
            #define N 1
            #elif N == 0
            float4 unset;
            #else
            float4 other;
            #endif
            """
        },
        {
            "直下の if だけを含む分岐",
            """
            #ifdef _A
            #ifdef _B
            float4 both;
            #endif
            #endif
            """
        },
        {
            "キーワードの名前を別のキーワードで定義する",
            """
            #ifdef _B
            #define _A 0
            #endif
            #if _A
            float4 on;
            #endif
            #ifdef _A
            float4 defined;
            #endif
            """
        },
        {
            "値を持つシンボルを連結して名前にする",
            """
            #define CAT(a, b) a##b
            #define CAT2(a, b) CAT(a, b)
            float CAT2(v, Q);
            """
        },
        {
            "本体の中に自分自身の名前がある",
            """
            #ifdef _A
            #define N (N + 1)
            #endif
            #if N == 1
            float4 one;
            #endif
            """
        },
        {
            "初期化子の要素を書き分ける",
            """
            static float a[] = { 0,
            #ifdef _A
            1,
            #endif
            #if Q > 0
            2, 3,
            #endif
            4 };
            """
        },
        {
            "switch の中のラベルを書き分ける",
            """
            float F(int i) { float r = 0;
            switch (i) {
            case 0: r = 1;
            #ifdef _A
            break;
            case 1: r = 2;
            #endif
            break; }
            return r; }
            """
        },
    };

    /// <summary>どの書き方でも 1 本の木になり、どの構成を取り出しても正しいことを検証する。</summary>
    /// <param name="shape">書き方の説明。</param>
    /// <param name="source">コードとヘッダ。</param>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void どの書き方も1本の木からすべての構成を取り出せる(string shape, string source)
    {
        (string code, Dictionary<string, string> headers) = Split(source);
        ShaderCompilation compilation = MergedTreeOracle.Compile(code, headers);

        Assert.True(compilation.SymbolVariants.IsEmpty, shape);
        Assert.Empty(MergedTreeOracle.FindMismatches(compilation, code, headers));
    }

    /// <summary>指令とマクロを組み合わせた多数のシェーダーでも、どの構成を取り出しても正しいことを検証する。</summary>
    /// <remarks>一致しない場合は、種の番号から同じシェーダーを作れる (<see cref="RandomShaderGenerator"/>)。</remarks>
    [Fact]
    public void 乱数で作ったシェーダーも1本の木からすべての構成を取り出せる()
    {
        System.Collections.Concurrent.ConcurrentBag<string> failures = [];

        Parallel.For(0, 400, seed =>
        {
            (string code, Dictionary<string, string> headers) = new RandomShaderGenerator(seed).Generate();
            ShaderCompilation compilation = MergedTreeOracle.Compile(code, headers);

            if (!compilation.SymbolVariants.IsEmpty)
            {
                failures.Add($"種 {seed}: 1 本の木になっていません。");
            }

            foreach (string mismatch in MergedTreeOracle.FindMismatches(compilation, code, headers).Take(1))
            {
                failures.Add($"種 {seed}: {mismatch}");
            }
        });

        Assert.Empty(failures.Order(StringComparer.Ordinal));
    }

    /// <summary>取り込みの展開結果を使い回しても、使い回さない場合と同じ木になることを検証する。</summary>
    [Fact]
    public void 取り込みの展開結果を使い回しても同じ木になる()
    {
        for (int seed = 0; seed < 100; seed++)
        {
            (string code, Dictionary<string, string> headers) = new RandomShaderGenerator(seed).Generate();

            Assert.Equal(Describe(code, headers, shared: null), Describe(code, headers, MergedTreeOracle.CreateFilledCache(code, headers)));
        }

        static string Describe(string code, Dictionary<string, string> headers, CFamily.Preprocessing.IncludeCache? shared)
        {
            CFamily.Preprocessing.PreprocessResult result = MergedTreeOracle.Compile(code, headers, shared).Programs[0].Tree.PreprocessResult;

            return string.Join(' ', result.Tokens.Select(t => t.Text))
                   + string.Join(' ', result.ConditionalRegions)
                   + string.Join(' ', result.Diagnostics.Select(d => d.ToString()));
        }
    }

    /// <summary>1 つの文で分かれる構成が上限を超えても、すべての構成がどれか 1 つの木に残ることを検証する。</summary>
    /// <param name="count">独立したキーワードの数。</param>
    /// <param name="trees">既定の木のほかに必要な木の数。</param>
    [Theory]
    [InlineData(8, 0)]
    [InlineData(9, 1)]
    [InlineData(11, 7)]
    public void 組み合わせが上限を超えても構成ごとの木を合わせるとすべての構成が残る(int count, int trees)
    {
        (ShaderCompilation compilation, IEnumerable<Diagnostic> diagnostics) = MergedTreeOracle.CompileManyKeywords(count, SemanticsOptions.DefaultMaxSymbolVariants);

        Assert.Equal(trees, compilation.SymbolVariants.Length);
        Assert.Empty(MergedTreeOracle.FindMismatchesOfManyKeywords(compilation, count));
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error || d.Id is "CF0102" or "CF0103");
    }

    /// <summary>構成ごとの木の数も上限を超えた場合に、解析していない構成を報告することを検証する。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void 構成ごとの木が上限を超えた分は報告する(int maxVariants)
    {
        (ShaderCompilation compilation, IEnumerable<Diagnostic> diagnostics) = MergedTreeOracle.CompileManyKeywords(count: 10, maxVariants);

        Assert.Equal(maxVariants, compilation.SymbolVariants.Length);
        Assert.Equal(3 - maxVariants, diagnostics.Count(d => d.Id == "CF0102"));
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }
}
