using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の、値を設定していないインターフェイスの変数のメソッドの呼び出しと、<c>none</c> の <c>Optional</c> の <c>value</c> の使用を検査する (SG0602)。</summary>
/// <remarks>宣言から使用までの間に、変数を参照するほかの式がある場合は、値を設定した可能性があるため報告しない。</remarks>
internal sealed class SlangUnsetValueAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.UnsetValueUse, SlangRuleDescriptors.UnsizedType];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HlslOutputUse outputs = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangExecutedCode? executed = null;
            (HlslValueUse[] Uses, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> Calls)? methods = null;

            // 値を持たない変数のメソッドを呼び出せるインターフェイス。
            Dictionary<string, StructDeclarationSyntax> interfaces = root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
                .Where(s => s is { Keyword.Text: "interface", NameToken: not null } && s.Attributes.IsDefaultOrEmpty)
                .GroupBy(s => s.NameToken!.Text, StringComparer.Ordinal)
                .Where(g => g.Count() == 1 && g.First().GenericParameterTokens.IsDefaultOrEmpty && !g.First().Members.OfType<FunctionDeclarationSyntax>().Any(m => m.Name == "__init"))
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (InvocationExpressionSyntax count in root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                // int f(int a[]) { return a.getCount(); } に渡した、大きさを決めないグローバル変数の配列。
                if (count.Target is MemberAccessExpressionSyntax { Name: "getCount", Target: IdentifierExpressionSyntax counted } measured
                    && binder.ResolveName(counted) is { Candidates: [{ Declarator: ParameterSyntax parameter }] }
                    && UnsizedSource(parameter, 0) is { } source
                    && compilation.IsReportable(measured.NameToken) && measured.NameToken.GetLocation() is { } countLocation
                    && (executed ??= new(compilation, program)).IsExecuted(count))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.UnsizedType, countLocation,
                        $"仮引数 '{parameter.Name}' には、大きさを決めない配列 '{source}' が渡されます。その要素の数は、getCount で求められません。"));
                }
            }

            // HlslOutputUse がたどらない、メソッドと名前空間の関数の呼び出しを経由して、出力に影響するか。
            bool IsOutputOfMethod(MemberAccessExpressionSyntax access)
            {
                if (HlslConstantEvaluator.FunctionOf(access) is not { } function)
                {
                    return false;
                }

                if (methods is null)
                {
                    executed ??= new(compilation, program);
                    HlslAggregateTypes types = new(compilation, program);
                    HlslConstantEvaluator constants = new(compilation, program, types);
                    methods = ([.. executed.Entries.Select(e => new HlslValueUse(compilation, program, constants, types, e))], executed.CallsByCallee());
                }

                return methods.Value.Uses.Any(u => u.IsOutput(access, function, methods.Value.Calls));
            }

            // 大きさのない配列の仮引数に、呼び出しをたどって渡される、大きさを決めないグローバル変数の名前。
            string? UnsizedSource(ParameterSyntax parameter, int depth)
            {
                if (depth > 8 || !IsUnsized(parameter.AllArrayRanks) || parameter.Parent is not FunctionDeclarationSyntax { Parent: CompilationUnitSyntax } function)
                {
                    return null;
                }

                int index = function.ParameterList.ToList().IndexOf(parameter);

                foreach (InvocationExpressionSyntax call in root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (SlangExecutedCode.CalleeName(call) != function.Name || compilation.ResolveCall(call, program).Declaration != function
                        || call.ArgumentExpressions.ElementAtOrDefault(index) is not IdentifierExpressionSyntax argument
                        || !(executed ??= new(compilation, program)).IsExecuted(call))
                    {
                        continue;
                    }

                    string? found = binder.ResolveName(argument) switch
                    {
                        { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: null } global }] } when IsUnsized(global.AllArrayRanks) => global.Name,
                        { Candidates: [{ Declarator: ParameterSyntax outer }] } => UnsizedSource(outer, depth + 1),
                        _ => null,
                    };

                    if (found is not null)
                    {
                        return found;
                    }
                }

                return null;
            }

            static bool IsUnsized(ImmutableArray<ShaderSyntaxToken> ranks) => ranks is [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }];

            foreach (MemberAccessExpressionSyntax access in root.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>())
            {
                if (access.Target is not IdentifierExpressionSyntax identifier
                    || binder.ResolveName(identifier) is not { Kind: var kind, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable, Condition.IsAlways: true }] })
                {
                    continue;
                }

                InvocationExpressionSyntax? call = access.Parent is InvocationExpressionSyntax invocation && invocation.Target == access ? invocation : null;
                (DiagnosticDescriptor Descriptor, string Message)? problem = null;

                if (kind == DeclaredNameKind.Local && !variable.IsArray && !IsMentionedBefore(identifier, variable))
                {
                    if (call is not null && variable.Initializer is null
                        && interfaces.TryGetValue(declaration.Type.Name, out StructDeclarationSyntax? type)
                        && type.Members.OfType<FunctionDeclarationSyntax>().Any(m => m.Name == access.Name && !m.ModifierTokens.Any(t => t.Text == "static")))
                    {
                        problem = (SlangRuleDescriptors.UnsetValueUse, $"インターフェイスの変数 '{variable.Name}' に値を設定していないため、'{access.Name}' を呼び出せません。");
                    }
                    else if (call is null && access.Name == "value" && declaration.Type.Name == "Optional"
                             && variable.Initializer is { } initializer && initializer.DescendantTokens().ToArray() is [{ Text: "none" }]
                             && (outputs.IsOutput(program, access) || IsOutputOfMethod(access)))
                    {
                        problem = (SlangRuleDescriptors.UnsetValueUse, $"Optional の変数 '{variable.Name}' は常に none なので、value を使用できません。hasValue で確認するか、値を設定してください。");
                    }
                }
                else if (kind == DeclaredNameKind.Global && access.Name == "getCount" && call is not null && !call.ArgumentExpressions.Any()
                         && (variable.ArrayRankTokens.IsDefaultOrEmpty ? declaration.Type.ArrayRanks : variable.ArrayRankTokens) is [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }]
                         && variable.Initializer is null
                         && outputs.IsOutput(program, call))
                {
                    problem = (SlangRuleDescriptors.UnsizedType, $"大きさを決めない配列 '{variable.Name}' の要素の数は、getCount で求められません。");
                }

                if (problem is { } found && compilation.IsReportable(access.NameToken) && access.NameToken.GetLocation() is { } location
                    && (executed ??= new(compilation, program)).IsExecuted(access))
                {
                    context.ReportDiagnostic(Diagnostic.Create(found.Descriptor, location, found.Message));
                }
            }
        }
    }

    /// <summary>宣言から使用までの間に、同じ名前の参照があるか。宣言より内側のループでは、使用より後の参照も含める。</summary>
    private static bool IsMentionedBefore(IdentifierExpressionSyntax use, VariableDeclaratorSyntax variable)
        => use.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { Body: { } body }
           || body.DescendantTokens().SkipWhile(t => t != variable.NameToken).Skip(1).TakeWhile(t => t != use.Identifier).Any(t => t.Text == variable.Name)
           || use.Ancestors().OfType<StatementSyntax>().Any(s => s is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax && !variable.Ancestors().Contains(s)
                                                              && s.DescendantTokens().Any(t => t.Text == variable.Name && t != use.Identifier));
}
