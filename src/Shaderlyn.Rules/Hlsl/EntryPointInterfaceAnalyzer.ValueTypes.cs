using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

internal sealed partial class EntryPointInterfaceAnalyzer
{
    [Flags]
    private enum ValueBase
    {
        Float = 1,
        UInt = 2,
        Int = 4,
        Bool = 8,

        /// <summary>最小精度の型も受け付ける。</summary>
        Minimum = 16,
        Integer = UInt | Int,
    }

    /// <summary>コンパイラ 1 つが、システム値に受け付ける型。</summary>
    /// <param name="Base">基底の型。</param>
    /// <param name="Minimum">成分の数の下限。</param>
    /// <param name="Maximum">成分の数の上限。</param>
    /// <param name="IsCheckedWhenUsed">値を使用する場合だけ検査するか。DXC は、組み込みの命令で取得する値を、使用する位置で検査する。</param>
    private readonly record struct ValueRule(ValueBase Base, int Minimum, int Maximum, bool IsCheckedWhenUsed = false);

    private sealed partial class Checker
    {
        private HlslConstantEvaluator? _constants;

        private HlslConstantEvaluator Constants => _constants ??= new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program));

        /// <summary>システム値の型と、入出力に使用できない 64 ビットの型を検査する (CF0302・HL0701)。</summary>
        /// <remarks>規則は、DXC 1.10 と FXC 10.1 で、システム値・ステージ・型のすべての組をコンパイルした結果に基づく。</remarks>
        private void CheckValueTypes(FunctionDeclarationSyntax function, bool isPatchConstant)
        {
            if (stage is HlslShaderStage.Library)
            {
                return;
            }

            foreach ((bool isOutput, IEnumerable<EntryElement> elements) in new EntrySemantics(compilation, program).SignaturesOf(function, stage))
            {
                foreach (EntryElement element in elements)
                {
                    if (element.Shape is not { } shape || DescribeValueType(function, element, shape, isOutput, isPatchConstant) is not ({ } descriptor, var rejecting, { } message))
                    {
                        continue;
                    }

                    SymbolCondition when = element.Condition.And(_compiled);

                    if (!when.IsUnknown && _conditions.IsPossible(when))
                    {
                        Report(descriptor, function, when, element.Variable, rejecting, message);
                    }
                }
            }
        }

        private (DiagnosticDescriptor Descriptor, HlslCompilerSet Rejecting, string Message)? DescribeValueType(FunctionDeclarationSyntax function, EntryElement element, ShaderNumericShape shape, bool isOutput, bool isPatchConstant)
        {
            string type = shape.BaseName + (shape.Columns > 1 ? shape.Columns.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);
            bool isDouble = shape.BaseName is "double" or "float64_t";
            ValueRule? dxc = isPatchConstant && isOutput ? null : _emitsSpirv ? SpirvRuleOf(element.Name, isOutput, shape) : RuleOf(element.Name, isOutput, HlslCompilerSet.Dxc);

            if (_emitsSpirv && (isDouble || shape.BaseName is "int64_t" or "uint64_t"))
            {
                return dxc is { } allowedType
                    ? allowedType.IsCheckedWhenUsed && !IsRead(function, element) ? null : Mismatch(allowedType, HlslCompilerSet.Dxc)
                    : isDouble && stage == HlslShaderStage.Pixel && !isOutput && !element.Interpolation.Any(t => t.Text == "nointerpolation") && IsRead(function, element)
                        ? (HlslRuleDescriptors.InvalidEntryPointSignature, HlslCompilerSet.Dxc, $"ピクセルシェーダーの {type} の入力 '{element.Variable.Text}' には nointerpolation を付けてください。")
                        : null;
            }

            if (isDouble || shape.BaseName is "int64_t" or "uint64_t")
            {
                // DXC は、組み込みの命令で取得する値の型を、入出力の型としては検査しない。
                HlslCompilerSet wide = (stage != HlslShaderStage.Compute && dxc is not { IsCheckedWhenUsed: true } ? HlslCompilerSet.Dxc : HlslCompilerSet.None) | (isDouble ? HlslCompilerSet.Fxc : HlslCompilerSet.None);
                string advice = isDouble ? "asuint で uint の組に分けて受け渡し、asdouble で戻してください。" : "uint2 に分けて受け渡してください。";

                return wide == HlslCompilerSet.None || stage is HlslShaderStage.Amplification
                    ? null
                    : (HlslRuleDescriptors.InvalidEntryPointSignature, wide, $"{type} の値 '{element.Variable.Text}' ({element.Semantic.Name}) は、シェーダーの入出力に使用できません。{advice}");
            }

            // 配列の要素ごとに番号を割り当てるセマンティクスのほかは、CF0302 と DXC の別の検査の対象とする。
            if ((element.Rows > 1 && element.Name is not ("SV_CLIPDISTANCE" or "SV_CULLDISTANCE"))
                || (isPatchConstant && isOutput)
                || BaseOf(shape.BaseName) is not { } actual)
            {
                return null;
            }

            ValueRule? fxc = RuleOf(element.Name, isOutput, HlslCompilerSet.Fxc);
            HlslCompilerSet rejecting = (Rejects(dxc) ? HlslCompilerSet.Dxc : HlslCompilerSet.None) | (Rejects(fxc) ? HlslCompilerSet.Fxc : HlslCompilerSet.None);

            // 使用するコンパイラがどちらも受け付ける型を勧める。
            return rejecting == HlslCompilerSet.None || (dxc ?? fxc) is not { } expected
                ? null
                : Mismatch(expected, rejecting);

            (DiagnosticDescriptor, HlslCompilerSet, string) Mismatch(ValueRule expected, HlslCompilerSet by)
                => (HlslRuleDescriptors.SystemValueSemanticNotAllowed, by, $"'{element.Semantic.Name}' は {type} の値に付けられません。{NameOf(element.Name, expected)} の値に付けてください");

            bool Rejects(ValueRule? rule)
                => rule is { } allowed
                   && ((actual & ~ValueBase.Minimum & allowed.Base) == 0
                       || (actual.HasFlag(ValueBase.Minimum) && !allowed.Base.HasFlag(ValueBase.Minimum))
                       || shape.Columns < allowed.Minimum
                       || shape.Columns > allowed.Maximum)
                   && (!allowed.IsCheckedWhenUsed || IsRead(function, element));
        }

        private static string NameOf(string semantic, ValueRule rule)
        {
            string name = rule.Base.HasFlag(ValueBase.Float) ? "float" : rule.Base.HasFlag(ValueBase.UInt) ? "uint" : "bool";

            return semantic switch
            {
                "SV_ISFRONTFACE" => "bool",
                "SV_BARYCENTRICS" => "float3",
                "SV_DISPATCHTHREADID" or "SV_GROUPID" or "SV_GROUPTHREADID" => "uint3",
                _ when rule.Minimum == rule.Maximum => rule.Minimum == 1 ? name : name + rule.Minimum.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => $"{name}・{name}2〜{name}{rule.Maximum}",
            };
        }

        /// <summary>システム値に受け付ける型。型を検査しない場合は <see langword="null"/>。</summary>
        private ValueRule? RuleOf(string name, bool isOutput, HlslCompilerSet compiler)
        {
            bool isDxc = compiler == HlslCompilerSet.Dxc;
            bool isPixelInput = stage == HlslShaderStage.Pixel && !isOutput;
            const ValueBase minimumUInt = ValueBase.UInt | ValueBase.Minimum;
            const ValueBase anyFloat = ValueBase.Float | ValueBase.Minimum;

            switch (name)
            {
                case "SV_VERTEXID" or "SV_INSTANCEID" when stage == HlslShaderStage.Vertex && !isOutput:
                    return new(isDxc ? minimumUInt : minimumUInt | ValueBase.Bool, 1, 1);

                case "SV_STARTVERTEXLOCATION" or "SV_STARTINSTANCELOCATION" when stage == HlslShaderStage.Vertex && !isOutput && isDxc:
                case "SV_VIEWID" when !isOutput && isDxc && stage is not (HlslShaderStage.Compute or HlslShaderStage.Amplification):
                    return new(ValueBase.Integer, 1, 1, true);

                case "SV_DISPATCHTHREADID" or "SV_GROUPID" or "SV_GROUPTHREADID" when !isOutput && stage is HlslShaderStage.Compute or HlslShaderStage.Mesh or HlslShaderStage.Amplification:
                    return isDxc ? new(ValueBase.Integer | ValueBase.Bool | ValueBase.Minimum, 1, 4, true) : new(ValueBase.Integer | ValueBase.Minimum, 1, 3);

                case "SV_GROUPINDEX" when !isOutput && stage is HlslShaderStage.Compute or HlslShaderStage.Mesh or HlslShaderStage.Amplification:
                    return isDxc ? new(ValueBase.Integer | ValueBase.Bool | ValueBase.Minimum, 1, 1, true) : new(ValueBase.Integer | ValueBase.Minimum, 1, 1);

                case "SV_DOMAINLOCATION" when !isOutput && stage == HlslShaderStage.Domain:
                    return isDxc ? new(anyFloat, 1, 4, true) : new(anyFloat, 1, 3);

                case "SV_OUTPUTCONTROLPOINTID" when !isOutput && stage == HlslShaderStage.Hull:
                case "SV_GSINSTANCEID" when !isOutput && stage == HlslShaderStage.Geometry:
                    return isDxc ? new(ValueBase.Integer | ValueBase.Minimum, 1, 1, true) : new(ValueBase.Integer | ValueBase.Minimum, 1, 4);
            }

            // 頂点シェーダーの入力と、コンピュートシェーダーの値のシステム値は、上で挙げたものだけを検査する。
            if ((stage == HlslShaderStage.Vertex && !isOutput) || stage is HlslShaderStage.Compute or HlslShaderStage.Amplification)
            {
                return null;
            }

            return name switch
            {
                "SV_POSITION" when stage != HlslShaderStage.Pixel || !isOutput => new(anyFloat, 4, 4),
                "SV_CLIPDISTANCE" or "SV_CULLDISTANCE" when stage != HlslShaderStage.Pixel || !isOutput => new(anyFloat, 1, 4),
                "SV_RENDERTARGETARRAYINDEX" or "SV_VIEWPORTARRAYINDEX" when stage != HlslShaderStage.Pixel || !isOutput => new(minimumUInt, 1, 1),
                "SV_DEPTH" or "SV_DEPTHGREATEREQUAL" or "SV_DEPTHLESSEQUAL" when stage == HlslShaderStage.Pixel && isOutput => new(anyFloat, 1, 1),
                "SV_STENCILREF" when stage == HlslShaderStage.Pixel && isOutput => new(isDxc ? minimumUInt : minimumUInt | ValueBase.Bool, 1, 1),
                "SV_COVERAGE" when stage == HlslShaderStage.Pixel && isOutput => new(isDxc ? ValueBase.UInt : minimumUInt | ValueBase.Bool, 1, 1),
                "SV_COVERAGE" or "SV_INNERCOVERAGE" when isPixelInput => isDxc ? new(ValueBase.Integer | ValueBase.Bool | ValueBase.Minimum, 1, 1, true) : new(ValueBase.Integer | ValueBase.Float | ValueBase.Bool | ValueBase.Minimum, 1, 1),
                "SV_SAMPLEINDEX" when isPixelInput => new(minimumUInt, 1, 1),
                "SV_ISFRONTFACE" when isPixelInput || (stage == HlslShaderStage.Geometry && isOutput) => new(isDxc ? ValueBase.Integer | ValueBase.Bool : minimumUInt | ValueBase.Bool, 1, 1),
                "SV_PRIMITIVEID" when isPixelInput => new(isDxc ? minimumUInt : minimumUInt | ValueBase.Bool, 1, 1),
                "SV_PRIMITIVEID" when isOutput && stage is HlslShaderStage.Geometry or HlslShaderStage.Mesh => new(minimumUInt, 1, 1),
                "SV_PRIMITIVEID" when !isOutput && stage == HlslShaderStage.Geometry => new(minimumUInt, 1, 1, isDxc),
                "SV_PRIMITIVEID" when !isOutput && stage is HlslShaderStage.Hull or HlslShaderStage.Domain => new(ValueBase.Integer | ValueBase.Minimum, 1, 1, isDxc),
                "SV_BARYCENTRICS" when isPixelInput && isDxc => new(anyFloat, 3, 3),
                "SV_SHADINGRATE" when isDxc && (isPixelInput || isOutput) => new(minimumUInt, 1, 1),
                "SV_CULLPRIMITIVE" when stage == HlslShaderStage.Mesh && isOutput && isDxc => new(ValueBase.Bool, 1, 1),
                _ => null,
            };
        }

        /// <summary>SPIR-V に変換する場合に、システム値に受け付ける型。型を検査しない場合は <see langword="null"/>。</summary>
        /// <remarks>規則は、Unreal Engine 5.5 の Vulkan (SM6) で、システム値・ステージ・型の組をコンパイルした結果に基づく。使用しない入力は検査されない。</remarks>
        private ValueRule? SpirvRuleOf(string name, bool isOutput, ShaderNumericShape shape)
        {
            bool isInput = !isOutput;
            bool isPixel = stage == HlslShaderStage.Pixel;
            bool isThreaded = stage is HlslShaderStage.Compute or HlslShaderStage.Mesh or HlslShaderStage.Amplification;
            const ValueBase index = ValueBase.Integer | ValueBase.Bool | ValueBase.Minimum;
            const ValueBase anyFloat = ValueBase.Float | ValueBase.Minimum;

            switch (name)
            {
                case "SV_VERTEXID" or "SV_INSTANCEID" when stage == HlslShaderStage.Vertex && isInput:
                case "SV_VIEWID" when isInput && !isThreaded:
                case "SV_SAMPLEINDEX" or "SV_RENDERTARGETARRAYINDEX" or "SV_VIEWPORTARRAYINDEX" or "SV_SHADINGRATE" when isPixel && isInput:
                case "SV_PRIMITIVEID" when isInput && stage is HlslShaderStage.Pixel or HlslShaderStage.Geometry:
                case "SV_GSINSTANCEID" when isInput && stage == HlslShaderStage.Geometry:
                    return new(index, 1, 1, true);

                case "SV_PRIMITIVEID" or "SV_RENDERTARGETARRAYINDEX" or "SV_VIEWPORTARRAYINDEX" when isOutput && stage == HlslShaderStage.Geometry:
                    return new(index, 1, 1);

                case "SV_RENDERTARGETARRAYINDEX" or "SV_VIEWPORTARRAYINDEX" or "SV_SHADINGRATE" when isOutput && stage == HlslShaderStage.Vertex:
                case "SV_STENCILREF" when isPixel && isOutput:
                    return new(ValueBase.Integer | ValueBase.Minimum, 1, 1);

                case "SV_DISPATCHTHREADID" or "SV_GROUPID" or "SV_GROUPTHREADID" when isInput && isThreaded:
                    return new(shape.Columns == 1 ? index : ValueBase.Integer | ValueBase.Minimum, 1, 4, true);

                // スカラーの入力は、x 成分として受け付ける。
                case "SV_POSITION" when isPixel && isInput:
                    return new(anyFloat, shape.Columns == 1 ? 1 : 4, 4, true);

                case "SV_POSITION" when isOutput && !isPixel:
                    return new(ValueBase.Float, 4, 4);

                case "SV_CLIPDISTANCE" or "SV_CULLDISTANCE" when !(isPixel && isOutput) && !(stage == HlslShaderStage.Vertex && isInput):
                    return new(ValueBase.Float, 1, 4);

                case "SV_DEPTH" or "SV_DEPTHGREATEREQUAL" or "SV_DEPTHLESSEQUAL" when isPixel && isOutput:
                    return new(anyFloat, 1, 1);

                case "SV_COVERAGE" when isPixel:
                    return isOutput ? new(ValueBase.UInt | ValueBase.Minimum, 1, 1) : new(ValueBase.UInt | ValueBase.Bool | ValueBase.Minimum, 1, 1, true);

                case "SV_INNERCOVERAGE" when isPixel && isInput:
                    return new(ValueBase.UInt, 1, 1, true);

                case "SV_ISFRONTFACE" when isPixel && isInput:
                    return new(ValueBase.Bool, 1, 1, true);

                case "SV_BARYCENTRICS" when isPixel && isInput && shape is not { BaseName: "bool", Columns: 1 }:
                    return new(anyFloat, 2, 4, true);

                default:
                    return null;
            }
        }

        private static ValueBase? BaseOf(string name) => name switch
        {
            "float" or "half" or "float32_t" => ValueBase.Float,
            "min16float" or "min10float" => ValueBase.Float | ValueBase.Minimum,
            "uint" or "dword" or "uint32_t" => ValueBase.UInt,
            "min16uint" => ValueBase.UInt | ValueBase.Minimum,
            "int" or "int32_t" => ValueBase.Int,
            "min16int" or "min12int" => ValueBase.Int | ValueBase.Minimum,
            "bool" => ValueBase.Bool,
            _ => null,
        };

        /// <summary>入力の値を、結果の残る式で読み取るか。値を書き換える場合と、構造体をまとめて渡す場合は <see langword="false"/>。</summary>
        private bool IsRead(FunctionDeclarationSyntax function, EntryElement element)
        {
            if (function.Body is not { } body)
            {
                return false;
            }

            string name = element.Variable.Text;
            HlslUnusedValue unused = new(Constants, program);
            ExpressionSyntax[] uses = [.. body.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Where(e => e is IdentifierExpressionSyntax identifier ? identifier.Name == name : e is MemberAccessExpressionSyntax member && member.Name == name)];

            return !uses.Any(u => u.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, u))
                && uses.Any(u => !unused.IsUnused(u, body) && !IndexRangeAnalyzer.IsDead(u, Constants, HlslConstantForm.Propagated));
        }

        /// <summary>テッセレーションの係数の、不足と配列の大きさを検査する。</summary>
        /// <param name="function">パッチ定数関数か、ドメインシェーダー。</param>
        /// <param name="domain"><c>[domain]</c> の属性。</param>
        /// <param name="isOutput">パッチ定数関数の出力か。</param>
        private void CheckTessellationFactors(FunctionDeclarationSyntax function, AttributeSyntax? domain, bool isOutput)
        {
            if (domain?.ArgumentTokens is not [{ } name])
            {
                return;
            }

            (int Edges, int Insides) required = name.Text.Trim('"') switch
            {
                "tri" => (3, 1),
                "quad" => (4, 2),
                "isoline" => (2, 0),
                _ => default,
            };

            if (required.Edges == 0)
            {
                return;
            }

            // フィールドを特定できない型が混ざる場合は、不足と言えない。
            EntryElement[] elements = [.. new EntrySemantics(compilation, program).SignaturesOf(function, stage).Where(s => s.IsOutput == isOutput).SelectMany(s => s.Elements)];

            foreach ((string semantic, int rows, string subject) in new[] { ("SV_TESSFACTOR", required.Edges, "SV_TessFactor"), ("SV_INSIDETESSFACTOR", required.Insides, "SV_InsideTessFactor") })
            {
                EntryElement[] factors = [.. elements.Where(e => e.Name == semantic)];

                if (factors.Length == 0 && rows > 0 && isOutput && AreOutputsKnown(function))
                {
                    ReportSignature(function, function.NameToken, $"パッチ定数関数 '{function.Name}' に、{subject} の出力がありません ([domain({name.Text})] には {rows} 個必要です)。");
                    continue;
                }

                if (factors is [{ Index: 0, IsSizeKnown: true, Shape: { } shape } only] && (only.Rows != rows || shape.Columns != 1 || BaseOf(shape.BaseName) is { } actual && !actual.HasFlag(ValueBase.Float)))
                {
                    string expected = rows switch { 0 => "使用できません", 1 => "float にしてください", _ => $"float の、大きさが {rows} の配列にしてください" };
                    SymbolCondition when = only.Condition.And(_compiled);

                    if (!when.IsUnknown && _conditions.IsPossible(when))
                    {
                        Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, only.Variable, HlslCompilerSet.Both, $"[domain({name.Text})] の {subject} は、{expected}。");
                    }
                }
            }
        }
    }
}
