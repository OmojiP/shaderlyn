using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>条件式の一部の値。値が構成で変わる場合は、値ごとの構成を持つ。</summary>
internal sealed class ConditionValue
{
    private readonly ImmutableArray<(Presence When, long Value)> _cases;
    private readonly Presence? _truth;

    private ConditionValue(ImmutableArray<(Presence When, long Value)> cases, Presence? truth)
    {
        _cases = cases;
        _truth = truth;
    }

    /// <summary>どの構成でも同じ値を作る。</summary>
    /// <param name="value">値。</param>
    /// <returns>値。</returns>
    public static ConditionValue Constant(long value) => new([(Presence.Always, value)], value != 0 ? Presence.Always : Presence.Never);

    /// <summary>ある構成で 1、ほかで 0 になる値を作る。</summary>
    /// <param name="truth">1 になる構成。</param>
    /// <returns>値。</returns>
    public static ConditionValue Truth(Presence truth) => truth.Kind switch
    {
        PresenceKind.Always => Constant(1),
        PresenceKind.Never => Constant(0),
        _ => new([(truth, 1), (truth.Not(), 0)], truth),
    };

    /// <summary>値ごとの構成から作る。</summary>
    /// <param name="cases">値と、その値になる構成。構成は互いに重ならない。</param>
    /// <returns>値。</returns>
    public static ConditionValue FromCases(ImmutableArray<(Presence When, long Value)> cases)
        => cases is [var only] ? Constant(only.Value) : new(cases, null);

    /// <summary>値と、その値になる構成。</summary>
    public ImmutableArray<(Presence When, long Value)> Cases => _cases;

    /// <summary>どの構成でも同じ値なら、その値。</summary>
    public long? Only => _cases is [var only] ? only.Value : null;

    /// <summary>0 以外になる構成を求める。</summary>
    /// <param name="space">構成の範囲。</param>
    /// <returns>構成の集合。</returns>
    public Presence IsNonZero(ConfigurationSpace space)
        => _truth ?? _cases.Where(c => c.Value != 0).Aggregate(Presence.Never, (all, c) => space.Or(all, c.When));
}

/// <summary>条件式の中で、展開せずに値として扱う名前。</summary>
/// <param name="space">構成の範囲。</param>
/// <param name="readDefinition">定義の本体の値を、ある構成の範囲で求める。求められなければ <see langword="null"/>。</param>
/// <remarks>
/// 定義ごとに式全体を分けると、比べる値の数だけ式が増える。
/// 本体が 1 つの値として閉じている定義だけの名前は、値の組にして式に残す。
/// </remarks>
internal sealed class ConditionOperands(ConfigurationSpace space, Func<MacroDefinition, Presence, ConditionValue?> readDefinition)
{
    /// <summary>値に置き換えた名前の目印。識別子には書けない文字で始める。</summary>
    private const char Marker = '\u0001';

    private readonly ConfigurationSpace _space = space;
    private readonly Func<MacroDefinition, Presence, ConditionValue?> _readDefinition = readDefinition;
    private readonly List<ConditionValue> _values = [];

    /// <summary>トークンが置き換えた値なら、その値を返す。</summary>
    /// <param name="token">調べるトークン。</param>
    /// <returns>値。置き換えたものでなければ <see langword="null"/>。</returns>
    public ConditionValue? ValueOf(ShaderSyntaxToken token)
        => token.Kind == ShaderSyntaxKind.IdentifierToken && token.Text[0] == Marker
            ? _values[int.Parse(token.Text.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture)]
            : null;

    /// <summary><c>defined</c> の結果を登録する。</summary>
    /// <param name="at">位置の基準とするトークン。</param>
    /// <param name="name">被演算子の名前。</param>
    /// <param name="whenDefined">名前が定義されている構成。</param>
    /// <returns>式に残すトークン。</returns>
    public ShaderSyntaxToken Register(ShaderSyntaxToken at, ShaderSyntaxToken name, Presence whenDefined) => whenDefined.Kind switch
    {
        PresenceKind.Always => MacroExpander.CreateNumber(at, 1),
        PresenceKind.Never => MacroExpander.CreateNumber(at, 0),
        _ => Add(name, ConditionValue.Truth(whenDefined)),
    };

    /// <summary>定義が構成で変わる名前を、値の組として登録する。</summary>
    /// <param name="token">名前のトークン。</param>
    /// <param name="choices">定義。</param>
    /// <param name="at">条件を評価する構成の範囲。</param>
    /// <param name="active">展開中のマクロ。</param>
    /// <returns>式に残すトークン。値の組にできなければ <see langword="null"/>。</returns>
    public ShaderSyntaxToken? TryRegister(ShaderSyntaxToken token, ImmutableArray<MacroChoice> choices, Presence at, IReadOnlyList<string> active)
    {
        // 値の中で、展開中のマクロを読むことはできない。式を定義ごとに分ける側へ任せる。
        if (active.Count > 0 && choices.Any(c => c.Definition?.Body.Any(t => active.Contains(t.Text)) == true))
        {
            return null;
        }

        SortedDictionary<long, Presence> cases = [];

        foreach (MacroChoice choice in choices)
        {
            ConditionValue? value = choice.Definition is null ? ConditionValue.Constant(0)
                : choice.Definition.IsFunctionLike || !IsSingleOperand(choice.Definition.Body) ? null
                : _readDefinition(choice.Definition, _space.And(at, choice.When));

            if (value is null)
            {
                return null;
            }

            foreach ((Presence when, long number) in value.Cases)
            {
                Presence both = _space.And(choice.When, when);

                if (_space.Overlaps(at, both))
                {
                    cases[number] = cases.TryGetValue(number, out Presence? existing) ? _space.Or(existing, both) : both;
                }
            }
        }

        return Add(token, ConditionValue.FromCases([.. cases.Select(c => (c.Value, c.Key))]));
    }

    private ShaderSyntaxToken Add(ShaderSyntaxToken at, ConditionValue value)
    {
        _values.Add(value);
        return new ShaderSyntaxToken(ShaderSyntaxKind.IdentifierToken, at.Source, at.Span, $"{Marker}{_values.Count - 1}");
    }

    /// <summary>本体が、前後の演算子の優先順位に影響されない 1 つの値かを判定する。</summary>
    private static bool IsSingleOperand(ImmutableArray<ShaderSyntaxToken> body)
    {
        int start = 0;

        while (start < body.Length && body[start].Kind is ShaderSyntaxKind.ExclamationToken or ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.TildeToken)
        {
            start++;
        }

        if (start < body.Length && body[start].Kind == ShaderSyntaxKind.IdentifierToken)
        {
            if (start + 1 == body.Length)
            {
                // 続く字句と合わせて意味を持つ名前 (#define DEF defined) は、値ではない。
                return !body[start].TextIs("defined");
            }

            if (body[start].TextIs("defined") && start + 2 == body.Length)
            {
                return true;
            }

            start++;
        }
        else if (start + 1 == body.Length)
        {
            return body[start].Kind == ShaderSyntaxKind.NumericLiteralToken;
        }

        if (start >= body.Length || body[start].Kind != ShaderSyntaxKind.OpenParenToken)
        {
            return false;
        }

        int depth = 0;

        for (int i = start; i < body.Length; i++)
        {
            depth += body[i].Kind switch
            {
                ShaderSyntaxKind.OpenParenToken => 1,
                ShaderSyntaxKind.CloseParenToken => -1,
                _ => 0,
            };

            if (depth == 0)
            {
                return i == body.Length - 1;
            }
        }

        return false;
    }
}
