using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>1 つのエントリポイントでの、同じバッファの <c>IncrementCounter</c> と <c>DecrementCounter</c> の使用を報告する (HL0609)。</summary>
/// <remarks>規則は FXC 10.1 と DXC 1.10 の実測に基づく。DXC は、シェーダーモデル 6.6 以降とライブラリでは誤りにしない。配列の要素は、FXC では別のバッファとして扱い、DXC では同じバッファとして扱う。</remarks>
internal sealed class CounterDirectionAnalyzer : HlslNodeAnalyzer
{
    private const int MaxDepth = 8;

    /// <param name="Name">グローバル変数か、そのフィールド。</param>
    /// <param name="Element">配列の要素。配列でない場合は空文字列、添字を特定できない場合は <see langword="null"/>。</param>
    private readonly record struct Buffer(string Name, string? Element);

    private sealed record Use(InvocationExpressionSyntax Call, bool IsIncrement, HashSet<Buffer> Buffers, SymbolCondition When);

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.MixedCounterDirection;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not FunctionDeclarationSyntax { Body: not null } entry
            || !scope.Program.EntryPoints.Any(e => e.Name == entry.Name)
            || scope.Program.Unit.Target is { Stage: HlslShaderStage.Library })
        {
            return;
        }

        ConditionMap conditions = scope.Compilation.GetConditionMap();
        List<(FunctionDeclarationSyntax Function, SymbolCondition When)> functions = [(entry, conditions.GetCondition(entry))];
        List<Use> uses = [];

        // 実行される可能性がある呼び出しだけをたどる。
        for (int i = 0; i < functions.Count; i++)
        {
            foreach (CalledFunction called in scope.Compilation.EnumerateCallees(functions[i].Function, scope.Program, 1))
            {
                if (called.Function.Body is not null && functions.All(f => !ReferenceEquals(f.Function, called.Function)) && !MayBeSkipped(called.Call, functions[i].Function))
                {
                    functions.Add((called.Function, functions[i].When.And(called.When)));
                }
            }
        }

        foreach ((FunctionDeclarationSyntax function, SymbolCondition when) in functions)
        {
            foreach (InvocationExpressionSyntax call in function.Body!.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (call.Target is MemberAccessExpressionSyntax { Name: "IncrementCounter" or "DecrementCounter" } method
                    && !MayBeSkipped(call, function))
                {
                    uses.Add(new Use(call, method.Name == "IncrementCounter", Resolve(method.Target, function, 0), when.And(conditions.GetCondition(call))));
                }
            }
        }

        bool isCheckedByDxc = HlslShaderModels.OfDxc(scope.Compilation, scope.Program) is < 66;

        foreach (Use decrement in uses.Where(u => !u.IsIncrement))
        {
            foreach (Use increment in uses.Where(u => u.IsIncrement))
            {
                SymbolCondition both = decrement.When.And(increment.When);

                if (both.IsUnknown || !conditions.IsPossible(both)
                    || decrement.Buffers.FirstOrDefault(d => increment.Buffers.Any(i => i.Name == d.Name)) is not { Name: { } name })
                {
                    continue;
                }

                bool isSameElement = decrement.Buffers.Any(d => d.Element is not null && increment.Buffers.Contains(d));

                scope.Report(
                    decrement.Call,
                    decrement.Call.Target.DescendantTokens().Last(),
                    (isSameElement ? HlslCompilerSet.Fxc : HlslCompilerSet.None) | (isCheckedByDxc ? HlslCompilerSet.Dxc : HlslCompilerSet.None),
                    $"エントリポイント '{entry.Name}' は、'{name}' のカウンターに IncrementCounter と DecrementCounter の両方を使用しています。1 つのシェーダーで使用できるのは片方だけです",
                    both);
                break;
            }
        }

        // 定数の実引数によって、実行されない場合があるコードも除く。
        bool MayBeSkipped(ShaderSyntaxNode use, FunctionDeclarationSyntax function)
            => StageRestrictedFeatureAnalyzer.MayBeRemoved(use, function.Body!, scope.Constants)
                || (!ReferenceEquals(function, entry)
                    && use.Ancestors().TakeWhile(a => !ReferenceEquals(a, function)).Any(a => a switch
                    {
                        IfStatementSyntax branch => DependsOnLocal(branch.Condition),
                        SwitchStatementSyntax choice => DependsOnLocal(choice.Expression),
                        ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or ConditionalExpressionSyntax => true,
                        _ => false,
                    }));

        bool DependsOnLocal(ShaderSyntaxNode condition)
            => condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => scope.Binder.ResolveName(i) is not { Kind: DeclaredNameKind.Global });

        // 変数が指すグローバルなバッファ。特定できない場合は空。
        HashSet<Buffer> Resolve(ExpressionSyntax target, FunctionDeclarationSyntax function, int depth)
        {
            if (depth > MaxDepth)
            {
                return [];
            }

            switch (target)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return Resolve(parenthesized.Expression, function, depth + 1);

                case ElementAccessExpressionSyntax element:
                    string? index = scope.Constants.Evaluate(element.Index) is { } constant ? $"[{constant.Value}]" : null;
                    return [.. Resolve(element.Target, function, depth + 1).Select(b => b with { Element = index is null || b.Element is null ? null : b.Element + index })];

                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                    return [.. Resolve(member.Target, function, depth + 1).Select(b => b with { Name = $"{b.Name}.{member.Name}" })];

                case IdentifierExpressionSyntax identifier when scope.Binder.ResolveName(identifier) is { Candidates: [{ Declarator: { } declarator }] } resolved:
                    if (declarator is ParameterSyntax parameter)
                    {
                        int position = function.ParameterList.ToList().IndexOf(parameter);

                        return [.. functions.SelectMany(f => f.Function.Body!.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                            .Where(c => c.TargetName == function.Name && c.ArgumentExpressions.Count() > position && !MayBeSkipped(c, f.Function))
                            .SelectMany(c => Resolve(c.ArgumentExpressions.ElementAt(position), f.Function, depth + 1)))];
                    }

                    if (declarator is not VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable)
                    {
                        return [];
                    }

                    if (resolved.Kind == DeclaredNameKind.Global && !declaration.HasModifier("static"))
                    {
                        return [new Buffer(identifier.Name, string.Empty)];
                    }

                    ShaderSyntaxNode writable = resolved.Kind == DeclaredNameKind.Global ? scope.Program.Tree.Root : function;

                    return variable.Initializer is { } initializer and not InitializerListExpressionSyntax
                        && !writable.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => HlslWrite.RootOf(a.Left)?.Name == identifier.Name)
                        ? Resolve(initializer, function, depth + 1)
                        : [];

                default:
                    return [];
            }
        }
    }
}
