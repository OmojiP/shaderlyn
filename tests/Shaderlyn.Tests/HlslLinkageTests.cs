namespace Shaderlyn.Tests;

/// <summary>ライブラリの外部へ公開する関数と、パッチ定数関数の入力の検査 (期待値は DXC 1.10 と FXC 10.1 の結果)。</summary>
public sealed class HlslLinkageTests
{
    private const string Recursive = "int f(int n) { return n < 1 ? 1 : n * f(n - 1); }";

    private const string Hull = "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pc\")] ";

    private const string Patch = "struct C { float e[3] : SV_TessFactor; float i : SV_InsideTessFactor; }; struct I { float4 p : SV_Position; }; "
        + "struct Y { float a : A; }; struct Z { uint a : SV_PrimitiveID; }; C pc(@) { C c; c.e[0] = c.e[1] = c.e[2] = 1; c.i = 1; return c; } ";

    [Theory]
    [InlineData("void f(Texture2D t) { }", "HL0405", 0, 1)]
    [InlineData("export void f(Texture2D t) { }", "HL0405", 1, 1)]
    [InlineData("static void f(Texture2D t) { }", "HL0405", 0, 0)]
    [InlineData("inline void f(Texture2D t) { }", "HL0405", 0, 0)]
    [InlineData("inline export void f(Texture2D t) { }", "HL0405", 0, 0)]
    [InlineData("template<typename T> void f(Texture2D t, T v) { }", "HL0405", 0, 0)]
    [InlineData("struct S { void f(Texture2D t) { } };", "HL0405", 0, 0)]
    [InlineData("struct S { void f(Texture2D t); }; void S::f(Texture2D t) { }", "HL0405", 0, 1)]
    [InlineData("void f(Texture2D t);", "HL0405", 0, 0)]
    [InlineData("namespace N { void f(Texture2D t) { } }", "HL0405", 0, 1)]
    [InlineData("namespace N { export void f(Texture2D t) { } }", "HL0405", 1, 1)]
    [InlineData("void f() { IgnoreHit(); }", "HL0356", 0, 1)]
    [InlineData("namespace N { export void f() { IgnoreHit(); } }", "HL0356", 1, 1)]
    [InlineData("static void f() { IgnoreHit(); }", "HL0356", 0, 0)]
    [InlineData("inline export void f() { IgnoreHit(); }", "HL0356", 0, 0)]
    [InlineData(Recursive, "HL0601", 0, 1)]
    [InlineData("static " + Recursive, "HL0601", 0, 0)]
    [InlineData("inline " + Recursive, "HL0601", 0, 1)]
    [InlineData("inline export " + Recursive, "HL0601", 1, 1)]
    [InlineData("namespace N { " + Recursive + " }", "HL0601", 0, 1)]
    [InlineData("struct S { " + Recursive + " };", "HL0601", 0, 1)]
    [InlineData("struct S { static " + Recursive + " };", "HL0601", 0, 1)]
    [InlineData("struct S { int f(int n); }; int S::f(int n) { return n < 1 ? 1 : f(n - 1); }", "HL0601", 0, 1)]
    [InlineData("template<typename T> T f(T n) { return n < 1 ? 1 : n * f<T>(n - 1); }", "HL0601", 0, 0)]
    public void 既定のリンケージに合わせて公開する関数を検査する(string code, string id, int isInternal, int isExternal)
    {
        Assert.Equal(isInternal, HlslFileAnalysis.Count(code, "lib_6_6", fxc: false, id));
        Assert.Equal(isExternal, HlslFileAnalysis.Analyze(code, "lib_6_6", fxc: false, externalLinkage: true).Count(d => d.Id == id));
    }

    /// <summary><c>lib_6_x</c> は、再帰だけをリンクする前に検査する。</summary>
    [Theory]
    [InlineData(Recursive, "HL0601", 1)]
    [InlineData("static " + Recursive, "HL0601", 0)]
    [InlineData("export void f() { IgnoreHit(); }", "HL0356", 0)]
    [InlineData("void f(Texture2D t) { }", "HL0405", 0)]
    public void リンクするまで対象を決めないライブラリを検査する(string code, string id, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(code, "lib_6_x", fxc: false, id));

    /// <summary>DXC は、定義の存在しない関数を、リンクするまで外部の関数として扱う。</summary>
    [Theory]
    [InlineData("lib_6_6", "void f() { g(a); }", 1)]
    [InlineData("lib_6_6", "void f() { } void h() { g(a); }", 1)]
    [InlineData("lib_6_6", "void f() { } static void h() { g(a); }", 0)]
    [InlineData("lib_6_6", "void f() { if (false) g(a); }", 0)]
    [InlineData("lib_6_6", "void f() { g(a); } float g(Texture2D t) { return 1; }", 0)]
    [InlineData("lib_6_x", "void f() { g(a); }", 0)]
    public void 定義の存在しない関数で受け渡すリソースを報告する(string target, string code, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count("float g(Texture2D t); Texture2D a; [shader(\"compute\")][numthreads(1, 1, 1)] " + code, target, fxc: false, "HL0701"));

    /// <summary>DXC は、属性の名前の大文字と小文字を区別しない。</summary>
    [Theory]
    [InlineData("[Shader(\"pixel\")] float4 f(float z : Z) { return 1; }", "HL0214", 1)]
    [InlineData("[SHADER(\"compute\")] [NumThreads(1, 1, 1)] void f() { IgnoreHit(); }", "HL0356", 1)]
    [InlineData("[Shader(\"vertex\")] uint f() : A { Barrier(ALL_MEMORY, GROUP_SYNC); return 0; }", "HL0706", 1)]
    [InlineData("[Shader(\"compute\")] [NumThreads(1, 1, 1)] void f() { Barrier(ALL_MEMORY, GROUP_SYNC); }", "HL0706", 0)]
    public void 大文字を含む属性からステージを決める(string code, string id, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(code, "lib_6_8", fxc: false, id));

    /// <summary>FXC は、構造化バッファの要素の大きさを定数として扱い、大文字を含む <c>[Unroll]</c> を無視する。</summary>
    [Theory]
    [InlineData("b.GetDimensions(n, s); [unroll] for (uint i = 0; i < n; i++)", 1, 1)]
    [InlineData("b.GetDimensions(n, s); [unroll] for (uint i = 0; i < s; i++)", 1, 0)]
    [InlineData("b.GetDimensions(n, s); [unroll(8)] for (uint i = 0; i < n; i++)", 0, 0)]
    [InlineData("b.GetDimensions(n, s); uint m = n / 2; [unroll] for (uint i = 0; i < m; i++)", 1, 1)]
    [InlineData("t.GetDimensions(d.x, d.y); [unroll] for (uint i = 0; i < d.x; i++)", 1, 1)]
    [InlineData("b.GetDimensions(n, s); [Unroll] for (uint i = 0; i < n; i++)", 1, 0)]
    public void リソースの大きさで回数が決まるループの展開を報告する(string loop, int dxc, int fxc)
    {
        string code = "RWStructuredBuffer<float> b; Texture2D t; [numthreads(1, 1, 1)] void main() { uint n, s; uint2 d; " + loop + " b[i] = 1; }";

        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "cs", fxc: false, "HL0604"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "cs", fxc: true, "HL0604"));
    }

    [Theory]
    [InlineData("", 0, 0)]
    [InlineData("uint z : SV_PrimitiveID", 0, 0)]
    [InlineData("uint z : SV_ViewID", 0, 1)]
    [InlineData("Z z", 0, 0)]
    [InlineData("Y z", 1, 1)]
    [InlineData("float2 z : A", 1, 1)]
    [InlineData("uint z : SV_OutputControlPointID", 1, 1)]
    [InlineData("float4 z : SV_Position", 1, 0)]
    public void パッチ定数関数の入力のセマンティクスを検査する(string parameters, int dxc, int fxc)
    {
        string code = Patch.Replace("@", parameters, StringComparison.Ordinal) + Hull + "I main(InputPatch<I, 3> p) { return p[0]; }";

        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "hs", fxc: false, "HL0701"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "hs", fxc: true, "HL0701"));
    }

    [Theory]
    [InlineData("InputPatch<I, 3> z", "void main() { }", 1, 1)]
    [InlineData("OutputPatch<I, 3> z", "void main() { }", 1, 1)]
    [InlineData("InputPatch<I, 3> z", "I main() { return (I)0; }", 1, 0)]
    [InlineData("", "void main() { }", 0, 1)]
    [InlineData("OutputPatch<I, 3> z", "void main(InputPatch<I, 3> p, out I o) { o = p[0]; }", 0, 1)]
    public void ハルシェーダーの入出力の不足を検査する(string parameters, string main, int dxc, int fxc)
    {
        string code = Patch.Replace("@", parameters, StringComparison.Ordinal) + Hull + main;

        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "hs", fxc: false, "HL0701"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "hs", fxc: true, "HL0701"));
    }

    /// <summary>DXC は、ライブラリの <c>[shader]</c> のない関数も、一部の属性からステージを決めて検査する。</summary>
    [Theory]
    [InlineData("[instance(1)]", 1)]
    [InlineData("[domain(\"tri\")]", 1)]
    [InlineData("[earlydepthstencil]", 1)]
    [InlineData("[maxvertexcount(3)]", 1)]
    [InlineData("[numthreads(1, 1, 1)]", 0)]
    [InlineData("[partitioning(\"integer\")]", 0)]
    [InlineData("[maxtessfactor(1)]", 0)]
    public void 属性からステージが決まる関数を検査する(string attribute, int expected)
    {
        Assert.Equal(expected, HlslFileAnalysis.Count(attribute + " void f(float z) { }", "lib_6_6", fxc: false, "HL0214"));
        Assert.Equal(0, HlslFileAnalysis.Count(attribute + " void f(float z) { }", "lib_6_6", fxc: false, "HL0701"));
    }
}
