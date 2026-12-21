using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>構成を切り替えるシンボルと同じ名前の宣言を、構文エラーとして報告する (CF0001)。</summary>
/// <remarks>シンボルが有効な構成では、<c>float _A = 2;</c> の名前が置き換わり、<c>float 1 = 2;</c> になる。</remarks>
internal sealed class SymbolNameDeclarationAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ShaderDescriptors.RecoverableSyntaxError];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        Dictionary<AnalyzedProgram, HashSet<string>> symbols = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            ShaderSyntaxToken? name = node switch
            {
                VariableDeclaratorSyntax variable => variable.NameToken,
                ParameterSyntax parameter => parameter.NameToken,
                FunctionDeclarationSyntax function => function.NameToken,
                _ => null,
            };

            if (name is null
                || !CompiledSymbols(symbols, program).Contains(name.Text)
                || !compilation.IsReportable(name)
                || name.GetLocation() is not { } location)
            {
                continue;
            }

            reported.AddConditional(
                program,
                node,
                SymbolCondition.Symbol(name.Text),
                ShaderDescriptors.RecoverableSyntaxError,
                location,
                name.Text,
                when => [$"シンボル '{name.Text}' は、有効な構成では 1 に置き換わるため、宣言の名前に使用できません (構成：{when} のとき)。"]);
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>有効な構成でマクロとして定義されるシンボルの名前を返す。<c>dynamic_branch</c> のシンボルは、マクロにならないので含めない。</summary>
    private static HashSet<string> CompiledSymbols(Dictionary<AnalyzedProgram, HashSet<string>> cache, AnalyzedProgram program)
    {
        if (!cache.TryGetValue(program, out HashSet<string>? names))
        {
            names = cache[program] =
            [
                .. program.Variants.Declarations.Where(d => d.Kind == VariantSymbolKind.Compiled && !d.IsEnvironment).Select(d => d.Name),
            ];
        }

        return names;
    }
}
