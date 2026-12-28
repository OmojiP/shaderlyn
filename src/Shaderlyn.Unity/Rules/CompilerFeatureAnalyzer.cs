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
/// Vulkan の制限は、ラスタライズのステージだけで測定した。
/// </remarks>
internal sealed class CompilerFeatureAnalyzer : SemanticRuleAnalyzer
{
    private const int MaxDepth = 8;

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

            if (program.Tree.Pragmas.Any(p => p.Name is "kernel" or "raytracing"))
            {
                return;
            }

            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                CheckMatrices(declaration);
                CheckMixedStructure(declaration);

                if (declaration is ConstantBufferDeclarationSyntax buffer)
                {
                    CheckPackOffsets(buffer);
                }
            }

            ImmutableArray<FunctionDeclarationSyntax> functions = [.. program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>()];
            HlslConstantEvaluator constants = new(compilation, program, _types);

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

                HlslValueUse use = new(compilation, program, constants, _types, entry);

                foreach (FunctionDeclarationSyntax function in reached)
                {
                    if (paths.TryGetValue(function, out SymbolCondition reaching))
                    {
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
                : IsFeedback(call) ? t => ShaderVariableAnalyzer.IsDirect3D(t) || (_isMeasuredOld && ShaderVariableAnalyzer.IsVulkanDxc(t))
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
            foreach (ExpressionSyntax expression in program.Tree.Root.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
            {
                if (expression is MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "vk" }, DotToken.Kind: ShaderSyntaxKind.ColonColonToken } name)
                {
                    Report(name, name.GetLocation(), $"vk::{name.Name} は、DXC で Vulkan 向けにコンパイルする場合だけ使用できます。#if defined(SHADER_API_VULKAN) && defined(UNITY_COMPILER_DXC) などで分けてください。",
                        t => t.Dialect.Compiler == HlslCompiler.Fxc || ShaderVariableAnalyzer.IsDirect3D(t), SymbolCondition.Always);
                }
                else if (expression is InvocationExpressionSyntax call && (call.TargetName == "isnormal" || (call.TargetName is "QuadAny" or "QuadAll" && band == UnityVersionBand.Unity2022_3)) && IsBuiltIn(call.TargetName!))
                {
                    Report(call, call.GetLocation(), $"{call.TargetName} は、Unity に付属する DXC に存在しません。", t => t.Dialect.Compiler == HlslCompiler.Dxc, SymbolCondition.Always);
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

        /// <summary>関数の外で宣言した、整数か真偽値の行列。使用しない変数でもエラーになる。</summary>
        private void CheckMatrices(DeclarationSyntax declaration)
        {
            IEnumerable<VariableDeclarationSyntax> variables = declaration switch
            {
                ConstantBufferDeclarationSyntax buffer => buffer.Fields,
                VariableDeclarationSyntax variable when !variable.HasModifier("groupshared") => [variable],
                _ => [],
            };

            foreach (VariableDeclarationSyntax variable in variables.Where(v => !v.HasModifier("static")))
            {
                bool holdsElements = variable.Type.Name is "StructuredBuffer" or "RWStructuredBuffer" or "ConstantBuffer" or "AppendStructuredBuffer" or "ConsumeStructuredBuffer";
                string? type = holdsElements
                    ? variable.Type.TemplateArguments is [.., { Kind: ShaderSyntaxKind.IdentifierToken } element] ? element.Text : null
                    : variable.Type.Name;

                if (type is not null && FindMatrix(type, variable.HasModifier("row_major"), 0) is { } matrix)
                {
                    Report(variable, variable.Variables.FirstOrDefault()?.NameToken.GetLocation(),
                        $"Vulkan では、関数の外で宣言した変数に {matrix} の行列を使用できません (Unity に付属する DXC でエラーになります)。row_major を付けるか、ベクトルの配列で宣言してください。",
                        ShaderVariableAnalyzer.IsVulkanDxc, SymbolCondition.Always);
                }
            }
        }

        /// <summary>型か、構造体のフィールドに含まれる、列優先の整数か真偽値の行列。</summary>
        private string? FindMatrix(string type, bool isRowMajor, int depth)
        {
            if (compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
            {
                return !isRowMajor && shape is { Kind: ShaderNumericKind.Matrix, Rows: > 1, Columns: > 1, BaseName: "int" or "uint" or "bool" or "int64_t" or "uint64_t" } ? type : null;
            }

            return depth < MaxDepth && program.Structs.Where(s => s.Name == type).ToArray() is [{ } structure]
                ? structure.Fields.Where(f => !f.HasModifier("static")).Select(f => FindMatrix(f.Type.Name, f.HasModifier("row_major"), depth + 1)).FirstOrDefault(m => m is not null)
                : null;
        }

        /// <summary>リソースと数値の両方を持つ構造体の変数。使用しない変数でもエラーになる。</summary>
        private void CheckMixedStructure(DeclarationSyntax declaration)
        {
            if (declaration is not VariableDeclarationSyntax variable || variable.HasModifier("static") || variable.HasModifier("groupshared")
                || program.Structs.Where(s => s.Name == variable.Type.Name).ToArray() is not [{ } structure])
            {
                return;
            }

            VariableDeclarationSyntax[] fields = [.. structure.Fields.Where(f => !f.HasModifier("static"))];

            if (fields.Any(f => compilation.TypeSystem.TryDescribeNumeric(f.Type.Name, out _))
                && fields.Any(f => f.Type.Name.StartsWith("Texture", StringComparison.Ordinal) || f.Type.Name is "SamplerState" or "SamplerComparisonState"))
            {
                Report(variable, variable.Variables.FirstOrDefault()?.NameToken.GetLocation(),
                    $"Vulkan では、テクスチャかサンプラーと数値の両方を持つ構造体 '{variable.Type.Name}' の変数を、関数の外で宣言できません (Unity に付属する DXC でエラーになります)。",
                    ShaderVariableAnalyzer.IsVulkanDxc, SymbolCondition.Always);
            }
        }

        /// <summary>宣言した順に並んでいない <c>packoffset</c>。Vulkan では、範囲が重ならなくてもエラーになる。</summary>
        private void CheckPackOffsets(ConstantBufferDeclarationSyntax buffer)
        {
            int previous = -1;

            foreach (VariableDeclaratorSyntax variable in buffer.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables))
            {
                if (variable.Semantics.LastOrDefault(s => s.HasArguments && s.Name == "packoffset") is not { } annotation
                    || PositionOf(string.Concat(annotation.ArgumentTokens.Select(t => t.Text))) is not { } position)
                {
                    continue;
                }

                if (position <= previous && compilation.GetConditionMap().GetCondition(variable).IsAlways)
                {
                    Report(annotation, annotation.GetLocation(),
                        "Vulkan では、packoffset を宣言した順に小さい位置から並べる必要があります (Unity に付属する DXC でエラーになります)。",
                        ShaderVariableAnalyzer.IsVulkanDxc, SymbolCondition.Always);
                }

                previous = Math.Max(previous, position);
            }
        }

        /// <summary><c>c1.y</c> の位置 (成分の数)。</summary>
        private static int? PositionOf(string text)
        {
            string[] parts = text.Split('.');

            return parts[0] is ['c', .. var number] && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int register)
                ? (register * 4) + (parts.Length > 1 && parts[1].Length > 0 ? Math.Max(0, "xyzwrgba".IndexOf(parts[1][0], StringComparison.Ordinal)) % 4 : 0)
                : null;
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
