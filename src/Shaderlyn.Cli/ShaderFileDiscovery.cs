using System.Collections.Immutable;

namespace Shaderlyn.Cli;

// 指定されたパスから解析対象のシェーダーファイルを列挙する。
// ファイルパスが直接指定された場合は拡張子を問わず対象とする。利用者が明示的に指定したものを勝手に除外すると、「指定したのに解析されない」という分かりにくい挙動になるためである。
// フォルダーを指定した場合のみ拡張子と除外規則でふるいにかける。
internal static class ShaderFileDiscovery
{
    // どの階層にあっても走査から除外するフォルダー名。
    // いずれもビルド生成物やバージョン管理の内部データであり、人が書いたシェーダーが置かれることはない。
    private static readonly ImmutableHashSet<string> AlwaysPrunedDirectories =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "obj", "bin", ".git", "node_modules");

    // Unity プロジェクトルート直下にある場合にのみ走査から除外するフォルダー名。
    // Library/PackageCache には URP など Unity 公式パッケージのシェーダーが大量にあり、利用者が書いたコードではないため指摘しても直しようがない。
    // また数万ファイル規模になるため、走査するだけで解析時間が桁違いに伸びる。これらは include の解決先としては参照するが、解析の起点にはしない。
    // フォルダー名だけで判定してはならない。パスのどこかに Temp や Library という語が含まれるだけで除外すると、利用者が同名のフォルダーに置いたシェーダーが、何も伝えられずにスキップされる。
    // 「検査したつもりで何も検査していない」状態はリンタとして最悪の失敗であるため、兄弟に Assets が存在するか (= Unity プロジェクトルート直下か) を確認する。
    private static readonly ImmutableHashSet<string> UnityGeneratedDirectories =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "Library", "Temp", "Logs", "obj");

    // 解析対象のファイルを列挙する。
    // paths はファイルまたはフォルダーのパス。
    // extensions はフォルダーを走査する際に対象とする拡張子。
    // missingPaths は存在しなかったパス。
    // 重複を除き、パス順に整列した対象ファイルの絶対パス。
    // 出力順を決定的にするためにパス順で整列する。ファイルシステムの列挙順は環境によって異なり、そのままでは同じ入力に対して診断の並びが変わってしまうためである。
    public static ImmutableArray<string> Discover(
        IEnumerable<string> paths,
        ImmutableArray<string> extensions,
        out ImmutableArray<string> missingPaths)
        => Discover(paths, extensions, out missingPaths, out _);

    // 現在は解析しない、シェーダーに関わるファイルの拡張子。
    // 見つけたことだけを伝える。黙って飛ばすと、検査して問題が無かったのと区別が付かない。
    public static ImmutableArray<string> UnsupportedExtensions { get; } = [".shadergraph", ".shadersubgraph", ".raytrace"];

    // 解析対象のファイルを列挙し、あわせて解析しないファイルを集める。
    // paths はファイルまたはフォルダーのパス。
    // extensions はフォルダーを走査する際に対象とする拡張子。
    // missingPaths は存在しなかったパス。
    // unsupported は現在は解析しないファイル (UnsupportedExtensions)。直接指定されたものは解析の対象から外してここへ入れる。
    // 重複を除き、パス順に整列した対象ファイルの絶対パス。
    public static ImmutableArray<string> Discover(
        IEnumerable<string> paths,
        ImmutableArray<string> extensions,
        out ImmutableArray<string> missingPaths,
        out ImmutableArray<string> unsupported)
    {
        ArgumentNullException.ThrowIfNull(paths);

        SortedSet<string> found = new(StringComparer.OrdinalIgnoreCase);
        SortedSet<string> skipped = new(StringComparer.OrdinalIgnoreCase);
        ImmutableArray<string>.Builder missing = ImmutableArray.CreateBuilder<string>();

        foreach (string path in paths)
        {
            if (File.Exists(path))
            {
                (IsUnsupported(path) ? skipped : found).Add(Path.GetFullPath(path));
            }
            else if (Directory.Exists(path))
            {
                foreach (string file in EnumerateShaderFiles(path, [.. extensions, .. UnsupportedExtensions]))
                {
                    (IsUnsupported(file) ? skipped : found).Add(file);
                }
            }
            else
            {
                missing.Add(path);
            }
        }

        missingPaths = missing.ToImmutable();
        unsupported = [.. skipped];
        return [.. found];
    }

    // 現在は解析しないファイルかを判定する。
    // 解析しないなら true。
    private static bool IsUnsupported(string path)
        => UnsupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // フォルダーを再帰的に走査し、対象拡張子のファイルを列挙する。
    // rootDirectory は走査の起点となるフォルダー。
    // extensions は対象とする拡張子。
    // 見つかったファイルの絶対パス。
    // Directory.EnumerateFiles(string,string,EnumerationOptions) の再帰指定ではなく明示的なスタックで走査しているのは、除外対象のフォルダーを入る前に 枝刈りするためである。
    // 再帰指定に任せると Library/PackageCache 配下の数万ファイルをすべて列挙してから捨てることになり、実プロジェクトでは待ち時間が体感できるほど伸びる。
    // 再帰呼び出しではなくスタックを使うのは、シンボリックリンクなどで深い階層ができていてもスタックオーバーフローを起こさないためである。
    private static IEnumerable<string> EnumerateShaderFiles(string rootDirectory, ImmutableArray<string> extensions)
    {
        Stack<string> pending = new();
        pending.Push(Path.GetFullPath(rootDirectory));

        while (pending.Count > 0)
        {
            string current = pending.Pop();

            foreach (string file in SafeEnumerate(() => Directory.EnumerateFiles(current)))
            {
                if (extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                {
                    yield return Path.GetFullPath(file);
                }
            }

            foreach (string subdirectory in SafeEnumerate(() => Directory.EnumerateDirectories(current)))
            {
                if (!ShouldPrune(subdirectory))
                {
                    pending.Push(subdirectory);
                }
            }
        }
    }

    // フォルダーを走査対象から除外すべきかを判定する。
    // directory は判定するフォルダーのパス。
    // 除外すべき場合は true。
    // Unity が生成するフォルダーは名前だけでは判別できないため、兄弟に Assets フォルダーがあるかどうかで「Unity プロジェクトルートの直下にあるか」を確認する。
    // これは Unity のプロジェクト構造がルート直下にAssets / Library / Packages / ProjectSettings を並べることに基づく。
    private static bool ShouldPrune(string directory)
    {
        string name = Path.GetFileName(directory);

        if (AlwaysPrunedDirectories.Contains(name))
        {
            return true;
        }

        if (!UnityGeneratedDirectories.Contains(name))
        {
            return false;
        }

        string? parent = Path.GetDirectoryName(directory);
        return parent is not null && Directory.Exists(Path.Combine(parent, "Assets"));
    }

    // 列挙時の入出力例外を握り潰して空列に倒す。
    // enumerate は列挙処理。
    // 列挙結果。失敗した場合は空。
    // アクセス権の無いフォルダーが 1 つあるだけで解析全体が止まるのは避けたい。列挙は遅延評価なので、例外は最初の要素を取り出す時点で発生する。
    // そのため yield return と try/catch を同居させられず、ここで一度配列へ実体化している。
    private static IReadOnlyList<string> SafeEnumerate(Func<IEnumerable<string>> enumerate)
    {
        try
        {
            return [.. enumerate()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
