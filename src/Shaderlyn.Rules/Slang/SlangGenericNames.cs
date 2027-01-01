using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の関数のジェネリックの仮引数の名前を、宣言した順に取得する。</summary>
internal static class SlangGenericNames
{
    /// <summary><c>f&lt;T, let N : int&gt;(…)</c> と <c>__generic&lt;T&gt; void f(…)</c> の、仮引数の名前。</summary>
    public static string[] Of(AnalyzedProgram program, FunctionDeclarationSyntax function)
    {
        ImmutableArray<ShaderSyntaxToken> parameters = function.GenericParameterTokens;

        if (parameters.IsDefaultOrEmpty)
        {
            // __generic<…> は、関数の宣言の前のトークンに残る。
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            int end = tokens.IndexOf(function.NameToken);
            int start = end;

            while (start > 0 && tokens[start].Text != "__generic" && tokens[start].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken))
            {
                start--;
            }

            if (start < 0 || end < 0 || tokens[start].Text != "__generic")
            {
                return [];
            }

            parameters = tokens[(start + 1)..end];
        }

        return Of(parameters);
    }

    /// <summary>仮引数の並びのトークンに含まれる、仮引数の名前。</summary>
    public static string[] Of(ImmutableArray<ShaderSyntaxToken> parameters)
        => [.. Split(parameters).Select(p => p.Name)];

    /// <summary>仮引数の既定値のトークン。既定値が存在しない場合は空。</summary>
    public static ImmutableArray<ShaderSyntaxToken> DefaultOf(ImmutableArray<ShaderSyntaxToken> parameters, string name)
    {
        (string Name, int Start)[] all = [.. Split(parameters)];
        int index = Array.FindIndex(all, p => p.Name == name);

        if (index < 0)
        {
            return [];
        }

        // 次の仮引数の前のコンマか、仮引数の並びの最後まで。
        int end = index + 1 < all.Length ? parameters.LastIndexOf(parameters.Take(all[index + 1].Start).Last(t => t.Kind == ShaderSyntaxKind.CommaToken)) : parameters.Length - (parameters[^1].Kind == ShaderSyntaxKind.GreaterThanToken && parameters[0].Kind == ShaderSyntaxKind.LessThanToken ? 1 : 0);
        ImmutableArray<ShaderSyntaxToken> own = parameters[all[index].Start..end];
        int equals = own.Select(t => t.Kind).ToList().IndexOf(ShaderSyntaxKind.EqualsToken);
        return equals < 0 ? [] : own[(equals + 1)..];
    }

    private static List<(string Name, int Start)> Split(ImmutableArray<ShaderSyntaxToken> parameters)
    {
        if (parameters.IsDefaultOrEmpty)
        {
            return [];
        }

        List<(string, int)> names = [];
        int depth = 0;

        for (int i = 0; i < parameters.Length; i++)
        {
            depth += parameters[i].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, ShaderSyntaxKind.GreaterThanGreaterThanToken => -2, _ => 0 };

            if (depth <= 0 && i > 0 && parameters[0].Kind == ShaderSyntaxKind.LessThanToken)
            {
                break;
            }

            if (parameters[i].Kind == ShaderSyntaxKind.IdentifierToken && parameters[i].Text is not ("let" or "each" or "typename")
                && depth <= 1 && (i == 0 || parameters[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken || parameters[i - 1].Text is "let" or "each" or "typename"))
            {
                // <int N> は、型の後ろに名前を書く。
                int at = i + 1 < parameters.Length && parameters[i + 1].Kind == ShaderSyntaxKind.IdentifierToken ? i + 1 : i;
                names.Add((parameters[at].Text, at));
                i = at;
            }
        }

        return [.. names];
    }
}
