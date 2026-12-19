using System.Collections.Immutable;
using Shaderlyn.Unity.Profiles;

namespace Shaderlyn.Unity;

/// <summary>Unity の環境の設定。</summary>
/// <remarks>環境に依らない設定 (include の解決、構成の上限など) は <see cref="Semantics.SemanticsOptions"/> に置く。</remarks>
public sealed record UnityOptions
{
    /// <summary>既定の設定。</summary>
    public static UnityOptions Default { get; } = new();

    /// <summary>
    /// 定義済みマクロを指定しない場合に使用するもの (<see cref="Semantics.SemanticsOptions.PredefinedMacros"/> が <see langword="null"/> のとき)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 単一構成での展開なので、どれか 1 つの構成を選ばなければならない。
    /// ここでは D3D11 向けの構成を選んでいる。Unity のヘッダは
    /// <c>SHADER_API_*</c> のいずれも定義されていないと取り込むファイルを決められず、
    /// 何も定義しないままでは解析が成立しないためである。
    /// </para>
    /// <para>
    /// グラフィックス API の選択は uniform の宣言にはほとんど影響しない。
    /// 影響するのはテクスチャのサンプリング方法や精度の扱いであり、
    /// 現在のルールが見ている範囲の外にある。
    /// </para>
    /// <para>
    /// <c>SHADER_API_D3D11</c>・<c>SHADER_API_DESKTOP</c>・<c>UNITY_PLATFORM_WINDOWS</c> は、解析するコードごとに、
    /// コンパイルするプラットフォームと API (<see cref="Targets"/>) と設定 (<see cref="GraphicsSettings"/>) で決まるマクロに置き換える。
    /// 組が 2 つ以上の場合は構成の軸にする (<see cref="UnitEnvironment"/>)。
    /// </para>
    /// <para>
    /// <c>UNITY_COMPILER_HLSL</c> は定義しない。HLSLPROGRAM では Unity は定義せず、CGPROGRAM が取り込む <c>HLSLSupport.cginc</c> が定義する。
    /// </para>
    /// </remarks>
    public static ImmutableDictionary<string, string> DefaultPredefinedMacros { get; } =
        ImmutableDictionary<string, string>.Empty
            .WithComparers(StringComparer.Ordinal)
            .Add("SHADER_API_D3D11", "1")
            .Add("SHADER_API_DESKTOP", "1")
            .Add("UNITY_PLATFORM_WINDOWS", "1")
            .Add("SHADER_TARGET", "45")

            // Unity 6 を想定する。#if UNITY_VERSION >= ... という分岐が
            // ヘッダの各所にあり、未定義だと 0 として扱われて古い側の経路が選ばれる。
            .Add("UNITY_VERSION", "600000");

    /// <summary>適用するレンダーパイプラインプロファイル。</summary>
    public IRenderPipelineProfile Profile { get; init; } = RenderPipelineProfiles.Default;

    /// <summary>Unity のヘッダを取り込めなかった場合に備えて、定義されていない名前にだけ使用する既定のマクロ定義を使うかどうか。</summary>
    /// <remarks>既定で有効。詳細は <see cref="UnityShaderStubs"/> を参照。無効にするのは、既定のマクロ定義の影響を切り分けて調べたい場合に限られる。</remarks>
    public bool UseFallbackMacros { get; init; } = true;

    /// <summary>Unity のバージョン (<c>6000.3.0f1</c> / <c>6.3</c> など)。分からなければ <see langword="null"/>。</summary>
    /// <remarks>シェーダーのコンパイラの選び方がバージョンで変わる (<see cref="UnityCompilerSelection"/>)。 分からなければ、どのバージョンの結果も並べる。</remarks>
    public string? EditorVersion { get; init; }

    /// <summary><see cref="EditorVersion"/> のまとまり。分からなければ <see langword="null"/>。</summary>
    public UnityVersionBand? VersionBand => UnityVersions.TryGetBand(EditorVersion, out UnityVersionBand? band) ? band : null;

    /// <summary>Windows でシェーダーをコンパイルするグラフィックス API。既定は DX11 と DX12 (<see cref="UnityGraphicsApis.Default"/>)。</summary>
    /// <remarks>
    /// コンパイル先を決め、<c>SHADER_API_*</c> を定義する。2 つ以上の API のマクロは構成の軸にする。
    /// Metal は macOS のものとして扱う。Windows 以外のプラットフォームは <see cref="PlatformGraphicsApis"/> で指定する。
    /// </remarks>
    public ImmutableArray<UnityGraphicsApi> GraphicsApis { get; init; } = UnityGraphicsApis.Default;

    /// <summary>シェーダーをビルドするプラットフォーム。既定は Windows だけ (<see cref="UnityPlatforms.Default"/>)。</summary>
    internal ImmutableArray<UnityPlatform> Platforms { get; init; } = UnityPlatforms.Default;

    /// <summary>Windows 以外のプラットフォームの API。指定が存在しないプラットフォームは Unity の既定 (<see cref="UnityPlatforms.DefaultApis"/>)。</summary>
    /// <remarks>Windows を指定した場合は <see cref="GraphicsApis"/> より優先する。</remarks>
    internal ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>> PlatformGraphicsApis { get; init; } =
        ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>>.Empty;

    /// <summary>シェーダーに定義されるマクロを変える、プロジェクトの設定 (ライトマップ・法線マップの符号化、tier など)。</summary>
    internal UnityGraphicsSettings GraphicsSettings { get; init; } = UnityGraphicsSettings.Default;

    /// <summary>シェーダーをコンパイルするプラットフォームと API の組。</summary>
    /// <remarks><see cref="GraphicsApis"/> の Metal は macOS の組にする (macOS をプラットフォームに含めていなくても)。</remarks>
    internal ImmutableArray<UnityGraphicsTarget> Targets => CreateTargets();

    /// <summary>コンパイルする API (<see cref="Targets"/> の API を重ねずに並べたもの)。</summary>
    internal ImmutableArray<UnityGraphicsApi> CompiledApis => [.. Targets.Select(t => t.Api).Distinct()];

    private ImmutableArray<UnityGraphicsTarget> CreateTargets()
    {
        ImmutableArray<UnityPlatform> platforms = Platforms.IsDefaultOrEmpty ? UnityPlatforms.Default : Platforms;
        List<UnityGraphicsTarget> targets = [];

        foreach (UnityPlatform platform in platforms.Distinct())
        {
            ImmutableArray<UnityGraphicsApi> apis = PlatformGraphicsApis.TryGetValue(platform, out ImmutableArray<UnityGraphicsApi> configured) && !configured.IsDefaultOrEmpty
                ? configured
                : platform == UnityPlatform.Windows
                    ? GraphicsApis.IsDefaultOrEmpty ? UnityGraphicsApis.Default : GraphicsApis
                    : UnityPlatforms.DefaultApis(platform);

            foreach (UnityGraphicsApi api in apis.Distinct())
            {
                UnityPlatform actual = platform == UnityPlatform.Windows && api == UnityGraphicsApi.Metal ? UnityPlatform.MacOS : platform;
                UnityGraphicsTarget target = new(actual, api);

                if (!targets.Contains(target))
                {
                    targets.Add(target);
                }
            }
        }

        return [.. targets];
    }

    /// <summary>Shader Compiler Backend を DXC にした API (Unity 6.6 から)。既定は無し。</summary>
    /// <remarks>DX11 は設定に関わらず FXC でコンパイルされる。</remarks>
    public ImmutableArray<UnityGraphicsApi> DxcBackendApis { get; init; } = [];
}
