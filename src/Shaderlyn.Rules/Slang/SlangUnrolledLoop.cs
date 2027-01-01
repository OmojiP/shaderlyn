using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>[ForceUnroll]</c> を付けた <c>while</c> のループを、値を追いながら実行し、指定した回数で終わるかを判定する。</summary>
/// <remarks>slangc は、指定した回数だけ展開した後の条件が定数の <c>false</c> にならない場合を誤りにする。</remarks>
internal sealed class SlangUnrolledLoop
{
    private const int DefaultIterations = 64;

    private enum Certainty
    {
        /// <summary>値がわかる。</summary>
        Known,

        /// <summary>実行時に決まる。</summary>
        Runtime,

        /// <summary>この解析では、定数かどうかを特定できない。</summary>
        Unclear,
    }

    private readonly record struct Value(Certainty Certainty, long Number)
    {
        public static Value Runtime { get; } = new(Certainty.Runtime, 0);

        public static Value Unclear { get; } = new(Certainty.Unclear, 0);

        public static Value Of(long number) => new(Certainty.Known, number);

        public static Value Of(bool condition) => new(Certainty.Known, condition ? 1 : 0);
    }

    private enum Exit
    {
        None,
        Next,
        Break,
        Possible,
        Unknown,
    }

    private readonly Func<IdentifierExpressionSyntax, bool> _isRuntime;
    private readonly Dictionary<string, Value> _values = new(StringComparer.Ordinal);

    private SlangUnrolledLoop(Func<IdentifierExpressionSyntax, bool> isRuntime) => _isRuntime = isRuntime;

    /// <summary>指定した回数で終わらないことが確実か。</summary>
    /// <param name="loop">調べるループ。</param>
    /// <param name="iterations">展開する回数。指定がない場合は <see langword="null"/>。</param>
    /// <param name="function">ループを含む関数。</param>
    /// <param name="isRuntime">関数の外で決まる名前 (エントリポイントの仮引数、uniform など) の値が、実行時に決まるか。</param>
    public static bool Exceeds(WhileStatementSyntax loop, int? iterations, FunctionDeclarationSyntax function, Func<IdentifierExpressionSyntax, bool> isRuntime)
    {
        SlangUnrolledLoop state = new(isRuntime);

        if (function.Body is not { } body)
        {
            return false;
        }

        // 変えない変数だけを使う条件は、値によらず、何回繰り返しても変わらない。
        string[] written = [.. Written(loop.Body)];

        if (!loop.Body.DescendantNodesAndSelf().Any(n => n is JumpStatementSyntax or ReturnStatementSyntax)
            && loop.Condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().ToArray() is { Length: > 0 } names
            && names.All(n => !written.Contains(n.Name) && IsLocal(body, function, n.Name))
            && !loop.Condition.DescendantNodesAndSelf().Any(n => n is InvocationExpressionSyntax or AssignmentExpressionSyntax or PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken })
            && state.RunBefore(body, loop) && state.Evaluate(loop.Condition).Certainty != Certainty.Known)
        {
            return true;
        }

        state._values.Clear();

        if (!state.RunBefore(body, loop))
        {
            return false;
        }

        for (int i = 0; ; i++)
        {
            Value condition = state.Evaluate(loop.Condition);

            if (condition is { Certainty: Certainty.Known, Number: 0 })
            {
                return false;
            }

            if (i == (iterations ?? DefaultIterations))
            {
                return condition.Certainty == Certainty.Runtime || (condition.Certainty == Certainty.Known && iterations is not null);
            }

            if (state.Run(loop.Body) is Exit.Break or Exit.Unknown)
            {
                return false;
            }
        }
    }

    private static bool IsLocal(BlockStatementSyntax body, FunctionDeclarationSyntax function, string name)
        => function.ParameterList.Any(p => p.Name == name) || body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Count(v => v.Name == name) == 1;

    /// <summary>中で書き換える変数の名前。</summary>
    private static IEnumerable<string> Written(SyntaxNode node)
        => node.DescendantNodesAndSelf().Select(n => n switch
        {
            AssignmentExpressionSyntax assignment => assignment.Left,
            PostfixUnaryExpressionSyntax postfix => postfix.Operand,
            PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } prefix => prefix.Operand,
            _ => null,
        }).OfType<ExpressionSyntax>().Select(Root).OfType<string>()
            // 出力の引数として書き換える場合がある。
            .Concat(node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().SelectMany(c => c.ArgumentExpressions).Select(Root).OfType<string>());

    private static string? Root(ExpressionSyntax value) => value switch
    {
        IdentifierExpressionSyntax identifier => identifier.Name,
        MemberAccessExpressionSyntax member => Root(member.Target),
        ElementAccessExpressionSyntax element => Root(element.Target),
        ParenthesizedExpressionSyntax parenthesized => Root(parenthesized.Expression),
        _ => null,
    };

    /// <summary>関数の先頭からループまでを実行する。ループが、ほかの文の中にある場合は <see langword="false"/>。</summary>
    private bool RunBefore(BlockStatementSyntax body, WhileStatementSyntax loop)
    {
        foreach (StatementSyntax statement in body.Statements)
        {
            if (statement == loop)
            {
                return true;
            }

            if (Run(statement) != Exit.None)
            {
                return false;
            }
        }

        return false;
    }

    private Exit Run(StatementSyntax statement)
    {
        switch (statement)
        {
            case BlockStatementSyntax block:
                foreach (StatementSyntax inner in block.Statements)
                {
                    if (Run(inner) is not Exit.None and var exit)
                    {
                        // 抜けない場合もあるので、後ろの文が書き換える変数の値を特定しない。
                        if (exit == Exit.Possible)
                        {
                            Forget(block, Value.Runtime);
                        }

                        return exit;
                    }
                }

                return Exit.None;

            case LocalDeclarationStatementSyntax { Declaration: VariableDeclarationSyntax declaration }:
                foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                {
                    _values[variable.Name] = variable is { IsArray: false, Initializer: { } initial } && IsInteger(declaration.Type.Name) ? Evaluate(initial) : Value.Unclear;
                }

                return Exit.None;

            case ExpressionStatementSyntax expression:
                Execute(expression.Expression);
                return Exit.None;

            case IfStatementSyntax branch:
                Value condition = Evaluate(branch.Condition);

                if (condition.Certainty == Certainty.Known)
                {
                    return condition.Number != 0 ? Run(branch.ThenStatement) : branch.ElseStatement is { } other ? Run(other) : Exit.None;
                }

                if (condition.Certainty == Certainty.Unclear && branch.DescendantNodesAndSelf().Any(n => n is JumpStatementSyntax or ReturnStatementSyntax))
                {
                    return Exit.Unknown;
                }

                Forget(branch, condition);
                return branch.DescendantNodesAndSelf().Any(n => n is JumpStatementSyntax or ReturnStatementSyntax) ? Exit.Possible : Exit.None;

            case JumpStatementSyntax { Keyword.Text: "break" } or ReturnStatementSyntax:
                return Exit.Break;

            case JumpStatementSyntax { Keyword.Text: "continue" }:
                return Exit.Next;

            default:
                // ループの中のループなどは、書き換える変数の値だけを特定しない。
                if (statement.DescendantNodesAndSelf().Any(n => n is JumpStatementSyntax or ReturnStatementSyntax))
                {
                    return Exit.Unknown;
                }

                Forget(statement, Value.Unclear);
                return Exit.None;
        }
    }

    private void Forget(SyntaxNode node, Value value)
    {
        foreach (string name in Written(node))
        {
            _values[name] = value;
        }
    }

    private void Execute(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax target } assignment:
                Value right = Evaluate(assignment.Right);
                Value left = _values.GetValueOrDefault(target.Name, Value.Unclear);
                _values[target.Name] = assignment.OperatorToken.Kind switch
                {
                    ShaderSyntaxKind.EqualsToken => right,
                    ShaderSyntaxKind.PlusEqualsToken => Combine(ShaderSyntaxKind.PlusToken, left, right),
                    ShaderSyntaxKind.MinusEqualsToken => Combine(ShaderSyntaxKind.MinusToken, left, right),
                    _ => left.Certainty == Certainty.Runtime && right.Certainty == Certainty.Runtime ? Value.Runtime : Value.Unclear,
                };
                break;

            case PostfixUnaryExpressionSyntax { Operand: IdentifierExpressionSyntax target } postfix:
                Step(target.Name, postfix.OperatorToken.Kind);
                break;

            case PrefixUnaryExpressionSyntax { Operand: IdentifierExpressionSyntax target } prefix:
                Step(target.Name, prefix.OperatorToken.Kind);
                break;

            default:
                Forget(expression, Value.Unclear);
                break;
        }
    }

    private void Step(string name, ShaderSyntaxKind kind)
    {
        if (kind is ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken)
        {
            _values[name] = Combine(kind == ShaderSyntaxKind.PlusPlusToken ? ShaderSyntaxKind.PlusToken : ShaderSyntaxKind.MinusToken, _values.GetValueOrDefault(name, Value.Unclear), Value.Of(1));
        }
    }

    private Value Evaluate(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Evaluate(parenthesized.Expression);

            case LiteralExpressionSyntax { Token.Text: "true" } or IdentifierExpressionSyntax { Name: "true" }:
                return Value.Of(true);

            case LiteralExpressionSyntax { Token.Text: "false" } or IdentifierExpressionSyntax { Name: "false" }:
                return Value.Of(false);

            case LiteralExpressionSyntax literal:
                return long.TryParse(literal.Token.Text.TrimEnd('u', 'U'), NumberStyles.None, CultureInfo.InvariantCulture, out long number) ? Value.Of(number) : Value.Unclear;

            case IdentifierExpressionSyntax identifier:
                return _values.TryGetValue(identifier.Name, out Value value) ? value : _isRuntime(identifier) ? Value.Runtime : Value.Unclear;

            // t.x のような、実行時に決まる値の成分。
            case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax owner } when !_values.ContainsKey(owner.Name) && _isRuntime(owner):
                return Value.Runtime;

            case PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.ExclamationToken } not:
                return Evaluate(not.Operand) is { Certainty: Certainty.Known } known ? Value.Of(known.Number == 0) : Evaluate(not.Operand);

            case PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.MinusToken } negative:
                return Combine(ShaderSyntaxKind.MinusToken, Value.Of(0), Evaluate(negative.Operand));

            case BinaryExpressionSyntax binary:
                return Combine(binary.OperatorToken.Kind, Evaluate(binary.Left), Evaluate(binary.Right));

            default:
                return Value.Unclear;
        }
    }

    private static Value Combine(ShaderSyntaxKind kind, Value left, Value right)
    {
        // 片方だけで決まる論理演算。
        if (kind == ShaderSyntaxKind.AmpersandAmpersandToken && (left is { Certainty: Certainty.Known, Number: 0 } || right is { Certainty: Certainty.Known, Number: 0 }))
        {
            return Value.Of(false);
        }

        if (kind == ShaderSyntaxKind.BarBarToken && (left is { Certainty: Certainty.Known, Number: not 0 } || right is { Certainty: Certainty.Known, Number: not 0 }))
        {
            return Value.Of(true);
        }

        if (left.Certainty != Certainty.Known || right.Certainty != Certainty.Known)
        {
            return left.Certainty == Certainty.Unclear || right.Certainty == Certainty.Unclear || kind is ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.AmpersandToken ? Value.Unclear : Value.Runtime;
        }

        return kind switch
        {
            ShaderSyntaxKind.PlusToken => Value.Of(left.Number + right.Number),
            ShaderSyntaxKind.MinusToken => Value.Of(left.Number - right.Number),
            ShaderSyntaxKind.AsteriskToken => Value.Of(left.Number * right.Number),
            ShaderSyntaxKind.LessThanToken => Value.Of(left.Number < right.Number),
            ShaderSyntaxKind.LessThanEqualsToken => Value.Of(left.Number <= right.Number),
            ShaderSyntaxKind.GreaterThanToken => Value.Of(left.Number > right.Number),
            ShaderSyntaxKind.GreaterThanEqualsToken => Value.Of(left.Number >= right.Number),
            ShaderSyntaxKind.EqualsEqualsToken => Value.Of(left.Number == right.Number),
            ShaderSyntaxKind.ExclamationEqualsToken => Value.Of(left.Number != right.Number),
            ShaderSyntaxKind.AmpersandAmpersandToken => Value.Of(true),
            ShaderSyntaxKind.BarBarToken => Value.Of(false),
            _ => Value.Unclear,
        };
    }

    private static bool IsInteger(string type) => type is "int" or "uint" or "bool" or "let" or "var";
}
