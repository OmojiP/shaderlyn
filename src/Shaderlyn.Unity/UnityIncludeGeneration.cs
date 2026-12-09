using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shaderlyn.Unity;

// --unity-generate が書き出すパッケージ 1 つ。
// Name はパッケージの名前 (com.unity.render-pipelines.universal)。
// Source は出どころ (packages-lock.json の source。registry / git / builtin など)。
// SourceDirectory は写す元のフォルダー。
// OutputDirectory は書き出すフォルダーの中での置き場所 (Library/PackageCache/com.unity.…@d9aadd996b24)。区切りは /。
// License はライセンスの名前。見分けられなければ null。
// LicenseNote はライセンスについての補足 (LICENSE が無いなど)。無ければ null。
// Files は写すファイル (元のフォルダーからの相対。区切りは /)。
// Bytes は写すファイルの大きさの合計。
internal sealed record UnityGeneratedPackage(
    string Name,
    string Source,
    string SourceDirectory,
    string OutputDirectory,
    string? License,
    string? LicenseNote,
    ImmutableArray<string> Files,
    long Bytes);

// --unity-generate で書き出すものの一覧。書き出す前に利用者に見せて確かめる。
// Packages は書き出すパッケージ。シェーダーのファイルを持たないものは含まない。
// CgIncludesDirectory はUnity Editor のヘッダのフォルダー。Editor が見つからなければ null。
// CgIncludesFiles はEditor のヘッダのフォルダーのファイル (相対)。
// MissingPackages はpackages-lock.json にあるが、実体が見つからなかったパッケージ (名前と出どころ)。
// ProjectEditorVersion はプロジェクトの ProjectVersion.txt のバージョン。読めなければ null。
// LockHash はpackages-lock.json のハッシュ。無ければ null。
internal sealed record UnityGenerationPlan(
    ImmutableArray<UnityGeneratedPackage> Packages,
    string? CgIncludesDirectory,
    ImmutableArray<string> CgIncludesFiles,
    ImmutableArray<(string Name, string Source)> MissingPackages,
    string? ProjectEditorVersion,
    string? LockHash)
{
    // 書き出すファイルの数。
    public int FileCount => Packages.Sum(p => p.Files.Length) + CgIncludesFiles.Length;

    // 書き出すファイルの大きさの合計。
    public long Bytes => Packages.Sum(p => p.Bytes) + CgIncludesFiles.Sum(f => new FileInfo(Path.Combine(CgIncludesDirectory!, f)).Length);
}

// Unity のプロジェクトの Library と Unity Editor から、シェーダーの解析に要るヘッダだけを書き出す (--unity-generate)。
// GitHub のホストランナーには、プロジェクトの Library も Unity Editor も無い。
// パッケージのヘッダ (Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl など) とEditor のヘッダ (UnityCG.cginc など) を読めないので、セルフホストランナーでしか解析できなかった。
// 手元で要るものだけを書き出してリポジトリに入れれば、ホストランナーでも解析できる。
// 書き出すフォルダーの中は、Editor のデータフォルダーとプロジェクトの Library と同じ形にする(Editor/Data/Resources/CGIncludes、Editor/Data/Resources/PackageManager/BuiltInPackages、Library/PackageCache)。
// 解析では、本物が見つからないときに、そのフォルダーを代わりに渡すだけで今の解決器がそのまま読める。
// 写すのは、取り込まれうる拡張子のファイル (IncludableExtensions) と、package.json、ライセンスの表示 (LICENSE.md と Third Party Notices.md) だけである。
// Unity のパッケージの多くは Unity Companion License で、写しにライセンスと著作権の表示を添えることを求める (5 項)。
// Library/PackageCache は URP のプロジェクトで 1.5 GB あるが、写すものは数 MB になる。
// 記録 (RecordFileName) にはマシンに依存するパスを書かない。 書き出したものはリポジトリに入れて、ほかのマシンで読む。
internal static class UnityIncludeGeneration
{
    // 記録のファイルの名前。書き出すフォルダーの直下に置く。
    public const string RecordFileName = "ShaderlynUnityGeneration.tsv";

    // 記録の形式のバージョン。形式を変えたら上げる。
    private const string FormatVersion = "1";

    // 書き出すフォルダーの中の、Editor のデータフォルダーの置き場所。
    public const string EditorDataDirectory = "Editor/Data";

    // 書き出すフォルダーの中の、プロジェクトの Library/PackageCache の置き場所。
    public const string PackageCacheDirectory = "Library/PackageCache";

    // 書き出すフォルダーの中の、Editor のヘッダの置き場所。
    private const string CgIncludesOutputDirectory = "Editor/Data/Resources/CGIncludes";

    // 書き出すフォルダーの中の、Editor の同梱パッケージの置き場所。
    private const string BuiltInPackagesOutputDirectory = "Editor/Data/Resources/PackageManager/BuiltInPackages";

    // #include で取り込まれうるファイルの拡張子。
    private static readonly HashSet<string> IncludableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".hlsl", ".hlsli", ".cginc", ".cg", ".glslinc", ".glsl", ".inc", ".h",
    };

    // 書き出すものを決める。何も書かない。
    // projectDirectory はUnity のプロジェクトのルート。
    // editorDataDirectory はUnity Editor のデータフォルダー。見つからなければ null。
    // cgIncludesDirectory はEditor のヘッダのフォルダー。見つからなければ null。
    // 書き出すものの一覧。
    // Packages/packages-lock.json があれば、そこに並ぶパッケージを、出どころ (source) ごとの置き場所から写す。
    // registry と git は Library/PackageCache/<名前>@<ハッシュ>、builtin は Editor の同梱パッケージから。
    // embedded (プロジェクトの Packages の下) はリポジトリにあるので写さない。local (file: で参照するもの) は、解析も読まないので写さない。
    // lock が無ければ、Library/PackageCache と同梱パッケージのうち、シェーダーのファイルを持つものを全部写す。
    public static UnityGenerationPlan Plan(string projectDirectory, string? editorDataDirectory, string? cgIncludesDirectory)
    {
        ArgumentNullException.ThrowIfNull(projectDirectory);

        string packageCache = Path.Combine(projectDirectory, "Library", "PackageCache");
        string? builtInPackages = editorDataDirectory is null
            ? null
            : Path.Combine(editorDataDirectory, "Resources", "PackageManager", "BuiltInPackages");
        string lockPath = Path.Combine(projectDirectory, "Packages", "packages-lock.json");

        List<UnityGeneratedPackage> packages = [];
        List<(string Name, string Source)> missing = [];

        if (ReadLock(lockPath) is { } locked)
        {
            foreach ((string name, string source) in locked)
            {
                string? directory = source switch
                {
                    "registry" or "git" => FindPackageCacheDirectory(packageCache, name),
                    // Unity 6.3 などは同梱パッケージも Library/PackageCache に展開し、解析はそちらを先に読む。あれば同じものを写す。
                    "builtin" => FindPackageCacheDirectory(packageCache, name)
                                 ?? (builtInPackages is not null && Directory.Exists(Path.Combine(builtInPackages, name)) ? Path.Combine(builtInPackages, name) : null),
                    _ => string.Empty,
                };

                // com.unity.modules.* はエンジンの機能で、フォルダーを持たない。
                if (directory is null && !name.StartsWith("com.unity.modules.", StringComparison.Ordinal))
                {
                    missing.Add((name, source));
                }
                else if (directory is { Length: > 0 } && Describe(name, source, directory, OutputDirectoryOf(source, directory)) is { } package)
                {
                    packages.Add(package);
                }
            }
        }
        else
        {
            foreach (string directory in EnumerateDirectories(packageCache))
            {
                string folder = Path.GetFileName(directory);
                int at = folder.IndexOf('@', StringComparison.Ordinal);

                if (Describe(at > 0 ? folder[..at] : folder, "registry", directory, $"{PackageCacheDirectory}/{folder}") is { } package)
                {
                    packages.Add(package);
                }
            }

            foreach (string directory in builtInPackages is null ? [] : EnumerateDirectories(builtInPackages))
            {
                string name = Path.GetFileName(directory);

                if (!packages.Any(p => p.Name == name) && Describe(name, "builtin", directory, $"{BuiltInPackagesOutputDirectory}/{name}") is { } package)
                {
                    packages.Add(package);
                }
            }
        }

        ImmutableArray<string> cgIncludes = cgIncludesDirectory is not null && Directory.Exists(cgIncludesDirectory)
            ? [.. EnumerateFiles(cgIncludesDirectory).Select(f => Relative(cgIncludesDirectory, f)).Order(StringComparer.Ordinal)]
            : [];

        return new UnityGenerationPlan(
            [.. packages.OrderBy(p => p.Name, StringComparer.Ordinal)],
            cgIncludes.IsEmpty ? null : cgIncludesDirectory,
            cgIncludes,
            [.. missing],
            ReadProjectEditorVersion(projectDirectory),
            File.Exists(lockPath) ? HashFile(lockPath) : null);

        // 写す元と同じ置き場所に書き出す (Library/PackageCache から写したものは Library/PackageCache へ)。
        string OutputDirectoryOf(string source, string directory)
            => source == "builtin" && !IsUnder(directory, packageCache)
                ? $"{BuiltInPackagesOutputDirectory}/{Path.GetFileName(directory)}"
                : $"{PackageCacheDirectory}/{Path.GetFileName(directory)}";

        static bool IsUnder(string path, string root)
            => Path.GetFullPath(path).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // 書き出す。前に書き出したもの (RecordFileName のあるフォルダー) は、消してから書き直す。
    // plan は書き出すもの (Plan)。
    // outputDirectory は書き出す先。
    // InvalidOperationException が発生する場合は 書き出す先に、記録の無いファイルがある (ほかのものを消さないため)。
    public static void Write(UnityGenerationPlan plan, string outputDirectory)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(outputDirectory);

        if (Directory.Exists(outputDirectory) && Directory.EnumerateFileSystemEntries(outputDirectory).Any())
        {
            if (!File.Exists(Path.Combine(outputDirectory, RecordFileName)))
            {
                throw new InvalidOperationException(
                    $"{outputDirectory} には、--unity-generate で書き出していないファイルがあります。空のフォルダーか、新しいフォルダーを指定してください。");
            }

            // 前に書き出したものを消す。パッケージを上げると古いフォルダー (名前@古いハッシュ) が残るため。
            foreach (string owned in new[] { "Editor", "Library" })
            {
                string path = Path.Combine(outputDirectory, owned);

                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
        }

        Directory.CreateDirectory(outputDirectory);

        foreach (UnityGeneratedPackage package in plan.Packages)
        {
            foreach (string file in package.Files)
            {
                Copy(Path.Combine(package.SourceDirectory, file), Path.Combine(outputDirectory, package.OutputDirectory, file));
            }
        }

        if (plan.CgIncludesDirectory is { } cgIncludes)
        {
            foreach (string file in plan.CgIncludesFiles)
            {
                Copy(Path.Combine(cgIncludes, file), Path.Combine(outputDirectory, CgIncludesOutputDirectory, file));
            }
        }

        File.WriteAllText(Path.Combine(outputDirectory, RecordFileName), CreateRecord(plan));
    }

    // 書き出したものが、今のプロジェクトと合っているかを確認する。
    // generatedDirectory は書き出したフォルダー (設定の unity: generated)。
    // projectDirectory はUnity のプロジェクトのルート。
    // 合っていなければ、利用者に伝える文。合っていれば null。
    // 比べるのは、ProjectVersion.txt の Unity のバージョンと、packages-lock.json の中身 (リポジトリにあるので CI でも比べられる)、それに本物の Library/PackageCache があれば、書き出したパッケージのフォルダーの名前 (名前@ハッシュ)。
    // 手元で Unity かパッケージを上げたのに書き出し直さずにコミットすると、CI だけが古いヘッダで解析する。手元で解析したときに気づけるようにする。
    public static string? DescribeMismatch(string generatedDirectory, string projectDirectory)
    {
        ArgumentNullException.ThrowIfNull(generatedDirectory);
        ArgumentNullException.ThrowIfNull(projectDirectory);

        string[] lines;

        try
        {
            string path = Path.Combine(generatedDirectory, RecordFileName);
            lines = File.Exists(path) ? File.ReadAllLines(path) : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            lines = [];
        }

        if (!lines.Contains($"version\t{FormatVersion}"))
        {
            return $"unity: generated のフォルダー ({generatedDirectory}) に、--unity-generate で書き出したファイルがありません。"
                + "Library や Unity Editor が存在しないところで解析する場合は、--unity-generate で書き出してください。";
        }

        List<string> reasons = [];
        string? recordedVersion = Value("project-version");
        string? currentVersion = ReadProjectEditorVersion(projectDirectory);

        if (recordedVersion != currentVersion)
        {
            reasons.Add($"Unity のバージョンが変わりました (書き出したとき {recordedVersion ?? "不明"}、今 {currentVersion ?? "不明"})。");
        }

        string lockPath = Path.Combine(projectDirectory, "Packages", "packages-lock.json");
        string? currentLock = File.Exists(lockPath) ? HashFile(lockPath) : null;

        if (Value("packages-lock") != currentLock)
        {
            reasons.Add("Packages/packages-lock.json が変わりました。");
        }

        // 本物の Library/PackageCache があれば、書き出したパッケージのフォルダー (名前@ハッシュ) が今もあるかを見る。
        string packageCache = Path.Combine(projectDirectory, "Library", "PackageCache");

        if (Directory.Exists(packageCache))
        {
            string[] changed =
            [
                .. lines
                    .Select(line => line.Split('\t'))
                    .Where(fields => fields.Length >= 4 && fields[0] == "package" && fields[3].StartsWith(PackageCacheDirectory + "/", StringComparison.Ordinal))
                    .Where(fields => !Directory.Exists(Path.Combine(packageCache, fields[3][(PackageCacheDirectory.Length + 1)..])))
                    .Select(fields => fields[1]),
            ];

            if (changed.Length > 0)
            {
                reasons.Add($"Library/PackageCache のパッケージが変わりました ({string.Join(", ", changed)})。");
            }
        }

        return reasons.Count == 0
            ? null
            : $"--unity-generate で書き出したファイル ({generatedDirectory}) が、プロジェクトと合っていません。{string.Join(string.Empty, reasons)}"
              + "--unity-generate で書き出し直してください。";

        string? Value(string key)
            => lines.Select(line => line.Split('\t')).FirstOrDefault(fields => fields.Length == 2 && fields[0] == key)?[1];
    }

    // 記録の中身を作る。
    private static string CreateRecord(UnityGenerationPlan plan)
    {
        StringBuilder builder = new();
        builder.AppendLine("# Shaderlyn が --unity-generate のときに書き出したファイルの記録。解析を始めるときに、プロジェクトと合っているかを確認する。");
        builder.Append("version\t").AppendLine(FormatVersion);

        if (plan.ProjectEditorVersion is { } editorVersion)
        {
            builder.Append("project-version\t").AppendLine(editorVersion);
        }

        if (plan.LockHash is { } lockHash)
        {
            builder.Append("packages-lock\t").AppendLine(lockHash);
        }

        if (plan.CgIncludesDirectory is not null)
        {
            builder.Append(CultureInfo.InvariantCulture, $"cgincludes\t{plan.CgIncludesFiles.Length}").AppendLine();
        }

        foreach (UnityGeneratedPackage package in plan.Packages)
        {
            builder.Append(CultureInfo.InvariantCulture, $"package\t{package.Name}\t{package.Source}\t{package.OutputDirectory}\t{package.License ?? "?"}\t{package.Files.Length}").AppendLine();
        }

        return builder.ToString();
    }

    // パッケージ 1 つの、写すファイルとライセンスを調べる。シェーダーのファイルが無ければ null。
    private static UnityGeneratedPackage? Describe(string name, string source, string directory, string outputDirectory)
    {
        List<string> files = [];
        long bytes = 0;

        foreach (string file in EnumerateFiles(directory))
        {
            if (IncludableExtensions.Contains(Path.GetExtension(file)) && !IsHiddenFromUnity(Relative(directory, file)))
            {
                files.Add(Relative(directory, file));
                bytes += new FileInfo(file).Length;
            }
        }

        if (files.Count == 0)
        {
            return null;
        }

        // ライセンスの表示と package.json は、パッケージの直下のものを添える。
        foreach (string file in EnumerateTopFiles(directory))
        {
            string fileName = Path.GetFileName(file);

            if (fileName.Equals("package.json", StringComparison.OrdinalIgnoreCase) || IsNotice(fileName))
            {
                files.Add(fileName);
                bytes += new FileInfo(file).Length;
            }
        }

        (string? license, string? note) = DetectLicense(directory);
        return new UnityGeneratedPackage(name, source, directory, outputDirectory, license, note, [.. files.Order(StringComparer.Ordinal)], bytes);
    }

    // Unity がアセットとして扱わないフォルダーの下か。名前が ~ で終わるか . で始まるフォルダー(Documentation~、C++ のソースを置いた COMIntegration~ など)。
    private static bool IsHiddenFromUnity(string relativePath)
        => relativePath.Split('/')[..^1].Any(folder => folder.EndsWith('~') || folder.StartsWith('.'));

    // ライセンスの表示のファイルか (LICENSE.md / LICENSE / LICENSE.txt / Third Party Notices.md)。
    private static bool IsNotice(string fileName)
        => !fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
           && (Path.GetFileNameWithoutExtension(fileName).Equals("LICENSE", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("Third Party Notices", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("Third-Party Notices", StringComparison.OrdinalIgnoreCase));

    // パッケージのライセンスを見分ける。LICENSE の中身を見て、見分けられなければ package.json の license を使う。
    // ライセンスの名前と補足。見分けられなければ名前は null。
    private static (string? License, string? Note) DetectLicense(string directory)
    {
        string? licenseFile = EnumerateTopFiles(directory)
            .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals("LICENSE", StringComparison.OrdinalIgnoreCase));

        if (licenseFile is not null && Classify(ReadText(licenseFile)) is { } known)
        {
            return (known, null);
        }

        if (ReadPackageLicense(Path.Combine(directory, "package.json")) is { } declared)
        {
            return (declared, null);
        }

        return (null, licenseFile is null ? "LICENSE が存在しない" : "LICENSE を見分けられない");

        static string? Classify(string? text)
            => text is null ? null
                : text.Contains("Unity Companion License", StringComparison.OrdinalIgnoreCase) ? "Unity Companion License"
                : text.Contains("Unity Package Distribution License", StringComparison.OrdinalIgnoreCase) ? "Unity Package Distribution License"
                : text.Contains("Apache License", StringComparison.OrdinalIgnoreCase) ? "Apache-2.0"
                : text.Contains("MIT License", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("Permission is hereby granted, free of charge", StringComparison.OrdinalIgnoreCase) ? "MIT"
                : text.Contains("Redistribution and use in source and binary forms", StringComparison.OrdinalIgnoreCase) ? "BSD"
                : null;
    }

    // package.json の license を読む。
    private static string? ReadPackageLicense(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("license", out JsonElement license) && license.ValueKind == JsonValueKind.String
                ? license.GetString()
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // packages-lock.json の依存の名前と出どころを読む。読めなければ null。
    private static List<(string Name, string Source)>? ReadLock(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));

            if (!document.RootElement.TryGetProperty("dependencies", out JsonElement dependencies) || dependencies.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            List<(string, string)> packages = [];

            foreach (JsonProperty dependency in dependencies.EnumerateObject())
            {
                string source = dependency.Value.ValueKind == JsonValueKind.Object
                                && dependency.Value.TryGetProperty("source", out JsonElement value)
                                && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty;
                packages.Add((dependency.Name, source));
            }

            return packages;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // Library/PackageCache の中の、そのパッケージのフォルダー (名前@ハッシュ)。いくつかあれば新しいもの。
    private static string? FindPackageCacheDirectory(string packageCache, string name)
    {
        if (!Directory.Exists(packageCache))
        {
            return null;
        }

        string direct = Path.Combine(packageCache, name);

        return Directory.Exists(direct)
            ? direct
            : Directory.EnumerateDirectories(packageCache, $"{name}@*").OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
    }

    // ProjectSettings/ProjectVersion.txt の m_EditorVersion を読む。
    internal static string? ReadProjectEditorVersion(string projectDirectory)
    {
        string? text = ReadText(Path.Combine(projectDirectory, "ProjectSettings", "ProjectVersion.txt"));

        return text?
            .Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))?["m_EditorVersion:".Length..]
            .Trim();
    }

    // ファイルの中身のハッシュ (SHA-256 の 16 進)。改行の違い (CRLF と LF) は同じとみなす。
    internal static string HashFile(string path)
    {
        string text = (ReadText(path) ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static IEnumerable<string> EnumerateDirectories(string directory)
        => Directory.Exists(directory) ? Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal) : [];

    private static IEnumerable<string> EnumerateTopFiles(string directory)
        => Directory.Exists(directory) ? Directory.EnumerateFiles(directory) : [];

    private static IEnumerable<string> EnumerateFiles(string directory)
        => Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            : [];
}
