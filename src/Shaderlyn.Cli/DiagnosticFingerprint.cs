using System.Security.Cryptography;
using System.Text;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Cli;

// 診断を、行番号に依存しない形で識別するための指紋。
// ベースラインの照合と SARIF の partialFingerprints の両方で使う。どちらも目的は同じで、コードが動いても同じ指摘を同じものと認識することである。
// ベースライン: 無関係な行を足しただけで凍結が外れては、導入の目的を果たせない
// SARIF: 行がずれるたびに GitHub が新しいアラートを立てると、同じ問題の指摘が重複して積み上がる
// 両者で違う計算をすると、片方だけが外れるという分かりにくい挙動になる。
internal static class DiagnosticFingerprint
{
    // 指摘が出ている行の内容から指紋を計算する。
    // 16 桁の 16 進数。
    // 空白の量を揃えてから計算する。字下げを直しただけで一致しなくなるのは利用者にとって理不尽である。
    // string.GetHashCode() は使えない。.NET の文字列ハッシュはプロセスごとに変わるため、実行のたびに違う値が出力される。
    public static string ComputeSnippetHash(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeWhitespace(diagnostic.Location.GetLineText())));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    // 連続する空白を 1 つにまとめ、前後の空白を落とす。
    // 正規化した文字列。
    private static string NormalizeWhitespace(string text)
    {
        StringBuilder normalized = new(text.Length);
        bool lastWasSpace = true;

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace)
                {
                    normalized.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            normalized.Append(c);
            lastWasSpace = false;
        }

        return normalized.ToString().TrimEnd();
    }
}
