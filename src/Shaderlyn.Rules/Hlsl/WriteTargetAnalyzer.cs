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

/// <summary>書き込めない先 (const の変数・定数バッファの変数・読み取り専用の資源の要素・演算の結果など) への書き込みを報告する (HL0505)。</summary>
/// <remarks>
/// 代入・複合代入・増減と、<c>out</c> / <c>inout</c> の仮引数に渡す実引数を対象にする。
/// 演算や呼び出しの結果を <c>out</c> の仮引数に渡す呼び出しは CF0403 が報告する。
/// </remarks>
internal sealed class WriteTargetAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.NotWritableTarget];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        Dictionary<AnalyzedProgram, HlslWriteTarget> targets = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not (AssignmentExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or InvocationExpressionSyntax)
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(node))
            {
                continue;
            }

            if (!targets.TryGetValue(program, out HlslWriteTarget? target))
            {
                target = targets[program] = new HlslWriteTarget(compilation, program);
            }

            switch (node)
            {
                case AssignmentExpressionSyntax assignment:
                    Check(assignment.Left, assignment.OperatorToken.Kind == ShaderSyntaxKind.EqualsToken ? null : assignment.Right);
                    break;

                case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix:
                    Check(prefix.Operand, null);
                    break;

                case PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } postfix:
                    Check(postfix.Operand, null);
                    break;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax method } call:
                    ExpressionSyntax[] passed = [.. call.ArgumentExpressions];

                    // メソッドと名前空間の関数では、FXC だけが書き込めない変数を誤りにする。
                    if (HlslMemberCall.Find(compilation, program, call) is { } member)
                    {
                        for (int i = 0; i < passed.Length; i++)
                        {
                            if (member.Declarations.All(d => d.ParameterList.ElementAtOrDefault(i) is { } parameter && CallCompatibility.IsWriteback(parameter)))
                            {
                                Check(passed[i], null, argument: true, HlslCompilerSet.Fxc);
                            }
                        }

                        break;
                    }

                    MethodOverload[] overloads = FindMethodOverloads(compilation, program, method, passed.Length);

                    for (int i = 0; i < passed.Length; i++)
                    {
                        if (overloads.Length > 0 && overloads.All(o => o.Parameters[i].Usage == IntrinsicParameterUsage.Out))
                        {
                            Check(passed[i], null, argument: true);
                        }
                    }

                    break;

                case InvocationExpressionSyntax { TargetName: { } name } invocation:
                    ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];

                    for (int i = 0; i < arguments.Length; i++)
                    {
                        if (IsWrittenArgument(compilation, program, invocation, name, arguments.Length, i))
                        {
                            Check(arguments[i], null, argument: true);
                        }
                    }

                    break;
            }

            void Check(ExpressionSyntax expression, ExpressionSyntax? operand, bool argument = false, HlslCompilerSet checking = HlslCompilerSet.Both)
            {
                HlslCompilerSet compilers = HlslCompilerSets.Of(language);

                if (target.Describe(expression, operand) is not { } problem
                    || (argument && problem.IsValue)
                    || (problem.Rejecting & checking & compilers) == HlslCompilerSet.None
                    || expression.GetLocation() is not { } location
                    || reported.Contains(location))
                {
                    return;
                }

                string message = problem.Message + (problem.Rejecting & checking).Suffix(compilers);

                if (conditions.GetCopyCondition(expression) is not null)
                {
                    reported.AddConditional(
                        program,
                        expression,
                        SymbolCondition.Always,
                        HlslRuleDescriptors.NotWritableTarget,
                        location,
                        message,
                        when => [ConditionalReports.Describe(when) + message]);
                    return;
                }

                reported.Add(location);
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.NotWritableTarget, location, message));
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>代入・増減・呼び出しが値を書き込む式。</summary>
    internal static IEnumerable<ExpressionSyntax> FindWritten(ShaderCompilation compilation, AnalyzedProgram program, ShaderSyntaxNode node)
    {
        switch (node)
        {
            case AssignmentExpressionSyntax assignment:
                return [assignment.Left];

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix:
                return [prefix.Operand];

            case PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } postfix:
                return [postfix.Operand];

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax method } call:
                ExpressionSyntax[] passed = [.. call.ArgumentExpressions];

                if (HlslMemberCall.Find(compilation, program, call) is { } member)
                {
                    return passed.Where((_, i) => member.Declarations.All(d => d.ParameterList.ElementAtOrDefault(i) is { } parameter && CallCompatibility.IsWriteback(parameter)));
                }

                MethodOverload[] overloads = FindMethodOverloads(compilation, program, method, passed.Length);
                return passed.Where((_, i) => overloads.Length > 0 && overloads.All(o => o.Parameters[i].Usage == IntrinsicParameterUsage.Out));

            case InvocationExpressionSyntax { TargetName: { } name } call:
                ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];
                return arguments.Where((_, i) => IsWrittenArgument(compilation, program, call, name, arguments.Length, i));

            default:
                return [];
        }
    }

    /// <summary>リソースのメソッドの多重定義のうち、引数の数が同じもの。</summary>
    private static MethodOverload[] FindMethodOverloads(ShaderCompilation compilation, AnalyzedProgram program, MemberAccessExpressionSyntax method, int count)
        => compilation.GetExpressionTypeBinder(program).GetEvaluatorFor(method).Evaluate(method.Target) is { } owner
           && HlslMethodSignatures.Types.TryGetValue(owner, out var methods)
           && methods.TryGetValue(method.Name, out MethodOverload[]? overloads)
            ? [.. overloads.Where(o => o.Parameters.Length == count)]
            : [];

    /// <summary>呼び出しが、実引数に値を書き込むか。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">呼び出しのある木。</param>
    /// <param name="invocation">呼び出し。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="count">実引数の数。</param>
    /// <param name="index">何番目の実引数か。</param>
    /// <returns>個数の合うどの多重定義でも書き込むなら <see langword="true"/>。</returns>
    private static bool IsWrittenArgument(ShaderCompilation compilation, AnalyzedProgram program, InvocationExpressionSyntax invocation, string name, int count, int index)
    {
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        if (binder.CallsNonGlobalFunction(invocation, name) || binder.TryGetTemplateFunctions(name, out _) || compilation.MayLackOverloadsOf(name, invocation))
        {
            return false;
        }

        ParameterSyntax[][] user =
        [
            .. compilation.GetFunctionDeclarations(name, program)
                .Select(f => f.ParameterList.ToArray())
                .Where(p => CallCompatibility.AcceptsArgumentCount([.. p], count)),
        ];

        IntrinsicOverload[] intrinsic = HlslIntrinsicSignatures.Functions.TryGetValue(name, out IntrinsicOverload[]? overloads)
            ? [.. overloads.Where(o => o.Parameters.Length == count)]
            : [];

        return user.Length + intrinsic.Length > 0
               && user.All(p => index < p.Length && CallCompatibility.IsWriteback(p[index]))
               && intrinsic.All(o => o.Parameters[index].Usage is IntrinsicParameterUsage.Out or IntrinsicParameterUsage.InOut
                                     || (o.Parameters[index].Usage == IntrinsicParameterUsage.Ref && name.StartsWith("Interlocked", StringComparison.Ordinal)));
    }
}
