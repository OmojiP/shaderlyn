using System.Text;

namespace Shaderlyn.LanguageServer;

// ホバーと補完の説明の Markdown を、プレーンテキストに書き換える。
// Markdown を表示できないエディタ (Visual Studio 2022 など) は、初期化の要求でホバーの contentFormat や補完の documentationFormat に plaintext だけを申告する。
// Markdown のまま送ると、`float4 frag()` のように記号がそのまま表示される。
// 説明で使う書き方は、コードブロック・行内のコード・太字・箇条書きだけである。コードブロックは囲みの行を外して中身を残し、行内のコードと太字は記号を外す。箇条書きの -  はプレーンテキストでも読めるので残す。
// コードブロックの中は書き換えない。
internal static class MarkdownPlainText
{
    // Markdown をプレーンテキストに書き換える。
    // markdown はホバーや補完の説明の Markdown。
    // プレーンテキスト。
    public static string Convert(string markdown)
    {
        string[] lines = markdown.Split('\n');
        StringBuilder result = new(markdown.Length);
        bool inCode = false;
        bool first = true;

        foreach (string line in lines)
        {
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }

            if (!first)
            {
                result.Append('\n');
            }

            first = false;

            if (inCode)
            {
                result.Append(line);
                continue;
            }

            // 強制改行の行末の空白 2 つも外す。
            result.Append(line.Replace("**", string.Empty, StringComparison.Ordinal)
                .Replace("`", string.Empty, StringComparison.Ordinal)
                .TrimEnd(' '));
        }

        return result.ToString();
    }
}
