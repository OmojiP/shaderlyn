using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Cli;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>
/// <c>#if</c> の書き方ごとに、両方の分岐を 1 本の木に並べるか、構成ごとに展開し直す (バリアント) かを検証する。
/// </summary>
/// <remarks>
/// <para>
/// <b>並べられる形でバリアントを作ると、解析が遅くなるうえに上限 (<c>CF0102</c>) に早く届く。</b>
/// 並べられない形で並べると、別の構成の中身で型を求めて誤検出になる。
/// どちらに倒れたかは指摘の数には現れにくいので、形ごとに作った構成を直接確かめる。
/// </para>
/// <para>
/// 期待値の「バリアント」は、有効にしたシンボルを <c>+</c> でつなぎ、構成を <c> / </c> で区切ったものである。
/// </para>
/// </remarks>
public sealed class VariantShapeTests
{
    /// <summary>コードを解析する。</summary>
    /// <param name="code">解析するコード。</param>
    /// <param name="headers">取り込むヘッダ。パスから中身への対応。</param>
    /// <returns>解析結果。</returns>
    private static ShaderCompilation Compile(string code, params (string Path, string Content)[] headers)
    {
        SemanticsOptions options = new()
        {
            IncludeResolver = new InMemoryIncludeResolver(headers.ToDictionary(h => h.Path, h => h.Content)),
        };

        return UnityCompilation.CreateForHlsl(SourceText.From(code, "Shape.hlsl"), options);
    }

    /// <summary>取り込むヘッダを利用者が書いたヘッダとしてコードを解析する。</summary>
    /// <param name="code">解析するコード。</param>
    /// <param name="headers">取り込むヘッダ。パスから中身への対応。</param>
    /// <returns>解析結果。</returns>
    /// <remarks>
    /// Unity のプロジェクトの Packages フォルダーに置いたパッケージのヘッダと、Unreal のエンジンのヘッダは、利用者のファイルとして扱う。
    /// </remarks>
    private static ShaderCompilation CompileWithUserHeaders(string code, params (string Path, string Content)[] headers)
    {
        SemanticsOptions options = new()
        {
            IncludeResolver = new InMemoryIncludeResolver(headers.ToDictionary(h => h.Path, h => h.Content)),
            IsUserInclude = _ => true,
        };

        return UnityCompilation.CreateForHlsl(SourceText.From(code, "Shape.hlsl"), options);
    }

    /// <summary>条件の巻き上げを切ってコードを解析する。</summary>
    /// <param name="code">解析するコード。</param>
    /// <param name="options">ほかに変える設定。</param>
    /// <returns>解析結果。</returns>
    /// <remarks>
    /// <b>構成ごとの展開 (方法 B) の仕組みそのものを確かめるテストが使う。</b>
    /// 文の途中で分かれる <c>#if</c> は、巻き上げると分岐ごとに文を複製して並べ (方法 A)、構成を作らない。
    /// まとめた構成や、並べなかった分岐の数え方を確かめるには、その形を方法 B に残す必要がある。
    /// </remarks>
    private static ShaderCompilation CompileWithoutHoisting(string code, SemanticsOptions? options = null)
        => UnityCompilation.CreateForHlsl(
            SourceText.From(code, "Shape.hlsl"),
            (options ?? new SemanticsOptions()) with { HoistConditionalMacros = false });

    /// <summary>作った構成を、期待値と同じ書き方にする。</summary>
    /// <param name="compilation">解析結果。</param>
    /// <returns>構成を並べた文字列。</returns>
    /// <remarks>まとめて有効にした構成は <c>{_A,_B}</c> と書く。論理積の組 (<c>_A+_B</c>) とは意味が違う。</remarks>
    private static string DescribeVariants(ShaderCompilation compilation)
        => string.Join(" / ", compilation.SymbolVariants.Select(v => v.IsPacked
            ? "{" + string.Join(",", v.EnabledSymbols) + "}"
            : string.Join("+", v.EnabledSymbols)));

    /// <summary>どれかの木にある、その名前の関数の仮引数の数を集める。</summary>
    /// <param name="compilation">解析結果。</param>
    /// <param name="name">関数の名前。</param>
    /// <returns>仮引数の数。</returns>
    private static HashSet<int> ParameterCounts(ShaderCompilation compilation, string name)
        => [
            .. compilation.Programs.Concat(compilation.SymbolVariants)
                .SelectMany(p => p.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>())
                .Where(f => f.Name == name)
                .Select(f => f.ParameterList.Count()),
        ];

    /// <summary>名前のトークンを含む宣言の、既定の木での出現条件を求める。</summary>
    /// <param name="compilation">解析結果。</param>
    /// <param name="name">宣言の名前。</param>
    /// <returns>出現条件。</returns>
    private static SymbolCondition ConditionOfDeclaration(ShaderCompilation compilation, string name)
    {
        VariableDeclarationSyntax declaration = compilation.Programs[0].Tree.Root
            .DescendantNodesAndSelf()
            .OfType<VariableDeclarationSyntax>()
            .First(d => d.Variables.Any(v => v.Name == name));

        return compilation.GetConditionMap().GetCondition(declaration);
    }

    /// <summary>並べられる形と、並べられない形。</summary>
    /// <returns>コードと、作るはずの構成。</returns>
    public static TheoryData<string, string, string> Shapes() => new()
    {
        {
            "01 文の単位で閉じている",
            "#pragma multi_compile _ _A\nfloat F() {\n#ifdef _A\n    return 1;\n#else\n    return 2;\n#endif\n}",
            ""
        },
        {
            // 分岐ごとに文を複製して並べる (float m = 1; と float m = 2;)。構成は作らない。
            "02 文の途中で分かれる",
            "#pragma multi_compile _ _A\nfloat F() {\n    float m\n#ifdef _A\n        = 1\n#else\n        = 2\n#endif\n        ;\n    return m;\n}",
            ""
        },
        {
            // if の頭の #if を if の文の外へ巻き上げ、条件ごとに文を並べる。
            "03 if の頭だけを分ける",
            "#pragma multi_compile _ _A\nfloat F(float y, float b, float d) {\n#ifdef _A\n    if (y < b)\n#else\n    y = d - y;\n    if (y < d)\n#endif\n    { return 1; }\n    return 0;\n}",
            ""
        },
        {
            // 使う文を定義ごとに複製すれば (条件の巻き上げ)、どの構成の展開も 1 本の木に載る。
            "04 構成で中身が変わるマクロを文で使用する",
            "#pragma multi_compile _ _A\n#ifdef _A\n#define CTYPE float3\n#else\n#define CTYPE float4\n#endif\nfloat F() { CTYPE color = 1; return color.x; }",
            ""
        },
        {
            "05 構成で中身が変わるマクロを式で使用する",
            "#pragma multi_compile _ _A\n#ifdef _A\n#define SCALE(x) (x * 2)\n#else\n#define SCALE(x) (x)\n#endif\nfloat F(float v) { return SCALE(v) + SCALE(v * 3); }",
            ""
        },
        {
            "06 構成で中身が変わるマクロを関数の頭で使用する",
            "#pragma multi_compile _ _A\n#ifdef _A\n#define EXTRA_PARAM , float extra\n#else\n#define EXTRA_PARAM\n#endif\nfloat F(float v EXTRA_PARAM) { return v; }",
            ""
        },
        {
            // 別のマクロの本体を通して使っていても、その位置で CTYPE の定義ごとに複製する。
            "15 構成で中身が変わるマクロを別のマクロの中で使用する",
            "#pragma multi_compile _ _A\n#ifdef _A\n#define CTYPE float3\n#else\n#define CTYPE float4\n#endif\n#define COLOR_TYPE CTYPE\nfloat F() { COLOR_TYPE color = 1; return color.x; }",
            ""
        },
        {
            // 別のマクロが、条件で中身が変わるマクロを 2 つ参照している。最初のものをきっかけに、定義の組み合わせごとに複製する。
            "37 別のマクロを通して条件で中身が変わるマクロを 2 つ使用する",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define CTYPE float3\n#else\n#define CTYPE float4\n#endif\n#ifdef _B\n#define SCALE 2\n#else\n#define SCALE 1\n#endif\n#define MAKE CTYPE(SCALE)\nfloat F() { float4 c = MAKE; return c.x; }",
            ""
        },
        {
            // 定義のほかにコードもある分岐も並べる。マクロを使う文は定義ごとに複製する (04 と同じ)。
            "16 マクロを定義する分岐にコードもある",
            "#pragma multi_compile _ _A\n#ifdef _A\n#define CTYPE float3\nfloat G() { return 1; }\n#else\n#define CTYPE float4\n#endif\nfloat F() { CTYPE color = 1; return color.x; }",
            ""
        },
        {
            // 16 の書き換え。定義とコードを別の #ifdef に分ける。
            "17 マクロの定義とコードを別の分岐に書く",
            "#pragma multi_compile _ _A\n#ifdef _A\n#define CTYPE float3\n#else\n#define CTYPE float4\n#endif\n#ifdef _A\nfloat G() { return 1; }\n#endif\nfloat F() { CTYPE color = 1; return color.x; }",
            ""
        },
        {
            // 02 の書き換え。
            "18 文ごと分ける",
            "#pragma multi_compile _ _A\nfloat F() {\n#ifdef _A\n    float m = 1;\n#else\n    float m = 2;\n#endif\n    return m;\n}",
            ""
        },
        {
            // 仮引数の #if を関数の外へ巻き上げ、条件ごとに関数を並べる。
            "19 仮引数を条件で足す",
            "#pragma multi_compile _ _A\nfloat Helper(float a\n#ifdef _A\n    , float b\n#endif\n    ) { return a; }",
            ""
        },
        {
            // 19 の書き換え。
            "20 関数ごと分ける",
            "#pragma multi_compile _ _A\n#ifdef _A\nfloat Helper(float a, float b) { return a; }\n#else\nfloat Helper(float a) { return a; }\n#endif",
            ""
        },
        {
            // _B の分岐を並べ、その中の return V; を V の定義ごとに複製する (並べた分岐の中の巻き上げ)。
            // 以前は、_B の分岐の中の V が _A の値でしか展開されないので、_B の構成を作っていた。
            "21 構成で変わるマクロを別のシンボルの分岐の中で使用する",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define V 1\n#else\n#define V 2\n#endif\nfloat F() {\n#ifdef _B\n    return V;\n#else\n    return 0;\n#endif\n}",
            ""
        },
        {
            // 21 の書き換え。マクロを使う文を分岐の外へ出す。
            "22 構成で変わるマクロを分岐の外で使用する",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define V 1\n#else\n#define V 2\n#endif\nfloat F() {\n    float v = V;\n#ifdef _B\n    return v;\n#else\n    return 0;\n#endif\n}",
            ""
        },
        {
            // #elif の分岐の定義も、それまでの分岐がすべて偽という条件付きで覚えている。04 と同じく使う文を定義ごとに複製する。
            "23 #elif で定義を書き分ける",
            "#pragma multi_compile _ _A _B\n#if defined(_A)\n#define CTYPE float3\n#elif defined(_B)\n#define CTYPE float2\n#else\n#define CTYPE float4\n#endif\nfloat F() { CTYPE d = 1; return d.x; }",
            ""
        },
        {
            // #undef は、それまでの定義の条件を縮める (常に → !_A)。04 と同じく使う文を定義ごとに複製する。
            "24 #undef してから定義し直す",
            "#pragma multi_compile _ _A\n#define CTYPE float4\n#ifdef _A\n#undef CTYPE\n#define CTYPE float3\n#endif\nfloat F() { CTYPE d = 1; return d.x; }",
            ""
        },
        {
            // 入れ子の #if の定義も、外側と掛け合わせた条件で覚えている。
            "24b 入れ子の #if で定義を書き分ける",
            "#pragma multi_compile _ _A _B\n#ifdef _A\n#define CTYPE float3\n#else\n#ifdef _B\n#define CTYPE float2\n#else\n#define CTYPE float4\n#endif\n#endif\nfloat F() { CTYPE d = 1; return d.x; }",
            ""
        },
        {
            // 外側が文の途中で分かれていると、内側を並べても外側の分岐が片方しか木に載らない。
            "25 並べられない #if の中の #if",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\nfloat F() {\n    float m\n#ifdef _A\n        = 1;\n#ifdef _B\n    m = 3;\n#endif\n    float k\n#else\n        = 2;\n    float k\n#endif\n        = 0;\n    return m + k;\n}",
            "_A / _B / _A+_B"
        },
        {
            // 25 の書き換え。外側を文ごとに分ける。
            "26 文ごとに分けた #if の中の #if",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\nfloat F() {\n#ifdef _A\n    float m = 1;\n#ifdef _B\n    m = 3;\n#endif\n#else\n    float m = 2;\n#endif\n    return m;\n}",
            ""
        },
        {
            // #elif の分岐も、それまでの否定を掛け合わせた条件で複製する。
            "27 並べられない #if に続く #elif",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\nfloat F() {\n    float m\n#ifdef _A\n        = 1\n#elif defined(_B)\n        = 2\n#else\n        = 3\n#endif\n        ;\n    return m;\n}",
            ""
        },
        {
            "28 文ごとに分けた #elif",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\nfloat F() {\n#ifdef _A\n    float m = 1;\n#elif defined(_B)\n    float m = 2;\n#else\n    float m = 3;\n#endif\n    return m;\n}",
            ""
        },
        {
            // 初期化の波括弧は単位の中で閉じるので、宣言の文ごと複製する。
            "29 初期化の要素を条件で足す",
            "#pragma multi_compile _ _A\nfloat4 F() {\n    float4 c = { 1, 2, 3\n#ifdef _A\n        , 4\n#endif\n    };\n    return c;\n}",
            ""
        },
        {
            // 29 の書き換え。
            "30 初期化の文ごと分ける",
            "#pragma multi_compile _ _A\nfloat4 F() {\n#ifdef _A\n    float4 c = { 1, 2, 3, 4 };\n#else\n    float4 c = { 1, 2, 3, 0 };\n#endif\n    return c;\n}",
            ""
        },
        {
            // 定義の組み合わせ (_A と _B で 4 通り) ごとに複製する。04 と同じく構成は作らない。
            "31 条件で中身が変わるマクロを 1 つの文で 2 つ使用する",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define CTYPE float3\n#else\n#define CTYPE float4\n#endif\n#ifdef _B\n#define VTYPE float2\n#else\n#define VTYPE float\n#endif\nfloat F() { CTYPE f = VTYPE(1); return f.x; }",
            ""
        },
        {
            // 31 の書き換え。文を分ければ、続けて書いた文もそれぞれ複製する。
            "32 条件で中身が変わるマクロを文ごとに分けて使用する",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define CTYPE float3\n#else\n#define CTYPE float4\n#endif\n#ifdef _B\n#define VTYPE float2\n#else\n#define VTYPE float\n#endif\nfloat F() { CTYPE d = 1; VTYPE e = 1; return d.x + e.x; }",
            ""
        },
        {
            // 文の途中に #if があるので、文を指令ごと CTYPE の定義の数だけ複製する (単位ごとの複製)。
            // #ifdef _B の領域は、複製ごとに文を複製して並べる。
            "34 条件で中身が変わるマクロを使用する文の中に #if がある",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define CTYPE float3\n#else\n#define CTYPE float4\n#endif\nfloat F() {\n    CTYPE d = CTYPE(\n#ifdef _B\n        1, 2, 3, 4\n#else\n        0, 0, 0, 0\n#endif\n    );\n    return d.x;\n}",
            ""
        },
        {
            // 34 の書き換え。#if で分ける部分を、マクロを使わない文にする。
            "35 #if で分ける部分をマクロを使用しない文にする",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define CTYPE float3\n#else\n#define CTYPE float4\n#endif\nfloat F() {\n#ifdef _B\n    float4 init = float4(1, 2, 3, 4);\n#else\n    float4 init = 0;\n#endif\n    CTYPE d = (CTYPE)init;\n    return d.x;\n}",
            ""
        },
        {
            // どの構成でも成り立たない条件 (CF0203) の分岐は、どの構成でも通らない。構成を作っても読めるものは増えない。
            "36 どの構成でも成り立たない条件",
            "#pragma multi_compile _ _A\nfloat F() {\n#if _A == 2\n    return 1;\n#else\n    return 2;\n#endif\n}",
            ""
        },
        {
            // 値の比較は式の形では読めないが、キーワードの値 (有効なら 1、Unity と同じ) を列挙して読む。構成は作らない。
            "33 シンボルを値で比べる",
            "#pragma multi_compile _ _A\nfloat F() {\n#if _A == 1\n    return 1;\n#else\n    return 2;\n#endif\n}",
            ""
        },
        {
            "07 キーワードと構成によらない比較",
            "#pragma multi_compile _ _A\n#define TARGET_LEVEL 50\nfloat F() {\n#if defined(_A) && (TARGET_LEVEL >= 45)\n    return 1;\n#else\n    return 2;\n#endif\n}",
            ""
        },
        {
            // キーワードの値は 1 なので、_A | _B は _A || _B と同じである。
            "09 ビット演算で書いた論理和",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\nfloat F() {\n#if (_A | _B)\n    return 1;\n#else\n    return 2;\n#endif\n}",
            ""
        },
        {
            // 論理積の条件でも、分岐ごとに文を複製して並べる。
            "10 論理積で文の途中が分かれる",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\nfloat F() {\n    float m\n#if defined(_A) && defined(_B)\n        = 1\n#else\n        = 2\n#endif\n        ;\n    return m;\n}",
            ""
        },
        {
            // #else の側 (!MODE_A、つまり MODE_B) も複製した文として並べる。
            "11 _ が存在しない行の #else",
            "#pragma multi_compile MODE_A MODE_B\nfloat F() {\n    float m\n#ifdef MODE_A\n        = 1\n#else\n        = 2\n#endif\n        ;\n    return m;\n}",
            ""
        },
        {
            // USE_A_IN_CODE を使うのは、それを定義した _A の分岐の中だけである。
            "12 分岐の中で定義したマクロを同じ分岐の中のコードで使用する",
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define USE_A_IN_CODE 1\nfloat G() { return USE_A_IN_CODE; }\n#ifdef _B\nfloat H() { return 2; }\n#endif\n#endif",
            ""
        },
        {
            "14 構成によらない #if の中のキーワード",
            "#pragma multi_compile _ _A\n#if !defined(SHADER_API_GLES2)\nfloat F() {\n#ifdef _A\n    return 1;\n#else\n    return 2;\n#endif\n}\n#endif",
            ""
        },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void 書き方ごとに並べるかバリアントを作るかが決まる(string shape, string code, string expected)
    {
        ShaderCompilation compilation = Compile(code);

        Assert.True(expected == DescribeVariants(compilation), $"{shape}: {DescribeVariants(compilation)}");
    }

    /// <summary>
    /// 取り込みの切り替えを、取り込んだヘッダのマクロの使い方ごとに検証する。
    /// </summary>
    /// <param name="code">解析するコード。</param>
    /// <param name="expected">作るはずの構成。</param>
    /// <remarks>
    /// <para>
    /// ヘッダが定義したマクロをコードで使用しても、使用する文をヘッダの定義ごとに複製する (巻き上げ)。
    /// 以前は、その展開がどちらか 1 つの構成のものになるので構成ごとに展開していた (2 つ目)。
    /// </para>
    /// <para>
    /// 3 つ目は、取り込みを切り替える領域の終わりを求めずに中身を調べていたとき、
    /// 後ろの #define VALUE_TYPE まで領域の中身として読んで並べられなかった形である。
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(
        "#pragma multi_compile _ _A\n#ifdef _A\n#include \"a.hlsl\"\n#else\n#include \"b.hlsl\"\n#endif\nfloat F() { return Shade(); }",
        "")]
    [InlineData(
        "#pragma multi_compile _ _A\n#ifdef _A\n#include \"ma.hlsl\"\n#else\n#include \"mb.hlsl\"\n#endif\nfloat F() { VALUE_TYPE v = 1; return v.x; }",
        "")]
    [InlineData(
        "#pragma multi_compile _ _A\n#ifdef _A\n#include \"a.hlsl\"\n#else\n#include \"b.hlsl\"\n#endif\n#ifdef _A\n#define VALUE_TYPE float3\n#else\n#define VALUE_TYPE float4\n#endif\nfloat F() { VALUE_TYPE v = Shade(); return v.x; }",
        "")]
    public void 取り込みの切り替えはヘッダのマクロをコードで使用しても並べる(string code, string expected)
    {
        ShaderCompilation compilation = Compile(
            code,
            ("a.hlsl", "float Shade() { return 1; }"),
            ("b.hlsl", "float Shade() { return 2; }"),
            ("ma.hlsl", "#define VALUE_TYPE float3"),
            ("mb.hlsl", "#define VALUE_TYPE float4"));

        Assert.Equal(expected, DescribeVariants(compilation));
    }

    [Fact]
    public void 互いに関係しないシンボルは1回の展開にまとめて上限を1つ分だけ使う()
    {
        ShaderCompilation compilation = CompileWithoutHoisting(TwoIndependentSplits, new SemanticsOptions { MaxSymbolVariants = 1 });

        Assert.Equal("{_A,_B}", DescribeVariants(compilation));
        Assert.Empty(compilation.UnexploredSymbols);
    }

    [Fact]
    public void ビット演算の論理和はどちらかのキーワードの条件として読む()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#if (_A | _B)\nfloat4 _Either;\n#endif\nfloat F() { return 0; }");

        Assert.Equal(
            SymbolCondition.Symbol("_A").Or(SymbolCondition.Symbol("_B")),
            ConditionOfDeclaration(compilation, "_Either"));
    }

    /// <summary>
    /// 分岐の中で定義したマクロを分岐の外で使用する文は、定義が存在する構成と存在しない構成に複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// _A が無い構成では USE_A は定義されていない。1 通りに展開したまま並べると、その構成の展開を取り違える。
    /// 以前は _A の値ごとの木を作っていた。解析しているファイルの条件付きの 1 つだけの定義も複製に使用するので、木を作らずに済む。
    /// </remarks>
    [Fact]
    public void 分岐の中で定義したマクロを分岐の外で使用する文は定義の有無で複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#ifdef _A\n#define USE_A 1\nfloat G() { return USE_A; }\n#endif\nfloat F() { return USE_A; }");
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Contains("F ( ) { return 1 ; return USE_A ; }", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 未定義の名前を 0 として解くことを検証する。
    /// </summary>
    /// <remarks>
    /// C の規則では、マクロ展開の後に <c>#if</c> に残った識別子は 0 である。fxc と DXC も同じ。
    /// キーワード以外の項が解けてキーワードが残らなければ、どの構成でも同じ分岐を通るので展開し直さない。
    /// </remarks>
    [Fact]
    public void 未定義の名前は0として解きキーワードが残らなければ展開しない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\nfloat F() {\n#if defined(_A) && (UNDEFINED_LEVEL >= 45)\n    return 1;\n#else\n    return 2;\n#endif\n}");

        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 仮引数の並びの中の <c>#if</c> を関数の外へ巻き上げ、条件ごとに関数を並べることを検証する。
    /// </summary>
    /// <remarks>
    /// URP の DBuffer.hlsl の <c>EncodeIntoDBuffer</c> の形 (並びの中に <c>#if</c> が 2 つ) と、
    /// 入れ子の <c>#if</c>、<c>#else</c> で同じ名前の仮引数を書き分ける形。本体の <c>#if</c> もそれぞれの関数の中で並ぶ。
    /// </remarks>
    [Fact]
    public void 仮引数の分岐は関数の外へ巻き上げて条件ごとに関数を並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n"
            + "void Encode(float4 color, out float4 out0\n#if defined(_A) || defined(_B)\n    , out float4 out1\n#endif\n#if defined(_B)\n    , out float4 out2\n#endif\n)\n{\n    out0 = color;\n#if defined(_A) || defined(_B)\n    out1 = color;\n#endif\n#if defined(_B)\n    out2 = color;\n#endif\n}\n"
            + "float Scale(\n#ifdef _A\n    float2 factor,\n#ifdef _B\n    float bias,\n#endif\n#else\n    float factor,\n#endif\n    float value) { return value * factor.x; }\n");

        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal([2, 3, 4], ParameterCounts(compilation, "Encode").Order());
        Assert.Equal([2, 3], ParameterCounts(compilation, "Scale").Order());

        Semantics.Conditional.ConditionMap map = compilation.GetConditionMap();
        Assert.Equal(
            ["!_A && !_B", "_A && !_B", "_B"],
            compilation.Programs[0].Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>()
                .Where(f => f.Name == "Encode")
                .Select(f => map.GetCondition(f).ToString())
                .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// 本体がキーワードを参照するマクロを <c>#elif</c> の条件に書いても、その分岐をキーワードの条件で並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の NaniteRasterizer.usf の <c>VSOut</c> の形。<c>BARYCENTRIC_MODE_INTRINSICS</c> は頂点シェーダーでは成り立たず、
    /// <c>#elif BARYCENTRIC_MODE_EXPORT</c> の本体は <c>NANITE_PIXEL_PROGRAMMABLE</c> を参照する。
    /// </remarks>
    [Fact]
    public void 本体がキーワードを参照するマクロをelifの条件に書いた分岐も並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ PP\n#define INTR (PP && 0)\n#define EXPORT (PP)\nstruct S {\n#if INTR\n    uint a;\n#elif EXPORT\n    float2 c;\n#endif\n    float4 p;\n};\nS F() { S o = (S)0;\n#if PP\n    o.c = 1;\n#endif\n    return o; }\n");

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(SymbolCondition.Symbol("PP"), ConditionOfDeclaration(compilation, "c"));
    }

    /// <summary>
    /// 並べなかった <c>#if</c> に続く <c>#elif</c> の条件のマクロが本体でキーワードを参照していれば、そのキーワードの構成も作ることを検証する。
    /// </summary>
    /// <remarks>行に書かれた名前 (<c>EXPORT</c>) にはキーワードが無いので、以前は構成を作らず、その分岐はどの木にも載らなかった。</remarks>
    [Fact]
    public void 並べなかったifに続くelifの本体のキーワードの構成も作る()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ PP\n#define EXPORT (PP)\n#if _A * 2\nfloat a;\n#elif EXPORT\nfloat b;\n#endif\n");

        Assert.Contains(
            compilation.Programs.Concat(compilation.SymbolVariants),
            p => p.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().Any(d => d.Variables.Any(v => v.Name == "b")));
    }

    /// <summary>
    /// <c>else</c> だけを書き分ける分岐は、前の <c>if</c> が別の <c>#if</c> の中にあっても、構文を壊さないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の ReflectionEnvironmentComposite.ush の形。<c>else</c> から先だけを複製すると、
    /// <c>_SPHERE</c> の <c>BRANCH if (…)</c> を並べなかった構成の木に <c>else</c> だけが残り、構文の誤り (CF0001) になった。
    /// </remarks>
    [Fact]
    public void elseだけを書き分ける分岐は前のifと切り離さない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _BOX\n#pragma multi_compile _ _SPHERE\n#define BRANCH [branch]\nfloat F(float c)\n{\n    float v = 0;\n#if defined(_BOX)\n#if defined(_SPHERE)\n    BRANCH if (c > 0)\n#endif\n    {\n        v = 1;\n    }\n#endif\n#if defined(_SPHERE)\n#if defined(_BOX)\n    else\n#endif\n    {\n        v = 2;\n    }\n#endif\n    return v;\n}\n");

        Assert.All(compilation.Programs.Concat(compilation.SymbolVariants), p => Assert.Empty(p.Tree.Diagnostics));
    }

    /// <summary>
    /// 関数ごと並べた本体の、書き換えていない <c>#if</c> の分岐には、複製ごとの条件が重ならないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の VolumetricRenderTarget.usf の <c>ComposeVolumetricRTOverScenePS</c> の形。仮引数を <c>#if</c> で足し、
    /// 本体の <c>#if PERMUTATION_RENDER_UNDERWATER_BUFFER</c> の <c>#else</c> の中で、同じ条件で書き分けた値を使って宣言する。
    /// 位置で引く範囲に複製ごとの条件 (<c>_MSAA</c> と <c>!_MSAA</c>) を含めていたので、重なって「決して成り立たない」になり、
    /// 「<c>!_WATER</c> のとき宣言されていない」(CF0310) と報告していた。
    /// </remarks>
    [Fact]
    public void 関数ごと並べた本体の分岐に複製ごとの条件を重ねない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _MSAA\n#pragma multi_compile _ _WATER\nfloat F(float p\n#ifdef _MSAA\n    , uint s\n#endif\n)\n{\n#ifdef _WATER\n    float w = 1;\n#else\n#ifdef _MSAA\n    float d = 2 + s;\n#else\n    float d = 3;\n#endif\n    float w = d;\n#endif\n    return w;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.DoesNotContain(
            new AnalyzerDriver(BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()),
            d => d.Id == "CF0310");
    }

    /// <summary>
    /// 仮引数の並びの途中にある値の決まった <c>#if</c> をまたいでも、関数ごと並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassDepthOnly.hlsl の <c>Frag</c> は、パスごとに値の決まる <c>#if defined(SCENESELECTIONPASS)</c> の中で、
    /// キーワードの <c>#ifdef</c> で仮引数を足す (1 つ目と 4 つ目)。ShaderPassForward.hlsl の <c>Frag</c> は、値の決まった
    /// <c>#ifdef UNITY_VIRTUAL_TEXTURING</c> が閉じた後に、キーワードの <c>#ifdef</c> が続く (2 つ目)。3 つ目は、手前の文がマクロの展開の中で終わる形。
    /// 文のトークンを出した後の指令で関数の始まりが不明になり、書き換えなかった。
    /// </remarks>
    [Theory]
    [InlineData("", "#if defined(_PASS)\n    , out float4 color : SV_Target0\n#else\n#ifdef _MSAA\n    , out float4 depth : SV_Target0\n#ifdef _NORMAL\n    , out float4 normal : SV_Target1\n#endif\n#else\n#ifdef _NORMAL\n    , out float4 normal : SV_Target0\n#endif\n#endif\n#endif\n")]
    [InlineData("", "#ifdef _PASS\n    , out float4 color : SV_Target3\n#endif\n#ifdef _MSAA\n    , out float4 depth : SV_Target0\n#endif\n#ifdef _NORMAL\n    , out float4 normal : SV_Target1\n#endif\n")]
    [InlineData("#define DECLARE float g;\nDECLARE\n#define TARGET SV_Target3\n", "#ifdef _PASS\n    , out float4 color : TARGET\n#endif\n#ifdef _MSAA\n    , out float4 depth : SV_Target0\n#endif\n#ifdef _NORMAL\n    , out float4 normal : SV_Target1\n#endif\n")]
    [InlineData("#define _PASS\n", "#if defined(_PASS)\n#ifdef _MSAA\n    , out float4 depth : SV_Target0\n#endif\n#else\n    , out float4 color : SV_Target0\n#endif\n#ifdef _NORMAL\n    , out float4 normal : SV_Target1\n#endif\n")]
    public void 値の決まった分岐をまたぐ仮引数の並びも関数ごと並べる(string pass, string parameters)
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _MSAA\n#pragma multi_compile _ _NORMAL\n" + pass
            + "void Frag(float4 position : SV_Position\n" + parameters + ")\n{\n#ifdef _NORMAL\n    normal = position;\n#endif\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 仮引数の <c>#if</c> の中で、構成によって定義の変わるマクロをセマンティクスに使用しても、関数ごと並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassDepthOnly.hlsl は、<c>SV_TARGET_DECAL</c> を <c>WRITE_NORMAL_BUFFER</c> と <c>WRITE_MSAA_DEPTH</c> の組で 3 通りに定義し、
    /// <c>Frag</c> の仮引数のセマンティクスに使用する。このテストは定義を解析するファイルに書く形である。
    /// HDRP と同じくヘッダに書く形は、まだ並べない。ヘッダの <c>#define</c> だけの領域は並べず、その定義を条件付きで覚えないためである。
    /// 並べるようにすると、複製できない使用 (本体で 2 つ以上の書き分けたマクロを参照するマクロ) が 1 つでもあれば、シンボル全体を並べ直し、
    /// ほかの領域まで並べなくなった (Unreal の Platform.ush の <c>PLATFORM_SUPPORTS_REAL_TYPES</c> で解析されない行が 2 行から 245 行)。
    /// </remarks>
    [Fact]
    public void 仮引数のセマンティクスに書き分けたマクロを使用しても関数ごと並べる()
    {
        const string definitions = "#if defined(_NORMAL) && defined(_MSAA)\n#define TARGET_DECAL SV_Target2\n#elif defined(_NORMAL) || defined(_MSAA)\n#define TARGET_DECAL SV_Target1\n#else\n#define TARGET_DECAL SV_Target0\n#endif\n";
        const string frag = "void Frag(float4 position : SV_Position\n#ifdef _MSAA\n    , out float4 depth : SV_Target0\n#endif\n#ifdef _NORMAL\n    , out float4 normal : SV_Target1\n#endif\n#ifdef _DECAL\n    , out float4 decal : TARGET_DECAL\n#endif\n)\n{\n}\n";
        const string pragmas = "#pragma multi_compile _ _MSAA\n#pragma multi_compile _ _NORMAL\n#pragma multi_compile _ _DECAL\n";

        ShaderCompilation compilation = Compile(pragmas + definitions + frag);

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// ヘッダで書き分けたマクロを仮引数のセマンティクスに使用しても、関数ごと並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassDepthOnly.hlsl の <c>SV_TARGET_DECAL</c> の形。1 つ目は関数を解析するファイルに、2 つ目は関数もヘッダに書く (HDRP と同じ)。
    /// ヘッダの <c>#define</c> だけの領域は並べず、使用をすべて定義ごとに複製できたら、並べたものとして数え直す。
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ヘッダで書き分けたマクロを仮引数のセマンティクスに使用しても関数ごと並べる(bool fragInHeader)
    {
        const string definitions = "#if defined(_NORMAL) && defined(_MSAA)\n#define TARGET_DECAL SV_Target2\n#elif defined(_NORMAL) || defined(_MSAA)\n#define TARGET_DECAL SV_Target1\n#else\n#define TARGET_DECAL SV_Target0\n#endif\n";
        const string frag = "void Frag(float4 position : SV_Position\n#ifdef _MSAA\n    , out float4 depth : SV_Target0\n#endif\n#ifdef _NORMAL\n    , out float4 normal : SV_Target1\n#endif\n#ifdef _DECAL\n    , out float4 decal : TARGET_DECAL\n#endif\n)\n{\n}\n";
        const string pragmas = "#pragma multi_compile _ _MSAA\n#pragma multi_compile _ _NORMAL\n#pragma multi_compile _ _DECAL\n";

        ShaderCompilation compilation = fragInHeader
            ? Compile(pragmas + "#include \"Pass.hlsl\"\n", ("Pass.hlsl", definitions + frag))
            : Compile(pragmas + "#include \"Defines.hlsl\"\n" + frag, ("Defines.hlsl", definitions));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 書き分けたマクロを使用する単位に <c>#if</c> があれば、単位ごと定義の数だけ複製して並べることを検証する。
    /// </summary>
    /// <param name="definitions">マクロを書き分けるヘッダ。</param>
    /// <param name="body">関数の定義。</param>
    /// <param name="inHeader">関数の定義もヘッダに書くか。</param>
    /// <remarks>
    /// <para>
    /// 1 つ目は HDRP の TemporalAntialiasing.hlsl の <c>CTYPE Max3Color(CTYPE a, …)</c> の形 (関数の頭で使用し、本体に <c>#ifdef ENABLE_ALPHA</c>)。
    /// 2 つ目は URP の Lighting.hlsl の <c>LIGHT_LOOP_BEGIN(…)</c> / <c>LIGHT_LOOP_END</c> の形 (定義ごとに開く括弧の数が違い、ループの中に <c>#ifdef</c>)。
    /// 3 つ目は URP の GlobalIllumination.hlsl の <c>if (_REFLECTION_PROBE_BOX_PROJECTION) { #if … #endif }</c> の形。
    /// </para>
    /// <para>以前は文の複製の切れ目が見つからず、マクロの定義の条件のシンボルを並べ直していた。</para>
    /// </remarks>
    [Theory]
    [InlineData(
        "#if !defined(_ALPHA)\n#define CTYPE float3\n#define CTYPE_SWIZZLE xyz\n#else\n#define CTYPE float4\n#define CTYPE_SWIZZLE xyzw\n#endif\n",
        "CTYPE Max3(CTYPE a, CTYPE b)\n{\n#ifdef _ALPHA\n    return max(a, b).CTYPE_SWIZZLE;\n#else\n    return min(a, b).CTYPE_SWIZZLE;\n#endif\n}\nfloat4 F(float4 c) { CTYPE v = Max3(c.CTYPE_SWIZZLE, c.CTYPE_SWIZZLE); return c; }\n",
        false)]
    [InlineData(
        "#if !defined(_ALPHA)\n#define CTYPE float3\n#define CTYPE_SWIZZLE xyz\n#else\n#define CTYPE float4\n#define CTYPE_SWIZZLE xyzw\n#endif\n",
        "CTYPE Max3(CTYPE a, CTYPE b)\n{\n#ifdef _ALPHA\n    return max(a, b).CTYPE_SWIZZLE;\n#else\n    return min(a, b).CTYPE_SWIZZLE;\n#endif\n}\nfloat4 F(float4 c) { CTYPE v = Max3(c.CTYPE_SWIZZLE, c.CTYPE_SWIZZLE); return c; }\n",
        true)]
    [InlineData(
        "#ifdef _ALPHA\n#define LOOP_BEGIN(n) { int i = 0; while (i < n) { ++i;\n#define LOOP_END } }\n#else\n#define LOOP_BEGIN(n) for (int i = 0; i < n; ++i) {\n#define LOOP_END }\n#endif\n",
        "float F(float m)\n{\n    float r = 0;\n    LOOP_BEGIN(4)\n        float light = m * i;\n#ifdef _LAYERS\n        if (light < m)\n#endif\n        {\n            r += light;\n        }\n    LOOP_END\n    return r;\n}\n",
        false)]
    [InlineData(
        "#ifdef _ALPHA\n#define LOOP_BEGIN(n) { int i = 0; while (i < n) { ++i;\n#define LOOP_END } }\n#else\n#define LOOP_BEGIN(n) for (int i = 0; i < n; ++i) {\n#define LOOP_END }\n#endif\n",
        "float F(float m)\n{\n    float r = 0;\n    LOOP_BEGIN(4)\n        float light = m * i;\n#ifdef _LAYERS\n        if (light < m)\n#endif\n        {\n            r += light;\n        }\n    LOOP_END\n    return r;\n}\n",
        true)]
    [InlineData(
        "#ifdef _ALPHA\n#define USE_BOX 1\n#else\n#define USE_BOX 0\n#endif\n",
        "float F(float m)\n{\n    float r = m;\n    if (USE_BOX)\n    {\n#ifdef _LAYERS\n        r = m * 2;\n#else\n        r = m * 3;\n#endif\n    }\n    return r;\n}\n",
        false)]
    [InlineData(
        "#ifdef _ALPHA\n#define USE_BOX 1\n#else\n#define USE_BOX 0\n#endif\n",
        "float F(float m)\n{\n    float r = m;\n    if (USE_BOX)\n    {\n#ifdef _LAYERS\n        r = m * 2;\n#else\n        r = m * 3;\n#endif\n    }\n    return r;\n}\n",
        true)]
    public void 書き分けたマクロを使用する単位に分岐があれば単位ごと複製する(string definitions, string body, bool inHeader)
    {
        const string pragmas = "#pragma multi_compile _ _ALPHA\n#pragma multi_compile _ _LAYERS\n";

        ShaderCompilation compilation = inHeader
            ? Compile(pragmas + "#include \"Pass.hlsl\"\n", ("Pass.hlsl", "#include \"Defines.hlsl\"\n" + body), ("Defines.hlsl", definitions))
            : Compile(pragmas + "#include \"Defines.hlsl\"\n" + body, ("Defines.hlsl", definitions));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 書き分けたマクロの本体が、同じ条件のときだけ定義されるマクロを使用しても、複製の条件で決まるので並べ直さないことを検証する。
    /// </summary>
    /// <remarks>
    /// URP の RealtimeLights.hlsl の <c>LIGHT_LOOP_BEGIN</c> (<c>USE_CLUSTER_LIGHT_LOOP</c> の側の本体が、Input.hlsl で同じ条件のときだけ定義する
    /// <c>URP_FP_DIRECTIONAL_LIGHTS_COUNT</c> を使用する) の形。以前は複製の条件を見ずに、内側のマクロの展開を「どれか 1 つの構成の展開」と数えていた。
    /// </remarks>
    /// <param name="inHeader">定義をヘッダに書くか。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 複製の中で同じ条件のときだけ定義されるマクロを使用しても並べ直さない(bool inHeader)
    {
        const string definitions = "#ifdef _A\n#define EXTRA 2\n#define VALUE (EXTRA + 1)\n#else\n#define VALUE 0\n#endif\n";
        const string body = "float F()\n{\n    float v = VALUE;\n    return v;\n}\n";

        ShaderCompilation compilation = inHeader
            ? Compile("#pragma multi_compile _ _A\n#include \"Defines.hlsl\"\n" + body, ("Defines.hlsl", definitions))
            : Compile("#pragma multi_compile _ _A\n" + definitions + body);

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 単位ごと複製するマクロの、マクロ表に無いほうの定義の本体が使用する書き分けたマクロも、組み合わせて複製することを検証する。
    /// </summary>
    /// <remarks>
    /// URP の RealtimeLights.hlsl の形。<c>LIGHT_LOOP_BEGIN</c> は <c>USE_CLUSTER_LIGHT_LOOP</c> の側の本体だけが
    /// <c>CLUSTER_LIGHT_LOOP_SUBTRACTIVE_LIGHT_CHECK</c> (<c>LIGHTMAP_ON</c> などとの組で書き分ける) を使用する。
    /// 以前はマクロ表の定義の本体だけを見て組み合わせを作り、複製の中の展開で並べ直していた。
    /// </remarks>
    /// <param name="inHeader">関数の定義もヘッダに書くか。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 単位ごと複製するマクロのほかの定義の本体が使用する書き分けたマクロも組み合わせる(bool inHeader)
    {
        const string pragmas = "#pragma multi_compile _ _ALPHA\n#pragma multi_compile _ _LAYERS\n";
        const string definitions =
            "#if defined(_ALPHA) && defined(_LAYERS)\n#define CHECK if (r > 8) continue;\n#else\n#define CHECK\n#endif\n"
            + "#ifdef _ALPHA\n#define LOOP_BEGIN(n) { int i = 0; while (i < n) { ++i; CHECK\n#define LOOP_END } }\n#else\n#define LOOP_BEGIN(n) for (int i = 0; i < n; ++i) {\n#define LOOP_END }\n#endif\n";
        const string body =
            "float F(float m)\n{\n    float r = 0;\n    LOOP_BEGIN(4)\n        float light = m * i;\n#ifdef _LAYERS\n        if (light < m)\n#endif\n        {\n            r += light;\n        }\n    LOOP_END\n    return r;\n}\n";

        ShaderCompilation compilation = inHeader
            ? Compile(pragmas + "#include \"Pass.hlsl\"\n", ("Pass.hlsl", "#include \"Defines.hlsl\"\n" + body), ("Defines.hlsl", definitions))
            : Compile(pragmas + "#include \"Defines.hlsl\"\n" + body, ("Defines.hlsl", definitions));

        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts);
        Assert.Equal("", DescribeVariants(compilation));

        // 取り込んだヘッダの関数の中身は、構文解析で読み飛ばす (ShaderParser)。
        if (!inHeader)
        {
            Assert.Contains("if ( r > 8 ) continue ;", text);
        }
    }

    /// <summary>
    /// コードで使用するマクロを書き分けた <c>#define</c> だけの領域は、条件が派生したマクロを見ていれば並べることを検証する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// URP の GBufferCommon.hlsl の形。<c>#if defined(_RENDER_PASS_ENABLED)</c> の中で <c>GBUFFER_FEATURE_DEPTH</c> を定義し、
    /// 後ろの <c>#if defined(GBUFFER_FEATURE_DEPTH)</c> の領域が、入れ子の <c>#if</c> で <c>GBUFFER_IDX_R_RENDERING_LAYERS</c> などを書き分ける。
    /// 2 度定義する <c>GBUFFER_IDX_R_RENDERING_LAYERS</c> を、同じ領域の <c>GBUFFER_IDX_RGBA_SHADOWMASK</c> の本体で使用する。
    /// </para>
    /// <para>
    /// 以前はこの領域を並べなかった (RegionDefinesMacros)。並べなかった領域は分岐をマクロ表で選び、並べた分岐の <c>#define</c> はマクロ表ではどの構成にも反映されるので、
    /// 派生したマクロを条件で見た時点で <c>_RP</c> を並べ直していた。並べると、中の定義は条件付きで記録され、使用する文を定義ごとに複製する。
    /// </para>
    /// </remarks>
    /// <param name="definitions">マクロを書き分けるヘッダ。</param>
    /// <param name="body">関数の定義。</param>
    /// <param name="first">1 つ目の定義で複製した文。</param>
    /// <param name="second">2 つ目の定義で複製した文。</param>
    /// <param name="inHeader">関数の定義もヘッダに書くか。</param>
    [Theory]
    [InlineData(
        "#if defined(_RP)\n#define FEATURE_D 1\n#endif\n#if defined(FEATURE_D)\n#define IDX_D 3\n#if defined(_LL)\n#define IDX_L 4\n#define IDX_S (IDX_L + 1)\n#endif\n#elif defined(_LL)\n#define IDX_L 3\n#define IDX_S (IDX_L + 1)\n#endif\n",
        "float F()\n{\n    float r = 0;\n#if defined(FEATURE_D)\n    r = IDX_D;\n#endif\n#ifdef _LL\n    r = IDX_S;\n#endif\n    return r;\n}\n",
        "r = ( 4 + 1 ) ;",
        "r = ( 3 + 1 ) ;",
        false)]
    [InlineData(
        "#if defined(_RP)\n#define FEATURE_D 1\n#endif\n#if defined(FEATURE_D)\n#define IDX_D 3\n#if defined(_LL)\n#define IDX_L 4\n#define IDX_S (IDX_L + 1)\n#endif\n#elif defined(_LL)\n#define IDX_L 3\n#define IDX_S (IDX_L + 1)\n#endif\n",
        "float F()\n{\n    float r = 0;\n#if defined(FEATURE_D)\n    r = IDX_D;\n#endif\n#ifdef _LL\n    r = IDX_S;\n#endif\n    return r;\n}\n",
        "r = ( 4 + 1 ) ;",
        "r = ( 3 + 1 ) ;",
        true)]
    [InlineData(
        "#if defined(_RP)\n#define FEATURE_D 1\n#endif\n#if defined(FEATURE_D)\n#define IDX_D 3\n#define IDX_L (IDX_D + 1)\n#else\n#define IDX_L 3\n#endif\n#define IDX_S (IDX_L + 1)\n",
        "float F()\n{\n    float r = IDX_S;\n    return r;\n}\n",
        "r = ( ( 3 + 1 ) + 1 ) ;",
        "r = ( 3 + 1 ) ;",
        false)]
    [InlineData(
        "#if defined(_RP)\n#define FEATURE_D 1\n#endif\n#if defined(FEATURE_D)\n#define IDX_D 3\n#define IDX_L (IDX_D + 1)\n#else\n#define IDX_L 3\n#endif\n#define IDX_S (IDX_L + 1)\n",
        "float F()\n{\n    float r = IDX_S;\n    return r;\n}\n",
        "r = ( ( 3 + 1 ) + 1 ) ;",
        "r = ( 3 + 1 ) ;",
        true)]
    public void 派生したマクロを条件に書いた定義だけの領域は並べる(string definitions, string body, string first, string second, bool inHeader)
    {
        const string pragmas = "#pragma multi_compile _ _RP\n#pragma multi_compile _ _LL\n";

        ShaderCompilation compilation = inHeader
            ? Compile(pragmas + "#include \"Packages/com.example/Pass.hlsl\"\n",
                ("Packages/com.example/Pass.hlsl", "#include \"Packages/com.example/GBuffer.hlsl\"\n" + body),
                ("Packages/com.example/GBuffer.hlsl", definitions))
            : Compile(pragmas + "#include \"Packages/com.example/GBuffer.hlsl\"\n" + body, ("Packages/com.example/GBuffer.hlsl", definitions));

        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));

        // 取り込んだヘッダの関数の中身は、構文解析で読み飛ばす (ShaderParser)。
        if (!inHeader)
        {
            Assert.Contains(first, text);
            Assert.Contains(second, text);
        }
    }

    /// <summary>
    /// 並べずに分岐を選んだ領域の中では、書き分けたマクロを、その分岐で成り立つ定義でだけ複製することを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TSRUpdateHistory.usf の <c>#if CONFIG_SCENE_COLOR_ALPHA</c> / <c>#else</c> / <c>const tsr_halfC ColorNull = ….xxx;</c> の形。
    /// 外側を並べないので内側も並べず、<c>#else</c> を選ぶ。以前は文を <c>CTYPE</c> のどちらの定義でも複製し、
    /// <c>_A</c> の <c>float4</c> の複製に <c>float3</c> を代入できないと報告した (CF0410)。
    /// </remarks>
    [Fact]
    public void 並べずに選んだ分岐の中では成り立つ定義でだけ複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _Q\n"
            + "#ifdef _A\n#define CTYPE float4\n#else\n#define CTYPE float3\n#endif\n"
            + "float F()\n{\n    float r = 0;\n#if _Q == 1\n    r = 1;\n#ifdef _A\n    const CTYPE c = float4(0, 0, 0, 0);\n#else\n    const CTYPE c = float3(0, 0, 0);\n#endif\n    r += c.x;\n#endif\n    return r;\n}\n");

        Assert.DoesNotContain(
            new AnalyzerDriver(BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()),
            d => d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>
    /// マクロの本体を通してキーワードを参照する <c>#if</c> の中で書き分けたマクロも、使用する文をすべて複製できたら並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.hlsl は、<c>#define HAS_REFRACTION (defined(_REFRACTION_PLANE) || ...)</c> の <c>#if HAS_REFRACTION</c> の中で
    /// <c>REFRACTION_MODEL</c> を <c>#if</c>・<c>#elif</c> で書き分ける。行に書かれていないキーワードを複製で補えない理由で記録し、
    /// 解析しているファイルに書いた場合も、使用する文をすべて複製できても、キーワードごとに展開し直していた。
    /// </remarks>
    [Fact]
    public void マクロの本体を通してキーワードを参照する分岐の中で書き分けたマクロも複製で補う()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _PLANE _SPHERE _THIN\n"
            + "#define HAS_REFRACTION (defined(_PLANE) || defined(_SPHERE) || defined(_THIN))\n"
            + "#if HAS_REFRACTION\n#if defined(_PLANE)\n#define MODEL(v) (v)\n#elif defined(_SPHERE)\n#define MODEL(v) (-v)\n#elif defined(_THIN)\n#define MODEL(v) (v * 2)\n#endif\n#endif\n"
            + "float F(float v)\n{\n    float d = 0;\n#if HAS_REFRACTION\n    d = MODEL(v);\n#endif\n    return d;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 利用者が書いたヘッダの <c>#define</c> だけの領域で書き分けたマクロも、使用する文をすべて複製できたら並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.hlsl の <c>#if HAS_REFRACTION</c> の中の <c>REFRACTION_MODEL</c> の形。
    /// パッケージを Packages フォルダーに置いたプロジェクトでは、HDRP のヘッダも利用者のファイルになる。
    /// 以前は利用者のヘッダの領域の定義を条件付きで記録せず、使用する <c>#if HAS_REFRACTION</c> も並べられずに、キーワードごとに展開し直していた。
    /// </remarks>
    [Fact]
    public void 利用者のヘッダで書き分けたマクロも複製で補う()
    {
        ShaderCompilation compilation = CompileWithUserHeaders(
            "#pragma multi_compile _ _PLANE _SPHERE _THIN\n#include \"Refraction.hlsl\"\nfloat G(float v) { return F(v); }\n",
            ("Refraction.hlsl",
                "#define HAS_REFRACTION (defined(_PLANE) || defined(_SPHERE) || defined(_THIN))\n"
                + "#if HAS_REFRACTION\n#if defined(_PLANE)\n#define MODEL(v) (v)\n#elif defined(_SPHERE)\n#define MODEL(v) (-v)\n#elif defined(_THIN)\n#define MODEL(v) (v * 2)\n#endif\n#endif\n"
                + "float F(float v)\n{\n    float d = 0;\n#if HAS_REFRACTION\n    d = MODEL(v);\n#endif\n    return d;\n}\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 同じ領域で書き分けたマクロは、1 つの文に 3 つ以上あっても、まとめて定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// Unity の EntityLighting.hlsl は 1 つの <c>#if</c> で <c>TEXTURE2D_LIGHTMAP_PARAM</c>・<c>LIGHTMAP_EXTRA_ARGS</c> などを書き分け、
    /// 関数の仮引数や呼び出しで 3 つ以上を使う。以前は文の中のマクロの数を上限と比較したので、きっかけのマクロだけを複製し、
    /// 残りを 1 通りで展開して <c>DOTS_INSTANCING_ON</c> を並べ直していた。条件の分け方が同じマクロは、組み合わせても複製の数が増えない。
    /// 実引数の <c>LM_SLICE</c> (<c>, slice</c>) は、FXC の規則 (Unity の既定) で 3 個目の実引数になる。
    /// </remarks>
    [Fact]
    public void 同じ領域で書き分けたマクロは3つ以上でもまとめて複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _ARRAY\n#include \"Packages/com.example/Lightmap.hlsl\"\n"
            + "float4 F(LM_PARAM(tex), LM_ARGS) { return LM_SAMPLE(tex, uv LM_SLICE); }\n"
            + "float4 G(Texture2DArray a, Texture2D b, float2 uv) { return 0; }\n",
            ("Packages/com.example/Lightmap.hlsl",
                "#define LOAD_ARRAY(t, c, s) t.Load(int4(c, s, 0))\n#define LOAD_2D(t, c) t.Load(int3(c, 0))\n"
                + "#ifdef _ARRAY\n#define LM_PARAM(t) Texture2DArray t\n#define LM_ARGS float2 uv, float slice\n#define LM_SAMPLE LOAD_ARRAY\n#define LM_SLICE , slice\n"
                + "#else\n#define LM_PARAM(t) Texture2D t\n#define LM_ARGS float2 uv\n#define LM_SAMPLE LOAD_2D\n#define LM_SLICE\n#endif\n"));

        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(2, compilation.Programs[0].Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Count(f => f.Name == "F"));
    }

    /// <summary>
    /// 最初の <c>#if</c> が構成によらず偽で、<c>#elif</c> から構成で変わるヘッダの連なりで書き分けたマクロも、使用する文を複製で補うことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.hlsl は <c>#if defined(RENDERING_LAYERS) &amp;&amp; defined(SHADOWS_SHADOWMASK)</c> / <c>#elif defined(RENDERING_LAYERS)</c> /
    /// <c>#elif defined(SHADOWS_SHADOWMASK)</c> で <c>OUT_GBUFFER_SHADOWMASK</c> を書き分け、<c>#ifdef SHADOWS_SHADOWMASK</c> の中で使用する。
    /// <c>RENDERING_LAYERS</c> を宣言しないパスでは 3 つ目の分岐から構成で変わる。以前はその連なりの定義を記録せず、使用する領域を並べなかった。
    /// </remarks>
    [Fact]
    public void elifから構成で変わるヘッダの連なりで書き分けたマクロも複製で補う()
    {
        ShaderCompilation compilation = CompileWithUserHeaders(
            "#pragma multi_compile _ _MASK\n#include \"Slots.hlsl\"\nfloat G() { float a, b; F(a, b); return a + b; }\n",
            ("Slots.hlsl",
                "#if defined(LAYERS) && defined(_MASK)\n#define MASK_SLOT b\n#elif defined(LAYERS)\n#define LAYER_SLOT a\n#elif defined(_MASK)\n#define MASK_SLOT a\n#endif\n"
                + "void F(out float a, out float b)\n{\n    a = 0;\n    b = 0;\n#ifdef _MASK\n    MASK_SLOT = 1;\n#endif\n}\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// キーワードで値を書き分けたマクロの和で決まる条件を、キーワードの条件として読むことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の MaterialGBufferMacros.hlsl は、<c>RENDERING_LAYERS</c> と <c>SHADOWS_SHADOWMASK</c> で値 (0 か 1) を書き分けたマクロの和で
    /// <c>GBUFFERMATERIAL_COUNT</c> を定義し、<c>#ifdef GBUFFERMATERIAL_COUNT</c> の中の <c>#if GBUFFERMATERIAL_COUNT == 4</c> などで定義を選ぶ。
    /// Lit.hlsl は <c>#if GBUFFERMATERIAL_COUNT &gt; 4</c> で関数の仮引数を加える。
    /// 以前は条件を読めず、どの構成でも定義されている <c>GBUFFERMATERIAL_COUNT</c> の <c>#ifdef</c> も構成で変わる領域として扱い、2 つのキーワードを構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void 書き分けた値の和で決まる条件はキーワードの条件として読む()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#include \"Packages/com.example/Count.hlsl\"\n"
            + "float F(float x\n#if COUNT > 4\n    , float y\n#endif\n    )\n{\n    return x;\n}\n"
            + "#ifdef COUNT\n#if COUNT > 5\nfloat _Both;\n#endif\n#endif\n",
            ("Packages/com.example/Count.hlsl",
                "#ifdef _A\n#define A_SLOT 1\n#else\n#define A_SLOT 0\n#endif\n#ifdef _B\n#define B_SLOT 1\n#else\n#define B_SLOT 0\n#endif\n"
                + "#define COUNT (4 + A_SLOT + B_SLOT)\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(SymbolCondition.Symbol("_A").And(SymbolCondition.Symbol("_B")), ConditionOfDeclaration(compilation, "_Both"));
    }

    /// <summary>
    /// ヘッダで書き分けたマクロを文で使用しても、定義ごとに文を複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// 定義が 2 通り、<c>#elif</c> で 3 通り、<c>#undef</c> してから定義し直す形。
    /// どれもヘッダの中でも使用する。ヘッダの中で使用しなければ、定義が条件の中でしか使われないとして今までも並べていた
    /// (DefinesOnlyConditionMacros は、そのヘッダのトークンだけを見る)。
    /// </remarks>
    [Theory]
    [InlineData("#ifdef _A\n#define VALUE 1\n#else\n#define VALUE 2\n#endif\n")]
    [InlineData("#ifdef _A\n#define VALUE 1\n#elif defined(_B)\n#define VALUE 2\n#else\n#define VALUE 3\n#endif\n")]
    [InlineData("#define VALUE 0\n#ifdef _A\n#undef VALUE\n#define VALUE 1\n#endif\n")]
    public void ヘッダで書き分けたマクロを文で使用しても並べる(string definitions)
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A _B\n#include \"Defines.hlsl\"\nfloat F()\n{\n    float v = VALUE;\n    return v;\n}\n",
            ("Defines.hlsl", definitions + "static const float kValue = VALUE;\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// ヘッダで書き分けたマクロを複製できない使用があっても、その領域を並べないだけで、同じシンボルのほかの領域は並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の TerrainLit_Splatmap.hlsl は、<c>#ifdef _MASKMAP</c> で <c>SampleMasks</c> と <c>NullMask</c> を書き分け、
    /// 両方を本体で参照する <c>SampleResults</c> を使用する。
    /// 同じファイルのコードの <c>#ifdef _MASKMAP</c> の中に <c>#if defined(_TERRAIN_BLEND_HEIGHT)</c> がある。
    /// 書き分けた領域を並べてから補えないと分かると、シンボル全体の並べ直しになり、内側の分岐がどの木にも載らなかった。
    /// 本体で 2 つの書き分けたマクロを参照するマクロは、今は組み合わせごとに複製できる。このテストでは、途中に <c>#define</c> がある文で使用して、複製できない使用を作る。
    /// </remarks>
    [Fact]
    public void ヘッダで書き分けたマクロを複製できなくても同じシンボルのほかの領域は並べる()
    {
        const string definitions = "#ifdef _MASKMAP\n#define SAMPLE(i) (i)\n#define NULL_MASK(i) (i * 2)\n#else\n#define SAMPLE(i) 0\n#define NULL_MASK(i) 1\n#endif\n#define RESULTS(i) SAMPLE(i) + NULL_MASK(i)\nstatic const float kResult = RESULTS(1);\n#ifdef _BLEND_HEIGHT\nstatic const float kHeightResult = RESULTS(\n#define TWO 2\n    TWO);\n#endif\n";
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _MASKMAP\n#pragma multi_compile _ _BLEND_HEIGHT\n#include \"Defines.hlsl\"\n"
            + "float F(float m)\n{\n    float r = RESULTS(m);\n#ifdef _MASKMAP\n#if defined(_BLEND_HEIGHT)\n    float height = m;\n    r += height;\n#endif\n#endif\n    return r;\n}\n",
            ("Defines.hlsl", definitions));

        HashSet<string> names =
        [
            .. compilation.Programs.Concat(compilation.SymbolVariants)
                .SelectMany(p => p.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>())
                .SelectMany(f => f.Body!.DescendantTokens())
                .Select(t => t.Text),
        ];

        // 複製できない使用 (#ifdef _BLEND_HEIGHT の中の、途中に #define がある文) があるので、_MASKMAP は構成ごとに展開する。
        // 内側の分岐 (#if defined(_BLEND_HEIGHT) の height) も、どれかの木に載る。
        Assert.Equal("_MASKMAP", DescribeVariants(compilation));
        Assert.Contains("height", names);
    }

    /// <summary>
    /// 使い回したヘッダで書き分けたマクロも、使用をすべて定義ごとに複製できたら並べたものとして数え直すことを検証する。
    /// </summary>
    /// <remarks>ヘッダの展開結果は、別のファイルの解析でも使い回す。そのときも、補えたかの判断に使う記録を当て直す。</remarks>
    [Fact]
    public void 使い回したヘッダで書き分けたマクロも複製で補う()
    {
        const string code = "#pragma multi_compile _ _A\n#include \"Defines.hlsl\"\nfloat F()\n{\n    float v = VALUE;\n    return v;\n}\n";

        SemanticsOptions options = new()
        {
            IncludeResolver = new InMemoryIncludeResolver(new Dictionary<string, string>
            {
                ["Defines.hlsl"] = "#ifndef DEFINES_INCLUDED\n#define DEFINES_INCLUDED\n#ifdef _A\n#define VALUE 1\n#else\n#define VALUE 2\n#endif\nstatic const float kValue = VALUE;\n#endif\n",
            }),
            IncludeCache = new IncludeCache(),
        };

        ShaderCompilation first = UnityCompilation.CreateForHlsl(SourceText.From(code, "First.hlsl"), options);
        ShaderCompilation second = UnityCompilation.CreateForHlsl(SourceText.From(code, "Second.hlsl"), options);

        Assert.Equal("", DescribeVariants(first));
        Assert.Equal("", DescribeVariants(second));
        Assert.Empty(second.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
    }

    /// <summary>
    /// 並べた分岐で定義したマクロを、外側と合わせて決して成り立たない <c>#ifdef</c> で参照しても、そのシンボルを並べ直さないことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の VaryingMesh.hlsl は、<c>WRITE_NORMAL_BUFFER</c> のときだけ定義される <c>VARYINGS_NEED_TEXCOORD1</c> を <c>#ifdef</c> で参照する。
    /// そのファイルを <c>!WRITE_NORMAL_BUFFER</c> の分岐で読むと、その <c>#ifdef</c> はどの構成でも通らない。
    /// 並べなかった分岐と数え、<c>WRITE_NORMAL_BUFFER</c> 全体を並べ直していた (DepthOnly の <c>Frag</c> の仮引数も並べられなかった)。
    /// </remarks>
    [Fact]
    public void 決して成り立たない分岐で並べた分岐のマクロを参照しても並べ直さない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _NORMAL\n#ifdef _NORMAL\n#define NEED_UV1\n#endif\n"
            + "#ifndef _NORMAL\nstruct Varyings\n{\n    float4 position;\n#ifdef NEED_UV1\n    float2 uv1;\n#endif\n};\n#endif\n"
            + "float F() { return 0; }\n");

        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べられない領域の条件が、並べた分岐で定義したマクロを見ていても、そのシンボルを並べなかったと記録すれば、ほかの領域は並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の LitData.hlsl の <c>#ifdef _DETAIL_MAP</c> / <c>#define _DETAIL_MAP_IDX</c> と、LitDataIndividualLayer.hlsl の <c>#ifdef _DETAIL_MAP_IDX</c> の形。
    /// 以前は <c>_A</c> を並べ直し、<c>#ifdef _A</c> の中の <c>G</c> も既定の木に載らなかった。
    /// 並べられない領域には、関数の頭の後ろで本体を別々の領域に書く形 (Unreal の HairStrandsCoverage.usf) を使用する。
    /// </remarks>
    /// <param name="condition">派生したマクロを見る条件。</param>
    [Theory]
    [InlineData("#ifdef USE_A")]
    [InlineData("#if defined(USE_A)")]
    public void 並べられない領域が派生したマクロを見てもほかの領域は並べる(string condition)
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#include \"Packages/com.example/Derived.hlsl\"\n"
            + $"float F(float v)\n{condition}\n{{\n    return v;\n}}\n#endif\n#ifndef USE_A\n{{\n    return -v;\n}}\n#endif\n"
            + "#ifdef _A\nfloat G() { return 1; }\n#endif\n",
            ("Packages/com.example/Derived.hlsl", "#ifdef _A\n#define USE_A\n#endif\n"));

        string tree = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));

        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts);
        Assert.Contains(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_A" && d.Reason == BothBranchDeclineReason.RegionNotSelfContained);
        Assert.Equal("_A", DescribeVariants(compilation));
        Assert.Contains("float G ( )", tree);
        Assert.DoesNotContain("return v ;", tree);
    }

    /// <summary>
    /// <c>else</c> で始まる分岐 (領域の前の <c>if</c> 文の続き) を持つ領域は、そのまま並べないことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassRaytracingVisibility.hlsl の形。並べると、<c>#if</c> の側の文の後ろに <c>else</c> が続き、構文の誤り (CF0001) になった。
    /// </remarks>
    [Fact]
    public void elseで始まる分岐はそのまま並べない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n"
            + "float F(float v)\n{\n    float r = 0;\n    if (v < 0)\n    {\n        return r;\n    }\n"
            + "#ifdef _A\n    r = v;\n#else\n    else\n    {\n        r = -v;\n    }\n#endif\n    return r;\n}\n");

        Assert.DoesNotContain(
            compilation.Programs.Concat(compilation.SymbolVariants).SelectMany(p => p.Tree.Diagnostics),
            d => d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>
    /// ヘッダの <c>#define</c> だけの領域を並べても、その定義を条件に書いた後ろの <c>#elif</c> の分岐がどの木にも載ることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の TerrainLit_Splatmap_Includes.hlsl は <c>#ifndef _TERRAIN_BLEND_HEIGHT</c> の中で <c>_TERRAIN_BLEND_DENSITY</c> を定義し、
    /// TerrainLit_Splatmap.hlsl が <c>#ifdef _MASKMAP</c> の中の <c>#if defined(_TERRAIN_BLEND_HEIGHT)</c> / <c>#elif defined(_TERRAIN_BLEND_DENSITY)</c> で使用する。
    /// </remarks>
    [Fact]
    public void ヘッダで書き分けた定義をelifの条件に書いた分岐もどの木にも載る()
    {
        const string function = "float F(float m)\n{\n    float r = 0;\n#ifdef _MASKMAP\n#if defined(_BLEND_HEIGHT)\n    float height = m;\n    r = height;\n#elif defined(_BLEND_DENSITY)\n    float density = m * 2;\n    r = density;\n#endif\n#endif\n    return r;\n}\n";
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _MASKMAP\n#pragma multi_compile _ _BLEND_HEIGHT\n#include \"Splatmap_Includes.hlsl\"\n" + function,
            ("Splatmap_Includes.hlsl", "#ifndef _BLEND_HEIGHT\n#define _BLEND_DENSITY\n#endif\n"));

        HashSet<string> names =
        [
            .. compilation.Programs.Concat(compilation.SymbolVariants)
                .SelectMany(p => p.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>())
                .SelectMany(f => f.Body!.DescendantTokens())
                .Select(t => t.Text),
        ];

        Assert.Contains("height", names);
        Assert.Contains("density", names);
    }

    /// <summary>
    /// 仮引数の <c>#if</c> を関数ごと並べるときは、並べる関数の数を組の数として上限と比較することを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassForward.hlsl の <c>Frag</c> の形 (2 × 4 × 2 = 16 組)。分岐の数を掛け合わせていたので、
    /// <c>#elif</c> の中の <c>#ifdef</c> を兄弟の分岐でも掛けて 32 と数え、上限の 16 を超えたとして書き換えなかった。
    /// </remarks>
    [Fact]
    public void 仮引数の分岐の組は並べる関数の数で数える()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _VT\n#pragma multi_compile _ _SPLIT _MOTION\n#pragma multi_compile _ _SORT\n#pragma multi_compile _ _DEPTH\n"
            + "void Frag(float4 position : SV_Position\n    , out float4 color : SV_Target0\n"
            + "#ifdef _VT\n    , out float4 feedback : SV_Target1\n#endif\n"
            + "#ifdef _SPLIT\n    , out float4 diffuse : SV_Target2\n#elif defined(_MOTION)\n    , out float4 motion : SV_Target2\n#ifdef _SORT\n    , out float4 sorted : SV_Target3\n#endif\n#endif\n"
            + "#ifdef _DEPTH\n    , out float depth : SV_Depth\n#endif\n"
            + ")\n{\n    color = position;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐の中の、if の頭だけを分ける <c>#if</c> も、文の外へ巻き上げて並べることを検証する。
    /// </summary>
    /// <remarks>URP の Lighting.hlsl の、<c>#if defined(_ADDITIONAL_LIGHTS)</c> の中の <c>#ifdef _LIGHT_LAYERS</c> の形。</remarks>
    [Fact]
    public void 並べた分岐の中のifの頭の分岐も並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _ADDITIONAL\n#pragma multi_compile _ _LAYERS\nfloat F(float m, float n) {\n    float r = 0;\n#if defined(_ADDITIONAL)\n    for (int i = 0; i < 4; i++) {\n        float light = m * i;\n#ifdef _LAYERS\n        if (light < n)\n#endif\n        {\n            r += light;\n        }\n    }\n#endif\n    return r;\n}");

        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 展開すると <c>{</c> と <c>}</c> になるマクロでループを書く分岐も、展開したあとの形で見て並べることを検証する。
    /// </summary>
    /// <remarks>
    /// URP の Lighting.hlsl の、<c>#ifdef _ADDITIONAL_LIGHTS_VERTEX</c> の中で <c>LIGHT_LOOP_BEGIN(…)</c> / <c>LIGHT_LOOP_END</c> を使う形。
    /// 書かれたトークンは識別子で終わるので、閉じていないと判定していた。
    /// 2 つ目は本体の中のマクロが <c>;</c> で終わる形、3 つ目は本体の中のマクロが <c>{</c> になる形と、空になる形。
    /// </remarks>
    [Theory]
    [InlineData("#define LOOP_BEGIN(n) for (int i = 0; i < n; ++i) {\n#define LOOP_END }\n")]
    [InlineData("#define CHECK if (i > 2) continue;\n#define LOOP_BEGIN(n) { int i = 0; while (i < n) { ++i; CHECK\n#define LOOP_END } }\n")]
    [InlineData("#define CHECK\n#define OPEN {\n#define LOOP_BEGIN(n) for (int i = 0; i < n; ++i) OPEN CHECK\n#define LOOP_END }\n")]
    public void ループを開くマクロを使う分岐は展開したあとの形で並べる(string loop)
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _ADDITIONAL\n#pragma multi_compile _ _LAYERS\n" + loop
            + "float F(float m, float n) {\n    float r = 0;\n#ifdef _ADDITIONAL\n    float count = m;\n    LOOP_BEGIN(4)\n        float light = m * i;\n#ifdef _LAYERS\n        if (light < n)\n#endif\n        {\n            r += light;\n        }\n    LOOP_END\n#endif\n    return r;\n}");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// <c>if (…) { … } else</c> までを書き分け、<c>#endif</c> の後ろに次の文が続く分岐も、文の外へ巻き上げて並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の LightEvaluation.hlsl (後ろが <c>if</c> の文) と LightLoop.hlsl (後ろがブロック) の、<c>#if defined(SCREEN_SPACE_SHADOWS_ON)</c> の形。
    /// </remarks>
    [Theory]
    [InlineData("    if (n > 1)\n    {\n        r = 2;\n    }\n")]
    [InlineData("    if (n > 1)\n    {\n        r = 2;\n    }\n    else\n        r = 3;\n")]
    [InlineData("    {\n        r = 2;\n    }\n")]
    public void elseまでを書き分けた分岐も並べる(string next)
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _SCREEN\nfloat F(float m, float n) {\n    float r = 0;\n#ifdef _SCREEN\n    if (m > 0)\n    {\n        r = 1;\n    }\n    else\n#endif\n" + next + "    return r;\n}");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐の中で、文の途中だけを分ける <c>#if</c> も並べることを検証する。
    /// </summary>
    /// <remarks>
    /// 1 つ目は HDRP の BuiltinUtilities.hlsl の、<c>#ifdef DEBUG_DISPLAY</c> / <c>if (…)</c> / <c>#endif</c> の後ろが関数の呼び出しの文の形。
    /// 2 つ目は HDRP の Lit.hlsl の、<c>#if HAS_REFRACTION</c> の中で実引数の途中を <c>#ifdef _REFRACTION_THIN</c> で書き分ける形。
    /// 3 つ目と 4 つ目は HDRP の LitBuiltinData.hlsl の、<c>#ifdef _EMISSIVE_COLOR_MAP</c> の中で呼び出す関数の名前を <c>#ifndef LAYERED_LIT_SHADER</c> で書き分ける形。
    /// 内側の条件がキーワードの場合 (3 つ目) と、どの構成でも同じ場合 (4 つ目) を確認する。
    /// </remarks>
    [Theory]
    [InlineData("#ifdef _INNER\n    if (n > 1)\n#endif\n        r = G(m, n);\n")]
    [InlineData("    r = G(m,\n#ifdef _INNER\n        n,\n#else\n        m,\n#endif\n        n);\n")]
    [InlineData("#ifndef _INNER\n    r = G(\n#else\n    r = G(m,\n#endif\n        m, n);\n")]
    [InlineData("#ifndef _LAYERED\n    r = G(\n#else\n    r = G(m,\n#endif\n        m, n);\n")]
    public void 並べた分岐の中の文の途中の分岐も並べる(string inner)
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _OUTER\n#pragma multi_compile _ _INNER\nfloat G(float a, float b) { return a + b; }\nfloat G(float a, float b, float c) { return a + b + c; }\nfloat F(float m, float n) {\n    float r = 0;\n#ifdef _OUTER\n    r = m;\n" + inner + "#endif\n    return r;\n}");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 1 つの文の途中に <c>#if</c> が続けて書かれていても、分岐の組み合わせごとに文を複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の LayeredLitData.hlsl の <c>BlendLayeredDiffusionProfile</c> の形。<c>return</c> の式の途中で、<c>#if _LAYER_COUNT &gt;= 3</c> と
    /// <c>#if _LAYER_COUNT &gt;= 4</c> で項を加える。<c>_LAYER_COUNT</c> は LayeredLit.shader が層のキーワードで 2〜4 に書き分ける。
    /// 以前は 2 つ目の <c>#if</c> で単位の終わりを探すのをやめ、1 つ目の領域を並べられなかった。
    /// その条件が並べた分岐で定義した <c>_LAYER_COUNT</c> の値を読むので、層のキーワードを並べ直していた。
    /// 同時に成り立たない組み合わせ (4 層で 3 層未満) の複製は作らない。
    /// </remarks>
    [Fact]
    public void 文の途中に続けて書いた分岐は組み合わせごとに文を複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _L3 _L4\n#if defined(_L4)\n#define COUNT 4\n#elif defined(_L3)\n#define COUNT 3\n#else\n#define COUNT 2\n#endif\n"
            + "#include \"Packages/com.example/Blend.hlsl\"\n",
            ("Packages/com.example/Blend.hlsl",
                "uint Blend(uint x0, uint x1, uint x2, uint x3)\n{\n    return x0 + x1\n#if COUNT >= 3\n        + x2\n#endif\n#if COUNT >= 4\n        + x3\n#endif\n    ;\n}\n"));

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;
        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(result.BothBranchDeclines);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));

        // return の文ごとの、複製の条件と式。
        string[] returns =
        [
            .. result.Tokens
                .Select((token, index) => (token, index))
                .Where(pair => pair.token.Text == "return")
                .Select(pair => result.ConditionalRegions.Single(r => r.IsHoisted && r.Start <= pair.index && pair.index < r.Start + r.Length).Condition
                                + ": " + string.Join(" ", result.Tokens.Skip(pair.index + 1).TakeWhile(t => t.Text != ";").Select(t => t.Text))),
        ];

        Assert.Equal(["_L4: x0 + x1 + x2 + x3", "_L3 && !_L4: x0 + x1 + x2", "!_L3 && !_L4: x0 + x1"], returns);
    }

    /// <summary>
    /// 展開した本体が <c>;</c> で終わるマクロの呼び出しだけの分岐は、後ろの宣言まで含めて書き換えないことを検証する。
    /// </summary>
    /// <remarks>
    /// URP の LightingUtility.hlsl の <c>#if USE_SHAPE_LIGHT_TYPE_0</c> / <c>SHAPE_LIGHT(0)</c> / <c>#endif</c> の後ろに構造体が続く形。
    /// 書かれたトークンは <c>)</c> で終わるので構文の単位で閉じていないように見え、単位の終わりを構造体の <c>}</c> と誤っていた。
    /// </remarks>
    [Fact]
    public void マクロの呼び出しだけの分岐は後ろの宣言まで書き換えない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#define DECLARE(i) float _Value##i;\n#if _A\nDECLARE(0)\n#endif\nstruct Output\n{\n    float4 color : SV_Target0;\n};\nOutput F() { Output o = (Output)0; return o; }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
    }

    /// <summary>
    /// 本体で同じ条件の 2 つの <c>#if</c> がブロックの始まりと終わりを書き分けていても、仮引数の <c>#if</c> を関数の外へ巻き上げて並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassForward.hlsl の <c>Frag</c> の形。本体の <c>#ifdef DEBUG_DISPLAY</c> の組のために、書き換えた関数を囲む <c>#if</c> が並べられなかった。
    /// 仮引数の <c>MV_TARGET</c> を構成ごとに展開し、その定義を書き分けた <c>_TRANSPARENT</c> を並べなかった。
    /// <c>DEBUG_DISPLAY</c> の組も、ブロックが閉じるところまで複製して並べる (<c>関数の本体で同じ条件の2つの領域でブロックを開閉する形を複製して並べる</c>)。
    /// </remarks>
    [Fact]
    public void 本体でブロックの始まりと終わりを書き分けた関数も仮引数の分岐を巻き上げて並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _TRANSPARENT\n#pragma multi_compile _ DEBUG_DISPLAY\n#ifdef _TRANSPARENT\n#define _WRITE_MV\n#endif\n"
            + "#include \"Packages/com.example/Forward.hlsl\"\n",
            ("Packages/com.example/Forward.hlsl",
                "#ifdef _WRITE_MV\n#define MV_TARGET SV_Target1\n#endif\n"
                + "void Frag(float4 p : SV_Position\n    , out float4 outColor : SV_Target0\n#ifdef _WRITE_MV\n    , out float4 outMV : MV_TARGET\n#endif\n)\n{\n    outColor = 0;\n"
                + "#ifdef DEBUG_DISPLAY\n    if (p.x > 0)\n    {\n        outColor = 1;\n    }\n    else\n    {\n#endif\n        outColor = 2;\n#ifdef DEBUG_DISPLAY\n    }\n#endif\n"
                + "#ifdef _WRITE_MV\n    outMV = 0;\n#endif\n}\n"));

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;
        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(result.BothBranchDeclines);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// どの構成でも同じ定義になるマクロを呼ぶ領域は、定義を書き分けていても並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TemporalAA.usf の <c>AA_MANUALLY_CLAMP_HISTORY_UV</c> の形。パスの種類のどの分岐でも <c>1</c> と定義し、残りの <c>#else</c> は <c>#error</c>。
    /// 以前は構成で定義が変わるマクロと数え、それを呼ぶ <c>#if _BICUBIC</c> の領域を並べなかった。
    /// </remarks>
    [Fact]
    public void どの構成でも同じ定義のマクロを呼ぶ領域は並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _PASS_MAIN _PASS_HAIR\n#pragma multi_compile _ _BICUBIC\n"
            + "#if defined(_PASS_MAIN)\n#define CLAMP_UV 1\n#elif defined(_PASS_HAIR)\n#define CLAMP_UV 1\n#else\n#error Unknown pass\n#endif\n"
            + "float F(float x)\n{\n#if _BICUBIC\n    if (CLAMP_UV)\n    {\n        x = 1;\n    }\n#else\n    x = 2;\n#endif\n    return x;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 巻き上げで補えない領域で定義したマクロでも、どの構成でも同じ展開になる場合は、呼ぶ領域を並べることを検証する。
    /// </summary>
    /// <remarks>
    /// パスの種類の領域は宣言も書き分けるので、定義だけの領域として巻き上げで補うことはできない (RegionDefinesMacros)。
    /// <c>CLAMP_UV</c> はどの分岐でも <c>1</c> なので、それを呼ぶ <c>#if _BICUBIC</c> は並べてよい。
    /// </remarks>
    [Fact]
    public void 巻き上げで補えない領域でもどの構成でも同じ定義のマクロを呼ぶ領域は並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _PASS_MAIN _PASS_HAIR\n#pragma multi_compile _ _BICUBIC\n"
            + "#if defined(_PASS_MAIN)\n#define CLAMP_UV 1\nfloat _MainOnly;\n#elif defined(_PASS_HAIR)\n#define CLAMP_UV 1\nfloat _HairOnly;\n#else\n#error Unknown pass\n#endif\n"
            + "float F(float x)\n{\n#if _BICUBIC\n    if (CLAMP_UV)\n    {\n        x = 1;\n    }\n#else\n    x = 2;\n#endif\n    return x;\n}\n");

        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_BICUBIC");
        Assert.DoesNotContain("_BICUBIC", DescribeVariants(compilation), StringComparison.Ordinal);
    }

    /// <summary>
    /// 属性のマクロを前に書いた <c>if (…) { … } else</c> までを書き分ける領域も、文の外へ巻き上げて並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TSRRejectShading.usf の <c>#if CONFIG_MOIRE_DETECTION</c> / <c>BRANCH if (…) { … } else</c> / <c>#endif</c> / <c>{ … }</c> の形。
    /// 以前は最初のトークンが <c>if</c> でないので制御文の頭の領域と認識せず、構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void 属性のマクロを前に書いたif文の頭を書き分ける領域も並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _MOIRE\n#define BRANCH [branch]\n"
            + "float F(bool b)\n{\n    float x;\n#ifdef _MOIRE\n    BRANCH\n    if (b)\n    {\n        x = 1;\n    }\n    else\n#endif\n    {\n        x = 2;\n    }\n    return x;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_MOIRE");
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 関数の頭を 1 つだけ書き、本体の <c>{ … }</c> を書き分ける領域を、頭を複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSignalFramework.ush の <c>GetSignalLuma4</c> などの形。
    /// 最後の分岐は <c>#error</c> だけを書く (<c>GetSignalWorldBluringRadius</c>)。
    /// 以前は構文の単位で閉じていない領域として並べず、構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void 関数の本体だけを書き分ける領域は頭を複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _MODE_A _MODE_B _MODE_C\n"
            + "float F(float x)\n#if defined(_MODE_A)\n{\n    return x;\n}\n#elif defined(_MODE_B)\n{\n    return x * 2;\n}\n#else\n#error Unknown mode.\n#endif\n"
            + "float G(float x) { return F(x); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol is "_MODE_A" or "_MODE_B");
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 本体を別の <c>#if</c> で続けて書き分ける関数は、続く領域までを単位にして、頭を分岐ごとに複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の HairStrandsCoverage.usf の形。最初の領域だけ頭を複製すると、後ろの本体が頭のないまま残るので、以前は並べなかった。
    /// 本体が 2 つ続く組 (_MODE_A と _MODE_B) と本体の無い組は、どの構成にも存在しないので並べない。
    /// </remarks>
    [Fact]
    public void 本体を続けて別の領域で書き分ける関数は頭を複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _MODE_A _MODE_B\n"
            + "float F(float x)\n#if defined(_MODE_A)\n{\n    return x;\n}\n#endif\n#if defined(_MODE_B)\n{\n    return x * 2;\n}\n#endif\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 閉じた文の後ろに制御文の頭を書く領域を、文ごと複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSpatialAccumulation.usf の <c>#if CONFIG_SIGNAL_PROCESSING == SIGNAL_PROCESSING_VIRTUAL_SHADOW_MAP_MASK</c> の形。
    /// </remarks>
    [Fact]
    public void 閉じた文の後ろにif文の頭を書き分ける領域も並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _SKIP\n#define BRANCH [branch]\n"
            + "float F(float a)\n{\n    float x = 0;\n#ifdef _SKIP\n    bool b = false;\n    for (int i = 0; i < 2; i++)\n    {\n        b = b || a > i;\n    }\n    BRANCH\n    if (b)\n#endif\n    {\n        x = a;\n    }\n    return x;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_SKIP");
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 制御文の前の属性だけを書き分ける領域を含む外側の領域も並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSpatialKernel.ush の <c>#if COMPILE_DISK_KERNEL</c> の中の <c>#if 1</c> / <c>LOOP</c> / <c>#else</c> / <c>UNROLL</c> / <c>#endif</c> / <c>for (…)</c>。
    /// 以前は内側の領域が構文の単位で閉じていないので、外側まで並べなかった。
    /// </remarks>
    [Fact]
    public void 属性だけを書き分ける領域を含む外側の領域も並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _DISK\n#define LOOP [loop]\n#define UNROLL [unroll]\n"
            + "#ifdef _DISK\nfloat F(float a)\n{\n    float x = 0;\n#if 1\n    LOOP\n#else\n    UNROLL\n#endif\n    for (int i = 0; i < 2; i++)\n    {\n        x += a;\n    }\n    return x;\n}\n#endif\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_DISK");
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 後ろの分岐だけが制御文の頭で終わる領域を、<c>#endif</c> の後ろの文ごと複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の HairStrandsInterpolation.usf の <c>#if PERMUTATION_USE_SINGLE_GUIDE == 1</c> / <c>const uint K = 0;</c> / <c>#else</c> / <c>[unroll] for (…)</c> / <c>#endif</c> / <c>{ … }</c> の形。
    /// 単位の終わりを最初の分岐で決めていたので <c>#endif</c> で切れ、<c>for</c> の頭だけの分岐に <c>;</c> を足して、本体を <c>for</c> から切り離していた
    /// (<c>K</c> が宣言されていないと誤って報告した)。
    /// </remarks>
    [Fact]
    public void 後ろの分岐だけが制御文の頭で終わる領域は後ろの文ごと複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _SINGLE\n"
            + "float F(float x)\n{\n    float s = 0;\n#ifdef _SINGLE\n    const uint K = 0;\n#else\n    [unroll]\n    for (uint K = 0; K < 4; ++K)\n#endif\n    {\n        s += x * K;\n    }\n    return s;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));

        // 本体の { … } は分岐ごとに複製する。for の頭の後ろに ; を足さない。
        ImmutableArray<ShaderSyntaxToken> tokens = compilation.Programs[0].Tree.PreprocessResult.Tokens;
        Assert.Equal(2, tokens.Count(t => t.Text == "+="));
        Assert.DoesNotContain(tokens.Select((t, i) => (t, i)), p => p.t.Text == ")" && p.i + 1 < tokens.Length && tokens[p.i + 1].Text == ";" && tokens.Take(p.i).LastOrDefault(t => t.Text is "for" or "if")?.Text == "for");
    }

    /// <summary>
    /// 後ろの分岐だけが制御文の頭で終わる領域を含む外側の領域も並べることを検証する。
    /// </summary>
    /// <remarks>Unreal の HairStrandsInterpolation.usf の <c>#if PERMUTATION_SIMULATION == 1</c> の形。以前は内側の領域が構文の単位で閉じていないので、外側まで並べなかった。</remarks>
    [Fact]
    public void 後ろの分岐だけが制御文の頭で終わる領域を含む外側の領域も並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _SIM\n#pragma multi_compile _ _SINGLE\n"
            + "float F(float x)\n{\n    float s = 0;\n#ifdef _SIM\n#ifdef _SINGLE\n    const uint K = 0;\n#else\n    [unroll]\n    for (uint K = 0; K < 4; ++K)\n#endif\n    {\n        s += x * K;\n    }\n#endif\n    return s;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 関数の頭の前の、属性に展開する関数形式のマクロだけを書き分ける領域を含む外側の領域も並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の HairStrandsInterpolation.usf の <c>#if PERMUTATION_POINT_PER_CURVE == TOTALMAXPOINTPERCURVE</c> の中の
    /// <c>#if PERMUTATION_WAVEOPS &amp;&amp; COMPILER_SUPPORTS_WAVE_SIZE</c> / <c>WAVESIZE(32)</c> / <c>#endif</c> / <c>[numthreads(…)] void MainCS(…)</c>。
    /// 以前は属性に展開する関数形式のマクロの呼び出しを属性と認識せず、外側まで並べなかった。
    /// </remarks>
    [Fact]
    public void 関数の頭の前の属性のマクロだけを書き分ける領域を含む外側の領域も並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _OUTER\n#pragma multi_compile _ _WAVE\n#define WAVESIZE(N) [WaveSize(N)]\n"
            + "#ifdef _OUTER\nfloat G() { return 1; }\n#ifdef _WAVE\nWAVESIZE(32)\n#endif\n[numthreads(8, 1, 1)]\nvoid Main(uint3 id : SV_DispatchThreadID)\n{\n}\n#endif\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_OUTER");
    }

    /// <summary>
    /// 初期化子の要素だけを書き分ける領域は、文を複製せずにその場で並べ、それを含む外側の領域も並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の NaniteShadeBinning.usf の <c>RWByteAddressBuffer CMaskExports[] = { OutCMaskBuffer_0, #if NUM_EXPORTS &gt; 1 / OutCMaskBuffer_1, / #endif … };</c>。
    /// 以前は構文の単位で閉じていないとして、これを含む外側の <c>#if SHADING_BIN_COUNT || SHADING_BIN_SCATTER</c> まで並べなかった。
    /// </remarks>
    [Fact]
    public void 初期化子の要素だけを書き分ける領域はその場で並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _OUTER\n#pragma multi_compile _ _X\n"
            + "#ifdef _OUTER\nfloat F()\n{\n    float a[] =\n    {\n        1,\n#ifdef _X\n        2,\n#endif\n        3\n    };\n    return a[0];\n}\n#endif\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));

        // 文は複製しない。
        Assert.Single(compilation.Programs[0].Tree.PreprocessResult.Tokens, t => t.Text == "=");
    }

    /// <summary>
    /// その場で並べた初期化子の要素は、構成ごとに数えて配列の長さと比較することを検証する。
    /// </summary>
    [Fact]
    public void その場で並べた初期化子の要素は構成ごとに数える()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _X\n"
            + "float F()\n{\n    float a[2] =\n    {\n        1,\n#ifdef _X\n        2,\n#endif\n        3\n    };\n    return a[0];\n}\n");

        Assert.Equal("", DescribeVariants(compilation));

        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        Diagnostic mismatch = Assert.Single(diagnostics, d => d.Id == "CF0412");
        Assert.Contains("_X", mismatch.GetMessage(), StringComparison.Ordinal);
    }

    /// <summary>
    /// どの分岐も <c>else</c> で始まる領域を、前の <c>if</c> 文ごと複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の MotionBlurApply.usf の <c>BRANCH</c> / <c>if (bSkip) { … }</c> / <c>#if …</c> / <c>else</c> / <c>#else</c> / <c>else if (bFastPath)</c> / <c>#endif</c> / <c>{ … }</c> の形。
    /// 前の <c>if</c> 文は属性 (<c>BRANCH</c>) で始まり、中に構成によらない領域 (<c>#if DEBUG_OVERLAY_SAMPLES</c>) がある。
    /// 以前は、属性で始まる文を <c>if</c> 文と認識せず、中に指令がある <c>if</c> 文からは書き換えず、<c>else</c> の後ろの <c>{</c> を文の始まりとみなさなかった。
    /// </remarks>
    [Fact]
    public void どの分岐もelseで始まる領域は前のif文ごと複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#define BRANCH [branch]\n#define DEBUG_X 0\n"
            + "float F(float x, bool b)\n{\n    float r = 0;\n    BRANCH\n    if (x > 0)\n    {\n        r = 1;\n#if DEBUG_X\n        r = 2;\n#endif\n    }\n#ifdef _A\n    else\n#else\n    else if (b)\n#endif\n    {\n        r = 3;\n    }\n    return r;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));

        // if 文を分岐ごとに複製する (if が 2 つと、else if の if)。構成によらない領域は、通った分岐 (#if DEBUG_X を通らない) のまま。
        ImmutableArray<ShaderSyntaxToken> tokens = compilation.Programs[0].Tree.PreprocessResult.Tokens;
        Assert.Equal(3, tokens.Count(t => t.Text == "if"));
        Assert.DoesNotContain(tokens, t => t.Text == "2");
    }

    /// <summary>
    /// 解析しているファイルが条件付きで 1 つだけ定義した別名のマクロを使用する文を、定義が存在する構成と存在しない構成に複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSpatialAccumulation.usf の <c>#if CONFIG_INPUT_TEXTURE_COUNT &gt; 1</c> / <c>FSSDTexture2D SignalInput_Textures_1;</c> /
    /// <c>#else</c> / <c>#define SignalInput_Textures_1 SignalInput_Textures_0</c> / <c>#endif</c> の形。
    /// 以前はヘッダの定義だけを複製し、この名前を使用する文のために、定義の条件のシンボルを並べ直していた。
    /// </remarks>
    [Fact]
    public void 条件付きで1つだけ定義した別名のマクロを使用する文は複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _TWO\nTexture2D T0;\n#ifdef _TWO\nTexture2D T1;\n#else\n#define T1 T0\n#endif\n"
            + "float4 F()\n{\n    float4 a = T1.Load(int3(0, 0, 0));\n    return a;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Contains("T1 . Load", string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text)), StringComparison.Ordinal);
    }

    /// <summary>
    /// 解析しているファイルが条件付きで 1 つだけ定義したマクロは、<c>#if</c> の条件では今までどおりに読むことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の DiffuseIndirectComposite.usf の形。<c>CONFIG_SIGNAL_PROCESSING</c> を値ごとの領域でだけ定義し、
    /// 取り込む SSDSignalFramework.ush が <c>#if CONFIG_SIGNAL_PROCESSING == …</c> で関数の本体を書き分ける。
    /// 条件でも定義ごとに読むと、既定の木で本体の無い関数が残って構文の誤りになり、この例では値ごとの木も増えた。
    /// コードで使用する DUMMY は、定義の有無で文を複製して並べる。
    /// </remarks>
    [Fact]
    public void 条件付きで1つだけ定義したマクロを条件で使用しても値ごとの木を増やさない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _SSGI _PROBE\n#if defined(_SSGI)\n#define SP 6\n#define DUMMY 1\n#elif defined(_PROBE)\n#define SP 6\n#else\n#endif\n"
            + "float H() { return DUMMY; }\n#if defined(_SSGI) || defined(_PROBE)\nfloat F(float x)\n#if SP == 0\n{ return x; }\n#elif SP == 6\n{ return 2 * x; }\n#else\n#error bad\n#endif\n#endif\n");

        Assert.Empty(compilation.Programs.Concat(compilation.SymbolVariants).SelectMany(p => p.Tree.Diagnostics));
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐の中の文でも、条件付きで 1 つだけ定義した別名のマクロを使用する文を複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// SSDSpatialAccumulation.usf の <c>MainCS</c> の終わりの <c>#if DIM_STAGE == STAGE_FINAL_OUTPUT …</c> の中の
    /// <c>if (MultiplexId == 1) SignalOutput_UAVs_1[…] = OutColor;</c> の形。
    /// </remarks>
    [Fact]
    public void 並べた分岐の中でも条件付きで1つだけ定義した別名のマクロを使用する文は複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _TWO\n#pragma multi_compile _ _FINAL\nRWTexture2D<float4> U0;\n#ifdef _TWO\nRWTexture2D<float4> U1;\n#else\n#define U1 U0\n#endif\n"
            + "void F(uint i, float4 c)\n{\n#ifdef _FINAL\n    {\n        if (i == 0) U0[uint2(0, 0)] = c;\n        if (i == 1) U1[uint2(0, 0)] = c;\n    }\n#else\n    {\n        U0[uint2(1, 1)] = c;\n    }\n#endif\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 1 つの文で組み合わせが上限を超えるマクロを使用しても、上限に収まるマクロは組み合わせて複製することを検証する。
    /// </summary>
    /// <remarks>
    /// SSDSpatialAccumulation.usf の <c>OutputMultiplexedSignal(SignalOutput_UAVs_0, …, SignalOutput_UAVs_3, CONFIG_SIGNAL_OUTPUT_LAYOUT, …)</c> の形。
    /// 以前は 1 つでも上限を超えると、きっかけのマクロのほかはどれも構成ごとの展開に回し、そのシンボルを並べ直していた。
    /// 2 通りのマクロを 5 つ使用すると組み合わせは 32 通りで、上限 (16) を超える。
    /// 上限を超えた最後のマクロ (<c>VE</c>) だけを構成ごとの展開に回し、そのシンボルの木だけを作る。
    /// </remarks>
    [Fact]
    public void 上限を超えるマクロだけを組み合わせから外して複製する()
    {
        System.Text.StringBuilder source = new();

        foreach (string name in new[] { "A", "B", "C", "D", "E" })
        {
            source.Append($"#pragma multi_compile _ _{name}\n");
        }

        source.Append("float V0;\n");

        foreach (string name in new[] { "A", "B", "C", "D", "E" })
        {
            source.Append($"#ifdef _{name}\nfloat V{name};\n#else\n#define V{name} V0\n#endif\n");
        }

        source.Append("float F()\n{\n    return VA + VB + VC + VD + VE;\n}\n");
        ShaderCompilation compilation = Compile(source.ToString());

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("_E", DescribeVariants(compilation));
        Assert.Contains("return VA + VB + VC + VD + V0 ;", string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text)), StringComparison.Ordinal);
    }

    /// <summary>
    /// 仮引数の型のマクロを条件で書き分け、本体の <c>#else</c> に <c>#error</c> を書いた関数を、定義ごとに複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSignalBufferEncoding.ush の <c>SampleCompressedMultiplexedSignals(FSSDTexture2D SignalBuffer0, …)</c> の形。
    /// 単位の終わりを探すときに <c>#error</c> で諦め、型のマクロの定義の条件のシンボルの木を作っていた。
    /// </remarks>
    [Fact]
    public void 本体にerrorを含む関数も型のマクロの定義ごとに複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _UINT\n#ifdef _UINT\n#define TEX Texture2D<uint2>\n#else\n#define TEX Texture2D\n#endif\n"
            + "float4 Sample(TEX t, int3 c)\n{\n#if defined(_UINT)\n    return float4(t.Load(c), 0, 0);\n#else\n    return t.Load(c);\n#endif\n#if defined(_UINT) && !defined(_UINT)\n#error bad\n#endif\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Empty(compilation.ErrorConfigurations);
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains("Sample ( Texture2D < uint2 > t", text, StringComparison.Ordinal);
        Assert.Contains("Sample ( Texture2D t", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 仮引数の型のマクロを条件で書き分け、関数の頭の後ろで本体を書き分ける関数を、定義ごとに複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSpatialKernel.ush の <c>AccumulateSquare3x3Kernel(…, FSSDTexture2D SignalBuffer0, …)</c> の形。
    /// 本体を <c>#if CONFIG_ENABLE_WAVE_BROADCAST</c> / <c>{ … }</c> / <c>#else</c> / <c>{ }</c> / <c>#endif</c> と書き分ける。
    /// </remarks>
    [Fact]
    public void 本体を書き分ける関数も型のマクロの定義ごとに複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _UINT\n#pragma multi_compile _ _WAVE\n#ifdef _UINT\n#define TEX Texture2D<uint2>\n#else\n#define TEX Texture2D\n#endif\n"
            + "float4 Sample(TEX t, int3 c)\n#ifdef _WAVE\n{\n    return float4(t.Load(c).xy, 0, 0);\n}\n#else\n{\n    return 0;\n}\n#endif\n"
            + "float4 Other() { return 1; }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains("Sample ( Texture2D < uint2 > t", text, StringComparison.Ordinal);
        Assert.Contains("Sample ( Texture2D t", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// ヘッダの最後の関数 (後ろにトークンが存在しない) も、型のマクロの定義ごとに複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSpatialKernel.ush の <c>AccumulateKernel</c> の形。単位の終わりの <c>}</c> の後ろにトークンが存在せず、終わりが見つからなかった。
    /// </remarks>
    [Fact]
    public void ヘッダの最後の関数も型のマクロの定義ごとに複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _UINT\n#pragma multi_compile _ _TWICE\n#ifdef _UINT\n#define TEX Texture2D<uint2>\n#else\n#define TEX Texture2D\n#endif\n"
            + "#include \"Lib.hlsl\"\nfloat4 F(TEX t) { return Sample(t, int3(0, 0, 0)); }\n",
            ("Lib.hlsl", "float4 Sample(TEX t, int3 c)\n{\n    float4 v = 0;\n#ifdef _TWICE\n    v = 2;\n#endif\n    return v;\n}"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// <c>else</c> で書き分けた <c>if</c> 文の続きを、さらに <c>else</c> で書き分ける領域も、構文が成り立つように並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の MotionBlurApply.usf の形。最初の領域 (<c>else</c> と <c>else if (b)</c>) は、前の <c>if</c> 文ごと分岐に複製して並べる。
    /// 後ろの領域の <c>else</c> は、<c>!_MODE_A</c> の側の複製 (<c>else if (b) { … }</c>) に続く。
    /// 以前は最初の領域を並べず、後ろの領域も並べなかった (<c>else { … } else { … }</c> が続くと構文として成り立たない)。
    /// </remarks>
    [Fact]
    public void elseで書き分けたif文の続きのelseも構文が成り立つように並べる()
    {
        const string Source =
            "#pragma multi_compile _MODE_A _MODE_B\n"
            + "float F(bool a, bool b)\n{\n    float x = 0;\n    if (a)\n    {\n        x = 1;\n    }\n"
            + "#if defined(_MODE_A)\n    else\n#else\n    else if (b)\n#endif\n    {\n        x = 2;\n    }\n"
            + "#if !defined(_MODE_A)\n    else\n    {\n        x = 3;\n    }\n#endif\n    return x;\n}\n";
        ShaderCompilation compilation = Compile(Source);

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.SymbolVariants.SelectMany(v => v.Tree.Diagnostics));
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);

        // 後ろの領域の else は、else if (b) { … } の後ろに続く。
        string text = string.Join(" ", compilation.Programs[0].Tree.PreprocessResult.Tokens.Select(t => t.Text));
        Assert.Contains("else if ( b ) { x = 2 ; } else { x = 3 ; }", text, StringComparison.Ordinal);
    }

    [Fact]
    public void キーワードごとに書き分けたマクロの本体の条件は定義の条件と合わせて並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile LOW HIGH\n#pragma multi_compile _ _REJECT\n#ifdef LOW\n#define REJECTION (defined(_REJECT) && 0)\n#else\n#define REJECTION defined(_REJECT)\n#endif\n#if REJECTION\nfloat _Rejected;\n#else\nfloat _Kept;\n#endif");

        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_REJECT");
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(
            SymbolCondition.Symbol("LOW", false).And(SymbolCondition.Symbol("_REJECT")),
            ConditionOfDeclaration(compilation, "_Rejected"));
    }

    /// <summary>
    /// マクロの本体を通してキーワードを見る条件を読めなかったら、そのキーワードも並べられなかったと数えることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の TemporalAntiAliasing.shader は <c>#define VELOCITY_REJECTION (defined(ENABLE_MV_REJECTION) &amp;&amp; 0)</c> を
    /// 品質のキーワードごとに書き分け、<c>#if VELOCITY_REJECTION</c> で見る。行に <c>ENABLE_MV_REJECTION</c> は現れない。
    /// その形は本体を条件として解析でき、算術を含む本体もキーワードの値を列挙して読めるので、ここでは関数形式で書き分けたマクロにする。
    /// </remarks>
    [Fact]
    public void マクロの本体を通して見るキーワードも並べられなかったと数える()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile LOW HIGH\n#pragma multi_compile _ _REJECT\n#ifdef LOW\n#define REJECTION(k) (defined(_REJECT) * 0 * k)\n#else\n#define REJECTION(k) (defined(_REJECT) * k)\n#endif\nfloat F() {\n#if REJECTION(2)\n    return 1;\n#else\n    return 0;\n#endif\n}");

        Assert.Contains(
            compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines,
            d => d.Symbol == "_REJECT" && d.Reason == BothBranchDeclineReason.UnreadableCondition);
        Assert.Contains("_REJECT", DescribeVariants(compilation), StringComparison.Ordinal);
    }

    /// <summary>
    /// キーワードで書き分けたマクロを算術で使用する条件を、キーワードの値を列挙して読むことを検証する。
    /// </summary>
    /// <remarks>
    /// <c>*</c> を含む本体は、式の形では条件として解析できない。定義の条件 (<c>LOW</c>・<c>!LOW</c>) と <c>_REJECT</c> の値の組み合わせごとに評価すれば、
    /// 分岐が通る構成 (<c>!LOW &amp;&amp; _REJECT</c>) が決まる。以前は読めないとして並べず、<c>_REJECT</c> の構成を作っていた。
    /// </remarks>
    [Fact]
    public void 書き分けたマクロを算術で使用する条件はキーワードの値を列挙して読む()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile LOW HIGH\n#pragma multi_compile _ _REJECT\n#ifdef LOW\n#define REJECTION (defined(_REJECT) * 0)\n#else\n#define REJECTION (defined(_REJECT) * 2)\n#endif\n#if REJECTION\nfloat _Rejected;\n#else\nfloat _Kept;\n#endif");

        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_REJECT");
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(
            SymbolCondition.Symbol("LOW", false).And(SymbolCondition.Symbol("_REJECT")),
            ConditionOfDeclaration(compilation, "_Rejected"));
    }

    [Fact]
    public void 別のカーネルの指定で読み飛ばす分岐のキーワードは展開しない()
    {
        // KFinal のカーネルでは MAX_Z が定義されず、_PLANAR の分岐はどの構成でも読まれない (HDRP の GenerateMaxZ.compute の形)。
        ShaderCompilation compilation = Compile(
            "#pragma kernel KMax MAX_Z=1\n#pragma kernel KFinal\n#pragma multi_compile _ _PLANAR\nRWStructuredBuffer<float> R;\n#if MAX_Z\nfloat Depth() {\n#ifdef _PLANAR\n    return 1;\n#else\n    return 2;\n#endif\n}\n[numthreads(1,1,1)] void KMax(uint id : SV_DispatchThreadID) { R[id] = Depth(); }\n#endif\n[numthreads(1,1,1)] void KFinal(uint id : SV_DispatchThreadID) { R[id] = 0; }");

        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 取り込むヘッダを切り替え、ヘッダごとに違う中身で定義したマクロをコードで使用する形を検証する。
    /// </summary>
    /// <remarks>
    /// <b>使用する文を、ヘッダの定義ごとに複製する (巻き上げ)。</b>
    /// 取り込みを並べると、ヘッダの <c>#define</c> は並べた分岐の条件付きで覚える。
    /// 以前は条件しか覚えておらず、コードで使用するとそのシンボルを並べ直して構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void 取り込むヘッダを切り替えてマクロを使用する文は定義ごとに複製する()
    {
        // 08: ヘッダごとに同じ名前のマクロを違う中身で定義していて、それをコードで使う。
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#ifdef _A\n#include \"inc_a.hlsl\"\n#else\n#include \"inc_b.hlsl\"\n#endif\nfloat F() { return VALUE_FROM_HEADER; }",
            ("inc_a.hlsl", "#define VALUE_FROM_HEADER 1\n"),
            ("inc_b.hlsl", "#define VALUE_FROM_HEADER 2.0\n"));

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(
            [SymbolCondition.Symbol("_A"), SymbolCondition.Symbol("_A").Negate()],
            compilation.Programs[0].Tree.PreprocessResult.ConditionalRegions.Where(r => r.IsHoisted).Select(r => r.Condition));
    }

    [Fact]
    public void インクルードガードの中のキーワードの分岐は並べる()
    {
        // 13: ヘッダはほぼすべてインクルードガードで囲まれている。
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#include \"guard.hlsl\"\nfloat F() { return G(); }",
            ("guard.hlsl", "#ifndef GUARD_H\n#define GUARD_H\nfloat G() {\n#ifdef _A\n    return 1;\n#else\n    return 2;\n#endif\n}\n#endif\n"));

        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 解析するファイルが宣言したキーワードで、ヘッダの機能だけを切り替える形を検証する。
    /// </summary>
    /// <remarks>
    /// <c>.shader</c> で <c>#pragma multi_compile _ _FOG_ON</c> を宣言し、共通の <c>.hlsl</c> の中身だけを切り替える運用がある。
    /// 解析するファイルには <c>_FOG_ON</c> の条件が 1 つも無い。
    /// ヘッダの分岐を並べられないなら、キーワードを有効にした構成を作らないと、その側はどの木にも載らない。
    /// </remarks>
    [Fact]
    public void ヘッダの条件でしか使わないキーワードの両側を読む()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _FOG_ON\n#include \"Fog.hlsl\"\nhalf4 Frag(half4 c) { return ApplyFog(c); }",
            ("Fog.hlsl", "#ifndef FOG_INCLUDED\n#define FOG_INCLUDED\n#ifdef _FOG_ON\nhalf4 ApplyFog(half4 c\n#else\nhalf4 ApplyFog(half4 c, float d\n#endif\n) { return c; }\n#endif\n"));

        Assert.Equal([1, 2], ParameterCounts(compilation, "ApplyFog").Order());
    }

    /// <summary>
    /// ヘッダの分岐で定義したマクロを、条件の中でだけ使う形を検証する。
    /// </summary>
    /// <remarks>
    /// <c>#ifdef _A</c> の中の <c>#define USE_A</c> は、<c>_A</c> のときだけ定義される。
    /// その条件を覚えていれば、後の <c>#if defined(USE_A)</c> を「<c>_A</c> のとき」と読めるので、両方の分岐を並べられる。
    /// </remarks>
    [Fact]
    public void ヘッダの分岐で定義して条件でだけ使うマクロは並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#include \"Features.hlsl\"\nfloat F() { return 0; }",
            ("Features.hlsl", "#ifndef FEATURES_INCLUDED\n#define FEATURES_INCLUDED\n#ifdef _A\n#define USE_A 1\n#endif\n#if defined(USE_A)\nfloat4 _OnlyWithA;\n#endif\n#endif\n"));

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(SymbolCondition.Symbol("_A"), ConditionOfDeclaration(compilation, "_OnlyWithA"));
    }

    /// <summary>
    /// 並べた分岐で 0 に定義し直したキーワードを値として読む (<c>#if X</c>) ときは、その分岐では成り立たない。
    /// </summary>
    /// <remarks>
    /// Unreal の MobileBasePassPixelShader.usf は、エンジンが定義する <c>MOBILE_TRANSLUCENT_COLOR_TRANSMITTANCE_*_BLENDING</c> を、
    /// 色を透過しないマテリアルの分岐 (<c>#else</c>) で 0 に定義し直す。以前は定義されているかで読み、その分岐でも <c>#if</c> が成り立つことにして、
    /// 書き分けた <c>OutColor</c> を二重の宣言と報告していた (CF0314)。<c>defined(X)</c> は、これまでどおり定義されているかで読む。
    /// </remarks>
    [Fact]
    public void 並べた分岐で0に定義し直したキーワードを値として読む()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma multi_compile _ _THIN
            #pragma multi_compile _ _DUAL
            #if _THIN
            #else
            #define _DUAL 0
            #endif
            #if _DUAL
            float4 _OnlyDual;
            #endif
            #if defined(_DUAL)
            float4 _DefinedDual;
            #endif
            """);

        Assert.Equal("_DUAL && _THIN", compilation.GetConditionMap().Simplify(ConditionOfDeclaration(compilation, "_OnlyDual")).ToString());
        Assert.Equal("(_DUAL) || (!_THIN)", compilation.GetConditionMap().Simplify(ConditionOfDeclaration(compilation, "_DefinedDual")).ToString());
    }

    /// <summary>
    /// ヘッダの分岐で定義したマクロで、別のマクロの中身を切り替える形を検証する。
    /// </summary>
    /// <remarks>
    /// URP のヘッダは <c>DOTS_INSTANCING_ON</c> から <c>UNITY_DOTS_INSTANCING_ENABLED</c> を導き、
    /// それを見て <c>SAMPLE_TEXTURE2D_LIGHTMAP</c> の引数の個数を切り替える。
    /// 導く側を並べても、切り替える側を既定の構成で正しく選べなければならない。
    /// </remarks>
    [Fact]
    public void ヘッダの分岐で導いたマクロで中身を切り替えても既定の構成を崩さない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ DOTS_ON\n#include \"Lightmap.hlsl\"\nfloat F() { return SAMPLE_LM(1, 2, 3); }",
            ("Lightmap.hlsl", "#ifndef LM_INCLUDED\n#define LM_INCLUDED\n#ifdef DOTS_ON\n#define DOTS_ENABLED\n#endif\n#if defined(DOTS_ENABLED)\n#define SAMPLE_LM(a, b, c, d) Sample4(a, b, c, d)\n#else\n#define SAMPLE_LM(a, b, c) Sample3(a, b, c)\n#endif\n#endif\n"));

        Assert.Empty(compilation.Programs[0].Diagnostics);
    }

    /// <summary>
    /// 古いキーワードが新しいキーワードの名前を定義する形を検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit は、廃止した <c>_ENABLESPECULAROCCLUSION</c> が有効なら
    /// <c>_SPECULAR_OCCLUSION_FROM_BENT_NORMAL_MAP</c> を定義して、新しいコードを通す。
    /// 新しいキーワードの分岐は「新しいキーワードか古いキーワードのとき」に存在する。
    /// </remarks>
    [Fact]
    public void キーワードの名前を別のキーワードで定義する形は条件を足し合わせて並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _OLD_FEATURE\n#pragma multi_compile _ _NEW_FEATURE\n#ifdef _OLD_FEATURE\n#define _NEW_FEATURE\n#endif\n#ifdef _NEW_FEATURE\nfloat4 _WithFeature;\n#endif\nfloat F() { return 0; }");

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(
            SymbolCondition.Symbol("_NEW_FEATURE").Or(SymbolCondition.Symbol("_OLD_FEATURE")),
            ConditionOfDeclaration(compilation, "_WithFeature"));
    }

    /// <summary>
    /// ヘッダの並べた分岐の中の <c>#undef</c> を、条件として扱えないものとして並べ直すことを検証する。
    /// </summary>
    /// <remarks>
    /// 「<c>_A</c> のときは定義されていない」は、定義がある条件を足し合わせても書けない。
    /// 並べたままにすると <c>X</c> がどの構成でも消え、<c>_WithX</c> がどの構成にも無いことになる。
    /// </remarks>
    [Fact]
    public void ヘッダの並べた分岐でマクロを消すなら並べずに展開し直す()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#include \"Undef.hlsl\"\n#ifdef _A\nfloat4 _RootA;\n#endif\nfloat F() { return 0; }",
            ("Undef.hlsl", "#ifndef UNDEF_INCLUDED\n#define UNDEF_INCLUDED\n#define X 1\n#ifdef _A\n#undef X\n#endif\n#if defined(X)\nfloat4 _WithX;\n#endif\n#endif\n"));

        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOfDeclaration(compilation, "_WithX"));
    }

    /// <summary>
    /// 並べられなかったキーワードで定義したマクロを、ヘッダの条件で見る形を検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.shader は <c>#ifdef _HEIGHTMAP</c> の中で <c>_CONSERVATIVE_DEPTH_OFFSET</c> を定義し、
    /// core の D3D11.hlsl がそれを見て <c>SV_POSITION_QUALIFIERS</c> を <c>#undef</c> して定義し直す。
    /// <para>
    /// ヘッダの <c>#ifdef _CONSERVATIVE</c> は <c>_HEIGHTMAP</c> の条件として並べ、その中の <c>#undef</c> は、それまでの定義の条件を縮める。
    /// <c>QUALIFIERS</c> を使用する <c>struct V</c> は、定義ごとに複製する。
    /// 既定の木のマクロ表には、既定の構成 (<c>_HEIGHTMAP</c> が無効) の定義が入る。
    /// </para>
    /// <para>
    /// 以前は、並べた分岐の <c>#undef</c> を条件として書けないとして <c>_HEIGHTMAP</c> を並べ直し、構成を作っていた。
    /// </para>
    /// </remarks>
    [Fact]
    public void ヘッダの並べた分岐のundefは定義の条件を縮めて使用する文を複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma shader_feature_local _HEIGHTMAP\n#pragma shader_feature_local _OTHER\n#ifdef _HEIGHTMAP\n#define _CONSERVATIVE\n#endif\n#include \"Api.hlsl\"\nstruct V { QUALIFIERS float4 p : SV_Position; };\nfloat F() { return 0; }",
            ("Api.hlsl", "#ifndef API_INCLUDED\n#define API_INCLUDED\n#define QUALIFIERS\n#ifdef _CONSERVATIVE\n#undef QUALIFIERS\n#define QUALIFIERS linear\n#endif\n#endif\n"));

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;

        Assert.Empty(result.Macros["QUALIFIERS"].Body);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(
            [SymbolCondition.Symbol("_HEIGHTMAP", false), SymbolCondition.Symbol("_HEIGHTMAP")],
            result.ConditionalRegions.Where(r => r.IsHoisted).Select(r => r.Condition));
        Assert.Equal(
            SymbolCondition.Symbol("_HEIGHTMAP"),
            result.ConditionalRegions.Single(r => r.IsHoisted && result.Tokens.Skip(r.Start).Take(r.Length).Any(t => t.Text == "linear")).Condition);
    }

    /// <summary>
    /// 並べてよい領域を、取り込んだヘッダの中でも位置で決めることを検証する。
    /// </summary>
    /// <remarks>
    /// バリアントは既定の構成が並べた領域だけを並べる。ヘッダの判断もマクロの状態で変わるので、
    /// ヘッダの領域も記録と制限の対象にする。
    /// </remarks>
    [Fact]
    public void 並べてよい領域はヘッダの中でも位置で決める()
    {
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = ["_A"],
            ConfigurationSymbols = ["_A"],
            IncludeResolver = new InMemoryIncludeResolver(new Dictionary<string, string>
            {
                ["H.hlsl"] = "float4 _Common;\n#ifdef _A\nfloat4 _WithA;\n#endif\n",
            }),
        };

        SourceText root = SourceText.From("#include \"H.hlsl\"\nfloat4 _Root;\n", "Root.hlsl");

        PreprocessResult free = new ShaderPreprocessor(options).Preprocess(root);
        PreprocessResult same = new ShaderPreprocessor(
            options with { MergeOnlyRegions = new MergedRegionSet(free.MergedRegions) }).Preprocess(root);
        PreprocessResult none = new ShaderPreprocessor(
            options with { MergeOnlyRegions = new MergedRegionSet([]) }).Preprocess(root);

        Assert.Contains(free.MergedRegions, r => r.FilePath.EndsWith("H.hlsl", StringComparison.Ordinal));
        Assert.Contains(same.Tokens, t => t.Text == "_WithA");
        Assert.DoesNotContain(none.Tokens, t => t.Text == "_WithA");
        Assert.Contains(
            none.BothBranchDeclines,
            d => d.Symbol == "_A" && d.Reason == BothBranchDeclineReason.OutsideDefaultMergedRegions);
    }

    /// <summary>
    /// バリアントが、キーワードで導いたマクロの条件を既定の構成と同じに読むことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.shader は <c>#if !defined(_DISABLE_SSR_TRANSPARENT)</c> の中で <c>WRITE_NORMAL_BUFFER</c> を定義し、
    /// <c>#ifdef WRITE_NORMAL_BUFFER</c> で取り込むヘッダを切り替える。
    /// バリアントがマクロの条件を覚えずに展開すると、その分岐を並べず、関係の無いキーワードのバリアントでも
    /// 既定の木との違いが出て、そのキーワードの否定が条件に付く。
    /// </remarks>
    [Fact]
    public void バリアントもキーワードで導いたマクロの条件を覚えて並べる()
    {
        ShaderCompilation compilation = CompileWithoutHoisting(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#if !defined(_B)\n#define WNB\n#endif\n#ifdef WNB\nfloat4 _WithWnb;\n#else\nfloat4 _WithoutWnb;\n#endif\nfloat F() {\n    float m\n#ifdef _A\n        = 1\n#else\n        = 2\n#endif\n        ;\n    return m;\n}");

        Assert.Equal("_A", DescribeVariants(compilation));
        Assert.Equal(SymbolCondition.Symbol("_B"), ConditionOfDeclaration(compilation, "_WithoutWnb"));
        Assert.Equal(SymbolCondition.Symbol("_B", false), ConditionOfDeclaration(compilation, "_WithWnb"));
    }

    /// <summary>関数 2 つが、それぞれ別のキーワードで文の途中から分かれるコード。</summary>
    private const string TwoIndependentSplits =
        "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n"
        + "float F() {\n    float m\n#ifdef _A\n        = 1\n#else\n        = 2\n#endif\n        ;\n    return m;\n}\n"
        + "float G() {\n    float n\n#ifdef _B\n        = 3\n#else\n        = 4\n#endif\n        ;\n    return n;\n}";

    /// <summary>木の中から、その名前の変数の宣言を探す。</summary>
    /// <param name="program">対象の木。</param>
    /// <param name="name">変数の名前。</param>
    /// <returns>見つかった宣言。</returns>
    private static VariableDeclarationSyntax FindDeclaration(AnalyzedProgram program, string name)
        => program.Tree.Root.DescendantNodesAndSelf()
            .OfType<VariableDeclarationSyntax>()
            .First(d => d.Variables.Any(v => v.Name == name));

    /// <summary>
    /// 互いに関係しないキーワードを 1 つの構成にまとめ、違いごとにそのキーワードの条件を付けることを検証する。
    /// </summary>
    /// <remarks>
    /// まとめた木の <c>float m = 1</c> は <c>_A</c> だけで現れる。論理積 (<c>_A かつ _B</c>) を付けると、
    /// <c>_A</c> だけを有効にした構成にこの宣言が無いことになる。
    /// </remarks>
    [Fact]
    public void 互いに関係しないキーワードは1つの構成にまとめる()
    {
        ShaderCompilation compilation = CompileWithoutHoisting(TwoIndependentSplits);

        Assert.Equal("{_A,_B}", DescribeVariants(compilation));

        AnalyzedProgram packed = compilation.SymbolVariants[0];
        Semantics.Conditional.ConditionMap map = compilation.GetConditionMap();

        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOfDeclaration(compilation, "m"));
        Assert.Equal(SymbolCondition.Symbol("_B", false), ConditionOfDeclaration(compilation, "n"));
        Assert.Equal(SymbolCondition.Symbol("_A"), map.GetCondition(FindDeclaration(packed, "m")));
        Assert.Equal(SymbolCondition.Symbol("_B"), map.GetCondition(FindDeclaration(packed, "n")));
    }

    /// <summary>
    /// 一方のキーワードの違いが、もう一方の違いで使う名前を宣言するならまとめないことを検証する。
    /// </summary>
    /// <remarks>
    /// <c>_A</c> だけを有効にした構成では <c>_Extra</c> が宣言されておらず、コンパイルできない。
    /// まとめた木では <c>_B</c> が <c>_Extra</c> を宣言するので、その誤りが隠れる。
    /// </remarks>
    [Fact]
    public void 一方が宣言する名前をもう一方が使うならまとめない()
    {
        ShaderCompilation compilation = CompileWithoutHoisting(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n"
            + "float4\n#ifdef _B\n    _Extra\n#else\n    _Other\n#endif\n    ;\n"
            + "float F() {\n    float m\n#ifdef _A\n        = _Extra.x\n#else\n        = 2\n#endif\n        ;\n    return m;\n}");

        Assert.Equal("_A / _B", DescribeVariants(compilation));
    }

    [Fact]
    public void 同じ関数の中で変わるキーワードはまとめない()
    {
        // _B が同じ関数に return を足すと、_A だけのときの誤り (戻り値が無いなど) が隠れうる。
        ShaderCompilation compilation = CompileWithoutHoisting(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n"
            + "float F() {\n    float m\n#ifdef _A\n        = 1\n#else\n        = 2\n#endif\n        ;\n"
            + "    float n\n#ifdef _B\n        = 3\n#else\n        = 4\n#endif\n        ;\n    return m + n;\n}");

        Assert.Equal("_A / _B", DescribeVariants(compilation));
    }

    [Fact]
    public void まとめないように設定すれば1つずつ展開する()
    {
        ShaderCompilation compilation = CompileWithoutHoisting(TwoIndependentSplits, new SemanticsOptions { PackIndependentSymbols = false });

        Assert.Equal("_A / _B", DescribeVariants(compilation));
    }

    [Fact]
    public void 分岐の中でマクロを定義するキーワードはまとめない()
    {
        // _A を有効にすると VALUE の中身が変わり、使う側の文は _A の連なりの外にある。
        // #undef してから定義し直しているので、使う文を定義ごとに複製 (条件の巻き上げ) することもできない。
        ShaderCompilation compilation = CompileWithoutHoisting(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#define VALUE 2.0\n#ifdef _A\n#undef VALUE\n#define VALUE 1\n#endif\n"
            + "float F() { return VALUE; }\n"
            + "float G() {\n    float n\n#ifdef _B\n        = 3\n#else\n        = 4\n#endif\n        ;\n    return n;\n}");

        Assert.Equal("_A / _B", DescribeVariants(compilation));
    }

    [Fact]
    public void キーワードで導いたマクロを条件でだけ使うキーワードはまとめる()
    {
        // USE_A は条件でしか使わない。#ifdef USE_A の連なりは _A を見ていることになり、違いのキーワードを決められる。
        ShaderCompilation compilation = CompileWithoutHoisting(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define USE_A\n#endif\n"
            + "float F() {\n    float m\n#ifdef USE_A\n        = 1\n#else\n        = 2\n#endif\n        ;\n    return m;\n}\n"
            + "float G() {\n    float n\n#ifdef _B\n        = 3\n#else\n        = 4\n#endif\n        ;\n    return n;\n}");

        Assert.Equal("{_A,_B}", DescribeVariants(compilation));

        // 既定の構成は USE_A が無い側 (= 2) を読む。並べた #define が効いたまま読むと = 1 の側になる。
        Assert.Equal(SymbolCondition.Symbol("_A", false), ConditionOfDeclaration(compilation, "m"));
        Assert.Equal(
            SymbolCondition.Symbol("_A"),
            compilation.GetConditionMap().GetCondition(FindDeclaration(compilation.SymbolVariants[0], "m")));
    }

    /// <summary>
    /// 並べなかった <c>#elif</c> に <c>defined</c> 無しで書いたキーワードも、条件に現れたものとして数えることを検証する。
    /// </summary>
    /// <remarks>
    /// core の FunctionTestsWave.compute は <c>#if EMULATE_WAVE_SIZE_8 ... #elif EMULATE_WAVE_SIZE_16</c> の形で見る。
    /// 並べなかった <c>#elif</c> の名前は記録されず、「条件のどこにも現れない」(CF0202) と報告され、
    /// そのキーワードを有効にした構成も作られなかった。
    /// </remarks>
    [Fact]
    public void 並べなかったelifに書いたキーワードも条件に現れたものとして展開する()
    {
        ShaderCompilation compilation = CompileWithoutHoisting(
            "#pragma multi_compile _ _A _B\nfloat F() {\n    float m\n#if _A\n        = 1\n#elif _B\n        = 2\n#else\n        = 3\n#endif\n        ;\n    return m;\n}");

        Assert.Contains(compilation.Programs[0].Tree.PreprocessResult.ConditionalIdentifiers, t => t.Text == "_B");
        Assert.Equal("_A / _B", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べ直しのために外したキーワードで、条件がヘッダにしか無いものも、有効にした構成を作ることを検証する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 並べる対象から外したキーワードの条件は、並べられなかったとも記録されない。
    /// 解析しているファイルに条件が無いと、候補のどこにも入らず、何も伝えずに調べないままになっていた。
    /// </para>
    /// <para>
    /// 今は、ヘッダが <c>#ifdef _A</c> の中で定義した <c>V</c> を使用する文を、定義が存在する構成と存在しない構成に複製するので、並べ直さない。
    /// ヘッダの <c>_A</c> の分岐も既定の木に並ぶ。
    /// </para>
    /// </remarks>
    [Fact]
    public void 並べ直しで外したキーワードは条件がヘッダにしか無くても展開する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#include \"Def.hlsl\"\n#include \"Use.hlsl\"\nfloat F() { return V; }",
            ("Def.hlsl", "#ifndef DEF_INCLUDED\n#define DEF_INCLUDED\n#ifdef _A\n#define V 1\n#endif\n#endif\n"),
            ("Use.hlsl", "#ifndef USE_INCLUDED\n#define USE_INCLUDED\n#ifdef _A\nfloat4 _HeaderA;\n#endif\n#endif\n"));

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(SymbolCondition.Symbol("_A"), ConditionOfDeclaration(compilation, "_HeaderA"));
        Assert.Equal(
            [SymbolCondition.Symbol("_A"), SymbolCondition.Symbol("_A", false)],
            compilation.Programs[0].Tree.PreprocessResult.ConditionalRegions.Where(r => r.IsHoisted).Select(r => r.Condition));
    }

    /// <summary>
    /// バリアントにしか無いノードに、そのバリアントが並べた分岐の条件も付くことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の LutBuilder3D.compute は、<c>TONEMAPPING_ACES_APPROX</c> の木でだけ現れる呼び出しが
    /// 並べた <c>#ifdef HDR_COLORSPACE_CONVERSION</c> の中にある。並べた範囲を既定の木からしか集めていなかったため、
    /// 呼び出しに <c>HDR_COLORSPACE_CONVERSION</c> が付かず、その定義が無い構成があると誤って報告していた (CF0311)。
    /// </remarks>
    [Fact]
    public void バリアントにしか無いノードにもその木で並べた分岐の条件が付く()
    {
        // A_ON をコードで使うので _A は並べずに展開し直す (条件の巻き上げを切る。巻き上げると、使用する文を定義の有無で複製して並べる)。
        // _A の木にしか #ifdef _H の中身が無い。
        ShaderCompilation compilation = CompileWithoutHoisting(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _H\n#ifdef _A\n#define A_ON 1\n#endif\nfloat G() { return A_ON; }\n"
            + "float F() {\n    float m = 0;\n#ifdef _H\n#ifdef _A\n    float k = 5;\n#endif\n#endif\n    return m;\n}");

        AnalyzedProgram onlyA = compilation.SymbolVariants.Single(v => v.EnabledSymbols.SequenceEqual(["_A"]));

        Assert.Equal(
            SymbolCondition.Symbol("_A").And(SymbolCondition.Symbol("_H")),
            compilation.GetConditionMap().GetCondition(FindDeclaration(onlyA, "k")));
    }

    [Fact]
    public void 違いのキーワードを決められなければ1つずつ展開し直す()
    {
        // 1 つの文が _A と _B の両方で変わる。まとめた木の違いは、どちらのものとも言えない。
        ShaderCompilation compilation = CompileWithoutHoisting(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n"
            + "float F() {\n    float m = 0\n#ifdef _A\n        + 1\n#endif\n#ifdef _B\n        + 2\n#endif\n        ;\n    return m;\n}");

        Assert.Equal("_A / _B", DescribeVariants(compilation));
        Assert.Empty(compilation.UnexploredSymbols);
    }

    [Fact]
    public void 使い回したヘッダでも定義がある条件を覚えている()
    {
        // ヘッダの展開結果は、別のファイルの解析でも使い回す。そのときも条件付きの定義を当て直す。
        const string code = "#pragma multi_compile _ _A\n#include \"Features.hlsl\"\n#if defined(USE_A)\nfloat4 _OnlyWithA;\n#endif\nfloat F() { return 0; }";

        SemanticsOptions options = new()
        {
            IncludeResolver = new InMemoryIncludeResolver(new Dictionary<string, string>
            {
                ["Features.hlsl"] = "#ifndef FEATURES_INCLUDED\n#define FEATURES_INCLUDED\n#ifdef _A\n#define USE_A 1\n#endif\n#endif\n",
            }),
            IncludeCache = new IncludeCache(),
        };

        ShaderCompilation first = UnityCompilation.CreateForHlsl(SourceText.From(code, "First.hlsl"), options);
        ShaderCompilation second = UnityCompilation.CreateForHlsl(SourceText.From(code, "Second.hlsl"), options);

        Assert.Equal(SymbolCondition.Symbol("_A"), ConditionOfDeclaration(first, "_OnlyWithA"));
        Assert.Equal(SymbolCondition.Symbol("_A"), ConditionOfDeclaration(second, "_OnlyWithA"));
    }

    /// <summary>
    /// 前の分岐がどの構成でも成り立たない <c>#elif</c> を、最初の <c>#if</c> と同じく並べることを検証する。
    /// </summary>
    /// <remarks>
    /// 前の分岐が構成によらず外れると、その <c>#elif</c> が実際の最初の分岐になる。
    /// 以前は「並べなかった <c>#if</c> に続く <c>#elif</c>」と数え、構成ごとに展開していた。
    /// Shaderlyn が Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush は、頂点ファクトリの番号ごとに
    /// <c>#if SHADERLYN_VERTEX_FACTORY == 0</c> / <c>#elif ... == 1</c> と分けるので、宣言した値より前の分岐はすべてこの形になる。
    /// </remarks>
    [Fact]
    public void 前の分岐がどの構成でも外れる_elif_は最初の分岐として並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\nfloat F() {\n#if defined(NOT_DEFINED_ANYWHERE)\n    return 0;\n#elif defined(_A)\n    return 1;\n#else\n    return 2;\n#endif\n}");

        Assert.Equal("", DescribeVariants(compilation));
        Assert.DoesNotContain(
            compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines,
            d => d.Reason == BothBranchDeclineReason.FollowsUnmergedBranch);
    }

    /// <summary>
    /// 前の分岐をどの構成でも通る <c>#elif</c> の条件のシンボルを、並べなかったと数えないことを検証する。
    /// </summary>
    /// <remarks>
    /// 前の分岐を構成によらず通ると、後ろの <c>#elif</c> にはどの構成でも到達しない。
    /// 以前は「並べなかった <c>#if</c> に続く <c>#elif</c>」と数え、そのシンボルの構成ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 前の分岐をどの構成でも通る_elif_のシンボルは展開し直さない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _B\nfloat F() {\n#if 1\n    return 0;\n#elif defined(_B)\n    return 1;\n#else\n    return 2;\n#endif\n}");

        Assert.Equal("", DescribeVariants(compilation));
        Assert.DoesNotContain(
            compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines,
            d => d.Reason == BothBranchDeclineReason.FollowsUnmergedBranch);
    }

    /// <summary>
    /// 型のマクロで複製した関数の本体の、複製の条件で最初の分岐が決まる 3 つの分岐の連なりを並べることを検証する。
    /// </summary>
    /// <remarks>
    /// 複製の条件が <c>_A</c> のとき、本体の <c>#if defined(_A)</c> は必ず成り立ち、後ろの <c>#elif defined(_B)</c> には到達しない。
    /// 以前はその <c>#elif</c> を「並べなかった <c>#if</c> に続く <c>#elif</c>」と数え、<c>_B</c> の構成ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 型のマクロで複製した関数の本体の3つの分岐の連なりを並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#if defined(_A)\n#define T float3\n#else\n#define T float4\n#endif\n"
            + "float F(T v)\n{\n#if defined(_A)\n    return v.x;\n#elif defined(_B)\n    return v.y;\n#else\n    return v.w;\n#endif\n}\n"
            + "float4 Frag() : SV_Target { return F(1); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains("F ( float3 v ) { return v . x ; }", text, StringComparison.Ordinal);
        Assert.Contains("return v . y ;", text, StringComparison.Ordinal);
        Assert.Contains("return v . w ;", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 入れ子の領域の後ろに <c>if (…) { … } else</c> を書き、<c>#endif</c> の後ろの文を else の本体にする領域を、文ごと複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の LayeredLitData.hlsl の <c>#if defined(_MAIN_LAYER_INFLUENCE_MODE)</c> / <c>#ifdef _INFLUENCEMASK_MAP</c> … <c>#endif</c> /
    /// <c>if (influenceMask &gt; 0.0f) { … } else</c> / <c>#endif</c> / <c>{ … }</c> の形である。閉じた文の後ろに制御文の頭を書く形
    /// (<c>ConditionalRegionScanner.IsControlHeadRegion</c>) の判定が、分岐の先頭の入れ子の領域で打ち切られ、
    /// 外側の領域を並べず、2 つのキーワードの構成ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 入れ子の領域の後ろでelseで終わる領域を文ごと複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _MODE\n#pragma multi_compile _ _MASK\n"
            + "float F(float a, float b)\n{\n    float r;\n#if defined(_MODE)\n"
            + "    #ifdef _MASK\n    float m = a;\n    #else\n    float m = 1.0;\n    #endif\n"
            + "    if (m > 0.0)\n    {\n        r = a * m;\n    }\n    else\n#endif\n"
            + "    {\n        r = b;\n    }\n    return r;\n}\n"
            + "float4 Frag() : SV_Target { return F(1, 2); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains("if ( m > 0.0 ) { r = a * m ; } else { r = b ; }", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 取り込みを切り替える領域の中で、マクロを <c>#undef</c> して定義し直す形も並べ、使用する文を定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// Unity の UnityInstancing.hlsl の <c>#if defined(UNITY_INSTANCING_ENABLED) || defined(UNITY_DOTS_INSTANCING_ENABLED)</c> の形。
    /// 分岐の中でヘッダを取り込み、<c>#undef UNITY_MATRIX_M</c> / <c>#define UNITY_MATRIX_M …</c> で定義し直す。以前は <c>#undef</c> を含む領域を並べず、構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void 取り込みを切り替える領域でundefして定義し直す形も並べる()
    {
        ShaderCompilation compilation = CompileWithUserHeaders(
            "#pragma multi_compile _ _INST\nfloat4x4 baseM;\n#include \"Inst.hlsl\"\n"
            + "float4 Frag(float4 p : SV_Position) : SV_Target\n{\n    return ToWorld(p);\n}\n",
            ("Inst.hlsl", "#define MATRIX_M baseM\n#if defined(_INST)\n#include \"InstImpl.hlsl\"\n#undef MATRIX_M\n#define MATRIX_M instM\nfloat4 instTint;\n#endif\n"
                + "float4 ToWorld(float4 p)\n{\n    return mul(MATRIX_M, p);\n}\n"),
            ("InstImpl.hlsl", "float4x4 instM;\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains("mul ( instM , p )", text, StringComparison.Ordinal);
        Assert.Contains("mul ( baseM , p )", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// キーワードを添えた <c>#pragma target</c> のキーワードも並べ、<c>SHADER_TARGET</c> をキーワードの条件で読むことを検証する。
    /// </summary>
    /// <remarks>
    /// URP の <c>#pragma target 4.5 DOTS_INSTANCING_ON</c> の形。以前は、有効にすると <c>SHADER_TARGET</c> が変わるキーワードを並べず、
    /// 構成ごとに展開していた。<c>SHADER_TARGET</c> を、キーワードの条件で定義し分けたマクロとして扱う。
    /// </remarks>
    [Fact]
    public void キーワードを添えたtargetのキーワードも並べてSHADER_TARGETを条件で読む()
    {
        ShaderCompilation compilation = Compile(
            "#pragma target 3.5\n#pragma target 4.5 _DOTS\n#pragma multi_compile _ _DOTS\n"
            + "#if SHADER_TARGET >= 45\nfloat4 Extra;\n#endif\n"
            + "float4 Frag() : SV_Target\n{\n#if SHADER_TARGET >= 45\n    return Extra;\n#else\n    return 0;\n#endif\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal("_DOTS", ConditionOfDeclaration(compilation, "Extra").ToString());
    }

    /// <summary>
    /// 取り込みを切り替える領域も、中で定義するマクロの使用をすべて複製できれば並べることを検証する。
    /// </summary>
    /// <remarks>
    /// URP の PostProcessing/Common.hlsl の <c>#if _FXAA</c> の形。分岐の中で <c>FXAA_PC</c> を入れ子の <c>#if</c> で書き分け、別のマクロの本体で参照し、FXAA のヘッダを取り込む。
    /// 以前は取り込みを含む領域を複製の判定の対象にせず、構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void 取り込みを切り替える領域も定義の使用を複製できれば並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _FXAA\n#include \"Common.hlsl\"\nfloat4 Frag() : SV_Target { return Apply(1); }\n",
            ("Common.hlsl", "#if _FXAA\n#if defined(HDR_INPUT)\n#define FXAA_PC 0\n#else\n#define FXAA_PC 1\n#endif\n#define FXAA_PC_CONSOLE !FXAA_PC\n#include \"Fxaa.hlsl\"\n#endif\n"
                + "float4 Apply(float4 c)\n{\n#if _FXAA\n    c = Fxaa(c);\n#endif\n    return c;\n}\n"),
            ("Fxaa.hlsl", "#if FXAA_PC\nfloat4 Fxaa(float4 c) { return c * 0.5; }\n#else\nfloat4 Fxaa(float4 c) { return c; }\n#endif\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 関数の外で、宣言の始まりに関数の頭や属性だけを書き分ける領域を、関数ごと複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// URP の CopyDepthPass.hlsl の <c>#if defined(_OUTPUT_DEPTH)</c> / <c>float frag(…) : SV_Depth</c> / <c>#else</c> / <c>float frag(…) : SV_Target</c> / <c>#endif</c> / <c>{ … }</c> と、
    /// HDRP の ShaderPassFullScreenDebug.hlsl の <c>#if !defined(_DEPTHOFFSET_ON)</c> / <c>[earlydepthstencil]</c> / <c>#endif</c> / <c>void Frag(…) { … }</c> の形。
    /// </remarks>
    [Fact]
    public void 関数の外で宣言の始まりに頭や属性を書き分ける領域を関数ごと複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _OUTPUT_DEPTH\nfloat4 Tint;\n"
            + "#if defined(_OUTPUT_DEPTH)\nfloat frag(float4 p : SV_Position) : SV_Depth\n#else\nfloat frag(float4 p : SV_Position) : SV_Target\n#endif\n{\n    return p.z;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains(": SV_Depth { return p . z ; }", text, StringComparison.Ordinal);
        Assert.Contains(": SV_Target { return p . z ; }", text, StringComparison.Ordinal);

        compilation = Compile(
            "#pragma multi_compile _ _DEPTHOFFSET_ON\nfloat4 Tint;\n"
            + "#if !defined(_DEPTHOFFSET_ON)\n[earlydepthstencil]\n#endif\nvoid Debug(float4 p : SV_Position)\n{\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains("[ earlydepthstencil ] void Debug", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 関数の本体の中で、両方の分岐が if 文のブロックを開く領域を、ブロックが閉じるところまで複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SceneCullingBuildExplicitBounds.usf の <c>#if DO_FULL_REBUILD</c> / <c>… if (CellId &lt; MaxCells) {</c> / <c>#else</c> / <c>… {</c> / <c>#endif</c> の形。
    /// 以前は、括弧の外の領域は制御文の頭などの決まった形だけを書き換え、この形は並べなかった。
    /// </remarks>
    [Fact]
    public void 関数の本体で両方の分岐がブロックを開く領域をブロックが閉じるまで複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _FULL\n"
            + "float F(float a, float b)\n{\n    float r = 0;\n#ifdef _FULL\n    float c = a;\n    if (c > 0)\n    {\n#else\n    float c = b;\n    if (c < 0)\n    {\n        c = -c;\n#endif\n"
            + "        r = c * 2;\n    }\n    return r;\n}\n"
            + "float4 Frag() : SV_Target { return F(1, 2); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains("float c = a ; if ( c > 0 ) { r = c * 2 ; }", text, StringComparison.Ordinal);
        Assert.Contains("float c = b ; if ( c < 0 ) { c = - c ; r = c * 2 ; }", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 複製の中の、並べなかった領域の中でも、複製の条件のシンボルを既定の値に決めずに、文を定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassForward.hlsl の Frag の形。仮引数の MOTION_VECTOR_TARGET (_SURFACE_TYPE_TRANSPARENT で書き分け) のために関数が複製され、
    /// 本体の #ifdef _WRITE_TRANSPARENT_MOTION_VECTOR の中で unity_MotionVectorsParams (DOTS で書き分け) を使用する。
    /// 複製の条件の _SURFACE_TYPE_TRANSPARENT を既定の値 (無効) に決めると、どの定義の複製も成り立たず、文を 1 通りで展開して DOTS を並べ直していた。
    /// 例の <c>#undef</c> は、その領域を並べない領域にするためのもの (HDRP では構成で変わるマクロの呼び出しで並べない)。
    /// </remarks>
    [Fact]
    public void 複製の中の並べなかった領域でも複製の条件のシンボルを既定の値に決めない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _TRANSPARENT\n#pragma multi_compile _ _DOTS\n#ifdef _TRANSPARENT\n#define _WRITE_MV\n#endif\n"
            + "#include \"Packages/com.example/Forward.hlsl\"\n",
            ("Packages/com.example/Forward.hlsl",
                "float4 mvParams;\nfloat4 LoadMvParams() { return 1; }\n#ifdef _DOTS\n#define mvParams LoadMvParams()\n#endif\n"
                + "#ifdef _WRITE_MV\n#define MV_TARGET SV_Target1\n#endif\n"
                + "void Frag(float4 p : SV_Position\n    , out float4 outColor : SV_Target0\n#ifdef _WRITE_MV\n    , out float4 outMV : MV_TARGET\n#endif\n)\n{\n    outColor = 0;\n"
                + "#ifdef _WRITE_MV\n#undef LOCAL_UNUSED\n    bool forceNoMotion = any(mvParams.yw == 0.0);\n    outMV = forceNoMotion ? 0 : 1;\n#endif\n}\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain("_DOTS", compilation.Programs[0].MacroConflictSymbols);
    }

    /// <summary>
    /// マクロの仮引数の名前は、同じ名前の条件付きのマクロを参照するとは数えないことを検証する。
    /// </summary>
    /// <remarks>
    /// URP の GBufferCommon.hlsl の <c>#define GBUFFER_IDX_AFTER(x) GBUFFER_IDX_AFTER_ ## x</c> の形。core の Debug.hlsl が <c>DEBUG_DISPLAY</c> の分岐の中で取り込まれ、
    /// <c>#define x 1</c> / <c>#undef x</c> (文字の形の表) をするので、<c>x</c> は条件付きで定義した名前になる。その <c>x</c> を参照すると数え、
    /// それを使用する GBufferOutput.hlsl の <c>DECL_OPT_GBUFFER_TARGET</c> を呼ぶ構造体のメンバーの <c>#if</c> を並べず、構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void マクロの仮引数の名前は条件付きのマクロの参照と数えない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#include \"G.hlsl\"\nOut Frag() { Out o = (Out)0; return o; }\n",
            ("D.hlsl", "#define x 1\nstatic const int kX = x;\n#undef x\n"),
            ("G.hlsl", "#ifdef _A\n#include \"D.hlsl\"\n#endif\n"
                + "#define IDX_AFTER(x) IDX_AFTER_ ## x\n#define IDX_AFTER_0 1\n#define DECL_SV(idx) SV_Target##idx\n"
                + "#define DECL_OPT(type, name, idx) type name : DECL_SV(IDX_AFTER(idx))\n"
                + "struct Out\n{\n    float4 color : SV_Target0;\n#ifdef _B\n    DECL_OPT(float4, extra, 0);\n#endif\n};\n#undef DECL_SV\n#undef DECL_OPT\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines, d => d.Symbol == "_B");
    }

    /// <summary>
    /// <c>else</c> で始まる単位は複製しないことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassForward.hlsl の <c>Frag</c> の <c>if (…) { … } else if (_DebugFullScreenMode == FULLSCREENDEBUGMODE_TRANSPARENCY_OVERDRAW) { … } else { … }</c> の形。
    /// 書き分けたマクロを <c>else if</c> の条件で使用し、後ろに <c>#if</c> を含むと、<c>}</c> の後ろの文の目印から
    /// <c>else if (…)</c> で始まる単位を定義ごとに複製して並べ、<c>else</c> が 2 つ続いた (CF0001)。
    /// </remarks>
    [Fact]
    public void elseで始まる単位は複製しない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define MODE 1\n#else\n#define MODE 2\n#endif\n"
            + "float F(float a)\n{\n    float r = 0;\n    if (a > 2)\n    {\n        r = 1;\n    }\n    else if (a == MODE)\n    {\n        r = 2;\n    }\n    else\n    {\n"
            + "#ifdef _B\n        r = 3;\n#endif\n        r += 1;\n    }\n    return r;\n}\n"
            + "float4 Frag() : SV_Target { return F(1); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.SymbolVariants.SelectMany(v => v.Tree.Diagnostics));
    }

    /// <summary>
    /// 関数の本体の中で、同じ条件の 2 つの領域でブロックを開閉する形を、ブロックが閉じるところまで複製して並べることを検証する。
    /// </summary>
    /// <remarks>HDRP の ShaderPassForward.hlsl の <c>Frag</c> の <c>#ifdef DEBUG_DISPLAY</c> (171 行目で <c>{</c> を開き、265 行目で閉じる) の形。</remarks>
    [Fact]
    public void 関数の本体で同じ条件の2つの領域でブロックを開閉する形を複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ DEBUG_DISPLAY\n"
            + "float F(float a)\n{\n    float r = 0;\n#ifdef DEBUG_DISPLAY\n    bool view = a > 1;\n    if (!view)\n    {\n#endif\n"
            + "        r = a * 2;\n#ifdef DEBUG_DISPLAY\n    }\n#endif\n    return r;\n}\n"
            + "float4 Frag() : SV_Target { return F(1); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        string text = string.Join(" ", compilation.Programs[0].Tree.Root.DescendantTokens().Select(t => t.Text));
        Assert.Contains("bool view = a > 1 ; if ( ! view ) { r = a * 2 ; }", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 同じ条件の 2 つの領域で、波括弧を開くマクロと閉じるマクロを書き分ける形を、外側の領域の中で組で数えることを検証する。
    /// </summary>
    /// <remarks>
    /// URP の Input.hlsl の <c>#if USE_CLUSTER_LIGHT_LOOP</c> の中の <c>#ifndef LIGHT_SHADOWS_NO_CBUFFER</c> / <c>CBUFFER_START(…)</c> / <c>#endif</c> と、
    /// 同じ条件の <c>CBUFFER_END</c> の領域である。後ろの領域の最後のトークンを書かれたまま見ていたので、
    /// <c>CBUFFER_END</c> (<c>};</c> に展開する) を識別子で終わると数え、外側を並べず、<c>_CLUSTER_LIGHT_LOOP</c> を並べ直していた。
    /// </remarks>
    [Fact]
    public void 同じ条件の2つの領域で波括弧を開閉するマクロを書き分ける形を外側の中で組で数える()
    {
        const string header = """
            #define CBUFFER_START(name) cbuffer name {
            #define CBUFFER_END };
            #if defined(_CLUSTER_LIGHT_LOOP)
            #define USE_CLUSTER_LIGHT_LOOP 1
            #else
            #define USE_CLUSTER_LIGHT_LOOP 0
            #endif
            #if USE_CLUSTER_LIGHT_LOOP
            float urp_ReflProbes_Count;
            #ifndef LIGHT_SHADOWS_NO_CBUFFER
            CBUFFER_START(urp_ReflectionProbeBuffer)
            #endif
            float4 urp_ReflProbes_BoxMax[4];
            #ifndef LIGHT_SHADOWS_NO_CBUFFER
            CBUFFER_END
            #endif
            #endif
            """;

        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _CLUSTER_LIGHT_LOOP\n#include \"Input.hlsl\"\nfloat4 Frag() : SV_Target { return 0; }\n",
            ("Input.hlsl", header));

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
    }

    /// <summary>
    /// 条件付きで定義したマクロを、入れ子の条件や <c>#define</c> の本体で見るだけの領域を並べることを検証する。
    /// </summary>
    /// <remarks>
    /// 指令の行の名前は呼び出しではない。以前は「構成で変わるマクロを呼んでいる」(CallsConfigurationDependentMacro) と数え、
    /// 構成ごとに展開していた (HDRP の ProbeVolume.hlsl の <c>#ifndef PROBE_VOLUMES_L2</c> の中の <c>#ifndef USE_APV_PROBE_OCCLUSION</c>)。
    /// </remarks>
    [Fact]
    public void 条件付きのマクロを入れ子の条件と定義の本体で見るだけの領域は並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#ifdef _A\n#define USE_A\n#define SCALE 2\n#endif\n"
            + "#ifdef _B\n    #ifdef USE_A\n    #define FACTOR SCALE\n    #endif\nfloat4 _WithB;\n#else\nfloat4 _WithoutB;\n#endif\n"
            + "float F() { return 1; }");

        Assert.Equal("", DescribeVariants(compilation));
        Assert.DoesNotContain(
            compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines,
            d => d.Reason == BothBranchDeclineReason.CallsConfigurationDependentMacro);
    }

    /// <summary>
    /// 値の軸で、宣言した値より前の分岐が外れる <c>#elif</c> の連なりを並べることを検証する。
    /// </summary>
    [Fact]
    public void 値の軸で前の値の分岐が外れる_elif_は並べる()
    {
        // 値の軸は、パーミュテーションの設定 (ShaderCompilationBuilder.BlockOptions) と同じく渡す。
        // 既定の構成は、値のどれか 1 つ (最初の値) を定義する (ConfigurationMacros)。生成するファイルの #ifndef は、その値があれば読み飛ばす。
        ImmutableHashSet<string> symbols = ["Q==1", "Q==2"];
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = symbols,
            DeclaredSymbols = symbols,
            ConfigurationSymbols = symbols.Union(VariantValues.Collect(symbols).Keys),
            ValueSymbols = VariantValues.Collect(symbols),
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("Q", "1"),
        };

        SourceText root = SourceText.From(
            "#ifndef Q\n#define Q 1\n#endif\n#if Q == 0\nfloat4 _Zero;\n#elif Q == 1\nfloat4 _One;\n#elif Q == 2\nfloat4 _Two;\n#elif Q == 3\nfloat4 _Three;\n#endif\n",
            "Root.hlsl");

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(root);

        Assert.Empty(result.BothBranchDeclines);
        Assert.Contains(result.Tokens, t => t.Text == "_One");
        Assert.Contains(result.Tokens, t => t.Text == "_Two");
        Assert.DoesNotContain(result.Tokens, t => t.Text == "_Zero");
    }

    /// <summary>
    /// 値の軸を別名のマクロを通して比べる条件も、値を列挙して読むことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSpatialAccumulation.usf は <c>#define CONFIG_SIGNAL_PROCESSING DIM_SIGNAL_PROCESSING</c> と書き、
    /// 取り込む SSDCommon.ush などは <c>#if CONFIG_SIGNAL_PROCESSING == SIGNAL_PROCESSING_REFLECTIONS</c> と比べる。
    /// 以前は条件を読めず、値ごとの構成に展開していた。
    /// </remarks>
    [Fact]
    public void 値の軸を別名のマクロを通して比べる条件も読む()
    {
        ImmutableHashSet<string> symbols = ["Q==1", "Q==2", "Q==3"];
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = symbols,
            DeclaredSymbols = symbols,
            ConfigurationSymbols = symbols.Union(VariantValues.Collect(symbols).Keys),
            ValueSymbols = VariantValues.Collect(symbols),
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("Q", "1"),
        };

        SourceText root = SourceText.From(
            "#define CONFIG Q\n#define MODE_B 2\n#if CONFIG == MODE_B\nfloat4 _B;\n#else\nfloat4 _NotB;\n#endif\n#if CONFIG >= 2 && CONFIG != 3\nfloat4 _AlsoB;\n#endif\n",
            "Root.hlsl");

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(root);

        Assert.Empty(result.BothBranchDeclines);
        Assert.Equal(SymbolCondition.Symbol("Q==2"), ConditionOfToken(result, "_B"));
        Assert.Equal(SymbolCondition.Symbol("Q==2"), ConditionOfToken(result, "_AlsoB"));
        Assert.Contains(result.Tokens, t => t.Text == "_NotB");

        static SymbolCondition ConditionOfToken(PreprocessResult result, string text)
        {
            int index = result.Tokens.ToList().FindIndex(t => t.Text == text);
            return result.ConditionalRegions.Single(r => r.Start <= index && index < r.Start + r.Length).Condition;
        }
    }

    /// <summary>
    /// ヘッダが書き分けたマクロを、別のマクロの実引数の中で使用する文も、定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// 実引数の中のマクロは、外側のマクロを展開する途中で展開されるので、その名前を処理する時点では文の途中である。
    /// 以前は複製せず、使用したシンボルを並べ直して構成ごとに展開していた
    /// (HDRP の LitDataIndividualLayer.hlsl の <c>SAMPLE_UVMAPPING_TEXTURE2D(ADD_IDX(_MaskMap), SAMPLER_MASKMAP_IDX, ...)</c>)。
    /// </remarks>
    [Fact]
    public void 書き分けたマクロを別のマクロの実引数で使用する文は定義ごとに複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma shader_feature_local _M0\n#pragma shader_feature_local _M1\n#include \"Layer.hlsl\"\n"
            + "Texture2D _T;\nSamplerState s0;\nSamplerState s1;\nSamplerState s2;\n"
            + "float4 F(float2 uv)\n{\n    float4 c = SAMPLE(_T, SAMP, uv);\n    return c;\n}",
            ("Layer.hlsl", "#define SAMPLE(t, s, uv) t.Sample(s, uv)\n#if defined(_M0)\n#define SAMP s0\n#elif defined(_M1)\n#define SAMP s1\n#else\n#define SAMP s2\n#endif\n"));

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(
            ["s0", "s1", "s2"],
            result.ConditionalRegions
                .Where(r => r.IsHoisted)
                .Select(r => result.Tokens.Skip(r.Start).Take(r.Length).First(t => t.Text.StartsWith('s') && t.Text.Length == 2).Text));
    }

    /// <summary>
    /// マクロの本体の <c>##</c> が実引数をつないで作る名前が書き分けたマクロの場合も、文を定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の LayeredLitData.hlsl の <c>#define ADD_IDX(Name) Name##0</c> と、LitDataIndividualLayer.hlsl の
    /// <c>lerp(ADD_IDX(_SmoothnessRemapMin), ADD_IDX(_SmoothnessRemapMax), …)</c> の形。つないで作る <c>_SmoothnessRemapMin0</c> は DOTS_INSTANCING_ON で書き分けてある。
    /// 文に書かれた名前にも実引数にも書き分けたマクロが現れないので、以前は文を複製せずに 1 通りで展開し、DOTS_INSTANCING_ON を並べ直していた。
    /// 同じマクロの 2 つ目の呼び出し (<c>ADD_IDX(_SmoothnessRemapMax)</c>) がつなぐ名前も、組み合わせに加える。
    /// </remarks>
    [Fact]
    public void つないで作る名前が書き分けたマクロの文も定義ごとに複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _DOTS\n#pragma shader_feature_local _MASK\n#include \"Props.hlsl\"\n"
            + "float F(float t)\n{\n    float r = 0;\n#ifdef _MASK\n    r = lerp(IDX(_RemapMin), IDX(_RemapMax), t);\n#endif\n    return r;\n}\n"
            + "float4 Frag() : SV_Target { return F(0.5); }\n",
            ("Props.hlsl", "float _RemapMin0;\nfloat _RemapMax0;\nfloat LoadMin() { return 0; }\nfloat LoadMax() { return 1; }\n"
                + "#ifdef _DOTS\n#define _RemapMin0 LoadMin()\n#define _RemapMax0 LoadMax()\n#endif\n#define IDX(n) n##0\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain("_DOTS", compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 本体を通して、書き分けたマクロを 2 つ以上参照するマクロを使用する文も、定義の組み合わせごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の TerrainLit_Splatmap.hlsl の <c>SampleResults(0, blendMasks0.x);</c> の形。本体が、_NORMALMAP で書き分けた <c>SampleNormal</c> と
    /// _MASKMAP で書き分けた <c>SampleMasks</c> を使用する。以前は本体を通して参照するマクロが 1 つだけの場合に限って複製し、
    /// 文を 1 通りで展開して _NORMALMAP と _MASKMAP を並べ直していた。
    /// </remarks>
    [Fact]
    public void 本体を通して書き分けたマクロを2つ参照する文も組み合わせごとに複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma shader_feature_local _N\n#pragma shader_feature_local _M\n"
            + "float F(float x)\n{\n    float r = 0;\n"
            + "#ifdef _N\n    #define SN(i) (x * i)\n#else\n    #define SN(i) 0\n#endif\n"
            + "#ifdef _M\n    #define SM(i) (x + i)\n#else\n    #define SM(i) 1\n#endif\n"
            + "#define RES(i) r += SN(i) + SM(i)\n    RES(1);\n    RES(2);\n    return r;\n}\n"
            + "float4 Frag() : SV_Target { return F(0.5); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 展開が文の切れ目 (<c>{</c>) で終わるマクロの直後の文も、定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の TerrainLitData.hlsl の <c>CBUFFER_START(UnityTerrain)</c> / <c>UNITY_TERRAIN_CB_VARS</c> の形。
    /// <c>CBUFFER_START</c> は <c>cbuffer UnityTerrain {</c> に展開する。<c>{</c> はマクロの展開から出るので、文の始まりの目印がファイルに置かれず、
    /// _TERRAIN_8_LAYERS で書き分けた <c>UNITY_TERRAIN_CB_VARS</c> を 1 通りで展開して、_TERRAIN_8_LAYERS を並べ直していた。
    /// </remarks>
    [Fact]
    public void 展開が波括弧で終わるマクロの直後の文も定義ごとに複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _EIGHT\n#pragma multi_compile _ _INST\n#include \"Vars.hlsl\"\n"
            + "#define CB_START(name) cbuffer name {\n#define CB_END };\n"
            + "CB_START(Terrain)\n    TERRAIN_VARS\n#ifdef _INST\n    float4 _Extra;\n#endif\n    float4 _Scale;\nCB_END\n"
            + "float4 Frag() : SV_Target { return _Scale + _A0; }\n",
            ("Vars.hlsl", "#ifdef _EIGHT\n#define TERRAIN_VARS float4 _A0; float4 _A1;\nuint _Count;\n#else\n#define TERRAIN_VARS float4 _A0;\nuint _Count;\n#endif\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.DoesNotContain("_EIGHT", compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 1 つの文で、定義の条件の分け方が 4 つ以上あるマクロも、成り立つ組み合わせが上限に収まれば組み合わせごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の TerrainLit_Splatmap.hlsl の深度のパスの <c>SampleResults(0, blendMasks0.x);</c> の形。
    /// <c>OVERRIDE_SPLAT_SAMPLER_NAME</c>・<c>sampler_Splat0</c>・_NORMALMAP・_MASKMAP の 4 つの分け方がある。
    /// 以前は分け方の数を 3 までに限り、4 つ目のマクロを 1 通りで展開して、そのシンボルの値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 分け方が4つあるマクロも組み合わせが上限に収まれば組み合わせごとに複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma shader_feature_local _A\n#pragma shader_feature_local _B\n#pragma shader_feature_local _C\n#pragma shader_feature_local _D\n"
            + "#include \"Defs.hlsl\"\nfloat4 Frag() : SV_Target\n{\n    float r = VA + VB + VC + VD;\n    return r;\n}\n",
            ("Defs.hlsl", "#ifdef _A\n#define VA 1\n#else\n#define VA 2\n#endif\n#ifdef _B\n#define VB 3\n#else\n#define VB 4\n#endif\n"
                + "#ifdef _C\n#define VC 5\n#else\n#define VC 6\n#endif\n#ifdef _D\n#define VD 7\n#else\n#define VD 8\n#endif\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// <c>#define</c> だけの領域で定義したマクロの有無を読む、並べなかった <c>#ifndef</c> は、定義の条件で分岐を選ぶことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TSRResolveHistory.usf の <c>#if DIM_NYQUIST_WAVE_SIZE != 0</c> / <c>#define WAVE_COUNT_X 1</c> と、
    /// 同じ条件の分岐で取り込む TSRConvolutionNetwork.ush の <c>#ifndef WAVE_COUNT_X</c> / <c>#error</c> の形。
    /// <c>#define</c> だけの領域は既定の構成の分岐しか処理しないので、マクロ表に <c>WAVE_COUNT</c> は存在しない。
    /// 両方の分岐で定義してコードで使用する <c>TILE_SIZE</c> があるので、領域は並べず、使用をすべて複製できたら並べたものと数え直す。
    /// 以前はマクロ表で分岐を選び、<c>_WAVE</c> の構成で <c>#error</c> に到達すると誤って報告した (CF0104)。
    /// </remarks>
    [Fact]
    public void defineだけの領域で定義したマクロの有無を読むifndefは定義の条件で選ぶ()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _WAVE\n#ifdef _WAVE\n#define WAVE_COUNT 2\n#define TILE_SIZE 6\n#else\n#define TILE_SIZE 8\n#endif\n#ifdef _WAVE\n#include \"Conv.hlsl\"\n#endif\n"
            + "float4 Frag() : SV_Target { return TILE_SIZE; }\n",
            ("Conv.hlsl", "#ifndef WAVE_COUNT\n#error WAVE_COUNT is undefined.\n#endif\nstatic const int kWaves = WAVE_COUNT;\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.ErrorConfigurations);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.ConditionalErrorDirectives);
    }

    /// <summary>
    /// 書き分けたマクロに <c>#ifndef</c> で既定の値を与える形は、定義の有無をマクロ表で読んでも、並べたものと数え直すことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の SubpixelMorphologicalAntialiasing.hlsl の、品質のキーワードで書き分けた <c>SMAA_MAX_SEARCH_STEPS_DIAG</c> (HIGH のときだけ定義する) と、
    /// <c>#ifndef SMAA_MAX_SEARCH_STEPS_DIAG</c> / <c>#define SMAA_MAX_SEARCH_STEPS_DIAG 8</c> の形。<c>#ifndef</c> の領域も <c>#define</c> だけの領域で、定義は経路の条件で覚える。
    /// 定義の有無を読んだことを複製できなかった使用と数えると、品質のキーワードの値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void ifndefで既定の値を与える形は並べたものと数え直す()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile LOW MEDIUM HIGH\n#include \"Smaa.hlsl\"\nfloat4 Frag() : SV_Target { return Edge(); }\n",
            ("Smaa.hlsl", "#if defined(LOW)\n#define STEPS 4\n#elif defined(MEDIUM)\n#define STEPS 8\n#elif defined(HIGH)\n#define STEPS 16\n#define STEPS_DIAG 16\n#endif\n"
                + "#ifndef STEPS_DIAG\n#define STEPS_DIAG 8\n#endif\nfloat Edge() { return STEPS + STEPS_DIAG; }\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐や複製の中で、囲む条件から値が決まる <c>#ifdef</c> は、構成によらない条件として扱うことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassForward.hlsl の <c>Frag</c> の形。仮引数の <c>#ifdef OUTPUT_SPLIT_LIGHTING</c> で関数ごと複製し、
    /// 本体の <c>#ifdef DEBUG_DISPLAY</c> の中の <c>#ifdef OUTPUT_SPLIT_LIGHTING</c> は、複製の条件で値が決まる
    /// (<c>OUTPUT_SPLIT_LIGHTING</c> は <c>_SSS</c> かつ <c>!_TRANSPARENT</c> のときに定義する)。
    /// <c>#if</c> では構成によらない条件として扱うが、<c>#ifdef</c> では構成で変わる領域のまま残り、後ろの <c>#ifdef _TRANSPARENT</c> を
    /// 外側を並べていない (OuterNotMerged) として並べず、<c>_TRANSPARENT</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 囲む条件から値が決まるifdefは構成によらない条件として扱う()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _SSS\n#pragma multi_compile _ _TRANSPARENT\n#pragma multi_compile _ DEBUG_DISPLAY\n"
            + "#if defined(_SSS) && !defined(_TRANSPARENT)\n#define SPLIT\n#endif\n"
            + "void Frag(out float4 color : SV_Target0\n#ifdef SPLIT\n    , out float4 diffuse : SV_Target1\n#endif\n)\n{\n    color = 0;\n"
            + "#ifdef DEBUG_DISPLAY\n#ifdef SPLIT\n    diffuse = 0;\n#endif\n    if (color.x > 0)\n    {\n        color = 1;\n    }\n    else\n#endif\n    {\n"
            + "#ifdef _TRANSPARENT\n        color.a = 0.5;\n#else\n        color.a = 1;\n#endif\n#ifdef SPLIT\n        diffuse = 1;\n#endif\n    }\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐で定義したマクロを <c>defined</c> で読む条件が構成によらない値に決まれば、構成によらない条件として扱うことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の BuiltinUtilities.hlsl の <c>#if (SHADERPASS == SHADERPASS_MOTION_VECTORS) || defined(_WRITE_TRANSPARENT_MOTION_VECTOR)</c> の形。
    /// モーションベクトルのパスでは「常に成り立つ」と読めるが、<c>defined</c> の被演算子を、この構成での値でしか読めないマクロと数えていた。
    /// 構成によらない条件とせず、その場のマクロ表で分岐を選んだとして、<c>_WRITE_TRANSPARENT_MOTION_VECTOR</c> の定義の条件のシンボルを並べ直していた。
    /// </remarks>
    [Fact]
    public void definedで読む条件が構成によらない値に決まれば構成によらない条件として扱う()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _TRANSPARENT\n#pragma multi_compile _ _WRITES_MV\n#define PASS_FORWARD 1\n#define PASS_MOTION_VECTORS 2\n#define SHADERPASS PASS_MOTION_VECTORS\n"
            + "#if defined(_TRANSPARENT) && defined(_WRITES_MV)\n#define WRITE_MV\n#endif\n"
            + "float2 Calc(float2 p)\n{\n#if (SHADERPASS == PASS_MOTION_VECTORS) || defined(WRITE_MV)\n    return p;\n#else\n    return 0;\n#endif\n}\n"
            + "float4 Frag() : SV_Target { return Calc(1).xyxy; }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 分岐が <c>else</c> で始まる領域は、領域の前の <c>if</c> 文の始まりから複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassRaytracingVisibility.hlsl の形。<c>if (!isVisible) { … }</c> の後ろの
    /// <c>#if defined(TRANSPARENT_COLOR_SHADOW) &amp;&amp; defined(_SURFACE_TYPE_TRANSPARENT)</c> の <c>#else</c> を <c>else { … }</c> で始める。
    /// 以前は並べず (RegionNotSelfContained)、<c>_SURFACE_TYPE_TRANSPARENT</c> などの値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void elseで始まる分岐がある領域は前のif文から複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _TRANSPARENT\n#pragma multi_compile _ _SHADOW\n"
            + "float4 Hit(bool visible)\n{\n    float4 color = 1;\n    if (!visible)\n    {\n        return 0;\n    }\n"
            + "#if defined(_SHADOW) && defined(_TRANSPARENT)\n    color *= 0.5;\n#else\n    else\n    {\n        color = 0;\n    }\n#endif\n    return color;\n}\n"
            + "float4 Frag() : SV_Target { return Hit(true); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 複製の中で、並べた分岐で定義したマクロの定義の条件が「常に」に決まる <c>#ifdef</c> も、構成によらない条件として扱うことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassForward.hlsl の <c>Frag</c> の本体の <c>#ifdef OUTPUT_SPLIT_LIGHTING</c> / <c>#else</c> / <c>#ifdef _ENABLE_FOG_ON_TRANSPARENT</c> の形。
    /// 仮引数の <c>#ifdef OUTPUT_SPLIT_LIGHTING</c> で関数ごと複製した、定義する側の複製の中では、定義の条件は囲む条件の下で「常に」になる。
    /// 囲む条件から決まるかを判定する処理は「常に」を扱わず、構成で変わる領域のまま残して、<c>#else</c> の中の領域を外側を並べていない (OuterNotMerged) として並べなかった。
    /// </remarks>
    [Fact]
    public void 複製の中で定義の条件が常にに決まるifdefは構成によらない条件として扱う()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _SSS\n#pragma multi_compile _ _TRANSPARENT\n#pragma multi_compile _ _FOG\n"
            + "#if defined(_SSS) && !defined(_TRANSPARENT)\n#define SPLIT\n#endif\n"
            + "void Frag(out float4 color : SV_Target0\n#ifdef SPLIT\n    , out float4 diffuse : SV_Target1\n#endif\n)\n{\n    color = 0;\n"
            + "#ifdef SPLIT\n    diffuse = 1;\n#else\n#ifdef _FOG\n    color = 2;\n#endif\n#endif\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// ファイルが無条件に定義するキーワードの <c>#ifdef</c> は、構成によらない条件として扱うことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の LayeredLit.shader の <c>#pragma multi_compile_fragment USE_FPTL_LIGHTLIST USE_CLUSTERED_LIGHTLIST</c> と
    /// <c>#ifndef SHADER_STAGE_FRAGMENT</c> / <c>#define USE_FPTL_LIGHTLIST</c>、LightLoopDef.hlsl の
    /// <c>#ifdef USE_FPTL_LIGHTLIST</c> / <c>#elif defined(USE_CLUSTERED_LIGHTLIST)</c> の形。
    /// 定義の条件は「常に」なのに構成で変わる連なりとし、続く <c>#elif</c> を並べなかった (FollowsUnmergedBranch)。
    /// </remarks>
    [Fact]
    public void ファイルが無条件に定義するキーワードのifdefは構成によらない条件として扱う()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile USE_FPTL USE_CLUSTERED\n#ifndef SHADER_STAGE_FRAGMENT\n#define USE_FPTL\n#endif\n"
            + "#ifdef USE_FPTL\nuint GetTileSize() { return 16; }\n#elif defined(USE_CLUSTERED)\nuint GetTileSize() { return 32; }\n#endif\n"
            + "float4 Frag() : SV_Target { return GetTileSize(); }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].Tree.PreprocessResult.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐で 1 つだけ定義したマクロの値を <c>#if</c> で読む条件は、定義の条件で読むことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の FinalPass.shader の <c>#if ENABLE_ALPHA</c> / <c>#define FSR_ENABLE_ALPHA 1</c> と、FSRCommon.hlsl の <c>#if FSR_ENABLE_ALPHA</c> の形。
    /// 解析しているファイルの条件付きの 1 つだけの定義は、<c>#if</c> の条件を読むときに使用しなかったので、その場の値で読み、
    /// 並べた分岐で定義したマクロを条件で使用したとして <c>ENABLE_ALPHA</c> を並べ直していた。
    /// </remarks>
    [Fact]
    public void 並べた分岐で1つだけ定義したマクロの値を読む条件は定義の条件で読む()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ ENABLE_ALPHA\n#if ENABLE_ALPHA\n#define FSR_ALPHA 1\n#endif\n#include \"Fsr.hlsl\"\nfloat4 Frag() : SV_Target { return 0; }\n",
            ("Fsr.hlsl", "#if FSR_ALPHA\nfloat4 Apply()\n#else\nfloat3 Apply()\n#endif\n{\n#if FSR_ALPHA\n    float4 c = 1;\n#else\n    float3 c = 1;\n#endif\n    return c;\n}\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 前の分岐が囲む条件から成り立つと決まった連なりの、後ろの <c>#elif</c> の条件では、並べた分岐で定義したマクロを使用したと数えないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSignalBufferEncoding.ush の <c>#if CONFIG_SIGNAL_INPUT_TEXTURE_TYPE == …UINT1</c> / <c>#elif …UINT2</c> / <c>#elif …UINT3</c> の形。
    /// <c>#elif</c> も囲む条件から値を決めるようにすると、成り立つと決まった <c>#elif</c> の後ろの <c>#elif</c> (到達しない) の条件を評価し、
    /// その定義の条件のシンボルを並べ直した。
    /// </remarks>
    [Fact]
    public void 到達しないelifの条件では並べた分岐で定義したマクロを使用したと数えない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#if defined(_A)\n#define TYPE 2\n#elif defined(_B)\n#define TYPE 3\n#endif\n"
            + "#if defined(_A)\n#if TYPE == 1\n#define T float\n#elif TYPE == 2\n#define T float2\n#elif TYPE == 3\n#define T float3\n#else\n#error Unknown\n#endif\n"
            + "T Get() { return 1; }\n#endif\nfloat4 Frag() : SV_Target { return 0; }\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐の中では、分岐の条件と同時に成り立つ定義の数を、複製の上限と比較することを検証する。
    /// </summary>
    /// <remarks>
    /// <c>SAMP</c> は 16 の定義と、どの定義も存在しない構成の 17 通りで、上限 (16) を超える。
    /// <c>#ifdef _M1</c> の中で成り立つのは、<c>_M0</c> の定義と <c>_M1</c> の定義の 2 通りである。
    /// 以前は絞らずに上限と比較して複製せず、使用したシンボルを並べ直していた
    /// (HDRP の LayeredLitData.hlsl の <c>SAMPLER_THICKNESSMAP_IDX</c>)。
    /// </remarks>
    [Fact]
    public void 書き分けた定義が上限を超えても分岐の条件で絞れば複製する()
    {
        IEnumerable<int> layers = Enumerable.Range(0, 16);
        ShaderCompilation compilation = Compile(
            string.Concat(layers.Select(i => $"#pragma shader_feature_local _M{i}\n"))
            + "#include \"Layer.hlsl\"\n"
            + "Texture2D _T;\n" + string.Concat(layers.Select(i => $"SamplerState s{i};\n"))
            + "float4 F(float2 uv)\n{\n    float4 c = 0;\n#ifdef _M1\n    c = _T.Sample(SAMP, uv);\n#endif\n    return c;\n}",
            ("Layer.hlsl", string.Concat(layers.Select(i => $"#{(i == 0 ? "if" : "elif")} defined(_M{i})\n#define SAMP s{i}\n")) + "#endif\n"));

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Equal(
            ["s0", "s1"],
            result.ConditionalRegions
                .Where(r => r.IsHoisted)
                .Select(r => result.Tokens.Skip(r.Start).Take(r.Length).First(t => t.Text.StartsWith('s') && t.Text.Length == 2).Text));
    }

    /// <summary>
    /// 値の軸の値ごとに同じ本体で定義したマクロの値を、条件で読み取ることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush は、<c>MANUAL_VERTEX_FETCH</c> を頂点ファクトリの値ごとに <c>1</c> と定義し、
    /// LocalVertexFactory.ush が <c>#ifndef</c> で <c>0</c> と定義してから <c>#if MANUAL_VERTEX_FETCH</c> で使用する。
    /// 以前は値ごとの定義を別々の分岐として数え、複製の上限を超えるとして条件でマクロの値を読み取らず、値の条件をすべて並べ直していた。
    /// 本体が同じ定義は 1 つの分岐にまとめ、条件でマクロの値を読み取る処理は上限と比較しない。
    /// </remarks>
    [Fact]
    public void 値ごとに同じ本体で定義したマクロの値を条件で読み取る()
    {
        ImmutableHashSet<string> symbols = ["Q==1", "Q==2", "Q==3", "Q==4", "Q==5", "Q==6", "Q==7"];
        string generated = "#ifndef Q\n#define Q 1\n#endif\n#if Q == 0\n"
            + string.Concat(Enumerable.Range(1, 7).Select(v => $"#elif Q == {v}\n" + (v % 2 == 1 ? "#ifndef MVF\n#define MVF 1\n#endif\n" : "")))
            + "#endif\n";
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = symbols,
            DeclaredSymbols = symbols,
            ConfigurationSymbols = symbols.Union(VariantValues.Collect(symbols).Keys),
            ValueSymbols = VariantValues.Collect(symbols),
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("Q", "1"),
            IncludeResolver = new InMemoryIncludeResolver(new Dictionary<string, string>
            {
                ["Generated.ush"] = generated,
                ["Local.ush"] = "#ifndef MVF\n#define MVF 0\n#endif\n#if MVF\nfloat4 _Manual;\n#else\nfloat4 _Auto;\n#endif\n",
            }),
        };

        SourceText root = SourceText.From("#include \"Generated.ush\"\n#include \"Local.ush\"\nfloat4 _Root;\n", "Root.usf");

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(root);

        Assert.Empty(result.BothBranchDeclines);
        Assert.True(result.MergedMacroConflicts.IsDefaultOrEmpty);
        Assert.Contains(result.Tokens, t => t.Text == "_Manual");
        Assert.Contains(result.Tokens, t => t.Text == "_Auto");
    }

    /// <summary>
    /// 最初の取り込みが並べた分岐の中にあるヘッダの、インクルードガードの領域を並べることを検証する。
    /// </summary>
    /// <remarks>
    /// 2 度目の取り込みのガードの条件は「最初の取り込みが無かった構成」(<c>!DEBUG_DISPLAY</c>) になる。
    /// 中身は最初の取り込みと同じなので、中で定義するマクロも、どの構成でも同じ本体の定義になる。
    /// 以前は、中で <c>#include</c> し、コードで使用するマクロを書き分けているとして並べず (<c>RegionSwitchesIncludes</c>)、
    /// ヘッダの中のほかの領域もすべて並べなかった (URP の GlobalIllumination.hlsl・Debug.hlsl)。
    /// </remarks>
    [Fact]
    public void 並べた分岐の中で最初に取り込んだヘッダのインクルードガードは並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ DEBUG_DISPLAY\n#pragma multi_compile _ _OTHER\n"
            + "#ifdef DEBUG_DISPLAY\n#include \"Guarded.hlsl\"\n#endif\n#include \"Guarded.hlsl\"\n"
            + "float F(float v) { return SATURATE(v) + Inner(); }",
            ("Guarded.hlsl", "#ifndef GUARDED_INCLUDED\n#define GUARDED_INCLUDED\n#include \"Inner.hlsl\"\n#if defined(SHADER_API_MOBILE)\n#define SATURATE(x) clamp(x, 0, 1)\n#else\n#define SATURATE(x) saturate(x)\n#endif\n"
                + "#define HALF(v) ((v) * 0.5)\nfloat Half(float v) { return HALF(v); }\n#undef HALF\n#ifdef _OTHER\nfloat4 _WithOther;\n#endif\n#endif\n"),
            ("Inner.hlsl", "#ifndef INNER_INCLUDED\n#define INNER_INCLUDED\nfloat Inner() { return 0; }\n#endif\n"));

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Empty(result.BothBranchDeclines);
    }

    /// <summary>
    /// 2 度取り込んだヘッダが同じ本体で定義したマクロを、定義が存在する構成と存在しない構成に複製することを検証する。
    /// </summary>
    /// <remarks>
    /// URP の GlobalIllumination.hlsl は、キーワード <c>_REFLECTION_PROBE_BLENDING</c> が無ければ <c>0</c> と定義し、コードで <c>if (_REFLECTION_PROBE_BLENDING)</c> と使用する。
    /// 最初の取り込みが <c>DEBUG_DISPLAY</c> の中にあると、同じ本体の定義が 2 つ記録される。
    /// 以前は「定義が 1 つだけ」の判定を、本体が同じ定義をまとめる前に行い、定義が 2 つあるのに本体が同じなので複製できないとして並べ直していた。
    /// </remarks>
    [Fact]
    public void 二度取り込んだヘッダが同じ本体で定義したマクロも定義の有無で複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ DEBUG_DISPLAY\n#pragma multi_compile _ _BLEND\n"
            + "#ifdef DEBUG_DISPLAY\n#include \"Guarded.hlsl\"\n#endif\n#include \"Guarded.hlsl\"\n"
            + "float F() { return Blend(); }",
            ("Guarded.hlsl", "#ifndef GUARDED_INCLUDED\n#define GUARDED_INCLUDED\n#if !defined(_BLEND)\n#define _BLEND 0\n#endif\n"
                + "float Blend()\n{\n    if (_BLEND)\n    {\n        return 1;\n    }\n    return 0;\n}\n#endif\n"));

        Assert.Equal("", DescribeVariants(compilation));
        Assert.True(compilation.Programs[0].Tree.PreprocessResult.MergedMacroConflicts.IsDefaultOrEmpty);
    }

    /// <summary>
    /// 本体に <c>defined</c> を含むマクロを条件に書いた <c>#if</c> を、本体の条件として並べることを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の LayeredLitData.hlsl は <c>#define LAYERS_HEIGHTMAP_ENABLE (defined(_HEIGHTMAP0) || ... || (_LAYER_COUNT &gt; 2 &amp;&amp; defined(_HEIGHTMAP2)))</c> と定義し、
    /// <c>#if LAYERS_HEIGHTMAP_ENABLE</c> と書く。fxc と DXC は、展開から出てきた <c>defined</c> も評価する。
    /// 以前は条件を解析できないとして並べず、構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void 本体にdefinedを含むマクロの条件は本体の条件として並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma shader_feature_local _A\n#pragma shader_feature_local _B\n#pragma shader_feature_local _ _COUNT3\n"
            + "#if defined(_COUNT3)\n#define COUNT 3\n#else\n#define COUNT 2\n#endif\n"
            + "#define ENABLED (defined(_A) || (COUNT > 2 && defined(_B)))\n"
            + "#if ENABLED\nfloat4 _Enabled;\n#endif\nfloat F() { return 0; }");

        PreprocessResult result = compilation.Programs[0].Tree.PreprocessResult;

        Assert.Empty(result.BothBranchDeclines);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Contains(result.Tokens, t => t.Text == "_Enabled");
    }

    /// <summary>
    /// 並べた分岐で書き分けたマクロを、定義が 1 つに決まる分岐の中で使用しても並べ直さないことを検証する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>_DEBUG</c> の中で初めて取り込んだヘッダは、<c>_DEBUG</c> と <c>!_DEBUG</c> の 2 回、<c>_B</c> で書き分けた定義を記録する。
    /// Keys.hlsl が <c>_B</c> のときに <c>_A</c> を <c>#undef</c> するので、<c>#ifdef _A</c> の中は <c>_A &amp;&amp; !_B</c> で、どちらの記録も同じ定義
    /// (<c>for</c> のループを開く側) になり、マクロ表の定義 (最後に実行した <c>#else</c> の側) と同じである。
    /// </para>
    /// <para>
    /// ループを開くマクロで、本体に <c>#ifdef _L</c> があるので、文を複製しないで展開する。
    /// 以前は「並べた分岐で定義したマクロをコードで使用した」と数え、<c>_DEBUG</c> と <c>_B</c> を並べ直していた
    /// (URP の Lighting.hlsl の <c>#ifdef _ADDITIONAL_LIGHTS_VERTEX</c> の中の <c>LIGHT_LOOP_BEGIN</c>。RealtimeLights.hlsl を <c>DEBUG_DISPLAY</c> の中で初めて取り込み、
    /// Core.hlsl が <c>_CLUSTER_LIGHT_LOOP</c> のときに <c>_ADDITIONAL_LIGHTS_VERTEX</c> を <c>#undef</c> する)。
    /// </para>
    /// </remarks>
    [Fact]
    public void 並べた分岐で書き分けたマクロを定義が1つに決まる分岐で使用しても並べ直さない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _DEBUG\n#pragma multi_compile _ _A\n#pragma multi_compile _ _B\n#pragma multi_compile _ _L\n"
            + "#include \"Keys.hlsl\"\n#ifdef _DEBUG\n#include \"Loop.hlsl\"\n#endif\n#include \"Loop.hlsl\"\n"
            + "float G(uint n)\n{\n    float v = 0;\n#ifdef _A\n    LOOP_BEGIN(n)\n#ifdef _L\n        if (v > 2)\n#endif\n        {\n            v += 1;\n        }\n    LOOP_END\n#endif\n    return v;\n}\n",
            ("Keys.hlsl", "#ifdef _B\n#undef _A\n#endif\n"),
            ("Loop.hlsl", "#ifndef LOOP_INCLUDED\n#define LOOP_INCLUDED\n#ifdef _B\n#define LOOP_BEGIN(n) { uint i = 0; [loop] while (i < n) { ++i;\n#define LOOP_END } }\n#else\n#define LOOP_BEGIN(n) for (uint i = 0u; i < n; ++i) {\n#define LOOP_END }\n#endif\n#endif\n"));

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols.IsDefault ? [] : compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 文の途中で分かれる領域を分岐ごとに複製するときは、分岐の条件の下で定義が 1 つに決まるマクロをその定義で展開することを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.hlsl の形。<c>#if HAS_REFRACTION</c> の中で <c>REFRACTION_THIN_DISTANCE</c> を <c>_REFRACTION_THIN</c> のときだけ定義し (<c>#define</c> だけの領域)、
    /// <c>FillMaterialTransparencyData(…,</c> / <c>#ifdef _REFRACTION_THIN</c> / <c>REFRACTION_THIN_DISTANCE, …</c> / <c>#else</c> / … / <c>#endif</c> / <c>…);</c> と使用する。
    /// 以前は複製の中でマクロ表の定義 (既定の構成のもの) で展開し、定義した領域を補えなかったと数えて、屈折のキーワードを構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void 文の途中で分かれる領域の複製では分岐の条件で決まる定義で展開する()
    {
        ShaderCompilation compilation = CompileWithUserHeaders(
            "#pragma shader_feature_local _ _RP _RT\n#include \"Refr.hlsl\"\n",
            ("Refr.hlsl",
                "#define HAS_R (defined(_RP) || defined(_RT))\n#if HAS_R\n#if defined(_RP)\n#define MODEL(x) (x)\n#elif defined(_RT)\n#define THIN_D 0.5\n#define MODEL(x) (x * 2)\n#endif\n#endif\n"
                + "void Fill(float a, float b, inout float c) { c += a + b; }\n"
                + "float4 Frag() : SV_Target\n{\n    float c = 0;\n#if HAS_R\n    Fill(1,\n#ifdef _RT\n        THIN_D,\n#else\n        2,\n#endif\n        c);\n    c = MODEL(c);\n#endif\n    return c;\n}\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 解析しているファイルが並べた分岐の中で <c>#undef</c> したキーワードは、その分岐の条件では定義されていないとして読むことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.shader のレイトレーシングのパスの形。片面の屈折するマテリアルでは、<c>_REFRACTION_PLANE</c> を <c>#undef</c> して <c>_REFRACTION_THIN</c> を定義する。
    /// 以前は <c>#undef</c> を条件に反映せず、<c>#ifdef _RP</c> の中を <c>_DS</c> でない構成にもあるとしていた。
    /// </remarks>
    [Fact]
    public void 並べた分岐でundefしたキーワードはその分岐の条件では定義されていないとして読む()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma shader_feature_local _ _DS
            #pragma shader_feature_local _ _RP _RT
            #if !defined(_DS) && defined(_RP)
            #undef _RP
            #define _RT
            #endif
            #ifdef _RP
            float4 _OnlyPlane;
            #endif
            #ifdef _RT
            float4 _OnlyThin;
            #endif
            """);

        Assert.Equal("_DS && _RP", compilation.GetConditionMap().Simplify(ConditionOfDeclaration(compilation, "_OnlyPlane")).ToString());
        Assert.Equal("(_RT) || (!_DS && _RP)", compilation.GetConditionMap().Simplify(ConditionOfDeclaration(compilation, "_OnlyThin")).ToString());
    }

    /// <summary>
    /// <c>#define</c> だけの領域の条件が並べた分岐で定義したマクロを読んでも、使用する文をすべて複製できれば並べ直さないことを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.shader のレイトレーシングのパスと Lit.hlsl の形。並べた分岐で <c>#define _REFRACTION_THIN</c> と書き、
    /// <c>#if HAS_REFRACTION</c> の中の <c>#elif defined(_REFRACTION_THIN)</c> で <c>REFRACTION_MODEL</c> を書き分ける。
    /// 以前はこの条件のために、定義した分岐のシンボル (<c>_DOUBLESIDED_ON</c> など) を並べ直し、パスのどの宣言にも屈折の値ごとの木ができた。
    /// </remarks>
    [Fact]
    public void defineだけの領域の条件が並べた分岐のマクロを読んでも複製できれば並べ直さない()
    {
        ShaderCompilation compilation = CompileWithUserHeaders(
            "#pragma shader_feature_local _ _DS\n#pragma shader_feature_local _ _RP _RS _RT\n"
            + "#if !defined(_DS) && (defined(_RP) || defined(_RS))\n#undef _RP\n#undef _RS\n#define _RT\n#endif\n#include \"Refr.hlsl\"\n",
            ("Refr.hlsl",
                "#define HAS_R (defined(_RP) || defined(_RS) || defined(_RT))\n#if HAS_R\n#if defined(_RP)\n#define MODEL(x) (x)\n#elif defined(_RS)\n#define MODEL(x) (x * 2)\n#elif defined(_RT)\n#define MODEL(x) (x * 3)\n#endif\n#endif\n"
                + "float4 Frag() : SV_Target\n{\n    float c = 1;\n#if HAS_R\n    c = MODEL(c);\n#endif\n    return c;\n}\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 仮引数の並びの途中にある構成によらない <c>#if</c> の中で、条件で中身が変わるマクロを使用しても、関数を定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// HDRP の ShaderPassDecal.hlsl の <c>Frag</c> の形。<c>#if (SHADERPASS == SHADERPASS_DBUFFER_PROJECTOR) || …</c> (パスごとに値が決まる) の中で
    /// <c>OUTPUT_DBUFFER(outDBuffer)</c> (<c>DECALS_4RT</c> で書き分ける) を使用する。
    /// 以前は指令で文の始まりの目印が消えて複製できず、<c>DECALS_4RT</c> を並べ直していた。
    /// </remarks>
    [Fact]
    public void 仮引数の途中の構成によらないifの中で書き分けたマクロを使用しても関数を複製する()
    {
        ShaderCompilation compilation = CompileWithUserHeaders(
            "#pragma multi_compile _ _4RT\n#define PASS 1\n#include \"Out.hlsl\"\n"
            + "void Frag(float4 p : SV_Position,\n#if PASS == 1\n    OUT_D(o)\n#else\n    out float4 c : SV_Target0\n#endif\n)\n{\n#ifdef _4RT\n    o3 = 0;\n#endif\n    o0 = 1;\n}\n",
            ("Out.hlsl",
                "#ifdef _4RT\n#define OUT_D(N) out float4 N##0 : SV_Target0, out float2 N##3 : SV_Target3\n#else\n#define OUT_D(N) out float4 N##0 : SV_Target0\n#endif\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐で定義して <c>#undef</c> した名前を本体で参照するマクロは、構成で変わるマクロに数えないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unity の Debug.hlsl は、<c>DEBUG_DISPLAY</c> の分岐の中で取り込まれ、<c>#define x 1</c> / … / <c>#undef x</c> と書く。
    /// URP の ParticlesUnlitInput.hlsl の <c>#define CAMERA_NEAR_FADE _CameraFadeParams.x</c> は、その <c>x</c> を参照する。
    /// 以前はこれを構成で変わるマクロと数え、それを使用する <c>#if defined(_FADING_ON)</c> を並べなかった (CallsConfigurationDependentMacro)。
    /// 利用者のファイルでないヘッダの定義は条件付きで記録しないので、どの構成でも同じ定義かは本体で決まる。
    /// </remarks>
    [Fact]
    public void 並べた分岐で定義してundefした名前を本体で参照するマクロは構成で変わるマクロに数えない()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ DEBUG_DISPLAY\n#pragma multi_compile _ _FADING_ON\n#ifdef DEBUG_DISPLAY\n#include \"Dbg.hlsl\"\n#endif\n#include \"In.hlsl\"\n",
            ("Dbg.hlsl", "#define x 1\nstatic const uint kOne = x;\n#undef x\n"),
            ("In.hlsl", "float4 _Fade;\n#define NEAR_FADE _Fade.x\nfloat F(float a)\n{\n    float v = a;\n#if defined(_FADING_ON)\n    v *= NEAR_FADE;\n#endif\n    return v;\n}\n"));

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 関数の頭の全体を構成によらない <c>#if</c> で書き分け、その分岐の中の仮引数の並びに <c>#ifdef</c> がある形を並べることを検証する。
    /// </summary>
    /// <remarks>
    /// URP の TerrainLitPasses.hlsl の <c>#ifdef TERRAIN_GBUFFER</c> / … / <c>#else</c> / <c>void SplatmapFragment(</c> … <c>#ifdef _WRITE_RENDERING_LAYERS</c> … <c>)</c> / <c>#endif</c> / <c>{ … }</c> の形。
    /// 書き換えの目印が <c>#ifdef TERRAIN_GBUFFER</c> の内側にあり、そこから書き換えると単位の途中に <c>#else</c> と <c>#endif</c> が入るので、
    /// 以前は並べず (RegionNotSelfContained)、<c>_WRITE_RENDERING_LAYERS</c> を構成ごとに展開していた。
    /// </remarks>
    /// <param name="defineFirst">構成によらない <c>#if</c> の最初の分岐を通るか。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 関数の頭を書き分ける構成によらないifの中の仮引数の領域を並べる(bool defineFirst)
    {
        const string head = "void Frag(\n    float4 p : SV_Position\n    , out half4 outColor : SV_Target0\n#ifdef _WRL\n    , out uint outLayers : SV_Target1\n#endif\n    )\n";
        const string other = "half4 Frag(float4 p : SV_Position) : SV_Target\n";
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _WRL\n" + (defineFirst ? "#define GB\n" : "") + "float G() { return 1; }\n"
            + "#ifdef GB\n" + (defineFirst ? head : other) + "#else\n" + (defineFirst ? other : head) + "#endif\n"
            + "{\n    outColor = 0;\n#ifdef _WRL\n    outLayers = 1;\n#endif\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// <c>#define</c> だけの領域で書き分けたマクロを、定義が 1 つに決まる並べた分岐の中で使用しても、補えなかった使用に数えないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の DOFSetup.usf の形。<c>#if DIM_OUTPUT_RES_DIVISOR == 0</c> で <c>GROUP_BORDER_SIZE</c> を書き分け、
    /// 同じ条件の分岐の中の <c>[numthreads(GROUP_BORDER_SIZE, GROUP_BORDER_SIZE, 1)]</c> で使用する。
    /// 既定の構成 (<c>D == 0</c>) の分岐では、マクロ表の定義がその分岐の定義なので複製しない。以前は補えなかったと数え、値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 書き分けたマクロを定義が1つに決まる並べた分岐で使用しても補えなかったと数えない()
    {
        ImmutableHashSet<string> symbols = ["D==0", "D==1", "D==2"];
        PreprocessorOptions options = new()
        {
            BothBranchSymbols = symbols,
            DeclaredSymbols = symbols,
            ConfigurationSymbols = symbols.Union(VariantValues.Collect(symbols).Keys),
            ValueSymbols = VariantValues.Collect(symbols),
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("D", "0"),
            HoistConditionalMacros = true,
        };

        SourceText root = SourceText.From(
            "#if D == 0\n#define BORDER 16\n#else\n#define BORDER 8\n#endif\n#if D == 0\n[numthreads(BORDER, BORDER, 1)]\nvoid CS() { }\n#endif\n",
            "Root.usf");

        PreprocessResult result = new ShaderPreprocessor(options).Preprocess(root);

        Assert.Empty(result.BothBranchDeclines);
        Assert.True(result.MergedMacroConflicts.IsDefaultOrEmpty);
    }

    /// <summary>
    /// <c>if</c> 文の頭で書き分けたマクロを使用し、<c>else if</c> が続く文は、<c>else</c> の側まで含めて複製することを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の DOFBokehLUT.usf の <c>if (BOKEH_SHAPE == BOKEH_SHAPE_CIRCLE) { … } else if (BOKEH_SHAPE == BOKEH_SHAPE_STRAIGHT_BLADES) { … }</c> の形。
    /// 以前は最初の <c>}</c> で単位を切り、<c>else</c> から後ろを 1 通りで展開して、値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void else_ifが続くif文は全体を定義ごとに複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _RB\n#ifdef _RB\n#define SHAPE 2\n#else\n#define SHAPE 1\n#endif\n"
            + "float F(float a)\n{\n    float r = 0;\n    if (SHAPE == 1) { r = a; }\n    else if (SHAPE == 2) { r = a * 2; }\n    return r;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 構成によらない領域の中で属性を書いた関数の属性で、書き分けたマクロを使用しても、関数を定義ごとに複製することを検証する。
    /// 仮引数の並びに、まだ処理していない構成によらない領域があってもよい。
    /// </summary>
    /// <remarks>
    /// Unreal の NaniteRasterizer.usf の <c>MicropolyRasterize</c> の形。<c>#if WORKGRAPH_NODE</c> の中で属性を書き、
    /// <c>[numthreads(THREADGROUP_SIZE, 1, 1)]</c> (<c>NANITE_VERT_REUSE_BATCH</c> で書き分ける) の後ろの仮引数の並びにも <c>#if WORKGRAPH_NODE</c> がある。
    /// 以前は文の始まりの目印が指令で消え、関数を複製できずに値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 構成によらない領域の属性の後ろで書き分けたマクロを使用しても関数を複製する()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _ _BATCH\n#define NODE 1\n#ifdef _BATCH\n#define TG 32\n#else\n#define TG 64\n#endif\n"
            + "float G() { return 1; }\n#if NODE\n[WaveSize(32)]\n#endif\n[numthreads(TG, 1, 1)]\nvoid CS(uint id : SV_DispatchThreadID\n#if NODE\n    , uint gi : SV_GroupIndex\n#endif\n    )\n{\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// <c>#ifdef</c> で本体を 2 つの領域に分けて書き分ける関数も、頭を分岐ごとに複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// 分岐の組がどの構成にも存在しないかは、<c>#ifdef</c> の条件も読んで判定する。属性の付いた関数の頭も複製する。
    /// </remarks>
    [Fact]
    public void ifdefで本体を二つの領域に分けて書き分ける関数も頭を複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _IN0 _IN1\nRWTexture2D<float> o;\n[numthreads(8, 8, 1)]\nvoid CS(uint3 id : SV_DispatchThreadID)\n#ifdef _IN0\n{\n    o[id.xy] = 1;\n}\n#endif\n#ifdef _IN1\n{\n    o[id.xy] = 2;\n}\n#endif\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// <c>else</c> の後ろで本体を書き分ける領域は、前の if 文ごと分岐に複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の HairStrandsVisibilityTile.usf の形 (<c>if (bForceOutputAllTiles) { … } else</c> / <c>#if PERMUTATION_INPUT_TYPE == 0</c> / <c>{ … }</c> /
    /// <c>#elif PERMUTATION_INPUT_TYPE == 1</c> / <c>{ … }</c> / <c>#endif</c>)。<c>else</c> から先だけを複製すると、1 本の木に <c>else</c> が続く。
    /// どの分岐も通らない組はどの構成にも存在しないので並べない。以前は並べず、片方の値の木を作っていた。
    /// </remarks>
    [Fact]
    public void elseの後ろで本体を書き分ける領域は前のif文ごと複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            "#pragma multi_compile _IN0 _IN1\nRWTexture2D<float> o;\n[numthreads(8, 8, 1)]\nvoid CS(uint3 id : SV_DispatchThreadID)\n{\n    bool f = false;\n    if (id.x == 0)\n    {\n        f = true;\n    }\n    else\n#if defined(_IN0)\n    {\n        f = o[id.xy] > 0;\n    }\n#elif defined(_IN1)\n    {\n        f = o[id.xy] < 0;\n    }\n#endif\n    o[id.xy] = f;\n}\n");

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 前の領域の if 文の続きの <c>else</c> を、入れ子の領域の中に書く 2 つの領域は、2 つの領域をまとめて分岐ごとに複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の ReflectionEnvironmentComposite.ush の形 (<c>#if BOX</c> / <c>#if SPHERE</c> / <c>BRANCH if (…)</c> / <c>#endif</c> / <c>{ … }</c> / <c>#endif</c> /
    /// <c>#if SPHERE</c> / <c>#if BOX</c> / <c>else</c> / <c>#endif</c> / <c>{ … }</c> / <c>#endif</c>)。前の領域はそれだけでは閉じているが、
    /// 後ろに <c>else</c> が続くので、中の if 文は閉じていない。以前は後ろの領域を並べず、<c>_S</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 後ろの領域のelseが続く領域は2つの領域をまとめて複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma multi_compile _ _B
            #pragma multi_compile _ _S
            RWTexture2D<float> o;
            [numthreads(8, 8, 1)]
            void CS(uint3 id : SV_DispatchThreadID)
            {
                float v = 0;
            #if defined(_B)
              #if defined(_S)
                [branch] if (id.x > 0)
              #endif
                {
                    v = 1;
                }
            #endif
            #if defined(_S)
              #if defined(_B)
                else
              #endif
                {
                    v = 3;
                }
            #endif
                o[id.xy] = v;
            }
            """);

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
        Assert.Contains(compilation.Programs[0].Tree.PreprocessResult.Tokens, t => t.Text == "else");
    }

    /// <summary>
    /// どの分岐も、領域の前で開いたブロックを閉じる領域は、ブロックを開いた文から分岐ごとに複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の DistanceFieldShadowingShared.ush の <c>RayTraceHeightfieldLocal</c> の形。for 文の本体の途中の <c>#if</c> / <c>#else</c> の
    /// どちらの分岐でも、for 文の <c>}</c> を閉じて <c>return</c> まで書く。以前は並べず、<c>_Q</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void どの分岐も前で開いたブロックを閉じる領域はブロックを開いた文から複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma multi_compile _ _Q
            RWTexture2D<float> o;
            float Trace(float m)
            {
                float v = 1;
                for (float i = 0; i < m; ++i)
                {
                    v = min(v, i);
            #if defined(_Q)
                    if (v > 0.5)
                    {
                        v = 0.5;
                    }
                    if (v < 0.01)
                    {
                        break;
                    }
                }
                return v * 2;
            #else
                    if (v < 0.01)
                    {
                        break;
                    }
                }
                return v;
            #endif
            }
            [numthreads(8, 8, 1)]
            void CS(uint3 id : SV_DispatchThreadID)
            {
                o[id.xy] = Trace(id.x);
            }
            """);

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 関数の頭で使用する書き分けたマクロの複製は、仮引数の並びの途中に <c>#define</c> があっても関数ごとに複製して並べることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の PixelShaderOutputCommon.ush の形 (属性のマクロ <c>PIXELSHADER_EARLYDEPTHSTENCIL</c> を頭に書いた <c>MainPS</c> の仮引数の並びの途中で
    /// <c>#define SUBSTRATE_OUTPUT_GBUFFER …</c> と定義する)。以前は複製できず、<c>_A</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 仮引数の並びの途中にdefineがある関数も頭で使用するマクロの定義ごとに複製して並べる()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma multi_compile _ _A
            #if defined(_A)
            #define GROUP [numthreads(8, 8, 1)]
            #endif
            #ifndef GROUP
            #define GROUP [numthreads(4, 4, 1)]
            #endif
            RWTexture2D<float> o;
            GROUP
            void CS(uint3 id : SV_DispatchThreadID
            #define USE_GROUP_ID 1
            #if USE_GROUP_ID
                , uint3 gid : SV_GroupID
            #endif
                )
            {
                o[id.xy] = gid.x;
            }
            """);

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐で定義したマクロを、取り込んだヘッダがどの構成でも定義し直したら、後ろの <c>#if</c> で読んでも並べ直さないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の LumenSceneDirectLightingStochastic.usf の形 (<c>#if USE_RECT_LIGHT</c> の中で <c>USE_SOURCE_TEXTURE</c> を 1 と定義し、
    /// 取り込む MegaLights.ush がどの構成でも定義し直し、RectLight.ush が関数の本体の <c>#if USE_SOURCE_TEXTURE</c> で読む)。
    /// 以前は並べた分岐で定義したマクロを使用したとして、<c>_A</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 並べた分岐で定義したマクロをどの構成でも定義し直したら後ろで読んでも並べ直さない()
    {
        ShaderCompilation compilation = CompileWithUserHeaders(
            """
            #pragma multi_compile _ _A
            #if defined(_A)
            #define USE_X 1
            #endif
            #include "Redefine.hlsl"
            #include "Use.hlsl"
            RWTexture2D<float> o;
            [numthreads(8, 8, 1)]
            void CS(uint3 id : SV_DispatchThreadID)
            {
                o[id.xy] = Sample();
            }
            """,
            ("Redefine.hlsl", "#define USE_X 0\n"),
            ("Use.hlsl", "float Sample()\n{\n#if USE_X\n    return 1;\n#else\n    return 0;\n#endif\n}\n"));

        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐の中で <c>##</c> でつないで作るマクロの名前は、分岐の条件の下で決まる定義で展開することを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の Platform.ush の形 (<c>#if PLATFORM_SUPPORTS_REAL_TYPES</c> の中の <c>DEFINE_SELECT(half)</c> が <c>TYPE##2</c> で <c>half2</c> を作る。
    /// その分岐の中では <c>half2</c> は定義されていない)。以前はマクロ表の定義 (既定の構成の <c>float2</c>) で展開し、<c>_REAL</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 並べた分岐の中でつないで作るマクロの名前は分岐の条件で決まる定義で展開する()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma multi_compile _ _REAL
            #if !defined(_REAL)
            #define half float
            #define half2 float2
            #endif
            #define DEFINE_TWICE(TYPE) TYPE##2 Twice(TYPE a) { return TYPE##2(a, a); }
            DEFINE_TWICE(float)
            #if defined(_REAL)
            DEFINE_TWICE(half)
            #endif
            RWTexture2D<float2> o;
            [numthreads(8, 8, 1)]
            void CS(uint3 id : SV_DispatchThreadID)
            {
                o[id.xy] = Twice(1.0);
            }
            """);

        Assert.Equal("", DescribeVariants(compilation));
        Assert.Contains(compilation.Programs[0].Tree.PreprocessResult.Tokens, t => t.Text == "half2");
    }

    /// <summary>
    /// 関数の定義に展開するマクロの呼び出しの後ろでも、次の呼び出しを書き分けたマクロの定義ごとに複製することを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の DualPixelVectorization.ush の形 (<c>DEFINE_DPV_FUNCTION_FOR_FLOAT_VECTORS(…)</c> / <c>DEFINE_DPV_FUNCTION_FOR_HALF_VECTORS(…)</c>)。
    /// 展開が <c>}</c> で終わると文の始まりの目印を置かず、2 つ目の呼び出しを複製できずに <c>_A</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 関数の定義に展開するマクロの後ろの呼び出しも定義ごとに複製する()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma multi_compile _ _A
            #ifdef _A
            #define EXTRA(F) float F(float x) { return x * 2; }
            #else
            #define EXTRA(F)
            #endif
            #define BASE(F) float F(float x) { return x; }
            BASE(One)
            EXTRA(Two)
            RWTexture2D<float> o;
            [numthreads(8, 8, 1)]
            void CS(uint3 id : SV_DispatchThreadID)
            {
                o[id.xy] = One(1.0);
            }
            """);

        Assert.Empty(compilation.Programs[0].Tree.Diagnostics);
        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 書き分けたマクロの値が、<c>#if</c> とそれに続く <c>#elif</c> のどれでも決して成り立たない条件になる連なりは、並べ直さないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TSRUpdateHistory.usf の形 (<c>CONFIG_SAMPLES</c> を品質ごとに名前 1 つで定義し、<c>#if CONFIG_SAMPLES == CONFIG_SAMPLES_1X1</c> /
    /// <c>#elif CONFIG_SAMPLES == CONFIG_SAMPLES_3X3</c> / <c>#else</c> と読む)。以前は <c>#elif</c> の展開で並べた分岐で定義したマクロを使用したと数え、
    /// 品質のキーワードの構成を作っていた。
    /// </remarks>
    [Fact]
    public void elifの条件が決して成り立たないと読めたら並べ直さない()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma multi_compile _Q0 _Q1 _Q2
            #define S_PLUS 2
            #define S_FAR 5
            #define S_3X3 1
            #if defined(_Q0) || defined(_Q1)
            #define S S_PLUS
            #else
            #define S S_FAR
            #endif
            #if S == S_1X1
            #define K 1
            #elif S == S_3X3
            #define K 9
            #else
            #define K 5
            #endif
            RWTexture2D<float> o;
            [numthreads(8, 8, 1)]
            void CS(uint3 id : SV_DispatchThreadID)
            {
                o[id.xy] = K;
            }
            """);

        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 並べた分岐の中で文の複製を諦めた文も、関数形式マクロの実引数の中のマクロを、分岐の条件で決まる定義で展開することを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TSRUpdateHistory.usf の形 (<c>DIM_16BIT_VALU</c> で書き換えた関数の中の <c>if (all(or(… &lt;= tsr_half(0.0).xx, …))) { … } else</c> /
    /// <c>#endif</c>。単位が <c>else</c> で切れて複製できない)。以前は実引数の <c>tsr_half</c> をマクロ表の定義で展開し、<c>_H</c> の値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 並べた分岐の中の実引数のマクロも分岐の条件で決まる定義で展開する()
    {
        ShaderCompilation compilation = Compile(
            """
            #pragma multi_compile _ _H
            #ifdef _H
            #define tv half
            #else
            #define tv float
            #endif
            #define OR(a, b) ((a) || (b))
            RWTexture2D<float> o;
            #ifdef _H
            float F(float x)
            {
                float r = 0;
            #if 1
                if (OR(x <= tv(0.0), x > 1.0))
                {
                    r = 1;
                }
                else
            #endif
                {
                    r = 2;
                }
                return r;
            }
            #endif
            [numthreads(8, 8, 1)]
            void CS(uint3 id : SV_DispatchThreadID)
            {
                o[id.xy] = 1;
            }
            """);

        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>
    /// 定義だけを書き分ける領域の条件が、本体を通して並べた分岐のマクロを読んでも、領域を補えたら並べ直さないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の DualPixelVectorization.ush の形 (<c>#define PLATFORM_SUPPORT_16BITS_DPV (PLATFORM_SUPPORTS_REAL_TYPES)</c> と <c>#if PLATFORM_SUPPORT_16BITS_DPV</c>。
    /// Platform.ush が並べた <c>#ifndef PLATFORM_SUPPORTS_REAL_TYPES</c> で既定の値を与える)。以前は本体を通した名前だけをすぐ並べ直しにし、
    /// <c>HAS_REAL</c> の構成を作っていた。
    /// </remarks>
    [Fact]
    public void 定義の領域の条件が本体を通して並べた分岐のマクロを読んでも補えたら並べ直さない()
    {
        ShaderCompilation compilation = CompileWithUserHeaders(
            """
            #pragma multi_compile _ HAS_REAL
            #include "Real.hlsl"
            RWTexture2D<float> o;
            [numthreads(8, 8, 1)]
            void CS(uint3 id : SV_DispatchThreadID)
            {
                o[id.xy] = Ident(1.0);
            }
            """,
            ("Real.hlsl", "#ifndef HAS_REAL\n#define HAS_REAL 0\n#endif\n#define SUPPORT_REAL (HAS_REAL)\n#if SUPPORT_REAL\n#define REAL_FUNCS(F) F(half)\n#else\n#define REAL_FUNCS(F)\n#endif\n#define DECL(T) T Ident(T x) { return x; }\nfloat Ident(float x) { return x; }\nREAL_FUNCS(DECL)\n#undef DECL\nfloat After(float x) { return x; }\n"));

        Assert.Equal("", DescribeVariants(compilation));
    }

    /// <summary>値を持つシンボル <c>D</c> (0・1・2) を宣言した前処理の設定を作る。</summary>
    /// <returns>設定。</returns>
    private static PreprocessorOptions ValueSymbolOptions()
    {
        ImmutableHashSet<string> symbols = ["D==0", "D==1", "D==2"];
        return new PreprocessorOptions
        {
            BothBranchSymbols = symbols,
            DeclaredSymbols = symbols,
            ConfigurationSymbols = symbols.Union(VariantValues.Collect(symbols).Keys),
            ValueSymbols = VariantValues.Collect(symbols),
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("D", "0"),
            HoistConditionalMacros = true,
        };
    }

    /// <summary>
    /// 値を持つシンボルをコードで展開したリテラルに、値の出どころ (どのシンボルから展開したか) が付くことを検証する。
    /// </summary>
    /// <remarks>
    /// 手順 10 (条件ごとの定数) の前処理。<c>[numthreads(THREADGROUP_SIZE, 1, 1)]</c> のように値をコードで使用しても、
    /// 構文と型は値によらない。値の出どころで、1 本の木の中で構成ごとの値を求められるようにする。
    /// マクロの実引数として渡しても付く。
    /// </remarks>
    [Fact]
    public void 値を持つシンボルをコードで展開したリテラルに値の出どころが付く()
    {
        SourceText root = SourceText.From(
            "#define PLUS_ONE(x) (x + 1)\n[numthreads(D, 1, 1)]\nvoid CS() { }\nstatic const uint kNext = PLUS_ONE(D);\n",
            "Root.usf");

        PreprocessResult result = new ShaderPreprocessor(ValueSymbolOptions()).Preprocess(root);

        Assert.Equal("D", Assert.Single(result.ValueConstantSymbols));
        Assert.Empty(result.CodeValueSymbols);
        Assert.Equal(2, result.Tokens.Count(t => t.ValueSymbol == "D" && t.Text == "0"));
    }

    /// <summary>
    /// 値の出どころが付いたリテラルを <c>##</c> でつなぐか <c>#</c> で文字列にすると、値ごとの木を作る名前として記録することを検証する。
    /// </summary>
    /// <remarks>
    /// つないだ名前 (<c>v0</c> と <c>v1</c>) や文字列 (<c>"0"</c> と <c>"1"</c>) は値によって変わるので、条件ごとの定数にはならない。
    /// <c>##</c> と <c>#</c> の実引数は展開しないので、入れ子のマクロが展開してから渡す形だけが当たる。
    /// </remarks>
    /// <param name="code">コード。</param>
    [Theory]
    [InlineData("#define CAT(a, b) a##b\n#define CAT2(a, b) CAT(a, b)\nfloat CAT2(v, D);\n")]
    [InlineData("#define STR(a) #a\n#define STR2(a) STR(a)\nstatic const string kName = STR2(D);\n")]
    public void 値の出どころが付いたリテラルをつなぐか文字列にすると値ごとの木を作る(string code)
    {
        PreprocessResult result = new ShaderPreprocessor(ValueSymbolOptions()).Preprocess(SourceText.From(code, "Root.usf"));

        Assert.Equal("D", Assert.Single(result.CodeValueSymbols));
        Assert.DoesNotContain(result.Tokens, t => t.ValueSymbol is not null);
    }
}
