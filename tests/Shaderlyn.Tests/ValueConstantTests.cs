using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>
/// 値を持つシンボルをコードで使用したファイルを、値ごとの木に分けずに 1 本の木で解析する (条件ごとの定数) ことを検証する。
/// </summary>
/// <remarks>
/// <para>
/// どのテストも、値ごとの木で解析した指摘と、1 本の木で解析した指摘が一致することを確認する
/// (1 本の木で、ほかの値の構成の検査が抜けていない)。
/// </para>
/// <para>値を持つシンボルは <c>N</c> で、値は 2 と 4 (既定は 2)。</para>
/// </remarks>
/// <param name="output">テストの出力。</param>
public sealed class ValueConstantTests(ITestOutputHelper output)
{
    /// <summary>
    /// 値によって長さの違う配列を、長さの決まった仮引数に渡すと、食い違う値の構成で報告することを検証する。
    /// </summary>
    [Fact]
    public void 値で長さの変わる配列の食い違いを値の構成で報告する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            Prefix + "void Take(uint a[2]) { }\n[numthreads(N, 1, 1)]\nvoid CS(uint3 id : SV_DispatchThreadID)\n{\n    uint samples[N];\n    Take(samples);\n}\n");

        Assert.Equal(separate.ToArray(), oneTree.ToArray());
        Assert.Contains(oneTree, d => d.Contains("uint[4]", StringComparison.Ordinal));
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>同じシンボルで長さを書いた配列どうしは、どの値でも食い違わないことを検証する。</summary>
    [Fact]
    public void 同じシンボルで長さを書いた配列どうしは食い違わない()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            Prefix + "void Take(uint a[N]) { }\n[numthreads(N, 1, 1)]\nvoid CS(uint3 id : SV_DispatchThreadID)\n{\n    uint samples[N];\n    Take(samples);\n}\n");

        Assert.Equal(separate.ToArray(), oneTree.ToArray());
        Assert.Empty(oneTree);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>値で決まる添字が、ほかの値の構成で範囲外になることを報告することを検証する (既定の値では範囲内)。</summary>
    [Fact]
    public void 値で決まる添字の範囲外をほかの値の構成で報告する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            Prefix + "[numthreads(1, 1, 1)]\nvoid CS(uint3 id : SV_DispatchThreadID)\n{\n    uint samples[3];\n    samples[N] = id.x;\n}\n");

        Assert.Equal(separate.Select(StripCondition).ToArray(), oneTree.Select(StripCondition).ToArray());
        Assert.NotEmpty(oneTree);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>配列と構造体の変換の誤りを、値の構成ごとに報告することを検証する。</summary>
    [Theory]
    [InlineData("HL0371", "[numthreads(1, 1, 1)] void CS() { uint a[N]; uint b[2]; b = a; }")]
    [InlineData("HL0371", "[numthreads(1, 1, 1)] void CS() { uint a[N]; uint2 b[2]; b = a; }")]
    [InlineData("HL0371", "struct S { uint v[N]; }; [numthreads(1, 1, 1)] void CS() { S s; uint b[2]; b = s.v; }")]
    [InlineData("HL0363", "struct S { uint v[N]; }; [numthreads(1, 1, 1)] void CS() { uint2 v = 0; S s = (S)v; }")]
    public void 変換の誤りを値の構成で報告する(string rule, string source)
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(Prefix + source + "\n");

        Assert.Equal(separate.Select(StripCondition).ToArray(), oneTree.Select(StripCondition).ToArray());
        Assert.Contains(oneTree, d => d.Contains(rule, StringComparison.Ordinal));
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>値によって長さの変わる配列の初期化子の個数の食い違いを報告することを検証する。</summary>
    [Fact]
    public void 値で長さの変わる配列の初期化子の個数を報告する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            Prefix + "[numthreads(1, 1, 1)]\nvoid CS(uint3 id : SV_DispatchThreadID)\n{\n    float weights[N] = { 1, 2 };\n}\n");

        Assert.NotEmpty(oneTree);
        Assert.Equal(separate.Select(StripCondition).ToArray(), oneTree.Select(StripCondition).ToArray());
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>型の引数に値を使用したら、値ごとの木を作ることを検証する。</summary>
    [Fact]
    public void 型の引数に値を使用した宣言は値ごとに複製する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            Prefix + "[numthreads(1, 1, 1)]\nvoid CS(uint3 id : SV_DispatchThreadID)\n{\n    vector<float, N> v = 0;\n}\n");

        Assert.Equal(separate.ToArray(), oneTree.ToArray());
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 値を持つシンボルを構成によらない条件 (<c>#ifndef N</c>) でしか読まないファイルは、値ごとの木を作らないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の LumenReflectionTracing.usf の <c>#ifndef THREADGROUP_SIZE</c> / <c>#define THREADGROUP_SIZE 1</c> の形 (コードではほかの単位でしか使用しない)。
    /// 値を持つシンボルはどの構成でも定義されているので、<c>#ifndef</c> の条件は値によらず、どの値でも木は同じである。
    /// 以前は値の条件を 1 つでも並べた場合に限って、すべての値を並べたと数え、この形では値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void 構成によらない条件でしか読まない値を持つシンボルは値ごとの木を作らない()
    {
        Analyze(Prefix + "float4 main() : SV_Target { return 1; }\n", oneTree: true, out ShaderCompilation compilation);

        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>値を持つシンボルの名前の説明 (ホバー) に、宣言した値を並べることを検証する。</summary>
    /// <remarks>1 本の木のマクロ表は既定の値 (2) の定義しか持たない。定義だけを出すと、ほかの値 (4) の構成が無いように読める。</remarks>
    [Fact]
    public void 値を持つシンボルの説明に宣言した値を並べる()
    {
        string code = Prefix + "static const uint kCount = N;\n";
        Analyze(code, oneTree: true, out ShaderCompilation compilation);

        Shaderlyn.LanguageServer.HoverResult? hover = Shaderlyn.LanguageServer.HoverBuilder.Build(compilation, code.LastIndexOf("N;", StringComparison.Ordinal));

        Assert.NotNull(hover);
        Assert.Contains("宣言した値: 2・4", hover.Value.Markdown, StringComparison.Ordinal);
    }

    /// <summary>
    /// 解析しているファイルの <c>#define</c> だけの領域の条件で、別の <c>#define</c> だけの領域が定義したマクロの値を読んでも、値ごとの木を作らないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の SSRTDiffuseIndirect.usf の <c>#if QUALITY == 1</c> / <c>#define CONFIG_RAY_COUNT 4</c> / … と、<c>#if CONFIG_RAY_COUNT == 4</c> / <c>#define TILE_PIXEL_SIZE_X 8</c> / … の形。
    /// 解析しているファイルの定義は経路の条件で記録するので、経路の条件を読めれば、選んだ分岐によらずどの分岐の定義も残る。
    /// 以前は後ろの条件で値を読んだことを補えなかった使用と数え、値ごとの木を作っていた。
    /// </remarks>
    [Fact]
    public void defineだけの領域の条件で別の領域のマクロの値を読んでも値ごとの木を作らない()
    {
        Analyze(
            "#if N == 2\n#define COUNT 4\n#else\n#define COUNT 8\n#endif\n#if COUNT == 4\n#define TILE 8\n#else\n#define TILE 4\n#endif\n"
            + "float F()\n{\n    float a = COUNT;\n    float b = TILE;\n    return a + b;\n}\n",
            oneTree: true,
            out ShaderCompilation compilation);

        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 条件ごとに値の違うマクロで長さを書いた配列を、長さの決まった仮引数に渡すと、食い違う構成で報告することを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の TemporalAA.usf の <c>AA_SAMPLES</c> の形。文を複製できない位置 (<see cref="UnhoistableLoop"/>) で使用しても、値ごとの木を作らない。
    /// 以前は文を複製できる位置ではマクロの定義ごとに宣言を複製し、同じ名前の宣言が 2 つになって、長さの比較が抜けていた。
    /// </remarks>
    [Fact]
    public void 条件ごとに値の違うマクロで長さを書いた配列の食い違いを報告する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            MacroPrefix + "void Take(float a[3]) { }\nfloat G()\n{\n    float w[S];\n    Take(w);\n    return w[0];\n}\n" + UnhoistableLoop);

        Assert.Equal(separate.ToArray(), oneTree.ToArray());
        Assert.Contains(oneTree, d => d.Contains("float[5]", StringComparison.Ordinal));
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>条件ごとに値の違うマクロで決まる添字が、ほかの構成で範囲外になることを報告することを検証する (既定の構成では範囲内)。</summary>
    [Fact]
    public void 条件ごとに値の違うマクロで決まる添字の範囲外を報告する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            MacroPrefix + "float G(float x)\n{\n    float w[4];\n    w[S] = x;\n    return w[0];\n}\n" + UnhoistableLoop);

        Assert.Equal(separate.Select(StripCondition).ToArray(), oneTree.Select(StripCondition).ToArray());
        Assert.NotEmpty(oneTree);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 条件ごとに値の違うマクロの値で分けた分岐の中の添字は、その分岐が成り立つ構成の長さだけで判定することを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の GPUFastFourierTransformCore.ush の <c>#if (RADIX == 8)</c> の中の <c>v[7]</c> (<c>v</c> の長さは <c>RADIX</c>) の形。
    /// 添字を書いた位置の条件を見ないと、ほかの値 (<c>RADIX</c> が 2) の構成で範囲外と報告する。
    /// </remarks>
    [Fact]
    public void 条件ごとに値の違うマクロの値で分けた分岐の中の添字はその構成の長さで判定する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            MacroPrefix + "float G(float x)\n{\n    float w[S];\n#if S == 5\n    w[4] = x;\n#endif\n    return w[0];\n}\n" + UnhoistableLoop);

        Assert.Equal(separate.ToArray(), oneTree.ToArray());
        Assert.Empty(oneTree);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 並べた分岐 (コードも含む分岐) で整数のリテラル 1 つに定義したマクロも、文を複製できない位置で使用して、そのシンボルを並べ直さないことを検証する。
    /// </summary>
    /// <remarks>Unreal の TSRCommon.ush の <c>CONFIG_CHANNEL_COUNT</c> (アルファの有無の分岐で 4・3 と定義し、型のマクロと並べる) の形。</remarks>
    [Fact]
    public void 並べた分岐で定義した整数のマクロを複製できない位置で使用してもシンボルを並べ直さない()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            Prefix + "#if N == 2\n#define S 3\nstatic const float kScale = 1;\n#else\n#define S 5\nstatic const float kScale = 2;\n#endif\n"
            + "void Take(float a[3]) { }\nfloat G()\n{\n    float w[S];\n    Take(w);\n    return w[0] * kScale;\n}\n" + UnhoistableLoop);

        Assert.Equal(separate.ToArray(), oneTree.ToArray());
        Assert.Contains(oneTree, d => d.Contains("float[5]", StringComparison.Ordinal));
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>型の引数に条件ごとに値の違うマクロを使用したら、値ごとの木を作ることを検証する。</summary>
    [Fact]
    public void 型の引数に条件ごとに値の違うマクロを使用した宣言は値ごとに複製する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            MacroPrefix + "float G()\n{\n    vector<float, S> v = 0;\n    return v.x;\n}\n" + UnhoistableLoop);

        Assert.Equal(separate.Select(StripCondition).ToArray(), oneTree.Select(StripCondition).ToArray());
        Assert.Contains(oneTree, d => d.StartsWith("HL0379", StringComparison.Ordinal) && d.Contains("構成：N == 4 のとき", StringComparison.Ordinal));
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary><c>##</c> でつないだ条件ごとに値の違うマクロは、値ごとの木を作ることを検証する (つないだ名前は値によって変わる)。</summary>
    [Fact]
    public void つないだ条件ごとに値の違うマクロを使用した文は値ごとに複製する()
    {
        (ImmutableArray<string> separate, ImmutableArray<string> oneTree, ShaderCompilation compilation) = AnalyzeBoth(
            MacroPrefix + "#define CAT2(a, b) a ## b\n#define CAT(a, b) CAT2(a, b)\nfloat G()\n{\n    float CAT(w, S) = 0;\n    return w3;\n}\n" + UnhoistableLoop);

        Assert.Equal(separate.ToArray(), oneTree.ToArray());
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary><c>N</c> の値ごとに値の違うマクロ <c>S</c> (3 と 5) を定義する。</summary>
    private const string MacroPrefix = Prefix + "#if N == 2\n#define S 3\n#else\n#define S 5\n#endif\n";

    /// <summary>
    /// <c>S</c> を、文を複製できない位置で使用する関数 (Unreal の TemporalAA.usf の <c>for (uint i = 0; i &lt; AA_SAMPLES; i++)</c> の形)。
    /// 本体の <c>#if</c> の領域が <c>else</c> で終わるので文の複製ができず、for 文の本体に <c>#undef</c> があるので for 文ごとの複製もできない。
    /// 条件ごとの定数のマクロとして残さなければ、<c>N</c> の値ごとの木を作る。
    /// </summary>
    private const string UnhoistableLoop =
        "float Loop(float x)\n{\n    for (uint i = 0; i < S; i++)\n    {\n#if N == 4\n        if (i == 2) { x = 0; }\n        else\n#endif\n        {\n#define LOCAL_W 1\n            x += LOCAL_W;\n        }\n#undef LOCAL_W\n    }\n    return x;\n}\n";

    /// <summary>
    /// どのコードの前にも置く、<c>N</c> の既定の値 (Unreal の <c>#ifndef THREADGROUP_SIZE</c> / <c>#define THREADGROUP_SIZE 1</c> と同じ形)。
    /// 条件に現れない名前は構成の候補にならないので、これが無いと、値ごとの木を作る設定でも値ごとの木を作らない。
    /// </summary>
    private const string Prefix = "#ifndef N\n#define N 2\n#endif\n";

    /// <summary>報告の文から、構成の条件の部分を除く。</summary>
    /// <param name="diagnostic">報告を表す文字列。</param>
    /// <returns>条件を除いた文字列。</returns>
    /// <remarks>
    /// 初期化子の個数の報告 (CF0410 系) は、値ごとの木では木ごとに構成を数えて条件を添える。1 本の木では値の条件まで添える。
    /// 報告の有無と位置と個数は同じであることを比較する。
    /// </remarks>
    private static string StripCondition(string diagnostic)
        => Regex.Replace(diagnostic, " \\(構成：.*$|(?<=: )構成：.*? のとき、", string.Empty, RegexOptions.Singleline);

    /// <summary>値ごとの木と 1 本の木の両方で解析する。</summary>
    /// <param name="code">コード。</param>
    /// <returns>それぞれの指摘 (ID・行・文) と、1 本の木で解析した結果。</returns>
    private (ImmutableArray<string> Separate, ImmutableArray<string> OneTree, ShaderCompilation Compilation) AnalyzeBoth(string code)
    {
        ImmutableArray<string> separate = Analyze(code, oneTree: false, out ShaderCompilation separated);

        // 値ごとの木を作る設定では、実際に値ごとの木を作っている (比較の意味がある)。
        Assert.NotEmpty(separated.SymbolVariants);
        ImmutableArray<string> oneTree = Analyze(code, oneTree: true, out ShaderCompilation compilation);
        return (separate, oneTree, compilation);
    }

    /// <summary><c>N</c> を宣言した環境で 1 ファイルを解析する。</summary>
    /// <param name="code">コード。</param>
    /// <param name="oneTree">値の出どころだけで使用したシンボルを、1 本の木で解析するか。</param>
    /// <param name="compilation">解析した結果。</param>
    /// <returns>指摘 (ID・行・文)。並べ替えてある。</returns>
    private ImmutableArray<string> Analyze(string code, bool oneTree, out ShaderCompilation compilation)
    {
        SourceText text = SourceText.From(code, "test.hlsl");

        compilation = ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text)],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = VariantSpace.ForValues("N", [2, 4]) }),
            ShaderSourceInfo.None,
            oneTree ? SemanticsOptions.Default : new SemanticsOptions { BothBranchSymbols = [] });

        ImmutableArray<Diagnostic> diagnostics =
            new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        ImmutableArray<string> described =
        [
            .. diagnostics
                .Select(d => $"{d.Id} {d.Location.LineSpan.Start.Line + 1}: {d.GetMessage()}")
                .Order(StringComparer.Ordinal),
        ];

        output.WriteLine($"oneTree={oneTree} variants={string.Join(" / ", compilation.SymbolVariants.Select(v => string.Join("+", v.EnabledSymbols)))}");

        foreach (string line in described)
        {
            output.WriteLine("  " + line);
        }

        return described;
    }
}
