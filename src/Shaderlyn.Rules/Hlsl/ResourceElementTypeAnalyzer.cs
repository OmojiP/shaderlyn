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
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>テクスチャ・バッファ・<c>ConstantBuffer</c> の、使用できない要素の型 (<c>Buffer&lt;MyStruct&gt;</c>・<c>ConstantBuffer&lt;float4&gt;</c> など) を報告する (HL0403)。</summary>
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

    /// <summary>ノードシェーダーのレコードを要素にする型。</summary>
    private static readonly FrozenSet<string> NodeRecords = DxcRequiresArguments.Where(t => t.Contains("Record", StringComparison.Ordinal) || t.StartsWith("NodeOutput", StringComparison.Ordinal))
        .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>テンプレートの引数を当てはめた要素の型を、DXC が受け付けない場合、その内容を返す。</summary>
    internal static string? DescribeElement(string resource, bool isArray, bool isObject, bool isStructure, (int Rows, int Columns)? shape, bool is64Bit, string element)
    {
        bool typed = TypedResources.Contains(resource);

        if (NodeRecords.Contains(resource))
        {
            return isArray || isObject || shape is not null ? $"{resource} のレコードに {element} は使用できません。値をフィールドに持つ構造体を使用してください" : null;
        }

        if (isObject && (typed || StructuredResources.Contains(resource)))
        {
            return $"{resource} の要素に {element} は使用できません。要素には数値の型を使用してください";
        }

        return !typed ? null
            : isArray || isStructure || shape is ( > 1, _) ? $"{resource} の要素に {element} は使用できません。要素に使用できるのはスカラーとベクトルだけです"
            : shape is { } size && size.Columns * (is64Bit ? 8 : 4) > 16 ? $"{resource} の要素に {element} は使用できません。要素の大きさは 16 バイト (32 ビットの値 4 つ) までです"
            : null;
    }

    /// <summary><c>vk</c> 名前空間の、サンプラーと組み合わせたテクスチャの型の名前か。</summary>
    internal static bool IsSampledTexture(string type)
        => type.StartsWith("SampledTexture", StringComparison.Ordinal) && type["SampledTexture".Length..] is "1D" or "1DArray" or "2D" or "2DArray" or "2DMS" or "2DMSArray" or "3D" or "CUBE" or "CUBEArray";

    /// <summary>ノードシェーダーのレコードを要素にする型の名前か。</summary>
    internal static bool IsNodeRecord(string type) => NodeRecords.Contains(type);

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
            if (node is not TypeSyntax type
                || !(type.QualifierTokens.IsDefaultOrEmpty || (type.QualifierTokens is [{ Text: "vk" }, _] && IsSampledTexture(type.NameToken.Text)))
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(node)
                || (Describe(compilation, compilation.GetExpressionTypeBinder(program), type) ?? DescribeAlias(compilation, program, conditions, type) ?? DescribeContained(compilation, program, conditions, type) ?? DescribeBoolean(compilation, program, type)) is not { } problem)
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
        bool typed = TypedResources.Contains(resource) || !type.QualifierTokens.IsDefaultOrEmpty;

        if (type.TemplateArguments.IsDefaultOrEmpty)
        {
            bool dxcOnly = DxcRequiresArguments.Contains(resource);
            return (dxcOnly || RequiresArguments.Contains(resource)) && type.AliasOf is null && !binder.IsStructType(resource)
                ? ($"{resource} の型引数を省略できません。{resource}<…> の形で型を指定してください。", dxcOnly ? HlslCompilerSet.Dxc : HlslCompilerSet.Both)
                : null;
        }

        if (resource is "ConstantBuffer" or "TextureBuffer")
        {
            return DescribeBlock(compilation, type);
        }

        if (!typed && !StructuredResources.Contains(resource))
        {
            return null;
        }

        string element = type.TemplateArguments[0].Text;
        string? following = type.TemplateArguments.Length > 1 ? type.TemplateArguments[1].Text : null;

        if (PlainObjects.Contains(element) || element == "string")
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
                return ($"{resource} の要素に行列 ({element}) は使用できません。{scalarOrVector}行列には StructuredBuffer を使用してください。", bytes > 16 ? HlslCompilerSet.Both : AcceptsSmallAggregates() ? HlslCompilerSet.None : HlslCompilerSet.Dxc);
            }

            return bytes > 16
                ? ($"{resource} の要素に {element} は使用できません。要素の大きさは 16 バイト (32 ビットの値 4 つ) までです。", HlslCompilerSet.Both)
                : null;
        }

        return binder.IsStructType(element) && !binder.IsTemplateStruct(element)
            ? ($"{resource} の要素に構造体 ({element}) は使用できません。{scalarOrVector}構造体には StructuredBuffer を使用してください。", RejectingStructure(compilation, binder, element, AcceptsSmallAggregates()))
            : null;

        bool AcceptsSmallAggregates()
            => resource is "Buffer" or "RWBuffer" && compilation.Environment is IHlslEnvironment { SupportsStructuresInTypedBuffers: true };
    }

    /// <summary>環境の DXC が読み書きできない、<c>bool</c> を要素にするグローバル変数を関数が使用している場合、その内容を返す。</summary>
    private static (string Message, HlslCompilerSet Rejecting)? DescribeBoolean(ShaderCompilation compilation, AnalyzedProgram program, TypeSyntax type)
    {
        if (compilation.Environment is not IHlslEnvironment { SupportsBooleanResources: false }
            || !TypedResources.Contains(type.NameToken.Text)
            || (compilation.EmitsSpirv() && type.NameToken.Text.StartsWith("Texture", StringComparison.Ordinal))
            || type.TemplateArguments is not [{ } element, ..]
            || !(compilation.TypeSystem.TryDescribeNumeric(element.Text, out ShaderNumericShape shape) && shape.BaseName == "bool")
            || type.Parent is not VariableDeclarationSyntax { Parent: CompilationUnitSyntax } declaration
            || compilation.GetReachableFunctions(program) is not { } reachable)
        {
            return null;
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        return reachable.SelectMany(f => f.DescendantNodesAndSelf()).OfType<IdentifierExpressionSyntax>()
            .Any(i => declaration.Variables.Any(v => v.Name == i.Name && binder.ResolveName(i).Candidates is [{ Declarator: { } declarator }] && declarator == v))
                ? ($"{type.NameToken.Text} の要素に {element.Text} は使用できません。uint を使用してください。", HlslCompilerSet.Dxc)
                : null;
    }

    /// <summary>構造体を要素として受け付けないコンパイラ。フィールドを特定できない場合は、受け付けることのあるコンパイラを除く。</summary>
    /// <remarks>
    /// FXC と 1.8 以前の DXC は、同じ型の 1 つから 4 つの値を持つ構造体を受け付ける。FXC は 64 ビットの値を 2 つと数える。1.8 以前の DXC は基底のフィールドを数えない。
    /// </remarks>
    private static HlslCompilerSet RejectingStructure(ShaderCompilation compilation, ExpressionTypeBinder binder, string element, bool acceptsInDxc)
    {
        HlslCompilerSet dxc = acceptsInDxc ? HlslCompilerSet.None : HlslCompilerSet.Dxc;

        if (binder.Program.Structs.Where(s => s.Name == element).ToArray() is not [{ } structure])
        {
            return dxc;
        }

        if (structure.Fields.Any(f => !f.HasModifier("static") && IsContainedObject(f.Type.Name)))
        {
            return HlslCompilerSet.Both;
        }

        if (new HlslAggregateTypes(compilation, binder.Program).ComponentsOf(structure) is not { } parts)
        {
            return dxc;
        }

        bool mixed = parts.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != 1;

        if (mixed || parts.Sum(p => p.Count * (Is64Bit(p.Name) ? 2 : 1)) > 4)
        {
            return structure.BaseType is null && (mixed || parts.Sum(p => p.Count) > 4) ? HlslCompilerSet.Both : HlslCompilerSet.Fxc | dxc;
        }

        return dxc;
    }

    /// <summary><c>ConstantBuffer</c> と <c>TextureBuffer</c> の要素が構造体でない場合、その内容を返す。</summary>
    private static (string Message, HlslCompilerSet Rejecting)? DescribeBlock(ShaderCompilation compilation, TypeSyntax type)
    {
        string resource = type.NameToken.Text;
        string element = type.TemplateArguments[0].Text;
        string advice = "要素に使用できるのは構造体だけです。値をフィールドに持つ構造体を宣言して使用してください。";

        if (type.TemplateArguments.Any(t => t.Kind == ShaderSyntaxKind.OpenBracketToken))
        {
            return ($"{resource} の要素に配列は使用できません。{resource}<{element}> の配列を宣言してください。", HlslCompilerSet.Both);
        }

        return element is "vector" or "matrix" || compilation.TypeSystem.TryDescribeNumeric(element, out _)
                ? ($"{resource} の要素に {element} は使用できません。{advice}", HlslCompilerSet.Both)
            : IsContainedObject(element)
                ? ($"{resource} の要素に {element} は使用できません。{advice}", HlslCompilerSet.Fxc)
                : null;
    }

    /// <summary>要素の型が、使用できない型の <c>typedef</c> の別名か、列挙型の場合に、その内容を返す。</summary>
    private static (string Message, HlslCompilerSet Rejecting)? DescribeAlias(ShaderCompilation compilation, AnalyzedProgram program, ConditionMap conditions, TypeSyntax type)
    {
        string resource = type.NameToken.Text;
        bool isBlock = resource is "ConstantBuffer" or "TextureBuffer";

        if (type.TemplateArguments is not [{ Kind: ShaderSyntaxKind.IdentifierToken } element] || (!isBlock && !TypedResources.Contains(resource)))
        {
            return null;
        }

        if (isBlock && program.Tree.Root.Declarations.OfType<EnumDeclarationSyntax>().Any(e => e.NameToken?.Text == element.Text))
        {
            return ($"{resource} の要素に列挙型 ({element.Text}) は使用できません。要素に使用できるのは構造体だけです。", HlslCompilerSet.Dxc);
        }

        string name = element.Text;

        for (int depth = 0; depth < 8; depth++)
        {
            if (program.Tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Where(t => IsAlias(t, name)).ToArray() is not [{ } typedef]
                || !conditions.GetCondition(typedef).IsAlways)
            {
                break;
            }

            if (typedef.Tokens[^1].Kind == ShaderSyntaxKind.CloseBracketToken)
            {
                return ($"{resource} の要素に配列 ({element.Text}) は使用できません。{(isBlock ? "要素に使用できるのは構造体だけです。" : "要素に使用できるのはスカラーとベクトルだけです。")}", HlslCompilerSet.Both);
            }

            // const を付けた別名は、DXC が受け付ける。
            if (typedef.Tokens is not [{ Kind: ShaderSyntaxKind.IdentifierToken } aliased, _])
            {
                return null;
            }

            name = aliased.Text;
        }

        // typedef struct S { … } T; の別名。
        if (program.Tree.Root.TypeAliases.TryGetValue(name, out string? body)
            && program.Structs.Where(s => s.Name == body).ToArray() is [{ } defined] && IsTypedef(defined) && conditions.GetCondition(defined).IsAlways)
        {
            name = body;
        }

        // typedef struct { … } T; と class は、宣言した名前のまま構造体として扱われる。
        if (isBlock && name == element.Text
            && program.Structs.Where(s => s.Name == name).ToArray() is [{ } structure]
            && conditions.GetCondition(structure).IsAlways
            && (IsTypedef(structure) || structure.Keyword.Text == "class"))
        {
            return ($"FXC は、{resource} の要素に{(IsTypedef(structure) ? "、typedef で名前を付けた構造体" : " class")} ({name}) を使用できません。struct {name} {{ … }}; の形で宣言してください。", HlslCompilerSet.Fxc);
        }

        if (name == element.Text || program.Structs.All(s => s.Name != name))
        {
            return isBlock && name != element.Text && compilation.TypeSystem.TryDescribeNumeric(name, out _)
                ? ($"{resource} の要素に {element.Text} ({name}) は使用できません。要素に使用できるのは構造体だけです。", HlslCompilerSet.Both)
                : null;
        }

        return isBlock
            ? ($"FXC は、{resource} の要素に typedef の別名 ({element.Text}) を使用できません。構造体の名前 ({name}) を指定してください。", HlslCompilerSet.Fxc)
            : ($"{resource} の要素に構造体 ({element.Text}) は使用できません。要素に使用できるのはスカラーとベクトルだけです。構造体には StructuredBuffer を使用してください。", HlslCompilerSet.Dxc);

        static bool IsTypedef(StructDeclarationSyntax structure) => structure.Modifiers.Any(m => m.Text == "typedef");

        static bool IsAlias(TypedefDeclarationSyntax typedef, string name)
        {
            int end = typedef.Tokens.Length;

            while (end > 1 && typedef.Tokens[end - 1].Kind == ShaderSyntaxKind.CloseBracketToken)
            {
                while (end > 1 && typedef.Tokens[--end].Kind != ShaderSyntaxKind.OpenBracketToken)
                {
                }
            }

            return end > 1 && typedef.Tokens[end - 1].Text == name;
        }
    }

    /// <summary>要素の構造体がリソースを含むために使用できない場合、その内容を返す。</summary>
    /// <remarks>構成によって存在するフィールドは、型を使用する位置と条件が同じ場合だけ対象にする。</remarks>
    private static (string Message, HlslCompilerSet Rejecting)? DescribeContained(ShaderCompilation compilation, AnalyzedProgram program, ConditionMap conditions, TypeSyntax type)
    {
        string resource = type.NameToken.Text;

        if (type.Parent is VariableDeclarationSyntax declaration
            && declaration.HasModifier("groupshared")
            && FindResource(resource, throughBase: true) is { } shared)
        {
            return ($"groupshared の変数に {Contained(resource, shared)}", HlslCompilerSet.Fxc);
        }

        if (NodeRecords.Contains(resource)
            && type.TemplateArguments is [{ } outer, { } next, ..]
            && (next.Kind == ShaderSyntaxKind.OpenBracketToken || (next.Kind == ShaderSyntaxKind.LessThanToken && (IsContainedObject(outer.Text) || NodeRecords.Contains(outer.Text)))))
        {
            return ($"{resource} のレコードに{(next.Kind == ShaderSyntaxKind.OpenBracketToken ? "配列" : $" {outer.Text} ")}は使用できません。値をフィールドに持つ構造体を宣言して使用してください。", HlslCompilerSet.Dxc);
        }

        if (NodeRecords.Contains(resource) && IsNotRecord(compilation, program, conditions, type.TemplateArguments) is { } value)
        {
            return ($"{resource} のレコードに {value} は使用できません。値をフィールドに持つ構造体を宣言して使用してください。", HlslCompilerSet.Dxc);
        }

        if (type.TemplateArguments is not [{ } element])
        {
            return null;
        }

        string name = ResolveAlias(program, conditions, element.Text);

        if ((StructuredResources.Contains(resource) || TypedResources.Contains(resource) || resource is "ConstantBuffer" or "TextureBuffer")
            && IsEmpty(compilation, program, conditions, type, name, 0))
        {
            return ($"{resource} の要素に、フィールドの存在しない構造体 ({element.Text}) は使用できません。フィールドを 1 つ以上持つ構造体を使用してください。", HlslCompilerSet.Fxc);
        }

        if (StructuredResources.Contains(resource) || TypedResources.Contains(resource))
        {
            // DXC は、基底の構造体に含まれるリソースを誤りにしない。
            return FindResource(name, throughBase: false) is { } own
                ? ($"{resource} の要素に {Contained(element.Text, own)}", HlslCompilerSet.Both)
                : FindResource(name, throughBase: true) is { } inherited
                    ? ($"{resource} の要素に {Contained(element.Text, inherited)}", HlslCompilerSet.Fxc)
                    : null;
        }

        if (NodeRecords.Contains(resource) && FindResource(name, throughBase: true) is { } record)
        {
            return ($"{resource} のレコードに {Contained(element.Text, record)}", HlslCompilerSet.Dxc);
        }

        if (NodeRecords.Contains(resource) && HlslTemplates.For(compilation, program)?.FieldsOf(type, ofElement: true) is { } fields
            && fields.FirstOrDefault(f => f.Type.Declaration is null && IsContainedObject(f.Type.Name)) is { Variable: { } inner } nested)
        {
            return ($"{resource} のレコードに {Contained(element.Text, (nested.Type.Name, inner.Name))}", HlslCompilerSet.Dxc);
        }

        if (NodeRecords.Contains(resource) && DescribeRecord(compilation, program, conditions, type, name) is { } invalid)
        {
            return ($"{resource} のレコードに {element.Text} は使用できません。{invalid}", HlslCompilerSet.Dxc);
        }

        return resource is "ConstantBuffer" or "TextureBuffer" && !compilation.EmitsSpirv()
            && type.Parent is VariableDeclarationSyntax { Parent: CompilationUnitSyntax } variable
            && variable.Variables.Any(v => v.IsArray && HasSeveralElements(v))
            && FindResource(name, throughBase: false) is { } viewed
                ? ($"{resource} の配列の要素に {Contained(element.Text, viewed)}", HlslCompilerSet.Dxc)
                : null;

        // DXC は、長さが 1 の配列を受け付ける。
        bool HasSeveralElements(VariableDeclaratorSyntax v)
            => v.AllArrayRanks is [_, { Kind: ShaderSyntaxKind.CloseBracketToken }, ..]
                || new HlslAggregateTypes(compilation, program).Declared(resource, v.AllArrayRanks).Dimensions.Any(d => d > 1);

        static string Contained(string name, (string Type, string? Field) found)
            => found.Field is null ? $"{name} は使用できません。" : $"{name} は使用できません。フィールド '{found.Field}' がリソース ({found.Type}) です。";

        (string Type, string? Field)? FindResource(string structure, bool throughBase)
            => ResourceElementTypeAnalyzer.FindResource(compilation, program, type, structure, throughBase);
    }

    /// <summary>ノードシェーダーのレコードに使用できない型の理由。使用できるか、特定できない場合は <see langword="null"/>。</summary>
    private static string? DescribeRecord(ShaderCompilation compilation, AnalyzedProgram program, ConditionMap conditions, TypeSyntax use, string name)
    {
        if (compilation.TypeSystem.TryDescribeNumeric(name, out _))
        {
            return "値をフィールドに持つ構造体を宣言して使用してください。";
        }

        return IsEmpty(compilation, program, conditions, use, name, 0) ? "フィールドを 1 つ以上持つ構造体を使用してください。" : null;
    }

    /// <summary>構造体の <c>typedef</c> の別名を、元の名前に直す。</summary>
    private static string ResolveAlias(AnalyzedProgram program, ConditionMap conditions, string name)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            if (program.Tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Where(t => t.Tokens is [.., { } alias] && alias.Text == name).ToArray() is not [{ Tokens: [{ Kind: ShaderSyntaxKind.IdentifierToken } aliased, _] } typedef]
                || !conditions.GetCondition(typedef).IsAlways)
            {
                break;
            }

            name = aliased.Text;
        }

        return name;
    }

    /// <summary>値を持つフィールドが存在しない構造体か。</summary>
    private static bool IsEmpty(ShaderCompilation compilation, AnalyzedProgram program, ConditionMap conditions, TypeSyntax use, string type, int depth)
        => depth <= 8
            && program.Structs.Where(s => s.Name == type).ToArray() is [{ Parent: not TemplateDeclarationSyntax } structure]
            && (conditions.GetCondition(structure).IsAlways || conditions.GetCondition(structure).Equals(conditions.GetCondition(use)))
            && !structure.Members.OfType<StructDeclarationSyntax>().Any()
            && structure.Fields.All(f => f.HasModifier("static") || (f.Type.TemplateArguments.IsEmpty ? IsEmpty(compilation, program, conditions, use, f.Type.Name, depth + 1) : HlslTemplates.For(compilation, program)?.IsEmptyStructure(f.Type) == true))
            && (structure.BaseTypeName is not { } parent || IsEmpty(compilation, program, conditions, use, parent, depth + 1));

    /// <summary>レコードに指定した型が <c>vector</c>・<c>matrix</c>・列挙型か、数値の型の別名の場合に、その名前を返す。</summary>
    private static string? IsNotRecord(ShaderCompilation compilation, AnalyzedProgram program, ConditionMap conditions, ImmutableArray<ShaderSyntaxToken> arguments)
        => arguments is [{ Text: "vector" or "matrix" } generic, { Kind: ShaderSyntaxKind.LessThanToken }, ..] ? generic.Text
            : arguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } numeric]
              && program.Tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Where(t => t.Tokens is [.., { } alias] && alias.Text == numeric.Text).ToArray() is [{ Tokens: [{ Text: "vector" or "matrix" }, { Kind: ShaderSyntaxKind.LessThanToken }, ..] } generated]
              && conditions.GetCondition(generated).IsAlways
                ? numeric.Text
            : arguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } name]
              && (program.Tree.Root.Declarations.OfType<EnumDeclarationSyntax>().Any(e => e.NameToken?.Text == name.Text)
                  || (program.Tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Where(t => t.Tokens is [.., { } alias] && alias.Text == name.Text).ToArray()
                          is [{ Tokens: [{ } aliased, _] } typedef]
                      && conditions.GetCondition(typedef).IsAlways
                      && compilation.TypeSystem.TryDescribeNumeric(aliased.Text, out _)))
                ? name.Text
                : null;

    /// <summary>型がリソースか、リソースのフィールドを含む構造体かを調べる。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">型を使用する木。</param>
    /// <param name="use">型を使用するノード。このノードと同じ条件のフィールドも対象にする。</param>
    /// <param name="name">型の名前。</param>
    /// <param name="throughBase">基底の構造体のフィールドも対象にするか。</param>
    /// <param name="depth">構造体をたどった深さ。</param>
    /// <returns>リソースの型と、そのフィールド。型そのものがリソースの場合、フィールドは <see langword="null"/>。含まない場合は <see langword="null"/>。</returns>
    internal static (string Type, string? Field)? FindResource(
        ShaderCompilation compilation, AnalyzedProgram program, ShaderSyntaxNode use, string name, bool throughBase = true, int depth = 0)
    {
        if (depth == 0 && IsContainedObject(name))
        {
            return (name, null);
        }

        ConditionMap conditions = compilation.GetConditionMap();

        if (depth > 8 || program.Structs.Where(s => s.Name == name).ToArray() is not [{ Parent: not TemplateDeclarationSyntax } structure])
        {
            return null;
        }

        foreach (VariableDeclarationSyntax field in structure.Fields)
        {
            SymbolCondition condition = conditions.GetCondition(field);

            if (field.HasModifier("static") || !(condition.IsAlways || condition.Equals(conditions.GetCondition(use))))
            {
                continue;
            }

            if (IsContainedObject(field.Type.NameToken.Text))
            {
                return (field.Type.NameToken.Text, field.Variables.First().Name);
            }

            if (FindResource(compilation, program, use, field.Type.Name, throughBase, depth + 1) is { } nested)
            {
                return (nested.Type, $"{field.Variables.First().Name}.{nested.Field}");
            }
        }

        return throughBase && structure.BaseTypeName is { } parent ? FindResource(compilation, program, use, parent, throughBase, depth + 1) : null;
    }

    internal static bool IsContainedObject(string type) => IsResource(type) || type is "ConstantBuffer" or "TextureBuffer" or "RaytracingAccelerationStructure";

    private static bool Is64Bit(string name) => name is "double" or "float64_t" or "int64_t" or "uint64_t";
}
