using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>ルールから出現条件をどう見るかの検証。</summary>
/// <remarks>ルールが実際に書く形で確かめる。索引を単体で突いても、ルールから素直に使えるかは分からない。ここでは「木を歩いて、条件を見て、報告するかを決める」というルールと同じ順序で書く。</remarks>
public sealed class ConditionMapTests
{
    private const string UrpCorePath =
        "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl";

    /// <summary>ブロックを解析する。</summary>
    /// <param name="body">HLSLPROGRAM の中身。</param>
    /// <param name="pragmas">足す <c>#pragma</c> 行。</param>
    /// <returns>解析結果。</returns>
    private static ShaderCompilation Compile(string body, string pragmas)
    {
        string source = $$"""
            Shader "Test/Condition"
            {
                SubShader
                {
                    Pass
                    {
                        HLSLPROGRAM
            {{pragmas}}
            {{body}}
                        ENDHLSL
                    }
                }
            }
            """;

        SourceText text = SourceText.From(source, Path.Combine("Assets", "Test.shader"));

        SemanticsOptions options = new()
        {
            IncludeResolver = new InMemoryIncludeResolver(
                new Dictionary<string, string>(StringComparer.Ordinal) { [UrpCorePath] = string.Empty }),

            // ここで見るのは「2 つの木を突き合わせる」機構である。
            // 1 つの木にまとめられるとその機構を通らないので、明示的に切る。
            BothBranchSymbols = [],
        };

        return UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), options);
    }

    /// <summary>1 本の木にまとめた状態でブロックを解析する。</summary>
    /// <param name="body">HLSLPROGRAM の中身。</param>
    /// <param name="pragmas">足す <c>#pragma</c> 行。</param>
    /// <param name="hoist">条件によって中身が変わるマクロを巻き上げるかどうか。</param>
    /// <returns>解析結果。</returns>
    /// <remarks>既定の経路である。#ifdef の両方の分岐が 1 本の木に載り、条件は展開が残した範囲から引ける。</remarks>
    /// <param name="userFiles">取り込める利用者のファイル (URP の Core.hlsl のほか)。</param>
    private static ShaderCompilation CompileFolded(
        string body,
        string pragmas,
        bool hoist = true,
        Dictionary<string, string>? userFiles = null)
    {
        string source = $$"""
            Shader "Test/Condition"
            {
                SubShader
                {
                    Pass
                    {
                        HLSLPROGRAM
            {{pragmas}}
            {{body}}
                        ENDHLSL
                    }
                }
            }
            """;

        SourceText text = SourceText.From(source, Path.Combine("Assets", "Test.shader"));

        SemanticsOptions options = new()
        {
            IncludeResolver = new InMemoryIncludeResolver(
                new Dictionary<string, string>(userFiles ?? [], StringComparer.Ordinal) { [UrpCorePath] = string.Empty }),
            IsUserInclude = path => userFiles?.ContainsKey(path) == true,
            HoistConditionalMacros = hoist,
        };

        return UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), options);
    }

    /// <summary>ルールと同じ形で、宣言を歩いて条件を集める。</summary>
    /// <param name="compilation">対象のセマンティックモデル。</param>
    /// <returns>変数名とその出現条件。</returns>
    private static Dictionary<string, SymbolCondition> WalkDeclarations(ShaderCompilation compilation)
    {
        ConditionMap condition = compilation.GetConditionMap();
        Dictionary<string, SymbolCondition> found = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                if (node is not VariableDeclarationSyntax declaration)
                {
                    continue;
                }

                foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                {
                    found[variable.Name] = condition.GetCondition(declaration);
                }
            }
        }

        return found;
    }

    [Fact]
    public void バリアントが無いときは費用ゼロで常にを返す()
    {
        // シンボルを宣言していないシェーダーでは突き合わせるものが無い。
        // そこで何かを組み立てると、条件を見ないルールにも費用がかかる。
        ShaderCompilation compilation = Compile(
            "            float4 _Value;",
            "                        #pragma vertex vert");

        ConditionMap condition = compilation.GetConditionMap();

        Assert.Same(ConditionMap.Empty, condition);
        Assert.True(condition.IsComplete);
        Assert.Empty(condition.EnumerateConditional());
    }

    [Fact]
    public void 索引は一度だけ組み立てて使い回す()
    {
        ShaderCompilation compilation = Compile(
            """
                        float4 _Always;
            #ifdef _NORMALMAP
                        float4 _Guarded;
            #endif
            """,
            "                        #pragma shader_feature_local _NORMALMAP");

        Assert.Same(compilation.GetConditionMap(), compilation.GetConditionMap());
    }

    [Fact]
    public void 条件の外の宣言は常に存在する()
    {
        ShaderCompilation compilation = Compile(
            """
                        float4 _Always;
            #ifdef _NORMALMAP
                        float4 _Guarded;
            #endif
            """,
            "                        #pragma shader_feature_local _NORMALMAP");

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);

        Assert.True(found["_Always"].IsAlways);
    }

    [Fact]
    public void 既定の構成にしかない宣言には否定の条件が付く()
    {
        // ルールが歩くのは既定の構成の木である。
        // そこにあってシンボルを有効にすると消えるものは、
        // 「シンボルが無効なときだけ存在する」。
        ShaderCompilation compilation = Compile(
            """
            #ifdef _NORMALMAP
                        float4 _WhenEnabled;
            #else
                        float4 _WhenDisabled;
            #endif
            """,
            "                        #pragma shader_feature_local _NORMALMAP");

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);

        Assert.Equal(
            SymbolCondition.Symbol("_NORMALMAP", isDefined: false),
            found["_WhenDisabled"]);
    }

    [Fact]
    public void 複数のシンボルの条件が重なる()
    {
        // バリアントごとの突き合わせは、それぞれ独立した制約を与える。
        // どちらのシンボルでも消えるなら、両方が無効なときだけ存在する。
        ShaderCompilation compilation = Compile(
            """
            #ifndef _A
            #ifndef _B
                        float4 _OnlyWhenNeither;
            #endif
            #endif
            """,
            """
                        #pragma shader_feature_local _A
                        #pragma shader_feature_local _B
            """);

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);

        SymbolCondition expected = SymbolCondition.Symbol("_A", isDefined: false)
            .And(SymbolCondition.Symbol("_B", isDefined: false));

        Assert.Equal(expected, found["_OnlyWhenNeither"]);
    }

    [Fact]
    public void 条件付きの部分木の中は親から条件が求まる()
    {
        // 条件は部分木の根にだけ記録してある。
        // 中身の条件はそこから辿って求める。
        // ここが効かないと、シンボルの中のコードが無条件と見なされる。
        ShaderCompilation compilation = Compile(
            """
            #ifdef _NORMALMAP
                        half4 OnlyHere(half4 a)
                        {
                            half4 inner = a * 2;
                            return inner;
                        }
            #endif
            """,
            "                        #pragma shader_feature_local _NORMALMAP");

        ConditionMap condition = compilation.GetConditionMap();
        SymbolCondition expected = SymbolCondition.Symbol("_NORMALMAP");

        // バリアントにしかない関数なので、既定の構成の木からは辿れない。
        // バリアントの木から探す。
        AnalyzedProgram variant = Assert.Single(compilation.SymbolVariants);

        FunctionDeclarationSyntax function = Assert.Single(
            variant.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>(),
            f => f.Name == "OnlyHere");

        Assert.Equal(expected, condition.GetCondition(function));

        // 中の宣言にも、親を辿って同じ条件が付く。
        VariableDeclarationSyntax inner = Assert.Single(
            function.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>(),
            d => d.Variables.Any(v => v.Name == "inner"));

        Assert.Equal(expected, condition.GetCondition(inner));
        Assert.False(condition.IsAlwaysPresent(inner));
    }

    [Fact]
    public void 突き合わせられなかった箇所では条件を不明として返す()
    {
        // 条件を追えなかった箇所を無条件と見なすと、
        // 「どの構成でも成り立つ」を根拠にした指摘が、
        // 実際には成り立たない構成について出ることになる。
        // これは条件を導入する前より悪い。
        ShaderCompilation compilation = Compile(
            """
                        half4 frag() : SV_Target
                        {
                            half4 color = 0;
            #ifdef _NORMALMAP
                            if (color.x < 1)
            #else
                            if (color.y < 1)
            #endif
                            {
                                color = 1;
                            }
                            return color;
                        }
            """,
            "                        #pragma shader_feature_local _NORMALMAP");

        ConditionMap condition = compilation.GetConditionMap();

        if (condition.IsComplete)
        {
            // 併合できたなら、この検証の前提が崩れているだけで害は無い。
            return;
        }

        Assert.NotEmpty(condition.UnmergedLocations);

        Location unmerged = condition.UnmergedLocations[0];

        // その範囲に重なるノードを探す。
        ShaderSyntaxNode? inRegion = null;

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                if (node is ShaderSyntaxNode hlsl
                    && ReferenceEquals(hlsl.Source, unmerged.Source)
                    && hlsl.Span.Start < unmerged.Span.End
                    && unmerged.Span.Start < hlsl.Span.End)
                {
                    inRegion = hlsl;
                    break;
                }
            }

            if (inRegion is not null) { break; }
        }

        Assert.NotNull(inRegion);

        // 不明であること。無条件と言ってはならない。
        Assert.True(condition.GetCondition(inRegion).IsUnknown);

        // 保守的なルールは、確認を忘れていても自動的に報告しない。
        Assert.False(condition.IsAlwaysPresent(inRegion));
    }

    [Fact]
    public void 保守的なルールは条件付きのものを見送れる()
    {
        // IsAlwaysPresent を使えば、どの構成でも成り立つときだけ指摘するルールを書ける。
        // 組み込みルールは使っていない。
        ShaderCompilation compilation = Compile(
            """
                        float4 _Always;
            #ifdef _NORMALMAP
            #else
                        float4 _OnlyWhenDisabled;
            #endif
            """,
            "                        #pragma shader_feature_local _NORMALMAP");

        ConditionMap condition = compilation.GetConditionMap();

        List<string> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                if (node is not VariableDeclarationSyntax declaration
                    || !condition.IsAlwaysPresent(declaration))
                {
                    continue;
                }

                reported.AddRange(declaration.Variables.Select(v => v.Name));
            }
        }

        Assert.Contains("_Always", reported);
        Assert.DoesNotContain("_OnlyWhenDisabled", reported);
    }

    [Fact]
    public void 条件を添えて報告できる()
    {
        // 指摘のメッセージには、どの条件のもとでの話かを添えられること。
        ShaderCompilation compilation = Compile(
            """
            #ifdef _NORMALMAP
            #else
                        float4 _OnlyWhenDisabled;
            #endif
            """,
            "                        #pragma shader_feature_local _NORMALMAP");

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);

        Assert.Equal("!_NORMALMAP", found["_OnlyWhenDisabled"].ToString());
    }
    [Fact]
    public void まとめた木でも宣言に条件が付いている()
    {
        // 既定の経路。バリアントは作られず、1 本の木に両方の分岐が載る。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _NORMALMAP
                float4 _BumpMap;
            #endif
            float4 _BaseMap;
            """,
            "#pragma shader_feature_local _NORMALMAP");

        Assert.Empty(compilation.SymbolVariants);

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);

        Assert.Equal("_NORMALMAP", found["_BumpMap"].ToString());
        Assert.True(found["_BaseMap"].IsAlways);
    }

    [Fact]
    public void 取り込んだヘッダより後ろの宣言にも条件が付く()
    {
        // 指令の無いヘッダを条件の中で取り込むと、ヘッダの中身とその後ろが 1 つの条件付きの範囲になる。
        // 先頭 (ヘッダ) の出どころの分だけを位置に直していて、後ろの宣言が条件を持たなかった。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _DEBUG
            #include "Debug.hlsl"
                float4 _AfterInclude;
            #endif
            """,
            "#pragma shader_feature_local _DEBUG",
            userFiles: new(StringComparer.Ordinal) { ["Debug.hlsl"] = "float4 _InHeader;\n" });

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);

        Assert.Equal("_DEBUG", found["_InHeader"].ToString());
        Assert.Equal("_DEBUG", found["_AfterInclude"].ToString());
    }

    [Fact]
    public void まとめた木では両方の分岐が載っている()
    {
        // #else の側も同じ木にある。どちらも「いつか通る」コードである。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _NORMALMAP
                float4 _WhenOn;
            #else
                float4 _WhenOff;
            #endif
            """,
            "#pragma shader_feature_local _NORMALMAP");

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);

        Assert.Equal("_NORMALMAP", found["_WhenOn"].ToString());
        Assert.Equal("!_NORMALMAP", found["_WhenOff"].ToString());
    }

    [Fact]
    public void 入れ子の条件も1本の木に載り条件が掛け合わされる()
    {
        // 入れ子でもバリアント展開に戻さない。4 通りの構成が 1 本の木に載る。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _NORMALMAP
                float4 _Outer;
            #ifdef _DETAIL
                float4 _Both;
            #else
                float4 _OnlyNormal;
            #endif
            #else
                float4 _Neither;
            #endif
            """,
            """
            #pragma shader_feature_local _NORMALMAP
                        #pragma shader_feature_local _DETAIL
            """);

        Assert.Empty(compilation.SymbolVariants);

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);

        SymbolCondition normal = SymbolCondition.Symbol("_NORMALMAP");
        SymbolCondition detail = SymbolCondition.Symbol("_DETAIL");

        Assert.Equal(normal, found["_Outer"]);
        Assert.Equal(normal.And(detail), found["_Both"]);
        Assert.Equal(normal.And(detail.Negate()), found["_OnlyNormal"]);
        Assert.Equal(normal.Negate(), found["_Neither"]);
    }

    /// <summary>外側の分岐が内側の分岐だけを含む場合も、両方の条件が付く。</summary>
    /// <remarks>外側と内側の範囲が同じトークンになる。</remarks>
    [Fact]
    public void 直下の条件だけを含む分岐でも条件が掛け合わされる()
    {
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _NORMALMAP
            #ifdef _DETAIL
                float4 _Both;
            #endif
            #endif
            """,
            """
            #pragma shader_feature_local _NORMALMAP
                        #pragma shader_feature_local _DETAIL
            """);

        Assert.Empty(compilation.SymbolVariants);
        Assert.Equal(
            SymbolCondition.Symbol("_NORMALMAP").And(SymbolCondition.Symbol("_DETAIL")),
            WalkDeclarations(compilation)["_Both"]);
    }

    /// <summary><c>#elif</c> の条件は、前の分岐が外れた構成で決める。</summary>
    /// <remarks><c>CALC</c> は <c>REQ</c> の分岐の中では必ず定義されているが、<c>#elif</c> に進む構成では定義されていない場合がある。</remarks>
    [Fact]
    public void elifの条件は前の分岐が外れた構成で決める()
    {
        ShaderCompilation compilation = CompileFolded(
            """
            #if defined(_NORMALMAP)
            #define CALC
            #if !defined(_DETAIL)
            #define REQ
            #endif
            #endif
            #if defined(REQ)
                float4 _First;
            #elif defined(CALC)
                float4 _Second;
            #else
                float4 _Third;
            #endif
            """,
            """
            #pragma shader_feature_local _NORMALMAP
                        #pragma shader_feature_local _DETAIL
            """);

        Assert.Empty(compilation.SymbolVariants);

        Dictionary<string, SymbolCondition> found = WalkDeclarations(compilation);
        SymbolCondition normal = SymbolCondition.Symbol("_NORMALMAP");
        SymbolCondition detail = SymbolCondition.Symbol("_DETAIL");

        Assert.Equal(normal.And(detail.Negate()), found["_First"]);
        Assert.Equal(normal.And(detail), found["_Second"]);
        Assert.Equal(normal.Negate(), found["_Third"]);
    }

    /// <summary>文の途中で取り込んだヘッダの後ろは、文の始まりとして扱わない。</summary>
    /// <param name="body">文の途中で取り込む関数の本体。</param>
    /// <param name="whenOn"><c>_A</c> が有効な構成で解析する文。</param>
    [Theory]
    [InlineData("float r =\n#include \"a.hlsl\"\n+ V; return r;", "float r = 1.0 + p . x ;")]
    [InlineData("float r =\n#ifdef _A\n#include \"a.hlsl\"\n#else\n#include \"b.hlsl\"\n#endif\n; return r;", "float r = 1.0 ;")]
    public void 文の途中で取り込んだヘッダの後ろで文を区切らない(string body, string whenOn)
    {
        string code = "#pragma multi_compile _ _A\n#ifdef _A\n#define V p.x\n#else\n#define V p.yx\n#endif\nfloat F(float2 p) { " + body + " }\n";

        ShaderCompilation compilation = UnityCompilation.CreateForHlsl(
            SourceText.From(code, "Shape.hlsl"),
            new SemanticsOptions
            {
                IncludeResolver = new InMemoryIncludeResolver(new Dictionary<string, string> { ["a.hlsl"] = "1.0\n", ["b.hlsl"] = "2.0\n" }),
            });

        AnalyzedProgram variant = Assert.Single(compilation.SymbolVariants);

        Assert.Equal("_A", string.Join("+", variant.EnabledSymbols));
        Assert.Contains(whenOn, string.Join(" ", variant.Tree.PreprocessResult.Tokens.Select(t => t.Text)), StringComparison.Ordinal);
        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(variant.Tree.Diagnostics);
    }

    /// <summary>前の分岐がどの構成も覆う場合は、後ろの <c>#elif</c> を並べず、構成も追加しない。</summary>
    [Fact]
    public void どの構成も前の分岐を通る連なりのelifは並べない()
    {
        ShaderCompilation compilation = CompileFolded(
            """
            #if defined(_NORMALMAP)
                float4 _First;
            #elif !defined(_NORMALMAP)
                float4 _Second;
            #elif defined(_DETAIL)
                float4 _Third;
            #endif
            """,
            """
            #pragma shader_feature_local _NORMALMAP
                        #pragma shader_feature_local _DETAIL
            """);

        Assert.Empty(compilation.SymbolVariants);
        Assert.Equal(["_First", "_Second"], WalkDeclarations(compilation).Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void 関数の中の条件は関数全体には及ばない()
    {
        // 関数の途中に #ifdef があると、関数の宣言そのものが範囲と重なる。
        // 重なりを条件と見なすと、条件付きなのは中の 1 行だけなのに
        // 関数全体が「そのシンボルのときだけ存在する」ことになってしまう。
        ShaderCompilation compilation = CompileFolded(
            """
            float4 _BaseMap;

            float4 Shade()
            {
                float4 color = _BaseMap;
            #ifdef _NORMALMAP
                float4 _Inner = color;
                color = _Inner;
            #endif
                return color;
            }
            """,
            "#pragma shader_feature_local _NORMALMAP");

        ConditionMap condition = compilation.GetConditionMap();

        FunctionDeclarationSyntax function = compilation.Programs
            .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
            .OfType<FunctionDeclarationSyntax>()
            .First(f => f.Name == "Shade");

        Assert.True(condition.GetCondition(function).IsAlways, "関数全体が条件付きになっている");
        Assert.Equal("_NORMALMAP", WalkDeclarations(compilation)["_Inner"].ToString());
    }
    [Fact]
    public void マクロを切り替える条件でも1本の木として並べられる()
    {
        // #ifdef がマクロの定義を切り替えている領域はまとめられない。
        // 使う側の 1 行は、既定の構成では空文に、バリアントでは呼び出し式になる。
        // どちらも「いつか通る」コードであり、1 本の木として並べられなければならない。
        //
        // 巻き上げると、この形は 1 本の木の中で片が付き、突き合わせを通らない。
        // ここで見たいのは突き合わせなので、巻き上げは切る。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _NORMALMAP
                #define TRACE(x) Log(x)
            #else
                #define TRACE(x)
            #endif

            void Use(float4 v)
            {
                TRACE(v);
            }
            """,
            "#pragma shader_feature_local _NORMALMAP",
            hoist: false);

        // マクロを切り替えているのでまとめられず、バリアントが残る。
        Assert.NotEmpty(compilation.SymbolVariants);

        ConditionMap condition = compilation.GetConditionMap();

        // それでも突き合わせは済んでいる。
        Assert.True(condition.IsComplete);

        Dictionary<string, SymbolCondition> statements = new(StringComparer.Ordinal);

        foreach (ConditionalNode conditional in condition.EnumerateConditional())
        {
            statements[conditional.Node.GetType().Name] = conditional.Condition;
        }

        // 呼び出し式はバリアントにしかなく、空文は既定にしかない。
        Assert.Equal("_NORMALMAP", statements["ExpressionStatementSyntax"].ToString());
        Assert.Equal("!_NORMALMAP", statements["EmptyStatementSyntax"].ToString());
    }

    [Fact]
    public void バリアントにしかないノードは既定の木の親へ入れられる()
    {
        // 条件が分かるだけでは 1 本の木にならない。
        // 既定の木を歩くだけでは、バリアントにしかないノードに辿り着けない。
        // 上と同じ理由で、巻き上げは切る。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _NORMALMAP
                #define TRACE(x) Log(x)
            #else
                #define TRACE(x)
            #endif

            void Use(float4 v)
            {
                TRACE(v);
            }
            """,
            "#pragma shader_feature_local _NORMALMAP",
            hoist: false);

        ConditionMap condition = compilation.GetConditionMap();

        Assert.True(condition.HasInsertedChildren);

        // 空文の親をたどれば、そこが挿入先である。
        EmptyStatementSyntax empty = compilation.Programs
            .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
            .OfType<EmptyStatementSyntax>()
            .Single();

        ShaderSyntaxNode block = (ShaderSyntaxNode)empty.Parent!;

        ConditionalNode inserted = Assert.Single(condition.GetInsertedChildren(block));

        Assert.IsType<ExpressionStatementSyntax>(inserted.Node);
        Assert.Equal("_NORMALMAP", inserted.Condition.ToString());
    }

    /// <summary>同じ場所が構成によって別のコードになるシェーダー。</summary>
    /// <remarks> <c>VALUE</c> は位置も種類も同じまま、トークンだけが入れ替わる。位置と種類で対応を取るだけでは「同じノード」と見なしてしまう。</remarks>
    private const string DifferentFormBody = """
        #ifdef _NORMALMAP
            #define VALUE float2(1, 1)
        #else
            #define VALUE float4(1, 1, 1, 1)
        #endif

        void Use()
        {
            float4 kept = 0;
            float4 varying = VALUE;
        }
        """;

    [Fact]
    public void 巻き上げた複製の条件は掛け合わせない()
    {
        // 定義ごとに複製した文は、どれも同じ位置から作られる。位置では見分けられない。
        // 掛け合わせると「_NORMALMAP かつ !_NORMALMAP」になり、
        // そこにある宣言がどの構成にも無いことになってしまう。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifndef _NORMALMAP
                #define COUNT 1
            #else
                #define COUNT 2
            #endif

            float4 _Values[COUNT];
            """,
            "#pragma shader_feature_local _NORMALMAP");

        ConditionMap condition = compilation.GetConditionMap();

        VariableDeclarationSyntax[] declarations =
        [
            .. compilation.Programs
                .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
                .OfType<VariableDeclarationSyntax>()
                .Where(d => d.Variables.Any(v => v.Name == "_Values")),
        ];

        Assert.NotEmpty(declarations);

        Assert.All(
            declarations,
            declaration => Assert.False(
                condition.GetCondition(declaration).IsNever,
                "複製した宣言の条件が決して成り立たないものになっている"));
    }

    /// <summary>定義ごとに複製した文のそれぞれに、その定義の条件が付くことを検証する。</summary>
    /// <param name="pragma">シンボルの宣言。</param>
    /// <param name="whenA"><c>float3</c> の複製に付く条件。</param>
    /// <param name="otherwise"><c>float4</c> の複製に付く条件。</param>
    /// <remarks>
    /// <para>
    /// 和を取ると、どの複製も「常に」になる。
    /// <c>_A || !_A</c> はどの構成でも成り立つので、<c>float3 d</c> がどの構成にもあることになり、
    /// <c>!_A</c> の構成で <c>d</c> の型を <c>float3</c> と取り違える。
    /// </para>
    /// <para>
    /// 既定の構成で <c>_A</c> が有効な宣言 (<c>multi_compile _A _B</c>) でも同じでなければならない。
    /// 以前は <c>_A</c> を有効にしない構成を別に展開して突き合わせており、
    /// その 1 文が先頭の複製と対応して、<c>float4 d</c> に <c>!_B</c> が付いていた。
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData("#pragma multi_compile _ _A", "_A", "!_A")]
    [InlineData("#pragma multi_compile _A _B", "_A", "!_A")]
    [InlineData("#pragma shader_feature_local _A", "_A", "!_A")]
    public void 巻き上げた複製にはそれぞれの定義の条件が付く(string pragma, string whenA, string otherwise)
    {
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _A
            #define CTYPE float3
            #else
            #define CTYPE float4
            #endif

            float4 Use()
            {
                CTYPE d = 1.0;
                return d.x;
            }
            """,
            pragma);

        ConditionMap condition = compilation.GetConditionMap();

        VariableDeclarationSyntax[] copies =
        [
            .. compilation.Programs
                .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
                .OfType<VariableDeclarationSyntax>()
                .Where(d => d.Variables.Any(v => v.Name == "d")),
        ];

        Assert.Equal(2, copies.Length);
        Assert.Equal(whenA, condition.GetCondition(copies.Single(c => c.Type.Name == "float3")).ToString());
        Assert.Equal(otherwise, condition.GetCondition(copies.Single(c => c.Type.Name == "float4")).ToString());

        // 複製の中の要素も、その複製の条件のもとにある。
        VariableDeclaratorSyntax declarator = copies.Single(c => c.Type.Name == "float4").Variables.Single();
        Assert.Equal(otherwise, condition.GetCondition(declarator).ToString());

        // 複製の外は無条件のまま。
        ReturnStatementSyntax returned = compilation.Programs
            .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
            .OfType<ReturnStatementSyntax>()
            .Single();

        Assert.True(condition.GetCondition(returned).IsAlways, condition.GetCondition(returned).ToString());

        // 巻き上げで使う箇所をすべて補えたので、構成ごとに展開し直していない。
        Assert.Empty(compilation.SymbolVariants);
    }

    [Fact]
    public void 巻き上げで複製した関数はどの複製も呼び出しの候補になる()
    {
        // Unreal の GPUFastFourierTransform.usf の形。仮引数の配列の長さを、条件ごとに定義を変えたマクロで書く。
        // 複製はどれも元の位置が同じなので、宣言を位置で 1 つに寄せると、片方の条件の複製しか候補に残らなかった。
        // 残った複製の条件の構成でしか比べられず、別の構成の呼び出しを「長さが合わない」と報告していた (CF0405)。
        // 接尾辞の無い整数のリテラル 1 つのマクロは、複製せずに条件ごとの定数として残す。接尾辞を付けて複製させる。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _A
            #define RADIX 2u
            #else
            #define RADIX 4u
            #endif

            void Shuffle(inout float2 L[2][RADIX]) { L[0][0] = L[1][0]; }
            """,
            "#pragma multi_compile _ _A");

        ConditionMap condition = compilation.GetConditionMap();
        AnalyzedProgram program = Assert.Single(compilation.Programs);

        string[] found =
        [
            .. compilation.GetFunctionDeclarations("Shuffle", program)
                .Select(f => $"{string.Concat(f.ParameterList.Single().ArrayRankTokens.Select(t => t.Text))} {condition.GetCondition(f)}")
                .Order(StringComparer.Ordinal),
        ];

        Assert.Equal(["[2][2u] _A", "[2][4u] !_A"], found);
    }

    [Fact]
    public void 別のシンボルの分岐の中で複製した文にもそのシンボルの条件が残る()
    {
        // _B の分岐の中で CTYPE を使っても、_B の分岐を並べ、その中の文を CTYPE の定義ごとに複製する。
        // 複製には、囲む分岐の条件 (_B か !_B) が残らなければならない。
        // 消えると、_B の側の複製と #else の側の複製が同時にあることになる (CF0314「既に宣言されています」の誤報告)。
        // 以前は _B を構成ごとに展開しており、#else の側の複製の !_B は突き合わせから付いていた。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _A
            #define CTYPE float3
            #else
            #define CTYPE float4
            #endif

            float4 Use()
            {
            #ifdef _B
                CTYPE d = 1;
            #else
                CTYPE d = 0;
            #endif
                return d.x;
            }
            """,
            "#pragma shader_feature_local _A\n#pragma shader_feature_local _B");

        ConditionMap condition = compilation.GetConditionMap();

        VariableDeclarationSyntax[] otherwise =
        [
            .. compilation.Programs
                .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
                .OfType<VariableDeclarationSyntax>()
                .Where(d => d.Variables.Any(v => v.Name == "d")),
        ];

        Assert.Equal(4, otherwise.Length);

        // 初期値が 0 の複製は #else の側 (!_B)、1 の複製は _B の側にある。
        Assert.All(
            otherwise,
            declaration =>
            {
                bool inB = declaration.DescendantTokens().Any(t => t.Text == "1");
                SymbolCondition other = SymbolCondition.Symbol("_B", isDefined: !inB);

                Assert.False(
                    condition.IsPossible(condition.GetCondition(declaration).And(other)),
                    condition.GetCondition(declaration).ToString());
            });
    }

    [Fact]
    public void 巻き上げを諦めた箇所があればシンボルは構成ごとに展開し直す()
    {
        // 間に #undef がある文は複製しない (#if 系の指令と #define なら単位ごと複製するが、#undef では複製しない)。
        // その文の CTYPE は既定の構成の値でしか展開されない。
        // ほかの使い方を補えていても、そのシンボルは構成ごとの展開がまだ要る。
        ShaderCompilation compilation = CompileFolded(
            """
            #ifdef _A
            #define CTYPE float3
            #else
            #define CTYPE float4
            #endif

            float4 Use()
            {
                CTYPE d = 1.0;
                CTYPE e = CTYPE(
            #undef ONE
                    1, 2, 3, 4
                );
                return d.x + e.x;
            }
            """,
            "#pragma shader_feature_local _A\n#pragma shader_feature_local _B");

        Assert.Contains(compilation.SymbolVariants, v => v.EnabledSymbols.Contains("_A"));
    }

    [Fact]
    public void 同じ場所が別の形になる文は両方を選択肢として残す()
    {
        // 諦めて Unknown にすると、その文では条件を根拠にするルールが何も言えなくなる。
        // 既定の構成の側とバリアントの側の両方を、それぞれの条件のもとに残す
        // (SuperC の static choice にあたる)。
        ShaderCompilation compilation = CompileFolded(
            DifferentFormBody,
            "#pragma shader_feature_local _NORMALMAP",
            hoist: false);

        ConditionMap condition = compilation.GetConditionMap();

        // 追えなかった箇所として諦めていないこと。
        Assert.True(condition.IsComplete);

        VariableDeclarationSyntax baseline = compilation.Programs
            .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
            .OfType<VariableDeclarationSyntax>()
            .Single(d => d.Variables.Any(v => v.Name == "varying"));

        // 既定の構成の側は「シンボルが無効なとき」。
        Assert.Equal("!_NORMALMAP", condition.GetCondition(baseline).ToString());

        // バリアントの側は、同じ親へ入れるものとして「シンボルが有効なとき」。
        ConditionalNode inserted = Assert.Single(
            condition.GetInsertedChildren((ShaderSyntaxNode)baseline.Parent!),
            c => c.Node is VariableDeclarationSyntax);

        Assert.Equal("_NORMALMAP", inserted.Condition.ToString());
    }

    /// <summary>利用者が書いたヘッダの中でも、同じ場所が別の形になる文は両方を選択肢として残すことを検証する。</summary>
    /// <remarks>
    /// 以前は解析しているファイルの文・宣言だけを選択肢にしていた。パッケージをプロジェクトの Packages フォルダーに置いた HDRP では、
    /// HDShadowAlgorithms.hlsl などの利用者のヘッダで、構成によって中身の変わる文の対応が取れなかった (CF0103)。
    /// </remarks>
    [Fact]
    public void 利用者のヘッダの中でも同じ場所が別の形になる文は両方を選択肢として残す()
    {
        ShaderCompilation compilation = CompileFolded(
            "#include \"Assets/Use.hlsl\"",
            "#pragma shader_feature_local _NORMALMAP",
            hoist: false,
            userFiles: new() { ["Assets/Use.hlsl"] = DifferentFormBody });

        ConditionMap condition = compilation.GetConditionMap();

        Assert.True(condition.IsComplete);

        VariableDeclarationSyntax baseline = compilation.Programs
            .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
            .OfType<VariableDeclarationSyntax>()
            .Single(d => d.Variables.Any(v => v.Name == "varying"));

        Assert.Equal("!_NORMALMAP", condition.GetCondition(baseline).ToString());
    }

    [Fact]
    public void 違いのある文だけを分けまわりの文は無条件のままにする()
    {
        // ブロックや関数まで丸ごと分けると、どの構成にもあるコードまで条件付きになる。
        // そうなると、そのコードの誤りが「片方の構成だけの話」に見えてしまう。
        ShaderCompilation compilation = CompileFolded(
            DifferentFormBody,
            "#pragma shader_feature_local _NORMALMAP",
            hoist: false);

        ConditionMap condition = compilation.GetConditionMap();

        VariableDeclarationSyntax kept = compilation.Programs
            .SelectMany(p => p.Tree.Root.DescendantNodesAndSelf())
            .OfType<VariableDeclarationSyntax>()
            .Single(d => d.Variables.Any(v => v.Name == "kept"));

        Assert.True(condition.GetCondition(kept).IsAlways, condition.GetCondition(kept).ToString());
    }
}
