using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;

namespace Shaderlyn.Cookbook;

// コードブロックに必須の #pragma があることを確かめる。
// #pragma は展開後の構文木に残らない。プリプロセッサが記録したものを見る。
// ヘッダが書いた #pragma も数える。共通のヘッダで multi_compile_instancing を配っている構成は普通にあり、そこで書かれていれば要件は満たされている。
// Pass ごとに見る。 #pragma は Pass ごとに効くためである。
public sealed class RequiredPragmaAnalyzer(string name, string? argument = null) : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.MissingPragma];

    public override void Initialize(AnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterSyntaxTreeAction(c =>
        {
            if (c.Unit.GetModel<ShaderCompilation>() is not { } compilation)
            {
                return;
            }

            foreach (AnalyzedProgram program in compilation.Programs)
            {
                if (program.Tree.Pragmas.Any(Matches))
                {
                    continue;
                }

                c.ReportDiagnostic(
                    CookbookRules.MissingPragma,
                    CookbookProgramSpan.Of(program),
                    argument is null ? name : name + " " + argument);
            }
        });
    }

    // その #pragma が求めているものかを判定する。
    // pragma は判定する #pragma。
    // 求めているものであれば true。
    private bool Matches(PragmaDirective pragma)
        => string.Equals(pragma.Name, name, StringComparison.Ordinal)
           && (argument is null || pragma.Arguments.Any(a => a.TextIs(argument)));
}
