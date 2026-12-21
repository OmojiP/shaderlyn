using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>ファイルの読み取りと、条件以外の指令。</summary>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>ファイルのトークンを前から読む。</summary>
    private sealed class SourceReader(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        public ImmutableArray<ShaderSyntaxToken> Tokens { get; } = tokens;

        public int Index { get; set; }

        public bool AtEnd => Index >= Tokens.Length;

        public bool AtDirective => SourceLines.IsDirectiveAt(Tokens, Index);

        /// <summary>今の行の残りを読み、次の行へ進む。</summary>
        public ImmutableArray<ShaderSyntaxToken> TakeLine()
        {
            int start = Index;

            while (!AtEnd && !Tokens[Index].IsAtLineStart)
            {
                Index++;
            }

            return Tokens[start..Index];
        }
    }

    private void ProcessFile(SourceText text, NodeBuilder output)
    {
        SourceReader reader = new(Lex(text));
        ProcessLines(reader, output, isInConditional: false);
    }

    private ImmutableArray<ShaderSyntaxToken> Lex(SourceText text)
    {
        ImmutableArray<ShaderLexer.LexerDiagnostic> diagnostics;
        ImmutableArray<ShaderSyntaxToken> tokens;

        if (_options.TokenCache is { } cache && _options.CommentLineContinuation && _options.ReportsUnterminatedComment && !_options.NestedBlockComments)
        {
            tokens = cache.GetOrLex(text, out diagnostics);
        }
        else
        {
            tokens = new ShaderLexer(text)
            {
                CommentLineContinuation = _options.CommentLineContinuation,
                ReportsUnterminatedComment = _options.ReportsUnterminatedComment,
                NestedBlockComments = _options.NestedBlockComments,
            }.Lex(out diagnostics);
        }

        foreach (ShaderLexer.LexerDiagnostic diagnostic in diagnostics)
        {
            Report(ShaderDescriptors.SyntaxError, Location.Create(text, diagnostic.Span), diagnostic.Message);
        }

        return tokens is [.., { Kind: ShaderSyntaxKind.EndOfFileToken }] ? tokens.RemoveAt(tokens.Length - 1) : tokens;
    }

    /// <summary>指令とコードを順に処理する。分岐の中では、分岐を終える指令の手前で戻る。</summary>
    private void ProcessLines(SourceReader reader, NodeBuilder output, bool isInConditional)
    {
        while (!reader.AtEnd)
        {
            if (!reader.AtDirective)
            {
                ProcessCode(reader, output);
                continue;
            }

            string name = SourceLines.NameAt(reader.Tokens, reader.Index)?.Text ?? string.Empty;

            if (name is "elif" or "else" or "endif")
            {
                if (isInConditional)
                {
                    return;
                }

                ReportError(reader.Tokens[reader.Index + 1], $"対応する #if がない #{name} です。");
                reader.Index = SourceLines.EndOfLine(reader.Tokens, reader.Index);
                continue;
            }

            ProcessDirective(reader, name, output);
        }
    }

    private void ProcessDirective(SourceReader reader, string name, NodeBuilder output)
    {
        if (SourceLines.NameAt(reader.Tokens, reader.Index) is not { } directive)
        {
            // 内容のない # だけの行。C では空指令として許される。
            reader.Index++;
            return;
        }

        if (name is "if" or "ifdef" or "ifndef")
        {
            ProcessConditional(reader, output);
            return;
        }

        reader.Index += 2;
        ImmutableArray<ShaderSyntaxToken> line = reader.TakeLine();

        // 環境が受け付けない指令 (Unity の #line など)。
        if (_options.UnsupportedDirectives.Contains(name))
        {
            Report(ShaderDescriptors.UnsupportedDeclaration, directive.GetLocation(), $"#{name} 指令", _options.DescribeUnavailable());
            return;
        }

        // 環境が足した取り込みの指令 (Unity の #include_with_pragmas など)。
        if (_options.AdditionalIncludeDirectives.Contains(name))
        {
            ProcessInclude(directive, line, output);
            return;
        }

        // GLSL の予約された名前の検査と、拡張を有効にした位置の検査は、指令の位置を使用する。
        if (_options.GlslRules && (name == "include" || (name is "define" or "undef" && !line.IsEmpty)))
        {
            output.Add(new DirectiveNode(directive, name == "include" ? [] : [line[0]]));
        }

        switch (name)
        {
            case "define":
                ProcessDefine(directive, line);
                break;

            case "undef":
                ProcessUndef(directive, line);
                break;

            case "include":
                ProcessInclude(directive, line, output);
                break;

            case "pragma":
                ProcessPragma(line);
                break;

            case "error":
                ProcessError(directive, line, output);
                break;

            case "warning":
                break;

            case "line":
                CheckLineDirective(directive, line);
                break;

            // 展開には影響しないが、書いた位置より後ろにだけ有効になる指令。
            case "version" or "extension":
            case var _ when _options.Language?.IsLanguageDirective(name) == true:
                output.Add(new DirectiveNode(directive, line));
                break;

            default:
                ReportError(directive, $"不明なプリプロセッサ指令です: '#{directive.Text}'");
                break;
        }
    }

    private void ProcessDefine(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line is not [{ Kind: ShaderSyntaxKind.IdentifierToken } name, ..])
        {
            ReportError(line.IsEmpty ? directive : line[0], "#define にはマクロ名が必要です。");
            return;
        }

        MacroDefinition definition = MacroDefinition.Parse(line, ReportError);
        CheckRedefinition(name, definition);

        if (IsInRootFile(name))
        {
            _records.WrittenDefinitions.Add((definition, _space.ToCondition(_path)));
        }

        _table.Set(name.Text, _path, definition);
    }

    /// <summary>中身の違う再定義を報告する。どちらが使用されるかが読み手に伝わらないためである。</summary>
    /// <remarks>
    /// 利用者のファイルに書かれた定義だけを比較する。Unity のヘッダは、取り込む順序で中身を差し替える書き方を多用している。
    /// </remarks>
    private void CheckRedefinition(ShaderSyntaxToken name, MacroDefinition definition)
    {
        if (!IsUserFile(name.Source.FilePath))
        {
            return;
        }

        foreach (MacroChoice previous in _table.Lookup(name.Text, _path))
        {
            if (previous.Definition is not { IsSymbolValue: false } written
                || !IsUserFile(written.NameToken.Source.FilePath)
                || MacroDefinition.HasSameBody(written, definition, _options.GlslRules))
            {
                continue;
            }

            SymbolCondition both = _space.ToCondition(_space.And(_path, previous.When));

            // どの構成でも起きる再定義は、解析しているファイルの中で完結する場合だけ報告する。
            if (both.IsAlways && !(IsInRootSource(name) && IsInRootSource(written.NameToken)))
            {
                continue;
            }

            Report(ShaderDescriptors.MacroRedefinition, name.GetLocation(),
                $"マクロ '{name.Text}' を中身を変えて再定義しています"
                + (both.IsAlways ? string.Empty : $" ({both} のとき)")
                + "。#undef してから定義してください。");
            return;
        }
    }

    private void ProcessUndef(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line is not [{ Kind: ShaderSyntaxKind.IdentifierToken } name, ..])
        {
            ReportError(line.IsEmpty ? directive : line[0], "#undef にはマクロ名が必要です。");
            return;
        }

        _table.Set(name.Text, _path, null);
    }

    private void ProcessPragma(ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line.IsEmpty)
        {
            return;
        }

        _records.Pragmas.Add(new PragmaDirective(line, line[0]));

        if (line is [{ Text: "once" } once] && _options.HonorPragmaOnce)
        {
            string marker = OnceMarkerPrefix + once.Source.FilePath;
            _table.Set(marker, _path, new MacroDefinition(marker, once, isFunctionLike: false, [], isVariadic: false, []));
        }
    }

    /// <summary>到達した <c>#error</c> を、その位置を通る構成とともに記録する。</summary>
    /// <remarks>診断にはしない。「この構成では使用できない」という印として書かれることが多い。</remarks>
    private void ProcessError(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line, NodeBuilder output)
    {
        SymbolCondition condition = _space.ToCondition(_path);
        _records.ErrorPaths.Add(_path);

        if (_space.Implies(Presence.Always, _path))
        {
            _records.ReachedErrorDirectives.Add(directive.GetLocation());
            output.Add(new DirectiveNode(directive, line));
        }
        else if (!condition.IsUnknown)
        {
            _records.ConditionalErrorDirectives.Add(new(directive.GetLocation(), condition));
        }
    }

    /// <summary><c>#line</c> の形を検査する。行番号は付け替えない。</summary>
    /// <remarks>
    /// 行番号の式の後ろに、ファイル名の文字列か、文字列の番号の式 (GLSL) を 1 つ書ける。どれもマクロを展開してから読む。
    /// </remarks>
    private void CheckLineDirective(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line.IsEmpty)
        {
            // Slang は行番号を書かない #line を許す (付け替えを元に戻す)。
            if (_options.Language?.AllowsBareLineDirective != true)
            {
                ReportError(directive, "#line の後には行番号が必要です。");
            }

            return;
        }

        ImmutableArray<ShaderSyntaxToken> expanded = _expander.Expand(line, _path, out _)[0].Tokens;
        int index = 0;

        for (int operand = 0; operand < 2 && index < expanded.Length; operand++)
        {
            if (operand == 1 && expanded[index].Kind == ShaderSyntaxKind.StringLiteralToken)
            {
                index++;
                break;
            }

            ConditionalExpressionEvaluator.EvaluatePrefix(expanded[index..], out int consumed, out string? error);

            if (error is not null)
            {
                ReportError(line[0], $"#line の式を解析できません: {error}");
                return;
            }

            index += consumed;
        }

        if (index < expanded.Length)
        {
            ReportError(line[0], $"#line の後に余分な記述があります: '{expanded[index].Text}'");
        }
    }
}
