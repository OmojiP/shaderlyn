using System.Runtime.CompilerServices;

namespace Shaderlyn.Tests;

// 試験に環境変数で渡す、コーパスや道具の場所を読む。
internal static class TestPaths
{
    // 環境変数の値を、場所として読む。相対パスはリポジトリの最上位から見る。
    // name は環境変数の名前。
    // 場所。環境変数が無いか空なら null。
    // dotnet test の試験は、ビルドの出力のフォルダーで動く。
    // そこから見ると、CONTRIBUTING.md に書いたSHADERLYN_HLSL_CORPUS=.work/corpus のような相対パスは見つからず、試験が何もせずに通ってしまう。
    public static string? FromEnvironment(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? Path.GetFullPath(value, RepositoryRoot())
            : null;

    // リポジトリの最上位のフォルダー。
    // thisFile はこのファイルの場所 (コンパイラが入れる)。
    // 最上位のフォルダー。
    public static string RepositoryRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
}
