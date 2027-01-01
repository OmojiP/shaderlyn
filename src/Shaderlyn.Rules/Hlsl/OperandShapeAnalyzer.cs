using System.Collections.Frozen;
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

/// <summary>二項演算子の両辺か、条件演算子の条件と値が、形を一致させられないベクトルと行列である式を報告する (HL0504)。</summary>
/// <remarks>
/// 形を一致させる方法は <see cref="HlslConversion.CombineOperandShapes"/> の規則による。
/// FXC は、列が 1 つの行列 (<c>float2x1</c> など) とそれより長いベクトルの組も、エントリポイントから到達する関数の中でだけ誤りにする。DXC は受け付ける。
/// <c>&amp;&amp;</c>・<c>||</c> は、HLSL 2021 ではベクトルに使用できず HL0349 が報告するため対象にしない。
/// </remarks>
internal sealed class OperandShapeAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>両辺の形を一致させる演算子。</summary>
    private static readonly FrozenSet<string> Operators = new[]
    {
        "+", "-", "*", "/", "%", "<", ">", "<=", ">=", "==", "!=", "&", "|", "^", "<<", ">>",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.OperandShapeMismatch];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        FxcReachability fxc = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is ConditionalExpressionSyntax conditional && program.Tree.Language is HlslLanguageOptions options && compilation.IsReportable(conditional))
            {
                CheckConditional(conditional, options, compilation, program, reported);
                continue;
            }

            if (node is not BinaryExpressionSyntax binary
                || !Operators.Contains(binary.OperatorToken.Text)
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(binary))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(binary);

            if (evaluator.Evaluate(binary.Left) is not { } leftType
                || evaluator.Evaluate(binary.Right) is not { } rightType
                || !compilation.TypeSystem.TryDescribeNumeric(leftType, out ShaderNumericShape left)
                || !compilation.TypeSystem.TryDescribeNumeric(rightType, out ShaderNumericShape right))
            {
                continue;
            }

            HlslCompilerSet rejecting = HlslCompilerSet.None;

            if (HlslConversion.CombineOperandShapes(left, right) is null)
            {
                rejecting = HlslCompilerSet.Both;
            }
            else if ((IsLongerThanColumn(left, right) || IsLongerThanColumn(right, left)) && fxc.IsCompiled(program, binary))
            {
                rejecting = HlslCompilerSet.Fxc;
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            if ((rejecting & compilers) == HlslCompilerSet.None
                || binary.OperatorToken.GetLocation() is not { } location
                || reported.Contains(location))
            {
                continue;
            }

            string message = $"{leftType} と {rightType} は形を一致させられないため、演算子 '{binary.OperatorToken.Text}' は使用できません。"
                + $"成分を選んで両辺の形を一致させてください。{rejecting.Suffix(compilers)}";

            // 定義ごとに複製した文・関数の中なら、その複製の構成のときの誤りである。構成を添えて、複製をまたいで条件の和をとる。
            if (conditions.GetCopyCondition(binary) is not null)
            {
                reported.AddConditional(
                    program,
                    binary,
                    SymbolCondition.Always,
                    HlslRuleDescriptors.OperandShapeMismatch,
                    location,
                    message,
                    when => [ConditionalReports.Describe(when) + message]);
                continue;
            }

            reported.Add(location);
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.OperandShapeMismatch, location, message));
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>条件演算子の、条件と結果の形を検査する。</summary>
    /// <remarks>ベクトルの条件を使用できない HLSL 2021 以降の DXC では HL0349 が報告するため、FXC と HLSL 2018 以前の DXC だけを対象にする。</remarks>
    private static void CheckConditional(ConditionalExpressionSyntax conditional, HlslLanguageOptions language, ShaderCompilation compilation, AnalyzedProgram program, ReportedLocations reported)
    {
        ExpressionTypeEvaluator evaluator = compilation.GetExpressionTypeBinder(program).GetEvaluatorFor(conditional);

        if (ShapeOf(conditional.WhenTrue) is not { } first || ShapeOf(conditional.WhenFalse) is not { } second)
        {
            return;
        }

        HlslCompilerSet rejecting = HlslCompilerSet.None;
        string message = string.Empty;

        if (HlslConversion.CombineOperandShapes(first, second) is not { } result)
        {
            rejecting = HlslCompilerSet.Both;
            message = "条件演算子 (?:) の 2 つの値の形を一致させられません。成分を選んで形を一致させてください。";
        }
        else if (ShapeOf(conditional.Condition) is { } condition
                 && !IsSingle(condition) && !IsSingle(result)
                 && (condition.Rows != result.Rows || condition.Columns != result.Columns))
        {
            rejecting = HlslCompilerSet.Fxc | (language.Dialects.Any(d => d.Compiler == HlslCompiler.Dxc && d.LanguageVersion < HlslLanguageVersion.Hlsl2021) ? HlslCompilerSet.Dxc : HlslCompilerSet.None);
            message = $"条件演算子 (?:) の条件 ({Describe(condition)}) と値 ({Describe(result)}) の成分の数が一致しません。条件と値の成分の数を一致させてください。";
        }

        HlslCompilerSet compilers = HlslCompilerSets.Of(language);

        if ((rejecting & compilers) == HlslCompilerSet.None || conditional.QuestionToken.GetLocation() is not { } location)
        {
            return;
        }

        message += rejecting.Suffix(compilers);
        reported.AddConditional(program, conditional, SymbolCondition.Always, HlslRuleDescriptors.OperandShapeMismatch, location, message, when => [ConditionalReports.Describe(when) + message]);

        ShaderNumericShape? ShapeOf(ExpressionSyntax expression)
            => evaluator.Evaluate(expression) is { } type && compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) ? shape : null;

        static bool IsSingle(ShaderNumericShape shape) => shape.Rows * shape.Columns == 1;

        static string Describe(ShaderNumericShape shape) => shape.Kind == ShaderNumericKind.Matrix ? $"{shape.BaseName}{shape.Rows}x{shape.Columns}" : $"{shape.BaseName}{shape.Columns}";
    }

    /// <summary><paramref name="vector"/> が、列が 1 つで 2 行以上の行列 <paramref name="column"/> の行より多い成分を持つベクトルか。</summary>
    /// <param name="vector">ベクトルの形。</param>
    /// <param name="column">行列の形。</param>
    /// <returns>当てはまるなら <see langword="true"/>。FXC だけが誤りにする組である。</returns>
    private static bool IsLongerThanColumn(ShaderNumericShape vector, ShaderNumericShape column)
        => vector.Kind == ShaderNumericKind.Vector
           && column.Kind == ShaderNumericKind.Matrix
           && column.Columns == 1
           && column.Rows > 1
           && column.Rows < vector.Columns;
}
