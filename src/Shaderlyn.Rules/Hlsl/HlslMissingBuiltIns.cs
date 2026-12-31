using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>公開されている DXC に存在し、エンジンに付属する古い DXC に存在しない名前。</summary>
internal static class HlslMissingBuiltIns
{
    private const string LinAlgMatrix = "__builtin_LinAlgMatrix";

    /// <summary>1.8 以前の DXC に存在しない関数・定数・型・名前空間。UE 5.5.4 と Unity 6.3 に付属する DXC で確認した。</summary>
    public static ImmutableHashSet<string> Before1_9 { get; } = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "isnormal", "DebugBreak", "GetGroupWaveIndex", "GetGroupWaveCount", "TriangleObjectPositions", "ClusterID", "dx", "auto", LinAlgMatrix,
        "REORDER_SCOPE", "CLUSTER_ID_INVALID", "RAY_FLAG_FORCE_OMM_2_STATE",
        "RAYQUERY_FLAG_NONE", "RAYQUERY_FLAG_ALLOW_OPACITY_MICROMAPS", "RAYQUERY_FLAG_ALLOW_CLUSTERED_GEOMETRY",
        "RAYTRACING_PIPELINE_FLAG_ALLOW_OPACITY_MICROMAPS", "RAYTRACING_PIPELINE_FLAG_ALLOW_CLUSTERED_GEOMETRY");

    /// <summary>1.8 で追加された関数。</summary>
    public static ImmutableHashSet<string> Before1_8 { get; } = ImmutableHashSet.Create(StringComparer.Ordinal, "Barrier", "GetRemainingRecursionLevels");

    /// <summary>1.7 で追加された関数。</summary>
    public static ImmutableHashSet<string> Before1_7 { get; } = ImmutableHashSet.Create(StringComparer.Ordinal, "select", "and", "or", "QuadAny", "QuadAll");

    /// <summary>ノードが直接使用する、利用者が宣言していない名前。名前空間の付いた名前では、名前空間の名前。</summary>
    public static IEnumerable<(ShaderSyntaxToken Token, string Name)> NamesIn(ShaderSyntaxNode node, AnalyzedProgram program, ShaderCompilation compilation)
    {
        switch (node)
        {
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax { Name: "dx" or "vk" } space }:
                yield return (space.Identifier, space.Name);
                break;

            case IdentifierExpressionSyntax { Name: not ("dx" or "vk") } identifier
                when compilation.GetFunctionDeclarations(identifier.Name, program).IsEmpty
                     && compilation.GetExpressionTypeBinder(program).ResolveName(identifier) is not { Candidates: [_, ..] }:
                yield return (identifier.Identifier, identifier.Name);
                break;

            case TypeSyntax type:
                if (type is { Name: "auto" or LinAlgMatrix, NameToken: { } named })
                {
                    yield return (named, type.Name);
                }

                if (type.QualifierTokens is [{ Text: "dx" or "vk" } qualifier, ..])
                {
                    yield return (qualifier, qualifier.Text);
                }

                foreach (ShaderSyntaxToken argument in type.TemplateArguments.IsDefault ? [] : type.TemplateArguments.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && t.Text is not ("dx" or "vk")))
                {
                    yield return (argument, argument.Text);
                }

                break;

            // 型の別名の宣言は、トークンの並びとして残る。
            case IncompleteDeclarationSyntax declaration:
                foreach (ShaderSyntaxToken matrix in declaration.Tokens.Where(t => t.Text == LinAlgMatrix))
                {
                    yield return (matrix, LinAlgMatrix);
                }

                break;

            case IncompleteStatementSyntax statement:
                foreach (ShaderSyntaxToken matrix in statement.Tokens.Where(t => t.Text == LinAlgMatrix))
                {
                    yield return (matrix, LinAlgMatrix);
                }

                break;
        }
    }
}
