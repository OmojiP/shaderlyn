using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules;

// 展開が #error に到達した構成を伝える (CF0104)。
// Unreal Engine と汎用の HLSL では、その構成はコンパイルされない (C++ の ShouldCompilePermutation やコンパイルの指定が除く)。誤りではないので情報として伝える。
// その構成のコードは、宣言の有無を見る検査で考えない。
// Unity では、宣言したキーワードの構成はすべてコンパイルされ、#error に到達すればシェーダーが壊れる。キーワードの構成なら Unity のルール (UN0103、エラー) が伝える。
// キーワードに関わらない構成 (どの構成でも到達する) は、解析のマクロの状態が実際と違うためのことが多いので、Unity でもここで情報として伝える。
// GLSL には構成を選ぶエンジンが無いので、どの構成でも到達するものは GL0003 (エラー) が伝え、ここでは伝えない。
internal sealed class ErrorConfigurationAnalyzer : SemanticRuleAnalyzer
{
    protected override bool AnalyzesGlsl => true;

    protected override bool AnalyzesGodot => true;



    protected override bool AnalyzesSlang => true;

    protected override bool AnalyzesWgsl => true;

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [SemanticRuleDescriptors.ErrorConfiguration];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        bool unity = compilation.Environment.Name == "unity";

        foreach (ErrorConfigurationReport report in Describe(compilation))
        {
            if (unity && !report.Condition.IsAlways || compilation.IsGlsl && report.Condition.IsAlways)
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                SemanticRuleDescriptors.ErrorConfiguration,
                report.Location,
                report.Configuration,
                report.ErrorFile,
                report.ErrorLine));
        }
    }

    // 報告 1 件分。
    // Condition は構成の条件。
    // Configuration はメッセージの頭 (構成：_A は )。どの構成でもなら空。
    // ErrorFile は到達した #error のファイルの名前。
    // ErrorLine は到達した #error の行 (1 から)。
    // Location は報告の位置。
    public readonly record struct ErrorConfigurationReport(
        SymbolCondition Condition,
        string Configuration,
        string ErrorFile,
        int ErrorLine,
        Location Location);

    // #error に到達した構成ごとに、報告の内容を求める。同じ #error と同じ条件は 1 件にする。
    // 報告の内容。
    // 位置は、到達した #error がこのファイルにあればその行、無ければファイルの先頭である。
    public static IEnumerable<ErrorConfigurationReport> Describe(ShaderCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        HashSet<(string File, int Start, string Condition)> seen = [];

        foreach (ErrorConfiguration configuration in compilation.ErrorConfigurations)
        {
            if (configuration.ErrorDirectives.IsDefaultOrEmpty
                || compilation.GetErrorConfigurationCondition(configuration) is not { IsUnknown: false } raw)
            {
                continue;
            }

            SymbolCondition condition = compilation.GetConditionMap().Simplify(raw);

            // 木の構成と分岐の条件が両立しない (既定の木の中の、構成ごとの木が受け持つ分岐)。
            // 同じ名前の別の値 (QUALITY == 1 と QUALITY == 2) は簡約では消えないので、索引の制約でも確かめる。
            // 分岐の条件は、同じファイルのほかの単位の値 (Unreal の頂点ファクトリ) を含むことがある。
            if (condition.IsNever || !compilation.GetConditionMap().IsPossible(condition))
            {
                continue;
            }
            Location error = configuration.ErrorDirectives[0];

            if (!seen.Add((error.FilePath, error.Span.Start, condition.ToString())))
            {
                continue;
            }

            Location location = compilation.IsWrittenHere(error)
                ? error
                : Location.Create(compilation.Text, new Core.Text.TextSpan(0, 0));

            yield return new ErrorConfigurationReport(
                condition,
                condition.IsAlways ? string.Empty : $"構成：{condition} は ",
                Path.GetFileName(error.FilePath),
                error.LineSpan.Start.Line + 1,
                location);
        }
    }
}
