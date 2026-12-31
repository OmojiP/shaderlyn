using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>配列の値と添字 (HL0507)、配列と構造体が関わる型変換 (HL0503・CF0410・CF0401) の検証。</summary>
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
    [InlineData("struct T { float2 a; float b; }; T t = { l, l, l };", false)]
    [InlineData("struct T { float2 a; float b; }; T t = { l, l };", true)]
    [InlineData("struct S2 { float3 a; }; S2 t = { l, l, l };", false)]
    [InlineData("{ struct S2 { float3 a; }; } S2 t = { l, l };", false)]
    public void 関数の中で宣言した構造体のメンバーを数える(string statement, bool reported)
    {
        Assert.Equal(reported, Analyze(statement, fxc: false).Any(d => d.Id == "CF0412"));
        Assert.Equal(reported, Analyze(statement, fxc: true).Any(d => d.Id == "CF0412"));
    }

    [Theory]
    [InlineData("float2 a; struct { float b; } s;", "l, l, l", false)]
    [InlineData("float2 a; struct { float b; } s;", "l, l", true)]
    [InlineData("float a; struct V { float2 b; } s[2];", "l, l, l, l, l", false)]
    [InlineData("float a; struct V { float2 b; } s[2];", "l, l, l", true)]
    public void 構造体の中で宣言した構造体のメンバーも数える(string members, string values, bool reported)
    {
        string source = "struct T { " + members + " };\nRWBuffer<float> o;\n[numthreads(1, 1, 1)] void main(uint l : SV_GroupIndex) { T t = { " + values + " }; o[0] = t.a.x; }\n";

        Assert.Equal(reported, HlslFileAnalysis.Analyze(source, "cs", false).Any(d => d.Id == "CF0412"));
        Assert.Equal(reported, HlslFileAnalysis.Analyze(source, "cs", true).Any(d => d.Id == "CF0412"));
    }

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
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == "HL0507");
        Assert.Single(Analyze(statement, fxc: true), d => d.Id == "HL0507");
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
    [InlineData("arr++;", "HL0507")]
    [InlineData("a2 = arr;", "HL0507")]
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
        Assert.Equal(expected, diagnostics.Count(d => d.Id == "HL0507"));
        Assert.Equal(expected, diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error));
    }

    /// <summary>typedef で名前を付けた配列を、元の配列として扱う。</summary>
    [Theory]
    [InlineData("A2 a = { 1, 2 }; o[0] = a[1];", null)]
    [InlineData("B a; a[2][1] = 1; o[0] = a[2][1];", null)]
    [InlineData("A2 a[3]; a[2][1] = 1; o[0] = a[2][1];", null)]
    [InlineData("C a = 1; o[0] = a;", null)]
    [InlineData("A2 a = (A2)0; o[0] = a[1];", null)]
    [InlineData("o[0] = fa()[1];", null)]
    [InlineData("o[0] = fa();", "HL0507")]
    [InlineData("A2 a = 0;", "HL0507")]
    [InlineData("A2 a = { 1, 2 }; o[0] = a.x;", "HL0507")]
    [InlineData("A2 a = { 1, 2 }; o[0] = a + 1;", "HL0507")]
    [InlineData("A2 a = { 1 };", "CF0412")]
    [InlineData("A2 a = { 1, 2 }; ta3(a);", "CF0405")]
    [InlineData("float x = 1; A2 a = (A2)float1x1(x); A3 c = (A3)a;", "HL0503")]
    public void typedefの配列を配列として扱う(string statement, string? id)
    {
        string code = "typedef float A2[2], A3[3], C; typedef A2 B[3]; RWBuffer<float> o; A2 fa() { A2 a = { 1, 2 }; return a; } void ta3(A3 a) { }\n[numthreads(1, 1, 1)] void main() { " + statement + " }\n";

        foreach (bool fxc in new[] { false, true })
        {
            string[] errors = [.. HlslFileAnalysis.Analyze(code, "cs", fxc).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id)];
            Assert.Equal(id is null ? [] : [id], errors);
        }
    }

    /// <summary>異なる長さで再定義した typedef は、再定義だけを報告し、長さを特定しない。</summary>
    [Fact]
    public void 異なる内容で再定義したtypedefの長さは特定しない()
    {
        string code = "typedef float A[2]; typedef float A[3]; RWBuffer<float> o; [numthreads(1, 1, 1)] void main() { A a; a[2] = 1; o[0] = a[2]; }";
        Assert.Equal(["CF0314"], HlslFileAnalysis.Analyze(code, "cs", fxc: false).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id));
    }

    /// <summary>中身の並びが一致する配列は、形が違っても仮引数へ渡せる。</summary>
    [Theory]
    [InlineData("takeArr(sa);", true, true)]
    [InlineData("take4(v2);", true, true)]
    [InlineData("take4(m22);", true, true)]
    [InlineData("takeV2(a4);", true, true)]
    [InlineData("takeArr(i2);", false, false)]
    [InlineData("takeArr(v2);", false, false)]
    // 構造体と配列の間の変換は、HLSL 2021 の DXC だけが受け付けない。
    [InlineData("takeArr(s2);", false, true)]
    public void 中身の並びが一致する配列を仮引数に渡せる(string statement, bool dxc, bool fxc)
    {
        string functions = "void take4(float x[4]) { } void takeV2(float2 x[2]) { }\n";
        Assert.Equal(dxc ? 0 : 1, HlslFileAnalysis.Count(functions + Head + statement + "\n}\n", "cs", fxc: false, "CF0405"));
        Assert.Equal(fxc ? 0 : 1, HlslFileAnalysis.Count(functions + Head + statement + "\n}\n", "cs", fxc: true, "CF0405"));
    }

    /// <summary>成分を減らす、行列から配列や構造体への型変換は、FXC だけが誤りにする。</summary>
    [Theory]
    [InlineData("a3 = (float[3])mat;")]
    [InlineData("s2 = (S2)mat;")]
    public void 行列の成分を減らす型変換はFXCだけが誤りにする(string statement)
    {
        Assert.DoesNotContain(Analyze(statement, fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Single(Analyze(statement, fxc: true), d => d.Id == "HL0503");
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
    [InlineData("s2 = (S2)s;", "HL0503")]
    [InlineData("v3 = (float3)s2;", "HL0503")]
    [InlineData("a3 = (float[3])arr;", "HL0503")]
    [InlineData("v3 = (float3)arr;", "HL0503")]
    [InlineData("l = s ? 1 : 0;", "CF0406")]
    public void 構造体と配列の変換の誤りを報告する(string statement, string id)
    {
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == id);
        Assert.Single(Analyze(statement, fxc: true), d => d.Id == id);
    }
}
