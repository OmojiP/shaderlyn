using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

/// <summary>実行時の条件によって異なるグローバルなリソースを指す変数や式の使用を報告する (HL0373)。</summary>
/// <remarks>
/// 規則は DXC 1.10 と FXC 10.1 の実測に基づく。どちらのコンパイラも、最適化した後に候補が 1 つに決まる場合は誤りにしない。
/// </remarks>
internal sealed class LocalResourceAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.AmbiguousResource];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (program.Tree.Language is not HlslLanguageOptions || !program.UnresolvedIncludes.IsDefaultOrEmpty)
            {
                continue;
            }

            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];
            HlslResourceFlow? flow = null;

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                flow ??= new HlslResourceFlow(compilation, program);

                foreach (HlslResourceFlow.Finding finding in flow.Analyze(entry))
                {
                    if (finding.Node.GetLocation() is not { } location)
                    {
                        continue;
                    }

                    string names = string.Join("・", finding.Resources.Select(r => $"'{r}'"));
                    string message = $"この位置で使用するリソースは、実行時の条件によって {names} のどれかになり、1 つに決まりません。リソースを選ぶのではなく、使用した結果を選んでください。";

                    reported.AddConditional(
                        program,
                        finding.Node,
                        program.GetStageCondition(stage),
                        HlslRuleDescriptors.AmbiguousResource,
                        location,
                        message,
                        when => [ConditionalReports.Describe(when) + message]);
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }
}
