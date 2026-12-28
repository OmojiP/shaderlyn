using System.Collections.Immutable;

namespace Shaderlyn.Unreal;

/// <summary>エンジンとプロジェクトの ini に書かれた、コンソール変数の値を読む。</summary>
/// <remarks>
/// C++ のコンソール変数の既定値は、エンジンの <c>BaseEngine.ini</c>、エンジンの Windows 設定、プロジェクトの <c>DefaultEngine.ini</c>、プロジェクトの Windows 設定の順に上書きされる。
/// 解析では PC の DX12 を想定し、結果をグローバルマクロやパーミュテーションの判定に使う。
/// </remarks>
public static class UnrealConsoleVariables
{
    /// <summary>作業用の色空間の設定 (<c>/Script/Engine.RendererSettings</c>) のキー。</summary>
    internal const string WorkingColorSpaceKey = "WorkingColorSpaceChoice";

    /// <summary>コンソール変数を書く節。</summary>
    private static readonly string[] Sections =
    [
        "/Script/Engine.RendererSettings",
        "/Script/Engine.RendererOverrideSettings",
        "SystemSettings",
        "ConsoleVariables",
    ];

    /// <summary>ini に書かれたコンソール変数の値を読む。</summary>
    /// <param name="engineDirectory">エンジンのフォルダー (<c>…/UE_5.5/Engine</c>)。</param>
    /// <param name="projectDirectory">プロジェクトのフォルダー。無ければ <see langword="null"/>。</param>
    /// <returns>コンソール変数の名前 (大文字と小文字を区別しない) から値。</returns>
    public static ImmutableDictionary<string, string> ReadOverrides(string engineDirectory, string? projectDirectory)
    {
        ArgumentNullException.ThrowIfNull(engineDirectory);

        ImmutableDictionary<string, string>.Builder values = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in IniFiles(engineDirectory, projectDirectory))
        {
            Read(file, values);
        }

        return values.ToImmutable();
    }

    /// <summary>読む ini を、優先の低い順に並べる。</summary>
    /// <param name="engineDirectory">エンジンのフォルダー。</param>
    /// <param name="projectDirectory">プロジェクトのフォルダー。無ければ <see langword="null"/>。</param>
    /// <returns>ini のパス。無いファイルも含む。</returns>
    internal static IEnumerable<string> IniFiles(string engineDirectory, string? projectDirectory)
    {
        yield return Path.Combine(engineDirectory, "Config", "BaseEngine.ini");
        yield return Path.Combine(engineDirectory, "Config", "Windows", "BaseWindowsEngine.ini");
        yield return Path.Combine(engineDirectory, "Config", "Windows", "WindowsEngine.ini");

        if (projectDirectory is not null)
        {
            yield return Path.Combine(projectDirectory, "Config", "DefaultEngine.ini");
            yield return Path.Combine(projectDirectory, "Config", "Windows", "WindowsEngine.ini");
        }
    }

    /// <summary>ini を 1 つ読み、コンソール変数の節の値を足す。</summary>
    private static void Read(string file, ImmutableDictionary<string, string>.Builder values)
    {
        IEnumerable<string> lines;

        try
        {
            lines = File.ReadAllLines(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        bool inSection = false;

        foreach (string raw in lines)
        {
            string line = raw.Trim();

            if (line.StartsWith('['))
            {
                inSection = line.EndsWith(']') && Sections.Contains(line[1..^1], StringComparer.OrdinalIgnoreCase);
                continue;
            }

            int equals = line.IndexOf('=', StringComparison.Ordinal);

            // 配列の書き方 (+Key=、-Key=) と、コメント (;) は読まない。
            if (!inSection || equals <= 0 || line[0] is ';' or '+' or '-' or '.' or '!')
            {
                continue;
            }

            string key = line[..equals].Trim();

            // コンソール変数は r.Substrate のように、名前に点を含む。設定の項目 (MaxSkinBones) は読まない。
            // 作業用の色空間だけは、WORKING_COLOR_SPACE_IS_SRGB を決めるために読み込む。
            if (key.Contains('.', StringComparison.Ordinal) || key.Equals(WorkingColorSpaceKey, StringComparison.OrdinalIgnoreCase))
            {
                values[key] = line[(equals + 1)..].Trim().Trim('"');
            }
        }
    }
}
