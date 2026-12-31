using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>組み込みの関数を使用できる、コンパイル先とステージの組。slangc 2026.19 の結果から作成した。</summary>
internal static class SlangStageSupport
{
    private const string Letters = "sghmwcu";
    private static readonly string[] Targets = ["spirv", "glsl", "hlsl", "metal", "wgsl", "cpp", "cuda"];

    /// <summary>ステージの名前。表の列の順に並べる。ハルシェーダーはドメインシェーダー、増幅シェーダーはメッシュシェーダーと同じ列を使用する。</summary>
    private static readonly string[] Stages =
        ["compute", "pixel", "vertex", "geometry", "domain", "mesh", "raygeneration", "closesthit", "anyhit", "intersection", "miss", "callable"];

    /// <summary>使用できるコンパイル先の頭文字を、<see cref="Stages"/> の順に並べた表。<c>-</c> は、どのコンパイル先でも使用できないことを表す。</summary>
    /// <remarks>メンバーの呼び出しは <c>名前:型</c>、テクスチャのメソッドは <c>Texture.名前</c> と書く。</remarks>
    private static readonly Dictionary<string, int[]> Table = new (string Support, string[] Names)[]
    {
        ("sgh sghmwcu - - - sgh sgh sgh sgh sgh sgh sgh",
        [
            "ddx", "ddy",
        ]),
        ("sgh sgh - - - sgh sgh sgh sgh sgh sgh sgh",
        [
            "ddx_fine", "ddy_fine", "ddx_coarse", "ddy_coarse", "fwidth_fine", "fwidth_coarse", "EvaluateAttributeAtCentroid",
        ]),
        ("- sgh - - - - - - - - - -",
        [
            "clip",
        ]),
        ("sgh sghmw - - - sgh sgh sgh sgh sgh sgh sgh",
        [
            "fwidth",
        ]),
        ("sghmwcu sghmwcu sghmwcu sghmwcu sgh sghm sghu sghu sghu sghu sghu sghu",
        [
            "Texture.Sample", "Texture.SampleLevel", "Append:AppendStructuredBuffer", "gl_SubgroupSize",
        ]),
        ("sghmwc sghmwc sghmwc sghmwc sgh sghm sgh sgh sgh sgh sgh sgh",
        [
            "Texture.SampleBias", "Texture.SampleGrad",
        ]),
        ("sghmw sghmw sghmw sghmw sgh sghm sgh sgh sgh sgh sgh sgh",
        [
            "Texture.SampleCmp", "Texture.SampleCmpLevelZero",
        ]),
        ("sghmwu sghmwu sghmwu sghmwu sgh sghm sghu sghu sghu sghu sghu sghu",
        [
            "Texture.Gather", "WaveGetLaneIndex", "WaveGetLaneCount", "WaveIsFirstLane", "WaveActiveSum", "WaveActiveProduct", "WaveActiveMin", "WaveActiveMax",
            "WaveActiveBitAnd", "WaveActiveBitOr", "WaveActiveBitXor", "WavePrefixSum", "WavePrefixProduct", "WaveReadLaneFirst", "QuadReadAcrossX",
            "QuadReadAcrossY", "QuadReadAcrossDiagonal", "WaveActiveAnyTrue", "WaveActiveAllTrue", "WaveActiveBallot", "WaveReadLaneAt", "AllMemoryBarrier",
            "AllMemoryBarrierWithGroupSync", "DeviceMemoryBarrier", "DeviceMemoryBarrierWithGroupSync", "GroupMemoryBarrier", "GroupMemoryBarrierWithGroupSync",
        ]),
        ("sghm sghm sghm sghm sgh sghm sgh sgh sgh sgh sgh sgh",
        [
            "Texture.CalculateLevelOfDetail", "Texture.CalculateLevelOfDetailUnclamped",
        ]),
        ("sghmwu mu mu mu - sgm u u u u u u",
        [
            "WaveGetWaveIndex",
        ]),
        ("sghmwu - - - - sg - - - - - -",
        [
            "WaveGetNumWaves",
        ]),
        ("sghmu sghmu sghmu sghmu sgh sghm sghu sghu sghu sghu sghu sghu",
        [
            "WaveActiveCountBits", "QuadReadLaneAt", "QuadAny", "QuadAll", "InterlockedAdd", "InterlockedExchange", "InterlockedCompareExchange",
            "InterlockedCompareStore", "InterlockedAnd", "InterlockedOr", "InterlockedXor", "InterlockedMin", "InterlockedMax",
        ]),
        ("sghu sghu sghu sghu sgh sgh sghu sghu sghu sghu sghu sghu",
        [
            "WavePrefixCountBits", "WaveActiveAllEqual", "WaveMatch",
        ]),
        ("sghmcu sghmcu sghmcu sghmcu sgh sghm sghu sghu sghu sghu sghu sghu",
        [
            "printf",
        ]),
        ("sghcu sghcu sghcu sghcu sgh sgh sghu sghu sghu sghu sghu sghu",
        [
            "NonUniformResourceIndex", "asdouble", "getRealtimeClock", "GetDimensions:ConsumeStructuredBuffer", "Consume:ConsumeStructuredBuffer",
        ]),
        ("- sghm - - - - - - - - - -",
        [
            "IsHelperLane",
        ]),
        ("- - - - - - sghu sghu sghu sghu sghu sghu",
        [
            "DispatchRaysIndex", "DispatchRaysDimensions",
        ]),
        ("- - - - - - - sghu sghu sghu sghu -",
        [
            "WorldRayOrigin", "WorldRayDirection", "RayTMin", "RayTCurrent", "RayFlags",
        ]),
        ("- - - - - - - sgh sghu sghu - -",
        [
            "ObjectRayOrigin",
        ]),
        ("- - - - - - - sghu sghu sghu - -",
        [
            "InstanceIndex", "InstanceID", "PrimitiveIndex", "ObjectToWorld3x4", "ObjectToWorld4x3", "ObjectToWorld",
            "WorldToObject3x4", "WorldToObject4x3", "WorldToObject",
        ]),
        ("- - - - - - sghu sghu - - sghu -",
        [
            "TraceRay",
        ]),
        ("- - - - - - sghu sghu - - sghu sghu",
        [
            "CallShader",
        ]),
        ("- - - - - - sghu - - - - -",
        [
            "ReorderThread",
        ]),
        ("- - - - - - - - - sghu - -",
        [
            "ReportHit",
        ]),
        ("- - - - - - - - sghu - - -",
        [
            "IgnoreHit", "AcceptHitAndEndSearch",
        ]),
        ("- - - - - - - sgh sghu sghu - -",
        [
            "ObjectRayDirection",
        ]),
        ("- - - - - - - sg sg sg sg -",
        [
            "RayCurrentTime",
        ]),
        ("- - - - - - - sg sg - - -",
        [
            "HitTriangleVertexPosition",
        ]),
        ("- - - - - sghm - - - - - -",
        [
            "DispatchMesh", "SetMeshOutputCounts",
        ]),
        ("- - - - - - - sghu sghu - - -",
        [
            "HitKind",
        ]),
        ("- - - - - - - sgh sgh sgh - -",
        [
            "GeometryIndex",
        ]),
        ("hm hm hm hm h hm h h h h h h",
        [
            "GetRenderTargetSampleCount",
        ]),
        ("sghwcu sghwcu sghwcu sghwcu sgh sgh sghu sghu sghu sghu sghu sghu",
        [
            "GetDimensions:StructuredBuffer", "GetDimensions:RWStructuredBuffer", "GetDimensions:AppendStructuredBuffer", "GetDimensions:ByteAddressBuffer",
            "GetDimensions:RWByteAddressBuffer",
        ]),
        ("h h h h h h h h h h h h",
        [
            "IncrementCounter:RWStructuredBuffer",
        ]),
        ("smcu smcu smcu smcu s sm su su su su su su",
        [
            "__getAddress",
        ]),
        ("sgh - - - - - sgh sgh sgh sgh sgh sgh",
        [
            "memoryBarrierAtomicCounter",
        ]),
        ("sgh sgh sgh sgh sgh sgh sgh sgh sgh sgh sgh sgh",
        [
            "memoryBarrier", "barrier",
        ]),
        ("sg - - - - sg - - - - - -",
        [
            "gl_SubgroupID", "gl_NumSubgroups",
        ]),
    }.SelectMany(r => r.Names.Select(n => (Name: n, Bits: r.Support.Split(' ').Select(s => s.Where(c => c != '-').Sum(c => SlangSupport.TargetBit(Targets[Letters.IndexOf(c)]))).ToArray())))
        .ToDictionary(r => r.Name, r => r.Bits, StringComparer.Ordinal);

    /// <summary>ステージで使用できるコンパイル先のビットの並び。表に存在しない名前の場合は <see langword="null"/>。</summary>
    /// <param name="name">表の名前。</param>
    /// <param name="stage">ステージの名前。<see langword="null"/> は、ステージを特定できないことを表す。</param>
    public static int? Of(string name, string? stage)
        => !Table.TryGetValue(name, out int[]? bits) ? SlangTypeSystem.GlslFunctionTargets.TryGetValue(name, out string[]? targets) ? targets.Sum(SlangSupport.TargetBit) : null : Array.IndexOf(Stages, stage switch { "hull" => "domain", "amplification" => "mesh", _ => stage }) is >= 0 and var column
            ? bits[column]
            : bits.Aggregate((a, b) => a | b);

    /// <summary>呼び出しの、表の名前。メソッドの場合は、受け側の型も使用する。</summary>
    public static string? NameOf(InvocationExpressionSyntax call, Func<ExpressionSyntax, string?> typeOf)
    {
        if (call.Target is not MemberAccessExpressionSyntax access)
        {
            return SlangExecutedCode.CalleeName(call);
        }

        if (!(Table.ContainsKey("Texture." + access.Name) || access.Name is "GetDimensions" or "Append" or "Consume" or "IncrementCounter") || typeOf(access.Target) is not { } type)
        {
            return null;
        }

        return access.Name is "GetDimensions" or "Append" or "Consume" or "IncrementCounter" ? $"{access.Name}:{type.Split('<')[0]}"
            : type.StartsWith("Texture", StringComparison.Ordinal) || type.StartsWith("DepthTexture", StringComparison.Ordinal) || type.StartsWith("Sampler", StringComparison.Ordinal) ? "Texture." + access.Name
            : null;
    }
}
