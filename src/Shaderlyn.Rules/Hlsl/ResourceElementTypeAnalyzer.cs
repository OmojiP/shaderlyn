using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>テクスチャとバッファの、使用できない要素の型 (<c>Buffer&lt;MyStruct&gt;</c>・<c>Texture2D&lt;double3&gt;</c> など) を報告する (HL0367)。</summary>
/// <remarks>規則は DXC 1.10 と FXC 10.1 の実測に基づく。要素の型を特定できない場合は報告しない。</remarks>
internal sealed class ResourceElementTypeAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>要素をスカラーかベクトルにする必要がある資源。</summary>
    private static readonly FrozenSet<string> TypedResources = new[]
    {
        "Buffer", "RWBuffer", "RasterizerOrderedBuffer",
        "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray", "Texture2DMS", "Texture2DMSArray", "Texture3D", "TextureCube", "TextureCubeArray",
        "RWTexture1D", "RWTexture1DArray", "RWTexture2D", "RWTexture2DArray", "RWTexture3D",
        "RasterizerOrderedTexture1D", "RasterizerOrderedTexture1DArray", "RasterizerOrderedTexture2D", "RasterizerOrderedTexture2DArray", "RasterizerOrderedTexture3D",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>要素に構造体と行列も使用できる資源。</summary>
    private static readonly FrozenSet<string> StructuredResources = new[]
    {
        "StructuredBuffer", "RWStructuredBuffer", "RasterizerOrderedStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>型引数を書かずに使用する資源とサンプラー。</summary>
    private static readonly FrozenSet<string> PlainObjects = new[]
    {
        "SamplerState", "SamplerComparisonState", "ByteAddressBuffer", "RWByteAddressBuffer",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>型引数を省略できない型。<c>Buffer</c> と、サンプルしないテクスチャ以外は省略できる。</summary>
    private static readonly FrozenSet<string> RequiresArguments = new[]
    {
        "Texture2DMS", "Texture2DMSArray", "ConstantBuffer", "TextureBuffer", "PointStream", "LineStream", "TriangleStream", "InputPatch", "OutputPatch",
    }.Concat(StructuredResources).Concat(TypedResources.Where(t => t.StartsWith("RW", StringComparison.Ordinal) || t.StartsWith("Rasterizer", StringComparison.Ordinal)))
        .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>型引数を省略できない、DXC だけに存在する型。FXC では CF0310 が報告する。</summary>
    private static readonly FrozenSet<string> DxcRequiresArguments = new[]
    {
        "RWTexture2DMS", "RWTexture2DMSArray", "FeedbackTexture2D", "FeedbackTexture2DArray", "RayQuery",
        "DispatchNodeInputRecord", "RWDispatchNodeInputRecord", "GroupNodeInputRecords", "RWGroupNodeInputRecords", "ThreadNodeInputRecord", "RWThreadNodeInputRecord",
        "NodeOutput", "NodeOutputArray", "ThreadNodeOutputRecords", "GroupNodeOutputRecords",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>テクスチャ・バッファ・サンプラーの型の名前か。</summary>
    internal static bool IsResource(string type) => TypedResources.Contains(type) || StructuredResources.Contains(type) || PlainObjects.Contains(type);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidResourceElement];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true } type
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(node)
                || Describe(compilation, compilation.GetExpressionTypeBinder(program), type) is not { } problem)
            {
                continue;
            }

            ShaderSyntaxToken first = type.TemplateArguments is [{ } argument, ..] ? argument : type.NameToken;
            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            if ((problem.Rejecting & compilers) == HlslCompilerSet.None || first.GetLocation() is not { } location || reported.Contains(location))
            {
                continue;
            }

            string message = problem.Message + problem.Rejecting.Suffix(compilers);

            if (conditions.GetCopyCondition(type) is not null)
            {
                reported.AddConditional(
                    program,
                    type,
                    SymbolCondition.Always,
                    HlslRuleDescriptors.InvalidResourceElement,
                    location,
                    message,
                    when => [ConditionalReports.Describe(when) + message]);
                continue;
            }

            reported.Add(location);
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidResourceElement, location, message));
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>資源の型 1 つについて、要素の型を使用できなければその内容を返す。</summary>
    private static (string Message, HlslCompilerSet Rejecting)? Describe(ShaderCompilation compilation, ExpressionTypeBinder binder, TypeSyntax type)
    {
        string resource = type.NameToken.Text;
        bool typed = TypedResources.Contains(resource);

        if (type.TemplateArguments.IsDefaultOrEmpty)
        {
            bool dxcOnly = DxcRequiresArguments.Contains(resource);
            return (dxcOnly || RequiresArguments.Contains(resource)) && type.AliasOf is null && !binder.IsStructType(resource)
                ? ($"{resource} の型引数を省略できません。{resource}<…> の形で型を指定してください。", dxcOnly ? HlslCompilerSet.Dxc : HlslCompilerSet.Both)
                : null;
        }

        if (!typed && !StructuredResources.Contains(resource))
        {
            return null;
        }

        string element = type.TemplateArguments[0].Text;
        string? following = type.TemplateArguments.Length > 1 ? type.TemplateArguments[1].Text : null;

        if (PlainObjects.Contains(element))
        {
            return ($"{resource} の要素に {element} は使用できません。要素には数値の型を使用してください。", HlslCompilerSet.Both);
        }

        if (TypedResources.Contains(element) || StructuredResources.Contains(element))
        {
            // DXC は、型引数を省略したテクスチャとバッファを受け付ける。
            return ($"{resource} の要素に {element} は使用できません。要素には数値の型を使用してください。", following == "<" || type.NestedTypeTokens.Length > 0 ? HlslCompilerSet.Both : HlslCompilerSet.Fxc);
        }

        if (!typed || !(following is null or "," or "["))
        {
            return null;
        }

        const string scalarOrVector = "要素に使用できるのはスカラーとベクトルだけです。";

        if (following == "[")
        {
            return ($"{resource} の要素に配列は使用できません。{scalarOrVector}", HlslCompilerSet.Both);
        }

        if (compilation.TypeSystem.TryDescribeNumeric(element, out ShaderNumericShape shape))
        {
            int bytes = shape.Rows * shape.Columns * (Is64Bit(shape.BaseName) ? 8 : 4);

            if (shape.Kind == ShaderNumericKind.Matrix)
            {
                return ($"{resource} の要素に行列 ({element}) は使用できません。{scalarOrVector}行列には StructuredBuffer を使用してください。", bytes > 16 ? HlslCompilerSet.Both : HlslCompilerSet.Dxc);
            }

            return bytes > 16
                ? ($"{resource} の要素に {element} は使用できません。要素の大きさは 16 バイト (32 ビットの値 4 つ) までです。", HlslCompilerSet.Both)
                : null;
        }

        return binder.IsStructType(element) && !binder.IsTemplateStruct(element)
            ? ($"{resource} の要素に構造体 ({element}) は使用できません。{scalarOrVector}構造体には StructuredBuffer を使用してください。", HlslCompilerSet.Dxc)
            : null;
    }

    private static bool Is64Bit(string name) => name is "double" or "float64_t" or "int64_t" or "uint64_t";
}
