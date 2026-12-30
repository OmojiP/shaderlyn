using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>線形代数の行列の属性 (<c>[[__LinAlgMatrix_Attributes(…)]]</c>) の、付ける型と引数の誤りを報告する (HL0704)。</summary>
/// <remarks>規則は DXC 1.10 (シェーダーモデル 6.10) の実測に基づく。DXC は 0 行と 0 列も受け付ける。テンプレートの中の引数は <see cref="HlslTemplates"/> が検査する。</remarks>
internal sealed class LinAlgMatrixAttributeAnalyzer : HlslNodeAnalyzer
{
    private const string Attribute = "__LinAlgMatrix_Attributes";

    private static readonly ImmutableArray<(string Name, int Minimum, int Maximum)> Arguments =
        [("要素の型", 1, 23), ("行の数", 0, int.MaxValue), ("列の数", 0, int.MaxValue), ("用途", 0, 2), ("範囲", 0, 2)];

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidFunctionAttribute;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = node switch
        {
            TypeSyntax { AnnotationTokens.IsEmpty: false } type => [type.CloseAngle ?? type.NameToken, .. type.AnnotationTokens],
            TypedefDeclarationSyntax typedef => typedef.Tokens,
            _ => [],
        };

        for (int i = 3; i < tokens.Length; i++)
        {
            if (tokens[i].Text == Attribute && tokens[i - 1].Kind == ShaderSyntaxKind.OpenBracketToken && tokens[i - 2].Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                CheckAttribute(node, scope, tokens, i);
            }
        }
    }

    private static void CheckAttribute(ShaderSyntaxNode node, Scope scope, ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        if (tokens[index - 3].Text != "__builtin_LinAlgMatrix")
        {
            scope.Report(node, tokens[index], HlslCompilerSet.Dxc, $"{Attribute} を付けられる型は __builtin_LinAlgMatrix だけです");
            return;
        }

        List<ImmutableArray<ShaderSyntaxToken>> arguments = ReadArguments(tokens, index + 1);

        if (arguments.Count != Arguments.Length)
        {
            scope.Report(node, tokens[index], HlslCompilerSet.Dxc, $"{Attribute} の引数は {Arguments.Length} 個必要です ({string.Join("・", Arguments.Select(a => a.Name))})");
            return;
        }

        if (node.Ancestors().OfType<TemplateDeclarationSyntax>().Any())
        {
            return;
        }

        for (int i = 0; i < arguments.Count; i++)
        {
            if (Describe(node, scope, arguments[i], i) is { } problem)
            {
                scope.Report(node, arguments[i][0], HlslCompilerSet.Dxc, problem);
                return;
            }
        }
    }

    /// <summary>引数の誤りの説明。正しいか、特定できない場合は <see langword="null"/>。</summary>
    private static string? Describe(ShaderSyntaxNode node, Scope scope, ImmutableArray<ShaderSyntaxToken> argument, int index)
    {
        (string name, int minimum, int maximum) = Arguments[index];
        string subject = $"{Attribute} の第 {index + 1} 引数 ({name})";

        if (argument is [{ Kind: ShaderSyntaxKind.StringLiteralToken }])
        {
            return $"{subject}に文字列は指定できません。整数を指定してください";
        }

        if (argument.IsEmpty || HlslTokenExpression.Create(argument, node, scope.IsNumeric) is not { } expression)
        {
            return null;
        }

        foreach (IdentifierExpressionSyntax identifier in expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
        {
            if (scope.Binder.ResolveName(identifier) is { Kind: var kind and (DeclaredNameKind.Local or DeclaredNameKind.Global), Candidates: [{ Declarator: { } declarator, Condition.IsAlways: true }] }
                && !HlslConstantEvaluator.IsConstantVariable(scope.Binder, declarator, kind))
            {
                return $"{subject}に、コンパイル時に決まらない値 '{identifier.Name}' は指定できません。リテラルか static const の整数を指定してください";
            }
        }

        return scope.Constants.Evaluate(expression) is not { } value ? null
            : !value.IsInteger ? $"{subject}に小数は指定できません。整数を指定してください"
            : value.Value >= minimum && value.Value <= maximum ? null
            : $"{subject}に {value.Value:0} は指定できません。{(maximum == int.MaxValue ? $"{minimum} 以上" : $"{minimum} 以上 {maximum} 以下")}の値を指定してください";
    }

    /// <summary>括弧の中の引数を、カンマで分けて返す。</summary>
    private static List<ImmutableArray<ShaderSyntaxToken>> ReadArguments(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        List<ImmutableArray<ShaderSyntaxToken>> arguments = [];

        if (start + 1 >= tokens.Length || tokens[start].Kind != ShaderSyntaxKind.OpenParenToken || tokens[start + 1].Kind == ShaderSyntaxKind.CloseParenToken)
        {
            return arguments;
        }

        int depth = 0;
        int first = start + 1;

        for (int i = first; i < tokens.Length; i++)
        {
            if (depth == 0 && tokens[i].Kind is ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.CloseParenToken)
            {
                arguments.Add(tokens[first..i]);
                first = i + 1;

                if (tokens[i].Kind == ShaderSyntaxKind.CloseParenToken)
                {
                    break;
                }

                continue;
            }

            depth += tokens[i].Text is "(" ? 1 : tokens[i].Text is ")" ? -1 : 0;
        }

        return arguments;
    }
}
