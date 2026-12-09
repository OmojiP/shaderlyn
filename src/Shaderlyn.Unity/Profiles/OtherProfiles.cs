using System.Collections.Immutable;
using Shaderlyn.Semantics;

namespace Shaderlyn.Unity.Profiles;

// Built-in レンダーパイプラインの知識。
// 意図的に空である。Built-in には SRP Batcher が無く、定数バッファの命名規約も存在しない。
// 「非推奨の API」も、Built-in においては UnityObjectToClipPos などが正規の書き方である。
// それでもクラスとして存在させているのは、差し替え点が実在することを保証するためである。
// 「今は URP だけ」という理由で URP の知識をルールへ直接書き込むと、後から他のパイプラインに対応する際に、どこがパイプライン依存だったのかを全ルールから掘り起こすことになる。
internal sealed class BuiltInPipelineProfile : IRenderPipelineProfile
{
    public string Name => "brp";

    public string DisplayName => "Built-in Render Pipeline";

    // Built-in には SRP Batcher が無く、この概念が存在しない。
    public string? MaterialConstantBufferName => null;

    public ImmutableDictionary<string, string> ObsoleteApis { get; } =
        ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);

    // 固有のルールを 1 つも持たないため、当てはまるかどうかを判定する意味が無い。常に true を返しても、有効になるルールは存在しない。
    public bool AppliesTo(ShaderCompilation compilation) => true;
}

// High Definition Render Pipeline (HDRP) の知識。
// 定数バッファの名前のみを収録した最小限の実装である。HDRP のシェーダーは ShaderGraph から生成されるものが大半で、手書きのシェーダーに対する検査の需要が URP ほど明確でない。
// 収録していない知識について報告しないのは、裏付けの無い指摘を出すより望ましい。実際に HDRP のプロジェクトで使う段になったら、誤検出を実測しながら知識を足していくこと。
internal sealed class HdrpProfile : IRenderPipelineProfile
{
    public string Name => "hdrp";

    public string DisplayName => "High Definition Render Pipeline";

    // HDRP も SRP であり、SRP Batcher の規約は URP と共通である。
    public string? MaterialConstantBufferName => "UnityPerMaterial";

    public ImmutableDictionary<string, string> ObsoleteApis { get; } =
        ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);

    public bool AppliesTo(ShaderCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        return compilation.AllIncludePaths.Any(
            path => path.Contains("com.unity.render-pipelines.high-definition", StringComparison.OrdinalIgnoreCase));
    }
}
