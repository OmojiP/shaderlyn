using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>式の値が、エントリポイントのどれかの出力に確実に影響するかを、エントリポイントから到達する関数を含めて判定する。</summary>
internal sealed class HlslOutputUse(ShaderCompilation compilation)
{
    private readonly Dictionary<AnalyzedProgram, List<(HashSet<FunctionDeclarationSyntax> Reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> Calls, HlslValueUse Use)>> _entries = [];

    /// <summary>木の式の型を求める仕組み。</summary>
    public ExpressionTypeBinder BinderOf(AnalyzedProgram program) => compilation.GetExpressionTypeBinder(program);

    /// <summary>値が出力に影響するか。</summary>
    public bool IsOutput(AnalyzedProgram program, ExpressionSyntax value)
        => HlslConstantEvaluator.FunctionOf(value) is { } function && EntriesOf(program).Any(e => e.Reached.Contains(function) && e.Use.IsOutput(value, function, e.Calls));

    private List<(HashSet<FunctionDeclarationSyntax> Reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> Calls, HlslValueUse Use)> EntriesOf(AnalyzedProgram program)
    {
        if (_entries.TryGetValue(program, out var entries))
        {
            return entries;
        }

        _entries[program] = entries = [];
        HlslAggregateTypes types = new(compilation, program);
        HlslConstantEvaluator constants = new(compilation, program, types);
        ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];

        FunctionDeclarationSyntax[] roots = [.. StageRestrictedFeatureAnalyzer.Entries(program, functions).Select(e => e.Function).Distinct()];

        // slangc は、コンパイル先だけを指定した場合、[numthreads] だけを付けた関数もエントリポイントにする。
        if (program.Unit.Target is null && compilation.Environment is Semantics.Environments.SlangEnvironment { Target: not null })
        {
            roots = [.. roots.Union(functions.Where(f => f.Attributes.Any(a => a.Name == "numthreads")))];
        }

        foreach (FunctionDeclarationSyntax entry in roots)
        {
            (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
                StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, SymbolCondition.Always);
            entries.Add(([.. reached], calls, new HlslValueUse(compilation, program, constants, types, entry)));
        }

        return entries;
    }
}
