using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

/// <summary>ピクセルシェーダーの出力と同じ番号のレジスタを指定した、書き込み可能なリソースを報告する (HL0359)。</summary>
/// <remarks>シェーダーモデル 5.0 以前の FXC では、<c>SV_Target</c> と書き込み可能なリソースが番号を共有する (X4509)。<c>SV_Depth</c> と <c>SV_Coverage</c> だけの出力も 0 番を使用する (X8000)。互換モードの <c>COLOR</c> は <c>SV_Target</c> と同じである。</remarks>
internal sealed class PixelOutputSlotAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidRegister;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not FunctionDeclarationSyntax { IsDefinition: true } function
            || HlslShaderModels.Of(scope.Program) is not < 51
            || !StageRestrictedFeatureAnalyzer.Entries(scope.Program, [function]).Any(e => ReferenceEquals(e.Function, function) && e.Stage == "pixel"))
        {
            return;
        }

        EntryElement[] outputs = [.. new EntrySemantics(scope.Compilation, scope.Program).SignaturesOf(function, HlslShaderStage.Pixel)
            .Where(s => s.IsOutput).SelectMany(s => s.Elements).Where(e => e.IsSizeKnown && (e.Name is "SV_TARGET" or "COLOR" or "DEPTH" or "SV_COVERAGE" || e.Name.StartsWith("SV_DEPTH", StringComparison.Ordinal)))];

        if (outputs.Length == 0)
        {
            return;
        }

        foreach (ResourceBinding used in ResourceBinding.FindUsed(function, scope).Where(b => b is { Letter: 'u', IsArray: false, Start: not null } && b.Owner is VariableDeclaratorSyntax { Semantics.IsEmpty: false }))
        {
            if (outputs.Where(e => used.Start < SlotsOf(e)).MaxBy(SlotsOf) is { } output)
            {
                scope.Report(used.Owner, used.At, HlslCompilerSet.Fxc,
                    $"'{used.Name}' の register(u{used.Start}) は、'{function.Name}' の出力 {output.Semantic.Name} が使用する番号です。ピクセルシェーダーでは、出力と書き込み可能なリソースが番号を共有します。u{SlotsOf(output)} 以降を指定してください",
                    used.Condition.And(output.Condition));
            }
        }
    }

    /// <summary>出力が使用する番号の、次の番号。</summary>
    private static int SlotsOf(EntryElement output) => output.Name is "SV_TARGET" or "COLOR" ? output.Index + output.Rows : 1;
}
