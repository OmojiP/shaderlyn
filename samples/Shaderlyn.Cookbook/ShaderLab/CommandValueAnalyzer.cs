using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.ShaderLab.Syntax;

namespace Shaderlyn.Cookbook;

// レンダーステートの命令に書ける値を縛る。
// 値として正しいかと、チームとして許すかは別の問いである。Cull Off は ShaderLab として正しい。組み込みの検査 (SL1021) は通る。「このプロジェクトでは書かせない」はここで決める。
// Cull [_Cull] の形は見送る。実際の値はマテリアル側で決まるため、その場で確かめようがない。
// 引数を 1 つずつ見る。Blend One Zero のように複数の値を取る命令では、許す値をすべて並べること。
public sealed class CommandValueAnalyzer(string command, params string[] allowedValues) : DiagnosticAnalyzer
{
    private readonly ImmutableHashSet<string> _allowed =
        allowedValues.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [CookbookRules.CommandValueNotAllowed];

    public override void Initialize(AnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<CommandSyntax>(c =>
        {
            if (!c.Node.NameIs(command))
            {
                return;
            }

            foreach (CommandArgumentSyntax argument in c.Node.ValueArguments)
            {
                if (argument is not LiteralArgumentSyntax literal || _allowed.Contains(literal.Text))
                {
                    continue;
                }

                c.ReportDiagnostic(
                    CookbookRules.CommandValueNotAllowed, literal.Token.Span, c.Node.Name, literal.Text);
            }
        });
    }
}
