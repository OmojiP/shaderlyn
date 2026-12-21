using System.Collections.Immutable;

namespace Shaderlyn.Unity;

/// <summary>Unity がシェーダーをビルドするプラットフォーム。</summary>
internal enum UnityPlatform
{
    /// <summary>Windows のスタンドアロン。</summary>
    Windows,

    /// <summary>macOS のスタンドアロン。</summary>
    MacOS,

    /// <summary>Android。</summary>
    Android,

    /// <summary>iOS。</summary>
    IOS,
}

/// <summary>プラットフォームの名前と、プラットフォームで決まる値。</summary>
internal static class UnityPlatforms
{
    /// <summary><see cref="UnityOptions"/> の既定のプラットフォーム (Windows だけ。API は <see cref="UnityOptions.GraphicsApis"/> で決まる)。</summary>
    public static ImmutableArray<UnityPlatform> Default { get; } = [UnityPlatform.Windows];

    /// <summary>すべてのプラットフォーム (設定ファイルに <c>platforms</c> が書かれていない場合に解析する)。</summary>
    public static ImmutableArray<UnityPlatform> All { get; } = [UnityPlatform.Windows, UnityPlatform.MacOS, UnityPlatform.Android, UnityPlatform.IOS];

    /// <summary>設定に書く名前と、<c>ProjectSettings.asset</c> の <c>m_BuildTargetGraphicsAPIs</c> の名前。</summary>
    private static readonly ImmutableArray<(string Name, UnityPlatform Platform, string BuildTarget)> Names =
    [
        ("windows", UnityPlatform.Windows, "WindowsStandaloneSupport"),
        ("macos", UnityPlatform.MacOS, "MacStandaloneSupport"),
        ("android", UnityPlatform.Android, "AndroidPlayer"),
        ("ios", UnityPlatform.IOS, "iOSSupport"),
    ];

    /// <summary>受け付ける名前の一覧 (説明に使用する)。</summary>
    public static string AcceptedNames => string.Join(" / ", Names.Select(n => n.Name));

    /// <summary>設定に書く名前 (<c>windows</c> など)。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>名前。</returns>
    public static string GetName(UnityPlatform platform) => Names.First(n => n.Platform == platform).Name;

    /// <summary>設定に書いた名前を読む。大文字と小文字は区別しない。</summary>
    /// <param name="name">名前。</param>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>読み取れたら <see langword="true"/>。</returns>
    public static bool TryParse(string? name, out UnityPlatform platform)
    {
        string key = name?.Trim().ToLowerInvariant() ?? string.Empty;

        foreach ((string candidate, UnityPlatform value, _) in Names)
        {
            if (candidate == key)
            {
                platform = value;
                return true;
            }
        }

        platform = default;
        return false;
    }

    /// <summary><c>m_BuildTargetGraphicsAPIs</c> の <c>m_BuildTarget</c> の名前からプラットフォームを返す。</summary>
    /// <param name="buildTarget">名前。</param>
    /// <returns>プラットフォーム。知らない名前は <see langword="null"/>。</returns>
    internal static UnityPlatform? FromBuildTarget(string buildTarget)
        => Names.Where(n => n.BuildTarget == buildTarget).Select(n => (UnityPlatform?)n.Platform).FirstOrDefault();

    /// <summary>API の指定が存在しないときの、そのプラットフォームの API (Unity の既定)。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>API。</returns>
    public static ImmutableArray<UnityGraphicsApi> DefaultApis(UnityPlatform platform) => platform switch
    {
        UnityPlatform.Android => [UnityGraphicsApi.Vulkan, UnityGraphicsApi.OpenGLES3],
        UnityPlatform.MacOS or UnityPlatform.IOS => [UnityGraphicsApi.Metal],
        _ => UnityGraphicsApis.Default,
    };

    /// <summary>そのプラットフォームでコンパイルするときに Unity が定義する <c>UNITY_PLATFORM_*</c>。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>マクロの名前。</returns>
    internal static string MacroOf(UnityPlatform platform) => platform switch
    {
        UnityPlatform.MacOS => "UNITY_PLATFORM_OSX",
        UnityPlatform.Android => "UNITY_PLATFORM_ANDROID",
        UnityPlatform.IOS => "UNITY_PLATFORM_IOS",
        _ => "UNITY_PLATFORM_WINDOWS",
    };

    /// <summary>モバイルのプラットフォームか (<c>SHADER_API_MOBILE</c> を定義する)。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>モバイルの場合は <see langword="true"/>。</returns>
    internal static bool IsMobile(UnityPlatform platform) => platform is UnityPlatform.Android or UnityPlatform.IOS;

    /// <summary>プラットフォームを指定するマクロ (<c>UNITY_PLATFORM_*</c> と <c>SHADER_API_DESKTOP</c>・<c>SHADER_API_MOBILE</c>) の名前。</summary>
    internal static ImmutableArray<string> SelectorMacros { get; } =
        ["UNITY_PLATFORM_WINDOWS", "UNITY_PLATFORM_OSX", "UNITY_PLATFORM_ANDROID", "UNITY_PLATFORM_IOS", "SHADER_API_DESKTOP", "SHADER_API_MOBILE"];

    /// <summary>プラットフォームを指定するマクロが、そのプラットフォームに当てはまるか。</summary>
    /// <param name="macro">マクロの名前 (<see cref="SelectorMacros"/> のどれか)。</param>
    /// <param name="platform">プラットフォーム。</param>
    /// <returns>当てはまる場合は <see langword="true"/>。</returns>
    internal static bool Matches(string macro, UnityPlatform platform) => macro switch
    {
        "SHADER_API_MOBILE" => IsMobile(platform),
        "SHADER_API_DESKTOP" => !IsMobile(platform),
        _ => MacroOf(platform) == macro,
    };
}

/// <summary>シェーダーをコンパイルするプラットフォームと API の組 1 つ。</summary>
/// <param name="Platform">プラットフォーム。</param>
/// <param name="Api">グラフィックス API。</param>
internal sealed record UnityGraphicsTarget(UnityPlatform Platform, UnityGraphicsApi Api)
{
    /// <summary>プラットフォームと API の組を作る。Windows の Metal は macOS の組にする。</summary>
    /// <param name="platform">プラットフォーム。</param>
    /// <param name="api">グラフィックス API。</param>
    /// <returns>組。</returns>
    public static UnityGraphicsTarget Of(UnityPlatform platform, UnityGraphicsApi api)
        => new(platform == UnityPlatform.Windows && api == UnityGraphicsApi.Metal ? UnityPlatform.MacOS : platform, api);
}
