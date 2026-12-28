using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Tests;

/// <summary>プリプロセッサの検証を短く書くための補助。</summary>
internal static class PreprocessorHarness
{
    /// <summary>プリプロセスして結果を返す。</summary>
    public static PreprocessResult Run(string content, PreprocessorOptions? options = null)
        => new ShaderPreprocessor(options).Preprocess(SourceText.From(content, "test.hlsl"));

    /// <summary>プリプロセス結果のトークンを空白区切りの文字列にする。</summary>
    public static string Text(string content, PreprocessorOptions? options = null)
        => Join(Run(content, options).Tokens);

    /// <summary>トークン列を空白区切りの文字列にする。</summary>
    public static string Join(ImmutableArray<ShaderSyntaxToken> tokens)
        => string.Join(" ", tokens.Where(t => t.Kind != ShaderSyntaxKind.EndOfFileToken).Select(t => t.Text));

    /// <summary>診断メッセージを連結する。デバッグ表示用。</summary>
    public static string Describe(PreprocessResult result)
        => string.Join("\n", result.Diagnostics.Select(d => $"  {d.Id}: {d.GetMessage()}"));

    /// <summary>診断が 1 件も無いことを確認したうえでトークンを文字列にする。</summary>
    public static string TextWithoutDiagnostics(string content, PreprocessorOptions? options = null)
    {
        PreprocessResult result = Run(content, options);
        Assert.True(result.Diagnostics.IsEmpty, $"予期しない診断:\n{Describe(result)}");
        return Join(result.Tokens);
    }
}

public sealed class MacroExpansionTests
{
    /// <summary>名前の無い <c>#define</c> / <c>#undef</c> / <c>#ifdef</c> は、そのファイルの指令名を指すことを検証する (以前は「&lt;不明&gt;」を指していた)。</summary>
    /// <param name="content">指令の行。</param>
    [Theory]
    [InlineData("#define\n")]
    [InlineData("#undef\n")]
    [InlineData("#ifdef\n#endif\n")]
    public void 名前の無い指令は指令名を指す(string content)
    {
        Diagnostic diagnostic = Assert.Single(PreprocessorHarness.Run(content).Diagnostics, d => d.Id == "CF0002");

        Assert.Equal("test.hlsl", diagnostic.Location.FilePath);
        Assert.Equal(0, diagnostic.Location.LineSpan.Start.Line);
        Assert.Equal(1, diagnostic.Location.LineSpan.Start.Character);
    }

    /// <summary>読み飛ばす分岐の中の入れ子の指令の並びも、有効な分岐と同じく検査することを検証する。</summary>
    /// <param name="content">コード。</param>
    /// <param name="message">期待する報告の一部。</param>
    [Theory]
    [InlineData("#if 0\n#if 1\n#else\n#else\n#endif\n#endif\n", "#else は 1 つしか")]
    [InlineData("#if 0\n#if 1\n#else\n#elif 1\n#endif\n#endif\n", "#else より後に #elif")]
    public void 読み飛ばす分岐の中の指令の並びも検査する(string content, string message)
    {
        Diagnostic diagnostic = Assert.Single(PreprocessorHarness.Run(content).Diagnostics, d => d.Id == "CF0002");

        Assert.Contains(message, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    /// <summary>指令の余分な記述を、環境のコンパイラに合わせた重要度で報告することを検証する。</summary>
    [Theory]
    [InlineData("#ifdef M\n#else x\n#endif\n", "CF0003 Warning", "CF0002 Error", "CF0002 Error")]
    [InlineData("#ifdef M\n#endif x\n", "CF0003 Warning", "CF0002 Error", "CF0002 Error")]
    [InlineData("#if 0\n#ifdef M\n#endif x\n#endif\n", "CF0003 Warning", "CF0002 Error", "CF0002 Error")]
    [InlineData("#ifdef A || B\n#endif\n", "CF0003 Warning", "CF0003 Error", "CF0003 Error")]
    [InlineData("#if 0\n#ifdef A || B\n#endif\n#endif\n", "", "CF0003 Error", "CF0003 Error")]
    [InlineData("#if 0\n#if\n#endif\n#endif\n", "", "CF0002 Error", "")]
    [InlineData("#if 0\n#define\n#endif\n", "", "CF0002 Error", "")]
    [InlineData("#if\n#endif\n", "CF0002 Error", "CF0002 Error", "CF0002 Error")]
    [InlineData("#if 1\n#elif\n#endif\n", "", "CF0002 Error", "")]
    [InlineData("#if 0\n#else\n#else\n#endif\n", "CF0002 Error", "CF0003 Warning", "CF0002 Error")]
    [InlineData("#define 1A 2\n", "CF0002 Error", "CF0003 Warning", "CF0002 Error")]
    [InlineData("#undef 1\n", "CF0002 Error", "CF0003 Warning", "CF0002 Error")]
    [InlineData("#define P(a,) a\n", "CF0002 Error", "CF0002 Error", "CF0002 Error")]
    [InlineData("#define P(...) 1\n", "", "CF0002 Error", "")]
    [InlineData("#if 'a' == 97\n#endif\n", "", "", "CF0002 Error")]
    [InlineData("#if 1 ? 1 : 0\n#endif\n", "", "CF0002 Error", "")]
    [InlineData("#if 5 % 2\n#endif\n", "", "CF0002 Error", "")]
    [InlineData("#if +1 > 0\n#endif\n", "", "CF0002 Error", "")]
    [InlineData("#if 1 + 1 == 2 && ~0 == -1\n#endif\n", "", "", "")]
    [InlineData("#if FOO()\n#endif\n", "CF0002 Error", "", "CF0002 Error")]
    [InlineData("#line 5 x\n", "", "", "")]
    [InlineData("#if 0\ndon't\n#endif\n", "", "", "")]
    [InlineData("#if 1\ndon't\n#endif\n", "CF0001 Error", "CF0001 Error", "CF0001 Error")]
    public void 指令の誤りは環境のコンパイラに合わせる(string content, string dxc, string unity, string slang)
    {
        Assert.Equal(dxc, Describe(Dxc));
        Assert.Equal(unity, Describe(Dxc with { UnityRules = true }));
        Assert.Equal(slang, Describe(new() { Language = new Shaderlyn.Slang.SlangLanguageOptions() }));

        string Describe(PreprocessorOptions options)
            => string.Join(", ", PreprocessorHarness.Run(content, options).Diagnostics.Select(d => $"{d.Id} {d.Severity}"));
    }

    /// <summary>FXC のプリプロセッサが対応していない書き方を報告することを検証する。</summary>
    [Theory]
    [InlineData("#define P(...) 1\n")]
    [InlineData("#if 5 % 2\n#endif\n")]
    [InlineData("#if ~0\n#endif\n")]
    [InlineData("#if 1 << 2\n#endif\n")]
    [InlineData("#\n")]
    public void FXCが対応していない書き方を報告する(string content)
    {
        Assert.Contains(PreprocessorHarness.Run(content, Fxc).Diagnostics, d => d.Id == "CF0002");
        Assert.Empty(PreprocessorHarness.Run(content, Dxc).Diagnostics);
    }

    /// <summary>Unity は、取り込んだファイルの閉じていない引用符を、通らない分岐の中でもエラーにすることを検証する。</summary>
    [Fact]
    public void 取り込んだファイルの閉じていない引用符はUnityだけがエラーにする()
    {
        InMemoryIncludeResolver resolver = new(new Dictionary<string, string> { ["A.hlsl"] = "#if 0\ndon't\n#endif\n" });
        PreprocessorOptions options = Dxc with { IncludeResolver = resolver };

        Assert.Empty(PreprocessorHarness.Run("#include \"A.hlsl\"\n", options).Diagnostics);
        Assert.Contains(PreprocessorHarness.Run("#include \"A.hlsl\"\n", options with { UnityRules = true }).Diagnostics, d => d.Id == "CF0001");
    }

    /// <summary>FXC の規則 (Unity の既定) で読む設定。</summary>
    private static PreprocessorOptions Fxc => new() { Language = Shaderlyn.Hlsl.Parsing.HlslLanguageOptions.Default };

    /// <summary>DXC の規則 (C の規則) で読む設定。</summary>
    private static PreprocessorOptions Dxc => new() { Language = new Shaderlyn.Hlsl.Parsing.HlslLanguageOptions { LanguageVersion = Shaderlyn.Hlsl.Parsing.HlslLanguageVersion.Hlsl2018 } };

    /// <summary>FXC では、実引数の中のマクロを展開してから区切り、展開で出てきたカンマも実引数の区切りにすることを検証する。DXC は C の規則で区切る。</summary>
    /// <remarks>
    /// Windows SDK 10.0.26100 の fxc と DXC 1.8 で確認した。Unity の EntityLighting.hlsl の
    /// <c>SAMPLE_TEXTURE2D_LIGHTMAP(tex, smp, coord LIGHTMAP_SLICE_ARG_USE)</c> (DOTS インスタンシングで <c>, slice</c>) の形。
    /// </remarks>
    [Fact]
    public void FXCは実引数のマクロを展開してから区切る()
    {
        const string code = "#define TWO(a, b) ((a) + (b))\n#define C , y\nTWO(x C)\n";

        Assert.Equal("( ( x ) + ( y ) )", PreprocessorHarness.TextWithoutDiagnostics(code, Fxc));
        Assert.Contains(PreprocessorHarness.Run(code, Dxc).Diagnostics, d => d.GetMessage().Contains("引数の個数が一致しません", StringComparison.Ordinal));
    }

    /// <summary>括弧の中のカンマは、FXC でも展開の後で区切りにならないことを検証する。</summary>
    [Fact]
    public void FXCでも括弧の中の展開したカンマは区切りにならない()
    {
        Assert.Equal("( x , y )", PreprocessorHarness.TextWithoutDiagnostics("#define ONE(a) a\n#define C , y\nONE((x C))\n", Fxc));
    }

    /// <summary>FXC は <c>#</c> と <c>##</c> の被演算子にも展開した実引数を使うことを検証する (C の規則では展開しない)。</summary>
    /// <param name="code">コード。</param>
    /// <param name="fxc">FXC の結果。</param>
    /// <param name="dxc">DXC の結果。</param>
    [Theory]
    [InlineData("#define CAT(a, b) a##b\n#define N 1\nCAT(x, N)\n", "x1", "xN")]
    [InlineData("#define STR(a) #a\n#define N 1\nSTR(N)\n", "\"1\"", "\"N\"")]
    public void FXCは文字列化と連結にも展開した実引数を使う(string code, string fxc, string dxc)
    {
        Assert.Equal(fxc, PreprocessorHarness.TextWithoutDiagnostics(code, Fxc));
        Assert.Equal(dxc, PreprocessorHarness.TextWithoutDiagnostics(code, Dxc));
    }

    [Fact]
    public void オブジェクト形式マクロを展開する()
    {
        Assert.Equal("1", PreprocessorHarness.TextWithoutDiagnostics("""
            #define ONE 1
            ONE
            """));
    }

    [Fact]
    public void 関数形式マクロを展開する()
    {
        // Unity のシェーダーライブラリが依存する最も基本的な形。
        Assert.Equal("Texture2D _BaseMap ;", PreprocessorHarness.TextWithoutDiagnostics("""
            #define TEXTURE2D(name) Texture2D name
            TEXTURE2D(_BaseMap);
            """));
    }

    [Fact]
    public void 複数行にわたるマクロ定義を扱える()
    {
        // 行継続を改行として扱うと本体が 1 行目で切れる。
        // Unity のシェーダーライブラリは長いマクロを多用するため、ここを誤ると大半が壊れる。
        Assert.Equal("struct Foo { float4 a ; float4 b ; } ;", PreprocessorHarness.TextWithoutDiagnostics("""
            #define DECLARE(name) \
                struct name       \
                {                 \
                    float4 a;     \
                    float4 b;     \
                }
            DECLARE(Foo);
            """));
    }

    [Fact]
    public void 入れ子の括弧を含む実引数を一つの引数として扱う()
    {
        // FOO(float2(1, 2)) の引数は 1 つである。深さを数えないと 2 つに割れる。
        Assert.Equal("float2 ( 1 , 2 )", PreprocessorHarness.TextWithoutDiagnostics("""
            #define IDENTITY(x) x
            IDENTITY(float2(1, 2))
            """));
    }

    [Fact]
    public void マクロを入れ子に展開する()
    {
        Assert.Equal("1", PreprocessorHarness.TextWithoutDiagnostics("""
            #define A B
            #define B C
            #define C 1
            A
            """));
    }

    [Fact]
    public void 自己再帰するマクロで無限展開しない()
    {
        // 展開中のマクロを再度展開しないことで止める。
        Assert.Equal("A", PreprocessorHarness.TextWithoutDiagnostics("""
            #define A A
            A
            """));
    }

    [Fact]
    public void 相互再帰するマクロで無限展開しない()
    {
        PreprocessResult result = PreprocessorHarness.Run("""
            #define A B
            #define B A
            A
            """);

        // 停止することが要件であり、結果の値は問わない。
        Assert.NotEmpty(result.Tokens);
    }

    [Fact]
    public void 関数形式マクロは開き括弧が無ければ展開しない()
    {
        // C の規則。マクロ名を単なる識別子として参照するコードを壊さないために必要。
        Assert.Equal("FOO ;", PreprocessorHarness.TextWithoutDiagnostics("""
            #define FOO(x) x
            FOO;
            """));
    }

    [Fact]
    public void 実引数はマクロ展開してから埋め込む()
    {
        Assert.Equal("1", PreprocessorHarness.TextWithoutDiagnostics("""
            #define ONE 1
            #define IDENTITY(x) x
            IDENTITY(ONE)
            """));
    }

    [Fact]
    public void 文字列化演算子を扱える()
    {
        Assert.Equal("\"abc\"", PreprocessorHarness.TextWithoutDiagnostics("""
            #define STRINGIZE(x) #x
            STRINGIZE(abc)
            """));
    }

    [Fact]
    public void トークン連結演算子を扱える()
    {
        // a ## b が識別子 ab になるのは、融合結果を字句解析し直しているため。
        Assert.Equal("ab", PreprocessorHarness.TextWithoutDiagnostics("""
            #define PASTE(x, y) x ## y
            PASTE(a, b)
            """));
    }

    [Fact]
    public void 連なったトークン連結演算子を扱える()
    {
        // a ## b ## c のように連結が連なる形。1 回分だけ処理して抜けると、
        // 2 つ目の ## が演算子のまま出力へ漏れ、展開結果が構文として成立しなくなる。
        //
        // Unity の Common.hlsl に
        // #define FRAMEBUFFER_INPUT_FLOAT(idx) ... float4 _UnityFBInput##idx##_TexelSize
        // という定義が実在し、これを扱えないと該当のシェーダーが丸ごと解析できない。
        Assert.Equal("_Tex0_TexelSize", PreprocessorHarness.TextWithoutDiagnostics("""
            #define DECLARE(idx) _Tex##idx##_TexelSize
            DECLARE(0)
            """));
    }

    [Fact]
    public void 数字に続けて書いた名前を1つのトークンとして連結する()
    {
        // C のプリプロセッサでは 1x は 1 つのトークン (pp-number) である。
        // Unreal の ByteBuffer.usf の #define STRUCTURED_BUFFER_ACCESS(BufferName, Index) BufferName##1x[(Index)]。
        Assert.Equal("Dst1x [ ( 0 ) ]", PreprocessorHarness.TextWithoutDiagnostics("""
            #define ACCESS(Name, Index) Name##1x[(Index)]
            ACCESS(Dst, 0)
            """));
    }

    [Fact]
    public void オブジェクト形式のマクロの本体の連結を行う()
    {
        // C の規則では、関数形式でないマクロの本体の ## も連結する。
        Assert.Equal("float value1 ;", PreprocessorHarness.TextWithoutDiagnostics("""
            #define NAME value ## 1
            float NAME;
            """));
    }

    [Fact]
    public void 実引数の数字に続けて書いた名前を1つのトークンとして連結する()
    {
        // 実引数の 1D も 1 つの字句である。マクロを一段通しても同じ (glslang の Test の cppMerge.frag)。
        // 空白を挟んだ e1 D は 2 つの字句なので、e1 だけを連結する (C の規則)。
        Assert.Equal("image1D a ; image1D b ; image1 D c ;", PreprocessorHarness.TextWithoutDiagnostics("""
            #define PASTE(a, b) a##b
            #define MAKE(a, b) PASTE(a, b)
            #define SUFFIX 1D
            #define SPACED e1 D
            PASTE(image, 1D) a;
            MAKE(image, SUFFIX) b;
            MAKE(imag, SPACED) c;
            """));
    }

    [Fact]
    public void LINEを行番号に展開する()
    {
        // FXC も DXC も __LINE__ を定義する (Unreal の D3DCommon.ush の UE_DEBUG_BREAK)。
        Assert.Equal("int a = 1 ; int b = 3 ;", PreprocessorHarness.TextWithoutDiagnostics("""
            int a = __LINE__;
            #define LINE_OF_USE __LINE__
            int b = LINE_OF_USE;
            """));
    }

    [Fact]
    public void 実引数の中の同名マクロは再帰とみなさない()
    {
        // C の規則では、マクロ名の展開が抑止されるのは自分自身の置換結果の中だけである。
        // 実引数は置換より前に展開されるため、そこに同じマクロが現れても再帰ではない。
        //
        // これを再帰とみなすと、遅延連結の定番の書き方が成立しなくなる。
        // Unity の HDRP には
        // CALL_MERGE_NAME(CALL_MERGE_NAME(sampler, name), 0)
        // という入れ子の呼び出しが実在する。
        Assert.Equal("sampler_BaseMap0", PreprocessorHarness.TextWithoutDiagnostics("""
            #define MERGE_NAME(X, Y) X##Y
            #define CALL_MERGE_NAME(X, Y) MERGE_NAME(X, Y)
            CALL_MERGE_NAME(CALL_MERGE_NAME(sampler, _BaseMap), 0)
            """));
    }

    [Fact]
    public void 自分自身を含むマクロは無限展開しない()
    {
        // 実引数の扱いを緩めた結果、置換結果の中での抑止まで効かなくなっていないことを確かめる。
        Assert.Equal("SELF", PreprocessorHarness.TextWithoutDiagnostics("""
            #define SELF SELF
            SELF
            """));
    }

    [Fact]
    public void 可変長引数マクロを扱える()
    {
        Assert.Equal("f ( 1 , 2 , 3 )", PreprocessorHarness.TextWithoutDiagnostics("""
            #define CALL(fn, ...) fn(__VA_ARGS__)
            CALL(f, 1, 2, 3)
            """));
    }

    [Fact]
    public void 引数の個数が合わないと報告する()
    {
        PreprocessResult result = PreprocessorHarness.Run("""
            #define TWO(a, b) a b
            TWO(1)
            """);

        Assert.Contains(result.Diagnostics, d => d.Id == "CF0002");
    }

    [Fact]
    public void オブジェクト形式と関数形式は括弧の直前の空白で区別される()
    {
        // #define A(x) x は関数形式、#define A (x) x はオブジェクト形式で本体が (x) x になる。
        Assert.Equal("( x ) x", PreprocessorHarness.TextWithoutDiagnostics("""
            #define A (x) x
            A
            """));
    }

    [Fact]
    public void undefでマクロを解除できる()
    {
        Assert.Equal("A", PreprocessorHarness.TextWithoutDiagnostics("""
            #define A 1
            #undef A
            A
            """));
    }

    [Fact]
    public void 設定で与えた定義済みマクロが効く()
    {
        PreprocessorOptions options = new()
        {
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("SHADER_API_D3D11", "1"),
        };

        Assert.Equal("yes", PreprocessorHarness.TextWithoutDiagnostics("""
            #if defined(SHADER_API_D3D11)
            yes
            #else
            no
            #endif
            """, options));
    }

    [Fact]
    public void マクロ展開後のトークンは呼び出し位置を指す()
    {
        // 診断はコードを書いた場所に出るべきである。
        // マクロ定義の中を指しても利用者は直しようがない。
        PreprocessResult result = PreprocessorHarness.Run("""
            #define BAD_VALUE 42
            BAD_VALUE
            """);

        ShaderSyntaxToken token = Assert.Single(
            result.Tokens.Where(t => t.Kind == ShaderSyntaxKind.NumericLiteralToken));

        // 2 行目 (0 始まりで 1) にある使用箇所を指していること。
        Assert.Equal(1, token.Source.GetLinePosition(token.Span.Start).Line);
    }
}

public sealed class ConditionalCompilationTests
{
    [Theory]
    [InlineData("#if 1", "yes")]
    [InlineData("#if 0", "no")]
    [InlineData("#if 1 + 1 == 2", "yes")]
    [InlineData("#if 1 > 2", "no")]
    [InlineData("#if (1 && 0) || 1", "yes")]
    [InlineData("#if !0", "yes")]
    [InlineData("#if 0x10 == 16", "yes")]
    [InlineData("#if 1 ? 1 : 0", "yes")]
    [InlineData("#if UNDEFINED_MACRO", "no")]
    public void 条件式を評価できる(string directive, string expected)
    {
        Assert.Equal(expected, PreprocessorHarness.TextWithoutDiagnostics($"""
            {directive}
            yes
            #else
            no
            #endif
            """));
    }

    [Fact]
    public void 未定義のマクロは0として扱う()
    {
        // C の規則。未定義を誤りとすると条件付きコンパイルを使うコードが解析できない。
        Assert.Equal("no", PreprocessorHarness.TextWithoutDiagnostics("""
            #if SOME_UNDEFINED_THING
            yes
            #else
            no
            #endif
            """));
    }

    [Fact]
    public void definedはマクロ展開より先に処理される()
    {
        // 先に展開すると X が値へ置き換わり、defined が判定できなくなる。
        Assert.Equal("yes", PreprocessorHarness.TextWithoutDiagnostics("""
            #define X 0
            #if defined(X)
            yes
            #else
            no
            #endif
            """));
    }

    [Fact]
    public void マクロの展開から出たdefinedも演算子として読む()
    {
        // C では未定義の振る舞いだが、clang と glslang は defined の演算子として読む。後ろの MAC は展開しない。
        Assert.Equal("yes", PreprocessorHarness.TextWithoutDiagnostics("""
            #define MAC
            #define DEF defined
            #if DEF MAC && DEF(MAC)
            yes
            #else
            no
            #endif
            """));
    }

    [Fact]
    public void GLSLの規則では条件式を32ビットで計算し評価できない式を通る分岐とする()
    {
        const string Source = """
            #if (-2147483648 / -1) != 0 || (0xFFFFFFFF + 1) != 0
            c
            #else
            glsl
            #endif
            #if (1
            glsl
            #endif
            """;

        Assert.Equal("c", PreprocessorHarness.Text(Source));
        Assert.Equal("glsl glsl", PreprocessorHarness.Text(Source, new PreprocessorOptions { GlslRules = true }));
    }

    [Fact]
    public void ifdefとifndefを扱える()
    {
        Assert.Equal("defined notdefined", PreprocessorHarness.TextWithoutDiagnostics("""
            #define A
            #ifdef A
            defined
            #endif
            #ifndef B
            notdefined
            #endif
            """));
    }

    [Fact]
    public void elifの連鎖で最初に成立した分岐だけを採用する()
    {
        Assert.Equal("second", PreprocessorHarness.TextWithoutDiagnostics("""
            #if 0
            first
            #elif 1
            second
            #elif 1
            third
            #else
            fourth
            #endif
            """));
    }

    [Fact]
    public void 入れ子の条件分岐を扱える()
    {
        Assert.Equal("inner", PreprocessorHarness.TextWithoutDiagnostics("""
            #if 1
            #if 0
            outer
            #else
            inner
            #endif
            #endif
            """));
    }

    [Fact]
    public void 非活性な親の中の分岐は採用されない()
    {
        // 親が偽なら、子の条件が真でも出力してはならない。
        Assert.Equal("", PreprocessorHarness.TextWithoutDiagnostics("""
            #if 0
            #if 1
            should_not_appear
            #endif
            #endif
            """));
    }

    [Fact]
    public void 非活性領域のdefineは実行されない()
    {
        Assert.Equal("A", PreprocessorHarness.TextWithoutDiagnostics("""
            #if 0
            #define A 1
            #endif
            A
            """));
    }

    [Fact]
    public void 非活性領域の入れ子も正しく対応付ける()
    {
        // 非活性領域でも #if の入れ子を追わないと #endif の対応を見失う。
        Assert.Equal("after", PreprocessorHarness.TextWithoutDiagnostics("""
            #if 0
            #ifdef SOMETHING
            a
            #else
            b
            #endif
            #endif
            after
            """));
    }

    [Fact]
    public void 閉じられていない条件分岐を報告する()
    {
        PreprocessResult result = PreprocessorHarness.Run("""
            #if 1
            code
            """);

        Assert.Contains(result.Diagnostics, d => d.Id == "CF0002");
    }

    [Fact]
    public void 対応するifのないendifを報告する()
    {
        PreprocessResult result = PreprocessorHarness.Run("#endif");
        Assert.Contains(result.Diagnostics, d => d.Id == "CF0002");
    }

    [Fact]
    public void definedと開き括弧の間に空白があっても解釈できる()
    {
        // Unity のシェーダーライブラリは #if defined (SHADER_API_GAMECORE) のように
        // 空白を挟んで書いている箇所がある。
        Assert.Equal("yes", PreprocessorHarness.TextWithoutDiagnostics("""
            #define A 1
            #if defined (A)
            yes
            #else
            no
            #endif
            """));
    }

    [Fact]
    public void 長いelif連鎖から正しい分岐を選ぶ()
    {
        // Unity の Common.hlsl はグラフィックス API ごとの分岐を
        // 10 段以上の #elif で書いており、ここを誤ると
        // TEXTURE2D をはじめとするマクロがすべて未定義になる。
        PreprocessorOptions options = new()
        {
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("SHADER_API_D3D11", "1"),
        };

        Assert.Equal("d3d11", PreprocessorHarness.TextWithoutDiagnostics("""
            #if defined (SHADER_API_GAMECORE)
            gamecore
            #elif defined(SHADER_API_XBOXONE)
            xboxone
            #elif defined(SHADER_API_PS4)
            ps4
            #elif defined(SHADER_API_PS5)
            ps5
            #elif defined(SHADER_API_D3D11)
            d3d11
            #elif defined(SHADER_API_METAL)
            metal
            #else
            #error unsupported shader api
            #endif
            """, options));
    }

    [Fact]
    public void 分岐の中のdefineが呼び出し側に効く()
    {
        PreprocessorOptions options = new()
        {
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("SHADER_API_D3D11", "1"),
        };

        Assert.Equal("Texture2D _Tex ;", PreprocessorHarness.TextWithoutDiagnostics("""
            #if defined(SHADER_API_METAL)
            #define TEXTURE2D(name) MetalTexture name
            #elif defined(SHADER_API_D3D11)
            #define TEXTURE2D(name) Texture2D name
            #endif
            TEXTURE2D(_Tex);
            """, options));
    }

    [Fact]
    public void 条件式の0除算で例外を投げない()
    {
        PreprocessResult result = PreprocessorHarness.Run("""
            #if 1 / 0
            yes
            #endif
            """);

        Assert.Contains(result.Diagnostics, d => d.Id == "CF0002");
    }

    [Theory]
    [InlineData("#line 10")]
    [InlineData("#line 10 \"a.hlsl\"")]
    [InlineData("#line 10 5")]
    [InlineData("#define L1 14000\n#define L2 13\n#define E\n#line L1 + L2 (5) E")]
    public void 正しいlineは報告しない(string directive)
    {
        Assert.DoesNotContain(PreprocessorHarness.Run(directive + "\nint x;\n").Diagnostics, d => d.Id == "CF0002");
    }

    [Theory]
    [InlineData("#line", "行番号が必要")]
    [InlineData("#line 10 5 extra", "余分な記述があります: 'extra'")]
    [InlineData("#line 10 \"a.hlsl\" 5", "余分な記述があります: '5'")]
    [InlineData("#line 200 % 0", "解析できません")]
    public void lineの誤りを報告する(string directive, string expected)
    {
        PreprocessResult result = PreprocessorHarness.Run(directive + "\nint x;\n");

        Assert.Contains(result.Diagnostics, d => d.Id == "CF0002" && d.GetMessage().Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void 条件式の__LINE__を展開する()
    {
        Assert.Equal("yes", PreprocessorHarness.TextWithoutDiagnostics("""
            #if __LINE__ == 1
            yes
            #endif
            """));
    }

    [Fact]
    public void 条件式で評価した定義されていないマクロを記録する()
    {
        // && の左が 0、|| の左が 0 でないときの右は評価しないので記録しない。関数形式のマクロの名前は定義されているので記録しない。
        PreprocessorOptions options = new() { RecordUndefinedConditionIdentifiers = true };
        PreprocessResult result = PreprocessorHarness.Run("""
            #define F(x) x
            #if A
            #endif
            #if defined(B) && B
            #endif
            #if 1 || C
            #endif
            #if 0 || D
            #endif
            #if F
            #endif
            """, options);

        Assert.Equal(["A", "D"], result.UndefinedConditionIdentifiers.Select(u => u.Name));
        Assert.Empty(PreprocessorHarness.Run("#if A\n#endif\n").UndefinedConditionIdentifiers);
    }

    [Fact]
    public void ifdefの名前の後ろの記述を報告しdefinedの式への直しを添える()
    {
        // #ifdef A0 || A1 は #ifdef A0 と同じ意味で、A1 はどこにも効かない。
        PreprocessResult result = PreprocessorHarness.Run("""
            #ifdef A0 || A1
            yes
            #endif
            """);

        Diagnostic diagnostic = Assert.Single(result.Diagnostics, d => d.Id == "CF0003");

        Assert.Contains("'#if defined(A0) || defined(A1)'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Equal("if defined(A0) || defined(A1)", diagnostic.SuggestedReplacement);

        // 直しは指令名から行の終わりまでを置き換える。
        Assert.Equal("ifdef A0 || A1".Length, diagnostic.Location.Span.Length);
    }

    [Fact]
    public void ifdefの後ろの記述は評価に使わない()
    {
        // コンパイラと同じく名前 1 つだけで決める。A1 だけが定義されていても分岐は外れる。
        PreprocessorOptions options = new()
        {
            PredefinedMacros = ImmutableDictionary<string, string>.Empty.Add("A1", "1"),
        };

        Assert.DoesNotContain(
            PreprocessorHarness.Run("""
                #ifdef A0 || A1
                yes
                #endif
                """, options).Tokens,
            t => t.Text == "yes");
    }

    [Theory]
    [InlineData("#ifndef A0 || A1", "!defined(A)")]
    [InlineData("#ifdef A0 A1", "defined(A) || defined(B)")]
    [InlineData("#ifdef A0 || 1", "defined(A) || defined(B)")]
    public void 意図を一意に読めない形には直しを添えず書き方の例だけを示す(string directive, string example)
    {
        // #ifndef A || B は「どちらも無い」のか「どちらかが無い」のかが読み取れない。
        PreprocessResult result = PreprocessorHarness.Run($"{directive}\nyes\n#endif");

        Diagnostic diagnostic = Assert.Single(result.Diagnostics, d => d.Id == "CF0003");

        Assert.Null(diagnostic.SuggestedReplacement);
        Assert.Contains(example, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void ifdefの名前が1つだけなら報告しない()
    {
        PreprocessResult result = PreprocessorHarness.Run("""
            #ifdef A0 // コメントは記述に数えない
            yes
            #endif
            """);

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "CF0003");
    }
}

public sealed class IncludeHandlingTests
{
    private static PreprocessorOptions WithFiles(params (string Path, string Content)[] files)
        => new()
        {
            IncludeResolver = new InMemoryIncludeResolver(
                files.ToDictionary(f => f.Path, f => f.Content, StringComparer.OrdinalIgnoreCase)),
        };

    [Fact]
    public void includeの内容を取り込む()
    {
        Assert.Equal("float4 a ;", PreprocessorHarness.TextWithoutDiagnostics(
            """
            #include "Common.hlsl"
            """,
            WithFiles(("Common.hlsl", "float4 a;"))));
    }

    [Fact]
    public void include先で定義したマクロが呼び出し側で使える()
    {
        Assert.Equal("Texture2D _BaseMap ;", PreprocessorHarness.TextWithoutDiagnostics(
            """
            #include "Macros.hlsl"
            TEXTURE2D(_BaseMap);
            """,
            WithFiles(("Macros.hlsl", "#define TEXTURE2D(name) Texture2D name"))));
    }

    [Fact]
    public void 山括弧のincludeを扱える()
    {
        Assert.Equal("int x ;", PreprocessorHarness.TextWithoutDiagnostics(
            "#include <Sub/Header.hlsl>",
            WithFiles(("Sub/Header.hlsl", "int x;"))));
    }

    [Fact]
    public void 入れ子のincludeを扱える()
    {
        Assert.Equal("deep", PreprocessorHarness.TextWithoutDiagnostics(
            """
            #include "A.hlsl"
            """,
            WithFiles(
                ("A.hlsl", "#include \"B.hlsl\""),
                ("B.hlsl", "deep"))));
    }

    [Fact]
    public void 循環includeを検出して停止する()
    {
        PreprocessResult result = new ShaderPreprocessor(WithFiles(
                ("A.hlsl", "#include \"B.hlsl\""),
                ("B.hlsl", "#include \"A.hlsl\"")))
            .Preprocess(SourceText.From("#include \"A.hlsl\"", "test.hlsl"));

        Assert.Contains(result.Diagnostics, d => d.Id == "CF0020");
    }

    [Fact]
    public void インクルードガードがあれば二重取り込みしない()
    {
        Assert.Equal("once", PreprocessorHarness.TextWithoutDiagnostics(
            """
            #include "Guarded.hlsl"
            #include "Guarded.hlsl"
            """,
            WithFiles(("Guarded.hlsl", """
                #ifndef GUARDED_INCLUDED
                #define GUARDED_INCLUDED
                once
                #endif
                """))));
    }

    /// <summary><c>#pragma once</c> を書いたファイルを、2 度目からは取り込まないことを検証する。</summary>
    /// <remarks>
    /// Unreal Engine のヘッダは、インクルードガードではなく <c>#pragma once</c> で二重の取り込みを防ぐ。
    /// 扱わずにいると、同じヘッダを何度も展開し、宣言の重複や再定義を誤って報告し、展開の量も膨れ上がっていた。
    /// </remarks>
    [Fact]
    public void pragma_onceがあれば二重取り込みしない()
    {
        Assert.Equal("once", PreprocessorHarness.TextWithoutDiagnostics(
            """
            #include "Once.hlsl"
            #include "Once.hlsl"
            """,
            WithFiles(("Once.hlsl", """
                #pragma once
                once
                """))));
    }

    [Fact]
    public void pragma_onceがあれば互いを取り込んでも循環にしない()
    {
        // Unreal Engine の Platform.ush と BindlessResources.ush がこの形をしている。DXC は 2 度目の取り込みを飛ばす。
        PreprocessResult result = new ShaderPreprocessor(WithFiles(
                ("A.hlsl", "#pragma once\n#include \"B.hlsl\"\nfromA"),
                ("B.hlsl", "#pragma once\n#include \"A.hlsl\"\nfromB")))
            .Preprocess(SourceText.From("#include \"A.hlsl\"", "test.hlsl"));

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "CF0020");
        Assert.Equal("fromB fromA", string.Join(" ", result.Tokens.Where(t => t.Kind != ShaderSyntaxKind.EndOfFileToken).Select(t => t.Text)));
        Assert.DoesNotContain(result.Macros.Keys, name => name.Contains("once", StringComparison.Ordinal));
    }

    [Fact]
    public void 解決できないincludeは既定では報告しない()
    {
        // Unity 未インストールの環境ではパッケージ配下が軒並み解決できず、
        // 報告すると出力が埋まって他の指摘が読めなくなる。
        PreprocessResult result = PreprocessorHarness.Run(
            "#include \"Missing.hlsl\"", WithFiles());

        Assert.Empty(result.Diagnostics);
        Assert.Equal(["Missing.hlsl"], result.UnresolvedIncludes.ToArray());
    }

    [Fact]
    public void 解決できないincludeを設定で報告できる()
    {
        PreprocessorOptions options = new()
        {
            IncludeResolver = new InMemoryIncludeResolver(new Dictionary<string, string>()),
            ReportUnresolvedIncludes = true,
        };

        PreprocessResult result = PreprocessorHarness.Run("#include \"Missing.hlsl\"", options);
        Assert.Contains(result.Diagnostics, d => d.Id == "CF0021");
    }

    [Fact]
    public void 解決できたincludeを記録する()
    {
        PreprocessResult result = PreprocessorHarness.Run(
            "#include \"Common.hlsl\"",
            WithFiles(("Common.hlsl", "int x;")));

        Assert.Single(result.ResolvedIncludes);
    }
}

public sealed class PragmaHandlingTests
{
    [Fact]
    public void pragmaを記録して出力からは取り除く()
    {
        // #pragma vertex はルールが必要とするため捨ててはならないが、
        // 構文解析の入力に混ざってもいけない。
        PreprocessResult result = PreprocessorHarness.Run("""
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0
            int x;
            """);

        Assert.Equal("int x ;", PreprocessorHarness.Join(result.Tokens));
        Assert.Equal(["vertex", "fragment", "target"], result.Pragmas.Select(p => p.Name));
        Assert.Equal("vert", Assert.Single(result.Pragmas[0].Arguments).Text);
    }

    [Fact]
    public void 非活性領域のpragmaは記録しない()
    {
        PreprocessResult result = PreprocessorHarness.Run("""
            #if 0
            #pragma vertex notUsed
            #endif
            #pragma vertex used
            """);

        PragmaDirective pragma = Assert.Single(result.Pragmas);
        Assert.Equal("used", Assert.Single(pragma.Arguments).Text);
    }
}
