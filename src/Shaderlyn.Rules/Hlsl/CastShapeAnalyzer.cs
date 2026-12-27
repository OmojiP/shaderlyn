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

/// <summary>変換できない形への明示的な型変換を報告する (HL0363)。</summary>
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
        Dictionary<AnalyzedProgram, HlslAggregateTypes> typesOf = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not CastExpressionSyntax cast
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(cast))
            {
                continue;
            }

            if (!typesOf.TryGetValue(program, out HlslAggregateTypes? types))
            {
                typesOf.Add(program, types = new HlslAggregateTypes(compilation, program));
            }

            // 成分の数が不足する配列と構造体の型変換は、配列の長さが構成によって異なる場合、値の構成ごとに報告する。
            IReadOnlyList<(SymbolCondition When, (HlslValueType Source, HlslValueType Target) Found)> lacking = types.Find(
                cast,
                () => types.TypeOf(cast.Operand) is { } from && types.Declared(cast.Type.Name, cast.Type.ArrayRanks) is var to && types.LacksComponents(from, to)
                    ? [(from, to)]
                    : Array.Empty<(HlslValueType, HlslValueType)>());

            if (lacking.Count > 0)
            {
                if (cast.Type.GetLocation() is { } at)
                {
                    foreach ((SymbolCondition when, (HlslValueType from, HlslValueType to)) in lacking)
                    {
                        Report(cast, program, when, at, $"{from} の値は {to} に型変換できません。値の成分の数が不足しています。");
                    }
                }

                continue;
            }

            if (types.TypeOf(cast.Operand) is not { } sourceValue)
            {
                continue;
            }

            HlslValueType targetValue = types.Declared(cast.Type.Name, cast.Type.ArrayRanks);
            HlslCompilerSet rejecting = HlslCompilerSet.None;

            if (types.TruncatesMatrix(sourceValue, targetValue))
            {
                if (HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Fxc) && cast.Type.GetLocation() is { } truncated)
                {
                    Report(cast, program, SymbolCondition.Always, truncated,
                        $"{sourceValue} の値は {targetValue} に型変換できません。行列の成分を減らす型変換はできません。{HlslCompilerSet.Fxc.Suffix(HlslCompilerSets.Of(language))}");
                }

                continue;
            }

            if (types.ExceedsMatrix(sourceValue, targetValue))
            {
                // 列が 1 つの行列への変換は、コードの生成で失敗するので、エントリポイントから到達する関数の中だけで誤りになる。
                if (HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Fxc)
                    && cast.Type.GetLocation() is { } exceeding
                    && (!compilation.TypeSystem.TryDescribeNumeric(targetValue.Name, out ShaderNumericShape narrow) || narrow.Columns > 1 || fxc.IsCompiled(program, cast)))
                {
                    Report(cast, program, SymbolCondition.Always, exceeding,
                        $"{sourceValue} の値は {targetValue} に型変換できません。値の成分の数が、行列の成分の数より多くなっています。{HlslCompilerSet.Fxc.Suffix(HlslCompilerSets.Of(language))}");
                }

                continue;
            }

            if (sourceValue.IsArray
                || targetValue.IsArray
                || !compilation.TypeSystem.TryDescribeNumeric(targetValue.Name, out ShaderNumericShape target)
                || !compilation.TypeSystem.TryDescribeNumeric(sourceValue.Name, out ShaderNumericShape source))
            {
                continue;
            }
            else if (!HlslConversion.IsConvertible(source, target, exact: false))
            {
                rejecting = HlslCompilerSet.Both;
            }
            else if (RejectedOnlyByFxc(target, source) && fxc.IsCompiled(program, cast))
            {
                rejecting = HlslCompilerSet.Fxc;
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            if ((rejecting & compilers) == HlslCompilerSet.None
                || cast.Type.GetLocation() is not { } location)
            {
                continue;
            }

            Report(cast, program, SymbolCondition.Always, location, $"{sourceValue} の値は {targetValue} に型変換できません。{targetValue}(…) に成分を指定して作成してください。{rejecting.Suffix(compilers)}");
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }

        void Report(CastExpressionSyntax cast, AnalyzedProgram program, SymbolCondition assumed, Location location, string message)
        {
            if (assumed.IsAlways && reported.Contains(location))
            {
                return;
            }

            // 定義ごとに複製した文・関数の中なら、その複製の構成のときの誤りである。構成を添えて、複製をまたいで条件の和をとる。
            if (!assumed.IsAlways || conditions.GetCopyCondition(cast) is not null)
            {
                reported.AddConditional(
                    program,
                    cast,
                    assumed,
                    HlslRuleDescriptors.InvalidCastShape,
                    location,
                    message,
                    when => [ConditionalReports.Describe(when) + message]);
                return;
            }

            reported.Add(location);
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidCastShape, location, message));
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
