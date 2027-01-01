using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>配列・ベクトル・行列の、範囲を超えた添字 (CF0510) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class IndexRangeTests
{
    private const string Head = """
        struct P { int2 v; int a[2]; }; struct K { static const int N = 2; };
        static const int G = 2; static const float GF = 2.0; static int NG = 2; const int UC = 2;
        static int gI[2]; static int2 gV[2]; static P gS[2]; static int gM[2][2]; static int2x2 gX[2]; int uI[2]; int2 uv; StructuredBuffer<P> sb;
        RWBuffer<int> O; int f(int x) { return x; }

        """;

    private static bool Reports(string statement, bool fxc)
    {
        ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze(
            Head + "[numthreads(1, 1, 1)] void main() { int b[2] = { 1, 2 }; int2 v = 1; int2x3 m = 1; " + statement + " O[9] = b[0] + v.x + m[0][0]; }\n", "cs", fxc);
        Assert.All(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), d => Assert.Equal("CF0510", d.Id));
        return diagnostics.Any(d => d.Id == "CF0510");
    }

    [Theory]
    // 対象
    [InlineData("O[0] = b[2];")]
    [InlineData("b[2] = 1;")]
    [InlineData("O[0] = f(b[2]);")]
    [InlineData("O[0] = v[2];")]
    [InlineData("O[0] = v.xy[2];")]
    [InlineData("O[0] = (v * 2)[2];")]
    [InlineData("O[0] = m[2][0];")]
    [InlineData("O[0] = m[1][3];")]
    [InlineData("O[0] = gV[1][2];")]
    [InlineData("O[0] = gM[1][2];")]
    [InlineData("O[0] = gS[1].a[2];")]
    [InlineData("O[0] = gS[1].v[2];")]
    [InlineData("O[0] = gX[1][1][2];")]
    [InlineData("O[0] = uI[2];")]
    [InlineData("O[0] = uv[2];")]
    [InlineData("O[0] = sb[0].a[2];")]
    // 添字の式
    [InlineData("O[0] = b[-1];")]
    [InlineData("O[0] = b[1 + 1];")]
    [InlineData("O[0] = b[1 << 1];")]
    [InlineData("O[0] = b[(int)2.5];")]
    [InlineData("O[0] = b[true ? 2 : 0];")]
    [InlineData("O[0] = b[max(1, 2)];")]
    [InlineData("O[0] = b[G];")]
    [InlineData("O[0] = b[K::N];")]
    [InlineData("const uint i = G; O[0] = b[i];")]
    [InlineData("O[0] = v[2.0];")]
    [InlineData("O[0] = v[GF];")]
    // 到達する可能性がある場所
    [InlineData("if (O[1]) O[0] = b[2];")]
    [InlineData("if (O[1]) return; O[0] = b[2];")]
    [InlineData("O[0] = O[1] ? b[2] : 1;")]
    public void 範囲を超えた添字を報告する(string statement)
    {
        Assert.True(Reports(statement, fxc: false));
        Assert.True(Reports(statement, fxc: true));
    }

    [Theory]
    [InlineData("O[0] = b[1];")]
    [InlineData("O[0] = b[1.9];")]
    [InlineData("O[0] = v[-1.0];")]
    [InlineData("O[0] = m[1][2];")]
    [InlineData("O[0] = gM[1][1];")]
    [InlineData("O[0] = b[O[1]];")]
    [InlineData("O[0] = b[UC];")]
    [InlineData("const int i = O[1]; O[0] = b[i];")]
    [InlineData("int i = 0; if (O[1]) i = 2; O[0] = b[i];")]
    [InlineData("const int i = 2; { const int i = 1; O[0] = b[i]; }")]
    [InlineData("for (int i = 0; i < 2; i++) O[i] = b[i];")]
    [InlineData("for (int i = 0; i < 3; i++) if (i < 2) O[i] = b[i];")]
    [InlineData("for (int i = 0; i < 3; i++) { if (i == 2) break; O[i] = b[i]; }")]
    [InlineData("for (int i = 0; i < 3; i++) O[i] = b[i % 2];")]
    [InlineData("for (uint i = 0; i < O[5]; i++) O[i] = b[i];")]
    [InlineData("if (false) O[0] = b[2];")]
    [InlineData("if (G == 1) O[0] = b[2];")]
    [InlineData("if (O[1] && false) O[0] = b[2];")]
    [InlineData("return; O[0] = b[2];")]
    [InlineData("if (O[1]) return; else return; O[0] = b[2];")]
    [InlineData("while (false) O[0] = b[2];")]
    [InlineData("for (int i = 0; i < 2; i++) { continue; O[0] = b[2]; }")]
    public void 範囲内の添字と決まらない添字と実行されない添字は報告しない(string statement)
    {
        Assert.False(Reports(statement, fxc: false));
        Assert.False(Reports(statement, fxc: true));
    }

    /// <summary>DXC は、値を直接読み書きしない場所の配列の添字を調べない。</summary>
    [Theory]
    [InlineData("O[0] = gV[2].x;")]
    [InlineData("O[0] = gV[2][0];")]
    [InlineData("O[0] = gM[2][1];")]
    [InlineData("O[0] = gS[2].a[1];")]
    [InlineData("gV[2].x = 1;")]
    [InlineData("O[0] = m[2].x;")]
    [InlineData("O[0] = m[2][0].x;")]
    [InlineData("O[0] = (int)v[2];")]
    [InlineData("O[v[2]] = 1;")]
    [InlineData("O[0] = (int)gI[2];")]
    [InlineData("O[0] = int2(gI[2], 1).x;")]
    // 変数の値と、回数の決まったループ
    [InlineData("O[0] = b[NG];")]
    [InlineData("int i = 2; O[0] = b[i];")]
    [InlineData("int j = 1; int i = j; O[0] = b[i + 1];")]
    [InlineData("for (int i = 0; i < 3; i++) O[i] = gI[i];")]
    [InlineData("for (int i = 2; i >= 0; i--) O[i] = gI[i];")]
    [InlineData("for (uint i = 0; i < 5; i += 2) O[i] = gI[i];")]
    [InlineData("for (int i = 0; i < 2; i++) for (int j = 0; j < 2; j++) O[i] = gI[i + j];")]
    [InlineData("for (int i = 0; i < 3; i++) { int j = i; O[i] = gI[j]; }")]
    [InlineData("O[0] = b[2.0];")]
    // 選択されない側の式
    [InlineData("O[0] = false ? b[2] : 1;")]
    [InlineData("O[0] = true || b[2];")]
    public void FXCだけが誤りにする添字を報告する(string statement)
    {
        Assert.False(Reports(statement, fxc: false));
        Assert.True(Reports(statement, fxc: true));
    }

    /// <summary>DXC は、ベクトルと行列の添字を、実行されない場所でも調べる。</summary>
    [Theory]
    [InlineData("if (false) O[0] = v[2];")]
    [InlineData("return; O[0] = m[2][0];")]
    [InlineData("const int i = 2; if (i < 2) O[0] = v[i];")]
    public void DXCだけが誤りにする添字を報告する(string statement)
    {
        Assert.True(Reports(statement, fxc: false));
        Assert.False(Reports(statement, fxc: true));
    }

    /// <summary>列が 1 つの行列の行は、1 成分のベクトルである。</summary>
    [Fact]
    public void 列が1つの行列に2つの添字を使用できる()
    {
        Assert.False(Reports("int3x1 c = 1; O[0] = c[2][0];", fxc: false));
        Assert.False(Reports("int3x1 c = 1; O[0] = c[2][0];", fxc: true));
        Assert.True(Reports("int3x1 c = 1; O[0] = c[2][1];", fxc: false));
    }

    [Theory]
    [InlineData("enum E { A, B, C };", "C")]
    [InlineData("enum E { A = 1, B };", "B")]
    [InlineData("enum E { A, B, C };", "(int)E::C")]
    public void 列挙子の値を添字に使用する(string declaration, string index)
    {
        string code = declaration + " RWBuffer<int> O; [numthreads(1, 1, 1)] void main() { int b[2] = { 1, 2 }; O[0] = b[" + index + "]; }";
        Assert.Equal(1, HlslFileAnalysis.Count(code, "cs", fxc: false, "CF0510"));
    }
}
