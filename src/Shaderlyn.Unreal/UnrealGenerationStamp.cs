using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Shaderlyn.Unreal;

/// <summary><c>--unreal-generate</c> が読んだ ini と C++ の記録。生成した後に変わったかを確認するのに使う。</summary>
/// <remarks>
/// 設定だけを変更して生成し直さないと、古いマクロで解析してしまう。
/// 少数の ini は内容のハッシュ、多数の C++ ファイルはパス・更新日時・サイズで照合する。
/// UE 5.5 では、後者は内容の読み込みに約 100 秒かかるところを約 2 秒で確認できた。
/// </remarks>
public static class UnrealGenerationStamp
{
    /// <summary>記録のファイルの名前。生成物のフォルダーの直下に置く。</summary>
    public const string FileName = "ShaderlynGenerationStamp.tsv";

    /// <summary>記録の形式の版。形式を変えたら上げる。</summary>
    private const string FormatVersion = "2";

    /// <summary>読んだ ini と C++ を記録する。</summary>
    /// <param name="outputDirectory">生成物のフォルダー。</param>
    /// <param name="engineDirectory">エンジンのフォルダー。</param>
    /// <param name="projectDirectory">プロジェクトのフォルダー。無ければ <see langword="null"/>。</param>
    /// <param name="sourceRoots">C++ を探したフォルダー。</param>
    /// <param name="shaderPlatform">C++ を評価したシェーダープラットフォーム。</param>
    public static void Write(
        string outputDirectory,
        string engineDirectory,
        string? projectDirectory,
        IEnumerable<string> sourceRoots,
        string shaderPlatform = UnrealShaderLanguageVersions.DefaultShaderPlatform)
    {
        ArgumentNullException.ThrowIfNull(outputDirectory);
        ArgumentNullException.ThrowIfNull(engineDirectory);
        ArgumentNullException.ThrowIfNull(sourceRoots);

        StringBuilder builder = new();
        builder.AppendLine("# Shaderlyn が --unreal-generate のときに読み込んだ ini と C++ の記録。解析を始めるときに、生成した後に変わったかを確認する。");
        builder.Append("version\t").AppendLine(FormatVersion);
        builder.Append("platform\t").AppendLine(shaderPlatform);

        foreach (string ini in IniFiles(engineDirectory, projectDirectory))
        {
            builder.Append("ini\t").Append(ini).Append('\t').AppendLine(HashFile(ini));
        }

        ImmutableArray<string> roots = [.. sourceRoots.Select(Path.GetFullPath)];

        for (int i = 0; i < roots.Length; i++)
        {
            builder.Append("root\t").AppendLine(roots[i]);

            foreach ((string relative, long ticks, long length) in EnumerateSources(roots[i]).OrderBy(f => f.Relative, StringComparer.Ordinal))
            {
                builder.Append(CultureInfo.InvariantCulture, $"file\t{i}\t{relative}\t{ticks}\t{length}").AppendLine();
            }
        }

        File.WriteAllText(Path.Combine(outputDirectory, FileName), builder.ToString());
    }

    /// <summary>C++ を評価したシェーダープラットフォームを読む。</summary>
    /// <param name="generatedDirectory">生成物のフォルダー。</param>
    /// <returns>シェーダープラットフォーム。記録が無ければ <c>PCD3D_SM6</c>。</returns>
    public static string ReadShaderPlatform(string generatedDirectory)
    {
        ArgumentNullException.ThrowIfNull(generatedDirectory);

        try
        {
            string path = Path.Combine(generatedDirectory, FileName);

            // platform は ini より前に書く。C++ の一覧は数万行あるので読まない。
            foreach (string line in File.Exists(path) ? File.ReadLines(path).Take(4) : [])
            {
                if (line.Split('\t') is ["platform", var platform])
                {
                    return platform;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 読めない記録は、記録が無いものとして扱う。
        }

        return UnrealShaderLanguageVersions.DefaultShaderPlatform;
    }

    /// <summary>生成した後に ini と C++ が変わったかを確認する。</summary>
    /// <param name="generatedDirectory">生成物のフォルダー (設定の <c>unreal: generated</c>)。</param>
    /// <param name="shaderPlatform">解析するシェーダープラットフォーム。生成したときと違えば、生成し直すように伝える。</param>
    /// <returns>確かめた結果。生成物のフォルダーが無ければ <see langword="null"/>。</returns>
    public static UnrealGenerationStaleness? Check(string generatedDirectory, string shaderPlatform = UnrealShaderLanguageVersions.DefaultShaderPlatform)
    {
        ArgumentNullException.ThrowIfNull(generatedDirectory);

        if (!Directory.Exists(generatedDirectory))
        {
            return null;
        }

        string path = Path.Combine(generatedDirectory, FileName);
        string[] lines;

        try
        {
            lines = File.Exists(path) ? File.ReadAllLines(path) : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            lines = [];
        }

        if (!lines.Any(line => line == $"version\t{FormatVersion}"))
        {
            return new UnrealGenerationStaleness { HasRecord = false };
        }

        string generatedPlatform = ReadShaderPlatform(generatedDirectory);

        List<string> changedIni = [];
        List<string> roots = [];
        Dictionary<(int Root, string Relative), (long Ticks, long Length)> recorded = [];

        foreach (string line in lines)
        {
            string[] fields = line.Split('\t');

            switch (fields[0])
            {
                case "ini" when fields.Length == 3:
                    if (HashFile(fields[1]) != fields[2])
                    {
                        changedIni.Add(fields[1]);
                    }

                    break;

                case "root" when fields.Length == 2:
                    roots.Add(fields[1]);
                    break;

                case "file" when fields.Length == 5
                                 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int root)
                                 && long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
                                 && long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long length):
                    recorded[(root, fields[2])] = (ticks, length);
                    break;
            }
        }

        int changed = 0;
        int added = 0;
        HashSet<(int, string)> seen = [];

        for (int i = 0; i < roots.Count; i++)
        {
            foreach ((string relative, long ticks, long length) in EnumerateSources(roots[i]))
            {
                seen.Add((i, relative));

                if (!recorded.TryGetValue((i, relative), out (long Ticks, long Length) before))
                {
                    added++;
                }
                else if (before != (ticks, length))
                {
                    changed++;
                }
            }
        }

        return new UnrealGenerationStaleness
        {
            HasRecord = true,
            OtherShaderPlatform = generatedPlatform == shaderPlatform ? null : (generatedPlatform, shaderPlatform),
            ChangedIniFiles = [.. changedIni],
            ChangedSourceFiles = changed,
            AddedSourceFiles = added,
            RemovedSourceFiles = recorded.Keys.Count(key => !seen.Contains(key)),
        };
    }

    /// <summary>生成が読む ini (コンソール変数の ini と、プラットフォームの設定)。</summary>
    private static IEnumerable<string> IniFiles(string engineDirectory, string? projectDirectory)
    {
        foreach (string ini in UnrealConsoleVariables.IniFiles(engineDirectory, projectDirectory))
        {
            yield return Path.GetFullPath(ini);
        }

        string config = Path.Combine(engineDirectory, "Config");

        if (Directory.Exists(config))
        {
            foreach (string ini in Directory.EnumerateFiles(config, "DataDrivenPlatformInfo.ini", SearchOption.AllDirectories)
                         .Order(StringComparer.OrdinalIgnoreCase))
            {
                yield return Path.GetFullPath(ini);
            }
        }
    }

    /// <summary>ファイルの中身のハッシュ。無ければ <c>-</c>。</summary>
    private static string HashFile(string path)
    {
        try
        {
            return File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "-";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "-";
        }
    }

    /// <summary>フォルダーの下の C++ のファイル (<see cref="UnrealUniformBufferGenerator.IsSourceFile"/>)。</summary>
    private static IEnumerable<(string Relative, long Ticks, long Length)> EnumerateSources(string root)
    {
        if (!Directory.Exists(root))
        {
            yield break;
        }

        EnumerationOptions options = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

        foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("*.*", options))
        {
            if (UnrealUniformBufferGenerator.IsSourceFile(file.FullName))
            {
                yield return (Path.GetRelativePath(root, file.FullName), file.LastWriteTimeUtc.Ticks, file.Length);
            }
        }
    }
}

/// <summary>生成した後に ini と C++ が変わったかを確かめた結果 (<see cref="UnrealGenerationStamp.Check"/>)。</summary>
public sealed class UnrealGenerationStaleness
{
    /// <summary>記録があったか。この版より前の Shaderlyn で生成したものには無い。</summary>
    public required bool HasRecord { get; init; }

    /// <summary>生成したときと解析するときのシェーダープラットフォーム。同じなら <see langword="null"/>。</summary>
    public (string Generated, string Analyzed)? OtherShaderPlatform { get; init; }

    /// <summary>中身が変わった ini (消えたものと、新しくできたものも含む)。</summary>
    public ImmutableArray<string> ChangedIniFiles { get; init; } = [];

    /// <summary>更新日時か大きさが変わった C++ のファイルの数。</summary>
    public int ChangedSourceFiles { get; init; }

    /// <summary>増えた C++ のファイルの数。</summary>
    public int AddedSourceFiles { get; init; }

    /// <summary>消えた C++ のファイルの数。</summary>
    public int RemovedSourceFiles { get; init; }

    /// <summary>生成し直したほうがよいか。記録が無いときも <see langword="true"/>。</summary>
    public bool IsStale => !HasRecord || OtherShaderPlatform is not null || !ChangedIniFiles.IsEmpty || ChangedSourceFiles + AddedSourceFiles + RemovedSourceFiles > 0;

    /// <summary>利用者に伝える文。生成し直さなくてよければ <see langword="null"/>。</summary>
    /// <returns>文。</returns>
    public string? Describe()
    {
        if (!IsStale)
        {
            return null;
        }

        if (!HasRecord)
        {
            return string.Join(
                Environment.NewLine,
                "Unreal の生成物に、前回の --unreal-generate で読み込んだ ini と C++ の記録がありません。",
                "--unreal-generate をやり直すと、ini や C++ の変更を検出できるようになります。");
        }

        List<string> reasons = [];

        if (OtherShaderPlatform is { } platforms)
        {
            reasons.Add($"シェーダープラットフォームが変更されました ({platforms.Generated} → {platforms.Analyzed})");
        }

        if (!ChangedIniFiles.IsEmpty)
        {
            reasons.Add($"ini が変更されました ({string.Join(", ", ChangedIniFiles.Select(Path.GetFileName))})");
        }

        List<string> sources = [];

        if (ChangedSourceFiles > 0)
        {
            sources.Add($"変更 {ChangedSourceFiles} 件");
        }

        if (AddedSourceFiles > 0)
        {
            sources.Add($"追加 {AddedSourceFiles} 件");
        }

        if (RemovedSourceFiles > 0)
        {
            sources.Add($"削除 {RemovedSourceFiles} 件");
        }

        if (sources.Count > 0)
        {
            reasons.Add($"C++ ファイルが変更されました ({string.Join("、", sources)})");
        }

        // 1 行に 1 つずつ並べる。CLI でも VS Code の通知でも読みやすい。
        return string.Join(
            Environment.NewLine,
            ["前回の --unreal-generate から変更が検出されました。", .. reasons.Select(reason => reason + "。"), "変更を解析に反映する場合は --unreal-generate をやり直してください。"]);
    }
}
