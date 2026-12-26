using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>設定ファイルの <c>slang: target</c> のコンパイル先で使用できない機能に、エントリポイントから到達するかを検査する (SG0380)。</summary>
/// <remarks>
/// どのコンパイル先でもステージで使用できない関数は、コンパイル先を指定していない場合も報告する (SG0365)。
/// slangc は、実行されない分岐の中の使用も誤りにする。<c>__target_switch</c> の中は、分岐ごとにコンパイル先が異なるため検査しない。
/// </remarks>
internal sealed class SlangTargetSupportAnalyzer : SemanticRuleAnalyzer
{
    private const string Khronos = "spirv glsl";
    private const string Graphics = "spirv glsl hlsl";

    /// <summary>一部のコンパイル先だけで使用できる組み込みの関数と型。ステージごとの差は <see cref="SlangStageSupport"/> に記録する。slangc 2026.19 の結果から作成した。</summary>
    private static readonly Dictionary<string, int> Functions = Table(
        (Khronos, ["abort"]),
        ("hlsl cuda", ["WaveMultiPrefixCountBits"]),
        ("spirv hlsl", ["CheckAccessFullyMapped"]),
        ("glsl hlsl cpp cuda", ["debugBreak"]),
        (Graphics + " cuda", ["WaveMultiPrefixSum", "WaveMultiPrefixProduct"]),
        (Graphics + " cpp cuda", ["msad4", "getRealtimeClockLow"]));

    private static readonly int SubpassTargets = (Graphics + " metal").Split(' ').Sum(SlangSupport.TargetBit);

    private static readonly Dictionary<string, int> Types = Table(
        (Graphics + " metal cpp", ["Buffer", "RWBuffer", "RasterizerOrderedBuffer"]),
        (Graphics + " metal", ["RayQuery"]),
        (Graphics + " cpp cuda", ["CoopVec"]),
        (Graphics + " metal wgsl cpp", ["Texture2DMS"]));

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.UnsupportedOnTarget, SlangRuleDescriptors.StageRestrictedFeature];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        string? name = (compilation.Environment as SlangEnvironment)?.Target;

        // コンパイル先を指定していない場合は、すべてのコンパイル先で使用できない機能だけを報告する。
        int target = SlangSupport.TargetBit(name) is not 0 and var bit ? bit : SlangSupport.AllTargets;

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;
            FunctionDeclarationSyntax[] functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];
            Dictionary<string, FunctionDeclarationSyntax> unique = functions.GroupBy(f => f.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            HashSet<string> declared = [.. functions.Select(f => f.Name), .. root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Select(s => s.Name)];
            SlangTypeContents types = new(program);
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangExecutedCode executed = new(compilation, program);
            Dictionary<FunctionDeclarationSyntax, string?> missing = new(ReferenceEqualityComparer.Instance);
            Dictionary<FunctionDeclarationSyntax, string> stages = new(ReferenceEqualityComparer.Instance);
            bool importsGlsl = program.Tree.PreprocessResult.Tokens is var tokens && Enumerable.Range(0, Math.Max(0, tokens.Length - 1)).Any(i => tokens[i].Text == "import" && tokens[i + 1].Text == "glsl");
            string? stage = null;
            bool everywhere = false;

            foreach ((FunctionDeclarationSyntax function, string of) in StageRestrictedFeatureAnalyzer.Entries(program, [.. functions.Where(f => f.IsDefinition)]))
            {
                stages.TryAdd(function, of);
            }

            foreach (FunctionDeclarationSyntax entry in functions.Where(f => f.Body is not null && executed.IsEntry(f) && IsCompiled(f)))
            {
                missing.Clear();
                everywhere = false;
                stage = stages.GetValueOrDefault(entry) ?? (entry.Attributes.Any(a => a.Name == "numthreads") ? "compute" : null);

                if (FindMissing(entry) is { } feature && compilation.IsReportable(entry.NameToken) && entry.NameToken.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(everywhere || name is null
                        ? Diagnostic.Create(SlangRuleDescriptors.StageRestrictedFeature, location, $"エントリポイント '{entry.Name}' から到達する{feature}は、このステージでは使用できません。")
                        : Diagnostic.Create(SlangRuleDescriptors.UnsupportedOnTarget, location, $"エントリポイント '{entry.Name}' から到達する{feature}は、コンパイル先 {name} では使用できません。"));
                }
            }

            // エントリポイントを指定したレイトレーシングのファイルでは、ほかのエントリポイントをコンパイルしない。
            bool IsCompiled(FunctionDeclarationSyntax function) => program.Unit.EntryPoints.IsDefaultOrEmpty || program.Unit.EntryPoints.Any(e => e.Name == function.Name);

            // 関数から到達する、コンパイル先で使用できない機能。存在しない場合は null。
            string? FindMissing(FunctionDeclarationSyntax function)
            {
                if (missing.TryGetValue(function, out string? known))
                {
                    return known;
                }

                missing[function] = null;

                if (function.Attributes.Any(a => a.Name == "require"))
                {
                    return missing[function] = Excludes(function.Attributes) ? $"関数 '{function.Name}' " : null;
                }

                return missing[function] = function.Body is { } body ? Search(function, body) : null;
            }

            string? Search(FunctionDeclarationSyntax function, BlockStatementSyntax body)
            {
                if (LacksCase([.. body.DescendantTokens()], target))
                {
                    return $"関数 '{function.Name}' の __target_switch (このコンパイル先の case と default が存在しない) ";
                }

                foreach (ShaderSyntaxNode node in function.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
                {
                    switch (node)
                    {
                        case TypeSyntax { NestedTypeTokens.IsEmpty: true } type when MissingType(type) is { } feature:
                            return feature;

                        case IdentifierExpressionSyntax identifier
                            when binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable } }] }
                                 && MissingType(variable.Type) is { } feature:
                            return feature;

                        case IdentifierExpressionSyntax { Name: "gl_SubgroupID" or "gl_NumSubgroups" or "gl_SubgroupSize" } variable when importsGlsl && Lacks(variable.Name):
                            return $"変数 '{variable.Name}' ";

                        case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax } method
                            when SlangStageSupport.NameOf(method, e => binder.GetEvaluatorFor(e).Evaluate(e)) is { } known && Lacks(known) && !SlangCapabilityConflictAnalyzer.IsInTargetSwitch(method):
                            return $"メソッド '{((MemberAccessExpressionSyntax)method.Target).Name}' ";

                        case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "SubpassLoad" } } when (SubpassTargets & target) == 0:
                            return "SubpassInput のメソッド 'SubpassLoad' ";

                        case InvocationExpressionSyntax call when SlangExecutedCode.CalleeName(call) is { } callee && !SlangCapabilityConflictAnalyzer.IsInTargetSwitch(call):
                            // 引数のない abort() は、どのコンパイル先でも使用できる別の関数。
                            if (!declared.Contains(callee) && !(callee == "abort" && !call.ArgumentExpressions.Any()) && ((Functions.TryGetValue(callee, out int supported) && (supported & target) == 0) || Lacks(callee)))
                            {
                                return $"組み込みの関数 '{callee}' ";
                            }

                            if (unique.TryGetValue(callee, out FunctionDeclarationSyntax? next) && (next.Parent is CompilationUnitSyntax || next.Parent == function.Parent) && FindMissing(next) is { } found)
                            {
                                return found;
                            }

                            break;
                    }
                }

                return null;
            }

            // どのコンパイル先でも使用できない clip と微分の一部は、StageRestrictedFeatureAnalyzer が報告する。
            bool Lacks(string function)
            {
                if (SlangStageSupport.Of(function, stage) is not { } supports || (supports & target) != 0 || (supports == 0 && StageRestrictedFeatureAnalyzer.ChecksStage(function)))
                {
                    return false;
                }

                everywhere = supports == 0;
                return true;
            }

            string? MissingType(TypeSyntax type)
                => !declared.Contains(type.NameToken.Text) ? Types.TryGetValue(type.NameToken.Text, out int supported) && (supported & target) == 0 ? $"組み込みの型 '{type.NameToken.Text}' " : null
                    : types.Find(type.NameToken.Text) is { Keyword.Text: "struct" or "class" } structure && Excludes(structure.LeadingAttributes) ? $"型 '{structure.Name}' "
                    : null;

            bool Excludes(ImmutableArray<AttributeSyntax> attributes) => SlangSupport.Of(attributes) is { } supports && supports.All(s => (s.Targets & target) == 0);
        }
    }

    /// <summary>コンパイル先の <c>case</c> も <c>default</c> も存在しない <c>__target_switch</c> があるか。機能の名前の <c>case</c> がある場合は、特定できないため <see langword="false"/>。</summary>
    private static bool LacksCase(ShaderSyntaxToken[] tokens, int target)
    {
        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text != "__target_switch" || tokens[i + 1].Kind != ShaderSyntaxKind.OpenBraceToken)
            {
                continue;
            }

            bool found = false;
            int depth = 0;

            for (i++; i + 1 < tokens.Length; i++)
            {
                depth += tokens[i].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                if (depth == 0)
                {
                    break;
                }

                if (depth == 1 && (tokens[i].Text == "default" || (tokens[i].Text == "case" && SlangSupport.TargetBit(tokens[i + 1].Text) is var bit && (bit == 0 || (bit & target) != 0))))
                {
                    found = true;
                }
            }

            if (!found)
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, int> Table(params (string Targets, string[] Names)[] rows)
        => rows.SelectMany(r => r.Names.Select(n => (n, r.Targets.Split(' ').Sum(SlangSupport.TargetBit)))).ToDictionary(r => r.n, r => r.Item2, StringComparer.Ordinal);
}
