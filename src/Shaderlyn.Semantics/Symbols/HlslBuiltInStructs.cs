using System.Collections.Frozen;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>レイトレーシングの組み込みの構造体の、フィールドの型。</summary>
internal static class HlslBuiltInStructs
{
    private static readonly FrozenDictionary<string, FrozenDictionary<string, string>> Structs = new Dictionary<string, FrozenDictionary<string, string>>
    {
        ["RayDesc"] = Fields(("Origin", "float3"), ("TMin", "float"), ("Direction", "float3"), ("TMax", "float")),
        ["BuiltInTriangleIntersectionAttributes"] = Fields(("barycentrics", "float2")),
        ["BuiltInTrianglePositions"] = Fields(("p0", "float3"), ("p1", "float3"), ("p2", "float3")),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>フィールドの名前と型。組み込みの構造体でない場合は <see langword="null"/>。</summary>
    public static FrozenDictionary<string, string>? FieldsOf(string type) => Structs.GetValueOrDefault(type);

    private static FrozenDictionary<string, string> Fields(params (string Name, string Type)[] fields)
        => fields.ToFrozenDictionary(f => f.Name, f => f.Type, StringComparer.Ordinal);
}
