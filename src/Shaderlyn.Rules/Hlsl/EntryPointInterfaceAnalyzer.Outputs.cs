using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

internal sealed partial class EntryPointInterfaceAnalyzer
{
    private sealed partial class Checker
    {
        /// <summary>出力の型がすべて、数値か、中身を特定できる構造体か。</summary>
        private bool AreOutputsKnown(FunctionDeclarationSyntax function)
            => function.ParameterList.Where(p => p.ModifierTokens.Any(m => m.Text is "out" or "inout")).Select(p => p.Type.Name)
                .Prepend(function.ReturnType.Name)
                .All(t => IsKnown(t, 0));

        private bool IsKnown(string type, int depth)
            => type == "void"
               || compilation.TypeSystem.TryDescribeNumeric(type, out _)
               || (depth < 8
                   && program.Structs.Where(s => s.Name == type).ToArray() is [{ Parent: not TemplateDeclarationSyntax, BaseTypes.Length: <= 1 } structure]
                   && (structure.BaseTypeName is not { } parent || IsKnown(parent, depth + 1))
                   && structure.Fields.All(f => IsKnown(f.Type.Name, depth + 1)));

        private EntryElement[] ElementsOf(FunctionDeclarationSyntax function, bool isOutput)
            => [.. new EntrySemantics(compilation, program).SignaturesOf(function, stage).Where(s => s.IsOutput == isOutput).SelectMany(s => s.Elements)];

        private void ReportElement(FunctionDeclarationSyntax function, EntryElement element, SymbolCondition with, HlslCompilerSet rejecting, string message)
        {
            SymbolCondition when = element.Condition.And(with).And(_compiled);

            if (!when.IsUnknown && _conditions.IsPossible(when))
            {
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, element.Variable, rejecting, message);
            }
        }

        /// <summary>ピクセルシェーダーの出力に使用できないセマンティクスを検査する。</summary>
        /// <remarks>互換モード (<c>/Gec</c>) では、<c>COLOR</c> と <c>DEPTH</c> を <c>SV_Target</c> と <c>SV_Depth</c> として扱う。シェーダーモデル 3 以前も同じである。Unity は、FXC だけを互換モードで呼び出す。</remarks>
        private void CheckPixelOutputs(FunctionDeclarationSyntax function)
        {
            if (program.Unit.Target is { Major: < 4 })
            {
                return;
            }

            EntryElement[] elements = ElementsOf(function, isOutput: true);

            // 値を返さない関数のセマンティクスは無視される。
            if (_emitsSpirv && function.ReturnType.Name == "void")
            {
                elements = [.. elements.Where(e => !ReferenceEquals(e.Origin, function.NameToken))];
            }

            bool isStrict = compilation.Environment is HlslEnvironment { Options.BackwardsCompatibility: false };
            bool isCompatible = compilation.Environment is HlslEnvironment { Options.BackwardsCompatibility: true };

            foreach (EntryElement element in elements)
            {
                string name = element.Semantic.Name;

                if (element.Name == "SV_TARGET")
                {
                    if (_emitsSpirv)
                    {
                        continue;
                    }

                    if (element.Index + element.Rows > 8 && element.IsSizeKnown)
                    {
                        ReportElement(function, element, SymbolCondition.Always, HlslCompilerSet.Both, $"SV_Target の番号は 0 から 7 までです ('{name}' を指定しています)。");
                    }
                    else if (element.IsMatrix)
                    {
                        ReportElement(function, element, SymbolCondition.Always, HlslCompilerSet.Dxc, "行列は SV_Target に出力できません。行ごとに float4 などのベクトルで出力してください。");
                    }

                    continue;
                }

                bool isLegacy = element.Name is "COLOR" or "DEPTH";

                if (isLegacy ? isCompatible
                    : SystemValueSemantics.IsKnown(SystemValueCompiler.Dxc, name) || SystemValueSemantics.IsKnown(SystemValueCompiler.Fxc, name))
                {
                    continue;
                }

                ReportElement(function, element, SymbolCondition.Always, isLegacy && !isStrict ? HlslCompilerSet.Dxc : HlslCompilerSet.Both,
                    $"ピクセルシェーダーの出力には、'{name}' を使用できません。{(element.Name == "DEPTH" ? "SV_Depth" : "SV_Target")} を使用してください。");
            }
        }

        /// <summary>ピクセルシェーダーの、2 つ以上の深度の出力と、0 でない番号の深度の出力を検査する。</summary>
        /// <remarks>DXC での種類の違う深度の組み合わせは CF0302 が、同じセマンティクスの重複は HL0210 が報告する。</remarks>
        private void CheckDepthOutputs(FunctionDeclarationSyntax function)
        {
            if (_emitsSpirv)
            {
                return;
            }

            EntryElement[] depths = [.. ElementsOf(function, isOutput: true).Where(e => e.Name is "SV_DEPTH" or "SV_DEPTHGREATEREQUAL" or "SV_DEPTHLESSEQUAL")];

            for (int i = 1; i < depths.Length; i++)
            {
                if (!depths[0].Overlaps(depths[i]))
                {
                    ReportElement(function, depths[i], depths[0].Condition, HlslCompilerSet.Fxc,
                        $"深度の出力は 1 つだけです。'{depths[0].Semantic.Name}' と '{depths[i].Semantic.Name}' のどちらかを削除してください。");
                }
            }

            if (depths is [{ Index: > 0 } numbered])
            {
                ReportElement(function, numbered, SymbolCondition.Always, HlslCompilerSet.Both, $"深度の出力の番号は 0 だけです ('{numbered.Semantic.Name}' を指定しています)。");
            }
        }

        /// <summary><c>SV_DepthGreaterEqual</c> か <c>SV_DepthLessEqual</c> と組み合わせられない、<c>SV_Position</c> の補間を検査する。</summary>
        /// <remarks>サンプルごとに実行する場合は、どちらのコンパイラも補間を検査しない。FXC は、使用しない入力も検査しない。</remarks>
        private void CheckConservativeDepth(FunctionDeclarationSyntax function)
        {
            if (_emitsSpirv || function.Body is not { } body || ElementsOf(function, isOutput: true).FirstOrDefault(e => e.Name is "SV_DEPTHGREATEREQUAL" or "SV_DEPTHLESSEQUAL") is not { } depth)
            {
                return;
            }

            EntryElement[] inputs = ElementsOf(function, isOutput: false);

            if (inputs.FirstOrDefault(e => e.Name == "SV_POSITION") is not { } position
                || position.Interpolation.Any(t => t.Text is "centroid" or "nointerpolation")
                || inputs.Any(e => e.Interpolation.Any(t => t.Text == "sample")))
            {
                return;
            }

            EntryElement? sample = inputs.FirstOrDefault(e => e.Name == "SV_SAMPLEINDEX");
            HlslCompilerSet rejecting = (sample is null ? HlslCompilerSet.Dxc : HlslCompilerSet.None)
                | (IsMentioned(position) && (sample is null || !IsMentioned(sample)) ? HlslCompilerSet.Fxc : HlslCompilerSet.None);

            ReportElement(function, position, depth.Condition, rejecting,
                $"{depth.Semantic.Name} を出力するピクセルシェーダーでは、{position.Semantic.Name} の入力 '{position.Variable.Text}' に centroid か sample を付けてください (linear noperspective centroid など)。");

            bool IsMentioned(EntryElement element) => body.DescendantTokens().Any(t => t.Text == element.Variable.Text);
        }

        /// <summary><c>SV_Barycentrics</c> の番号と、同じ補間の重複を検査する。</summary>
        private void CheckBarycentrics(FunctionDeclarationSyntax function)
        {
            EntryElement[] inputs = [.. ElementsOf(function, isOutput: false).Where(e => e.Name == "SV_BARYCENTRICS")];

            if (inputs.FirstOrDefault(e => e.Index > 1) is { } excess)
            {
                ReportElement(function, excess, SymbolCondition.Always, HlslCompilerSet.Dxc, $"SV_Barycentrics の番号は 0 か 1 です ('{excess.Semantic.Name}' を指定しています)。");
            }
            else if (inputs is [{ } first, { } second] && first.Index != second.Index && IsScreenLinear(first) == IsScreenLinear(second))
            {
                ReportElement(function, second, first.Condition, HlslCompilerSet.Dxc, "SV_Barycentrics を 2 つ使用する場合は、片方だけに noperspective を付けてください。");
            }

            static bool IsScreenLinear(EntryElement element) => element.Interpolation.Any(t => t.Text == "noperspective");
        }

        /// <summary><c>[clipplanes]</c> に必要な、<c>SV_Position</c> の出力を検査する。</summary>
        private void CheckClipPlanes(FunctionDeclarationSyntax function)
        {
            if (!_emitsSpirv && Find(function, "clipplanes") is { } planes && AreOutputsKnown(function) && ElementsOf(function, isOutput: true).All(e => e.Name != "SV_POSITION"))
            {
                ReportSignature(function, planes.NameToken, "[clipplanes] を使用する頂点シェーダーには、SV_Position の出力が必要です。");
            }
        }
    }
}
