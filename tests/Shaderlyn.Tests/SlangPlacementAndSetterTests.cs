using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の属性を付ける対象 (SG0102)、属性の引数 (CF0310・SG0304)、オフセットの定数 (SG0352)、property への書き込み (SG0309) の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangPlacementAndSetterTests
{
    private const string Globals = "RWStructuredBuffer<float> o; RWStructuredBuffer<int> oi; Texture2D tex; SamplerState smp; cbuffer U { float2 uv; int2 off; int cn; }; uniform bool ub;\n";

    [Theory]
    [InlineData("[numthreads(1, 1, 1)]\nstruct Q { int a; }", 1)]
    [InlineData("[numthreads(1, 1, 1)] [shader(\"compute\")] static int q;", 2)]
    [InlineData("[Differentiable] struct Q { }", 1)]
    [InlineData("[push_constant] struct Q { int a; }", 1)]
    [InlineData("[anyValueSize(8)] struct Q { int a; }", 1)]
    [InlineData("[Flags] struct Q { int a; }", 1)]
    [InlineData("void q([ForceInline] int a) { }", 1)]
    [InlineData("[unroll] void q() { }", 1)]
    [InlineData("[push_constant] ConstantBuffer<float> q;", 0)]
    [InlineData("[[vk::push_constant]] cbuffer Q { float a; }", 0)]
    [InlineData("[ForceInline] float[3] q() { return { 1, 2, 3 }; }", 0)]
    [InlineData("[ForceInline] public static vector<float, 2> q() { return 1; }", 0)]
    [InlineData("[ForceInline] void q<T : IArithmetic>(T a) { }", 0)]
    [InlineData("struct Q { property int p { [ForceInline] get { return 1; } } [ForceInline] __init() { } [mutating] void s() { } }", 0)]
    [InlineData("[anyValueSize(8)] interface Q { }", 0)]
    [InlineData("[Flags] enum class Q : uint { A }", 0)]
    [InlineData("[deprecated(\"x\")] typealias Q = int;", 0)]
    public void 宣言に付けた属性を検査する(string declaration, int expected) => Assert.Equal(expected, Count($"{Globals}{declaration}\n[numthreads(1, 1, 1)] void main() {{ }}", "SG0102"));

    [Theory]
    [InlineData("[unroll] if (ub) oi[0] = 1;", 1)]
    [InlineData("[branch] for (int i = 0; i < 2; i++) oi[i] = 1;", 1)]
    [InlineData("[flatten] switch (oi[0]) { case 0: break; }", 1)]
    [InlineData("[branch] return;", 1)]
    [InlineData("if (ub) { } else [branch] if (cn > 0) oi[0] = 1;", 0)]
    [InlineData("[unroll] [allow_uav_condition] for (int i = 0; i < 2; i++) oi[i] = 1;", 0)]
    [InlineData("static const int loop = 1; int a[4][4] = {}; oi[0] = a[1][loop];", 0)]
    public void 文に付けた属性を検査する(string body, int expected) => Assert.Equal(expected, Count(Compute(body), "SG0102"));

    [Theory]
    [InlineData("[numthreads(COUNT, 1, 1)] void q() { }", 1)]
    [InlineData("[anyValueSize(COUNT)] interface Q { }", 1)]
    [InlineData("static const int COUNT = 1; [numthreads(COUNT, 1, 1)] void q() { }", 0)]
    [InlineData("#define COUNT 1\n[numthreads(COUNT, 1, 1)] void q() { }", 0)]
    [InlineData("void q<int N>() { [ForceUnroll(N)] for (int i = 0; i < 2; i++) oi[i] = 1; }", 0)]
    [InlineData("void q() { [unroll(COUNT)] for (int i = 0; i < 2; i++) oi[i] = 1; }", 0)]
    public void 属性の引数の宣言されていない名前を検査する(string declaration, int expected) => Assert.Equal(expected, Count(Compute(string.Empty, declaration), "CF0310"));

    [Theory]
    [InlineData("[anyValueSize(32768)] interface Q { }", 1)]
    [InlineData("[anyValueSize(32767)] interface Q { }", 0)]
    public void anyValueSize_の上限を検査する(string declaration, int expected) => Assert.Equal(expected, Count(Compute(string.Empty, declaration), "SG0304"));

    [Theory]
    [InlineData("for (int i = -1; i <= 1; i++) for (int j = -1; j <= 1; j++) o[0] += S(int2(i, j)).x;", 0)]
    [InlineData("for (int i = 0; i < 3; i++) { if (ub) continue; o[i] = S(int2(i, 0)).x; }", 0)]
    [InlineData("for (int i = 0; i < 3; i++) { if (ub) break; o[i] = S(int2(i, 0)).x; }", 1)]
    [InlineData("for (int i = 0; i < cn; i++) o[i] = S(int2(i, 0)).x;", 1)]
    [InlineData("for (int i = 0; i < 3; i++) for (int j = 0; j < i; j++) o[i] = S(int2(j, 0)).x;", 1)]
    [InlineData("int i = 0; while (i < 3) { o[i] = S(int2(i, 0)).x; i++; }", 0)]
    [InlineData("if (false) o[0] = S(off).x;", 0)]
    [InlineData("o[0] = S(off * 0).x;", 0)]
    [InlineData("o[0] = S(off).x;", 1)]
    public void ループの変数を使用したオフセットを検査する(string body, int expected)
        => Assert.Equal(expected, Count(Compute(body.Replace("S(", "tex.SampleLevel(smp, 0, 0, ", StringComparison.Ordinal)), "SG0352"));

    [Theory]
    [InlineData("float4 h(int2 q) { return tex.SampleLevel(smp, 0, 0, q); }", 1)]
    [InlineData("float4 h(int2 q) { int2 z = q; return tex.SampleLevel(smp, 0, 0, z); }", 1)]
    [InlineData("float4 h(constexpr int2 q) { return tex.SampleLevel(smp, 0, 0, q); }", 0)]
    [InlineData("float4 h(int2 q) { q = 1; return tex.SampleLevel(smp, 0, 0, q); }", 0)]
    [InlineData("float4 h<int N>() { return tex.SampleLevel(smp, 0, 0, int2(N, 0)); }", 0)]
    [InlineData("void h(RWByteAddressBuffer b, uint q) { b.Store<int>(0, 1, q); }", 0)]
    public void オフセットに使用した仮引数を検査する(string declaration, int expected) => Assert.Equal(expected, Count(Compute(string.Empty, declaration), "SG0352"));

    [Theory]
    [InlineData("F c = {}; c.b[0] = 1;", 1)]
    [InlineData("F c = {}; c.v[0] = 1;", 1)]
    [InlineData("F c = {}; c.v.x = 1;", 0)]
    [InlineData("F c = {}; c.v = 1;", 0)]
    [InlineData("F c = {}; c[0] = 1;", 0)]
    [InlineData("uf.v = 1;", 1)]
    [InlineData("uf.v.x = 1;", 1)]
    [InlineData("uf[0] = 1;", 1)]
    [InlineData("uf.n = 1;", 0)]
    [InlineData("const F c = {}; c.v = 1;", 1)]
    [InlineData("rf[0].v = 1;", 0)]
    public void property_への書き込みを検査する(string body, int expected)
        => Assert.Equal(expected, Count(Compute(body, """
            struct F
            {
                float _b[2];
                property float b[2] { get { return _b; } set { _b = newValue; } }
                property float2 v { get { return _b[0]; } set { _b[0] = newValue.x; } }
                property float n { get { return 1; } [nonmutating] set { } }
                __subscript(int i) -> float { get { return _b[i]; } set { _b[i] = newValue; } }
            }
            uniform F uf; RWStructuredBuffer<F> rf;
            """), "SG0309"));

    [Theory]
    [InlineData("void q() { v = 1; }", 1)]
    [InlineData("void q() { this.v = 1; }", 1)]
    [InlineData("[mutating] void q() { v = 1; }", 0)]
    [InlineData("void q() { float v; v = 1; }", 0)]
    [InlineData("__init() { v = 1; }", 0)]
    public void メソッドの中の_property_への書き込みを検査する(string method, int expected)
        => Assert.Equal(expected, Count(Compute(string.Empty, $"struct F {{ float z; property float v {{ get {{ return z; }} set {{ z = newValue; }} }} {method} }};"), "SG0309"));

    [Theory]
    [InlineData("pr<SamplerState>(none);", 1)]
    [InlineData("pr<int>(none);", 0)]
    [InlineData("pr<Texture2D>(tex);", 0)]
    public void Optional_の型引数を検査する(string body, int expected) => Assert.Equal(expected, Count(Compute(body, "void pr<T>(Optional<T> v) { }"), "SG0404"));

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
