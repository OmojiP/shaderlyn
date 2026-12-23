using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>演算子を使用できない型の値に使用した式 (HL0357) の検証。</summary>
/// <remarks>報告する例は DXC 1.10.2611 と FXC 10.1 が誤りにすることを、報告しない例は誤りにしないことを確かめたもの。</remarks>
public sealed class OperandTypeTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>報告する式を 1 行に 1 つ並べた関数。</summary>
    private const string Rejected = """
        RWBuffer<float> o;
        void f(float a, double d, bool b, min16int m, min12int m12, float2 v, int2 i2, bool2 b2) {
          uint r0 = a & 1;
          uint r1 = 1 << 1.5f;
          int2 r2 = i2 | v;
          float r3 = ~a;
          b += 1;
          b++;
          b2 *= b2;
          b <<= 1;
          double r4 = d % 2;
          min16int r5 = m / 2;
          min16int r6 = 2 % m;
          min16int r7 = m12 / b;
          m /= b;
          o[0] = r0 + r1 + r2.x + r3 + (float)r4 + r5 + r6 + r7;
        }
        [numthreads(1, 1, 1)] void main() { f(o[0], o[1], o[2] > 0, (min16int)o[3], (min12int)o[4], o[5], (int2)o[6], o[7] > 0); }
        """;

    /// <summary>DXC は、演算子を使用できない型の組をすべて誤りにする。</summary>
    [Fact]
    public void DXCでは使用できない型の組を報告する()
    {
        Assert.Equal(Enumerable.Range(3, 13).ToArray(), Lines(Analyze(Rejected, fxc: false)));
    }

    /// <summary>FXC も、エントリポイントから到達する関数の中では同じ組を誤りにする。</summary>
    [Fact]
    public void FXCでも到達する関数の中では使用できない型の組を報告する()
    {
        Assert.Equal(Enumerable.Range(3, 13).ToArray(), Lines(Analyze(Rejected, fxc: true)));
    }

    /// <summary>DXC と FXC が受け付ける組。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 使用できる型の組は報告しない(bool fxc)
    {
        const string code = """
            RWBuffer<float> o;
            [numthreads(1, 1, 1)] void main() {
              bool b = o[0] > 0; int i = o[1]; uint u = o[2]; float f = o[3]; double d = o[4]; half h = o[5];
              min16int m = (min16int)o[6]; min16uint mu = (min16uint)o[7];
              uint r0 = asuint(f) & 0xFF;
              bool r1 = b & b;
              int r2 = i << u;
              int r3 = m / i;
              min16uint r4 = m / mu;
              float r5 = f % 2.0;
              float r6 = (float)d % 2;
              float r7 = h % 2.0;
              float r8 = 2.0 % 3.0;
              min16int r9 = m % 2u;
              o[0] = r0 + r1 + r2 + r3 + r4 + r5 + r6 + r7 + r8 + r9;
            }
            """;

        Assert.Empty(Lines(Analyze(code, fxc)));
    }

    /// <summary>bool の変数への &amp;=・|=・^= は、DXC は受け付け、FXC は誤り (X3020) にする。</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 3)]
    public void bool_の変数へのビット演算の複合代入はFXCでだけ報告する(bool fxc, int expected)
    {
        const string code = """
            RWBuffer<float> o;
            [numthreads(1, 1, 1)] void main() {
              bool b = o[0] > 0; int i = o[1];
              b &= i; b |= true; b ^= b;
              o[0] = b;
            }
            """;

        Assert.Equal(expected, Lines(Analyze(code, fxc)).Length);
    }

    /// <summary>FXC は、到達しない関数の中と、値を使用しない式だけの文の double の % と最小精度の除算を誤りにしない。ビット演算は誤りにする。</summary>
    [Fact]
    public void FXCでは到達しない関数と値を使用しない文の除算を報告しない()
    {
        const string code = """
            RWBuffer<float> o;
            double unused(double a, double b) { return a % b; }
            min16int unusedDivision(min16int a, min16int b) { return a / b; }
            uint unusedBits(float a) { return a & 1; }
            [numthreads(1, 1, 1)] void main() {
              double c = o[0], d = o[1];
              (c % d);
              double kept = c % d;
              o[0] = 0;
            }
            """;

        Assert.Equal([4, 8], Lines(Analyze(code, fxc: true)));
        Assert.Equal([2, 3, 4, 7, 8], Lines(Analyze(code, fxc: false)));
    }

    /// <summary>サンプラー・テクスチャ・バッファの値を被演算子か条件にした式。</summary>
    private const string Objects = """
        SamplerState s;
        SamplerState s2;
        Texture2D<float4> t;
        RWBuffer<float> o;
        float f(float a, bool b, int i) {
          SamplerState ls = s;
          float r = 0;
          r += a + s;
          r += t * 2;
          r += (s < s2);
          r += (s == a);
          r += (s != t);
          r += (s && b);
          r += (i & s);
          r += -s;
          r += !t;
          ls += 1;
          a += s;
          r += s ? 1 : 0;
          r += (s == s2);
          ls++;
          return r;
        }
        float unused(float a) {
          float r = 0;
          r += (s == s2);
          r += (t + a);
          return r;
        }
        [numthreads(1, 1, 1)] void main() {
          bool b = o[1] > 0;
          o[0] = f(o[0], b, o[2]) + t.SampleLevel(s, 0, 0).x + (s, o[3]) + t[uint2(0, 0)].x;
          o[1] += 1;
        }
        """;

    /// <summary>DXC は、オブジェクトの値への演算子をすべて誤りにする。</summary>
    [Fact]
    public void DXCではオブジェクトの値への演算子を報告する()
    {
        Assert.Equal([.. Enumerable.Range(8, 14), 26, 27], Lines(Analyze(Objects, fxc: false)));
    }

    /// <summary>FXC は増減を受け付け、同じ型どうしの == は到達する関数の中でだけ誤りにする。</summary>
    [Fact]
    public void FXCではオブジェクトの増減と到達しない関数の同じ型どうしの比較を報告しない()
    {
        Assert.Equal([.. Enumerable.Range(8, 13), 27], Lines(Analyze(Objects, fxc: true)));
    }

    /// <summary>HL0357 を報告した行。</summary>
    private static int[] Lines(ImmutableArray<Diagnostic> diagnostics)
        => [.. diagnostics.Where(d => d.Id == "HL0357").Select(d => d.Location.LineSpan.Start.Line + 1).Order()];

    /// <summary>汎用の HLSL 環境で、コンピュートシェーダーの main をエントリポイントにして解析する。</summary>
    private ImmutableArray<Diagnostic> Analyze(string code, bool fxc)
    {
        Assert.True(HlslShaderTarget.TryParse(fxc ? "cs_5_0" : "cs_6_0", out HlslShaderTarget? target));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with
        {
            Target = target,
            EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry")],
        };

        HlslEnvironmentOptions options = new() { Compiler = fxc ? HlslCompiler.Fxc : HlslCompiler.Dxc };
        ShaderCompilation compilation = ShaderCompilation.Create(text, [unit], text, new HlslEnvironment(options), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        return diagnostics;
    }
}
