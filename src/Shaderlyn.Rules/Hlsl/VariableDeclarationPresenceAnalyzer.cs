using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>使用する構成にグローバル変数の宣言が存在するかを検査する (CF0315)。</summary>
/// <remarks>
/// 定数バッファのメンバーも対象にし、参照位置で局所変数や仮引数の候補がある場合は判定を見送る。
/// 依存関係が未解決、名前が未解析領域に出現、または参照・宣言の出現条件を特定できない場合も報告しない。
/// </remarks>
internal sealed class VariableDeclarationPresenceAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    /// <inheritdoc/>
    protected override bool AnalyzesGodot => true;



    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    protected override bool AnalyzesWgsl => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [HlslRuleDescriptors.VariableDeclarationNotPresent];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.HasCompleteDependencies)
        {
            return;
        }

        // 同じ位置の報告は、Pass と構成をまたいで条件の和をとって 1 件にする。
        // 木ごとに最初の報告だけを残すと、ほかの木の構成の分が条件から落ちる。
        ConditionalReports reports = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            // 判断の手順は ShaderCompilation.TryGetIdentifierUndeclaredCondition にある (自作ルールにも公開している)。
            if (node is not IdentifierExpressionSyntax identifier
                || !compilation.IsReportable(identifier)
                || !compilation.TryGetIdentifierUndeclaredCondition(identifier, program, out SymbolCondition missing)
                || identifier.GetLocation() is not { } location)
            {
                continue;
            }

            string name = identifier.Name;
            reports.Add(
                program,
                identifier,
                missing,
                HlslRuleDescriptors.VariableDeclarationNotPresent,
                location,
                name,
                condition => [name, DescribeLeading(condition), DescribeTrailing(condition)]);
        }

        foreach (Diagnostic diagnostic in reports.Build())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>宣言が存在しない構成を、利用者に読める形にする。</summary>
    /// <param name="missing">宣言が存在しない構成を表す条件。</param>
    /// <returns>画面に出す文字列。</returns>
    private static string DescribeLeading(SymbolCondition missing)
        => missing.IsAlways ? string.Empty : $"構成：{missing} のとき、";

    /// <summary>どの構成でも宣言が存在しないなら、そのことを文の後ろに添える。</summary>
    /// <param name="missing">宣言が存在しない構成を表す条件。</param>
    /// <returns>画面に出す文字列。</returns>
    private static string DescribeTrailing(SymbolCondition missing)
        => missing.IsAlways ? "どの構成でも" : string.Empty;
}
