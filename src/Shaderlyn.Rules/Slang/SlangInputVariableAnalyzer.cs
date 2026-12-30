using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>GLSL の書き方の <c>interpolateAtCentroid</c>・<c>interpolateAtSample</c>・<c>interpolateAtOffset</c> に渡した、入力の変数でない値を検査する (SG0513)。</summary>
/// <remarks>slangc 2026.19 (E31208) は、関数の外の <c>in</c> の変数の名前を直接書いた場合だけ受け付ける。成分・配列の要素・エントリポイントの仮引数は渡せない。</remarks>
internal sealed class SlangInputVariableAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.InputVariableRequired];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (call.TargetName is not ("interpolateAtCentroid" or "interpolateAtSample" or "interpolateAtOffset")
                    || !compilation.GetFunctionDeclarations(call.TargetName, program).IsEmpty
                    || call.ArgumentExpressions.FirstOrDefault() is not { } argument
                    || IsInput(argument)
                    || !compilation.IsReportable(argument) || argument.GetLocation() is not { } location || !reported.Add(location))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InputVariableRequired, location, call.TargetName));
            }

            // 解決できない名前は、宣言が存在しない名前として報告される。
            bool IsInput(ExpressionSyntax argument) => argument switch
            {
                ParenthesizedExpressionSyntax parenthesized => IsInput(parenthesized.Expression),
                IdentifierExpressionSyntax identifier => binder.ResolveName(identifier) is { Candidates: { IsDefaultOrEmpty: false } candidates }
                    ? candidates.Any(c => c.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax } declaration } && declaration.HasModifier("in"))
                    : !IsBlockMember(program, identifier.Name),
                _ => false,
            };
        }
    }

    /// <summary><c>in B { … };</c> のブロックのメンバーか。</summary>
    private static bool IsBlockMember(AnalyzedProgram program, string name)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Text == "in" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i + 2].Kind == ShaderSyntaxKind.OpenBraceToken
                && tokens.Skip(i + 3).TakeWhile(t => t.Kind != ShaderSyntaxKind.CloseBraceToken).Any(t => t.Text == name))
            {
                return true;
            }
        }

        return false;
    }
}
