using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>HLSL 202x の const のメソッドの、正しくない宣言と、const の値を変更する可能性のある使い方を報告する (HL0417)。</summary>
/// <remarks>規則は、DXC 1.10 の結果に基づく。HLSL 2021 以前では、const のメソッドを宣言できず (HL0003)、const の値からどのメソッドも呼び出せる。</remarks>
internal sealed class ConstMethodAnalyzer : HlslNodeAnalyzer
{
    private const int MaxDepth = 16;

    /// <summary>値を変更する、組み込みの型のメソッド。リソースのメソッドは、const の値からも呼び出せる。</summary>
    private static readonly FrozenDictionary<string, string[]> MutatingMethods = new Dictionary<string, string[]>
    {
        ["RayQuery"] = ["TraceRayInline", "Proceed", "Abort", "CommitNonOpaqueTriangleHit", "CommitProceduralPrimitiveHit"],
        ["HitObject"] = ["SetShaderTableIndex"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.ConstMethodMisuse;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (!scope.Program.Tree.Hlsl().Dialects.Any(d => d.LanguageVersion >= HlslLanguageVersion.Hlsl202x))
        {
            return;
        }

        switch (node)
        {
            case FunctionDeclarationSyntax { IsConstMethod: true } function:
                if (function.ModifierTokens.Any(m => m.Text == "static"))
                {
                    scope.Report(function, function.NameToken, HlslCompilerSet.Dxc, $"静的なメソッド '{function.Name}' に const は付けられません");
                }
                else if (function.Parent is not (StructDeclarationSyntax or TemplateDeclarationSyntax { Parent: StructDeclarationSyntax }) && function.QualifierTokens.IsDefaultOrEmpty)
                {
                    scope.Report(function, function.NameToken, HlslCompilerSet.Dxc, $"関数 '{function.Name}' に const は付けられません。const を付けられるのは、構造体のメソッドだけです");
                }

                break;

            case InvocationExpressionSyntax call:
                CheckCall(call, scope);
                break;

            case AssignmentExpressionSyntax assignment:
                CheckWrite(assignment.Left, scope);
                break;

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } unary:
                CheckWrite(unary.Operand, scope);
                break;

            case PostfixUnaryExpressionSyntax postfix:
                CheckWrite(postfix.Operand, scope);
                break;
        }
    }

    private static void CheckCall(InvocationExpressionSyntax call, Scope scope)
    {
        if (call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } builtin
            && scope.Types.TypeOf(builtin.Target) is { IsArray: false } owner
            && !scope.Binder.IsStructType(owner.Name)
            && MutatingMethods.GetValueOrDefault(owner.Name.Split("::")[^1]) is { } mutating
            && mutating.Contains(builtin.Name)
            && IsConst(builtin.Target, scope, 0))
        {
            scope.Report(call, builtin.NameToken, HlslCompilerSet.Dxc, $"const の {owner.Name} から、値を変更するメソッド '{builtin.Name}' は呼び出せません");
            return;
        }

        (string name, ImmutableArray<FunctionDeclarationSyntax> declarations) = HlslMemberCall.Find(scope.Compilation, scope.Program, call) is { IsMethod: true } member ? (member.Name, member.Declarations)
            : call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } instance && HlslTemplates.For(scope.Compilation, scope.Program)?.MethodsOf(instance) is { } found ? ($"{found.Owner}::{instance.Name}", found.Methods)
            : (string.Empty, []);

        if (declarations.IsEmpty || declarations.Any(d => d.IsConstMethod || d.ModifierTokens.Any(m => m.Text == "static")))
        {
            return;
        }

        bool isConst = call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access
            ? IsConst(access.Target, scope, 0)
            : call.Target is IdentifierExpressionSyntax && IsInConstMethod(call);

        if (isConst)
        {
            scope.Report(call, (call.Target as MemberAccessExpressionSyntax)?.NameToken ?? call.Target.DescendantTokens().First(), HlslCompilerSet.Dxc,
                $"const の値から、const を付けていないメソッド '{name}' は呼び出せません。値を変更しないメソッドには、仮引数の後ろに const を付けてください");
        }
    }

    private static void CheckWrite(ExpressionSyntax target, Scope scope)
    {
        if (IsInConstMethod(target) && RootOf(target) is { } root && (root.Name == "this" || FieldOf(root, scope) is not null) && IsConst(target, scope, 0))
        {
            scope.Report(target, target.DescendantTokens().First(), HlslCompilerSet.Dxc, "const のメソッドの中では、メンバーに書き込めません。書き込むメンバーには mutable を付けてください");
        }
    }

    private static bool IsInConstMethod(ShaderSyntaxNode node) => HlslConstantEvaluator.FunctionOf(node) is { IsConstMethod: true };

    private static IdentifierExpressionSyntax? RootOf(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => RootOf(parenthesized.Expression),
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member => RootOf(member.Target),
        ElementAccessExpressionSyntax element => RootOf(element.Target),
        _ => expression as IdentifierExpressionSyntax,
    };

    /// <summary>式を囲むメソッドの構造体の名前。構造体の外でのメソッドの定義では、関数名の前の修飾。</summary>
    private static string? OwnerOf(ShaderSyntaxNode node)
        => node.FirstAncestorOrDefault<StructDeclarationSyntax>()?.Name ?? (HlslConstantEvaluator.FunctionOf(node) is { QualifierTokens: [{ } owner, _] } ? owner.Text : null);

    /// <summary>名前が、囲む構造体のフィールドを指す場合に、フィールドを返す。</summary>
    private static VariableDeclaratorSyntax? FieldOf(IdentifierExpressionSyntax identifier, Scope scope)
        => OwnerOf(identifier) is { } owner
           && scope.Binder.ResolveName(identifier).Kind != DeclaredNameKind.Local
           && scope.Binder.TryGetStructField(owner, identifier.Name, out VariableDeclaratorSyntax? field, out _)
            ? field
            : null;

    /// <summary>const の値と言い切れるか。</summary>
    private static bool IsConst(ExpressionSyntax expression, Scope scope, int depth)
    {
        if (depth > MaxDepth)
        {
            return false;
        }

        ExpressionTypeEvaluator evaluator = scope.Binder.GetEvaluatorFor(expression);

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return IsConst(parenthesized.Expression, scope, depth + 1);

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                return !(evaluator.Evaluate(member.Target) is { } type && scope.Binder.TryGetStructField(type, member.Name, out VariableDeclaratorSyntax? field, out _) && IsMutable(field))
                       && IsConst(member.Target, scope, depth + 1);

            case ElementAccessExpressionSyntax element when evaluator.Evaluate(element.Target)?.Split('<')[0] is { } container && !scope.IsNumeric(container):
                return container == "StructuredBuffer";

            case ElementAccessExpressionSyntax element:
                return IsConst(element.Target, scope, depth + 1);

            case IdentifierExpressionSyntax { Name: "this" }:
                return IsInConstMethod(expression);

            case IdentifierExpressionSyntax identifier when FieldOf(identifier, scope) is { } own:
                return !IsMutable(own) && IsInConstMethod(expression);

            case IdentifierExpressionSyntax identifier:
                NameResolution resolved = scope.Binder.ResolveName(identifier);
                return !resolved.Candidates.IsDefaultOrEmpty && resolved.Candidates.All(c => c.Declarator switch
                {
                    ParameterSyntax parameter => parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text == "const"),
                    VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.HasModifier("const") || IsConstantBufferData(declaration, resolved.Kind, scope),
                    _ => false,
                });

            default:
                return false;
        }
    }

    /// <summary>定数バッファの変数か。static を付けていないグローバル変数を含む。</summary>
    /// <remarks>DXC は、テンプレートの構造体の変数を const として扱わない。</remarks>
    private static bool IsConstantBufferData(VariableDeclarationSyntax declaration, DeclaredNameKind kind, Scope scope)
        => kind == DeclaredNameKind.Global && !declaration.HasModifier("static") && !declaration.HasModifier("groupshared")
           && (scope.IsNumeric(declaration.Type.Name) || (scope.Binder.IsStructType(declaration.Type.Name) && !scope.Binder.IsTemplateStruct(declaration.Type.NameToken.Text)) || declaration.Type.NameToken.Text is "ConstantBuffer" or "TextureBuffer");

    private static bool IsMutable(VariableDeclaratorSyntax field) => field.Parent is VariableDeclarationSyntax declaration && declaration.HasModifier("mutable");
}
