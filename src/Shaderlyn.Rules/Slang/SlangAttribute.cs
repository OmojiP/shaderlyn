using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules.Slang;

/// <summary>トークンの並びから解析した属性。構文木に含まれない位置の属性も対象にする。</summary>
/// <param name="Name">属性の名前 (<c>vk::binding</c> など)。</param>
/// <param name="At">名前の最初のトークン。</param>
/// <param name="ArgumentTokens">引数のトークン。両端の括弧を含む。括弧を書いていない場合は空。</param>
/// <param name="End">属性の次のトークンの位置。</param>
internal sealed record SlangAttribute(string Name, ShaderSyntaxToken At, ShaderSyntaxToken[] ArgumentTokens, int End)
{
    /// <summary>プログラムに書かれた属性。利用者が定義した属性と同じ名前のものは除く。</summary>
    public static IEnumerable<SlangAttribute> Find(AnalyzedProgram program, ShaderSyntaxToken[] tokens)
    {
        HashSet<string> userAttributes = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
            .Select(s => s.Name).Where(n => n.EndsWith("Attribute", StringComparison.Ordinal)).Select(n => n[..^"Attribute".Length])];

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.OpenBracketToken && StartsAttribute(tokens, i) && Parse(tokens, i) is { } attribute && !userAttributes.Contains(attribute.Name))
            {
                yield return attribute;
            }
        }
    }

    /// <summary>引数を <c>,</c> で区切ったもの。末尾の <c>,</c> の後ろは含めない。</summary>
    public IReadOnlyList<ShaderSyntaxToken[]> SplitArguments()
    {
        List<ShaderSyntaxToken[]> arguments = [];
        int start = 1;
        int depth = 0;

        for (int i = 1; i < ArgumentTokens.Length; i++)
        {
            ShaderSyntaxKind kind = ArgumentTokens[i].Kind;

            if ((kind == ShaderSyntaxKind.CommaToken && depth == 0) || i == ArgumentTokens.Length - 1)
            {
                if (i > start)
                {
                    arguments.Add(ArgumentTokens[start..i]);
                }

                start = i + 1;
            }

            depth += kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken ? 1 : kind is ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken ? -1 : 0;
        }

        return arguments;
    }

    /// <summary><c>[</c> が、添字ではなく属性の始まりになる位置か。</summary>
    private static bool StartsAttribute(ShaderSyntaxToken[] tokens, int open)
        => open == 0 || tokens[open - 1].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.CloseBracketToken
               or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.ColonToken
           || tokens[open - 1].Text == "else";

    /// <summary><c>[名前(引数)]</c> か <c>[[名前(引数)]]</c> を解析する。</summary>
    private static SlangAttribute? Parse(ShaderSyntaxToken[] tokens, int open)
    {
        bool isDoubled = tokens[open + 1].Kind == ShaderSyntaxKind.OpenBracketToken;
        int at = open + (isDoubled ? 2 : 1);

        if (at + 3 >= tokens.Length)
        {
            return null;
        }

        string name = tokens[at].Text;
        int next = at + 1;

        if (tokens[next].Kind == ShaderSyntaxKind.ColonColonToken)
        {
            name += "::" + tokens[next + 1].Text;
            next += 2;
        }

        int start = next;

        if (tokens[next].Kind == ShaderSyntaxKind.OpenParenToken)
        {
            int depth = 0;

            for (; next < tokens.Length; next++)
            {
                depth += tokens[next].Kind == ShaderSyntaxKind.OpenParenToken ? 1 : tokens[next].Kind == ShaderSyntaxKind.CloseParenToken ? -1 : 0;

                if (depth == 0)
                {
                    next++;
                    break;
                }
            }
        }

        int end = next + (isDoubled ? 2 : 1);
        return end < tokens.Length && tokens[next..end].All(t => t.Kind == ShaderSyntaxKind.CloseBracketToken) ? new SlangAttribute(name, tokens[at], tokens[start..next], end) : null;
    }
}
