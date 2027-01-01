using System.Collections.Immutable;
using System.Globalization;

namespace Shaderlyn.Unity;

/// <summary>ライトマップの符号化の品質 (Player Settings の Lightmap Encoding)。</summary>
internal enum UnityLightmapEncoding
{
    /// <summary>Low。モバイルは dLDR、デスクトップは RGBM。</summary>
    Low = 0,

    /// <summary>Normal。RGBM。</summary>
    Normal = 1,

    /// <summary>High。HDR のまま。</summary>
    High = 2,
}

/// <summary>法線マップの符号化 (Player Settings の Normal Map Encoding)。</summary>
internal enum UnityNormalMapEncoding
{
    /// <summary>XYZ。</summary>
    Xyz = 0,

    /// <summary>DXT5nm 形式。</summary>
    Dxt5nm = 1,
}

/// <summary>グラフィックスの tier 1 つの設定 (Graphics Settings の Tier Settings)。</summary>
/// <param name="StandardShaderQuality">Standard シェーダーの品質。0 が Low、1 が Medium、2 が High。</param>
/// <param name="ReflectionProbeBoxProjection">反射プローブのボックス投影。</param>
/// <param name="ReflectionProbeBlending">反射プローブの合成。</param>
/// <param name="DetailNormalMap">詳細の法線マップ。</param>
/// <param name="CascadedShadowMaps">カスケードシャドウ。</param>
/// <param name="EnableLppv">ライトプローブプロキシボリューム。</param>
/// <param name="DitherMaskForAlphaBlendedShadows">半透明の影のディザ。</param>
internal sealed record UnityTierSettings(
    int StandardShaderQuality,
    bool ReflectionProbeBoxProjection,
    bool ReflectionProbeBlending,
    bool DetailNormalMap,
    bool CascadedShadowMaps,
    bool EnableLppv,
    bool DitherMaskForAlphaBlendedShadows)
{
    /// <summary>デスクトップの既定 (どの tier も High、機能はすべて有効)。</summary>
    public static UnityTierSettings DesktopDefault { get; } = new(2, true, true, true, true, true, true);

    /// <summary>モバイルの tier 1 の既定 (品質は Low、機能はすべて無効)。</summary>
    public static UnityTierSettings MobileLowDefault { get; } = new(0, false, false, false, false, false, false);

    /// <summary>モバイルの tier 2・3 の既定 (品質は Medium、機能はすべて無効)。</summary>
    public static UnityTierSettings MobileMediumDefault { get; } = new(1, false, false, false, false, false, false);
}

/// <summary>プロジェクトの設定のうち、Unity がシェーダーに定義するマクロを変えるもの。</summary>
/// <remarks>
/// どれも、設定ファイルに書かれていないプラットフォームは Unity の既定 (空のプロジェクトで測定した値) にする。
/// Windows と macOS は、どちらもスタンドアロン (Standalone) の設定を使用する。
/// </remarks>
internal sealed record UnityGraphicsSettings
{
    /// <summary>既定の設定。</summary>
    public static UnityGraphicsSettings Default { get; } = new();

    /// <summary>プラットフォームごとのライトマップの符号化の品質 (<c>m_BuildTargetGroupLightmapEncodingQuality</c>)。</summary>
    public ImmutableDictionary<UnityPlatform, UnityLightmapEncoding> LightmapEncoding { get; init; } = ImmutableDictionary<UnityPlatform, UnityLightmapEncoding>.Empty;

    /// <summary>プラットフォームごとの法線マップの符号化 (<c>m_BuildTargetNormalMapEncoding</c>)。</summary>
    public ImmutableDictionary<UnityPlatform, UnityNormalMapEncoding> NormalMapEncoding { get; init; } = ImmutableDictionary<UnityPlatform, UnityNormalMapEncoding>.Empty;

    /// <summary>プラットフォームごとの tier 1〜3 の設定 (<c>GraphicsSettings.asset</c> の <c>m_TierSettings</c>)。</summary>
    public ImmutableDictionary<UnityPlatform, ImmutableArray<UnityTierSettings>> Tiers { get; init; } = ImmutableDictionary<UnityPlatform, ImmutableArray<UnityTierSettings>>.Empty;

    /// <summary>Vulkan の pretransform (<c>vulkanEnablePreTransform</c>)。既定は有効。</summary>
    public bool VulkanPreTransform { get; init; } = true;

    /// <summary>そのプラットフォームのライトマップの符号化の品質。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>品質。設定に存在しなければ、デスクトップは High、モバイルは Low。</returns>
    public UnityLightmapEncoding LightmapEncodingOf(UnityPlatform platform)
        => LightmapEncoding.TryGetValue(Group(platform), out UnityLightmapEncoding value)
            ? value
            : UnityPlatforms.IsMobile(platform) ? UnityLightmapEncoding.Low : UnityLightmapEncoding.High;

    /// <summary>そのプラットフォームの法線マップの符号化。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>符号化。設定に存在しなければ、デスクトップは DXT5nm、モバイルは XYZ。</returns>
    public UnityNormalMapEncoding NormalMapEncodingOf(UnityPlatform platform)
        => NormalMapEncoding.TryGetValue(Group(platform), out UnityNormalMapEncoding value)
            ? value
            : UnityPlatforms.IsMobile(platform) ? UnityNormalMapEncoding.Xyz : UnityNormalMapEncoding.Dxt5nm;

    /// <summary>そのプラットフォームの tier 1〜3 の設定。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>3 つの設定。設定に存在しない tier は既定。</returns>
    public ImmutableArray<UnityTierSettings> TiersOf(UnityPlatform platform)
    {
        ImmutableArray<UnityTierSettings> defaults = UnityPlatforms.IsMobile(platform)
            ? [UnityTierSettings.MobileLowDefault, UnityTierSettings.MobileMediumDefault, UnityTierSettings.MobileMediumDefault]
            : [UnityTierSettings.DesktopDefault, UnityTierSettings.DesktopDefault, UnityTierSettings.DesktopDefault];

        return Tiers.TryGetValue(Group(platform), out ImmutableArray<UnityTierSettings> tiers) && tiers.Length == 3 ? tiers : defaults;
    }

    /// <summary>設定を共有するプラットフォームをまとめる (macOS は Windows と同じスタンドアロンの設定)。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>設定を引くプラットフォーム。</returns>
    internal static UnityPlatform Group(UnityPlatform platform) => platform == UnityPlatform.MacOS ? UnityPlatform.Windows : platform;

    /// <summary><c>ProjectSettings.asset</c> と <c>GraphicsSettings.asset</c> の行から読む。</summary>
    /// <param name="projectSettings"><c>ProjectSettings.asset</c> の行。</param>
    /// <param name="graphicsSettings"><c>GraphicsSettings.asset</c> の行。</param>
    /// <returns>設定。読み取れないものは既定のまま。</returns>
    internal static UnityGraphicsSettings Read(string[] projectSettings, string[] graphicsSettings)
    {
        return new UnityGraphicsSettings
        {
            LightmapEncoding = ReadPerGroup(projectSettings, "m_BuildTargetGroupLightmapEncodingQuality:", "m_EncodingQuality:", v => (UnityLightmapEncoding)Math.Clamp(v, 0, 2)),
            NormalMapEncoding = ReadPerGroup(projectSettings, "m_BuildTargetNormalMapEncoding:", "m_Encoding:", v => (UnityNormalMapEncoding)Math.Clamp(v, 0, 1)),
            Tiers = ReadTiers(graphicsSettings),
            VulkanPreTransform = projectSettings
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.StartsWith("vulkanEnablePreTransform:", StringComparison.Ordinal)) is not { } preTransform
                || preTransform["vulkanEnablePreTransform:".Length..].Trim() != "0",
        };
    }

    /// <summary>ビルドターゲットのグループの名前 (<c>Standalone</c> / <c>Android</c> / <c>iPhone</c>) ごとの値の並びを読む。</summary>
    /// <returns>プラットフォームごとの値。</returns>
    private static ImmutableDictionary<UnityPlatform, T> ReadPerGroup<T>(string[] lines, string section, string key, Func<int, T> convert)
    {
        ImmutableDictionary<UnityPlatform, T>.Builder result = ImmutableDictionary.CreateBuilder<UnityPlatform, T>();
        bool inSection = false;
        UnityPlatform? current = null;

        foreach (string raw in lines)
        {
            string line = raw.Trim();

            if (!raw.StartsWith("    ", StringComparison.Ordinal) && !line.StartsWith('-'))
            {
                inSection = line == section;
                current = null;
                continue;
            }

            if (!inSection)
            {
                continue;
            }

            string item = line.TrimStart('-').Trim();

            if (item.StartsWith("m_BuildTarget:", StringComparison.Ordinal))
            {
                current = item["m_BuildTarget:".Length..].Trim() switch
                {
                    "Standalone" => UnityPlatform.Windows,
                    "Android" => UnityPlatform.Android,
                    "iPhone" => UnityPlatform.IOS,
                    _ => null,
                };
            }
            else if (item.StartsWith(key, StringComparison.Ordinal)
                     && current is { } platform
                     && int.TryParse(item[key.Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                result[platform] = convert(value);
            }
        }

        return result.ToImmutable();
    }

    /// <summary><c>m_TierSettings</c> を読む。<c>m_Automatic: 1</c> のものは既定として扱う。</summary>
    /// <returns>プラットフォームごとの tier 1〜3 の設定。</returns>
    /// <remarks><c>m_BuildTarget</c> はビルドターゲットのグループの番号 (1 がスタンドアロン、7 が Android、4 が iOS)、<c>m_Tier</c> は 0〜2。</remarks>
    private static ImmutableDictionary<UnityPlatform, ImmutableArray<UnityTierSettings>> ReadTiers(string[] lines)
    {
        Dictionary<UnityPlatform, UnityTierSettings[]> tiers = [];
        Dictionary<string, string>? entry = null;
        bool inSection = false;

        foreach (string raw in lines.Append("end:"))
        {
            string line = raw.Trim();

            if (!raw.StartsWith("  ", StringComparison.Ordinal) || (raw.StartsWith("  m_", StringComparison.Ordinal) && !raw.StartsWith("   ", StringComparison.Ordinal)))
            {
                Flush();
                inSection = line.StartsWith("m_TierSettings:", StringComparison.Ordinal) && line != "m_TierSettings: []";
                continue;
            }

            if (!inSection)
            {
                continue;
            }

            if (line.StartsWith('-'))
            {
                Flush();
                entry = [];
                line = line.TrimStart('-').Trim();
            }

            int colon = line.IndexOf(':', StringComparison.Ordinal);

            if (entry is not null && colon > 0)
            {
                entry[line[..colon]] = line[(colon + 1)..].Trim();
            }
        }

        return tiers.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray());

        void Flush()
        {
            if (entry is null)
            {
                return;
            }

            Dictionary<string, string> e = entry;
            entry = null;

            UnityPlatform? platform = Value("m_BuildTarget") switch
            {
                1 => UnityPlatform.Windows,
                7 => UnityPlatform.Android,
                4 => UnityPlatform.IOS,
                _ => null,
            };

            if (platform is not { } p || Value("m_Tier") is not (>= 0 and <= 2) || Value("m_Automatic") == 1)
            {
                return;
            }

            if (!tiers.TryGetValue(p, out UnityTierSettings[]? settings))
            {
                settings = [.. new UnityGraphicsSettings().TiersOf(p)];
                tiers[p] = settings;
            }

            settings[Value("m_Tier")!.Value] = new UnityTierSettings(
                Value("standardShaderQuality") ?? 2,
                Value("useReflectionProbeBoxProjection") == 1,
                Value("useReflectionProbeBlending") == 1,
                Value("useDetailNormalMap") == 1,
                Value("useCascadedShadowMaps") == 1,
                Value("enableLPPV") == 1,
                Value("useDitherMaskForAlphaBlendedShadows") == 1);

            int? Value(string key) => e.TryGetValue(key, out string? text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;
        }
    }
}

/// <summary>プラットフォーム・API・設定から、Unity がシェーダーに定義するマクロを求める。</summary>
/// <remarks>
/// HLSLPROGRAM の頂点のステージで、2022.3・2023.2・6.3・6.4・6.5・6.6 の CompileVariant を使用して測定した (ShaderProbePack の SETTINGS/ と RENDERERS/)。
/// 2022.3〜6.4 の CompileVariant は、ライトマップの符号化に作業中のプラットフォームの設定を使用した。ここではビルドと同じく、そのプラットフォームの設定を使用する。
/// </remarks>
internal static class UnityPlatformMacros
{
    /// <summary>Unity が定義するマクロと、定義する条件の表 (測定した結果)。</summary>
    /// <remarks>手引きの「プラットフォームと設定のマクロ」の表と一致することを、テストで確認する。</remarks>
    private static readonly ImmutableArray<(string Name, Func<MacroContext, bool> When)> Rules =
    [
        .. UnityGraphicsApis.Macros.Select(name => (name, (Func<MacroContext, bool>)(c => UnityGraphicsApis.MacroOf(c.Api) == name))),
        .. Enum.GetValues<UnityPlatform>().Select(p => (UnityPlatforms.MacroOf(p), (Func<MacroContext, bool>)(c => c.Platform == p))),
        (UnityGraphicsApis.Dx12Macro, c => c.Api == UnityGraphicsApi.Direct3D12 && c.Band == UnityVersionBand.Unity6_6OrLater),
        ("SHADER_API_DX11", c => c.Api == UnityGraphicsApi.Direct3D11 && c.Band == UnityVersionBand.Unity6_6OrLater),
        ("SHADER_API_MOBILE", c => c.Mobile),
        ("SHADER_API_DESKTOP", c => !c.Mobile),
        ("SHADER_API_GLES30", c => c.Platform == UnityPlatform.Android && c.Api == UnityGraphicsApi.OpenGLES3),
        ("UNITY_ENABLE_REFLECTION_BUFFERS", _ => true),
        ("UNITY_NO_RGBM", c => c.Mobile),
        ("UNITY_NO_DXT5nm", c => c.Mobile && c.Settings.NormalMapEncodingOf(c.Platform) == UnityNormalMapEncoding.Xyz),
        ("UNITY_ASTC_NORMALMAP_ENCODING", c => c.Mobile && c.Settings.NormalMapEncodingOf(c.Platform) == UnityNormalMapEncoding.Dxt5nm),
        ("UNITY_NO_CUBEMAP_ARRAY", c => c.Platform == UnityPlatform.Android),
        ("UNITY_FRAMEBUFFER_FETCH_AVAILABLE", c => c.Api == UnityGraphicsApi.Metal || (c.Platform == UnityPlatform.Android && c.Api == UnityGraphicsApi.OpenGLES3)),
        ("UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK", c => c.Platform == UnityPlatform.MacOS && c.Api == UnityGraphicsApi.Metal),
        ("UNITY_PRETRANSFORM_TO_DISPLAY_ORIENTATION", c => c.Platform == UnityPlatform.Android && c.Api == UnityGraphicsApi.Vulkan && c.Settings.VulkanPreTransform),

        // Unity 6 から。バージョンが不明な場合は、既定 (UNITY_VERSION) と同じく Unity 6 とみなす。
        ("UNITY_PLATFORM_SUPPORTS_DEPTH_FETCH", c => c.Api != UnityGraphicsApi.Metal && !UnityVersions.IsBeforeUnity6(c.Version)),
        ("UNITY_LIGHTMAP_DLDR_ENCODING", c => c.Lightmap == UnityLightmapEncoding.Low && c.Mobile),
        ("UNITY_LIGHTMAP_RGBM_ENCODING", c => c.Lightmap == UnityLightmapEncoding.Normal || (c.Lightmap == UnityLightmapEncoding.Low && !c.Mobile)),
        ("UNITY_LIGHTMAP_FULL_HDR", c => c.Lightmap == UnityLightmapEncoding.High),

        // tier ごとの設定。
        ("UNITY_PBS_USE_BRDF3", c => c.Tier.StandardShaderQuality == 0),
        ("UNITY_PBS_USE_BRDF2", c => c.Tier.StandardShaderQuality == 1),
        ("UNITY_PBS_USE_BRDF1", c => c.Tier.StandardShaderQuality >= 2),
        ("UNITY_NO_FULL_STANDARD_SHADER", c => c.Tier.StandardShaderQuality == 0 && c.Platform == UnityPlatform.Android && c.Band == UnityVersionBand.Unity2022_3),
        ("UNITY_NO_SCREENSPACE_SHADOWS", c => !c.Tier.CascadedShadowMaps),
        ("UNITY_USE_DITHER_MASK_FOR_ALPHABLENDED_SHADOWS", c => c.Tier.DitherMaskForAlphaBlendedShadows),
        ("UNITY_SPECCUBE_BOX_PROJECTION", c => c.Tier.ReflectionProbeBoxProjection),
        ("UNITY_SPECCUBE_BLENDING", c => c.Tier.ReflectionProbeBlending),
        ("UNITY_ENABLE_DETAIL_NORMALMAP", c => c.Tier.DetailNormalMap),
        ("UNITY_LIGHT_PROBE_PROXY_VOLUME", c => c.Tier.EnableLppv),
    ];

    /// <summary>このクラスが定義しうるマクロの名前 (利用者の定義と区別するために使用する)。</summary>
    public static ImmutableHashSet<string> Names { get; } = Rules.Select(r => r.Name).ToImmutableHashSet(StringComparer.Ordinal);

    /// <summary>その組の構成で Unity が定義するマクロを、tier ごとに返す。</summary>
    /// <param name="target">プラットフォームと API の組。</param>
    /// <param name="settings">プロジェクトの設定。</param>
    /// <param name="editorVersion">Unity のバージョン。不明な場合は <see langword="null"/>。</param>
    /// <returns>tier 1〜3 のマクロ。</returns>
    public static ImmutableArray<ImmutableHashSet<string>> Of(UnityGraphicsTarget target, UnityGraphicsSettings settings, string? editorVersion)
    {
        UnityVersions.TryGetBand(editorVersion, out UnityVersionBand? band);

        return [.. settings.TiersOf(target.Platform).Select(tier =>
        {
            MacroContext context = new(target, settings, editorVersion, band, tier);
            return Rules.Where(r => r.When(context)).Select(r => r.Name).ToImmutableHashSet(StringComparer.Ordinal);
        })];
    }

    /// <summary>マクロの条件に渡す、組・設定・バージョン・tier。</summary>
    private sealed record MacroContext(UnityGraphicsTarget Target, UnityGraphicsSettings Settings, string? Version, UnityVersionBand? Band, UnityTierSettings Tier)
    {
        public UnityPlatform Platform => Target.Platform;

        public UnityGraphicsApi Api => Target.Api;

        public bool Mobile => UnityPlatforms.IsMobile(Target.Platform);

        public UnityLightmapEncoding Lightmap => Settings.LightmapEncodingOf(Target.Platform);
    }
}
