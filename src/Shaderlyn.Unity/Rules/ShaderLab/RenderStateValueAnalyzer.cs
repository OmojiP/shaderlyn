using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.ShaderLab.Syntax;
using Shaderlyn.Rules;

namespace Shaderlyn.Unity.Rules;

// レンダーステート命令の引数の値を検査する (SL1021)。
// Unity は不正な値を指定してもエラーにせず既定値へ倒して動作を続けるため、スペルミスは「設定したつもりが効いていない」という形でしか現れない。
internal sealed class RenderStateValueAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [ShaderLabRuleDescriptors.InvalidRenderStateValue];

    public override void Initialize(AnalysisContext context)
    {
        context.RegisterNodeAction<CommandSyntax>(AnalyzeCommand);
        context.RegisterNodeAction<StencilBlockSyntax>(AnalyzeStencilBlock);
    }

    // 通常のレンダーステート命令を検査する。
    // ステンシルブロック内の命令はここでは扱わない。Pass や Comp はステンシル文脈でのみ意味を持ち、同名の命令が別の意味で使われる可能性があるためである。
    private static void AnalyzeCommand(NodeAnalysisContext<CommandSyntax> context)
    {
        CommandSyntax command = context.Node;

        if (command.Parent is StencilBlockSyntax)
        {
            return;
        }

        if (command.NameIs("Blend"))
        {
            ValidateBlend(context, command);
            return;
        }

        if (!ShaderLabKnownValues.CommandValues.TryGetValue(command.Name, out FrozenSet<string>? allowed))
        {
            return;
        }

        foreach (CommandArgumentSyntax argument in command.ValueArguments)
        {
            ValidateArgument(context, command.Name, argument, allowed);
        }
    }

    // ステンシルブロック内の命令を検査する。
    private static void AnalyzeStencilBlock(NodeAnalysisContext<StencilBlockSyntax> context)
    {
        foreach (CommandSyntax command in context.Node.Commands)
        {
            if (!ShaderLabKnownValues.StencilCommandValues.TryGetValue(command.Name, out FrozenSet<string>? allowed))
            {
                continue;
            }

            foreach (CommandArgumentSyntax argument in command.ValueArguments)
            {
                ValidateArgument(context, command.Name, argument, allowed);
            }
        }
    }

    // Blend 命令を検査する。
    // command は検査する命令。
    // Blend は他の命令と形が違うため個別に扱う。Blend Off でブレンドを無効化でき、Blend 1 SrcAlpha OneMinusSrcAlpha のように先頭にレンダーターゲット番号を取れる。
    // Off はどの位置にあっても妥当とする。
    // レンダーターゲット番号を伴う Blend 1 Off という書き方があり、引数が 1 つの場合だけを例外にしていた時期には、Unity 同梱のシェーダーに 5 件の誤検出が出ていた。
    // 数値の引数はレンダーターゲット番号とみなして検証しない。
    private static void ValidateBlend(NodeAnalysisContext<CommandSyntax> context, CommandSyntax command)
    {
        foreach (CommandArgumentSyntax argument in command.ValueArguments)
        {
            if (argument is LiteralArgumentSyntax literal && literal.Token.TextIs("Off"))
            {
                continue;
            }

            ValidateArgument(context, command.Name, argument, ShaderLabKnownValues.BlendFactors);
        }
    }

    // 引数 1 つを許容値の集合と照合する。
    // commandName は命令名。メッセージに使う。
    // argument は検査する引数。
    // allowed は許容される値の集合。
    // プロパティ参照と数値は検証しない。Cull [_Cull] の実際の値はマテリアル側で決まるため静的には分からず、数値はレンダーターゲット番号やマスク値など命令ごとに意味が異なる。
    // 判断できないものを誤りとして報告しないことが、誤検出を出さないための原則である。
    private static void ValidateArgument<TNode>(
        NodeAnalysisContext<TNode> context,
        string commandName,
        CommandArgumentSyntax argument,
        FrozenSet<string> allowed)
        where TNode : Core.Syntax.SyntaxNode
    {
        if (argument is not LiteralArgumentSyntax literal)
        {
            return;
        }

        if (literal.Token.IsMissing || literal.Token.Kind != SyntaxKind.IdentifierToken)
        {
            return;
        }

        if (allowed.Contains(literal.Text))
        {
            return;
        }

        context.ReportDiagnostic(
            ShaderLabRuleDescriptors.InvalidRenderStateValue,
            literal.Token.Span,
            commandName,
            literal.Text,
            string.Join(", ", allowed.Order(StringComparer.Ordinal)));
    }
}
