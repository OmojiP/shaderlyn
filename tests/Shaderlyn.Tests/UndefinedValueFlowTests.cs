using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>不定の値の受け渡し (HL0391)、リソースの配列の型変換 (HL0381)、構造体の修飾子 (HL0358)、名前空間の宣言 (HL0392)、out の多重定義 (HL0378) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class UndefinedValueFlowTests
{
    private static void Check(string code, string id, bool dxc, bool fxc)
    {
        foreach ((bool isFxc, bool expected) in new[] { (false, dxc), (true, fxc) })
        {
            Assert.Equal(expected, HlslFileAnalysis.Count(code, "cs", fxc: isFxc, id) > 0);

            if (!expected)
            {
                Assert.DoesNotContain(HlslFileAnalysis.Analyze(code, "cs", fxc: isFxc), d => d.Severity == DiagnosticSeverity.Error);
            }
        }
    }

    [Theory]
    [InlineData("uint s = s + id.x; o[0] = s;", true, true)]
    [InlineData("uint s = Add(s, id.x); o[0] = s;", true, true)]
    [InlineData("uint s; o[0] = s ^ 1;", true, true)]
    [InlineData("uint s; o[0] = ~s;", true, true)]
    [InlineData("uint s; s++; o[0] = s;", true, true)]
    [InlineData("uint s; s -= k; uint t = s; o[0] = t;", true, true)]
    [InlineData("int s; o[0] = s + k;", true, true)]
    [InlineData("uint s; o[0] = s * k;", false, true)]
    [InlineData("uint s; o[0] = s % k;", false, true)]
    [InlineData("uint s; o[0] = s & 3;", false, true)]
    [InlineData("uint s; o[0] = s & 0;", false, false)]
    [InlineData("uint s; o[0] = 0 << s;", false, false)]
    [InlineData("uint s; o[0] = s ^ s;", false, false)]
    [InlineData("uint s; o[0] = (s + k) * k;", false, true)]
    [InlineData("uint s; uint t = s + k; f[0] = t;", false, true)]
    [InlineData("uint s; uint t = 1; if (id.x > 2) t = s + k; o[0] = t;", false, true)]
    [InlineData("uint s; uint t = s + k; if (id.x > 2) o[0] = t;", true, true)]
    [InlineData("uint s; uint t = s + k; if (t > 3) o[0] = t;", false, true)]
    [InlineData("uint s; uint t = s; if (t > 3) o[0] = s;", false, true)]
    [InlineData("uint s; o[0] += s;", true, true)]
    [InlineData("uint s; uint t = k; t += s; o[0] = t;", true, true)]
    [InlineData("uint s; uint t = 0; t *= s; o[0] = t;", false, false)]
    [InlineData("float4 s; float4 r = s; float4 q = r; f[0] = q;", true, true)]
    [InlineData("float4 r = 1; float4 s; r = s; f[0] = r; f[1] = r;", true, true)]
    [InlineData("float4 r = 1; float4 s; r = s; r = c; f[0] = r;", false, false)]
    [InlineData("float4 s; f[0].x = s.x;", true, true)]
    [InlineData("float4 s; f[0] = -s;", false, true)]
    [InlineData("float s; f[0] = float4(uint(s), 0, 0, 0);", false, true)]
    [InlineData("float4 s = s;", false, false)]
    public void 不定の値が出力されるかを判定する(string statements, bool dxc, bool fxc)
        => Check($$"""
            RWStructuredBuffer<uint> o;
            RWStructuredBuffer<float4> f;
            cbuffer C { uint k; float4 c; };
            uint Add(uint a, uint b) { return a + b; }
            [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) { {{statements}} }
            """, "HL0391", dxc, fxc);

    [Theory]
    [InlineData("Texture2D t[2];", "r = (float4)t;", true)]
    [InlineData("SamplerState t[2];", "int z = (int)t;", true)]
    [InlineData("Texture2D t[2];", "Texture2D z[2] = (Texture2D[2])0;", true)]
    [InlineData("Texture2D t[2];", "Texture2D z[2] = (Texture2D[2])t;", false)]
    [InlineData("Texture2D t[2];", "Texture2D z = (Texture2D)t;", false)]
    [InlineData("Texture2D t; struct S { Texture2D a; float b; };", "S s = (S)t;", true)]
    [InlineData("Texture2D t; struct S { Texture2D a; };", "S s = (S)t;", false)]
    public void リソースの配列の型変換を検査する(string declarations, string statements, bool rejected)
        => Check($$"""
            {{declarations}}
            RWStructuredBuffer<float4> o;
            [numthreads(1, 1, 1)] void main() { float4 r = 0; {{statements}} o[0] = r; }
            """, "HL0381", rejected, rejected);

    [Theory]
    [InlineData("static struct P { float a; };", "HL0358", false, true)]
    [InlineData("static struct P { float a; } p;", "HL0358", false, false)]
    [InlineData("inline struct P { float a; };", "HL0358", true, true)]
    [InlineData("point struct P { float a; } p;", "HL0358", true, true)]
    [InlineData("linear struct P { float a; } p;", "HL0358", true, false)]
    [InlineData("row_major struct P { float a; } p;", "HL0358", true, true)]
    [InlineData("struct static P { float a; };", "CF0001", true, true)]
    [InlineData("float4 Shade() : SV_Target8 { return 0; }", "HL0369", true, false)]
    [InlineData("struct Q { float4 a : SV_Target8; };", "HL0369", true, false)]
    [InlineData("float4 Shade() : SV_Target7 { return 0; }", "HL0369", false, false)]
    [InlineData("namespace n { float g(float a); float g(float a = 1) { return a; } }", "HL0392", false, true)]
    [InlineData("namespace n { float g(float a = 1); } namespace n { float g(float a = 1) { return a; } }", "HL0392", true, true)]
    [InlineData("namespace n { float g(float a); float2 g(float a) { return a; } }", "HL0392", true, true)]
    [InlineData("namespace n { float g(float a); } namespace m { float2 g(float a) { return a; } }", "HL0392", false, false)]
    [InlineData("struct S { float g(float a); }; float2 S::g(float a) { return a; }", "HL0392", true, true)]
    [InlineData("struct S { float g(float a); }; float S::g(float a = 1) { return a; }", "HL0392", false, true)]
    [InlineData("struct S { float g(float a = 1); }; float S::g(float a) { return a; }", "HL0392", false, false)]
    public void 宣言を検査する(string declarations, string id, bool dxc, bool fxc)
        => Check($$"""
            {{declarations}}
            [numthreads(1, 1, 1)] void main() { }
            """, id, dxc, fxc);

    [Theory]
    [InlineData("uint", "g(1u);", false, true)]
    [InlineData("int", "g((1));", false, true)]
    [InlineData("float", "g(-1.0);", false, false)]
    [InlineData("float", "const float k = id.x; g(k);", false, false)]
    [InlineData("float", "static const float k = 1; g(k);", false, false)]
    [InlineData("float", "float k = 1; g(k);", true, true)]
    public void outの有無だけが違う多重定義を検査する(string type, string statements, bool dxc, bool fxc)
        => Check($$"""
            void g({{type}} u) { }
            void g(out {{type}} u) { u = 1; }
            [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) { {{statements}} }
            """, "HL0378", dxc, fxc);
}
