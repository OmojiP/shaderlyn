using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>実在する構成の範囲で、<see cref="Presence"/> を正確に判定する。</summary>
/// <remarks>
/// 集合は二分決定図 (BDD) で比較する。論理和の標準形 (<see cref="SymbolCondition"/>) と違い、項の数の上限による近似がない。
/// 宣言の制約は、判定する集合に現れるシンボルの分だけを掛け合わせる。
/// </remarks>
internal sealed class ConfigurationSpace
{
    private const int False = 0;
    private const int True = 1;

    private readonly List<(int Variable, int Low, int High)> _nodes = [(int.MaxValue, 0, 0), (int.MaxValue, 1, 1)];
    private readonly Dictionary<(int Variable, int Low, int High), int> _unique = [];
    private readonly Dictionary<(int Left, int Right), int> _conjunctions = [];
    private readonly Dictionary<int, int> _negations = [];
    private readonly Dictionary<int, bool> _possible = [];
    private readonly Dictionary<int, SymbolCondition> _conditions = [];
    private readonly ConditionalWeakTable<Presence, object> _diagrams = [];

    private readonly Dictionary<string, int> _variables = new(StringComparer.Ordinal);
    private readonly List<string> _symbols = [];
    private readonly List<int> _componentOf = [];
    private readonly List<int> _components = [];
    private readonly Func<string, bool?>? _fixedValue;
    private readonly SymbolConstraints _constraints;

    /// <summary>制約から構成の範囲を作る。</summary>
    /// <param name="constraints">宣言から分かる、同時には成り立たないシンボルと必ず 1 つ成り立つ組。</param>
    /// <param name="fixedValue">値を 1 つに固定したシンボルの値を返す。固定していなければ <see langword="null"/>。</param>
    public ConfigurationSpace(SymbolConstraints constraints, Func<string, bool?>? fixedValue = null)
    {
        _constraints = constraints;
        _fixedValue = fixedValue;
        AddConstraints(constraints);
    }

    /// <summary>集合に、実在する構成があるかを判定する。</summary>
    /// <param name="presence">判定する集合。</param>
    /// <returns>1 つでもあれば <see langword="true"/>。</returns>
    public bool IsPossible(Presence presence) => presence.Kind switch
    {
        PresenceKind.Always => true,
        PresenceKind.Never => false,
        _ => IsPossible(Diagram(presence)),
    };

    /// <summary>2 つの集合の両方に含まれる、実在する構成があるかを判定する。</summary>
    /// <param name="left">一方の集合。</param>
    /// <param name="right">もう一方の集合。</param>
    /// <returns>1 つでもあれば <see langword="true"/>。</returns>
    public bool Overlaps(Presence left, Presence right) => IsPossible(Conjunction(Diagram(left), Diagram(right)));

    /// <summary>実在する構成のうち、一方に含まれるものがすべてもう一方にも含まれるかを判定する。</summary>
    /// <param name="part">含まれる側の集合。</param>
    /// <param name="whole">含む側の集合。</param>
    /// <returns>すべて含まれれば <see langword="true"/>。</returns>
    public bool Implies(Presence part, Presence whole) => !IsPossible(Conjunction(Diagram(part), Negation(Diagram(whole))));

    /// <summary>両方に含まれる構成を返す。実在する構成の範囲で一方がもう一方を含む場合は、小さい側をそのまま返す。等しければ左を返す。</summary>
    /// <param name="left">一方の集合。</param>
    /// <param name="right">もう一方の集合。</param>
    /// <returns>構成の集合。実在する構成がなければ <see cref="Presence.Never"/>。</returns>
    public Presence And(Presence left, Presence right)
    {
        int a = Diagram(left);
        int b = Diagram(right);
        int both = Conjunction(a, b);

        return !IsPossible(both) ? Presence.Never
            : both == a || !IsPossible(Conjunction(a, Negation(b))) ? left
            : both == b || !IsPossible(Conjunction(b, Negation(a))) ? right
            : Presence.And(left, right);
    }

    /// <summary>どちらかに含まれる構成を返す。実在する構成の範囲で一方がもう一方を含む場合は、大きい側をそのまま返す。</summary>
    /// <param name="left">一方の集合。</param>
    /// <param name="right">もう一方の集合。</param>
    /// <returns>構成の集合。</returns>
    public Presence Or(Presence left, Presence right)
    {
        int a = Diagram(left);
        int b = Diagram(right);
        int either = Negation(Conjunction(Negation(a), Negation(b)));

        return either == True ? Presence.Always
            : either == a || !IsPossible(Conjunction(b, Negation(a))) ? left
            : either == b || !IsPossible(Conjunction(a, Negation(b))) ? right
            : Presence.Or(left, right);
    }

    /// <summary>集合に影響するシンボルを集める。</summary>
    /// <param name="presence">対象の集合。</param>
    /// <returns>シンボル。</returns>
    public IEnumerable<string> SymbolsOf(Presence presence)
    {
        SortedSet<int> variables = [];
        CollectVariables(Diagram(presence), variables, []);
        return variables.Select(v => _symbols[v]);
    }

    /// <summary>分かれる構成が多すぎる場合に、値を 1 つに固定するシンボルを選ぶ。</summary>
    /// <param name="conditions">構成を分けている条件。</param>
    /// <param name="at">分けている構成の範囲。</param>
    /// <returns>固定すると構成が最も減るシンボル。同じ程度に減るなら、多くの条件に現れるもの。</returns>
    public string ChooseToFix(IEnumerable<Presence> conditions, Presence at)
        => conditions.SelectMany(SymbolsOf)
            .Where(symbol => Overlaps(at, Presence.Of(symbol)) && !Implies(at, Presence.Of(symbol)))
            .GroupBy(symbol => symbol, StringComparer.Ordinal)
            .OrderBy(group => Math.Max(1, _constraints.ExclusivePairs.Count(pair => pair.First == group.Key || pair.Second == group.Key)))
            .ThenByDescending(group => group.Count())
            .ThenByDescending(group => group.Key, StringComparer.Ordinal)
            .First().Key;

    /// <summary>集合を、診断や構文木の条件に使用する形へ変換する。</summary>
    /// <param name="presence">対象の集合。</param>
    /// <returns>余分な項と、ほかのシンボルから分かる否定を除いた条件。</returns>
    public SymbolCondition ToCondition(Presence presence)
    {
        int diagram = Diagram(presence);

        if (!_conditions.TryGetValue(diagram, out SymbolCondition condition))
        {
            List<SymbolCondition> terms = [];
            Cover(diagram, diagram, [], terms);
            condition = _constraints.Apply(terms.Aggregate(SymbolCondition.Never, (all, term) => all.Or(term)));
            _conditions[diagram] = condition;
        }

        return condition;
    }

    /// <summary>シンボルの値の組を、条件の 1 つの項にする。</summary>
    /// <remarks>ほかのシンボルから分かる否定は除く。値を持つシンボルで、1 つ以外の値をすべて否定していれば、残りの値の肯定で書く。</remarks>
    private SymbolCondition ToTerm(ImmutableStack<(int Variable, bool Value)> literals)
    {
        SortedDictionary<string, bool> values = new(StringComparer.Ordinal);

        foreach ((int variable, bool value) in literals)
        {
            values[_symbols[variable]] = value;
        }

        foreach (ImmutableArray<string> group in _constraints.RequiredGroups)
        {
            string[] open = [.. group.Where(symbol => values.GetValueOrDefault(symbol, true)).Take(2)];

            if (open is [var only] && group.Length > 1 && VariantValues.TryParseAtom(only, out _, out _))
            {
                values[only] = true;
            }
        }

        string[] holding = [.. values.Where(pair => pair.Value).Select(pair => pair.Key)];

        return values
            .Where(pair => pair.Value || !holding.Any(symbol => _constraints.AreExclusive(symbol, pair.Key)))
            .Aggregate(SymbolCondition.Always, (term, pair) => term.And(SymbolCondition.Symbol(pair.Key, pair.Value)));
    }

    /// <summary>下限と上限の間に収まる、冗長な項のない論理和を作る (Minato–Morreale)。</summary>
    private int Cover(int lower, int upper, ImmutableStack<(int Variable, bool Value)> prefix, List<SymbolCondition> terms)
    {
        if (lower == False)
        {
            return False;
        }

        if (upper == True)
        {
            terms.Add(ToTerm(prefix));
            return True;
        }

        int variable = Math.Min(_nodes[lower].Variable, _nodes[upper].Variable);
        (int lowerLow, int lowerHigh) = Split(lower, variable);
        (int upperLow, int upperHigh) = Split(upper, variable);

        int low = Cover(Conjunction(lowerLow, Negation(upperHigh)), upperLow, prefix.Push((variable, false)), terms);
        int high = Cover(Conjunction(lowerHigh, Negation(upperLow)), upperHigh, prefix.Push((variable, true)), terms);
        int rest = Disjunction(Conjunction(lowerLow, Negation(low)), Conjunction(lowerHigh, Negation(high)));
        int common = Cover(rest, Conjunction(upperLow, upperHigh), prefix, terms);

        return Disjunction(common, Node(variable, low, high));
    }

    private (int Low, int High) Split(int diagram, int variable)
        => _nodes[diagram].Variable == variable ? (_nodes[diagram].Low, _nodes[diagram].High) : (diagram, diagram);

    private int Diagram(Presence presence)
    {
        if (presence.Kind == PresenceKind.Always)
        {
            return True;
        }

        if (presence.Kind == PresenceKind.Never)
        {
            return False;
        }

        if (_diagrams.TryGetValue(presence, out object? known))
        {
            return (int)known;
        }

        int diagram = presence.Kind switch
        {
            PresenceKind.Symbol => Symbol(presence.Symbol!),
            PresenceKind.Not => Negation(Diagram(presence.Left!)),
            PresenceKind.And => Conjunction(Diagram(presence.Left!), Diagram(presence.Right!)),
            _ => Disjunction(Diagram(presence.Left!), Diagram(presence.Right!)),
        };

        _diagrams.Add(presence, diagram);
        return diagram;
    }

    private int Symbol(string symbol)
        => _fixedValue?.Invoke(symbol) is { } value
            ? value ? True : False
            : Node(Variable(symbol), False, True);

    private int Variable(string symbol)
    {
        if (!_variables.TryGetValue(symbol, out int variable))
        {
            variable = _symbols.Count;
            _variables[symbol] = variable;
            _symbols.Add(symbol);
            _componentOf.Add(-1);
        }

        return variable;
    }

    private int Node(int variable, int low, int high)
    {
        if (low == high)
        {
            return low;
        }

        (int, int, int) key = (variable, low, high);

        if (!_unique.TryGetValue(key, out int node))
        {
            node = _nodes.Count;
            _nodes.Add(key);
            _unique[key] = node;
        }

        return node;
    }

    private int Negation(int diagram)
    {
        if (diagram <= True)
        {
            return diagram ^ 1;
        }

        if (_negations.TryGetValue(diagram, out int known))
        {
            return known;
        }

        (int variable, int low, int high) = _nodes[diagram];
        int result = Node(variable, Negation(low), Negation(high));
        _negations[diagram] = result;
        _negations[result] = diagram;
        return result;
    }

    private int Disjunction(int left, int right) => Negation(Conjunction(Negation(left), Negation(right)));

    private int Conjunction(int left, int right)
    {
        if (left == False || right == False)
        {
            return False;
        }

        if (left == True || left == right)
        {
            return right;
        }

        if (right == True)
        {
            return left;
        }

        (int, int) key = left < right ? (left, right) : (right, left);

        if (_conjunctions.TryGetValue(key, out int known))
        {
            return known;
        }

        int variable = Math.Min(_nodes[left].Variable, _nodes[right].Variable);
        (int leftLow, int leftHigh) = Split(left, variable);
        (int rightLow, int rightHigh) = Split(right, variable);
        int result = Node(variable, Conjunction(leftLow, rightLow), Conjunction(leftHigh, rightHigh));
        _conjunctions[key] = result;
        return result;
    }

    private bool IsPossible(int diagram)
    {
        if (diagram <= True)
        {
            return diagram == True;
        }

        if (_possible.TryGetValue(diagram, out bool known))
        {
            return known;
        }

        SortedSet<int> variables = [];
        CollectVariables(diagram, variables, []);
        int constrained = diagram;

        foreach (int component in variables.Select(v => _componentOf[v]).Where(c => c >= 0).Distinct())
        {
            constrained = Conjunction(constrained, _components[component]);
        }

        bool possible = constrained != False;
        _possible[diagram] = possible;
        return possible;
    }

    private void CollectVariables(int diagram, SortedSet<int> variables, HashSet<int> visited)
    {
        if (diagram <= True || !visited.Add(diagram))
        {
            return;
        }

        (int variable, int low, int high) = _nodes[diagram];
        variables.Add(variable);
        CollectVariables(low, variables, visited);
        CollectVariables(high, variables, visited);
    }

    /// <summary>制約で互いに関係するシンボルどうしで制約の二分決定図を作り、関係しないシンボルは別の二分決定図にする。</summary>
    /// <remarks>同じ二分決定図のシンボルは続けて並べる。離すと、「ちょうど 1 つ」の制約の二分決定図がシンボルの数の指数で大きくなる。</remarks>
    private void AddConstraints(SymbolConstraints constraints)
    {
        Dictionary<string, string> parents = new(StringComparer.Ordinal);

        foreach (ImmutableArray<string> group in constraints.RequiredGroups)
        {
            foreach (string symbol in group)
            {
                Join(group[0], symbol);
            }
        }

        foreach ((string first, string second) in constraints.ExclusivePairs)
        {
            Join(first, second);
        }

        Dictionary<string, int> order = new(StringComparer.Ordinal);

        foreach (string symbol in constraints.RequiredGroups.SelectMany(g => g))
        {
            order.TryAdd(symbol, order.Count);
        }

        foreach (IGrouping<string, string> component in parents.Keys
                     .GroupBy(Root, StringComparer.Ordinal)
                     .OrderBy(g => g.Min(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            foreach (string symbol in component.OrderBy(s => order.GetValueOrDefault(s, int.MaxValue)).ThenBy(s => s, StringComparer.Ordinal))
            {
                _componentOf[Variable(symbol)] = _components.Count;
            }

            _components.Add(True);
        }

        foreach (ImmutableArray<string> group in constraints.RequiredGroups)
        {
            int component = _componentOf[_variables[group[0]]];
            int none = group.Aggregate(True, (all, symbol) => Conjunction(all, Negation(Symbol(symbol))));
            _components[component] = Conjunction(_components[component], Negation(none));
        }

        foreach ((string first, string second) in constraints.ExclusivePairs
                     .OrderByDescending(p => Math.Max(_variables[p.First], _variables[p.Second])))
        {
            int component = _componentOf[_variables[first]];
            _components[component] = Conjunction(_components[component], Negation(Conjunction(Symbol(first), Symbol(second))));
        }

        string Root(string symbol)
        {
            while (parents[symbol] != symbol)
            {
                symbol = parents[symbol];
            }

            return symbol;
        }

        void Join(string first, string second)
        {
            parents.TryAdd(first, first);
            parents.TryAdd(second, second);
            parents[Root(second)] = Root(first);
        }
    }
}
