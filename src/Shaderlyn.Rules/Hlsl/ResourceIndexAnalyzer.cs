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

/// <summary>添字の値の形が、添字を付ける対象と一致しない式を報告する (HL0372)。</summary>
/// <remarks>表は、DXC 1.10 と FXC 10.1 で資源の型と添字の形の組をすべて確認したもの。型を特定できない場合は報告しない。</remarks>
internal sealed class ResourceIndexAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>資源の型と、添字に必要な成分の数。0 は添字を使用できない型。</summary>
    private static readonly FrozenDictionary<string, int> IndexComponents = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["Texture1D"] = 1,
        ["Texture1DArray"] = 2,
        ["Texture2D"] = 2,
        ["Texture2DArray"] = 3,
        ["Texture3D"] = 3,
        ["Texture2DMS"] = 2,
        ["Texture2DMSArray"] = 3,
        ["TextureCube"] = 0,
        ["TextureCubeArray"] = 0,
        ["RWTexture1D"] = 1,
        ["RWTexture1DArray"] = 2,
        ["RWTexture2D"] = 2,
        ["RWTexture2DArray"] = 3,
        ["RWTexture3D"] = 3,
        ["Buffer"] = 1,
        ["RWBuffer"] = 1,
        ["StructuredBuffer"] = 1,
        ["RWStructuredBuffer"] = 1,
        ["ByteAddressBuffer"] = 0,
        ["RWByteAddressBuffer"] = 0,
        ["AppendStructuredBuffer"] = 0,
        ["ConsumeStructuredBuffer"] = 0,
        ["SamplerState"] = 0,
        ["SamplerComparisonState"] = 0,
        ["RasterizerOrderedTexture1D"] = 1,
        ["RasterizerOrderedTexture2D"] = 2,
        ["RasterizerOrderedTexture2DArray"] = 3,
        ["RasterizerOrderedTexture3D"] = 3,
        ["RasterizerOrderedBuffer"] = 1,
        ["RasterizerOrderedStructuredBuffer"] = 1,
        ["RasterizerOrderedByteAddressBuffer"] = 0,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> MipTypes =
        new[] { "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray", "Texture3D" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> SampleTypes = new[] { "Texture2DMS", "Texture2DMSArray" }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidIndex];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        Dictionary<AnalyzedProgram, HlslAggregateTypes> typesOf = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not (ElementAccessExpressionSyntax or MemberAccessExpressionSyntax { Name: "mips" or "sample" })
                || program.Tree.Language is not HlslLanguageOptions language
                || node is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } && ReferenceEquals(call.Target, node)
                || !compilation.IsReportable(node))
            {
                continue;
            }

            if (!typesOf.TryGetValue(program, out HlslAggregateTypes? types))
            {
                typesOf.Add(program, types = new HlslAggregateTypes(compilation, program));
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            if (Find(compilation, types, node) is not { } found
                || (found.Rejecting & compilers) == HlslCompilerSet.None
                || found.Place.GetLocation() is not { } location
                || reported.Contains(location))
            {
                continue;
            }

            string message = found.Message + found.Rejecting.Suffix(compilers);

            if (conditions.GetCopyCondition(node) is not null)
            {
                reported.AddConditional(
                    program, node, SymbolCondition.Always, HlslRuleDescriptors.InvalidIndex, location, message, when => [ConditionalReports.Describe(when) + message]);
                continue;
            }

            reported.Add(location);
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidIndex, location, message));
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private static (ShaderSyntaxNode Place, string Message, HlslCompilerSet Rejecting)? Find(
        ShaderCompilation compilation, HlslAggregateTypes types, ShaderSyntaxNode node)
    {
        if (node is MemberAccessExpressionSyntax member)
        {
            if (types.TypeOf(member.Target) is { IsArray: false } texture && HasView(texture.Name, member.Name))
            {
                return FindIncompleteView(member) is { } value
                    ? (value, $".{member.Name} は、{texture} の .{member.Name}[…][位置] のように、2 つの添字を付けて使用してください。", HlslCompilerSet.Both)
                    : null;
            }

            return types.TypeOf(member.Target) is { IsArray: false } owner && IndexComponents.ContainsKey(owner.Name)
                ? (member, $"{owner} に .{member.Name} は存在しません。{(member.Name == "mips" ? "ミップマップを持つ、読み取り専用のテクスチャ" : "Texture2DMS と Texture2DMSArray")}だけで使用できます。", HlslCompilerSet.Both)
                : null;
        }

        ElementAccessExpressionSyntax element = (ElementAccessExpressionSyntax)node;

        // tex.mips[level] と tex.sample[index]。
        if (element.Target is MemberAccessExpressionSyntax { Name: "mips" or "sample" } view && IsView(types, view))
        {
            return CheckIndex(compilation, types, element.Index, 1, vectorAccepted: true, $".{view.Name}");
        }

        // tex.mips[level][position]。
        if (element.Target is ElementAccessExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "mips" or "sample" } inner } && IsView(types, inner))
        {
            HlslValueType texture = types.TypeOf(inner.Target)!.Value;
            return CheckIndex(compilation, types, element.Index, IndexComponents[texture.Name], vectorAccepted: true, $"{texture} の .{inner.Name}[…]");
        }

        if (types.TypeOf(element.Target) is not { } target)
        {
            return null;
        }

        if (target.IsArray)
        {
            return CheckIndex(compilation, types, element.Index, 1, vectorAccepted: false, "配列");
        }

        if (IndexComponents.TryGetValue(target.Name, out int components))
        {
            return components == 0
                ? (element.Target, $"{target} の値に [ ] は使用できません。{Alternative(target.Name)}", HlslCompilerSet.Both)
                : CheckIndex(compilation, types, element.Index, components, vectorAccepted: true, target.ToString());
        }

        return compilation.TypeSystem.TryDescribeNumeric(target.Name, out ShaderNumericShape shape) && shape.Kind != ShaderNumericKind.Scalar
            ? CheckIndex(compilation, types, element.Index, 1, vectorAccepted: true, target.ToString())
            : null;
    }

    /// <summary>テクスチャの型が、<c>.mips</c> か <c>.sample</c> を持つか。</summary>
    internal static bool HasView(string type, string name) => (name == "mips" ? MipTypes : SampleTypes).Contains(type);

    private static bool IsView(HlslAggregateTypes types, MemberAccessExpressionSyntax view)
        => types.TypeOf(view.Target) is { IsArray: false } owner && HasView(owner.Name, view.Name);

    /// <summary>2 つの添字を付けずに、値として使用した <c>.mips</c>・<c>.sample</c> を返す。</summary>
    /// <remarks>値を使用しない文 (<c>t.mips;</c>) は、どちらのコンパイラも受け付ける。</remarks>
    private static ExpressionSyntax? FindIncompleteView(MemberAccessExpressionSyntax view)
    {
        ExpressionSyntax outer = StripOutward(view);

        if (outer.Parent is not ElementAccessExpressionSyntax slice || !ReferenceEquals(slice.Target, outer))
        {
            return outer.Parent is ExpressionStatementSyntax ? null : view;
        }

        outer = StripOutward(slice);
        return outer.Parent is ElementAccessExpressionSyntax element && ReferenceEquals(element.Target, outer) ? null : view;
    }

    private static ExpressionSyntax StripOutward(ExpressionSyntax expression)
    {
        while (expression.Parent is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized;
        }

        return expression;
    }

    /// <summary>添字の値の成分の数を検査する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="types">値の型を求める仕組み。</param>
    /// <param name="index">添字の値。</param>
    /// <param name="required">必要な成分の数。</param>
    /// <param name="vectorAccepted">1 成分のベクトルと行列を、DXC がスカラーの代わりに受け付けるか。</param>
    /// <param name="subject">添字を付ける対象。</param>
    private static (ShaderSyntaxNode Place, string Message, HlslCompilerSet Rejecting)? CheckIndex(
        ShaderCompilation compilation, HlslAggregateTypes types, ExpressionSyntax index, int required, bool vectorAccepted, string subject)
    {
        if (types.TypeOf(index) is not { } type)
        {
            return null;
        }

        string expected = required == 1 ? "スカラー" : $"{required} 成分のベクトル";

        if (type.IsArray || !compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape))
        {
            return types.IsAggregate(type) || IndexComponents.ContainsKey(type.Name)
                ? (index, $"{subject}の添字に {type} の値は使用できません。{expected}を指定してください。", HlslCompilerSet.Both)
                : null;
        }

        int written = shape.Rows * shape.Columns;

        if (written != required)
        {
            return (index, $"{subject}の添字は{expected}にしてください ({type} を指定しています)。", HlslCompilerSet.Both);
        }

        ShaderNumericKind expectedKind = required == 1 ? ShaderNumericKind.Scalar : ShaderNumericKind.Vector;
        return shape.Kind == expectedKind
            ? null
            : (index, $"{subject}の添字は{expected}にしてください ({type} を指定しています)。", vectorAccepted ? HlslCompilerSet.Fxc : HlslCompilerSet.Both);
    }

    private static string Alternative(string type) => type switch
    {
        "TextureCube" or "TextureCubeArray" => "Sample などのメソッドを使用してください。",
        "ByteAddressBuffer" or "RWByteAddressBuffer" or "RasterizerOrderedByteAddressBuffer" => "Load を使用してください。",
        "AppendStructuredBuffer" => "Append を使用してください。",
        "ConsumeStructuredBuffer" => "Consume を使用してください。",
        _ => "サンプラーはテクスチャのメソッドに渡してください。",
    };
}
