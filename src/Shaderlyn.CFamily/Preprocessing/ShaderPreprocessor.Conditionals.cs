using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary><c>#if</c> から <c>#endif</c> までの処理。</summary>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>GLSL (glslang) が許す <c>#if</c> の入れ子の段数 (maxIfNesting)。</summary>
    private const int MaxGlslNesting = 65;

    private int _nesting;

    /// <summary><c>#if</c> から <c>#endif</c> までの連なりの状態。</summary>
    private sealed class ConditionalChain(ShaderSyntaxToken directive)
    {
        /// <summary>連なりを始めた指令名のトークン。</summary>
        public ShaderSyntaxToken Directive { get; } = directive;

        /// <summary>まだどの分岐も通っていない構成。</summary>
        public Presence Remaining { get; set; } = Presence.Always;

        /// <summary>今までの条件に書かれた名前。</summary>
        public List<string> Names { get; } = [];

        public bool SeenElse { get; set; }
    }

    /// <summary>連なりの次の分岐の指令を読み、分岐を通る構成を求める。</summary>
    /// <param name="reader">分岐の指令の行にあるリーダー。次の行へ進める。</param>
    /// <param name="chain">連なり。</param>
    /// <returns>分岐を通る構成。囲む分岐の条件は含まない。</returns>
    private Presence ReadBranch(SourceReader reader, ConditionalChain chain)
    {
        ShaderSyntaxToken directive = reader.Tokens[reader.Index + 1];
        reader.Index += 2;
        ImmutableArray<ShaderSyntaxToken> line = reader.TakeLine();
        Presence at = _space.And(_path, chain.Remaining);
        Presence condition;

        if (directive.TextIs("else"))
        {
            CheckBareDirective("else", line);

            if (chain.SeenElse)
            {
                ReportRepeatedElse(directive);
            }

            chain.SeenElse = true;
            condition = Presence.Always;
        }
        else
        {
            if (chain.SeenElse)
            {
                ReportError(directive, "#else より後に #elif は書けません。");
            }

            condition = directive.Text is "ifdef" or "ifndef" ? ReadDefinedLine(directive, line, at) : ReadExpressionLine(directive, line, at);

            foreach (ShaderSyntaxToken name in line.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && !t.TextIs("defined")))
            {
                chain.Names.Add(name.Text);
            }
        }

        Presence branch = _space.And(condition, chain.Remaining);
        chain.Remaining = _space.And(chain.Remaining, condition.Not());
        return branch;
    }

    private Presence ReadExpressionLine(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line, Presence at)
    {
        RecordConditionalIdentifiers(line);

        // Unity は評価しない #elif も、Slang は #if だけをエラーにする。
        if (line.IsEmpty && (_options.UnityRules || (_space.IsPossible(at) && (directive.TextIs("if") || !RejectsExtraTokens || _options.GlslRules))))
        {
            ReportError(directive, $"#{directive.Text} には条件式が必要です。");
            return Presence.Never;
        }

        if (!_space.IsPossible(at) || NoteIfNeverTrue(line, directive))
        {
            return Presence.Never;
        }

        List<ShaderSyntaxToken>? undefined = _options.RecordUndefinedConditionIdentifiers ? [] : null;
        Presence holds = _conditions.Read(line, at, out string? error, undefined);

        if (error is not null)
        {
            ReportError(line[0], error);
        }

        foreach (ShaderSyntaxToken identifier in undefined ?? [])
        {
            // 引数を閉じずに展開できなかった関数形式のマクロ (#if foobar(1) は定義されているので除く。
            if (_table.WhenDefined(identifier.Text, at).Kind == PresenceKind.Never)
            {
                _records.UndefinedConditionIdentifiers.Add(new UndefinedConditionIdentifier(line[0], identifier.Text));
            }
        }

        return holds;
    }

    private Presence ReadDefinedLine(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line, Presence at)
    {
        if (line is not [{ Kind: ShaderSyntaxKind.IdentifierToken } name, ..])
        {
            ReportError(line.IsEmpty ? directive : line[0], "#ifdef / #ifndef にはマクロ名が必要です。");
            return Presence.Never;
        }

        bool expectDefined = directive.TextIs("ifdef");
        _records.ConditionalIdentifiers.Add(name);

        // 後ろの記述は評価に使用しない。コンパイラと同じく、名前 1 つだけで決める。
        if (line.Length > 1)
        {
            ReportExtraTokensAfterConditionName(directive, line, expectDefined);
        }

        if (!_space.IsPossible(at))
        {
            return Presence.Never;
        }

        Presence defined = _table.WhenDefined(name.Text, at);
        return expectDefined ? defined : defined.Not();
    }

    private void ProcessConditional(SourceReader reader, NodeBuilder output)
    {
        ConditionalChain chain = new(reader.Tokens[reader.Index + 1]);
        Presence outer = _path;
        ImmutableArray<ChoiceBranch>.Builder branches = ImmutableArray.CreateBuilder<ChoiceBranch>();
        bool closed = false;

        if (_options.GlslRules && _nesting == MaxGlslNesting)
        {
            ReportError(chain.Directive, "#if の入れ子が深すぎます (65 段まで)。");
        }

        _nesting++;

        while (!reader.AtEnd && !closed)
        {
            ShaderSyntaxToken directive = reader.Tokens[reader.Index + 1];

            if (directive.TextIs("endif"))
            {
                reader.Index += 2;
                CheckBareDirective("endif", reader.TakeLine());
                closed = true;
                break;
            }

            Presence branch = ReadBranch(reader, chain);
            Presence path = _space.And(outer, branch);

            if (path.Kind == PresenceKind.Never)
            {
                SkipBranch(reader, chain, directive);
                continue;
            }

            NodeBuilder body = new();
            _path = path;
            _records.Branches.Add((directive, path));
            ProcessLines(reader, body, isInConditional: true);
            _path = outer;
            branches.Add(new ChoiceBranch(branch, body.ToSequence()));
        }

        _nesting--;

        if (!closed)
        {
            ReportUnterminated(chain, reader);
        }

        AddChoice(output, branches.ToImmutable());
    }

    /// <summary>分岐を出力に加える。囲む構成のすべてが通る分岐は、条件を付けずに加える。</summary>
    private void AddChoice(NodeBuilder output, ImmutableArray<ChoiceBranch> branches)
    {
        if (branches is [var only] && _space.Implies(_path, only.When))
        {
            output.Add(only.Body);
        }
        else if (!branches.IsEmpty)
        {
            output.Add(new ChoiceNode([.. branches.Where(b => !b.Body.Children.IsEmpty)]));
        }
    }

    /// <summary>どの構成も通らない分岐を読み飛ばす。現れた名前は、未使用などの誤った報告を防ぐために記録する。</summary>
    /// <remarks>コンパイラは読み飛ばす分岐の中の指令の並びも検査するので、入れ子の <c>#else</c> の重複などは有効な分岐と同じく報告する。</remarks>
    private void SkipBranch(SourceReader reader, ConditionalChain chain, ShaderSyntaxToken directive)
    {
        // 読み飛ばす分岐の中の入れ子ごとに、#else を見たか。
        Stack<bool> nested = new();

        while (!reader.AtEnd)
        {
            if (!reader.AtDirective)
            {
                RecordSkipped(reader.Tokens[reader.Index]);
                reader.Index++;
                continue;
            }

            string name = SourceLines.NameAt(reader.Tokens, reader.Index)?.Text ?? string.Empty;

            if (nested.Count == 0 && name is "elif" or "else" or "endif")
            {
                ShaderSyntaxToken end = reader.Tokens[reader.Index + 1];
                _skippedSpans?.Add(TextSpan.FromBounds(directive.Span.End, end.Span.Start));

                if (end.Span.Start > directive.Span.End && (IsInRootFile(end) || IsUserFile(end.Source.FilePath)))
                {
                    (IsInRootFile(end) ? _records.InactiveRegions : _records.UserHeaderInactiveRegions).Add(new InactiveRegion(
                        Location.Create(end.Source, TextSpan.FromBounds(directive.Span.End, end.Span.Start)),
                        [.. chain.Names]));
                }

                return;
            }

            ShaderSyntaxToken nameToken = reader.Tokens[reader.Index + 1];
            reader.Index++;
            ImmutableArray<ShaderSyntaxToken> line = reader.TakeLine();

            switch (name)
            {
                case "if" or "ifdef" or "ifndef":
                    if (_options.GlslRules && _nesting + nested.Count == MaxGlslNesting)
                    {
                        ReportError(nameToken, "#if の入れ子が深すぎます (65 段まで)。");
                    }

                    nested.Push(false);
                    RecordConditionalIdentifiers(line[1..]);
                    CheckSkippedCondition(nameToken, line[1..]);
                    break;
                case "elif":
                    if (nested.TryPeek(out bool seenElse) && seenElse)
                    {
                        ReportError(nameToken, "#else より後に #elif は書けません。");
                    }

                    RecordConditionalIdentifiers(line[1..]);
                    CheckSkippedCondition(nameToken, line[1..]);
                    break;
                case "else":
                    CheckBareDirective("else", line[1..]);

                    if (nested.TryPop(out bool seen))
                    {
                        if (seen)
                        {
                            ReportRepeatedElse(nameToken);
                        }

                        nested.Push(true);
                    }

                    break;
                case "endif":
                    CheckBareDirective("endif", line[1..]);
                    nested.TryPop(out _);
                    break;
                default:
                    if (_options.UnityRules && line.Length == 1 && name is "define" or "undef" or "include" or "line")
                    {
                        ReportError(nameToken, $"#{name} には引数が必要です。");
                    }

                    foreach (ShaderSyntaxToken token in line)
                    {
                        RecordSkipped(token);
                    }

                    break;
            }
        }
    }

    /// <summary>通らない分岐の中の条件の行を検査する。C の規則では検査しない。</summary>
    private void CheckSkippedCondition(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (_options.GlslRules || !RejectsExtraTokens)
        {
            return;
        }

        bool named = directive.Text is "ifdef" or "ifndef";

        if (line.IsEmpty)
        {
            if (_options.UnityRules)
            {
                ReportError(directive, named ? "#ifdef / #ifndef にはマクロ名が必要です。" : $"#{directive.Text} には条件式が必要です。");
            }
        }
        else if (named && line.Length > 1 && line[0].Kind == ShaderSyntaxKind.IdentifierToken)
        {
            ReportExtraTokensAfterConditionName(directive, line, directive.TextIs("ifdef"));
        }
    }

    /// <summary>2 つ目の <c>#else</c> を報告する。Unity はエラーにせず、最初の <c>#else</c> だけを使用する。</summary>
    private void ReportRepeatedElse(ShaderSyntaxToken directive)
    {
        const string Message = "1 つの #if に #else は 1 つしか書けません。";

        if (_options.UnityRules)
        {
            Report(ShaderDescriptors.ExtraTokensAfterConditionName, directive.GetLocation(), Message + "2 つ目からの #else の中は無視されます。");
            return;
        }

        ReportError(directive, Message);
    }

    private void RecordSkipped(ShaderSyntaxToken token)
    {
        if (token.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            _records.SkippedIdentifiers.Add(token);
        }
    }

    private void RecordConditionalIdentifiers(ImmutableArray<ShaderSyntaxToken> line)
        => _records.ConditionalIdentifiers.AddRange(line.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && !t.TextIs("defined")));

    private void ReportUnterminated(ConditionalChain chain, SourceReader reader)
    {
        // GLSL (glslang) はファイルの終わりで 1 度だけ報告する。閉じていない #if の行は文に書く。
        if (_options.GlslRules)
        {
            if (_nesting == 0)
            {
                SourceText source = reader.Tokens[^1].Source;
                int line = chain.Directive.GetLocation().LineSpan.Start.Line + 1;
                Report(ShaderDescriptors.PreprocessorError, Location.Create(source, new TextSpan(source.Length, 0)),
                    $"#if ({line.ToString(System.Globalization.CultureInfo.InvariantCulture)} 行目) に対応する #endif が存在しません。");
            }

            return;
        }

        ReportError(chain.Directive, "#if に対応する #endif が存在しません。");
    }

    /// <summary>指令の余分な記述を、コンパイラがエラーにするか。FXC と DXC は無視する。</summary>
    private bool RejectsExtraTokens => _options.UnityRules || _options.GlslRules || _options.Language?.RejectsExtraDirectiveTokens == true;

    /// <summary>通らない分岐の範囲 (<see cref="ProcessFile"/>)。閉じていない引用符が存在しないファイルでは記録しない。</summary>
    private List<TextSpan>? _skippedSpans;

    /// <summary><c>#else</c> と <c>#endif</c> の後ろの記述を報告する。</summary>
    private void CheckBareDirective(string directive, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line.IsEmpty)
        {
            return;
        }

        if (RejectsExtraTokens)
        {
            ReportError(line[0], $"#{directive} の後には何も書けません: '{line[0].Text}'。コメントにする場合は // を付けてください。");
        }
        else
        {
            Report(ShaderDescriptors.ExtraTokensAfterConditionName, line[0].GetLocation(),
                $"#{directive} の後ろの '{line[0].Text}' は無視されます。コメントにする場合は // を付けてください。");
        }

        foreach (ShaderSyntaxToken token in line)
        {
            RecordSkipped(token);
        }
    }

    /// <summary><c>#ifdef</c> / <c>#ifndef</c> の名前の後ろに続く記述を報告する。</summary>
    /// <remarks>
    /// 修正を添えるのは、<c>#ifdef</c> の名前を <c>||</c> と <c>&amp;&amp;</c> だけでつないだ形に限る。ほかの形は意図が 1 つに決まらない。
    /// </remarks>
    private void ReportExtraTokensAfterConditionName(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line, bool expectDefined)
    {
        Location location = Location.Create(directive.Source, TextSpan.FromBounds(directive.Span.Start, line[^1].Span.End));
        string ignored = string.Join(" ", line[1..].Select(token => token.Text));
        string? expression = expectDefined ? TryJoinAsDefinedExpression(line) : null;

        string guidance = expression is not null
            ? $"複数シンボル条件を書く場合は次のように書いてください：'#if {expression}'"
            : expectDefined
                ? "複数シンボル条件を書く場合は次のように書いてください：'#if defined(A) || defined(B)'"
                : "複数シンボル条件を書く場合は次のように書いてください：'#if !defined(A) && !defined(B)'";

        Diagnostic diagnostic = Diagnostic.Create(
            ShaderDescriptors.ExtraTokensAfterConditionName,
            location,
            $"#{directive.Text} の後ろに指定できるシンボルは 1 つです。'{ignored}' は{(RejectsExtraTokens ? "コンパイルエラーになります" : "無視されます")}。{guidance}");

        if (RejectsExtraTokens)
        {
            diagnostic = diagnostic.WithSeverity(DiagnosticSeverity.Error);
        }

        _records.Diagnostics.Add(expression is not null ? diagnostic.WithSuggestedReplacement($"if {expression}") : diagnostic);
    }

    private static string? TryJoinAsDefinedExpression(ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line.Length < 3
            || line.Length % 2 == 0
            || line.Where((t, i) => i % 2 == 0 ? t.Kind != ShaderSyntaxKind.IdentifierToken : t.Kind is not (ShaderSyntaxKind.BarBarToken or ShaderSyntaxKind.AmpersandAmpersandToken)).Any())
        {
            return null;
        }

        return string.Join(' ', line.Select((t, i) => i % 2 == 0 ? $"defined({t.Text})" : t.Text));
    }

    /// <summary>試すシンボルの数の上限。組は 2 のこの数乗になる。</summary>
    private const int MaxNeverTrueSymbols = 10;

    /// <summary>宣言されたシンボルと定数だけの条件が、どの構成でも成り立たないかを判定し、成り立たなければ記録する (CF0203)。</summary>
    /// <remarks>環境のマクロや別のマクロを参照する条件は、実際の構成で値が変わりうるので判定しない。</remarks>
    private bool NoteIfNeverTrue(ImmutableArray<ShaderSyntaxToken> line, ShaderSyntaxToken directive)
    {
        if (line.IsEmpty || _options.DeclaredSymbols.IsEmpty || !IsInRootSource(directive))
        {
            return false;
        }

        string[] symbols = [.. line.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && !t.TextIs("defined")).Select(t => t.Text).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

        if (symbols.Length is 0 or > MaxNeverTrueSymbols || !symbols.All(_options.DeclaredSymbols.Contains))
        {
            return false;
        }

        for (int mask = 0; mask < 1 << symbols.Length; mask++)
        {
            SymbolCondition configuration = SymbolCondition.Always;

            for (int i = 0; i < symbols.Length; i++)
            {
                configuration = configuration.And(SymbolCondition.Symbol(symbols[i], (mask & (1 << i)) != 0));
            }

            if (!_options.SymbolConstraints.IsPossible(configuration))
            {
                continue;
            }

            bool value = ConditionalExpressionEvaluator.Evaluate(SubstituteSymbols(line, symbols, mask), out string? error, undefinedIdentifiers: null, _options.GlslRules);

            // 評価できない式の誤りは、行全体の評価が報告する。
            if (error is not null || value)
            {
                return false;
            }
        }

        _records.NeverTrueConditions.Add(new NeverTrueCondition(
            directive, line[0].Source.ToString(TextSpan.FromBounds(line[0].Span.Start, line[^1].Span.End))));
        return true;
    }

    /// <summary>条件式のシンボルを、その組での値に置き換える。<c>defined(X)</c> と <c>X</c> は同じ値になる。</summary>
    private static ImmutableArray<ShaderSyntaxToken> SubstituteSymbols(ImmutableArray<ShaderSyntaxToken> line, string[] symbols, int mask)
    {
        ImmutableArray<ShaderSyntaxToken>.Builder result = ImmutableArray.CreateBuilder<ShaderSyntaxToken>(line.Length);

        for (int i = 0; i < line.Length; i++)
        {
            bool parenthesized = line[i].TextIs("defined") && i + 3 < line.Length && line[i + 1].Kind == ShaderSyntaxKind.OpenParenToken && line[i + 3].Kind == ShaderSyntaxKind.CloseParenToken;
            int operand = parenthesized ? i + 2 : line[i].TextIs("defined") ? i + 1 : i;

            if (operand < line.Length && line[operand].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                int index = Array.IndexOf(symbols, line[operand].Text);
                result.Add(MacroExpander.CreateNumber(line[i], index >= 0 && (mask & (1 << index)) != 0 ? 1 : 0));
                i = parenthesized ? i + 3 : operand;
                continue;
            }

            result.Add(line[i]);
        }

        return result.ToImmutable();
    }
}
