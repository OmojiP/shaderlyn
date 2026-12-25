using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>シェーダーモデル 6.7 以上のライブラリで、ペイロードの型に必要な <c>[raypayload]</c> とアクセス修飾子を検査する。</summary>
/// <remarks>
/// DXC は、テンプレート・メソッド・静的な関数の中と、エントリポイント以外の関数の <c>TraceRay</c> では、不足を誤りにしないことがある。
/// 誤りになると確認できた場所だけを検査する。
/// </remarks>
internal static class PayloadTypeCheck
{
    /// <summary>DXC がペイロードのアクセス修飾子を検査する木か。</summary>
    public static bool AppliesTo(HlslNodeAnalyzer.Scope scope)
        => scope.Program.Unit.Target is { Stage: HlslShaderStage.Library } target
           && scope.Program.Tree.Language is HlslLanguageOptions language
           && language.Dialects.Where(d => d.Compiler == HlslCompiler.Dxc).ToArray() is [_, ..] dialects
           && dialects.All(d => d.PayloadQualifiers ?? (target.Major, target.Minor).CompareTo((6, 7)) >= 0);

    /// <summary>型の使用とペイロードの受け渡しを検査する。</summary>
    public static void Check(ShaderSyntaxNode node, HlslNodeAnalyzer.Scope scope)
    {
        switch (node)
        {
            case TypeSyntax type when IsCompiledUse(type) && FindStruct(scope, type.Name) is { } structure && IsAnnotated(structure):
                CheckFields(structure, scope, 0);
                break;

            case ParameterSyntax { Parent: FunctionDeclarationSyntax { IsDefinition: true } function } parameter
                when EntryStageOf(function) is "miss" or "anyhit" or "closesthit" && ReferenceEquals(function.ParameterList.First(), parameter):
                CheckAnnotation(parameter, parameter.Type.NameToken, parameter.Type.Name, scope);
                break;

            case InvocationExpressionSyntax call
                when IsTrace(call, scope)
                     && call.ArgumentExpressions.LastOrDefault() is IdentifierExpressionSyntax payload
                     && call.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function
                     && EntryStageOf(function) is not null
                     && IsSurelyReached(call):
                if (scope.Binder.GetEvaluatorFor(call).Evaluate(payload) is { } name)
                {
                    // DXC と同じく、局所変数の宣言に報告する。
                    ShaderSyntaxToken at = scope.Binder.ResolveName(payload) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }] } && !declaration.HasModifier("const")
                        ? declaration.Type.NameToken
                        : payload.Identifier;
                    CheckAnnotation(call, at, name, scope);
                }

                break;
        }
    }

    private static bool IsTrace(InvocationExpressionSyntax call, HlslNodeAnalyzer.Scope scope)
        => (call.TargetName == "TraceRay" && scope.Compilation.GetFunctionDeclarations("TraceRay", scope.Program).IsEmpty)
           || (call.Target.DescendantTokens().Select(t => t.Text).ToArray() is [.., "HitObject", "::", "TraceRay" or "Invoke"]);

    /// <summary>DXC がコード生成のときに検査する、型の使用か。</summary>
    private static bool IsCompiledUse(TypeSyntax type)
        => type.Parent is VariableDeclarationSyntax or ParameterSyntax or FunctionDeclarationSyntax
           && !type.Ancestors().Any(a => a is TemplateDeclarationSyntax or StructDeclarationSyntax
               || (a is FunctionDeclarationSyntax function && (!function.IsDefinition || function.ModifierTokens.Any(m => m.Text == "static") || function.IsMethodDefinition)));

    private static void CheckAnnotation(ShaderSyntaxNode node, ShaderSyntaxToken at, string type, HlslNodeAnalyzer.Scope scope)
    {
        if (FindStruct(scope, type) is { } structure && !IsAnnotated(structure))
        {
            scope.Report(node, at, HlslCompilerSet.Dxc, $"ペイロードに使用する構造体 '{structure.Name}' には、[raypayload] の属性が必要です (struct [raypayload] {structure.Name})。");
        }
    }

    private static void CheckFields(StructDeclarationSyntax structure, HlslNodeAnalyzer.Scope scope, int depth)
    {
        if (depth > 8)
        {
            return;
        }

        foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
        {
            StructDeclarationSyntax? nested = FindStruct(scope, field.Type.Name) is { } found && IsAnnotated(found) ? found : null;

            foreach (VariableDeclaratorSyntax declarator in field.Variables)
            {
                bool qualified = declarator.Semantics.Any(s => s.HasArguments && s.Name is "read" or "write");

                if (nested is not null && declarator.ArrayRankTokens.IsEmpty)
                {
                    if (qualified)
                    {
                        scope.Report(field, declarator.NameToken, HlslCompilerSet.Dxc, $"フィールド '{declarator.Name}' は [raypayload] を付けた構造体のため、アクセス修飾子を指定できません。");
                    }
                    else
                    {
                        CheckFields(nested, scope, depth + 1);
                    }
                }
                else if (!qualified)
                {
                    scope.Report(field, declarator.NameToken, HlslCompilerSet.Dxc, $"ペイロードのフィールド '{declarator.Name}' に、アクセス修飾子 (: read(…) : write(…)) がありません。");
                }
            }
        }

        if (structure.BaseType is { } parent && FindStruct(scope, parent.Name) is { } inherited && IsAnnotated(inherited))
        {
            CheckFields(inherited, scope, depth + 1);
        }
    }

    private static StructDeclarationSyntax? FindStruct(HlslNodeAnalyzer.Scope scope, string name)
        => scope.Program.Structs.Where(s => s.Name == name).ToArray() is [{ Parent: not TemplateDeclarationSyntax } only] ? only : null;

    private static bool IsAnnotated(StructDeclarationSyntax structure)
        => structure.Attributes.Any(a => a.Name.Equals("raypayload", StringComparison.OrdinalIgnoreCase));

    private static string? EntryStageOf(FunctionDeclarationSyntax function)
        => function.Attributes.FirstOrDefault(a => a.Name.Equals("shader", StringComparison.OrdinalIgnoreCase))?.ArgumentTokens is [{ } stage]
            ? stage.Text.Trim('"')
            : null;

    /// <summary>条件が実行時に決まる分岐の中だけにあり、前に <c>return</c> が並んでいない呼び出しか。</summary>
    private static bool IsSurelyReached(ShaderSyntaxNode node)
    {
        SyntaxNode inner = node;

        for (SyntaxNode? outer = node.Parent; outer is not null and not FunctionDeclarationSyntax; (inner, outer) = (outer, outer.Parent))
        {
            bool reached = outer switch
            {
                BlockStatementSyntax block => !block.Statements.TakeWhile(s => !ReferenceEquals(s, inner)).Any(s => s is ReturnStatementSyntax),
                IfStatementSyntax choice => ReferenceEquals(inner, choice.Condition) || DependsOnMember(choice.Condition),
                WhileStatementSyntax loop => ReferenceEquals(inner, loop.Condition) || DependsOnMember(loop.Condition),
                ExpressionStatementSyntax or LocalDeclarationStatementSyntax or VariableDeclarationSyntax or VariableDeclaratorSyntax or ParenthesizedExpressionSyntax => true,
                _ => false,
            };

            if (!reached)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>条件が、論理演算を使用しない、メンバーの値の比較か。</summary>
    private static bool DependsOnMember(ExpressionSyntax condition)
        => condition.DescendantNodesAndSelf().Any(n => n is MemberAccessExpressionSyntax)
           && !condition.DescendantTokens().Any(t => t.Text is "&&" or "||" or "true" or "false");
}
