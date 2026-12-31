using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Rules;

/// <summary>構文木がトークンの並びとして保持する式 (配列の大きさなど) を、式のノードに変換する。</summary>
internal sealed class HlslTokenExpression
{
    private readonly ImmutableArray<ShaderSyntaxToken> _tokens;
    private readonly Func<string, bool> _isNumericType;
    private int _index;
    private bool _acceptsAssignment;

    private HlslTokenExpression(ImmutableArray<ShaderSyntaxToken> tokens, Func<string, bool> isNumericType)
        => (_tokens, _isNumericType) = (tokens, isNumericType);

    private ShaderSyntaxToken? Current => _index < _tokens.Length ? _tokens[_index] : null;

    /// <summary>トークンの並びを式に変換する。</summary>
    /// <param name="tokens">式のトークン。</param>
    /// <param name="parent">式の親にするノード。式の中の名前は、このノードの位置で解決される。</param>
    /// <param name="isNumericType">数値の型の名前かを判定する処理。</param>
    /// <returns>式。対応していない書き方の場合は <see langword="null"/>。</returns>
    public static ExpressionSyntax? Create(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxNode parent, Func<string, bool> isNumericType)
        => Create(new HlslTokenExpression(tokens, isNumericType), parent, r => r.ReadConditional());

    /// <summary><c>__decltype</c> の中の式を変換する。代入と増減の演算子も受け付ける。</summary>
    /// <param name="tokens">式のトークン。</param>
    /// <param name="parent">式の親にするノード。</param>
    /// <param name="isNumericType">数値の型の名前かを判定する処理。</param>
    /// <returns>式。対応していない書き方の場合は <see langword="null"/>。</returns>
    public static ExpressionSyntax? CreateOperand(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxNode parent, Func<string, bool> isNumericType)
        => Create(new HlslTokenExpression(tokens, isNumericType) { _acceptsAssignment = true }, parent, r => r.ReadAssignment());

    private static ExpressionSyntax? Create(HlslTokenExpression reader, ShaderSyntaxNode parent, Func<HlslTokenExpression, ExpressionSyntax?> read)
    {
        if (read(reader) is not { } expression || reader.Current is not null)
        {
            return null;
        }

        expression.SetParent(parent);
        SyntaxNode.WireParents(expression);
        return expression;
    }

    private bool TryTake(string text, [NotNullWhen(true)] out ShaderSyntaxToken? token)
    {
        token = Current is { } current && current.Text == text ? current : null;
        _index += token is null ? 0 : 1;
        return token is not null;
    }

    private ExpressionSyntax? ReadAssignment()
    {
        ExpressionSyntax? left = ReadConditional();

        if (left is null || Current is not { } symbol || !ShaderSyntaxFacts.IsAssignmentOperator(symbol.Kind))
        {
            return left;
        }

        _index++;
        return ReadAssignment() is { } right ? new AssignmentExpressionSyntax(left, symbol, right) : null;
    }

    private ExpressionSyntax? ReadConditional()
    {
        ExpressionSyntax? condition = ReadBinary(0);

        if (condition is null || !TryTake("?", out ShaderSyntaxToken? question))
        {
            return condition;
        }

        return ReadConditional() is { } whenTrue && TryTake(":", out ShaderSyntaxToken? colon) && ReadConditional() is { } whenFalse
            ? new ConditionalExpressionSyntax(condition, question, whenTrue, colon, whenFalse)
            : null;
    }

    private ExpressionSyntax? ReadBinary(int minimum)
    {
        ExpressionSyntax? left = ReadUnary();

        while (left is not null && Current is { } symbol && Precedence(symbol.Text) is var precedence && precedence > minimum)
        {
            _index++;
            left = ReadBinary(precedence) is { } right ? new BinaryExpressionSyntax(left, symbol, right) : null;
        }

        return left;
    }

    private ExpressionSyntax? ReadUnary()
    {
        if (Current is { Text: "+" or "-" or "~" or "!" } symbol || (_acceptsAssignment && Current is { Text: "++" or "--" } && (symbol = Current) is not null))
        {
            _index++;
            return ReadUnary() is { } operand ? new PrefixUnaryExpressionSyntax(symbol, operand) : null;
        }

        if (_index + 2 < _tokens.Length
            && _tokens[_index].Kind == ShaderSyntaxKind.OpenParenToken
            && _tokens[_index + 2].Kind == ShaderSyntaxKind.CloseParenToken
            && _isNumericType(_tokens[_index + 1].Text))
        {
            (ShaderSyntaxToken open, ShaderSyntaxToken type, ShaderSyntaxToken close) = (_tokens[_index], _tokens[_index + 1], _tokens[_index + 2]);
            _index += 3;
            return ReadUnary() is { } operand ? new CastExpressionSyntax(open, new TypeSyntax([], type, [], null, [], null), close, operand) : null;
        }

        return ReadPostfix();
    }

    private ExpressionSyntax? ReadPostfix()
    {
        ExpressionSyntax? expression = ReadPrimary();

        while (expression is not null && Current is { } next)
        {
            switch (next.Kind)
            {
                case ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken when _index + 1 < _tokens.Length:
                    expression = new MemberAccessExpressionSyntax(expression, next, _tokens[_index + 1]);
                    _index += 2;
                    break;

                case ShaderSyntaxKind.OpenBracketToken:
                    _index++;
                    expression = ReadConditional() is { } index && TryTake("]", out ShaderSyntaxToken? closeBracket)
                        ? new ElementAccessExpressionSyntax(expression, next, index, closeBracket)
                        : null;
                    break;

                case ShaderSyntaxKind.OpenParenToken:
                    _index++;
                    expression = ReadArguments(expression, next);
                    break;

                case ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken when _acceptsAssignment:
                    _index++;
                    expression = new PostfixUnaryExpressionSyntax(expression, next);
                    break;

                default:
                    return expression;
            }
        }

        return expression;
    }

    private InvocationExpressionSyntax? ReadArguments(ExpressionSyntax target, ShaderSyntaxToken open)
    {
        ImmutableArray<ShaderNodeOrTokenEntry>.Builder arguments = ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();
        ShaderSyntaxToken? close;

        while (!TryTake(")", out close))
        {
            if (arguments.Count > 0)
            {
                if (!TryTake(",", out ShaderSyntaxToken? comma))
                {
                    return null;
                }

                arguments.Add(ShaderNodeOrTokenEntry.FromToken(comma));
            }

            if (ReadConditional() is not { } argument)
            {
                return null;
            }

            arguments.Add(ShaderNodeOrTokenEntry.FromNode(argument));
        }

        return new InvocationExpressionSyntax(target, open, arguments.ToImmutable(), close);
    }

    private ExpressionSyntax? ReadPrimary()
    {
        switch (Current?.Kind)
        {
            case ShaderSyntaxKind.NumericLiteralToken:
                return new LiteralExpressionSyntax(_tokens[_index++]);

            case ShaderSyntaxKind.IdentifierToken:
                return new IdentifierExpressionSyntax(_tokens[_index++]);

            case ShaderSyntaxKind.OpenParenToken:
                ShaderSyntaxToken open = _tokens[_index++];
                return ReadConditional() is { } inner && TryTake(")", out ShaderSyntaxToken? close)
                    ? new ParenthesizedExpressionSyntax(open, inner, close)
                    : null;

            default:
                return null;
        }
    }

    /// <summary>二項演算子の優先順位。大きいほど先に結び付く。二項演算子でない場合は 0。</summary>
    private static int Precedence(string symbol) => symbol switch
    {
        "||" => 1,
        "&&" => 2,
        "|" => 3,
        "^" => 4,
        "&" => 5,
        "==" or "!=" => 6,
        "<" or ">" or "<=" or ">=" => 7,
        "<<" or ">>" => 8,
        "+" or "-" => 9,
        "*" or "/" or "%" => 10,
        _ => 0,
    };
}
