using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules;

/// <summary>ルート署名の文字列の誤りを報告する (HL0217)。</summary>
/// <remarks>コンパイラは、エントリポイントの <c>[RootSignature]</c> とサブオブジェクトの文字列だけを解析する。</remarks>
internal sealed partial class RootSignatureAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidRootSignature;

    /// <inheritdoc/>
    protected override bool IsDxilOnly => true;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case FunctionDeclarationSyntax { Attributes.IsEmpty: false } function when Find(function) is { } attribute && TextOf(attribute.ArgumentTokens) is { } text && IsEntry(function, scope.Program):
                Report(function, attribute.NameToken, text, isLocal: false);
                break;

            case VariableDeclarationSyntax { Parent: CompilationUnitSyntax, Type.Name: "GlobalRootSignature" or "LocalRootSignature" } declaration when !scope.Binder.IsStructType(declaration.Type.Name):
                foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                {
                    if (variable.Initializer is InitializerListExpressionSyntax { } list && TextOf([.. list.DescendantTokens().Skip(1).SkipLast(1)]) is { } value)
                    {
                        Report(variable, variable.NameToken, value, declaration.Type.Name == "LocalRootSignature");
                    }
                }

                break;
        }

        void Report(ShaderSyntaxNode owner, ShaderSyntaxToken at, string text, bool isLocal)
        {
            foreach (RootSignatureProblem problem in RootSignature.Parse(text, isLocal).Problems)
            {
                scope.Report(owner, at, problem.Rejecting, "ルート署名の文字列が正しくありません。" + problem.Message);
            }
        }
    }

    /// <summary>関数の <c>[RootSignature]</c>。DXC は、2 つ以上存在する場合に最後のものを使用する。</summary>
    internal static AttributeSyntax? Find(FunctionDeclarationSyntax function) => function.Attributes.LastOrDefault(a => a.Name == "RootSignature");

    /// <summary>連結した文字列。文字列以外を含む場合と、内容を特定できないエスケープを含む場合は <see langword="null"/>。</summary>
    internal static string? TextOf(ImmutableArray<ShaderSyntaxToken> tokens)
        => !tokens.IsDefaultOrEmpty && tokens.All(t => t.Kind == ShaderSyntaxKind.StringLiteralToken && t.Text is ['"', .., '"'] && !UnknownEscape().IsMatch(t.Text))
            ? string.Concat(tokens.Select(t => t.Text[1..^1])).Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\t", "\t", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal)
            : null;

    /// <summary>改行・タブ・引用符のほかのエスケープ。</summary>
    [GeneratedRegex(@"\\[^nt""]")]
    private static partial Regex UnknownEscape();

    private static bool IsEntry(FunctionDeclarationSyntax function, AnalyzedProgram program)
        => function.IsDefinition && StageRestrictedFeatureAnalyzer.Entries(program, [function]).Any(e => ReferenceEquals(e.Function, function));
}
