using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Hlsl;

/// <summary>配列・ベクトル・行列の大きさに書いた、名前付きの定数を含む式の値を求める。</summary>
/// <remarks>
/// 対象は、グローバルの <c>static const</c> と関数内の <c>const</c> の整数である。
/// 宣言が複数存在する名前と、構成によって値が変わる定数は求めない。
/// </remarks>
internal sealed class HlslNamedConstants
{
    private const int MaxDepth = 16;

    private static readonly ConditionalWeakTable<CompilationUnitSyntax, HlslNamedConstants> Cache = [];

    private readonly Dictionary<string, List<VariableDeclaratorSyntax>> _globals = new(StringComparer.Ordinal);

    /// <summary>関数・構造体・テンプレートの中で宣言した名前。同じ名前のグローバルの定数を隠す場合がある。</summary>
    private readonly HashSet<string> _inner = new(StringComparer.Ordinal);

    private HlslNamedConstants(CompilationUnitSyntax root)
    {
        foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
        {
            switch (node)
            {
                case VariableDeclarationSyntax { Parent: CompilationUnitSyntax } declaration:
                    foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                    {
                        if (!_globals.TryGetValue(variable.Name, out List<VariableDeclaratorSyntax>? known))
                        {
                            _globals.Add(variable.Name, known = []);
                        }

                        known.Add(variable);
                    }

                    break;

                case VariableDeclarationSyntax inner:
                    _inner.UnionWith(inner.Variables.Select(v => v.Name));
                    break;

                case ParameterSyntax parameter:
                    _inner.Add(parameter.Name);
                    break;

                case TemplateDeclarationSyntax template:
                    _inner.UnionWith(template.ParameterNames);
                    break;
            }
        }
    }

    /// <summary>構文木の定数。</summary>
    public static HlslNamedConstants Of(CompilationUnitSyntax root) => Cache.GetValue(root, static r => new HlslNamedConstants(r));

    /// <summary>整数の式の値を求める。</summary>
    /// <param name="tokens">式のトークン。</param>
    /// <param name="at">式を書いた位置。関数内の定数を探す場合に使用する。</param>
    /// <returns>値。対応していない書き方か、値が決まらない場合は <see langword="null"/>。</returns>
    public long? Evaluate(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxNode? at = null) => Evaluate(tokens, at, 0);

    /// <summary>名前付きの定数で大きさを決めたベクトルと行列の型に、<c>float3</c> の形の名前を付ける。</summary>
    public static void ResolveTypeNames(CompilationUnitSyntax root)
    {
        foreach (TypeSyntax type in root.DescendantNodesAndSelf().OfType<TypeSyntax>().Where(t => t.CanonicalName is null && t.NameToken.Text is "vector" or "matrix" && t.TemplateArguments.Length >= 3).ToArray())
        {
            ImmutableArray<ShaderSyntaxToken>[] arguments = [.. SplitArguments(type.TemplateArguments)];
            bool isVector = type.NameToken.Text == "vector";

            if (arguments.Length == (isVector ? 2 : 3) && arguments[0] is [{ Text: var component }] && HlslKeywords.BuiltInTypes.Contains(component + "4")
                && arguments.Skip(1).Select(a => Of(root).Evaluate(a, type)).ToArray() is var sizes && sizes.All(s => s is >= 1 and <= 4))
            {
                type.CanonicalName = component + string.Join('x', sizes);
            }
        }
    }

    private long? Evaluate(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxNode? at, int depth)
    {
        if (depth > MaxDepth || tokens.IsDefaultOrEmpty)
        {
            return null;
        }

        int index = 0;
        long? value = Conditional();
        return index == tokens.Length ? value : null;

        long? Conditional()
        {
            long? condition = Binary(0);

            if (!Take("?"))
            {
                return condition;
            }

            long? whenTrue = Conditional();

            if (!Take(":"))
            {
                return null;
            }

            long? whenFalse = Conditional();
            return condition is null ? null : condition != 0 ? whenTrue : whenFalse;
        }

        long? Binary(int minimum)
        {
            long? left = Unary();

            while (index < tokens.Length && Precedence(tokens[index].Text) is var precedence && precedence > minimum)
            {
                string symbol = tokens[index++].Text;
                long? right = Binary(precedence);
                left = left is { } a && right is { } b ? Combine(symbol, a, b) : null;
            }

            return left;
        }

        long? Unary()
        {
            if (index >= tokens.Length)
            {
                return null;
            }

            ShaderSyntaxToken token = tokens[index++];

            switch (token.Text)
            {
                case "-": return -Unary();
                case "+": return Unary();
                case "~": return ~Unary();
                case "!": return Unary() is { } operand ? (operand == 0 ? 1 : 0) : null;
            }

            if (token.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                // (int)x は、整数の値を変えない。
                if (index + 1 < tokens.Length && tokens[index].Text is "int" or "uint" && tokens[index + 1].Kind == ShaderSyntaxKind.CloseParenToken)
                {
                    index += 2;
                    return Unary();
                }

                return Parenthesized();
            }

            if (token.Kind == ShaderSyntaxKind.NumericLiteralToken)
            {
                return token.ValueSymbol is null && token.ConstantChoices.IsDefaultOrEmpty && ShaderLiteral.TryGetInt64(token, out long literal) ? literal : null;
            }

            if (token.Text is "int" or "uint" && Take("("))
            {
                return Parenthesized();
            }

            return token.Kind != ShaderSyntaxKind.IdentifierToken ? null
                : index + 1 < tokens.Length && tokens[index].Kind == ShaderSyntaxKind.DotToken ? Component(token.Text, tokens[(index += 2) - 1].Text)
                : Named(token.Text, at, component: null, depth);
        }

        long? Parenthesized()
        {
            long? inner = Conditional();
            return Take(")") ? inner : null;
        }

        long? Component(string name, string member)
            => member is [var letter] && "xyzw".IndexOf(letter, StringComparison.Ordinal) is var first && ("rgba".IndexOf(letter, StringComparison.Ordinal), first) is var (second, _)
               && Math.Max(first, second) is >= 0 and var component
                ? Named(name, at, component, depth)
                : null;

        bool Take(string text)
        {
            if (index < tokens.Length && tokens[index].Text == text)
            {
                index++;
                return true;
            }

            return false;
        }
    }

    /// <summary>定数の値。</summary>
    private long? Named(string name, ShaderSyntaxNode? at, int? component, int depth)
    {
        if (Find(name, at) is not { IsArray: false, Initializer: { } initializer, Parent: VariableDeclarationSyntax declaration }
            || !Has(declaration, "const") || (declaration.Parent is CompilationUnitSyntax && !Has(declaration, "static")))
        {
            return null;
        }

        string type = declaration.Type.Name;

        if (component is not { } selected)
        {
            return type is "int" or "uint" or "dword" ? Evaluate([.. initializer.DescendantTokens()], at, depth + 1) : null;
        }

        return type is ['i', 'n', 't', >= '1' and <= '4'] or ['u', 'i', 'n', 't', >= '1' and <= '4']
               && initializer switch
               {
                   InitializerListExpressionSyntax list => list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>().ToArray(),
                   InvocationExpressionSyntax created when created.TargetName == type => [.. created.ArgumentExpressions],
                   _ => [],
               } is { Length: > 0 } elements && elements.Length == type[^1] - '0' && selected < elements.Length
                ? Evaluate([.. elements[selected].DescendantTokens()], at, depth + 1)
                : null;

        static bool Has(VariableDeclarationSyntax declaration, string modifier)
            => declaration.HasModifier(modifier) || declaration.Type.ModifierTokens.Any(t => t.Text == modifier);
    }

    private VariableDeclaratorSyntax? Find(string name, ShaderSyntaxNode? at)
    {
        if (!_inner.Contains(name))
        {
            return _globals.TryGetValue(name, out List<VariableDeclaratorSyntax>? known) && known is [{ } only] ? only : null;
        }

        if (at is null || at.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is not { } function || at.Ancestors().Any(a => a is TemplateDeclarationSyntax template && template.ParameterNames.Contains(name)))
        {
            return null;
        }

        VariableDeclaratorSyntax[] locals = [.. function.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Name == name)];

        return function.ParameterList.Any(p => p.Name == name) || locals.Length > 1 ? null
            : locals.Length == 1 ? locals[0]
            : function.Parent is CompilationUnitSyntax && _globals.TryGetValue(name, out List<VariableDeclaratorSyntax>? outer) && outer is [{ } global] ? global : null;
    }

    /// <summary>山括弧と丸括弧の外の <c>,</c> で分ける。</summary>
    private static IEnumerable<ImmutableArray<ShaderSyntaxToken>> SplitArguments(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int depth = 0;
        int start = 0;

        for (int i = 0; i < tokens.Length; i++)
        {
            depth += tokens[i].Kind switch
            {
                ShaderSyntaxKind.OpenParenToken => 1,
                ShaderSyntaxKind.CloseParenToken => -1,
                _ => 0,
            };

            if (depth == 0 && tokens[i].Kind == ShaderSyntaxKind.CommaToken)
            {
                yield return tokens[start..i];
                start = i + 1;
            }
        }

        yield return tokens[start..];
    }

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

    private static long? Combine(string symbol, long left, long right) => symbol switch
    {
        "+" => left + right,
        "-" => left - right,
        "*" => left * right,
        "/" => right == 0 ? null : left / right,
        "%" => right == 0 ? null : left % right,
        "<<" => right is >= 0 and < 32 ? left << (int)right : null,
        ">>" => right is >= 0 and < 32 ? left >> (int)right : null,
        "&" => left & right,
        "|" => left | right,
        "^" => left ^ right,
        "==" => left == right ? 1 : 0,
        "!=" => left != right ? 1 : 0,
        "<" => left < right ? 1 : 0,
        ">" => left > right ? 1 : 0,
        "<=" => left <= right ? 1 : 0,
        ">=" => left >= right ? 1 : 0,
        "&&" => left != 0 && right != 0 ? 1 : 0,
        "||" => left != 0 || right != 0 ? 1 : 0,
        _ => null,
    };
}
