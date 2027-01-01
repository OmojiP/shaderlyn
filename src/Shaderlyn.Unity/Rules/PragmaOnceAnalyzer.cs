using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;

namespace Shaderlyn.Unity.Rules;

/// <summary>Unity では効かない <c>#pragma once</c> を報告する (UN0101)。</summary>
/// <remarks>
/// <para>
/// Unity 2022.3 / 6.3 / 6.6 の実測では、<c>#pragma once</c> を書いたファイルを 2 度取り込むと、再定義のエラーになる
/// (<c>#include</c> でも <c>#include_with_pragmas</c> でも同じ)。Unity の環境のプリプロセッサも効かせない
/// (<see cref="PreprocessorOptions.HonorPragmaOnce"/>)。
/// </para>
/// <para>
/// 利用者が書いたファイルのものだけを報告する。Unity のパッケージにも書いたものがあるが、利用者には直せない。
/// </para>
/// </remarks>
internal sealed class PragmaOnceAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnityRuleDescriptors.PragmaOnceIgnored];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.Environment is not UnityHlslEnvironment)
        {
            return;
        }

        // 同じファイルが Pass ごとに取り込まれる。位置で 1 つにまとめる。
        HashSet<(string File, int Start)> reported = [];
        Dictionary<string, string> repeated = FindRepeatedDeclarations(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            // #include で取り込んだファイルの #pragma は使われない (2023.2 以降) が、#pragma once が効かないことは同じである。
            foreach (PragmaDirective pragma in program.Tree.Pragmas.Concat(program.Tree.PreprocessResult.IgnoredPragmas.IsDefault ? [] : program.Tree.PreprocessResult.IgnoredPragmas))
            {
                if (pragma.Name != "once"
                    || pragma.NameToken.IsFromMacroExpansion
                    || !compilation.IsUserFile(pragma.NameToken.Source.FilePath)
                    || pragma.NameToken.GetLocation() is not { } location
                    || !reported.Add((location.FilePath, location.Span.Start)))
                {
                    continue;
                }

                context.ReportDiagnostic(repeated.TryGetValue(location.FilePath, out string? name)
                    ? Diagnostic.Create(UnityRuleDescriptors.PragmaOnceIgnored, location, $"このファイルは 2 度取り込まれるため、'{name}' が再定義のエラーになります。").WithSeverity(DiagnosticSeverity.Error)
                    : Diagnostic.Create(UnityRuleDescriptors.PragmaOnceIgnored, location, "このファイルを 2 度取り込むと、中の宣言が再定義のエラーになります。"));
            }
        }
    }

    /// <summary>1 つのコードに、同じ位置の宣言が 2 つ以上含まれるファイルと、その宣言の名前を集める。</summary>
    private static Dictionary<string, string> FindRepeatedDeclarations(ShaderCompilation compilation)
    {
        Dictionary<string, string> repeated = new(StringComparer.Ordinal);
        ConditionMap conditions = compilation.GetConditionMap();

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            Dictionary<(string File, int Start), SymbolCondition> seen = [];

            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                string? name = declaration switch
                {
                    FunctionDeclarationSyntax { IsDefinition: true } function => function.Name,
                    StructDeclarationSyntax structure => structure.Name,
                    _ => null,
                };

                if (name is not { Length: > 0 } || declaration.GetLocation() is not { } location || !compilation.IsUserFile(location.FilePath))
                {
                    continue;
                }

                SymbolCondition condition = conditions.GetCondition(declaration);
                (string File, int Start) key = (location.FilePath, location.Span.Start);

                // 2 つの宣言が別の構成のものなら、再定義にならない。
                if (seen.TryGetValue(key, out SymbolCondition other) && !condition.IsUnknown && !other.IsUnknown && conditions.IsPossible(condition.And(other)))
                {
                    repeated.TryAdd(location.FilePath, name);
                }

                seen[key] = condition;
            }
        }

        return repeated;
    }
}
