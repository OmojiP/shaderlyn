using System.Collections.Immutable;
using Shaderlyn.Semantics;

namespace Shaderlyn.Unity.Profiles;

// Universal Render Pipeline (URP) の知識。
// 収録している知識は URP 14 系 (Unity 2022 LTS) 以降を基準にしている。この範囲では、ここで扱っている規約 (定数バッファの名前、変換関数の名前) に変更は無い。
internal sealed class UrpProfile : IRenderPipelineProfile
{
    // URP であることの根拠となる、取り込みパスに含まれる文字列。
    // core パッケージも根拠に含めている。
    // URP のシェーダーは Core.hlsl を経由して SRP Core のヘッダを取り込むが、SRP Core だけを直接使うシェーダー (共通のユーティリティのみ利用) もBuilt-in 用ではないため、URP の規約を適用してよい。
    private static readonly string[] PipelineIncludeMarkers =
    [
        "com.unity.render-pipelines.universal",
        "com.unity.render-pipelines.core",
    ];

    // このプロファイルの対象外であることを示す、取り込みパスに含まれる文字列。
    // HDRP のシェーダーも SRP Core を取り込む。そのため PipelineIncludeMarkers だけで判定すると、HDRP のシェーダーを URP のものとみなしてしまう。
    // 規約の多くは SRP 共通だが、診断メッセージが誤ったパイプライン名を名乗るうえ、URP に固有の知識まで当てはめることになる。
    private static readonly string[] ExcludedIncludeMarkers =
    [
        "com.unity.render-pipelines.high-definition",
    ];

    public string Name => "urp";

    public string DisplayName => "Universal Render Pipeline";

    public string? MaterialConstantBufferName => "UnityPerMaterial";

    // 収録しているのは、URP で動作しない、あるいは意図しない結果になるものに限る。「古い書き方だが動く」ものは含めない。動くものを機械的に指摘すると、移行の判断をルールが奪ってしまう。
    // UNITY_MATRIX_MVP は URP では定義されているものの、SRP Batcher と相性が悪く公式に非推奨とされている。
    public ImmutableDictionary<string, string> ObsoleteApis { get; } =
        ImmutableDictionary<string, string>.Empty
            .WithComparers(StringComparer.Ordinal)
            .Add("UnityObjectToClipPos", "TransformObjectToHClip")
            .Add("UnityObjectToWorldNormal", "TransformObjectToWorldNormal")
            .Add("UnityObjectToWorldDir", "TransformObjectToWorldDir")
            .Add("UnityWorldToObjectDir", "TransformWorldToObjectDir")
            .Add("UnityWorldSpaceViewDir", "GetWorldSpaceViewDir")
            .Add("WorldSpaceViewDir", "GetWorldSpaceViewDir")
            .Add("UnityWorldSpaceLightDir", "GetMainLight")
            .Add("ShadeVertexLights", "GetMainLight / GetAdditionalLight")
            .Add("UNITY_MATRIX_MVP", "UNITY_MATRIX_VP と UNITY_MATRIX_M の組み合わせ")
            .Add("tex2D", "SAMPLE_TEXTURE2D")
            .Add("tex2Dlod", "SAMPLE_TEXTURE2D_LOD")
            .Add("tex2Dbias", "SAMPLE_TEXTURE2D_BIAS")
            .Add("tex2Dgrad", "SAMPLE_TEXTURE2D_GRAD")
            .Add("tex3D", "SAMPLE_TEXTURE3D")
            .Add("texCUBE", "SAMPLE_TEXTURECUBE")
            .Add("texCUBElod", "SAMPLE_TEXTURECUBE_LOD");

    // 判定の根拠は「URP または SRP Core のヘッダを取り込んでいるか」である。URP のシェーダーは例外なく Core.hlsl かそれに類するヘッダを取り込むため、これを根拠にできる。
    // 取り込みパスは、解決できたかどうかにかかわらず判定に使う。Unity をインストールしていない環境ではヘッダを読めないが、#include にそう書いてあること自体が URP を使っている証拠である。
    // 解決できた場合だけ判定できる作りにすると、CI で URP のルールが何も伝えられないまま効かなくなる。
    public bool AppliesTo(ShaderCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        bool matched = false;

        foreach (string path in compilation.AllIncludePaths)
        {
            foreach (string excluded in ExcludedIncludeMarkers)
            {
                if (path.Contains(excluded, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            foreach (string marker in PipelineIncludeMarkers)
            {
                if (path.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                }
            }
        }

        return matched;
    }
}
