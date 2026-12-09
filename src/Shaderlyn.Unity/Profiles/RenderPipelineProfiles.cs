using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.Semantics;

namespace Shaderlyn.Unity.Profiles;

// 利用できるレンダーパイプラインプロファイルの一覧。
// Native AOT ではアセンブリを走査して実装を自動収集できないため、静的な配列として明示的に列挙する。
internal static class RenderPipelineProfiles
{
    // 実装されている全プロファイル。
    public static ImmutableArray<IRenderPipelineProfile> All { get; } =
    [
        new UrpProfile(),
        new BuiltInPipelineProfile(),
        new HdrpProfile(),
    ];

    // 既定のプロファイル。
    // URP を既定にしている。
    // ただし URP 固有のルールはIRenderPipelineProfile.AppliesTo による裏付けを取ってから適用されるため、Built-in のシェーダーが混ざったプロジェクトでも誤検出にはならない。
    public static IRenderPipelineProfile Default { get; } = All[0];

    // 名前からプロファイルを引く。
    // name はプロファイル名。
    // profile は見つかったプロファイル。
    // 見つかった場合は true。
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

    // 指定できるプロファイル名を並べた文字列を返す。
    // エラーメッセージやヘルプに使う文字列。
    public static string GetAvailableNames() => string.Join(", ", All.Select(p => p.Name));
}
