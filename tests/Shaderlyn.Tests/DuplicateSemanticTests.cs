using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>エントリポイントの入出力でのセマンティクスの重複 (HL0210) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class DuplicateSemanticTests
{
    private const string Structs = "struct S { float4 a : T; }; struct B : S { float4 b : T; }; struct D { float4 a : T; float4 b : T0; }; struct O { float4 p : SV_Position; float4 b : T; float4 c : T0; }; ";

    [Theory]
    [InlineData("ps", "float4 main(float4 a : T, float4 b : t0) : SV_Target { return 0; }", true, false)]
    [InlineData("ps", "float4 main(float4 a[2] : T, float4 b : T1) : SV_Target { return 0; }", true, false)]
    [InlineData("ps", "float4 main(S s, float4 b : T) : SV_Target { return 0; }", true, false)]
    [InlineData("ps", "float4 main(S s, S t) : SV_Target { return 0; }", true, false)]
    [InlineData("ps", "float4 main(B s) : SV_Target { return 0; }", true, false)]
    [InlineData("ps", "float4 main(D s) : SV_Target { return 0; }", true, false)]
    [InlineData("ps", "float4 main(D s : U) : SV_Target { return 0; }", false, false)]
    [InlineData("ps", "float4 main(float4 a[2] : T, float4 b : T2) : SV_Target { return 0; }", false, false)]
    [InlineData("ps", "float4 main(out float4 a : SV_Target) : SV_Target { a = 0; return 0; }", true, true)]
    [InlineData("vs", "O main() { return (O)0; }", true, true)]
    [InlineData("vs", "float4 main(out float4 a : T, out float b : T) : SV_Position { a = 0; b = 0; return 0; }", true, true)]
    [InlineData("vs", "float4 main(out float2 a : T, out int2 b : T) : SV_Position { a = 0; b = 0; return 0; }", true, true)]
    [InlineData("vs", "float4 main(out float2 a : T, out float2 b : T0) : SV_Position { a = 0; b = 0; return 0; }", true, true)]
    [InlineData("vs", "float4 main(out float2 a : T, out float2 b : T) : SV_Position { a = 0; b = 0; return 0; }", true, false)]
    [InlineData("vs", "float4 main(out float2 a : T, out min16float2 b : T) : SV_Position { a = 0; b = 0; return 0; }", true, false)]
    [InlineData("ps", "float4 main(float4 a : T, float2 b : T) : SV_Target { return 0; }", true, true)]
    [InlineData("ps", "float4 main(float4 a : T, int4 b : T) : SV_Target { return 0; }", true, true)]
    [InlineData("ps", "float4 main(float4 a : T, min16float4 b : T) : SV_Target { return 0; }", true, true)]
    [InlineData("ps", "float4 main(int4 a : T, uint4 b : T) : SV_Target { return 0; }", true, false)]
    [InlineData("ps", "float4 main(float4 a : T, half4 b : T) : SV_Target { return 0; }", true, false)]
    [InlineData("vs", "float4 main(float4 p : SV_Position) : SV_Position { return p; }", false, false)]
    [InlineData("vs", "void main(inout float4 p : SV_Position) { }", false, false)]
    [InlineData("cs", "[numthreads(1, 1, 1)] void main(uint3 a : SV_GroupID, uint3 b : SV_GroupID) { }", false, false)]
    public void 入出力の重複を誤りにするコンパイラの場合だけエラーにする(string stage, string code, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, HasError(stage, code, fxc: false));
        Assert.Equal(fxc, HasError(stage, code, fxc: true));

        static bool HasError(string stage, string code, bool fxc)
            => HlslFileAnalysis.Analyze(Structs + code, stage, fxc).Any(d => d.Id == "HL0210" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void 静的なフィールドのセマンティクスは重複と数えない()
        => Assert.Equal(0, HlslFileAnalysis.Count("struct Q { float4 a : T; static float4 b : T; }; float4 main(Q s) : SV_Target { return 0; }", "ps", fxc: false, "HL0210"));

    [Fact]
    public void 同時に存在しない仮引数は重複と数えない()
        => Assert.Equal(0, HlslFileAnalysis.Count("float4 main(\n#ifdef A\nfloat4 a : T\n#else\nfloat2 a : T\n#endif\n) : SV_Target { return 0; }", "ps", fxc: false, "HL0210"));
}
