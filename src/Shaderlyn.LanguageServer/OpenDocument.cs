using Shaderlyn.Core.Text;

namespace Shaderlyn.LanguageServer;

// エディタで開かれているファイル 1 つ分。
// 保存前の中身を持つのがこの型の役目である。ディスクの中身は編集中の状態と一致しない。解析はここが持つテキストに対して行う。
internal sealed class OpenDocument
{
    // 開いているファイルを表す。
    // uri はLSP の URI。
    // filePath はファイルパス。
    // version はエディタが付けたバージョン。
    // text は現在の中身。
    public OpenDocument(string uri, string filePath, int version, SourceText text)
    {
        Uri = uri;
        FilePath = filePath;
        Version = version;
        Text = text;
    }

    // LSP の URI。
    public string Uri { get; }

    // ファイルパス。
    public string FilePath { get; }

    // エディタが付けたバージョン。
    public int Version { get; }

    // 現在の中身。
    public SourceText Text { get; }

    // 中身を差し替えた複製を返す。
    // version は新しいバージョン。
    // content は新しい中身。
    // 差し替えたスクリプト。
    public OpenDocument WithText(int version, string content)
        => new(Uri, FilePath, version, SourceText.From(content, FilePath));
}
