using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <content>標準ライブラリの <c>static_assert</c> が誤りにする、ディスクリプターヒープの要素の変換の検査。</content>
internal sealed partial class SlangStaticAssertAnalyzer
{
    /// <summary>1 つの添字から作成できない型の、変数・代入先・仮引数に渡しているヒープの要素を報告する。</summary>
    private static void CheckHeapConversions(ShaderCompilation compilation, AnalyzedProgram program, ExpressionTypeBinder binder, SlangExecutedCode executed, Action<ShaderSyntaxToken?, string> report)
    {
        if (compilation.Environment is not SlangEnvironment { Target: { } target } environment)
        {
            return;
        }

        bool separate = target is "hlsl" or "dxil" || (target == "spirv" && environment.Capabilities.Contains("spvDescriptorHeapEXT"));
        bool native = target == "spirv" && environment.Capabilities.Contains("spvBindlessTextureNV");

        if (!separate && !native)
        {
            return;
        }

        foreach (ElementAccessExpressionSyntax element in program.Tree.Root.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
        {
            if (element.Target is not IdentifierExpressionSyntax { Name: "ResourceDescriptorHeap" or "SamplerDescriptorHeap" } heap
                || binder.ResolveName(heap).Kind == DeclaredNameKind.Local
                || DestinationOf(element) is not { ArrayRanks.IsEmpty: true, IsPointer: false } type
                || SlangCapabilityConflictAnalyzer.IsInTargetSwitch(element)
                || !executed.IsExecuted(element))
            {
                continue;
            }

            // DescriptorHandle<Sampler2D>、Sampler2D.Handle、Texture2D<float>.Handle の順。
            (string name, bool isHandle) = type switch
            {
                { NameToken.Text: "DescriptorHandle", TemplateArguments: { IsDefaultOrEmpty: false } arguments } => (arguments[0].Text, true),
                { NameToken.Text: "Handle", QualifierTokens: [var outer, _] } => (outer.Text, true),
                { NestedTypeTokens: [_, { Text: "Handle" }] } => (type.NameToken.Text, true),
                _ => (type.Name, false),
            };

            if (native && isHandle && NativeHandle().IsMatch(name))
            {
                report(heap.Identifier, $"spvBindlessTextureNV を使用する場合は、'{heap.Name}' の要素を '{name}' のハンドルに変換できません。spvDescriptorHeapEXT も指定して、'{name}' の変数に直接代入してください。");
            }
            else if (separate && CombinedSampler().IsMatch(name))
            {
                report(heap.Identifier, $"'{name}' は、'{heap.Name}' の 1 つの添字から作成できません。テクスチャとサンプラーを別々に取得するか、'{name}.Handle(uint2(テクスチャの添字, サンプラーの添字))' を使用してください。");
            }
        }

        // 要素を直接格納する変数・仮引数の型。ほかの使用の場合は null。
        TypeSyntax? DestinationOf(ElementAccessExpressionSyntax element) => element.Parent switch
        {
            VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } variable when ReferenceEquals(variable.Initializer, element) => declaration.Type,
            AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax written, OperatorToken.Text: "=" } assignment when ReferenceEquals(assignment.Right, element)
                && binder.ResolveName(written) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } }] } => declaration.Type,
            _ => ParameterOf(element),
        };

        TypeSyntax? ParameterOf(ElementAccessExpressionSyntax element)
            => element.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault() is { Target: IdentifierExpressionSyntax called } call
               && call.ArgumentExpressions.ToList().FindIndex(a => ReferenceEquals(a, element)) is var index && index >= 0
               && compilation.GetFunctionDeclarations(called.Name, program) is [{ GenericParameterTokens.IsDefaultOrEmpty: true } function]
               && function.ParameterList.ElementAtOrDefault(index) is { IsArray: false } parameter
                ? parameter.Type
                : null;
    }

    /// <summary>テクスチャとサンプラーを組み合わせた型。</summary>
    [GeneratedRegex("^Sampler(1D|2D|2DMS|3D|Cube)(Array)?(Shadow)?$")]
    private static partial Regex CombinedSampler();

    /// <summary>ハンドルが 64 ビットの値になる型。</summary>
    [GeneratedRegex("^(Sampler(1D|2D|2DMS|3D|Cube)(Array)?(Shadow)?|SamplerState|SamplerComparisonState|(RW|Depth)?Texture(1D|2D|2DMS|3D|Cube)(Array)?|(RW)?Buffer)$")]
    private static partial Regex NativeHandle();
}
