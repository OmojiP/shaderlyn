using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>[require(…)]</c> が許す、コンパイル先とステージの組。</summary>
/// <param name="Targets">コンパイル先のビットの並び。</param>
/// <param name="Stages">ステージのビットの並び。</param>
internal readonly record struct SlangSupport(int Targets, int Stages)
{
    private const int All = -1;

    /// <summary>すべてのコンパイル先のビット。</summary>
    public const int AllTargets = (1 << 7) - 1;

    private static readonly string[] TargetNames = ["glsl", "hlsl", "spirv", "metal", "wgsl", "cpp", "cuda"];

    private static readonly string[] StageNames =
    [
        "vertex", "fragment", "compute", "hull", "domain", "geometry", "raygen", "intersection", "anyhit", "closesthit", "miss", "callable", "mesh", "amplification",
    ];

    /// <summary>コンパイル先かステージの名前か。</summary>
    public static bool IsKnown(string name) => Narrow(new(All, All), name) != new SlangSupport(All, All);

    /// <summary>コンパイル先のビット。設定ファイルの別の名前 (<c>ptx</c>・<c>dxil</c>) も受け付ける。不明な名前の場合は 0。</summary>
    public static int TargetBit(string? name)
        => Array.IndexOf(TargetNames, name switch { "ptx" => "cuda", "dxil" => "hlsl", _ => name }) is >= 0 and var index ? 1 << index : 0;

    /// <summary>どの組も両立しないか。</summary>
    public static bool AreDisjoint(List<SlangSupport> left, List<SlangSupport> right)
        => left.All(a => right.All(b => (a.Targets & b.Targets) == 0 || (a.Stages & b.Stages) == 0));

    /// <summary>左の組が許すコンパイル先とステージを、右の組がすべて許すか。</summary>
    public static bool Covers(List<SlangSupport> right, List<SlangSupport> left)
        => Enumerable.Range(0, TargetNames.Length).All(target => Enumerable.Range(0, StageNames.Length).All(stage => !Allows(left, target, stage) || Allows(right, target, stage)));

    /// <summary>属性の <c>[require(…)]</c> が許す組。指定が存在しない場合と、特定できない場合は <see langword="null"/>。</summary>
    public static List<SlangSupport>? Of(ImmutableArray<AttributeSyntax> attributes)
    {
        List<SlangSupport> supports = [];

        foreach (AttributeSyntax attribute in attributes.Where(a => a.Name == "require"))
        {
            if (Read(attribute.ArgumentTokens) is not { } support)
            {
                return null;
            }

            supports.Add(support);
        }

        return supports.Count == 0 ? null : supports;
    }

    /// <summary>1 つの <c>[require(…)]</c> の引数を読む。両立しない名前を並べている場合は <see langword="null"/>。</summary>
    public static SlangSupport? Read(IEnumerable<ShaderSyntaxToken> arguments)
    {
        SlangSupport support = arguments.Aggregate(new SlangSupport(All, All), (current, token) => Narrow(current, token.Text));
        return support.Targets == 0 || support.Stages == 0 ? null : support;
    }

    private static SlangSupport Narrow(SlangSupport support, string name)
    {
        name = name switch { "pixel" => "fragment", "raygeneration" => "raygen", _ => name };

        // glsl_spirv や cpp_cuda_hlsl のように並べた名前は、そのどれかのコンパイル先。
        return name.Contains('_') && name.Split('_').Select(TargetBit).ToArray() is var union && union.All(t => t != 0) ? support with { Targets = support.Targets & union.Sum() }
            : name.StartsWith("_sm_", StringComparison.Ordinal) ? support with { Targets = support.Targets & TargetBit("hlsl") }
            : name.StartsWith("_GLSL_", StringComparison.Ordinal) || name.StartsWith("_GL_", StringComparison.Ordinal) ? support with { Targets = support.Targets & TargetBit("glsl") }
            : name.StartsWith("metallib_", StringComparison.Ordinal) ? support with { Targets = support.Targets & TargetBit("metal") }
            : name.StartsWith("spirv_1_", StringComparison.Ordinal) || name.StartsWith("_spirv_1_", StringComparison.Ordinal) || name.StartsWith("spv", StringComparison.Ordinal) || name.StartsWith("SPV_", StringComparison.Ordinal) ? support with { Targets = support.Targets & TargetBit("spirv") }
            : TargetBit(name) is not 0 and var target && name is not ("ptx" or "dxil") ? support with { Targets = support.Targets & target }
            : Array.IndexOf(StageNames, name) is >= 0 and var stage ? support with { Stages = support.Stages & (1 << stage) }
            : support;
    }

    private static bool Allows(List<SlangSupport> supports, int target, int stage)
        => supports.Any(s => (s.Targets & (1 << target)) != 0 && (s.Stages & (1 << stage)) != 0);
}
