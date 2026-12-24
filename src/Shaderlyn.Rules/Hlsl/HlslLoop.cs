using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Rules;

/// <summary><c>for</c>・<c>while</c>・<c>do</c> のループ。</summary>
internal sealed record HlslLoop(StatementSyntax Node, ShaderSyntaxToken Keyword, ImmutableArray<AttributeSyntax> Attributes, ExpressionSyntax? Condition, StatementSyntax Body)
{
    private Dictionary<string, int>? _counters;

    public static HlslLoop? Create(ShaderSyntaxNode node) => node switch
    {
        ForStatementSyntax loop => new HlslLoop(loop, loop.ForKeyword, loop.Attributes, loop.Condition, loop.Body),
        WhileStatementSyntax loop => new HlslLoop(loop, loop.WhileKeyword, loop.Attributes, loop.Condition, loop.Body),
        DoWhileStatementSyntax loop => new HlslLoop(loop, loop.DoKeyword, loop.Attributes, loop.Condition, loop.Body),
        _ => null,
    };

    /// <summary>エントリポイントから到達する関数の、実行される可能性がある場所のループか。</summary>
    public bool IsReached(HlslNodeAnalyzer.Scope scope)
        => HlslConstantEvaluator.FunctionOf(Node) is { } function
           && scope.Compilation.GetReachableFunctions(scope.Program) is { } reachable && reachable.Contains(function)
           && !IndexRangeAnalyzer.IsDead(Node, scope.Constants, HlslConstantForm.Propagated);

    /// <summary>ループを抜ける <c>break</c> と <c>return</c>。実行されないものは含まない。</summary>
    public IEnumerable<StatementSyntax> Exits(HlslNodeAnalyzer.Scope scope)
        => Body.DescendantNodesAndSelf().OfType<StatementSyntax>().Where(
            s => (s is ReturnStatementSyntax || (s is JumpStatementSyntax { Keyword.Text: "break" }
                      && s.Ancestors().First(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax) == Node))
                 && !IndexRangeAnalyzer.IsDead(s, scope.Constants, HlslConstantForm.Integer));

    /// <summary>式がループの変数の場合に、値を増やすか (1)、減らすか (-1)。ループの変数でない場合は 0。</summary>
    public int DirectionOf(ExpressionSyntax expression) => expression switch
    {
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--", Operand: IdentifierExpressionSyntax } unary => DirectionOf(unary.Operand),
        PostfixUnaryExpressionSyntax { Operand: IdentifierExpressionSyntax } postfix => DirectionOf(postfix.Operand),
        IdentifierExpressionSyntax identifier => (_counters ??= FindCounters()).GetValueOrDefault(identifier.Name),
        _ => 0,
    };

    private Dictionary<string, int> FindCounters()
    {
        Dictionary<string, int> counters = [];
        IEnumerable<ShaderSyntaxNode> updates = Node is ForStatementSyntax { Incrementors: { } incrementors }
            ? incrementors.Select(i => i.Node).OfType<ShaderSyntaxNode>()
            : Node.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>();

        foreach (ShaderSyntaxNode update in updates)
        {
            (ExpressionSyntax? target, string symbol) = update switch
            {
                PrefixUnaryExpressionSyntax unary => (unary.Operand, unary.OperatorToken.Text),
                PostfixUnaryExpressionSyntax postfix => (postfix.Operand, postfix.OperatorToken.Text),
                AssignmentExpressionSyntax assignment => (assignment.Left, assignment.OperatorToken.Text),
                _ => ((ExpressionSyntax?)null, string.Empty),
            };

            int direction = symbol switch
            {
                "++" or "+=" or "*=" or "<<=" => 1,
                "--" or "-=" or "/=" or ">>=" => -1,
                _ => 0,
            };

            if (target is IdentifierExpressionSyntax { Name: { } name } && direction != 0)
            {
                counters[name] = counters.TryGetValue(name, out int other) && other != direction ? 0 : direction;
            }
        }

        return counters;
    }
}
