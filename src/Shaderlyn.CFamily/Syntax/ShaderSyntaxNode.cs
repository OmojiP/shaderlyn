using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Syntax;

/// <summary>HLSL 構文木の子要素。ノードとトークンのどちらかを表す。</summary>
public readonly struct ShaderNodeOrToken
{
    private ShaderNodeOrToken(ShaderSyntaxNode? node, ShaderSyntaxToken? token)
    {
        Node = node;
        Token = token;
    }

    /// <summary>ノードの場合はその参照。</summary>
    public ShaderSyntaxNode? Node { get; }

    /// <summary>トークンの場合はその参照。</summary>
    public ShaderSyntaxToken? Token { get; }

    /// <summary>ノードを表しているかどうか。</summary>
    public bool IsNode => Node is not null;

    /// <summary>トークンを表しているかどうか。</summary>
    public bool IsToken => Token is not null;

    /// <summary>トークンをこの型へ変換する。</summary>
    /// <param name="token">変換元のトークン。</param>
    public static implicit operator ShaderNodeOrToken(ShaderSyntaxToken token) => new(null, token);

    /// <summary>ノードをこの型へ変換する。</summary>
    /// <param name="node">変換元のノード。</param>
    public static implicit operator ShaderNodeOrToken(ShaderSyntaxNode node) => new(node, null);

    /// <summary>内容を表す文字列を返す。</summary>
    /// <returns>デバッグ用の文字列表現。</returns>
    public override string ToString() => Node?.GetType().Name ?? Token?.ToString() ?? "<空>";
}

/// <summary>HLSL の構文ノードに共通する基底クラス。</summary>
/// <remarks>
/// <para>
/// ShaderLab の構文木と違い、完全忠実性は成り立たない。
/// この木はプリプロセス後のトークン列から組み立てられるため、
/// マクロは展開済みで、条件分岐の非活性領域は存在せず、
/// include されたファイルのトークンが混ざっている。
/// 元のテキストを復元することは原理的にできない。
/// </para>
/// <para>
/// その帰結として、1 つのノードに含まれるトークンが
/// 複数のファイル由来である場合がある。
/// <see cref="Span"/> は同一ファイル内でのみ意味を持つため、
/// 診断の位置には <see cref="GetLocation"/> を使うこと。
/// </para>
/// </remarks>
public abstract class ShaderSyntaxNode : SyntaxNode
{
    /// <summary>木のすべてのトークンを出現順に並べた配列。子孫のトークンは、その中の連続した範囲になる。並べていない木では <see langword="null"/>。</summary>
    private ShaderSyntaxToken[]? _orderedTokens;

    private int _tokenStart;
    private int _tokenEnd;
    private TextSpan? _span;
    private ShaderSyntaxToken? _firstToken;
    private bool _firstTokenComputed;
    private ShaderSyntaxToken? _lastToken;
    private bool _lastTokenComputed;

    /// <inheritdoc/>
    public override TextSpan FullSpan => Span;

    /// <inheritdoc/>
    /// <remarks>
    /// 先頭のトークンから、同じファイルに属する最後のトークンまでを範囲とする。途中で別のファイル由来のトークンが現れた場合、そこで範囲を打ち切る。
    /// 異なるファイルのオフセットを混ぜた範囲は無意味であり、診断の位置として使うと存在しない場所を指してしまうためである。
    /// </remarks>
    public override TextSpan Span => _span ??= ComputeSpan();

    /// <summary>このノードの子要素を、トークン列に現れる順に列挙する。</summary>
    /// <returns>子のノードとトークンの列。</returns>
    public abstract IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens();

    /// <inheritdoc/>
    public override IEnumerable<SyntaxNode> ChildNodes()
    {
        foreach (ShaderNodeOrToken child in ChildNodesAndTokens())
        {
            if (child.Node is not null)
            {
                yield return child.Node;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// 親の設定と同時に、ノードとトークンを出現順の配列に並べる。
    /// ルールは同じ木を何度もたどるため、子の列挙を 1 度だけにして、たどるたびの確保をなくす。
    /// </remarks>
    internal override void WireTree()
    {
        List<SyntaxNode> nodes = [];
        List<ShaderSyntaxToken> tokens = [];

        // 範囲の終わりは、ノードの子をすべて取り出した後に決まる。Closing は、終わりを決めるノードの位置 (子を取り出す前は -1)。
        List<int> ends = [];
        Stack<(ShaderNodeOrToken Item, int Closing)> pending = new();
        List<ShaderNodeOrToken> children = [];
        pending.Push((this, -1));

        while (pending.TryPop(out (ShaderNodeOrToken Item, int Closing) next))
        {
            if (next.Item.Token is { } token)
            {
                tokens.Add(token);
                continue;
            }

            if (next.Item.Node is not { } node)
            {
                continue;
            }

            if (next.Closing >= 0)
            {
                ends[next.Closing] = nodes.Count;
                node._tokenEnd = tokens.Count;
                continue;
            }

            node._tokenStart = tokens.Count;
            pending.Push((node, nodes.Count));
            nodes.Add(node);
            ends.Add(0);

            children.Clear();
            children.AddRange(node.ChildNodesAndTokens());

            for (int i = children.Count - 1; i >= 0; i--)
            {
                children[i].Node?.SetParent(node);
                pending.Push((children[i], -1));
            }
        }

        SyntaxNode[] orderedNodes = [.. nodes];
        ShaderSyntaxToken[] orderedTokens = [.. tokens];

        for (int i = 0; i < orderedNodes.Length; i++)
        {
            orderedNodes[i].SetOrderedRange(orderedNodes, i, ends[i]);
            ((ShaderSyntaxNode)orderedNodes[i])._orderedTokens = orderedTokens;
        }
    }

    /// <inheritdoc/>
    /// <remarks><see cref="ChildNodes"/> を挟まず、子とトークンの列挙を直に使う。</remarks>
    internal override void AddChildNodes(List<SyntaxNode> target)
    {
        ArgumentNullException.ThrowIfNull(target);

        foreach (ShaderNodeOrToken child in ChildNodesAndTokens())
        {
            if (child.Node is { } node)
            {
                target.Add(node);
            }
        }
    }

    /// <summary>このノードに含まれるすべてのトークンを、出現順に列挙する。</summary>
    /// <returns>トークンの列。</returns>
    /// <remarks>
    /// 組み立ての終わった木では、並べた配列の範囲を返す。
    /// 組み立ての途中では明示的なスタックで歩く。入れ子の列挙子で書くと、トークン 1 つごとに木の深さの分だけ列挙子をたどり、ノードごとに列挙子を確保する。
    /// </remarks>
    public IEnumerable<ShaderSyntaxToken> DescendantTokens()
    {
        if (_orderedTokens is { } ordered)
        {
            int end = _tokenEnd;

            for (int i = _tokenStart; i < end; i++)
            {
                yield return ordered[i];
            }

            yield break;
        }

        Stack<ShaderNodeOrToken> pending = new();
        List<ShaderNodeOrToken> buffer = [];
        Push(this);

        while (pending.Count > 0)
        {
            ShaderNodeOrToken current = pending.Pop();

            if (current.Token is { } token)
            {
                yield return token;
            }
            else if (current.Node is { } node)
            {
                Push(node);
            }
        }

        void Push(ShaderSyntaxNode node)
        {
            buffer.Clear();
            buffer.AddRange(node.ChildNodesAndTokens());

            for (int i = buffer.Count - 1; i >= 0; i--)
            {
                pending.Push(buffer[i]);
            }
        }
    }

    /// <summary>このノードの先頭のトークン。</summary>
    /// <remarks>診断の位置と、どのファイル由来かの判定に使う。子の分を使い回すので、木全体でもノード数に比例した走査で済む。</remarks>
    public ShaderSyntaxToken? FirstToken
    {
        get
        {
            if (!_firstTokenComputed)
            {
                _firstToken = FindFirstToken();
                _firstTokenComputed = true;
            }

            return _firstToken;
        }
    }

    /// <summary>このノードが属するソーステキスト。</summary>
    public SourceText? Source => FirstToken?.Source;

    /// <summary>このノードの位置を診断用の位置情報として返す。</summary>
    /// <returns>位置情報。トークンを 1 つも含まない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 診断を出すときは <see cref="Span"/> ではなくこれを使うこと。ノードがどのファイル由来かの情報を含んでおり、include されたファイルの中の記述にも正しい位置を与えられる。
    /// </remarks>
    public Location? GetLocation()
    {
        ShaderSyntaxToken? first = FirstToken;

        if (first is null)
        {
            return null;
        }

        // 利用者のファイルが書いたマクロから来たコードは、本体の位置を指す。
        // そこが利用者の直す場所であり、同じマクロを何度使っても 1 か所にまとまる
        // (ShaderSyntaxToken.MacroDefinitionSpan)。本体は呼び出しと別のファイルにあることがある。
        if (first.MacroDefinitionSpan is { } definition)
        {
            return Location.Create(first.MacroDefinitionSource ?? first.Source, definition);
        }

        // マクロの実引数として書かれたコードは、書かれた位置を指す (ShaderSyntaxToken.MacroArgumentSpan)。
        // 終わりも実引数なら、そこまでを含める。
        // 終わりの実引数が別のファイルに書かれていれば (取り込んだファイルの中で使ったマクロの実引数で終わる宣言)、つながない。
        // マクロを入れ子に使うと、実引数を書いた場所が呼び出し位置のファイルの外になることがある。そのときは呼び出し位置を指す。
        // 別のファイルの位置を混ぜると、ファイルの長さを超える範囲になる (Unreal の --inspect が落ちていた)。
        if (first.MacroArgumentSpan is { } argument && first.Source is { } source && argument.End <= source.Length)
        {
            ShaderSyntaxToken? last = LastToken;
            return Location.Create(
                source,
                last is { MacroArgumentSpan: { } end } && ReferenceEquals(last.Source, source) && end.End > argument.Start && end.End <= source.Length
                    ? TextSpan.FromBounds(argument.Start, end.End)
                    : argument);
        }

        return Location.Create(first.Source, Span);
    }

    /// <summary>このノードの最後のトークン。トークンを含まなければ <see langword="null"/>。</summary>
    /// <remarks>
    /// <see cref="FirstToken"/> と同じく、子の分を使い回す。
    /// 条件の索引は、条件を取得するたびにノードの最後のトークンを見る (定義ごとに複製した範囲か)。
    /// 子孫を毎回歩くと、関数の宣言のような大きなノードで条件を取得するたびに本体をすべて歩いていた。
    /// </remarks>
    internal ShaderSyntaxToken? LastToken
    {
        get
        {
            if (!_lastTokenComputed)
            {
                _lastToken = FindLastToken();
                _lastTokenComputed = true;
            }

            return _lastToken;
        }
    }

    /// <summary>直接の子から最後のトークンを探す。</summary>
    /// <returns>見つかったトークン。1 つも含まない場合は <see langword="null"/>。</returns>
    private ShaderSyntaxToken? FindLastToken()
    {
        ShaderSyntaxToken? last = null;

        foreach (ShaderNodeOrToken child in ChildNodesAndTokens())
        {
            if (child.Token is { } token)
            {
                last = token;
            }
            else if (child.Node?.LastToken is { } fromNode)
            {
                last = fromNode;
            }
        }

        return last;
    }

    /// <summary>直接の子から先頭のトークンを探す。</summary>
    /// <returns>見つかったトークン。1 つも含まない場合は <see langword="null"/>。</returns>
    /// <remarks>子ノードの先頭トークンは覚えてあるので、子を順に見れば足りる。部分木のトークンを毎回すべて歩く必要は無い。</remarks>
    private ShaderSyntaxToken? FindFirstToken()
    {
        foreach (ShaderNodeOrToken child in ChildNodesAndTokens())
        {
            if (child.Token is { } token)
            {
                return token;
            }

            if (child.Node?.FirstToken is { } fromNode)
            {
                return fromNode;
            }
        }

        return null;
    }

    /// <summary>先頭のトークンと、それと同じファイルに属する末尾のトークンから範囲を求める。</summary>
    /// <returns>算出された範囲。</returns>
    /// <remarks>
    /// <para>
    /// 直接の子だけを見る。
    /// 子ノードの範囲は同じ規則で求まっており、覚えてもある。
    /// 部分木のトークンを毎回すべて歩くと、木全体では
    /// ノード数 × 部分木の大きさに比例した走査になり、
    /// 深く入れ子になったヘッダでは解析時間の大半がここに消える。
    /// </para>
    /// <para>
    /// ファイルが変わったらそこで打ち切るのは、
    /// 別ファイルのオフセットを混ぜた範囲が存在しない場所を指すためである。
    /// 子ノードの範囲も同じ理由で既に打ち切られているので、
    /// 直接の子だけを見ても同じ結果になる。
    /// </para>
    /// </remarks>
    private TextSpan ComputeSpan()
    {
        SourceText? source = null;
        int start = -1;
        int end = -1;

        foreach (ShaderNodeOrToken child in ChildNodesAndTokens())
        {
            SourceText? childSource;
            TextSpan childSpan;

            if (child.Token is { } token)
            {
                childSource = token.Source;
                childSpan = token.Span;
            }
            else if (child.Node is { } node)
            {
                // トークンを 1 つも含まない子は範囲を持たない。飛ばす。
                if (node.FirstToken is not { } childFirst)
                {
                    continue;
                }

                childSource = childFirst.Source;
                childSpan = node.Span;
            }
            else
            {
                continue;
            }

            if (source is null)
            {
                source = childSource;
                start = childSpan.Start;
                end = childSpan.End;
                continue;
            }

            if (!ReferenceEquals(childSource, source))
            {
                break;
            }

            end = Math.Max(end, childSpan.End);
        }

        return source is null ? default : TextSpan.FromBounds(start, Math.Max(start, end));
    }
}
