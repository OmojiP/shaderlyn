using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>プラットフォーム・<c>SHADER_API_DX12</c>・プロジェクトの設定で決まるマクロの検証。</summary>
/// <remarks>分岐の中に存在しないメンバーの参照 (CF0312) を書き、その分岐を解析する構成があるかを見る。</remarks>
public sealed class UnityPlatformSettingsTests
{
    /// <summary>モバイルのプラットフォームのマクロを、プラットフォームと API で定義することを検証する。</summary>
    [Theory]
    [InlineData("android", "#ifdef SHADER_API_MOBILE", true)]
    [InlineData("android", "#ifdef SHADER_API_DESKTOP", false)]
    [InlineData("android", "#ifdef SHADER_API_GLES30", true)]
    [InlineData("android", "#if defined(SHADER_API_GLES30) && defined(SHADER_API_VULKAN)", false)]
    [InlineData("android", "#if defined(UNITY_PRETRANSFORM_TO_DISPLAY_ORIENTATION) && defined(SHADER_API_GLES3)", false)]
    [InlineData("ios", "#ifdef UNITY_PLATFORM_IOS", true)]
    [InlineData("ios", "#ifdef UNITY_PLATFORM_OSX", false)]
    [InlineData("windows", "#ifdef SHADER_API_MOBILE", false)]
    public void モバイルのマクロはプラットフォームとAPIで決まる(string platforms, string condition, bool reported)
    {
        Assert.Equal(reported, Reports(Options(platforms), condition));
    }

    /// <summary>同じ API が 2 つのプラットフォームにある場合は、プラットフォームも軸にすることを検証する。</summary>
    [Theory]
    [InlineData("#if defined(SHADER_API_VULKAN) && defined(SHADER_API_MOBILE)", true)]
    [InlineData("#if defined(SHADER_API_VULKAN) && defined(SHADER_API_DESKTOP)", true)]
    [InlineData("#if defined(SHADER_API_D3D11) && defined(SHADER_API_MOBILE)", false)]
    [InlineData("#if defined(UNITY_PRETRANSFORM_TO_DISPLAY_ORIENTATION) && defined(UNITY_PLATFORM_WINDOWS)", false)]
    public void 同じAPIが2つのプラットフォームにあればプラットフォームも軸にする(string condition, bool reported)
    {
        UnityOptions options = Options("windows,android") with { GraphicsApis = [UnityGraphicsApi.Direct3D11, UnityGraphicsApi.Vulkan] };

        Assert.Equal(reported, Reports(options, condition));
    }

    /// <summary>6.6 の DX12 の構成で <c>SHADER_API_DX12</c> を定義することを検証する。</summary>
    [Theory]
    [InlineData("6.6", "#ifdef SHADER_API_DX12", true)]
    [InlineData("6.6", "#ifndef SHADER_API_DX12", true)]
    [InlineData("6.6", "#if defined(SHADER_API_DX12) && defined(SHADER_API_VULKAN)", false)]
    [InlineData("6.3", "#ifdef SHADER_API_DX12", false)]
    [InlineData(null, "#ifdef SHADER_API_DX12", true)]
    public void SHADER_API_DX12は66のDX12で定義する(string? version, string condition, bool reported)
    {
        UnityOptions options = new()
        {
            EditorVersion = version,
            GraphicsApis = [UnityGraphicsApi.Direct3D11, UnityGraphicsApi.Direct3D12, UnityGraphicsApi.Vulkan],
        };

        Assert.Equal(reported, Reports(options, condition));
    }

    /// <summary>バージョンで変わるマクロを、2022.3〜6.6 で測定したとおりに定義することを検証する。</summary>
    [Theory]
    [InlineData("2022.3.62f2", "android", "#ifdef UNITY_NO_FULL_STANDARD_SHADER", true)]
    [InlineData("2023.2.22f1", "android", "#ifdef UNITY_NO_FULL_STANDARD_SHADER", false)]
    [InlineData("2022.3.62f2", "windows", "#ifdef UNITY_PLATFORM_SUPPORTS_DEPTH_FETCH", false)]
    [InlineData("2023.2.22f1", "windows", "#ifdef UNITY_PLATFORM_SUPPORTS_DEPTH_FETCH", false)]
    [InlineData("6000.4.12f1", "windows", "#ifdef UNITY_PLATFORM_SUPPORTS_DEPTH_FETCH", true)]
    [InlineData("6000.4.12f1", "android", "#ifdef UNITY_NO_FULL_STANDARD_SHADER", false)]
    public void バージョンで変わるマクロは測定に合わせる(string version, string platforms, string condition, bool reported)
    {
        Assert.Equal(reported, Reports(Options(platforms) with { EditorVersion = version }, condition));
    }

    /// <summary>定義済みのマクロで API やプラットフォームを指定した場合は、当てはまる組だけを解析することを検証する。</summary>
    [Theory]
    [InlineData("SHADER_API_VULKAN", "#ifdef SHADER_API_D3D11", false)]
    [InlineData("SHADER_API_VULKAN", "#ifdef UNITY_PLATFORM_WINDOWS", true)]
    [InlineData("-SHADER_API_D3D11,SHADER_API_METAL", "#ifdef UNITY_PLATFORM_OSX", true)]
    [InlineData("-SHADER_API_D3D11,SHADER_API_METAL", "#ifdef UNITY_PLATFORM_WINDOWS", false)]
    [InlineData("SHADER_API_MOBILE", "#ifdef SHADER_API_DESKTOP", false)]
    [InlineData("SHADER_API_MOBILE", "#if defined(UNITY_PLATFORM_ANDROID) && defined(SHADER_API_VULKAN)", true)]
    [InlineData("UNITY_PLATFORM_IOS", "#ifdef SHADER_API_METAL", true)]
    [InlineData("UNITY_PLATFORM_IOS", "#ifdef SHADER_API_D3D11", false)]
    public void 定義済みのマクロで組を絞る(string defines, string condition, bool reported)
    {
        Assert.Equal(reported, Reports(Options("windows"), condition, defines));
    }

    /// <summary>DX12 だけの 6.6 のプロジェクトでは、<c>SHADER_API_DX12</c> をいつも定義することを検証する。</summary>
    [Fact]
    public void DX12だけならSHADER_API_DX12をいつも定義する()
    {
        UnityOptions options = new() { EditorVersion = "6.6", GraphicsApis = [UnityGraphicsApi.Direct3D12] };

        Assert.False(Reports(options, "#ifndef SHADER_API_DX12"));
    }

    /// <summary>6.6 で DX12 だけを DXC にしたプロジェクトでは、<c>SHADER_API_DX12</c> の分岐を DXC で検査することを検証する。</summary>
    [Theory]
    [InlineData("#ifdef SHADER_API_DX12", false)]
    [InlineData("#ifndef SHADER_API_DX12", true)]
    public void SHADER_API_DX12の分岐はDX12のコンパイラで検査する(string condition, bool reported)
    {
        UnityOptions options = new()
        {
            EditorVersion = "6.6",
            GraphicsApis = [UnityGraphicsApi.Direct3D11, UnityGraphicsApi.Direct3D12],
            DxcBackendApis = [UnityGraphicsApi.Direct3D12],
        };

        ImmutableArray<Diagnostic> diagnostics = Analyze(options, condition, "enum Mode { ModeA, ModeB }; Mode m = ModeA; return m == ModeB ? 1 : 0;");

        Assert.Equal(reported, diagnostics.Any(d => d.Id == "HL0003"));
    }

    /// <summary>ライトマップの符号化のマクロを、プラットフォームの設定で決めることを検証する。</summary>
    [Theory]
    [InlineData("windows", null, "#ifdef UNITY_LIGHTMAP_FULL_HDR", true)]
    [InlineData("windows", null, "#ifdef UNITY_LIGHTMAP_RGBM_ENCODING", false)]
    [InlineData("windows", 0, "#ifdef UNITY_LIGHTMAP_RGBM_ENCODING", true)]
    [InlineData("android", null, "#ifdef UNITY_LIGHTMAP_DLDR_ENCODING", true)]
    [InlineData("android", 1, "#ifdef UNITY_LIGHTMAP_RGBM_ENCODING", true)]
    [InlineData("android", 2, "#ifdef UNITY_LIGHTMAP_FULL_HDR", true)]
    public void ライトマップの符号化は設定で決まる(string platform, int? encoding, string condition, bool reported)
    {
        UnityOptions options = Options(platform);
        UnityPlatforms.TryParse(platform, out UnityPlatform parsed);

        if (encoding is { } value)
        {
            options = options with { GraphicsSettings = new UnityGraphicsSettings { LightmapEncoding = ImmutableDictionary<UnityPlatform, UnityLightmapEncoding>.Empty.Add(parsed, (UnityLightmapEncoding)value) } };
        }

        Assert.Equal(reported, Reports(options, condition));
    }

    /// <summary>tier で変わる BRDF の品質は、どれか 1 つが必ず有効な組にすることを検証する。</summary>
    [Theory]
    [InlineData("android", "#ifdef UNITY_PBS_USE_BRDF2", true)]
    [InlineData("android", "#ifdef UNITY_PBS_USE_BRDF3", true)]
    [InlineData("android", "#if !defined(UNITY_PBS_USE_BRDF2) && !defined(UNITY_PBS_USE_BRDF3)", false)]
    [InlineData("windows,android", "#if defined(UNITY_PBS_USE_BRDF1) && defined(SHADER_API_MOBILE)", false)]
    [InlineData("windows", "#ifndef UNITY_PBS_USE_BRDF1", false)]
    public void tierで変わるBRDFの品質はどれか1つを有効にする(string platforms, string condition, bool reported)
    {
        Assert.Equal(reported, Reports(Options(platforms), condition));
    }

    /// <summary>iOS の構成では XR の方式を有効にしないことを検証する。</summary>
    [Theory]
    [InlineData("macos", true)]
    [InlineData("ios", false)]
    [InlineData("windows", true)]
    public void iOSではXRを有効にしない(string platform, bool reported)
    {
        Assert.Equal(reported, Reports(Options(platform), "#ifdef STEREO_INSTANCING_ON"));
    }

    /// <summary>プロジェクトの設定ファイルから、マクロを変える設定を読むことを検証する。</summary>
    [Fact]
    public void プロジェクトの設定からマクロを変える設定を読む()
    {
        string[] projectSettings =
        [
            "PlayerSettings:",
            "  vulkanEnablePreTransform: 0",
            "  m_BuildTargetGroupLightmapEncodingQuality:",
            "  - serializedVersion: 2",
            "    m_BuildTarget: Android",
            "    m_EncodingQuality: 1",
            "  - m_BuildTarget: Standalone",
            "    m_EncodingQuality: 0",
            "  m_BuildTargetGroupHDRCubemapEncodingQuality: []",
            "  m_BuildTargetNormalMapEncoding:",
            "  - m_BuildTarget: Android",
            "    m_Encoding: 1",
            "  - m_BuildTarget: iPhone",
            "    m_Encoding: 0",
        ];
        string[] graphicsSettings =
        [
            "GraphicsSettings:",
            "  m_TierSettings:",
            "  - serializedVersion: 5",
            "    m_BuildTarget: 7",
            "    m_Tier: 1",
            "    m_Settings:",
            "      standardShaderQuality: 2",
            "      useReflectionProbeBoxProjection: 1",
            "      useReflectionProbeBlending: 0",
            "      useDetailNormalMap: 0",
            "      useCascadedShadowMaps: 1",
            "      enableLPPV: 0",
            "      useDitherMaskForAlphaBlendedShadows: 0",
            "    m_Automatic: 0",
            "  m_LightsUseLinearIntensity: 1",
        ];

        UnityGraphicsSettings settings = UnityGraphicsSettings.Read(projectSettings, graphicsSettings);

        Assert.False(settings.VulkanPreTransform);
        Assert.Equal(UnityLightmapEncoding.Normal, settings.LightmapEncodingOf(UnityPlatform.Android));
        Assert.Equal(UnityLightmapEncoding.Low, settings.LightmapEncodingOf(UnityPlatform.MacOS));
        Assert.Equal(UnityLightmapEncoding.Low, settings.LightmapEncodingOf(UnityPlatform.IOS));
        Assert.Equal(UnityNormalMapEncoding.Dxt5nm, settings.NormalMapEncodingOf(UnityPlatform.Android));
        Assert.Equal(UnityNormalMapEncoding.Xyz, settings.NormalMapEncodingOf(UnityPlatform.IOS));

        ImmutableArray<UnityTierSettings> android = settings.TiersOf(UnityPlatform.Android);
        Assert.Equal(UnityTierSettings.MobileLowDefault, android[0]);
        Assert.Equal(new UnityTierSettings(2, true, false, false, true, false, false), android[1]);
        Assert.Equal(UnityTierSettings.DesktopDefault, settings.TiersOf(UnityPlatform.Windows)[2]);
    }

    /// <summary>プラットフォームごとの API を、プロジェクトの設定ファイルから読むことを検証する。</summary>
    [Fact]
    public void プラットフォームごとのAPIを読む()
    {
        string[] lines =
        [
            "  m_BuildTargetGraphicsAPIs:",
            "  - m_BuildTarget: iOSSupport",
            "    m_APIs: 10000000",
            "    m_Automatic: 1",
            "  - m_BuildTarget: AndroidPlayer",
            "    m_APIs: 150000000b000000",
            "    m_Automatic: 0",
            "  - m_BuildTarget: WindowsStandaloneSupport",
            "    m_APIs: 1200000002000000",
            "    m_Automatic: 1",
            "  m_BuildTargetVRSettings: []",
        ];

        ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>> apis = UnityProjectSettings.ReadPlatformGraphicsApis(lines);

        Assert.Equal([UnityGraphicsApi.Metal], apis[UnityPlatform.IOS].ToArray());
        Assert.Equal([UnityGraphicsApi.Vulkan, UnityGraphicsApi.OpenGLES3], apis[UnityPlatform.Android].ToArray());
        Assert.Equal([UnityGraphicsApi.Direct3D12, UnityGraphicsApi.Direct3D11], apis[UnityPlatform.Windows].ToArray());
    }

    /// <summary>CLI が、設定ファイルのプラットフォームとプラットフォームごとの API を読むことを検証する。</summary>
    [Fact]
    public void CLIはプラットフォームごとのAPIを決める()
    {
        string directory = Path.Combine(Path.GetTempPath(), "shaderlyn-platforms-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            string config = Path.Combine(directory, ".shaderlyn.yaml");
            File.WriteAllText(config, "environment: unity\nunity:\n  platforms: [android, ios]\n  graphics-apis:\n    android: [gles3]\n");

            Assert.True(Cli.CommandLineOptions.TryParse(["--config", config, "a.shader"], out Cli.CommandLineOptions? options, out _));
            Cli.UnityCompilerSettings compiler = Cli.SemanticsSetup.ResolveUnityCompilerSettings(Cli.EffectiveSettings.Create(options));

            Assert.Equal([UnityPlatform.Android, UnityPlatform.IOS], compiler.Platforms.ToArray());
            Assert.Equal([UnityGraphicsApi.OpenGLES3], compiler.PlatformGraphicsApis[UnityPlatform.Android].ToArray());
            Assert.Equal([UnityGraphicsApi.Metal], compiler.PlatformGraphicsApis[UnityPlatform.IOS].ToArray());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Unity が定義するマクロの表のすべてのマクロが、手引きの「プラットフォームと設定のマクロ」に書かれていることを検証する。</summary>
    [Fact]
    public void 定義するマクロはすべて手引きに書かれている()
    {
        string guide = File.ReadAllText(Path.Combine(TestPaths.RepositoryRoot(), "docs", "guide", "environments", "unity.md"));
        int start = guide.IndexOf("## プラットフォームと設定のマクロ", StringComparison.Ordinal);
        string section = guide[start..guide.IndexOf("\n## ", start + 1, StringComparison.Ordinal)];

        Assert.Empty(UnityPlatformMacros.Names.Where(name => !section.Contains($"`{name}`", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    /// <summary>プロファイルを指定しない場合に、プロジェクトの manifest.json から HDRP のプロジェクトを判定することを検証する。</summary>
    [Theory]
    [InlineData("\"com.unity.render-pipelines.high-definition\": \"17.3.0\"", null, "hdrp")]
    [InlineData("\"com.unity.render-pipelines.high-definition\": \"17.3.0\", \"com.unity.render-pipelines.universal\": \"17.3.0\"", null, "urp")]
    [InlineData("\"com.unity.render-pipelines.universal\": \"17.3.0\"", null, "urp")]
    [InlineData("\"com.unity.render-pipelines.high-definition\": \"17.3.0\"", "brp", "brp")]
    public void プロファイルをmanifestから決める(string dependencies, string? configured, string expected)
    {
        string directory = Path.Combine(Path.GetTempPath(), "shaderlyn-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "Packages"));

        try
        {
            File.WriteAllText(Path.Combine(directory, "Packages", "manifest.json"), "{ \"dependencies\": { " + dependencies + " } }");
            string config = Path.Combine(directory, ".shaderlyn.yaml");
            File.WriteAllText(config, "environment: unity\n" + (configured is null ? string.Empty : $"profile: {configured}\n"));

            Assert.True(Cli.CommandLineOptions.TryParse(["--config", config, "--unity-project", directory, "a.shader"], out Cli.CommandLineOptions? options, out _));

            Assert.Equal(expected, Cli.EffectiveSettings.Create(options).Profile);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static UnityOptions Options(string platforms)
        => new()
        {
            EditorVersion = "6.3",
            Platforms = [.. platforms.Split(',').Select(name => UnityPlatforms.TryParse(name, out UnityPlatform platform) ? platform : throw new ArgumentException(name))],
        };

    private static bool Reports(UnityOptions options, string condition, string? defines = null)
        => Analyze(options, condition, "return v.w;", defines).Any(d => d.Id == "CF0312");

    private static ImmutableArray<Diagnostic> Analyze(UnityOptions options, string condition, string statement, string? defines = null)
    {
        string source = $$"""
            Shader "Test"
            {
                SubShader
                {
                    Pass
                    {
                        HLSLPROGRAM
                        #pragma vertex vert
                        #pragma fragment frag
                        float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                        float4 frag() : SV_Target
                        {
                            float3 v = 1;
                        {{condition}}
                            {{statement}}
                        #else
                            return 0;
                        #endif
                        }
                        ENDHLSL
                    }
                }
            }
            """;

        SourceText text = SourceText.From(source, Path.Combine("Assets", "Test.shader"));
        ImmutableDictionary<string, string> macros = UnityOptions.DefaultPredefinedMacros;

        foreach (string define in (defines ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            macros = define.StartsWith('-') ? macros.Remove(define[1..]) : macros.SetItem(define, "1");
        }

        SemanticsOptions semantics = defines is null ? new SemanticsOptions() : new SemanticsOptions { PredefinedMacros = macros };
        ShaderCompilation compilation = UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), semantics, options);

        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }
}
