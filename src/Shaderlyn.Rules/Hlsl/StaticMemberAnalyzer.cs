using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>変数を通さずに参照した <c>static</c> でないメンバーと、FXC で参照できない <c>static</c> のメンバーを報告する (HL0420)。</summary>
/// <remarks>
/// 規則は、DXC 1.10 と FXC 10.1 の結果に基づく。
/// 構造体と関係のない関数での <c>S::x</c> (フィールド) は、<see cref="NameUseAnalyzer"/> が報告する。
/// </remarks>
internal sealed class StaticMemberAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidNameUse;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        // Slang の規則は異なる。
        if (scope.Compilation.IsSlang)
        {
            return;
        }

        switch (node)
        {
            case InvocationExpressionSyntax { HasTypeArguments: false } call:
                CheckCall(call, scope);
                break;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Parent: not InvocationExpressionSyntax } access
                when scope.Compilers.HasFlag(HlslCompilerSet.Fxc) && scope.Types.TypeOf(access.Target) is { IsArray: false } type
                    && FindField(type.Name, access.Name, scope) is { IsStatic: true }:
                scope.Report(access, access.NameToken, HlslCompilerSet.Fxc, $"static のフィールド '{access.Name}' は、変数から参照できません。{type.Name}::{access.Name} と書いてください。");
                break;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax owner, Parent: not InvocationExpressionSyntax } qualified
                when FindField(Unaliased(owner.Name, scope), qualified.Name, scope) is { } field:
                if (field.IsStatic)
                {
                    CheckQualifier(qualified, owner.Name, field.Owner, scope);
                }
                else if (EnclosingMethod(qualified, scope) is { } method)
                {
                    scope.Report(qualified, qualified.NameToken, method.IsStatic ? HlslCompilerSet.Both : HlslCompilerSet.Fxc, method.IsStatic
                        ? DescribeInstanceUse(method.Function, qualified.Name)
                        : $"static でないフィールド '{qualified.Name}' は、{owner.Name}:: では参照できません。{qualified.Name} だけを書いてください。");
                }

                break;

            case IdentifierExpressionSyntax { Name: "this" } self when EnclosingMethod(self, scope) is { IsStatic: true } method:
                scope.Report(self, self.Identifier, HlslCompilerSet.Both, $"static のメソッド '{method.Function.Name}' では、this を使用できません。");
                break;

            case IdentifierExpressionSyntax { Parent: not InvocationExpressionSyntax } identifier when IsInstanceField(identifier, scope):
            case IdentifierExpressionSyntax { Parent: InvocationExpressionSyntax call } argument when !ReferenceEquals(call.Target, argument) && IsInstanceField(argument, scope):
                IdentifierExpressionSyntax used = (IdentifierExpressionSyntax)node;
                scope.Report(used, used.Identifier, HlslCompilerSet.Both, DescribeInstanceUse(EnclosingMethod(used, scope)!.Value.Function, used.Name));
                break;
        }
    }

    private static string DescribeInstanceUse(FunctionDeclarationSyntax method, string member)
        => $"static のメソッド '{method.Name}' では、static でないメンバー '{member}' を使用できません。";

    private static void CheckCall(InvocationExpressionSyntax call, Scope scope)
    {
        if (call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } space } nested)
        {
            // 名前空間の中の構造体 (n::S::f())。同じ名前の構造体が存在しない場合だけ特定できる。
            if (scope.Program.Structs.Count(s => s.Name == space.Name) == 1 && scope.Binder.TryGetStructFunctions(space.Name, nested.Name, out ImmutableArray<FunctionDeclarationSyntax> found)
                && Select([.. found.Where(f => f.Parent is StructDeclarationSyntax)], call, scope) is { } selected && !IsStatic(selected))
            {
                CheckInstanceCall(call, nested.NameToken, space.Name, selected, scope);
            }

            return;
        }

        string? alias = call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax qualifier } ? qualifier.Name : null;
        ImmutableArray<FunctionDeclarationSyntax> candidates;
        bool isInstance = false;

        if (alias is not null && Unaliased(alias, scope) is { } actual && actual != alias)
        {
            candidates = scope.Binder.TryGetStructFunctions(actual, ((MemberAccessExpressionSyntax)call.Target).Name, out ImmutableArray<FunctionDeclarationSyntax> found) ? [.. found.Where(f => f.Parent is StructDeclarationSyntax)] : [];
        }
        else if (HlslMemberCall.Find(scope.Compilation, scope.Program, call) is { IsMethod: true } member)
        {
            candidates = member.Declarations;
            isInstance = member.IsInstance;
        }
        else
        {
            return;
        }

        if (Select(candidates, call, scope) is not { } method || OwnerOf(method) is not { } owner)
        {
            return;
        }

        ShaderSyntaxToken at = (call.Target as MemberAccessExpressionSyntax)?.NameToken ?? call.Target.DescendantTokens().First();

        if (isInstance)
        {
            if (IsStatic(method))
            {
                scope.Report(call, at, HlslCompilerSet.Fxc, $"static のメソッド '{method.Name}' は、変数から呼び出せません。{owner.Name}::{method.Name}() と書いてください。");
            }
        }
        else if (!IsStatic(method))
        {
            CheckInstanceCall(call, at, owner.Name, method, scope);
        }
        else if (alias is not null)
        {
            CheckQualifier((MemberAccessExpressionSyntax)call.Target, alias, owner, scope);
        }
    }

    /// <summary>変数を指定せずに呼び出した、static でないメソッドを検査する。構造体の static でないメソッドの中では、自身のメソッドを呼び出せる。</summary>
    private static void CheckInstanceCall(InvocationExpressionSyntax call, ShaderSyntaxToken at, string type, FunctionDeclarationSyntax method, Scope scope)
    {
        if (EnclosingMethod(call, scope) is { } enclosing)
        {
            if (enclosing.IsStatic)
            {
                scope.Report(call, at, HlslCompilerSet.Both, DescribeInstanceUse(enclosing.Function, method.Name));
                return;
            }

            if (Hierarchy(enclosing.Owner, scope) is not { } related || related.Any(s => s.Name == type))
            {
                return;
            }
        }
        else if (call.Ancestors().Any(a => a is StructDeclarationSyntax or FunctionDeclarationSyntax { QualifierTokens.IsDefaultOrEmpty: false }))
        {
            return;
        }

        scope.Report(call, at, HlslCompilerSet.Both, $"'{method.Name}' は構造体 '{type}' の static でないメソッドなので、{type}:: では呼び出せません。変数から '.' で呼び出してください。");
    }

    /// <summary>FXC は、別名と派生した構造体の名前では、static のメンバーを参照できない。</summary>
    private static void CheckQualifier(MemberAccessExpressionSyntax access, string name, StructDeclarationSyntax owner, Scope scope)
    {
        if (name != owner.Name || owner.AliasTokens.Any(a => ReferenceEquals(a, owner.NameToken)))
        {
            scope.Report(access, access.NameToken, HlslCompilerSet.Fxc, name != owner.Name && scope.Program.Structs.Any(s => s.Name == name)
                ? $"基底の構造体の static のメンバー '{access.Name}' は、{name}:: では参照できません。{owner.Name}::{access.Name} と書いてください。"
                : $"typedef の別名 '{name}' では、static のメンバー '{access.Name}' を参照できません。構造体の名前を指定してください。");
        }
    }

    private static string Unaliased(string name, Scope scope)
        => !scope.Binder.IsStructType(name) && scope.Program.Tree.Root.TypeAliases.TryGetValue(name, out string? target) ? target : name;

    private static bool IsInstanceField(IdentifierExpressionSyntax identifier, Scope scope)
        => !(identifier.Parent is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } qualified && ReferenceEquals(qualified.Target, identifier))
           && EnclosingMethod(identifier, scope) is { IsStatic: true } method
           && scope.Binder.ResolveName(identifier).Kind is not (DeclaredNameKind.Local or DeclaredNameKind.Undecidable)
           && FindField(method.Owner.Name, identifier.Name, scope) is { IsStatic: false };

    /// <summary>式を囲むメソッドと、その構造体。構造体の外で定義したメソッドでは、中の宣言に static を指定する。</summary>
    private static (FunctionDeclarationSyntax Function, StructDeclarationSyntax Owner, bool IsStatic)? EnclosingMethod(ShaderSyntaxNode node, Scope scope)
    {
        if (node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { } function || function.Ancestors().Any(a => a is TemplateDeclarationSyntax))
        {
            return null;
        }

        if (function.Parent is StructDeclarationSyntax structure)
        {
            return (function, structure, IsStatic(function));
        }

        if (function.OwnerName is not { } name || scope.Program.Structs.Where(s => s.Name == name).ToArray() is not [{ } owner])
        {
            return null;
        }

        FunctionDeclarationSyntax[] declared = [.. owner.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == function.Name && f.ParameterList.Count() == function.ParameterList.Count())];
        return declared.Length > 0 && declared.All(d => IsStatic(d) == IsStatic(declared[0])) ? (function, owner, IsStatic(declared[0])) : null;
    }

    /// <summary>構造体と、その基底の構造体。すべてを特定できない場合は <see langword="null"/>。</summary>
    private static List<StructDeclarationSyntax>? Hierarchy(StructDeclarationSyntax structure, Scope scope)
    {
        List<StructDeclarationSyntax> found = [structure];

        while (found[^1].BaseType is { } parent)
        {
            if (scope.Program.Structs.Where(s => s.Name == parent.Name).ToArray() is not [{ } next] || found.Contains(next) || next.Parent is TemplateDeclarationSyntax)
            {
                return null;
            }

            found.Add(next);
        }

        return found;
    }

    /// <summary>構造体と基底の構造体の、どの構成にも存在するフィールド。</summary>
    private static (StructDeclarationSyntax Owner, bool IsStatic)? FindField(string type, string name, Scope scope)
    {
        if (scope.Program.Structs.Where(s => s.Name == type).ToArray() is not [{ Parent: not TemplateDeclarationSyntax } structure] || Hierarchy(structure, scope) is not { } related)
        {
            return null;
        }

        ConditionMap conditions = scope.Compilation.GetConditionMap();

        foreach (StructDeclarationSyntax owner in related)
        {
            VariableDeclarationSyntax[] fields = [.. owner.Fields.Where(f => f.Variables.Any(v => v.Name == name))];

            if (fields.Length > 0)
            {
                return fields is [{ } field] && conditions.GetCondition(field).IsAlways ? (owner, field.HasModifier("static")) : null;
            }
        }

        return null;
    }

    /// <summary>呼び出す多重定義。static の有無が異なる多重定義では、引数の数と型から 1 つに決まる場合だけ返す。</summary>
    private static FunctionDeclarationSyntax? Select(ImmutableArray<FunctionDeclarationSyntax> candidates, InvocationExpressionSyntax call, Scope scope)
    {
        FunctionDeclarationSyntax[] fitting = [.. candidates.Where(c => CallCompatibility.AcceptsArgumentCount(c.ParameterList, call.ArgumentArray.Length))];

        if (fitting.Length > 1 && fitting.Any(f => IsStatic(f) != IsStatic(fitting[0])))
        {
            string?[] types = [.. call.ArgumentArray.Select(a => scope.Types.TypeOf(a)?.Name)];
            fitting = [.. fitting.Where(f => f.ParameterList.Select(p => p.Type.Name).SequenceEqual(types))];
        }

        return fitting.Length > 0 && fitting.All(f => IsStatic(f) == IsStatic(fitting[0])) ? fitting[0] : null;
    }

    private static StructDeclarationSyntax? OwnerOf(FunctionDeclarationSyntax method) => method.Parent as StructDeclarationSyntax;

    private static bool IsStatic(FunctionDeclarationSyntax function) => function.ModifierTokens.Any(m => m.Text == "static");
}
