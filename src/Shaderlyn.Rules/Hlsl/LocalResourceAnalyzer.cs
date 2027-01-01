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
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>実行時の条件によって異なるグローバルなリソースを指す変数や式の使用 (HL0602) 、テクスチャのメソッドに渡した、実行時に決まるオフセット (HL0510)、リソースの配列の、実行時に決まる添字 (HL0608)、実行時に決まる添字でのベクトルと行列の成分への書き込み (HL0612) を報告する。</summary>
/// <remarks>
/// 規則は DXC 1.10 と FXC 10.1 の実測に基づく。どちらのコンパイラも、最適化した後に候補が 1 つに決まる場合は誤りにしない。
/// </remarks>
internal sealed class LocalResourceAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => 
        [HlslRuleDescriptors.AmbiguousResource, HlslRuleDescriptors.NotWritableTarget, HlslRuleDescriptors.InvalidTextureOffset, HlslRuleDescriptors.RuntimeResourceIndex, HlslRuleDescriptors.RuntimeComponentWrite];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (program.Tree.Language is not HlslLanguageOptions language || !program.UnresolvedIncludes.IsDefaultOrEmpty)
            {
                continue;
            }

            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => f.IsDefinition)];
            HlslResourceFlow[]? flows = null;
            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            // DXC は、シェーダーモデル 6.3 以降のライブラリの外部へ公開する関数とレイトレーシングのシェーダーもコンパイルする。lib_6_x は、リンクするまで判定しない。
            IEnumerable<(FunctionDeclarationSyntax Function, HlslShaderStage Stage)> exported = program.Unit.Target is { Stage: HlslShaderStage.Library, Major: 6, Minor: >= 3 and < 15 }
                ? functions.Where(f => HlslLibrary.IsExported(program, f) || f.Attributes.Any(a => a.Is("shader"))).Select(f => (f, HlslShaderStage.Library))
                : [];

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions).Concat(exported).DistinctBy(e => e.Function))
            {
                flows ??= [.. new[] { HlslCompilerSet.Fxc, HlslCompilerSet.Dxc }.Where(c => compilers.HasFlag(c)).Select(c => new HlslResourceFlow(compilation, program, c))];

                foreach (HlslResourceFlow.Finding finding in Merge(flows.Select(f => f.Analyze(entry))))
                {
                    if (finding.Rejecting == HlslCompilerSet.None || (compilation.EmitsSpirv() && IsExcludedFromSpirv(finding, compilation, program)) || finding.Node.GetLocation() is not { } location)
                    {
                        continue;
                    }

                    string message = Describe(finding) + finding.Rejecting.Suffix(compilers);
                    DiagnosticDescriptor descriptor = finding.Kind switch
                    {
                        HlslResourceFlow.FindingKind.GlobalAssignment => HlslRuleDescriptors.NotWritableTarget,
                        HlslResourceFlow.FindingKind.RuntimeOffset or HlslResourceFlow.FindingKind.OffsetOutOfRange => HlslRuleDescriptors.InvalidTextureOffset,
                        HlslResourceFlow.FindingKind.RuntimeArrayIndex => HlslRuleDescriptors.RuntimeResourceIndex,
                        HlslResourceFlow.FindingKind.RuntimeComponentIndex => HlslRuleDescriptors.RuntimeComponentWrite,
                        _ => HlslRuleDescriptors.AmbiguousResource,
                    };

                    reported.AddConditional(
                        program,
                        finding.Node,
                        program.GetStageCondition(stage),
                        descriptor,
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

    /// <summary>SPIR-V に変換する場合に、このルールで報告しないものか。</summary>
    /// <remarks>HLSL 2021 の条件演算子は、選ぶリソースの種類だけで誤りになるため、環境のルール (UE0005) で報告する。</remarks>
    private static bool IsExcludedFromSpirv(HlslResourceFlow.Finding finding, ShaderCompilation compilation, AnalyzedProgram program)
        => finding.Kind is HlslResourceFlow.FindingKind.OffsetOutOfRange or HlslResourceFlow.FindingKind.RuntimeArrayIndex or HlslResourceFlow.FindingKind.RuntimeComponentIndex
            || SelectsElement(finding.Node, compilation.GetExpressionTypeBinder(program))
            || (finding.Kind == HlslResourceFlow.FindingKind.Ambiguous
                && finding.Node.Parent is ConditionalExpressionSyntax selection && ReferenceEquals(selection.Condition, finding.Node)
                && compilation.Environment is HlslEnvironment { Options.HasMeasuredSpirvLimits: true }
                && new HlslAggregateTypes(compilation, program).TypeOf(selection.WhenTrue) is { IsArray: false } type && SpirvLimits.IsConvertedInSelection(type.Name)
                && program.Tree.Hlsl().Dialects.All(d => d.LanguageVersion >= HlslLanguageVersion.Hlsl2021));

    /// <summary>関数の中で宣言した配列の要素を使用しているか。SPIR-V に変換する場合は、実行時に決まる番号も使用できる。</summary>
    private static bool SelectsElement(ShaderSyntaxNode node, ExpressionTypeBinder binder)
        => node.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Any(e => e.Index is not LiteralExpressionSyntax && e.Target is IdentifierExpressionSyntax array
            && binder.ResolveName(array).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: true, Parent.Parent: LocalDeclarationStatementSyntax } }]);

    /// <summary>コンパイラごとに見つけた使用を、同じ位置と種類ごとに 1 つにする。</summary>
    private static List<HlslResourceFlow.Finding> Merge(IEnumerable<IReadOnlyList<HlslResourceFlow.Finding>> found)
    {
        List<HlslResourceFlow.Finding> merged = [];

        foreach (HlslResourceFlow.Finding finding in found.SelectMany(f => f))
        {
            int index = merged.FindIndex(m => ReferenceEquals(m.Node, finding.Node) && m.Kind == finding.Kind);

            if (index < 0)
            {
                merged.Add(finding);
            }
            else
            {
                merged[index] = merged[index] with { Rejecting = merged[index].Rejecting | finding.Rejecting };
            }
        }

        return merged;
    }

    private static string Describe(HlslResourceFlow.Finding finding)
    {
        string names = string.Join("・", finding.Resources.Select(r => $"'{r}'"));
        bool isAccess = ReferenceEquals(finding.Node, finding.Access);

        return finding.Kind switch
        {
            HlslResourceFlow.FindingKind.GlobalAssignment => $"グローバルなリソース {names} には代入できません。局所変数か static の変数に代入してください。",
            HlslResourceFlow.FindingKind.RuntimeOffset => "テクスチャのメソッドのオフセットには、コンパイル時に決まる値だけを使用できます。座標に加算してください。",
            HlslResourceFlow.FindingKind.OffsetOutOfRange => "テクスチャのメソッドのオフセットは、-8 以上 7 以下にしてください。",
            HlslResourceFlow.FindingKind.RuntimeComponentIndex => "ベクトルと行列の成分に書き込む添字には、コンパイル時に決まる値だけを使用できます。値を配列に保存するか、ループで添字を比較してください。",
            HlslResourceFlow.FindingKind.RuntimeArrayIndex => "テクスチャ・サンプラー・バッファの配列の添字には、コンパイル時に決まる値だけを使用できます。",
            HlslResourceFlow.FindingKind.Unassigned => isAccess
                ? "リソースを代入していない変数を使用しています。使用する前に、グローバルなリソースを代入してください。"
                : "この条件によって、リソースを代入していない変数を使用する場合があります。どの経路でも、同じグローバルなリソースを代入してください。",
            _ => (isAccess ? "この位置で使用するリソースは、実行時の条件によって" : "この条件によって、使用するリソースが")
                + $" {names} のどれかになり、1 つに決まりません。リソースを選ぶのではなく、使用した結果を選んでください。",
        };
    }
}
