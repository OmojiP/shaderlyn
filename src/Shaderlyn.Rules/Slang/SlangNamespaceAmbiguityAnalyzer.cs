using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>同じ範囲に同じ名前の宣言が 2 つ以上あり、名前の指す宣言が 1 つに決まらない使用を検査する (SG0415)。</summary>
/// <remarks>候補は <see cref="SlangNamespaceScopes"/> で求める。関数は、<c>using namespace</c> で取り込んだ、仮引数の並びが同じ関数どうしだけを比較する。</remarks>
internal sealed class SlangNamespaceAmbiguityAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.AmbiguousNamespaceMember];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;
            SlangNamespaceScopes scopes = new(root, program.Tree.PreprocessResult.Tokens, compilation.GetConditionMap());

            // 宣言と同じ数だけ走査しないよう、2 回以上宣言した名前だけを対象にする。
            HashSet<string> repeated = scopes.RepeatedNames;

            if (repeated.Count == 0)
            {
                continue;
            }

            foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                foreach ((ShaderSyntaxToken name, bool isType, bool hasArguments) in NamesOf(node))
                {
                    if (!repeated.Contains(name.Text) || scopes.IsQualified(name)
                        || FindAmbiguity(scopes.Find(node, name), node, isType, hasArguments) is not ({ } first, { } second)
                        // 名前空間の外で宣言した同じ形の関数があれば、slangc はその関数を選ぶ。
                        || (first.Declaration is FunctionDeclarationSyntax chosen && root.Declarations.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == name.Text && IsSameForm(f, chosen)))
                        // 取り込んだモジュールとの重複は、CF0314 が報告する。
                        || (first.Namespace.Length == 0 && second.Namespace.Length == 0 && first.Name.Source.FilePath != second.Name.Source.FilePath)
                        || !compilation.IsReportable(name) || name.GetLocation() is not { } location || !reported.Add(location))
                    {
                        continue;
                    }

                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.AmbiguousNamespaceMember, location, name.Text, Describe(first), Describe(second)));
                }
            }
        }
    }

    private static string Describe(SlangNamespaceScopes.Candidate candidate)
        => candidate.Namespace.Length > 0 ? $"名前空間 {candidate.Namespace} "
            : candidate.Name.GetLocation() is { } location ? $" {(location.LineSpan.Start.Line + 1).ToString(CultureInfo.InvariantCulture)} 行目"
            : "名前空間の外";

    /// <summary>ノードが使用する、修飾しない名前。</summary>
    private static IEnumerable<(ShaderSyntaxToken Name, bool IsType, bool HasArguments)> NamesOf(ShaderSyntaxNode node)
    {
        switch (node)
        {
            case IdentifierExpressionSyntax identifier:
                yield return (identifier.Identifier, false, false);
                break;

            case TypeSyntax type:
                yield return (type.NameToken, true, !type.TemplateArguments.IsDefaultOrEmpty);

                foreach ((ShaderSyntaxToken, bool, bool) argument in Arguments(type.TemplateArguments))
                {
                    yield return argument;
                }

                break;

            case GenericNameExpressionSyntax generic:
                foreach ((ShaderSyntaxToken, bool, bool) argument in Arguments(generic.TypeArguments))
                {
                    yield return argument;
                }

                break;

            case InvocationExpressionSyntax { HasTypeArguments: true } call:
                foreach ((ShaderSyntaxToken, bool, bool) argument in Arguments(call.TypeArgumentTokens))
                {
                    yield return argument;
                }

                break;
        }

        // struct G<T : I = S> の I と S。
        ImmutableArray<ShaderSyntaxToken> parameters = node switch
        {
            StructDeclarationSyntax structure => structure.GenericParameterTokens,
            FunctionDeclarationSyntax function => function.GenericParameterTokens,
            _ => [],
        };

        for (int i = 1; !parameters.IsDefault && i < parameters.Length; i++)
        {
            if (parameters[i].Kind == ShaderSyntaxKind.IdentifierToken && parameters[i - 1].Kind is ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.ColonToken)
            {
                yield return (parameters[i], true, i + 1 < parameters.Length && parameters[i + 1].Kind == ShaderSyntaxKind.LessThanToken);
            }
        }

        static IEnumerable<(ShaderSyntaxToken, bool, bool)> Arguments(ImmutableArray<ShaderSyntaxToken> arguments)
        {
            for (int i = 0; !arguments.IsDefault && i < arguments.Length; i++)
            {
                if (arguments[i].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    yield return (arguments[i], true, i + 1 < arguments.Length && arguments[i + 1].Kind == ShaderSyntaxKind.LessThanToken);
                }
            }
        }
    }

    /// <summary>候補のうち、どちらを指すか決まらない 2 つ。1 つに決まる場合は <see langword="null"/>。</summary>
    private static (SlangNamespaceScopes.Candidate First, SlangNamespaceScopes.Candidate Second)? FindAmbiguity(
        IReadOnlyList<SlangNamespaceScopes.Candidate> candidates, ShaderSyntaxNode node, bool isType, bool hasArguments)
    {
        if (candidates.Count < 2)
        {
            return null;
        }

        if (isType)
        {
            // 変数と関数は、型の名前の候補にならない。型引数の有無が合わない型も候補から外れる。
            SlangNamespaceScopes.Candidate[] types = [.. candidates.Where(c => c.Declaration is not (VariableDeclaratorSyntax or FunctionDeclarationSyntax or EnumMemberSyntax))];
            SlangNamespaceScopes.Candidate[] generic = [.. types.Where(c => c.Declaration is StructDeclarationSyntax { GenericParameterTokens.IsDefaultOrEmpty: false })];
            SlangNamespaceScopes.Candidate[] plain = [.. types.Except(generic)];

            return (hasArguments || plain.Length == 0 ? generic : plain) is [var one, var other, ..] ? (one, other) : null;
        }

        SlangNamespaceScopes.Candidate[] functions = [.. candidates.Where(c => c.Declaration is FunctionDeclarationSyntax)];
        SlangNamespaceScopes.Candidate[] others = [.. candidates.Where(c => c.Declaration is not FunctionDeclarationSyntax)];

        if (node.Parent is InvocationExpressionSyntax call && ReferenceEquals(call.Target, node))
        {
            // 同じ範囲の関数が優先され、名前空間の中の名前空間の関数は後回しになる。
            functions = [.. functions.Where(f => !f.Namespace.Contains('.', StringComparison.Ordinal))];

            return others.Length == 0 && functions.Length > 1 && functions.All(f => f.Namespace.Length > 0)
                && functions.Select(f => f.Namespace).Distinct(StringComparer.Ordinal).Count() == functions.Length
                && functions.All(f => IsSameForm((FunctionDeclarationSyntax)functions[0].Declaration, (FunctionDeclarationSyntax)f.Declaration))
                ? (functions[0], functions[1])
                : null;
        }

        if (others.Length == 0)
        {
            return null;
        }

        // 値として使用する名前は、別の名前空間の型と関数より、変数と列挙子が優先される。
        if (others.Where(c => c.Declaration is VariableDeclaratorSyntax or EnumMemberSyntax).Take(2).ToArray() is [var value]
            && candidates.Count(c => c.Namespace == value.Namespace) == 1)
        {
            return null;
        }

        // S.member は、どちらの型のメンバーかを後で決める。
        if (node.Parent is MemberAccessExpressionSyntax access && ReferenceEquals(access.Target, node) && others.Any(c => c.Declaration is not VariableDeclaratorSyntax))
        {
            return null;
        }

        return (candidates[0], candidates[1]);
    }

    private static bool IsSameForm(FunctionDeclarationSyntax first, FunctionDeclarationSyntax second)
        => first.GenericParameterTokens.IsDefaultOrEmpty && second.GenericParameterTokens.IsDefaultOrEmpty && Signature(first).SequenceEqual(Signature(second), StringComparer.Ordinal);

    private static IEnumerable<string> Signature(FunctionDeclarationSyntax function)
        => function.ParameterList.Select(p => string.Concat(p.Type.DescendantTokens().Select(t => t.Text)) + string.Concat(p.ArrayRankTokens.Select(t => t.Text)) + (p.DefaultValue is null ? "" : "="));
}
