using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>前方宣言だけの構造体 (CF0310・HL0003)、可変長引数、構文の誤りより前の検査、RasterizerOrdered のリソース (HL0356) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class HlslIncompleteTypeTests
{
    private const string Main = " float4 main() : SV_Position { return 0; }";

    private static bool ReportsType(string code) => HlslFileAnalysis.Count(code + Main, "vs", fxc: false, "CF0310") > 0;

    [Theory]
    [InlineData("struct S; S s;")]
    [InlineData("class S; S s;")]
    [InlineData("struct S; static S s[2];")]
    [InlineData("struct S; cbuffer C { S s; };")]
    [InlineData("struct S; struct T { S s; };")]
    [InlineData("struct S; struct T : S { float a; };")]
    [InlineData("struct S; ConstantBuffer<S> b;")]
    [InlineData("struct S; StructuredBuffer<S> b; struct S { float a; };")]
    [InlineData("struct S; float f(S x) { return 1; }")]
    [InlineData("struct S; float f(inout S x) { return 1; }")]
    [InlineData("struct S; float f() { S s; return 0; } struct S { float a; };")]
    [InlineData("struct S; struct T { void f() { S s; } }; struct S { float a; };")]
    [InlineData("struct S; float4 f() { return (S)0; }")]
    public void 中身を宣言していない構造体の使用を報告する(string code) => Assert.True(ReportsType(code));

    [Theory]
    [InlineData("struct S; struct S { float a; }; S s;")]
    [InlineData("struct S; S f(S x); struct S { float a; }; S f(S x) { return x; }")]
    [InlineData("struct S; struct T { S f(); };")]
    [InlineData("struct S; typedef S A;")]
    [InlineData("struct S; struct S { float a; float f() { S s = (S)0; return s.a; } };")]
    [InlineData("struct S; template<typename T> void f(T x) { }")]
    public void 中身の必要でない使用は報告しない(string code) => Assert.False(ReportsType(code));

    [Fact]
    public void FXC_では構造体の前方宣言を報告する()
    {
        Assert.Equal(1, HlslFileAnalysis.Count("struct S;" + Main, "vs", fxc: true, "HL0003"));
        Assert.Equal(0, HlslFileAnalysis.Count("struct S;" + Main, "vs", fxc: false, "HL0003"));
    }

    [Theory]
    [InlineData("void f(int a, ...) { }")]
    [InlineData("void f(...);")]
    public void 可変長引数を報告する(string code)
    {
        Assert.True(HlslFileAnalysis.Count(code + Main, "vs", fxc: false, "CF0001") > 0);
        Assert.True(HlslFileAnalysis.Count(code + Main, "vs", fxc: true, "CF0001") > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 構文の誤りを含む宣言より前だけを検査する(bool fxc)
    {
        const string code = "float a() { return nope1; } struct T { float f() { return later; } float later = ; }; float b() { return nope2; }";
        string[] names = [.. HlslFileAnalysis.Analyze(code + Main, "vs", fxc).Where(d => d.Id == "CF0310").Select(d => d.GetMessage())];
        Assert.Contains("nope1", Assert.Single(names), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("r[0] = 1;", true)]
    [InlineData("r[0].x = 1;", true)]
    [InlineData("r[0]++;", true)]
    [InlineData("InterlockedAdd(r[0], 1);", true)]
    [InlineData("f();", true)]
    [InlineData("b.Store(0, 1);", true)]
    [InlineData("uint n; r.GetDimensions(n);", false)]
    [InlineData("uint x = r[0];", false)]
    [InlineData("if (false) r[0] = 1;", false)]
    [InlineData("return; r[0] = 1;", false)]
    public void ピクセルシェーダー以外の順序付きリソースへの書き込みを報告する(string statement, bool expected)
    {
        const string declarations = "RasterizerOrderedBuffer<uint> r; RasterizerOrderedByteAddressBuffer b; void f() { r[0] = 1; } ";

        foreach (bool fxc in new[] { false, true })
        {
            Assert.Equal(expected, HlslFileAnalysis.Count(declarations + "[numthreads(1, 1, 1)] void main() { " + statement + " }", "cs", fxc, "HL0356") > 0);
            Assert.Equal(0, HlslFileAnalysis.Count(declarations + "void main() { " + statement + " }", "ps", fxc, "HL0356"));
        }
    }
}
