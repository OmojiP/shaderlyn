using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

internal sealed partial class SlangConversionAnalyzer
{
    private sealed partial class Checker
    {
        /// <summary>列挙型の値の仮引数 (<c>let mode : Mode</c>) に渡した、列挙型でない値を検査する。</summary>
        private void CheckValueParameters(ShaderSyntaxNode node)
        {
            switch (node)
            {
                case GenericNameExpressionSyntax { Parent: InvocationExpressionSyntax } name when compilation.GetFunctionDeclarations(name.Name, program) is [var function]:
                    CheckValues(function.GenericParameterTokens, name.TypeArguments);
                    break;

                case TypeSyntax { TemplateArguments.IsDefaultOrEmpty: false } type when _structures[type.Name].ToArray() is [var structure]:
                    CheckValues(structure.GenericParameterTokens, type.TemplateArguments);
                    break;

                case FunctionDeclarationSyntax declared:
                    CheckDefaults(declared.GenericParameterTokens);
                    break;

                case StructDeclarationSyntax type:
                    CheckDefaults(type.GenericParameterTokens);
                    break;
            }
        }

        private void CheckValues(ImmutableArray<ShaderSyntaxToken> parameters, ImmutableArray<ShaderSyntaxToken> arguments)
        {
            if (parameters.IsDefaultOrEmpty || parameters.Any(t => t.Text == "each"))
            {
                return;
            }

            ShaderSyntaxToken[][] names = SplitParameters(parameters);
            ShaderSyntaxToken[][] values = SplitArguments(arguments);

            for (int i = 0; i < names.Length && i < values.Length; i++)
            {
                CheckValue(names[i], values[i]);
            }
        }

        private void CheckDefaults(ImmutableArray<ShaderSyntaxToken> parameters)
        {
            foreach (ShaderSyntaxToken[] parameter in parameters.IsDefaultOrEmpty ? [] : SplitParameters(parameters))
            {
                if (parameter is [_, _, _, _, { Kind: ShaderSyntaxKind.EqualsToken }, .. var value])
                {
                    CheckValue(parameter, value);
                }
            }
        }

        private void CheckValue(ShaderSyntaxToken[] parameter, ShaderSyntaxToken[] value)
        {
            if (parameter is not [{ Text: "let" }, var name, { Kind: ShaderSyntaxKind.ColonToken }, { Text: var type }, ..] || !_binder.TryGetEnum(type, out _) || value.Length == 0)
            {
                return;
            }

            string? given = value switch
            {
                [{ Kind: ShaderSyntaxKind.NumericLiteralToken } or { Text: "true" or "false" }] => "数値",
                [{ Kind: ShaderSyntaxKind.IdentifierToken } other, { Kind: ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken }, _] when other.Text != type && _binder.TryGetEnum(other.Text, out _) => $"列挙型 {other.Text} の値",
                [{ Kind: ShaderSyntaxKind.IdentifierToken } constant] when program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>()
                    .Where(v => v.Variables.Any(d => d.Name == constant.Text)).ToArray() is [var declaration] && IsNumeric(declaration.Type.Name) => $"{declaration.Type.Name} の値",
                _ => null,
            };

            if (given is not null && compilation.IsReportable(value[0]) && value[0].GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.EnumValueMismatch, location, $"列挙型 {type} の値の仮引数 {name.Text} に、{given}は渡せません。({type}){value[0].Text} のように型変換するか、列挙子を指定してください。"));
            }
        }
    }
}
