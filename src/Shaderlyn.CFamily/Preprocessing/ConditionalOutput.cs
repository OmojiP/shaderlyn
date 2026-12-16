using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>整えた並びを、1 つのトークン列と条件付きの範囲に変換する。</summary>
internal sealed class ConditionalOutput
{
    private readonly ImmutableArray<ShaderSyntaxToken>.Builder _tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
    private readonly ImmutableArray<ConditionalTokenRange>.Builder _regions = ImmutableArray.CreateBuilder<ConditionalTokenRange>();
    private readonly ImmutableArray<RecordedDirective>.Builder _directives = ImmutableArray.CreateBuilder<RecordedDirective>();
    private readonly ConfigurationSpace _space;

    private ConditionalOutput(ConfigurationSpace space) => _space = space;

    /// <summary>トークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> Tokens { get; private set; }

    /// <summary>条件付きの範囲。</summary>
    public ImmutableArray<ConditionalTokenRange> Regions { get; private set; }

    /// <summary>出力の位置とともに覚えた指令。</summary>
    public ImmutableArray<RecordedDirective> Directives { get; private set; }

    /// <summary>並びを変換する。</summary>
    /// <param name="nodes">整えた並び。</param>
    /// <param name="space">構成の範囲。</param>
    /// <returns>変換した結果。</returns>
    public static ConditionalOutput Create(NodeSequence nodes, ConfigurationSpace space)
    {
        ConditionalOutput output = new(space);
        output._tokens.Capacity = nodes.TokenCount;
        output.Add(nodes, Presence.Always, isBranch: false, isCopy: false);
        output.Tokens = output._tokens.DrainToImmutable();
        output.Regions = output._regions.DrainToImmutable();
        output.Directives = output._directives.DrainToImmutable();
        return output;
    }

    /// <summary>並びを加える。</summary>
    /// <param name="nodes">並び。</param>
    /// <param name="when">囲む分岐の構成。複製の構成は含まない。</param>
    /// <param name="isBranch">分岐の中身か。</param>
    /// <param name="isCopy">複製の中か。複製のトークンは、位置ではなくインスタンスで条件を取得するので、複製ごとに作り直す。</param>
    private void Add(NodeSequence nodes, Presence when, bool isBranch, bool isCopy)
    {
        SymbolCondition condition = isBranch ? _space.ToCondition(when) : SymbolCondition.Always;
        int start = _tokens.Count;
        int pieceStart = start;
        bool isDivided = false;

        foreach (OutputNode node in nodes.Children)
        {
            switch (node)
            {
                case TokenRun run:
                    _tokens.AddRange(isCopy ? [.. run.Tokens.Select(t => t.Duplicate())] : run.Tokens);
                    continue;

                case NodeSequence nested:
                    Add(nested, when, isBranch: false, isCopy);
                    continue;

                case DirectiveNode directive:
                    _directives.Add(new RecordedDirective(directive.Directive, directive.Arguments, _tokens.Count));
                    continue;
            }

            AddRegion(pieceStart);

            if (node is ChoiceNode choice)
            {
                foreach (ChoiceBranch branch in choice.Branches)
                {
                    Add(branch.Body, _space.And(when, branch.When), isBranch: true, isCopy);
                }
            }
            else if (node is CopyNode copy)
            {
                int copyStart = _tokens.Count;
                Add(copy.Body, when, isBranch: false, isCopy: true);
                _regions.Add(new ConditionalTokenRange(copyStart, _tokens.Count - copyStart, _space.ToCondition(copy.When)) { IsHoisted = true });
            }

            isDivided = true;
            pieceStart = _tokens.Count;
        }

        AddRegion(pieceStart);

        // 中の分岐の前後をまたぐ宣言にも条件が付くように、分岐全体の範囲も加える。
        if (isDivided)
        {
            AddRegion(start);
        }

        void AddRegion(int from)
        {
            if (isBranch && _tokens.Count > from)
            {
                _regions.Add(new ConditionalTokenRange(from, _tokens.Count - from, condition));
            }
        }
    }
}
