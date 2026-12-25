using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>構造体のメソッドか、名前空間の関数の呼び出し。</summary>
/// <param name="Name">画面に表示する名前 (<c>S::f</c>・<c>n::f</c>)。</param>
/// <param name="Declarations">候補の宣言。どれも常に存在し、template でない。</param>
/// <param name="IsMethod">構造体のメソッドか。</param>
/// <param name="IsInstance">値を通した呼び出し (<c>s.f()</c>) か。</param>
internal sealed record HlslMemberCall(string Name, ImmutableArray<FunctionDeclarationSyntax> Declarations, bool IsMethod, bool IsInstance)
{
    /// <summary>呼び出し先の宣言をすべて特定できる場合に、呼び出しを返す。</summary>
    /// <returns>グローバル関数の呼び出しか、構成によって宣言が変わる場合は <see langword="null"/>。</returns>
    public static HlslMemberCall? Find(ShaderCompilation compilation, AnalyzedProgram program, InvocationExpressionSyntax invocation)
    {
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        if (binder.TypeSystem is not HlslTypeSystem || invocation.HasTypeArguments || !program.EnabledSymbols.IsDefaultOrEmpty)
        {
            return null;
        }

        string? owner = null;
        string name;
        bool isInstance = false;

        switch (invocation.Target)
        {
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access:
                owner = binder.GetEvaluatorFor(invocation).EvaluateReceiver(access.Target);
                name = access.Name;
                isInstance = true;
                break;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax { Name: { } scope } } qualified:
                owner = scope;
                name = qualified.Name;
                break;

            case IdentifierExpressionSyntax identifier when binder.IsEnclosingStructFunction(invocation, identifier.Name):
                // FXC は、同じ名前の組み込み関数も候補にする。
                if (HlslIntrinsicSignatures.Functions.ContainsKey(identifier.Name) && !HlslCompilerSets.Of(program.Tree.Hlsl()).HasFlag(HlslCompilerSet.Dxc))
                {
                    return null;
                }

                owner = ExpressionTypeBinder.EnclosingStructOf(invocation);
                name = identifier.Name;
                break;

            default:
                return null;
        }

        if (owner is null || compilation.MayLackOverloadsOf(name, invocation))
        {
            return null;
        }

        bool isMethod = binder.TryGetStructFunctions(owner, name, out ImmutableArray<FunctionDeclarationSyntax> declarations);

        if (isMethod)
        {
            // 派生した構造体のメソッドは、基底の同じ名前のメソッドを隠す。構造体の外の定義は、中の宣言と同じ仮引数を持つ。
            if (declarations.Any(d => d.Ancestors().OfType<TemplateDeclarationSyntax>().Any()))
            {
                return null;
            }

            declarations = [.. declarations.Where(d => d.Parent is StructDeclarationSyntax)];

            if (declarations.Select(d => d.Parent).Distinct().Count() != 1)
            {
                return null;
            }
        }
        else if (isInstance)
        {
            return null;
        }
        else
        {
            declarations = FindNamespaceFunctions(program, owner, name);
        }

        ConditionMap conditions = compilation.GetConditionMap();

        return declarations.IsEmpty || !conditions.GetCondition(invocation).IsAlways || declarations.Any(d => !conditions.GetCondition(d).IsAlways)
            ? null
            : new HlslMemberCall($"{owner}::{name}", declarations, isMethod, isInstance);
    }

    /// <summary>名前空間の中の関数。入れ子の名前空間と、template の多重定義がある場合は空。</summary>
    private static ImmutableArray<FunctionDeclarationSyntax> FindNamespaceFunctions(AnalyzedProgram program, string scope, string name)
    {
        NamespaceDeclarationSyntax[] spaces = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<NamespaceDeclarationSyntax>().Where(n => n.Name == scope)];

        return spaces.Any(s => s.Parent is not CompilationUnitSyntax)
               || spaces.SelectMany(s => s.Members).OfType<TemplateDeclarationSyntax>().Any(t => t.Declaration is FunctionDeclarationSyntax f && f.Name == name)
            ? []
            : [.. spaces.SelectMany(s => s.Members).OfType<FunctionDeclarationSyntax>().Where(f => f.Name == name)];
    }
}
