using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>GLSL の書き方の <c>buffer</c> と <c>uniform</c> のブロックの、読み取り専用か書き込み専用のメンバーを求める。</summary>
internal sealed partial class SlangBufferBlocks
{
    /// <summary>ブロックのメンバー 1 つ。</summary>
    /// <param name="IsReadOnly">readonly を付けているか、uniform のブロックのメンバーか。</param>
    /// <param name="IsWriteOnly">writeonly を付けているか。</param>
    /// <param name="IsUniform">uniform のブロックのメンバーか。</param>
    public readonly record struct Member(bool IsReadOnly, bool IsWriteOnly, bool IsUniform);

    private readonly Dictionary<(string? Instance, string Name), Member> _members = [];
    private readonly Dictionary<string, int> _instances = new(StringComparer.Ordinal);

    public SlangBufferBlocks(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i + 3 < tokens.Length; i++)
        {
            if (tokens[i].Text is not ("buffer" or "uniform") || tokens[i + 1].Kind != ShaderSyntaxKind.IdentifierToken || tokens[i + 2].Kind != ShaderSyntaxKind.OpenBraceToken)
            {
                continue;
            }

            string[] qualifiers = [.. tokens.Take(i).Reverse().TakeWhile(t => t.Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken)).Select(t => t.Text)];
            bool isUniform = tokens[i].Text == "uniform";
            int close = i + 3;
            List<(string Name, bool ReadOnly, bool WriteOnly)> members = [];

            for (int start = close; close < tokens.Length && tokens[close].Kind != ShaderSyntaxKind.CloseBraceToken; close++)
            {
                if (tokens[close].Kind != ShaderSyntaxKind.SemicolonToken)
                {
                    continue;
                }

                ShaderSyntaxToken[] member = [.. tokens.Skip(start).Take(close - start)];
                int end = Array.FindIndex(member, t => t.Kind == ShaderSyntaxKind.OpenBracketToken);
                ShaderSyntaxToken? name = (end < 0 ? member : member[..end]).LastOrDefault();

                // 1 つの宣言に複数の名前を書いたメンバーは扱わない。
                // uniform のブロックでは、ポインターの指す先には書き込めるため、数値のメンバーだけを扱う。
                if (name is not null && !member.Any(t => t.Kind == ShaderSyntaxKind.CommaToken)
                    && (!isUniform || (Array.IndexOf(member, name) is > 0 and var at && NumericType().IsMatch(member[at - 1].Text))))
                {
                    members.Add((name.Text, member.Any(t => t.Text == "readonly"), member.Any(t => t.Text == "writeonly")));
                }

                start = close + 1;
            }

            if (close + 1 >= tokens.Length)
            {
                return;
            }

            string? instance = tokens[close + 1].Kind == ShaderSyntaxKind.IdentifierToken ? tokens[close + 1].Text : null;

            if (instance is not null)
            {
                _instances[instance] = _instances.GetValueOrDefault(instance) + 1;
            }

            foreach ((string name, bool readOnly, bool writeOnly) in members)
            {
                _members[(instance, name)] = new(readOnly || isUniform || qualifiers.Contains("readonly"), writeOnly || qualifiers.Contains("writeonly"), isUniform);
            }

            i = close;
        }
    }

    /// <summary><c>#version</c> の指令か <c>layout(…) in;</c> を持つ、GLSL の書き方のファイルか。</summary>
    public static bool IsGlslFile(AnalyzedProgram program) => GlslFile().IsMatch(program.Tree.Text.ToString());

    /// <summary>式の根がブロックのメンバーの場合の、そのメンバーと名前。</summary>
    /// <param name="binder">名前を解決する仕組み。</param>
    /// <param name="value">調べる式。</param>
    /// <param name="allowElements">添字の式もたどるか。</param>
    public (Member Member, string Name)? Find(ExpressionTypeBinder binder, ExpressionSyntax value, bool allowElements)
    {
        ExpressionSyntax current = value;
        string? last = null;

        while (true)
        {
            switch (current)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    current = parenthesized.Expression;
                    continue;

                case ElementAccessExpressionSyntax element when allowElements:
                    current = element.Target;
                    continue;

                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                    last = member.Name;
                    current = member.Target;
                    continue;

                case IdentifierExpressionSyntax identifier:
                    if (binder.ResolveName(identifier).Kind == DeclaredNameKind.Local)
                    {
                        return null;
                    }

                    return last is not null && _instances.GetValueOrDefault(identifier.Name) == 1 && _members.TryGetValue((identifier.Name, last), out Member found) ? (found, last)
                        : _members.TryGetValue((null, identifier.Name), out found) ? (found, identifier.Name)
                        : null;

                default:
                    return null;
            }
        }
    }

    [GeneratedRegex(@"^(?:(?:bool|u?int|float|half|double)[1-4]?(?:x[1-4])?|[ubid]?vec[2-4]|d?mat[2-4](?:x[2-4])?)$")]
    private static partial Regex NumericType();

    [GeneratedRegex(@"^\s*#\s*version\b|^\s*layout\s*\([^)]*\)\s*(in|out)\s*;", RegexOptions.Multiline)]
    private static partial Regex GlslFile();
}
