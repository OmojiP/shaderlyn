using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Semantics.Conditional;

// 両方の分岐を同じ木に展開した場合は、ソース範囲で出現条件を保持する。
internal readonly record struct ConditionalRegion(Location Location, SymbolCondition Condition, SyntaxNode Root);

// 複製の先頭トークンを、同じ位置にある別の複製との識別に使用する。
internal readonly record struct HoistedToken(ShaderSyntaxToken Copy, SymbolCondition Condition);

// 同じ木に複数回取り込んだファイルの条件付き範囲。Start と End はトークン列上の半開区間。
internal readonly record struct TokenRegion(int Start, int End, SymbolCondition Condition);

// 同じヘッダを複数回取り込むとソース位置とトークンインスタンスが重複するため、展開後のトークン番号で区別する。
internal sealed record TokenRegions(Dictionary<ShaderSyntaxNode, (int Start, int End)> Positions, List<TokenRegion> Regions)
{
    public SymbolCondition ConditionOf(ShaderSyntaxNode node)
    {
        SymbolCondition condition = SymbolCondition.Always;

        if (!Positions.TryGetValue(node, out (int Start, int End) position))
        {
            return condition;
        }

        foreach (TokenRegion region in Regions)
        {
            if (region.Start <= position.Start && position.End < region.End)
            {
                condition = condition.And(region.Condition);
            }
        }

        return condition;
    }
}

/// <summary>構文ノードの出現条件を管理する。</summary>
public sealed class ConditionMap
{
    /// <summary>すべてのノードを無条件とする、突き合わせ済みの索引。</summary>
    public static ConditionMap Empty { get; } = new([], [], [], [], SymbolConstraints.Empty, [], [], []);

    private readonly Dictionary<ShaderSyntaxNode, SymbolCondition> _conditions;
    private readonly ImmutableArray<ConditionalRegion> _regions;
    private readonly Dictionary<SyntaxNode, ImmutableArray<ConditionalRegion>> _regionsByRoot;

    // Unreal の頂点ファクトリでは、全範囲の走査がルール実行時間の 1 割を超えたため、木とファイルで索引を作る。
    private readonly Dictionary<SyntaxNode, Dictionary<SourceText, ImmutableArray<ConditionalRegion>>> _regionsByRootAndSource;

    // 所属する木を特定できないノードの参照先。
    private readonly Dictionary<SourceText, ImmutableArray<ConditionalRegion>> _regionsBySource;
    private readonly Dictionary<ShaderSyntaxNode, List<ConditionalNode>> _inserted;
    private readonly SymbolConstraints _constraints;
    private readonly Dictionary<ShaderSyntaxToken, HoistedToken> _hoisted;
    private readonly Dictionary<SyntaxNode, (int Start, string? Kernel)> _blockByRoot;
    private readonly Dictionary<SyntaxNode, TokenRegions> _tokenRegions;

    internal ConditionMap(
        Dictionary<ShaderSyntaxNode, SymbolCondition> conditions,
        ImmutableArray<Location> unmergedLocations,
        ImmutableArray<ConditionalRegion> regions,
        Dictionary<ShaderSyntaxNode, List<ConditionalNode>> inserted,
        SymbolConstraints constraints,
        Dictionary<ShaderSyntaxToken, HoistedToken> hoisted,
        Dictionary<SyntaxNode, (int Start, string? Kernel)> blockByRoot,
        Dictionary<SyntaxNode, TokenRegions> tokenRegions)
    {
        _blockByRoot = blockByRoot;
        _tokenRegions = tokenRegions;
        _constraints = constraints;
        _conditions = conditions;
        _regions = regions;
        _regionsByRoot = regions
            .GroupBy(r => r.Root)
            .ToDictionary(g => g.Key, g => g.ToImmutableArray());
        _regionsByRootAndSource = _regionsByRoot.ToDictionary(
            p => p.Key,
            p => BySource(p.Value));
        _regionsBySource = BySource(regions);
        _inserted = inserted;
        _hoisted = hoisted;
        UnmergedLocations = unmergedLocations;
    }

    /// <summary>既定の木に追加する、バリアント固有の子ノードと出現条件を返す。</summary>
    /// <returns>追加する子が存在しない場合は空。</returns>
    public IReadOnlyList<ConditionalNode> GetInsertedChildren(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return _inserted.TryGetValue(node, out List<ConditionalNode>? found) ? found : [];
    }

    /// <summary>既定の木に追加する子ノードが存在するか。</summary>
    public bool HasInsertedChildren => _inserted.Count > 0;

    /// <summary>構文の境界をまたぐ分岐などで、突き合わせができず出現条件を特定できなかった範囲。</summary>
    public ImmutableArray<Location> UnmergedLocations { get; }

    /// <summary>すべて突き合わせられたかどうか。</summary>
    public bool IsComplete => UnmergedLocations.IsEmpty;

    /// <summary>ノードの出現条件を返す。</summary>
    /// <returns>
    /// 無条件の場合は <see cref="SymbolCondition.Always"/>、突き合わせができなかった範囲では <see cref="SymbolCondition.Unknown"/>。
    /// </returns>
    public SymbolCondition GetCondition(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        // 全ノードの照会は解析ごとに一度。並行キャッシュのロック待ちで HDRP の AxF.shader のルール実行時間が約 1 割増えた。
        return ComputeCondition(node);
    }

    private SymbolCondition ComputeCondition(ShaderSyntaxNode node)
    {
        // 突き合わせができなかった範囲を無条件と扱うと、全構成で成立するものとして誤報告する。
        if (IsInUnmergedRegion(node))
        {
            return SymbolCondition.Unknown;
        }

        SymbolCondition condition = SymbolCondition.Always;

        // バリアントとの差分の条件は部分木の根だけに記録し、子孫への重複登録を省く。
        if (_conditions.Count > 0)
        {
            for (SyntaxNode? current = node; current is not null; current = current.Parent)
            {
                if (current is ShaderSyntaxNode hlsl
                    && _conditions.TryGetValue(hlsl, out SymbolCondition found))
                {
                    condition = condition.And(found);
                }
            }
        }

        foreach (ConditionalRegion region in FindRegions(node))
        {
            if (IsInside(node, region.Location))
            {
                condition = condition.And(region.Condition);
            }
        }

        if (_tokenRegions.Count > 0 && _tokenRegions.TryGetValue(RootOf(node), out TokenRegions? own))
        {
            condition = condition.And(own.ConditionOf(node));
        }

        // 巻き上げで複製した文はソース位置が同じなので、トークンで区別する。
        if (GetHoistedCondition(node) is { } hoisted)
        {
            condition = condition.And(hoisted);
        }

        return _constraints.Apply(condition);
    }

    // ヘッダの位置は Pass やバリアント間で重複する。別の木の条件を適用すると CF0310、CF0313、CF0501 の誤検出につながる。
    private ImmutableArray<ConditionalRegion> FindRegions(ShaderSyntaxNode node)
    {
        if (_regions.IsEmpty || node.Source is not { } source)
        {
            return [];
        }

        if (_regionsByRoot.Count == 0)
        {
            return InSource(_regionsBySource);
        }

        SyntaxNode root = RootOf(node);

        if (_regionsByRootAndSource.TryGetValue(root, out Dictionary<SourceText, ImmutableArray<ConditionalRegion>>? own))
        {
            return InSource(own);
        }

        return _blockByRoot.ContainsKey(root) ? [] : InSource(_regionsBySource);

        ImmutableArray<ConditionalRegion> InSource(Dictionary<SourceText, ImmutableArray<ConditionalRegion>> bySource)
            => bySource.TryGetValue(source, out ImmutableArray<ConditionalRegion> found) ? found : [];
    }

    private static Dictionary<SourceText, ImmutableArray<ConditionalRegion>> BySource(IEnumerable<ConditionalRegion> regions)
    {
        Dictionary<SourceText, ImmutableArray<ConditionalRegion>.Builder> builders = new(ReferenceEqualityComparer.Instance);

        foreach (ConditionalRegion region in regions)
        {
            if (!builders.TryGetValue(region.Location.Source, out ImmutableArray<ConditionalRegion>.Builder? builder))
            {
                builder = ImmutableArray.CreateBuilder<ConditionalRegion>();
                builders[region.Location.Source] = builder;
            }

            builder.Add(region);
        }

        Dictionary<SourceText, ImmutableArray<ConditionalRegion>> result = new(ReferenceEqualityComparer.Instance);

        foreach ((SourceText source, ImmutableArray<ConditionalRegion>.Builder builder) in builders)
        {
            result[source] = builder.ToImmutable();
        }

        return result;
    }

    private static SyntaxNode RootOf(SyntaxNode node)
    {
        SyntaxNode root = node;

        while (root.Parent is { } parent)
        {
            root = parent;
        }

        return root;
    }

    // 両端のトークンが同じ複製に属する場合だけ、その複製の条件を適用する。
    private SymbolCondition? GetHoistedCondition(ShaderSyntaxNode node)
    {
        if (_hoisted.Count == 0
            || node.FirstToken is not { } first
            || !_hoisted.TryGetValue(first, out HoistedToken entry))
        {
            return null;
        }

        ShaderSyntaxToken? last = node.LastToken;

        return last is not null
               && _hoisted.TryGetValue(last, out HoistedToken end)
               && ReferenceEquals(entry.Copy, end.Copy)
            ? entry.Condition
            : null;
    }

    /// <summary>キーワードの宣言制約を考慮して、条件が成立する構成が存在するかを判定する。</summary>
    /// <remarks>
    /// 同じ <c>#pragma</c> 行に並ぶシンボルの組は、両方を宣言するすべてのブロックで同じ行にある場合に排他とする。
    /// <see cref="SymbolCondition.Unknown"/> は成立しうるものとして扱う。
    /// </remarks>
    public bool IsPossible(SymbolCondition condition) => _constraints.IsPossible(condition);

    /// <summary>成立しない項と、キーワードの宣言制約から決まる部分を条件から除く。</summary>
    public SymbolCondition Simplify(SymbolCondition condition) => _constraints.Reduce(condition);

    // 部分的な重なりを許すと、関数内の分岐の条件が関数全体に適用される。
    private static bool IsInside(ShaderSyntaxNode node, Location location)
    {
        if (node.Source is not { } source || !ReferenceEquals(source, location.Source))
        {
            return false;
        }

        TextSpan span = node.Span;

        return location.Span.Start <= span.Start && span.End <= location.Span.End;
    }

    /// <summary>ノードがすべての構成に存在することが確定しているかを判定する。</summary>
    public bool IsAlwaysPresent(ShaderSyntaxNode node) => GetCondition(node).IsAlways;

    private bool IsInUnmergedRegion(ShaderSyntaxNode node)
    {
        if (UnmergedLocations.IsEmpty || node.Source is not { } source)
        {
            return false;
        }

        TextSpan span = node.Span;

        foreach (Location unmerged in UnmergedLocations)
        {
            if (ReferenceEquals(unmerged.Source, source)
                && span.Start < unmerged.Span.End
                && unmerged.Span.Start < span.End)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>索引に記録されたノードと出現条件を列挙する。</summary>
    public IEnumerable<ConditionalNode> EnumerateConditional()
        => _conditions.Select(p => new ConditionalNode(p.Key, p.Value));
}
