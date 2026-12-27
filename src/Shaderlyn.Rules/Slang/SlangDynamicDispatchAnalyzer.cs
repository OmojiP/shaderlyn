using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の動的ディスパッチで、値を格納できない型と、インターフェイスの値への参照を検査する (SG0375)。</summary>
internal sealed partial class SlangDynamicDispatchAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.DynamicDispatchForm];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        bool allowsResources = compilation.Environment is SlangEnvironment { AllowsResourcesInBuffers: true };

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;

            CheckStringReinterpretations(compilation, program, Report);

            if (!root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Keyword.Text == "interface"))
            {
                continue;
            }

            SlangTypeContents types = new(program);
            SlangExecutedCode executed = new(compilation, program);

            void Report(ShaderSyntaxToken at, string message)
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.DynamicDispatchForm, location, message));
                }
            }

            CheckParameters(root, types, executed, Report);
            CheckSpecializedCalls(compilation, program, types, executed, Report);
            CheckErasedTypes(compilation, program, types, Report);
            CheckAccessors(program.Tree.PreprocessResult.Tokens, types, Report);
            CheckImplementations(program.Tree.PreprocessResult.Tokens, root, types, executed, allowsResources, Report);
        }
    }

    /// <summary>インターフェイスを含む型の <c>__ref</c>・<c>__constref</c> の仮引数 (E52010)。slangc は、呼び出される関数だけを検査する。</summary>
    private static void CheckParameters(CompilationUnitSyntax root, SlangTypeContents types, SlangExecutedCode executed, Action<ShaderSyntaxToken, string> report)
    {
        FunctionDeclarationSyntax[] functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];

        foreach (FunctionDeclarationSyntax function in functions.Where(f => f.Body is not null && f.GenericParameterTokens.IsDefaultOrEmpty))
        {
            ParameterSyntax[] parameters = [.. function.ParameterList.Where(p => p.ModifierTokens.Any(t => t.Text is "__ref" or "__constref")
                && types.Contains(p.Type.DescendantTokens(), types.IsValueInterface))];

            if (parameters.Length == 0 || functions.Count(f => f.Name == function.Name) != 1
                || !(function.Parent is StructDeclarationSyntax { GenericParameterTokens.IsDefaultOrEmpty: true }
                    ? root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(c => c.Target is MemberAccessExpressionSyntax m && m.Name == function.Name && executed.IsExecuted(c))
                    : executed.IsCalled(function, _ => true)))
            {
                continue;
            }

            foreach (ParameterSyntax parameter in parameters)
            {
                report(parameter.NameToken, $"仮引数 '{parameter.Name}' の型はインターフェイスを含むため、{parameter.ModifierTokens.First(t => t.Text is "__ref" or "__constref").Text} を指定できません。in か inout を使用してください。");
            }
        }
    }

    /// <summary>インターフェイスを含む型のプロパティと <c>__subscript</c> の、<c>ref</c> の accessor (E52012)。</summary>
    private static void CheckAccessors(ImmutableArray<ShaderSyntaxToken> tokens, SlangTypeContents types, Action<ShaderSyntaxToken, string> report)
    {
        for (int i = 0; i + 3 < tokens.Length; i++)
        {
            if (tokens[i].Text is not ("property" or "__subscript"))
            {
                continue;
            }

            int open = i + 1;

            while (open < tokens.Length && tokens[open].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))
            {
                open++;
            }

            if (open >= tokens.Length || tokens[open].Kind != ShaderSyntaxKind.OpenBraceToken)
            {
                continue;
            }

            ShaderSyntaxToken[] header = [.. tokens.Skip(i + 1).Take(open - i - 1)];
            int separator = tokens[i].Text == "property"
                ? Array.FindIndex(header, t => t.Kind == ShaderSyntaxKind.ColonToken)
                : Enumerable.Range(0, header.Length).FirstOrDefault(k => header[k].Text == "->" || (k > 0 && header[k].Text == ">" && header[k - 1].Text == "-"), -1);
            ShaderSyntaxToken[] type = separator >= 0 ? header[(separator + 1)..] : tokens[i].Text == "property" && header.Length > 1 ? header[..^1] : [];

            if (type.Length == 0 || type.Any(t => t.Text == "where") || !types.Contains(type, types.IsValueInterface))
            {
                continue;
            }

            int depth = 0;

            for (int j = open; j + 1 < tokens.Length; j++)
            {
                depth += tokens[j].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                if (depth == 0)
                {
                    break;
                }

                if (depth == 1 && tokens[j].Text == "ref" && tokens[j + 1].Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken)
                {
                    report(tokens[j], "インターフェイスを含む型の値を、ref の accessor で返せません。get と set を使用してください。");
                }
            }
        }
    }

    /// <summary><c>createDynamicObject</c> で作成したオブジェクトのメソッドを呼び出す場合に、格納できないフィールドを持つ <c>export struct</c> (E41014)。</summary>
    private static void CheckImplementations(ImmutableArray<ShaderSyntaxToken> tokens, CompilationUnitSyntax root, SlangTypeContents types, SlangExecutedCode executed,
        bool allowsResources, Action<ShaderSyntaxToken, string> report)
    {
        HashSet<string> dispatched = new(StringComparer.Ordinal);

        foreach (InvocationExpressionSyntax creation in root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (creation.Target is not GenericNameExpressionSyntax { Name: "createDynamicObject" } target
                || target.DescendantTokens().Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).ToArray() is not [_, var name]
                || !types.IsValueInterface(name.Text)
                || !executed.IsExecuted(creation))
            {
                continue;
            }

            IEnumerable<InvocationExpressionSyntax> calls = creation.Parent switch
            {
                MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } access when call.Target == access => [call],
                VariableDeclaratorSyntax variable => CallsOn(variable.Name),
                AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax variable } => CallsOn(variable.Name),
                _ => [],
            };

            if (calls.Any(executed.IsExecuted))
            {
                dispatched.Add(name.Text);
            }

            IEnumerable<InvocationExpressionSyntax> CallsOn(string variable)
                => creation.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault()?.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                    .Where(c => c.Target is MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax receiver } && receiver.Name == variable) ?? [];
        }

        if (dispatched.Count == 0)
        {
            return;
        }

        bool IsUnpackable(string name) => IsNeverPackable(name) || (!allowsResources && IsResource(name))
            || types.Find(name) is { Keyword.Text: "class" }
            || (types.Find(name) is { Keyword.Text: "struct" } type && type.LeadingAttributes.Any(a => a.Name == "__NonCopyableType"));

        // 基底の並びと、その基底のインターフェイスをたどる。
        bool Conforms(StructDeclarationSyntax type, int depth)
            => depth < 8 && type.NameToken is not null
               && tokens.Skip(tokens.IndexOf(type.NameToken)).TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken).SkipWhile(t => t.Kind != ShaderSyntaxKind.ColonToken)
                   .Any(t => dispatched.Contains(t.Text) || (types.Find(t.Text) is { Keyword.Text: "interface" } parent && Conforms(parent, depth + 1)));

        foreach (StructDeclarationSyntax structure in root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
            .Where(s => s is { Keyword.Text: "struct", NameToken: not null, ColonToken: not null } && s.GenericParameterTokens.IsDefaultOrEmpty && s.Modifiers.Any(t => t.Text == "export")))
        {
            if (Conforms(structure, 0)
                && (structure.Fields.Any(f => !f.HasModifier("static") && types.Contains(f.Type.DescendantTokens(), IsUnpackable)) || types.HasField(structure, IsUnsized)))
            {
                report(structure.NameToken!, $"'{structure.Name}' のフィールドには、動的ディスパッチの値として格納できない型があります。");
            }
        }
    }

    /// <summary>フィールドの配列に、大きさを指定していないか。</summary>
    private static bool IsUnsized(VariableDeclarationSyntax field)
        => field.Type.ArrayRanks is [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }, ..]
           || field.Variables.Any(v => v.ArrayRankTokens is [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }, ..]);

    /// <summary>どのコンパイル先でも格納できない組み込みの型か。</summary>
    private static bool IsNeverPackable(string name)
        => name is "ByteAddressBuffer" or "RWByteAddressBuffer" or "ConstantBuffer" or "ParameterBlock" or "String" or "Atomic" or "RayQuery"
            or "SubpassInput" or "SubpassInputMS" or "CoopVec" or "CoopMat" or "PointStream" or "LineStream" or "TriangleStream"
            or "OutputVertices" or "OutputIndices" or "OutputPrimitives";

    /// <summary>CPU・CUDA と Metal 以外のコンパイル先で格納できないリソースの型か。</summary>
    private static bool IsResource(string name)
        => name is "SamplerState" or "SamplerComparisonState" or "StructuredBuffer" or "RWStructuredBuffer" or "AppendStructuredBuffer" or "ConsumeStructuredBuffer"
            or "RaytracingAccelerationStructure" or "Buffer" or "RWBuffer"
            or "Texture1D" or "Texture2D" or "Texture3D" or "TextureCube" or "Texture1DArray" or "Texture2DArray" or "TextureCubeArray" or "Texture2DMS" or "Texture2DMSArray"
            or "RWTexture1D" or "RWTexture2D" or "RWTexture3D" or "RWTexture1DArray" or "RWTexture2DArray"
            or "RasterizerOrderedTexture1D" or "RasterizerOrderedTexture2D" or "RasterizerOrderedTexture3D" or "RasterizerOrderedStructuredBuffer" or "RasterizerOrderedByteAddressBuffer"
            or "Sampler1D" or "Sampler2D" or "Sampler3D" or "SamplerCube" or "Sampler2DArray" or "TextureBuffer" or "FeedbackTexture2D" or "FeedbackTexture2DArray" or "HitObject";
}
