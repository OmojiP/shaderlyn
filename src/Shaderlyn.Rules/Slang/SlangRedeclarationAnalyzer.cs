using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang で、関数の外の同じ名前を、別の種類の宣言 (関数と変数など) に使用しているコードと、同じ名前の cbuffer を検査する (CF0314)。</summary>
/// <remarks>同じ種類の宣言の重複は、ほかの検査が報告する。cbuffer の名前は、ほかの種類の宣言と重複できる。</remarks>
internal sealed class SlangRedeclarationAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.Redeclaration];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<Location> reported = [];
        ConditionMap conditions = compilation.GetConditionMap();

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            Dictionary<string, (string Kind, ShaderSyntaxToken Name)> declared = new(StringComparer.Ordinal);
            Dictionary<string, (string Kind, ShaderSyntaxToken Name)> buffers = new(StringComparer.Ordinal);

            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations.Where(conditions.IsAlwaysPresent))
            {
                switch (declaration)
                {
                    case FunctionDeclarationSyntax { OwnerName: null } function:
                        Check(declared, "function", function.NameToken);
                        break;

                    case StructDeclarationSyntax { NameToken: { } name }:
                        Check(declared, "type", name);
                        break;

                    case EnumDeclarationSyntax { NameToken: { } name }:
                        Check(declared, "type", name);
                        break;

                    case VariableDeclarationSyntax variables:
                        foreach (VariableDeclaratorSyntax variable in variables.Variables)
                        {
                            Check(declared, "variable", variable.NameToken);
                        }

                        break;

                    case ConstantBufferDeclarationSyntax { NameToken: { } name }:
                        Check(buffers, string.Empty, name);
                        break;
                }
            }

            void Check(Dictionary<string, (string Kind, ShaderSyntaxToken Name)> scope, string kind, ShaderSyntaxToken name)
            {
                // 取り込んだファイルの宣言とは比較しない。import したモジュールの名前は、このファイルの宣言で隠せる。
                if (name.IsMissing || !compilation.IsReportable(name))
                {
                    return;
                }

                if (!scope.TryAdd(name.Text, (kind, name))
                    && scope[name.Text] is var first
                    && (kind.Length == 0 || first.Kind != kind)
                    && first.Name.GetLocation() is { } firstLocation
                    && name.GetLocation() is { } location
                    && reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.Redeclaration, location, name.Text,
                        (firstLocation.LineSpan.Start.Line + 1).ToString(CultureInfo.InvariantCulture)));
                }
            }
        }
    }
}
