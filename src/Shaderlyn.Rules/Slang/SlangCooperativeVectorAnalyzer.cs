using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の <c>CoopVec&lt;T, N&gt;</c> の作成に渡す値の数 (SG0511) と、作成の式を書かずに入れる値 (CF0410) を検査する。</summary>
/// <remarks>標準ライブラリの <c>static_assert</c> で検査されるため、エントリポイントから実行される作成だけが誤りになる。</remarks>
internal sealed class SlangCooperativeVectorAnalyzer : SemanticRuleAnalyzer
{
    private const string TypeName = "CoopVec";

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.ConstructionArgumentCount, HlslRuleDescriptors.ValueNotConvertible];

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

            if (!program.Tree.PreprocessResult.Tokens.Any(t => t.Text == TypeName)
                || root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Name == TypeName))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangExecutedCode? executed = null;

            foreach (Shaderlyn.Core.Syntax.SyntaxNode node in root.DescendantNodesAndSelf())
            {
                if (ImplicitValue(binder, node) is { } implicitValue)
                {
                    if (KindOf(binder, implicitValue) is ShaderNumericKind.Scalar or ShaderNumericKind.Vector && compilation.IsReportable(implicitValue)
                        && implicitValue.GetLocation() is { } at && reported.Add(at))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ValueNotConvertible, at, TypeName, binder.GetEvaluatorFor(implicitValue).Evaluate(implicitValue)!,
                            "CoopVec<T, N>(値) の形で作成してください。"));
                    }

                    continue;
                }

                ImmutableArray<ShaderSyntaxToken> type;
                ExpressionSyntax[] values;
                ShaderSyntaxNode place;

                if (node is InvocationExpressionSyntax { Target: GenericNameExpressionSyntax { Name: TypeName } created } call)
                {
                    (type, values, place) = (created.TypeArguments, [.. call.ArgumentExpressions], call);
                }
                else if (node is VariableDeclaratorSyntax { IsArray: false, Initializer: InitializerListExpressionSyntax list, Parent: VariableDeclarationSyntax { Type: { NameToken.Text: TypeName } declared } })
                {
                    (type, values, place) = (declared.TemplateArguments, [.. list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()], list);
                }
                else
                {
                    continue;
                }

                // 1 つの値は、すべての成分に入る。
                if (values.Length == 0 || type is not [_, { Kind: ShaderSyntaxKind.CommaToken }, { } length]
                    || !int.TryParse(length.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                    || SlangArguments.ExpandsPack(values)
                    || values.Select(v => KindOf(binder, v)).ToArray() is not { } kinds
                    || kinds.Any(k => k is not (ShaderNumericKind.Scalar or ShaderNumericKind.Vector))
                    || !compilation.IsReportable(place)
                    || place.GetLocation() is not { } location)
                {
                    continue;
                }

                // ベクトルを受け取る多重定義は存在しないので、実行されなくても誤りになる。
                if (kinds.Contains(ShaderNumericKind.Vector))
                {
                    if (reported.Add(location))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ConstructionArgumentCount, location,
                            $"CoopVec<{type[0].Text}, {length.Text}> の作成に、ベクトルは渡せません。成分を 1 つずつ渡してください。"));
                    }

                    continue;
                }

                if (values.Length == 1 || values.Length == count || !(executed ??= new(compilation, program)).IsExecuted(place) || !reported.Add(location))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ConstructionArgumentCount, location,
                    $"CoopVec<{type[0].Text}, {length.Text}> の作成に値を {values.Length} 個渡しています。値は 1 個か {count} 個にしてください。"));
            }
        }
    }

    /// <summary>CoopVec の変数に、作成の式を書かずに入れる値。</summary>
    private static ExpressionSyntax? ImplicitValue(ExpressionTypeBinder binder, Shaderlyn.Core.Syntax.SyntaxNode node) => node switch
    {
        VariableDeclaratorSyntax { IsArray: false, Initializer: { } initial and not InitializerListExpressionSyntax, Parent: VariableDeclarationSyntax { Type.NameToken.Text: TypeName } } => initial,
        AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken, Left: IdentifierExpressionSyntax target } assignment
            when binder.ResolveName(target).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type.NameToken.Text: TypeName } } }] => assignment.Right,
        _ => null,
    };

    private static ShaderNumericKind? KindOf(ExpressionTypeBinder binder, ExpressionSyntax value)
        => binder.GetEvaluatorFor(value).Evaluate(value) is { } type && binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) ? shape.Kind : null;
}
