using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Unity.Rules;

/// <summary>Unity がメッシュのデータを渡せない、頂点シェーダーの入力のセマンティクスを報告する (UN0303)。</summary>
/// <remarks>規則は Unity 2022.3・6.3・6.6 の実測による。使用しない入力も検査される。DX11 と DX12 のコンパイルでだけエラーになる。</remarks>
internal sealed class VertexInputSemanticAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>セマンティクスの名前と、使用できる番号の数。</summary>
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal)
    {
        ["POSITION"] = 2,
        ["NORMAL"] = 1,
        ["TANGENT"] = 1,
        ["COLOR"] = 1,
        ["TEXCOORD"] = 8,
        ["BLENDWEIGHTS"] = 1,
        ["BLENDINDICES"] = 1,
    };

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnityRuleDescriptors.UnknownVertexInput];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.Environment is not UnityHlslEnvironment)
        {
            return;
        }

        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in (IEnumerable<AnalyzedProgram>)[.. compilation.Programs, .. compilation.SymbolVariants])
        {
            if (program.Tree.Language is not HlslLanguageOptions)
            {
                continue;
            }

            ImmutableArray<FunctionDeclarationSyntax> functions = [.. program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>()];
            SymbolCondition compiled = program.GetStageCondition(HlslShaderStage.Vertex);

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions).Where(e => e.Stage == HlslShaderStage.Vertex))
            {
                if (!CompileTargets.Reaching(compilation, entry, program).Any(t => t.IsUsable && ShaderVariableAnalyzer.IsDirect3D(t)))
                {
                    continue;
                }

                // 構造体の仮引数に付けたセマンティクスは、フィールドの順に番号を付けて使用される。
                foreach (SemanticSyntax semantic in entry.ParameterList
                             .Where(p => !p.ModifierTokens.Any(m => m.Text is "out") && program.Structs.Any(s => s.Name == p.Type.Name))
                             .SelectMany(p => p.Semantics.Where(s => !s.HasArguments && !s.NameToken.IsMissing)))
                {
                    string name = semantic.Name.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').ToUpperInvariant();

                    if (!name.StartsWith("SV_", StringComparison.Ordinal) && !Allowed.ContainsKey(name) && compilation.IsReportable(semantic.NameToken) && semantic.NameToken.GetLocation() is { } place)
                    {
                        string text = DescribeUnknown(semantic.Name) + AllowedNames;
                        reported.AddConditional(program, semantic, SymbolCondition.Always, UnityRuleDescriptors.UnknownVertexInput, place, text, condition => [ConditionalReports.Describe(condition) + text]);
                    }
                }

                foreach (EntryElement element in new EntrySemantics(compilation, program).SignaturesOf(entry, stage).Where(s => !s.IsOutput).SelectMany(s => s.Elements))
                {
                    if (element.Name.StartsWith("SV_", StringComparison.Ordinal)
                        || element.Index + element.Rows <= Allowed.GetValueOrDefault(element.Name)
                        || element.Condition.IsUnknown
                        || !compilation.IsReportable(element.Semantic.NameToken)
                        || !compilation.GetConditionMap().IsPossible(element.Condition.And(program.AnalyzedCondition).And(compiled))
                        || element.Semantic.NameToken.GetLocation() is not { } location)
                    {
                        continue;
                    }

                    string message = Describe(element);
                    reported.AddConditional(program, entry, element.Condition, UnityRuleDescriptors.UnknownVertexInput, location, message, condition => [ConditionalReports.Describe(condition) + message]);
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private static string Describe(EntryElement element)
    {
        string first = DescribeUnknown(element.Semantic.Name);

        return Allowed.TryGetValue(element.Name, out int count)
            ? element.Index < count
                ? $"頂点シェーダーの入力 '{element.Variable.Text}' が使用する {element.Name}{element.Index}〜{element.Name}{element.Index + element.Rows - 1} のうち、{element.Name}{count - 1} より後ろを Unity が認識しないため、DX11・DX12 のコンパイルに失敗します。"
                : first + (count == 1 ? $"{element.Name} は 0 番だけを使用できます。" : $"{element.Name} は 0〜{count - 1} 番を使用できます。")
            : first + AllowedNames;
    }

    private const string AllowedNames = "POSITION・NORMAL・TANGENT・COLOR・TEXCOORD0〜TEXCOORD7・BLENDWEIGHTS・BLENDINDICES か、SV_ で始まるシステム値を使用してください。";

    private static string DescribeUnknown(string semantic)
        => $"頂点シェーダーの入力のセマンティクス '{semantic}' を Unity が認識しないため、DX11・DX12 のコンパイルに失敗します。";
}
