using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の、実行時の条件によって異なるテクスチャやサンプラーを指す変数と式の使用を検査する (SG0603)。</summary>
/// <remarks>HLSL・Metal・CPU・CUDA のコンパイル先では、slangc は誤りにしない。</remarks>
internal sealed class SlangLocalResourceAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.AmbiguousLocalResource];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang || compilation.Environment is SlangEnvironment { Target: "hlsl" or "dxil" or "metal" or "cpp" or "cuda" or "ptx" })
        {
            return;
        }

        HashSet<Location> reported = [];

        void Report(ShaderSyntaxToken at, string message)
        {
            if (compilation.IsReportable(at) && at.GetLocation() is { } location && reported.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.AmbiguousLocalResource, location, message));
            }
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;

            // 指すリソースを選べる、名前が 1 つの宣言に決まるグローバル変数。
            HashSet<string> opaque = [.. root.Declarations.OfType<VariableDeclarationSyntax>().Where(d => IsOpaque(d.Type)).SelectMany(d => d.Variables).Select(v => v.Name)
                .GroupBy(n => n, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Key)];

            CheckEmptyOptionals(compilation, program, Report);
            CheckSelectedStructures(compilation, program, Report);

            if (opaque.Count < 2)
            {
                continue;
            }

            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(root.Declarations).Where(f => f.IsDefinition)];
            HlslResourceFlow? flow = null;

            foreach (FunctionDeclarationSyntax entry in StageRestrictedFeatureAnalyzer.Entries(program, functions).Select(e => e.Function).Distinct())
            {
                foreach (HlslResourceFlow.Finding finding in (flow ??= new(compilation, program, HlslCompilerSet.Fxc)).Analyze(entry))
                {
                    if (finding.Kind != HlslResourceFlow.FindingKind.Ambiguous
                        || !finding.Resources.All(r => opaque.Contains(r.Split('.', '[')[0])))
                    {
                        continue;
                    }

                    ShaderSyntaxNode at = Origin(finding.Access, functions) ?? finding.Node;

                    if (compilation.IsReportable(at) && at.GetLocation() is { } location && reported.Add(location))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.AmbiguousLocalResource, location,
                            $"実行時の条件によって {string.Join("・", finding.Resources.Select(r => $"'{r}'"))} のどれかを指すため、使用できません。リソースを選ぶのではなく、使用した結果を選んでください。"));
                    }
                }
            }
        }
    }

    /// <summary>リソースを含む構造体を、条件で選ぶ式。</summary>
    private static void CheckSelectedStructures(ShaderCompilation compilation, AnalyzedProgram program, Action<ShaderSyntaxToken, string> report)
    {
        SlangTypeContents types = new(program);
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        SlangExecutedCode? executed = null;

        foreach (ConditionalExpressionSyntax selection in program.Tree.Root.DescendantNodesAndSelf().OfType<ConditionalExpressionSyntax>())
        {
            if (selection.WhenTrue is IdentifierExpressionSyntax left && selection.WhenFalse is IdentifierExpressionSyntax right && left.Name != right.Name
                && binder.GetEvaluatorFor(selection).Evaluate(left) is { } type
                && types.Find(type) is { Keyword.Text: "struct", GenericParameterTokens.IsDefaultOrEmpty: true } structure
                && structure.Fields.Any(f => IsOpaque(f.Type))
                && InitialValue(left) is { } first && InitialValue(right) is { } second && first != second
                && (executed ??= new(compilation, program)).IsExecuted(selection)
                && selection.FirstToken is { } at)
            {
                report(at, $"リソースを含む構造体 '{type}' の値を、実行時の条件で選べません。リソースを選ぶのではなく、使用した結果を選んでください。");
            }
        }

        string? InitialValue(IdentifierExpressionSyntax name)
            => binder.ResolveName(name).Candidates is [{ Declarator: VariableDeclaratorSyntax { Initializer: { } initial } }] ? string.Concat(initial.DescendantTokens().Select(t => t.Text)) : null;
    }

    /// <summary>ジェネリックな構造体のメンバーが常に <c>none</c> を返す場合の、リソースの <c>Optional</c> の値の使用。</summary>
    /// <remarks>宣言の型だけで決まるものは <see cref="SlangDeclarationAnalyzer"/> が検査する。</remarks>
    private static void CheckEmptyOptionals(ShaderCompilation compilation, AnalyzedProgram program, Action<ShaderSyntaxToken, string> report)
    {
        CompilationUnitSyntax root = program.Tree.Root;
        SlangTypeContents types = new(program);
        SlangExecutedCode? executed = null;

        foreach (MemberAccessExpressionSyntax value in root.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Where(m => m.Name == "value"))
        {
            // 引数のない添字 (x[]) は、解析を省略した式になる。
            (string? receiver, string? member) = value.Target switch
            {
                InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax name } method } => (name.Name, method.Name),
                ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax name } => (name.Name, null),
                IncompleteExpressionSyntax { Tokens: [{ Kind: ShaderSyntaxKind.IdentifierToken } name, { Kind: ShaderSyntaxKind.OpenBracketToken }, _] } => (name.Text, null),
                _ => ((string?)null, (string?)null),
            };

            if (receiver is null
                || root.DescendantNodesAndSelf().Where(n => (n is VariableDeclaratorSyntax { Parent: not VariableDeclarationSyntax { Parent: StructDeclarationSyntax } } variable && variable.Name == receiver) || (n is ParameterSyntax parameter && parameter.Name == receiver)).ToArray()
                    is not [VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax, Type: { } type } }]
                || type.TemplateArguments is not [{ Kind: ShaderSyntaxKind.IdentifierToken } resource]
                || types.Find(type.NameToken.Text) is not { GenericParameterTokens: [_, var typeParameter, _] } structure
                || !types.Contains([resource], n => IsOpaqueName(n)))
            {
                continue;
            }

            // __subscript の accessor は、同じ戻り値の関数として構文木に含まれる。
            FunctionDeclarationSyntax[] members = [.. structure.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
                .Where(f => f.Body is not null && (member is null ? f.Name.StartsWith("__subscript", StringComparison.Ordinal) : f.Name == member))];

            if (members is [{ ReturnType: { NameToken.Text: "Optional", TemplateArguments: [var wrapped] } } only] && wrapped.Text == typeParameter.Text
                && only.Body!.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().ToArray() is [{ Expression: IdentifierExpressionSyntax { Name: "none", Identifier: var none } }]
                && (executed ??= new(compilation, program)).IsExecuted(value))
            {
                report(none, $"'{structure.Name}<{resource.Text}>' では、リソースを含む {resource.Text} の none の値を使用できません。");
            }
        }
    }

    /// <summary>slangc が誤りを報告する位置。局所変数の宣言か、リソースを選ぶ式か、リソースを返す関数の呼び出し。</summary>
    private static ShaderSyntaxNode? Origin(ShaderSyntaxNode access, ImmutableArray<FunctionDeclarationSyntax> functions)
    {
        foreach (ExpressionSyntax value in access.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            ShaderSyntaxNode? variable = value is IdentifierExpressionSyntax identifier && HlslConstantEvaluator.FunctionOf(value) is { } function
                ? function.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Name == identifier.Name)
                : null;

            if (Selected((variable as VariableDeclaratorSyntax)?.Initializer ?? value, functions) is { } selected)
            {
                return selected;
            }

            // 使用する側のオブジェクト (RayQuery) は、選んだリソースではない。
            if (variable is not null and not { Parent: VariableDeclarationSyntax { Type.NameToken.Text: "RayQuery" } })
            {
                return variable;
            }
        }

        return null;
    }

    private static ExpressionSyntax? Selected(ExpressionSyntax value, ImmutableArray<FunctionDeclarationSyntax> functions)
    {
        if (value is ConditionalExpressionSyntax)
        {
            return value;
        }

        if (value is not InvocationExpressionSyntax call || SlangExecutedCode.CalleeName(call) is not { } name || functions.Where(f => f.Name == name).ToArray() is not [var callee])
        {
            return null;
        }

        // 仮引数から選ぶ場合は、関数の中の式に報告される。
        return callee.DescendantNodesAndSelf().OfType<ConditionalExpressionSyntax>()
            .FirstOrDefault(c => c.WhenTrue is IdentifierExpressionSyntax selected && callee.ParameterList.Any(p => p.Name == selected.Name)) ?? value;
    }

    private static bool IsOpaque(TypeSyntax type)
        => type is { IsPointer: false, NestedTypeTokens.IsEmpty: true }
           && IsOpaqueName(type.NameToken.Text);

    private static bool IsOpaqueName(string name)
        => name is "SamplerState" or "SamplerComparisonState" or "Buffer" or "RWBuffer" or "RaytracingAccelerationStructure" or "SubpassInput" or "SubpassInputMS"
               or "Texture1D" or "Texture2D" or "Texture3D" or "TextureCube" or "Texture1DArray" or "Texture2DArray" or "TextureCubeArray" or "Texture2DMS" or "Texture2DMSArray"
               or "RWTexture1D" or "RWTexture2D" or "RWTexture3D" or "RWTexture1DArray" or "RWTexture2DArray" or "Sampler1D" or "Sampler2D" or "Sampler3D" or "SamplerCube";
}
