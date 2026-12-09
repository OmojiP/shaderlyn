using System.Collections.Immutable;

namespace Shaderlyn.CFamily.Preprocessing;

// #include が読んでよい場所を決める。
// シェーダーは信頼できる入力とは限らない。
// #include に書かれたパスをそのまま読むと、#include "C:/Users/.../.ssh/id_rsa" の 1 行で、解析を走らせた利用者が読めるファイルは何でも読めてしまう。
// 読んだ中身は解析に使われ、--inspect の出力にも現れる。
// 判定は「取り込み元のフォルダー」ではなく「許可された根」で行う。
// Assets/Shaders/A.shader から #include "../Common.hlsl" と書くのは正当で、これは取り込み元のフォルダーの外に出る。
// 根で見れば、これは通り、プロジェクトの外へ出るものだけが止まる。
// 根を 1 つも与えなければ制限しない。ライブラリとして組み込んでいる側の挙動を変えないためである。
internal sealed class IncludeBoundary
{
    // 制限しない境界。
    public static IncludeBoundary Unrestricted { get; } = new([]);

    private readonly ImmutableArray<string> _roots;

    // 境界を生成する。
    // allowedRoots は読み込みを許すフォルダー。空なら制限しない。
    public IncludeBoundary(IEnumerable<string> allowedRoots)
    {
        ArgumentNullException.ThrowIfNull(allowedRoots);

        _roots =
        [
            .. allowedRoots
                .Where(root => !string.IsNullOrWhiteSpace(root))
                .Select(NormalizeRoot)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
    }

    // 制限を掛けているかどうか。
    public bool IsRestricted => !_roots.IsEmpty;

    // そのパスを読んでよいかを判定する。
    // fullPath は解決した絶対パス。
    // 読んでよければ true。
    // 別のホストは常に断る。\\host\share\... は探索パスの外にある別の計算機であり、読みにいくこと自体が通信になる。根を与えていない場合でも断る。
    public bool Allows(string fullPath)
    {
        ArgumentNullException.ThrowIfNull(fullPath);

        if (IsRemote(fullPath))
        {
            return false;
        }

        if (_roots.IsEmpty)
        {
            return true;
        }

        string normalized = NormalizeRoot(fullPath);

        foreach (string root in _roots)
        {
            if (normalized.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 区切りまで見る。見ないと C:/Proj が C:/Project を通してしまう。
            if (normalized.Length > root.Length
                && normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && normalized[root.Length] == Path.DirectorySeparatorChar)
            {
                return true;
            }
        }

        return false;
    }

    // そのパスが別のホストを指しているかを判定する。
    // path は判定するパス。
    // 別のホストを指していれば true。
    private static bool IsRemote(string path)
    {
        string normalized = path.Replace('/', '\\');

        return normalized.StartsWith(@"\\", StringComparison.Ordinal);
    }

    // 比較できる形にそろえる。
    // path はそろえるパス。
    // 絶対パスにし、末尾の区切りを外したもの。
    private static string NormalizeRoot(string path)
    {
        string full = Path.GetFullPath(path);

        return full.Length > 1 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }
}
