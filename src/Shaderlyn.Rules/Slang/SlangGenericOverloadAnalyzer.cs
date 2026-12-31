using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の、ジェネリックの関数だけで多重定義した呼び出しを検査する。あいまいなもの (HL0511) と、どの関数の型引数も決まらないもの (SG0363)。</summary>
/// <remarks>制約・既定値・<c>[OverloadRank]</c>・配列を含む多重定義は、優先順位を特定できないため対象にしない。</remarks>
internal sealed class SlangGenericOverloadAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.AmbiguousCall, SlangRuleDescriptors.GenericArgumentNotInferred];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang || !compilation.HasCompleteDependencies)
        {
            return;
        }

        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            Dictionary<string, FunctionDeclarationSyntax[]> overloads = program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().GroupBy(f => f.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1 && g.All(IsSimpleGeneric)).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);

            if (overloads.Count == 0)
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (call is not { HasTypeArguments: false, Target: IdentifierExpressionSyntax target } || !overloads.TryGetValue(target.Name, out FunctionDeclarationSyntax[]? candidates)
                    || compilation.TypeSystem.IsKnownFunction(target.Name, program.Tree)
                    || !candidates.All(c => compilation.GetConditionMap().IsAlwaysPresent(c))
                    || !compilation.IsReportable(target.Identifier) || target.Identifier.GetLocation() is not { } location)
                {
                    continue;
                }

                ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];
                FunctionDeclarationSyntax[] sameCount = [.. candidates.Where(c => c.ParameterList.Count() == arguments.Length)];

                if (sameCount.Length > 0 && sameCount.All(c => Uninferable(c) is not null) && reported.Add(target.Identifier))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.GenericArgumentNotInferred, location,
                        $"'{target.Name}' のどの多重定義も、仮引数から型引数 ({string.Join("・", sameCount.Select(c => Uninferable(c)!).Distinct())}) を決められません。{target.Name}<…>(…) のように型引数を書いてください。"));
                    continue;
                }

                string?[] types = [.. arguments.Select(a => binder.GetEvaluatorFor(a).Evaluate(a))];

                if (types.Contains(null))
                {
                    continue;
                }

                FunctionDeclarationSyntax[] applicable = [.. sameCount.Where(c => IsExact(c, types!))];

                // 仮引数の数が同じ関数は、すべての仮引数の型が同じか、より具体的なものが優先される。
                if (applicable.Length > 1 && applicable.Length == sameCount.Length
                    && applicable.Select(c => SlangGenericNames.Of(c.GenericParameterTokens).Length).Distinct().Count() == 1
                    && !applicable.Any(c => applicable.All(o => o == c || IsAtLeastAsSpecific(c, o)))
                    && reported.Add(target.Identifier))
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.AmbiguousCall, location, target.Name, $"{applicable.Length} 個のジェネリックの多重定義", "。型引数を書くか、ジェネリックでない多重定義を追加してください"));
                }
            }
        }
    }

    /// <summary>制約のない型引数だけを持ち、仮引数の型が名前だけの関数か。</summary>
    private static bool IsSimpleGeneric(FunctionDeclarationSyntax function)
        => function.Parent is CompilationUnitSyntax && !function.GenericParameterTokens.IsDefaultOrEmpty
           && function.GenericParameterTokens.All(t => t.Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CommaToken || (t.Kind == ShaderSyntaxKind.IdentifierToken && t.Text is not ("let" or "each" or "where")))
           && !function.Attributes.Any(a => a.Name is "OverloadRank" or "require")
           && function.ParameterList.All(p => !p.IsArray && p.DefaultValue is null && p.Type is { IsPointer: false, OpenAngle: null } && p.Type.NestedTypeTokens.IsDefaultOrEmpty && p.ModifierTokens.IsDefaultOrEmpty);

    /// <summary>仮引数の型に現れない型引数。すべて現れる場合は <see langword="null"/>。</summary>
    private static string? Uninferable(FunctionDeclarationSyntax function)
        => SlangGenericNames.Of(function.GenericParameterTokens).FirstOrDefault(n => !function.ParameterList.Any(p => p.Type.Name == n));

    /// <summary>実引数を変換せずに渡せるか。</summary>
    private static bool IsExact(FunctionDeclarationSyntax function, string[] types)
    {
        string[] generics = SlangGenericNames.Of(function.GenericParameterTokens);
        Dictionary<string, string> bound = new(StringComparer.Ordinal);

        foreach ((ParameterSyntax parameter, string type) in function.ParameterList.Zip(types))
        {
            string name = parameter.Type.Name;

            if (generics.Contains(name) ? !bound.TryAdd(name, type) && bound[name] != type : name != type)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>どの仮引数の型も、もう一方の関数より具体的か、同じ程度か。</summary>
    private static bool IsAtLeastAsSpecific(FunctionDeclarationSyntax function, FunctionDeclarationSyntax other)
    {
        string[] own = SlangGenericNames.Of(function.GenericParameterTokens), others = SlangGenericNames.Of(other.GenericParameterTokens);
        return function.ParameterList.Zip(other.ParameterList).All(p => !own.Contains(p.First.Type.Name) || others.Contains(p.Second.Type.Name));
    }
}
