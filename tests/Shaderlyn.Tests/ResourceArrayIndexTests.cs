namespace Shaderlyn.Tests;

/// <summary>リソースの配列の添字 (HL0393) と、配列・static の変数・ループを経由したリソースの使用 (HL0373) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 (シェーダーモデル 6.0) と FXC 10.1 (5.0) の結果。</remarks>
public sealed class ResourceArrayIndexTests
{
    private const string Head = """
        Texture2D T[4]; Texture2D TT[2][2]; Texture2D One[1]; SamplerState S[4]; Texture2D T1, T2; RWByteAddressBuffer A, B, C; uint k; static const uint ck = 2;
        static Texture2D g; static Texture2D h = T1; static Texture2D both[2] = { T1, T2 };
        float4 At(uint i) { return T[i].Load(int3(0, 0, 0)); }
        void Set() { g = T1; }
        void SetTo(out Texture2D t) { t = T1; }
        float4 Unused() { return T[k].Load(int3(0, 0, 0)); }
        float4 main(float2 uv : TEXCOORD0, nointerpolation uint n : TEXCOORD1) : SV_Target { float4 r = 0; RWByteAddressBuffer b[3] = { A, B, C };

        """;

    [Theory]
    [InlineData("r = T[k].Load(int3(0, 0, 0));")]
    [InlineData("r = T[n + 1].Load(int3(0, 0, 0));")]
    [InlineData("r = T[k & 3].Load(int3(0, 0, 0));")]
    [InlineData("r = T[min(k, 3)].Load(int3(0, 0, 0));")]
    [InlineData("r = T[k > 1 ? 0 : 1].Load(int3(0, 0, 0));")]
    [InlineData("r = T1.SampleLevel(S[k], uv, 0);")]
    [InlineData("r = TT[0][k].Load(int3(0, 0, 0));")]
    [InlineData("r = TT[k][0].Load(int3(0, 0, 0));")]
    [InlineData("T[k].Load(int3(0, 0, 0));")]
    [InlineData("Texture2D t = T[k];")]
    [InlineData("r = At(k);")]
    [InlineData("uint i = k; i++; r = T[i].Load(int3(0, 0, 0));")]
    [InlineData("for (uint i = 0; i < 3; i++) r += T[i + k].Load(int3(0, 0, 0));")]
    [InlineData("[loop] for (uint i = 0; i < 4; i++) r += T[i].Load(int3(0, 0, 0));")]
    public void 実行時に決まる添字はFXCだけが誤りにする(string statement) => AssertReported("HL0393", statement, dxc: false, fxc: true);

    [Theory]
    [InlineData("r = T[1].Load(int3(0, 0, 0));")]
    [InlineData("r = T[ck].Load(int3(0, 0, 0));")]
    [InlineData("r = One[k].Load(int3(0, 0, 0));")]
    [InlineData("r = T[k * 0].Load(int3(0, 0, 0));")]
    [InlineData("r = T[k > 1 ? 1 : 1].Load(int3(0, 0, 0));")]
    [InlineData("uint i = 1; i = 2; r = T[i].Load(int3(0, 0, 0));")]
    [InlineData("r = At(1);")]
    [InlineData("if (k == 1) r = T[k].Load(int3(0, 0, 0));")]
    [InlineData("if (false) r = T[k].Load(int3(0, 0, 0));")]
    [InlineData("for (uint i = 0; i < 4; i++) if (i == k) r += T[i].Load(int3(0, 0, 0));")]
    [InlineData("for (uint i = 0; i < k; i++) r += T[i].Load(int3(0, 0, 0));")]
    [InlineData("RWByteAddressBuffer s[2] = { A, A }; s[k].Store(0, 1);")]
    public void コンパイル時に決まる添字は報告しない(string statement)
    {
        AssertReported("HL0393", statement, dxc: false, fxc: false);
        AssertReported("HL0373", statement, dxc: false, fxc: false);
    }

    /// <summary>DXC は、ローカルの配列の添字がコンパイル時に決まらない場合に、リソースを 1 つに決められない。</summary>
    [Theory]
    [InlineData("b[k].Store(0, 1);", true)]
    [InlineData("b[1].Store(0, 1);", false)]
    [InlineData("b[k] = A; b[1].Store(0, 1);", true)]
    [InlineData("b[k] = A; b[1] = B; b[1].Store(0, 1);", false)]
    [InlineData("r = both[k].Load(int3(0, 0, 0));", true)]
    [InlineData("for (uint i = 0; i < 3; i++) b[i].Store(0, 1);", false)]
    [InlineData("for (uint i = 0; i < 3; i++) if (k == i) { b[i].Store(0, 1); break; }", true)]
    [InlineData("for (uint i = 0; i < 3; i++) if (k == i) { b[i].Store(0, 1); return 0; }", true)]
    [InlineData("for (uint i = 0; i < 3; i++) if (k == i) b[i].Store(0, 1);", false)]
    [InlineData("for (uint i = 0; i < 3; i++) if (k > i) { b[i].Store(0, 1); break; }", false)]
    [InlineData("for (uint i = 0; i < 3; i++) { if (k == i) break; b[i].Store(0, 1); }", false)]
    [InlineData("[unroll] for (uint i = 0; i < 3; i++) if (k == i) { b[i].Store(0, 1); break; }", false)]
    [InlineData("[loop] for (uint i = 0; i < 3; i++) if (k == i) { b[i].Store(0, 1); break; }", true)]
    [InlineData("[loop] for (uint i = 0; i < 3; i++) { b[i].Store(0, 1); break; }", false)]
    public void ローカルの配列の要素の使用をDXCで検査する(string statement, bool reported) => Assert.Equal(reported ? 1 : 0, Count("HL0373", statement, fxc: false));

    /// <summary>関数の外の <c>static</c> の変数は、呼び出す関数で代入する場合がある。</summary>
    [Theory]
    [InlineData("r = g.Load(int3(0, 0, 0));", true)]
    [InlineData("r = g.Load(int3(0, 0, 0)); g = T1;", true)]
    [InlineData("if (k > 1) h = T2; r = h.Load(int3(0, 0, 0));", true)]
    [InlineData("r = h.Load(int3(0, 0, 0));", false)]
    [InlineData("Set(); r = g.Load(int3(0, 0, 0));", false)]
    [InlineData("SetTo(g); r = g.Load(int3(0, 0, 0));", false)]
    [InlineData("for (uint i = 0; i < 2; i++) Set(); r = g.Load(int3(0, 0, 0));", false)]
    public void staticのリソースの使用を検査する(string statement, bool reported) => AssertReported("HL0373", statement, dxc: reported, fxc: reported);

    /// <summary>書き込みのメソッドに渡した値は、結果に影響する。</summary>
    [Theory]
    [InlineData("Texture2D q = T1; if (k > 1) q = T2; A.Store4(0, asuint(q.Load(int3(0, 0, 0))));", true)]
    [InlineData("Texture2D q = T1; if (k > 1) q = T1; A.Store4(0, asuint(q.Load(int3(0, 0, 0))));", false)]
    [InlineData("Texture2D q = T1; if (k > 1) q = T2; A.Store4(0, asuint(q.Load(int3(0, 0, 0)) * 0));", false)]
    [InlineData("Texture2D q = T1; if (k > 1) q = T2; if (n > 1) { r = q.Load(int3(0, 0, 0)); return 0; }", false)]
    public void 書き込みに使用する値を検査する(string statement, bool reported) => AssertReported("HL0373", statement, dxc: reported, fxc: reported);

    [Theory]
    [InlineData("[shader(\"raygeneration\")] void f()", true)]
    [InlineData("export void f()", true)]
    [InlineData("static void f()", false)]
    public void ライブラリのシェーダーとexportの関数を検査する(string function, bool reported)
    {
        string code = $"Texture2D T1, T2; RWByteAddressBuffer A; uint k; {function} {{ Texture2D q = T1; if (k > 1) q = T2; A.Store4(0, asuint(q.Load(int3(0, 0, 0)))); }}";
        Assert.Equal(reported ? 1 : 0, HlslFileAnalysis.Count(code, "lib", fxc: false, "HL0373"));
    }

    private static void AssertReported(string id, string statement, bool dxc, bool fxc)
    {
        Assert.Equal(dxc ? 1 : 0, Count(id, statement, fxc: false));
        Assert.Equal(fxc ? 1 : 0, Count(id, statement, fxc: true));
    }

    private static int Count(string id, string statement, bool fxc) => HlslFileAnalysis.Count(Head + statement + " return r; }", "ps", fxc, id);
}
