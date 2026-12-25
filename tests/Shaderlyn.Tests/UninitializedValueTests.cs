namespace Shaderlyn.Tests;

/// <summary>値を代入していない <c>out</c> の仮引数 (HL0390) と、値を代入していない変数の演算 (HL0391) の検証。</summary>
/// <remarks>期待値は、FXC 10.1 (シェーダーモデル 5.0) の結果。DXC 1.10.2611 は、どの例も誤りにしない。</remarks>
public sealed class UninitializedValueTests
{
    private const string Globals =
        "cbuffer K { int k; float g; }; Texture2D<float4> T; SamplerState S; struct Q { float a; float2 b; }; struct AR { float a[2]; float b; }; "
        + "void In(float v) {} void Out(out float2 v) { v = 1; } void InOut(inout float v) { v = 1; }";

    /// <summary>一部の成分でも、一度も代入していなければ報告する。一部の経路だけで代入している場合は報告しない。</summary>
    [Theory]
    [InlineData("float", "", true)]
    [InlineData("float", "x = 1;", false)]
    [InlineData("float", "if (k) return; x = 1;", false)]
    [InlineData("float", "if (k) x = 1;", false)]
    [InlineData("float", "if (false) x = 1;", true)]
    [InlineData("float", "return; x = 1;", true)]
    [InlineData("float", "clip(g);", true)]
    [InlineData("float", "In(x);", true)]
    [InlineData("float", "InOut(x);", false)]
    [InlineData("float3", "x.xy = 1;", true)]
    [InlineData("float3", "x.xy = 1; x.z = 1;", false)]
    [InlineData("float3", "x[0] = 1;", true)]
    [InlineData("float3", "if (k) x.x = 1; else x.yz = 1;", false)]
    [InlineData("float3", "Out(x.xy);", true)]
    [InlineData("float2x2", "x[0] = 1;", true)]
    [InlineData("float2x2", "x._m00_m01_m10_m11 = 1;", false)]
    [InlineData("float2x2", "x._11 = 1;", true)]
    [InlineData("Q", "x.a = 1; x.b.x = 1;", true)]
    [InlineData("Q", "x.a = 1; x.b = 1;", false)]
    [InlineData("Q", "x = (Q)0;", false)]
    [InlineData("AR", "x.a[0] = 1; x.b = 1;", true)]
    [InlineData("AR", "for (int i = 0; i < 2; i++) x.a[i] = 1; x.b = 1;", false)]
    public void 代入していないoutの仮引数を報告する(string type, string body, bool expected)
        => AssertReported("HL0390", $"{type} q; f(q); return 0;", expected, $"void f(out {type} x) {{ {body} }}");

    /// <summary>エントリポイントから実行されない関数は、FXC がコンパイルしない。</summary>
    [Theory]
    [InlineData("return 0;", false)]
    [InlineData("float q; if (false) f(q); return 0;", false)]
    [InlineData("return 0; float q; f(q);", false)]
    [InlineData("float q; if (k) f(q); return 0;", true)]
    [InlineData("float q; h(q); return 0;", true)]
    public void 呼び出される関数だけを報告する(string body, bool expected)
        => AssertReported("HL0390", body, expected, "void f(out float x) {} void h(out float x) { f(x); }");

    /// <summary>報告するメッセージに、代入していない成分を含める。</summary>
    [Fact]
    public void 代入していない成分を示す()
        => Assert.Contains(HlslFileAnalysis.Analyze(Wrap("Q q; f(q); return 0;", "void f(out Q x) { x.a = 1; x.b.x = 1; }"), "ps", fxc: true), d => d.Id == "HL0390" && d.GetMessage().Contains("'x' の 'b.y' に", StringComparison.Ordinal));

    /// <summary>結果を出力する演算だけを報告する。</summary>
    [Theory]
    [InlineData("return q.x + 1;", true)]
    [InlineData("return max(q.x, 0);", true)]
    [InlineData("return dot(q, q);", true)]
    [InlineData("return T.Sample(S, q);", true)]
    [InlineData("uint u; return T.Sample(S, g, int2(0, 0), 1, u) + u;", false)]
    [InlineData("return k ? q.x : 1;", true)]
    [InlineData("q += g; return float4(q, 0, 1);", true)]
    [InlineData("q.x = 1; q.y += 1; return q.xyxy;", true)]
    [InlineData("float4 c = 0; c.xy = q * 2; return c;", true)]
    [InlineData("float2 w = q * 2; float2 v = w; return v.xyxy;", true)]
    [InlineData("clip(q.x - 1); return 0;", true)]
    [InlineData("if (q.x > 0) discard; return 0;", true)]
    [InlineData("float4 c = 0; for (int i = 0; i < k; i++) c += q.x * 2; return c;", true)]
    [InlineData("return q.xyxy;", false)]
    [InlineData("return float4(q, 0, 1);", false)]
    [InlineData("return q.x - q.x;", false)]
    [InlineData("return pow(q.x, 0);", false)]
    [InlineData("return asint(q.x);", false)]
    [InlineData("float2 w = q * 2; return 0;", false)]
    [InlineData("float2 w = q * 2; w = 1; return w.xyxy;", false)]
    [InlineData("float4 c = float4(q.x + 1, 0, 0, 0); return c.yyyy;", false)]
    [InlineData("if (false) return q.x + 1; return 0;", false)]
    [InlineData("q.x = 1; return q.x + 1;", false)]
    [InlineData("q.x = 1; q += 1; return q.x;", false)]
    [InlineData("if (k) q = 1; return q.x + 1;", false)]
    [InlineData("for (int i = 0; i < k; i++) q += 1; return q.xyxy;", false)]
    [InlineData("Out(q); return q.x + 1;", false)]
    [InlineData("T.GetDimensions(q.x, q.y); return q.x + 1;", false)]
    public void 代入していない変数の演算を報告する(string body, bool expected) => Assert.Equal(expected ? 1 : 0, HlslFileAnalysis.Count(Wrap("float2 q; " + body, string.Empty), "ps", fxc: true, "HL0391"));

    /// <summary>DXC が誤りにする使用だけを報告する。期待値は DXC 1.10.2611 の結果。</summary>
    [Theory]
    [InlineData("float a; return a + v.x;", true)]
    [InlineData("float a; return a * v.x;", true)]
    [InlineData("float a; return v.x - a;", true)]
    [InlineData("float a; return -a + v.x;", true)]
    [InlineData("float a; return Add(a, v.x);", true)]
    [InlineData("float a; return lerp(v.x, v.y, a);", true)]
    [InlineData("float a; float b = a + v.x; a = v.y; return b;", true)]
    [InlineData("float a; float b = a + v.x; a = 1; return b;", false)]
    [InlineData("float a; return a / v.x;", false)]
    [InlineData("float a; return a + 1;", false)]
    [InlineData("float a; return a + a;", false)]
    [InlineData("float a; return Add(a, 1);", false)]
    [InlineData("float a; return abs(a) + v.x;", false)]
    [InlineData("float a; return max(a, v.x);", false)]
    [InlineData("int a; return a + (int)v.x;", false)]
    [InlineData("float a; return a;", false)]
    [InlineData("float a; U[0] = a; return 0;", true)]
    [InlineData("float4 a; a.xyz = v.xyz; U[0] = a; return 0;", true)]
    [InlineData("float a; float b = a; U[0] = b; return 0;", true)]
    [InlineData("float a; U[0] = a; a = 1; return 0;", false)]
    [InlineData("int a; U[0] = a; return 0;", false)]
    [InlineData("float a; U[0] = -a; return 0;", false)]
    [InlineData("float a; for (int k = 0; k < 4; k++) a += v.x; return a;", true)]
    [InlineData("float a; for (int k = 0; k < 4; k++) a = a + v.x; return a;", true)]
    [InlineData("float a; [loop] for (int k = 0; k < 4; k++) a += v.x; return a;", false)]
    [InlineData("float a; [unroll] for (int k = 0; k < 1; k++) a += sin(v.x * k); return a;", false)]
    public void DXC_が誤りにする演算を報告する(string body, bool expected)
        => Assert.Equal(
            expected ? 1 : 0,
            HlslFileAnalysis.Count($"RWBuffer<float4> U : register(u1); float Add(float x, float y) {{ return x + y; }} float4 main(float4 v : V) : SV_Target {{ {body} }}", "ps", fxc: false, "HL0391"));

    /// <summary>後の <c>if</c> で値を代入する変数は、FXC では報告しない。</summary>
    [Fact]
    public void 後の分岐で代入する変数は_FXC_では報告しない()
        => Assert.Equal(
            0,
            HlslFileAnalysis.Count("int c; float4 main(float4 v : V) : SV_Target { float a; float b = a + v.x; if (c) a = 1; return a > 3 ? b : v.y; }", "ps", fxc: true, "HL0391"));

    private static void AssertReported(string id, string body, bool expected, string functions = "")
    {
        Assert.Equal(expected ? 1 : 0, HlslFileAnalysis.Count(Wrap(body, functions), "ps", fxc: true, id));
        Assert.Equal(0, HlslFileAnalysis.Count(Wrap(body, functions), "ps", fxc: false, id));
    }

    private static string Wrap(string body, string functions) => $"{Globals} {functions} float4 main() : SV_Target {{ {body} }}";
}
