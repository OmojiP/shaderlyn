using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>条件が真のまま変わらず、抜ける文も存在しないループを報告する (HL0389)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 の結果に基づく。<c>discard</c> は、ループを抜ける文として扱われない。</remarks>
internal sealed class EndlessLoopAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.EndlessLoop;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (HlslLoop.Create(node) is not { } loop
            || (loop.Condition is null && node is not ForStatementSyntax)
            || !loop.IsReached(scope)
            || loop.Exits(scope).Any())
        {
            return;
        }

        HlslCompilerSet endless = HlslCompilerSet.Both;
        string reason = "ループの条件が常に真で";

        if (loop.Condition is { } condition && scope.Constants.Evaluate(condition) is not { Value: not 0 } && !IsNeverNegative(condition, scope))
        {
            endless = node is ForStatementSyntax counted ? ClassifyCounter(counted, condition, scope) : HlslCompilerSet.None;
            reason = "ループの変数が条件を偽にする値にならず";

            if (endless == HlslCompilerSet.None && node is not DoWhileStatementSyntax && loop.Attributes.All(a => a.Name != "unroll") && IsUnchanged(loop, condition, scope) && HasEffect(loop.Body, scope))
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

    /// <summary>条件が、エントリポイントの入力から計算した、書き換えない値だけで決まるか。</summary>
    /// <remarks>DXC は、このような条件をループの外で 1 回だけ調べる。定数バッファやテクスチャから読み取る値は、繰り返しごとに調べる。</remarks>
    private static bool IsUnchanged(HlslLoop loop, ExpressionSyntax condition, Scope scope)
    {
        if (HlslConstantEvaluator.FunctionOf(loop.Node) is not { Body: { } body } function || !scope.Program.EntryPoints.Any(e => e.Name == function.Name))
        {
            return false;
        }

        bool usesInput = false;
        return IsFixed(condition, 0) && usesInput;

        bool IsFixed(ExpressionSyntax value, int depth) => depth < 8 && value.DescendantNodesAndSelf().OfType<ExpressionSyntax>().All(node => node switch
        {
            IdentifierExpressionSyntax identifier => IsFixedVariable(identifier, depth),
            ParenthesizedExpressionSyntax or LiteralExpressionSyntax or CastExpressionSyntax or BinaryExpressionSyntax { OperatorToken.Text: not "," } or MemberAccessExpressionSyntax => true,
            PrefixUnaryExpressionSyntax unary => unary.OperatorToken.Text is "-" or "+" or "!",
            _ => false,
        });

        bool IsFixedVariable(IdentifierExpressionSyntax identifier, int depth)
        {
            if (scope.Binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Local, Candidates: [{ } candidate] }
                || HlslWrite.Enumerate(body, scope).Any(w => HlslWrite.RootOf(w.Target)?.Name == identifier.Name))
            {
                return false;
            }

            switch (candidate.Declarator)
            {
                case ParameterSyntax parameter when parameter.Parent == function && !parameter.ModifierTokens.Any(m => m.Text is "out" or "inout" or "uniform"):
                    usesInput = true;
                    return true;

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
