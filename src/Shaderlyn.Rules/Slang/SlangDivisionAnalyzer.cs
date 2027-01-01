using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>整数の 0 での割り算と剰余を検査する (SG0604)。</summary>
/// <remarks>
/// slangc は、定数を伝播したあとに残るスカラーの割り算を誤りにする (E30002)。ループの中の割り算は、最初の繰り返しでの値で判定する。
/// 使用しない値の計算も誤りになるが、ベクトルの割り算は誤りにならない。
/// </remarks>
internal sealed class SlangDivisionAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.DivisionByZero];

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
            CompilationUnitSyntax root = program.Tree.Root;
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangExecutedCode executed = new(compilation, program);
            SlangGenericValues generics = new(compilation, program, executed);

            // int a[N / M] の要素数は、式の構文木を持たない。
            foreach (VariableDeclaratorSyntax variable in root.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.IsArray))
            {
                ImmutableArray<ShaderSyntaxToken> ranks = variable.AllArrayRanks;

                for (int i = 1; i + 2 < ranks.Length; i++)
                {
                    if (ranks[i].Kind is ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken && ranks[i + 2].Kind == ShaderSyntaxKind.CloseBracketToken
                        && HlslConstantEvaluator.FunctionOf(variable) is { GenericParameterTokens.IsDefaultOrEmpty: false }
                        && HlslTokenExpression.Create([ranks[i + 1]], variable, _ => false) is { } length && generics.Of(variable).Any(v => generics.Evaluate(length, v) is { IsInteger: true, Value: 0 }) && compilation.IsReportable(ranks[i]) && ranks[i].GetLocation() is { } place && reported.Add(place))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.DivisionByZero, place, "配列の要素数の計算で、整数を 0 で割っています。"));
                    }
                }
            }

            foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                (ExpressionSyntax Left, ExpressionSyntax Right, ShaderSyntaxToken Operator)? division = node switch
                {
                    BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken } binary => (binary.Left, binary.Right, binary.OperatorToken),
                    AssignmentExpressionSyntax { OperatorToken.Text: "/=" or "%=" } assignment => (assignment.Left, assignment.Right, assignment.OperatorToken),
                    _ => null,
                };

                if (division is not { } found || !compilation.IsReportable(found.Operator) || found.Operator.GetLocation() is not { } location || !IsZero(node, found.Left, found.Right) || !reported.Add(location))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.DivisionByZero, location, found.Operator.Text.StartsWith('/') ? "整数を 0 で割っています。" : "整数を 0 で割った余りを計算しています。"));
            }

            // 型引数の値で割る場合は、0 を渡す呼び出しがあるかを確認する。
            bool IsZero(ShaderSyntaxNode division, ExpressionSyntax left, ExpressionSyntax right)
                => (generics.IsGeneric(right)
                        && (IsInteger(left) || UsesOnlyConstants(left)) && generics.Of(right).Any(v => generics.Evaluate(right, v) is { IsInteger: true, Value: 0 }) && executed.IsKept(division))
                    || (IsInteger(left) && IsInteger(right)
                        && ((generics.Evaluate(right) is { IsInteger: true, Value: 0 } && executed.IsKept(division)) || executed.FirstValueOf(right, division) is { IsInteger: true, Value: 0 }));

            bool IsInteger(ExpressionSyntax expression) => binder.GetEvaluatorFor(expression).Evaluate(expression) is { } type && SlangConstants.IsIntegerType(type);

            // 型引数と整数の定数だけの式。
            bool UsesOnlyConstants(ExpressionSyntax expression) => generics.Of(expression).Any(v => generics.Evaluate(expression, v) is { IsInteger: true });
        }
    }
}
