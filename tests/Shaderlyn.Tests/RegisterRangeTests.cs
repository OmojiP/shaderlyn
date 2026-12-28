namespace Shaderlyn.Tests;

/// <summary>配列の範囲と空間を含む、レジスタの重複 (HL0211) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class RegisterRangeTests
{
    [Theory]
    [InlineData("Texture2D A[4] : register(t0); Texture2D B : register(t3);", "A[0]", "B", 1)]
    [InlineData("Texture2D A[4] : register(t0); Texture2D B : register(t4);", "A[0]", "B", 0)]
    [InlineData("Texture2D B : register(t2); Texture2D A[4] : register(t0);", "A[0]", "B", 1)]
    [InlineData("Texture2D A : register(t0, space1); Texture2D B : register(t0, space1);", "A", "B", 1)]
    [InlineData("Texture2D A : register(t0, space0); Texture2D B : register(t0);", "A", "B", 1)]
    [InlineData("Texture2D A : register(t0); Texture2D B : register(t0);", "A", "B", 1)]
    [InlineData("Texture2D A : register(t0); Texture2D B : register(t0, space1);", "A", "B", 0)]
    [InlineData("Texture2D A[2][2] : register(t0); Texture2D B : register(t3);", "A[0][0]", "B", 1)]
    public void 範囲の重なりを報告する(string declarations, string first, string second, int expected)
    {
        string code = $"{declarations} float4 main() : SV_Target {{ return {first}.Load(0) + {second}.Load(0); }}";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0211"));
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ps_5_1", fxc: true, "HL0211"));
    }

    [Theory]
    [InlineData("Texture2D A[] : register(t0); Texture2D B : register(t4);", "B", 1)]
    [InlineData("Texture2D A[] : register(t4); Texture2D B : register(t0);", "B", 0)]
    [InlineData("Texture2D A[]; Texture2D B[];", "B[0]", 1)]
    [InlineData("Texture2D A[] : register(t0, space1); Texture2D B[];", "B[0]", 0)]
    [InlineData("Texture2D A[]; Texture2D B;", "B", 1)]
    [InlineData("Texture2D B; Texture2D A[];", "B", 0)]
    [InlineData("Texture2D A[]; Texture2D B : register(t5);", "B", 0)]
    [InlineData("Texture2D A[] : register(t4); Texture2D B[4];", "B[0]", 0)]
    [InlineData("Texture2D B[5]; Texture2D A[] : register(t4);", "B[0]", 1)]
    public void 大きさを指定しない配列を検査する(string declarations, string second, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"{declarations} float4 main() : SV_Target {{ return A[0].Load(0) + {second}.Load(0); }}", "ps", fxc: false, "HL0211"));

    [Theory]
    [InlineData("float4 main() : SV_Target { return F(false); }", 0)]
    [InlineData("float4 main() : SV_Target { return F(false) + F(true); }", 1)]
    [InlineData("float4 main(bool b : B) : SV_Target { return F(b); }", 1)]
    [InlineData("float4 main() : SV_Target { return A.Load(1); }", 0)]
    [InlineData("float4 vert() : SV_Position { return B.Load(1); } float4 main() : SV_Target { return A.Load(1); }", 0)]
    [InlineData("float4 main() : SV_Target { if (false) return B.Load(1); return A.Load(1); }", 0)]
    [InlineData("struct S { float4 G() { return F(false); } }; float4 main() : SV_Target { S s; return A.Load(1) + s.G(); }", 1)]
    [InlineData("struct S { float4 G() { return B.Load(1); } }; float4 main() : SV_Target { S s; return A.Load(1); }", 0)]
    [InlineData("static float4 g = B.Load(1); float4 main() : SV_Target { return A.Load(1) + g; }", 1)]
    [InlineData("static float4 g = B.Load(1); float4 main() : SV_Target { return A.Load(1); }", 0)]
    public void エントリポイントから参照するリソースだけを比較する(string code, int expected)
    {
        const string Declarations = "Texture2D A : register(t0); Texture2D B : register(t0); float4 F(bool f) { if (f) return A.Load(0); return B.Load(0); } ";

        Assert.Equal(expected, HlslFileAnalysis.Count(Declarations + code, "ps", fxc: false, "HL0211"));
        Assert.Equal(expected, HlslFileAnalysis.Count(Declarations + code, "ps", fxc: true, "HL0211"));
    }

    [Fact]
    public void パッチ定数関数のリソースとも比較する()
    {
        const string Code = """
            Texture2D A : register(t0); Texture2D B : register(t0);
            struct V { float4 p : POSITION; };
            struct C { float e[3] : SV_TessFactor; float i : SV_InsideTessFactor; };
            C PC(InputPatch<V, 3> v) { C c; c.e[0] = c.e[1] = c.e[2] = B.Load(0).x; c.i = 1; return c; }
            [domain("tri")] [partitioning("integer")] [outputtopology("triangle_cw")] [outputcontrolpoints(3)] [patchconstantfunc("PC")]
            V main(InputPatch<V, 3> v, uint i : SV_OutputControlPointID) { V o; o.p = v[i].p + A.Load(0); return o; }
            """;

        Assert.Equal(1, HlslFileAnalysis.Count(Code, "hs", fxc: false, "HL0211"));
    }

    [Fact]
    public void 使用しないリソースは報告しない()
    {
        const string Declarations = "Texture2D A[4] : register(t0); Texture2D B : register(t2); float4 g() { return B.Load(0); } ";

        Assert.Equal(0, HlslFileAnalysis.Count(Declarations + "float4 main() : SV_Target { return A[0].Load(0); }", "ps", fxc: false, "HL0211"));
        Assert.Equal(0, HlslFileAnalysis.Count(Declarations + "float4 main() : SV_Target { return A[0].Load(0) + 0 * g(); }", "ps", fxc: false, "HL0211"));
        Assert.Equal(1, HlslFileAnalysis.Count(Declarations + "float4 main() : SV_Target { return A[0].Load(0) + g(); }", "ps", fxc: false, "HL0211"));
        Assert.Equal(0, HlslFileAnalysis.Count(Declarations + "float4 main() : SV_Target { return A[0].Load(0) + g(); }", "ps", fxc: true, "HL0211"));
    }
}
