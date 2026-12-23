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

/// <summary>数値型の値を、変換できない形の数値型へ明示的に型変換している式を報告する (HL0363)。</summary>
/// <remarks>
/// 明示的な型変換で変換できる形は、暗黙の変換 (<see cref="HlslConversion"/>) と同じである。DXC 1.10 と FXC 10.1 で、成分が 1 から 4 のすべての形の組を確認した。
/// FXC は、列が 1 つの行列 (<c>float2x1</c> など) をそれより長いベクトルから作る変換を、エントリポイントから到達する関数の中でだけ誤りにする。DXC は受け付ける。
/// </remarks>
internal sealed class CastShapeAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidCastShape];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        FxcReachability fxc = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not CastExpressionSyntax cast
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(cast)
                || !compilation.TypeSystem.TryDescribeNumeric(cast.Type.Name, out ShaderNumericShape target))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(cast);

            if (evaluator.Evaluate(cast.Operand) is not { } sourceType
                || !compilation.TypeSystem.TryDescribeNumeric(sourceType, out ShaderNumericShape source))
            {
                continue;
            }

            HlslCompilerSet rejecting = HlslCompilerSet.None;

            if (!HlslConversion.IsConvertible(source, target, exact: false))
            {
                rejecting = HlslCompilerSet.Both;
            }
            else if (RejectedOnlyByFxc(target, source) && fxc.IsCompiled(program, cast))
            {
                rejecting = HlslCompilerSet.Fxc;
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            if ((rejecting & compilers) == HlslCompilerSet.None
                || cast.Type.GetLocation() is not { } location
                || reported.Contains(location))
            {
                continue;
            }

            string targetType = cast.Type.Name;
            string message = $"{sourceType} の値は {targetType} に型変換できません。{targetType}(…) に成分を指定して作成してください。{rejecting.Suffix(compilers)}";

            // 定義ごとに複製した文・関数の中なら、その複製の構成のときの誤りである。構成を添えて、複製をまたいで条件の和をとる。
            if (conditions.GetCopyCondition(cast) is not null)
            {
                reported.AddConditional(
                    program,
                    cast,
                    SymbolCondition.Always,
                    HlslRuleDescriptors.InvalidCastShape,
                    location,
                    message,
                    when => [ConditionalReports.Describe(when) + message]);
                continue;
            }

            reported.Add(location);
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidCastShape, location, message));
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>DXC は受け付け、FXC だけが誤りにする型変換か (長いベクトルから列が 1 つの行列への変換)。</summary>
    /// <param name="target">変換先の形。</param>
    /// <param name="source">変換する値の形。</param>
    /// <returns>FXC だけが誤りにするなら <see langword="true"/>。</returns>
    private static bool RejectedOnlyByFxc(ShaderNumericShape target, ShaderNumericShape source)
        => target.Kind == ShaderNumericKind.Matrix
           && source.Kind == ShaderNumericKind.Vector
           && target.Columns == 1
           && target.Rows > 1
           && target.Rows < source.Columns;
}
