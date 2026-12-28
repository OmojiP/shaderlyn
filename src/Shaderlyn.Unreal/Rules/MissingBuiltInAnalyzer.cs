using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Unreal.Rules;

/// <summary>Unreal Engine に付属する DXC に存在しない関数・定数・名前空間の使用を報告する (UE0004)。</summary>
/// <remarks>エンジンは、既定で使用しない関数を取り除いてからコンパイルする (<c>r.Shaders.RemoveDeadCode</c>)。そのため、エントリポイントから到達しない関数の中は報告しない。</remarks>
internal sealed class MissingBuiltInAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnrealRuleDescriptors.MissingBuiltIn];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.Environment is not HlslEnvironment { Name: UnrealOptions.EnvironmentName, Options.MissingBuiltIns: { IsEmpty: false } missing })
        {
            return;
        }

        ReportedLocations reported = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (!compilation.IsReportable(node)
                || (node.Ancestors().OfType<FunctionDeclarationSyntax>().LastOrDefault() is { } function
                    && compilation.GetReachableFunctions(program) is { } reachable && !reachable.Contains(function)))
            {
                continue;
            }

            foreach ((ShaderSyntaxToken token, string name) in NamesIn(node, program, compilation))
            {
                if (missing.Contains(name) && token.GetLocation() is { } location)
                {
                    string message = name == "vk"
                        ? "vk:: で始まる名前は、Direct3D 向けにコンパイルする場合は使用できません。#if VULKAN_PROFILE_SM6 などで分けてください。"
                        : $"{(name == "dx" ? "dx:: で始まる名前" : name)} は、Unreal Engine 5.5 に付属する DXC に存在しません。";

                    reported.AddConditional(program, node, SymbolCondition.Always, UnrealRuleDescriptors.MissingBuiltIn, location, message, when => [ConditionalReports.Describe(when) + message]);
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>ノードが直接使用する、利用者が宣言していない名前。名前空間の付いた名前では、名前空間の名前。</summary>
    private static IEnumerable<(ShaderSyntaxToken Token, string Name)> NamesIn(ShaderSyntaxNode node, AnalyzedProgram program, ShaderCompilation compilation)
    {
        switch (node)
        {
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax { Name: "dx" or "vk" } space }:
                yield return (space.Identifier, space.Name);
                break;

            case IdentifierExpressionSyntax { Name: not ("dx" or "vk") } identifier
                when compilation.GetFunctionDeclarations(identifier.Name, program).IsEmpty
                     && compilation.GetExpressionTypeBinder(program).ResolveName(identifier) is not { Candidates: [_, ..] }:
                yield return (identifier.Identifier, identifier.Name);
                break;

            case TypeSyntax type:
                if (type is { Name: "auto", NameToken: { } deduced })
                {
                    yield return (deduced, "auto");
                }

                if (type.QualifierTokens is [{ Text: "dx" or "vk" } qualifier, ..])
                {
                    yield return (qualifier, qualifier.Text);
                }

                foreach (ShaderSyntaxToken argument in type.TemplateArguments.IsDefault ? [] : type.TemplateArguments.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && t.Text is not ("dx" or "vk")))
                {
                    yield return (argument, argument.Text);
                }

                break;
        }
    }
}
