using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>ジェネリックの型の <c>extension</c> が、変数の型の型引数に適用されるかを判定する。</summary>
/// <remarks><c>extension F&lt;int&gt;</c> と <c>extension&lt;T, U&gt; F&lt;T, U&gt; where T == U</c> だけを判定する。ほかの条件は、適用されうるものとする。</remarks>
internal static class SlangExtensionApplicability
{
    /// <summary>メンバーを追加する extension のどれもが、変数の型に適用されないか。</summary>
    /// <param name="compilation">対象のモデル。</param>
    /// <param name="binder">参照のある木の、式の型を取得する仕組み。</param>
    /// <param name="access">メンバーの参照。</param>
    public static bool CannotApply(ShaderCompilation compilation, ExpressionTypeBinder binder, MemberAccessExpressionSyntax access)
    {
        if (access.Target is not IdentifierExpressionSyntax identifier
            || binder.ResolveName(identifier) is not { Candidates: [{ Condition.IsAlways: true, Declarator: var declarator }] }
            || (declarator switch
            {
                VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } => declaration.Type,
                ParameterSyntax { IsArray: false } parameter => parameter.Type,
                _ => null,
            }) is not { IsPointer: false, NestedTypeTokens.IsEmpty: true, QualifierTokens.IsEmpty: true, TemplateArguments.IsDefaultOrEmpty: false } type
            || Arguments(type.TemplateArguments) is not { } actual)
        {
            return false;
        }

        // 変数を宣言した関数の型の仮引数 (F<T>) は、どの型にもなりうる。
        if (identifier.Ancestors().OfType<FunctionDeclarationSyntax>().Any(f => !f.GenericParameterTokens.IsDefaultOrEmpty)
            || identifier.Ancestors().OfType<StructDeclarationSyntax>().Any())
        {
            return false;
        }

        CompilationUnitSyntax root = binder.Program.Tree.Root;

        // 型の別名は、型引数の名前が違っても同じ型になりうる。
        if (actual.Any(root.TypeAliases.ContainsKey) || root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Keyword.Text == "interface" && s.DescendantTokens().Any(t => t.Text == access.Name)))
        {
            return false;
        }

        IncompleteDeclarationSyntax[] providers = [.. root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().Where(d => d.Tokens.Any(t => t.Text == access.Name))];
        return providers.Length > 0 && providers.All(p => !MayApply(p.Tokens, type.Name, actual, root));
    }

    private static bool MayApply(ImmutableArray<ShaderSyntaxToken> tokens, string type, string[] actual, CompilationUnitSyntax root)
    {
        if (tokens[0].Text is not ("extension" or "__extension"))
        {
            return true;
        }

        int i = 1;
        HashSet<string> parameters = [];

        // <T, U>。制約と値の仮引数があれば判定しない。
        if (tokens[i].Text == "<")
        {
            for (i++; i + 1 < tokens.Length; i += 2)
            {
                parameters.Add(tokens[i].Text);

                if (tokens[i].Kind != ShaderSyntaxKind.IdentifierToken || tokens[i + 1].Text is not ("," or ">"))
                {
                    return true;
                }

                if (tokens[i + 1].Text == ">")
                {
                    i += 2;
                    break;
                }
            }
        }

        if (i + 1 >= tokens.Length || tokens[i].Text != type || tokens[i + 1].Text != "<")
        {
            return true;
        }

        int start = i + 2;
        int end = start;

        while (end < tokens.Length && tokens[end].Text != ">")
        {
            end++;
        }

        if (end >= tokens.Length || Arguments([.. tokens[start..end]]) is not { } expected || expected.Length != actual.Length)
        {
            return true;
        }

        Dictionary<string, string> bound = [];

        for (int k = 0; k < expected.Length; k++)
        {
            if (!parameters.Contains(expected[k]))
            {
                if (AreDistinct(expected[k], actual[k]))
                {
                    return false;
                }
            }
            else if (!bound.TryAdd(expected[k], actual[k]) && AreDistinct(bound[expected[k]], actual[k]))
            {
                return false;
            }
        }

        return !(end + 5 < tokens.Length
                 && tokens[end + 1].Text == "where" && tokens[end + 3].Text == "==" && tokens[end + 5].Kind == ShaderSyntaxKind.OpenBraceToken
                 && AreDistinct(Resolve(tokens[end + 2].Text), Resolve(tokens[end + 4].Text)));

        string Resolve(string name) => bound.GetValueOrDefault(name, name);

        // uint32_t と uint のような別名と、定数の名前は、同じものを指しうるので区別しない。
        bool AreDistinct(string left, string right) => left != right && IsDecided(left) && IsDecided(right);

        bool IsDecided(string name)
            => name.All(char.IsAsciiDigit)
               || (!root.TypeAliases.ContainsKey(name)
                   && (System.Text.RegularExpressions.Regex.IsMatch(name, "^(bool|int|uint|half|float|double)([1-4](x[1-4])?)?$")
                       || root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Name == name)));
    }

    /// <summary>コンマで区切った、1 語ずつの型引数。1 語でないものがあれば <see langword="null"/>。</summary>
    private static string[]? Arguments(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<string> names = [];

        for (int i = 0; i < tokens.Length; i++)
        {
            if (i % 2 == 0 ? tokens[i].Kind != ShaderSyntaxKind.IdentifierToken && !SyntaxText(tokens[i]) : tokens[i].Kind != ShaderSyntaxKind.CommaToken)
            {
                return null;
            }

            if (i % 2 == 0)
            {
                names.Add(tokens[i].Text);
            }
        }

        return names.Count > 0 && tokens.Length % 2 == 1 ? [.. names] : null;

        static bool SyntaxText(ShaderSyntaxToken token) => token.Text.Length > 0 && (char.IsAsciiLetter(token.Text[0]) || char.IsAsciiDigit(token.Text[0]));
    }
}
