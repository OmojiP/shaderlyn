using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>HLSL コンパイラのエラーコードとの対応を、違反するコードで確かめる。</summary>
/// <remarks>
/// <para>
/// 表に書いただけでは、いつの間にか報告しなくなっても誰も気づかない。
/// 1 件につき 1 つ、実際に違反するコードを置いて確かめる。
/// </para>
/// <para>
/// コードの一覧は
/// https://learn.microsoft.com/ja-jp/windows/win32/direct3dhlsl/hlsl-errors-and-warnings
/// にある。
/// </para>
/// </remarks>
public sealed class HlslErrorCoverageTests
{
    private const string UrpCorePath =
        "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl";

    /// <summary>対応表に「報告する」と書いたコードと、それを起こすコード。</summary>
    /// <remarks>埋め込み HLSL の中身だけを書く。頂点・フラグメントの雛形は共通で足す。</remarks>
    public static TheoryData<string, string, string> Covered => new()
    {
        // 字句 (1001-1008)
        { "1001", "CF0001", "/* 閉じていないコメント" },
        { "1002", "CF0511", "static const uint h = 0xFFFFFFFFFFFFFFFFF;" },
        { "1003", "CF0511", "static const int o = 077777777777777777777;" },
        { "1004", "CF0511", "static const int d = 999999999999999999999999;" },

        // プリプロセッサ (1500-1521)
        { "1500", "CF0002", "#if )(\n#endif" },
        { "1502", "CF0002", "#if 1" },
        { "1503", "CF0002", "#if 1/0\n#endif" },
        { "1504", "CF0002", "#bogus_directive" },
        { "1508", "CF0002", "#elif 1\n#endif" },
        { "1509", "CF0002", "#else\n#endif" },
        { "1510", "CF0002", "#endif" },
        { "1511", "CF0002", "#define M(a, a) a" },
        { "1513", "CF0002", "#if 1\n#else\n#elif 0\n#endif" },
        { "1514", "CF0003", "#if 1\n#else\n#else\n#endif" },
        { "1516", "CF0002", "#define M(a, b) (a + b)\nstatic const int x = M(1);" },
        { "1518", "CF0002", "#if \"text\"\n#endif" },

        { "1501", "CF0002", "#if 1\n#endif _STRAY" },
        { "1519", "CF0004", "#define M 1\n#define M 2" },

        // 解析・意味 (3000-3999)
        { "3000", "CF0001", "half4 broken() : SV_Target { return 1 +* ; }" },
        { "3004", "CF0310", "static const float u = undeclaredName;" },
        { "3006", "HL0358", "void e() { extern float l = 0; }" },
        { "3007", "HL0358", "static extern float g;" },
        { "3008", "HL0358", "volatile float g;" },
        { "3010", "HL0358", "void e() { groupshared float l = 0; }" },
        { "3013", "CF0402", "half4 f(float3 v) { return v.x; }\nstatic const float u = f(float3(0,0,0), 1).x;" },
        { "3014", "CF0404", "static const float u = float3(1, 2).x;" },
        { "3017", "CF0410", "half4 g(float2 uv) { float3 a = uv; return a.x; }" },
        { "3017 配列", "HL0371", "half4 g(float2 uv) { float a[2] = { uv.x, uv.y }; uv = a; return uv.x; }" },
        { "3120", "HL0372", "Texture2D<float4> t;\nhalf4 g(uint3 p) { return t[p]; }" },
        { "3121", "HL0371", "half4 g(float2 uv) { return uv[0][0]; }" },
        { "3018", "CF0312", "half4 g(float2 uv) { return uv.z; }" },
        { "3020", "HL0357", "half4 g() { bool b = true; b += 1; return b; }" },
        { "3022", "HL0357", "SamplerState s;\nhalf4 g(float2 uv) { return uv.x + s; }" },
        { "3025", "CF0403", "void s(out float3 b) { b = 0; }\nhalf4 g() { s(float3(0,0,0)); return 0; }" },
        { "3030", "CF0510", "half4 g() { float arr[3] = {1,2,3}; return arr[5]; }\n#define COVERAGE_CALL g()" },
        { "3035", "HL0358", "struct C { const float a; };" },
        { "3047", "HL0358", "void e() { uniform float l = 0; }" },
        { "3048", "HL0358", "struct C { nointerpolation linear float a; };" },
        { "3054", "HL0358", "void e() { shared float l = 0; }" },
        { "3055", "HL0358", "inline float g;" },
        { "3062", "HL0358", "float e(uniform out float x) { x = 0; return 0; }" },
        { "3077", "HL0358", "row_major float4 g;" },
        { "3079", "CF0411", "void v() { return 1; }" },
        { "3080", "CF0501", "float3 e() { }\n#define COVERAGE_CALL half4(e(), 1)" },
        { "3082", "HL0357", "half4 g(float2 uv) { uint b = uv.x & 1; return b; }" },
        { "3083", "HL0358", "float e(point line float4 v[1]) { return 0; }" },
        { "3085", "HL0358", "snorm int g;" },
        { "3091", "HL0360", "float4 _Offset : packoffset(c0);" },
        { "3115", "HL0211", "Texture2D _A : register(t0);\nTexture2D _B : register(t0);\nhalf4 g() { return _A.Load(int3(0,0,0)) + _B.Load(int3(0,0,0)); }\n#define COVERAGE_CALL g()" },
        { "3504", "CF0510", "half4 g() { float arr[2] = {1,2}; return arr[9]; }\n#define COVERAGE_CALL g()" },
        { "3510", "CF0311", "half4 decl(float2 a);\nstatic const float u = decl(float2(0,0)).x;" },
        { "3515", "HL0359", "cbuffer CoverageBuffer : register(ps, b1) { float4 _Value; };" },
        { "3517", "CF0310", "static const float u = notDefinedAnywhere;" },
        { "3530", "HL0359", "SamplerState _CoverageSampler : register(c1);" },
        { "3541", "HL0360", "cbuffer CoverageBuffer { float4 _Value : packoffset(t2); };" },
        { "3679", "HL0358", "globallycoherent float4 g;" },
        {
            "3681", "HL0361",
            "#pragma target 5.0\nRWBuffer<float> _CoverageCounts : register(u1);\n"
            + "half4 g() { InterlockedAdd(_CoverageCounts[0], 1); return 0; }\n#define COVERAGE_CALL g()"
        },
        { "3684", "HL0357", "half4 g(double d) { return (float)(d % 2); }\n#define COVERAGE_CALL g(1)" },
        { "3706", "HL0357", "half4 g(min16int m) { return m / 2; }\n#define COVERAGE_CALL g(3)" },
        { "3721", "HL0359", "Texture2D _CoverageTexture : register(t0, space1);" },
        { "3019", "HL0370", "half4 g(float2 v) { if (v > 0) return 1; return 0; }" },
        { "3500", "HL0366", "half4 g(float x) { return x > 1 ? g(x - 1) : 0; }\n#define COVERAGE_CALL g(3)" },
        { "3037", "HL0367", "Buffer<double3> _CoverageBuffer;" },
        { "3124", "HL0367", "Buffer<SamplerState> _CoverageBuffer;" },
    };

    /// <summary>1 つの HLSL のコードが、場所によってどの規則に分かれるか。</summary>
    /// <remarks> HLSL のコードは「何が起きたか」で 1 つにまとまっているが、この解析ツールの規則は「どこで起きたか」で分けてある。直し方が場所によって違うので、そのほうが読んで直せる。</remarks>
    public static TheoryData<string, string, string> Split => new()
    {
        // 3017 ERR_UNSUPPORTED_CAST
        { "3017 return", "CF0411", "float3 f(float2 uv) { return uv; }" },
        {
            "3017 引数", "CF0401",
            "half4 t(float3 v) { return v.x; }\nhalf4 f(float2 uv) { return t(uv); }"
        },
        { "3017 初期化", "CF0410", "half4 f(float2 uv) { float3 a = uv; return a.x; }" },
        { "3017 代入", "CF0410", "half4 f(float2 uv) { float3 a = 0; a = uv; return a.x; }" },
        { "3017 型変換", "HL0363", "half4 f(float2 uv) { return (float4)uv; }" },

        // 3020 ERR_TYPE_MISMATCH。演算子を使用できない型は HL0357
        { "3020 演算子の両辺の形", "HL0364", "half4 f(float2 uv, float2x2 m) { return (uv + m).x; }" },

        // 3025。書き戻す先が存在しない式を out の引数に渡す呼び出しは CF0403
        { "3025 書き込めない先への代入", "HL0365", "half4 f(float2 uv) { const float c = uv.x; c = 2; return c; }" },

        // 3013 ERR_NOT_MATCHING_INTRINSIC など。引数の個数が合わない呼び出しは CF0402
        { "3013 組み込み関数の引数の型", "HL0361", "uint f(double d) { return asuint(d); }" },

        // 3018 ERR_SUBSCRIPT
        {
            "3018 どの構成にも無い", "CF0312",
            "struct V { float2 uv : TEXCOORD0; };\nhalf4 f(V i) { return i.notAMember; }"
        },
        { "3018 スウィズル", "CF0312", "half4 f(float2 uv) { return uv.z; }" },
        {
            "3018 その構成にだけ無い", "CF0313",
            "#pragma multi_compile _ SHADER_DEBUG\n"
            + "struct V { float2 uv : TEXCOORD0;\n#ifdef SHADER_DEBUG\nfloat4 d : COLOR;\n#endif\n};\n"
            + "half4 f(V i)\n{\n#ifdef SHADER_DEBUG\nreturn i.d;\n#else\nreturn i.d;\n#endif\n}"
        },
    };

    [Theory]
    [MemberData(nameof(Split))]
    public void 同じコードでも場所ごとに違う規則で報告する(string 場所, string ruleId, string body)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(body);

        Assert.True(
            diagnostics.Any(d => d.Id == ruleId),
            $"{場所} は {ruleId} で報告するはずが、報告したのは "
            + $"[{string.Join(", ", diagnostics.Select(d => d.Id).Distinct())}] だった");
    }

    [Theory]
    [MemberData(nameof(Covered))]
    public void 対応表に書いたコードを実際に報告する(string code, string ruleId, string body)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(body);

        Assert.True(
            diagnostics.Any(d => d.Id == ruleId),
            $"{code} を {ruleId} で報告するはずが、報告したのは "
            + $"[{string.Join(", ", diagnostics.Select(d => d.Id).Distinct())}] だった");
    }

    [Fact]
    public void 同じ中身のマクロの再定義は報告しない()
    {
        // 書き手の意図どおりなので何も言わない。
        ImmutableArray<Diagnostic> diagnostics = Analyze("#define SAME 3\n#define SAME 3");

        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0004");
    }

    [Fact]
    public void 取り込んだヘッダの中のマクロの再定義は報告しない()
    {
        // Unity のヘッダは、取り込む順序で中身を差し替える書き方を多用している。
        // 絞らずに報告すると、Unity 同梱の 109 件のうち 105 件が誤検出になった。
        ImmutableArray<Diagnostic> diagnostics = Analyze("#define M 1");

        Assert.DoesNotContain(
            diagnostics,
            d => d.Id == "CF0004"
                 && d.GetMessage().Contains("定義し直しています", StringComparison.Ordinal));
    }

    [Fact]
    public void 正しいリテラルは切り詰めとして報告しない()
    {
        // 32 ビットに収まる値と浮動小数は対象外である。
        // 16 進の 0xFFFFFFFF は F で終わるが、浮動小数の接尾辞ではない。
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            "static const uint  a = 0xFFFFFFFF;\n"
            + "static const uint  b = 4294967295;\n"
            + "static const int   c = 2147483647;\n"
            + "static const int   d = 0777;\n"
            + "static const float e = 1234567890123.0;\n"
            + "static const float f = 1.5e30;\n"
            + "static const half  g = 0.5h;\n"
            + "static const uint  h = 100u;");

        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0511");
    }

    /// <summary>埋め込みコードを解析して診断を得る。</summary>
    /// <param name="body">HLSLPROGRAM の中に置く内容。COVERAGE_CALL を定義すると、フラグメントシェーダーがその値を返す (FXC はエントリポイントから届く関数の中だけを報告する誤りがある)。</param>
    /// <returns>検出した診断。</returns>
    private static ImmutableArray<Diagnostic> Analyze(string body)
    {
        string source = "Shader \"Test/Coverage\"\n{\n    SubShader\n    {\n        Pass\n        {\n"
            + "            HLSLPROGRAM\n"
            + "            #pragma vertex vert\n"
            + "            #pragma fragment frag\n"
            + "            #include \"" + UrpCorePath + "\"\n"
            + body + "\n"
            + "            #ifndef COVERAGE_CALL\n"
            + "            #define COVERAGE_CALL 0\n"
            + "            #endif\n"
            + "            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }\n"
            + "            half4 frag() : SV_Target { return COVERAGE_CALL; }\n"
            + "            ENDHLSL\n        }\n    }\n}\n";

        SourceText text = SourceText.From(source, Path.Combine("Assets", "Coverage.shader"));

        SemanticsOptions options = new()
        {
            IncludeResolver = new InMemoryIncludeResolver(
                new Dictionary<string, string>(StringComparer.Ordinal) { [UrpCorePath] = string.Empty }),
        };

        ShaderCompilation compilation = UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), options);

        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }
}
