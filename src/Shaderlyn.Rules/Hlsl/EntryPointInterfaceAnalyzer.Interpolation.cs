using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

internal sealed partial class EntryPointInterfaceAnalyzer
{
    private sealed partial class Checker
    {
        /// <summary>入出力の値に使用できない、補間の修飾子を検査する (HL0395)。</summary>
        /// <remarks>
        /// 整数の値は補間できない。FXC は <c>linear</c> だけを付けた整数を受け付け、出力の修飾子は検査しない。
        /// どちらのコンパイラも、補間しない頂点の入力 (DXC) とピクセルシェーダーの出力の修飾子は検査しない。
        /// </remarks>
        private void CheckInterpolation(FunctionDeclarationSyntax function)
        {
            if (stage is HlslShaderStage.Compute or HlslShaderStage.Amplification)
            {
                return;
            }

            foreach ((bool isOutput, IEnumerable<EntryElement> elements) in new EntrySemantics(compilation, program).SignaturesOf(function, stage))
            {
                if (isOutput && stage == HlslShaderStage.Pixel)
                {
                    continue;
                }

                foreach (EntryElement element in elements.Where(e => !e.Interpolation.IsEmpty))
                {
                    if (DescribeInterpolation(function, element, isOutput) is not ({ } modifier, var rejecting, { } message))
                    {
                        continue;
                    }

                    SymbolCondition when = element.Condition.And(_compiled);

                    if (!when.IsUnknown && _conditions.IsPossible(when))
                    {
                        Report(HlslRuleDescriptors.InvalidInterpolation, function, when, modifier, rejecting, message);
                    }
                }
            }
        }

        private (ShaderSyntaxToken Modifier, HlslCompilerSet Rejecting, string Message)? DescribeInterpolation(FunctionDeclarationSyntax function, EntryElement element, bool isOutput)
        {
            ShaderSyntaxToken? constant = element.Interpolation.FirstOrDefault(t => t.Text == "nointerpolation");
            ShaderSyntaxToken? screen = element.Interpolation.FirstOrDefault(t => t.Text == "noperspective");
            string name = element.Semantic.Name;
            bool isPixelInput = stage == HlslShaderStage.Pixel && !isOutput;

            // FXC は、使用しない入力のシステム値を検査しない。
            HlslCompilerSet used = isPixelInput && function.Body?.DescendantTokens().Any(t => t.Text == element.Variable.Text) == true ? HlslCompilerSet.Fxc : HlslCompilerSet.None;

            switch (element.Name)
            {
                case "SV_POSITION" when constant is not null && (isPixelInput || (isOutput && stage != HlslShaderStage.Hull)):
                    return (constant, HlslCompilerSet.Dxc | used, $"{name} には、nointerpolation を付けられません。");

                case "SV_BARYCENTRICS" when constant is not null && isPixelInput:
                    return (constant, HlslCompilerSet.Dxc, $"{name} には、nointerpolation を付けられません。");

                case "SV_CLIPDISTANCE" or "SV_CULLDISTANCE" when (constant ?? screen) is { } modifier && used != HlslCompilerSet.None:
                    return (modifier, used, $"{name} の入力には、{modifier.Text} を付けられません。");

                case "SV_COVERAGE" or "SV_INNERCOVERAGE" or "SV_VIEWID":
                    return null;
            }

            if (constant is not null || !element.IsInteger || (!isPixelInput && !isOutput && element.Name.StartsWith("SV_", StringComparison.Ordinal)))
            {
                return null;
            }

            ShaderSyntaxToken? position = element.Interpolation.FirstOrDefault(t => t.Text is "centroid" or "sample" or "noperspective");
            HlslCompilerSet rejecting = (isOutput || stage != HlslShaderStage.Vertex ? HlslCompilerSet.Dxc : HlslCompilerSet.None) | (!isOutput && position is not null ? HlslCompilerSet.Fxc : HlslCompilerSet.None);
            ShaderSyntaxToken at = position ?? element.Interpolation[0];

            return rejecting == HlslCompilerSet.None
                ? null
                : (at, rejecting, $"整数の値 '{element.Variable.Text}' は補間できないため、{at.Text} を付けられません。nointerpolation を付けるか、修飾子を取り除いてください。");
        }
    }
}
