using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>1 つのリソースが使用するレジスタ。</summary>
/// <param name="Name">変数の名前。</param>
/// <param name="Type">変数の型。</param>
/// <param name="Letter">レジスタの種類。</param>
/// <param name="Space">レジスタの空間。</param>
/// <param name="Start">先頭の番号。コンパイラが割り当てる場合は <see langword="null"/>。</param>
/// <param name="Length">使用する番号の数。</param>
/// <param name="IsArray">配列か。FXC は、配列のうち使用する要素だけを照合する。</param>
/// <param name="Condition">宣言が存在する構成。</param>
/// <param name="Group">同じレジスタを使用する変数の集まりの名前 (定数バッファの名前など)。</param>
/// <param name="Owner">宣言。</param>
/// <param name="At">報告する位置。<c>register</c> か、変数の名前。</param>
internal sealed record ResourceBinding(string Name, string Type, char Letter, string Space, long? Start, long Length, bool IsArray, SymbolCondition Condition, string Group, ShaderSyntaxNode Owner, ShaderSyntaxToken At)
{
    /// <summary>カウンターを使用するか。</summary>
    public bool HasCounter { get; init; }

    /// <summary>先頭の番号が範囲に含まれない場合に、誤りにするコンパイラ。</summary>
    public HlslCompilerSet Rejecting => IsArray ? HlslCompilerSet.Dxc : HlslCompilerSet.Both;

    /// <summary>エントリポイントの出力に影響することを確認できるリソース。</summary>
    public static IEnumerable<ResourceBinding> FindUsed(FunctionDeclarationSyntax entry, HlslNodeAnalyzer.Scope scope)
    {
        (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
            StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(scope.Compilation, scope.Program, entry, SymbolCondition.Always);
        HlslValueUse use = new(scope.Compilation, scope.Program, scope.Constants, scope.Types, entry);
        ILookup<string, ResourceBinding> bindings = DeclaredIn(scope).ToLookup(b => b.Name, StringComparer.Ordinal);
        HashSet<string> found = new(StringComparer.Ordinal);

        foreach (FunctionDeclarationSyntax function in reached)
        {
            foreach (IdentifierExpressionSyntax identifier in function.Body?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>() ?? [])
            {
                if (!found.Contains(identifier.Name)
                    && bindings[identifier.Name].ToArray() is [{ } binding]
                    && scope.Binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global }
                    && RegisterRangeAnalyzer.IsUsed(identifier, function, calls, use, scope.Constants))
                {
                    found.Add(identifier.Name);
                    yield return binding with { HasCounter = binding.Type is "AppendStructuredBuffer" or "ConsumeStructuredBuffer" || reached.Any(f => UsesCounter(f, binding.Name)) };
                }
            }
        }
    }

    private static bool UsesCounter(FunctionDeclarationSyntax function, string name)
        => function.Body?.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
            .Any(m => m.Name is "IncrementCounter" or "DecrementCounter" && m.Target is IdentifierExpressionSyntax target && target.Name == name) == true;

    /// <summary>関数の外で宣言した、レジスタを使用する変数。</summary>
    /// <remarks>番号を指定しない宣言が 1 つだけで、0 番を指定した宣言が存在しない場合は、コンパイラが 0 番を割り当てる。</remarks>
    private static IEnumerable<ResourceBinding> DeclaredIn(HlslNodeAnalyzer.Scope scope)
    {
        ImmutableArray<DeclarationSyntax> declarations = scope.Program.Tree.Root.Declarations;
        ResourceBinding[] all = [.. declarations.SelectMany(d => BindingsOf(d, scope))];

        // レジスタを特定できない宣言が存在する場合は、番号を推定しない。
        bool isCertain = declarations.All(d => d switch
        {
            VariableDeclarationSyntax variables => variables.HasModifier("static") || variables.HasModifier("groupshared") || variables.Variables.All(v => all.Any(b => ReferenceEquals(b.Owner, v))),
            ConstantBufferDeclarationSyntax buffer => all.Any(b => ReferenceEquals(b.Owner, buffer)),
            NamespaceDeclarationSyntax => false,
            _ => true,
        });

        return all.Select(b => b.Start is null && isCertain
            && all.All(o => o.Letter != b.Letter || o.Space != b.Space || (o.Start is null ? o.Group == b.Group : o.Start > 0 && b.Length == 1)) ? b with { Start = 0 } : b);
    }

    /// <summary>宣言に含まれる変数ごとの、使用するレジスタ。特定できないものは返さない。</summary>
    private static IEnumerable<ResourceBinding> BindingsOf(ShaderSyntaxNode node, HlslNodeAnalyzer.Scope scope)
    {
        if (node is ConstantBufferDeclarationSyntax buffer)
        {
            char letter = buffer.Keyword.Text.Equals("tbuffer", StringComparison.OrdinalIgnoreCase) ? 't' : 'b';
            SymbolCondition when = scope.Compilation.GetEffectiveCondition(buffer, scope.Program);
            (long? Start, string Space)? register = buffer.Semantics.Where(s => s.Name == "register").ToArray() switch
            {
                [] => (null, "space0"),
                [{ } annotation] => RegisterRangeAnalyzer.Parse(annotation, letter),
                _ => null,
            };

            return when.IsUnknown || register is not { } at ? []
                : buffer.Fields.SelectMany(f => f.Variables).Select(v => new ResourceBinding(v.Name, buffer.Keyword.Text, letter, at.Space, at.Start, 1, IsArray: false, when, buffer.Name, buffer, buffer.Semantics.IsEmpty ? buffer.Keyword : buffer.Semantics[0].NameToken));
        }

        if (node is not VariableDeclarationSyntax declaration || declaration.HasModifier("static") || declaration.HasModifier("groupshared"))
        {
            return [];
        }

        // 数値のグローバル変数は、コンパイラが作成する 1 つの定数バッファに入る。
        if (scope.IsNumeric(declaration.Type.Name))
        {
            SymbolCondition when = scope.Compilation.GetEffectiveCondition(declaration, scope.Program);
            return when.IsUnknown ? []
                : declaration.Variables.Where(v => v.Semantics.IsEmpty).Select(v => new ResourceBinding(v.Name, declaration.Type.Name, 'b', "space0", null, 1, IsArray: false, when, "$Globals", v, v.NameToken));
        }

        return RegisterRangeAnalyzer.ResourcesOf(scope.Compilation, scope.Program, declaration)
            .Select(r => new ResourceBinding(r.Variable.Name, declaration.Type.Name, r.Letter, r.Space, r.Start, r.IsUnbounded ? 1 : r.Length, r.Variable.IsArray, r.Condition,
                r.Variable.Name, r.Variable, r.Annotation?.NameToken ?? r.Variable.NameToken));
    }
}
