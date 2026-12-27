using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>成分への書き込み (HL0411・HL0412)、入出力の上限とシステム値 (HL0369)、FXC と DXC で異なるリテラルと型変換の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class ComponentWriteAndSignatureTests
{
    private static void Check(string code, string stage, string id, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, stage, fxc: false, id) > 0);
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, stage, fxc: true, id) > 0);

        if (!dxc)
        {
            Assert.DoesNotContain(HlslFileAnalysis.Analyze(code, stage, fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        }

        if (!fxc)
        {
            Assert.DoesNotContain(HlslFileAnalysis.Analyze(code, stage, fxc: true), d => d.Severity == DiagnosticSeverity.Error);
        }
    }

    [Theory]
    [InlineData("RWTexture2D<float4> t;", "t[k.xx].x = 1;", true)]
    [InlineData("RWTexture2D<float4> t;", "t[k.xx].rgb = 1;", true)]
    [InlineData("RWTexture2D<float4> t;", "t[k.xx].bgra = 1;", false)]
    [InlineData("RWTexture2D<float4> t;", "t[k.xx].x++;", true)]
    [InlineData("RWTexture2D<float4> t;", "t[k.xx][1] = 1;", true)]
    [InlineData("RWTexture2D<float> t;", "t[k.xx].x = 1;", false)]
    [InlineData("RWTexture1D<int4> t;", "t[k].x = 1;", true)]
    [InlineData("RWTexture2D<unorm float4> t;", "t[k.xx].x = 1;", true)]
    [InlineData("RWTexture2D<float4> t[2];", "t[1][k.xx].x = 1;", true)]
    [InlineData("RWTexture2D<float4> t; struct S { RWTexture2D<float4> u; };", "S s; s.u = t; s.u[k.xx].x = 1;", true)]
    [InlineData("RWBuffer<uint2> t; void f(out uint a) { a = 1; }", "f(t[k].x);", true)]
    [InlineData("RWBuffer<uint2> t; RWBuffer<uint> u;", "InterlockedAdd(u[0], 1, t[k].x);", true)]
    [InlineData("RWStructuredBuffer<float4> t;", "t[k].x = 1;", false)]
    [InlineData("RWTexture2D<float4> t; RWBuffer<float> u;", "u[0] = t[k.xx].x;", false)]
    [InlineData("RWTexture2D<float4> t; void f() { t[uint2(0, 0)].x = 1; }", "", false)]
    [InlineData("RWTexture2D<float4> t;", "if (false) { t[k.xx].x = 1; }", false)]
    public void 要素の一部の成分への書き込み(string declarations, string body, bool rejected)
        => Check($"{declarations} [numthreads(8, 1, 1)] void main(uint k : SV_GroupIndex) {{ {body} }}", "cs", "HL0411", dxc: false, rejected);

    [Theory]
    [InlineData("", "r[i] = 1;", true)]
    [InlineData("", "r[i & 3] += 1;", true)]
    [InlineData("", "r[2] = 1;", false)]
    [InlineData("", "r = r[i];", false)]
    [InlineData("", "float4x4 m = 0; m[i] = 1; r = m[0];", true)]
    [InlineData("", "float4 a[2] = { r, r }; a[i][1] = 1; r = a[0];", false)]
    [InlineData("", "float4 a[2] = { r, r }; a[1][i] = 1; r = a[1];", true)]
    [InlineData("", "for (int j = 0; j < 4; j++) { r[j] = 1; }", false)]
    [InlineData("", "uint q = i; q = 2; r[q] = 1;", false)]
    [InlineData("", "if (false) { r[i] = 1; }", false)]
    [InlineData("void f(out float4 q, uint k) { q = 0; q[k] = 1; }", "f(r, i);", true)]
    [InlineData("void f(out float4 q, uint k) { q = 0; q[k] = 1; }", "f(r, 2);", false)]
    [InlineData("struct S { float a[2]; };", "S s = (S)0; s.a[i] = 1; r = s.a[0];", true)]
    [InlineData("struct S { float a[2]; };", "S s = (S)0; r = s.a[i];", false)]
    public void 実行時に決まる添字での成分への書き込み(string declarations, string body, bool rejected)
        => Check($"{declarations} float4 main(nointerpolation uint i : I) : SV_Target {{ float4 r = 0; {body} return r; }}", "ps", "HL0412", dxc: false, rejected);

    [Theory]
    [InlineData("vs", "float4 main(out float4 a[31] : T) : SV_Position { a = (float4[31])0; return 0; }", false, false)]
    [InlineData("vs", "float4 main(out float4 a[32] : T) : SV_Position { a = (float4[32])0; return 0; }", true, true)]
    [InlineData("vs", "float4 main(float a[33] : T) : SV_Position { return a[0]; }", true, true)]
    [InlineData("vs", "float4 main(out float4 a : SV_ClipDistance, out float4 b : SV_CullDistance) : SV_Position { a = b = 0; return 0; }", false, false)]
    [InlineData("vs", "float4 main(out float a[3] : SV_ClipDistance) : SV_Position { a = (float[3])0; return 0; }", true, true)]
    [InlineData("vs", "float4 main(out float a : SV_ClipDistance2) : SV_Position { a = 0; return 0; }", false, true)]
    [InlineData("vs", "float4 main() : SV_Position1 { return 0; }", true, true)]
    [InlineData("ps", "float4 main(float4 c : SV_Color) : SV_Target { return c; }", true, true)]
    [InlineData("ps", "struct S { float4 c : SV_Color; }; float4 main() : SV_Target { S s = (S)0; return s.c; }", false, false)]
    [InlineData("ps", "float2x2 main() : SV_Target { return 0; }", true, false)]
    [InlineData("ps", "void main(out float d : SV_Depth1) { d = 0; }", true, true)]
    [InlineData("ps", "void main(out float d : SV_Depth0) { d = 0; }", false, false)]
    public void 入出力の上限とシステム値(string stage, string code, bool dxc, bool fxc) => Check(code, stage, "HL0369", dxc, fxc);

    [Fact]
    public void 深度の出力は1つだけ使用できる()
        => Assert.Equal(1, HlslFileAnalysis.Count("void main(out float a : SV_Depth, out float b : SV_DepthLessEqual) { a = b = 0; }", "ps", fxc: true, "HL0369"));

    [Theory]
    [InlineData("1.#INF", false, false)]
    [InlineData("1.#INFf", false, false)]
    [InlineData("1.5#INF", false, true)]
    [InlineData("1#INF", true, true)]
    [InlineData("0.#INF", true, true)]
    [InlineData("1.#IND", true, false)]
    public void 無限大と非数のリテラル(string literal, bool dxc, bool fxc) => Check($"float4 main() : SV_Target {{ return {literal}; }}", "ps", "HL0386", dxc, fxc);

    [Theory]
    [InlineData("static const uint1 N = 2; int q[N];", true, true)]
    [InlineData("static const uint2 N = 2; int q[N];", true, true)]
    [InlineData("static const uint1 N = 2; int q[N + 1];", true, false)]
    [InlineData("static const uint2 N = 2; int q[(uint)N];", true, false)]
    [InlineData("static const uint N = 2; int q[N];", false, false)]
    public void ベクトルを使用した配列の大きさ(string body, bool dxc, bool fxc) => Check($"float4 main() : SV_Target {{ {body} return 0; }}", "ps", "HL0382", dxc, fxc);

    [Theory]
    [InlineData("float q[5] = { 1, 2, 3, 4, 5 };", "float2x2", true)]
    [InlineData("float q[4] = { 1, 2, 3, 4 };", "float2x2", false)]
    [InlineData("float q[5] = { 1, 2, 3, 4, 5 };", "float1x4", false)]
    [InlineData("float q[3] = { 1, 2, 3 };", "float2x1", true)]
    public void 成分の少ない行列への型変換(string declaration, string type, bool fxc)
        => Check($"float4 main() : SV_Target {{ {declaration} {type} m = ({type})q; return m[0][0]; }}", "ps", "HL0363", dxc: false, fxc);

    [Theory]
    [InlineData("(uint)b[0]", false, false)]
    [InlineData("(uint32_t)b[0]", false, null)]
    [InlineData("(int)b[0]", true, false)]
    [InlineData("(uint)f[0]", true, true)]
    [InlineData("asint(b[0])", true, true)]
    public void 型変換した不可分操作の対象(string target, bool dxc, bool? fxc)
    {
        string code = $"RWStructuredBuffer<uint> b; RWStructuredBuffer<float> f; [numthreads(1, 1, 1)] void main() {{ InterlockedAdd({target}, 1); }}";
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "cs", fxc: false, "HL0401") > 0);

        if (fxc is { } expected)
        {
            Assert.Equal(expected, HlslFileAnalysis.Count(code, "cs", fxc: true, "HL0401") > 0);
        }
    }
}
