using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Semantics.Conditional;

/// <summary>
/// 条件付きで残された範囲 1 つ分。
/// </summary>
/// <param name="Location">その範囲。</param>
/// <param name="Condition">その範囲が存在する条件。</param>
/// <param name="Root">その範囲を並べた展開の、木の根。</param>
/// <remarks>
/// 展開が両方の分岐を 1 つの木に並べた場合、条件はノードではなく範囲で分かる。
/// </remarks>
internal readonly record struct ConditionalRegion(Location Location, SymbolCondition Condition, SyntaxNode Root);

/// <summary>
/// 定義ごとに複製した文 (条件の巻き上げ) のトークン 1 つ分の条件。
/// </summary>
/// <param name="Copy">その複製の先頭のトークン。どの複製のものかを見分ける。</param>
/// <param name="Condition">その複製が存在する条件。</param>
internal readonly record struct HoistedToken(ShaderSyntaxToken Copy, SymbolCondition Condition);

/// <summary>
/// 同じ木に 2 度以上取り込んだファイルの中の、条件付きで残された範囲 1 つ分。
/// </summary>
/// <param name="Start">その木のトークン列での、範囲の先頭の番号。</param>
/// <param name="End">範囲の末尾の次の番号。</param>
/// <param name="Condition">その範囲が存在する条件。</param>
internal readonly record struct TokenRegion(int Start, int End, SymbolCondition Condition);

/// <summary>
/// 1 本の木の、トークンの番号で引く範囲 (<see cref="TokenRegion"/>)。
/// </summary>
/// <param name="Positions">
/// 先頭か末尾のトークンが 2 度以上取り込んだファイルのものであるノードの、先頭と末尾のトークンの、木のトークン列での番号。
/// </param>
/// <param name="Regions">範囲。</param>
/// <remarks>
/// <para>
/// <b>同じファイルを 2 度取り込んだ木では、範囲を位置で引けない。</b>
/// 2 つの取り込みの範囲が同じ位置に重なり、どちらの取り込みのノードにも両方の条件が掛かる。
/// HDRP の Lit.shader の DepthOnly パスは、<c>#ifdef WRITE_NORMAL_BUFFER</c> で LitSharePass.hlsl を、
/// <c>#else</c> で LitDepthPass.hlsl を取り込み、どちらもインクルードガードの無い VaryingMesh.hlsl を取り込む。
/// 両方の分岐を並べると、構造体 <c>AttributesMesh</c> が 1 本の木に 2 つ現れ、
/// メンバーに <c>WRITE_NORMAL_BUFFER</c> と <c>!WRITE_NORMAL_BUFFER</c> の両方が掛かって「決して成り立たない」になった。
/// そのメンバーの参照を、存在しない構成があると報告していた (CF0313)。
/// </para>
/// <para>
/// トークンのインスタンスでは引けない。字句解析の結果を使うので、2 つの取り込みのトークンは同じインスタンスである。
/// ノードの位置は、木をトークン列の順にたどって求める (<c>ConditionMapBuilder.FindPositions</c>)。
/// </para>
/// </remarks>
internal sealed record TokenRegions(Dictionary<ShaderSyntaxNode, (int Start, int End)> Positions, List<TokenRegion> Regions)
{
    /// <summary>ノードを含む範囲の条件を掛け合わせる。</summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>条件。含む範囲が無ければ「常に」。</returns>
    /// <remarks>
    /// 先頭と末尾のトークンがどちらも範囲の中にあれば、ノードはその範囲の中にある。
    /// </remarks>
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

/// <summary>
/// 構文木のノードが、どのシンボルの組み合わせのもとで存在するか。
/// </summary>
/// <remarks>
/// <para>
/// <b>ルールはこれを見て「その指摘がどの構成の話か」を判断する。</b>
/// 構成によって成り立ったり成り立たなかったりする指摘をそのまま出すと、
/// 利用者は自分の構成では再現しない指摘を追うことになる。
/// </para>
/// <para>
/// <b>条件を持たないノードは無条件である。</b>
/// 木のほとんどがそれなので、表には条件が付くものだけを入れる。
/// </para>
/// </remarks>
public sealed class ConditionMap
{
    /// <summary>すべてのノードが無条件で、突き合わせも済んでいる索引。</summary>
    /// <remarks>シンボルバリアントが無い場合に使う。条件を引くと必ず「常に」を返す。</remarks>
    public static ConditionMap Empty { get; } = new([], [], [], [], SymbolConstraints.Empty, [], [], []);

    private readonly Dictionary<ShaderSyntaxNode, SymbolCondition> _conditions;
    private readonly ImmutableArray<ConditionalRegion> _regions;
    private readonly Dictionary<SyntaxNode, ImmutableArray<ConditionalRegion>> _regionsByRoot;

    /// <summary>
    /// 木ごと・ファイルごとの範囲。ノードと同じファイルの範囲だけを見れば足りる (<see cref="IsInside"/> はファイルが違えば成り立たない)。
    /// </summary>
    /// <remarks>
    /// Unreal の頂点ファクトリを 1 本の木に並べると、木の範囲が数百になる。ノードごとにすべてを見ると、条件を引く時間がルールの時間の 1 割を超えた。
    /// </remarks>
    private readonly Dictionary<SyntaxNode, Dictionary<SourceText, ImmutableArray<ConditionalRegion>>> _regionsByRootAndSource;

    /// <summary>木の根が分からないノードのための、ファイルごとのすべての範囲。</summary>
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

    /// <summary>
    /// 1 本の木として見せるときに、そのノードの子として足すノード。
    /// </summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>足すノードとその条件。無ければ空。</returns>
    /// <remarks>
    /// <para>
    /// <b>既定の構成の木を歩くだけでは見えないノードがある。</b>
    /// <c>#ifdef</c> がマクロの定義を切り替えていると、
    /// 使う側の 1 行は既定の構成では空文に、バリアントでは呼び出し式になる。
    /// 呼び出し式はバリアントの木にしか無い。
    /// </para>
    /// <para>
    /// 既定の子と合わせて位置の順に並べれば、
    /// 両方の分岐が 1 本の木として読める。
    /// </para>
    /// </remarks>
    public IReadOnlyList<ConditionalNode> GetInsertedChildren(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return _inserted.TryGetValue(node, out List<ConditionalNode>? found) ? found : [];
    }

    /// <summary>1 本の木として見せるときに足すノードが 1 つでもあるか。</summary>
    public bool HasInsertedChildren => _inserted.Count > 0;

    /// <summary>
    /// 突き合わせられなかった箇所。
    /// </summary>
    /// <remarks>
    /// <c>#if</c> が構文の単位をまたいでいると、対応が取れずここに残る。
    /// この箇所については条件が分かっていない。
    /// </remarks>
    public ImmutableArray<Location> UnmergedLocations { get; }

    /// <summary>すべて突き合わせられたかどうか。</summary>
    public bool IsComplete => UnmergedLocations.IsEmpty;

    /// <summary>
    /// ノードが存在する条件を返す。
    /// </summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>存在する条件。条件が付いていなければ「常に」。</returns>
    /// <remarks>
    /// <para>
    /// <b>親を辿って集める。</b>
    /// 条件は、片方の構成にしか無い部分木の<b>根</b>にだけ記録してある。
    /// その中身はまるごと同じ条件のもとにあるので、
    /// 子孫にも書くと同じことを繰り返すだけになる。
    /// シンボルが <c>#include</c> を切り替えている場合、
    /// 1 つの部分木が 1 万を超えるノードを持つため、これは量の問題になる。
    /// </para>
    /// <para>
    /// 入れ子の条件は論理積で重なる。
    /// <c>#ifdef A</c> の中の <c>#ifdef B</c> は、両方が成り立つときだけ存在する。
    /// </para>
    /// <para>
    /// 同時には定義されないシンボルを両方求める項は落とす (<see cref="IsPossible"/>)。
    /// </para>
    /// </remarks>
    public SymbolCondition GetCondition(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        // 覚えない。すべてのノードの条件を引くのは、バリアントと重なる報告を除く判定 (ShaderCompilation.CoveredNodes) で、
        // 解析ごとに 1 回だけ行う。ノードごとに同時に書き込める表へ覚えると、並列に走るルールが表のロックを待ち、
        // HDRP の AxF.shader でルールの時間が 1 割ほど伸びた。
        return ComputeCondition(node);
    }

    /// <summary>ノードが存在する条件を求める (<see cref="GetCondition"/>)。</summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>存在する条件。</returns>
    private SymbolCondition ComputeCondition(ShaderSyntaxNode node)
    {
        // 突き合わせられなかった箇所では、条件が分かっていない。
        // 「常に」を返すと、分からないものを分かったことにしてしまう。
        if (IsInUnmergedRegion(node))
        {
            return SymbolCondition.Unknown;
        }

        SymbolCondition condition = SymbolCondition.Always;

        // バリアントとの突き合わせから出た条件。親を辿って集める。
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

        // 展開が両方の分岐を並べた範囲から出た条件。
        // バリアントが作られていないので、こちらにしか条件が無い。
        // ノードと同じコードブロック (Pass) の展開が並べた範囲だけを見る。共通のヘッダは Pass の間で同じ位置にあるが、
        // あるキーワードを宣言していない Pass には、その分岐の条件は無い (その Pass では常に既定の分岐を読む)。
        // 範囲の位置だけで引くと、キーワードを持つ Pass で付いた条件が持たない Pass の木にも付き、
        // 「そのキーワードのとき宣言が無い」(CF0310) や「値を返さない経路がある」(CF0501) と誤って報告していた。
        // 同じコードブロックでも、ほかの木 (既定の木とバリアントの木) の範囲は見ない (FindRegions)。
        foreach (ConditionalRegion region in FindRegions(node))
        {
            if (IsInside(node, region.Location))
            {
                condition = condition.And(region.Condition);
            }
        }

        // 同じ木に 2 度以上取り込んだファイルの範囲は、トークンの番号で引く (TokenRegions)。
        if (_tokenRegions.Count > 0 && _tokenRegions.TryGetValue(RootOf(node), out TokenRegions? own))
        {
            condition = condition.And(own.ConditionOf(node));
        }

        // 定義ごとに複製した文から出た条件。複製はどれも同じ位置にあるので、トークンで引く。
        if (GetHoistedCondition(node) is { } hoisted)
        {
            condition = condition.And(hoisted);
        }

        return _constraints.Apply(condition);
    }

    /// <summary>ノードがある木の展開が並べた範囲を返す。</summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>その木の範囲。木の根が分からなければ、すべての範囲。</returns>
    /// <remarks>
    /// <para>
    /// <b>範囲は、それを並べた木のノードにだけ当てる。</b>
    /// バリアントの木の範囲には、その木を解析した構成が掛けてある (<c>ConditionMapBuilder.CollectEmittedRegions</c>)。
    /// 範囲の区切り方は木によって違う。入れ子の <c>#if</c> はバリアントで有効にしたキーワードでは区切らず、
    /// 並べた分岐の中で定義ごとに複製した文はそれぞれの木で区切る。
    /// 位置で引いてほかの木にも当てると、バリアントにしか無い範囲から、その構成が既定の木のノードに付いた。
    /// HDRP の Lit.shader では、<c>!PROBE_VOLUMES_L1 &amp;&amp; !PROBE_VOLUMES_L2</c> を解析した木の範囲が、
    /// <c>PROBE_VOLUMES_L1 || PROBE_VOLUMES_L2</c> の中にある構造体 <c>APVSample</c> のメンバーに掛かり、
    /// メンバーがどの構成にも存在しないことになって、参照を CF0313 と報告していた。
    /// </para>
    /// </remarks>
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

    /// <summary>範囲をファイルごとに分ける。</summary>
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

    /// <summary>ノードのある木の根を返す。</summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>木の根。</returns>
    private static SyntaxNode RootOf(SyntaxNode node)
    {
        SyntaxNode root = node;

        while (root.Parent is { } parent)
        {
            root = parent;
        }

        return root;
    }

    /// <summary>
    /// ノードが定義ごとに複製した文・関数の中にあれば、その複製の条件を返す。
    /// </summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>複製の条件。複製の中に存在しない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 複製はどれも同じ位置にあるので、位置だけで報告をまとめると、どの複製の誤りかが読めなくなる。
    /// ルールは、この条件があるノードの報告に構成の条件を添える。
    /// </remarks>
    internal SymbolCondition? GetCopyCondition(ShaderSyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return GetHoistedCondition(node);
    }

    /// <summary>
    /// ノードが定義ごとに複製した文の中にあれば、その複製の条件を返す。
    /// </summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>複製の条件。複製の中に無ければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <b>先頭と末尾のトークンが同じ複製のものであるときだけ、その中にある。</b>
    /// 複製を含むブロックは、先頭も末尾も複製の外にある。
    /// 末尾のトークンはノードが覚えている (<see cref="ShaderSyntaxNode.LastToken"/>)。
    /// </remarks>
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

    /// <summary>
    /// その条件が成り立つ構成があるかを判定する。
    /// </summary>
    /// <param name="condition">対象の条件。</param>
    /// <returns>あれば <see langword="true"/>。<see cref="SymbolCondition.Unknown"/> もあるものとする。</returns>
    /// <remarks>
    /// <para>
    /// <b>条件を掛け合わせて「成り立つか」を見るときは、<c>IsNever</c> ではなくこちらを使う。</b>
    /// 条件の代数は、同じ <c>#pragma</c> 行のシンボルが同時に有効にならないことを知らない。
    /// <c>#pragma multi_compile _ _X _Y</c> の <c>_X</c> にある宣言と <c>_Y</c> にある宣言は、
    /// 掛け合わせても <c>IsNever</c> にならないが、同時には存在しない。
    /// </para>
    /// <para>
    /// 排他とするのは、そのシンボルを宣言しているどのブロックでも同じ行に並んでいる組だけである
    /// (<see cref="ConditionMapBuilder"/>)。
    /// </para>
    /// </remarks>
    public bool IsPossible(SymbolCondition condition) => _constraints.IsPossible(condition);

    /// <summary>決して成り立たない項を落とし、宣言の制約から決まる部分を省いた条件を返す。</summary>
    /// <param name="condition">対象の条件。</param>
    /// <returns>実在する構成について同じ意味になる、短い条件。</returns>
    /// <remarks>
    /// <para>
    /// 利用者に条件を示すときに使う。<c>!_X || !_Y</c> のうち実在しない構成の項を示しても、読み手を迷わせるだけである。
    /// </para>
    /// <para>
    /// <c>#pragma multi_compile _A _B</c> のもとでの <c>!_B</c> は <c>_A</c> と書く (<see cref="SymbolConstraints.Reduce"/>)。
    /// </para>
    /// </remarks>
    public SymbolCondition Simplify(SymbolCondition condition) => _constraints.Reduce(condition);

    /// <summary>ノードが範囲の中に収まっているかを判定する。</summary>
    /// <param name="node">対象のノード。</param>
    /// <param name="location">比べる範囲。</param>
    /// <returns>収まっていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <b>重なりで判定してはならない。</b>
    /// 関数の途中に <c>#ifdef</c> があると、関数の宣言そのものが範囲と重なる。
    /// 重なりを条件と見なすと、条件付きなのは中の数行だけなのに
    /// 関数全体が「そのシンボルのときだけ存在する」ことになってしまう。
    /// </remarks>
    private static bool IsInside(ShaderSyntaxNode node, Location location)
    {
        if (node.Source is not { } source || !ReferenceEquals(source, location.Source))
        {
            return false;
        }

        TextSpan span = node.Span;

        return location.Span.Start <= span.Start && span.End <= location.Span.End;
    }

    /// <summary>
    /// ノードがどの構成でも存在するかどうかを判定する。
    /// </summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>どの構成でも存在すれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <b>ルールが既定で使うのはこちらである。</b>
    /// どの構成でも成り立つことだけを指摘すれば、
    /// 利用者は「自分の構成では起きない指摘」を追わずに済む。
    /// </remarks>
    public bool IsAlwaysPresent(ShaderSyntaxNode node) => GetCondition(node).IsAlways;

    /// <summary>
    /// ノードが、突き合わせられなかった範囲に入っているかを判定する。
    /// </summary>
    /// <param name="node">対象のノード。</param>
    /// <returns>入っていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>ここで、何も伝えずに「常に」を返してはならない。</b>
    /// 条件を追えなかった箇所を無条件と見なすと、
    /// 「どの構成でも成り立つ」を根拠にした指摘が、
    /// 実際には成り立たない構成について出ることになる。
    /// これは条件を導入する前より悪い。
    /// </para>
    /// <para>
    /// <see cref="SymbolCondition.Unknown"/> を返せば、
    /// <see cref="IsAlwaysPresent"/> が <see langword="false"/> になり、
    /// 保守的なルールは自動的に報告しない。
    /// ルール側が確認を忘れても壊れないようにするための作りである。
    /// </para>
    /// <para>
    /// 実測では 545 組のうち 2 組でしか起きない。
    /// 普段はこの並びが空なので、判定は費用にならない。
    /// </para>
    /// </remarks>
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

    /// <summary>条件が付いているノードを列挙する。</summary>
    /// <returns>ノードとその条件。</returns>
    /// <remarks>「このシンボルでだけ存在するもの」を一覧するのに使う。</remarks>
    public IEnumerable<ConditionalNode> EnumerateConditional()
        => _conditions.Select(p => new ConditionalNode(p.Key, p.Value));
}
