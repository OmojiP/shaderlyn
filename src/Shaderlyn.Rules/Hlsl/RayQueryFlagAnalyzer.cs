using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>RAYQUERY_FLAG_ALLOW_OPACITY_MICROMAPS</c> を指定していない <c>RayQuery</c> での、<c>RAY_FLAG_FORCE_OMM_2_STATE</c> の使用を報告する (HL0706)。</summary>
/// <remarks>規則は DXC 1.10 の実測に基づく。型引数は到達しない関数でも検査し、<c>TraceRayInline</c> の引数は到達する関数だけで検査する。</remarks>
internal sealed class RayQueryFlagAnalyzer : HlslNodeAnalyzer
{
    private const int ForceTwoState = 0x400;
    private const int AllowMicromaps = 1;

    private static readonly FrozenDictionary<string, int> Flags = new Dictionary<string, int>
    {
        ["RAY_FLAG_NONE"] = 0,
        ["RAY_FLAG_FORCE_OPAQUE"] = 0x1,
        ["RAY_FLAG_FORCE_NON_OPAQUE"] = 0x2,
        ["RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH"] = 0x4,
        ["RAY_FLAG_SKIP_CLOSEST_HIT_SHADER"] = 0x8,
        ["RAY_FLAG_CULL_BACK_FACING_TRIANGLES"] = 0x10,
        ["RAY_FLAG_CULL_FRONT_FACING_TRIANGLES"] = 0x20,
        ["RAY_FLAG_CULL_OPAQUE"] = 0x40,
        ["RAY_FLAG_CULL_NON_OPAQUE"] = 0x80,
        ["RAY_FLAG_SKIP_TRIANGLES"] = 0x100,
        ["RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES"] = 0x200,
        ["RAY_FLAG_FORCE_OMM_2_STATE"] = ForceTwoState,
        ["RAYQUERY_FLAG_NONE"] = 0,
        ["RAYQUERY_FLAG_ALLOW_OPACITY_MICROMAPS"] = AllowMicromaps,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidBarrier;

    /// <inheritdoc/>
    protected override bool IsDxilOnly => true;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true, NameToken.Text: "RayQuery", TemplateArguments.IsDefaultOrEmpty: false } type:
                CheckType(type, type.NameToken, type.TemplateArguments);
                break;

            case TypedefDeclarationSyntax { Tokens: [{ Text: "RayQuery" } name, { Kind: ShaderSyntaxKind.LessThanToken }, .. var arguments, { Kind: ShaderSyntaxKind.GreaterThanToken }, _] } typedef:
                CheckType(typedef, name, arguments);
                break;

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "TraceRayInline", Target: IdentifierExpressionSyntax query } method } call
                when call.ArgumentExpressions.ElementAtOrDefault(1) is { } rayFlags
                    && scope.Binder.ResolveName(query) is { Candidates: [{ Declarator.Parent: VariableDeclarationSyntax declaration }] }
                    && ArgumentsOf(declaration.Type, scope) is { IsDefaultOrEmpty: false } arguments
                    && QueryFlagsOf(arguments, declaration, scope.Constants, scope.IsNumeric) is { } queryFlags
                    && (queryFlags & AllowMicromaps) == 0
                    && ValueOf(rayFlags, scope.Constants) is { } value
                    && (value & ForceTwoState) != 0
                    && (scope.Compilation.GetReachableFunctions(scope.Program) is not { } reachable || call.Ancestors().OfType<FunctionDeclarationSyntax>().Any(reachable.Contains)):
                Report(call, method.NameToken);
                break;
        }

        void CheckType(ShaderSyntaxNode place, ShaderSyntaxToken at, ImmutableArray<ShaderSyntaxToken> arguments)
        {
            if (!scope.Binder.IsStructType("RayQuery")
                && Split(arguments) is [{ } first, ..]
                && ValueOf(first, place, scope.Constants, scope.IsNumeric) is { } value
                && (value & ForceTwoState) != 0
                && QueryFlagsOf(arguments, place, scope.Constants, scope.IsNumeric) is { } queryFlags
                && (queryFlags & AllowMicromaps) == 0)
            {
                Report(place, at);
            }
        }

        void Report(ShaderSyntaxNode place, ShaderSyntaxToken at)
            => scope.Report(place, at, HlslCompilerSet.Dxc,
                "RAY_FLAG_FORCE_OMM_2_STATE を使用するには、RayQuery の 2 つ目の型引数に RAYQUERY_FLAG_ALLOW_OPACITY_MICROMAPS を指定してください");
    }

    /// <summary><c>RayQuery</c> の 2 つ目の型引数の値。省略した場合は 0、特定できない場合は <see langword="null"/>。</summary>
    internal static int? QueryFlagsOf(ImmutableArray<ShaderSyntaxToken> arguments, ShaderSyntaxNode place, HlslConstantEvaluator constants, Func<string, bool> isNumeric)
        => Split(arguments) is [_, { } second, ..] ? ValueOf(second, place, constants, isNumeric) : 0;

    /// <summary>変数の型の <c>RayQuery</c> の型引数。<c>typedef</c> の別名は 1 段だけたどる。</summary>
    private static ImmutableArray<ShaderSyntaxToken> ArgumentsOf(TypeSyntax type, Scope scope)
        => type.NameToken.Text == "RayQuery"
            ? type.TemplateArguments
            : scope.Program.Tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Where(t => t.Tokens[^1].Text == type.NameToken.Text).ToArray()
                is [{ Tokens: [{ Text: "RayQuery" }, { Kind: ShaderSyntaxKind.LessThanToken }, .. var arguments, { Kind: ShaderSyntaxKind.GreaterThanToken }, _] }]
                    ? arguments
                    : [];

    private static ImmutableArray<ImmutableArray<ShaderSyntaxToken>> Split(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int comma = tokens.ToList().FindIndex(t => t.Kind == ShaderSyntaxKind.CommaToken);
        return comma < 0 ? [tokens] : [tokens[..comma], tokens[(comma + 1)..]];
    }

    private static int? ValueOf(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxNode place, HlslConstantEvaluator constants, Func<string, bool> isNumeric)
        => HlslTokenExpression.Create(tokens, place, isNumeric) is { } expression ? ValueOf(expression, constants) : null;

    private static int? ValueOf(ExpressionSyntax expression, HlslConstantEvaluator constants) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => ValueOf(parenthesized.Expression, constants),
        IdentifierExpressionSyntax identifier when Flags.TryGetValue(identifier.Name, out int flag) => flag,
        BinaryExpressionSyntax { OperatorToken.Text: "|" or "+" or "&" } binary when ValueOf(binary.Left, constants) is { } left && ValueOf(binary.Right, constants) is { } right
            => binary.OperatorToken.Text switch { "|" => left | right, "+" => left + right, _ => left & right },
        _ => constants.Evaluate(expression) is { IsInteger: true, Value: >= 0 and <= int.MaxValue, Form: not HlslConstantForm.Propagated } constant ? (int)constant.Value : null,
    };
}
