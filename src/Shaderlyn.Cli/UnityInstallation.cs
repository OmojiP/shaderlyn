using System.Collections.Immutable;

namespace Shaderlyn.Cli;

// Unity Editor のインストール先を探す。
// --unity-editor を省略できるようにするための仕組みである。
// プロジェクトのパスさえ渡せば動くようにしておかないと、「オプションを 1 つ書き忘れたせいで検査が、何も伝えられないまま素通りしていた」という事故が起きる。
// 見つからないこと自体は、ここでは失敗にしない。Editor が無くても、プロジェクトの Library/PackageCache から引ければ解析は成立する。
// どちらからも引けず #include を 1 つも解決できなかった場合に、TOOL0004 のエラーとして報告される (docs/rules/TOOL0004.md)。
internal static class UnityInstallation
{
    // Editor のデータフォルダーを決め、どう決めたかも返す。
    // explicitPath は--unity-editor の指定。無ければ null。
    // projectPath は--unity-project の指定。無ければ null。
    // 決めた結果。
    // 解析が使う道 (SemanticsSetup.ResolveEditorDataPath) もこれを通る。環境の表示 (--env) が別の手順で決めると、表示と実際が食い違う。
    public static EditorDataLookup Lookup(string? explicitPath, string? projectPath)
    {
        ImmutableArray<string> roots = GetHubRoots();
        ImmutableArray<string> installed = ListInstalledVersions(roots);

        if (explicitPath is not null)
        {
            return new EditorDataLookup(explicitPath, EditorDataSource.Explicit, null, roots, installed);
        }

        string? version = projectPath is null ? null : ReadProjectEditorVersion(projectPath);

        if (version is not null)
        {
            foreach (string root in roots)
            {
                if (TryGetDataDirectory(Path.Combine(root, version)) is { } exact)
                {
                    return new EditorDataLookup(exact, EditorDataSource.ProjectVersion, version, roots, installed);
                }
            }
        }

        return FindNewestInstalledEditorData(roots) is { } newest
            ? new EditorDataLookup(
                newest,
                projectPath is null ? EditorDataSource.NewestInstalled : EditorDataSource.NewestInstalledInsteadOfProject,
                version,
                roots,
                installed)
            : new EditorDataLookup(null, EditorDataSource.NotFound, version, roots, installed);
    }

    // インストール済みの Editor のバージョンを、新しい順に並べる。
    // roots は探索するルート。
    // データフォルダーを持つもののバージョン名。
    private static ImmutableArray<string> ListInstalledVersions(ImmutableArray<string> roots)
    {
        List<string> versions = [];

        foreach (string root in roots)
        {
            try
            {
                versions.AddRange(Directory.EnumerateDirectories(root)
                    .Where(d => TryGetDataDirectory(d) is not null)
                    .Select(Path.GetFileName)
                    .OfType<string>());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 読めないルートは飛ばす。
            }
        }

        return [.. versions.OrderDescending(StringComparer.Ordinal)];
    }

    // Editor のデータフォルダーであることを確かめるための目印。
    // CGIncludes は Unity のシェーダーヘッダが置かれるフォルダーで、Editor のデータフォルダーにのみ存在する。置き場所は CgIncludesCandidates のどちらか。
    private const string DataDirectoryMarker = "CGIncludes";

    // データフォルダーの中の、CGIncludes の置き場所の候補。前にあるものを先に見る。
    // Unity 6.3.26f1 以降 (6.4 / 6.5 / 6.6 も) は Data/Resources/CGIncludes にあり、Data/CGIncludes は無い(2026-10-16 に 6000.3.26f1 / 6000.4.12f1 / 6000.5.11f1 / 6000.6.4f1 で確かめた。
    // 6000.2 までは Data/CGIncludes)。
    private static readonly string[][] CgIncludesCandidates = [[DataDirectoryMarker], ["Resources", DataDirectoryMarker]];

    // Editor のデータフォルダーから、Unity のシェーダーヘッダ (UnityCG.cginc など) のフォルダーを求める。
    // editorData はEditor のデータフォルダー。
    // 見つかったフォルダー。どこにも無ければ Data/CGIncludes (無いことを伝えるため)。
    public static string GetCgIncludesDirectory(string editorData)
    {
        ArgumentNullException.ThrowIfNull(editorData);

        foreach (string[] relative in CgIncludesCandidates)
        {
            string candidate = Path.Combine([editorData, .. relative]);

            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(editorData, DataDirectoryMarker);
    }

    // フォルダーが Editor のデータフォルダーかを、CGIncludes があるかで判定する。
    // candidate は調べるフォルダー。
    // データフォルダーなら true。
    private static bool IsDataDirectory(string candidate)
        => Directory.Exists(GetCgIncludesDirectory(candidate));

    // プロジェクトが使っている Unity Editor のデータフォルダーを探す。
    // projectPath はUnity プロジェクトのルート。
    // 見つかったデータフォルダー。見つからない場合は null。
    // プロジェクトが記録しているバージョンを優先して探し、見つからなければインストール済みの最も新しいバージョンで代用する。
    // シェーダーヘッダはマイナーバージョン間でほとんど変わらないため、厳密に一致しなくても解析の役には立つ。
    public static string? FindEditorDataForProject(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);

        return Lookup(null, projectPath).DataPath;
    }

    // インストール済みの Unity のうち、最も新しいもののデータフォルダーを探す。
    // 見つかったデータフォルダー。見つからない場合は null。
    public static string? FindNewestInstalledEditorData() => FindNewestInstalledEditorData(GetHubRoots());

    // ProjectSettings/ProjectVersion.txt から Editor のバージョンを読む。
    // projectPath はUnity プロジェクトのルート。
    // 読み取れたバージョン文字列。読めない場合は null。
    // ファイルの形式は m_EditorVersion: 6000.0.23f1 という行を含む YAML である。YAML パーサを持ち込むほどの内容ではないので、行の前方一致で読む。
    private static string? ReadProjectEditorVersion(string projectPath)
    {
        const string key = "m_EditorVersion:";
        string path = Path.Combine(projectPath, "ProjectSettings", "ProjectVersion.txt");

        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            foreach (string line in File.ReadLines(path))
            {
                if (line.StartsWith(key, StringComparison.Ordinal))
                {
                    string version = line[key.Length..].Trim();
                    return version.Length > 0 ? version : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    // Unity Hub がインストール先として使うフォルダーを、プラットフォームごとに列挙する。
    // 存在する探索ルート。
    private static ImmutableArray<string> GetHubRoots()
    {
        List<string> candidates = [];

        if (OperatingSystem.IsWindows())
        {
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unity", "Hub", "Editor"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.Add("/Applications/Unity/Hub/Editor");
        }
        else
        {
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Unity", "Hub", "Editor"));
        }

        return [.. candidates.Where(Directory.Exists)];
    }

    // 指定したルート群から最も新しい Editor のデータフォルダーを探す。
    // roots は探索するルート。
    // 見つかったデータフォルダー。無ければ null。
    private static string? FindNewestInstalledEditorData(ImmutableArray<string> roots)
    {
        foreach (string root in roots)
        {
            IEnumerable<string> versions;
            try
            {
                // バージョン名は 6000.0.23f1 のような形式で、辞書順の降順が新しい順とおおむね一致する。
                versions = Directory.EnumerateDirectories(root).OrderDescending(StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string version in versions)
            {
                if (TryGetDataDirectory(version) is { } data)
                {
                    return data;
                }
            }
        }

        return null;
    }

    // Editor のインストールフォルダーからデータフォルダーを求める。
    // editorRoot はEditor のインストールフォルダー。
    // データフォルダー。存在しない場合は null。
    // データフォルダーの位置はプラットフォームで異なる。Windows と Linux は Editor/Data、macOS は Unity.app/Contents である。
    private static string? TryGetDataDirectory(string editorRoot)
    {
        string[] candidates =
        [
            Path.Combine(editorRoot, "Editor", "Data"),
            Path.Combine(editorRoot, "Unity.app", "Contents"),
        ];

        foreach (string candidate in candidates)
        {
            if (IsDataDirectory(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    // 解析対象の上にある Unity プロジェクトを探す。
    // inputPaths は解析対象のパス。
    // 見つかったプロジェクトのルート。無ければ null。
    // ProjectSettings/ProjectVersion.txt と Assets があるフォルダーをプロジェクトとみなす。
    // 言語サーバーがワークスペースから推定するのと同じく、CLI も --unity-project が無ければこれを使う。
    internal static string? FindProjectAbove(ImmutableArray<string> inputPaths)
    {
        foreach (string input in inputPaths)
        {
            DirectoryInfo? directory;
            try
            {
                string full = Path.GetFullPath(input);
                directory = new DirectoryInfo(Directory.Exists(full) ? full : Path.GetDirectoryName(full) ?? full);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException)
            {
                continue;
            }

            for (; directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "ProjectSettings", "ProjectVersion.txt"))
                    && Directory.Exists(Path.Combine(directory.FullName, "Assets")))
                {
                    return directory.FullName;
                }
            }
        }

        return null;
    }
}

// Editor のデータフォルダーをどう決めたか。
internal enum EditorDataSource
{
    // --unity-editor で指定された。
    Explicit,

    // プロジェクトの ProjectVersion.txt と同じバージョンが見つかった。
    ProjectVersion,

    // プロジェクトのバージョンが見つからず、インストール済みの最新バージョンで代用した。
    NewestInstalledInsteadOfProject,

    // プロジェクトの指定が無く、インストール済みの最新バージョンを使った。
    NewestInstalled,

    // 見つからなかった。
    NotFound,
}

// Editor のデータフォルダーを決めた結果。
// DataPath はデータフォルダー。見つからなければ null。
// Source はどう決めたか。
// ProjectVersion はプロジェクトが記録しているバージョン。読めなければ null。
// HubRoots は探した Unity Hub のインストール先。
// InstalledVersions は見つかったインストール済みのバージョン。新しい順。
internal sealed record EditorDataLookup(
    string? DataPath,
    EditorDataSource Source,
    string? ProjectVersion,
    ImmutableArray<string> HubRoots,
    ImmutableArray<string> InstalledVersions);
