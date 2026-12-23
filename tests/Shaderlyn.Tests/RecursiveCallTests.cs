namespace Shaderlyn.Tests;

/// <summary>再帰 (HL0366) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class RecursiveCallTests
{
    private const string Main = " RWBuffer<float> o; [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) { ";

    [Theory]
    [InlineData("float f(float a) { if (a > 1) return f(a - 1); return a; }", "o[0] = f(id.x);", 1, 1)]
    [InlineData("float g(float a); float f(float a) { return a > 1 ? g(a - 1) : 0; } float g(float a) { return f(a); }", "o[0] = f(id.x);", 1, 1)]
    [InlineData("struct S { float v; float f(float a) { if (a > 1) return f(a - 1); return v; } };", "S s; s.v = 1; o[0] = s.f(id.x);", 1, 1)]
    [InlineData("float f(float a) { if (false) return f(a - 1); return a; }", "o[0] = f(id.x);", 1, 0)]
    public void 到達する再帰を報告する(string declarations, string body, int dxc, int fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(declarations + Main + body + " }", "cs", fxc: false, "HL0366"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(declarations + Main + body + " }", "cs", fxc: true, "HL0366"));
    }

    /// <summary>到達しない再帰と、同じ名前の別の多重定義や組み込み関数の呼び出しは報告しない。</summary>
    [Theory]
    [InlineData("float f(float a) { if (a > 1) return f(a - 1); return a; }", "o[0] = 1;")]
    [InlineData("float f(float a, float b) { return a; } float f(float a) { return f(a, 1); }", "o[0] = f(id.x);")]
    [InlineData("float f(int a) { return a; } float f(float a) { return f((int)a); }", "o[0] = f((float)id.x);")]
    [InlineData("float saturate(float a, float b) { return saturate(a) * b; }", "o[0] = saturate(id.x, 2);")]
    public void 再帰でない呼び出しは報告しない(string declarations, string body)
    {
        Assert.Equal(0, HlslFileAnalysis.Count(declarations + Main + body + " }", "cs", fxc: false, "HL0366"));
        Assert.Equal(0, HlslFileAnalysis.Count(declarations + Main + body + " }", "cs", fxc: true, "HL0366"));
    }
}
