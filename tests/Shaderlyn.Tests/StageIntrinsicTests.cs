using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Tests;

/// <summary>ステージの決まっている組み込み関数 (HL0356)、Barrier の引数 (HL0406)、auto (HL0405) と、レイトレーシングの型のメソッドの検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class StageIntrinsicTests
{
    private const string Header = "RWBuffer<float> O : register(u0); RWByteAddressBuffer U : register(u1); StructuredBuffer<uint> Input; Texture2D<float> T; SamplerState S; uint Flags; groupshared uint Shared; struct [raypayload] P { float c : read(caller, closesthit, miss, anyhit) : write(caller, closesthit, miss, anyhit); }; struct A { float2 b; }; struct C { float a; }; ";
    private const string Compute = "[numthreads(8, 8, 1)] void main(uint id : SV_GroupIndex) { ";
    private const string Vertex = "float4 main(float v : A) : SV_Position { ";
    private const string Node = "[shader(\"node\")] [NodeDispatchGrid(1, 1, 1)] [numthreads(4, 4, 1)] void F() { ";
    private const string Thread = "[shader(\"node\")] [NodeLaunch(\"thread\")] void F() { ";
    private const string RayGeneration = "[shader(\"raygeneration\")] void F() { ";
    private const string ClosestHit = "[shader(\"closesthit\")] void F(inout P p, A a) { ";
    private const string AnyHit = "[shader(\"anyhit\")] void F(inout P p, A a) { ";

    [Fact]
    public void 構成によって到達する微分は構成を示して1件にまとめる()
    {
        const string code = "float D(float x) { return ddx(x); }\n"
            + "float4 main(float v : A) : SV_Position {\n#if DETAIL\n    v += D(v);\n#endif\n    return v; }";
        VariantSpace variants = VariantSpace.ForValues("DETAIL", [0, 1]);

        var diagnostic = Assert.Single(HlslFileAnalysis.Analyze(code, "vs", fxc: false, variants), d => d.Id == "HL0356");
        Assert.StartsWith("構成：", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cs", Compute + "GroupMemoryBarrier(); }", false)]
    [InlineData("vs", Vertex + "GroupMemoryBarrier(); return 0; }", true)]
    [InlineData("vs", Vertex + "if (false) GroupMemoryBarrier(); return 0; }", false)]
    [InlineData("vs", Vertex + "return Shared; }", true)]
    [InlineData("vs", Vertex + "Shared = 1; return 0; }", false)]
    [InlineData("vs", Vertex + "return QuadReadAcrossX(v); }", true)]
    [InlineData("cs", Compute + "O[0] = QuadReadAcrossX(id); }", false)]
    [InlineData("lib", Node + "GroupMemoryBarrier(); }", false)]
    [InlineData("lib", Thread + "GroupMemoryBarrier(); }", true)]
    [InlineData("lib", Thread + "O[0] = T.Sample(S, O[1]); }", true)]
    [InlineData("lib", RayGeneration + "O[0] = WorldRayOrigin().x; }", true)]
    [InlineData("lib", RayGeneration + "float x = WorldRayOrigin().x; }", false)]
    [InlineData("lib", ClosestHit + "O[0] = WorldRayOrigin().x; }", false)]
    [InlineData("lib", ClosestHit + "IgnoreHit(); }", true)]
    [InlineData("lib", AnyHit + "IgnoreHit(); }", false)]
    [InlineData("lib", RayGeneration + "dx::HitObject h = dx::HitObject::MakeNop(); dx::MaybeReorderThread(h); }", false)]
    [InlineData("lib", AnyHit + "dx::HitObject h = dx::HitObject::MakeNop(); }", true)]
    [InlineData("lib", ClosestHit + "dx::MaybeReorderThread(0, 1); }", true)]
    [InlineData("lib", "export void F() { IgnoreHit(); }", true)]
    [InlineData("lib", "void F() { IgnoreHit(); }", false)]
    [InlineData("lib", "void H() { discard; } [shader(\"pixel\")] float4 F(float v : A) : SV_Target { H(); return v; }", false)]
    public void DXCの使用できるステージ(string stage, string code, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count(Header + code, stage, fxc: false, "HL0356") > 0);

    [Theory]
    [InlineData("ps", "float4 main() : SV_Target { GroupMemoryBarrier(); return 0; }", true)]
    [InlineData("ps", "float4 main() : SV_Target { DeviceMemoryBarrier(); return 0; }", false)]
    [InlineData("cs", "[numthreads(1, 1, 1)] void main() { GroupMemoryBarrierWithGroupSync(); }", false)]
    public void FXCの使用できるステージ(string stage, string code, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count(code, stage, fxc: true, "HL0356") > 0);

    [Theory]
    [InlineData("return ddx(v);", true)]
    [InlineData("float q = ddx(v); return 0;", false)]
    [InlineData("float q = ddx(v); float r = q * 2; return 0;", false)]
    [InlineData("float q = ddx(v); q = 1; return q;", false)]
    [InlineData("float q = ddx(v); q += 1; return q;", true)]
    [InlineData("T.Sample(S, v); return 0;", false)]
    [InlineData("if (false) discard; return 0;", false)]
    [InlineData("discard; return 0;", true)]
    public void 結果を使用しない微分は取り除かれる(string body, bool rejected)
    {
        const string Resources = "Texture2D<float> T; SamplerState S; ";
        Assert.Equal(rejected, HlslFileAnalysis.Count(Resources + Vertex + body + " }", "vs", fxc: false, "HL0356") > 0);
        Assert.Equal(rejected, HlslFileAnalysis.Count(Resources + Vertex + body + " }", "vs", fxc: true, "HL0356") > 0);
    }

    [Theory]
    [InlineData("O[0] = ddx(O[1]);", false)]
    [InlineData("O[0] = T.Sample(S, 0);", true)]
    public void FXCはコンピュートシェーダーの微分を受け付ける(string body, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count("RWBuffer<float> O; Texture2D<float> T; SamplerState S; [numthreads(1, 1, 1)] void main() { " + body + " }", "cs", fxc: true, "HL0356") > 0);

    [Theory]
    [InlineData("cs_6_8", Compute + "Barrier(UAV_MEMORY, GROUP_SYNC | DEVICE_SCOPE); }", false)]
    [InlineData("cs_6_8", Compute + "Barrier(ALL_MEMORY, 7); Barrier(U, DEVICE_SCOPE); }", false)]
    [InlineData("cs_6_8", Compute + "Barrier(16, 0); }", true)]
    [InlineData("cs_6_8", Compute + "Barrier(UAV_MEMORY, 8); }", true)]
    [InlineData("cs_6_8", Compute + "Barrier(0, GROUP_SCOPE); }", true)]
    [InlineData("cs_6_8", Compute + "Barrier(0, GROUP_SYNC); }", false)]
    [InlineData("cs_6_8", Compute + "Barrier(GROUP_SHARED_MEMORY, DEVICE_SCOPE); }", true)]
    [InlineData("cs_6_8", Compute + "Barrier(NODE_INPUT_MEMORY, 0); }", true)]
    [InlineData("cs_6_8", Compute + "Barrier(Flags, 0); }", true)]
    [InlineData("cs_6_8", Compute + "Barrier(id | 1, 0); }", true)]
    [InlineData("cs_6_8", Compute + "Barrier(Input, 0); }", true)]
    [InlineData("vs_6_8", Vertex + "Barrier(UAV_MEMORY, DEVICE_SCOPE); return 0; }", false)]
    [InlineData("vs_6_8", Vertex + "Barrier(UAV_MEMORY, GROUP_SYNC); return 0; }", true)]
    [InlineData("lib_6_8", Thread + "Barrier(UAV_MEMORY, GROUP_SCOPE); }", true)]
    [InlineData("lib_6_8", Node + "Barrier(NODE_INPUT_MEMORY, GROUP_SCOPE); }", false)]
    [InlineData("lib_6_9", RayGeneration + "Barrier(UAV_MEMORY, REORDER_SCOPE); }", false)]
    [InlineData("lib_6_9", ClosestHit + "Barrier(UAV_MEMORY, REORDER_SCOPE); }", true)]
    public void Barrierの引数(string target, string code, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count(Header + code, target, fxc: false, "HL0406") > 0);

    [Theory]
    [InlineData("auto a = 2.0f; return a;", false)]
    [InlineData("auto a; return 0;", true)]
    [InlineData("auto a = { 1, 2 }; return 0;", true)]
    [InlineData("auto a = 1.0f, b = 2; return 0;", true)]
    [InlineData("return (auto)1;", true)]
    public void autoの推論(string body, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Analyze("float4 main() : SV_Target { " + body + " }", "ps", fxc: false, version: HlslLanguageVersion.Hlsl202x).Any(d => d.Id == "HL0405"));

    [Theory]
    [InlineData("q.Proceed();", "CF0312", false)]
    [InlineData("q.Advance();", "CF0312", true)]
    [InlineData("q.CommitProceduralPrimitiveHit(1.0f);", "HL0375", false)]
    [InlineData("q.CommitProceduralPrimitiveHit();", "HL0375", true)]
    public void RayQueryのメソッド(string call, string id, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count("[numthreads(1, 1, 1)] void main() { RayQuery<0> q; " + call + " }", "cs_6_5", fxc: false, id) > 0);

    [Theory]
    [InlineData("cs_6_9", true)]
    [InlineData("cs_6_10", false)]
    public void クラスターのメソッドはシェーダーモデル6の10から使用できる(string target, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count("RWBuffer<uint> O; [numthreads(1, 1, 1)] void main() { RayQuery<0> q; O[0] = q.CommittedClusterID(); }", target, fxc: false, "HL0394") > 0);

    [Theory]
    [InlineData("T.mips[0][uint2(0, 0)]", false)]
    [InlineData("T.mips[0]", true)]
    public void 二つ目の添字のないmips(string value, bool rejected)
    {
        string code = "Texture2D<float> T; float4 main() : SV_Target { return " + value + "; }";
        Assert.Equal(rejected, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0372") > 0);
        Assert.Equal(rejected, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0372") > 0);
    }
}
