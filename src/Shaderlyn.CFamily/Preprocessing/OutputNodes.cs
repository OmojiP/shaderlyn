using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>前処理の結果の一部。条件付きの部分を木の形で持つ。</summary>
internal abstract class OutputNode
{
    /// <summary>部分木のトークンの数。分岐はすべて数える。</summary>
    public abstract int TokenCount { get; }

    /// <summary>部分木に、分岐を持つ部分があるか。</summary>
    public abstract bool HasChoice { get; }
}

/// <summary>同じ条件で続くトークン。</summary>
/// <param name="tokens">トークン。</param>
internal sealed class TokenRun(ImmutableArray<ShaderSyntaxToken> tokens) : OutputNode
{
    /// <summary>トークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> Tokens { get; } = tokens;

    /// <inheritdoc/>
    public override int TokenCount => Tokens.Length;

    /// <inheritdoc/>
    public override bool HasChoice => false;
}

/// <summary>続けて並ぶ部分。</summary>
/// <param name="children">部分。</param>
internal sealed class NodeSequence(ImmutableArray<OutputNode> children) : OutputNode
{
    /// <summary>何も持たない並び。</summary>
    public static NodeSequence Empty { get; } = new([]);

    /// <summary>部分。</summary>
    public ImmutableArray<OutputNode> Children { get; } = children;

    /// <inheritdoc/>
    public override int TokenCount { get; } = children.Sum(c => c.TokenCount);

    /// <inheritdoc/>
    public override bool HasChoice { get; } = children.Any(c => c.HasChoice);
}

/// <summary>構成によって中身が変わる部分。</summary>
/// <param name="branches">分岐。構成は互いに重ならない。どの分岐にも当てはまらない構成では何も出力しない。</param>
/// <param name="isExpansion">1 つの位置のマクロを、定義ごとに展開したものか。</param>
internal sealed class ChoiceNode(ImmutableArray<ChoiceBranch> branches, bool isExpansion = false) : OutputNode
{
    /// <summary>1 つの位置のマクロを、定義ごとに展開したものか。どの分岐のトークンも同じ位置になるので、位置では条件を区別できない。</summary>
    public bool IsExpansion { get; } = isExpansion;

    /// <summary>分岐。</summary>
    public ImmutableArray<ChoiceBranch> Branches { get; } = branches;

    /// <inheritdoc/>
    public override int TokenCount { get; } = branches.Sum(b => b.Body.TokenCount);

    /// <inheritdoc/>
    public override bool HasChoice => true;
}

/// <summary><see cref="ChoiceNode"/> の分岐 1 つ。</summary>
/// <param name="When">分岐を通る構成。囲む分岐の条件は含まない。</param>
/// <param name="Body">中身。</param>
internal readonly record struct ChoiceBranch(Presence When, NodeSequence Body);

/// <summary>出力の位置とともに覚える指令 (<see cref="RecordedDirective"/>)。トークンは出力しない。</summary>
/// <param name="directive">指令名のトークン。</param>
/// <param name="arguments">指令の内容。</param>
internal sealed class DirectiveNode(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> arguments) : OutputNode
{
    /// <summary>指令名のトークン。</summary>
    public ShaderSyntaxToken Directive { get; } = directive;

    /// <summary>指令の内容。</summary>
    public ImmutableArray<ShaderSyntaxToken> Arguments { get; } = arguments;

    /// <inheritdoc/>
    public override int TokenCount => 0;

    /// <inheritdoc/>
    public override bool HasChoice => false;
}

/// <summary>1 つの単位 (文・宣言・関数) を、構成ごとに複製したもの 1 つ。</summary>
/// <param name="when">複製が当てはまる構成。囲む複製の条件も含む。</param>
/// <param name="body">中身。</param>
internal sealed class CopyNode(Presence when, NodeSequence body) : OutputNode
{
    /// <summary>複製が当てはまる構成。</summary>
    public Presence When { get; } = when;

    /// <summary>中身。</summary>
    public NodeSequence Body { get; } = body;

    /// <inheritdoc/>
    public override int TokenCount => Body.TokenCount;

    /// <inheritdoc/>
    public override bool HasChoice => true;
}

/// <summary>前処理の結果を組み立てる。続くトークンは 1 つにまとめる。</summary>
internal sealed class NodeBuilder
{
    /// <summary>並びの中身を写して加えるトークンの数の上限。</summary>
    private const int MaxInlinedTokens = 64;

    private readonly ImmutableArray<OutputNode>.Builder _children = ImmutableArray.CreateBuilder<OutputNode>();
    private readonly ImmutableArray<ShaderSyntaxToken>.Builder _run = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

    /// <summary>何も加えていないか。</summary>
    public bool IsEmpty => _children.Count == 0 && _run.Count == 0;

    /// <summary>トークンを加える。</summary>
    /// <param name="token">トークン。</param>
    public void Add(ShaderSyntaxToken token)
    {
        _run.Add(token);

        // プラグマ演算子 (_Pragma("dxc diagnostic push")) は #pragma と同じで、コードには残らない。
        // Unreal は警告の抑制をこれで書いたマクロ (SHADER_PUSH_WARNINGS_STATE) にしている。
        if (token.Kind == ShaderSyntaxKind.CloseParenToken
            && _run.Count >= 4
            && _run[^2].Kind == ShaderSyntaxKind.StringLiteralToken
            && _run[^3].Kind == ShaderSyntaxKind.OpenParenToken
            && _run[^4].Kind == ShaderSyntaxKind.IdentifierToken
            && _run[^4].TextIs("_Pragma"))
        {
            _run.RemoveRange(_run.Count - 4, 4);
        }
    }

    /// <summary>トークンを続けて加える。</summary>
    /// <param name="tokens">トークン。</param>
    public void AddRange(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        foreach (ShaderSyntaxToken token in tokens)
        {
            Add(token);
        }
    }

    /// <summary>部分を加える。並びは中身を加え、空のものは加えない。</summary>
    /// <param name="node">部分。</param>
    public void Add(OutputNode node)
    {
        switch (node)
        {
            case TokenRun run:
                AddRange(run.Tokens);
                break;

            // 大きい並びは、トークンを写さずにそのまま持つ。
            case NodeSequence { TokenCount: > MaxInlinedTokens }:
                Flush();
                _children.Add(node);
                break;

            case NodeSequence sequence:
                foreach (OutputNode child in sequence.Children)
                {
                    Add(child);
                }

                break;

            case ChoiceNode { TokenCount: 0 }:
                break;

            default:
                Flush();
                _children.Add(node);
                break;
        }
    }

    /// <summary>並びの中身を、入れ子にせずに加える。</summary>
    /// <param name="sequence">並び。</param>
    public void AddContents(NodeSequence sequence)
    {
        foreach (OutputNode child in sequence.Children)
        {
            Add(child);
        }
    }

    /// <summary>加えたものを並びにする。</summary>
    /// <returns>並び。</returns>
    public NodeSequence ToSequence()
    {
        Flush();
        return _children.Count == 0 ? NodeSequence.Empty : new NodeSequence(_children.DrainToImmutable());
    }

    private void Flush()
    {
        if (_run.Count > 0)
        {
            _children.Add(new TokenRun(_run.DrainToImmutable()));
        }
    }
}
