namespace Shaderlyn.LanguageServer;

// LSP の URI とファイルパスを相互に変換する。
// エディタは URI、解析はパスで話す。変換を 1 か所にまとめておかないと、Windows のドライブ文字や日本語を含むパスの扱いが場所ごとに食い違う。
// 同じファイルを指す URI の書き方は 1 つではない。
// VS Code は Windows のドライブ文字のコロンを file:///c%3A/... と符号化して送ってくるが、.NET の Uri.AbsoluteUri は file:///c:/... を返す。
// 文字列としては別物であり、エディタは開いているスクリプトとは別のスクリプトとして扱う。
// 定義へ飛ぶ操作でこれを返すと、同じファイルなのに新しいタブが開き、「ファイルが見つからなかったため、エディターを開くことができませんでした」と表示される。
internal static class DocumentUri
{
    // ドライブ文字のコロンを符号化した形。
    private const string EncodedDriveColon = "%3A";

    // URI をファイルパスへ変換する。
    // uri はLSP の URI。
    // ファイルパス。変換できない場合は null。
    // Uri.LocalPath は符号化されたドライブ文字を見抜けない。
    // VS Code は file:///c%3A/Users/... と送ってくるが、Uri は解析の時点で c%3A をドライブとして認識せず、復号だけして /c:/Users/... を返す。先頭のスラッシュが残る。
    // これを Path.GetFullPath(string) に渡すと、現在のドライブからの絶対パスとみなされて C:\c:\Users\... になる。存在しようのないパスである。
    // エディタはこれを開こうとして「ファイルが見つからなかったため、エディターを開くことができませんでした」と表示する。
    // ドライブ文字が付いた形に直してから返す。
    public static string? ToFilePath(string? uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) || !parsed.IsFile)
        {
            return null;
        }

        string path = parsed.LocalPath;

        return HasLeadingSlashBeforeDrive(path) ? path[1..] : path;
    }

    // パスが /c:/... の形をしているかを判定する。
    // path は判定するパス。
    // この形であれば true。
    // UNC パス (\\server\share) や、ドライブ文字を持たない環境の絶対パスと取り違えないよう、「スラッシュ、英字 1 文字、コロン」がそろっている場合だけを対象にする。
    private static bool HasLeadingSlashBeforeDrive(string path)
        => path.Length >= 3
           && (path[0] == '/' || path[0] == '\\')
           && char.IsAsciiLetter(path[1])
           && path[2] == ':';

    // ファイルパスを URI へ変換する。
    // filePath はファイルパス。
    // LSP の URI。
    public static string FromFilePath(string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        return new Uri(Path.GetFullPath(filePath)).AbsoluteUri;
    }

    // 相手が使っている書き方に合わせて、ファイルパスを URI へ変換する。
    // filePath はファイルパス。
    // likeUri は相手から受け取った URI。書き方の見本として使う。
    // LSP の URI。
    // こちらの流儀を押し付けない。送り手がドライブ文字のコロンを符号化しているなら、こちらも符号化して返す。同じファイルを指しているのに文字列が違うと、エディタはそれを別のスクリプトとして開こうとする。
    public static string FromFilePath(string filePath, string? likeUri)
    {
        string uri = FromFilePath(filePath);

        return likeUri is not null && UsesEncodedDriveColon(likeUri)
            ? EncodeDriveColon(uri)
            : uri;
    }

    // URI がドライブ文字のコロンを符号化しているかを判定する。
    // uri は調べる URI。
    // 符号化していれば true。
    private static bool UsesEncodedDriveColon(string uri)
        => uri.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)
           && uri.Length >= 12
           && char.IsAsciiLetter(uri[8])
           && uri.AsSpan(9, 3).Equals(EncodedDriveColon, StringComparison.OrdinalIgnoreCase);

    // ドライブ文字のコロンを符号化する。
    // uri は対象の URI。
    // 符号化した URI。ドライブ文字で始まらない場合はそのまま。
    private static string EncodeDriveColon(string uri)
        => uri.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)
           && uri.Length >= 10
           && char.IsAsciiLetter(uri[8])
           && uri[9] == ':'
            ? string.Concat(uri.AsSpan(0, 9), EncodedDriveColon, uri.AsSpan(10))
            : uri;
}
