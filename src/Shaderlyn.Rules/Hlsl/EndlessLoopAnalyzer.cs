using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>条件が真のまま変わらず、抜ける文も存在しないループを報告する (HL0605)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 の結果に基づく。<c>discard</c> は、ループを抜ける文として扱われない。</remarks>
internal sealed class EndlessLoopAnalyzer : HlslNodeAnalyzer
{
    private static readonly ConditionalWeakTable<ShaderCompilation, HlslOutputUse> Outputs = [];

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.EndlessLoop;

    /// <inheritdoc/>
    protected override bool IsDxilOnly => true;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (HlslLoop.Create(node) is not { } loop
            || (loop.Condition is null && node is not ForStatementSyntax)
            || !loop.IsReached(scope))
        {
            return;
        }

        StatementSyntax[] exits = [.. loop.Exits(scope)];

        if (exits.Any(e => !IndexRangeAnalyzer.IsDead(e, scope.Constants, HlslConstantForm.Propagated)))
        {
            return;
        }

        // DXC は、変数の値から実行されないと決まる break と return も取り除く。
        HlslCompilerSet endless = exits.Length == 0 ? HlslCompilerSet.Both : HlslCompilerSet.Dxc;
        string reason = "ループの条件が常に真で";

        if (loop.Condition is { } condition && scope.Constants.Evaluate(condition) is not { Value: not 0 } && !IsNeverNegative(condition, scope))
        {
            endless = endless & (node is ForStatementSyntax counted ? ClassifyCounter(counted, condition, scope) : HlslCompilerSet.None);
            reason = "ループの変数が条件を偽にする値にならず";

            if (endless == HlslCompilerSet.None && LeavesByOverflowOnly(loop, condition, scope))
            {
                endless = HlslCompilerSet.Dxc;
                reason = "ループの変数が条件から遠ざかる向きに変わり";
            }

            if (endless == HlslCompilerSet.None && node is not DoWhileStatementSyntax && !loop.Attributes.Any(a => a.Is("unroll")) && IsUnchanged(loop, condition, scope) && HasEffect(loop.Body, scope))
            {
                endless = HlslCompilerSet.Dxc;
                reason = "ループの条件の値が本体で変わらず";
            }
        }

        if (endless == HlslCompilerSet.None)
        {
            return;
        }

        // FXC は、出力に影響しないループを取り除き、[unroll(n)] のループは n 回だけ繰り返す。
        bool hasEffect = loop.Body.DescendantNodesAndSelf().Any(n => n is AssignmentExpressionSyntax or PostfixUnaryExpressionSyntax or JumpStatementSyntax { Keyword.Text: "discard" });
        bool isUnrolled = loop.Attributes.Any(a => a.Name == "unroll" && !a.ArgumentTokens.IsEmpty && a.ArgumentTokens is not [{ Text: "0" }]);
        scope.Report(node, loop.Keyword, hasEffect && !isUnrolled ? endless : endless & HlslCompilerSet.Dxc, $"{reason}、break も return も存在しないため、ループが終わりません");
    }

    /// <summary>符号なし整数の変数と 0 の比較で、常に真になる条件か。</summary>
    private static bool IsNeverNegative(ExpressionSyntax condition, Scope scope)
        => condition is BinaryExpressionSyntax { OperatorToken.Text: ">=", Left: IdentifierExpressionSyntax variable } comparison
           && scope.Constants.Evaluate(comparison.Right) is { IsInteger: true, Value: 0 }
           && scope.Types.TypeOf(variable) is { IsArray: false, Name: "uint" or "uint32_t" or "dword" };

    /// <summary><c>for</c> の変数が、条件を偽にする値にならない場合に、誤りにするコンパイラ。</summary>
    private static HlslCompilerSet ClassifyCounter(ForStatementSyntax loop, ExpressionSyntax condition, Scope scope)
    {
        if (loop.Initializer is not VariableDeclarationSyntax declaration
            || declaration.Variables.FirstOrDefault(v => condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == v.Name)) is not { IsArray: false, Initializer: { } initializer } counter
            || scope.Constants.Evaluate(initializer) is not { } first
            || scope.Constants.IsWritten(counter, loop.Body)
            || !IsTrueAt(first.Value))
        {
            return HlslCompilerSet.None;
        }

        ExpressionSyntax[] writes = [.. loop.Incrementors.Select(i => i.Node).OfType<ExpressionSyntax>().SelectMany(e => HlslWrite.Enumerate(e, scope)).Where(w => HlslWrite.RootOf(w.Target)?.Name == counter.Name).Select(w => w.Node)];

        if (writes.Length == 0)
        {
            return HlslCompilerSet.Both;
        }

        if (writes is not [AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax } step] || !loop.Incrementors.Any(i => i.Node == step))
        {
            return HlslCompilerSet.None;
        }

        if (step is { OperatorToken.Text: "=", Right: IdentifierExpressionSyntax same } && same.Name == counter.Name)
        {
            return HlslCompilerSet.Both;
        }

        if (scope.Constants.Evaluate(step.Right) is not { } amount)
        {
            return HlslCompilerSet.None;
        }

        switch (step.OperatorToken.Text)
        {
            case "+=" or "-=" when amount.Value == 0:
            case "=" when IsTrueAt(amount.Value):
                return HlslCompilerSet.Both;

            // 0 に何を掛けても、変数の値は変わらない。
            case "*=" when first.Value == 0 && first.IsInteger && amount.IsInteger:
                return HlslCompilerSet.Dxc;

            // 偶数ずつ変わる変数は、初期値との差が奇数の値にならない。
            case "+=" or "-=" when first.IsInteger && amount.IsInteger && amount.Value % 2 == 0
                                   && condition is BinaryExpressionSyntax { OperatorToken.Text: "!=", Left: IdentifierExpressionSyntax } comparison
                                   && scope.Constants.Evaluate(comparison.Right) is { IsInteger: true } bound && (bound.Value - first.Value) % 2 != 0:
                return HlslCompilerSet.Dxc;

            default:
                return HlslCompilerSet.None;
        }

        bool IsTrueAt(double value)
        {
            scope.Constants.Assumed[counter] = value;

            try
            {
                return scope.Constants.Evaluate(condition) is { Value: not 0 };
            }
            finally
            {
                scope.Constants.Assumed.Remove(counter);
            }
        }
    }

    /// <summary>ループの変数が、桁あふれするまで条件を偽にしないか (<c>for (int i = 0; i &lt; 10; i--)</c>)。</summary>
    /// <remarks>DXC は、符号付き整数が桁あふれしないものとして扱い、結果を使用するループを終わらないループとみなす。1 ずつ増えるループは対象にならない。</remarks>
    private static bool LeavesByOverflowOnly(HlslLoop loop, ExpressionSyntax condition, Scope scope)
    {
        while (condition is ParenthesizedExpressionSyntax parenthesized)
        {
            condition = parenthesized.Expression;
        }

        if (condition is BinaryExpressionSyntax { OperatorToken.Text: "&&" } both)
        {
            return (LeavesByOverflowOnly(loop, both.Left, scope) && IsUnchanged(loop, both.Right, scope))
                || (LeavesByOverflowOnly(loop, both.Right, scope) && IsUnchanged(loop, both.Left, scope));
        }

        if (condition is not BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=" or ">" or ">=" or "!=" } comparison
            || HlslConstantEvaluator.FunctionOf(loop.Node) is not { Body: { } body })
        {
            return false;
        }

        bool isReversed = comparison.Right is IdentifierExpressionSyntax && scope.Constants.Evaluate(comparison.Left) is { Form: not HlslConstantForm.Propagated };

        if ((isReversed ? comparison.Right : comparison.Left) is not IdentifierExpressionSyntax identifier
            || scope.Constants.Evaluate(isReversed ? comparison.Left : comparison.Right) is not { IsInteger: true, Value: var bound }
            || scope.Types.TypeOf(identifier) is not { IsArray: false, Name: "int" or "int32_t" }
            || scope.Binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false } counter }] }
            || StepOf(loop, identifier.Name, body, scope) is not { } step
            || FirstValueOf(loop, counter, body, scope) is not { } first)
        {
            return false;
        }

        string symbol = !isReversed ? comparison.OperatorToken.Text : comparison.OperatorToken.Text switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", var same => same };

        return symbol switch
        {
            "<" => step < 0 && first < bound,
            "<=" => step < 0 && first <= bound,
            ">" => step > 1 && first > bound,
            ">=" => step > 1 && first >= bound,
            _ => step < 0 && first < bound,
        } && KeepsResult(loop, scope);
    }

    /// <summary>1 回の繰り返しで、ループの変数に加える値。必ず実行する 1 つの文だけで変わる場合に限る。</summary>
    private static double? StepOf(HlslLoop loop, string counter, BlockStatementSyntax body, Scope scope)
    {
        HlslWrite[] writes = [.. HlslWrite.Enumerate(loop.Node, scope).Where(w => HlslWrite.RootOf(w.Target)?.Name == counter)];

        if (loop.Node is ForStatementSyntax { Initializer: AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax assigned } initializer } && assigned.Name == counter)
        {
            writes = [.. writes.Where(w => w.Node != initializer)];
        }

        if (writes is not [{ Node: { } node, Target: IdentifierExpressionSyntax }]
            || !(loop.Node is ForStatementSyntax counted && counted.Incrementors.Any(i => i.Node == node)
                 || (node.Parent is ExpressionStatementSyntax statement && statement.Parent == loop.Body && !loop.Body.DescendantNodesAndSelf().Any(n => n is JumpStatementSyntax { Keyword.Text: "continue" }))))
        {
            return null;
        }

        return node switch
        {
            PrefixUnaryExpressionSyntax unary => unary.OperatorToken.Text == "++" ? 1 : -1,
            PostfixUnaryExpressionSyntax unary => unary.OperatorToken.Text == "++" ? 1 : -1,
            AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=" } added when scope.Constants.Evaluate(added.Right) is { IsInteger: true, Value: var amount }
                => added.OperatorToken.Text == "+=" ? amount : -amount,
            AssignmentExpressionSyntax { OperatorToken.Text: "=", Right: BinaryExpressionSyntax { OperatorToken.Text: "+" or "-", Left: IdentifierExpressionSyntax previous } sum }
                when previous.Name == counter && scope.Constants.Evaluate(sum.Right) is { IsInteger: true, Value: var amount }
                => sum.OperatorToken.Text == "+" ? amount : -amount,
            _ => null,
        };
    }

    /// <summary>ループに入るときの、変数の値。</summary>
    private static double? FirstValueOf(HlslLoop loop, VariableDeclaratorSyntax counter, BlockStatementSyntax body, Scope scope)
    {
        if (loop.Node is ForStatementSyntax { Initializer: AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax assigned } initializer } && assigned.Name == counter.Name)
        {
            return ValueOf(initializer.Right);
        }

        bool isOwn = loop.Node is ForStatementSyntax { Initializer: VariableDeclarationSyntax declaration } && declaration.Variables.Contains(counter);

        return isOwn || (counter.Parent?.Parent?.Parent == loop.Node.Parent && !HlslWrite.Enumerate(body, scope).Any(w => HlslWrite.RootOf(w.Target)?.Name == counter.Name && !w.Node.Ancestors().Contains(loop.Node)))
            ? ValueOf(counter.Initializer)
            : null;

        double? ValueOf(ExpressionSyntax? value) => value is not null && scope.Constants.Evaluate(value) is { IsInteger: true } known ? known.Value : null;
    }

    /// <summary>ループの本体が、UAV に書き込むか、繰り返しごとに変わる値を出力に使用するか。</summary>
    private static bool KeepsResult(HlslLoop loop, Scope scope)
        => HasEffect(loop.Body, scope)
           || loop.Body.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is IdentifierExpressionSyntax sum
               && (a.OperatorToken.Text is "+=" or "-=" or "*=" || (a.OperatorToken.Text == "=" && a.Right.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == sum.Name)))
               && Outputs.GetValue(scope.Compilation, c => new HlslOutputUse(c)).IsOutput(scope.Program, a.Right));

    /// <summary>条件が、エントリポイントの入力から計算した、書き換えない値だけで決まるか。入力は、関数の引数を経由する場合も含む。</summary>
    /// <remarks>DXC は、このような条件をループの外で 1 回だけ調べる。定数バッファやテクスチャから読み取る値は、繰り返しごとに調べる。</remarks>
    private static bool IsUnchanged(HlslLoop loop, ExpressionSyntax condition, Scope scope)
    {
        bool usesInput = false;
        return IsFixed(condition, 0) && usesInput;

        bool IsFixed(ExpressionSyntax value, int depth) => depth < 8 && HlslConstantEvaluator.FunctionOf(value) is { Body: { } body } function && value.DescendantNodesAndSelf().OfType<ExpressionSyntax>().All(node => node switch
        {
            IdentifierExpressionSyntax identifier => IsFixedVariable(identifier, function, body, depth),
            ParenthesizedExpressionSyntax or LiteralExpressionSyntax or CastExpressionSyntax or BinaryExpressionSyntax { OperatorToken.Text: not "," } or MemberAccessExpressionSyntax => true,
            PrefixUnaryExpressionSyntax unary => unary.OperatorToken.Text is "-" or "+" or "!",
            _ => false,
        });

        bool IsFixedVariable(IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function, BlockStatementSyntax body, int depth)
        {
            if (scope.Binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Local, Candidates: [{ } candidate] }
                || HlslWrite.Enumerate(body, scope).Any(w => HlslWrite.RootOf(w.Target)?.Name == identifier.Name))
            {
                return false;
            }

            switch (candidate.Declarator)
            {
                case ParameterSyntax parameter when parameter.Parent == function && !parameter.ModifierTokens.Any(m => m.Text is "out" or "inout" or "uniform"):
                    if (scope.Program.EntryPoints.Any(e => e.Name == function.Name))
                    {
                        usesInput = true;
                        return true;
                    }

                    int index = function.ParameterList.ToList().IndexOf(parameter);
                    InvocationExpressionSyntax[] calls = [.. HlslConstantEvaluator.CallsTo(scope.Program, function.Name)];
                    return calls.Length > 0 && calls.All(c => c.ArgumentExpressions.ElementAtOrDefault(index) is { } argument && IsFixed(argument, depth + 1));

                case VariableDeclaratorSyntax { IsArray: false, Initializer: { } initializer } when initializer is not InitializerListExpressionSyntax:
                    return IsFixed(initializer, depth + 1);

                default:
                    return false;
            }
        }
    }

    /// <summary>ループの本体が、UAV への書き込みか、ピクセルの破棄を含むか。</summary>
    private static bool HasEffect(StatementSyntax body, Scope scope) => body.DescendantNodesAndSelf().Any(n => n switch
    {
        JumpStatementSyntax { Keyword.Text: "discard" } => true,
        AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax { Target: var target } }
            => scope.Types.TypeOf(target) is { IsArray: false } type && ResourceElementTypeAnalyzer.IsResource(type.Name),
        _ => false,
    });
}
