namespace Shaderlyn.Tests;

/// <summary>ConstantBuffer の要素 (HL0367)、リソースの配列の添字 (HL0393)、カウンター (HL0407)、エントリポイントの多重定義 (HL0392)、RayQuery のフラグ (HL0406)、groupshared の仮引数 (CF0401) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class ResourceDeclarationRuleTests
{
    private const string Pixel = " float4 main(float4 v : V, uint n : N) : SV_Target { ";
    private const string Counter = "RWStructuredBuffer<float> X; RWStructuredBuffer<float> Y; void Add(RWStructuredBuffer<float> b) { b.IncrementCounter(); } void Remove(bool b) { if (b) X.DecrementCounter(); } [numthreads(1, 1, 1)] void main() { ";
    private const string Query = "RaytracingAccelerationStructure A; [numthreads(1, 1, 1)] void main() { RayDesc r = (RayDesc)0; ";

    [Theory]
    [InlineData("struct S { float4 a; }; ConstantBuffer<S> R;", 0, 0)]
    [InlineData("ConstantBuffer<float4> R;", 1, 1)]
    [InlineData("TextureBuffer<float4x4> R;", 1, 1)]
    [InlineData("typedef float4 T; ConstantBuffer<T> R;", 1, 1)]
    [InlineData("struct S { float4 a; }; typedef S T[2]; ConstantBuffer<T> R;", 1, 1)]
    [InlineData("struct S { float4 a; }; typedef S T; ConstantBuffer<T> R;", 0, 1)]
    [InlineData("typedef struct { float4 a; } T; ConstantBuffer<T> R;", 0, 1)]
    [InlineData("struct S { float4 a; }; typedef S T; Buffer<T> R;", 1, 0)]
    [InlineData("typedef float T[4]; Texture2D<T> R;", 1, 1)]
    [InlineData("struct S { }; StructuredBuffer<S> R;", 0, 1)]
    public void 使用できない要素の型を報告する(string declarations, int dxc, int fxc)
        => Check(declarations + Pixel + "return v; }", "ps", "HL0367", dxc, fxc);

    [Theory]
    [InlineData("Texture2D A[2];", "A[n]", 0, 1)]
    [InlineData("cbuffer C { Texture2D A[2]; };", "A[n]", 1, 1)]
    [InlineData("cbuffer C { Texture2D A[2]; };", "A[1]", 0, 0)]
    [InlineData("struct M { Texture2D t; }; M m[2];", "m[n].t", 1, 1)]
    [InlineData("struct M { Texture2D t; }; M m[2];", "m[1].t", 0, 0)]
    public void 定数バッファの中のリソースの添字を報告する(string declarations, string texture, int dxc, int fxc)
        => Check($"{declarations} SamplerState S;{Pixel}return {texture}.SampleLevel(S, v.xy, 0); }}", "ps", "HL0393", dxc, fxc);

    [Theory]
    [InlineData("X.IncrementCounter(); X.DecrementCounter();", 1)]
    [InlineData("X.IncrementCounter(); Y.DecrementCounter();", 0)]
    [InlineData("Add(X); X.DecrementCounter();", 1)]
    [InlineData("Add(Y); X.DecrementCounter();", 0)]
    [InlineData("if (false) Add(X); X.DecrementCounter();", 0)]
    [InlineData("X.IncrementCounter(); Remove(false);", 0)]
    public void カウンターの増加と減少の両方の使用を報告する(string body, int expected)
        => Check(Counter + body + " }", "cs", "HL0407", expected, expected);

    [Theory]
    [InlineData("ps", "float4 main(float2 v) { return v.xyxy; } float4 main(float4 v : V) : SV_Target { return main(v.xy); }", 1)]
    [InlineData("ps", "float4 f(float2 v) { return v.xyxy; } float4 f(float4 v) { return v; } float4 main(float4 v : V) : SV_Target { return f(v.xy); }", 0)]
    [InlineData("lib", "float4 F(float2 v) { return v.xyxy; } [shader(\"vertex\")] float4 F(float4 v : V) : SV_Position { return v; }", 0)]
    [InlineData("lib", "[shader(\"compute\")] [numthreads(1, 1, 1)] void F(uint a : SV_GroupIndex) { } [shader(\"compute\")] [numthreads(1, 1, 1)] void F(uint3 a : SV_GroupID) { }", 1)]
    public void エントリポイントの多重定義を報告する(string stage, string code, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(code, stage, fxc: false, "HL0392"));

    [Theory]
    [InlineData("RayQuery<RAY_FLAG_FORCE_OMM_2_STATE> q; q.Abort(); }", 1)]
    [InlineData("RayQuery<1024, RAYQUERY_FLAG_ALLOW_OPACITY_MICROMAPS> q; q.Abort(); }", 0)]
    [InlineData("RayQuery<RAY_FLAG_NONE> q; q.TraceRayInline(A, RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_FORCE_OMM_2_STATE, 255, r); }", 1)]
    [InlineData("RayQuery<0, 1> q; q.TraceRayInline(A, 1024, 255, r); }", 0)]
    public void フラグの不足したRayQueryを報告する(string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(Query + body, "cs", fxc: false, "HL0406"));

    [Theory]
    [InlineData("G", 0)]
    [InlineData("S.a", 0)]
    [InlineData("local", 1)]
    [InlineData("H", 1)]
    [InlineData("A[0]", 1)]
    [InlineData("1.0", 1)]
    public void Groupsharedの仮引数に渡せない値を報告する(string argument, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(
            "struct T { float a; }; groupshared float G; groupshared int H; groupshared float A[2]; groupshared T S; void f(groupshared float p) { p = 1; } [numthreads(1, 1, 1)] void main() { float local = 1; f(" + argument + "); }",
            "cs",
            fxc: false,
            "CF0401"));

    private static void Check(string code, string stage, string id, int dxc, int fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, stage, fxc: false, id));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, stage, fxc: true, id));
    }
}
