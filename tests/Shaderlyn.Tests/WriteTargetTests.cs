using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>書き込めない先への書き込み (HL0365) の検証。</summary>
/// <remarks>報告する例は DXC 1.10.2611 と FXC 10.1 が誤りにすることを、報告しない例は誤りにしないことを確かめたもの。</remarks>
public sealed class WriteTargetTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private const string Declarations = """
        struct S { float a; float2 b[2]; float2x2 m; };
        float g_f; float4 g_v; float g_arr[4]; S g_s; static float g_st; static const float g_sc = 1; cbuffer CB { float cb_f; uint cb_u; };
        StructuredBuffer<S> sb; Buffer<float4> bf; Texture2D<float4> tex; RWStructuredBuffer<S> rsb; RWBuffer<float> o; RWTexture2D<float4> rtex; groupshared uint gu;
        void outp(out float x) { x = 1; }
        void o2(out float2 x) { x = 1; }
        struct Me { float g_f; void set() { g_f = 1; } };
        S make() { return (S)0; }
        RWTexture2D<float4> pick() { return rtex; }
        [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID, const uint gi : SV_GroupIndex) {
        const float c = 1; const float4 cv = id.x; const S cs = (S)0; float l = id.x; float4 v = l; S s = (S)0; float2x2 m = 0;

        """;

    /// <summary>1 行に 1 つ並べた文のうち、報告した文。</summary>
    private string[] Reported(string statements, bool fxc, bool compatible = false)
    {
        string code = Declarations + statements + "\no[0] = l + v.x + s.a + m._11 + g_st;\n}\n";
        string[] lines = code.Split('\n');
        return [.. Analyze(code, fxc, compatible).Where(d => d.Id == "HL0365").Select(d => lines[d.Location.LineSpan.Start.Line].Trim()).Distinct()];
    }

    private const string Common = """
        gi = 2;
        cv.x += 2;
        cs.b[0].x = 2;
        cs.a = 2;
        sb[0].a = 2;
        sb[0].b[1] += 2;
        bf[0].x = 2;
        tex[id.xy]++;
        tex.mips[0][id.xy] = 2;
        v.xx = 2;
        v.xyz.xx = 2;
        m._11_11 = 2;
        (l + 1) = 2;
        l++ = 2;
        sin(l) = 2;
        make().a = 2;
        outp(cv.x);
        o2(v.xx);
        sincos(l, c, l);
        """;

    private const string Globals = """
        g_f = 2;
        g_v.xy *= 2;
        g_arr[1] = 2;
        g_s.b[0].x = 2;
        cb_f++;
        outp(g_f);
        InterlockedAdd(gu, 1, cb_u);
        """;

    /// <summary>DXC と FXC のどちらも誤りにする書き込みを報告する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 書き込めない先への書き込みを報告する(bool fxc)
    {
        string statements = Common + "\n" + Globals;
        Assert.Equal(statements.Split('\n').Select(l => l.Trim()).Order(StringComparer.Ordinal), Reported(statements, fxc).Order(StringComparer.Ordinal));
    }

    /// <summary>互換モード (<c>-Gec</c>) では、DXC も FXC も、関数の外の変数への書き込みを受け付ける。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 互換モードでは関数の外の変数への書き込みを報告しない(bool fxc)
    {
        Assert.Empty(Reported(Globals, fxc, compatible: true));
        Assert.Equal(19, Reported(Common, fxc, compatible: true).Length);
    }

    /// <summary>Unity の既定のコンパイラ (FXC) は、プロパティの変数への書き込みを受け付け、const の変数への代入を誤りにする。</summary>
    [Fact]
    public void Unityではプロパティへの書き込みを報告せずconstへの代入を報告する()
    {
        const string code = """
            Shader "Tests/Write" { Properties { _Color ("C", Color) = (1,1,1,1) } SubShader { Pass {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 _Color;
            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag() : SV_Target {
              const float c = 1;
              _Color.a = 1;
              c = 2;
              return _Color * c;
            }
            ENDHLSL
            } } }
            """;

        SourceText text = SourceText.From(code, Path.Combine("Assets", "Write.shader"));
        ShaderCompilation compilation = UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), new SemanticsOptions(), new UnityOptions());
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        Assert.Equal([10], diagnostics.Where(d => d.Id == "HL0365").Select(d => d.Location.LineSpan.Start.Line + 1));
    }

    /// <summary>FXC は、定数の const の変数への定数の複合代入と、型変換・値の作成への書き込みを受け付ける。</summary>
    [Fact]
    public void DXCだけが誤りにする書き込みはFXCでは報告しない()
    {
        const string statements = """
            c += 2;
            (float)l = 2;
            """;

        Assert.Equal(2, Reported(statements, fxc: false).Length);
        Assert.Empty(Reported(statements, fxc: true));
        Assert.Equal(["c += l;"], Reported("c += l;", fxc: true));
    }

    /// <summary>書き込める先は報告しない。メソッドの中の、関数の外の変数と同じ名前のフィールドも含む。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 書き込める先は報告しない(bool fxc)
    {
        Assert.Empty(Reported(
            """
            id = 2;
            g_st = 2;
            gu = 2;
            rsb[0].a = 2;
            rtex[id.xy] = 2;
            pick()[id.xy] = 2;
            v.yx = 2;
            v.x.x = 2;
            m._11_12 = 2;
            (l = 1) = 2;
            { float g_f = 0; g_f = 2; }
            outp(g_st);
            InterlockedAdd(gu, 1);
            """,
            fxc));
    }

    /// <summary>基底の型を変えない型変換は、元の変数を指す。DXC では、スカラーの変数を除く。</summary>
    [Theory]
    [InlineData("(float4)v = 1;", false, false)]
    [InlineData("(float2)v = 1;", false, false)]
    [InlineData("(float)v += 1;", false, false)]
    [InlineData("((float4)v).x = 1;", false, false)]
    [InlineData("(int4)v = 1;", true, true)]
    [InlineData("(half4)v = 1;", true, true)]
    [InlineData("((int4)v).x = 1;", true, true)]
    [InlineData("(float)l = 1;", true, false)]
    [InlineData("(float)m = 1;", true, false)]
    [InlineData("outp((float)v);", false, false)]
    [InlineData("o2((float2)v);", false, false)]
    [InlineData("outp((float)l);", true, false)]
    [InlineData("o2((int2)v);", true, true)]
    [InlineData("outp(-l);", true, true)]
    [InlineData("outp(l++);", true, true)]
    [InlineData("outp(true);", true, true)]
    [InlineData("outp(v.xy);", true, true)]
    [InlineData("outp(v);", true, true)]
    [InlineData("outp(v.y);", false, false)]
    public void 型変換した変数への書き込みを判定する(string statement, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, HasError(fxc: false));
        Assert.Equal(fxc, HasError(fxc: true));

        bool HasError(bool fxc) => Analyze(Declarations + statement + "\no[0] = l + v.x;\n}\n", fxc, compatible: false).Any(d => d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>汎用の HLSL 環境で、コンピュートシェーダーの main をエントリポイントにして解析する。</summary>
    private ImmutableArray<Diagnostic> Analyze(string code, bool fxc, bool compatible)
    {
        Assert.True(HlslShaderTarget.TryParse(fxc ? "cs_5_0" : "cs_6_0", out HlslShaderTarget? target));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with
        {
            Target = target,
            EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry")],
        };

        HlslEnvironmentOptions options = new() { Compiler = fxc ? HlslCompiler.Fxc : HlslCompiler.Dxc, BackwardsCompatibility = compatible };
        ShaderCompilation compilation = ShaderCompilation.Create(text, [unit], text, new HlslEnvironment(options), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        return diagnostics;
    }
}
