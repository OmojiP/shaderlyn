namespace Shaderlyn.Tests;

/// <summary>switch・break・continue の書き方 (HL0409)、名前の使い方 (HL0410) と、それらに関係する規則の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 (<c>/Gec</c>) の結果。</remarks>
public sealed class SwitchAndNameUseTests
{
    private const string Globals = """
        struct V { float3 pos; }; struct Mat { float4 color; }; typedef float4 TT;
        cbuffer C { uint count; float4 tint; float4x4 mvp; float arr[4]; };
        Texture2D<float4> tex; RWStructuredBuffer<float4> dst; RWStructuredBuffer<uint> du; RWTexture2D<float4> img; StructuredBuffer<Mat> mats; groupshared uint gs[4];
        static const uint2 KU = uint2(1, 2); static const uint SK = 2; static const float FK = 2; const uint CG;
        float sq(float x) { return x; }

        """;

    [Theory]
    [InlineData("break;", 1, 1)]
    [InlineData("if (id.x) continue;", 1, 1)]
    [InlineData("switch (id.x) { case 0: continue; }", 1, 1)]
    [InlineData("if (0) { break; }", 1, 0)]
    [InlineData("return; break;", 1, 0)]
    [InlineData("while (id.x) { break; }", 0, 0)]
    [InlineData("for (int i = 0; i < 4; i++) { if (id.x) continue; switch (id.x) { case 0: break; } }", 0, 0)]
    [InlineData("while (id.x) { switch (id.x) { default: continue; } }", 0, 1)]
    [InlineData("for (int i = 0; i < 4; i++) { switch (id.x) { case 0: if (0) continue; break; } }", 0, 0)]
    public void break_と_continue_の場所を検査する(string body, int dxc, int fxc) => AssertReports(body, dxc, fxc, "HL0409");

    [Theory]
    [InlineData("case SK: break;", 0, 0)]
    [InlineData("case 1 + 1: break;", 0, 0)]
    [InlineData("case max(1, 2): break;", 0, 0)]
    [InlineData("case -1: break;", 0, 0)]
    [InlineData("case FK: break;", 1, 0)]
    [InlineData("case 1.0: break;", 1, 0)]
    [InlineData("case KU.x: break;", 1, 0)]
    [InlineData("case CG: break;", 1, 1)]
    [InlineData("case count: break;", 1, 1)]
    [InlineData("case sq(1): break;", 1, 1)]
    [InlineData("case (1 > 0 ? 2 : 3): break;", 0, 1)]
    [InlineData("case asuint(1.0): break;", 0, 1)]
    [InlineData("case 0: case 0: break;", 1, 1)]
    [InlineData("case SK: break; case 2: break;", 1, 1)]
    [InlineData("case true: break; case 1: break;", 1, 1)]
    [InlineData("case -1: break; case 0xffffffff: break;", 1, 1)]
    [InlineData("default: break; default: break;", 1, 1)]
    [InlineData("case 0: default: break;", 0, 0)]
    public void case_の値を検査する(string cases, int dxc, int fxc) => AssertReports($"switch (id.x) {{ {cases} }}", dxc, fxc, "HL0409");

    [Theory]
    [InlineData("", 0, 1)]
    [InlineData("case 0:", 1, 1)]
    [InlineData(";case 0: break;", 0, 1)]
    [InlineData("case 0: break; { case 1: break; }", 0, 1)]
    [InlineData("case 0: dst[0] = 1; case 1: break;", 0, 1)]
    [InlineData("case 0: if (id.y) return; case 1: break;", 0, 1)]
    [InlineData("case 0: if (count) break; else break; case 1: break;", 0, 0)]
    [InlineData("case 0: { dst[0] = 1; break; } case 1: break;", 0, 0)]
    [InlineData("case 0: if (1) break; case 1: break;", 0, 0)]
    [InlineData("case 0: int r = 1; break; case 1: break;", 1, 0)]
    [InlineData("case 0: { int r = 1; break; } case 1: break;", 0, 0)]
    [InlineData("case 0: static const int r = 1; break; case 1: break;", 0, 0)]
    [InlineData("case 0: int r; break; case 1: break;", 0, 0)]
    [InlineData("case 0: break; default: float4 r = 1; break;", 0, 0)]
    public void switch_の本体を検査する(string cases, int dxc, int fxc) => AssertReports($"switch (id.x) {{ {cases} }}", dxc, fxc, "HL0409");

    [Fact]
    public void エントリポイントから到達しない関数の本体は_DXC_だけが検査する()
    {
        const string Main = "[numthreads(1, 1, 1)] void main() { }";

        AssertCount("void u(uint a) { switch (a) { default: break; default: break; } }" + Main, 1, 0, "HL0409");
        AssertCount("void u(uint a) { switch (a) { case 0: a++; case 1: break; } }" + Main, 0, 0, "HL0409");
    }

    [Fact]
    public void 構成によって片方だけが残る_case_は重複として報告しない()
        => AssertReports("switch (id.x) {\n#ifdef A\ncase 0: break;\n#else\ncase 0: break;\n#endif\n}", 0, 0, "HL0409");

    [Theory]
    [InlineData("float r = 1; r();", 1, 1)]
    [InlineData("dst[0] = tint();", 1, 1)]
    [InlineData("float sq = 1; sq(1);", 1, 1)]
    [InlineData("dst[0] = sq(1);", 0, 0)]
    [InlineData("dst[0] = sq + 1;", 1, 1)]
    [InlineData("dst[0] = sq == 1;", 1, 1)]
    [InlineData("dst[0] = max(sq, 1);", 1, 1)]
    [InlineData("if (sq) { }", 1, 1)]
    [InlineData("sq = 1;", 1, 1)]
    [InlineData("sq;", 0, 1)]
    [InlineData("dst[0] = V;", 1, 1)]
    [InlineData("dst[0] = Mat.color;", 1, 1)]
    [InlineData("dst[0] = float4;", 1, 1)]
    [InlineData("dst[0] = TT;", 1, 1)]
    [InlineData("dst[0] = Texture2D;", 1, 1)]
    [InlineData("dst[0] = C.tint;", 1, 1)]
    [InlineData("dst[C] = 1;", 1, 1)]
    [InlineData("dst[0] = TT(1, 2, 3, 4);", 0, 0)]
    [InlineData("dst[0] = (TT)1;", 0, 0)]
    [InlineData("float V = 1; dst[0] = V;", 0, 0)]
    [InlineData("ByteAddressBuffer raw = ResourceDescriptorHeap[0]; dst[0] = raw.Load<float4>(0) + raw.Load<Mat>(0).color;", 0, 0)]
    [InlineData("dst[0] = sizeof(Mat[2]);", 0, 0)]
    public void 名前の使い方を検査する(string body, int dxc, int fxc) => AssertReports(body, dxc, fxc, "HL0410");

    [Theory]
    [InlineData("dst[0] = id.x ? tex : tint;", 1, 1)]
    [InlineData("dst[0] = id.x ? 1 : tex;", 1, 1)]
    [InlineData("dst[0] = id.x ? tint : 1;", 0, 0)]
    public void 条件演算子の一方だけがリソースの式を報告する(string body, int dxc, int fxc) => AssertReports(body, dxc, fxc, "HL0381");

    [Theory]
    [InlineData("float a[asuint(3)];", 0, 1)]
    [InlineData("float a[countbits(3)];", 1, 1)]
    [InlineData("float a[max(1, 2)];", 0, 0)]
    public void 配列の大きさに使用した組み込み関数を検査する(string body, int dxc, int fxc) => AssertReports(body, dxc, fxc, "HL0382");

    [Theory]
    [InlineData("clip(-1);", 1, 1)]
    [InlineData("clip(1);", 0, 0)]
    [InlineData("clip(float2(1, 1));", 0, 0)]
    [InlineData("clip(float2(1, -1));", 1, 1)]
    [InlineData("float k = 1; clip(k);", 0, 0)]
    [InlineData("clip(id.x);", 1, 0)]
    public void 必ず_0_以上になる_clip_は報告しない(string body, int dxc, int fxc) => AssertReports(body, dxc, fxc, "HL0356");

    [Theory]
    [InlineData("InterlockedAdd(count, 1);", 0, 1)]
    [InlineData("InterlockedAdd(gs[0], 1);", 0, 0)]
    [InlineData("InterlockedAdd(du[0], 1);", 0, 0)]
    public void Interlocked_の対象の定数バッファの変数を報告する(string body, int dxc, int fxc) => AssertReports(body, dxc, fxc, "HL0401");

    [Theory]
    [InlineData("struct S { float4 a; }; Texture2D<S> t;", 1, 0)]
    [InlineData("struct S { float4 a; float b; }; Texture2D<S> t;", 1, 1)]
    [InlineData("struct S { int a; float b; }; Texture2D<S> t;", 1, 1)]
    public void FXC_が受け付けない構造体の要素を報告する(string declarations, int dxc, int fxc)
        => AssertCount($"{declarations} [numthreads(1, 1, 1)] void main() {{ }}", dxc, fxc, "HL0367");

    [Theory]
    [InlineData("struct Q : I { float f() { return 1; } };", 0, 0)]
    [InlineData("struct Q : I { };", 0, 1)]
    [InlineData("struct Q : I { float f(int a) { return 1; } };", 0, 1)]
    [InlineData("struct Q : I { int f() { return 1; } };", 1, 1)]
    [InlineData("struct B { float f() { return 1; } }; struct Q : B, I { };", 0, 0)]
    public void インターフェイスのメソッドの実装を検査する(string declarations, int dxc, int fxc)
        => AssertCount($"interface I {{ float f(); }}; {declarations} [numthreads(1, 1, 1)] void main() {{ }}", dxc, fxc, "HL0384");

    [Theory]
    [InlineData("struct A { int q; }; int f() { return q; }", 1)]
    [InlineData("struct A { int q; }; struct B { int z() { return q; } };", 1)]
    [InlineData("struct A { int w() { return 1; } }; int f() { return w(); }", 1)]
    [InlineData("struct A { static const int q = 1; }; int f() { return q; }", 1)]
    [InlineData("struct { int q; } g; int f() { return q; }", 1)]
    [InlineData("struct A { int q; int z(); }; struct B { int r; }; int A::z() { return r; }", 1)]
    [InlineData("struct A { int q; }; struct M : A { int r; }; struct B : M { int z() { return q + r; } };", 0)]
    [InlineData("struct A { int z() { return q + w(); } int q; int w() { return 1; } };", 0)]
    [InlineData("struct A { int q; int z(); }; int A::z() { return q; }", 0)]
    [InlineData("struct A { int q; }; int f() { A q = (A)0; return q.q; }", 0)]
    [InlineData("struct A { int q; }; static int q; int f() { return q; }", 0)]
    [InlineData("struct A { int q; }; cbuffer C { int q; }; int f() { return q; }", 0)]
    public void 構造体のメンバーの名前を_その構造体の外で参照できない(string declarations, int count)
        => AssertCount($"{declarations} [numthreads(1, 1, 1)] void main() {{ }}", count, count, "CF0310");

    private static void AssertReports(string body, int dxc, int fxc, string id)
        => AssertCount($"{Globals}[numthreads(8, 8, 1)] void main(uint3 id : SV_DispatchThreadID)\n{{\n{body}\n}}\n", dxc, fxc, id);

    private static void AssertCount(string code, int dxc, int fxc, string id)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "cs", fxc: false, id));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "cs", fxc: true, id));
    }
}
