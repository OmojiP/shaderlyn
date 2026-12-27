using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>using namespace</c> で取り込んだ複数の名前空間に同じ宣言があり、名前の指すものが決まらない使用を検査する (SG0395)。</summary>
/// <remarks>slangc は入れ子の浅い名前空間を優先するため、関数の外に直接書いた名前空間どうしだけを比較する。</remarks>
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

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            List<(string Namespace, int Start, int End)> imports = CollectImports(tokens);

            if (imports.Count < 2)
            {
                continue;
            }

            CompilationUnitSyntax root = program.Tree.Root;
            ILookup<string, (string Namespace, DeclarationSyntax Member)> members = root.Declarations.OfType<NamespaceDeclarationSyntax>().Where(n => n.NameToken is not null)
                .SelectMany(n => n.Members.SelectMany(m => NamesOf(m).Select(name => (name, Entry: (n.Name, m))))).ToLookup(x => x.name, x => x.Entry, StringComparer.Ordinal);
            HashSet<string> outside = [.. root.Declarations.Where(m => m is not NamespaceDeclarationSyntax).SelectMany(NamesOf), .. root.TypeAliases.Keys];
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            Dictionary<ShaderSyntaxToken, int> index = new(ReferenceEqualityComparer.Instance);

            for (int i = 0; i < tokens.Length; i++)
            {
                index[tokens[i]] = i;
            }

            foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                ShaderSyntaxToken? name = node switch
                {
                    IdentifierExpressionSyntax identifier when !IsLocal(binder, identifier) => identifier.Identifier,
                    TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true } type => type.NameToken,
                    _ => null,
                };

                if (name is null || !members.Contains(name.Text) || outside.Contains(name.Text) || !index.TryGetValue(name, out int at)
                    || (at > 0 && tokens[at - 1].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken)
                    || node.Ancestors().Any(a => a is NamespaceDeclarationSyntax or StructDeclarationSyntax))
                {
                    continue;
                }

                // using を書いた位置の深さは、優先順位に影響しない。
                HashSet<string> visible = [.. imports.Where(i => at > i.Start && at < i.End).Select(i => i.Namespace)];
                (string Namespace, DeclarationSyntax Member)[] candidates = [.. members[name.Text].Where(m => visible.Contains(m.Namespace))];

                if (candidates.Select(c => c.Namespace).Distinct(StringComparer.Ordinal).Count() == candidates.Length && candidates is [var first, var second, ..]
                    && candidates.All(c => IsSameForm(first.Member, c.Member)) && compilation.IsReportable(name) && name.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.AmbiguousNamespaceMember, location, name.Text, first.Namespace, second.Namespace));
                }
            }
        }
    }

    /// <summary>名前が、名前空間の外の変数か仮引数を指すか。</summary>
    private static bool IsLocal(ExpressionTypeBinder binder, IdentifierExpressionSyntax identifier)
        => binder.ResolveName(identifier).Candidates is { IsDefaultOrEmpty: false } candidates && candidates.Any(c => !c.Declarator.Ancestors().OfType<NamespaceDeclarationSyntax>().Any());

    private static IEnumerable<string> NamesOf(DeclarationSyntax member) => member switch
    {
        FunctionDeclarationSyntax function => [function.Name],
        VariableDeclarationSyntax variable => variable.Variables.Select(v => v.Name),
        StructDeclarationSyntax { NameToken: { } name } => [name.Text],
        EnumDeclarationSyntax { NameToken: { } name } => [name.Text],
        _ => [],
    };

    /// <summary>呼び出し方で区別できない宣言か。関数は、仮引数の並びが同じ場合だけ区別できない。</summary>
    private static bool IsSameForm(DeclarationSyntax left, DeclarationSyntax right)
        => (left, right) switch
        {
            (FunctionDeclarationSyntax first, FunctionDeclarationSyntax second) => first.GenericParameterTokens.IsDefaultOrEmpty && second.GenericParameterTokens.IsDefaultOrEmpty
                                                                                   && Signature(first).SequenceEqual(Signature(second), StringComparer.Ordinal),
            (FunctionDeclarationSyntax, _) or (_, FunctionDeclarationSyntax) => false,
            _ => true,
        };

    private static IEnumerable<string> Signature(FunctionDeclarationSyntax function)
        => function.ParameterList.Select(p => string.Concat(p.Type.DescendantTokens().Select(t => t.Text)) + string.Concat(p.ArrayRankTokens.Select(t => t.Text)) + (p.DefaultValue is null ? "" : "="));

    /// <summary><c>using namespace A;</c>・<c>using A;</c> と、有効な範囲 (囲む波括弧の終わりまで)。</summary>
    private static List<(string Namespace, int Start, int End)> CollectImports(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<(string, int, int)> imports = [];

        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Text != "using")
            {
                continue;
            }

            int name = tokens[i + 1].Text == "namespace" ? i + 2 : i + 1;

            if (name + 1 >= tokens.Length || tokens[name].Kind != ShaderSyntaxKind.IdentifierToken || tokens[name + 1].Kind != ShaderSyntaxKind.SemicolonToken)
            {
                continue;
            }

            int depth = 0;
            int end = name + 1;

            for (; end < tokens.Length; end++)
            {
                depth += tokens[end].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                if (depth < 0)
                {
                    break;
                }
            }

            imports.Add((tokens[name].Text, name + 1, end));
        }

        return imports;
    }
}
