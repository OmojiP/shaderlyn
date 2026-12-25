using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

internal sealed partial class EntryPointInterfaceAnalyzer
{
    /// <summary>DXC が、エントリポイントのステージを検査する属性と、使用できるステージ。空の場合は、ワークグラフのノードでだけ使用できる。</summary>
    /// <remarks><c>[partitioning]</c> と <c>[outputtopology]</c> は、どのステージでも誤りにならない。</remarks>
    private static readonly FrozenDictionary<string, HlslShaderStage[]> AttributeStages = new Dictionary<string, HlslShaderStage[]>
    {
        ["numthreads"] = [HlslShaderStage.Compute, HlslShaderStage.Mesh, HlslShaderStage.Amplification],
        ["wavesize"] = [HlslShaderStage.Compute],
        ["maxvertexcount"] = [HlslShaderStage.Geometry],
        ["instance"] = [HlslShaderStage.Geometry],
        ["domain"] = [HlslShaderStage.Hull, HlslShaderStage.Domain],
        ["outputcontrolpoints"] = [HlslShaderStage.Hull],
        ["patchconstantfunc"] = [HlslShaderStage.Hull],
        ["maxtessfactor"] = [HlslShaderStage.Hull],
        ["earlydepthstencil"] = [HlslShaderStage.Pixel],
        ["nodelaunch"] = [],
        ["nodeisprogramentry"] = [],
        ["nodeid"] = [],
        ["nodedispatchgrid"] = [],
        ["nodemaxdispatchgrid"] = [],
        ["nodemaxrecursiondepth"] = [],
        ["nodelocalrootargumentstableindex"] = [],
        ["nodeshareinputof"] = [],
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>ステージによらない、属性の引数の誤りを検査する。DXC は、呼び出していない関数の属性も検査する。</summary>
    private static void CheckAttributeArguments(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax function, ReportedLocations reported)
    {
        foreach (AttributeSyntax attribute in function.Attributes)
        {
            if (attribute.Name.Equals("earlydepthstencil", StringComparison.OrdinalIgnoreCase) && !attribute.ArgumentTokens.IsEmpty)
            {
                ReportDxc(compilation, program, attribute, attribute.NameToken, "[earlydepthstencil] に引数は指定できません。", reported);
            }
            else if (program.Unit.Target is { Stage: HlslShaderStage.Library }
                     && StageOf(function) is { } stage
                     && (attribute.Name.ToLowerInvariant(), stage) is ("maxvertexcount", not "geometry") or ("earlydepthstencil", "vertex" or "node"))
            {
                ReportDxc(compilation, program, attribute, attribute.NameToken, $"[{attribute.Name}] は、{stage} シェーダーには使用できません。", reported);
            }
            else if (attribute.Name.Equals("WaveSize", StringComparison.OrdinalIgnoreCase)
                     && (FindWaveSizeError(compilation, program, attribute) ?? FindWaveSizeModelError(program, function, attribute)) is { } message)
            {
                ReportDxc(compilation, program, attribute, attribute.NameToken, message, reported);
            }
        }
    }

    /// <summary><c>[WaveSize(最小, 最大, 推奨)]</c> の値の誤りを探す。</summary>
    private static string? FindWaveSizeError(ShaderCompilation compilation, AnalyzedProgram program, AttributeSyntax attribute)
    {
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>> arguments = SplitArguments(attribute);

        if (arguments.Length is 0 or > 3)
        {
            return $"[WaveSize] には 1 個から 3 個の値を指定してください ({arguments.Length} 個を指定しています)。";
        }

        HlslConstantEvaluator evaluator = new(compilation, program, new HlslAggregateTypes(compilation, program));
        List<double> values = [];

        foreach (ImmutableArray<ShaderSyntaxToken> argument in arguments)
        {
            if (HlslTokenExpression.Create(argument, attribute, name => compilation.TypeSystem.TryDescribeNumeric(name, out _)) is not { } expression
                || evaluator.Evaluate(expression) is not { Form: not HlslConstantForm.Propagated } value)
            {
                return null;
            }

            if (!value.IsInteger || value.Value is not (4 or 8 or 16 or 32 or 64 or 128))
            {
                return $"[WaveSize] に {value.Value} は指定できません。4・8・16・32・64・128 のどれかを指定してください。";
            }

            values.Add(value.Value);
        }

        return values.Count > 1 && values[0] >= values[1] ? $"[WaveSize] の最小値 ({values[0]}) は、最大値 ({values[1]}) より小さくしてください。"
            : values.Count > 2 && (values[2] < values[0] || values[2] > values[1]) ? $"[WaveSize] の推奨値 ({values[2]}) は、{values[0]} 以上 {values[1]} 以下にしてください。"
            : null;
    }

    /// <summary><c>[WaveSize]</c> を使用できないシェーダーモデルで、エントリポイントに付けているかを検査する。</summary>
    private static string? FindWaveSizeModelError(AnalyzedProgram program, FunctionDeclarationSyntax function, AttributeSyntax attribute)
    {
        bool isLibrary = program.Unit.Target is { Stage: HlslShaderStage.Library };

        if (HlslShaderModels.Of(program) is not { } model
            || program.Unit.Target is { IsOfflineLibrary: true }
            || !(isLibrary ? function.Attributes.Any(a => a.Name.Equals("shader", StringComparison.OrdinalIgnoreCase)) : program.EntryPoints.Any(e => e.Name == function.Name)))
        {
            return null;
        }

        if (isLibrary && StageOf(function) is { } stage and not ("compute" or "node"))
        {
            return $"[WaveSize] は、{stage} シェーダーには使用できません。";
        }

        return model < 66 ? "[WaveSize] は、シェーダーモデル 6.6 以降でだけ使用できます。"
            : model < 68 && SplitArguments(attribute).Length > 1 ? "[WaveSize] に 2 個以上の値を指定できるのは、シェーダーモデル 6.8 以降だけです。"
            : null;
    }

    private static string? StageOf(FunctionDeclarationSyntax function)
        => function.Attributes.FirstOrDefault(a => a.Name.Equals("shader", StringComparison.OrdinalIgnoreCase)) is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } name] } ? name.Text.Trim('"') : null;

    /// <summary>属性の引数を <c>,</c> で分ける。</summary>
    internal static ImmutableArray<ImmutableArray<ShaderSyntaxToken>> SplitArguments(AttributeSyntax attribute)
    {
        if (attribute.ArgumentTokens.IsEmpty)
        {
            return [];
        }

        List<ImmutableArray<ShaderSyntaxToken>> arguments = [];
        int start = 0;
        int depth = 0;

        for (int i = 0; i < attribute.ArgumentTokens.Length; i++)
        {
            switch (attribute.ArgumentTokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    depth++;
                    break;

                case ShaderSyntaxKind.CloseParenToken:
                    depth--;
                    break;

                case ShaderSyntaxKind.CommaToken when depth == 0:
                    arguments.Add(attribute.ArgumentTokens[start..i]);
                    start = i + 1;
                    break;
            }
        }

        arguments.Add(attribute.ArgumentTokens[start..]);
        return [.. arguments];
    }

    private sealed partial class Checker
    {
        /// <summary>コンパイルするステージでは使用できない属性 (DXC) と、属性の重複 (FXC) を検査する。</summary>
        private void CheckAttributes(FunctionDeclarationSyntax function)
        {
            for (int i = 0; i < function.Attributes.Length; i++)
            {
                AttributeSyntax attribute = function.Attributes[i];
                SymbolCondition when = _conditions.GetCondition(attribute).And(_compiled);

                if (when.IsUnknown || !_conditions.IsPossible(when))
                {
                    continue;
                }

                // ライブラリは、[shader("…")] で指定したステージだけを検査する (FindWaveSizeModelError)。
                if (program.Unit.Target is not { Stage: HlslShaderStage.Library }
                    && AttributeStages.TryGetValue(attribute.Name, out HlslShaderStage[]? stages)
                    && !stages.Contains(stage))
                {
                    string allowed = stages.Length == 0 ? "ワークグラフのノード" : string.Join("・", stages.Select(NameOf)) + "シェーダー";
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, attribute.NameToken, HlslCompilerSet.Dxc, $"[{attribute.Name}] は、{NameOf(stage)}シェーダーには使用できません。使用できるのは{allowed}だけです。");
                }

                // FXC は、属性の名前の大文字と小文字を区別する。
                if (attribute.Name is "numthreads" or "earlydepthstencil" or "maxvertexcount" or "instance" or "clipplanes"
                        or "domain" or "partitioning" or "outputtopology" or "outputcontrolpoints" or "patchconstantfunc" or "maxtessfactor"
                    && function.Attributes.Take(i).FirstOrDefault(a => a.Name == attribute.Name) is { } first
                    && _conditions.GetCondition(first).And(when) is var both
                    && _conditions.IsPossible(both))
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, both, attribute.NameToken, HlslCompilerSet.Fxc, $"属性 [{attribute.Name}] が重複しています。");
                }
            }
        }

        private static string NameOf(HlslShaderStage stage) => stage switch
        {
            HlslShaderStage.Vertex => "頂点",
            HlslShaderStage.Pixel => "ピクセル",
            HlslShaderStage.Geometry => "ジオメトリ",
            HlslShaderStage.Hull => "ハル",
            HlslShaderStage.Domain => "ドメイン",
            HlslShaderStage.Compute => "コンピュート",
            HlslShaderStage.Mesh => "メッシュ",
            HlslShaderStage.Amplification => "増幅",
            _ => stage.ToString(),
        };
    }
}
