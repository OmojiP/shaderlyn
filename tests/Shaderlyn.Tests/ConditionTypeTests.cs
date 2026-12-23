using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>条件の値の型 (HL0370) と、条件に書いた変数の宣言の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class ConditionTypeTests
{
    private const string Head = """
        struct S { float a; float b; }; Texture2D<float4> tex; RWBuffer<float> o;
        [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) {
        float l = id.x; float2 v = l; float1 v1 = l; float2x2 m = l; float1x1 m1 = l; float arr[2] = { l, l }; S s = (S)0; uint n = 0;

        """;

    private static ImmutableArray<Diagnostic> Analyze(string statement, bool fxc)
        => HlslFileAnalysis.Analyze(Head + statement + "\no[0] = l + v.x + v1 + m._11 + m1 + arr[1] + s.a + n;\n}\n", "cs", fxc);

    [Theory]
    [InlineData("if (v > 0) o[1] = 1;")]
    [InlineData("if (v == float2(0, 0)) o[1] = 1;")]
    [InlineData("if (!v) o[1] = 1;")]
    [InlineData("if (m > 0) o[1] = 1;")]
    [InlineData("if (l, v) o[1] = 1;")]
    [InlineData("if (arr) o[1] = 1;")]
    [InlineData("if (s) o[1] = 1;")]
    [InlineData("if (tex) o[1] = 1;")]
    [InlineData("if (tex.Load(0) > 0.5) o[1] = 1;")]
    [InlineData("while (v > 0) { v -= 1; if (l) break; }")]
    [InlineData("do { v -= 1; n++; } while (v > 0);")]
    [InlineData("for (; v > 0; v--) { if (l) break; }")]
    [InlineData("switch (id) { case 0: o[1] = 1; break; }")]
    public void スカラーでない条件を報告する(string statement)
    {
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == "HL0370");
        Assert.Single(Analyze(statement, fxc: true), d => d.Id == "HL0370");
    }

    [Theory]
    [InlineData("if (v1 > 0) o[1] = 1;")]
    [InlineData("if (m1) o[1] = 1;")]
    [InlineData("if (any(v > 0)) o[1] = 1;")]
    [InlineData("if ((bool)v) o[1] = 1;")]
    [InlineData("if (v, l) o[1] = 1;")]
    [InlineData("switch (l > 0) { case 0: o[1] = 1; break; }")]
    public void スカラーの条件は報告しない(string statement)
    {
        Assert.DoesNotContain(Analyze(statement, fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(Analyze(statement, fxc: true), d => d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>1 成分のベクトルの <c>switch</c> は、DXC だけが誤りにする。</summary>
    [Fact]
    public void 一成分のベクトルのswitchはDXCの場合だけ報告する()
    {
        const string statement = "switch ((uint1)n) { case 0: o[1] = 1; break; }";
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == "HL0370");
        Assert.DoesNotContain(Analyze(statement, fxc: true), d => d.Id == "HL0370");
    }

    /// <summary>DXC は条件に変数の宣言を受け付ける。FXC は構文の誤りにする。</summary>
    [Theory]
    [InlineData("if (float q = l) o[1] = q; else o[1] = q + 1;")]
    [InlineData("if (const vector<float, 1> q = l) o[1] = 1;")]
    [InlineData("while (float q = l) { o[1] = q; break; }")]
    [InlineData("for (; float q = l;) { o[1] = q; break; }")]
    [InlineData("switch (int q = n) { case 0: o[1] = q; break; }")]
    public void 条件に書いた宣言はDXCの場合だけ受け付ける(string statement)
    {
        Assert.DoesNotContain(Analyze(statement, fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(Analyze(statement, fxc: true), d => d.Id == "CF0001");
    }

    [Fact]
    public void 条件に書いたベクトルの宣言を報告する()
        => Assert.Single(Analyze("if (float2 q = v) o[1] = 1;", fxc: false), d => d.Id == "HL0370");
}
