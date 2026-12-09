namespace Shaderlyn.Tests;

// Windows でだけ実行するテスト。
// ドライブ文字にまつわる検証は、Windows でしか意味を持たない。c:\Users\... は Unix では相対パスとして扱われ、Path.GetFullPath(string) が現在のフォルダーを前に付ける。
// 検証したい挙動とは無関係な理由で落ちる。
// 何も伝えずに通すのではなく、飛ばしたことを出す。中で早期 return すると「通った」と表示され、その OS で何も確かめていないことが見えなくなる。
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    // 属性を生成する。
    public WindowsOnlyFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows のドライブ文字を前提とするため、この OS では確かめられません。";
        }
    }
}

// Windows でだけ実行する、引数つきのテスト。
// WindowsOnlyFactAttribute と同じ理由による。
public sealed class WindowsOnlyTheoryAttribute : TheoryAttribute
{
    // 属性を生成する。
    public WindowsOnlyTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows のドライブ文字を前提とするため、この OS では確かめられません。";
        }
    }
}

// Windows 以外でだけ実行するテスト。
// Windows 側だけを直すと、Unix 側の経路が誰にも試されなくなる。言語サーバは Linux と macOS でも動く。ドライブ文字を持たないパスに対する変換を、こちらで確かめる。
public sealed class UnixOnlyFactAttribute : FactAttribute
{
    // 属性を生成する。
    public UnixOnlyFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "ドライブ文字を持たないパスを前提とするため、Windows では確かめられません。";
        }
    }
}
