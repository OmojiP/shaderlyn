using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

/// <summary>エントリポイントが使用するリソースのうち、ルート署名に含まれないものを報告する (HL0218)。</summary>
/// <remarks>
/// 出力に影響しないリソースは、コンパイラが照合の前に取り除くため、使用が確実なリソースだけを対象にする。
/// <c>register</c> を指定しないリソースの番号はコンパイラが割り当てる。番号を特定できない場合は、同じ種類の範囲が 1 つも存在しないときだけを報告する。
/// </remarks>
internal sealed class RootSignatureBindingAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.ResourceNotInRootSignature;

    /// <inheritdoc/>
    protected override bool IsDxilOnly => true;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        // ライブラリでは、コンパイラが照合しない。[shader("…")] を付けた関数は、ライブラリとしてコンパイルする可能性がある。
        if (node is not FunctionDeclarationSyntax { Attributes.IsEmpty: false, IsDefinition: true } function
            || RootSignatureAnalyzer.Find(function) is not { } attribute
            || RootSignatureAnalyzer.TextOf(attribute.ArgumentTokens) is not { } text
            || scope.Program.Unit.Target is { Stage: HlslShaderStage.Library }
            || (scope.Program.Unit.Target is null && function.Attributes.Any(a => a.Is("shader")))
            || !scope.Program.UnresolvedIncludes.IsDefaultOrEmpty)
        {
            return;
        }

        RootSignature signature = RootSignature.Parse(text, isLocal: false);

        if (!signature.IsComplete)
        {
            return;
        }

        foreach ((_, string stage) in StageRestrictedFeatureAnalyzer.Entries(scope.Program, [function]).Where(e => ReferenceEquals(e.Function, function)))
        {
            string visibility = stage.ToUpperInvariant();
            RootSignatureRange[] visible = [.. signature.Ranges.Where(r => r.Visibility == "ALL" || r.Visibility == visibility)];
            bool isDenied = signature.Flags.Contains($"DENY_{visibility}_SHADER_ROOT_ACCESS");

            foreach (ResourceBinding used in ResourceBinding.FindUsed(function, scope))
            {
                if (isDenied)
                {
                    scope.Report(function, attribute.NameToken, HlslCompilerSet.Both,
                        $"'{function.Name}' は '{used.Name}' を使用しますが、ルート署名の RootFlags に DENY_{visibility}_SHADER_ROOT_ACCESS を指定しています", used.Condition);
                    break;
                }

                if (Describe(used, visible, signature) is ({ } problem, var rejecting))
                {
                    scope.Report(function, attribute.NameToken, rejecting, problem, used.Condition);
                    break;
                }
            }
        }
    }

    /// <summary>リソースがルート署名に含まれない理由。含まれる場合と、特定できない場合は <see langword="null"/>。</summary>
    private static (string? Problem, HlslCompilerSet Rejecting) Describe(ResourceBinding used, RootSignatureRange[] visible, RootSignature signature)
    {
        string kind = used.Letter switch { 'b' => "CBV", 't' => "SRV", 'u' => "UAV", _ => "Sampler か StaticSampler" };
        RootSignatureRange[] same = [.. visible.Where(r => r.Letter == used.Letter && $"space{r.Space}" == used.Space)];

        if (used.Start is not { } start)
        {
            return same.Length == 0 ? ($"'{used.Name}' を使用していますが、ルート署名に {kind} が存在しません", HlslCompilerSet.Both) : (null, HlslCompilerSet.None);
        }

        string register = $"{used.Letter}{start}{(used.Space == "space0" ? string.Empty : ", " + used.Space)}";

        if (same.FirstOrDefault(r => r.Start <= start && (ulong)start <= r.End) is not { } range)
        {
            bool isHidden = signature.Ranges.Any(r => r.Letter == used.Letter && $"space{r.Space}" == used.Space && r.Start <= start && (ulong)start <= r.End);

            return (isHidden
                    ? $"'{used.Name}' が使用するレジスタ '{register}' は、ルート署名の visibility の指定により、このステージから参照できません"
                    : $"'{used.Name}' が使用するレジスタ '{register}' が、ルート署名に含まれていません。{kind} を追加してください",
                used.Rejecting);
        }

        if (range.IsRootDescriptor && (used.Letter is 't' or 'u') && !IsRawOrStructured(used.Type))
        {
            return ($"'{used.Name}' ({used.Type}) は、DescriptorTable の外の {kind} では参照できません。DescriptorTable({kind}({used.Letter}{start})) を使用してください",
                used.Rejecting);
        }

        // カウンターは、テーブルからだけ参照できる。FXC は、AppendStructuredBuffer と ConsumeStructuredBuffer を検査しない。
        if (range.IsRootDescriptor && used.HasCounter)
        {
            return ($"'{used.Name}' ({used.Type}) のカウンターは、DescriptorTable の外の UAV では使用できません。DescriptorTable(UAV(u{start})) を使用してください", used.Type.StartsWith("RW", StringComparison.Ordinal) ? used.Rejecting : HlslCompilerSet.Dxc);
        }

        return used.Length > 1 && (ulong)(start + used.Length - 1) > range.End
            ? ($"'{used.Name}' は '{register}' から {used.Length} 個のレジスタを使用しますが、ルート署名の 1 つの範囲に含まれていません。numDescriptors を確認してください", HlslCompilerSet.Dxc)
            : (null, HlslCompilerSet.None);
    }

    private static bool IsRawOrStructured(string type)
        => type is "StructuredBuffer" or "RWStructuredBuffer" or "ByteAddressBuffer" or "RWByteAddressBuffer" or "RasterizerOrderedStructuredBuffer" or "RasterizerOrderedByteAddressBuffer"
            or "AppendStructuredBuffer" or "ConsumeStructuredBuffer" or "RaytracingAccelerationStructure";
}
