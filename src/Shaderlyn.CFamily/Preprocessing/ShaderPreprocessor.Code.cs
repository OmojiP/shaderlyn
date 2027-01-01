using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>指令以外のコードの処理。マクロの呼び出しの範囲を決めて展開する。</summary>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>指令の行をまたぐ呼び出しを、分岐の選び方ごとに分ける数の上限。</summary>
    private const int MaxInvocationPaths = 64;

    /// <summary>次の指令の行までのコードを処理する。</summary>
    private void ProcessCode(SourceReader reader, NodeBuilder output)
    {
        while (!reader.AtEnd && !reader.AtDirective)
        {
            ShaderSyntaxToken token = reader.Tokens[reader.Index];

            if (_options.GlslRules && token.Kind is ShaderSyntaxKind.HashHashToken or ShaderSyntaxKind.HashToken && ReportGlslHash(token))
            {
                reader.Index = SourceLines.EndOfLine(reader.Tokens, reader.Index);
                continue;
            }

            if (token.Kind != ShaderSyntaxKind.IdentifierToken)
            {
                output.Add(token);
                reader.Index++;
                continue;
            }

            if (token.IsAtLineStart && token.Text == _options.DefineAlias)
            {
                reader.Index++;
                ProcessDefine(token, reader.TakeLine());
                continue;
            }

            if (_table.IsTracked(token.Text) || _expander.ExpandsUndefined(token.Text))
            {
                ExpandInvocation(reader, output);
                continue;
            }

            output.Add(token);
            reader.Index++;
        }
    }

    /// <summary>GLSL で、行の途中の <c>#</c> と行頭の <c>##</c> を報告する。</summary>
    /// <returns>行の残りを読み飛ばす場合は <see langword="true"/>。</returns>
    private bool ReportGlslHash(ShaderSyntaxToken token)
    {
        if (token.Kind == ShaderSyntaxKind.HashHashToken && token.IsAtLineStart)
        {
            ReportError(token, "不明なプリプロセッサ指令です: '##'");
            return true;
        }

        if (token.Kind == ShaderSyntaxKind.HashToken)
        {
            ReportError(token, "行の途中に # を書けません (プリプロセッサ指令の前には字句を書けません)。");
        }

        return false;
    }

    /// <summary>今の位置の名前をマクロとして展開する。関数形式なら、呼び出しの閉じ括弧までを範囲にする。</summary>
    private void ExpandInvocation(SourceReader reader, NodeBuilder output)
    {
        int start = reader.Index;
        int end = start + 1;

        while (true)
        {
            List<ExpandedChoice> choices = _expander.Expand(reader.Tokens[start..end], _path, out bool pendingCall);

            if (pendingCall && NextCodeToken(reader.Tokens, end) is { } open && reader.Tokens[open].Kind == ShaderSyntaxKind.OpenParenToken)
            {
                if (FindCallEnd(reader.Tokens, open) is { } close)
                {
                    end = close;
                    continue;
                }

                reader.Index = end;
                ExpandAcrossDirectives(reader, start, output);
                return;
            }

            reader.Index = end;
            Emit(choices, output);
            return;
        }
    }

    /// <summary>次のコードのトークンを探す。指令の行は飛ばす。</summary>
    private static int? NextCodeToken(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        while (index < tokens.Length && SourceLines.IsDirectiveAt(tokens, index))
        {
            // 分岐を終える指令の先は、呼び出しの続きとは限らない。
            if (SourceLines.NameAt(tokens, index)?.Text is "elif" or "else" or "endif")
            {
                return null;
            }

            index = SourceLines.EndOfLine(tokens, index);
        }

        return index < tokens.Length ? index : null;
    }

    /// <summary>呼び出しの閉じ括弧の次の位置を返す。間に指令の行があれば <see langword="null"/>。</summary>
    private static int? FindCallEnd(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length && !SourceLines.IsDirectiveAt(tokens, i); i++)
        {
            depth += tokens[i].Kind switch
            {
                ShaderSyntaxKind.OpenParenToken => 1,
                ShaderSyntaxKind.CloseParenToken => -1,
                _ => 0,
            };

            if (depth == 0)
            {
                return i + 1;
            }
        }

        return null;
    }

    private void Emit(List<ExpandedChoice> choices, NodeBuilder output)
    {
        if (choices is [var only])
        {
            output.AddRange(only.Tokens);
            return;
        }

        output.Add(new ChoiceNode([.. choices.Where(c => !c.Tokens.IsEmpty).Select(c => new ChoiceBranch(c.When, new NodeSequence([new TokenRun(c.Tokens)])))], isExpansion: true));
    }

    /// <summary>指令の行をまたぐ呼び出しの、ある分岐の選び方でのトークン。</summary>
    private sealed record InvocationPath(Presence When, ImmutableArray<ShaderSyntaxToken> Tokens, int Depth);

    /// <summary>実引数の途中に <c>#if</c> がある呼び出しを、分岐の選び方ごとに 1 つのトークン列にしてから展開する。</summary>
    /// <param name="reader">マクロの名前の次にあるリーダー。呼び出しの終わりへ進める。</param>
    /// <param name="start">マクロの名前の位置。</param>
    /// <param name="output">出力先。</param>
    private void ExpandAcrossDirectives(SourceReader reader, int start, NodeBuilder output)
    {
        List<InvocationPath> paths = [new(Presence.Always, reader.Tokens[start..reader.Index], 0)];
        Presence outer = _path;
        bool opened = false;

        while (!reader.AtEnd && (!opened || paths.Exists(p => p.Depth > 0)))
        {
            paths = ReadInvocationPart(reader, paths);
            opened |= paths.Exists(p => p.Depth > 0);
        }

        List<ExpandedChoice> choices = [];

        foreach (InvocationPath path in paths)
        {
            Presence at = _space.And(outer, path.When);

            foreach (ExpandedChoice choice in _expander.Expand(path.Tokens, at, out _))
            {
                choices.Add(new(_space.And(path.When, choice.When), choice.Tokens));
            }
        }

        Emit(choices, output);
    }

    /// <summary>呼び出しの続きを、次のトークンか <c>#if</c> の連なり 1 つ分だけ読む。</summary>
    private List<InvocationPath> ReadInvocationPart(SourceReader reader, List<InvocationPath> paths)
    {
        if (!reader.AtDirective)
        {
            ShaderSyntaxToken token = reader.Tokens[reader.Index++];
            int change = token.Kind switch
            {
                ShaderSyntaxKind.OpenParenToken => 1,
                ShaderSyntaxKind.CloseParenToken => -1,
                _ => 0,
            };

            return [.. paths.Select(p => new InvocationPath(p.When, p.Tokens.Add(token), p.Depth + change))];
        }

        if (SourceLines.NameAt(reader.Tokens, reader.Index)?.Text is not ("if" or "ifdef" or "ifndef"))
        {
            // 呼び出しの途中のほかの指令は、トークンを出力しない指令として処理する。
            ProcessDirective(reader, SourceLines.NameAt(reader.Tokens, reader.Index)?.Text ?? string.Empty, new NodeBuilder());
            return paths;
        }

        ConditionalChain chain = new(reader.Tokens[reader.Index + 1]);
        Presence outer = _path;
        List<InvocationPath> results = [];

        while (!reader.AtEnd)
        {
            ShaderSyntaxToken directive = reader.Tokens[reader.Index + 1];

            if (directive.TextIs("endif"))
            {
                reader.Index += 2;
                reader.TakeLine();
                break;
            }

            Presence branch = ReadBranch(reader, chain);
            Presence at = _space.And(outer, branch);

            if (at.Kind == PresenceKind.Never)
            {
                SkipBranch(reader, chain, directive);
                continue;
            }

            List<InvocationPath> inside = Narrow(paths, branch);
            _path = at;

            while (!reader.AtEnd && !(reader.AtDirective && SourceLines.NameAt(reader.Tokens, reader.Index)?.Text is "elif" or "else" or "endif"))
            {
                inside = ReadInvocationPart(reader, inside);
            }

            _path = outer;
            results.AddRange(inside);
        }

        results.AddRange(Narrow(paths, chain.Remaining));
        return results.Count <= MaxInvocationPaths ? results : [.. results.Take(MaxInvocationPaths)];
    }

    private List<InvocationPath> Narrow(List<InvocationPath> paths, Presence when)
        =>
        [
            .. paths.Select(p => p with { When = _space.And(p.When, when) })
                .Where(p => _space.Overlaps(_path, p.When)),
        ];
}
