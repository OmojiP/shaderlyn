using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>DXC が SPIR-V を出力する場合に、エントリポイントの入出力の location が重複する、構造体の配列を探す。</summary>
/// <remarks>
/// 1.8 以降の DXC は、構造体の配列をほかの変数の数に関係なく location 0 に割り当てる。
/// Unreal Engine 5.5 の DXC も同じである。1.7 以前は宣言した順に割り当て、構造体の配列が使用する location を 1 つとして数えるため、後ろに変数がある場合だけ重複する。
/// システム値は、頂点シェーダーの入力を除き、location を使用しない。
/// パーサーは <c>[[vk::location]]</c> を構文木に残さないため、コードブロックのどこかで使用している場合は検査しない。
/// </remarks>
internal sealed class SpirvLocations(ShaderCompilation compilation, AnalyzedProgram program)
{
    private const int MaxDepth = 8;

    /// <summary>頂点シェーダーの入力のうち、location を使用しないシステム値。</summary>
    private static readonly FrozenSet<string> VertexBuiltIns = new[]
    {
        "SV_VertexID", "SV_InstanceID", "SV_StartVertexLocation", "SV_StartInstanceLocation", "SV_ViewID", "SV_DrawIndex",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly ConditionMap _conditions = compilation.GetConditionMap();
    private readonly bool _isExplicit = program.Tree.PreprocessResult.Tokens is var tokens
        && Enumerable.Range(0, Math.Max(0, tokens.Length - 2)).Any(i => tokens[i].Text == "vk" && tokens[i + 1].Kind == ShaderSyntaxKind.ColonColonToken && tokens[i + 2].Text == "location");

    /// <summary>location を割り当てる変数 1 つ。</summary>
    private readonly record struct Slot(SemanticSyntax Semantic, ShaderSyntaxToken Variable, bool IsStructureArray);

    /// <summary>セマンティクスを付けていない、構造体の配列のフィールドを返す。フィールドのセマンティクスは配列に使用されない。</summary>
    /// <param name="entry">エントリポイント。</param>
    /// <param name="stage">ステージ。</param>
    public IEnumerable<ShaderSyntaxToken> FindUnnamedArrays(FunctionDeclarationSyntax entry, HlslShaderStage stage)
    {
        List<ShaderSyntaxToken> unnamed = [];
        Collect(entry, stage, isOutput: false, [], unnamed);
        Collect(entry, stage, isOutput: true, [], unnamed);
        return unnamed.DistinctBy(t => t.GetLocation());
    }

    /// <summary>重複する構造体の配列の、セマンティクスと変数の名前と、重複する DXC のバージョンを返す。入力と出力のそれぞれで、最初の 1 つだけを返す。</summary>
    /// <param name="entry">エントリポイント。</param>
    /// <param name="stage">ステージ。</param>
    public IEnumerable<(SemanticSyntax Semantic, ShaderSyntaxToken Variable, SpirvVersions Versions)> FindOverlaps(FunctionDeclarationSyntax entry, HlslShaderStage stage)
    {
        if (_isExplicit)
        {
            yield break;
        }

        // パッチ定数関数の出力は、ハルシェーダーの出力と同じ範囲の location を使用する。
        FunctionDeclarationSyntax? patch = stage == HlslShaderStage.Hull
            && entry.Attributes.FirstOrDefault(a => a.Is("patchconstantfunc")) is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } name] }
            && compilation.GetFunctionDeclarations(name.Text.Trim('"'), program) is [{ } only]
                ? only
                : null;

        foreach (bool isOutput in (bool[])[false, true])
        {
            List<Slot> slots = [];

            foreach (FunctionDeclarationSyntax function in patch is not null && isOutput ? [entry, patch] : (FunctionDeclarationSyntax[])[entry])
            {
                Collect(function, stage, isOutput, slots);
            }

            if (slots.Count > 1 && slots.FirstOrDefault(s => s.IsStructureArray) is { Semantic: not null } overlapping)
            {
                yield return (overlapping.Semantic, overlapping.Variable, slots.IndexOf(overlapping) < slots.Count - 1 ? SpirvVersions.All : SpirvVersions.New | SpirvVersions.Unreal);
            }
        }
    }

    /// <summary>関数の入力か出力の変数を <paramref name="slots"/> に追加する。</summary>
    private void Collect(FunctionDeclarationSyntax function, HlslShaderStage stage, bool isOutput, List<Slot> slots, List<ShaderSyntaxToken>? unnamed = null)
    {
        if (isOutput)
        {
            Visit(function.ReturnType, function.ReturnType.Name, isArray: false, SemanticOf(function.Semantics), function.NameToken, 0);
        }

        foreach (ParameterSyntax parameter in function.ParameterList)
        {
            string[] modifiers = [.. parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text)];
            bool isStream = parameter.Type.Name is "PointStream" or "LineStream" or "TriangleStream";
            bool isPatch = parameter.Type.Name is "InputPatch" or "OutputPatch";
            bool isWritten = isStream || modifiers.Any(m => m is "out" or "inout");
            bool isRead = !isStream && (!isWritten || modifiers.Any(m => m is "in" or "inout"));

            if (isOutput ? !isWritten : !isRead)
            {
                continue;
            }

            if (isStream || isPatch)
            {
                if (HlslTemplates.For(compilation, program)?.FieldsOf(parameter.Type, ofElement: true) is { } fields)
                {
                    VisitFields(fields, null, 0);
                }
                else if (parameter.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } element, ..])
                {
                    Visit(null, element.Text, isArray: false, null, parameter.NameToken, 0);
                }

                continue;
            }

            // ジオメトリシェーダーの入力とメッシュシェーダーの出力の配列は、頂点とプリミティブの数を表す。
            int perVertex = modifiers.Any(m => m is "point" or "line" or "lineadj" or "triangle" or "triangleadj" or "vertices" or "primitives" or "indices") ? 1 : 0;
            Visit(parameter.Type, parameter.Type.Name, ShaderSyntaxFacts.CountArrayDimensions(parameter.AllArrayRanks) > perVertex, SemanticOf(parameter.Semantics), parameter.NameToken, 0);
        }

        void Visit(TypeSyntax? type, string name, bool isArray, SemanticSyntax? semantic, ShaderSyntaxToken variable, int depth)
        {
            if (depth > MaxDepth)
            {
                return;
            }

            StructDeclarationSyntax[] structures = [.. program.Structs.Where(s => s.Name == name)];
            StructDeclarationSyntax? structure = structures is [{ Parent: not TemplateDeclarationSyntax } single] ? single : null;
            ImmutableArray<HlslTemplates.ResolvedField>? fields = structure is null && type is not null ? HlslTemplates.For(compilation, program)?.FieldsOf(type) : null;

            if (structure is null && fields is null && structures.Length > 0)
            {
                return;
            }

            if ((structure is null && fields is null) || isArray)
            {
                if (semantic is not null && (!semantic.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase) || (stage == HlslShaderStage.Vertex && !isOutput && !VertexBuiltIns.Contains(semantic.Name))))
                {
                    slots.Add(new Slot(semantic, variable, structure is not null || fields is not null));
                }

                else if (semantic is null && depth > 0 && (structure is not null || fields is not null))
                {
                    unnamed?.Add(variable);
                }

                return;
            }

            if (structure is null)
            {
                VisitFields(fields!.Value, semantic, depth + 1);
                return;
            }

            if (structure.BaseTypeName is { } parent)
            {
                Visit(structure.BaseType, parent, isArray: false, semantic, variable, depth + 1);
            }

            foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static") && _conditions.GetCondition(f).IsAlways))
            {
                foreach (VariableDeclaratorSyntax declarator in field.Variables)
                {
                    Visit(field.Type, field.Type.Name, declarator.IsArray, semantic ?? SemanticOf(declarator.Semantics), declarator.NameToken, depth + 1);
                }
            }
        }

        void VisitFields(ImmutableArray<HlslTemplates.ResolvedField> fields, SemanticSyntax? semantic, int depth)
        {
            foreach (HlslTemplates.ResolvedField field in fields.Where(f => _conditions.GetCondition(f.Variable).IsAlways))
            {
                Visit(null, (field.Type with { Dimensions = [] }).ToString(), !field.Type.Dimensions.IsEmpty, semantic ?? SemanticOf(field.Variable.Semantics), field.Variable.NameToken, depth);
            }
        }
    }

    private static SemanticSyntax? SemanticOf(ImmutableArray<SemanticSyntax> semantics)
        => semantics.FirstOrDefault(s => !s.HasArguments && !s.NameToken.IsMissing);
}
