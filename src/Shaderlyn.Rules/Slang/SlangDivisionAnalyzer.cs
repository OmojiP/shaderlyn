using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>整数の 0 での割り算と剰余を検査する (SG0387)。</summary>
/// <remarks>slangc は、定数を伝播したあとに残るスカラーの割り算を誤りにする (E30002)。使用しない値の計算も誤りになるが、ベクトルの割り算は通る。</remarks>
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
            HlslConstantEvaluator evaluator = new(compilation, program, new HlslAggregateTypes(compilation, program));
            ILookup<string, GenericNameExpressionSyntax>? instances = null;

            // int a[N / M] の要素数は、式の構文木を持たない。
            foreach (VariableDeclaratorSyntax variable in root.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.IsArray))
            {
                ImmutableArray<ShaderSyntaxToken> ranks = variable.AllArrayRanks;

                for (int i = 1; i + 2 < ranks.Length; i++)
                {
                    if (ranks[i].Kind is ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken && ranks[i + 2].Kind == ShaderSyntaxKind.CloseBracketToken
                        && HlslConstantEvaluator.FunctionOf(variable) is { GenericParameterTokens: { IsDefaultOrEmpty: false } generics } owner
                        && IsZeroArgument(owner, generics, ranks[i + 1].Text) && compilation.IsReportable(ranks[i]) && ranks[i].GetLocation() is { } place && reported.Add(place))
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

                if (division is not { } found || !compilation.IsReportable(found.Operator) || found.Operator.GetLocation() is not { } location || !IsZero(found.Left, found.Right) || MayBeRemoved(node) || !reported.Add(location))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.DivisionByZero, location, found.Operator.Text.StartsWith('/') ? "整数を 0 で割っています。" : "整数を 0 で割った余りを計算しています。"));
            }

            bool IsZero(ExpressionSyntax left, ExpressionSyntax right)
            {
                if (HlslConstantEvaluator.FunctionOf(right) is { GenericParameterTokens: { IsDefaultOrEmpty: false } parameters } function)
                {
                    return IsGenericZero(function, parameters, right);
                }

                return IsInteger(left) && IsInteger(right) && evaluator.Evaluate(right) is { IsInteger: true, Value: 0 };
            }

            bool IsInteger(ExpressionSyntax expression) => binder.GetEvaluatorFor(expression).Evaluate(expression) is { } type && SlangConstants.IsIntegerType(type);

            // int f<int N>() { return 5 / N; } を f<0>() と呼び出す場合。
            bool IsGenericZero(FunctionDeclarationSyntax function, ImmutableArray<ShaderSyntaxToken> parameters, ExpressionSyntax right)
            {
                if (right is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "int" or "uint" } } conversion && conversion.ArgumentExpressions.ToArray() is [var inner])
                {
                    right = inner;
                }

                return right is IdentifierExpressionSyntax { Name: var name } && IsZeroArgument(function, parameters, name);
            }

            bool IsZeroArgument(FunctionDeclarationSyntax function, ImmutableArray<ShaderSyntaxToken> parameters, string name)
            {
                if (root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Count(f => f.Name == function.Name) != 1)
                {
                    return false;
                }

                int position = 0;

                foreach (ShaderSyntaxToken token in parameters)
                {
                    if (token.Text == name)
                    {
                        break;
                    }

                    position += token.Kind == ShaderSyntaxKind.CommaToken ? 1 : 0;
                }

                instances ??= root.DescendantNodesAndSelf().OfType<GenericNameExpressionSyntax>().ToLookup(g => g.Name);
                return parameters.Any(t => t.Text == name)
                       && instances[function.Name].Any(g => g.TypeArguments.Length > position * 2 && (g.TypeArguments.Length == (position * 2) + 1 || g.TypeArguments[(position * 2) + 1].Kind == ShaderSyntaxKind.CommaToken)
                                                            && g.TypeArguments[position * 2].Text is "0" or "0u" or "false" && !MayBeRemoved(g));
            }

            // 条件が定数の分岐と、return の後ろの文は、検査の前に取り除かれる場合がある。
            bool MayBeRemoved(ShaderSyntaxNode node)
            {
                Shaderlyn.Core.Syntax.SyntaxNode child = node;

                foreach (Shaderlyn.Core.Syntax.SyntaxNode parent in node.Ancestors())
                {
                    bool removed = parent switch
                    {
                        IfStatementSyntax branch => branch.Condition != child && IsFixed(branch.Condition),
                        ConditionalExpressionSyntax conditional => conditional.Condition != child && IsFixed(conditional.Condition),
                        BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken } logical => logical.Right == child && IsFixed(logical.Left),
                        ForStatementSyntax { Condition: { } condition } => condition != child && evaluator.Evaluate(condition) is { Value: 0 },
                        WhileStatementSyntax loop => loop.Condition != child && IsFixed(loop.Condition),
                        SwitchStatementSyntax => true,
                        BlockStatementSyntax block => block.Statements.TakeWhile(s => s != child).Any(s => s is ReturnStatementSyntax or JumpStatementSyntax),
                        _ => false,
                    };

                    if (removed)
                    {
                        return true;
                    }

                    child = parent;
                }

                return false;
            }

            // ジェネリックの引数による条件 (if (N != 0) など) も、特殊化した後に定数になる。
            bool IsFixed(ExpressionSyntax condition)
                => evaluator.Evaluate(condition) is not null
                   || (HlslConstantEvaluator.FunctionOf(condition) is { GenericParameterTokens: { IsDefaultOrEmpty: false } parameters }
                       && condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => parameters.Any(p => p.Text == i.Name)));
        }
    }
}
