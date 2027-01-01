using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>一度も値を代入していない成分が存在する、<c>out</c> の仮引数 (FXC) と、エントリポイントのシステム値の出力 (DXC と FXC) を報告する (HL0606)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、型と代入の仕方の組をコンパイルした結果に基づく。一部の経路だけで代入している場合は、どちらのコンパイラも誤りにしない。</remarks>
internal sealed partial class UnwrittenOutputAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.UnwrittenOutput;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        CheckEntryPoint(node, scope);

        if (node is not FunctionDeclarationSyntax { Body: { } body } function
            || !function.ParameterList.Any(IsOutput)
            || !HlslCompilerSets.Of(scope.Program.Tree.Hlsl()).HasFlag(HlslCompilerSet.Fxc)
            || node.Ancestors().OfType<TemplateDeclarationSyntax>().Any()
            || body.DescendantNodesAndSelf().Any(n => n is IncompleteStatementSyntax or IncompleteExpressionSyntax)
            || !IsCalled(function, scope, []))
        {
            return;
        }

        foreach (ParameterSyntax parameter in function.ParameterList.Where(IsOutput))
        {
            if (HlslComponent.Create(scope.Types.Declared(parameter.Type.Name, parameter.AllArrayRanks), scope) is not { } value)
            {
                continue;
            }

            HashSet<HlslComponent> written = [];

            foreach (HlslWrite write in HlslWrite.Enumerate(body, scope).Where(w => HlslWrite.RootOf(w.Target)?.Name == parameter.Name))
            {
                if (!IndexRangeAnalyzer.IsDead(write.Node, scope.Constants, HlslConstantForm.Propagated) && !CopiesUnwritten(write.Node))
                {
                    written.UnionWith(value.Select(write.Target, scope).Leaves);
                }
            }

            // v.x = v.y のように、まだ代入していない成分をそのまま入れても、代入したことにならない。
            bool CopiesUnwritten(ExpressionSyntax node)
                => node is AssignmentExpressionSyntax { OperatorToken.Text: "=", Right: MemberAccessExpressionSyntax or IdentifierExpressionSyntax or ElementAccessExpressionSyntax } copy
                   && copy.Parent?.Parent == body && HlslWrite.RootOf(copy.Right)?.Name == parameter.Name
                   && value.Select(copy.Right, scope) is ({ } copied, true) && copied.All(c => !written.Contains(c));

            if (value.FindUnwritten(written) is { } missing)
            {
                string subject = missing.Length == 0 ? $"'{parameter.Name}' に" : $"'{parameter.Name}' の '{missing}' に";
                scope.Report(parameter, parameter.NameToken, HlslCompilerSet.Fxc, $"out の仮引数 {subject}、値を一度も代入していません");
            }
        }
    }

    private static bool IsOutput(ParameterSyntax parameter)
        => parameter.ModifierTokens.Any(m => m.Text == "out") && !parameter.ModifierTokens.Any(m => m.Text is "in" or "inout");

    /// <summary>エントリポイントから、実行される可能性がある呼び出しで到達するか。エントリポイント自身は含まない。</summary>
    private static bool IsCalled(FunctionDeclarationSyntax function, Scope scope, HashSet<FunctionDeclarationSyntax> visited)
    {
        if (!visited.Add(function) || scope.Compilation.GetReachableFunctions(scope.Program) is not { } reachable)
        {
            return false;
        }

        int count = function.ParameterList.Count();

        foreach (InvocationExpressionSyntax call in scope.Program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            string? name = call.Target is MemberAccessExpressionSyntax member ? member.Name : call.TargetName;

            if (name != function.Name || call.ArgumentExpressions.Count() != count
                || HlslConstantEvaluator.FunctionOf(call) is not { } caller || caller == function
                || IndexRangeAnalyzer.IsDead(call, scope.Constants, HlslConstantForm.Propagated)
                || !Calls(call, function, scope))
            {
                continue;
            }

            bool isEntry = reachable.Contains(caller) && scope.Program.EntryPoints.Any(e => e.Name == caller.Name);

            if (isEntry || IsCalled(caller, scope, visited))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>呼び出し先を、この関数 1 つに特定できるか。</summary>
    internal static bool Calls(InvocationExpressionSyntax call, FunctionDeclarationSyntax function, Scope scope)
    {
        int count = function.ParameterList.Count();

        if (HlslMemberCall.Find(scope.Compilation, scope.Program, call) is { } member)
        {
            return member.Declarations.Count(d => d.ParameterList.Count() == count) == 1 && member.Declarations.Contains(function);
        }

        return call.Target is IdentifierExpressionSyntax
               && function.Parent is CompilationUnitSyntax
               && scope.Compilation.GetFunctionDeclarations(function.Name, scope.Program).Where(f => f.Body is not null && f.ParameterList.Count() == count).ToArray() is [{ } only]
               && only == function;
    }
}
