using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl;

namespace Shaderlyn.Rules;

/// <summary><c>typedef</c> と <c>using</c> の別名と、その型を比較できる形にしたもの。</summary>
/// <remarks>DXC は、<c>row_major</c>・<c>snorm</c> などの修飾子の違いと、<c>float4</c> と <c>vector&lt;float, 4&gt;</c> の違いを区別しない。</remarks>
internal sealed class HlslAliasedTypes(ShaderSyntaxTree tree)
{
    private const int MaxDepth = 8;

    private readonly Dictionary<string, string?> _known = new(StringComparer.Ordinal);

    /// <summary>宣言した別名と、その型。型を特定できない場合は <see langword="null"/>。</summary>
    public ImmutableArray<(ShaderSyntaxToken Name, string? Type)> Describe(DeclarationSyntax declaration)
    {
        switch (declaration)
        {
            case IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, { Kind: ShaderSyntaxKind.IdentifierToken } name, { Kind: ShaderSyntaxKind.EqualsToken }, .. var aliased, { Kind: ShaderSyntaxKind.SemicolonToken }] }:
                return [(name, Canonicalize(aliased))];

            case TypedefDeclarationSyntax typedef:
                return DescribeDeclarators(typedef.Tokens);

            default:
                return [];
        }
    }

    /// <summary>使用した型を、同じ型が同じ文字列になる形にする。特定できない場合は <see langword="null"/>。</summary>
    public string? Describe(TypeSyntax type) => type.QualifierTokens.IsDefaultOrEmpty && type.NestedTypeTokens.IsDefaultOrEmpty ? Canonicalize([.. type.DescendantTokens()]) : null;

    /// <summary>別名の元の型を、同じ型が同じ文字列になる形にする。特定できない場合は <see langword="null"/>。</summary>
    public string? Describe(string alias) => AliasedTypeOf(alias, depth: 0);

    /// <summary><c>typedef</c> か <c>using</c> で宣言した別名か。</summary>
    public bool IsAlias(string name) => tree.Root.TypeAliases.ContainsKey(name) || tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Any(t => DeclaredNames(t).Contains(name));

    private ImmutableArray<(ShaderSyntaxToken Name, string? Type)> DescribeDeclarators(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<ImmutableArray<ShaderSyntaxToken>> declarators = [];
        int depth = 0;
        int start = 0;

        for (int i = 0; i <= tokens.Length; i++)
        {
            if (i == tokens.Length || (depth == 0 && tokens[i].Kind == ShaderSyntaxKind.CommaToken))
            {
                declarators.Add(tokens[start..i]);
                start = i + 1;
                continue;
            }

            depth += tokens[i].Text switch { "<" or "(" or "[" => 1, ">" or ")" or "]" => -1, ">>" => -2, _ => 0 };
        }

        ImmutableArray<ShaderSyntaxToken> type = [];
        ImmutableArray<(ShaderSyntaxToken, string?)>.Builder found = ImmutableArray.CreateBuilder<(ShaderSyntaxToken, string?)>();

        foreach ((ImmutableArray<ShaderSyntaxToken> declarator, int index) in declarators.Select((d, i) => (d, i)))
        {
            int length = declarator.TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBracketToken).Count();

            if (length == 0 || declarator[length - 1] is not { Kind: ShaderSyntaxKind.IdentifierToken } name || (index == 0 && length == 1))
            {
                return [];
            }

            if (index == 0)
            {
                type = declarator[..(length - 1)];
            }

            string dimensions = string.Concat(declarator[length..].Select(t => t.Text));
            bool isKnown = declarator[length..].All(t => t.Kind is ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.CloseBracketToken or ShaderSyntaxKind.NumericLiteralToken);
            found.Add((name, isKnown && Canonicalize(type) is { } canonical ? canonical + dimensions : null));
        }

        return found.ToImmutable();
    }

    /// <summary>型を、同じ型が同じ文字列になる形にする。</summary>
    private string? Canonicalize(IReadOnlyList<ShaderSyntaxToken> tokens, int depth = 0)
    {
        if (depth > MaxDepth || tokens.Any(t => t.Text is "::" or "typename" or "decltype" or "__decltype" or "(" or "&" or "*"))
        {
            return null;
        }

        bool isConst = tokens.Any(t => t.Text == "const");
        ShaderSyntaxToken[] rest = [.. tokens.Where(t => t.Text is not ("const" or "row_major" or "column_major" or "snorm" or "unorm" or "precise" or "volatile" or "struct" or "class" or "enum"))];

        if (rest is [{ Text: "unsigned" }, ..])
        {
            rest = rest is [_, { Text: "int" }] or [_] ? [] : rest;

            return rest.Length == 0 ? Qualify("uint") : null;
        }

        if (rest is not [{ Kind: ShaderSyntaxKind.IdentifierToken } name, .. var arguments])
        {
            return null;
        }

        if (arguments.Length == 0)
        {
            return AliasedTypeOf(name.Text, depth) is not { } alias ? null : Qualify(alias);
        }

        if (arguments is not [{ Kind: ShaderSyntaxKind.LessThanToken }, .., { Kind: ShaderSyntaxKind.GreaterThanToken }])
        {
            return null;
        }

        List<string> parts = [];
        int nesting = 0;
        int start = 1;

        for (int i = 1; i < arguments.Length; i++)
        {
            nesting += arguments[i].Text switch { "<" => 1, ">" when i < arguments.Length - 1 => -1, _ => 0 };

            if (i == arguments.Length - 1 || (nesting == 0 && arguments[i].Kind == ShaderSyntaxKind.CommaToken))
            {
                ShaderSyntaxToken[] argument = arguments[start..i];

                if ((argument is [{ Kind: ShaderSyntaxKind.NumericLiteralToken } number]
                        ? number.Text
                        : Canonicalize(argument, depth + 1)) is not { } part)
                {
                    return null;
                }

                parts.Add(part);
                start = i + 1;
            }
        }

        return Qualify((name.Text, parts) switch
        {
            ("vector", []) => "vector<float,4>",
            ("matrix", []) => "matrix<float,4,4>",
            _ => $"{name.Text}<{string.Join(',', parts)}>",
        });

        // 二重の const は 1 つにまとまる。
        string Qualify(string type) => isConst && !type.StartsWith("const ", StringComparison.Ordinal) ? "const " + type : type;
    }

    private string? AliasedTypeOf(string name, int depth)
    {
        if (_known.TryGetValue(name, out string? found))
        {
            return found;
        }

        // 再帰する宣言の途中では、特定できないものとする。
        _known[name] = null;
        TypedefDeclarationSyntax[] declared = [.. tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Where(t => t.Tokens.Any(k => k.Text == name) && DeclaredNames(t).Contains(name))];

        string? type = declared switch
        {
            [{ } only] => DescribeAlias(only, name),
            [] => tree.Root.TypeAliases.ContainsKey(name) ? null : Expand(name),
            _ => null,
        };

        return _known[name] = depth > MaxDepth ? null : type;
    }

    private string? DescribeAlias(TypedefDeclarationSyntax typedef, string name) => DescribeDeclarators(typedef.Tokens).FirstOrDefault(d => d.Name.Text == name).Type;

    private static IEnumerable<string> DeclaredNames(TypedefDeclarationSyntax typedef)
        => typedef.Tokens.Where((t, i) => t.Kind == ShaderSyntaxKind.IdentifierToken && (i + 1 == typedef.Tokens.Length || typedef.Tokens[i + 1].Text is "," or "[")).Select(t => t.Text);

    /// <summary>組み込みの型の名前を、型引数を指定した形にする。</summary>
    private static string Expand(string name)
    {
        switch (name)
        {
            case "dword" or "uint32_t":
                return "uint";
            case "int32_t":
                return "int";
            case "float32_t":
                return "float";
            case "float64_t":
                return "double";
            case "vector":
                return "vector<float,4>";
            case "matrix":
                return "matrix<float,4,4>";
        }

        if (name.StartsWith("Texture", StringComparison.Ordinal) || name == "Buffer")
        {
            return ResourceElementTypeAnalyzer.IsResource(name) ? $"{name}<vector<float,4>>" : name;
        }

        int digits = name.Length;

        while (digits > 0 && (char.IsAsciiDigit(name[digits - 1]) || name[digits - 1] == 'x'))
        {
            digits--;
        }

        return name[digits..] switch
        {
            [>= '1' and <= '4' and var size] when IsScalar(name[..digits]) => $"vector<{Expand(name[..digits])},{size}>",
            [>= '1' and <= '4' and var rows, 'x', >= '1' and <= '4' and var columns] when IsScalar(name[..digits]) => $"matrix<{Expand(name[..digits])},{rows},{columns}>",
            _ => name,
        };

        static bool IsScalar(string scalar) => scalar is "bool" or "int" or "uint" or "dword" or "half" or "float" or "double";
    }
}
