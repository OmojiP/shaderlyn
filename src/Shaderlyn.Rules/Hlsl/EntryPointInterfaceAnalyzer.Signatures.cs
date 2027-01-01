using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

internal sealed partial class EntryPointInterfaceAnalyzer
{
    private sealed partial class Checker
    {
        /// <summary>クリップとカリングの距離に使用できるレジスタの数。</summary>
        private const int MaxDistanceRegisters = 2;

        /// <summary>0 以外の番号を付けられないシステム値。深度は、出力の数と合わせて検査する。</summary>
        private static readonly HashSet<string> SingleSystemValues =
        [
            "SV_POSITION", "SV_VERTEXID", "SV_INSTANCEID", "SV_PRIMITIVEID", "SV_ISFRONTFACE", "SV_SAMPLEINDEX", "SV_RENDERTARGETARRAYINDEX", "SV_VIEWPORTARRAYINDEX",
        ];

        /// <summary>存在しないシステム値と、レジスタの数の上限を超える入出力を検査する。</summary>
        private void CheckSignatures(FunctionDeclarationSyntax function)
        {
            // シェーダーモデル 3 以前には、別の上限がある。
            if (program.Unit.Target is { Major: < 4 })
            {
                return;
            }

            // シェーダーモデル 4.0 の頂点シェーダーの入出力と、ジオメトリシェーダーの入力の上限は 16 である。
            bool isNarrow = program.Unit.Target is { Major: 4, Minor: 0 } && compilers == HlslCompilerSet.Fxc;

            foreach ((bool isOutput, var elements) in new EntrySemantics(compilation, program).SignaturesOf(function, stage))
            {
                foreach (EntryElement element in elements)
                {
                    string name = element.Semantic.Name;

                    if (element.Name.StartsWith("SV_", StringComparison.Ordinal)
                        && !(isOutput && stage == HlslShaderStage.Pixel)
                        && !SystemValueSemantics.IsKnown(SystemValueCompiler.Dxc, name)
                        && !SystemValueSemantics.IsKnown(SystemValueCompiler.Fxc, name))
                    {
                        ReportElement(function, element, SymbolCondition.Always, HlslCompilerSet.Both, $"'{name}' というシステム値は存在しません。");
                    }
                    else if (!_emitsSpirv && element.Index > 0 && SingleSystemValues.Contains(element.Name))
                    {
                        ReportElement(function, element, SymbolCondition.Always, HlslCompilerSet.Both, $"このシステム値の番号は 0 だけです ('{name}' を指定しています)。");
                    }
                }

                if (_emitsSpirv)
                {
                    continue;
                }

                string direction = isOutput ? "出力" : "入力";
                int limit = isNarrow && (stage == HlslShaderStage.Vertex || (stage == HlslShaderStage.Geometry && !isOutput)) ? 16 : 32;
                EntryElement[] counted = [.. elements.Where(e => IsPacked(e) || (stage == HlslShaderStage.Vertex && !isOutput))];

                // 頂点シェーダーの入力は、1 つのレジスタに詰められない。
                Func<EntryElement[], int> count = stage == HlslShaderStage.Vertex && !isOutput ? all => all.Sum(e => e.Rows) : CountRegisters;

                if (FindExceeding(counted, limit, count) is { } exceeding)
                {
                    ReportLimit(exceeding, $"エントリポイント '{function.Name}' の{direction}が、上限の {limit} 個のレジスタを超えています ({count(exceeding)} 個以上を使用しています)。");
                }

                EntryElement[] distances = [.. elements.Where(e => e.Name is "SV_CLIPDISTANCE" or "SV_CULLDISTANCE")];

                if ((stage == HlslShaderStage.Vertex && !isOutput) || (stage == HlslShaderStage.Pixel && isOutput))
                {
                    continue;
                }

                if (FindExceeding(distances, MaxDistanceRegisters, CountRegisters) is { } tooMany)
                {
                    ReportLimit(tooMany, "SV_ClipDistance と SV_CullDistance は、合わせて float4 の 2 個分までです。配列の場合は、要素が 1 つのレジスタを使用します。");
                }
                else if (distances.FirstOrDefault(e => e.Index + e.Rows > MaxDistanceRegisters) is { } numbered)
                {
                    ReportElement(function, numbered, SymbolCondition.Always, HlslCompilerSet.Fxc, $"{numbered.Semantic.Name} の番号は 0 か 1 です。float4 などのベクトルにまとめてください。");
                }
            }

            void ReportLimit(EntryElement[] found, string message)
            {
                SymbolCondition when = found.Aggregate(_compiled, (all, e) => all.And(e.Condition));

                if (!when.IsUnknown)
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, found[0].Origin, HlslCompilerSet.Both, message);
                }
            }
        }

        /// <summary>上限を超える要素の組。すべての要素か、常に存在する要素だけを調べる。</summary>
        private EntryElement[]? FindExceeding(EntryElement[] elements, int limit, Func<EntryElement[], int> count)
        {
            if (elements.Length == 0 || count(elements) <= limit)
            {
                return null;
            }

            SymbolCondition all = elements.Aggregate(_compiled, (condition, e) => condition.And(e.Condition));

            if (!all.IsUnknown && _conditions.IsPossible(all))
            {
                return elements;
            }

            EntryElement[] always = [.. elements.Where(e => e.Condition.IsAlways)];
            return always.Length > 0 && count(always) > limit ? always : null;
        }

        /// <summary>コンパイラが、ほかの値と同じ領域に割り当てる要素か。ほかのシステム値の割り当ては、ステージによって異なる。</summary>
        private static bool IsPacked(EntryElement element)
            => !element.Name.StartsWith("SV_", StringComparison.Ordinal) || element.Name is "SV_POSITION" or "SV_CLIPDISTANCE" or "SV_CULLDISTANCE";

        /// <summary>要素を隙間なく詰めた場合に使用するレジスタの数。補間が違う値は別のレジスタになるので、実際の数はこれ以上になる。</summary>
        private static int CountRegisters(EntryElement[] elements)
        {
            int[] rows = new int[5];

            foreach (EntryElement element in elements)
            {
                rows[Math.Clamp(element.Columns, 1, 4)] += element.Rows;
            }

            int singles = Math.Max(0, rows[1] - rows[3] - (rows[2] % 2 * 2));
            int packed = rows[4] + rows[3] + ((rows[2] + 1) / 2) + ((singles + 3) / 4);

            // 配列の要素は、続きのレジスタを 1 つずつ使用する。
            return Math.Max(packed, elements.Max(e => e.Rows));
        }
    }
}
