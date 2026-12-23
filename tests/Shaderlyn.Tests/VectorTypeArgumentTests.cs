namespace Shaderlyn.Tests;

/// <summary><c>vector</c>・<c>matrix</c> の型引数 (HL0374) と、ステージを表す属性 (HL0369) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class VectorTypeArgumentTests
{
    private static int Count(string code, bool fxc, string id)
        => HlslFileAnalysis.Count("struct P { float a; };\n" + code + "\n[numthreads(1, 1, 1)] void main() { }\n", "cs", fxc, id);

    [Theory]
    [InlineData("void f() { vector<float, 0> v; }", 1)]
    [InlineData("void f() { vector<float, 5> v; }", 1)]
    [InlineData("void f() { vector<float, -1> v; }", 1)]
    [InlineData("void f() { matrix<float, 1, 8> m; }", 1)]
    [InlineData("vector<float, 5> f() { return 0; }", 1)]
    [InlineData("typedef vector<float, 5> V;", 1)]
    [InlineData("StructuredBuffer<vector<float, 5> > b;", 1)]
    [InlineData("void f() { vector<P, 4> v; }", 1)]
    [InlineData("void f() { vector<float2, 2> v; }", 1)]
    [InlineData("void f() { matrix<P, 4, 4> v; }", 1)]
    [InlineData("void f() { vector<float, 1> a; vector<float, 4> b; matrix<float, 4, 4> c; }", 0)]
    [InlineData("static const int K = 4; void f() { vector<float, K> v; vector<float, 2+2> w; }", 0)]
    public void 使用できない型引数を報告する(string code, int expected)
    {
        Assert.Equal(expected, Count(code, fxc: false, "HL0374"));
        Assert.Equal(expected, Count(code, fxc: true, "HL0374"));
    }

    [Theory]
    [InlineData("[shader(\"compute\")][shader(\"pixel\")][numthreads(1,1,1)] void f() { }", 1)]
    [InlineData("[shader(\"compute\")][WaveSize(4)][WaveSize(8)][numthreads(1,1,1)] void f() { }", 1)]
    [InlineData("[shader(\"foo\")] void f() { }", 1)]
    [InlineData("[shader(\"Compute\")][numthreads(1,1,1)] void f() { }", 1)]
    [InlineData("[shader(\"compute\", \"pixel\")][numthreads(1,1,1)] void f() { }", 1)]
    [InlineData("[shader(\"compute\")][shader(\"compute\")][numthreads(1,1,1)] void f() { }", 0)]
    [InlineData("[shader(\"compute\")][WaveSize(4)][WaveSize(4)][numthreads(1,1,1)] void f() { }", 0)]
    public void ステージを表す属性の誤りを報告する(string code, int expected)
        => Assert.Equal(expected, Count(code, fxc: false, "HL0369"));
}
