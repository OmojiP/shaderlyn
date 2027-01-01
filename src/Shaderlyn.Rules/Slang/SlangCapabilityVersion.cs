using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>[require(…)]</c> に書いた、シェーダーモデル・SPIR-V・GLSL のバージョンを比較する。</summary>
/// <remarks>機能の名前どうしの包含関係は比較しない。バージョンを書いていない <c>[require(hlsl)]</c> は、どのバージョンよりも小さいものとして扱う (slangc の E36104)。</remarks>
internal static class SlangCapabilityVersion
{
    private static readonly (string Target, string Prefix)[] Families = [("hlsl", "sm_"), ("spirv", "spirv_"), ("glsl", "_GLSL_")];

    /// <summary>バージョンの名前 (<c>sm_6_6</c>・<c>spirv_1_5</c>・<c>_GLSL_460</c>) か。</summary>
    public static bool IsVersion(string name) => Families.Any(f => VersionOf(name, f.Prefix) is not null);

    /// <summary>コンパイル先・ステージ・バージョンの名前だけを書いた指定か。</summary>
    public static bool IsExact(ImmutableArray<AttributeSyntax> attributes)
        => Names(attributes).All(names => names.All(n => SlangSupport.IsKnown(n) || IsVersion(n)));

    /// <summary>シェーダーモデルだけを書いた指定を含むか。含まれるコンパイル先が複数あるため、特定できない。</summary>
    public static bool HasOpenTargets(ImmutableArray<AttributeSyntax> attributes)
        => Names(attributes).Any(names => names.Any(n => VersionOf(n, "sm_") is not null) && !names.Any(n => SlangSupport.TargetBit(n) != 0));

    /// <summary>使用する側の指定が許すバージョンより、使用される側の指定が必要とするバージョンが新しいコンパイル先を探す。</summary>
    /// <param name="user">使用する側の属性。</param>
    /// <param name="used">使用される側の属性。</param>
    /// <returns>不足しているバージョンの名前。不足していない場合と、特定できない場合は <see langword="null"/>。</returns>
    public static string? Missing(ImmutableArray<AttributeSyntax> user, ImmutableArray<AttributeSyntax> used)
    {
        if (!IsExact(user))
        {
            return null;
        }

        foreach ((string target, string prefix) in Families)
        {
            int[] allowed = [.. Names(user).Select(names => LevelOf(names, target, prefix)).OfType<int>()];
            (int Level, string Name)[] required = [.. Names(used).Where(names => LevelOf(names, target, prefix) is not null || !names.Any(SlangSupport.IsKnown))
                .Select(names => (LevelOf(names, target, prefix) ?? 0, names.LastOrDefault(n => VersionOf(n, prefix) is not null) ?? target))];

            if (allowed.Length > 0 && required.Length > 0 && required.MinBy(r => r.Level) is var least && least.Level != int.MaxValue && least.Level > allowed.Max())
            {
                return least.Name;
            }
        }

        return null;
    }

    private static IEnumerable<string[]> Names(ImmutableArray<AttributeSyntax> attributes)
        => attributes.Where(a => a.Name == "require").Select(a => a.ArgumentTokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text).ToArray());

    /// <summary>1 つの指定の、コンパイル先でのバージョン。コンパイル先を含まない場合は <see langword="null"/>。</summary>
    private static int? LevelOf(string[] names, string target, string prefix)
    {
        int[] versions = [.. names.Select(n => VersionOf(n, prefix)).OfType<int>()];
        bool isOther = names.Any(n => SlangSupport.TargetBit(n) != 0 && n != target);
        return isOther ? null : versions.Length > 0 ? versions.Max() : names.Contains(target) ? 0 : null;
    }

    private static int? VersionOf(string name, string prefix)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        string[] parts = name[prefix.Length..].Split('_');
        return parts is ["latest"] ? int.MaxValue
            : parts is [{ Length: 3 } whole] && int.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out int version) ? version
            : parts is [var major, var minor] && int.TryParse(major, NumberStyles.None, CultureInfo.InvariantCulture, out int high) && int.TryParse(minor, NumberStyles.None, CultureInfo.InvariantCulture, out int low) ? (high * 100) + low
            : null;
    }
}
