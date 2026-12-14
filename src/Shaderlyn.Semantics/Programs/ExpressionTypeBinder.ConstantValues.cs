using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Conditional;

namespace Shaderlyn.Semantics.Programs;

/// <summary>構成ごとの定数の値 1 つ。</summary>
/// <param name="Condition">その値になる構成。値が構成によらなければ「常に」。</param>
/// <param name="Value">値。</param>
internal readonly record struct ConstantChoice(SymbolCondition Condition, long Value);

/// <summary>
/// 値を持つシンボルや、条件ごとに値の違うマクロをコードで展開したリテラル (条件ごとの定数) の、構成ごとの値を求める。
/// </summary>
/// <remarks>
/// <para>
/// <b>リテラルの値は、トークンの文字列ではなくここで求める。</b>
/// 値の出どころが付いたリテラル (<see cref="ShaderSyntaxToken.ValueSymbol"/>) の文字列は、木を展開した構成の値でしかない。
/// 1 本の木で複数の値の構成を表すとき、値を見る判定 (配列の長さ、添字の範囲、定数の真偽) は、構成ごとの値で行わなければならない。
/// 文字列で判定すると、ほかの値の構成の検査が抜ける。
/// </para>
/// <para>
/// 構成ごとの値は、宣言した値のうち、木が表す構成 (<see cref="ShaderCompilation.GetTreeConfiguration"/>) と使用する位置の条件で成り立つものである。
/// 1 つに決まる場合は、条件「常に」の 1 組を返す (値の出どころの無いリテラルと同じ)。
/// </para>
/// <para>
/// 条件ごとに値の違うマクロ (<see cref="ShaderSyntaxToken.ConstantMacro"/>) を展開したリテラルは、マクロの定義の条件と値の組
/// (<see cref="ShaderSyntaxToken.ConstantChoices"/>) のうち、木が表す構成と使用する位置の条件で成り立つものを返す。
/// </para>
/// <para>
/// どの値の並びも、条件どうしは同時に成り立たない (値を持つシンボルの値どうし、マクロの定義の条件どうし、それらの組み合わせ)。
/// </para>
/// </remarks>
public sealed partial class ExpressionTypeBinder
{
    /// <summary><see cref="HasValueConstantArrayLengths"/> の答え。求めていなければ <see langword="null"/>。</summary>
    private bool? _hasValueConstantArrayLengths;

    /// <summary><see cref="ConstantMacroValueSymbols"/> の答え。求めていなければ <see langword="null"/>。</summary>
    private HashSet<string>? _constantMacroValueSymbols;

    /// <summary>
    /// 条件ごとの定数のマクロの定義の条件に現れる、値を持つシンボルの名前。
    /// </summary>
    /// <remarks>
    /// 値の条件どうし (<c>QUALITY==1</c> と <c>QUALITY==2</c>) が同時に成り立たないことを、出現条件の索引の制約は知らないことがある。
    /// これらのシンボルは、仮定で値を 1 つずつ決めてから判定する (<see cref="EnumerateValueAssumptions"/>)。木ごとに 1 回だけ調べる。
    /// </remarks>
    private HashSet<string> ConstantMacroValueSymbols
        => _constantMacroValueSymbols ??= Program.Tree.PreprocessResult.ConstantMacros.IsDefaultOrEmpty
            ? []
            : new HashSet<string>(
                Program.Tree.Root.DescendantTokens()
                    .Where(t => !t.ConstantChoices.IsDefault)
                    .SelectMany(t => t.ConstantChoices)
                    .SelectMany(c => c.Condition.EnumerateSymbols())
                    .Select(atom => VariantValues.TryParseAtom(atom, out string? name, out _) ? name : null)
                    .OfType<string>()
                    .Where(Program.Variants.ValueSymbols.ContainsKey),
                StringComparer.Ordinal);

    /// <summary>
    /// この木に、値の出どころが付いたリテラルで長さを書いた配列 (変数・仮引数・フィールド) があるかどうか。
    /// </summary>
    /// <remarks>
    /// 無ければ、配列の長さはどの構成でも 1 つに決まる。値ごとに照らすための長さを集める手間 (実引数の型を求めるなど) を省ける。
    /// 木ごとに 1 回だけ調べる。
    /// </remarks>
    internal bool HasValueConstantArrayLengths
        => _hasValueConstantArrayLengths ??= (Program.Tree.PreprocessResult.ValueConstantSymbols is { IsDefaultOrEmpty: false }
                                              || Program.Tree.PreprocessResult.ConstantMacros is { IsDefaultOrEmpty: false })
                                             && Program.Tree.Root.DescendantNodesAndSelf().Any(node => node switch
                                             {
                                                 VariableDeclaratorSyntax variable => variable.AllArrayRanks.Any(IsConditionalConstant),
                                                 ParameterSyntax parameter => parameter.AllArrayRanks.Any(IsConditionalConstant),
                                                 _ => false,
                                             });

    /// <summary>トークンが、構成によって値の違うリテラル (条件ごとの定数) かどうか。</summary>
    /// <param name="token">トークン。</param>
    /// <returns>値を持つシンボルか、条件ごとに値の違うマクロを展開したものなら <see langword="true"/>。</returns>
    private static bool IsConditionalConstant(ShaderSyntaxToken token)
        => token.ValueSymbol is not null || token.ConstantMacro is not null;

    /// <summary>ノードの位置で成り立つ構成 (木が表す構成とノードの出現条件) を求める。値の仮定の始まりに使用する (<see cref="EnumerateValueAssumptions"/>)。</summary>
    /// <param name="node">ノード。</param>
    /// <returns>その位置で成り立つ構成。</returns>
    internal SymbolCondition GetConditionAt(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return _compilation.GetTreeConfiguration(Program).And(_compilation.GetConditionMap().GetCondition(node));
    }

    /// <summary>整数のリテラルの、構成ごとの値を求める。</summary>
    /// <param name="token">リテラルのトークン。</param>
    /// <param name="at">トークンを含むノード。使用する位置の条件をここで求める。</param>
    /// <returns>構成ごとの値。整数のリテラルでなければ空。</returns>
    internal ImmutableArray<ConstantChoice> GetLiteralValues(ShaderSyntaxToken token, ShaderSyntaxNode at)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(at);

        if (token.Kind != ShaderSyntaxKind.NumericLiteralToken || !ShaderLiteral.TryGetInt64(token, out long written))
        {
            return [];
        }

        if (!token.ConstantChoices.IsDefaultOrEmpty)
        {
            return GetMacroConstantValues(token, at, written);
        }

        if (token.ValueSymbol is not { } symbol
            || !Program.Variants.ValueSymbols.TryGetValue(symbol, out ImmutableArray<int> values)
            || values.IsDefaultOrEmpty)
        {
            return [new ConstantChoice(SymbolCondition.Always, written)];
        }

        ConditionMap conditions = _compilation.GetConditionMap();
        SymbolCondition where = _compilation.GetTreeConfiguration(Program).And(conditions.GetCondition(at));
        List<ConstantChoice> choices = [];

        foreach (int value in values)
        {
            SymbolCondition atom = SymbolCondition.Symbol(VariantValues.Atom(symbol, value));

            if (where.IsUnknown || conditions.IsPossible(where.And(atom)))
            {
                choices.Add(new ConstantChoice(atom, value));
            }
        }

        return choices.Count switch
        {
            0 => [new ConstantChoice(SymbolCondition.Always, written)],
            1 => [new ConstantChoice(SymbolCondition.Always, choices[0].Value)],
            _ => [.. choices],
        };
    }

    /// <summary>条件ごとに値の違うマクロを展開したリテラルの、構成ごとの値を求める。</summary>
    /// <param name="token">リテラルのトークン (<see cref="ShaderSyntaxToken.ConstantChoices"/> を持つ)。</param>
    /// <param name="at">トークンを含むノード。</param>
    /// <param name="written">トークンの文字列の値。どの定義も成り立たない場合に使用する。</param>
    /// <returns>構成ごとの値。</returns>
    /// <remarks>
    /// 定義の条件は、使用する位置で成り立つものに前処理で絞ってある。ここでは木が表す構成でさらに絞る
    /// (値を持つシンボルを値ごとの木に分けた場合など)。
    /// </remarks>
    private ImmutableArray<ConstantChoice> GetMacroConstantValues(ShaderSyntaxToken token, ShaderSyntaxNode at, long written)
    {
        ConditionMap conditions = _compilation.GetConditionMap();
        SymbolCondition where = _compilation.GetTreeConfiguration(Program).And(conditions.GetCondition(at));
        List<ConstantChoice> choices = [];

        foreach ((SymbolCondition condition, long value) in token.ConstantChoices)
        {
            SymbolCondition fixedCondition = FixValues(condition, where);

            if (fixedCondition.IsNever)
            {
                continue;
            }

            if (where.IsUnknown || fixedCondition.IsUnknown || conditions.IsPossible(where.And(fixedCondition)))
            {
                choices.Add(new ConstantChoice(condition, value));
            }
        }

        return choices.Select(c => c.Value).Distinct().Count() switch
        {
            0 => [new ConstantChoice(SymbolCondition.Always, written)],
            1 => [new ConstantChoice(SymbolCondition.Always, choices[0].Value)],
            _ => [.. choices],
        };
    }

    /// <summary>配列の宣言子 (変数か仮引数) の、構成ごとの要素の総数を求める。</summary>
    /// <param name="declarator">宣言子 (<see cref="VariableDeclaratorSyntax"/>) か仮引数 (<see cref="ParameterSyntax"/>)。</param>
    /// <returns>構成ごとの総数。配列でないか、次元が整数のリテラル 1 つで書かれていなければ空。</returns>
    /// <remarks>
    /// 多次元は次元の積になる。次元ごとの構成の組み合わせのうち、成り立つものだけを返す (同じシンボルの次元どうしは同じ値になる)。
    /// 次元が式で書かれている場合は、値ごとの木と同じく求めない (<see cref="ShaderSyntaxFacts.TryGetArrayLength"/>)。
    /// </remarks>
    internal ImmutableArray<ConstantChoice> GetArrayLengths(ShaderSyntaxNode declarator)
    {
        ArgumentNullException.ThrowIfNull(declarator);

        ImmutableArray<ShaderSyntaxToken> ranks = declarator switch
        {
            VariableDeclaratorSyntax variable => variable.AllArrayRanks,
            ParameterSyntax parameter => parameter.AllArrayRanks,
            _ => [],
        };

        if (ranks.IsEmpty || ranks.Length % 3 != 0)
        {
            return [];
        }

        ImmutableArray<ConstantChoice> total = [new ConstantChoice(SymbolCondition.Always, 1)];

        for (int i = 0; i < ranks.Length; i += 3)
        {
            if (ranks[i].Kind != ShaderSyntaxKind.OpenBracketToken
                || GetLiteralValues(ranks[i + 1], declarator) is not { IsEmpty: false } dimension
                || dimension.Any(d => d.Value <= 0 || d.Value > int.MaxValue))
            {
                return [];
            }

            total = Combine(total, dimension, (a, b) => a * b);

            if (total.Any(t => t.Value > int.MaxValue))
            {
                return [];
            }
        }

        return total;
    }

    /// <summary>名前が指しうる宣言の、構成ごとの配列の要素の総数を求める。</summary>
    /// <param name="resolution">名前を解決した結果。</param>
    /// <returns>
    /// 構成ごとの総数。候補がどれも同じ長さになる構成だけを返す。どの構成でも決まらなければ空。
    /// </returns>
    /// <remarks>
    /// 候補が複数ある場合は、候補ごとの長さの組み合わせのうち、どの候補も同じ長さになるものを返す
    /// (値ごとの木で、その値の構成ではどの候補も同じ長さのときだけ長さが決まるのと同じ。<see cref="NameResolution.TryGetArrayLength"/>)。
    /// </remarks>
    internal ImmutableArray<ConstantChoice> GetArrayLengths(NameResolution resolution)
    {
        if (resolution.Candidates.IsDefaultOrEmpty)
        {
            return [];
        }

        ImmutableArray<ConstantChoice>? found = null;

        foreach (DeclaredName candidate in resolution.Candidates)
        {
            if (GetArrayLengths(candidate.Declarator) is not { IsEmpty: false } each)
            {
                return [];
            }

            found = found is { } known ? Agree(known, each) : each;

            if (found.Value.IsEmpty)
            {
                return [];
            }
        }

        return found ?? [];
    }

    /// <summary>
    /// 構成ごとの値の並びに現れる値の条件を、シンボルごとにすべての組み合わせで列挙し、仮定にする。
    /// </summary>
    /// <param name="start">仮定の始まりの条件 (使用する位置の条件。<see cref="GetConditionAt"/>)。その位置で成り立たない値の構成は判定しない。</param>
    /// <param name="choices">判定に使用する、構成ごとの値の並び。</param>
    /// <returns>
    /// 成り立つ仮定。どの並びも値が 1 つしか無ければ空 (仮定を分けなくてよい)。
    /// </returns>
    /// <remarks>
    /// <para>
    /// 仮定の下では、どの並びも値が 1 つに決まる (<see cref="ValueUnder"/>)。仮定ごとに判定し、仮定の条件を添えて報告すれば、
    /// 値ごとの木で値ごとに判定して報告するのと同じ結果になる。
    /// </para>
    /// <para>
    /// 仮定の数に上限を設けない。上限で判定を打ち切ると、その構成の検査が抜ける。組み合わせは、判定に現れたシンボルの値の数の積で、
    /// 1 つの判定に現れるシンボルは少ない。
    /// </para>
    /// <para>
    /// 条件ごとに値の違うマクロの定義の条件に現れる、値を持つシンボルは、宣言したすべての値で仮定を分ける (<see cref="ConstantMacroValueSymbols"/>)。
    /// 定義の条件は「<c>QUALITY==1</c> でない」のように、値を並べていないことがある。
    /// そのうえで値が 1 つに決まらない並び (定義の条件が <c>defined(X)</c> などの場合) は、並びの条件ごとに仮定を分ける。
    /// どの条件も成り立たない構成も、残りの仮定として残す (その構成の、ほかの判定が抜けないように)。
    /// </para>
    /// </remarks>
    internal ImmutableArray<SymbolCondition> EnumerateValueAssumptions(SymbolCondition start, IEnumerable<ImmutableArray<ConstantChoice>> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);

        SortedDictionary<string, SortedSet<string>> atoms = new(StringComparer.Ordinal);
        ImmutableArray<string> constants = Program.Tree.PreprocessResult.ValueConstantSymbols.IsDefault ? [] : Program.Tree.PreprocessResult.ValueConstantSymbols;
        HashSet<string> macroValueSymbols = ConstantMacroValueSymbols;
        List<ImmutableArray<ConstantChoice>> lists = [];

        foreach (ImmutableArray<ConstantChoice> list in choices)
        {
            if (list.IsDefaultOrEmpty || list is [{ Condition.IsAlways: true }])
            {
                continue;
            }

            lists.Add(list);

            foreach (string atom in list.SelectMany(c => c.Condition.EnumerateSymbols()))
            {
                // 値の出どころとしてコードに出したシンボルの条件だけを仮定にする。ほかの条件は、今までどおり判定する側が扱う。
                if (!VariantValues.TryParseAtom(atom, out string? name, out _))
                {
                    continue;
                }

                if (constants.Contains(name))
                {
                    if (!atoms.TryGetValue(name, out SortedSet<string>? values))
                    {
                        values = new SortedSet<string>(StringComparer.Ordinal);
                        atoms[name] = values;
                    }

                    values.Add(atom);
                }
                else if (macroValueSymbols.Contains(name)
                         && !atoms.ContainsKey(name)
                         && Program.Variants.ValueSymbols.TryGetValue(name, out ImmutableArray<int> declared))
                {
                    atoms[name] = new SortedSet<string>(declared.Select(v => VariantValues.Atom(name, v)), StringComparer.Ordinal);
                }
            }
        }

        if (lists.Count == 0)
        {
            return [];
        }

        ConditionMap conditions = _compilation.GetConditionMap();
        List<SymbolCondition> assumptions = [start];

        foreach (SortedSet<string> values in atoms.Values)
        {
            List<SymbolCondition> next = [];

            foreach (SymbolCondition assumption in assumptions)
            {
                // 値の小さい順に並べる (値ごとの木の並びと同じ)。
                foreach (string atom in values.OrderBy(a => VariantValues.TryParseAtom(a, out _, out int value) ? value : 0))
                {
                    SymbolCondition combined = assumption.And(SymbolCondition.Symbol(atom));

                    if (combined.IsUnknown || conditions.IsPossible(combined))
                    {
                        next.Add(combined);
                    }
                }
            }

            assumptions = next;
        }

        bool split = false;

        foreach (ImmutableArray<ConstantChoice> list in lists)
        {
            List<SymbolCondition> next = [];

            foreach (SymbolCondition assumption in assumptions)
            {
                if (ValueUnder(list, assumption) is not null)
                {
                    next.Add(assumption);
                    continue;
                }

                SymbolCondition covered = SymbolCondition.Never;

                foreach (SymbolCondition condition in list.Select(c => FixValues(c.Condition, assumption)).Where(c => !c.IsNever).Distinct())
                {
                    SymbolCondition combined = assumption.And(condition);
                    covered = covered.Or(condition);

                    if (combined.IsUnknown || conditions.IsPossible(combined))
                    {
                        next.Add(combined);
                    }
                }

                SymbolCondition rest = assumption.And(covered.Negate());

                if (!rest.IsNever && (rest.IsUnknown || conditions.IsPossible(rest)))
                {
                    next.Add(rest);
                }

                split = true;
            }

            assumptions = next;
        }

        // 始まりの条件の下で値が 1 つに決まる並びも、仮定 (始まりの条件) を返す。仮定が無いと、値の複数ある並びの値を決められない (ValueUnder)。
        return atoms.Count == 0 && !split && lists.All(l => l.Select(c => c.Value).Distinct().Count() == 1) ? [] : [.. assumptions];
    }

    /// <summary>仮定の下で、構成ごとの値を 1 つに決める。</summary>
    /// <param name="choices">構成ごとの値。</param>
    /// <param name="assumption">仮定。仮定を立てていなければ <see langword="null"/>。</param>
    /// <returns>決まった値。値が無いか、仮定の下で 1 つに決まらなければ <see langword="null"/>。</returns>
    internal long? ValueUnder(ImmutableArray<ConstantChoice> choices, SymbolCondition? assumption)
    {
        if (choices.IsDefaultOrEmpty)
        {
            return null;
        }

        if (choices is [var only])
        {
            return only.Value;
        }

        if (assumption is not { } under)
        {
            return null;
        }

        // 仮定で決めた値の条件は、真偽に置き換えてから絞る。値の条件どうしが同時に成り立たないことを、出現条件の索引の制約が知らないことがある。
        ConditionMap conditions = _compilation.GetConditionMap();
        long[] possible =
        [
            .. choices
                .Where(c => FixValues(c.Condition, under) is { IsNever: false } fixedCondition
                            && (fixedCondition.IsAlways || fixedCondition.IsUnknown || conditions.IsPossible(under.And(fixedCondition))))
                .Select(c => c.Value)
                .Distinct(),
        ];

        if (possible is [var value])
        {
            return value;
        }

        // 仮定がどれか 1 つの条件を含めば、その値に決まる (並びの条件どうしは同時に成り立たない)。
        // 定義の条件どうしが同時に成り立たないことを、出現条件の索引が知らない場合がある (QUALITY==1 と QUALITY!=1 && defined(X) など)。
        long[] implied =
        [
            .. choices
                .Where(c => !under.IsUnknown
                            && FixValues(c.Condition, under) is { IsNever: false, IsUnknown: false } fixedCondition
                            && (fixedCondition.IsAlways || !conditions.IsPossible(under.And(fixedCondition.Negate()))))
                .Select(c => c.Value)
                .Distinct(),
        ];
        return implied is [var implication] ? implication : null;
    }

    /// <summary>条件の中の値の条件のうち、仮定で値を決めたシンボルのものを、真偽に置き換える。</summary>
    /// <param name="condition">条件。</param>
    /// <param name="assumption">値の仮定 (<see cref="EnumerateValueAssumptions"/>)。</param>
    /// <returns>置き換えた条件。</returns>
    /// <remarks>
    /// 構成を真偽の組み合わせで数える判定 (初期化子の個数など) は、組み合わせの数に上限がある。値の条件を仮定の外で決めておけば、
    /// 数える記号は値ごとの木と同じになり、上限を超えて判定を省略することがない。
    /// </remarks>
    internal static SymbolCondition FixValues(SymbolCondition condition, SymbolCondition assumption)
    {
        Dictionary<string, int> fixedValues = new(StringComparer.Ordinal);

        foreach (string atom in assumption.EnumerateSymbols())
        {
            if (VariantValues.TryParseAtom(atom, out string? name, out int value) && assumption.Assume(a => a == atom ? false : null).IsNever)
            {
                fixedValues[name] = value;
            }
        }

        return fixedValues.Count == 0
            ? condition
            : condition.Assume(atom => VariantValues.TryParseAtom(atom, out string? name, out int value) && fixedValues.TryGetValue(name, out int fixedValue)
                ? value == fixedValue
                : null);
    }

    /// <summary>2 つの構成ごとの値を組み合わせる。成り立つ組み合わせだけを残す。</summary>
    /// <param name="left">一方。</param>
    /// <param name="right">もう一方。</param>
    /// <param name="combine">値の組み合わせ方。</param>
    /// <returns>組み合わせた値。</returns>
    internal ImmutableArray<ConstantChoice> Combine(
        ImmutableArray<ConstantChoice> left,
        ImmutableArray<ConstantChoice> right,
        Func<long, long, long> combine)
    {
        ArgumentNullException.ThrowIfNull(combine);

        ConditionMap conditions = _compilation.GetConditionMap();
        List<ConstantChoice> result = [];

        foreach (ConstantChoice a in left)
        {
            foreach (ConstantChoice b in right)
            {
                SymbolCondition both = a.Condition.And(b.Condition);

                if (both.IsAlways || both.IsUnknown || conditions.IsPossible(both))
                {
                    result.Add(new ConstantChoice(both, combine(a.Value, b.Value)));
                }
            }
        }

        return [.. result];
    }

    /// <summary>2 つの構成ごとの値のうち、同じ構成で同じ値になる組み合わせを返す。</summary>
    /// <param name="left">一方。</param>
    /// <param name="right">もう一方。</param>
    /// <returns>値が等しい組み合わせの構成と、その値。</returns>
    private ImmutableArray<ConstantChoice> Agree(ImmutableArray<ConstantChoice> left, ImmutableArray<ConstantChoice> right)
    {
        ConditionMap conditions = _compilation.GetConditionMap();
        List<ConstantChoice> result = [];

        foreach (ConstantChoice a in left)
        {
            foreach (ConstantChoice b in right)
            {
                SymbolCondition both = a.Condition.And(b.Condition);

                if (a.Value == b.Value && (both.IsAlways || both.IsUnknown || conditions.IsPossible(both)))
                {
                    result.Add(new ConstantChoice(both, a.Value));
                }
            }
        }

        return [.. result];
    }
}
