using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>DXR のサブオブジェクト (<c>GlobalRootSignature</c>・<c>TriangleHitGroup</c> など) の、正しくない宣言を報告する (HL0399)。</summary>
/// <remarks>規則は、DXC 1.10 の結果に基づく。シェーダーモデルにはよらない。FXC にはサブオブジェクトが存在しない。</remarks>
internal sealed class SubobjectAnalyzer : HlslNodeAnalyzer
{
    /// <summary>初期化リストに書く値の種類。</summary>
    private enum Element
    {
        /// <summary>文字列。</summary>
        Text,

        /// <summary>空にできない文字列。</summary>
        NonEmptyText,

        /// <summary>符号なし整数に変換できる定数。</summary>
        Number,
    }

    private static readonly FrozenDictionary<string, ImmutableArray<Element>> Elements = new Dictionary<string, ImmutableArray<Element>>
    {
        ["GlobalRootSignature"] = [Element.Text],
        ["LocalRootSignature"] = [Element.Text],
        ["StateObjectConfig"] = [Element.Number],
        ["SubobjectToExportsAssociation"] = [Element.NonEmptyText, Element.Text],
        ["RaytracingShaderConfig"] = [Element.Number, Element.Number],
        ["RaytracingPipelineConfig"] = [Element.Number],
        ["RaytracingPipelineConfig1"] = [Element.Number, Element.Number],
        ["TriangleHitGroup"] = [Element.Text, Element.Text],
        ["ProceduralPrimitiveHitGroup"] = [Element.Text, Element.Text, Element.NonEmptyText],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>サブオブジェクトの型の名前か。</summary>
    public static bool IsSubobject(string type) => Elements.ContainsKey(type);

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidSubobject;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        (ShaderSyntaxToken? Type, string Place) other = node switch
        {
            ParameterSyntax parameter => (parameter.Type.NameToken, "仮引数の型"),
            TypedefDeclarationSyntax { Tokens: [{ } aliased, ..] } => (aliased, "typedef の型"),
            _ => (null, string.Empty),
        };

        if (other.Type is { } used && Elements.ContainsKey(used.Text) && !scope.Binder.IsStructType(used.Text))
        {
            scope.Report(node, used, HlslCompilerSet.Dxc, $"{other.Place}に {used.Text} は使用できません");
            return;
        }

        if (node is not VariableDeclarationSyntax declaration
            || !Elements.TryGetValue(declaration.Type.Name, out ImmutableArray<Element> elements)
            || scope.Binder.IsStructType(declaration.Type.Name))
        {
            return;
        }

        string type = declaration.Type.Name;

        if (declaration.Parent is not CompilationUnitSyntax)
        {
            scope.Report(declaration, declaration.Type.NameToken, HlslCompilerSet.Dxc, $"{type} は、名前空間・構造体・関数の外で宣言してください");
            return;
        }

        if (declaration.HasModifier("extern"))
        {
            scope.Report(declaration, declaration.Type.NameToken, HlslCompilerSet.Dxc, $"{type} の宣言に extern は付けられません");
            return;
        }

        foreach (VariableDeclaratorSyntax variable in declaration.Variables.Where(v => !v.NameToken.IsMissing && !v.IsArray && v.BraceInitializerToken is null))
        {
            string expected = $"{type} の初期値は {{ }} で囲み、{string.Join("、", elements.Select(e => e == Element.Number ? "整数" : "文字列"))}を書いてください";

            if (variable.Initializer is not InitializerListExpressionSyntax list)
            {
                scope.Report(variable, variable.NameToken, HlslCompilerSet.Dxc,
                    variable.Initializer is null ? $"'{variable.Name}' には初期値が必要です。{expected}" : expected);
                continue;
            }

            ExpressionSyntax[] values = [.. list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()];

            if (values.Length != elements.Length)
            {
                scope.Report(variable, variable.NameToken, HlslCompilerSet.Dxc, $"'{variable.Name}' の初期値には {elements.Length} 個の値が必要ですが、{values.Length} 個の値を書いています。{expected}");
                continue;
            }

            for (int i = 0; i < values.Length; i++)
            {
                if (Describe(values[i], elements[i], scope) is { } problem)
                {
                    scope.Report(values[i], values[i].DescendantTokens().First(), HlslCompilerSet.Dxc, $"{type} の {i + 1} 番目の値には{problem}");
                    break;
                }
            }
        }
    }

    private static string? Describe(ExpressionSyntax value, Element expected, Scope scope)
    {
        bool isText = value is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken };

        if (expected == Element.Number)
        {
            // ベクトルの成分は、const の変数でも定数として扱われない。
            return isText || value is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } || (value is IdentifierExpressionSyntax identifier && IsNotConstant(identifier, scope)) ? "、定数の整数を書いてください" : null;
        }

        return !isText ? "、文字列を直接書いてください。変数は使用できません"
            : expected == Element.NonEmptyText && value.DescendantTokens().All(t => t.Text == "\"\"") ? "、空の文字列を使用できません"
            : null;
    }

    private static bool IsNotConstant(IdentifierExpressionSyntax identifier, Scope scope)
        => scope.Binder.ResolveName(identifier).Candidates is { IsDefaultOrEmpty: false } candidates
           && candidates.All(c => c.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable
                                  && (!declaration.HasModifier("const") || variable.Initializer is null));
}
