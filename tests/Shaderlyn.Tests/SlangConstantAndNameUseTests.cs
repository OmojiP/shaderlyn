using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の属性の引数 (SG0304)、case の値 (SG0321)、配列の大きさと型引数の定数 (HL0382・SG0352)、名前の使い方 (HL0410) の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangConstantAndNameUseTests
{
    private const string Globals = """
        struct V { float3 pos; static const int K = 3; static const float F = 2; }
        enum EC { CA, CB }
        enum EU : uint { X, Y }
        [UnscopedEnum] enum UE { UA, UB }
        typedef float4 TT;
        cbuffer C { uint count; float4 tint; }
        uniform int cb;
        Texture2D<float4> tex;
        RWStructuredBuffer<float4> dst;
        StructuredBuffer<V> vs;
        static const uint2 KU = uint2(1, 2);
        static const int KI = 4;
        static const float FK = 2;
        static const int KF = FK;
        static const EC KE = EC.CA;
        float sq(float x) { return x; }
        int ii(int x) { return x; }
        int gen<let N : int>() { return N; }
        int hof(functype(int) -> int f) { return f(1); }

        """;

    [Theory]
    [InlineData("numthreads(8, 1, 1)", 0)]
    [InlineData("numthreads(1.5, 1, 1)", 0)]
    [InlineData("numthreads(true, 1, 1)", 0)]
    [InlineData("numthreads(sizeof(int), 1, 1)", 0)]
    [InlineData("numthreads(EC.CB, 1, 1)", 0)]
    [InlineData("numthreads(KI, 1, 1, 1)", 0)]
    [InlineData("numthreads(\"8\", 1, 1)", 1)]
    [InlineData("numthreads(KI, FK, 1)", 1)]
    [InlineData("numthreads(cb, 1, 1)", 1)]
    [InlineData("numthreads(ii(1), 1, 1)", 1)]
    [InlineData("numthreads(KU, 1)", 1)]
    [InlineData("numthreads(KU.x, 1, 1)", 1)]
    [InlineData("shader(\"compute\", 1)", 0)]
    [InlineData("shader(compute)", 1)]
    [InlineData("domain(\"tri\")", 0)]
    [InlineData("domain(tri)", 1)]
    [InlineData("domain(\"tri\", \"quad\")", 1)]
    [InlineData("outputcontrolpoints(-3)", 0)]
    [InlineData("outputcontrolpoints(1 + 2)", 1)]
    [InlineData("maxtessfactor(1)", 0)]
    [InlineData("maxtessfactor(FK)", 1)]
    [InlineData("maxvertexcount()", 1)]
    [InlineData("instance(2, 3)", 0)]
    [InlineData("ForceInline", 0)]
    [InlineData("ForceInline()", 0)]
    [InlineData("ForceInline(1)", 1)]
    [InlineData("Differentiable(1)", 0)]
    [InlineData("deprecated(1)", 1)]
    [InlineData("require(spirv_1_5)", 0)]
    [InlineData("require(spirv_1_9)", 0)]
    [InlineData("require(newfeature)", 0)]
    [InlineData("require(fragmnt)", 1)]
    [InlineData("require(SPIRV)", 1)]
    [InlineData("require(\"spirv\")", 1)]
    [InlineData("require(spirv + glsl)", 1)]
    public void 関数の属性の引数を検査する(string attribute, int expected) => Assert.Equal(expected, Count(Compute(string.Empty, $"[{attribute}] void q() {{ }}"), "SG0304"));

    [Theory]
    [InlineData("[format(\"r32f\")] RWTexture2D<float> q;", 0)]
    [InlineData("[format(\"r16snorm\")] RWTexture2D<float> q;", 0)]
    [InlineData("[format(\"r16_snorm\")] RWTexture2D<float> q;", 0)]
    [InlineData("[format(\"r32ff\")] RWTexture2D<float> q;", 1)]
    [InlineData("[format(r32f)] RWTexture2D<float> q;", 1)]
    [InlineData("[vk::binding(0, 1)] ConstantBuffer<V> q;", 0)]
    [InlineData("[vk::binding(0, \"1\")] ConstantBuffer<V> q;", 1)]
    [InlineData("[vk::constant_id()] const int q = 1;", 1)]
    [InlineData("struct loopAttribute { int a; } struct S { int loop; } [Flags(1)] enum Q { A }", 1)]
    [InlineData("[__AttributeUsage(_AttributeTargets.Struct)] struct FlagsAttribute { int a; } [Flags(1)] struct Q { }", 0)]
    public void 宣言の属性の引数を検査する(string declaration, int expected) => Assert.Equal(expected, Count(Compute(string.Empty, declaration), "SG0304"));

    [Theory]
    [InlineData("[loop(1)] for (int i = 0; i < 2; i++) dst[i] = 1;", 1)]
    [InlineData("[MaxIters(id.x)] for (int i = 0; i < 2; i++) dst[i] = 1;", 1)]
    [InlineData("const int k = 2; [MaxIters(k)] for (int i = 0; i < 2; i++) dst[i] = 1;", 0)]
    [InlineData("[ForceUnroll] for (int i = 0; i < 2; i++) dst[i] = 1;", 0)]
    [InlineData("[unroll(\"2\")] for (int i = 0; i < 2; i++) dst[i] = 1;", 0)]
    public void 文の属性の引数を検査する(string body, int expected) => Assert.Equal(expected, Count(Compute(body), "SG0304"));

    [Theory]
    [InlineData("id.x", "case KI: break;", 0)]
    [InlineData("id.x", "case 1.0: break;", 0)]
    [InlineData("id.x", "case uint(1.5): break;", 0)]
    [InlineData("id.x", "case V.K + 1: break;", 0)]
    [InlineData("id.x", "case FK: break;", 1)]
    [InlineData("id.x", "case KF: break;", 1)]
    [InlineData("id.x", "case V.F: break;", 1)]
    [InlineData("id.x", "case KU.x: break;", 1)]
    [InlineData("id.x", "case KU[0]: break;", 1)]
    [InlineData("id.x", "case 1.5 * 2: break;", 1)]
    [InlineData("id.x", "case ii(1): break;", 1)]
    [InlineData("id.x", "case max(1, 2): break;", 1)]
    [InlineData("id.x", "case \"a\": break;", 1)]
    [InlineData("id.x", "case true: break; case 1: break;", 1)]
    [InlineData("id.x", "case -1: break; case 0xffffffff: break;", 1)]
    [InlineData("int64_t(id.x)", "case -1: break; case 0xffffffff: break;", 0)]
    [InlineData("id.x > 1", "case true: break; case 2: break;", 1)]
    [InlineData("id.x", "case EU.X: break;", 0)]
    [InlineData("id.x", "case EC.CA: break;", 1)]
    [InlineData("id.x", "case UA: break;", 1)]
    [InlineData("int(id.x)", "case EC.CA: break;", 0)]
    [InlineData("int(id.x)", "case EU.X: break;", 1)]
    [InlineData("id.x > 1", "case EC.CA: break;", 0)]
    [InlineData("(EC)id.x", "case KE: break;", 0)]
    [InlineData("(EC)id.x", "case EC(1): break;", 0)]
    [InlineData("(EC)id.x", "case 0: break;", 1)]
    [InlineData("(EC)id.x", "case EU.X: break;", 1)]
    [InlineData("(EC)id.x", "case (EC)0: break; case EC.CA: break;", 1)]
    [InlineData("vs[0]", "case 0: break;", 1)]
    [InlineData("tex", "default: break;", 1)]
    public void case_の値を検査する(string value, string labels, int expected) => Assert.Equal(expected, Count(Compute($"switch ({value}) {{ {labels} }}"), "SG0321"));

    [Theory]
    [InlineData("KI", 0)]
    [InlineData("2.0", 0)]
    [InlineData("V.K", 0)]
    [InlineData("KI == 1", 0)]
    [InlineData("FK", 1)]
    [InlineData("KF", 1)]
    [InlineData("ii(1)", 1)]
    public void 配列の大きさと型引数の定数を検査する(string value, int expected)
    {
        Assert.Equal(expected, Count(Compute($"int a[{value}];"), "HL0382"));
        Assert.Equal(expected, Count(Compute($"dst[0] = gen<{value}>();"), "SG0352"));
    }

    [Fact]
    public void 型引数の中の比較を解析する() => Assert.Equal(0, Count(Compute("dst[0] = gen<KI == 4>();"), "SG0301"));

    [Theory]
    [InlineData("float r = 1; r();", 1)]
    [InlineData("tint();", 1)]
    [InlineData("tex(1);", 1)]
    [InlineData("float sq = 1; sq(1);", 1)]
    [InlineData("let f = (int x) => x + 1; dst[0] = f(1);", 0)]
    [InlineData("dst[0] = C.tint;", 1)]
    [InlineData("dst[0] = C;", 1)]
    [InlineData("dst[0] = V;", 1)]
    [InlineData("dst[0] = float4;", 1)]
    [InlineData("dst[0] = TT;", 1)]
    [InlineData("dst[0] = V + 1;", 1)]
    [InlineData("int* p; dst[0] = (int)*p;", 0)]
    [InlineData("dst[0] = V.K + 1;", 0)]
    [InlineData("dst[0] = float.maxValue;", 0)]
    [InlineData("dst[0] = sizeof(V);", 0)]
    [InlineData("dst[0] = sq(V);", 1)]
    [InlineData("dst[0] = sq + 1;", 1)]
    [InlineData("dst[0] = max(sq, 1);", 1)]
    [InlineData("if (sq) { }", 1)]
    [InlineData("sq = 1;", 1)]
    [InlineData("var f = sq;", 0)]
    [InlineData("dst[0] = hof(ii);", 0)]
    [InlineData("sq;", 0)]
    public void 名前の使い方を検査する(string body, int expected) => Assert.Equal(expected, Count(Compute(body), "HL0410"));

    [Theory]
    [InlineData("struct S { int sq; int V; int r() { return V + 1; } int q() { return sq; } }")]
    [InlineData("V ff<V>(V x) { return x; }")]
    [InlineData("int fh<let EC : int>() { return EC + 1; }")]
    public void 同じ名前の別の宣言を指す場合は報告しない(string declaration)
    {
        Assert.Equal(0, Count(Compute(string.Empty, declaration), "HL0410"));
        Assert.Equal(0, Count(Compute(string.Empty, declaration), "HL0381"));
    }

    private static string Compute(string body, string declarations = "")
        => $"{Globals}{declarations}\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID)\n{{\n{body}\n}}\n";

    private static int Count(string code, string id)
    {
        SourceText text = SourceText.From(code, "a.slang");
        SlangEnvironment environment = new();
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, environment, ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        return diagnostics.Count(d => d.Id == id);
    }
}
