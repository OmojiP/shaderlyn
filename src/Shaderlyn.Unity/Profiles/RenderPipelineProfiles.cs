using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.Semantics;

namespace Shaderlyn.Unity.Profiles;

/// <summary>利用できるレンダーパイプラインプロファイルの一覧。</summary>
/// <remarks> Native AOT ではアセンブリを走査して実装を自動収集できないため、静的な配列として明示的に列挙する。</remarks>
internal static class RenderPipelineProfiles
{
    /// <summary>実装されている全プロファイル。</summary>
    public static ImmutableArray<IRenderPipelineProfile> All { get; } =
    [
        new UrpProfile(),
        new BuiltInPipelineProfile(),
        new HdrpProfile(),
    ];

    /// <summary>既定のプロファイル。</summary>
    /// <remarks>
    /// URP を既定にしている。ただし URP 固有のルールは
    /// <see cref="IRenderPipelineProfile.AppliesTo"/> による裏付けを取ってから適用されるため、
    /// Built-in のシェーダーが混ざったプロジェクトでも誤検出にはならない。
    /// </remarks>
    public static IRenderPipelineProfile Default { get; } = All[0];

    /// <summary>名前からプロファイルを引く。</summary>
    /// <param name="name">プロファイル名。</param>
    /// <param name="profile">見つかったプロファイル。</param>
    /// <returns>見つかった場合は <see langword="true"/>。</returns>
    public static bool TryGet(string name, [NotNullWhen(true)] out IRenderPipelineProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(name);

        foreach (IRenderPipelineProfile candidate in All)
        {
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                profile = candidate;
                return true;
            }
        }

        profile = null;
        return false;
    }

    /// <summary>プロジェクトの <c>Packages/manifest.json</c> から、プロファイルの名前を決める。</summary>
    /// <param name="projectRoot">Unity プロジェクトのルート。</param>
    /// <returns>HDRP のパッケージがあり URP のパッケージが無い場合は <c>hdrp</c>。それ以外は <see langword="null"/> (既定を使用する)。</returns>
    public static string? DetectFromProject(string? projectRoot)
    {
        string? manifest = projectRoot is null ? null : Path.Combine(projectRoot, "Packages", "manifest.json");

        if (manifest is null || !File.Exists(manifest))
        {
            return null;
        }

        string text;

        try
        {
            text = File.ReadAllText(manifest);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        bool hdrp = text.Contains("\"com.unity.render-pipelines.high-definition\"", StringComparison.Ordinal);
        bool urp = text.Contains("\"com.unity.render-pipelines.universal\"", StringComparison.Ordinal);
        return hdrp && !urp ? "hdrp" : null;
    }

    /// <summary>指定できるプロファイル名を並べた文字列を返す。</summary>
    /// <returns>エラーメッセージやヘルプに使う文字列。</returns>
    public static string GetAvailableNames() => string.Join(", ", All.Select(p => p.Name));
}
