using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>switch</c> の本体と <c>case</c> の値、<c>break</c>・<c>continue</c> の場所の誤りを報告する (HL0409)。</summary>
/// <remarks>
/// 規則は、DXC 1.10 と FXC 10.1 の結果に基づく。FXC は、構文と <c>case</c> の値の種類のほかは、エントリポイントから到達する関数の、
/// 実行される可能性がある場所だけを検査する。
/// </remarks>
internal sealed class SwitchStatementAnalyzer : HlslNodeAnalyzer
{
    /// <summary>文の並びの実行後に、次の文へ進むか。</summary>
    private enum Flow
    {
        /// <summary>次の文へ進みうる。</summary>
        Continues,

        /// <summary>必ず抜ける。</summary>
        Leaves,

        /// <summary>特定できない。</summary>
        Unknown,
    }

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidSwitchStatement;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case JumpStatementSyntax jump:
                CheckJump(jump, scope);
                break;

            case SwitchLabelStatementSyntax { Parent: not SwitchStatementSyntax } label:
                if (Enclosing(label, isLoop: false) is not { } outer)
                {
                    return;
                }

                bool isOutside = outer is FunctionDeclarationSyntax;
                scope.Report(label, label.Keyword, isOutside ? HlslCompilerSet.Both : HlslCompilerSet.Fxc,
                    isOutside ? $"{label.Keyword.Text} は、switch の本体にだけ書けます。" : $"{label.Keyword.Text} は、switch の本体の直下に書いてください。");
                break;

            case SwitchStatementSyntax statement when !statement.CloseBrace.IsMissing:
                CheckBody(statement, scope);
                CheckValues(statement, scope);
                break;
        }
    }

    /// <summary>囲む <c>switch</c> かループ。どちらにも含まれない場合は関数。</summary>
    /// <returns>見つかったノード。構文を特定できない文に含まれる場合は <see langword="null"/>。</returns>
    private static ShaderSyntaxNode? Enclosing(ShaderSyntaxNode node, bool isLoop)
    {
        for (ShaderSyntaxNode? current = node.Parent as ShaderSyntaxNode; current is not null; current = current.Parent as ShaderSyntaxNode)
        {
            switch (current)
            {
                case ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax when isLoop:
                case SwitchStatementSyntax when !isLoop:
                case FunctionDeclarationSyntax:
                    return current;

                case IncompleteStatementSyntax or IncompleteExpressionSyntax or IncompleteDeclarationSyntax:
                    return null;
            }
        }

        return null;
    }

    private static void CheckJump(JumpStatementSyntax jump, Scope scope)
    {
        string keyword = jump.Keyword.Text;

        if (keyword is not ("break" or "continue") || Enclosing(jump, isLoop: true) is not { } loop || Enclosing(jump, isLoop: false) is not { } selection)
        {
            return;
        }

        bool inLoop = loop is not FunctionDeclarationSyntax;
        bool inSwitch = selection is not FunctionDeclarationSyntax;

        if (!inLoop && (keyword == "continue" || !inSwitch))
        {
            scope.Report(jump, jump.Keyword, IsExecuted(jump, scope) ? HlslCompilerSet.Both : HlslCompilerSet.Dxc,
                keyword == "break" ? "break は、ループか switch の中にだけ書けます。" : "continue は、ループの中にだけ書けます。");
        }
        else if (keyword == "continue" && inSwitch && selection.Ancestors().Contains(loop) && IsExecuted(jump, scope))
        {
            scope.Report(jump, jump.Keyword, HlslCompilerSet.Fxc, "switch の中では、外側のループの continue を使用できません。フラグの変数を使用するか、if に書き換えてください。");
        }
    }

    /// <summary>FXC が検査する場所か。</summary>
    private static bool IsExecuted(ShaderSyntaxNode node, Scope scope)
        => HlslConstantEvaluator.FunctionOf(node) is { } function
           && scope.Compilation.GetReachableFunctions(scope.Program) is { } reachable && reachable.Contains(function)
           && !IndexRangeAnalyzer.IsDead(node, scope.Constants, HlslConstantForm.Propagated)
           && !FollowsJump(node);

    /// <summary>同じブロックの前の文で、必ず抜けるか。</summary>
    private static bool FollowsJump(ShaderSyntaxNode node)
    {
        for (ShaderSyntaxNode child = node; child.Parent is ShaderSyntaxNode parent && child is not FunctionDeclarationSyntax; child = parent)
        {
            ImmutableArray<StatementSyntax> siblings = parent switch
            {
                BlockStatementSyntax block => block.Statements,
                SwitchStatementSyntax selection => selection.Statements,
                _ => [],
            };

            // switch の本体では、間に case があれば実行される。
            if (siblings.TakeWhile(s => !ReferenceEquals(s, child)).Reverse().TakeWhile(s => s is not SwitchLabelStatementSyntax).Any(s => s is JumpStatementSyntax or ReturnStatementSyntax))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>case</c> と文の並びを検査する。</summary>
    private static void CheckBody(SwitchStatementSyntax statement, Scope scope)
    {
        ConditionMap conditions = scope.Compilation.GetConditionMap();
        ImmutableArray<StatementSyntax> body = statement.Statements;

        if (body.IsEmpty)
        {
            scope.Report(statement, statement.SwitchKeyword, HlslCompilerSet.Fxc, "switch の本体に、case か default を書いてください。");
            return;
        }

        if (body[0] is not (SwitchLabelStatementSyntax or IncompleteStatementSyntax) && body[0].FirstToken is { } first)
        {
            scope.Report(body[0], first, HlslCompilerSet.Fxc, "switch の本体の、最初の case より前に文は書けません。");
        }

        if (body[^1] is SwitchLabelStatementSyntax last)
        {
            scope.Report(last, last.Keyword, HlslCompilerSet.Both, $"最後の {last.Keyword.Text} の後ろには、文が必要です。break; を書いてください。");
        }

        CheckInitializers(body, conditions, scope);

        if (body.Any(s => s is IncompleteStatementSyntax) || !IsExecuted(statement, scope) || scope.Constants.Evaluate(statement.Expression) is not null)
        {
            return;
        }

        for (int i = 0; i < body.Length; i++)
        {
            if (body[i] is not SwitchLabelStatementSyntax label || i + 1 == body.Length || body[i + 1] is SwitchLabelStatementSyntax)
            {
                continue;
            }

            int end = i + 1;

            while (end < body.Length && body[end] is not SwitchLabelStatementSyntax)
            {
                end++;
            }

            SymbolCondition present = conditions.GetCondition(label);
            bool isUniform = body[(i + 1)..end].SelectMany(s => s.DescendantNodesAndSelf()).OfType<StatementSyntax>().All(IsPresent) && (end == body.Length || IsPresent(body[end]));

            if (isUniform && Complete(body[(i + 1)..end], scope) == Flow.Continues)
            {
                scope.Report(label, label.Keyword, HlslCompilerSet.Fxc, $"文を書いた {label.Keyword.Text} は、break か return で終える必要があります。");
            }

            bool IsPresent(StatementSyntax other) => present.And(conditions.GetCondition(other).Negate()).IsNever;
        }
    }

    /// <summary>初期化子を持つ変数の宣言より後ろの <c>case</c> を報告する。</summary>
    private static void CheckInitializers(ImmutableArray<StatementSyntax> body, ConditionMap conditions, Scope scope)
    {
        for (int i = 0; i < body.Length; i++)
        {
            if (body[i] is LocalDeclarationStatementSyntax { Declaration: VariableDeclarationSyntax declaration } && !declaration.HasModifier("static")
                && declaration.Variables.FirstOrDefault(v => v.Initializer is not null) is { } variable
                && body.Skip(i + 1).OfType<SwitchLabelStatementSyntax>().FirstOrDefault() is { } label)
            {
                SymbolCondition when = conditions.GetCondition(body[i]).And(conditions.GetCondition(label));

                if (!when.IsNever)
                {
                    scope.Report(label, label.Keyword, HlslCompilerSet.Dxc,
                        $"前の case で初期化している変数 '{variable.Name}' の宣言を、飛び越すことはできません。前の case の文を {{ }} で囲んでください。", when);
                }

                return;
            }
        }
    }

    /// <summary>文の並びの実行後に、次の <c>case</c> へ進むか。</summary>
    private static Flow Complete(IEnumerable<StatementSyntax> statements, Scope scope)
    {
        foreach (StatementSyntax statement in statements)
        {
            Flow flow = Complete(statement, scope);

            if (flow != Flow.Continues)
            {
                return flow;
            }
        }

        return Flow.Continues;
    }

    private static Flow Complete(StatementSyntax statement, Scope scope)
    {
        switch (statement)
        {
            // discard の後ろの文も、FXC は実行されるものとして扱う。
            case JumpStatementSyntax { Keyword.Text: "discard" }:
                return Flow.Continues;

            case JumpStatementSyntax or ReturnStatementSyntax:
                return Flow.Leaves;

            case BlockStatementSyntax block:
                return Complete(block.Statements, scope);

            case IfStatementSyntax branch when scope.Constants.Evaluate(branch.Condition) is not null:
                return Flow.Unknown;

            case IfStatementSyntax branch:
                Flow then = Complete(branch.ThenStatement, scope);
                Flow otherwise = branch.ElseStatement is { } other ? Complete(other, scope) : Flow.Continues;
                return then == Flow.Continues || otherwise == Flow.Continues ? Flow.Continues
                    : then == Flow.Unknown || otherwise == Flow.Unknown ? Flow.Unknown
                    : Flow.Leaves;

            // 実行の回数が決まるループと、内側の switch は、必ず return するかを特定できない。
            case ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax:
                return statement.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or IncompleteStatementSyntax) ? Flow.Unknown : Flow.Continues;

            case IncompleteStatementSyntax:
                return Flow.Unknown;

            default:
                return Flow.Continues;
        }
    }

    /// <summary><c>case</c> の値と、<c>default</c> の数を検査する。</summary>
    private static void CheckValues(SwitchStatementSyntax statement, Scope scope)
    {
        ConditionMap conditions = scope.Compilation.GetConditionMap();
        HlslCompilerSet executed = IsExecuted(statement, scope) ? HlslCompilerSet.Both : HlslCompilerSet.Dxc;
        string? type = scope.Binder.GetEvaluatorFor(statement).Evaluate(statement.Expression);
        bool isDependent = statement.Ancestors().OfType<TemplateDeclarationSyntax>().Any();
        List<(SwitchLabelStatementSyntax Label, double? Value)> seen = [];

        foreach (SwitchLabelStatementSyntax label in statement.Statements.OfType<SwitchLabelStatementSyntax>())
        {
            double? key = null;

            if (label.Value is { } value)
            {
                if (isDependent)
                {
                    continue;
                }

                HlslCompilerSet rejecting = RejectingCompilers(value, label, scope);

                if (rejecting != HlslCompilerSet.None && value.FirstToken is { } at)
                {
                    scope.Report(label, at, rejecting, "case の値は、コンパイル時に決まる整数にしてください。");
                }

                if (rejecting == HlslCompilerSet.Both || scope.Constants.Evaluate(value) is not { Form: not HlslConstantForm.Propagated } constant)
                {
                    continue;
                }

                key = Convert(constant, type);
            }

            foreach ((SwitchLabelStatementSyntax earlier, double? other) in seen.Where(s => s.Value == key))
            {
                SymbolCondition when = conditions.GetCondition(earlier).And(conditions.GetCondition(label));

                if (!when.IsNever)
                {
                    scope.Report(label, label.Keyword, executed,
                        other is null ? "1 つの switch に default は 1 つだけ書けます。" : $"case の値 {other:F0} が、同じ switch の前の case と重複しています。", when);
                    break;
                }
            }

            seen.Add((label, key));
        }
    }

    /// <summary><c>switch</c> の値の型に変換した、<c>case</c> の値。</summary>
    private static double Convert(HlslConstant constant, string? type)
    {
        double truncated = Math.Truncate(constant.Value);
        return type is "int" or "uint" or "dword" && Math.Abs(truncated) < long.MaxValue ? unchecked((uint)(long)truncated) : truncated;
    }

    /// <summary><c>case</c> の値として受け付けないコンパイラ。</summary>
    private static HlslCompilerSet RejectingCompilers(ExpressionSyntax value, SwitchLabelStatementSyntax label, Scope scope)
    {
        HlslCompilerSet rejecting = ArraySizeAnalyzer.RejectingCompilers(value, label, scope);

        if (scope.Binder.GetEvaluatorFor(label).Evaluate(value) is { } type
            && scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
            && shape is { Kind: ShaderNumericKind.Scalar, BaseName: "float" or "half" or "double" or "min16float" or "min10float" or "float16_t" or "float32_t" or "float64_t" })
        {
            rejecting |= HlslCompilerSet.Dxc;
        }

        foreach (ShaderSyntaxNode node in value.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
        {
            rejecting |= node switch
            {
                ConditionalExpressionSyntax => HlslCompilerSet.Fxc,
                InvocationExpressionSyntax { TargetName: { } name } when !scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsDefaultOrEmpty => HlslCompilerSet.Both,
                _ => HlslCompilerSet.None,
            };
        }

        return rejecting;
    }
}
