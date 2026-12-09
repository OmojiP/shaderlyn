namespace Shaderlyn.Core.IO;

// ファイルを読み書きできなかった理由を、利用者が直せる言葉にする。
// 例外のメッセージをそのまま出さない。配布する CLI は Native AOT で、UseSystemResourceKeys を有効にしている。
// 例外のメッセージは UnauthorizedAccess_IODenied_Path のようなリソースの名前になり、利用者には読めない。
// 例外の種類と、パスの実際の状態 (フォルダーか、上のフォルダーがあるか) から理由を作る。
// 決められないときだけ、例外の種類と HRESULT を添える (調べる手がかりになる)。
internal static class FileErrorDescriber
{
    // Windows の、ほかのプロセスが使っているときの HRESULT (ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION)。
    private static readonly int[] SharingViolations = [unchecked((int)0x80070020), unchecked((int)0x80070021)];

    // Windows の、ディスクの空きが無いときの HRESULT (ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL)。
    private static readonly int[] DiskFull = [unchecked((int)0x80070070), unchecked((int)0x80070027)];

    // Windows の、名前が正しくないときの HRESULT (ERROR_INVALID_NAME / ERROR_BAD_PATHNAME)。
    private static readonly int[] InvalidName = [unchecked((int)0x8007007B), unchecked((int)0x800700A1)];

    // Windows で、ファイルの名前に使えない名前 (デバイス名)。
    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // 例外から、読み書きできなかった理由を作る。
    // exception は読み書きで起きた例外。
    // path は読み書きしようとしたパス。
    // 理由 (「〜です」「〜がありません」の形の文)。
    public static string Describe(Exception exception, string path)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(path);

        if (exception is ArgumentException or NotSupportedException || TryGetFullPath(path) is not { } fullPath)
        {
            return "パスに使用できない文字が含まれています。";
        }

        if (Directory.Exists(fullPath))
        {
            return "そのパスはフォルダーです。ファイルのパスを指定してください。";
        }

        // 途中のフォルダーの位置にファイルがある (a.txt/cache.json)。
        if (FindFileInAncestors(fullPath) is { } file)
        {
            return $"途中の '{file}' がフォルダーではなくファイルです。";
        }

        if (Path.GetPathRoot(fullPath) is { Length: > 0 } root && !Directory.Exists(root))
        {
            return $"ドライブ (またはネットワークの場所) '{root}' がありません。";
        }

        return exception switch
        {
            FileNotFoundException => "ファイルがありません。",
            DirectoryNotFoundException => $"フォルダー '{Path.GetDirectoryName(fullPath)}' がありません。",
            PathTooLongException => "パスが長すぎます。",
            UnauthorizedAccessException => File.Exists(fullPath) && File.GetAttributes(fullPath).HasFlag(FileAttributes.ReadOnly)
                ? "ファイルが読み取り専用です。"
                : "アクセスする権限がありません。",
            IOException io when SharingViolations.Contains(io.HResult) => "ほかのプログラムがファイルを使用しています。",
            IOException io when DiskFull.Contains(io.HResult) => "ディスクの空きがありません。",
            IOException io when InvalidName.Contains(io.HResult) => "パスに使用できない文字が含まれています。",
            _ => $"{exception.GetType().Name} (0x{exception.HResult:X8}) が起きました。",
        };
    }

    // パスが、ファイルとして書けない名前 (Windows のデバイス名 NUL など) かを判定する。
    // path は調べるパス。
    // デバイス名なら true。Windows 以外では常に false。
    // NUL に書くと、書き込みは成功したことになり、何も残らない。
    public static bool IsDeviceName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return OperatingSystem.IsWindows()
               && WindowsDeviceNames.Contains(Path.GetFileNameWithoutExtension(path.TrimEnd('/', '\\', ':', '.', ' ')));
    }

    private static string? TryGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    // パスの途中にあるファイル (フォルダーであるべき位置) を探す。
    private static string? FindFileInAncestors(string fullPath)
    {
        for (string? current = Path.GetDirectoryName(fullPath); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (File.Exists(current))
            {
                return current;
            }
        }

        return null;
    }
}
