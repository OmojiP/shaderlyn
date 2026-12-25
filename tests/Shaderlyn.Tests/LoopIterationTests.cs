namespace Shaderlyn.Tests;

/// <summary><c>[unroll]</c> で展開できないループ (HL0388) と、終わらないループ (HL0389) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 (シェーダーモデル 6.0、HLSL 2021) と FXC 10.1 (5.0) の結果。</remarks>
public sealed class LoopIterationTests
{
    private const string Globals = "uint g; float gf; bool gb; struct P { uint m; }; P p; cbuffer K { P q; uint4 h4; }; StructuredBuffer<uint> sb; static const uint SC = 4;";

    /// <summary>ループの条件で、展開できるかが決まる。</summary>
    [Theory]
    [InlineData("i < g", true, true)]
    [InlineData("g > i", true, true)]
    [InlineData("i != g", true, true)]
    [InlineData("!(i >= g)", true, true)]
    [InlineData("i < g * 2 + 1", true, true)]
    [InlineData("i < (uint)gf", true, true)]
    [InlineData("i < p.m", true, true)]
    [InlineData("i < q.m", true, true)]
    [InlineData("i < h4.y", true, true)]
    [InlineData("i < n", true, true)]
    [InlineData("gb", true, true)]
    [InlineData("i < min(g, 4)", true, false)]
    [InlineData("i < sb[0]", false, true)]
    [InlineData("i < 1024", false, true)]
    [InlineData("i < 1023", false, false)]
    [InlineData("i < 4", false, false)]
    [InlineData("i < SC", false, false)]
    [InlineData("i < 4 && i < g", false, false)]
    [InlineData("i < g % 4", false, false)]
    [InlineData("i < (gb ? 2 : 4)", false, false)]
    [InlineData("i > g", false, false)]
    public void 条件の値が実行時に決まるループの展開を報告する(string condition, bool dxc, bool fxc)
        => AssertUnroll($"[unroll] for (uint i = 0; {condition}; i++) {{ r += 0.5; }}", dxc, fxc);

    /// <summary>初期値・増分・本体・囲む文で、展開できるかが決まる。</summary>
    [Theory]
    [InlineData("[unroll] for (uint i = g; i < 4; i++) r += 0.5;", true, true)]
    [InlineData("[unroll] for (uint i = 0; i < 4; i += g) r += 0.5;", true, true)]
    [InlineData("[unroll] for (uint i = g; i < g + 4; i++) r += 0.5;", true, false)]
    [InlineData("uint i = 0; [unroll] while (i < g) { r += 0.5; i++; }", true, true)]
    [InlineData("uint m = g; [unroll] for (uint i = 0; i < m; i++) r += 0.5;", true, true)]
    [InlineData("uint m = g; if (m > 4) m = 4; [unroll] for (uint i = 0; i < m; i++) r += 0.5;", false, false)]
    [InlineData("[unroll] for (uint i = 0; i < g; i++) { if (i >= 4) break; r += 0.5; }", true, false)]
    [InlineData("[unroll] for (uint i = 0; i < g; i++) { if (gb) break; r += 0.5; }", true, true)]
    [InlineData("[unroll] for (uint i = 0; i < g; i++) { r += 0.5; break; }", false, false)]
    [InlineData("if (g < 4) { [unroll] for (uint i = 0; i < g; i++) r += 0.5; }", true, false)]
    [InlineData("if (g > 0) { [unroll] for (uint i = 0; i < g; i++) r += 0.5; }", true, true)]
    [InlineData("if (SC < 2) { [unroll] for (uint i = 0; i < g; i++) r += 0.5; }", false, false)]
    [InlineData("[unroll(4)] for (uint i = 0; i < g; i++) r += 0.5;", false, false)]
    [InlineData("[loop] for (uint i = 0; i < g; i++) r += 0.5;", false, false)]
    public void 本体と囲む文によって展開できないループを報告する(string body, bool dxc, bool fxc) => AssertUnroll(body, dxc, fxc);

    /// <summary>仮引数で回数を指定するループは、呼び出しで渡す値によって決まる。</summary>
    [Theory]
    [InlineData("r = f(4);", false)]
    [InlineData("r = f(g);", true)]
    [InlineData("r = f(4) + f(g);", true)]
    [InlineData("", false)]
    public void 仮引数の値は呼び出しから判定する(string body, bool expected)
        => AssertUnroll(body, expected, expected, "float f(uint m) { float r = 0; [unroll] for (uint i = 0; i < m; i++) r += 0.5; return r; }");

    /// <summary>抜ける文が存在しないループを報告する。</summary>
    [Theory]
    [InlineData("for (;;) { r += 0.5; }", true, true)]
    [InlineData("while (true) { r += 0.5; }", true, true)]
    [InlineData("do { r += 0.5; } while (true);", true, true)]
    [InlineData("while (true) { if (r > 4) discard; r += 0.5; }", true, true)]
    [InlineData("while (true) { for (uint j = 0; j < 4; j++) { if (gb) break; } r += 0.5; }", true, true)]
    [InlineData("while (true) { if (1 > 2) break; r += 0.5; }", true, true)]
    [InlineData("if (gb) { while (true) { } }", true, false)]
    [InlineData("while (true) { if (r > 4) break; r += 0.5; }", false, false)]
    [InlineData("while (true) { switch (g) { case 1: return 1; } }", false, false)]
    [InlineData("if (false) { while (true) { r += 0.5; } }", false, false)]
    public void 終わらないループを報告する(string body, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, Count(body, fxc: false, "HL0389") == 1);
        Assert.Equal(fxc, Count(body, fxc: true, "HL0389") == 1);
    }

    /// <summary>外側のループを展開しない場合に、その変数で回数が変わる内側のループを報告する。</summary>
    [Theory]
    [InlineData("for (int k = 0; k < 3; k++) { [unroll] for (int j = 0; j <= k; j++) r += 0.5; }", true)]
    [InlineData("[loop] for (int k = 0; k < 3; k++) { [unroll] for (int j = 0; j <= k; j++) r += 0.5; }", true)]
    [InlineData("[unroll] for (int k = 0; k < 3; k++) { [unroll] for (int j = 0; j <= k; j++) r += 0.5; }", false)]
    [InlineData("for (int k = 0; k < 3; k++) { [unroll] for (int j = 0; j < 3; j++) r += 0.5; }", false)]
    public void 外側のループの変数で回数が変わるループを報告する(string body, bool dxc) => AssertUnroll(body, dxc, false);

    /// <summary>変数の値が条件を偽にしないループを報告する。</summary>
    [Theory]
    [InlineData("for (int i = 0; i < 4; i += 0) { r += 0.5; }", true, true)]
    [InlineData("for (int i = 0; i < 4; i = i) { r += 0.5; }", true, true)]
    [InlineData("for (int i = 0, j = 0; i < 4; j++) { r += 0.5; }", true, true)]
    [InlineData("for (int i = 0; i < 4; i = 1) { r += 0.5; }", true, true)]
    [InlineData("for (uint i = 4; i >= 0; i--) { r += 0.5; }", true, true)]
    [InlineData("for (int i = 0; i != 5; i += 2) { r += 0.5; }", true, false)]
    [InlineData("for (int i = 0; i < 4; i *= 2) { r += 0.5; }", true, false)]
    [InlineData("for (int i = 1; i < 4; i *= 2) { r += 0.5; }", false, false)]
    [InlineData("for (uint i = 8; i > 0; i >>= 1) { r += 0.5; }", false, false)]
    [InlineData("for (int i = 0; i != 5; i++) { r += 0.5; }", false, false)]
    [InlineData("for (int i = 0; i < 4; ) { i = 9; r += 0.5; }", false, false)]
    public void 変数が変わらないループを報告する(string body, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, Count(body, fxc: false, "HL0389") == 1);
        Assert.Equal(fxc, Count(body, fxc: true, "HL0389") == 1);
    }

    /// <summary>条件の値が変わらないループは、DXC だけが誤りにする。</summary>
    [Theory]
    [InlineData("while (v.x > 0) { U[0] = 1; }", 1)]
    [InlineData("float q = v.z * 2; while (q > 0) { U[0] = 1; }", 1)]
    [InlineData("for (int j = 0; v.x > 0; j++) { U[0] = 1; }", 1)]
    [InlineData("while (v.x > 0) { if (v.y > 1) discard; }", 1)]
    [InlineData("while (v.x > 0) { }", 0)]
    [InlineData("do { U[0] = 1; } while (v.x > 0);", 0)]
    [InlineData("while (g > 0) { U[0] = 1; }", 0)]
    [InlineData("while (v.x > 0) { if (v.y > 1) break; U[0] = 1; }", 0)]
    [InlineData("float q = v.z; while (q > 0) { U[0] = 1; q -= 1; }", 0)]
    public void 条件の値が変わらないループを報告する(string body, int expected)
    {
        string code = $"RWBuffer<float> U : register(u1); float g; float4 main(float4 v : V) : SV_Target {{ {body} return 0; }}";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0389"));
        Assert.Equal(0, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0389"));
    }

    private static void AssertUnroll(string body, bool dxc, bool fxc, string functions = "")
    {
        Assert.Equal(dxc, Count(body, fxc: false, "HL0388", functions) == 1);
        Assert.Equal(fxc, Count(body, fxc: true, "HL0388", functions) == 1);
    }

    private static int Count(string body, bool fxc, string id, string functions = "")
        => HlslFileAnalysis.Count($"{Globals} {functions} float4 main(nointerpolation uint n : N) : SV_Target {{ float r = 0; {body} return r; }}", "ps", fxc, id);
}
