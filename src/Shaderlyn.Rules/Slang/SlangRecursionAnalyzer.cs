using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の、エントリポイントから到達する再帰を検査する (SG0601)。</summary>
/// <remarks>呼び出しが取り除かれないことと、呼び出す関数は <see cref="SlangExecutedCode"/> で判定する。</remarks>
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
            SlangExecutedCode executed = new(compilation, program);
            SlangGenericValues generics = new(compilation, program, executed);
            FunctionDeclarationSyntax[] all = [.. SlangExecutedCode.FunctionsOf(program.Tree.Root)];
            Dictionary<FunctionDeclarationSyntax, (ExpressionSyntax Call, FunctionDeclarationSyntax Callee)[]> calls = all.Where(f => f.Body is not null)
                .ToDictionary(f => f, f => executed.UsesIn(f).Where(c => IsSameInstance(c.Use, f, c.Callee, generics)).ToArray());

            foreach (FunctionDeclarationSyntax function in all.Where(f => f.Body is not null && !f.GenericParameterTokens.IsDefaultOrEmpty))
            {
                // 条件で終わる可能性がある再帰は、型引数の値によって終わる。
                if (function.Body!.DescendantNodesAndSelf().Any(n => n is IfStatementSyntax or ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax or ConditionalExpressionSyntax
                        or BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken })
                    || executed.UsesIn(function).FirstOrDefault(c => c.Callee == function && c.Use is InvocationExpressionSyntax && !IsSameInstance(c.Use, function, function, generics)).Use is not { } growing
                    || !HasWrittenArguments((InvocationExpressionSyntax)growing)
                    || !executed.IsCalled(function, caller => caller != function)
                    || !compilation.IsReportable(growing) || growing.GetLocation() is not { } at)
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.Recursion, at,
                    $"{Describe(function)}が、型引数を変えながら自分自身を呼び出し続けます。特殊化が終わらないため、コンパイルできません。"));
            }

            // 循環に含まれない関数を取り除く。
            while (calls.Where(c => !c.Value.Any(v => calls.ContainsKey(v.Callee))).Select(c => c.Key).ToArray() is { Length: > 0 } leaves)
            {
                foreach (FunctionDeclarationSyntax leaf in leaves)
                {
                    calls.Remove(leaf);
                }
            }

            if (calls.Count == 0)
            {
                continue;
            }

            ILookup<string, InvocationExpressionSyntax> differentiated = program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                .Where(c => SlangCustomDerivativeAnalyzer.DifferentiatedFunction(c) is not null).ToLookup(c => SlangCustomDerivativeAnalyzer.DifferentiatedFunction(c)!.Value.Name);

            // slangc は、循環の外から呼び出された関数の中の呼び出しだけに誤りを出力する。
            foreach (FunctionDeclarationSyntax function in calls.Keys)
            {
                if (calls[function].Where(c => Reaches(c.Callee, function, calls)).Select(c => c.Call).FirstOrDefault() is not { } recursive
                    || !compilation.IsReportable(recursive)
                    || recursive.GetLocation() is not { } location
                    || (!executed.IsCalled(function, caller => !Reaches(function, caller, calls)) && !IsDifferentiated(function)))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.Recursion, location,
                    $"{Describe(function)}が、直接または間接に自分自身を呼び出しています。Slang では再帰を使用できません。"));
            }

            // fwd_diff(f)・bwd_diff(f) は、自分で書いた微分の関数が存在しない場合に、f の中の呼び出しを微分する。
            bool IsDifferentiated(FunctionDeclarationSyntax function)
                => differentiated[function.Name].Any(c => SlangCustomDerivativeAnalyzer.DerivativeOf(function, SlangCustomDerivativeAnalyzer.DifferentiatedFunction(c)!.Value.Backward, all) is null
                                                          && executed.IsExecuted(c));
        }
    }

    /// <summary>ジェネリックでない関数の呼び出しか、自分の仮引数をそのまま型引数にした自分自身の呼び出しか。型引数が変わる呼び出しは、別の関数を呼び出す。</summary>
    private static bool IsSameInstance(ExpressionSyntax use, FunctionDeclarationSyntax caller, FunctionDeclarationSyntax callee, SlangGenericValues generics)
    {
        // プロパティ・添字・演算子。
        if (use is not InvocationExpressionSyntax call)
        {
            ExpressionSyntax? receiver = (use as MemberAccessExpressionSyntax)?.Target ?? (use as ElementAccessExpressionSyntax)?.Target;
            return callee.Parent is not StructDeclarationSyntax { GenericParameterTokens.IsDefaultOrEmpty: false }
                   || (callee.Parent == caller.Parent && receiver is null or IdentifierExpressionSyntax { Name: "this" });
        }

        if (callee.Parent is StructDeclarationSyntax { GenericParameterTokens: { IsDefaultOrEmpty: false } parameters }
            && (callee.Parent != caller.Parent
                || (call.Target is MemberAccessExpressionSyntax { Target: not IdentifierExpressionSyntax { Name: "this" } }
                    && !(generics.ReceiverType(call) is { } type && type.Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Select(t => t.Text).SequenceEqual(SlangGenericNames.Of(parameters))))))
        {
            return false;
        }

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

    private static bool HasWrittenArguments(InvocationExpressionSyntax call) => call.HasTypeArguments || call.Target is GenericNameExpressionSyntax;

    private static string Describe(FunctionDeclarationSyntax function)
        => !function.Name.EndsWith(".get", StringComparison.Ordinal) && !function.Name.EndsWith(".set", StringComparison.Ordinal) ? $"関数 '{function.Name}' "
            : function.Name.StartsWith("__subscript.", StringComparison.Ordinal) ? $"__subscript の {function.Name[^3..]} "
            : $"プロパティ '{function.Name[..^4]}' の {function.Name[^3..]} ";

    private static bool Reaches(
        FunctionDeclarationSyntax from,
        FunctionDeclarationSyntax target,
        Dictionary<FunctionDeclarationSyntax, (ExpressionSyntax Call, FunctionDeclarationSyntax Callee)[]> calls)
    {
        HashSet<FunctionDeclarationSyntax> seen = [from];
        Queue<FunctionDeclarationSyntax> queue = new(seen);

        while (queue.TryDequeue(out FunctionDeclarationSyntax? current))
        {
            if (current == target)
            {
                return true;
            }

            foreach ((_, FunctionDeclarationSyntax callee) in calls.GetValueOrDefault(current) ?? [])
            {
                if (seen.Add(callee))
                {
                    queue.Enqueue(callee);
                }
            }
        }

        return false;
    }
}
