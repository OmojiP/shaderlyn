using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Unity.Rules;

/// <summary>Unity に付属するコンパイラが対応していない機能を報告する (UN0305)。</summary>
/// <remarks>
/// 規則は Unity 2022.3・6.3・6.6 の実測による。測定していない 6.4・6.5 と、バージョンが不明な場合は、3 つのバージョンに共通する制限だけを検査する。
/// Vulkan の制限は、ラスタライズのステージとコンピュートシェーダーで測定した。
/// </remarks>
internal sealed class CompilerFeatureAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>Vulkan 向けのコンパイルで使用できない関数。値は、6.6 でも使用できないか。</summary>
    private static readonly FrozenDictionary<string, bool> VulkanFunctions = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["AddUint64"] = true,
        ["GetRenderTargetSampleCount"] = true,
        ["GetRenderTargetSamplePosition"] = true,
        ["InterlockedCompareStoreFloatBitwise"] = true,
        ["EvaluateAttributeCentroid"] = false,
        ["EvaluateAttributeAtSample"] = false,
        ["EvaluateAttributeSnapped"] = false,
        ["GetAttributeAtVertex"] = false,
        ["IsHelperLane"] = false,
        ["QuadAny"] = false,
        ["QuadAll"] = false,
        ["dot2add"] = false,
        ["dot4add_u8packed"] = false,
        ["dot4add_i8packed"] = false,
        ["WaveMatch"] = false,
        ["WaveMultiPrefixSum"] = false,
        ["WaveMultiPrefixProduct"] = false,
        ["WaveMultiPrefixCountBits"] = false,
        ["WaveMultiPrefixBitAnd"] = false,
        ["WaveMultiPrefixBitOr"] = false,
        ["WaveMultiPrefixBitXor"] = false,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Vulkan 向けのコンパイルで使用できない、リソースのメソッド。</summary>
    private static readonly FrozenSet<string> VulkanMethods = new[]
    {
        "GatherCmpGreen", "GatherCmpBlue", "GatherCmpAlpha", "InterlockedAdd64",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>6.3 以前で、Vulkan 向けのコンパイルで使用できない、リソースのメソッド。</summary>
    private static readonly FrozenSet<string> OldVulkanMethods = new[]
    {
        "InterlockedExchange64", "InterlockedCompareExchange64", "InterlockedCompareStore64",
        "InterlockedExchangeFloat", "InterlockedCompareExchangeFloatBitwise", "InterlockedCompareStoreFloatBitwise",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Vulkan でウェーブの命令を使用できるようにする <c>#pragma require</c> の値。</summary>
    private static readonly FrozenSet<string> WaveRequirements =
        new[] { "wavebasic", "wavevote", "waveballot", "wavemath", "waveshuffle", "quadshuffle" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>6.6 でだけ、Vulkan のウェーブの命令を使用できるようにする <c>#pragma require</c> の値。</summary>
    private static readonly FrozenSet<string> LatestWaveRequirements = new[] { "wavemultiprefix", "sparsetex" }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnityRuleDescriptors.UnsupportedCompilerFeature];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.Environment is not UnityHlslEnvironment environment)
        {
            return;
        }

        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in (IEnumerable<AnalyzedProgram>)[.. compilation.Programs, .. compilation.SymbolVariants])
        {
            if (program.Tree.Language is HlslLanguageOptions { CompileTargets: { IsDefaultOrEmpty: false } targets }
                && targets.Any(t => t.IsUsable && (t.Dialect.Compiler == HlslCompiler.Dxc || ShaderVariableAnalyzer.IsVulkan(t)))
                && !program.EntryPoints.IsDefaultOrEmpty)
            {
                new Check(compilation, program, environment.Options.VersionBand, reported).Run();
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private sealed class Check(ShaderCompilation compilation, AnalyzedProgram program, UnityVersionBand? band, ReportedLocations reported)
    {
        private readonly bool _isMeasuredOld = band is UnityVersionBand.Unity2022_3 or UnityVersionBand.Unity2023_2To6_3;
        private readonly HlslAggregateTypes _types = new(compilation, program);

        public void Run()
        {
            CheckUndeclared();

            if (program.Tree.Pragmas.Any(p => p.Name == "raytracing"))
            {
                return;
            }

            SpirvLimits limits = new(compilation, program, _types);
            ReportLimits(limits.InDeclarations(), SymbolCondition.Always);

            ImmutableArray<FunctionDeclarationSyntax> functions = [.. program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>()];
            HlslConstantEvaluator constants = new(compilation, program, _types) { FoldsIntrinsics = false };

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                SymbolCondition compiled = program.GetStageCondition(stage);
                (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
                    StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, compiled);
                Dictionary<FunctionDeclarationSyntax, SymbolCondition> paths = new(ReferenceEqualityComparer.Instance) { [entry] = SymbolCondition.Always };

                foreach (CalledFunction called in compilation.EnumerateCallees(entry, program))
                {
                    paths.TryAdd(called.Function, called.When);
                }

                CheckFrontFace(entry, stage, compiled);
                CheckOldConversions(reached, paths, constants, compiled);
                HlslValueUse use = new(compilation, program, constants, _types, entry);
                ReportLimits(limits.InEntry(entry, stage).Concat(limits.InUsedVariables(reached)), compiled);

                foreach (FunctionDeclarationSyntax function in reached)
                {
                    if (paths.TryGetValue(function, out SymbolCondition reaching))
                    {
                        // 組み込み関数とメソッドの呼び出しは、バージョンごとに確認した DescribeCall の表を優先する。
                        ReportLimits(
                            limits.InFunction(function, stage, constants).Where(l => !StageRestrictedFeatureAnalyzer.MayBeRemoved(l.Node, function.Body!, constants) && !(l.Node is InvocationExpressionSyntax call && DescribeCall(call) is not null)),
                            reaching.And(compiled));
                        CheckFxcConversion(function, calls, use, constants, reaching.And(compiled));
                    }

                    foreach (InvocationExpressionSyntax call in function.Body?.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>() ?? [])
                    {
                        if (DescribeCall(call) is { } message
                            && paths.TryGetValue(function, out SymbolCondition path)
                            && !StageRestrictedFeatureAnalyzer.MayBeRemoved(call, function.Body!, constants)
                            && !StageRestrictedFeatureAnalyzer.IsInBranchNotTaken(call, function, calls, () => compilation.GetExpressionTypeBinder(program)))
                        {
                            Report(call, call.GetLocation(), message, IsRejected(call), path.And(compiled));
                        }
                    }
                }
            }
        }

        /// <summary>DXC の Vulkan 向けのコンパイルで使用できない、ピクセルシェーダーの入力の <c>VFACE</c>。</summary>
        private void CheckFrontFace(FunctionDeclarationSyntax entry, HlslShaderStage stage, SymbolCondition compiled)
        {
            if (stage != HlslShaderStage.Pixel)
            {
                return;
            }

            foreach (EntryElement element in new EntrySemantics(compilation, program).SignaturesOf(entry, stage).Where(s => !s.IsOutput).SelectMany(s => s.Elements).Where(e => e.Name == "VFACE"))
            {
                Report(element.Semantic, element.Semantic.NameToken.GetLocation(), "DXC で Vulkan 向けにコンパイルする場合は、VFACE を使用できません (エラーになります)。bool 型の SV_IsFrontFace を使用してください。",
                    ShaderVariableAnalyzer.IsVulkanDxc, compiled.And(element.Condition));
            }
        }

        /// <summary>6.3 以前に付属する DXC が SPIR-V に変換できない、<c>uint8_t4_packed</c> などから浮動小数への変換と、<c>RasterizerOrderedByteAddressBuffer</c> の読み取り。</summary>
        private void CheckOldConversions(
            List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, SymbolCondition> paths, HlslConstantEvaluator constants, SymbolCondition compiled)
        {
            if (!_isMeasuredOld)
            {
                return;
            }

            PackedConversions packed = new(compilation, _types, band == UnityVersionBand.Unity2022_3);

            foreach (FunctionDeclarationSyntax function in reached)
            {
                foreach (ExpressionSyntax expression in function.Body?.DescendantNodesAndSelf().OfType<ExpressionSyntax>() ?? [])
                {
                    string? message = expression switch
                    {
                        not ParenthesizedExpressionSyntax when IsPacked(expression) && packed.IsConverted(expression, function) => PackedConversion(expression),
                        InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } method } when OrderedOf(method.Target) is { } owner
                            => Unavailable($"{owner} の {method.Name}"),
                        ElementAccessExpressionSyntax element when OrderedOf(element.Target) is { } owner && !IsReadableIn2022(element, owner)
                            => Unavailable($"{owner} の要素の読み書き"),
                        _ => null,
                    };

                    if (message is not null && paths.TryGetValue(function, out SymbolCondition path) && !StageRestrictedFeatureAnalyzer.MayBeRemoved(expression, function.Body!, constants))
                    {
                        Report(expression, expression.GetLocation(), message, ShaderVariableAnalyzer.IsVulkanDxc, path.And(compiled));
                    }
                }
            }

            bool IsPacked(ExpressionSyntax value) => _types.TypeOf(value) is { IsArray: false, Name: "int8_t4_packed" or "uint8_t4_packed" };

            string? OrderedOf(ExpressionSyntax value)
                => _types.TypeOf(value) is { IsArray: false } type && type.Name.StartsWith("RasterizerOrdered", StringComparison.Ordinal) ? type.Name : null;

            // 2022.3 は、添字が 1 つの要素の読み取りだけを変換できる。
            bool IsReadableIn2022(ElementAccessExpressionSyntax element, string owner)
                => band == UnityVersionBand.Unity2022_3 && owner is "RasterizerOrderedBuffer" or "RasterizerOrderedTexture1D" or "RasterizerOrderedStructuredBuffer"
                   && !(element.Ancestors().TakeWhile(a => a is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or AssignmentExpressionSyntax).OfType<AssignmentExpressionSyntax>().FirstOrDefault() is { } assignment
                        && assignment.Left.DescendantNodesAndSelf().Contains(element));

            string PackedConversion(ExpressionSyntax value) => Unavailable($"{_types.TypeOf(value)!.Value.Name} の変換") + "uint に型変換してから使用してください。";
        }

        /// <summary>FXC の出力を Vulkan 向けに変換できない、結果を使用する <c>double</c> の計算と、構造体の変数の中のテクスチャの読み取り。関数ごとに最初の 1 つを報告する。</summary>
        private void CheckFxcConversion(
            FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, HlslValueUse use, HlslConstantEvaluator constants, SymbolCondition path)
        {
            foreach (ExpressionSyntax expression in function.Body?.DescendantNodesAndSelf().OfType<ExpressionSyntax>() ?? [])
            {
                bool isDouble = expression switch
                {
                    CastExpressionSyntax cast => IsDouble(cast.Type.Name),
                    IdentifierExpressionSyntax or ElementAccessExpressionSyntax => _types.TypeOf(expression) is { IsArray: false } type && IsDouble(type.Name),
                    InvocationExpressionSyntax { TargetName: "asdouble" or "fma" } call => IsBuiltIn(call.TargetName),
                    LiteralExpressionSyntax literal => literal.Token.Text is [.., 'l' or 'L'] text && text.Contains('.', StringComparison.Ordinal),
                    _ => false,
                };

                if ((isDouble || IsTextureInGlobal(expression))
                    && use.IsOutput(expression, function, calls)
                    && !StageRestrictedFeatureAnalyzer.MayBeRemoved(expression, function.Body!, constants)
                    && !StageRestrictedFeatureAnalyzer.IsInBranchNotTaken(expression, function, calls, () => compilation.GetExpressionTypeBinder(program)))
                {
                    Report(expression, expression.GetLocation(), isDouble
                            ? "Vulkan では、FXC でコンパイルする場合に double の計算を使用できません (エラーになります)。float を使用するか、#pragma use_dxc を指定してください。"
                            : "Vulkan では、FXC でコンパイルする場合に、構造体の変数の中のテクスチャを使用できません (エラーになります)。テクスチャを構造体の外で宣言してください。",
                        t => ShaderVariableAnalyzer.IsVulkan(t) && t.Dialect.Compiler == HlslCompiler.Fxc, path);
                    return;
                }
            }

            bool IsTextureInGlobal(ExpressionSyntax expression)
                => expression is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax holder } texture } }
                   && _types.TypeOf(texture) is { } type && type.Name.StartsWith("Texture", StringComparison.Ordinal)
                   && compilation.GetExpressionTypeBinder(program).ResolveName(holder) is { Kind: DeclaredNameKind.Global }
                   && program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>().Any(d => !d.HasModifier("static") && d.Variables.Any(v => v.Name == holder.Name));

            static bool IsDouble(string type) => type is "double" or "double2" or "double3" or "double4";
        }

        /// <summary>呼び出しがエラーになるコンパイル先。サンプルの数と位置は FXC の Vulkan でも、サンプラーフィードバックは DX12 でも使用できない。</summary>
        private Func<HlslCompileTarget, bool> IsRejected(InvocationExpressionSyntax call)
            => call.TargetName is "GetRenderTargetSampleCount" or "GetRenderTargetSamplePosition" ? ShaderVariableAnalyzer.IsVulkan
                : IsLegacySampling(call) ? t => t.Dialect.Compiler == HlslCompiler.Dxc
                : IsFeedback(call) ? t => ShaderVariableAnalyzer.IsDirect3D(t) || ShaderVariableAnalyzer.IsVulkanDxc(t)
                : ShaderVariableAnalyzer.IsVulkanDxc;

        /// <summary><c>sampler</c> で宣言した変数を渡す <c>tex2D</c> など。Unity が DXC 向けに用意するのは、<c>sampler2D</c> などの型の変数を受け取るものだけ。</summary>
        private bool IsLegacySampling(InvocationExpressionSyntax call)
            => call.TargetName is { } name && (name.StartsWith("tex1D", StringComparison.Ordinal) || name.StartsWith("tex2D", StringComparison.Ordinal) || name.StartsWith("tex3D", StringComparison.Ordinal) || name.StartsWith("texCUBE", StringComparison.Ordinal))
               && call.ArgumentExpressions.FirstOrDefault() is IdentifierExpressionSyntax sampler && _types.TypeOf(sampler) is { IsArray: false, Name: "sampler" }
               && !compilation.GetFunctionDeclarations(name, program).Any(d => d.ParameterList.FirstOrDefault()?.Type.Name is "sampler" or "SamplerState");

        private static bool IsFeedback(InvocationExpressionSyntax call)
            => call.Target is MemberAccessExpressionSyntax { Name: var name } && name.StartsWith("WriteSamplerFeedback", StringComparison.Ordinal);

        /// <summary>公開されている DXC にあり、Unity に付属する DXC が宣言していない関数と、Vulkan でだけ宣言される関数。使用しない関数の中に書いただけでエラーになる。</summary>
        private void CheckUndeclared()
        {
            if (_isMeasuredOld)
            {
                foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
                {
                    foreach ((ShaderSyntaxToken token, string missing) in HlslMissingBuiltIns.NamesIn(node, program, compilation).Where(n => HlslMissingBuiltIns.Before1_9.Contains(n.Name) || HlslMissingBuiltIns.Before1_8.Contains(n.Name) || (band == UnityVersionBand.Unity2022_3 && HlslMissingBuiltIns.Before1_7.Contains(n.Name))))
                    {
                        Report(node, token.GetLocation(), $"{(missing == "dx" ? "dx:: で始まる名前" : missing + " ")}は、Unity に付属する DXC に存在しません。", t => t.Dialect.Compiler == HlslCompiler.Dxc, SymbolCondition.Always);
                    }
                }
            }

            if (band == UnityVersionBand.Unity2022_3)
            {
                foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
                {
                    if ((node is IncompleteDeclarationSyntax declaration ? declaration.Tokens : node is IncompleteStatementSyntax statement ? statement.Tokens : []) is [{ Text: "using" } keyword, _, { Text: "=" }, ..])
                    {
                        Report(node, keyword.GetLocation(), "using による型の別名は、Unity に付属する DXC で使用できません。typedef を使用してください。", t => t.Dialect.Compiler == HlslCompiler.Dxc, SymbolCondition.Always);
                    }
                }
            }

            foreach (ExpressionSyntax expression in program.Tree.Root.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
            {
                if (expression is MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "vk" }, DotToken.Kind: ShaderSyntaxKind.ColonColonToken } name)
                {
                    Report(name, name.GetLocation(), $"vk::{name.Name} は、DXC で Vulkan 向けにコンパイルする場合だけ使用できます。#if defined(SHADER_API_VULKAN) && defined(UNITY_COMPILER_DXC) などで分けてください。",
                        t => t.Dialect.Compiler == HlslCompiler.Fxc || ShaderVariableAnalyzer.IsDirect3D(t), SymbolCondition.Always);
                }
                else if (band == UnityVersionBand.Unity2022_3 && expression is MemberAccessExpressionSyntax { Name: "RawBufferLoad" or "RawBufferStore", Target: IdentifierExpressionSyntax { Name: "vk" } } raw)
                {
                    Report(raw, raw.GetLocation(), $"vk::{raw.Name} は、Unity に付属する DXC に存在しません。", ShaderVariableAnalyzer.IsVulkanDxc, SymbolCondition.Always);
                }
            }
        }

        private bool IsBuiltIn(string name) => compilation.GetFunctionDeclarations(name, program).IsEmpty;

        private string? DescribeCall(InvocationExpressionSyntax call)
        {
            if (call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } method)
            {
                if (_types.TypeOf(method.Target) is not { IsArray: false } owner || !IsResource(owner.Name))
                {
                    return null;
                }

                if (IsFeedback(call))
                {
                    return $"Unity は {owner.Name} の {method.Name} に対応していません (エラーになります)。";
                }

                if (VulkanMethods.Contains(method.Name) || (_isMeasuredOld && OldVulkanMethods.Contains(method.Name)))
                {
                    return Unavailable($"{owner.Name} の {method.Name}");
                }

                // 読み取りの状態を受け取る Load は、テクスチャと Buffer と、結果のメンバーをすぐに参照する場合は使用できる。
                return method.Name.StartsWith("Load", StringComparison.Ordinal) && call.ArgumentExpressions.Count() == 2 && call.Parent is not MemberAccessExpressionSyntax
                       && owner.Name is "StructuredBuffer" or "RWStructuredBuffer" or "ByteAddressBuffer" or "RWByteAddressBuffer"
                    ? Unavailable($"{owner.Name} の、読み取りの状態を受け取る {method.Name}")
                    : null;
            }

            // Unity のヘッダが同じ名前の関数を宣言するため、組み込み関数かどうかより先に調べる。
            if (IsLegacySampling(call))
            {
                return $"DXC でコンパイルする場合は、sampler で宣言した変数を {call.TargetName} に渡せません (エラーになります)。sampler2D など、次元の決まった型で宣言してください。";
            }

            if (call.TargetName is not { } name || !IsBuiltIn(name))
            {
                return null;
            }

            if (VulkanFunctions.TryGetValue(name, out bool everywhere) && (everywhere || _isMeasuredOld))
            {
                return Unavailable(name);
            }

            if (_isMeasuredOld && name.StartsWith("Interlocked", StringComparison.Ordinal)
                && call.ArgumentExpressions.FirstOrDefault() is { } destination && _types.TypeOf(destination) is { IsArray: false, Name: "float" })
            {
                return Unavailable($"float の {name}");
            }

            return (name.StartsWith("Wave", StringComparison.Ordinal) || name.StartsWith("Quad", StringComparison.Ordinal)) && !AllowsWaves()
                ? $"Vulkan で {name} を使用するには、#pragma require WaveBasic などが必要です (存在しない場合はエラーになります)。"
                : null;
        }

        private static string Unavailable(string feature) => $"Vulkan では {feature} を使用できません (エラーになります)。";

        private static bool IsResource(string type)
            => type.Contains("Texture", StringComparison.Ordinal) || type.Contains("Buffer", StringComparison.Ordinal);

        private bool AllowsWaves()
            => program.Tree.Pragmas.Where(p => p.Name == "require").SelectMany(p => p.Arguments).Select(a => a.Text.ToLowerInvariant())
                .Any(v => WaveRequirements.Contains(v) || (!_isMeasuredOld && LatestWaveRequirements.Contains(v)));

        /// <summary>DXC が SPIR-V に変換できない書き方を報告する。</summary>
        private void ReportLimits(IEnumerable<SpirvLimits.Limit> limits, SymbolCondition path)
        {
            // 確認していないバージョンでは、確認したすべてのバージョンで誤りになるものだけを報告する。
            SpirvVersions measured = band switch
            {
                UnityVersionBand.Unity2022_3 => SpirvVersions.Oldest,
                UnityVersionBand.Unity2023_2To6_3 => SpirvVersions.Previous,
                UnityVersionBand.Unity6_6OrLater => SpirvVersions.New,
                _ => SpirvVersions.AllUnity,
            };

            foreach (SpirvLimits.Limit limit in limits.Where(l => l.Versions.HasFlag(measured)))
            {
                Report(limit.Node, limit.At, "Vulkan では、" + limit.Message, ShaderVariableAnalyzer.IsVulkanDxc, path);
            }
        }

        private void Report(ShaderSyntaxNode node, Location? location, string message, Func<HlslCompileTarget, bool> isRejected, SymbolCondition path)
        {
            if (location is null || !compilation.IsReportable(node))
            {
                return;
            }

            HlslCompileTarget[] targets = [.. CompileTargets.Reaching(compilation, node, program).Where(isRejected)];

            if (targets.Length == 0)
            {
                return;
            }

            SymbolCondition when = path.And(targets.Aggregate(SymbolCondition.Never, (c, t) => c.Or(t.Condition)));

            if (!when.IsUnknown && compilation.GetConditionMap().IsPossible(when.And(compilation.GetEffectiveCondition(node, program))))
            {
                reported.AddConditional(program, node, when, UnityRuleDescriptors.UnsupportedCompilerFeature, location, message, condition => [ConditionalReports.Describe(condition) + message]);
            }
        }
    }
}
