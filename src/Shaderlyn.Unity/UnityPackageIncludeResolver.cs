using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Unity;

// Unity のパッケージ参照形式の #include を解決する。
// Unity のシェーダーは他パッケージのヘッダを#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"という形で参照する。
// この Packages/ は実在するフォルダーではなく、Unity がパッケージの実体へ読み替える仮想的な接頭辞である。
// この解決器が無いと URP のシェーダーはほぼ解析できない。パッケージのヘッダが読めなければ TEXTURE2D をはじめとするマクロがすべて未定義のままになり、構文エラーの山になる。
// パッケージの実体は次の場所にある。
// プロジェクトの Library/PackageCache (バージョン付きの名前)
// プロジェクトの Packages (埋め込みパッケージ)
// Editor の Resources/PackageManager/BuiltInPackages (同梱パッケージ)
internal sealed class UnityPackageIncludeResolver : IIncludeResolver
{
    // Unity のパッケージ参照を表す接頭辞。
    private const string PackagePrefix = "Packages/";

    private readonly ImmutableArray<string> _packageRoots;

    // 解析は複数のファイルを並列に処理するため、1 つの解決器が同時に呼ばれる。
    // 通常の辞書では書き込みの競合で内部構造が壊れる。
    private readonly ConcurrentDictionary<string, string?> _packageDirectoryCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, SourceText?> _fileCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly IncludeBoundary _boundary;

    // 解決器を生成する。
    // packageRoots はパッケージが置かれているフォルダー。指定された順に探す。
    // boundary は読み込みを許す範囲。省略すると、パッケージのフォルダーの中だけを許す。
    public UnityPackageIncludeResolver(IEnumerable<string> packageRoots, IncludeBoundary? boundary = null)
    {
        ArgumentNullException.ThrowIfNull(packageRoots);
        _packageRoots = [.. packageRoots.Where(Directory.Exists)];

        // パッケージの取り込みは Packages/<名前>/... の形に限られる。
        // 相対で外へ出る理由が無いので、既定でパッケージのフォルダーを境界にする。
        _boundary = boundary ?? new IncludeBoundary(_packageRoots);
    }

    // Unity プロジェクトのフォルダーから、標準的なパッケージの置き場所を推定して解決器を作る。
    // projectDirectory はUnity プロジェクトのルート。
    // unityEditorDataDirectory はUnity Editor のデータフォルダー。無い場合は null。
    // generatedDirectory は--unity-generate で書き出したフォルダー。無い場合は null。
    // その中の Library/PackageCache を、本物の置き場所のどれにも無いパッケージのために最後に探す。
    // 生成した解決器。
    public static UnityPackageIncludeResolver ForProject(
        string projectDirectory,
        string? unityEditorDataDirectory = null,
        string? generatedDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(projectDirectory);

        List<string> roots =
        [
            Path.Combine(projectDirectory, "Library", "PackageCache"),
            Path.Combine(projectDirectory, "Packages"),
        ];

        if (unityEditorDataDirectory is not null)
        {
            roots.Add(Path.Combine(unityEditorDataDirectory, "Resources", "PackageManager", "BuiltInPackages"));
        }

        if (generatedDirectory is not null)
        {
            roots.Add(Path.GetFullPath(Path.Combine(generatedDirectory, UnityIncludeGeneration.PackageCacheDirectory)));
        }

        return new UnityPackageIncludeResolver(roots);
    }

    // パッケージを探すフォルダー。存在するものだけを、探す順に並べる。
    public ImmutableArray<string> PackageRoots => _packageRoots;

    // パッケージ名から実体のフォルダーを探す。
    // packageName はcom.unity.render-pipelines.universal のようなパッケージ名。
    // 見つかったフォルダー。無ければ null。
    // #include を解決するときと同じ順序で探す。
    public string? FindPackage(string packageName)
    {
        ArgumentNullException.ThrowIfNull(packageName);
        return FindPackageDirectory(packageName);
    }

    public bool TryResolve(string path, string includingFilePath, [NotNullWhen(true)] out SourceText? resolved)
    {
        ArgumentNullException.ThrowIfNull(path);
        resolved = null;

        string normalized = path.Replace('\\', '/');

        if (!normalized.StartsWith(PackagePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string remainder = normalized[PackagePrefix.Length..];
        int separatorIndex = remainder.IndexOf('/', StringComparison.Ordinal);

        if (separatorIndex <= 0)
        {
            return false;
        }

        string packageName = remainder[..separatorIndex];
        string relativePath = remainder[(separatorIndex + 1)..];

        string? packageDirectory = FindPackageDirectory(packageName);
        if (packageDirectory is null)
        {
            return false;
        }

        string fullPath = Path.GetFullPath(Path.Combine(packageDirectory, relativePath));

        // 許された範囲の外は、そこにあっても読まない (IncludeBoundary)。
        if (!_boundary.Allows(fullPath))
        {
            return false;
        }

        resolved = Load(fullPath);
        return resolved is not null;
    }

    // パッケージ名から実体のフォルダーを探す。
    // packageName はパッケージ名。
    // 見つかったフォルダー。無ければ null。
    // Library/PackageCache のフォルダー名はcom.unity.render-pipelines.universal@14.0.8 のようにバージョンを含む。
    // バージョンは include のパスには現れないため、@ より前の部分で照合する必要がある。
    private string? FindPackageDirectory(string packageName)
    {
        if (_packageDirectoryCache.TryGetValue(packageName, out string? cached))
        {
            return cached;
        }

        string? found = null;

        foreach (string root in _packageRoots)
        {
            string direct = Path.Combine(root, packageName);
            if (Directory.Exists(direct))
            {
                found = direct;
                break;
            }

            found = FindVersionedPackageDirectory(root, packageName);
            if (found is not null)
            {
                break;
            }
        }

        _packageDirectoryCache[packageName] = found;
        return found;
    }

    // バージョン付きの名前を持つパッケージフォルダーを探す。
    // root は探索するフォルダー。
    // packageName はパッケージ名。
    // 見つかったフォルダー。無ければ null。
    private static string? FindVersionedPackageDirectory(string root, string packageName)
    {
        try
        {
            foreach (string candidate in Directory.EnumerateDirectories(root, $"{packageName}@*"))
            {
                return candidate;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    // ファイルを読み込む。失敗した結果も含めてキャッシュする。
    // fullPath は読み込む絶対パス。
    // 読み込めたソーステキスト。読み込めない場合は null。
    // 1 つのパスからは 1 つのインスタンスしか作らない。
    // 字句解析のキャッシュ (TokenCache) はソーステキストの参照をキーにしているため、同じファイルから別々のインスタンスが生まれると、同じヘッダを何度も字句解析し直すことになる。
    private SourceText? Load(string fullPath)
        => _fileCache.GetOrAdd(fullPath, static path =>
        {
            try
            {
                return File.Exists(path) ? SourceText.Load(path) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        });
}
