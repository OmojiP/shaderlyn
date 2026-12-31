using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

internal sealed partial class SlangPackAnalyzer
{
    /// <summary>可変長の並びを持つ、ジェネリックの関数か型の宣言。</summary>
    /// <param name="Name">名前のトークン。</param>
    /// <param name="IsType">構造体かクラスか。</param>
    /// <param name="Parameters">ジェネリックの仮引数の名前。</param>
    /// <param name="Packs">そのうちの可変長の並び。</param>
    /// <param name="NonEmpty"><c>where nonempty(…)</c> のある並び。</param>
    /// <param name="Counts"><c>where countof(T) == N</c> の並びの名前と右辺。</param>
    /// <param name="Arguments">関数の仮引数。型の場合は空。</param>
    /// <param name="Start">本体の開始位置。</param>
    /// <param name="End">本体の終了位置。本体が存在しない場合は開始位置と同じ。</param>
    private sealed record PackDeclaration(
        ShaderSyntaxToken Name, bool IsType, List<string> Parameters, List<string> Packs, HashSet<string> NonEmpty,
        Dictionary<string, List<ShaderSyntaxToken>> Counts, List<List<ShaderSyntaxToken>> Arguments, int Start, int End);

    /// <summary>並びの値の先頭と末尾の取得、空の型引数、<c>countof</c> の制約と一致しない並びの数を検査する。</summary>
    private static void CheckConstraints(AnalyzedProgram program, ShaderCompilation compilation, ImmutableArray<ShaderSyntaxToken> tokens, Action<ShaderSyntaxToken, string> report)
    {
        List<PackDeclaration> declarations = CollectPacks(tokens);

        if (declarations.Count == 0)
        {
            return;
        }

        SlangConstants constants = SlangConstants.Of(program.Tree.Root);

        // 多重定義は、どの宣言を使用するか特定できないため対象から除く。
        Dictionary<string, PackDeclaration> unique = declarations.GroupBy(d => d.Name.Text, StringComparer.Ordinal)
            .Where(g => g.Count() == 1 && CountDeclarations(tokens, g.Key) == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        for (int i = 1; i + 1 < tokens.Length; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            if (token.Kind != ShaderSyntaxKind.IdentifierToken || tokens[i - 1].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken)
            {
                continue;
            }

            PackDeclaration? enclosing = declarations.LastOrDefault(d => i > d.Start && i < d.End);

            if (token.Text is "__first" or "__last" && enclosing is not null)
            {
                CheckEnd(i, enclosing);
            }
            else if (unique.TryGetValue(token.Text, out PackDeclaration? declaration) && !ReferenceEquals(declaration.Name, token)
                     && tokens[i + 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken)
            {
                CheckUse(i, declaration, enclosing);
            }
        }

        // __first(args)・__first(expand each args) (args が、空でありうる並びの仮引数)
        void CheckEnd(int at, PackDeclaration enclosing)
        {
            if (tokens[at + 1].Kind != ShaderSyntaxKind.OpenParenToken || Matching(tokens, at + 1) is not { } close)
            {
                return;
            }

            ShaderSyntaxToken[] argument = [.. tokens.Skip(at + 2).Take(close - at - 2).SkipWhile(t => t.Text is "expand" or "each")];

            if (argument is [{ Kind: ShaderSyntaxKind.IdentifierToken } value] && PackOf(enclosing, value.Text, at) is { } pack && !enclosing.NonEmpty.Contains(pack) && !IsNonEmptyBranch(at, pack))
            {
                report(tokens[at], $"並び {value.Text} は空でありうるので、{tokens[at].Text} を使用できません。関数に where nonempty({pack}) を書いてください。");
            }
        }

        // __packBranch(T, 空の場合, 空でない場合) の 3 番目の引数の中では、T は空でない。
        bool IsNonEmptyBranch(int at, string pack)
        {
            for (int i = at - 1, depth = 0; i > 0 && tokens[i].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken); i--)
            {
                depth += tokens[i].Kind switch { ShaderSyntaxKind.CloseParenToken => 1, ShaderSyntaxKind.OpenParenToken => -1, _ => 0 };

                if (depth >= 0)
                {
                    continue;
                }

                depth = 0;

                if (tokens[i - 1].Text == "__packBranch" && tokens[i + 1].Text == pack && tokens[i + 2].Kind == ShaderSyntaxKind.CommaToken
                    && Split([.. tokens.Skip(i + 1).Take(at - i)]).Count == 3)
                {
                    return true;
                }
            }

            return false;
        }

        // 仮引数 (expand each T args・T args) の並び。本体で同じ名前を再宣言した場合は特定しない。
        string? PackOf(PackDeclaration enclosing, string name, int before)
        {
            if (enclosing.Arguments.FirstOrDefault(a => a is [.., { Kind: ShaderSyntaxKind.IdentifierToken } last] && last.Text == name) is not { } parameter
                || parameter.SkipLast(1).Where(t => enclosing.Packs.Contains(t.Text)).ToArray() is not [var pack]
                || !parameter.SkipLast(1).All(t => t.Text is "expand" or "each" || t == pack))
            {
                return null;
            }

            for (int i = enclosing.Start; i < before; i++)
            {
                if (tokens[i].Text == name && tokens[i - 1].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken && tokens[i - 1].Text is not ("each" or "return"))
                {
                    return null;
                }
            }

            return pack.Text;
        }

        void CheckUse(int at, PackDeclaration declaration, PackDeclaration? enclosing)
        {
            // 可変長の並びが 1 つで、仮引数の最後にあるものだけを扱う。
            if (declaration.Packs is not [var pack] || declaration.Parameters[^1] != pack)
            {
                return;
            }

            int position = declaration.Parameters.Count - 1;
            List<List<ShaderSyntaxToken>>? written = null;
            int next = at + 1;

            if (tokens[next].Kind == ShaderSyntaxKind.LessThanToken)
            {
                if (ClosingAngle(tokens, next) is not { } angle)
                {
                    return;
                }

                written = Split([.. tokens.Skip(next + 1).Take(angle - next - 1)]);
                next = angle + 1;
            }
            else if (declaration.IsType)
            {
                return;
            }

            if (written is not null && written.Count >= position && (declaration.IsType || written.Count > position || declaration.Arguments.Count == 0))
            {
                List<List<ShaderSyntaxToken>> elements = [.. written.Skip(position)];

                if (elements is [var only] && only.SkipWhile(t => t.Text is "expand" or "each").ToArray() is [{ Kind: ShaderSyntaxKind.IdentifierToken } forwarded] && enclosing is not null
                    && (enclosing.Packs.Contains(forwarded.Text) || declarations.Any(d => d.IsType && d.Start < enclosing.Start && d.End >= enclosing.End && d.Packs.Contains(forwarded.Text))))
                {
                    CheckForwarded(at, declaration, enclosing, pack, forwarded.Text, written);
                }
                else if (!elements.Any(IsForwarded))
                {
                    CheckCount(at, declaration, pack, elements.Count, written);
                }

                return;
            }

            // 実引数の数で並びの数が決まる呼び出し。型引数で数の制約を渡したものは CheckCountConstraints が扱う。
            if (written is null && !declaration.IsType && next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.OpenParenToken && Matching(tokens, next) is { } close
                && declaration.Arguments.Count(a => a.Any(t => t.Text == pack)) == 1 && declaration.Arguments.All(a => a.All(t => t.Kind != ShaderSyntaxKind.EqualsToken))
                && declaration.Arguments.First(a => a.Any(t => t.Text == pack)).SkipLast(1).All(t => t.Text is "expand" or "each" || t.Text == pack))
            {
                List<List<ShaderSyntaxToken>> passed = Split([.. tokens.Skip(next + 1).Take(close - next - 1)]);
                int count = passed.Count - (declaration.Arguments.Count - 1);

                if (count >= 0 && !passed.Any(IsForwarded))
                {
                    CheckCount(at, declaration, pack, count, null);
                }
            }

            // ほかの並びを渡す引数は、数を特定できない。
            bool IsForwarded(List<ShaderSyntaxToken> argument)
                => argument.Any(t => t.Text is "expand" or "each" or "__trimFirst" or "__trimLast"
                                     || (enclosing is not null && (enclosing.Packs.Contains(t.Text) || PackOf(enclosing, t.Text, at) is not null)));
        }

        void CheckCount(int at, PackDeclaration declaration, string pack, int count, List<List<ShaderSyntaxToken>>? written)
        {
            // 関数の空の型引数は、CheckForward が報告する。
            if (count == 0 && declaration.IsType && declaration.NonEmpty.Contains(pack))
            {
                report(tokens[at], $"'{declaration.Name.Text}' は where nonempty({pack}) を必要とするので、空の並びでは使用できません。");
                return;
            }

            if (!declaration.Counts.TryGetValue(pack, out List<ShaderSyntaxToken>? right))
            {
                return;
            }

            if (right is [{ Kind: ShaderSyntaxKind.IdentifierToken } value] && declaration.Parameters.IndexOf(value.Text) is var index and >= 0)
            {
                right = written is not null && index < written.Count ? written[index] : [];
            }

            if (Evaluate(right) is { } expected && expected != count)
            {
                report(tokens[at], $"'{declaration.Name.Text}' の並びの数 ({count}) が、countof({pack}) の制約の数 ({expected}) と一致しません。");
            }
        }

        // bar<M, I>() (I の数が M であることを、囲む宣言の制約から確認できない)
        void CheckForwarded(int at, PackDeclaration declaration, PackDeclaration enclosing, string pack, string forwarded, List<List<ShaderSyntaxToken>> written)
        {
            if (declaration.IsType && declaration.NonEmpty.Contains(pack) && !enclosing.NonEmpty.Contains(forwarded) && !IsNonEmptyBranch(at, forwarded))
            {
                report(tokens[at], $"並び {forwarded} は空でありうるので、where nonempty({pack}) を必要とする '{declaration.Name.Text}' に渡せません。");
                return;
            }

            if (!declaration.Counts.TryGetValue(pack, out List<ShaderSyntaxToken>? right))
            {
                return;
            }

            List<ShaderSyntaxToken> required = right is [{ Kind: ShaderSyntaxKind.IdentifierToken } value] && declaration.Parameters.IndexOf(value.Text) is var index and >= 0
                ? index < written.Count ? written[index] : []
                : right;
            string text = string.Concat(required.Select(t => t.Text));
            string? known = enclosing.Counts.TryGetValue(forwarded, out List<ShaderSyntaxToken>? own) ? string.Concat(own.Select(t => t.Text)) : null;

            if (required.Count == 0 || text == known || text == $"countof({forwarded})" || (own is not null && Evaluate(own) is { } left && Evaluate(required) == left))
            {
                return;
            }

            report(tokens[at], $"並び {forwarded} の数が {text} であることを確認できないので、'{declaration.Name.Text}' の countof({pack}) の制約を満たしません。where countof({forwarded}) == {text} を書いてください。");
        }

        long? Evaluate(List<ShaderSyntaxToken> expression)
            => expression.Count > 0 && HlslTokenExpression.Create([.. expression], program.Tree.Root, compilation.TypeSystem.IsBuiltInTypeName) is { } node ? constants.Evaluate(node) : null;
    }

    private static List<PackDeclaration> CollectPacks(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<PackDeclaration> declarations = [];

        for (int i = 1; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.IdentifierToken || tokens[i + 1].Kind != ShaderSyntaxKind.LessThanToken
                || tokens[i - 1].Kind is not (ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken) && tokens[i - 1].Text is not ("struct" or "class")
                || tokens[i - 1].Text is "return" or "new" or "extension")
            {
                continue;
            }

            bool type = tokens[i - 1].Text is "struct" or "class";
            (List<string> parameters, List<string> packs, int next) = ReadParameters(tokens, i + 1);

            if (packs.Count == 0 || next >= tokens.Length)
            {
                continue;
            }

            List<List<ShaderSyntaxToken>> arguments = [];

            if (!type)
            {
                if (tokens[next].Kind != ShaderSyntaxKind.OpenParenToken || Matching(tokens, next) is not { } close)
                {
                    continue;
                }

                arguments = Split([.. tokens.Skip(next + 1).Take(close - next - 1)]);
                next = close + 1;
            }

            HashSet<string> nonEmpty = new(StringComparer.Ordinal);
            Dictionary<string, List<ShaderSyntaxToken>> counts = new(StringComparer.Ordinal);

            for (; next < tokens.Length && tokens[next].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken); next++)
            {
                if (tokens[next].Text != "where")
                {
                    continue;
                }

                List<ShaderSyntaxToken> clause = [.. tokens.Skip(next + 1).TakeWhile(t => t.Text != "where" && t.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))];

                if (clause is [{ Text: "nonempty" }, { Kind: ShaderSyntaxKind.OpenParenToken }, var target, ..])
                {
                    nonEmpty.Add(target.Text);
                }
                else if (clause is [{ Text: "countof" }, { Kind: ShaderSyntaxKind.OpenParenToken }, var counted, { Kind: ShaderSyntaxKind.CloseParenToken }, { Kind: ShaderSyntaxKind.EqualsEqualsToken }, .. var right])
                {
                    counts[counted.Text] = right;
                }
            }

            int end = next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.OpenBraceToken ? MatchingBrace(tokens, next) ?? next : next;
            declarations.Add(new PackDeclaration(tokens[i], type, parameters, packs, nonEmpty, counts, arguments, next, end));
        }

        return declarations;
    }

    /// <summary>名前を宣言しているように見える位置の数。</summary>
    private static int CountDeclarations(ImmutableArray<ShaderSyntaxToken> tokens, string name)
    {
        int count = 0;

        for (int i = 1; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text == name && tokens[i + 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken
                && (tokens[i - 1].Text is "struct" or "class" or "extension" || (tokens[i - 1].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken && tokens[i - 1].Text is not ("return" or "else" or "new"))))
            {
                count++;
            }
        }

        return count;
    }

    private static int? ClosingAngle(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length && tokens[i].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken); i++)
        {
            depth += tokens[i].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, _ => 0 };

            if (depth == 0)
            {
                return i;
            }
        }

        return null;
    }
}
