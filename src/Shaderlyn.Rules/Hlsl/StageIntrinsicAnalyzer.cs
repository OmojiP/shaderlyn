using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>ステージで使用できない、同期・クアッド・レイトレーシング・メッシュシェーダーの組み込み関数と <c>groupshared</c> の変数 (HL0356) と、<c>Barrier</c> の引数の誤り (HL0406) を報告する。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、関数とステージのすべての組をコンパイルした結果に基づく。破棄・微分・暗黙の LOD は <see cref="StageRestrictedFeatureAnalyzer"/> が報告する。</remarks>
internal sealed class StageIntrinsicAnalyzer : SemanticRuleAnalyzer
{
    private const string Groups = "compute mesh amplification node";
    private const string Hits = "intersection anyhit closesthit";

    /// <summary>ライブラリからエクスポートされる、ステージを指定していない関数。</summary>
    internal const string Library = "library";

    /// <param name="Stages">使用できるステージ。</param>
    /// <param name="IsPure">結果を使用しない場合に、コンパイラが呼び出しを取り除くか。</param>
    /// <param name="Rejecting">ほかのステージで誤りにするコンパイラ。</param>
    /// <param name="IsCheckedInLibrary">エクスポートされる関数の中でも誤りになるか。</param>
    private sealed record Rule(FrozenSet<string> Stages, bool IsPure, HlslCompilerSet Rejecting, bool IsCheckedInLibrary);

    private static readonly FrozenDictionary<string, Rule> Rules = CreateRules();

    /// <summary>コンピュートとメッシュと増幅のシェーダーだけで使用できる、行列の組み込み関数。</summary>
    private static readonly FrozenSet<string> GroupMatrixFunctions = new[]
    {
        "CopyConvertMatrix", "FillMatrix", "MatrixGetCoordinate", "MatrixGetElement", "MatrixSetElement", "MatrixLength", "MatrixMatrixMultiply", "MatrixMatrixMultiplyAccumulate",
        "MatrixAccumulate", "MatrixStoreToDescriptor", "MatrixLoadFromMemory", "MatrixStoreToMemory", "MatrixAccumulateToMemory",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly Rule GroupMatrixRule = new(Split("compute mesh amplification"), false, HlslCompilerSet.Dxc, false);

    private static readonly FrozenDictionary<string, int> BarrierFlags = new Dictionary<string, int>
    {
        ["UAV_MEMORY"] = 1,
        ["GROUP_SHARED_MEMORY"] = 2,
        ["NODE_INPUT_MEMORY"] = 4,
        ["NODE_OUTPUT_MEMORY"] = 8,
        ["ALL_MEMORY"] = AllMemory,
        ["GROUP_SYNC"] = GroupSync,
        ["GROUP_SCOPE"] = GroupScope,
        ["DEVICE_SCOPE"] = DeviceScope,
        ["REORDER_SCOPE"] = ReorderScope,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private const int GroupSharedMemory = 2;
    private const int NodeMemory = 4 | 8;
    private const int AllMemory = 15;
    private const int GroupSync = 1;
    private const int GroupScope = 2;
    private const int DeviceScope = 4;
    private const int ReorderScope = 8;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.StageRestrictedFeature, HlslRuleDescriptors.InvalidBarrier];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (program.Tree.Language is HlslLanguageOptions language)
            {
                new Checker(compilation, program, HlslCompilerSets.Of(language), reported).Run();
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>1 つの木を検査する。</summary>
    private sealed class Checker(ShaderCompilation compilation, AnalyzedProgram program, HlslCompilerSet compilers, ReportedLocations reported)
    {
        private readonly HlslNodeAnalyzer.Scope _stages = new(HlslRuleDescriptors.StageRestrictedFeature, compilation, program, compilers, reported);
        private readonly HlslNodeAnalyzer.Scope _barriers = new(HlslRuleDescriptors.InvalidBarrier, compilation, program, compilers, reported);
        private readonly HlslUnusedValue _unused = new(new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program)));
        private readonly HashSet<ShaderSyntaxNode> _found = new(ReferenceEqualityComparer.Instance);

        public void Run()
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];
            ILookup<FunctionDeclarationSyntax, ShaderSyntaxNode> uses = functions
                .SelectMany(f => f.Body?.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Where(IsCandidate).Select(node => (f, node)) ?? [])
                .ToLookup(u => u.f, u => u.node, (IEqualityComparer<FunctionDeclarationSyntax>)ReferenceEqualityComparer.Instance);

            if (uses.Count == 0)
            {
                return;
            }

            foreach (InvocationExpressionSyntax call in uses.SelectMany(u => u).OfType<InvocationExpressionSyntax>().Where(c => NameOf(c) == "Barrier"))
            {
                CheckBarrier(call);
            }

            foreach ((FunctionDeclarationSyntax entry, string stage) in StageRestrictedFeatureAnalyzer.Entries(program, functions).Concat(Nodes(functions)).Concat(Exported(program, functions)))
            {
                HlslCompilerSet used = SystemValueSemanticAnalyzer.CompilersOf(compilation, entry, program)
                    .Aggregate(HlslCompilerSet.None, (set, c) => set | (c == SystemValueCompiler.Fxc ? HlslCompilerSet.Fxc : HlslCompilerSet.Dxc));
                SymbolCondition compiled = StageRestrictedFeatureAnalyzer.StageOf(stage) is { } known ? program.GetStageCondition(known) : SymbolCondition.Always;
                (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
                    StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, compiled);
                HlslValueUse values = new(compilation, program, _stages.Constants, _stages.Types, entry);

                foreach (FunctionDeclarationSyntax function in stage == Library ? [entry] : reached)
                {
                    foreach (ShaderSyntaxNode node in uses[function])
                    {
                        if (!_found.Contains(node)
                            && Find(node, stage, used, function, calls, values) is { } found
                            && (compiled.IsAlways || compilation.GetConditionMap().IsPossible(compilation.GetEffectiveCondition(node, program).And(compiled)))
                            && compilation.IsReportable(node)
                            && !StageRestrictedFeatureAnalyzer.MayBeRemoved(node, function.Body!, _stages.Constants)
                            && !StageRestrictedFeatureAnalyzer.IsInBranchNotTaken(node, function, calls, () => _stages.Binder))
                        {
                            _found.Add(node);
                            string where = stage == Library ? StageRestrictedFeatureAnalyzer.StageName(stage) : $"{StageRestrictedFeatureAnalyzer.StageName(stage)}のエントリポイント";
                            (found.IsBarrier ? _barriers : _stages).Report(node, found.At, found.Rejecting & used, $"{found.Message}。{where} '{entry.Name}' から到達します");
                        }
                    }
                }
            }
        }

        private bool IsCandidate(ShaderSyntaxNode node) => node switch
        {
            InvocationExpressionSyntax call => NameOf(call) is { } name && (name == "Barrier" || RuleOf(name) is not null)
                && (call.TargetName is null || compilation.GetFunctionDeclarations(name, program).IsEmpty),
            IdentifierExpressionSyntax identifier => _groupshared.Value.Contains(identifier.Name),
            _ => false,
        };

        private readonly Lazy<HashSet<string>> _groupshared = new(() =>
        [
            .. program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().Where(d => d.HasModifier("groupshared")).SelectMany(d => d.Variables).Select(v => v.Name),
        ]);

        /// <summary>ステージで使用できない機能を探す。</summary>
        private (ShaderSyntaxToken At, HlslCompilerSet Rejecting, string Message, bool IsBarrier)? Find(
            ShaderSyntaxNode node,
            string stage,
            HlslCompilerSet used,
            FunctionDeclarationSyntax function,
            Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls,
            HlslValueUse values)
        {
            if (node is IdentifierExpressionSyntax identifier)
            {
                return stage != Library && !Rules["GroupMemoryBarrier"].Stages.Contains(stage) && ReadsGroupShared(identifier) is { } rejecting && (rejecting & used) != 0
                    ? (identifier.DescendantTokens().First(), rejecting, $"groupshared の変数 '{identifier.Name}' は、スレッドグループを持つステージでしか使用できません", false)
                    : null;
            }

            InvocationExpressionSyntax call = (InvocationExpressionSyntax)node;
            string name = NameOf(call)!;
            ShaderSyntaxToken at = call.Target.DescendantTokens().Last();

            if (name == "Barrier")
            {
                return stage != Library && (FindBarrierStage(call, stage) ?? FindVaryingFlag(call)) is { } problem ? (at, HlslCompilerSet.Dxc, problem, true) : null;
            }

            Rule rule = RuleOf(name)!;

            return (stage == Library ? !rule.IsCheckedInLibrary : rule.Stages.Contains(stage))
                   || (rule.Rejecting & used) == 0
                   || (rule.IsPure && _unused.IsUnused(call, function.Body!))
                ? null
                : (at, rule.Rejecting, $"{(name == "HitObject" ? "dx::HitObject" : name)} を使用できるのは {string.Join("・", rule.Stages.Where(s => s != "node-thread").Select(StageRestrictedFeatureAnalyzer.StageName))}だけです", false);

            // 書き込むだけの変数は、コンパイラが取り除く。
            HlslCompilerSet? ReadsGroupShared(IdentifierExpressionSyntax variable)
            {
                if (_stages.Binder.ResolveName(variable) is not { Kind: DeclaredNameKind.Global })
                {
                    return null;
                }

                ExpressionSyntax value = variable;

                while (value.Parent is ElementAccessExpressionSyntax or MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax
                       && (value.Parent is not ElementAccessExpressionSyntax element || ReferenceEquals(element.Target, value)))
                {
                    value = (ExpressionSyntax)value.Parent;
                }

                return value.Parent switch
                {
                    InvocationExpressionSyntax { TargetName: { } called } atomic when called.StartsWith("Interlocked", StringComparison.Ordinal) && ReferenceEquals(atomic.ArgumentExpressions.FirstOrDefault(), value) => HlslCompilerSet.Both,
                    AssignmentExpressionSyntax assignment when ReferenceEquals(assignment.Left, value) => null,
                    PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax => null,
                    _ => values.IsOutput(value, function, calls) ? HlslCompilerSet.Dxc : null,
                };
            }
        }

        /// <summary>ステージによらない、<c>Barrier</c> の引数の誤りを報告する。</summary>
        private void CheckBarrier(InvocationExpressionSyntax call)
        {
            if (!compilation.IsReportable(call) || Describe(call) is not { } barrier)
            {
                return;
            }

            string? problem = barrier switch
            {
                _ when _stages.Types.TypeOf(call.ArgumentExpressions.First()) is { IsArray: false } value && IsUnsupportedObject(value.Name)
                    => $"Barrier には {value.Name} を渡せません。UAV かノードのレコードか、メモリの種類を渡してください",
                { Memory: { } memory } when memory is < 0 or > AllMemory
                    => "Barrier の第 1 引数には、0、ALL_MEMORY か、UAV_MEMORY・GROUP_SHARED_MEMORY・NODE_INPUT_MEMORY・NODE_OUTPUT_MEMORY の組み合わせを指定してください",
                { Flags: { } flags } when flags < 0 || flags > (HlslShaderModels.Of(program) is < 69 ? 7 : 15)
                    => "Barrier の第 2 引数には、0 か、GROUP_SYNC・GROUP_SCOPE・DEVICE_SCOPE (シェーダーモデル 6.9 以降は REORDER_SCOPE も) の組み合わせを指定してください",
                { Memory: 0, Flags: { } flags } when (flags & (GroupScope | DeviceScope)) != 0
                    => "Barrier の第 1 引数が 0 の場合は、GROUP_SCOPE と DEVICE_SCOPE を指定できません",
                { Memory: GroupSharedMemory, Flags: { } flags } when (flags & DeviceScope) != 0
                    => "GROUP_SHARED_MEMORY だけを指定した Barrier には、DEVICE_SCOPE を指定できません",
                { Record: { } record, Flags: { } flags } when (flags & DeviceScope) != 0 && record is not ("DispatchNodeInputRecord" or "RWDispatchNodeInputRecord")
                    => $"{record} を渡した Barrier には、DEVICE_SCOPE を指定できません",
                _ => null,
            };

            if (problem is not null)
            {
                _found.Add(call);
                _barriers.Report(call, call.Target.DescendantTokens().Last(), HlslCompilerSet.Dxc, problem);
            }
        }

        /// <summary>ステージで指定できない <c>Barrier</c> の引数を探す。</summary>
        private string? FindBarrierStage(InvocationExpressionSyntax call, string stage)
        {
            if (Describe(call) is not { } barrier)
            {
                return null;
            }

            bool hasGroup = Rules["GroupMemoryBarrier"].Stages.Contains(stage);
            int memory = barrier.Memory is AllMemory or null ? 0 : barrier.Memory.Value;
            int flags = barrier.Flags ?? 0;

            return (memory & GroupSharedMemory) != 0 && !hasGroup ? "GROUP_SHARED_MEMORY は、スレッドグループを持つステージでしか指定できません"
                : (memory & NodeMemory) != 0 && !stage.StartsWith("node", StringComparison.Ordinal) ? "NODE_INPUT_MEMORY と NODE_OUTPUT_MEMORY は、ノードシェーダーでしか指定できません"
                : (flags & (GroupSync | GroupScope)) != 0 && !hasGroup ? "GROUP_SYNC と GROUP_SCOPE は、スレッドグループを持つステージでしか指定できません"
                : (flags & ReorderScope) != 0 && stage != "raygeneration" ? "REORDER_SCOPE は、raygeneration シェーダーでしか指定できません"
                : null;
        }

        /// <summary><c>Barrier</c> の引数。定数でない引数は <see langword="null"/>。</summary>
        private (int? Memory, string? Record, int? Flags)? Describe(InvocationExpressionSyntax call)
        {
            if (call.ArgumentExpressions.ToArray() is not [{ } target, { } semantics])
            {
                return null;
            }

            string? type = _stages.Types.TypeOf(target) is { IsArray: false } value ? value.Name : null;
            string? record = HlslNodeObjects.Find(type) is null ? null : type;
            return (record is null ? FlagsOf(target) : null, record, FlagsOf(semantics));
        }

        /// <summary>UAV でないリソースとサンプラーと、ラスタライザー順序付きビューか。</summary>
        private static bool IsUnsupportedObject(string type)
        {
            string name = type.Split('<')[0];
            return name is "StructuredBuffer" or "ByteAddressBuffer" or "Buffer" or "ConstantBuffer" or "SamplerState" or "SamplerComparisonState"
                || name.StartsWith("Texture", StringComparison.Ordinal)
                || name.StartsWith("RasterizerOrdered", StringComparison.Ordinal);
        }

        /// <summary>実行時に決まる値を指定した <c>Barrier</c> の引数を探す。</summary>
        private string? FindVaryingFlag(InvocationExpressionSyntax call)
            => Describe(call) is { } barrier
               && call.ArgumentExpressions.ToArray() is [{ } memory, { } semantics]
               && ((barrier is { Memory: null, Record: null } && Varies(memory)) || (barrier.Flags is null && Varies(semantics)))
                ? "Barrier のメモリの種類と同期の範囲には、コンパイル時に決まる値を指定してください"
                : null;

        /// <summary>式の値が、実行時に決まると言い切れるか。</summary>
        private bool Varies(ExpressionSyntax expression) => expression switch
        {
            ParenthesizedExpressionSyntax parenthesized => Varies(parenthesized.Expression),
            BinaryExpressionSyntax { OperatorToken.Text: "|" or "+" } binary => (Varies(binary.Left) && FlagsOf(binary.Right) is not < 0) || (Varies(binary.Right) && FlagsOf(binary.Left) is not < 0),
            BinaryExpressionSyntax { OperatorToken.Text: "&" } binary => (Varies(binary.Left) && FlagsOf(binary.Right) is not (null or 0)) || (Varies(binary.Right) && FlagsOf(binary.Left) is not (null or 0)),
            ConditionalExpressionSyntax conditional => Varies(conditional.Condition) && FlagsOf(conditional.WhenTrue) is { } left && FlagsOf(conditional.WhenFalse) is { } right && left != right,
            ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax buffer } => _stages.Types.TypeOf(buffer) is { IsArray: false } type && type.Name.Contains("StructuredBuffer", StringComparison.Ordinal),
            IdentifierExpressionSyntax identifier => _stages.Constants.Evaluate(identifier) is null
                && _stages.Types.TypeOf(identifier) is { IsArray: false, Name: "uint" or "int" or "bool" or "uint32_t" or "int32_t" or "dword" }
                && _stages.Binder.ResolveName(identifier) is { Candidates: [{ Declarator: { } declarator }] } resolved
                && (resolved.Kind == DeclaredNameKind.Global
                    ? declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } && !declaration.HasModifier("static")
                    : declarator is ParameterSyntax { Semantics.Length: > 0 }),
            _ => false,
        };

        private int? FlagsOf(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return FlagsOf(parenthesized.Expression);

                case IdentifierExpressionSyntax identifier when BarrierFlags.TryGetValue(identifier.Name, out int flag) && _stages.Binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty:
                    return flag;

                case BinaryExpressionSyntax { OperatorToken.Text: "|" or "+" or "&" } binary:
                    return FlagsOf(binary.Left) is { } left && FlagsOf(binary.Right) is { } right
                        ? binary.OperatorToken.Text switch { "|" => left | right, "+" => left + right, _ => left & right }
                        : null;

                default:
                    return _stages.Constants.Evaluate(expression) is { IsInteger: true, Value: >= int.MinValue and <= int.MaxValue } constant ? (int)constant.Value : null;
            }
        }
    }

    /// <summary>規則を検索する名前。<c>dx::HitObject</c> の静的なメソッドは <c>HitObject</c>。</summary>
    private static string? NameOf(InvocationExpressionSyntax call) => call.Target switch
    {
        IdentifierExpressionSyntax identifier => identifier.Name,
        MemberAccessExpressionSyntax { Name: "MaybeReorderThread", Target: IdentifierExpressionSyntax { Name: "dx" } } => "MaybeReorderThread",
        MemberAccessExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "HitObject", Target: IdentifierExpressionSyntax { Name: "dx" } } } => "HitObject",
        _ => null,
    };

    /// <summary><c>[shader("node")]</c> の関数。</summary>
    internal static IEnumerable<(FunctionDeclarationSyntax Function, string Stage)> Nodes(ImmutableArray<FunctionDeclarationSyntax> functions)
        => functions.Where(f => HasShaderAttribute(f, "\"node\""))
            .Select(f => (f, f.Attributes.Any(a => a.Name.Equals("NodeLaunch", StringComparison.OrdinalIgnoreCase) && a.ArgumentTokens.Any(t => t.Text == "\"thread\"")) ? "node-thread" : "node"));

    private static bool HasShaderAttribute(FunctionDeclarationSyntax function, string? stage)
        => function.Attributes.Any(a => a.Name.Equals("shader", StringComparison.OrdinalIgnoreCase) && (stage is null || a.ArgumentTokens.Any(t => t.Text == stage)));

    /// <summary>ライブラリをコンパイルする場合に、ステージを指定せずに <c>export</c> を付けた関数。</summary>
    internal static IEnumerable<(FunctionDeclarationSyntax Function, string Stage)> Exported(AnalyzedProgram program, ImmutableArray<FunctionDeclarationSyntax> functions)
        => program.Unit.Target is { Stage: HlslShaderStage.Library }
            ? functions.Where(f => f.Parent is CompilationUnitSyntax && !HasShaderAttribute(f, null) && f.ModifierTokens.Any(m => m.Text == "export")).Select(f => (f, Library))
            : [];

    private static Rule? RuleOf(string name)
        => Rules.GetValueOrDefault(name)
           ?? (name.StartsWith("__builtin_LinAlg_", StringComparison.Ordinal) && GroupMatrixFunctions.Contains(name["__builtin_LinAlg_".Length..]) ? GroupMatrixRule : null);

    private static FrozenSet<string> Split(string stages) => stages.Split(' ').ToFrozenSet(StringComparer.Ordinal);

    private static FrozenDictionary<string, Rule> CreateRules()
    {
        Dictionary<string, Rule> rules = [];

        Add(Groups, "AllMemoryBarrier AllMemoryBarrierWithGroupSync DeviceMemoryBarrierWithGroupSync GroupMemoryBarrier GroupMemoryBarrierWithGroupSync", rejecting: HlslCompilerSet.Both);
        Add("pixel node-thread " + Groups, "QuadReadAcrossX QuadReadAcrossY QuadReadAcrossDiagonal QuadReadLaneAt QuadAny QuadAll");
        Add(Groups, "GetGroupWaveIndex GetGroupWaveCount", isPure: true, inLibrary: true);
        Add("raygeneration closesthit miss", "TraceRay");
        Add("raygeneration closesthit miss", "HitObject", inLibrary: true);
        Add("intersection", "ReportHit");
        Add("raygeneration closesthit miss callable", "CallShader");
        Add("anyhit", "IgnoreHit AcceptHitAndEndSearch", inLibrary: true);
        Add("raygeneration miss callable " + Hits, "DispatchRaysIndex DispatchRaysDimensions", isPure: true);
        Add("miss " + Hits, "WorldRayOrigin WorldRayDirection RayTMin RayTCurrent RayFlags", isPure: true);
        Add(Hits, "ObjectRayOrigin ObjectRayDirection PrimitiveIndex InstanceID InstanceIndex GeometryIndex HitKind "
            + "ObjectToWorld ObjectToWorld3x4 ObjectToWorld4x3 WorldToObject WorldToObject3x4 WorldToObject4x3", isPure: true);
        Add("anyhit closesthit", "ClusterID TriangleObjectPositions", isPure: true);
        Add("mesh", "SetMeshOutputCounts", inLibrary: true);
        Add("amplification", "DispatchMesh", inLibrary: true);
        Add("node node-thread", "GetRemainingRecursionLevels", isPure: true, inLibrary: true);
        Add("raygeneration", "MaybeReorderThread", inLibrary: true);
        Add("hull", "Process2DQuadTessFactorsAvg Process2DQuadTessFactorsMax Process2DQuadTessFactorsMin ProcessIsolineTessFactors ProcessQuadTessFactorsAvg ProcessQuadTessFactorsMax "
            + "ProcessQuadTessFactorsMin ProcessTriTessFactorsAvg ProcessTriTessFactorsMax ProcessTriTessFactorsMin", rejecting: HlslCompilerSet.Fxc);

        return rules.ToFrozenDictionary(StringComparer.Ordinal);

        void Add(string stages, string names, bool isPure = false, HlslCompilerSet rejecting = HlslCompilerSet.Dxc, bool inLibrary = false)
        {
            Rule rule = new(Split(stages), isPure, rejecting, inLibrary);

            foreach (string name in names.Split(' '))
            {
                rules.Add(name, rule);
            }
        }
    }
}
