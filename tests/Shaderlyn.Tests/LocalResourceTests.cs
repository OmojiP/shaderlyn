namespace Shaderlyn.Tests;

/// <summary>1 つに決まらないリソースの使用 (HL0373) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class LocalResourceTests
{
    private const string Head = """
        Texture2D<float4> A, B;
        Texture2D<float4> Arr[4];
        Texture2D<float4> Arr2[4];
        SamplerState S, S2;
        RWBuffer<float> O;
        RWStructuredBuffer<float> U1, U2;
        Buffer<float> P1, P2;
        ByteAddressBuffer R1, R2;
        uint cb; bool cbb;
        static uint sg = 1;
        static const uint sc = 1;
        static Texture2D<float4> ST;
        static Texture2D<float4> SI = A;
        static Texture2D<float4> SA[] = { A, B };
        RWTexture2D<float4> W1, W2;
        struct H { Texture2D<float4> t;
        float k; };
        cbuffer CB { float cc; }
        void two(bool c, out float r) { Texture2D<float4> t = c ? A : B; r = t.Load(int3(0,0,0)).x; }
        float unusedArg(Texture2D<float4> t) { return 1; }
        Texture2D<float4> early(uint c) { if (c == 1) return A; if (c == 2) return B; return Arr[0]; }
        Texture2D<float4> last(uint c) { Texture2D<float4> r = A; if (c == 1) r = B; r = A; return r; }
        float cond(Texture2D<float4> t, bool c) { if (c) return t.Load(int3(0,0,0)).x; return 0; }
        void swap(inout Texture2D<float4> a, inout Texture2D<float4> b) { Texture2D<float4> t = a; a = b; b = t; }
        struct H2 { float k; };
        float use(Texture2D<float4> t) { return t.Load(int3(0,0,0)).x; }
        Texture2D<float4> pick(bool c) { if (c) return A; return B; }
        Texture2D<float4> same(bool c) { if (c) return A; return A; }
        float byflag(bool c) { Texture2D<float4> t = A; if (c) t = B; return use(t); }
        void setA(out Texture2D<float4> t) { t = A; }
        void maybe(inout Texture2D<float4> t, bool c) { if (c) t = B; }
        [numthreads(4,4,1)] void main(uint3 id : SV_DispatchThreadID) { Texture2D<float4> t;

        """;

    private static int Count(string statement, bool fxc) => HlslFileAnalysis.Count(Head + statement + "\n}\n", "cs", fxc, "HL0373");

    [Theory]
    [InlineData("t = A; if (cb > 2) t = B; O[0] = use(t);")]
    [InlineData("if (cb > 2) t = A; else t = B; O[0] = use(t);")]
    [InlineData("t = A; if (cb > 2) t = B; float x = use(t); O[0] = x * 2 + 1;")]
    [InlineData("O[0] = use(id.x > 2 ? A : B);")]
    [InlineData("O[0] = (id.x > 2 ? A : B).Load(int3(0,0,0)).x;")]
    [InlineData("t = pick(cb > 2); O[0] = use(t);")]
    [InlineData("O[0] = byflag(cbb);")]
    [InlineData("t = A; maybe(t, cbb); O[0] = use(t);")]
    [InlineData("t = A; for (uint i = 0; i < cb; i++) { O[i] = use(t); t = B; }")]
    [InlineData("t = A; while (cb > 2) { t = B; break; } O[0] = use(t);")]
    [InlineData("Texture2D<float4> la[2] = { A, B }; O[0] = use(la[cb]);")]
    [InlineData("H h; h.t = A; h.k = 1; if (cb > 2) h.t = B; O[0] = use(h.t);")]
    [InlineData("ST = A; if (cb > 2) ST = B; O[0] = use(ST);")]
    [InlineData("SamplerState s = cb > 2 ? S : S2; O[0] = A.SampleLevel(s, 0, 0).x;")]
    [InlineData("RWStructuredBuffer<float> u = U1; if (cb > 2) u = U2; u[0] = 1;")]
    [InlineData("Buffer<float> p = cbb ? P1 : P2; O[0] = p[0] + p[1];")]
    [InlineData("t = A; if (cb > 2) t = B; uint wd, ht; t.GetDimensions(wd, ht); O[0] = wd;")]
    [InlineData("t = A; switch (cb) { case 0: t = B; break; default: break; } O[0] = use(t);")]
    [InlineData("t = early(cb); O[0] = use(t);")]
    public void 実行時の条件で選んだリソースの使用を報告する(string statement)
    {
        Assert.NotEqual(0, Count(statement, fxc: false));
        Assert.NotEqual(0, Count(statement, fxc: true));
    }

    [Theory]
    [InlineData("t = A; if (id.x > 2) t = B; use(t);")]
    [InlineData("t = A; if (id.x > 2) t = B; t = A; O[0] = use(t);")]
    [InlineData("t = A; if (id.x > 2) { t = B; O[0] = use(t); } else { O[1] = use(t); }")]
    [InlineData("t = A; if (true) t = B; O[0] = use(t);")]
    [InlineData("t = A; if (sc > 2) t = B; O[0] = use(t);")]
    [InlineData("t = A; uint k = 3; if (k > 2) t = B; O[0] = use(t);")]
    [InlineData("O[0] = byflag(false) + byflag(true);")]
    [InlineData("t = A; [unroll] for (uint i = 0; i < 2; i++) { O[i] = use(t); t = B; }")]
    [InlineData("Texture2D<float4> la[2] = { A, B }; O[0] = use(la[0]);")]
    [InlineData("t = A; if (cb > 2 && false) t = B; O[0] = use(t);")]
    [InlineData("t = A; if (cb * 0 > 2) t = B; O[0] = use(t);")]
    [InlineData("t = A; if (id.x < 0) t = B; O[0] = use(t);")]
    [InlineData("t = cb > 4294967295u ? A : B; O[0] = use(t);")]
    [InlineData("t = A; if (cb > 2) t = B; float x = use(t); if (false) O[0] = x;")]
    [InlineData("t = A; if (cb > 2) t = B; float x = use(t); x = 1; O[0] = x;")]
    [InlineData("if (cb > 2) return; t = A; O[0] = use(t);")]
    [InlineData("O[0] = use(A) + use(B);")]
    [InlineData("t = early(1); O[0] = use(t);")]
    public void リソースが1つに決まる使用は報告しない(string statement)
    {
        Assert.Equal(0, Count(statement, fxc: false));
        Assert.Equal(0, Count(statement, fxc: true));
    }

    [Theory]
    [InlineData("O[0] = use(t);", true, true)]
    [InlineData("O[0] = use(ST);", true, true)]
    [InlineData("H h; h.k = 1; O[0] = use(h.t);", true, true)]
    [InlineData("Texture2D<float4> la[2]; la[0] = A; O[0] = use(la[1]);", true, true)]
    [InlineData("SamplerState s; O[0] = A.SampleLevel(s, 0, 0).x;", true, true)]
    [InlineData("if (cb > 2) t = A; O[0] = use(t);", true, false)]
    [InlineData("switch (cb) { case 1: t = A; break; } O[0] = use(t);", true, false)]
    [InlineData("use(t);", false, false)]
    [InlineData("O[0] = use(SI) + use(SA[1]);", false, false)]
    [InlineData("O[0] = cond(t, false);", false, false)]
    [InlineData("setA(t); O[0] = use(t);", false, false)]
    [InlineData("H h; h.t = A; O[0] = use(h.t);", false, false)]
    [InlineData("switch (cb) { case 1: t = A; break; default: return; } O[0] = use(t);", false, false)]
    public void リソースを代入していない変数の使用を報告する(string statement, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, Count(statement, fxc: false) > 0);
        Assert.Equal(fxc, Count(statement, fxc: true) > 0);
    }

    [Theory]
    [InlineData("A = B; O[0] = 1;", true)]
    [InlineData("S = S2; O[0] = 1;", true)]
    [InlineData("if (cb > 2) A = B; O[0] = use(A);", true)]
    [InlineData("A = A; O[0] = use(A);", false)]
    [InlineData("if (false) A = B; O[0] = 1;", false)]
    [InlineData("ST = B; O[0] = use(ST);", false)]
    public void グローバルなリソースへの代入をDXCでも報告する(string statement, bool reported)
        => Assert.Equal(reported ? 1 : 0, HlslFileAnalysis.Count(Head + statement + "\n}\n", "cs", fxc: false, "HL0365"));

    [Fact]
    public void メンバー関数がフィールドへ代入する場合は報告しない()
    {
        const string code = """
            Texture2D<float4> A; RWBuffer<float> O;
            struct H { Texture2D<float4> t; void Init() { t = A; } };
            [numthreads(1, 1, 1)] void main() { H h; h.Init(); O[0] = h.t.Load(int3(0, 0, 0)).x; }
            """;

        Assert.Equal(0, HlslFileAnalysis.Count(code, "cs", fxc: false, "HL0373"));
        Assert.Equal(0, HlslFileAnalysis.Count(code, "cs", fxc: true, "HL0373"));
    }

    [Fact]
    public void リソースを選ぶ条件の位置に報告する()
    {
        var diagnostic = Assert.Single(
            HlslFileAnalysis.Analyze(Head + "t = A;\nif (cb > 2)\n t = B;\nO[0] = use(t); O[1] = use(t);\n}\n", "cs", fxc: false),
            d => d.Id == "HL0373");

        Assert.Equal("if (cb > 2)", diagnostic.Location.GetLineText().Trim());
    }

    [Fact]
    public void 展開されないループの変数で配列から選ぶとDXCだけで報告する()
    {
        const string statement = "Texture2D<float4> la[2] = { A, B }; for (uint i = 0; i < cb; i++) O[i] = use(la[i]);";

        Assert.Equal(1, Count(statement, fxc: false));
        Assert.Equal(0, Count(statement, fxc: true));
    }
}
