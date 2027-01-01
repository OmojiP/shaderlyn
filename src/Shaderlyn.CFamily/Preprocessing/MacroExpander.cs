using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>ある構成の範囲での、マクロを展開した結果 1 つ。</summary>
/// <param name="When">結果が当てはまる構成。</param>
/// <param name="Tokens">展開したトークン。</param>
internal readonly record struct ExpandedChoice(Presence When, ImmutableArray<ShaderSyntaxToken> Tokens);

/// <summary>マクロを展開する。構成によって定義が違うマクロは、定義ごとの結果に分ける。</summary>
/// <remarks>
/// 1 つの構成の範囲で展開し、定義が決まらないマクロを使用したところで、定義ごとの範囲に分けて最初から展開し直す。
/// 使用していないマクロでは分けないので、結果の数は必要な分だけになる。
/// </remarks>
/// <param name="table">マクロの定義。</param>
/// <param name="space">構成の範囲。</param>
/// <param name="options">プリプロセッサの設定。</param>
/// <param name="isUserFile">利用者が直せるファイルかを判定する。</param>
/// <param name="holdsByDefault">既定の構成が含まれるかを判定する。</param>
/// <param name="report">診断の報告先。</param>
internal sealed partial class MacroExpander(
    MacroTable table,
    ConfigurationSpace space,
    PreprocessorOptions options,
    Func<string, bool> isUserFile,
    Func<Presence, bool> holdsByDefault,
    Action<Diagnostic> report)
{
    /// <summary>1 回の使用を分ける数の上限。</summary>
    private const int MaxChoices = 256;

    private readonly MacroTable _table = table;
    private readonly ConfigurationSpace _space = space;
    private readonly PreprocessorOptions _options = options;
    private readonly Func<string, bool> _isUserFile = isUserFile;
    private readonly Func<Presence, bool> _holdsByDefault = holdsByDefault;
    private readonly Action<Diagnostic> _report = report;

    private readonly List<Frame> _frames = [];
    private readonly List<string> _active = [];
    private readonly List<(ShaderSyntaxToken At, string Message)> _errors = [];
    private Presence _at = Presence.Always;
    private ImmutableArray<MacroChoice> _split;
    private bool _pendingCall;
    private ConditionOperands? _operands;
    private Dictionary<string, MacroDefinition>? _fallbackMacros;

    /// <summary>構成によって値だけが変わるリテラルとして残したマクロを通知する。</summary>
    public Action<string>? OnConstantMacro { get; set; }

    /// <summary>代替の定義 (<see cref="PreprocessorOptions.FallbackMacros"/>) を使用した名前を受け取る。</summary>
    public Action<ShaderSyntaxToken>? OnFallbackMacro { get; set; }

    /// <summary>値を持つシンボルをリテラルとして残したことを通知する。</summary>
    public Action<string>? OnValueSymbol { get; set; }

    /// <summary>分ける数が上限を超えた場合に、値を 1 つに固定する必要があるシンボルを通知する。</summary>
    public Action<string>? OnTooManyChoices { get; set; }

    /// <summary>条件式に書かれたマクロの本体を通して参照した名前を通知する。</summary>
    public Action<ShaderSyntaxToken>? OnConditionName { get; set; }

    /// <summary>展開中のマクロの本体の一部。</summary>
    private sealed class Frame(ImmutableArray<ShaderSyntaxToken> tokens, string? macro)
    {
        public ImmutableArray<ShaderSyntaxToken> Tokens { get; } = tokens;

        public string? Macro { get; } = macro;

        public int Index { get; set; }
    }

    /// <summary>定義されていなくても展開する名前 (代替の定義がある名前と、コンパイラが定義する名前) かを判定する。</summary>
    /// <param name="name">名前。</param>
    /// <returns>展開するなら <see langword="true"/>。</returns>
    public bool ExpandsUndefined(string name) => name is "__LINE__" or "__FILE__" || FallbackMacros.ContainsKey(name);

    /// <summary>トークン列を展開する。</summary>
    /// <param name="tokens">展開するトークン。</param>
    /// <param name="at">使用する位置の構成の範囲。</param>
    /// <param name="pendingCall">関数形式マクロの名前で終わり、続く <c>(</c> があれば呼び出しになるか。</param>
    /// <returns>互いに重ならず、合わせて範囲を覆う結果。</returns>
    public List<ExpandedChoice> Expand(ImmutableArray<ShaderSyntaxToken> tokens, Presence at, out bool pendingCall)
        => Expand(tokens, at, null, out pendingCall);

    /// <summary>条件式のトークン列を展開する。</summary>
    /// <param name="tokens">条件式。</param>
    /// <param name="at">条件を評価する構成の範囲。</param>
    /// <param name="operands"><c>defined</c> と、値が構成で変わるマクロを、展開せずに登録する先。</param>
    /// <returns>互いに重ならず、合わせて範囲を覆う結果。</returns>
    public List<ExpandedChoice> ExpandCondition(ImmutableArray<ShaderSyntaxToken> tokens, Presence at, ConditionOperands operands)
        => Expand(tokens, at, operands, out _);

    /// <summary>条件式に書かれたマクロの本体を展開する。本体に現れた自分自身の名前は展開しない。</summary>
    /// <param name="definition">マクロの定義。</param>
    /// <param name="at">条件を評価する構成の範囲。</param>
    /// <param name="operands"><c>defined</c> と、値が構成で変わるマクロを、展開せずに登録する先。</param>
    /// <returns>互いに重ならず、合わせて範囲を覆う結果。</returns>
    public List<ExpandedChoice> ExpandCondition(MacroDefinition definition, Presence at, ConditionOperands operands)
    {
        _active.Add(definition.Name);
        List<ExpandedChoice> choices = Expand(definition.Body, at, operands, out _);
        _active.RemoveAt(_active.Count - 1);
        return choices;
    }

    private List<ExpandedChoice> Expand(ImmutableArray<ShaderSyntaxToken> tokens, Presence at, ConditionOperands? operands, out bool pendingCall)
    {
        // 条件式の値を求める途中で、別の条件式を展開することがある。
        (Presence, ConditionOperands?, bool) outer = (_at, _operands, _pendingCall);
        List<ExpandedChoice> results = [];
        Stack<Presence> pending = new([Presence.Always]);
        pendingCall = false;

        while (pending.TryPop(out Presence? when))
        {
            _at = when.Kind == PresenceKind.Always ? at : _space.And(at, when);
            _operands = operands;
            _split = default;
            _pendingCall = false;
            int reported = _errors.Count;
            ImmutableArray<ShaderSyntaxToken> expanded = ExpandList(tokens, isOutermost: true);

            if (!_split.IsDefault)
            {
                _errors.RemoveRange(reported, _errors.Count - reported);
                PushSplit(pending, results.Count, at, when);
                continue;
            }

            // 定義ごとに分けた結果の一部だけで起きる誤りには、起きる構成を添える。
            string condition = when.Kind == PresenceKind.Always ? string.Empty : $" ({_space.ToCondition(_at)} のとき)";

            foreach ((ShaderSyntaxToken token, string message) in _errors.Skip(reported))
            {
                _report(Diagnostic.Create(ShaderDescriptors.PreprocessorError, token.GetLocation(), message + condition));
            }

            _errors.RemoveRange(reported, _errors.Count - reported);
            pendingCall |= _pendingCall;
            AddChoice(results, when, expanded);
        }

        (_at, _operands, _pendingCall) = outer;
        _split = default;
        return results;
    }

    /// <summary>定義が決まらなかった範囲を、定義ごとに分けて処理待ちに加える。</summary>
    private void PushSplit(Stack<Presence> pending, int results, Presence at, Presence when)
    {
        ImmutableArray<MacroChoice> split = _split;

        if (pending.Count + results + split.Length > MaxChoices)
        {
            // 上限を超えた結果は使用しない。シンボルを固定して処理し直す。
            OnTooManyChoices?.Invoke(_space.ChooseToFix(split.Select(c => c.When), _at));
            split = [split[0]];
        }

        // 書かれた順に処理するため、後ろから積む。
        for (int i = split.Length - 1; i >= 0; i--)
        {
            Presence narrowed = _space.And(when, split[i].When);

            if (_space.Overlaps(at, narrowed))
            {
                pending.Push(narrowed);
            }
        }
    }

    /// <summary>結果を加える。同じトークンになった結果は 1 つにまとめる。</summary>
    private void AddChoice(List<ExpandedChoice> results, Presence when, ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i < results.Count; i++)
        {
            if (HasSameText(results[i].Tokens, tokens))
            {
                results[i] = new(_space.Or(results[i].When, when), results[i].Tokens);
                return;
            }
        }

        results.Add(new(when, tokens));
    }

    private static bool HasSameText(ImmutableArray<ShaderSyntaxToken> left, ImmutableArray<ShaderSyntaxToken> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Length; i++)
        {
            if (left[i].Text != right[i].Text || left[i].ValueSymbol != right[i].ValueSymbol || left[i].ConstantMacro != right[i].ConstantMacro)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>トークン列を、今の構成の範囲で展開する。定義が決まらなければ <see cref="_split"/> に定義を残して戻る。</summary>
    private ImmutableArray<ShaderSyntaxToken> ExpandList(ImmutableArray<ShaderSyntaxToken> tokens, bool isOutermost)
    {
        int floor = _frames.Count;
        int activeFloor = _active.Count;
        ImmutableArray<ShaderSyntaxToken>.Builder output = ImmutableArray.CreateBuilder<ShaderSyntaxToken>(tokens.Length);
        _frames.Add(new Frame(tokens, null));

        while (_split.IsDefault && Peek(floor) is { } token)
        {
            if (token.Kind != ShaderSyntaxKind.IdentifierToken)
            {
                output.Add(token);
                _frames[^1].Index++;
                continue;
            }

            ExpandIdentifier(token, floor, isOutermost, output);
        }

        if (_frames.Count > floor)
        {
            _frames.RemoveRange(floor, _frames.Count - floor);
        }

        _active.RemoveRange(activeFloor, _active.Count - activeFloor);
        return _split.IsDefault ? output.ToImmutable() : [];
    }

    private void ExpandIdentifier(ShaderSyntaxToken token, int floor, bool isOutermost, ImmutableArray<ShaderSyntaxToken>.Builder output)
    {
        if (_operands is not null)
        {
            if (TryReadConditionOperator(token, floor, output))
            {
                return;
            }

            NoteConditionName(token);
        }

        if (_active.Contains(token.Text))
        {
            Keep(token);
            return;
        }

        if (!TryResolve(token, out MacroDefinition? macro, out ShaderSyntaxToken? literal))
        {
            return;
        }

        if (literal is not null || macro is null)
        {
            Keep(literal ?? CreatePredefined(token) ?? token);
            return;
        }

        if (!macro.IsFunctionLike)
        {
            _frames[^1].Index++;

            // オブジェクト形式のマクロの本体の ## も連結する (C の規則。#define T image1D dest ## 1)。
            ImmutableArray<ShaderSyntaxToken> body = macro.Body.Any(t => t.Kind == ShaderSyntaxKind.HashHashToken)
                ? Substitute(macro, [], token)
                : macro.IsCallSiteText ? WriteAtCallSite(macro.Body, token) : RelocateTokens(MarkMacroBody(macro), token);

            ReportDefinedFromMacro(macro, token);
            Push(body, macro.Name);
            return;
        }

        // 関数形式マクロは、直後に開き括弧が無ければ展開しない (C の規則)。
        if (NextAfterCurrent(floor) is not { Kind: ShaderSyntaxKind.OpenParenToken } next)
        {
            _pendingCall |= isOutermost && NextAfterCurrent(floor) is null;

            if (_options.GlslRules && _operands is not null && _active.Count == 0)
            {
                Report(token, $"条件式の関数形式マクロ '{macro.Name}' に実引数の括弧がありません。");
            }

            Keep(token);
            return;
        }

        ExpandCall(macro, token, floor, output);

        void Keep(ShaderSyntaxToken kept)
        {
            output.Add(kept);
            _frames[^1].Index++;
        }
    }

    private void ExpandCall(MacroDefinition macro, ShaderSyntaxToken token, int floor, ImmutableArray<ShaderSyntaxToken>.Builder output)
    {
        _frames[^1].Index++;

        if (ReadArguments(token, floor) is not { } arguments)
        {
            return;
        }

        arguments = SplitExpandedArguments(arguments);

        if (!_split.IsDefault)
        {
            return;
        }

        if (!macro.AcceptsArgumentCount(arguments.Length))
        {
            Report(token, $"マクロ '{macro.Name}' の引数の個数が一致しません (期待 {macro.Parameters.Length} 個、実際 {arguments.Length} 個)。");
            return;
        }

        // GLSL (glslang) は、使わない仮引数の分も含めて実引数を先に展開し、その中で閉じない関数形式マクロの呼び出しを誤りにする
        // (「End of input in macro」)。
        if (_options.GlslRules && _operands is null && FindUnterminatedCall(arguments) is { } unterminated)
        {
            Report(token, $"マクロ '{macro.Name}' の実引数を展開したマクロ '{unterminated}' の呼び出しの括弧が、実引数の中で閉じられていません。");
            return;
        }

        ImmutableArray<ShaderSyntaxToken> substituted = Substitute(macro, arguments, token);

        if (_split.IsDefault)
        {
            Push(substituted, macro.Name);
        }
    }

    /// <summary>名前の定義を求める。</summary>
    /// <param name="token">名前のトークン。</param>
    /// <param name="macro">定義。定義されていなければ <see langword="null"/>。</param>
    /// <param name="literal">値だけが構成で変わる定数なら、値の組を持つリテラル。</param>
    /// <returns>定義が 1 つに決まったか、リテラルで表せれば <see langword="true"/>。</returns>
    private bool TryResolve(ShaderSyntaxToken token, out MacroDefinition? macro, out ShaderSyntaxToken? literal)
    {
        ImmutableArray<MacroChoice> choices = _table.Lookup(token.Text, _at);
        macro = null;
        literal = null;

        if (choices.Length == 1)
        {
            macro = choices[0].Definition;

            if (macro is null && FallbackMacros.TryGetValue(token.Text, out macro))
            {
                OnFallbackMacro?.Invoke(token);
            }

            return true;
        }

        if (_operands is not null)
        {
            literal = _operands.TryRegister(token, choices, _at, _active);
        }
        else if (_options.BothBranchSymbols.Contains(token.Text) && choices.All(c => c.Definition is null || c.Definition.IsSymbolValue))
        {
            // キーワードの名前をコードに書いた場合は、構成によって 1 か名前のままになる。文を分けずに名前のまま残す。
            return true;
        }
        else
        {
            literal = TryCreateConstant(token, choices);
        }

        if (literal is null)
        {
            _split = choices;
        }

        return literal is not null;
    }

    /// <summary>どの定義も 0 以上の整数のリテラルなら、構成ごとの値を持つ 1 つのリテラルを作る。</summary>
    private ShaderSyntaxToken? TryCreateConstant(ShaderSyntaxToken token, ImmutableArray<MacroChoice> choices)
    {
        bool isValueSymbol = _options.ValueSymbols.ContainsKey(token.Text) && choices.All(c => c.Definition?.IsSymbolValue == true);

        if (!_options.ConstantMacros || _options.ExcludedConstantMacros.Contains(token.Text))
        {
            return null;
        }

        List<(SymbolCondition Condition, long Value)> values = [];
        MacroDefinition? shown = null;

        foreach (MacroChoice choice in choices)
        {
            if (choice.Definition is not { IsFunctionLike: false } definition || !IsConstantLiteralBody(definition.Body, out long value))
            {
                return null;
            }

            shown = shown is null || _holdsByDefault(choice.When) ? definition : shown;
            values.Add((_space.ToCondition(choice.When), value));
        }

        ShaderSyntaxToken literal = RelocateTokens(MarkMacroBody(shown!), token).First(t => t.Kind == ShaderSyntaxKind.NumericLiteralToken);

        if (isValueSymbol)
        {
            OnValueSymbol?.Invoke(token.Text);
            return literal;
        }

        OnConstantMacro?.Invoke(token.Text);
        return literal.WithConstantChoices(token.Text, [.. values]);
    }

    /// <summary>条件式の <c>defined</c> と <c>__has_feature</c> (<c>__has_extension</c>) を読む。被演算子の名前は展開しない。</summary>
    private bool TryReadConditionOperator(ShaderSyntaxToken token, int floor, ImmutableArray<ShaderSyntaxToken>.Builder output)
    {
        if (token.Text is "__has_feature" or "__has_extension"
            && _options.Language is { } language
            && PeekAhead(floor, 4) is [_, { Kind: ShaderSyntaxKind.OpenParenToken }, { Kind: ShaderSyntaxKind.IdentifierToken } feature, { Kind: ShaderSyntaxKind.CloseParenToken }]
            && language.HasFeature(feature.Text) is { } present)
        {
            Take(floor, 4);
            output.Add(CreateNumber(token, present ? 1 : 0));
            return true;
        }

        if (token.Text != "defined")
        {
            return false;
        }

        ImmutableArray<ShaderSyntaxToken> ahead = PeekAhead(floor, 4);
        bool parenthesized = ahead.Length > 1 && ahead[1].Kind == ShaderSyntaxKind.OpenParenToken;
        int operand = parenthesized ? 2 : 1;

        if (ahead.Length <= operand || ahead[operand].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            Report(token, "defined の後にはマクロ名が必要です。");
            Take(floor, int.MaxValue);
            output.Add(CreateNumber(token, 0));
            return true;
        }

        bool closed = !parenthesized || (ahead.Length > 3 && ahead[3].Kind == ShaderSyntaxKind.CloseParenToken);

        if (!closed)
        {
            Report(token, "defined の括弧が閉じられていません。");
        }

        Take(floor, parenthesized && closed ? 4 : operand + 1);
        NoteConditionName(ahead[operand]);
        output.Add(_operands!.Register(token, ahead[operand], _table.WhenDefined(ahead[operand].Text, _at)));
        return true;
    }

    private void NoteConditionName(ShaderSyntaxToken name)
    {
        if (_active.Count > 0)
        {
            OnConditionName?.Invoke(name);
        }
    }

    private void ReportDefinedFromMacro(MacroDefinition macro, ShaderSyntaxToken token)
    {
        // GLSL (glslang) は、マクロの展開で出てきた defined を条件式の誤りにする (値は求める)。
        if (_options.GlslRules && _operands is not null && macro.Body is [.., { Text: "defined" }])
        {
            Report(token, $"マクロ '{macro.Name}' の展開で出てきた defined は、条件式に使用できません。");
        }
    }

    private void Push(ImmutableArray<ShaderSyntaxToken> tokens, string macro)
    {
        if (_frames.Count < _options.MaxExpansionDepth)
        {
            _frames.Add(new Frame(tokens, macro));
            _active.Add(macro);
        }
    }

    private ShaderSyntaxToken? Peek(int floor)
    {
        while (_frames.Count > floor)
        {
            Frame frame = _frames[^1];

            if (frame.Index < frame.Tokens.Length)
            {
                return frame.Tokens[frame.Index];
            }

            _frames.RemoveAt(_frames.Count - 1);

            if (frame.Macro is not null)
            {
                _active.RemoveAt(_active.Count - 1);
            }
        }

        return null;
    }

    private ImmutableArray<ShaderSyntaxToken> PeekAhead(int floor, int count)
    {
        ImmutableArray<ShaderSyntaxToken>.Builder ahead = ImmutableArray.CreateBuilder<ShaderSyntaxToken>(count);

        for (int f = _frames.Count - 1; f >= floor && ahead.Count < count; f--)
        {
            for (int i = _frames[f].Index; i < _frames[f].Tokens.Length && ahead.Count < count; i++)
            {
                ahead.Add(_frames[f].Tokens[i]);
            }
        }

        return ahead.ToImmutable();
    }

    private ShaderSyntaxToken? NextAfterCurrent(int floor) => PeekAhead(floor, 2) is [_, var next] ? next : null;

    private void Take(int floor, int count)
    {
        for (int i = 0; i < count && Peek(floor) is not null; i++)
        {
            _frames[^1].Index++;
        }
    }

    /// <summary>実引数を読む。括弧の中のカンマでは区切らない。</summary>
    /// <returns>実引数。括弧が閉じられていなければ <see langword="null"/>。</returns>
    private ImmutableArray<ImmutableArray<ShaderSyntaxToken>>? ReadArguments(ShaderSyntaxToken name, int floor)
    {
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>>.Builder arguments = ImmutableArray.CreateBuilder<ImmutableArray<ShaderSyntaxToken>>();
        ImmutableArray<ShaderSyntaxToken>.Builder current = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        int depth = 0;

        Take(floor, 1);

        while (Peek(floor) is { } token)
        {
            _frames[^1].Index++;

            if (depth == 0 && token.Kind == ShaderSyntaxKind.CloseParenToken)
            {
                if (current.Count > 0 || arguments.Count > 0)
                {
                    arguments.Add(current.ToImmutable());
                }

                return arguments.ToImmutable();
            }

            if (depth == 0 && token.Kind == ShaderSyntaxKind.CommaToken)
            {
                arguments.Add(current.ToImmutable());
                current.Clear();
                continue;
            }

            depth += DepthChange(token);
            current.Add(token);
        }

        Report(name, $"マクロ '{name.Text}' の引数の括弧が閉じられていません。");
        return null;
    }

    private static int DepthChange(ShaderSyntaxToken token) => token.Kind switch
    {
        ShaderSyntaxKind.OpenParenToken => 1,
        ShaderSyntaxKind.CloseParenToken => -1,
        _ => 0,
    };

    /// <summary>FXC の規則なら、実引数を展開してから、展開で出てきたカンマでも区切る (<see cref="ShaderLanguageOptions.ExpandsMacroArgumentsBeforeSplitting"/>)。</summary>
    private ImmutableArray<ImmutableArray<ShaderSyntaxToken>> SplitExpandedArguments(ImmutableArray<ImmutableArray<ShaderSyntaxToken>> arguments)
    {
        if (_options.Language?.ExpandsMacroArgumentsBeforeSplitting != true
            || !arguments.Any(argument => argument.Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken)))
        {
            return arguments;
        }

        ImmutableArray<ImmutableArray<ShaderSyntaxToken>>.Builder split = ImmutableArray.CreateBuilder<ImmutableArray<ShaderSyntaxToken>>();

        foreach (ImmutableArray<ShaderSyntaxToken> argument in arguments)
        {
            ImmutableArray<ShaderSyntaxToken>.Builder current = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
            int depth = 0;

            foreach (ShaderSyntaxToken token in ExpandList(argument, isOutermost: false))
            {
                if (token.Kind == ShaderSyntaxKind.CommaToken && depth == 0)
                {
                    split.Add(current.ToImmutable());
                    current.Clear();
                    continue;
                }

                depth += DepthChange(token);
                current.Add(token);
            }

            split.Add(current.ToImmutable());
        }

        return split.ToImmutable();
    }

    /// <summary>コンパイラが定義する <c>__LINE__</c> と <c>__FILE__</c> を展開する。</summary>
    private static ShaderSyntaxToken? CreatePredefined(ShaderSyntaxToken name) => name.Text switch
    {
        "__LINE__" => CreateNumber(name, (name.GetLocation()?.LineSpan.Start.Line ?? 0) + 1),
        "__FILE__" => CreateString(name, name.Source.FilePath ?? string.Empty),
        _ => null,
    };

    /// <summary>整数のリテラルを作る。</summary>
    /// <param name="location">位置の基準とするトークン。</param>
    /// <param name="value">値。</param>
    /// <returns>作ったトークン。</returns>
    internal static ShaderSyntaxToken CreateNumber(ShaderSyntaxToken location, long value)
        => new(ShaderSyntaxKind.NumericLiteralToken, location.Source, location.Span, value.ToString(CultureInfo.InvariantCulture));

    private static ShaderSyntaxToken CreateString(ShaderSyntaxToken location, string value)
        => new(ShaderSyntaxKind.StringLiteralToken, location.Source, location.Span, $"\"{value}\"", valueText: value);

    /// <summary>定義されていない名前に使用する代替の定義 (<see cref="PreprocessorOptions.FallbackMacros"/>)。<c>#define</c> の行だけを読む。</summary>
    private Dictionary<string, MacroDefinition> FallbackMacros
    {
        get
        {
            if (_fallbackMacros is null)
            {
                _fallbackMacros = new Dictionary<string, MacroDefinition>(StringComparer.Ordinal);

                if (_options.FallbackMacros is { } text)
                {
                    foreach (ImmutableArray<ShaderSyntaxToken> line in SourceLines.Directives(new ShaderLexer(text).Lex(out _), "define"))
                    {
                        MacroDefinition definition = MacroDefinition.Parse(line);
                        _fallbackMacros[definition.Name] = definition;
                    }
                }
            }

            return _fallbackMacros;
        }
    }

    private void Report(ShaderSyntaxToken at, string message)
        => _errors.Add((at, message));
}
