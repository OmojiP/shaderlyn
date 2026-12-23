using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>配列の値と添字 (HL0371)、配列と構造体が関わる型変換 (HL0363・CF0410・CF0401) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class ArrayValueTests
{
    private const string Head = """
        struct S { float a; }; struct S2 { float a, b; }; struct SB { float x, y; }; struct SI { int a, b; };
        struct Nested { struct { int x, y; } p; struct { int x, y; } q; }; struct D : S2 { float c; }; struct A2 { float v[2]; }; typedef float F2[2];
        RWBuffer<float> o; Texture2D<float4> ta[2]; cbuffer C { float carr[2]; }
        void takeS2(S2 s) { } void outS2(out S2 s) { s = (S2)0; } void take(float x) { } void takeArr(float x[2]) { }
        float ov(S2 s) { return s.a; } float ov(SI s) { return s.a; } float ov(D s, int i = 0) { return s.c; }
        [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) {
        float l = id.x; float2 v = l; float3 v3 = l; float arr[2] = { l, l }; float a3[3] = { l, l, l }; float a4[4] = { l, l, l, l };
        float m22[2][2] = { l, l, l, l }; float2 v2[2] = { v, v }; int i2[2] = { 1, 2 }; F2 f2 = { 1, 2 }; float4x4 mat = l;
        S s = (S)0; S2 s2 = (S2)0; SB sb = (SB)0; SI si = (SI)0; D d = (D)0; A2 a2 = (A2)0; S sa[2] = { s, s };

        """;

    private static ImmutableArray<Diagnostic> Analyze(string statement, bool fxc)
        => HlslFileAnalysis.Analyze(
            Head + statement + "\no[0] = l + v.x + v3.x + arr[1] + a3[0] + a4[0] + m22[0][0] + v2[0].x + i2[0] + f2[0] + mat._11 + s.a + s2.a + sb.x + si.a + d.c + a2.v[0] + sa[0].a;\n}\n",
            "cs",
            fxc);

    [Theory]
    [InlineData("arr = a3;")]
    [InlineData("arr = i2;")]
    [InlineData("arr = m22;")]
    [InlineData("v = arr;")]
    [InlineData("arr = v;")]
    [InlineData("v2[0] = arr;")]
    [InlineData("float q = m22[0];")]
    [InlineData("arr = -arr;")]
    [InlineData("l = arr + 1;")]
    [InlineData("arr += 1;")]
    [InlineData("l = l > 0 ? arr : 1;")]
    [InlineData("l = length(arr);")]
    [InlineData("take(arr);")]
    [InlineData("l = v2.x;")]
    [InlineData("l = sa.a;")]
    [InlineData("l = v[0][0];")]
    [InlineData("l = l[0];")]
    [InlineData("l = mat[0][0][0];")]
    [InlineData("l = o[0][0];")]
    [InlineData("l = s[0];")]
    public void 配列と添字の誤りを報告する(string statement)
    {
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == "HL0371");
        Assert.Single(Analyze(statement, fxc: true), d => d.Id == "HL0371");
    }

    [Theory]
    [InlineData("arr = carr;")]
    [InlineData("arr = m22[0];")]
    [InlineData("a4 = m22;")]
    [InlineData("a4 = v2;")]
    [InlineData("arr = f2;")]
    [InlineData("f2 = arr;")]
    [InlineData("arr = sa;")]
    [InlineData("arr = a2.v;")]
    [InlineData("arr = (float[2])0;")]
    [InlineData("arr = (float[2])v;")]
    [InlineData("v = (float2)arr;")]
    [InlineData("float w[4] = { arr, arr };")]
    [InlineData("float w[] = carr;")]
    [InlineData("takeArr(m22[1]);")]
    [InlineData("l = ta[1].Load(0).x;")]
    [InlineData("l = v.xy[0] + mat[0][1] + v2[0][1] + m22[1][1];")]
    [InlineData("l = ov(s2) + ov(si) + ov(d);")]
    [InlineData("int4 n = (int4)(Nested)(int4)1; l = n.x;")]
    [InlineData("s2 = (S2)si;")]
    [InlineData("s2 = (S2)l;")]
    [InlineData("s2 = (S2)a3;")]
    public void 正しい使い方は報告しない(string statement)
    {
        Assert.DoesNotContain(Analyze(statement, fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(Analyze(statement, fxc: true), d => d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>FXC は、配列の増減と、中身の並びが一致する配列と構造体の間の代入を受け付ける。</summary>
    [Theory]
    [InlineData("arr++;", "HL0371")]
    [InlineData("a2 = arr;", "HL0371")]
    [InlineData("s2 = sb;", "CF0410")]
    [InlineData("takeS2(sb);", "CF0401")]
    public void DXCだけが誤りにする(string statement, string id)
    {
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == id);
        Assert.DoesNotContain(Analyze(statement, fxc: true), d => d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>配列を返す関数は、DXC だけが受け付ける。</summary>
    [Theory]
    [InlineData("float a[2] = ret(); o[0] = a[0];", 0)]
    [InlineData("o[0] = ret()[1];", 0)]
    [InlineData("float a[3]; a = ret(); o[0] = a[0];", 1)]
    [InlineData("o[0] = ret();", 1)]
    public void 配列を返す関数の値を配列として扱う(string statement, int expected)
    {
        string code = "RWBuffer<float> o;\nfloat ret()[2] { float r[2] = { 1, 2 }; return r; }\n[numthreads(1, 1, 1)] void main() { " + statement + " }\n";
        ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze(code, "cs", fxc: false);
        Assert.Equal(expected, diagnostics.Count(d => d.Id == "HL0371"));
        Assert.Equal(expected, diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error));
    }

    /// <summary>派生した構造体の値を、基底の構造体に代入できるのは DXC だけである。</summary>
    [Fact]
    public void 派生した構造体の代入はFXCだけが誤りにする()
    {
        Assert.DoesNotContain(Analyze("s2 = d;", fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Single(Analyze("s2 = d;", fxc: true), d => d.Id == "CF0410");
    }

    [Theory]
    [InlineData("s2 = si;", "CF0410")]
    [InlineData("s = l;", "CF0410")]
    [InlineData("l = s;", "CF0410")]
    [InlineData("takeS2(si);", "CF0401")]
    [InlineData("outS2(si);", "CF0401")]
    [InlineData("l = ov(s);", "CF0401")]
    [InlineData("l = ov(l);", "CF0401")]
    [InlineData("takeArr(v);", "CF0405")]
    [InlineData("s2 = (S2)s;", "HL0363")]
    [InlineData("v3 = (float3)s2;", "HL0363")]
    [InlineData("a3 = (float[3])arr;", "HL0363")]
    [InlineData("v3 = (float3)arr;", "HL0363")]
    [InlineData("l = s ? 1 : 0;", "CF0406")]
    public void 構造体と配列の変換の誤りを報告する(string statement, string id)
    {
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == id);
        Assert.Single(Analyze(statement, fxc: true), d => d.Id == id);
    }
}
