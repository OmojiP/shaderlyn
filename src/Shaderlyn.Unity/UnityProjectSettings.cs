using System.Collections.Immutable;
using System.Globalization;

namespace Shaderlyn.Unity;

/// <summary>Unity プロジェクトの設定のうち、シェーダーのコンパイラの選び方に関わるもの。</summary>
/// <param name="EditorVersion">
/// Unity のバージョン (<c>ProjectSettings/ProjectVersion.txt</c> の <c>m_EditorVersion</c>)。
/// 読めなければ <see langword="null"/>。
/// </param>
/// <param name="GraphicsApis">
/// Windows 向けのグラフィックス API (<c>ProjectSettings.asset</c> の <c>m_BuildTargetGraphicsAPIs</c>)。読めなければ空。
/// </param>
/// <param name="DxcBackendApis">
/// Shader Compiler Backend を DXC にした API (Unity 6.6 の <c>compilerToolchainOverride: 2</c>)。無ければ空。
/// </param>
public sealed record UnityProjectSettings(
    string? EditorVersion,
    ImmutableArray<UnityGraphicsApi> GraphicsApis,
    ImmutableArray<UnityGraphicsApi> DxcBackendApis)
{
    /// <summary>何も読めなかったときの値。</summary>
    public static UnityProjectSettings Empty { get; } = new(null, [], []);

    /// <summary>プラットフォームごとのグラフィックス API (<c>m_BuildTargetGraphicsAPIs</c>)。書かれていないプラットフォームは含まない。</summary>
    internal ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>> PlatformGraphicsApis { get; init; } =
        ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>>.Empty;

    /// <summary>シェーダーに定義されるマクロを変える設定 (ライトマップ・法線マップの符号化、tier など)。</summary>
    internal UnityGraphicsSettings GraphicsSettings { get; init; } = UnityGraphicsSettings.Default;

    /// <summary>Unity の <c>BuildTarget.StandaloneWindows</c> / <c>StandaloneWindows64</c> の番号。</summary>
    private static readonly string[] WindowsBuildTargets = ["5", "19"];

    /// <summary>プロジェクトのフォルダーから設定を読む。</summary>
    /// <param name="projectPath">プロジェクトのルート (<c>Assets</c> と <c>ProjectSettings</c> があるフォルダー)。</param>
    /// <returns>設定。読めなかったものは空。</returns>
    /// <remarks>
    /// <para>
    /// グラフィックス API は、<c>m_BuildTargetGraphicsAPIs</c> に書かれたプラットフォーム (Windows・macOS・Android・iOS) ごとに読む。
    /// どのプラットフォームを解析するかは <c>unity: platforms</c> で決める (既定は Windows だけ)。
    /// ライトマップ・法線マップの符号化と tier の設定も読む (<see cref="UnityGraphicsSettings"/>)。
    /// </para>
    /// <para>
    /// Shader Compiler Backend は、<c>GraphicsSettings.asset</c> と Windows のビルドプロファイルを読む。
    /// どのビルドプロファイルが選ばれているかはライブラリのフォルダーにしか無いので、
    /// どれかで DXC にしていれば DXC として扱う。
    /// </para>
    /// <para>読めないファイルや知らない書き方は、例外を投げずに読み飛ばす。</para>
    /// </remarks>
    public static UnityProjectSettings Read(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);

        string settings = Path.Combine(projectPath, "ProjectSettings");

        string? version = ReadLines(Path.Combine(settings, "ProjectVersion.txt"))
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
            .Select(line => line["m_EditorVersion:".Length..].Trim())
            .FirstOrDefault(value => value.Length > 0);

        string[] projectSettings = ReadLines(Path.Combine(settings, "ProjectSettings.asset"));
        ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>> platformApis = ReadPlatformGraphicsApis(projectSettings);
        ImmutableArray<UnityGraphicsApi> apis = platformApis.TryGetValue(UnityPlatform.Windows, out ImmutableArray<UnityGraphicsApi> windows) ? windows : [];

        IEnumerable<string> profiles = SafeEnumerate(Path.Combine(projectPath, "Assets", "Settings", "Build Profiles"), "*.asset");
        HashSet<UnityGraphicsApi> dxc = [.. ReadDxcBackendApis(ReadLines(Path.Combine(settings, "GraphicsSettings.asset")))];

        foreach (string profile in profiles)
        {
            string[] lines = ReadLines(profile);

            if (lines.Any(line => line.Trim() is var t
                                  && t.StartsWith("m_BuildTarget:", StringComparison.Ordinal)
                                  && WindowsBuildTargets.Contains(t["m_BuildTarget:".Length..].Trim())))
            {
                dxc.UnionWith(ReadDxcBackendApis(lines));
            }
        }

        return new UnityProjectSettings(version, apis, [.. dxc.Order()])
        {
            PlatformGraphicsApis = platformApis,
            GraphicsSettings = UnityGraphicsSettings.Read(projectSettings, ReadLines(Path.Combine(settings, "GraphicsSettings.asset"))),
        };
    }

    /// <summary><c>m_BuildTargetGraphicsAPIs</c> から Windows のスタンドアロン向けの API を読む。</summary>
    /// <param name="lines">ファイルの行。</param>
    /// <returns>API。無ければ空。</returns>
    /// <remarks>
    /// <c>m_APIs</c> は 4 バイトずつのリトルエンディアンの番号を 16 進で並べたもの (<c>1200000002000000</c> = DX12, DX11)。
    /// Unity 6.6 は末尾に <c>i</c> が付く。
    /// </remarks>
    internal static ImmutableArray<UnityGraphicsApi> ReadWindowsGraphicsApis(string[] lines)
        => ReadPlatformGraphicsApis(lines).TryGetValue(UnityPlatform.Windows, out ImmutableArray<UnityGraphicsApi> apis) ? apis : [];

    /// <summary><c>m_BuildTargetGraphicsAPIs</c> から、プラットフォームごとの API を読む。</summary>
    /// <param name="lines">ファイルの行。</param>
    /// <returns>プラットフォームごとの API。書かれていないプラットフォームは含まない。</returns>
    internal static ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>> ReadPlatformGraphicsApis(string[] lines)
    {
        ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>>.Builder result = ImmutableDictionary.CreateBuilder<UnityPlatform, ImmutableArray<UnityGraphicsApi>>();
        UnityPlatform? current = null;

        // 節の見出しより前の行 (見出しを含まない抜き出し) も、並びの中として読む。
        bool inSection = true;

        foreach (string raw in lines)
        {
            string line = raw.Trim();

            if (!raw.StartsWith("  - ", StringComparison.Ordinal) && !raw.StartsWith("    ", StringComparison.Ordinal))
            {
                inSection = line == "m_BuildTargetGraphicsAPIs:";
                current = null;
                continue;
            }

            if (!inSection)
            {
                continue;
            }

            if (line.StartsWith("- m_BuildTarget:", StringComparison.Ordinal))
            {
                current = UnityPlatforms.FromBuildTarget(line["- m_BuildTarget:".Length..].Trim());
                continue;
            }

            if (current is not { } platform || !line.StartsWith("m_APIs:", StringComparison.Ordinal))
            {
                continue;
            }

            string hex = line["m_APIs:".Length..].Trim().TrimEnd('i');
            ImmutableArray<UnityGraphicsApi>.Builder apis = ImmutableArray.CreateBuilder<UnityGraphicsApi>();

            for (int i = 0; i + 8 <= hex.Length; i += 8)
            {
                if (uint.TryParse(hex.AsSpan(i, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value)
                    && UnityGraphicsApis.TryFromDeviceType((int)System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value), out UnityGraphicsApi? api))
                {
                    apis.Add(api.Value);
                }
            }

            result[platform] = apis.ToImmutable();
        }

        return result.ToImmutable();
    }

    /// <summary><c>compilerSettings</c> から、DXC にした API を読む。</summary>
    /// <param name="lines">ファイルの行。</param>
    /// <returns>API。</returns>
    /// <remarks>
    /// <code>
    /// compilerSettings:
    /// - graphicsAPI: 18
    ///   compilerToolchainOverride: 2
    /// </code>
    /// <c>compilerToolchainOverride</c> は 1 が FXC、2 が DXC。
    /// </remarks>
    internal static IEnumerable<UnityGraphicsApi> ReadDxcBackendApis(string[] lines)
    {
        int? deviceType = null;

        foreach (string raw in lines)
        {
            string line = raw.Trim().TrimStart('-').Trim();

            if (line.StartsWith("graphicsAPI:", StringComparison.Ordinal))
            {
                deviceType = int.TryParse(line["graphicsAPI:".Length..].Trim(), CultureInfo.InvariantCulture, out int value) ? value : null;
            }
            else if (line.StartsWith("compilerToolchainOverride:", StringComparison.Ordinal))
            {
                if (deviceType is { } type
                    && line["compilerToolchainOverride:".Length..].Trim() == "2"
                    && UnityGraphicsApis.TryFromDeviceType(type, out UnityGraphicsApi? api))
                {
                    yield return api.Value;
                }

                deviceType = null;
            }
        }
    }

    /// <summary>ファイルの行を読む。読めなければ空。</summary>
    /// <returns>行。</returns>
    private static string[] ReadLines(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllLines(path) : [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>フォルダーのファイルを列挙する。無いか読めなければ空。</summary>
    /// <param name="directory">フォルダー。</param>
    /// <param name="pattern">名前の型。</param>
    /// <returns>パス。</returns>
    private static IEnumerable<string> SafeEnumerate(string directory, string pattern)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetFiles(directory, pattern) : [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }
}
