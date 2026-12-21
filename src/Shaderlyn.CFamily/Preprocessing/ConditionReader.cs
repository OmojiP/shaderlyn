using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary><c>#if</c> と <c>#elif</c> の条件式を、成り立つ構成の集合として読む。</summary>
/// <param name="expander">マクロの展開。</param>
/// <param name="space">構成の範囲。</param>
/// <param name="glslRules">GLSL の規則で評価するか。</param>
internal sealed class ConditionReader(MacroExpander expander, ConfigurationSpace space, bool glslRules)
{
    /// <summary>マクロの本体を値として読む入れ子の上限。</summary>
    private const int MaxDepth = 32;

    private readonly MacroExpander _expander = expander;
    private readonly ConfigurationSpace _space = space;
    private readonly bool _glslRules = glslRules;
    private int _depth;

    /// <summary>条件式が成り立つ構成を求める。</summary>
    /// <param name="line">条件式。</param>
    /// <param name="at">条件を評価する構成の範囲。</param>
    /// <param name="error">式が正しくない場合の説明。</param>
    /// <param name="undefined">展開後に残った、定義されていない名前の追加先。</param>
    /// <returns>成り立つ構成。範囲の外の構成については決まらない。</returns>
    public Presence Read(ImmutableArray<ShaderSyntaxToken> line, Presence at, out string? error, List<ShaderSyntaxToken>? undefined = null)
    {
        error = null;

        if (line.IsEmpty)
        {
            return Presence.Never;
        }

        ConditionOperands operands = new(_space, ReadDefinition);
        List<ExpandedChoice> choices = _expander.ExpandCondition(line, at, operands);
        Presence holds = Presence.Never;

        foreach (ExpandedChoice choice in choices)
        {
            Presence truth;

            if (choice.Tokens.Any(t => operands.ValueOf(t) is not null))
            {
                truth = new Parser(choice.Tokens, operands, _space, _space.And(at, choice.When)).Parse(out string? failure).IsNonZero(_space);
                error ??= failure;
            }
            else
            {
                truth = ConditionalExpressionEvaluator.Evaluate(choice.Tokens, out string? failure, undefined, _glslRules) ? Presence.Always : Presence.Never;
                error ??= failure;
            }

            holds = choices.Count == 1 ? truth : _space.Or(holds, _space.And(choice.When, truth));
        }

        if (error is not null)
        {
            // glslang は、読めない条件式の分岐を通る。
            return _glslRules ? Presence.Always : Presence.Never;
        }

        return holds;
    }

    private ConditionValue? ReadDefinition(MacroDefinition definition, Presence at)
    {
        if (_depth >= MaxDepth)
        {
            return null;
        }

        _depth++;

        try
        {
            ConditionOperands operands = new(_space, ReadDefinition);
            List<ExpandedChoice> choices = _expander.ExpandCondition(definition, at, operands);
            List<(Presence When, long Value)> cases = [];

            foreach (ExpandedChoice choice in choices)
            {
                ConditionValue value = new Parser(choice.Tokens, operands, _space, _space.And(at, choice.When)).Parse(out string? error);

                if (error is not null)
                {
                    return null;
                }

                cases.AddRange(value.Cases.Select(c => (_space.And(choice.When, c.When), c.Value)));
            }

            return ConditionValue.FromCases([.. cases]);
        }
        finally
        {
            _depth--;
        }
    }

    /// <summary>値が構成で変わる名前を含む式の構文解析。文法と誤りの文は <see cref="ConditionalExpressionEvaluator"/> と同じにする。</summary>
    private sealed class Parser(ImmutableArray<ShaderSyntaxToken> tokens, ConditionOperands operands, ConfigurationSpace space, Presence at)
    {
        private readonly ImmutableArray<ShaderSyntaxToken> _tokens = tokens;
        private readonly ConditionOperands _operands = operands;
        private readonly ConfigurationSpace _space = space;
        private readonly Presence _at = at;
        private int _index;
        private string? _error;

        private bool AtEnd => _index >= _tokens.Length;

        private ShaderSyntaxKind CurrentKind => AtEnd ? ShaderSyntaxKind.EndOfFileToken : _tokens[_index].Kind;

        public ConditionValue Parse(out string? error)
        {
            ConditionValue value = ParseConditional();

            if (_error is null && !AtEnd)
            {
                _error = $"条件式の末尾に余分な記述があります: '{_tokens[_index].Text}'";
            }

            error = _error;
            return value;
        }

        private ConditionValue ParseConditional()
        {
            ConditionValue condition = ParseBinary(0);

            if (CurrentKind != ShaderSyntaxKind.QuestionToken)
            {
                return condition;
            }

            _index++;
            ConditionValue whenTrue = ParseConditional();

            if (CurrentKind != ShaderSyntaxKind.ColonToken)
            {
                return Fail("三項演算子に ':' が存在しません。");
            }

            _index++;
            ConditionValue whenFalse = ParseConditional();
            Presence holds = condition.IsNonZero(_space);

            return Merge(whenTrue.Cases.Select(c => (_space.And(holds, c.When), c.Value))
                .Concat(whenFalse.Cases.Select(c => (_space.And(holds.Not(), c.When), c.Value))));
        }

        private ConditionValue ParseBinary(int minimumPrecedence)
        {
            ConditionValue left = ParseUnary();

            while (!AtEnd)
            {
                ShaderSyntaxKind operation = CurrentKind;
                int precedence = ConditionalExpressionEvaluator.GetPrecedence(operation);

                if (precedence < 0 || precedence < minimumPrecedence)
                {
                    break;
                }

                _index++;
                ConditionValue right = ParseBinary(precedence + 1);

                left = operation switch
                {
                    ShaderSyntaxKind.AmpersandAmpersandToken => ConditionValue.Truth(_space.And(left.IsNonZero(_space), right.IsNonZero(_space))),
                    ShaderSyntaxKind.BarBarToken => ConditionValue.Truth(_space.Or(left.IsNonZero(_space), right.IsNonZero(_space))),
                    _ => Apply(operation, left, right),
                };
            }

            return left;
        }

        private ConditionValue Apply(ShaderSyntaxKind operation, ConditionValue left, ConditionValue right)
            => Merge(
                from l in left.Cases
                from r in right.Cases
                let when = _space.And(l.When, r.When)
                where _space.Overlaps(_at, when)
                select (when, ConditionalExpressionEvaluator.ApplyOrZero(operation, l.Value, r.Value)));

        /// <summary>同じ値になる構成をまとめる。</summary>
        private ConditionValue Merge(IEnumerable<(Presence When, long Value)> cases)
        {
            SortedDictionary<long, Presence> merged = [];

            foreach ((Presence when, long value) in cases)
            {
                if (_space.Overlaps(_at, when))
                {
                    merged[value] = merged.TryGetValue(value, out Presence? existing) ? _space.Or(existing, when) : when;
                }
            }

            // 0 と 1 だけになる式 (比較) は、成り立つ構成だけで表す。
            return merged.Count == 2 && merged.ContainsKey(0) && merged.TryGetValue(1, out Presence? holds)
                ? ConditionValue.Truth(holds)
                : ConditionValue.FromCases([.. merged.Select(c => (c.Value, c.Key))]);
        }

        private ConditionValue ParseUnary()
        {
            if (AtEnd)
            {
                return Fail("条件式が空です。");
            }

            switch (CurrentKind)
            {
                case ShaderSyntaxKind.ExclamationToken:
                    _index++;
                    return ConditionValue.Truth(ParseUnary().IsNonZero(_space).Not());

                case ShaderSyntaxKind.MinusToken:
                    _index++;
                    return Merge(ParseUnary().Cases.Select(c => (c.When, -c.Value)));

                case ShaderSyntaxKind.TildeToken:
                    _index++;
                    return Merge(ParseUnary().Cases.Select(c => (c.When, ~c.Value)));

                case ShaderSyntaxKind.PlusToken:
                    _index++;
                    return ParseUnary();

                case ShaderSyntaxKind.OpenParenToken:
                    _index++;
                    ConditionValue inner = ParseConditional();

                    if (CurrentKind != ShaderSyntaxKind.CloseParenToken)
                    {
                        return Fail("条件式の括弧が閉じられていません。");
                    }

                    _index++;
                    return inner;

                case ShaderSyntaxKind.NumericLiteralToken:
                    long number = ConditionalExpressionEvaluator.EvaluatePrefix([_tokens[_index]], out _, out string? error);
                    _index++;
                    return error is null ? ConditionValue.Constant(number) : Fail(error);

                case ShaderSyntaxKind.IdentifierToken:
                    // マクロ展開後に残った識別子は 0 とみなす (C の規則)。
                    return _operands.ValueOf(_tokens[_index++]) ?? ConditionValue.Constant(0);

                default:
                    return Fail($"条件式に使用できない記述があります: '{_tokens[_index].Text}'");
            }
        }

        private ConditionValue Fail(string message)
        {
            _error ??= message;
            _index = _tokens.Length;
            return ConditionValue.Constant(0);
        }
    }
}
