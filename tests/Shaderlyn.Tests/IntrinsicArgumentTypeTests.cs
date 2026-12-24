using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>組み込み関数に、受け付けない型の値を渡した呼び出し (HL0361) の検証。</summary>
/// <remarks>報告する例は DXC 1.10.2611 と FXC 10.1 が誤りにすることを、報告しない例は誤りにしないことを確かめたもの。</remarks>
public sealed class IntrinsicArgumentTypeTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>DXC は、変換を許さない仮引数に受け付けない型の値を渡した呼び出しを誤りにする。</summary>
    [Fact]
    public void DXCでは受け付けない型の引数を報告する()
    {
        const string code = """
            RWStructuredBuffer<float4> o;
            RWBuffer<float> rf;
            groupshared float gf;
            groupshared uint2 gv;
            groupshared bool gb;
            groupshared min16uint gm;
            groupshared half gh;
            void f(int i, float x, double d, bool b, min16float mf, uint2 u2) {
              InterlockedAdd(gf, 1);
              InterlockedAdd(gv, 1);
              InterlockedMax(gb, 1);
              InterlockedOr(gm, 1);
              InterlockedAdd(rf[0], 1);
              uint r; InterlockedCompareExchange(gf, 1, 2, r);
              float e; InterlockedExchange(gh, 1, e);
              o[0] = asuint(d);
              o[0] = asint(b);
              o[0] = asfloat(mf);
              o[0] = CheckAccessFullyMapped(i);
              o[0] = WaveActiveBitAnd(i);
              o[0] = WaveActiveBitOr(x);
              o[0] = (float)fma(d, d, x);
              o[0] = pack_clamp_s8(u2.xyxy);
            }
            [numthreads(1, 1, 1)] void main() { f(o[0].x, o[0].y, o[0].z, o[0].w > 0, (min16float)o[1].x, (uint2)o[1].yz); }
            """;

        Assert.Equal(Enumerable.Range(9, 15).ToArray(), Lines(Analyze(code, "cs_6_6")));
    }

    /// <summary>
    /// FXC は、Interlocked の対象がベクトルの呼び出しと asuint などの呼び出しをどこでも誤りにし、
    /// 対象の型の誤りはエントリポイントから到達する関数の中でだけ誤りにする。
    /// </summary>
    [Fact]
    public void FXCでは到達しない関数の中の対象の型の誤りを報告しない()
    {
        const string code = """
            RWStructuredBuffer<float4> o;
            RWBuffer<float> rf;
            groupshared float gf;
            groupshared uint2 gv;
            groupshared bool gb;
            groupshared min16uint gm;
            void unused(double d) {
              InterlockedAdd(gf, 1);
              InterlockedAdd(gv, 1);
              o[0] = asuint(d);
            }
            void f(int i, double d, bool b, min16float mf) {
              InterlockedAdd(gf, 1);
              InterlockedAdd(gv, 1);
              InterlockedMax(gb, 1);
              InterlockedOr(gm, 1);
              InterlockedAdd(rf[0], 1);
              uint r; InterlockedCompareExchange(gf, 1, 2, r);
              o[0] = asuint(d);
              o[0] = asint(b);
              o[0] = asfloat(mf);
              o[0] = CheckAccessFullyMapped(i);
            }
            [numthreads(1, 1, 1)] void main() { f(o[0].x, o[0].y, o[0].z > 0, (min16float)o[1].x); }
            """;

        Assert.Equal([9, 10, .. Enumerable.Range(13, 10)], Lines(Analyze(code, "cs_5_0", HlslCompiler.Fxc)));
    }

    /// <summary>DXC と FXC が受け付ける呼び出し。リテラルは、渡す先の仮引数の型に合わせられる。</summary>
    [Theory]
    [InlineData("cs_6_0", HlslCompiler.Dxc)]
    [InlineData("cs_5_0", HlslCompiler.Fxc)]
    public void 受け付ける型の引数は報告しない(string target, HlslCompiler compiler)
    {
        const string code = """
            RWStructuredBuffer<float4> o;
            RWBuffer<uint> ru;
            groupshared uint gu;
            groupshared int gi;
            groupshared float gf;
            groupshared uint2 gv;
            void f(int i, uint u, float x, double d, half h) {
              InterlockedAdd(gu, 1);
              InterlockedAdd(gi, i);
              InterlockedMin(gu, u);
              InterlockedAdd(ru[0], x);
              InterlockedAdd(gv.x, 1);
              uint r; InterlockedCompareExchange(gu, 1, 2, r);
              gf = 0; float e; InterlockedExchange(gf, 1, e);
              o[0] = asuint(x);
              o[0] = asuint(h);
              o[0] = asuint(1.0);
              o[0] = asint(u);
              o[0] = asfloat(i + 1);
              uint lo, hi; asuint(d, lo, hi);
              o[0] = CheckAccessFullyMapped(u);
              o[0] = (float)fma(d, d, 1.0) + e + lo + hi;
            }
            [numthreads(1, 1, 1)] void main() { f(o[0].x, o[0].y, o[0].z, o[0].w, o[1].x); }
            """;

        Assert.Empty(Lines(Analyze(code, target, compiler)));
    }

    /// <summary>DXC だけに存在する組み込み関数の、受け付ける呼び出し。unsigned int は uint である。</summary>
    [Fact]
    public void DXCのシェーダーモデル6の関数の受け付ける引数は報告しない()
    {
        const string code = """
            RWStructuredBuffer<float4> o;
            void f(int4 i4, uint u, uint64_t u64, unsigned int ui) {
              o[0] = WaveActiveBitAnd(1);
              o[0] = WaveActiveBitAnd(u);
              o[0] = WaveActiveBitXor(u64);
              o[0] = pack_clamp_s8(i4);
              unsigned int2 v = ui;
              o[0] = WaveActiveBitOr(ui) + WaveActiveBitOr(v).x;
            }
            [numthreads(1, 1, 1)] void main() { f((int4)o[0], o[1].x, o[1].y, o[1].z); }
            """;

        Assert.Empty(Lines(Analyze(code, "cs_6_6")));
    }

    /// <summary>16 ビットの型を使用する場合、half は 16 ビットの浮動小数になる。使用しない場合は asfloat16 が受け付けない。</summary>
    [Theory]
    [InlineData(false, new[] { 3, 5 })]
    [InlineData(true, new[] { 4, 5 })]
    public void 十六ビットの型を使用する場合はhalfを16ビットの型として扱う(bool sixteenBit, int[] expected)
    {
        const string code = """
            RWStructuredBuffer<float4> o;
            void f(half h, uint u) {
              o[0] = asfloat16(h);
              o[0] = asuint(h);
              o[0] = asfloat16(u);
            }
            [numthreads(1, 1, 1)] void main() { f(o[0].x, o[0].y); }
            """;

        Assert.Equal(expected, Lines(Analyze(code, "cs_6_2", enable16BitTypes: sixteenBit)));
    }

    /// <summary>同じ名前の関数を宣言している場合は、組み込み関数として検査しない。</summary>
    [Fact]
    public void 同じ名前の関数を宣言している場合は報告しない()
    {
        const string code = """
            RWStructuredBuffer<float4> o;
            uint asuint(double d) { return 0; }
            [numthreads(1, 1, 1)] void main() { double d = o[0].x; o[0] = asuint(d); }
            """;

        Assert.Empty(Lines(Analyze(code, "cs_6_0")));
    }

    /// <summary>HL0361 を報告した行。</summary>
    private static int[] Lines(ImmutableArray<Diagnostic> diagnostics)
        => [.. diagnostics.Where(d => d.Id == "HL0361").Select(d => d.Location.LineSpan.Start.Line + 1).Order()];

    /// <summary>汎用の HLSL 環境で、コンピュートシェーダーの main をエントリポイントにして解析する。</summary>
    private ImmutableArray<Diagnostic> Analyze(string code, string target, HlslCompiler compiler = HlslCompiler.Dxc, bool enable16BitTypes = false)
    {
        Assert.True(HlslShaderTarget.TryParse(target, out HlslShaderTarget? parsed));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with
        {
            Target = parsed,
            EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry")],
        };

        HlslEnvironmentOptions options = new() { Compiler = compiler, Enable16BitTypes = enable16BitTypes };
        ShaderCompilation compilation = ShaderCompilation.Create(text, [unit], text, new HlslEnvironment(options), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        return diagnostics;
    }

    /// <summary>AddUint64 は、成分が 2 つか 4 つの値だけを受け付ける (DXC)。</summary>
    [Theory]
    [InlineData("uint", 1)]
    [InlineData("uint2", 0)]
    [InlineData("uint3", 1)]
    [InlineData("uint4", 0)]
    public void AddUint64の成分の数を検査する(string type, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"RWBuffer<uint> o; [numthreads(1, 1, 1)] void main(uint3 i : SV_GroupID) {{ {type} a = ({type})i.x; o[0] = AddUint64(a, a).x; }}", "cs", fxc: false, "HL0361"));
}
