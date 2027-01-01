using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>GLSL の書き方を有効にしていないファイルで使用した、GLSL だけの関数・型・変数の名前 (<c>mix</c>・<c>vec3</c>・<c>gl_FragCoord</c>) を報告する (CF0310)。</summary>
internal sealed class SlangGlslNameAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.UndeclaredIdentifier];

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
            if (SlangTypeSystem.UsesGlsl(program.Tree))
            {
                continue;
            }

            HashSet<string> aliases = Aliases(program.Tree.PreprocessResult.Tokens);
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                ShaderSyntaxToken? name = node switch
                {
                    TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true } type => type.NameToken,
                    IdentifierExpressionSyntax { Parent: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } } => null,
                    IdentifierExpressionSyntax identifier when binder.ResolveName(identifier).Kind == DeclaredNameKind.NotFound => identifier.Identifier,
                    _ => null,
                };

                if (name is not null && SlangTypeSystem.GlslNames.Contains(name.Text)
                    && !aliases.Contains(name.Text) && !compilation.AllDeclaredNames.Contains(name.Text) && !compilation.UnanalyzedIdentifiers.Contains(name.Text)
                    && compilation.IsReportable(name) && compilation.HasCompleteDependenciesAt((ShaderSyntaxNode)node)
                    && name.GetLocation() is { } location && reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.UndeclaredIdentifier, location, name.Text,
                        " GLSL だけの名前で、import glsl; か #version を書いていないファイルでは"));
                }
            }
        }
    }

    /// <summary><c>typedef</c> と <c>typealias</c> が宣言する名前。関数の中の宣言も含む。</summary>
    private static HashSet<string> Aliases(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        HashSet<string> names = new(StringComparer.Ordinal);

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text == "typealias")
            {
                names.Add(tokens[i + 1].Text);
            }
            else if (tokens[i].Text == "typedef")
            {
                // 元の型を除く、文の終わりまでの名前。
                for (int j = i + 2; j < tokens.Length && tokens[j].Kind != ShaderSyntaxKind.SemicolonToken; j++)
                {
                    names.Add(tokens[j].Text);
                }
            }
        }

        return names;
    }
}
