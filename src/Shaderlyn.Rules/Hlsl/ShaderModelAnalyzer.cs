using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>コンパイルするシェーダーモデルより新しい、組み込みの関数・メソッド・型の使用 (HL0703) と、DXC の微分に必要な <c>[numthreads]</c> の誤り (HL0356) を報告する。</summary>
/// <remarks>
/// 表は DXC 1.10 と FXC 10.1 の実測と、DXC の組み込み関数の表 (min_sm) に基づく。シェーダーモデルを <c>target</c> で指定したコンパイル単位と、環境がコンパイル先ごとに特定できるコードを検査する。
/// </remarks>
internal sealed class ShaderModelAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>使用しない結果を取り除いた後の命令で判定する、DXC の関数。</summary>
    private static readonly FrozenDictionary<string, int> Instructions = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["GetAttributeAtVertex"] = 61,
        ["dot2add"] = 64,
        ["dot4add_u8packed"] = 64,
        ["dot4add_i8packed"] = 64,
        ["pack_u8"] = 66,
        ["pack_s8"] = 66,
        ["pack_clamp_u8"] = 66,
        ["pack_clamp_s8"] = 66,
        ["unpack_u8u16"] = 66,
        ["unpack_u8u32"] = 66,
        ["unpack_s8s16"] = 66,
        ["unpack_s8s32"] = 66,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>結果を使用しない場合も取り除かれない、DXC の関数。</summary>
    private static readonly FrozenDictionary<string, int> KeptInstructions = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["WaveMatch"] = 65,
        ["WaveMultiPrefixSum"] = 65,
        ["WaveMultiPrefixProduct"] = 65,
        ["WaveMultiPrefixCountBits"] = 65,
        ["WaveMultiPrefixBitAnd"] = 65,
        ["WaveMultiPrefixBitOr"] = 65,
        ["WaveMultiPrefixBitXor"] = 65,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>到達する関数の中に書いただけで誤りになる、DXC の関数。</summary>
    private static readonly FrozenDictionary<string, int> Functions = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["Barrier"] = 68,
        ["GetRemainingRecursionLevels"] = 68,
        ["MaybeReorderThread"] = 69,
        ["DebugBreak"] = 70,
        ["GetGroupWaveIndex"] = 70,
        ["GetGroupWaveCount"] = 70,
        ["ClusterID"] = 70,
        ["TriangleObjectPositions"] = 70,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>到達する関数の中に書いただけで誤りになる、DXC の型。</summary>
    private static readonly FrozenDictionary<string, int> Types = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["dx::HitObject"] = 69,
        ["DispatchNodeInputRecord"] = 68,
        ["RWDispatchNodeInputRecord"] = 68,
        ["GroupNodeInputRecords"] = 68,
        ["RWGroupNodeInputRecords"] = 68,
        ["ThreadNodeInputRecord"] = 68,
        ["RWThreadNodeInputRecord"] = 68,
        ["EmptyNodeInput"] = 68,
        ["NodeOutput"] = 68,
        ["NodeOutputArray"] = 68,
        ["EmptyNodeOutput"] = 68,
        ["EmptyNodeOutputArray"] = 68,
        ["ThreadNodeOutputRecords"] = 68,
        ["GroupNodeOutputRecords"] = 68,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>ノードシェーダーを取り除いたシェーダーモデル (6.10)。</summary>
    private const int WorkGraphsRemoved = 70;

    /// <summary>ノードシェーダーの入出力の型か。</summary>
    internal static bool IsNodeType(string type) => Types.TryGetValue(type, out int model) && model == 68;

    /// <summary>DXC の、リソースのメソッド。</summary>
    private static readonly FrozenDictionary<string, int> Methods = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["SampleCmpLevel"] = 67,
        ["GatherRaw"] = 67,
        ["SampleCmpGrad"] = 68,
        ["SampleCmpBias"] = 68,
        ["WriteSamplerFeedback"] = 65,
        ["WriteSamplerFeedbackBias"] = 65,
        ["WriteSamplerFeedbackGrad"] = 65,
        ["WriteSamplerFeedbackLevel"] = 65,
        ["InterlockedAdd64"] = 66,
        ["InterlockedAnd64"] = 66,
        ["InterlockedOr64"] = 66,
        ["InterlockedXor64"] = 66,
        ["InterlockedMin64"] = 66,
        ["InterlockedMax64"] = 66,
        ["InterlockedExchange64"] = 66,
        ["InterlockedCompareExchange64"] = 66,
        ["InterlockedCompareStore64"] = 66,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>DXC の、システム値のセマンティクス。</summary>
    private static readonly FrozenDictionary<string, int> Semantics = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["SV_Barycentrics"] = 61,
        ["SV_ViewID"] = 61,
        ["SV_ShadingRate"] = 64,
        ["SV_StartVertexLocation"] = 68,
        ["SV_StartInstanceLocation"] = 68,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>FXC の関数。</summary>
    private static readonly FrozenDictionary<string, int> FxcFunctions = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["ddx_coarse"] = 50,
        ["ddx_fine"] = 50,
        ["ddy_coarse"] = 50,
        ["ddy_fine"] = 50,
        ["EvaluateAttributeCentroid"] = 50,
        ["EvaluateAttributeAtSample"] = 50,
        ["EvaluateAttributeSnapped"] = 50,
        ["CheckAccessFullyMapped"] = 50,
        ["msad4"] = 50,
        ["fma"] = 50,
        ["asdouble"] = 50,
        ["AddUint64"] = 50,
        ["NonUniformResourceIndex"] = 51,
        ["GetRenderTargetSamplePosition"] = 41,
        ["GetRenderTargetSampleCount"] = 41,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>FXC の、テクスチャのメソッド。</summary>
    private static readonly FrozenDictionary<string, int> FxcMethods = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["Gather"] = 41,
        ["GatherRed"] = 50,
        ["GatherGreen"] = 50,
        ["GatherBlue"] = 50,
        ["GatherAlpha"] = 50,
        ["GatherCmp"] = 50,
        ["GatherCmpRed"] = 50,
        ["GatherCmpGreen"] = 50,
        ["GatherCmpBlue"] = 50,
        ["GatherCmpAlpha"] = 50,
        ["CalculateLevelOfDetail"] = 41,
        ["CalculateLevelOfDetailUnclamped"] = 41,
        ["GetSamplePosition"] = 41,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>クラスターと三角形の頂点の位置を返す、シェーダーモデル 6.10 のメソッド。</summary>
    private static readonly FrozenSet<string> ClusterMethods = new[]
    {
        "CandidateClusterID", "CommittedClusterID", "CandidateTriangleObjectPositions", "CommittedTriangleObjectPositions", "GetClusterID", "TriangleObjectPositions",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> Derivatives = new[]
    {
        "ddx", "ddy", "ddx_coarse", "ddx_fine", "ddy_coarse", "ddy_fine", "fwidth",
        "Sample", "SampleBias", "SampleCmp", "CalculateLevelOfDetail", "CalculateLevelOfDetailUnclamped",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>使用しても誤りにならない場合。</summary>
    private enum Exemption
    {
        /// <summary>到達する関数の中に書いただけで誤りになる。</summary>
        None,

        /// <summary>実行されないコードでは誤りにならない。</summary>
        DeadCode,

        /// <summary>実行されないコードと、結果を使用しない場合は誤りにならない。</summary>
        Unused,
    }

    /// <summary>どのシェーダーモデルでも使用できないことを表す値。</summary>
    private const int Never = int.MaxValue;

    /// <summary>機能と、必要とするシェーダーモデル。</summary>
    private readonly record struct Feature(string Name, int Model, Exemption Exemption);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.NewerShaderModel, HlslRuleDescriptors.StageRestrictedFeature];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (program.Tree.Language is not HlslLanguageOptions language)
            {
                continue;
            }

            if (program.Unit.Target is { } target)
            {
                // lib_6_x のシェーダーモデルは、リンクするまで決まらない。
                if (!target.IsOfflineLibrary)
                {
                    new Check(compilation, program, target, HlslCompilerSets.Of(language) == HlslCompilerSet.Fxc, [], reported).Run();
                }

                continue;
            }

            if (compilation.Environment is not IHlslEnvironment environment || language.CompileTargets.IsDefaultOrEmpty)
            {
                continue;
            }

            foreach (var group in language.CompileTargets
                         .Where(t => t.IsUsable)
                         .SelectMany(t => environment.GetShaderModels(program, t).Select(m => (Target: t, m.Model, m.When)))
                         .GroupBy(t => (t.Target.Dialect.Compiler, t.Model)))
            {
                HlslShaderTarget model = new(default, group.Key.Model / 10, group.Key.Model % 10);
                new Check(compilation, program, model, group.Key.Compiler == HlslCompiler.Fxc, [.. group.Select(t => (t.Target, t.When))], reported).Run();
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">木。</param>
    /// <param name="target">ターゲット。</param>
    /// <param name="isFxc">FXC でコンパイルするか。</param>
    /// <param name="compileTargets">このシェーダーモデルになる、環境のコンパイル先と構成の条件。コンパイル単位のターゲットを検査する場合は空。</param>
    /// <param name="reported">報告を集める先。</param>
    private sealed class Check(
        ShaderCompilation compilation, AnalyzedProgram program, HlslShaderTarget target, bool isFxc, ImmutableArray<(HlslCompileTarget Target, SymbolCondition When)> compileTargets, ReportedLocations reported)
    {
        private HlslShaderStage _stage = target.Stage;
        private readonly int _model = (target.Major * 10) + target.Minor;
        private readonly HlslAggregateTypes _types = new(compilation, program);
        private HlslNamespaces? _namespaces;
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly FunctionDeclarationSyntax[] _templates = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Parent is TemplateDeclarationSyntax)];
        private readonly HlslConstantEvaluator _constants = new(compilation, program, new HlslAggregateTypes(compilation, program));

        public void Run()
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => f.IsDefinition)];

            if (_model < 66)
            {
                CheckHeaps();
            }

            if (isFxc && _model < 50)
            {
                CheckGlobals();
            }

            if (!isFxc && _model >= WorkGraphsRemoved)
            {
                foreach (FunctionDeclarationSyntax function in functions)
                {
                    CheckNode(function);
                }
            }

            Dictionary<FunctionDeclarationSyntax, HlslShaderStage> stages = new(ReferenceEqualityComparer.Instance);

            foreach ((FunctionDeclarationSyntax function, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                stages.TryAdd(function, stage);
            }

            IEnumerable<(FunctionDeclarationSyntax Function, string Stage)> exported = target.Stage == HlslShaderStage.Library
                ? functions.Where(f => HlslLibrary.IsExported(program, f) || f.Attributes.Any(a => a.Is("shader")))
                    .Select(f => (f, f.Attributes.Any(a => a.Is("shader") && a.ArgumentTokens.Any(t => t.Text == "\"node\"")) && f.Attributes.Any(a => a.Is("numthreads")) ? "node" : string.Empty))
                : [];

            foreach ((FunctionDeclarationSyntax entry, string stage) in StageRestrictedFeatureAnalyzer.Entries(program, functions).Concat(exported).DistinctBy(e => e.Function))
            {
                // 環境がエントリポイントを指定する場合は、[shader] を付けただけの関数はコンパイルされない。
                if (!compileTargets.IsEmpty && !program.EntryPoints.Any(e => e.Name == entry.Name))
                {
                    continue;
                }

                (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites) =
                    StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, SymbolCondition.Always);

                HlslValueUse use = new(compilation, program, _constants, _types, entry);

                if (!compileTargets.IsEmpty)
                {
                    _stage = stages.GetValueOrDefault(entry);
                }

                if (!isFxc && stages.TryGetValue(entry, out HlslShaderStage entryStage))
                {
                    CheckSemantics(entry, entryStage);
                }

                foreach (FunctionDeclarationSyntax function in reached)
                {
                    CheckFunction(function, entry, stage, callSites, use);
                }

                if (!isFxc)
                {
                    foreach (FunctionDeclarationSyntax function in ReachThroughMethods(entry))
                    {
                        CheckDeclared(function);
                        CheckWaveSize(function);
                    }
                }
            }
        }

        /// <summary>入出力のシステム値のセマンティクスを検査する。使用しない値でも誤りになる。</summary>
        private void CheckSemantics(FunctionDeclarationSyntax entry, HlslShaderStage stage)
        {
            foreach (EntryElement element in new EntrySemantics(compilation, program).SignaturesOf(entry, stage).SelectMany(s => s.Elements))
            {
                if (Semantics.TryGetValue(element.Semantic.Name.TrimEnd('0', '1'), out int model) && model > _model)
                {
                    Report(element.Semantic, new Feature(element.Semantic.Name, model, Exemption.None));
                }
            }
        }

        /// <summary>メソッドとテンプレートを含め、エントリポイントから呼び出しをたどって到達する関数。</summary>
        private List<FunctionDeclarationSyntax> ReachThroughMethods(FunctionDeclarationSyntax entry)
        {
            List<FunctionDeclarationSyntax> reached = [entry];
            HashSet<FunctionDeclarationSyntax> visited = new(ReferenceEqualityComparer.Instance) { entry };

            for (int i = 0; i < reached.Count; i++)
            {
                foreach (InvocationExpressionSyntax call in reached[i].DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    FunctionDeclarationSyntax? callee = call switch
                    {
                        { Target: MemberAccessExpressionSyntax method } => _types.TypeOf(method.Target) is { IsArray: false } owner ? FindMethod(owner.Name, method.Name) : null,
                        { TargetName: { } name } => compilation.ResolveCall(call, program).Declaration
                                                    ?? (compilation.GetFunctionDeclarations(name, program).Concat(_templates.Where(t => t.Name == name)).ToArray() is [{ } only] ? only : null),
                        _ => null,
                    };

                    if (callee is not null && visited.Add(callee))
                    {
                        reached.Add(callee);
                    }
                }
            }

            return reached;
        }

        /// <summary>多重定義されていない、構造体のメソッド。</summary>
        private FunctionDeclarationSyntax? FindMethod(string type, string name)
            => program.Structs.Where(s => s.Name == type).SelectMany(s => s.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()).Where(f => f.Name == name && f.IsDefinition).ToArray() is [{ } method]
                ? method
                : null;

        /// <summary>ノードシェーダーは、シェーダーモデル 6.10 で取り除かれた。</summary>
        private void CheckNode(FunctionDeclarationSyntax function)
        {
            if (function.Attributes.FirstOrDefault(a => a.Is("shader") && a.ArgumentTokens.Any(t => t.Text == "\"node\"")) is { } attribute)
            {
                Report(attribute, HlslRuleDescriptors.NewerShaderModel, $"ノードシェーダーは、シェーダーモデル 6.10 以降では使用できません ({target.Major}.{target.Minor} でコンパイルします)。6.8 か 6.9 でコンパイルしてください。");
            }
        }

        /// <summary>到達する関数の中に書いただけで誤りになる機能を検査する。</summary>
        private void CheckDeclared(FunctionDeclarationSyntax function)
        {
            foreach (ShaderSyntaxNode node in function.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                if (_model >= WorkGraphsRemoved && node is TypeSyntax type && IsNodeType(type.QualifiedName) && !program.Structs.Any(s => s.Name == type.Name))
                {
                    Report(node, HlslRuleDescriptors.NewerShaderModel, $"{type.QualifiedName} は、シェーダーモデル 6.10 以降では使用できません ({target.Major}.{target.Minor} でコンパイルします)。ノードシェーダーは 6.8 か 6.9 でコンパイルしてください。");
                }
                else if (FeatureOf(node, string.Empty) is { Exemption: Exemption.None } feature && feature.Model > _model)
                {
                    Report(node, feature);
                }
            }
        }

        private void CheckGlobals()
        {
            foreach (VariableDeclarationSyntax variable in program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>())
            {
                if (FxcFeatureOf(variable) is { } feature)
                {
                    Report(variable.Type, feature);
                }
            }
        }

        /// <summary>エントリポイントから到達する関数の、環境が決めるシェーダーモデルが対応していない <c>[WaveSize]</c>。ターゲットを指定した場合は EntryPointInterfaceAnalyzer が検査する。</summary>
        private void CheckWaveSize(FunctionDeclarationSyntax function)
        {
            if (_model >= 66 || compileTargets.IsEmpty)
            {
                return;
            }

            foreach (AttributeSyntax attribute in function.Attributes.Where(a => a.Is("WaveSize")))
            {
                Report(attribute, new Feature("[WaveSize]", 66, Exemption.None));
            }
        }

        /// <summary>コンパイラは、シェーダーモデル 6.6 より前では、ディスクリプタヒープの名前を宣言しない。</summary>
        private void CheckHeaps()
        {
            foreach (IdentifierExpressionSyntax identifier in program.Tree.Root.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
            {
                if (identifier.Name is "ResourceDescriptorHeap" or "SamplerDescriptorHeap" && _binder.ResolveName(identifier) is not { Candidates: [_, ..] })
                {
                    Report(identifier, new Feature(identifier.Name, 66, Exemption.None));
                }
            }
        }

        private void CheckFunction(FunctionDeclarationSyntax function, FunctionDeclarationSyntax entry, string stage, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites, HlslValueUse use)
        {
            foreach (ShaderSyntaxNode node in function.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                if ((isFxc ? FxcFeatureOf(node) : FeatureOf(node, stage)) is not { } feature || feature.Exemption == Exemption.None)
                {
                    continue;
                }

                bool isDerivative = !isFxc && node is InvocationExpressionSyntax call && IsDerivative(call);

                if ((feature.Model <= _model && !isDerivative)
                    || function.Body is not { } body
                    || StageRestrictedFeatureAnalyzer.MayBeRemoved(node, body, _constants)
                    || IndexRangeAnalyzer.IsDead((ExpressionSyntax)node, _constants, HlslConstantForm.Propagated)
                    || StageRestrictedFeatureAnalyzer.IsInBranchNotTaken(node, function, callSites, () => _binder)
                    || (feature.Exemption == Exemption.Unused && !use.IsOutput((ExpressionSyntax)node, function, callSites) && !WritesOutput(node)))
                {
                    continue;
                }

                if (feature.Model > _model)
                {
                    Report(node, feature);
                }
                else if (ThreadGroup(entry) is [var x, var y, var z] && !((x % 2 == 0 && y % 2 == 0) || (x % 4 == 0 && y == 1 && z == 1)))
                {
                    Report(node, HlslRuleDescriptors.StageRestrictedFeature,
                        $"{feature.Name}を使用するには、[numthreads] の x と y を 2 の倍数にするか、x を 4 の倍数、y と z を 1 にする必要があります (エントリポイント '{entry.Name}' は {x}, {y}, {z})。");
                }
            }

            // GetDimensions のように、結果を引数に書き込む呼び出し。
            bool WritesOutput(ShaderSyntaxNode node)
                => node is InvocationExpressionSyntax { Parent: ExpressionStatementSyntax } written
                   && written.ArgumentExpressions.OfType<IdentifierExpressionSyntax>().Any(a => function.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
                       .Any(i => i.Name == a.Name && i.Identifier.Span.Start > a.Identifier.Span.Start && i.Parent is not InvocationExpressionSyntax { Parent: ExpressionStatementSyntax } && use.IsOutput(i, function, callSites)));
        }

        private bool IsNumeric(string type) => compilation.TypeSystem.TryDescribeNumeric(type, out _);

        /// <summary><c>using namespace dx;</c> で取り込んだ、コードで宣言していない名前か。</summary>
        private bool IsImported(ShaderSyntaxToken name)
            => _model < 69 && (_namespaces ??= new HlslNamespaces(compilation, program)).Imports("dx", name)
               && !program.Structs.Any(s => s.Name == name.Text) && compilation.GetFunctionDeclarations(name.Text, program).IsEmpty;

        private Feature? FeatureOf(ShaderSyntaxNode node, string stage)
        {
            switch (node)
            {
                case TypeSyntax { NameToken.Text: "RayQuery", TemplateArguments.IsDefaultOrEmpty: false } query
                    when RayQueryFlagAnalyzer.QueryFlagsOf(query.TemplateArguments, query, _constants, IsNumeric) is > 0:
                    return new Feature("RayQuery の 2 つ目の型引数", 69, Exemption.None);

                case TypeSyntax type when Types.TryGetValue(type.QualifiedName, out int model) && !program.Structs.Any(s => s.Name == type.Name):
                    return new Feature(type.QualifiedName, model, Exemption.None);

                // using namespace dx; で取り込んだ HitObject と MaybeReorderThread。
                case TypeSyntax { NameToken: { Text: "HitObject" } imported, QualifierTokens.IsEmpty: true } when IsImported(imported):
                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax { Name: "HitObject" } hit } } when IsImported(hit.Identifier):
                    return new Feature("dx::HitObject", 69, Exemption.None);

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "MaybeReorderThread" } reorder } when IsImported(reorder.Identifier):
                    return new Feature("dx::MaybeReorderThread", 69, Exemption.None);

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "MaybeReorderThread", Target: IdentifierExpressionSyntax { Name: "dx" } } }:
                    return new Feature("dx::MaybeReorderThread", 69, Exemption.None);

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "dx" } } builtin } when builtin.Name.StartsWith("__builtin_LinAlg_", StringComparison.Ordinal):
                    return new Feature($"dx::{builtin.Name}", 70, Exemption.None);

                case InvocationExpressionSyntax { TargetName: { } name } invocation:
                    string plain = Unqualified(name);

                    if (!compilation.GetFunctionDeclarations(name, program).IsEmpty || _templates.Any(t => t.Name == name))
                    {
                        return null;
                    }

                    if (Functions.TryGetValue(plain, out int required))
                    {
                        return new Feature(name, required, Exemption.None);
                    }

                    if (plain.StartsWith("__builtin_LinAlg_", StringComparison.Ordinal))
                    {
                        return new Feature(name, 70, Exemption.None);
                    }

                    if (name.Contains("HitObject::", StringComparison.Ordinal))
                    {
                        return new Feature(name, 69, Exemption.None);
                    }

                    if (name is "printf" or "errorf" or "abort")
                    {
                        return new Feature(name, Never, Exemption.DeadCode);
                    }

                    if (KeptInstructions.TryGetValue(name, out int kept))
                    {
                        return new Feature(name, kept, Exemption.DeadCode);
                    }

                    if (Instructions.TryGetValue(name, out int instruction))
                    {
                        return new Feature(name, instruction, Exemption.Unused);
                    }

                    if (name.StartsWith("Interlocked", StringComparison.Ordinal) && invocation.ArgumentExpressions.FirstOrDefault() is { } destination && IsInt64(destination))
                    {
                        return new Feature($"64 ビットの整数の {name}", 66, Exemption.DeadCode);
                    }

                    return UsesDerivative(name, stage) ? new Feature($"{StageName(stage)}の {name}", 66, Exemption.Unused) : null;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } method } when _types.TypeOf(method.Target) is { IsArray: false } owner:
                    if (owner.Name is "RayQuery" or "HitObject")
                    {
                        return ClusterMethods.Contains(method.Name)
                            ? new Feature($"{owner.Name} の {method.Name}", 70, Exemption.None)
                            : owner.Name == "RayQuery" ? new Feature("RayQuery", 65, Exemption.DeadCode)
                            : !program.Structs.Any(s => s.Name == "HitObject") ? new Feature($"dx::HitObject の {method.Name}", 69, Exemption.None)
                            : null;
                    }

                    if (owner.Name is "RWTexture2DMS" or "RWTexture2DMSArray")
                    {
                        return new Feature(owner.Name, 67, Exemption.Unused);
                    }

                    if (!ResourceElementTypeAnalyzer.IsResource(owner.Name) && !owner.Name.StartsWith("FeedbackTexture", StringComparison.Ordinal))
                    {
                        return null;
                    }

                    if (Methods.TryGetValue(method.Name, out int added))
                    {
                        bool writes = method.Name.StartsWith("Write", StringComparison.Ordinal) || method.Name.StartsWith("Interlocked", StringComparison.Ordinal);
                        return new Feature($"{owner.Name} の {method.Name}", added, writes ? Exemption.DeadCode : Exemption.Unused);
                    }

                    return owner.Name.StartsWith("Texture", StringComparison.Ordinal) && UsesDerivative(method.Name, stage) ? new Feature($"{StageName(stage)}の {method.Name}", 66, Exemption.Unused) : null;

                case MemberAccessExpressionSyntax { Name: "sample" } sample when _types.TypeOf(sample.Target) is { IsArray: false, Name: "RWTexture2DMS" or "RWTexture2DMSArray" } multisampled:
                    return new Feature(multisampled.Name, 67, Exemption.DeadCode);

                case ElementAccessExpressionSyntax element when _types.TypeOf(element.Target) is { IsArray: false, Name: "RWTexture2DMS" or "RWTexture2DMSArray" } texture:
                    return new Feature(texture.Name, 67, IsWritten(element) ? Exemption.DeadCode : Exemption.Unused);

                default:
                    return null;
            }
        }

        private Feature? FxcFeatureOf(ShaderSyntaxNode node)
        {
            switch (node)
            {
                case InvocationExpressionSyntax { TargetName: { } name } when compilation.GetFunctionDeclarations(name, program).IsEmpty:
                    // 入力に依存しない値の微分は、0 に置き換わる。
                    if (name.StartsWith("dd", StringComparison.Ordinal) && node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } caller
                        && !((InvocationExpressionSyntax)node).ArgumentExpressions.Any(a => StageRestrictedFeatureAnalyzer.VariesWithInput(a, caller, compilation, program)))
                    {
                        return null;
                    }

                    return FxcFunctions.TryGetValue(name, out int model)
                        ? new Feature(name, model, Exemption.Unused)
                        : name.StartsWith("Interlocked", StringComparison.Ordinal) ? new Feature(name, 50, Exemption.DeadCode)
                        : name == "noise" ? new Feature(name, Never, Exemption.Unused) : null;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } method } invocation
                    when _types.TypeOf(method.Target) is { IsArray: false } owner && ResourceElementTypeAnalyzer.IsResource(owner.Name):
                    if (owner.Name is "Texture2DMS" or "Texture2DMSArray" && method.Name == "Load" && _model < 41 && IsSampleCountOmitted(method.Target))
                    {
                        return new Feature($"サンプルの数を省略した {owner.Name}", 41, Exemption.Unused);
                    }

                    if (method.Name.StartsWith("Interlocked", StringComparison.Ordinal) || method.Name is "Append" or "Consume" or "IncrementCounter" or "DecrementCounter")
                    {
                        return new Feature($"{owner.Name} の {method.Name}", 50, Exemption.DeadCode);
                    }

                    if (owner.Name == "TextureCubeArray" && method.Name.StartsWith("Sample", StringComparison.Ordinal) && _model < 41)
                    {
                        return new Feature(owner.Name, 41, Exemption.Unused);
                    }

                    // オフセットの後の引数は、LOD の下限と読み取りの状態。
                    if (method.Name == "Sample" && !owner.Name.StartsWith("TextureCube", StringComparison.Ordinal) && invocation.ArgumentExpressions.Count() > 3)
                    {
                        return new Feature($"{owner.Name} の Sample の、LOD の下限を指定する形", 50, Exemption.Unused);
                    }

                    if (!FxcMethods.TryGetValue(method.Name, out int added))
                    {
                        return null;
                    }

                    // シェーダーモデル 4.1 で Gather を使用できるのは、ピクセルシェーダーだけ。
                    return new Feature($"{owner.Name} の {method.Name}", _stage == HlslShaderStage.Compute ? 50 : added, Exemption.Unused);

                case ElementAccessExpressionSyntax element when _stage != HlslShaderStage.Compute && _model < 50
                                                                && _types.TypeOf(element.Target) is { IsArray: false } view && (view.Name.StartsWith("RW", StringComparison.Ordinal) || view.Name.StartsWith("Rasterizer", StringComparison.Ordinal)) && ResourceElementTypeAnalyzer.IsResource(view.Name):
                    return new Feature($"{StageName(_stage)}の {view.Name}", 50, IsWritten(element) ? Exemption.DeadCode : Exemption.Unused);

                case CastExpressionSyntax cast when IsDouble(cast.Type.Name):
                    return new Feature(cast.Type.Name, 50, Exemption.Unused);

                case IdentifierExpressionSyntax identifier when _model < 50 && _types.TypeOf(identifier) is { } value && IsDouble(value.Name):
                    return new Feature(value.Name, 50, Exemption.Unused);

                case VariableDeclarationSyntax { Parent: CompilationUnitSyntax or ConstantBufferDeclarationSyntax } global when !global.HasModifier("static"):
                    return IsDouble(global.Type.Name) || (compilation.TypeSystem.TryDescribeNumeric(global.Type.Name, out ShaderNumericShape shape) && shape.BaseName == "double")
                        ? new Feature(global.Type.Name, 50, Exemption.None)
                        : HoldsResource(global.Type.Name, 0) ? new Feature($"テクスチャかサンプラーを持つ構造体 {global.Type.Name} の変数", 50, Exemption.None) : null;

                default:
                    return null;
            }
        }

        /// <summary>リソースの要素か、その成分に代入するか。</summary>
        private static bool IsWritten(ExpressionSyntax element)
        {
            SyntaxNode node = element;

            while (node.Parent is MemberAccessExpressionSyntax)
            {
                node = node.Parent;
            }

            return node.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, node);
        }

        /// <summary>関数の外で宣言した <c>Texture2DMS&lt;float4&gt;</c> のように、サンプルの数を省略したテクスチャか。</summary>
        private bool IsSampleCountOmitted(ExpressionSyntax texture)
            => texture is IdentifierExpressionSyntax { Name: var name } identifier
               && _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global }
               && program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>().Where(d => d.Variables.Any(v => v.Name == name)).ToArray() is [{ } declaration]
               && !declaration.Type.TemplateArguments.IsDefaultOrEmpty
               && !declaration.Type.TemplateArguments.Any(t => t.Kind == ShaderSyntaxKind.CommaToken || char.IsAsciiDigit(t.Text[0]));

        /// <summary>テクスチャかサンプラーのフィールドを持つ構造体か。このシェーダーモデルのコンパイル先に存在しない構造体は除く。</summary>
        private bool HoldsResource(string type, int depth)
            => depth < 8 && program.Structs.Where(s => s.Name == type).ToArray() is [{ } structure]
               && (compileTargets.IsEmpty || CompileTargets.Reaching(compilation, structure, program).Any(t => compileTargets.Any(c => c.Target == t)))
               && structure.Fields.Any(f => f.Type.Name.StartsWith("Texture", StringComparison.Ordinal) || f.Type.Name is "SamplerState" or "SamplerComparisonState" || HoldsResource(f.Type.Name, depth + 1));

        private static bool IsDouble(string type) => type is "double" or "double1" or "double2" or "double3" or "double4";

        private bool IsInt64(ExpressionSyntax destination)
            => _types.TypeOf(destination) is { IsArray: false, Name: "int64_t" or "uint64_t" };

        private static bool UsesDerivative(string name, string stage)
            => stage is "compute" or "mesh" or "amplification" or "node" && Derivatives.Contains(name);

        private static string StageName(HlslShaderStage stage) => stage switch
        {
            HlslShaderStage.Pixel => "ピクセルシェーダー",
            HlslShaderStage.Vertex => "頂点シェーダー",
            HlslShaderStage.Geometry => "ジオメトリシェーダー",
            HlslShaderStage.Hull => "ハルシェーダー",
            HlslShaderStage.Domain => "ドメインシェーダー",
            _ => "シェーダー",
        };

        private static string StageName(string stage) => stage switch
        {
            "mesh" => "メッシュシェーダー",
            "amplification" => "増幅シェーダー",
            "node" => "ノード",
            _ => "コンピュートシェーダー",
        };

        private static string Unqualified(string name)
            => name.StartsWith("dx::", StringComparison.Ordinal) ? name[4..] : name;

        private static bool IsDerivative(InvocationExpressionSyntax call)
            => Derivatives.Contains((call.Target as MemberAccessExpressionSyntax)?.Name ?? call.TargetName ?? string.Empty);

        /// <summary><c>[numthreads]</c> の値。特定できない場合は空。</summary>
        private long[] ThreadGroup(FunctionDeclarationSyntax entry)
        {
            if (entry.Attributes.FirstOrDefault(a => a.Is("numthreads")) is not { } attribute)
            {
                return [];
            }

            long?[] values = [.. attribute.ArgumentTokens.Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Select(t => _binder.ValueUnder(_binder.GetLiteralValues(t, entry), null))];
            return values.All(v => v is not null) ? [.. values.Select(v => v!.Value)] : [];
        }

        private void Report(ShaderSyntaxNode node, Feature feature)
        {
            // SPIR-V に変換する場合は、シェーダーモデルを確認せずに受け付ける。
            if (compilation.EmitsSpirv() && feature.Name is "printf" or "RWTexture2DMS" or "RWTexture2DMSArray")
            {
                return;
            }

            // 環境の DXC に存在しない名前は、環境のルールが報告する。シェーダーモデルを上げても使用できない。
            if (compilation.Environment is IHlslEnvironment environment && environment.LacksBuiltIn(feature.Name.Split("::")[0]))
            {
                return;
            }

            string model = feature.Model == 70 ? "6.10" : string.Create(CultureInfo.InvariantCulture, $"{feature.Model / 10}.{feature.Model % 10}");
            string message = feature.Model == Never
                ? $"{feature.Name} は、{(isFxc ? "FXC" : "DXC")} のどのシェーダーモデルでも使用できません。"
                : $"{feature.Name} は、シェーダーモデル {model} 以降で使用できます ({target.Major}.{target.Minor} でコンパイルします)。";

            Report(node, HlslRuleDescriptors.NewerShaderModel, message);
        }

        private void Report(ShaderSyntaxNode node, DiagnosticDescriptor descriptor, string message)
        {
            SymbolCondition compiled = SymbolCondition.Always;

            if (!compileTargets.IsEmpty)
            {
                HlslCompileTarget[] reaching = [.. CompileTargets.Reaching(compilation, node, program)];
                compiled = compileTargets.Where(t => reaching.Contains(t.Target)).Aggregate(SymbolCondition.Never, (c, t) => c.Or(t.When.And(t.Target.Condition)));

                if (compiled.IsNever || !compilation.GetConditionMap().IsPossible(compiled.And(compilation.GetEffectiveCondition(node, program))))
                {
                    return;
                }
            }

            if (compilation.IsReportable(node) && node.GetLocation() is { } location)
            {
                reported.AddConditional(program, node, compiled, descriptor, location, message, when => [ConditionalReports.Describe(when) + message]);
            }
        }
    }
}
