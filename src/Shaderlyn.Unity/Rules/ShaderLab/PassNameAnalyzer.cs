using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.ShaderLab.Syntax;
using Shaderlyn.Rules;

namespace Shaderlyn.Unity.Rules;

// 同じ SubShader 内での Pass 名の重複を検出する (SL1041)。
internal sealed class PassNameAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [ShaderLabRuleDescriptors.DuplicatePassName];

    public override void Initialize(AnalysisContext context)
        => context.RegisterNodeAction<SubShaderSyntax>(AnalyzeSubShader);

    // SubShader 内の Pass 名を集めて重複を報告する。
    // 重複の判定は SubShader 単位で行う。別の SubShader に同名の Pass があるのは正常であり、品質レベルごとに同じ役割の Pass を用意する通常の書き方だからである。
    // 比較は大文字小文字を区別しない。Unity は Pass 名を大文字へ正規化して保持しており、UsePass "Shader/FORWARD" のような参照もその正規化後の名前で解決される。
    // したがって Forward と FORWARD は Unity にとって同じ名前である。
    private static void AnalyzeSubShader(NodeAnalysisContext<SubShaderSyntax> context)
    {
        Dictionary<string, SyntaxToken> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (PassSyntax pass in context.Node.Passes)
        {
            SyntaxToken? nameToken = FindPassNameToken(pass);
            if (nameToken is null || nameToken.IsMissing)
            {
                continue;
            }

            string name = nameToken.ValueText;
            if (name.Length == 0)
            {
                continue;
            }

            if (seen.ContainsKey(name))
            {
                context.ReportDiagnostic(
                    ShaderLabRuleDescriptors.DuplicatePassName, nameToken.Span, name);
            }
            else
            {
                seen[name] = nameToken;
            }
        }
    }

    // Pass の Name 命令から名前のトークンを取り出す。
    // pass は対象の Pass。
    // 名前のトークン。Name 命令が無い場合は null。
    private static SyntaxToken? FindPassNameToken(PassSyntax pass)
    {
        foreach (CommandSyntax command in pass.Body.Statements.OfType<CommandSyntax>())
        {
            if (!command.NameIs("Name"))
            {
                continue;
            }

            if (command.ValueArguments.FirstOrDefault() is LiteralArgumentSyntax literal)
            {
                return literal.Token;
            }
        }

        return null;
    }
}
