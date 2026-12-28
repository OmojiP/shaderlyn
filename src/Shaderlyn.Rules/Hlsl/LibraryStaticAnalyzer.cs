using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>ライブラリ (<c>lib_6_x</c>) で使用できない <c>static</c> のグローバル変数を報告する (HL0415)。</summary>
/// <remarks>DXC 1.10 の結果に合わせている。リンクする前には、エクスポートする関数の <c>static</c> のリソースと、定義の存在しない関数による初期値を決められない。</remarks>
internal sealed class LibraryStaticAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.LibraryStatic];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (program.Tree.Language is not HlslLanguageOptions
                || program.Unit.Target is not { Stage: HlslShaderStage.Library }
                || !program.UnresolvedIncludes.IsDefaultOrEmpty)
            {
                continue;
            }

            VariableDeclaratorSyntax[] statics =
            [
                .. program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>()
                    .Where(d => d.HasModifier("static") && d.Parent is CompilationUnitSyntax or NamespaceDeclarationSyntax)
                    .SelectMany(d => d.Variables),
            ];

            if (statics.Length == 0)
            {
                continue;
            }

            foreach (VariableDeclaratorSyntax variable in statics)
            {
                if (variable.Initializer is { } initializer && FindUndefined(compilation, program, initializer, []) is { } call)
                {
                    Report(call.Target, $"static のグローバル変数 '{variable.Name}' の初期値で、このライブラリに定義が存在しない関数 '{call.TargetName}' を呼び出しています。関数の中で初期化してください。");
                }
            }

            FindExportedResources(program, statics);
        }

        void FindExportedResources(AnalyzedProgram program, VariableDeclaratorSyntax[] statics)
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];
            HlslAggregateTypes types = new(compilation, program);
            HlslConstantEvaluator constants = new(compilation, program, types);
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            foreach ((FunctionDeclarationSyntax entry, _) in StageIntrinsicAnalyzer.Exported(program, functions))
            {
                (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
                    StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, SymbolCondition.Always);

                foreach (FunctionDeclarationSyntax function in reached.Where(f => f.Body is not null))
                {
                    foreach (IdentifierExpressionSyntax identifier in function.Body!.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
                    {
                        if (statics.Any(s => s.Name == identifier.Name)
                            && binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax variable }] }
                            && statics.Contains(variable)
                            && ReadsResource(types, identifier)
                            && !StageRestrictedFeatureAnalyzer.MayBeRemoved(identifier, function.Body!, constants)
                            && !StageRestrictedFeatureAnalyzer.IsInBranchNotTaken(identifier, function, calls, () => binder))
                        {
                            Report(identifier, $"static のリソース '{variable.Name}' は、エクスポートする関数 '{entry.Name}' から使用できません。元のグローバルなリソースを直接使用してください。");
                        }
                    }
                }
            }
        }

        void Report(ShaderSyntaxNode node, string message)
        {
            if (compilation.IsReportable(node) && node.GetLocation() is { } location && reported.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.LibraryStatic, location, message));
            }
        }
    }

    /// <summary>変数か、そのフィールドのリソースの値を読み取っているか。</summary>
    private static bool ReadsResource(HlslAggregateTypes types, IdentifierExpressionSyntax identifier)
    {
        for (ExpressionSyntax value = identifier; ; value = (ExpressionSyntax)value.Parent)
        {
            if (types.TypeOf(value) is { IsArray: false } type && (ResourceElementTypeAnalyzer.IsResource(type.Name) || type.Name.StartsWith("ConstantBuffer", StringComparison.Ordinal)))
            {
                return !(value.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, value));
            }

            if (value.Parent is not (MemberAccessExpressionSyntax or ElementAccessExpressionSyntax))
            {
                return false;
            }
        }
    }

    /// <summary>式から直接または間接に呼び出す、定義の存在しない関数の呼び出し。</summary>
    private static InvocationExpressionSyntax? FindUndefined(ShaderCompilation compilation, AnalyzedProgram program, ShaderSyntaxNode code, HashSet<FunctionDeclarationSyntax> visited)
    {
        foreach (InvocationExpressionSyntax call in code.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (call.TargetName is not { } name || compilation.ResolveCall(call, program).Declaration is not { } callee)
            {
                continue;
            }

            FunctionDeclarationSyntax[] overloads = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Name == name)];

            if (!callee.IsDefinition && !overloads.Any(f => f.IsDefinition))
            {
                return call;
            }

            if (callee.Body is { } body && visited.Add(callee) && FindUndefined(compilation, program, body, visited) is not null)
            {
                return call;
            }
        }

        return null;
    }
}
