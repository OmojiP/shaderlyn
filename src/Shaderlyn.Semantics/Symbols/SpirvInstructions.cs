using System.Collections.Frozen;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>slangc の <c>spirv_asm</c> に書ける命令の名前 (<c>SpirvInstructions.g.txt</c>。<c>tools/slang/spirv-instructions.mjs</c> が作る)。</summary>
internal static class SpirvInstructions
{
    private const string ResourceName = "Shaderlyn.Semantics.SpirvInstructions.txt";

    private static readonly Lazy<FrozenSet<string>> Names = new(Load);

    /// <summary>命令の名前か。</summary>
    public static bool Contains(string name) => Names.Value.Contains(name);

    private static FrozenSet<string> Load()
    {
        using Stream stream = typeof(SpirvInstructions).Assembly.GetManifestResourceStream(ResourceName)
                              ?? throw new InvalidOperationException($"埋め込みのリソース {ResourceName} が存在しません。");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l[0] != '#').ToFrozenSet(StringComparer.Ordinal);
    }
}
