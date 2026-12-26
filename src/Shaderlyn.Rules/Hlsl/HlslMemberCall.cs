using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>HLSL と Slang の、構造体のメソッドか、名前空間の関数の呼び出し。</summary>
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

        if (binder.TypeSystem is not (HlslTypeSystem or SlangTypeSystem) || invocation.HasTypeArguments || !program.EnabledSymbols.IsDefaultOrEmpty)
        {
            return null;
        }

        string? owner = null;
        string name;
        bool isInstance = false;

        bool isSlang = binder.TypeSystem is SlangTypeSystem;

        switch (invocation.Target)
        {
            // Slang の、型の名前か名前空間の名前を通した呼び出し (S.f()・S::f()・n.f())。
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax scoped } statically
                when isSlang && binder.ResolveName(scoped).Kind == DeclaredNameKind.NotFound && IsUniqueScope(program, scoped.Name):
                owner = scoped.Name;
                name = statically.Name;
                break;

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
                // Slang は、同じ名前のグローバル関数と組み込み関数も候補にする。
                if (isSlang && (compilation.TypeSystem.IsKnownFunction(identifier.Name, program.Tree) || !compilation.GetFunctionDeclarations(identifier.Name, program).IsDefaultOrEmpty))
                {
                    return null;
                }

                // FXC は、同じ名前の組み込み関数も候補にする。
                if (!isSlang && HlslIntrinsicSignatures.Functions.ContainsKey(identifier.Name) && !HlslCompilerSets.Of(program.Tree.Hlsl()).HasFlag(HlslCompilerSet.Dxc))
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

        if (isSlang && !IsClosedInSlang(compilation, owner, name, declarations))
        {
            return null;
        }

        ConditionMap conditions = compilation.GetConditionMap();

        return declarations.IsEmpty || !conditions.GetCondition(invocation).IsAlways || declarations.Any(d => !conditions.GetCondition(d).IsAlways)
            ? null
            : new HlslMemberCall($"{owner}::{name}", declarations, isMethod, isInstance);
    }

    /// <summary>名前が、1 つの構造体か、トップレベルの名前空間だけを指すか。</summary>
    private static bool IsUniqueScope(AnalyzedProgram program, string name)
    {
        SyntaxNode[] scopes = [.. program.Tree.Root.DescendantNodesAndSelf().Where(n => n is StructDeclarationSyntax s ? s.Name == name : n is NamespaceDeclarationSyntax space && space.Name == name)];
        return scopes is [StructDeclarationSyntax] || (scopes.Length > 0 && scopes.All(s => s is NamespaceDeclarationSyntax));
    }

    /// <summary>Slang の呼び出し先の候補が、ほかに存在しないか。</summary>
    /// <remarks>
    /// <c>extension</c>、基底の構造体、インターフェイスの既定の実装の同じ名前のメソッドは、メソッドを隠さずに候補に加わる。
    /// ジェネリックの仮引数を型とする仮引数は、同じ名前の構造体があると取り違えるため、対象から除く。
    /// </remarks>
    private static bool IsClosedInSlang(ShaderCompilation compilation, string owner, string name, ImmutableArray<FunctionDeclarationSyntax> declarations)
    {
        if (declarations.Any(d => !d.GenericParameterTokens.IsDefaultOrEmpty || d.ParameterList.Any(p => p.ModifierTokens.Any(t => t.Text is "expand" or "each")))
            || SlangOpenTypes.Of(compilation).MayAddMethod(name))
        {
            return false;
        }

        HashSet<string> declared = [.. compilation.Programs.SelectMany(p => p.Structs).Select(s => s.Name)];

        if (declarations.Any(d => d.Ancestors().OfType<StructDeclarationSyntax>().Any(s => s.GenericParameterTokens.Any(t => declared.Contains(t.Text)))))
        {
            return false;
        }

        // 型の名前が構造体の中の型を指す場合があるため、同じ名前の構造体が複数あるものも対象から除く。
        HashSet<string> visited = new(StringComparer.Ordinal);
        Stack<string> pending = new([owner]);

        while (pending.TryPop(out string? current))
        {
            if (!visited.Add(current))
            {
                continue;
            }

            StructDeclarationSyntax[] structures = [.. compilation.Programs.SelectMany(p => p.Tree.Root.DescendantNodesAndSelf()).OfType<StructDeclarationSyntax>().Where(s => s.Name == current)];

            if (structures.Length > compilation.Programs.Length
                || structures.Any(s => s.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == name && !declarations.Contains(f) && (f.Body is not null || s.Keyword.Text != "interface"))))
            {
                return false;
            }

            foreach (TypeSyntax inherited in structures.SelectMany(s => s.BaseTypes))
            {
                pending.Push(inherited.NameToken.Text);
            }
        }

        return true;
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
