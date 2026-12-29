using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>初期値か定義が存在しない <c>const</c> の変数と静的なメンバー、構造体の中では初期化できない静的なメンバーを報告する (HL0413)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、宣言の場所・型・修飾子を変えてコンパイルした結果に基づく。</remarks>
internal sealed class MissingInitialValueAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.MissingInitialValue;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not VariableDeclarationSyntax declaration)
        {
            return;
        }

        bool isStatic = Has(declaration, "static");
        bool isConst = Has(declaration, "const");

        if (declaration.Parent is StructDeclarationSyntax structure)
        {
            if (isStatic)
            {
                CheckMembers(declaration, structure, isConst, scope);
            }

            return;
        }

        bool isLocal = declaration.Ancestors().Any(a => a is FunctionDeclarationSyntax);
        bool isResource = ResourceElementTypeAnalyzer.IsResource(declaration.Type.Name) || declaration.Type.Name == "sampler";

        if (!isConst || (isLocal ? isStatic : !(Has(declaration, "groupshared") || (isStatic && isResource))))
        {
            return;
        }

        // FXC は、宣言の最初の 1 つだけを報告する。
        if (declaration.Variables.FirstOrDefault(v => v.Initializer is null && v.BraceInitializerToken is null && !v.NameToken.IsMissing) is { } variable)
        {
            scope.Report(variable, variable.NameToken, HlslCompilerSet.Fxc, $"const の変数 '{variable.Name}' には初期値が必要です");
        }
    }

    private static void CheckMembers(VariableDeclarationSyntax declaration, StructDeclarationSyntax structure, bool isConst, Scope scope)
    {
        foreach (VariableDeclaratorSyntax variable in declaration.Variables.Where(v => !v.NameToken.IsMissing))
        {
            if (variable.Initializer is null)
            {
                if (structure.Name.Length > 0 && structure.Parent is not TemplateDeclarationSyntax && !IsDefined(structure.Name, variable.Name, scope))
                {
                    // DXC は、出力するコードで使用する場合だけ、検証で誤りにする。
                    HlslCompilerSet rejecting = !variable.IsArray && scope.Consumed.Contains(variable) ? HlslCompilerSet.Both : HlslCompilerSet.Fxc;
                    scope.Report(variable, variable.NameToken, rejecting,
                        $"静的なメンバー '{structure.Name}::{variable.Name}' の定義が存在しません。構造体の外に 'static {declaration.Type.NameToken.Text} {structure.Name}::{variable.Name} = …;' と書いてください");
                }
            }
            else if (!isConst)
            {
                scope.Report(variable, variable.NameToken, HlslCompilerSet.Both,
                    $"const でない静的なメンバー '{variable.Name}' は、構造体の中では初期化できません。構造体の外で初期化するか、const を付けてください");
            }
            else if (NeedsDefinition(declaration, variable, scope))
            {
                scope.Report(variable, variable.NameToken, HlslCompilerSet.Dxc,
                    $"静的なメンバー '{variable.Name}' は、構造体の外で初期化してください。構造体の中で初期化できるのは、スカラーの値だけです");
            }
        }
    }

    /// <summary>DXC が構造体の中での初期化を受け付けない、ベクトル・行列・配列・構造体の値か。</summary>
    private static bool NeedsDefinition(VariableDeclarationSyntax declaration, VariableDeclaratorSyntax variable, Scope scope)
        => scope.Compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out ShaderNumericShape shape)
            ? variable.IsArray || shape.Kind != ShaderNumericKind.Scalar
            : scope.Binder.IsStructType(declaration.Type.Name) && !scope.Binder.IsTemplateStruct(declaration.Type.Name);

    /// <summary>構造体の外に、<c>S::x</c> の宣言が存在するか。</summary>
    private static bool IsDefined(string structure, string member, Scope scope)
    {
        foreach (DeclarationSyntax declaration in scope.Program.Tree.Root.DescendantNodesAndSelf().OfType<DeclarationSyntax>().Where(d => d.Parent is CompilationUnitSyntax or NamespaceDeclarationSyntax && d is not (FunctionDeclarationSyntax or StructDeclarationSyntax or NamespaceDeclarationSyntax)))
        {
            ShaderSyntaxToken[] tokens = [.. declaration.DescendantTokens()];

            for (int i = 0; i + 2 < tokens.Length; i++)
            {
                if (tokens[i].Text == structure && tokens[i + 1].Kind == ShaderSyntaxKind.ColonColonToken && tokens[i + 2].Text == member)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool Has(VariableDeclarationSyntax declaration, string modifier)
        => declaration.HasModifier(modifier) || declaration.Type.ModifierTokens.Any(t => t.Text == modifier);
}
