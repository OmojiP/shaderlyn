using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Rules;

/// <summary>テンプレートの引数の誤り (HL0422) と、引数を当てはめた後のコードの誤りを報告する。</summary>
/// <remarks>テンプレートを使用しないコードの同じ誤りは、それぞれのルールのほかのアナライザーが報告する。</remarks>
internal sealed class TemplateInstanceAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        HlslRuleDescriptors.InvalidTemplateArgument,
        HlslRuleDescriptors.TemplateArgumentConflict,
        HlslRuleDescriptors.InvalidResourceElement,
        HlslRuleDescriptors.InvalidVectorArgument,
        HlslRuleDescriptors.ModifierNotAllowed,
        HlslRuleDescriptors.FailedStaticAssert,
        HlslRuleDescriptors.ValueNotConvertible,
        HlslRuleDescriptors.ReturnNotConvertible,
        HlslRuleDescriptors.InvalidArraySize,
        HlslRuleDescriptors.InitializerCountMismatch,
        HlslRuleDescriptors.UndeclaredIdentifier,
        HlslRuleDescriptors.MemberNotFound,
        HlslRuleDescriptors.OperandTypeNotAvailable,
        HlslRuleDescriptors.StructOperatorNotAvailable,
        HlslRuleDescriptors.InvalidMethodArgument,
    ];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        HashSet<AnalyzedProgram> visited = [];

        foreach ((_, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (!visited.Add(program) || HlslTemplates.For(compilation, program) is not { } templates)
            {
                continue;
            }

            foreach (HlslTemplates.Finding finding in templates.Findings)
            {
                if (finding.Kind is HlslTemplates.FindingKind.MatrixOperand or HlslTemplates.FindingKind.Heap || !compilation.IsReportable(finding.Node) || finding.At.GetLocation() is not { } location)
                {
                    continue;
                }

                DiagnosticDescriptor descriptor = finding.Kind switch
                {
                    HlslTemplates.FindingKind.Argument => HlslRuleDescriptors.InvalidTemplateArgument,
                    HlslTemplates.FindingKind.Call => HlslRuleDescriptors.TemplateArgumentConflict,
                    HlslTemplates.FindingKind.ResourceElement => HlslRuleDescriptors.InvalidResourceElement,
                    HlslTemplates.FindingKind.VectorElement => HlslRuleDescriptors.InvalidVectorArgument,
                    HlslTemplates.FindingKind.Modifier => HlslRuleDescriptors.ModifierNotAllowed,
                    HlslTemplates.FindingKind.StaticAssert => HlslRuleDescriptors.FailedStaticAssert,
                    HlslTemplates.FindingKind.ArraySize => HlslRuleDescriptors.InvalidArraySize,
                    HlslTemplates.FindingKind.Incomplete => HlslRuleDescriptors.UndeclaredIdentifier,
                    HlslTemplates.FindingKind.Member or HlslTemplates.FindingKind.Component => HlslRuleDescriptors.MemberNotFound,
                    HlslTemplates.FindingKind.Operand => HlslRuleDescriptors.OperandTypeNotAvailable,
                    HlslTemplates.FindingKind.StructOperand => HlslRuleDescriptors.StructOperatorNotAvailable,
                    HlslTemplates.FindingKind.LoadType => HlslRuleDescriptors.InvalidMethodArgument,
                    HlslTemplates.FindingKind.InitializerCount => HlslRuleDescriptors.InitializerCountMismatch,
                    HlslTemplates.FindingKind.Conversion => HlslRuleDescriptors.ValueNotConvertible,
                    _ => HlslRuleDescriptors.ReturnNotConvertible,
                };

                reported.AddConditional(program, finding.Node, finding.When, descriptor, location, finding.Message, when => finding.Kind switch
                {
                    HlslTemplates.FindingKind.InitializerCount when finding.Message.Split(',') is [{ } actual, { } expected] => [finding.Expected, actual, expected, ConditionalReports.Describe(when) + finding.Use],
                    HlslTemplates.FindingKind.Conversion => [finding.Expected, finding.Message, ConditionalReports.Describe(when) + finding.Use],
                    HlslTemplates.FindingKind.Incomplete => [finding.Message, ConditionalReports.Describe(when) + finding.Expected],
                    HlslTemplates.FindingKind.Member => [$"構造体 '{finding.Expected}'", $"メンバー '{finding.Message}' ", ConditionalReports.Describe(when) + finding.Use],
                    HlslTemplates.FindingKind.Component => [finding.Expected, $"成分 {finding.Function} ", ConditionalReports.Describe(when) + finding.Message + finding.Use],
                    HlslTemplates.FindingKind.Return => [finding.Function, finding.Expected, finding.Message, ConditionalReports.Describe(when) + finding.Use],
                    _ => [$"{ConditionalReports.Describe(when)}{finding.Message}。{finding.Use}"],
                });
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }
}
