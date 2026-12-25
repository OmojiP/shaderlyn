using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Tests;

/// <summary>条件演算子と初期化子の成分の数 (HL0364・HL0383)、型引数の値 (HL0374)、組み込みの型 (CF0312・HL0379・HL0384 など) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class ValueShapeTests
{
    private const string Pixel = "float4 main(float4 v : V, uint n : N) : SV_Target { ";

    [Theory]
    [InlineData("bool2", "float4", 1)]
    [InlineData("bool4", "float2", 1)]
    [InlineData("bool2x2", "float4", 1)]
    [InlineData("bool4x1", "float1x4", 1)]
    [InlineData("bool", "float4", 0)]
    [InlineData("bool4", "float", 0)]
    [InlineData("bool4", "float1x4", 0)]
    [InlineData("float4", "int4", 0)]
    public void 条件演算子の条件と値の成分の数を検査する(string condition, string value, int expected)
    {
        string code = $"{condition} C; {value} X; {value} Y; {Pixel}C ? X : Y; return v; }}";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0364"));
        Assert.Equal(expected, HlslFileAnalysis.Analyze(code, "ps", fxc: false, version: HlslLanguageVersion.Hlsl2018).Count(d => d.Id == "HL0364"));
        Assert.Equal(0, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0364"));
    }

    [Theory]
    [InlineData("float2 x[] = { 1, 2, 3, 4 };", 0)]
    [InlineData("float2 x[] = { 1, 2, 3 };", 1)]
    [InlineData("float2 x[] = { v.xy, 1 };", 1)]
    [InlineData("S x[] = { 1, v };", 0)]
    [InlineData("S x[] = { 1, v, 2 };", 1)]
    [InlineData("S x[] = { { 1, v }, { 2, v } };", 0)]
    public void 大きさを省略した配列の初期化子の成分の数を検査する(string declaration, int expected)
    {
        string code = "struct S { float a; float4 b; }; " + Pixel + declaration + " return v; }";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0383"));
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0383"));
    }

    [Theory]
    [InlineData("", "for (int i = 0; i < 1; i++) { vector<float, i> q = 0; }", 1)]
    [InlineData("", "const int A = n; const int K = A; vector<float, K> q = 0;", 1)]
    [InlineData("", "const int K = 1 + 2; vector<float, K> q = 0;", 0)]
    [InlineData("static const uint A = 2; static const uint K = A;", "vector<float, K> q = 0;", 0)]
    [InlineData("enum M { K = 3 };", "vector<float, K> q = 0;", 0)]
    public void 型引数の値がコンパイル時に決まるかを検査する(string declaration, string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(declaration + Pixel + body + " return v; }", "ps", fxc: false, "HL0374"));

    [Theory]
    [InlineData("b.g(1)", 0, 0)]
    [InlineData("b.g()", 0, 1)]
    [InlineData("b.g(1, 2)", 0, 1)]
    [InlineData("b.k()", 1, 0)]
    [InlineData("b.a", 0, 0)]
    [InlineData("b.zz", 1, 0)]
    public void 定数バッファの構造体のメンバーを検査する(string expression, int missing, int arguments)
    {
        string code = "struct S { float a; float g(float x) { return a * x; } }; ConstantBuffer<S> b; " + Pixel + $"return {expression}; }}";
        Assert.Equal(missing, HlslFileAnalysis.Count(code, "ps_6_6", fxc: false, "CF0312"));
        Assert.Equal(arguments, HlslFileAnalysis.Count(code, "ps_6_6", fxc: false, "CF0402"));
    }

    [Theory]
    [InlineData("r.TMin", 0)]
    [InlineData("r.Origin.x", 0)]
    [InlineData("r.origin.x", 1)]
    public void 組み込みの構造体のメンバーを検査する(string expression, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"RWBuffer<float> O; [shader(\"raygeneration\")] void F() {{ RayDesc r = (RayDesc)0; O[0] = {expression}; }}", "lib", fxc: false, "CF0312"));

    [Theory]
    [InlineData("enum E : float { A };", "HL0379", 1)]
    [InlineData("enum E : uint { A };", "HL0379", 0)]
    [InlineData("struct S : RayDesc { };", "HL0384", 1)]
    [InlineData("export void F(groupshared int a) { a = 1; }", "HL0358", 1)]
    [InlineData("[noinline] void F(groupshared int a) { a = 1; }", "HL0358", 1)]
    [InlineData("void F(groupshared int a) { a = 1; }", "HL0358", 0)]
    public void 宣言に使用できない型と修飾子を報告する(string code, string id, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(code, "lib", fxc: false, id));

    [Theory]
    [InlineData("ThreadNodeOutputRecords<A> x = o.GetThreadNodeOutputRecords(1);", 0)]
    [InlineData("GroupNodeOutputRecords<A> x = o.GetThreadNodeOutputRecords(1);", 1)]
    [InlineData("ThreadNodeOutputRecords<B> x = o.GetThreadNodeOutputRecords(1);", 1)]
    public void ノードの出力の型の違いを報告する(string body, int expected)
    {
        string code = "struct A { uint a; }; struct B { uint b; }; [shader(\"node\")] [NodeLaunch(\"broadcasting\")] [NodeDispatchGrid(1, 1, 1)] [numthreads(1, 1, 1)] "
            + $"void F([MaxRecords(4)] NodeOutput<A> o) {{ {body} x.OutputComplete(); }}";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "lib", fxc: false, "HL0381"));
    }

    [Theory]
    [InlineData("a = 0;", 0)]
    [InlineData("a = n; a = 0;", 0)]
    [InlineData("a = 1;", 1)]
    [InlineData("a = n;", 1)]
    public void 出力の仮引数に書き込む値が0だけの場合は報告しない(string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"uint n; void F(out uint a) {{ {body} }} float4 main(float4 v : V) : SV_Target {{ F(v); return v; }}", "ps", fxc: false, "CF0401"));
}
