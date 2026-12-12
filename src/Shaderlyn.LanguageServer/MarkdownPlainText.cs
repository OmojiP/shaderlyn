using System.Text;

namespace Shaderlyn.LanguageServer;

/// <summary>ホバーと補完の説明の Markdown を、プレーンテキストに書き換える。</summary>
/// <remarks>
/// クライアントが <c>plaintext</c> だけを要求した場合に使用する。
/// フェンス・行内コード・太字の記号を外し、箇条書きとコードブロックの中身は保持する。
/// </remarks>
internal static class MarkdownPlainText
{
    /// <summary> Markdown をプレーンテキストに書き換える。</summary>
    /// <param name="markdown">ホバーや補完の説明の Markdown。</param>
    /// <returns>プレーンテキスト。</returns>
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
