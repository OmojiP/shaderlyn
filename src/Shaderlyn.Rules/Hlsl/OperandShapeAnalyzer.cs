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

/// <summary>二項演算子の両辺が、揃えられない形のベクトルと行列である式を報告する (HL0364)。</summary>
/// <remarks>
/// 揃え方は <see cref="HlslConversion.CombineOperandShapes"/> の規則による。
/// FXC は、列が 1 つの行列 (<c>float2x1</c> など) とそれより長いベクトルの組も、エントリポイントから到達する関数の中でだけ誤りにする。DXC は受け付ける。
/// <c>&amp;&amp;</c>・<c>||</c> は、HLSL 2021 ではベクトルに使用できず HL0349 が報告するため対象にしない。
/// </remarks>
internal sealed class OperandShapeAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>両辺の形を揃える演算子。</summary>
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

            string message = $"{leftType} と {rightType} は形を揃えられないため、演算子 '{binary.OperatorToken.Text}' は使用できません。"
                + $"成分を選んで両辺の形を揃えてください。{rejecting.Suffix(compilers)}";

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
