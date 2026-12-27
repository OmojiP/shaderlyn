using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の、エントリポイントから到達する再帰を検査する (SG0371)。</summary>
/// <remarks>slangc は、呼び出しが取り除かれる場合は誤りにしない。取り除かれないことを確認できない呼び出しは報告しない。</remarks>
internal sealed class SlangRecursionAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.Recursion];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            Dictionary<string, FunctionDeclarationSyntax> functions = program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
                .Where(f => f.IsDefinition && f.Body is not null)
                .GroupBy(f => f.Name, StringComparer.Ordinal)
                // 組み込み関数と同じ名前の関数の中の呼び出しは、組み込み関数を呼び出す場合がある。
                .Where(g => g.Count() == 1 && g.First().Parent is CompilationUnitSyntax && !compilation.TypeSystem.FunctionNames.Contains(g.Key))
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            Dictionary<FunctionDeclarationSyntax, (InvocationExpressionSyntax Call, FunctionDeclarationSyntax Callee)[]> calls = [];

            foreach (FunctionDeclarationSyntax function in functions.Values)
            {
                calls[function] = [.. function.Body!.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                    .Select(c => (c, Callee: CalleeOf(c, functions)))
                    .Where(c => c.Callee is not null && IsKept(c.c, function) && IsSameInstance(c.c, function, c.Callee))
                    .Select(c => (c.c, c.Callee!))];
            }

            SlangExecutedCode? executed = null;
            FunctionDeclarationSyntax[] all = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];
            ILookup<string, InvocationExpressionSyntax> differentiated = program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                .Where(c => SlangCustomDerivativeAnalyzer.DifferentiatedFunction(c) is not null).ToLookup(c => SlangCustomDerivativeAnalyzer.DifferentiatedFunction(c)!.Value.Name);

            // slangc は、循環の外から呼び出された関数の中の呼び出しだけに誤りを出力する。

            foreach (FunctionDeclarationSyntax function in functions.Values)
            {
                if (calls[function].Where(c => Reaches(c.Callee, function, calls)).Select(c => c.Call).FirstOrDefault() is not { } recursive
                    || !compilation.IsReportable(recursive)
                    || recursive.GetLocation() is not { } location
                    || (!(executed ??= new(compilation, program)).IsCalled(function, caller => !Reaches(function, caller, calls)) && !IsDifferentiated(function)))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.Recursion, location,
                    $"関数 '{function.Name}' が、直接または間接に自分自身を呼び出しています。Slang では再帰を使用できません。"));
            }

            // fwd_diff(f)・bwd_diff(f) は、自分で書いた微分の関数が存在しない場合に、f の中の呼び出しを微分する。
            bool IsDifferentiated(FunctionDeclarationSyntax function)
                => differentiated[function.Name].Any(c => SlangCustomDerivativeAnalyzer.DerivativeOf(function, SlangCustomDerivativeAnalyzer.DifferentiatedFunction(c)!.Value.Backward, all) is null
                                                          && executed!.IsExecuted(c));
        }
    }

    private static FunctionDeclarationSyntax? CalleeOf(InvocationExpressionSyntax call, Dictionary<string, FunctionDeclarationSyntax> functions)
    {
        return SlangExecutedCode.CalleeName(call) is { } name && functions.TryGetValue(name, out FunctionDeclarationSyntax? callee)
            && callee.ParameterList.Count() == call.ArgumentExpressions.Count() ? callee : null;
    }

    /// <summary>ジェネリックでない関数の呼び出しか、自分の仮引数をそのまま型引数にした自分自身の呼び出しか。</summary>
    private static bool IsSameInstance(InvocationExpressionSyntax call, FunctionDeclarationSyntax caller, FunctionDeclarationSyntax callee)
    {
        if (callee.GenericParameterTokens.IsDefaultOrEmpty)
        {
            return caller.GenericParameterTokens.IsDefaultOrEmpty;
        }

        if (caller != callee)
        {
            return false;
        }

        ImmutableArray<ShaderSyntaxToken> written = call.Target is GenericNameExpressionSyntax generic ? generic.TypeArguments : call.TypeArgumentTokens;
        string[] arguments = [.. written.Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Select(t => t.Text)];
        int[] positions = [.. arguments.Select(a => callee.GenericParameterTokens.Select(t => t.Text).ToList().IndexOf(a))];

        // 仮引数の数と順序も一致すること。
        return arguments.Length > 0
            && arguments.Length == callee.GenericParameterTokens.Count(t => t.Kind == ShaderSyntaxKind.CommaToken) + 1
            && positions.All(p => p >= 0)
            && positions.Zip(positions.Skip(1)).All(p => p.First < p.Second);
    }

    private static bool Reaches(
        FunctionDeclarationSyntax from,
        FunctionDeclarationSyntax target,
        Dictionary<FunctionDeclarationSyntax, (InvocationExpressionSyntax Call, FunctionDeclarationSyntax Callee)[]> calls)
    {
        HashSet<FunctionDeclarationSyntax> seen = [from];
        Queue<FunctionDeclarationSyntax> queue = new(seen);

        while (queue.TryDequeue(out FunctionDeclarationSyntax? current))
        {
            if (current == target)
            {
                return true;
            }

            foreach ((_, FunctionDeclarationSyntax callee) in calls[current])
            {
                if (seen.Add(callee))
                {
                    queue.Enqueue(callee);
                }
            }
        }

        return false;
    }

    /// <summary>呼び出しを囲む条件と、前にある <c>return</c> の条件が、どれも関数の仮引数と 0 でない範囲の比較か。</summary>
    private static bool IsKept(InvocationExpressionSyntax call, FunctionDeclarationSyntax function)
    {
        SyntaxNode child = call;

        for (SyntaxNode? parent = call.Parent; parent is not null && parent != function; child = parent, parent = parent.Parent)
        {
            switch (parent)
            {
                case BlockStatementSyntax block:
                    foreach (StatementSyntax previous in block.Statements.TakeWhile(s => s != child))
                    {
                        if (previous.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or JumpStatementSyntax or IncompleteStatementSyntax)
                            && previous is not IfStatementSyntax { ElseStatement: null } | !DependsOnParameter((previous as IfStatementSyntax)?.Condition, function))
                        {
                            return false;
                        }
                    }

                    break;

                case IfStatementSyntax branch when child != branch.Condition && !DependsOnParameter(branch.Condition, function):
                case ConditionalExpressionSyntax conditional when child != conditional.Condition && !DependsOnParameter(conditional.Condition, function):
                case StatementSyntax and not (IfStatementSyntax or ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax):
                case BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken }:
                    return false;
            }
        }

        return true;
    }

    private static bool DependsOnParameter(ExpressionSyntax? condition, FunctionDeclarationSyntax function)
    {
        while (condition is ParenthesizedExpressionSyntax parenthesized)
        {
            condition = parenthesized.Expression;
        }

        return condition is BinaryExpressionSyntax { Left: IdentifierExpressionSyntax name, Right: LiteralExpressionSyntax } comparison
            && comparison.OperatorToken.Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.LessThanEqualsToken or ShaderSyntaxKind.GreaterThanToken
                or ShaderSyntaxKind.GreaterThanEqualsToken or ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken
            && function.ParameterList.Any(p => p.Name == name.Name && p.Type.Name is "int" or "float" or "half" or "double");
    }
}
