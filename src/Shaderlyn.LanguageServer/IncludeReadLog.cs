using System.Collections.Concurrent;
using Shaderlyn.Semantics;

namespace Shaderlyn.LanguageServer;

/// <summary>解析の単位 (<see cref="AnalysisSession"/>) が取り込みで読み込んだファイルと、読み込んだときの更新日時と大きさ。</summary>
/// <remarks>
/// 保存時のキャッシュ失効判定に使用する。
/// 保存した取り込み先、更新・削除された依存ファイル、未解決の取り込み、読み込み中の更新がある場合はキャッシュを破棄する。
/// 設定ファイルの変更時は <see cref="ShaderLanguageServer"/> が解析セッションを作り直す。
/// </remarks>
internal sealed class IncludeReadLog
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly ConcurrentDictionary<string, FileStamp?> _files = new(PathComparer);
    private readonly ConcurrentDictionary<string, byte> _unresolved = new(PathComparer);
    private volatile bool _changedWhileReading;

    /// <summary>モデルが読み込んだ取り込み先を覚える。</summary>
    /// <param name="compilation">組み立てたモデル。</param>
    /// <param name="startedUtc">モデルを組み立て始めた時刻。これより後に書き換えられたファイルは、どちらの中身を読み込んだか分からない。</param>
    public void Record(ShaderCompilation compilation, DateTime startedUtc)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        foreach (string path in compilation.AllIncludePaths)
        {
            // 最初に覚えた時点が、解決器が読み込んだ時点に一番近い。解決器は一度読み込んだファイルを読み直さない。
            if (_files.ContainsKey(path) || string.Equals(path, compilation.Text.FilePath, StringComparison.Ordinal))
            {
                continue;
            }

            FileStamp? stamp = FileStamp.Of(path);

            if (stamp is { } written && written.WrittenUtc >= startedUtc)
            {
                _changedWhileReading = true;
            }

            _files.TryAdd(path, stamp);
        }

        foreach (string path in compilation.UnresolvedIncludes)
        {
            _unresolved.TryAdd(path, 0);
        }
    }

    /// <summary>保存したファイルに合わせて、取り込みのキャッシュを捨てるべきかを返す。</summary>
    /// <param name="savedPath">保存したファイル。分からなければ <see langword="null"/>。</param>
    /// <returns>捨てるべきなら、その理由 (ログに出す)。捨てなくてよければ <see langword="null"/>。</returns>
    public string? ReasonToForget(string? savedPath)
    {
        if (_changedWhileReading)
        {
            return "読み込みの途中で取り込み先が書き換えられた";
        }

        if (!_unresolved.IsEmpty)
        {
            return "解決できなかった取り込みがある";
        }

        if (savedPath is not null && _files.ContainsKey(savedPath))
        {
            return "保存したファイルを取り込んでいる";
        }

        foreach ((string path, FileStamp? stamp) in _files)
        {
            if (FileStamp.Of(path) != stamp)
            {
                return $"取り込み先が変わった ({path})";
            }
        }

        return null;
    }

    /// <summary>ファイルの更新日時と大きさ。</summary>
    /// <param name="WrittenUtc">更新日時。</param>
    /// <param name="Length">大きさ。</param>
    private readonly record struct FileStamp(DateTime WrittenUtc, long Length)
    {
        /// <summary>今の状態を返す。存在しないか読めなければ <see langword="null"/>。</summary>
        /// <param name="path">ファイル。</param>
        /// <returns>状態。</returns>
        public static FileStamp? Of(string path)
        {
            try
            {
                FileInfo info = new(path);
                return info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }
}
