using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の、<c>where optional</c> の制約の使用と、<c>__constraint</c> の対象を検査する (SG0370)。</summary>
/// <remarks><c>is</c> の条件の中と、同じ仮引数にほかの制約があるものは、どの制約がメソッドを提供するかを特定できないため報告しない。</remarks>
internal sealed class SlangOptionalConstraintAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.InvalidConstraintUse];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

            void Report(ShaderSyntaxToken at, string message)
            {
                if (!at.IsMissing && compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidConstraintUse, location, message));
                }
            }

            for (int i = 0; i + 2 < tokens.Length; i++)
            {
                if (tokens[i].Text == "__constraint" && tokens[i + 1].Text == "This" && tokens[i + 2].Kind is ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.EqualsEqualsToken)
                {
                    Report(tokens[i + 1], "__constraint の対象に This は使用できません。This への制約は、インターフェイスの継承の並びに書いてください。");
                }
            }

            if (!tokens.Any(t => t.Text == "optional") || tokens.Any(t => t.Text == "extension"))
            {
                continue;
            }

            foreach (FunctionDeclarationSyntax function in program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>())
            {
                if (function.Body is { } body && tokens.IndexOf(function.NameToken) is var start and >= 0)
                {
                    CheckFunction(program, function, body, [.. tokens.Skip(start).TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken)], Report);
                }
            }
        }
    }

    private static void CheckFunction(
        AnalyzedProgram program,
        FunctionDeclarationSyntax function,
        BlockStatementSyntax body,
        ImmutableArray<ShaderSyntaxToken> header,
        Action<ShaderSyntaxToken, string> report)
    {
        for (int i = 0; i + 4 < header.Length; i++)
        {
            if (header[i].Text != "where" || header[i + 1].Text != "optional" || header[i + 3].Kind != ShaderSyntaxKind.ColonToken)
            {
                continue;
            }

            string type = header[i + 2].Text;
            string requirement = header[i + 4].Text;

            // T に、ほかの制約がある場合。
            if (Enumerable.Range(1, header.Length - 2).Any(k => k != i + 2 && header[k].Text == type && header[k + 1].Kind is ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.EqualsEqualsToken)
                || program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.NameToken?.Text == requirement).ToArray() is not [{ } declared])
            {
                continue;
            }

            HashSet<string> methods = [.. declared.Members.OfType<FunctionDeclarationSyntax>().Select(m => m.Name)];
            HashSet<string> values = [.. function.ParameterList.Where(p => p.Type.Name == type).Select(p => p.Name)];

            foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (call.Target is MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax value } access
                    && values.Contains(value.Name)
                    && methods.Contains(access.Name)
                    && !call.Ancestors().Any(a => a is IfStatementSyntax or ConditionalExpressionSyntax && ChecksType([.. ((ShaderSyntaxNode)a).DescendantTokens()], type, value.Name)))
                {
                    report(access.NameToken, $"{access.Name} を提供する制約 {type} : {requirement} は optional なので、使用する前に if ({type} is {requirement}) で確認してください。");
                }
            }
        }
    }

    /// <summary>型か値を、<c>is</c> か <c>as</c> で確認しているか。</summary>
    private static bool ChecksType(ImmutableArray<ShaderSyntaxToken> tokens, string type, string value)
        => Enumerable.Range(0, Math.Max(tokens.Length - 1, 0)).Any(i => (tokens[i].Text == type || tokens[i].Text == value) && tokens[i + 1].Text is "is" or "as");
}
