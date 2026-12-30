using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>if・while・do・for の条件と switch の値が、スカラーでない文を報告する (HL0506)。</summary>
/// <remarks>規則は DXC 1.10 と FXC 10.1 の実測に基づく。値の型を特定できない場合は報告しない。</remarks>
internal sealed class ConditionTypeAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.NonScalarCondition];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            (ExpressionSyntax? value, string statement) = node switch
            {
                IfStatementSyntax s => (s.Condition, "if"),
                WhileStatementSyntax s => (s.Condition, "while"),
                DoWhileStatementSyntax s => (s.Condition, "do-while"),
                ForStatementSyntax s => (s.Condition, "for"),
                SwitchStatementSyntax s => (s.Expression, "switch"),
                _ => ((ExpressionSyntax?)null, string.Empty),
            };

            if (value is null
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(value)
                || value.FirstToken?.GetLocation() is not { } location
                || reported.Contains(location)
                || IsReportedAsLogicalOperator(program, value))
            {
                continue;
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(value);
            string? type = value is ConditionDeclarationExpressionSyntax { Declaration: var declaration } ? declaration.Type.Name : evaluator.Evaluate(value);
            bool isArray = type is null && evaluator.IsArray(value);

            if (type is not null || isArray)
            {
                string? found = isArray
                    ? $"{Subject(statement)}に配列は使用できません。スカラーの値を使用してください。"
                    : Describe(compilation, binder, statement, type!, compilers);

                if (found is not { } message)
                {
                    continue;
                }

                if (conditions.GetCopyCondition(value) is not null)
                {
                    reported.AddConditional(
                        program, value, SymbolCondition.Always, HlslRuleDescriptors.NonScalarCondition, location, message, when => [ConditionalReports.Describe(when) + message]);
                    continue;
                }

                reported.Add(location);
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.NonScalarCondition, location, message));
                continue;
            }

            // 変数の型が構成によって変わる場合は、構成ごとに確認する。
            foreach (SymbolCondition assumption in binder.EnumerateAssumptions(value, [value], conditions))
            {
                if (binder.GetEvaluatorFor(value, assumption, conditions).Evaluate(value) is { } assumed
                    && Describe(compilation, binder, statement, assumed, compilers) is { } conditional)
                {
                    reported.AddConditional(
                        program, value, assumption, HlslRuleDescriptors.NonScalarCondition, location, conditional, when => [ConditionalReports.Describe(when) + conditional], withTreeConfiguration: false);
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>HLSL 2021 で使用できない論理演算子の式か。その誤りは HL0349 が報告する。</summary>
    private static bool IsReportedAsLogicalOperator(AnalyzedProgram program, ExpressionSyntax value) => value switch
    {
        ParenthesizedExpressionSyntax { Expression: { } inner } => IsReportedAsLogicalOperator(program, inner),
        BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken }
            => !program.Tree.Hlsl().Features.VectorLogicalOperators,
        _ => false,
    };

    private static string Subject(string statement) => statement == "switch" ? "switch の値" : $"{statement} の条件";

    /// <summary>値の型を使用できなければ、報告する文を返す。</summary>
    private static string? Describe(ShaderCompilation compilation, ExpressionTypeBinder binder, string statement, string type, HlslCompilerSet compilers)
    {
        bool isSwitch = statement == "switch";
        string subject = Subject(statement);

        if (compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
        {
            if (shape.Rows * shape.Columns == 1)
            {
                // DXC は、1 成分のベクトルと行列も switch の値として受け付けない。
                bool scalar = shape.Kind == ShaderNumericKind.Scalar;
                return isSwitch && !scalar && compilers.HasFlag(HlslCompilerSet.Dxc)
                    ? $"{subject}に {type} は使用できません。スカラーの整数を使用してください。" + HlslCompilerSet.Dxc.Suffix(compilers)
                    : null;
            }

            return isSwitch
                ? $"{subject}に {type} は使用できません。スカラーの整数を使用してください。"
                : $"{subject}に {type} は使用できません。条件はスカラーにする必要があります。成分をまとめて判定する場合は any() か all() を使用してください。";
        }

        return binder.IsStructType(type)
            ? $"{subject}に構造体 ({type}) は使用できません。スカラーの値を使用してください。"
            : type.Split('<')[0].Trim() is var name && (ResourceElementTypeAnalyzer.IsResource(name) || name is "ConstantBuffer" or "TextureBuffer" or "__builtin_LinAlgMatrix")
                ? $"{subject}に {type} は使用できません。スカラーの値を使用してください。"
                : null;
    }
}
