using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>
/// 値を持つシンボル (<c>QUALITY ∈ {0, 1, 2}</c>) の検証。
/// </summary>
/// <remarks>
/// Unreal のパーミュテーション (<c>SHADER_PERMUTATION_INT</c>) や、独自エンジンが <c>-D QUALITY=2</c> の組を変えて
/// コンパイルする構成である。値の条件 (<c>QUALITY==2</c>) の「ちょうど 1 つ」の組として扱う。
/// </remarks>
public sealed class ValueSymbolTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void 値の比較で分かれる分岐を値の条件で報告する()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            float4 main() : SV_Target
            {
            #if QUALITY == 2
                float3 c = 1;
            #else
                float4 c = 1;
            #endif
                return c.w;
            }
            """);

        Diagnostic diagnostic = Assert.Single(diagnostics, d => d.Id == "CF0312");
        Assert.Contains("QUALITY == 2", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void 値だけを書いた条件は0以外の値で成り立つ()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            float4 main() : SV_Target
            {
            #if QUALITY
                float3 c = 1;
            #else
                float4 c = 1;
            #endif
                return c.w;
            }
            """);

        Diagnostic diagnostic = Assert.Single(diagnostics, d => d.Id == "CF0312");
        // (QUALITY == 1) || (QUALITY == 2) ではなく、0 以外と短く書く。
        Assert.Contains("QUALITY != 0 のとき", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    /// <summary>
    /// 宣言の始まりで戻り値の型を書き分けた関数は、関数ごと複製して並べ、構成の条件を添えて報告することを検証する。
    /// </summary>
    /// <remarks>以前はこの領域を並べず、値ごとの構成で解析していた。</remarks>
    [Fact]
    public void 宣言の始まりで型を書き分けた関数は複製して並べ条件を添えて報告する()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if QUALITY >= 1
            float3
            #else
            float4
            #endif
            Get() { return 1; }

            float4 main() : SV_Target { return Get().w; }
            """,
            out ShaderCompilation compilation);

        Assert.Empty(compilation.SymbolVariants);
        Diagnostic diagnostic = Assert.Single(diagnostics, d => d.Id == "CF0312");
        Assert.Contains("QUALITY != 0 のとき", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void 並べられない分岐は値ごとの構成で解析する()
    {
        // 関数の本体を 2 つの領域で書き分ける形は、巻き上げると頭を複製して並べる。値ごとの木を作るために巻き上げを切る。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            float4 Get()
            #if QUALITY >= 1
            { float3 c = 1; return c.w; }
            #endif
            #if QUALITY < 1
            { return 1; }
            #endif

            float4 main() : SV_Target { return Get(); }
            """,
            out ShaderCompilation compilation,
            hoist: false);

        // 既定の構成は QUALITY == 0 (先頭の値)。残りの値を 1 つずつ有効にした構成を作る。
        Assert.Equal(
            ["QUALITY==1", "QUALITY==2"],
            compilation.SymbolVariants.SelectMany(v => v.EnabledSymbols).Order(StringComparer.Ordinal));

        // 構成の木の中では型が float3 に決まるので、条件を添えずに報告する。
        Assert.Single(diagnostics, d => d.Id == "CF0312");
    }

    /// <summary>
    /// 値の条件を並べた領域は、条件に書かれていない値の構成も表すことを検証する。
    /// </summary>
    /// <remarks>
    /// <c>#if QUALITY == 0</c> / <c>#else</c> の <c>#else</c> の側は、<c>QUALITY==1 ∨ QUALITY==2</c> の構成である。
    /// 書かれた値 (<c>QUALITY==0</c>) だけを並べたと数えると、並べなかった領域が 1 つも無くても、
    /// ほかの値ごとに展開し直していた (Unreal の FXAAShader.usf の <c>#if DIM_ALPHA_CHANNEL == 0</c>)。
    /// </remarks>
    [Fact]
    public void 値の条件を並べた領域は条件に書かれていない値の構成も表す()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            float4 main() : SV_Target
            {
                float4 c = 1;
            #if QUALITY == 0
                c.a = 1;
            #else
                c.a = 0.5;
            #endif
                return c;
            }
            """,
            out ShaderCompilation compilation);

        Assert.Empty(diagnostics);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 構成によらず偽の条件に書いた値を持つシンボルは、値ごとの構成を作らないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の DistortApplyScreenPS.usf の <c>#if USE_ROUGH_REFRACTION &amp;&amp; SUBSTRATE_ENABLED</c> (SUBSTRATE_ENABLED は 0) の形である。
    /// 構成によらない行のシンボルを、名前のまま扱い済みと数えていたので、値の条件 (<c>QUALITY==1</c>) と一致しなかった。
    /// </remarks>
    [Fact]
    public void 構成によらず偽の条件に書いた値のシンボルは値ごとの構成を作らない()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            float4 main() : SV_Target
            {
                float4 c = 1;
            #if QUALITY && DISABLED
                c.a = 0;
            #endif
                return c;
            }
            """,
            out ShaderCompilation compilation);

        Assert.Empty(diagnostics);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 値をコードで使用する名前も、条件を並べたら値ごとの構成を作らない (1 本の木で解析する) ことを検証する。
    /// </summary>
    /// <remarks>
    /// <c>static const int Count = QUALITY;</c> のように値をコードで使用しても、どの値も整数のリテラル 1 つなので、構文と型は値によらない。
    /// 値を見る判定は構成ごとの値で行う (条件ごとの定数。ExpressionTypeBinder.GetLiteralValues)。
    /// 以前は、条件に書かれていない値 (QUALITY==1・QUALITY==2) の構成を作っていた。
    /// </remarks>
    [Fact]
    public void 値をコードで使用する名前も条件を並べたら値ごとの構成を作らない()
    {
        Analyze(
            """
            static const int Count = QUALITY;

            float4 main() : SV_Target
            {
                float4 c = Count;
            #if QUALITY == 0
                c.a = 1;
            #endif
                return c;
            }
            """,
            out ShaderCompilation compilation);

        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 並べ直しで値の一部を外すときは、その名前の値をすべて外すことを検証する。
    /// </summary>
    /// <remarks>
    /// 並べた分岐で書き分けたマクロ <c>M</c> を複製できない位置で使用すると、定義がある値 (<c>Q==1</c>・<c>Q==2</c>) を並べ直す。
    /// 定義が存在しない値 (<c>Q==3</c>) を並べたまま残すと、外した値の条件 (<c>#if Q == 1</c>) を <c>Q==3</c> のために解析できないとして並べず、
    /// <c>Q==3</c> の構成を作っていた (Unreal の MeshDecals.usf。生成する ShaderlynVertexFactoryDefines.ush の <c>MANUAL_VERTEX_FETCH</c> など)。
    /// </remarks>
    [Fact]
    public void 並べ直しで値の一部を外すときはその名前の値をすべて外す()
    {
        // 定義はパッケージのヘッダに書く (並べた分岐で書き分けたマクロとして覚え、使用したら並べ直す)。
        Dictionary<string, string> headers = new()
        {
            ["Defs.hlsl"] = "#if Q == 1\n#define M 1\n#elif Q == 2\n#define M 2\n#endif\n#ifndef M\n#define M 0\n#endif\n",
        };

        // 使用する文は途中に指令があるので複製できない。
        SourceText text = SourceText.From(
            """
            #include "Defs.hlsl"
            float F()
            {
                return M
            #ifdef EXTRA
                    + 1
            #endif
                ;
            }
            #if Q == 3
            float4 _Three;
            #endif
            [numthreads(1, 1, 1)] void main() { F(); }
            """,
            "test.hlsl");

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text)],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = VariantSpace.ForValues("Q", [0, 1, 2, 3]) }),
            ShaderSourceInfo.None,
            new SemanticsOptions
            {
                IncludeResolver = new InMemoryIncludeResolver(headers),
                IsUserInclude = _ => false,
            });

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;
        _output.WriteLine(string.Join("\n", result.BothBranchDeclines.Select(d => $"{d.Symbol} {d.Reason}")));
        _output.WriteLine(string.Join(" ", result.MergedMacroConflicts.IsDefault ? [] : result.MergedMacroConflicts));

        Assert.DoesNotContain(result.BothBranchDeclines, d => d.Symbol == "Q==3");
    }

    /// <summary>
    /// 並べ直しで外した値の条件で、条件がヘッダにしか無いものも、その値の構成を作ることを検証する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 構成の候補を選ぶとき、並べ直しで外した値の条件 (<c>Q==1</c>) を、条件に書かれた名前 (<c>Q</c>) でなく値の条件のまま探していた。
    /// 見つからないので候補にならず、何も伝えずに <c>Q==1</c>・<c>Q==2</c> の側を解析しないままにしていた
    /// (Unreal の TSRRejectShading.usf の <c>DIM_ALPHA_CHANNEL==1</c>)。
    /// </para>
    /// <para>
    /// 並べ直しで外しても構成にしない名前 (<see cref="VariantSpace.DefaultOnConflictNames"/>、Unreal の頂点ファクトリ) は、構成を作らない。
    /// </para>
    /// </remarks>
    /// <param name="defaultOnConflict">Q を並べ直しで外しても構成にしない名前にするか。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 並べ直しで外した値の条件はヘッダにしか無くてもその値の構成を作る(bool defaultOnConflict)
    {
        // M は Q の値ごとに 18 通りに書き分ける。複製の上限 (16 通り) を超えるので、使用すると Q を並べ直す。Q の条件はヘッダにしか無い。
        Dictionary<string, string> headers = new()
        {
            ["Defs.hlsl"] = "#if Q == 1\n#define M 1\n"
                + string.Concat(Enumerable.Range(2, 16).Select(i => $"#elif Q == {i}\n#define M {i}\n"))
                + "#endif\n#ifndef M\n#define M 0\n#endif\n",
        };

        SourceText text = SourceText.From(
            """
            #include "Defs.hlsl"
            float F() { return M; }
            [numthreads(1, 1, 1)] void main() { F(); }
            """,
            "test.hlsl");

        VariantSpace variants = VariantSpace.ForValues("Q", [.. Enumerable.Range(0, 18)]);

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text)],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = defaultOnConflict ? variants.WithDefaultOnConflict("Q") : variants }),
            ShaderSourceInfo.None,
            new SemanticsOptions
            {
                IncludeResolver = new InMemoryIncludeResolver(headers),
                IsUserInclude = _ => false,
            });

        Assert.Contains("Q==1", compilation.Programs[0].MacroConflictSymbols);

        if (defaultOnConflict)
        {
            Assert.Empty(compilation.SymbolVariants);
        }
        else
        {
            // 構成の上限まで、外した値の構成を作る。
            Assert.NotEmpty(compilation.SymbolVariants);
            Assert.All(compilation.SymbolVariants, v => Assert.StartsWith("Q==", Assert.Single(v.EnabledSymbols), StringComparison.Ordinal));
            Assert.Contains(compilation.SymbolVariants, v => v.EnabledSymbols.Contains("Q==1"));
        }
    }

    [Fact]
    public void 値の構成の木はほかの値を持つシンボルを既定の値で読んだ構成である()
    {
        // 関数の本体を 2 つの領域で書き分ける形は、巻き上げると頭を複製して並べる。値ごとの木を作るために巻き上げを切る。
        // SIZE の分岐は並べられないので、SIZE == 16 の木を作る。その木で FORMAT は既定の値 (0) で読む。
        // 木の構成を「SIZE == 16」だけにすると、その木の宣言や使用を FORMAT == 1 のものとも見て、
        // 「そのとき宣言が無い」(CF0315) と報告していた (Unreal の LumenScreenProbeFiltering.usf)。
        SourceText text = SourceText.From(
            """
            float3 Get()
            #if SIZE >= 16
            { return 1; }
            #endif
            #if SIZE < 16
            { return 2; }
            #endif
            #if FORMAT == 0
            RWBuffer<float> Ambient;
            #endif
            [numthreads(1, 1, 1)] void main() { Ambient[0] = Get().x; }
            """,
            "test.hlsl");

        HlslEnvironment environment = new(new HlslEnvironmentOptions
        {
            Variants = VariantSpace.ForValues("FORMAT", [0, 1]).Union(VariantSpace.ForValues("SIZE", [8, 16])),
        });

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [new ShaderCompilationUnit(text, new TextSpan(0, text.Length))],
            text,
            environment,
            ShaderSourceInfo.None,
            new SemanticsOptions { HoistConditionalMacros = false });

        AnalyzedProgram size16 = Assert.Single(compilation.SymbolVariants, v => v.EnabledSymbols.Contains("SIZE==16"));
        string condition = size16.AnalyzedCondition.ToString();

        Assert.True(size16.AnalyzedCondition.IsSatisfiedBy(s => s is "SIZE==16" or "FORMAT==0"), condition);
        Assert.False(size16.AnalyzedCondition.IsSatisfiedBy(s => s is "SIZE==16" or "FORMAT==1"), condition);
    }

    /// <summary>
    /// 値の構成の木は、有効にした値と同時には成り立たないほかの値を、両立する値に替えて読むことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TSRDecimateHistory.usf の <c>DIM_16BIT_VALU</c> は、<c>PLATFORM_SUPPORTS_REAL_TYPES</c> が 0 なら 1 にならない (<c>exclude</c> の組)。
    /// 以前は <c>DIM_16BIT_VALU == 1</c> の木で <c>PLATFORM_SUPPORTS_REAL_TYPES</c> を既定の値 0 のまま読み、実在しない構成を解析した。
    /// その木の構成の条件が「決して成り立たない」になり、値ごとに複製した宣言の別の側を参照して、型を変換できないと報告していた (CF0410)。
    /// </remarks>
    [Fact]
    public void 値の構成の木は同時に成り立たないほかの値を両立する値に替える()
    {
        // 関数の本体を 2 つの領域で書き分ける形は、巻き上げると頭を複製して並べる。値ごとの木を作るために巻き上げを切る。
        SourceText text = SourceText.From(
            """
            float3 Get()
            #if WIDE >= 1
            { return 1; }
            #endif
            #if WIDE < 1
            { return 2; }
            #endif
            RWBuffer<float> Output;
            [numthreads(1, 1, 1)] void main() { Output[0] = Get().x; }
            """,
            "test.hlsl");

        HlslEnvironment environment = new(new HlslEnvironmentOptions
        {
            Variants = VariantSpace.ForValues("REAL", [0, 1])
                .Union(VariantSpace.ForValues("WIDE", [0, 1]))
                .Union(new VariantSpace([], [new VariantGroup(["REAL==0", "WIDE==1"], RequiresOne: false), new VariantGroup(["REAL==1", "WIDE==0"], RequiresOne: false)])),
        });

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [new ShaderCompilationUnit(text, new TextSpan(0, text.Length))],
            text,
            environment,
            ShaderSourceInfo.None,
            new SemanticsOptions { HoistConditionalMacros = false });

        AnalyzedProgram wide = Assert.Single(compilation.SymbolVariants, v => v.EnabledSymbols.Contains("WIDE==1"));
        string condition = wide.AnalyzedCondition.ToString();

        Assert.False(wide.AnalyzedCondition.IsNever, condition);
        Assert.True(wide.AnalyzedCondition.IsSatisfiedBy(s => s is "WIDE==1" or "REAL==1"), condition);
    }

    [Fact]
    public void 値の条件を並べた名前は値の構成の木でも今の値に決めない()
    {
        // 関数の本体を 2 つの領域で書き分ける形は、巻き上げると頭を複製して並べる。値ごとの木を作るために巻き上げを切る。
        // #if DEBUG は DEBUG==1 だけを並べ、DEBUG==0 は並べた記録に残らない。
        // KIND == 2 の木で DEBUG==0 を「成り立つ」と決めると、その木にある DEBUG==1 の側の宣言を使う文を
        // 「DEBUG == 0 のときは無い」と報告していた (Unreal の HairStrandsEnvironmentLighting.usf で CF0313)。
        SourceText text = SourceText.From(
            """
            #if DEBUG
            struct FDebug { float3 Color; };
            void WriteDebug() { FDebug o; o.Color = 1; }
            #endif

            float3 Get()
            #if KIND == 0
            { return 1; }
            #endif
            #if KIND == 1
            { return 2; }
            #endif
            #if KIND == 2
            { return 3; }
            #endif

            float4 main() : SV_Target { return Get().x; }
            """,
            "test.hlsl");

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text)],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions
            {
                Variants = VariantSpace.ForValues("DEBUG", [0, 1]).Union(VariantSpace.ForValues("KIND", [0, 1, 2])),
            }),
            ShaderSourceInfo.None,
            new SemanticsOptions { HoistConditionalMacros = false });

        AnalyzedProgram kind2 = Assert.Single(compilation.SymbolVariants, v => v.EnabledSymbols.Contains("KIND==2"));
        Assert.True(kind2.AnalyzedCondition.IsSatisfiedBy(s => s is "KIND==2" or "DEBUG==1"), kind2.AnalyzedCondition.ToString());

        ImmutableArray<Diagnostic> diagnostics =
            new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0313");
    }

    [Fact]
    public void ヘッダのifndefで与える既定の値は定義し直しにならない()
    {
        // Unreal の FXAAShader.usf と Fxaa3_11.ush の形。ファイルが値ごとに FXAA_PC を定義し、
        // ヘッダは #ifndef FXAA_PC で既定の値を与える。FXAA_PRESET == 0 の構成で読んだヘッダの定義を、
        // FXAA_PRESET == 1 の分岐の定義と照合して「定義し直し」(CF0004) と報告していた。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if FXAA_PRESET == 0
                #define FXAA_QUALITY__PRESET 10
                #define FXAA_PC_CONSOLE 1
            #elif FXAA_PRESET == 1
                #define FXAA_QUALITY__PRESET 10
                #define FXAA_PC 1
            #elif FXAA_PRESET == 2
                #define FXAA_QUALITY__PRESET 13
                #define FXAA_PC 1
            #endif

            #include "Fxaa.hlsl"

            float4 main() : SV_Target { return FXAA_PC + FXAA_PC_CONSOLE + FXAA_QUALITY__PRESET; }
            """,
            VariantSpace.ForValues("FXAA_PRESET", [0, 1, 2]),
            new(StringComparer.Ordinal)
            {
                ["Fxaa.hlsl"] = """
                    #ifndef FXAA_PC
                        #define FXAA_PC 0
                    #endif
                    #if !defined(FXAA_PC_CONSOLE)
                        #define FXAA_PC_CONSOLE 0
                    #endif
                    """,
            });

        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0004");
    }

    [Fact]
    public void ほかの単位にだけある値のときの宣言を求めない()
    {
        // Unreal の SSRTReflections.usf の形。QUALITY が 1 から 4 の単位と、1 から 3 の単位がある。
        // 1 から 3 の単位の木は 4 の #else を読まないので、そこの宣言が無い。
        // その木を 4 の構成についても見ていることにして、「4 のとき宣言されていない」(CF0310) と報告していた。
        SourceText text = SourceText.From(
            """
            float4 main() : SV_Target
            {
            #if QUALITY == 1
                uint NumRays = 1;
            #elif QUALITY == 2
                uint NumRays = 2;
            #elif QUALITY == 3
                uint NumRays = 4;
            #else
                uint NumRays = 12;
            #endif
                return NumRays;
            }
            """,
            "test.hlsl");

        ShaderCompilationUnit whole = HlslEnvironment.WholeFile(text);

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [
                whole with { Name = "all", Variants = VariantSpace.ForValues("QUALITY", [1, 2, 3, 4]) },
                whole with { Name = "stencil", Variants = VariantSpace.ForValues("QUALITY", [1, 2, 3]) },
            ],
            text,
            new HlslEnvironment(),
            ShaderSourceInfo.None);

        ImmutableArray<Diagnostic> diagnostics =
            new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0310");
    }

    [Fact]
    public void 同じ名前の別の値は単位が違っても同時には成り立たない()
    {
        // Unreal の頂点ファクトリの形。同じファイルの単位ごとに値が違う (交差シェーダーの単位は 4 だけ)。
        // 値を宣言した単位が違うと排他の組にならず、ある単位の木の構成 (== 4) とほかの単位の分岐の条件 (== 1) を掛けた条件を
        // ありうると見て、#error に到達すると報告していた (CF0104)。
        SourceText text = SourceText.From(
            """
            #if QUALITY == 1
            float4 Low() { return 1; }
            #endif
            float4 main() : SV_Target { return 0; }
            """,
            "test.hlsl");

        ShaderCompilationUnit whole = HlslEnvironment.WholeFile(text);

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [
                whole with { Name = "a", Variants = VariantSpace.ForValues("QUALITY", [4]) },
                whole with { Name = "b", Variants = VariantSpace.ForValues("QUALITY", [1, 2]) },
            ],
            text,
            new HlslEnvironment(),
            ShaderSourceInfo.None);

        ConditionMap condition = compilation.GetConditionMap();

        Assert.False(condition.IsPossible(SymbolCondition.Symbol("QUALITY==4").And(SymbolCondition.Symbol("QUALITY==1"))));
        Assert.True(condition.IsPossible(SymbolCondition.Symbol("QUALITY==1")));
    }

    [Fact]
    public void 並べられなかった値の連なりはほかで並べた値でも構成を作る()
    {
        // Unreal の LumenScreenProbeFiltering.usf の形。宣言の側の FORMAT の分岐は並べられるが、
        // 使う側の連なりは並べられない (ここでは外側の条件が読めない)。== 1 をほかで並べたからと == 1 の構成を作らずにいると、
        // 使う側の == 1 の分岐はどの木にも載らず、== 0 の分岐の使用を「== 1 のときは宣言が無い」(CF0315) と報告していた。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if FORMAT == 0
            RWBuffer<float> Ambient;
            #elif FORMAT == 1
            RWBuffer<float> Irradiance;
            #endif

            #if KIND == 0
            float3
            #else
            float2
            #endif
            Get() { return 1; }

            [numthreads(1, 1, 1)]
            void main()
            {
            #if (KIND == 0) * 1
            #if FORMAT == 0
                Ambient[0] = Get().x;
            #else
                Irradiance[0] = Get().y;
            #endif
            #endif
            }
            """,
            VariantSpace.ForValues("FORMAT", [0, 1]).Union(VariantSpace.ForValues("KIND", [0, 1])));

        Assert.DoesNotContain(diagnostics, d => d.Id is "CF0315" or "CF0310");
    }

    [Fact]
    public void ヘッダで並べられなかった値の連なりもほかの値の構成を作る()
    {
        // Unreal の DistanceFieldLightingShared.ush の形。ヘッダの連なりを並べられず、記録に残った値の条件は既定の値 (== 0) だった。
        // == 1 の構成を作らずにいると、== 1 の側の宣言はどの木にも載らず、並べた == 0 の側の宣言しか見えないので、
        // 使う名前を「!= 0 のとき宣言されていない」(CF0310) と報告していた。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #include "Brick.hlsl"

            float4 main() : SV_Target { return Sample(1); }
            """,
            VariantSpace.ForValues("OFFSET", [0, 1]),
            new(StringComparer.Ordinal)
            {
                ["Brick.hlsl"] = """
                    float Sample(uint Index)
                    {
                    #if (OFFSET == 0) * 1
                        float Unused = Index;
                    #else
                        float4 BrickOffset = Index;
                    #endif
                    #if OFFSET == 0
                        float3 BrickOffset = Index;
                    #endif
                        return BrickOffset.x;
                    }
                    """,
            });

        Assert.DoesNotContain(diagnostics, d => d.Id is "CF0310" or "CF0315");
    }

    [Fact]
    public void 読めない条件の後ろの分岐の定義を定義し直しと言わない()
    {
        // Unreal の DOFReduce.usf の形。#if CONFIG_DOF_ALPHA は読めないので、#elif DIM_RGB の条件は DIM_RGB だけになる。
        // その広い条件どうしを照らして、1 つ目と 2 つ目の分岐の定義を「定義し直し」(CF0004) と報告していた。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #include "Common.hlsl"

            #if CONFIG_DOF_ALPHA
                #define LAYOUT 0
            #elif DIM_RGB
                #define LAYOUT 1
            #else
                #define LAYOUT 2
            #endif

            float4 main() : SV_Target { return LAYOUT; }
            """,
            VariantSpace.ForValues("DIM_ALPHA", [0, 1]).Union(VariantSpace.ForValues("DIM_RGB", [0, 1])),
            new(StringComparer.Ordinal)
            {
                ["Common.hlsl"] = """
                    #ifdef DIM_ALPHA
                        #define CONFIG_DOF_ALPHA (DIM_ALPHA)
                    #else
                        #define CONFIG_DOF_ALPHA 0
                    #endif
                    """,
            });

        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0004");
    }

    [Fact]
    public void 左右を入れ替えた比較も値の条件で読む()
    {
        // Unreal の ByteBuffer.usf の形 (#if STRUCTURED_ELEMENT_SIZE_UINT1 == STRUCTURED_ELEMENT_SIZE)。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #define SIZE_UINT1 (0)
            #define SIZE_UINT2 (1)

            #if PASS == 0
            #if SIZE_UINT1 == ELEMENT_SIZE
                #define ACCESS(Name) Name##1x[0]
            #elif SIZE_UINT2 == ELEMENT_SIZE
                #define ACCESS(Name) Name##2x[0]
            #endif
            #endif

            RWStructuredBuffer<uint> Dst1x;
            RWStructuredBuffer<uint2> Dst2x;

            [numthreads(1, 1, 1)]
            void main()
            {
            #if PASS == 0
                ACCESS(Dst) = 1;
            #endif
            }
            """,
            VariantSpace.ForValues("PASS", [0, 1]).Union(VariantSpace.ForValues("ELEMENT_SIZE", [0, 1])));

        Assert.Empty(diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning));
    }

    [Fact]
    public void 呼び出しの食い違いは木をまたいで条件の和をとる()
    {
        // 実引数の型は値ごとの木で決まり、食い違う構成は木ごとにその一部しか見えない。
        // 最初の木の報告だけを残すと、MODE == 2 の構成が条件から落ちていた。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            float use(float3 x) { return x.x; }

            #if MODE == 0
            float3 Value;
            #else
            float2 Value;
            #endif

            float4 main() : SV_Target
            {
                return use(Value);
            }
            """,
            VariantSpace.ForValues("MODE", [0, 1, 2]));

        Diagnostic report = Assert.Single(diagnostics, d => d.Id == "CF0401");
        Assert.Contains("1", report.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("2", report.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void 値ごとの木でもエントリポイントから届かない関数の中の呼び出しは報告しない()
    {
        // 値ごとの木 (バリアントの木) はエントリポイントを持たないので、届く関数が分からず CF0311 を報告していた
        // (Unreal のパーミュテーションを軸にした解析の Substrate/SubstrateSubsurface.ush)。
        // 値をコードで使用するので (Mode)、値ごとの木を作る。値をコードで使用しても 1 本の木で解析する設定 (条件ごとの定数) は切り、値ごとの木を作らせる。
        SourceText text = SourceText.From(
            """
            static const int Mode = MODE;

            uint packColor(float4 c);

            #if MODE == 0
            float3 Value;
            #else
            float2 Value;
            #endif

            uint helper(float3 c) { return packColor(float4(c, 0)); }

            float4 main() : SV_Target { return Value.x; }
            """,
            "test.hlsl");

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text) with { EntryPoints = [new ShaderEntryPoint("main", "test")] }],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = VariantSpace.ForValues("MODE", [0, 1, 2]) }),
            ShaderSourceInfo.None,
            new SemanticsOptions { ValueConstantsInOneTree = false });

        ImmutableArray<Diagnostic> diagnostics =
            new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        Assert.NotEmpty(compilation.SymbolVariants);
        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0311");
    }

    [Fact]
    public void errorに到達した構成の木は使わない()
    {
        // Unreal の SSDInjest.usf の形。パーミュテーションの値のうち、#else / #error で止めた値の構成はコンパイルできない。
        // その木を使うと、宣言が足りないと報告していた (CF0310)。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if (PROCESSING == 0) * 1
                #define ARRAY_SIZE 4
            #else
                #error Unknown signal processing.
            #endif

            float4 main() : SV_Target
            {
                float sum = 0;
                for (uint i = 0; i < ARRAY_SIZE; i++) { sum += i; }
                return sum;
            }
            """,
            VariantSpace.ForValues("PROCESSING", [0, 1, 2]),
            out ShaderCompilation compilation);

        Assert.Empty(compilation.SymbolVariants);
        Assert.Empty(diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning));
    }

    [Fact]
    public void 長さだけが違う同じ名前のフィールドを配列の仮引数に渡しても長さを比較しない()
    {
        // Unreal の SSDSignalCore.ush の FSSDSignalArray の形。フィールド Array[SIGNAL_ARRAY_SIZE] と、
        // 仮引数 Sample[SIGNAL_ARRAY_SIZE] の関数を、定義ごとに複製して並べる。
        // フィールドの型は次元の数でしか比較しておらず、後のほうの長さを使い、別の構成の複製の仮引数と長さが違うと報告していた (CF0405)。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if MODE == 2
                #define N 2
            #else
                #define N 1
            #endif

            struct S { float A[N]; };

            float Sum(float a[N])
            #if MODE == 2
            { return a[0] + a[1]; }
            #else
            { return a[0]; }
            #endif

            float4 main(S s) : SV_Target { return Sum(s.A); }
            """,
            VariantSpace.ForValues("MODE", [1, 2]),
            out ShaderCompilation compilation);

        Assert.Empty(compilation.SymbolVariants);
        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0405");
    }

    [Fact]
    public void 長さが構成で変わるフィールドを配列の仮引数に渡すと合わない構成だけを報告する()
    {
        // フィールド A の長さは MODE == 2 のときだけ 2 で、仮引数は常に 2 である。MODE == 1 の構成だけが合わない。
        // 以前はフィールドの型を不明にして判定を省略しており、値ごとの木で検査していた分を検査しなくなっていた。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if MODE == 2
                #define N 2
            #else
                #define N 1
            #endif

            struct S { float A[N]; };

            float Sum(float a[2]) { return a[0] + a[1]; }

            float4 main(S s) : SV_Target { return Sum(s.A); }
            """,
            VariantSpace.ForValues("MODE", [1, 2]),
            out ShaderCompilation compilation);

        Assert.Empty(compilation.SymbolVariants);
        Diagnostic diagnostic = Assert.Single(diagnostics, d => d.Id == "CF0405");
        Assert.Contains("float[1]", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void 型が構成で変わるフィールドを渡す呼び出しは合わない構成だけを報告する()
    {
        // フィールド c は MODE == 2 のときだけ float4 で、MODE == 1 では float2 である。仮引数は float4 なので、MODE == 1 だけが渡せない。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if MODE == 2
                #define CTYPE float4
            #else
                #define CTYPE float2
            #endif

            struct S { CTYPE c; };

            float Take(float4 v) { return v.w; }

            float4 main(S s) : SV_Target { return Take(s.c); }
            """,
            VariantSpace.ForValues("MODE", [1, 2]),
            out ShaderCompilation compilation);

        Assert.Empty(compilation.SymbolVariants);
        Diagnostic diagnostic = Assert.Single(diagnostics, d => d.Id == "CF0401");
        Assert.Contains("MODE == 1", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>#define</c> だけの領域で定義したマクロの有無を読む、並べなかった <c>#ifndef</c> は、定義の条件で分岐を選ぶことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TSRResolveHistory.usf の <c>#if DIM_NYQUIST_WAVE_SIZE != 0</c> / <c>#define WAVE_COUNT_X 1</c> と、
    /// 同じ条件の分岐で取り込む TSRConvolutionNetwork.ush の <c>#ifndef WAVE_COUNT_X</c> / <c>#error</c> の形。
    /// <c>#define</c> だけの領域は既定の構成 (<c>WAVE == 0</c>) の分岐しか処理しないので、マクロ表に <c>WAVE_COUNT_X</c> は存在しない。
    /// 両方の分岐で定義してコードで使用する <c>TILE_SIZE</c> があるので、領域は並べず、使用をすべて複製できたら並べたものと数え直す。
    /// マクロ表で分岐を選ぶと、<c>#error</c> に到達する構成があると誤って報告した (CF0104)。
    /// </remarks>
    [Fact]
    public void defineだけの領域で定義したマクロの有無を読むifndefは定義の条件で選ぶ()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if WAVE != 0
                #define WAVE_COUNT_X 1
                #define TILE_SIZE 6
                #if WAVE == 16
                    #define STRIDE 2
                #elif WAVE == 32
                    #define STRIDE 1
                #else
                    #error Unknown wave size
                #endif
            #else
                #define TILE_SIZE 8
            #endif

            #if WAVE != 0
                #include "Conv.hlsl"
            #endif

            float4 main() : SV_Target { return TILE_SIZE; }
            """,
            VariantSpace.ForValues("WAVE", [0, 16, 32]),
            out ShaderCompilation compilation,
            new Dictionary<string, string>
            {
                ["Conv.hlsl"] = "#ifndef WAVE_COUNT_X\n#error WAVE_COUNT_X is undefined.\n#endif\nstatic const int kWaves = WAVE_COUNT_X * STRIDE;\n",
            });

        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0104");
    }

    [Fact]
    public void errorに到達した構成を情報として伝える()
    {
        // Unreal と汎用の HLSL では、その構成はコンパイルされない (ShouldCompilePermutation が除く)。誤りではないので情報にする (CF0104)。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if PROCESSING == 0
                #define ARRAY_SIZE 4
            #elif PROCESSING == 1
                #define ARRAY_SIZE 8
            #else
                #error Unknown signal processing.
            #endif

            float4 main() : SV_Target { return ARRAY_SIZE; }
            """,
            VariantSpace.ForValues("PROCESSING", [0, 1, 2]),
            out ShaderCompilation compilation);

        Assert.NotEmpty(compilation.ErrorConfigurations);
        Diagnostic info = Assert.Single(diagnostics, d => d.Id == "CF0104");
        Assert.Equal(DiagnosticSeverity.Info, info.Severity);
        Assert.Contains("PROCESSING", info.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning));
    }

    [Fact]
    public void 名前を付けた値と比べる分岐も値の条件で読む()
    {
        // Unreal の TemporalAA.usf の形。値に名前を付けて比べる。
        // 比べる相手を読めないと、#elif の連なりのすべての分岐を同じ条件で読み、
        // 分岐ごとの定義を「定義し直し」(CF0004) と報告していた。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #define QUALITY_LOW 0
            #define QUALITY_MEDIUM (1)
            #define QUALITY_HIGH 2

            #if PASS == 0
                #if QUALITY == QUALITY_LOW
                    #define FILTERED 0
                #elif QUALITY == QUALITY_MEDIUM
                    #define FILTERED 1
                #elif QUALITY == QUALITY_HIGH
                    #define FILTERED 2
                #endif
            #else
                #define FILTERED 3
            #endif

            float4 main() : SV_Target { return FILTERED; }
            """,
            VariantSpace.ForValues("PASS", [0, 1]).Union(VariantSpace.ForValues("QUALITY", [0, 1, 2])));

        Assert.Empty(diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning));
    }

    [Fact]
    public void 値の構成の木では有効にした値の分岐の定義を使う()
    {
        // QUALITY == 1 の木で、PASS の分岐ごとの定義を複製する (条件の巻き上げ)。
        // 有効にした値 (QUALITY == 1) のシンボルを「成り立たない」と読み、その分岐の定義を外して
        // 名前の残った複製を作り、「宣言されていない」(CF0310) と報告していた。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if PASS == 0
                #if QUALITY == 0
                    #define FILTERED 0
                #elif QUALITY == 1
                    #define FILTERED 1
                #elif QUALITY == 2
                    #define FILTERED 2
                #endif
            #elif PASS == 1
                #define FILTERED 3
            #else
                #define FILTERED 4
            #endif

            float4 main() : SV_Target { return FILTERED; }
            """,
            VariantSpace.ForValues("PASS", [0, 1, 2]).Union(VariantSpace.ForValues("QUALITY", [0, 1, 2])));

        Assert.Empty(diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning));
    }

    [Fact]
    public void 値を持つシンボルはどの構成でもマクロとして定義されている()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("""
            float4 main() : SV_Target
            {
                float q = QUALITY;
            #ifdef QUALITY
                return q;
            #else
                return undefinedName;
            #endif
            }
            """);

        Assert.Empty(diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning));
    }

    [Fact]
    public void 一つを除くすべての値の論理和は否定として表示する()
    {
        VariantSpace space = VariantSpace.ForValues("QUALITY", [0, 1, 2])
            .Union(new VariantSpace(
                [
                    new VariantDeclaration("_A", VariantSymbolKind.Compiled, null),
                    new VariantDeclaration("_B", VariantSymbolKind.Compiled, null),
                    new VariantDeclaration("_C", VariantSymbolKind.Compiled, null),
                ],
                [new VariantGroup(["_A", "_B", "_C"], RequiresOne: true)]));

        SymbolCondition one = SymbolCondition.Symbol(VariantValues.Atom("QUALITY", 1));
        SymbolCondition two = SymbolCondition.Symbol(VariantValues.Atom("QUALITY", 2));
        SymbolCondition fog = SymbolCondition.Symbol("USE_FOG");

        Assert.Equal("QUALITY != 0", space.Constraints.Reduce(one.Or(two)).ToString());

        // ほかの条件と掛け合わせた項も、残りの部分が同じならまとめる。
        Assert.Equal("QUALITY != 0 && USE_FOG", space.Constraints.Reduce(one.And(fog).Or(two.And(fog))).ToString());

        // 2 つだけなら短くならないので、そのまま書く。
        Assert.Equal("QUALITY == 1", space.Constraints.Reduce(one).ToString());

        // 値を持たない組 (Unity の multi_compile _A _B _C) は、否定にまとめない。
        SymbolCondition ab = SymbolCondition.Symbol("_A").Or(SymbolCondition.Symbol("_B"));
        Assert.DoesNotContain("!", space.Constraints.Reduce(ab).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void 値の条件は値の比較として表示する()
    {
        SymbolCondition two = SymbolCondition.Symbol(VariantValues.Atom("QUALITY", 2));

        Assert.Equal("QUALITY == 2", two.ToString());
        Assert.Equal("QUALITY != 2", two.Negate().ToString());
    }

    /// <summary>構成の軸を指定した環境で 1 ファイルを解析する。</summary>
    /// <param name="code">コード。</param>
    /// <param name="variants">構成の軸。</param>
    /// <param name="userFiles">取り込める利用者のヘッダ。</param>
    /// <returns>診断。</returns>
    private ImmutableArray<Diagnostic> Analyze(string code, VariantSpace variants, Dictionary<string, string>? userFiles = null)
        => Analyze(code, variants, out _, userFiles);

    /// <summary>構成の軸を指定した環境で 1 ファイルを解析する。</summary>
    /// <param name="code">コード。</param>
    /// <param name="variants">構成の軸。</param>
    /// <param name="compilation">解析した結果。</param>
    /// <param name="userFiles">取り込める利用者のヘッダ。</param>
    /// <returns>診断。</returns>
    private ImmutableArray<Diagnostic> Analyze(
        string code,
        VariantSpace variants,
        out ShaderCompilation compilation,
        Dictionary<string, string>? userFiles = null)
    {
        SourceText text = SourceText.From(code, "test.hlsl");

        compilation = ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text)],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = variants }),
            ShaderSourceInfo.None,
            new SemanticsOptions
            {
                IncludeResolver = new InMemoryIncludeResolver(userFiles ?? []),
                IsUserInclude = path => userFiles?.ContainsKey(path) == true,
            });

        ImmutableArray<Diagnostic> diagnostics =
            new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        return diagnostics;
    }

    /// <summary>QUALITY を宣言した環境で 1 ファイルを解析する。</summary>
    /// <param name="code">コード。</param>
    /// <returns>診断。</returns>
    private ImmutableArray<Diagnostic> Analyze(string code) => Analyze(code, out _);

    /// <summary>QUALITY を宣言した環境で 1 ファイルを解析する。</summary>
    /// <param name="code">コード。</param>
    /// <param name="compilation">解析した結果。</param>
    /// <param name="hoist">条件の巻き上げ (文の複製と書き換え) を使用するか。</param>
    /// <returns>診断。</returns>
    private ImmutableArray<Diagnostic> Analyze(string code, out ShaderCompilation compilation, bool hoist = true)
    {
        SourceText text = SourceText.From(code, "test.hlsl");

        compilation = ShaderCompilation.Create(
            text,
            [new ShaderCompilationUnit(text, new TextSpan(0, text.Length))],
            text,
            new QualityEnvironment(),
            ShaderSourceInfo.None,
            new SemanticsOptions { HoistConditionalMacros = hoist });

        ImmutableArray<Diagnostic> diagnostics =
            new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        _output.WriteLine($"variants: {string.Join(" / ", compilation.SymbolVariants.Select(v => string.Join("+", v.EnabledSymbols)))}");
        return diagnostics;
    }

    /// <summary><c>QUALITY</c> が 0 / 1 / 2 をとる環境。</summary>
    private sealed class QualityEnvironment : IHlslEnvironment
    {
        private static readonly VariantSpace Space = VariantSpace.ForValues("QUALITY", [0, 1, 2]);

        public string Name => "test-quality";

        public PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics)
            => options.WithHlsl(h => h with { LanguageVersion = HlslLanguageVersion.Hlsl2021 });

        public PreprocessorOptions PrepareUnit(
            ShaderCompilationUnit unit,
            ImmutableArray<ShaderSyntaxToken> tokens,
            PreprocessorOptions options,
            string filePath)
            => options;

        public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens) => Space;

        public VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result) => Space;

        public ImmutableArray<ShaderEntryPoint> ReadEntryPoints(ShaderCompilationUnit unit, PreprocessResult result) => [];

        public bool LooksLikeVariantSymbol(string name) => false;

        public bool IsGeneratedInclude(string path) => false;
    }
    /// <summary>
    /// 定義だけを書き分けるヘッダの値の領域の中に、どの構成でも定義されない名前の <c>#ifdef</c> があっても、領域を補うことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TSRConvolutionNetworkPass.ush の形 (ウェーブの大きさの領域の中の <c>#ifdef PLATFORM_SPECIFIC_TENSOR_REGISTER_LAYOUT</c>)。
    /// 以前はその定義の条件を読めないとして領域を補えないものにし、<c>Q</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 定義されない名前のifdefを含むヘッダの値の領域も補う()
    {
        Dictionary<string, string> headers = new()
        {
            ["Pass.hlsl"] = "#if Q == 0\n#define LANE 1\n#elif Q == 16 || Q == 32\n#if Q == 16\n#define LANE 2\n#else\n#define LANE 4\n#endif\n#ifdef PLATFORM_SPECIFIC_LAYOUT\n#define LAYOUT PLATFORM_SPECIFIC_LAYOUT\n#endif\n#else\n#error Unknown\n#endif\n#define VT vector<float, LANE>\n",
        };

        SourceText text = SourceText.From(
            """
            #include "Pass.hlsl"
            VT Get(VT x)
            {
                return x;
            }
            RWStructuredBuffer<float> o;
            [numthreads(1, 1, 1)] void main() { o[0] = Get((VT)1).x; }
            """,
            "test.hlsl");

        ShaderCompilation compilation = ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text)],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = VariantSpace.ForValues("Q", [0, 16, 32]) }),
            ShaderSourceInfo.None,
            new SemanticsOptions
            {
                IncludeResolver = new InMemoryIncludeResolver(headers),
                IsUserInclude = _ => true,
            });

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;
        _output.WriteLine(string.Join("\n", result.BothBranchDeclines.Select(d => $"{d.Symbol} {d.Reason}")));

        Assert.Empty(compilation.SymbolVariants);
    }
}
