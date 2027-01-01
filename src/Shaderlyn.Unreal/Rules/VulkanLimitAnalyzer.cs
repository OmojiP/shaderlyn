using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Unreal.Rules;

/// <summary>Vulkan のシェーダープラットフォームで、DXC が SPIR-V に変換できない書き方を報告する (UE0005)。</summary>
internal sealed class VulkanLimitAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>エンジンが SM6 の Vulkan で DXC に渡すオプション (SpirVShaderCompiler.inl と ShaderConductorContext.cpp)。</summary>
    private const SpirvLimits.Options EngineOptions =
        SpirvLimits.Options.PacksRowMajor | SpirvLimits.Options.AllowsCountedBufferArrays | SpirvLimits.Options.UsesScalarLayout;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnrealRuleDescriptors.UnsupportedInVulkan];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.Environment is not HlslEnvironment { Name: UnrealOptions.EnvironmentName, Options: { EmitsSpirv: true } options })
        {
            return;
        }

        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in (IEnumerable<AnalyzedProgram>)[.. compilation.Programs, .. compilation.SymbolVariants])
        {
            // エントリポイントが不明なファイルは、ほかのシェーダーに取り込まれる場合があり、コンパイルされる関数を特定できない。
            if (program.Tree.Language is HlslLanguageOptions && !program.EntryPoints.IsDefaultOrEmpty)
            {
                // 確認していないエンジンでは、どのバージョンの DXC でも誤りになるものだけを報告する。
                new Check(compilation, program, options.HasMeasuredSpirvLimits ? SpirvVersions.Unreal : SpirvVersions.All, reported).Run();
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private sealed class Check(ShaderCompilation compilation, AnalyzedProgram program, SpirvVersions measured, ReportedLocations reported)
    {
        public void Run()
        {
            HlslAggregateTypes types = new(compilation, program);
            HlslConstantEvaluator constants = new(compilation, program, types);
            SpirvLimits limits = new(compilation, program, types, EngineOptions);
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Where(f => f.IsDefinition)];

            HashSet<string> used = CollectUsedNames(functions);
            Report(limits.InDeclarations().Where(l => IsKept(l.Node, used)), SymbolCondition.Always);

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                SymbolCondition compiled = program.GetStageCondition(stage);
                (List<FunctionDeclarationSyntax> reached, _) = StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, compiled);
                Dictionary<FunctionDeclarationSyntax, SymbolCondition> paths = new(ReferenceEqualityComparer.Instance) { [entry] = SymbolCondition.Always };

                foreach (CalledFunction called in compilation.EnumerateCallees(entry, program))
                {
                    paths.TryAdd(called.Function, called.When);
                }

                Report(limits.InEntry(entry, stage).Concat(limits.InUsedVariables(reached)), compiled);

                foreach (FunctionDeclarationSyntax function in reached)
                {
                    if (paths.TryGetValue(function, out SymbolCondition reaching))
                    {
                        Report(limits.InFunction(function, stage, constants).Where(l => !StageRestrictedFeatureAnalyzer.MayBeRemoved(l.Node, function.Body!, constants)), reaching.And(compiled));
                    }
                }
            }
        }

        /// <summary>到達しない関数を除いたコードに現れる名前。</summary>
        private HashSet<string> CollectUsedNames(ImmutableArray<FunctionDeclarationSyntax> functions)
        {
            HashSet<FunctionDeclarationSyntax> reached = new(
                SystemValueSemanticAnalyzer.EntryFunctions(program, functions).SelectMany(e => (IEnumerable<FunctionDeclarationSyntax>)[e.Function, .. compilation.EnumerateCallees(e.Function, program).Select(c => c.Function)]),
                ReferenceEqualityComparer.Instance);

            return [.. program.Tree.Root.Declarations.Where(d => d is not FunctionDeclarationSyntax function || reached.Contains(function))
                .SelectMany(d => d is FunctionDeclarationSyntax ? d.DescendantTokens() : d.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Select(i => i.Identifier))
                .Select(t => t.Text)];
        }

        /// <summary>エンジンがコンパイルの前に取り除かない宣言か。使用しない変数と定数バッファーは取り除かれる (<c>r.Shaders.RemoveDeadCode</c>)。</summary>
        private static bool IsKept(ShaderSyntaxNode node, HashSet<string> used)
            => node.Ancestors().Prepend(node).FirstOrDefault(a => a.Parent is CompilationUnitSyntax) is not { } declaration || declaration switch
            {
                VariableDeclarationSyntax variable => variable.Variables.Any(v => used.Contains(v.Name)),
                ConstantBufferDeclarationSyntax buffer => buffer.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => used.Contains(v.Name)),
                _ => true,
            };

        private void Report(IEnumerable<SpirvLimits.Limit> limits, SymbolCondition path)
        {
            foreach (SpirvLimits.Limit limit in limits)
            {
                if (limit.At is { } location && limit.Versions.HasFlag(measured) && compilation.IsReportable(limit.Node))
                {
                    string message = "Vulkan では、" + limit.Message;
                    reported.AddConditional(program, limit.Node, path, UnrealRuleDescriptors.UnsupportedInVulkan, location, message, when => [ConditionalReports.Describe(when) + message]);
                }
            }
        }
    }
}
