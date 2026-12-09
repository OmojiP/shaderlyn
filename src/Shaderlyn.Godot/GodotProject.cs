using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Godot;

// Godot のプロジェクト (project.godot のあるフォルダー) を探して、その設定を読む。
// プロジェクトのフォルダーは res:// の根であり、#include "res://..." はそこから探す。
// レンダラー (rendering/renderer/rendering_method) はシェーダーのコンパイルの結果を変える (GodotRenderer)。
// 解析は複数のファイルを並列に読むので、探した結果は並行に使える辞書に覚える。
internal static class GodotProject
{
    // プロジェクトのファイルの名前。
    public const string FileName = "project.godot";

    private static readonly ConcurrentDictionary<string, string?> Roots = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime Written, GodotRenderer? Renderer)> Renderers = new(StringComparer.OrdinalIgnoreCase);

    // ファイルから上へ辿って、最初に見つけた project.godot のフォルダーを返す。
    // filePath はファイルかフォルダーのパス。
    // プロジェクトのフォルダー。見つからなければ null。
    public static string? FindRoot(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return null;
        }

        string full;

        try
        {
            full = Path.GetFullPath(filePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        string? directory = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
        return directory is null ? null : FindRootFrom(directory);
    }

    // プロジェクトのレンダラー (rendering/renderer/rendering_method) を読む。
    // root はプロジェクトのフォルダー。
    // 書いてあればそのレンダラー。書いていないか読めなければ null (Godot の既定は Forward+)。
    public static GodotRenderer? ReadRenderer(string root)
    {
        ArgumentNullException.ThrowIfNull(root);

        // 言語サーバーは長く動くので、project.godot を書き換えたら読み直す。
        string path = Path.Combine(root, FileName);
        DateTime written = File.GetLastWriteTimeUtc(path);

        if (Renderers.TryGetValue(path, out (DateTime Written, GodotRenderer? Renderer) cached) && cached.Written == written)
        {
            return cached.Renderer;
        }

        GodotRenderer? renderer = ReadRendererCore(path);
        Renderers[path] = (written, renderer);
        return renderer;
    }

    // project.godot の中身からレンダラーを読む。
    // text はproject.godot の中身。
    // 書いてあればそのレンダラー。
    // Godot は設定を [rendering] の節に renderer/rendering_method="mobile" の形で書く。既定 (Forward+) のときは書かない。
    // rendering_method.mobile と rendering_method.web は、それぞれの書き出し先だけの設定なので読まない (エディターでは使わない)。
    public static GodotRenderer? ParseRenderer(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        string section = string.Empty;

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }

            int equals = line.IndexOf('=', StringComparison.Ordinal);

            if (section != "rendering" || equals < 0 || line[..equals].Trim() != "renderer/rendering_method")
            {
                continue;
            }

            string value = line[(equals + 1)..].Trim().Trim('"');
            return GodotRenderers.TryParse(value, out GodotRenderer renderer) ? renderer : null;
        }

        return null;
    }

    private static string? FindRootFrom(string directory)
        => Roots.GetOrAdd(directory, static d =>
        {
            if (File.Exists(Path.Combine(d, FileName)))
            {
                return d;
            }

            string? parent = Path.GetDirectoryName(d);
            return parent is null ? null : FindRootFrom(parent);
        });

    private static GodotRenderer? ReadRendererCore(string path)
    {
        try
        {
            return File.Exists(path) ? ParseRenderer(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

// #include "res://..." を、プロジェクトのフォルダー (GodotProject) から解決する。
// res:// で始まらないパスは、後に続く解決器 (取り込むファイルからの相対) に任せる。読んでよい範囲 (IncludeBoundary) は、後に続く解決器と同じものを使う。
// projectRoot は設定で決めたプロジェクトのフォルダー。null なら、取り込むファイルから上へ辿って探す。
// boundary は読んでよい範囲。
internal sealed class GodotResourceIncludeResolver(string? projectRoot, IncludeBoundary boundary) : IIncludeResolver
{
    // res:// の接頭辞。
    public const string Prefix = "res://";

    private readonly ConcurrentDictionary<string, FileSystemIncludeResolver> _resolvers = new(StringComparer.OrdinalIgnoreCase);

    public bool TryResolve(string path, string includingFilePath, [NotNullWhen(true)] out SourceText? resolved)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (!path.StartsWith(Prefix, StringComparison.Ordinal) || (projectRoot ?? GodotProject.FindRoot(includingFilePath)) is not { } root)
        {
            resolved = null;
            return false;
        }

        // プロジェクトのフォルダーだけを探すので、取り込むファイルからの相対の候補もプロジェクトのフォルダーにする。
        return _resolvers.GetOrAdd(root, r => new FileSystemIncludeResolver([r], boundary))
            .TryResolve(path[Prefix.Length..], Path.Combine(root, GodotProject.FileName), out resolved);
    }

    public string? FindOutsideBoundary(string path, string includingFilePath)
    {
        ArgumentNullException.ThrowIfNull(path);

        return path.StartsWith(Prefix, StringComparison.Ordinal) && (projectRoot ?? GodotProject.FindRoot(includingFilePath)) is { } root
            ? _resolvers.GetOrAdd(root, r => new FileSystemIncludeResolver([r], boundary))
                .FindOutsideBoundary(path[Prefix.Length..], Path.Combine(root, GodotProject.FileName))
            : null;
    }
}
