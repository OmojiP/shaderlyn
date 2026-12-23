using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>構造体のフィールドに付けたペイロードのアクセス修飾子 (<c>: read(…)</c>・<c>: write(…)</c>) の誤りを報告する (HL0362)。</summary>
/// <remarks>
/// 規則は DXC 1.10 の SemaHLSL.cpp (DiagnosePayloadAccessQualifierAnnotations) と同じである。
/// DXC はシェーダーモデルや <c>-enable-payload-qualifiers</c> に関わらず、修飾子を付けたフィールドをすべて検査する。
/// FXC は修飾子を受け付けないため、DXC でコンパイルする木だけを検査する。
/// </remarks>
internal sealed class PayloadAccessQualifierAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>修飾子に指定できるステージ。</summary>
    private static readonly ImmutableArray<string> Stages = ["caller", "anyhit", "closesthit", "miss"];

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidPayloadAccessQualifier];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        HashSet<Location> reported = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not VariableDeclarationSyntax { Parent: StructDeclarationSyntax } field
                || program.Tree.Language is not HlslLanguageOptions language
                || !HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Dxc)
                || !compilation.IsReportable(field))
            {
                continue;
            }

            string suffix = HlslCompilerSet.Dxc.Suffix(HlslCompilerSets.Of(language));

            foreach (VariableDeclaratorSyntax declarator in field.Variables)
            {
                foreach ((SemanticSyntax annotation, string message) in Check(declarator))
                {
                    if (annotation.NameToken.GetLocation() is { } location && reported.Add(location))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidPayloadAccessQualifier, location, message + suffix));
                    }
                }
            }
        }
    }

    /// <summary>フィールド 1 つの修飾子を検査する。</summary>
    /// <param name="declarator">フィールドの宣言子。</param>
    /// <returns>誤りのある修飾子と文。</returns>
    private static IEnumerable<(SemanticSyntax Annotation, string Message)> Check(VariableDeclaratorSyntax declarator)
    {
        string name = declarator.Name;
        SemanticSyntax? read = null;
        SemanticSyntax? write = null;
        HashSet<string> readStages = [];
        HashSet<string> writeStages = [];

        foreach (SemanticSyntax annotation in declarator.Semantics)
        {
            if (!annotation.HasArguments || annotation.Name is not ("read" or "write"))
            {
                continue;
            }

            bool isRead = annotation.Name == "read";

            if ((isRead ? read : write) is not null)
            {
                // DXC は 2 つ目を報告し、組み合わせは検査しない。
                yield return (annotation, $"フィールド '{name}' に、ペイロードのアクセス修飾子 '{annotation.Name}' を 2 回指定しています。");
                yield break;
            }

            HashSet<string> stages = isRead ? readStages : writeStages;

            foreach (ShaderSyntaxToken token in annotation.ArgumentTokens)
            {
                if (token.Kind == ShaderSyntaxKind.CommaToken)
                {
                    continue;
                }

                // 識別子でないものは、DXC が別の構文の誤りにする。
                if (token.Kind != ShaderSyntaxKind.IdentifierToken)
                {
                    yield break;
                }

                if (!Stages.Contains(token.Text))
                {
                    yield return (annotation, $"'{token.Text}' はペイロードのアクセス修飾子に指定できません。指定できるのは {string.Join("・", Stages)} です。");
                    yield break;
                }

                stages.Add(token.Text);
            }

            // ステージを書いていない修飾子 (read()) は、どちらでもないものとして扱う。
            if (stages.Count > 0)
            {
                if (isRead)
                {
                    read = annotation;
                }
                else
                {
                    write = annotation;
                }
            }
        }

        if (write is not null)
        {
            // miss と closesthit が書き込んだ値は、caller が読み取る必要がある。anyhit と caller の値は、どこかで読み取る必要がある。
            IEnumerable<string> unconsumed = writeStages.Where(s => s switch
            {
                "miss" or "closesthit" => !readStages.Contains("caller"),
                _ => read is null,
            });

            if (Describe(unconsumed) is { } stages)
            {
                yield return (write, read is null
                    ? $"フィールド '{name}' は write({stages}) ですが、read を指定していないため、書き込んだ値を読み取るステージがありません。"
                    : $"フィールド '{name}' は write({stages}) ですが、書き込んだ値を読み取るステージがありません。read に caller を指定してください。");
            }
        }

        if (read is not null)
        {
            // miss・closesthit・anyhit が読み取る値は、caller か anyhit が書き込む必要がある。caller の値は、どこかで書き込む必要がある。
            bool produced = writeStages.Contains("caller") || writeStages.Contains("anyhit");
            IEnumerable<string> unproduced = readStages.Where(s => s == "caller" ? write is null : !produced);

            if (Describe(unproduced) is { } stages)
            {
                yield return (read, write is null
                    ? $"フィールド '{name}' は read({stages}) ですが、write を指定していないため、値を書き込むステージがありません。"
                    : $"フィールド '{name}' は read({stages}) ですが、値を書き込むステージがありません。write に caller か anyhit を指定してください。");
            }
        }
    }

    /// <summary>ステージを、修飾子に書く順に並べる。</summary>
    /// <param name="stages">ステージ。</param>
    /// <returns>カンマで区切った文。ステージが存在しない場合は <see langword="null"/>。</returns>
    private static string? Describe(IEnumerable<string> stages)
    {
        string[] sorted = [.. Stages.Where(stages.Contains)];
        return sorted.Length == 0 ? null : string.Join(", ", sorted);
    }
}
