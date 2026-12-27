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

        List<string> names = [];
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
                names.Add(parameters[i].Text);
            }
        }

        return [.. names];
    }
}
