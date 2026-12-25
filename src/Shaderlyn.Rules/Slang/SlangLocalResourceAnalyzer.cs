using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の、実行時の条件によって異なるテクスチャやサンプラーを指す変数と式の使用を検査する (SG0379)。</summary>
/// <remarks>HLSL・Metal・CPU・CUDA のコンパイル先では、slangc は誤りにしない。</remarks>
internal sealed class SlangLocalResourceAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.AmbiguousLocalResource];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang || compilation.Environment is SlangEnvironment { Target: "hlsl" or "dxil" or "metal" or "cpp" or "cuda" or "ptx" })
        {
            return;
        }

        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;

            // 指すリソースを選べる、名前が 1 つの宣言に決まるグローバル変数。
            HashSet<string> opaque = [.. root.Declarations.OfType<VariableDeclarationSyntax>().Where(d => IsOpaque(d.Type)).SelectMany(d => d.Variables).Select(v => v.Name)
                .GroupBy(n => n, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Key)];

            if (opaque.Count < 2)
            {
                continue;
            }

            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(root.Declarations).Where(f => f.IsDefinition)];
            HlslResourceFlow? flow = null;

            foreach (FunctionDeclarationSyntax entry in StageRestrictedFeatureAnalyzer.Entries(program, functions).Select(e => e.Function).Distinct())
            {
                foreach (HlslResourceFlow.Finding finding in (flow ??= new(compilation, program)).Analyze(entry))
                {
                    if (finding.Kind != HlslResourceFlow.FindingKind.Ambiguous
                        || !finding.Resources.All(r => opaque.Contains(r.Split('.', '[')[0])))
                    {
                        continue;
                    }

                    ShaderSyntaxNode at = Origin(finding.Access, functions) ?? finding.Node;

                    if (compilation.IsReportable(at) && at.GetLocation() is { } location && reported.Add(location))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.AmbiguousLocalResource, location,
                            $"実行時の条件によって {string.Join("・", finding.Resources.Select(r => $"'{r}'"))} のどれかを指すため、使用できません。リソースを選ぶのではなく、使用した結果を選んでください。"));
                    }
                }
            }
        }
    }

    /// <summary>slangc が誤りを報告する位置。局所変数の宣言か、リソースを選ぶ式か、リソースを返す関数の呼び出し。</summary>
    private static ShaderSyntaxNode? Origin(ShaderSyntaxNode access, ImmutableArray<FunctionDeclarationSyntax> functions)
    {
        foreach (ExpressionSyntax value in access.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            ShaderSyntaxNode? variable = value is IdentifierExpressionSyntax identifier && HlslConstantEvaluator.FunctionOf(value) is { } function
                ? function.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Name == identifier.Name)
                : null;

            if (Selected((variable as VariableDeclaratorSyntax)?.Initializer ?? value, functions) is { } selected)
            {
                return selected;
            }

            if (variable is not null)
            {
                return variable;
            }
        }

        return null;
    }

    private static ExpressionSyntax? Selected(ExpressionSyntax value, ImmutableArray<FunctionDeclarationSyntax> functions)
    {
        if (value is ConditionalExpressionSyntax)
        {
            return value;
        }

        if (value is not InvocationExpressionSyntax call || SlangExecutedCode.CalleeName(call) is not { } name || functions.Where(f => f.Name == name).ToArray() is not [var callee])
        {
            return null;
        }

        // 仮引数から選ぶ場合は、関数の中の式に報告される。
        return callee.DescendantNodesAndSelf().OfType<ConditionalExpressionSyntax>()
            .FirstOrDefault(c => c.WhenTrue is IdentifierExpressionSyntax selected && callee.ParameterList.Any(p => p.Name == selected.Name)) ?? value;
    }

    private static bool IsOpaque(TypeSyntax type)
        => type is { IsPointer: false, NestedTypeTokens.IsEmpty: true }
           && type.NameToken.Text is "SamplerState" or "SamplerComparisonState" or "Buffer" or "RWBuffer" or "RaytracingAccelerationStructure" or "SubpassInput" or "SubpassInputMS"
               or "Texture1D" or "Texture2D" or "Texture3D" or "TextureCube" or "Texture1DArray" or "Texture2DArray" or "TextureCubeArray" or "Texture2DMS" or "Texture2DMSArray"
               or "RWTexture1D" or "RWTexture2D" or "RWTexture3D" or "RWTexture1DArray" or "RWTexture2DArray" or "Sampler1D" or "Sampler2D" or "Sampler3D" or "SamplerCube";
}
