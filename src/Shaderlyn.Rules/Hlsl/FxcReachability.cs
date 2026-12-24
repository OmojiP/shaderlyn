using Shaderlyn.Semantics.Programs;
using System.Collections.Frozen;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

/// <summary>FXC だけでコンパイルする木で、関数がコンパイルされるか (エントリポイントから到達するか) を判定する。</summary>
/// <remarks>
/// FXC は、エントリポイントから到達しない関数の中の誤りの一部 (範囲外の添字 X3504、値を返さない経路 X3507) を報告しない。
/// DXC は到達しない関数の中でも報告するので、DXC を含む木では、どの関数もコンパイルされるものとする。
/// </remarks>
internal sealed class FxcReachability(ShaderCompilation compilation)
{
    private readonly Dictionary<AnalyzedProgram, FrozenSet<FunctionDeclarationSyntax>?> _reachable = [];

    /// <summary>ノードを含む関数が、FXC にコンパイルされるか。</summary>
    /// <param name="program">ノードが属する木。</param>
    /// <param name="node">ノード。</param>
    /// <returns>
    /// コンパイルされるなら <see langword="true"/>。関数の外のノード、FXC だけでコンパイルする木でない場合、エントリポイントが分からない場合も <see langword="true"/>。
    /// </returns>
    /// <remarks>設定のエントリポイントが無いライブラリでは、<c>[shader("…")]</c> を付けた関数と <c>export</c> の関数から到達するものとする。</remarks>
    public bool IsCompiled(AnalyzedProgram program, ShaderSyntaxNode node)
    {
        if (program.Tree.Language is not HlslLanguageOptions { Dialects: { IsDefaultOrEmpty: false } dialects }
            || !dialects.All(d => d.Compiler == HlslCompiler.Fxc))
        {
            return true;
        }

        FunctionDeclarationSyntax? function = node as FunctionDeclarationSyntax;

        for (Core.Syntax.SyntaxNode? current = node.Parent; function is null && current is not null; current = current.Parent)
        {
            function = current as FunctionDeclarationSyntax;
        }

        if (function is null)
        {
            return true;
        }

        if (!_reachable.TryGetValue(program, out FrozenSet<FunctionDeclarationSyntax>? reachable))
        {
            reachable = compilation.GetReachableFunctions(program);

            if (reachable is null && program.Unit.Target is { Stage: HlslShaderStage.Library })
            {
                HashSet<FunctionDeclarationSyntax> found = [];

                foreach (FunctionDeclarationSyntax root in program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>()
                             .Where(f => f.Attributes.Any(a => a.Name == "shader") || f.ModifierTokens.Any(m => m.Text == "export")))
                {
                    found.Add(root);
                    found.UnionWith(compilation.EnumerateCallees(root, program, int.MaxValue).Select(c => c.Function));
                }

                reachable = found.ToFrozenSet();
            }

            reachable = reachable is null ? null : IncludeMembers(program, reachable);
            _reachable[program] = reachable;
        }

        return reachable is null || reachable.Contains(function);
    }

    /// <summary>到達する関数から呼び出すメソッドと名前空間の関数を、到達する関数に加える。</summary>
    private FrozenSet<FunctionDeclarationSyntax> IncludeMembers(AnalyzedProgram program, FrozenSet<FunctionDeclarationSyntax> reachable)
    {
        HashSet<FunctionDeclarationSyntax> found = [.. reachable];
        Queue<FunctionDeclarationSyntax> pending = new(reachable);

        while (pending.TryDequeue(out FunctionDeclarationSyntax? function))
        {
            foreach (InvocationExpressionSyntax call in function.Body?.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>() ?? [])
            {
                if (HlslMemberCall.Find(compilation, program, call) is not { } member)
                {
                    continue;
                }

                foreach (FunctionDeclarationSyntax callee in member.Declarations
                             .Where(d => CallCompatibility.AcceptsArgumentCount(d.ParameterList, call.ArgumentExpressions.Count()))
                             .SelectMany(d => compilation.EnumerateCallees(d, program, int.MaxValue).Select(c => c.Function).Prepend(d)))
                {
                    if (found.Add(callee))
                    {
                        pending.Enqueue(callee);
                    }
                }
            }
        }

        return found.Count == reachable.Count ? reachable : found.ToFrozenSet();
    }
}
