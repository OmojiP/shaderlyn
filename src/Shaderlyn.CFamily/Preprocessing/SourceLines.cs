using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>字句解析したファイルを、指令の行とコードに分けて読む。</summary>
internal static class SourceLines
{
    /// <summary>位置が、指令の行の始まり (行頭の <c>#</c>) かを判定する。</summary>
    /// <param name="tokens">ファイルのトークン。</param>
    /// <param name="index">位置。</param>
    /// <returns>指令の行の始まりなら <see langword="true"/>。</returns>
    public static bool IsDirectiveAt(ImmutableArray<ShaderSyntaxToken> tokens, int index)
        => tokens[index].Kind == ShaderSyntaxKind.HashToken && tokens[index].IsAtLineStart;

    /// <summary>行の終わりを求める。行継続でつないだ行は 1 行として扱う。</summary>
    /// <param name="tokens">ファイルのトークン。</param>
    /// <param name="index">行の中の位置。</param>
    /// <returns>次の行の先頭の位置。</returns>
    public static int EndOfLine(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        int end = index + 1;

        while (end < tokens.Length && !tokens[end].IsAtLineStart && tokens[end].Kind != ShaderSyntaxKind.EndOfFileToken)
        {
            end++;
        }

        return end;
    }

    /// <summary>指令の名前を返す。</summary>
    /// <param name="tokens">ファイルのトークン。</param>
    /// <param name="hash">行頭の <c>#</c> の位置。</param>
    /// <returns>名前のトークン。<c>#</c> だけの行なら <see langword="null"/>。</returns>
    public static ShaderSyntaxToken? NameAt(ImmutableArray<ShaderSyntaxToken> tokens, int hash)
        => hash + 1 < tokens.Length && !tokens[hash + 1].IsAtLineStart && tokens[hash + 1].Kind != ShaderSyntaxKind.EndOfFileToken
            ? tokens[hash + 1]
            : null;

    /// <summary>ファイルの中の、ある名前の指令の内容を列挙する。条件は見ない。</summary>
    /// <param name="tokens">ファイルのトークン。</param>
    /// <param name="name">指令の名前。</param>
    /// <returns>指令名より後ろのトークン。空の行は除く。</returns>
    public static IEnumerable<ImmutableArray<ShaderSyntaxToken>> Directives(ImmutableArray<ShaderSyntaxToken> tokens, string name)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (IsDirectiveAt(tokens, i) && NameAt(tokens, i) is { } directive && directive.TextIs(name))
            {
                int end = EndOfLine(tokens, i);

                if (end > i + 2)
                {
                    yield return tokens[(i + 2)..end];
                }

                i = end - 1;
            }
        }
    }
}
