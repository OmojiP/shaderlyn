using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Analysis;

namespace Shaderlyn.Cookbook;

// Unreal Engine のシェーダーで、Texture2D の Sample メソッドを直接呼んでいる箇所を報告し、Common.ush の Texture2DSample を使用するよう促す。
// Unreal Engine の環境だけに当てる例である。
//  Unreal の .usf・.ush は HLSL なので、Languages は既定のShaderLanguages.Hlsl のままにし、環境の名前 (Semantics.Environments.IShaderEnvironment.Name) で絞る。
// 汎用の HLSL や Unity のファイルには当たらない。
// Texture2DSample は /Engine/Private/Common.ush が定義する。
// 取り込んでいないファイルでは置き換えられないので、関数の名前 (Semantics.AnalyzedProgram.FunctionNames) に無ければ報告しない。
// Texture2DSample の定義の中の呼び出しも報告しない。
// 型は Semantics.Programs.ExpressionTypeBinder で求める。求まらない場合は報告しない。
public sealed class UnrealTextureSampleAnalyzer : ShaderRuleAnalyzer
{
    // Unreal Engine の環境の名前 (設定ファイルの environment: unreal)。
    private const string UnrealEnvironment = "unreal";

    // 置き換え先の関数。
    private const string Helper = "Texture2DSample";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.UnrealTextureSample];

    protected override void InitializeShader(ShaderAnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<InvocationExpressionSyntax>(c =>
        {
            if (c.Compilation.Environment.Name != UnrealEnvironment
                || c.Node.Target is not MemberAccessExpressionSyntax { Name: "Sample" } member
                || !c.Program.FunctionNames.Contains(Helper)
                || c.Node.FirstAncestorOrDefault<FunctionDeclarationSyntax>()?.Name == Helper
                || !c.Compilation.IsReportable(member.NameToken))
            {
                return;
            }

            string? type = c.Compilation.GetExpressionTypeBinder(c.Program)
                .GetEvaluatorFor(member.Target)
                .Evaluate(member.Target);

            if (type is "Texture2D" or "Texture2D<float4>")
            {
                c.ReportDiagnostic(CookbookRules.UnrealTextureSample, member.NameToken.Span, Helper);
            }
        });
    }
}
