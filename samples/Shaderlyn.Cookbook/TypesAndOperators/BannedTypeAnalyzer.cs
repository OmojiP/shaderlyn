using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Cookbook;

// 使ってはいけない型を報告する。
// 成分数を落とした名前でも照合する。half を禁じたい人が half2 half3 half4 half4x4 をすべて書き並べるのは間違いのもとである。
// half4x4 → half の読み替えはHlslTypeClassifier.TryDescribeNumeric が行う。half4 だけを禁じたいなら half4 を渡せばよい。
// ヘッダのマクロが作った型には報告しない。マクロが展開した型は、利用者が自分のファイルで直せるものではない。
public sealed class BannedTypeAnalyzer(params string[] banned) : ShaderRuleAnalyzer
{
    private readonly ImmutableHashSet<string> _banned = [.. banned];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.BannedType];

    protected override void InitializeShader(ShaderAnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<TypeSyntax>(c =>
        {
            string name = c.Node.Name;

            if (!_banned.Contains(name) && !_banned.Contains(BaseName(name)))
            {
                return;
            }

            if (!c.Compilation.IsReportable(c.Node.NameToken))
            {
                return;
            }

            c.ReportDiagnostic(CookbookRules.BannedType, c.Node.NameToken.Span, name);
        });
    }

    // 成分数を落とした型名を返す。
    // name は型名。
    // float4x4 なら float。数値型でなければそのまま。
    // 型名を自分で切り刻まないこと。Texture2D の 2D を成分数と読むような間違いは、分類器に任せれば起こらない。
    private static string BaseName(string name)
        => HlslTypeClassifier.TryDescribeNumeric(name, out ShaderNumericShape shape) ? shape.BaseName : name;
}
