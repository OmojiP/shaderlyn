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
        SourceReader reader = new(Lex(text, out ImmutableArray<ShaderLexer.LexerDiagnostic> unclosed));
        List<TextSpan>? outer = _skippedSpans;
        _skippedSpans = unclosed.IsEmpty ? null : [];
        ProcessLines(reader, output, isInConditional: false);

        // 通らない分岐の中の閉じていない引用符 (don't など) は、コンパイラが無視する。
        foreach (ShaderLexer.LexerDiagnostic diagnostic in unclosed)
        {
            if (!_skippedSpans!.Any(s => s.Contains(diagnostic.Span.Start)))
            {
                Report(ShaderDescriptors.SyntaxError, Location.Create(text, diagnostic.Span), diagnostic.Message);
            }
        }

        _skippedSpans = outer;
    }

    /// <summary>閉じていない引用符を、通らない分岐の中でもエラーにするか。GLSL は <c>"</c> だけ、Unity は取り込んだファイルだけをエラーにする。</summary>
    private bool RejectsUnclosedInSkippedCode(SourceText text, char quote)
        => _options.UnityRules ? text != _root : _options.GlslRules && quote == '"';

    /// <summary>字句解析し、問題を報告する。閉じていない引用符は、通らない分岐の中にあるかが決まるまで報告を待つ。</summary>
    private ImmutableArray<ShaderSyntaxToken> Lex(SourceText text, out ImmutableArray<ShaderLexer.LexerDiagnostic> unclosed)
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

        unclosed = diagnostics.IsEmpty ? [] : [.. diagnostics.Where(d => d.Quote is { } quote && !RejectsUnclosedInSkippedCode(text, quote))];

        foreach (ShaderLexer.LexerDiagnostic diagnostic in diagnostics)
        {
            if (unclosed.Contains(diagnostic))
            {
                continue;
            }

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
            if (_options.Language?.UsesFxcDirectiveRules == true)
            {
                ReportError(reader.Tokens[reader.Index], "FXC は、# だけの行をエラーにします。");
            }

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

        // 環境が受け付けない指令。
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
            ReportInvalidName(directive, line);
            return;
        }

        bool fxc = _options.UnityRules || _options.Language?.UsesFxcDirectiveRules == true;

        if (fxc && !System.Text.Ascii.IsValid(name.Text))
        {
            ReportError(name, $"マクロ名 '{name.Text}' に使用できるのは、英数字と _ だけです。");
            return;
        }

        if (name.Text == "defined" && !_options.UnityRules && !_options.GlslRules && _options.Language?.RejectsExtraDirectiveTokens != true)
        {
            ReportError(name, "'defined' はマクロ名に使用できません。");
            return;
        }

        MacroDefinition definition = MacroDefinition.Parse(
            line, ReportError, fxc ? $"{(_options.UnityRules ? "Unity のプリプロセッサ" : "FXC")} は、可変長のマクロに対応していません。" : null);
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

        Diagnostic? reported = null;
        Presence redefined = Presence.Never;

        foreach (MacroChoice previous in _table.Lookup(name.Text, _path))
        {
            if (previous.Definition is not { IsSymbolValue: false } written
                || !IsUserFile(written.NameToken.Source.FilePath)
                || MacroDefinition.HasSameBody(written, definition, _options.GlslRules))
            {
                continue;
            }

            Presence when = _space.And(_path, previous.When);
            SymbolCondition both = _space.ToCondition(when);
            bool isInRoot = IsInRootSource(name) && IsInRootSource(written.NameToken);

            // どの構成でも起きる再定義は、解析しているファイルの中で完結する場合だけ報告する。
            if (both.IsAlways && !isInRoot)
            {
                continue;
            }

            reported ??= Diagnostic.Create(ShaderDescriptors.MacroRedefinition, name.GetLocation(),
                $"マクロ '{name.Text}' を中身を変えて再定義しています"
                + (both.IsAlways ? string.Empty : $" ({both} のとき)")
                + "。#undef してから定義してください。");

            if (isInRoot)
            {
                _records.Diagnostics.Add(reported);
                return;
            }

            redefined = _space.Or(redefined, when);
        }

        if (reported is not null)
        {
            _records.Diagnostics.Add(reported);
            _records.CrossFileRedefinitions.Add((name.Text, redefined, reported));
        }
    }

    /// <summary>ファイルをまたぐ再定義のうち、分岐ごとの再定義を合わせるとどの構成でも起きるものの報告を除く。</summary>
    /// <remarks>どの構成でも起きる再定義は、取り込んだファイルの定義を意図して差し替えるものとして扱う。</remarks>
    private void RemoveUnconditionalRedefinitions()
    {
        HashSet<Diagnostic> removed = new(ReferenceEqualityComparer.Instance);

        foreach (IGrouping<string, (string Name, Presence When, Diagnostic Diagnostic)> macro in _records.CrossFileRedefinitions.GroupBy(r => r.Name, StringComparer.Ordinal))
        {
            if (macro.Aggregate(Presence.Always, (rest, r) => _space.And(rest, r.When.Not())).Kind == PresenceKind.Never)
            {
                removed.UnionWith(macro.Select(r => r.Diagnostic));
            }
        }

        _records.Diagnostics.RemoveAll(removed.Contains);
    }

    private void ProcessUndef(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line is not [{ Kind: ShaderSyntaxKind.IdentifierToken } name, ..])
        {
            ReportInvalidName(directive, line);
            return;
        }

        _table.Set(name.Text, _path, null);
    }

    /// <summary><c>#define</c> と <c>#undef</c> の名前の誤りを報告する。Unity は、名前以外の記述を無視してコンパイルを続ける。</summary>
    private void ReportInvalidName(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (_options.UnityRules && !line.IsEmpty)
        {
            Report(ShaderDescriptors.ExtraTokensAfterConditionName, line[0].GetLocation(), $"#{directive.Text} にはマクロ名が必要です。この行は無視されます。");
            return;
        }

        ReportError(line.IsEmpty ? directive : line[0], $"#{directive.Text} にはマクロ名が必要です。");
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

        // Unity は、解釈できない記述を無視する。
        if (_options.UnityRules)
        {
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
