using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang で、コンパイル時の定数が必要な式に含まれる、定数でない変数を探す。</summary>
internal static class SlangNonConstants
{
    /// <summary>式に含まれる、定数でない変数を探す。</summary>
    /// <param name="binder">名前の宣言を取得する仕組み。</param>
    /// <param name="expression">定数が必要な式。</param>
    /// <returns>変数の名前と、その種類の説明。存在しないか、特定できない場合は <see langword="null"/>。</returns>
    /// <remarks>関数とメソッドの呼び出しの引数は、値を使用しない呼び出し (<c>sizeof(x)</c>・<c>a.getCount()</c>) がありうるため、検査しない。</remarks>
    public static (IdentifierExpressionSyntax Name, string Kind)? Find(ExpressionTypeBinder binder, ExpressionSyntax expression)
    {
        foreach (IdentifierExpressionSyntax name in Identifiers(expression))
        {
            if (Describe(binder, name) is { } kind)
            {
                return (name, kind);
            }
        }

        return null;
    }

    private static IEnumerable<IdentifierExpressionSyntax> Identifiers(SyntaxNode node)
        => node switch
        {
            IdentifierExpressionSyntax identifier => [identifier],
            InvocationExpressionSyntax => [],
            _ => node.ChildNodes().SelectMany(Identifiers),
        };

    /// <summary>定数でない変数の説明 (uniform・仮引数・局所変数・static の変数)。</summary>
    private static string? Describe(ExpressionTypeBinder binder, IdentifierExpressionSyntax name)
    {
        // 型の仮引数 (<let N : int>) は、外側の同じ名前の変数を隠す。
        if (name.Ancestors().Any(a => a is FunctionDeclarationSyntax function && Contains(function.GenericParameterTokens)
                                      || a is StructDeclarationSyntax structure && Contains(structure.GenericParameterTokens))
            || binder.ResolveName(name).Candidates is not [{ Declarator: var declarator }])
        {
            return null;
        }

        return declarator switch
        {
            ParameterSyntax parameter when !parameter.ModifierTokens.Any(IsConstant) => "仮引数",
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax or ConstantBufferDeclarationSyntax } global }
                when !global.ModifierTokens.Concat(global.Type.ModifierTokens).Any(IsConstant)
                => global.ModifierTokens.Any(t => t.Text == "static") ? "const でない static の変数" : "uniform の変数",
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } local }
                when !local.ModifierTokens.Concat(local.Type.ModifierTokens).Any(IsConstant) => "局所変数",
            _ => null,
        };

        bool Contains(ImmutableArray<ShaderSyntaxToken> tokens) => !tokens.IsDefaultOrEmpty && tokens.Any(t => t.Text == name.Name);

        static bool IsConstant(ShaderSyntaxToken token) => token.Text is "const" or "constexpr";
    }
}
