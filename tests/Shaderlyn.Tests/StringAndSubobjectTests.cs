using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>文字列 (HL0398・HL0381)、サブオブジェクト (HL0399)、ビットフィールド (HL0400)、不可分操作の対象 (HL0401) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class StringAndSubobjectTests
{
    private const string Main = " float4 main() : SV_Target { return 0; }";

    private static void Check(string code, string stage, string id, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, stage, fxc: false, id) > 0);
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, stage, fxc: true, id) > 0);

        if (!dxc)
        {
            Assert.DoesNotContain(HlslFileAnalysis.Analyze(code, stage, fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        }
    }

    [Theory]
    [InlineData("string x;", false, false)]
    [InlineData("string x = \"a\";", false, false)]
    [InlineData("static const string x = { \"a\" };", false, false)]
    [InlineData("static const string x = { \"a\", \"b\" };", true, true)]
    [InlineData("static const string x = { 1 };", true, true)]
    [InlineData("static string x;", false, true)]
    [InlineData("string x[2];", true, false)]
    [InlineData("string f() { return \"a\"; }", true, true)]
    [InlineData("string f();", true, true)]
    [InlineData("void f(string x) { }", true, false)]
    [InlineData("void f() { string x = \"a\"; }", true, false)]
    [InlineData("struct S { string x; };", true, false)]
    [InlineData("cbuffer C { string x; };", true, false)]
    [InlineData("typedef string X;", true, false)]
    [InlineData("uniform string x;", true, false)]
    [InlineData("string s; void f() { bool b = true; b ? s : s; }", true, false)]
    [InlineData("string s; bool f() { return s == s; }", false, false)]
    public void 文字列を使用できない場所(string code, bool dxc, bool fxc) => Check(code + Main, "ps", "HL0398", dxc, fxc);

    [Theory]
    [InlineData("static const string s = \"a\"; static const string x = s;", false)]
    [InlineData("static const string s = \"a\"; static const bool x = s;", true)]
    [InlineData("static const string x = 10;", true)]
    [InlineData("static const string s = \"a\"; void f() { float x = (float)s; }", true)]
    public void 文字列の変換(string code, bool rejected) => Check(code + Main, "ps", "HL0381", rejected, rejected);

    [Theory]
    [InlineData("vector<string, 4> x;", "HL0374")]
    [InlineData("matrix<string, 2, 2> x;", "HL0374")]
    [InlineData("static const int N = 1025; static vector<float, N> x;", "HL0374")]
    [InlineData("Texture2D<string> x;", "HL0367")]
    [InlineData("StructuredBuffer<string> x;", "HL0367")]
    [InlineData("string s; void f() { s + s; }", "HL0357")]
    [InlineData("void f(int a[const 4]) { }", "HL0382")]
    [InlineData("static int a[*];", "HL0382")]
    [InlineData("struct V { float4 p : A; }; struct G : InputPatch<V, 3> { };", "HL0384")]
    public void 型引数と演算子(string code, string id) => Check(code + Main, "ps", id, dxc: true, fxc: true);

    [Theory]
    [InlineData("GlobalRootSignature g = { \"CBV(b0)\" };", false)]
    [InlineData("GlobalRootSignature g = { \"CBV(b0),\" \"SRV(t0)\" };", false)]
    [InlineData("GlobalRootSignature g = \"CBV(b0)\";", true)]
    [InlineData("GlobalRootSignature g;", true)]
    [InlineData("GlobalRootSignature g = { };", true)]
    [InlineData("GlobalRootSignature g = { 1 };", true)]
    [InlineData("static const string s = \"CBV(b0)\"; GlobalRootSignature g = { s };", true)]
    [InlineData("extern GlobalRootSignature g;", true)]
    [InlineData("namespace N { GlobalRootSignature g = { \"CBV(b0)\" }; }", true)]
    [InlineData("void f() { GlobalRootSignature g = { \"CBV(b0)\" }; }", true)]
    [InlineData("struct S { TriangleHitGroup g; };", true)]
    [InlineData("void f(GlobalRootSignature g) { }", true)]
    [InlineData("typedef TriangleHitGroup T;", true)]
    [InlineData("StateObjectConfig g = { 1 };", false)]
    [InlineData("static const int K = 1; StateObjectConfig g = { K };", false)]
    [InlineData("static int K = 1; StateObjectConfig g = { K };", true)]
    [InlineData("static const uint2 V = uint2(1, 2); RaytracingPipelineConfig g = { V.x };", true)]
    [InlineData("RaytracingPipelineConfig g = { max(1, 2) };", false)]
    [InlineData("RaytracingShaderConfig g = { 128 };", true)]
    [InlineData("RaytracingPipelineConfig1 g = { 1, 0x100 };", false)]
    [InlineData("SubobjectToExportsAssociation g = { \"a\", \"\" };", false)]
    [InlineData("SubobjectToExportsAssociation g = { \"\", \"a\" };", true)]
    [InlineData("TriangleHitGroup g = { \"\", \"\" };", false)]
    [InlineData("TriangleHitGroup g = { \"a\", 10 };", true)]
    [InlineData("ProceduralPrimitiveHitGroup g = { \"a\", \"b\", \"\" };", true)]
    public void サブオブジェクト(string code, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count(code, "lib", fxc: false, "HL0399") > 0);

    [Theory]
    [InlineData("struct S { uint a : 32; bool b : 2; min16uint c : 4; uint64_t d : 64; uint : 0; };", false)]
    [InlineData("static const int W = 5; struct S { uint c : W; };", false)]
    [InlineData("enum E { A }; struct S { E c : 4; };", false)]
    [InlineData("struct S { uint a : 33; };", true)]
    [InlineData("struct S { uint a : 4, b : 33; };", true)]
    [InlineData("struct S { min16uint a : 20; };", true)]
    [InlineData("struct S { uint64_t a : 65; };", true)]
    [InlineData("struct S { uint : 33; };", true)]
    [InlineData("struct S { uint a : 0; };", true)]
    [InlineData("struct S { float a : 4; };", true)]
    [InlineData("struct S { float : 4; };", true)]
    [InlineData("struct S { uint2 a : 4; };", true)]
    [InlineData("struct S { uint a[2] : 4; };", true)]
    [InlineData("struct S { static uint a : 8; };", true)]
    [InlineData("struct S { uint a : 4 : A; };", true)]
    [InlineData("struct S { float4 : A; };", true)]
    [InlineData("static uint a : 8;", true)]
    [InlineData("cbuffer C { uint a : 8; };", true)]
    [InlineData("typedef int T : 1;", true)]
    [InlineData("Texture2D : register(t0);", true)]
    public void ビットフィールド(string code, bool rejected)
    {
        Assert.Equal(rejected, HlslFileAnalysis.Count(code + Main, "ps", fxc: false, "HL0400") > 0);
        Assert.Equal(rejected, HlslFileAnalysis.Analyze(code + Main, "ps", fxc: false).Any(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Theory]
    [InlineData("RWBuffer<uint> b;", "InterlockedAdd(b[k], 1);", false)]
    [InlineData("RWStructuredBuffer<uint2> b;", "InterlockedAdd(b[k].y, 1);", false)]
    [InlineData("groupshared uint2 b;", "InterlockedAdd(b.y, 1);", false)]
    [InlineData("RWBuffer<uint> b; void f(RWBuffer<uint> q) { InterlockedAdd(q[0], 1); }", "f(b);", false)]
    [InlineData("struct S { RWBuffer<uint> q; }; RWBuffer<uint> b;", "S s; s.q = b; InterlockedAdd(s.q[0], 1);", false)]
    [InlineData("RWBuffer<uint2> b;", "InterlockedAdd(b[k].y, 1);", true)]
    [InlineData("RWTexture2D<uint2> b;", "uint o; InterlockedExchange(b[k.xx].x, 1, o);", true)]
    [InlineData("RWBuffer<uint2> b; void f() { InterlockedAdd(b[0].y, 1); }", "", false)]
    [InlineData("RWBuffer<uint2> b;", "if (false) { InterlockedAdd(b[k].y, 1); }", false)]
    [InlineData("", "uint x = 0; InterlockedAdd(x, 1);", true)]
    [InlineData("", "uint x[2] = { 0, 1 }; InterlockedAdd(x[k & 1], 1);", true)]
    [InlineData("static uint b;", "InterlockedAdd(b, 1);", true)]
    [InlineData("groupshared uint g; void f(inout uint a) { InterlockedAdd(a, 1); }", "f(g);", true)]
    public void 不可分操作の対象(string declarations, string body, bool rejected)
        => Check($"{declarations} [numthreads(1, 1, 1)] void main(uint k : SV_GroupIndex) {{ {body} }}", "cs", "HL0401", rejected, rejected);

    [Theory]
    [InlineData("float4 ;", false, true)]
    [InlineData("Buffer<float4> ;", false, true)]
    [InlineData("row_major x;", true, true)]
    [InlineData("namespace A::B { static int c = 1; }", true, false)]
    [InlineData("namespace { static int c = 1; }", true, true)]
    [InlineData("cbuffer { float a; };", true, true)]
    [InlineData("cbuffer C { typedef float F; F s; };", true, false)]
    [InlineData("cbuffer C { struct S { float a; }; S s; };", false, false)]
    [InlineData("class S { private: int a; };", true, true)]
    [InlineData("struct S { mutable int a; };", true, true)]
    [InlineData("struct S { int g() const { return 1; } };", true, true)]
    public void 宣言の構文(string code, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Analyze(code + Main, "ps", fxc: false).Any(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Equal(fxc, HlslFileAnalysis.Analyze(code + Main, "ps", fxc: true).Any(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Theory]
    [InlineData("auto t = ResourceDescriptorHeap[0];", true)]
    [InlineData("float t = ResourceDescriptorHeap[0];", true)]
    [InlineData("ResourceDescriptorHeap[0].Load(0);", true)]
    [InlineData("Texture2D t = ResourceDescriptorHeap[0];", false)]
    public void 記述子ヒープの要素の型(string statement, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count($"void f() {{ {statement} }}{Main}", "ps_6_6", fxc: false, "HL0381") > 0);
}
