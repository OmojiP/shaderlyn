using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>条件付きのトークンを、並べたまま構文として読める形に直す。</summary>
/// <remarks>
/// 分岐がどれも完結した文や宣言なら、そのまま並べる。
/// 文の途中で分かれる場合は、その文全体を構成ごとに複製する。複製する範囲は、どの構成でも文の境目になる位置までの最小の範囲にする。
/// </remarks>
/// <param name="space">構成の範囲。</param>
/// <param name="compiled">コンパイルできる構成。<c>#error</c> に到達する構成のためだけの複製は作らない。</param>
internal sealed class UnitNormalizer(ConfigurationSpace space, Presence compiled)
{
    /// <summary>1 つの単位から作る複製の数の上限。</summary>
    private const int MaxCopies = 256;

    /// <summary>1 つの単位から作る複製の、トークンの合計の上限。</summary>
    private const int MaxCopiedTokens = 400_000;

    /// <summary>構成ごとの状態を、同時に追う数の上限。</summary>
    private const int MaxLanes = 256;

    private readonly ConfigurationSpace _space = space;
    private readonly Presence _compiled = compiled;
    private int _remainingCopies;
    private int _remainingTokens;
    private bool _isCopying;
    private bool _exceedsLimit;

    /// <summary>複製した単位の数。</summary>
    public int CopiedUnits { get; private set; }

    /// <summary>上限を超えないように、値を 1 つに固定する必要があるシンボル。重複を含む。</summary>
    public List<string> SymbolsToFix { get; } = [];

    /// <summary>トークンか、トークンでない部分。</summary>
    private readonly record struct Item(ShaderSyntaxToken? Token, OutputNode? Node)
    {
        public ChoiceNode? Choice => Node as ChoiceNode;
    }

    /// <summary>ある構成の範囲での、読み取りの状態。</summary>
    private readonly record struct Lane(Presence When, UnitScanState State);

    /// <summary>並びを整える。</summary>
    /// <param name="nodes">前処理の結果。</param>
    /// <returns>どの分岐も完結した文か宣言になった並び。</returns>
    public NodeSequence Normalize(NodeSequence nodes)
    {
        if (!nodes.HasChoice)
        {
            return nodes;
        }

        NodeBuilder output = new();
        Normalize(Flatten(nodes), Presence.Always, output, mustClose: false);
        return output.ToSequence();
    }

    private readonly Dictionary<NodeSequence, Item[]> _flattened = new(ReferenceEqualityComparer.Instance);

    /// <summary>並びを、トークンと分岐の列にする。同じ並びは何度も読むので保持する。</summary>
    private Item[] Flatten(NodeSequence nodes)
    {
        if (_flattened.TryGetValue(nodes, out Item[]? known))
        {
            return known;
        }

        List<Item> items = new(nodes.TokenCount);
        Add(nodes);
        known = [.. items];
        _flattened[nodes] = known;
        return known;

        void Add(NodeSequence sequence)
        {
            foreach (OutputNode child in sequence.Children)
            {
                switch (child)
                {
                    case TokenRun run:
                        foreach (ShaderSyntaxToken token in run.Tokens)
                        {
                            items.Add(new Item(token, null));
                        }

                        break;

                    case NodeSequence nested:
                        Add(nested);
                        break;

                    default:
                        items.Add(new Item(null, child));
                        break;
                }
            }
        }
    }

    /// <summary>並びを単位に区切り、単位ごとに整える。</summary>
    /// <param name="items">並び。</param>
    /// <param name="at">並びを通る構成。</param>
    /// <param name="output">出力先。</param>
    /// <param name="mustClose">最後の単位が閉じていない場合に、整えずに戻るか。</param>
    /// <returns>閉じていない単位の中の分岐。囲む単位ごと複製する必要がある。整えられた場合は <see langword="null"/>。</returns>
    private ChoiceNode? Normalize(ReadOnlySpan<Item> items, Presence at, NodeBuilder output, bool mustClose)
    {
        int index = 0;

        while (index < items.Length)
        {
            if (items[index].Node is DirectiveNode directive)
            {
                output.Add(directive);
                index++;
                continue;
            }

            if (items[index].Choice is { } choice && IsWholeUnits(choice, items[(index + 1)..], at))
            {
                KeepBranches(choice, at, output);
                index++;
                continue;
            }

            int end = FindUnitEnd(items, index, at, out bool closed);
            ReadOnlySpan<Item> unit = items[index..end];

            if (!closed && mustClose && FirstChoice(unit) is { } open)
            {
                return open;
            }

            NormalizeUnit(unit, at, output);
            index = end;
        }

        return null;
    }

    /// <summary>完結した分岐を並べる。</summary>
    private void KeepBranches(ChoiceNode choice, Presence at, NodeBuilder output)
    {
        List<ChoiceBranch> branches = [];

        foreach (ChoiceBranch branch in choice.Branches)
        {
            Presence inside = _space.And(at, branch.When);
            NodeBuilder body = new();
            Normalize(Flatten(branch.Body), inside, body, mustClose: false);

            if (choice.IsExpansion)
            {
                AddCopy(body.ToSequence(), inside, output);
            }
            else
            {
                branches.Add(branch with { Body = body.ToSequence() });
            }
        }

        if (branches.Count > 0)
        {
            output.Add(new ChoiceNode([.. branches]));
        }
    }

    private static ChoiceNode? FirstChoice(ReadOnlySpan<Item> items)
    {
        foreach (Item item in items)
        {
            if (item.Choice is { } choice)
            {
                return choice;
            }
        }

        return null;
    }

    /// <summary>どの分岐も単位の境目で始まって終わり、前後の単位の一部にならないかを判定する。</summary>
    private bool IsWholeUnits(ChoiceNode choice, ReadOnlySpan<Item> after, Presence at)
    {
        if (StartsWithElse(after))
        {
            return false;
        }

        foreach (ChoiceBranch branch in choice.Branches)
        {
            Item[] body = Flatten(branch.Body);

            if (StartsWithElse(body))
            {
                return false;
            }

            if (!IsClosed(body, _space.And(at, branch.When)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>どれかの構成で、次のトークンが <c>else</c> になるかを判定する。</summary>
    private bool StartsWithElse(ReadOnlySpan<Item> items)
    {
        foreach (Item item in items)
        {
            if (item.Token is { } token)
            {
                return token.Kind == ShaderSyntaxKind.IdentifierToken && token.TextIs("else");
            }

            if (item.Choice is { } choice)
            {
                foreach (ChoiceBranch branch in choice.Branches)
                {
                    if (StartsWithElse(Flatten(branch.Body)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>単位の終わりを求める。どの構成でも単位の境目になる、最初の位置にする。</summary>
    private int FindUnitEnd(ReadOnlySpan<Item> items, int start, Presence at, out bool closed)
    {
        List<Lane> lanes = [new(Presence.Always, default)];
        closed = true;

        for (int i = start; i < items.Length; i++)
        {
            if (items[i].Node is DirectiveNode)
            {
                continue;
            }

            lanes = Read(lanes, items[i], at);

            if (IsJointBoundary(lanes, at) && !StartsWithElse(items[(i + 1)..]))
            {
                return i + 1;
            }
        }

        closed = false;
        return items.Length;
    }

    /// <summary>コンパイルできるどの構成でも、単位の境目にあるかを判定する。</summary>
    private bool IsJointBoundary(List<Lane> lanes, Presence at)
        => lanes.TrueForAll(l => l.State.IsAtBoundary || (lanes.Count > 1 && !_space.Overlaps(_space.And(at, l.When), _compiled)));

    /// <summary>トークンか分岐を 1 つ読み、構成ごとの状態を進める。同じ状態になった構成はまとめる。</summary>
    private List<Lane> Read(List<Lane> lanes, Item item, Presence at)
    {
        if (item.Token is { } token)
        {
            if (lanes.Count == 1)
            {
                lanes[0] = lanes[0] with { State = lanes[0].State.Read(token) };
                return lanes;
            }

            return Merge(lanes.Select(l => l with { State = l.State.Read(token) }));
        }

        if (item.Choice is not { } choice)
        {
            return lanes;
        }

        List<Lane> results = [];

        foreach (Lane lane in lanes)
        {
            Presence rest = lane.When;

            foreach (ChoiceBranch branch in choice.Branches)
            {
                Presence when = _space.And(lane.When, branch.When);
                Presence inside = _space.And(at, when);

                if (inside.Kind == PresenceKind.Never)
                {
                    continue;
                }

                List<Lane> inner = [new(when, lane.State)];

                foreach (Item nested in Flatten(branch.Body))
                {
                    inner = Read(inner, nested, at);
                }

                results.AddRange(inner);
                rest = _space.And(rest, branch.When.Not());
            }

            if (_space.Overlaps(at, rest))
            {
                results.Add(lane with { When = rest });
            }
        }

        results = Merge(results);

        // 分かれた状態が 1 つに戻れば、始まりの範囲と同じになる。
        return results.Count == 1 && lanes.Count == 1 ? [lanes[0] with { State = results[0].State }] : results;
    }

    private List<Lane> Merge(IEnumerable<Lane> lanes)
    {
        List<Lane> merged = [];

        foreach (Lane lane in lanes)
        {
            int same = merged.FindIndex(l => l.State == lane.State);

            if (same >= 0)
            {
                merged[same] = lane with { When = _space.Or(merged[same].When, lane.When) };
            }
            else if (merged.Count < MaxLanes)
            {
                merged.Add(lane);
            }
        }

        return merged;
    }

    /// <summary>単位 1 つを整える。途中で分かれていれば、構成ごとに複製する。</summary>
    private void NormalizeUnit(ReadOnlySpan<Item> unit, Presence at, NodeBuilder output)
    {
        NodeBuilder whole = new();

        if (TryKeepWhole(unit, at, whole) is not { } dividing)
        {
            output.AddContents(whole.ToSequence());
            return;
        }

        bool isOutermost = !_isCopying;

        if (isOutermost)
        {
            _isCopying = true;
            _remainingCopies = MaxCopies;
            _remainingTokens = MaxCopiedTokens;
            _exceedsLimit = false;
            CopiedUnits++;
        }

        foreach (Presence copy in DivideBy(dividing, at))
        {
            Item[] filtered = Filter(unit, copy);

            // #error に到達する構成では、文が途中で終わることがある。コンパイルされないので、複製を作らない。
            if (!_space.Overlaps(copy, _compiled) && !IsClosed(filtered, copy))
            {
                continue;
            }

            _remainingTokens -= filtered.Length;

            NodeBuilder body = new();
            Normalize(filtered, copy, body, mustClose: false);
            AddCopy(body.ToSequence(), copy, output);
        }

        _isCopying &= !isOutermost;

        if (isOutermost && _exceedsLimit)
        {
            SymbolsToFix.Add(_space.ChooseToFix(ConditionsIn(unit.ToArray()), at));
        }
    }

    private IEnumerable<Presence> ConditionsIn(Item[] items)
        => items.Where(item => item.Choice is not null)
            .SelectMany(item => item.Choice!.Branches)
            .SelectMany(branch => ConditionsIn(Flatten(branch.Body)).Prepend(branch.When));

    private bool IsClosed(ReadOnlySpan<Item> items, Presence at)
    {
        List<Lane> lanes = [new(Presence.Always, default)];

        foreach (Item item in items)
        {
            lanes = Read(lanes, item, at);
        }

        return lanes.TrueForAll(l => l.State.IsAtBoundary);
    }

    /// <summary>複製を加える。中で複製した単位は、それぞれが構成を持つので、外側の複製に入れずに続けて並べる。</summary>
    private static void AddCopy(NodeSequence body, Presence when, NodeBuilder output)
    {
        NodeBuilder own = new();

        foreach (OutputNode child in body.Children)
        {
            if (child is CopyNode)
            {
                Flush();
                output.Add(child);
            }
            else
            {
                own.Add(child);
            }
        }

        Flush();

        void Flush()
        {
            if (!own.IsEmpty)
            {
                output.Add(new CopyNode(when, own.ToSequence()));
                own = new NodeBuilder();
            }
        }
    }

    /// <summary>分岐の選び方ごとの構成を求める。上限を超えた場合は 1 つだけにする。</summary>
    private List<Presence> DivideBy(ChoiceNode choice, Presence at)
    {
        List<Presence> divided = [];
        Presence rest = at;

        foreach (ChoiceBranch branch in choice.Branches)
        {
            Presence when = _space.And(at, branch.When);

            if (when.Kind != PresenceKind.Never)
            {
                divided.Add(when);
            }

            rest = _space.And(rest, branch.When.Not());
        }

        if (rest.Kind != PresenceKind.Never)
        {
            divided.Add(rest);
        }

        _remainingCopies -= divided.Count - 1;

        if (_remainingCopies < 0 || _remainingTokens < 0)
        {
            // 上限を超えた結果は使用しない。シンボルを固定して処理し直す。
            _exceedsLimit = true;
            return [divided[0]];
        }

        return divided;
    }

    /// <summary>構成の範囲で通らない分岐を除き、必ず通る分岐を中身に置き換える。</summary>
    private Item[] Filter(ReadOnlySpan<Item> items, Presence at)
    {
        List<Item> filtered = new(items.Length);

        foreach (Item item in items)
        {
            if (item.Choice is not { } choice)
            {
                filtered.Add(item);
                continue;
            }

            List<ChoiceBranch> branches = [];

            foreach (ChoiceBranch branch in choice.Branches)
            {
                Presence when = _space.And(at, branch.When);

                if (when.Kind == PresenceKind.Never)
                {
                    continue;
                }

                if (_space.Implies(at, branch.When))
                {
                    filtered.AddRange(Filter(Flatten(branch.Body), at));
                    branches.Clear();
                    break;
                }

                branches.Add(branch with { Body = ToSequence(Filter(Flatten(branch.Body), when)) });
            }

            if (branches.Count > 0)
            {
                filtered.Add(new Item(null, new ChoiceNode([.. branches], choice.IsExpansion)));
            }
        }

        return [.. filtered];
    }

    private static NodeSequence ToSequence(Item[] items)
    {
        NodeBuilder builder = new();

        foreach (Item item in items)
        {
            Add(builder, item);
        }

        return builder.ToSequence();
    }

    private static void Add(NodeBuilder builder, Item item)
    {
        if (item.Token is { } token)
        {
            builder.Add(token);
        }
        else
        {
            builder.Add(item.Node!);
        }
    }

    /// <summary>複製せずに整えられる単位なら、ブロックの中身を整えて出力する。</summary>
    /// <param name="unit">単位。</param>
    /// <param name="at">単位を通る構成。</param>
    /// <param name="output">出力先。複製が必要な場合の中身は使用できない。</param>
    /// <returns>複製が必要な場合は、構成を分ける分岐。</returns>
    private ChoiceNode? TryKeepWhole(ReadOnlySpan<Item> unit, Presence at, NodeBuilder output)
    {
        UnitScanState state = default;

        for (int i = 0; i < unit.Length; i++)
        {
            if (unit[i].Choice is { } choice)
            {
                if (!IsElementChoice(choice, state))
                {
                    return choice;
                }

                Add(output, unit[i]);
                continue;
            }

            Add(output, unit[i]);

            if (unit[i].Token is not { } token)
            {
                continue;
            }

            bool opensBlock = token.Kind == ShaderSyntaxKind.OpenBraceToken && state.Brace == 0;
            state = state.Read(token);

            if (!opensBlock || state.IsValueBrace)
            {
                continue;
            }

            int close = FindBlockEnd(unit, i + 1, at, out ChoiceNode? dividing);

            if (dividing is not null)
            {
                return dividing;
            }

            if (Normalize(unit[(i + 1)..close], at, output, mustClose: true) is { } open)
            {
                return open;
            }

            // 閉じ括弧は、次の繰り返しで読む。
            i = close - 1;
        }

        return null;
    }

    /// <summary>ブロックの閉じ括弧の位置を求める。</summary>
    /// <param name="unit">単位。</param>
    /// <param name="start">ブロックの中身の始まり。</param>
    /// <param name="at">単位を通る構成。</param>
    /// <param name="dividing">構成によって閉じ括弧の位置が変わる場合の、位置を分ける分岐。</param>
    /// <returns>閉じ括弧の位置。閉じていなければ単位の終わり。</returns>
    private int FindBlockEnd(ReadOnlySpan<Item> unit, int start, Presence at, out ChoiceNode? dividing)
    {
        List<Lane> lanes = [new(Presence.Always, default)];
        dividing = null;

        for (int i = start; i < unit.Length; i++)
        {
            if (unit[i].Token is { Kind: ShaderSyntaxKind.CloseBraceToken } && lanes.TrueForAll(l => l.State.Brace == 0))
            {
                dividing = null;
                return i;
            }

            List<Lane> before = [.. lanes];
            lanes = Read(lanes, unit[i], at);

            if (unit[i].Choice is { } choice)
            {
                // 外側のブロックを閉じる分岐か、波括弧の深さが構成で変わる分岐。後で同じ深さに戻っても、その間に閉じ括弧があれば分ける。
                if (lanes.Exists(l => l.State.Brace < 0) || ClosesBlock(choice, before))
                {
                    dividing = choice;
                    return unit.Length;
                }

                dividing = lanes.Select(l => l.State.Brace).Distinct().Skip(1).Any() ? dividing ?? choice : null;
            }
            else if (dividing is not null && lanes.Exists(l => l.State.Brace < 0))
            {
                return unit.Length;
            }
        }

        return unit.Length;
    }

    /// <summary>分岐の途中で、囲むブロックを閉じるかを判定する。</summary>
    private bool ClosesBlock(ChoiceNode choice, List<Lane> lanes)
    {
        int depth = lanes.Min(l => l.State.Brace);
        return choice.Branches.Any(b => Lowest(b.Body) is int lowest && depth + lowest < 0);

        int Lowest(NodeSequence body)
        {
            int current = 0;
            int lowest = 0;

            foreach (Item item in Flatten(body))
            {
                current += item.Token?.Kind switch
                {
                    ShaderSyntaxKind.OpenBraceToken => 1,
                    ShaderSyntaxKind.CloseBraceToken => -1,
                    _ => 0,
                };

                int inner = item.Choice is { } nested ? nested.Branches.Min(b => Lowest(b.Body)) : 0;
                lowest = Math.Min(lowest, current + inner);
            }

            return lowest;
        }
    }

    /// <summary>初期化子の要素だけを書き分けた分岐かを判定する。要素は構成ごとに数えるので、そのまま並べられる。</summary>
    private bool IsElementChoice(ChoiceNode choice, UnitScanState state)
    {
        if (state is not { Brace: > 0, IsValueBrace: true, Paren: 0, Bracket: 0 })
        {
            return false;
        }

        ShaderSyntaxToken[][] branches = [.. choice.Branches.Select(b => Flatten(b.Body)).Where(b => b.Length > 0).Select(b => b.Any(i => i.Token is null) ? [] : b.Select(i => i.Token!).ToArray())];

        return branches.All(b => b.Length > 0 && IsBalanced(b))
               && (branches.All(b => b[^1].Kind == ShaderSyntaxKind.CommaToken) || branches.All(b => b[0].Kind == ShaderSyntaxKind.CommaToken));
    }

    private static bool IsBalanced(ShaderSyntaxToken[] tokens)
    {
        UnitScanState state = default;

        foreach (ShaderSyntaxToken token in tokens)
        {
            if (token.Kind == ShaderSyntaxKind.SemicolonToken)
            {
                return false;
            }

            state = state.Read(token);

            if (state.Brace < 0 || state.Paren < 0 || state.Bracket < 0)
            {
                return false;
            }
        }

        return state is { Brace: 0, Paren: 0, Bracket: 0 };
    }
}
