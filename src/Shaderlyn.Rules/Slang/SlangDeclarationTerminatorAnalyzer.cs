using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>struct</c>・<c>class</c>・<c>enum</c> の宣言の後ろに、<c>;</c> も改行も存在しない場合を検査する (SG0389)。</summary>
internal sealed class SlangDeclarationTerminatorAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.MissingDeclarationTerminator];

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
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            HashSet<ShaderSyntaxToken> closings = new(ReferenceEqualityComparer.Instance);

            // typedef struct { … } A; の A は、型の別名である。
            HashSet<ShaderSyntaxToken> aliased = new(tokens.Where((t, i) => i > 0 && tokens[i - 1].Text == "typedef"), ReferenceEqualityComparer.Instance);

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                (ShaderSyntaxToken? close, bool ended) = node switch
                {
                    StructDeclarationSyntax { Keyword.Text: "struct" or "class" } structure => (structure.CloseBrace, structure.Declarators.Length > 0 || aliased.Contains(structure.Keyword)),
                    EnumDeclarationSyntax enumeration => (enumeration.CloseBrace, enumeration.Declarators.Length > 0 || aliased.Contains(enumeration.Keyword)),
                    _ => (null, true),
                };

                if (close is { IsMissing: false } && !ended)
                {
                    closings.Add(close);
                }
            }

            for (int i = 0; closings.Count > 0 && i + 1 < tokens.Length; i++)
            {
                if (closings.Contains(tokens[i])
                    && tokens[i + 1] is { Kind: not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EndOfFileToken) } next
                    && IsOnSameLine(tokens[i], next)
                    && compilation.IsReportable(tokens[i])
                    && next.GetLocation() is { } location
                    && reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.MissingDeclarationTerminator, location,
                        $"型の宣言の }} と同じ行に '{next.Text}' が続いています。}} の後ろに ; を書くか、改行してください。"));
                }
            }
        }
    }

    /// <summary>2 つのトークンの間に改行が存在しないか。コメントの中の改行と、行末の \\ でつないだ改行は数えない。</summary>
    private static bool IsOnSameLine(ShaderSyntaxToken previous, ShaderSyntaxToken next)
    {
        if (previous.GetLocation() is not { } left || next.GetLocation() is not { } right || !ReferenceEquals(previous.Source, next.Source))
        {
            return false;
        }

        string text = previous.Source.ToString();

        // 同じマクロの展開から出たトークンは、同じ位置になる。実引数の中の改行は区別できない。
        if (left.Span == right.Span)
        {
            return !text.AsSpan(left.Span.Start, left.Span.Length).ContainsAny('\r', '\n');
        }

        if (right.Span.Start < left.Span.End)
        {
            return false;
        }

        string between = text[left.Span.End..right.Span.Start];
        between = System.Text.RegularExpressions.Regex.Replace(between, @"/\*.*?\*/|//[^\r\n]*|\\\r?\n", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);
        return !between.Contains('\n') && !between.Contains('\r');
    }
}
