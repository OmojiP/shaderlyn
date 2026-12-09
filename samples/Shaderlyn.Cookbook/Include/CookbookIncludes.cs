using System.Collections.Immutable;

namespace Shaderlyn.Cookbook;

// 取り込みの照合に使う共通の判断。
internal static class CookbookIncludes
{
    // 書かれたパスが一覧のどれかに当たるかを判定する。
    // names はパス、またはファイル名の一覧。
    // path は書かれていたパス。
    // 当たれば true。
    // ファイル名だけでも照合する。UnityCG.cginc を禁じたい人に、書かれうるパスをすべて数え上げさせるのは現実的でない。
    public static bool Matches(ImmutableHashSet<string> names, string path)
        => names.Contains(path) || names.Contains(FileName(path));

    // パスの末尾のファイル名を返す。
    // ファイル名。
    private static string FileName(string path)
    {
        int separator = path.LastIndexOfAny(['/', '\\']);
        return separator < 0 ? path : path[(separator + 1)..];
    }
}
