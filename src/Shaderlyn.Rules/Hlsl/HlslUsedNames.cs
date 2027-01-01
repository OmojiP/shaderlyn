using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>エントリポイントごとに、実行されるコードが参照する名前を集める。</summary>
/// <remarks>
/// DXC と FXC は、エントリポイントごとに使用しないリソースを取り除いてから、レジスタを割り当てる。
/// 呼び出し先を 1 つに特定できないメソッドとテンプレートは、同じ名前のすべての関数を呼び出すものとして扱う。
/// </remarks>
internal static class HlslUsedNames
{
    /// <summary>エントリポイントごとの、参照する名前。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">木。</param>
    /// <returns>エントリポイントの名前と、参照する名前の組。エントリポイントを特定できない場合とライブラリでは空。</returns>
    public static IEnumerable<(string Entry, HashSet<string> Names)> ByEntryPoint(ShaderCompilation compilation, AnalyzedProgram program)
    {
        if (program.Tree.Language is not HlslLanguageOptions || compilation.IsSlang || program.Unit.Target is { Stage: HlslShaderStage.Library })
        {
            yield break;
        }

        ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => f.IsDefinition)];
        ILookup<string, FunctionDeclarationSyntax> definitions = program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
            .Where(f => f.IsDefinition).ToLookup(f => f.IsOperator ? string.Empty : f.Name, StringComparer.Ordinal);
        ILookup<string, VariableDeclaratorSyntax> statics = program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>()
            .Where(d => d.HasModifier("static")).SelectMany(d => d.Variables).ToLookup(v => v.Name, StringComparer.Ordinal);
        HlslConstantEvaluator constants = new(compilation, program, new HlslAggregateTypes(compilation, program));

        foreach (FunctionDeclarationSyntax entry in StageRestrictedFeatureAnalyzer.Entries(program, functions).Select(e => e.Function).Distinct())
        {
            (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
                StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, SymbolCondition.Always);

            HashSet<string> names = new(StringComparer.Ordinal);
            HashSet<SyntaxNode> visited = new(ReferenceEqualityComparer.Instance);
            HashSet<SyntaxNode> followed = new(reached, ReferenceEqualityComparer.Instance);

            // パッチ定数関数のリソースは、ハルシェーダーの本体と同じレジスタの空間に割り当てられる。
            IEnumerable<FunctionDeclarationSyntax> patches = entry.Attributes
                .Where(a => a.Is("patchconstantfunc") && a.ArgumentTokens.Length == 1)
                .SelectMany(a => definitions[a.ArgumentTokens[0].Text.Trim('"')]);
            Queue<SyntaxNode> pending = new(reached.Concat(definitions[string.Empty]).Concat(patches));

            while (pending.TryDequeue(out SyntaxNode? code))
            {
                if (!visited.Add(code))
                {
                    continue;
                }

                foreach (ShaderSyntaxNode node in code.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
                {
                    if (node is not (IdentifierExpressionSyntax or InvocationExpressionSyntax)
                        || (code is FunctionDeclarationSyntax { Body: { } body } function
                            && (StageRestrictedFeatureAnalyzer.MayBeRemoved(node, body, constants)
                                || StageRestrictedFeatureAnalyzer.IsInBranchNotTaken(node, function, calls, () => compilation.GetExpressionTypeBinder(program)))))
                    {
                        continue;
                    }

                    if (node is IdentifierExpressionSyntax identifier)
                    {
                        if (!names.Contains(identifier.Name) && !IsLocal(identifier) && names.Add(identifier.Name))
                        {
                            foreach (VariableDeclaratorSyntax variable in statics[identifier.Name])
                            {
                                pending.Enqueue(variable);
                            }
                        }

                        continue;
                    }

                    InvocationExpressionSyntax call = (InvocationExpressionSyntax)node;
                    string? name = call.Target is MemberAccessExpressionSyntax method ? method.Name : call.TargetName;

                    if (compilation.ResolveCallee(call, program) is { } resolved)
                    {
                        if (!followed.Contains(code))
                        {
                            pending.Enqueue(resolved);
                        }
                    }
                    else if (name is { Length: > 0 })
                    {
                        foreach (FunctionDeclarationSyntax callee in definitions[name[(name.LastIndexOf(':') + 1)..]])
                        {
                            pending.Enqueue(callee);
                        }
                    }
                }
            }

            yield return (entry.Name, names);
        }

        bool IsLocal(IdentifierExpressionSyntax identifier)
            => compilation.GetExpressionTypeBinder(program).ResolveName(identifier) is { Candidates.IsDefaultOrEmpty: false, Kind: not DeclaredNameKind.Global };
    }
}
