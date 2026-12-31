using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>ビットフィールドの、正しくない宣言を報告する (HL0416)。</summary>
/// <remarks>規則は、DXC 1.10 の結果に基づく。FXC と、HLSL 2021 より前の DXC にはビットフィールドが存在しない (CF0001)。</remarks>
internal sealed class BitfieldAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidBitfield;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case VariableDeclarationSyntax declaration:
                foreach (VariableDeclaratorSyntax variable in declaration.Variables.Where(v => v.BitfieldWidth is not null && !v.NameToken.IsMissing))
                {
                    CheckMember(declaration, variable, scope);
                }

                break;

            // 名前のないビットフィールド (int : 4;)。
            case IncompleteDeclarationSyntax { Tokens: [.., { Kind: ShaderSyntaxKind.IdentifierToken } type, { Kind: ShaderSyntaxKind.ColonToken }, { Kind: ShaderSyntaxKind.NumericLiteralToken } width, { Kind: ShaderSyntaxKind.SemicolonToken }] } padding:
                if (padding.Parent is StructDeclarationSyntax)
                {
                    CheckType(padding, type, type.Text, "名前のないビットフィールド", width, isNamed: false, scope);
                }

                break;

            // ビット数を定数の名前で書いたものか、セマンティクスだけを書いて名前を省略したもの (float4 : COLOR;)。
            case IncompleteDeclarationSyntax { Tokens: [.., { Kind: ShaderSyntaxKind.IdentifierToken } type, { Kind: ShaderSyntaxKind.ColonToken } colonToken, { Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.SemicolonToken }], Parent: StructDeclarationSyntax } omitted
                when IsNotInteger(type.Text, scope):
                scope.Report(omitted, colonToken, HlslCompilerSet.Dxc, $"型 '{type.Text}' の後ろに、宣言する名前が必要です");
                break;

            // 型の後ろの ':' は、構造体の中ではビットフィールド、外では名前のない宣言である。
            case IncompleteDeclarationSyntax { Tokens: [.., { Kind: ShaderSyntaxKind.SemicolonToken }] tokens, Parent: CompilationUnitSyntax } unnamed
                when !tokens.Any(t => t.Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.EqualsToken)
                     && tokens.IndexOf(tokens.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.ColonToken)!) is > 0 and var colon && tokens[colon - 1].Kind == ShaderSyntaxKind.IdentifierToken
                     && !tokens[..colon].Any(t => t.Kind == ShaderSyntaxKind.OpenParenToken):
                scope.Report(unnamed, tokens[colon], HlslCompilerSet.Dxc, $"型 '{tokens[colon - 1].Text}' の後ろに、宣言する名前が必要です");
                break;

            case TypedefDeclarationSyntax typedef when !typedef.Tokens.Any(t => t.Kind == ShaderSyntaxKind.OpenBraceToken)
                                                       && typedef.Tokens.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.ColonToken) is { } separator:
                scope.Report(typedef, separator, HlslCompilerSet.Dxc, "typedef にビット数は指定できません");
                break;
        }
    }

    /// <summary>ビットフィールドに使用できない型か。列挙型と、テンプレートの型引数は使用できる。</summary>
    private static bool IsNotInteger(string type, Scope scope)
        => scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
            ? shape.Kind != ShaderNumericKind.Scalar || !(shape.BaseName == "bool" || shape.BaseName.Contains("int", StringComparison.Ordinal) || shape.BaseName == "dword")
            : ResourceElementTypeAnalyzer.IsResource(type) || (scope.Binder.IsStructType(type) && !scope.Binder.IsTemplateStruct(type));

    private static void CheckMember(VariableDeclarationSyntax declaration, VariableDeclaratorSyntax variable, Scope scope)
    {
        string subject = $"ビットフィールド '{variable.Name}'";

        if (declaration.Parent is not StructDeclarationSyntax)
        {
            Report("ビット数を指定できるのは、構造体のメンバーだけです");
        }
        else if (declaration.HasModifier("static"))
        {
            Report($"静的なメンバー '{variable.Name}' にビット数は指定できません");
        }
        else if (variable.Semantics.Length > 0)
        {
            Report($"{subject} に、セマンティクスとペイロードの修飾子は指定できません");
        }
        else if (variable.IsArray)
        {
            Report($"配列 '{variable.Name}' にビット数は指定できません");
        }
        else
        {
            CheckType(variable, variable.NameToken, declaration.Type.Name, subject, variable.BitfieldWidth!, isNamed: true, scope);
        }

        void Report(string message) => scope.Report(variable, variable.NameToken, HlslCompilerSet.Dxc, message);
    }

    /// <summary>ビットフィールドに使用できる型のビット数。使用できない型の場合は <see langword="null"/>。</summary>
    internal static int? SizeOf(ShaderCompilation compilation, string type)
        => !compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) || shape.Kind != ShaderNumericKind.Scalar ? null : shape.BaseName switch
        {
            "bool" or "int" or "uint" or "int32_t" or "uint32_t" or "dword" => 32,
            "int64_t" or "uint64_t" => 64,
            "int16_t" or "uint16_t" or "min16int" or "min16uint" or "min12int" => 16,
            _ => null,
        };

    private static void CheckType(ShaderSyntaxNode node, ShaderSyntaxToken at, string type, string subject, ShaderSyntaxToken width, bool isNamed, Scope scope)
    {
        if (SizeOf(scope.Compilation, type) is not { } size)
        {
            if (IsNotInteger(type, scope))
            {
                scope.Report(node, at, HlslCompilerSet.Dxc, $"{subject} の型に {type} は使用できません。スカラーの整数の型を使用してください");
            }

            return;
        }

        foreach (ConstantChoice choice in scope.Binder.GetLiteralValues(width, node))
        {
            if (choice.Value > size)
            {
                scope.Report(node, at, HlslCompilerSet.Dxc, $"{subject} のビット数 {choice.Value} が、{type} のビット数 {size} を超えています", choice.Condition);
            }
            else if (choice.Value == 0 && isNamed)
            {
                scope.Report(node, at, HlslCompilerSet.Dxc, $"{subject} のビット数に 0 は指定できません。0 を指定できるのは、名前のないビットフィールドだけです", choice.Condition);
            }
        }
    }
}
