using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Tests;

/// <summary>
/// 条件によって中身が変わるマクロを、文の単位で複製する展開の検証 (条件の巻き上げ)。
/// </summary>
/// <remarks>
/// <b>並べた分岐と同じ形に収まることが前提である。</b>
/// 複製した文はそれぞれ条件付きの領域になり、構文解析はそのまま通らなければならない
/// (条件の巻き上げ)。
/// </remarks>
public sealed class MacroHoistingTests
{
    /// <summary>コードを展開する。</summary>
    /// <param name="code">展開するコード。</param>
    /// <param name="kept">両方の分岐を残すシンボル。</param>
    /// <returns>展開結果。</returns>
    private static PreprocessResult Preprocess(string code, params string[] kept)
    {
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = [.. kept],
            DeclaredSymbols = [.. kept],
            HoistConditionalMacros = true,
            Language = HlslLanguageOptions.Default,
        };

        return new ShaderPreprocessor(options).Preprocess(SourceText.From(code, "test.hlsl"));
    }

    /// <summary>展開結果のトークンを 1 つの文字列にする。</summary>
    /// <param name="result">展開結果。</param>
    /// <returns>連ねた文字列。</returns>
    private static string TextOf(PreprocessResult result)
        => string.Join(" ", result.Tokens.Select(t => t.Text));

    /// <summary>そのテキストのトークンに付いている条件を返す。</summary>
    /// <param name="result">展開結果。</param>
    /// <param name="text">探すトークンのテキスト。</param>
    /// <returns>付いている条件。</returns>
    private static SymbolCondition ConditionOf(PreprocessResult result, string text)
    {
        int index = -1;

        for (int i = 0; i < result.Tokens.Length; i++)
        {
            if (result.Tokens[i].Text == text) { index = i; break; }
        }

        Assert.True(index >= 0, $"'{text}' が出力に無い: {TextOf(result)}");

        SymbolCondition condition = SymbolCondition.Always;

        foreach (ConditionalTokenRange range in result.ConditionalRegions)
        {
            if (index >= range.Start && index < range.Start + range.Length)
            {
                condition = condition.And(range.Condition);
            }
        }

        return condition;
    }

    [Fact]
    public void 条件で中身が変わるマクロを使う文を定義ごとに複製する()
    {
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define CTYPE float3
            #else
            #define CTYPE float4
            #endif

            CTYPE color;
            """,
            "_A");

        string text = TextOf(result);

        Assert.Contains("float3 color", text, StringComparison.Ordinal);
        Assert.Contains("float4 color", text, StringComparison.Ordinal);

        Assert.Equal(SymbolCondition.Symbol("_A", true), ConditionOf(result, "float3"));
        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOf(result, "float4"));
    }

    [Fact]
    public void 複製する文は設定のコンパイラとHLSLのバージョンで読む()
    {
        // ビットフィールドは HLSL 2021 の構文である。FXC として読むと宣言として読めないと判断し、複製しなかった。
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = ["_A"],
            DeclaredSymbols = ["_A"],
            HoistConditionalMacros = true,
            Language = new HlslLanguageOptions { LanguageVersion = HlslLanguageVersion.Hlsl2021 },
        };

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(SourceText.From(
            """
            #ifdef _A
            #define BITS 4
            #else
            #define BITS 8
            #endif

            struct Packed
            {
                uint low : BITS;
            };
            """,
            "test.hlsl"));

        string text = TextOf(result);

        Assert.Contains("low : 4", text, StringComparison.Ordinal);
        Assert.Contains("low : 8", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 関数形式マクロも引数ごと複製する()
    {
        // 引数は文の単位の中にある。分岐ごとに展開し直せば、その定義の引数として読まれる。
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define PACK(x, y) float2(x, y)
            #else
            #define PACK(x, y) float4(x, y, 0, 0)
            #endif

            float4 packed = PACK(1, 2);
            """,
            "_A");

        string text = TextOf(result);

        Assert.Contains("float2 ( 1 , 2 )", text, StringComparison.Ordinal);
        Assert.Contains("float4 ( 1 , 2 , 0 , 0 )", text, StringComparison.Ordinal);

        Assert.Equal(SymbolCondition.Symbol("_A", true), ConditionOf(result, "float2"));
    }

    [Fact]
    public void 引数の数が違う関数形式マクロも複製する()
    {
        // 同じ呼び出しが、定義によって別の数の引数として読まれることはない。
        // 引数の読み取りごと分岐しているので、それぞれの定義の数で読まれる。
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define SAMPLE(tex, uv) tex.Sample(uv)
            #else
            #define SAMPLE(tex, uv) tex.Load(uv)
            #endif

            float4 c = SAMPLE(_MainTex, uv);
            """,
            "_A");

        string text = TextOf(result);

        Assert.Contains("_MainTex . Sample ( uv )", text, StringComparison.Ordinal);
        Assert.Contains("_MainTex . Load ( uv )", text, StringComparison.Ordinal);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void 呼び出しの形でなければ関数形式マクロは複製しない()
    {
        // 関数形式マクロは ( が続かなければ展開されない。
        // どの分岐も同じトークン列になるので、複製すると同じ文が並ぶだけになる。
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define PACK(x) float2(x, 0)
            #else
            #define PACK(x) float4(x, 0, 0, 0)
            #endif

            float PACK;
            """,
            "_A");

        Assert.Equal("float PACK ;", TextOf(result).Trim());
    }

    [Fact]
    public void マクロが波括弧を開く形も切れ目を読み直して複製する()
    {
        // 本体が波括弧を開いたまま終わるマクロでは、展開前のトークンを数えても切れ目が合わない。
        // 開く側はマクロの中にあり、閉じる側だけが数に入るためである。
        // 最初の候補で文にならなければ、次の候補で読み直す。
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define BEGIN struct Packed {
            #else
            #define BEGIN struct Packed { float pad;
            #endif

            BEGIN
                float4 value;
            };
            """,
            "_A");

        string text = TextOf(result);

        Assert.Contains("struct Packed { float4 value ; } ;", text, StringComparison.Ordinal);
        Assert.Contains("struct Packed { float pad ; float4 value ; } ;", text, StringComparison.Ordinal);

        Assert.True(
            result.Tokens.Count(t => t.Kind == ShaderSyntaxKind.OpenBraceToken)
                == result.Tokens.Count(t => t.Kind == ShaderSyntaxKind.CloseBraceToken),
            text);

        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOf(result, "pad"));
    }

    [Fact]
    public void 括弧が釣り合っていても文にならない複製は取り消す()
    {
        // 片方の定義が空だと float v = ; になる。
        // 括弧は釣り合い、末尾も ; なので、記号を数えるだけでは通ってしまう。
        // 通すと 1 本の木に文にならない断片が並び、そこから先の構文解析が総崩れになる。
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define VAL
            #else
            #define VAL 1
            #endif

            float v = VAL;
            """,
            "_A");

        Assert.Equal("float v = 1 ;", TextOf(result).Trim());
        Assert.Empty(result.ConditionalRegions);
    }

    [Fact]
    public void 間に指令がある文は単位ごと複製する()
    {
        // 文の複製は指令をまたがない。単位ごと複製し、指令は複製ごとに処理する (TryHoistUnitWithDirectives)。
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define CTYPE float3
            #else
            #define CTYPE float4
            #endif

            CTYPE color = CTYPE(
            #ifdef _B
                1, 2, 3
            #else
                0, 0, 0
            #endif
            );
            """,
            "_A");

        string text = TextOf(result);

        // 定義ごとに 1 つずつ並ぶ。_B は並べないので、どちらの複製も #else の側である。
        Assert.Contains("float3 color = float3 ( 0 , 0 , 0 ) ;", text, StringComparison.Ordinal);
        Assert.Contains("float4 color = float4 ( 0 , 0 , 0 ) ;", text, StringComparison.Ordinal);
        Assert.Equal(2, text.Split("color", StringSplitOptions.None).Length - 1);
        Assert.Empty(result.MergedMacroConflicts);
    }

    [Fact]
    public void 括弧の中の区切りは文の切れ目にしない()
    {
        // for (uint i = 0; i < N; i++) の ; を文の切れ目と見ると、複製した断片が文にならない。
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define COUNT 4
            #else
            #define COUNT 8
            #endif

            void main()
            {
                for (uint i = 0; i < COUNT; i++)
                {
                    acc += i;
                }
            }
            """,
            "_A");

        string text = TextOf(result);

        Assert.Contains("i < 4 ;", text, StringComparison.Ordinal);
        Assert.Contains("i < 8 ;", text, StringComparison.Ordinal);

        Assert.True(
            result.Tokens.Count(t => t.Kind == ShaderSyntaxKind.OpenBraceToken)
                == result.Tokens.Count(t => t.Kind == ShaderSyntaxKind.CloseBraceToken),
            text);
    }

    [Fact]
    public void 文の途中で分かれるifは分岐ごとに文を複製する()
    {
        // 並べると float m = 1 = 2 ; になり文にならない。分岐ごとに文を複製すれば、それぞれが文になる。
        PreprocessResult result = Preprocess(
            """
            float F()
            {
                float m
            #ifdef _A
                    = 1
            #else
                    = 2
            #endif
                    ;
                return m;
            }
            """,
            "_A");

        string text = TextOf(result);

        Assert.Contains("float m = 1 ; float m = 2 ; return m ;", text, StringComparison.Ordinal);
        Assert.Equal(SymbolCondition.Symbol("_A", true), ConditionOf(result, "1"));
        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOf(result, "2"));
        Assert.All(result.ConditionalRegions, r => Assert.True(r.IsHoisted));
        Assert.DoesNotContain("_A", result.DeclinedBothBranchSymbols);
    }

    [Fact]
    public void 初期化の要素を条件で足す形はその場で並べる()
    {
        // 初期化子の要素だけを書き分ける領域は、宣言を複製せず、要素に条件を付けて並べる (ConditionalRegionScanner.IsInitializerElementRegion)。
        // 要素の個数は構成ごとに数える (ValueConversionAnalyzer)。以前は宣言ごと複製していた。
        PreprocessResult result = Preprocess(
            """
            float4 F()
            {
                float4 c = { 1, 2, 3
            #ifdef _A
                    , 4
            #endif
                };
                return c;
            }
            """,
            "_A");

        string text = TextOf(result);

        Assert.Contains("float4 c = { 1 , 2 , 3 , 4 } ;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("float4 c = { 1 , 2 , 3 } ;", text, StringComparison.Ordinal);
        Assert.Equal(SymbolCondition.Symbol("_A", true), ConditionOf(result, "4"));
        Assert.DoesNotContain("_A", result.DeclinedBothBranchSymbols);
    }

    [Fact]
    public void elifの分岐はそれまでの否定を掛け合わせた条件で複製する()
    {
        PreprocessResult result = Preprocess(
            """
            float F()
            {
                float m
            #ifdef _A
                    = 1
            #elif defined(_B)
                    = 2
            #endif
                    ;
                return m;
            }
            """,
            "_A", "_B");

        string text = TextOf(result);

        // #else が無いので、どの分岐も通らない構成のための「何も足さない」文もできる。
        Assert.Contains("float m = 1 ; float m = 2 ; float m ; return m ;", text, StringComparison.Ordinal);
        Assert.Equal(SymbolCondition.Symbol("_A", false).And(SymbolCondition.Symbol("_B", true)), ConditionOf(result, "2"));
    }

    [Theory]
    [InlineData("float Helper(float a\n#ifdef _A\n    , float b\n#endif\n    ) { return a; }", "Helper", 2)]
    [InlineData("float F(float y) {\n#ifdef _A\n    if (y < 1)\n#else\n    if (y < 2)\n#endif\n    { return 1; }\n    return 0;\n}", "return", 3)]
    public void ブロックを含む単位は頭の分岐を外へ巻き上げて並べる(string code, string repeated, int count)
    {
        // 文の複製 (TryHoistRegion) はブロックを含む単位を複製しない。関数や if の頭の #if は、単位の全体を囲む #if に書き換えて並べる
        // (TryRewriteEnclosingUnit)。どの構成でも、通る側は元と同じトークンの並びになる。
        PreprocessResult result = Preprocess(code, "_A");

        Assert.NotEmpty(result.ConditionalRegions);
        Assert.DoesNotContain("_A", result.DeclinedBothBranchSymbols);
        // 関数の頭の #if は関数ごと、if の頭の #if は if の文ごと (本体の { return 1; } も) 並ぶ。
        Assert.Equal(count, result.Tokens.Count(t => t.Text == repeated));
    }

    [Fact]
    public void 続けて書いた文の途中の分岐もそれぞれ複製する()
    {
        PreprocessResult result = Preprocess(
            """
            float F()
            {
                float m
            #ifdef _A
                    = 1
            #else
                    = 2
            #endif
                    ;
                float n
            #ifdef _B
                    = 3
            #else
                    = 4
            #endif
                    ;
                return m + n;
            }
            """,
            "_A", "_B");

        Assert.Equal(4, result.ConditionalRegions.Length);
        Assert.Empty(result.DeclinedBothBranchSymbols);
    }

    [Fact]
    public void 別のマクロの本体を通して使っていても定義ごとに複製する()
    {
        // APPLY 自体は条件で中身が変わらないが、展開すると BODY になる。
        // APPLY の位置で BODY の定義ごとに複製しなければ、1 つの構成の値でしか展開されない。
        PreprocessResult result = Preprocess(
            """
            #ifdef _A
            #define BODY { v = 1; }
            #else
            #define BODY v = 2;
            #endif
            #define APPLY BODY

            void F(inout float v)
            {
                if (v > 0)
                    APPLY
                v = 3;
            }
            """,
            "_A");

        string text = TextOf(result);

        Assert.Contains("if ( v > 0 ) { v = 1 ; }", text, StringComparison.Ordinal);
        Assert.Contains("if ( v > 0 ) v = 2 ;", text, StringComparison.Ordinal);
        Assert.Contains("_A", result.MergedSymbols);
        Assert.DoesNotContain("_A", result.DeclinedBothBranchSymbols);
    }

    [Fact]
    public void 読み飛ばした分岐でundefしてから定義し直しても再定義と報告しない()
    {
        // _A の分岐は既定の構成では読み飛ばすが、#undef も #define と同じく別の構成では効いている。
        // #undef を見ずに #define だけを覚えると、「#undef してから定義してください」と誤って報告する。
        PreprocessResult result = Preprocess(
            """
            #define CTYPE float4
            #ifdef _A
            #undef CTYPE
            #define CTYPE float3
            #endif

            CTYPE color;
            """,
            "_A");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "CF0004");
    }

    [Fact]
    public void 無効にすれば1通りでしか展開しない()
    {
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = ["_A"],
            DeclaredSymbols = ["_A"],
            HoistConditionalMacros = false,
        };

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(
            SourceText.From(
                """
                #ifdef _A
                #define CTYPE float3
                #else
                #define CTYPE float4
                #endif

                CTYPE color;
                """,
                "test.hlsl"));

        Assert.DoesNotContain("float3", TextOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public void 取り込みを切り替える領域も条件ごとに処理する()
    {
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = ["_A"],
            DeclaredSymbols = ["_A"],
            MergeSwitchedIncludes = true,
            IncludeResolver = new DictionaryIncludeResolver(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["a.hlsl"] = "float4 fromA;",
                ["b.hlsl"] = "float4 fromB;",
            }),
        };

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(
            SourceText.From(
                """
                #ifdef _A
                #include "a.hlsl"
                #else
                #include "b.hlsl"
                #endif
                """,
                "test.hlsl"));

        Assert.Contains("fromA", TextOf(result), StringComparison.Ordinal);
        Assert.Contains("fromB", TextOf(result), StringComparison.Ordinal);

        Assert.Equal(SymbolCondition.Symbol("_A", true), ConditionOf(result, "fromA"));
        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOf(result, "fromB"));
    }

    [Fact]
    public void 取り込みの切り替えを並べなければ片方しか残らない()
    {
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = ["_A"],
            DeclaredSymbols = ["_A"],
            MergeSwitchedIncludes = false,
            IncludeResolver = new DictionaryIncludeResolver(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["a.hlsl"] = "float4 fromA;",
                ["b.hlsl"] = "float4 fromB;",
            }),
        };

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(
            SourceText.From(
                """
                #ifdef _A
                #include "a.hlsl"
                #else
                #include "b.hlsl"
                #endif
                """,
                "test.hlsl"));

        Assert.DoesNotContain("fromA", TextOf(result), StringComparison.Ordinal);
        Assert.Contains("_A", result.DeclinedBothBranchSymbols);
    }

    [Fact]
    public void 切り替えたヘッダが定義したマクロをコードで使えば並べ直しを求める()
    {
        // ヘッダの中身は、並べるかを決める時点では読んでいない。
        // 定義したマクロがコードとして展開されたら、そのシンボルは並べずに展開し直す。
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = ["_A"],
            DeclaredSymbols = ["_A"],
            MergeSwitchedIncludes = true,
            IncludeResolver = new DictionaryIncludeResolver(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["a.hlsl"] = "#define VALUE_TYPE float3",
                ["b.hlsl"] = "#define VALUE_TYPE float4",
            }),
        };

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(
            SourceText.From(
                """
                #ifdef _A
                #include "a.hlsl"
                #else
                #include "b.hlsl"
                #endif

                VALUE_TYPE value;
                """,
                "test.hlsl"));

        Assert.Contains("_A", result.MergedMacroConflicts);
    }

    /// <summary>ヘッダを取り込んで展開する。</summary>
    /// <param name="code">解析しているファイルのコード。</param>
    /// <param name="header">取り込むヘッダ (<c>h.hlsl</c>) の中身。</param>
    /// <param name="kept">両方の分岐を残すシンボル。</param>
    /// <returns>展開結果。</returns>
    private static PreprocessResult PreprocessWithHeader(string code, string header, params string[] kept)
    {
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = [.. kept],
            DeclaredSymbols = [.. kept],
            HoistConditionalMacros = true,
            Language = HlslLanguageOptions.Default,
            IncludeResolver = new DictionaryIncludeResolver(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["h.hlsl"] = header,
            }),
        };

        return new ShaderPreprocessor(options).Preprocess(SourceText.From(code, "test.hlsl"));
    }

    /// <summary>
    /// ヘッダが並べた分岐で書き分けたマクロを、解析しているファイルのコードで使用する形を検証する。
    /// </summary>
    /// <remarks>
    /// ヘッダの <c>#define</c> は、並べた分岐の条件と本体を付けて覚える。使用する文を定義ごとに複製するので、並べ直しは不要である。
    /// 以前は条件しか覚えておらず、そのシンボルを並べ直して構成ごとに展開していた (URP の <c>DBuffer.hlsl</c> の <c>OUTPUT_DBUFFER</c> など)。
    /// </remarks>
    [Fact]
    public void ヘッダが並べた分岐で書き分けたマクロを使用する文は定義ごとに複製する()
    {
        PreprocessResult result = PreprocessWithHeader(
            "#include \"h.hlsl\"\nVALUE_TYPE value;",
            "#ifdef _A\n#define VALUE_TYPE float3\n#else\n#define VALUE_TYPE float4\n#endif\n",
            "_A");

        Assert.Empty(result.MergedMacroConflicts);
        Assert.Equal(SymbolCondition.Symbol("_A"), ConditionOf(result, "float3"));
        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOf(result, "float4"));
    }

    /// <summary>
    /// 並べた分岐の中でも、使用する文を定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// 複製の条件は、囲む分岐の条件と定義の条件の論理積である。
    /// 以前は並べた分岐の中では複製せず、そのシンボルを並べ直していた。
    /// </remarks>
    [Fact]
    public void 並べた分岐の中で使用する文は分岐の条件を掛けて複製する()
    {
        PreprocessResult result = PreprocessWithHeader(
            "#include \"h.hlsl\"\n#ifdef _B\nVALUE_TYPE inB;\n#endif\nfloat after;",
            "#ifdef _A\n#define VALUE_TYPE float3\n#else\n#define VALUE_TYPE float4\n#endif\n",
            "_A",
            "_B");

        SymbolCondition a = SymbolCondition.Symbol("_A");
        SymbolCondition b = SymbolCondition.Symbol("_B");

        Assert.Empty(result.MergedMacroConflicts);
        Assert.Equal(b.And(a), ConditionOf(result, "float3"));
        Assert.Equal(b.And(a.Negate()), ConditionOf(result, "float4"));
        Assert.Equal(SymbolCondition.Always, ConditionOf(result, "after"));
    }

    /// <summary>
    /// 解析しているファイルが削除したヘッダのマクロは、ヘッダの記録で複製しないことを検証する。
    /// </summary>
    /// <remarks>
    /// ヘッダの記録は、解析しているファイルの <c>#undef</c> では更新しない。
    /// 記録の最後の定義がマクロ表の定義と一致しないので、記録を使用せず、今のマクロ表で展開する。
    /// </remarks>
    [Fact]
    public void 削除したヘッダのマクロはヘッダの記録で複製しない()
    {
        PreprocessResult result = PreprocessWithHeader(
            "#include \"h.hlsl\"\n#undef VALUE_TYPE\nVALUE_TYPE value;",
            "#ifdef _A\n#define VALUE_TYPE float3\n#else\n#define VALUE_TYPE float4\n#endif\n",
            "_A");

        Assert.Equal("VALUE_TYPE value ;", TextOf(result).Trim());
        Assert.DoesNotContain(result.ConditionalRegions, r => r.IsHoisted);
    }

    /// <summary>
    /// ヘッダが並べた分岐で値を書き分けたマクロを、<c>#if</c> で値として読む形を検証する。
    /// </summary>
    /// <remarks>
    /// 定義ごとに値を評価し、成り立つ定義の条件の和にする。
    /// 以前は「定義されているか」でしか読めず、その場の値で分岐を選んで、そのシンボルを並べ直していた
    /// (URP の <c>USE_CLUSTER_LIGHT_LOOP</c>)。
    /// </remarks>
    [Fact]
    public void ヘッダが値を書き分けたマクロを条件で値として読む()
    {
        PreprocessResult result = PreprocessWithHeader(
            "#include \"h.hlsl\"\n#if USE_X\nfloat4 withX;\n#endif\n#if USE_X == 0\nfloat4 withoutX;\n#endif\n",
            "#ifdef _A\n#define USE_X 1\n#else\n#define USE_X 0\n#endif\n",
            "_A");

        Assert.Empty(result.MergedMacroConflicts);
        Assert.Equal(SymbolCondition.Symbol("_A"), ConditionOf(result, "withX"));
        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOf(result, "withoutX"));
    }

    /// <summary>
    /// ヘッダが、値を書き分けたマクロの条件の中で、キーワードの名前を <c>#undef</c> する形を検証する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// URP の <c>Core.hlsl</c> は、<c>#if USE_CLUSTER_LIGHT_LOOP</c> の中で <c>#undef _ADDITIONAL_LIGHTS_VERTEX</c> する。
    /// キーワードそのものも定義の 1 つとして縮めるので、その後の <c>#ifdef _ADDITIONAL_LIGHTS_VERTEX</c> は
    /// 「キーワードが有効で、<c>_CLUSTER</c> が無効」のときになる。
    /// </para>
    /// <para>
    /// 以前は並べた分岐の <c>#undef</c> を条件として書けないとして並べ直し、<c>_CLUSTER</c> の構成を作っていた。
    /// </para>
    /// </remarks>
    [Fact]
    public void ヘッダが並べた分岐でキーワードをundefしても条件を縮めて並べる()
    {
        PreprocessResult result = PreprocessWithHeader(
            "#include \"h.hlsl\"\n#ifdef _ADDITIONAL_LIGHTS_VERTEX\nfloat4 vertexLights;\n#endif\n#if USE_CLUSTER\nfloat4 clusterParams;\n#endif\n",
            "#if defined(_CLUSTER)\n#define USE_CLUSTER 1\n#else\n#define USE_CLUSTER 0\n#endif\n#if USE_CLUSTER\n#define _ADDITIONAL_LIGHTS 1\n#undef _ADDITIONAL_LIGHTS_VERTEX\n#endif\n",
            "_CLUSTER",
            "_ADDITIONAL_LIGHTS",
            "_ADDITIONAL_LIGHTS_VERTEX");

        Assert.Empty(result.MergedMacroConflicts);
        Assert.Equal(
            SymbolCondition.Symbol("_ADDITIONAL_LIGHTS_VERTEX").And(SymbolCondition.Symbol("_CLUSTER", false)),
            ConditionOf(result, "vertexLights"));
        Assert.Equal(SymbolCondition.Symbol("_CLUSTER"), ConditionOf(result, "clusterParams"));
    }

    /// <summary>辞書から取り込みを解決する。</summary>
    /// <param name="files">ファイル名と中身。</param>
    private sealed class DictionaryIncludeResolver(Dictionary<string, string> files) : IIncludeResolver
    {
        /// <inheritdoc />
        public bool TryResolve(string path, string includingFilePath, [NotNullWhen(true)] out SourceText? resolved)
        {
            if (files.TryGetValue(path, out string? content))
            {
                resolved = SourceText.From(content, path);
                return true;
            }

            resolved = null;
            return false;
        }
    }
}
