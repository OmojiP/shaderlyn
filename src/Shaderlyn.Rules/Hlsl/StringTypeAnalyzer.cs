using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>string</c> を使用できない場所と、文字列の変数に使用できない初期値を報告する (HL0414)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 の結果に基づく。文字列とほかの型の間の変換は HL0512 が報告する。</remarks>
internal sealed class StringTypeAnalyzer : HlslNodeAnalyzer
{
    private const string GlobalOnly = "DXC で string を使用できるのは、グローバル変数だけです";

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.StringNotAvailable;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case FunctionDeclarationSyntax { ReturnType.Name: "string" } function:
                scope.Report(function, function.ReturnType.NameToken, HlslCompilerSet.Both, $"関数 '{function.Name}' の戻り値の型に string は使用できません");
                break;

            case ParameterSyntax { Type: { Name: "string" } type } parameter:
                scope.Report(parameter, type.NameToken, HlslCompilerSet.Dxc, $"仮引数の型に string は使用できません。{GlobalOnly}");
                break;

            case TypedefDeclarationSyntax { Tokens: [{ Text: "string" } type, ..] } typedef:
                scope.Report(typedef, type, HlslCompilerSet.Dxc, "typedef で string に別名は付けられません");
                break;

            case VariableDeclarationSyntax { Type.Name: "string" } declaration:
                CheckVariables(declaration, scope);
                break;

            case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax target } call when call.ArgumentExpressions.FirstOrDefault(IsLiteral) is { } text && !scope.Compilation.EmitsSpirv() && CallsTemplate(call, target, scope):
                scope.Report(call, text.DescendantTokens().First(), HlslCompilerSet.Dxc, $"関数のテンプレート '{target.Name}' に、文字列は渡せません");
                break;

            case ConditionalExpressionSyntax conditional when IsString(conditional.WhenTrue, scope) || IsString(conditional.WhenFalse, scope):
                scope.Report(conditional, conditional.QuestionToken, HlslCompilerSet.Dxc, "条件演算子 (?:) で文字列を選ぶことはできません");
                break;
        }
    }

    private static void CheckVariables(VariableDeclarationSyntax declaration, Scope scope)
    {
        ShaderSyntaxToken type = declaration.Type.NameToken;

        if (declaration.Parent is not CompilationUnitSyntax)
        {
            string place = declaration.Parent switch
            {
                StructDeclarationSyntax => "構造体のメンバー",
                ConstantBufferDeclarationSyntax => "定数バッファの変数",
                NamespaceDeclarationSyntax => "名前空間の中の変数",
                _ => "局所変数",
            };
            scope.Report(declaration, type, HlslCompilerSet.Dxc, $"{place}の型に string は使用できません。{(declaration.Parent is NamespaceDeclarationSyntax ? "DXC で string を使用できるのは、名前空間の外のグローバル変数だけです" : GlobalOnly)}");
            return;
        }

        if (declaration.HasModifier("uniform"))
        {
            scope.Report(declaration, type, HlslCompilerSet.Dxc, "string の変数の宣言に uniform は付けられません");
            return;
        }

        foreach (VariableDeclaratorSyntax variable in declaration.Variables.Where(v => !v.NameToken.IsMissing))
        {
            if (variable.IsArray)
            {
                scope.Report(variable, variable.NameToken, HlslCompilerSet.Dxc, $"string の配列 '{variable.Name}' は宣言できません");
            }
            else if (variable.Initializer is InitializerListExpressionSyntax list)
            {
                ExpressionSyntax[] elements = [.. list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()];

                if (elements.Length > 1 || elements is [LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken }])
                {
                    scope.Report(variable, variable.NameToken, HlslCompilerSet.Both, $"string の変数 '{variable.Name}' の初期値には、文字列を 1 つだけ書いてください");
                }
            }
            else if (variable.Initializer is null && declaration.HasModifier("static"))
            {
                scope.Report(variable, variable.NameToken, HlslCompilerSet.Fxc, $"static の string の変数 '{variable.Name}' には初期値が必要です");
            }
        }
    }

    private static bool IsLiteral(ExpressionSyntax expression)
        => expression is ParenthesizedExpressionSyntax parenthesized ? IsLiteral(parenthesized.Expression) : expression is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken };

    /// <summary>実行される関数の中で、関数のテンプレートを呼び出しているか。DXC は、実行されない呼び出しを誤りにしない。</summary>
    private static bool CallsTemplate(InvocationExpressionSyntax call, IdentifierExpressionSyntax target, Scope scope)
        => scope.Binder.TryGetTemplateFunctions(target.Name, out ImmutableArray<TemplateFunctionCandidate> candidates) && candidates.All(c => c.IsTemplate)
           && scope.Compilation.GetReachableFunctions(scope.Program) is { } reachable
           && call.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } caller
           && reachable.Contains(caller);

    private static bool IsString(ExpressionSyntax expression, Scope scope)
        => expression is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken } || scope.Binder.GetEvaluatorFor(expression).Evaluate(expression) == "string";
}
