using System.Collections.Immutable;
using System.Text.RegularExpressions;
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

/// <summary>Unity が値を設定できないシェーダーの変数を報告する (サンプラーの名前は UN0302、構造体・Texture1D・tbuffer・double などは UN0304)。</summary>
/// <remarks>
/// 規則は Unity 2022.3・6.3・6.6 の実測による。Unity は、コンパイラの出力に残った変数だけを検査するので、使用が確実な変数だけを対象にする。
/// 構造体・Texture1D・tbuffer は DX11 と DX12 で、<c>double</c> と 0 以外のレジスタースペースは Vulkan で、エラーになる。
/// </remarks>
internal sealed partial class ShaderVariableAnalyzer : SemanticRuleAnalyzer
{
    private const int MaxDepth = 8;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [UnityRuleDescriptors.UnrecognizedSampler, UnityRuleDescriptors.UnsupportedShaderVariable];

    /// <summary>検査する変数 1 つ。</summary>
    /// <param name="Variable">変数。</param>
    /// <param name="Declaration">変数の宣言か、変数を含む定数バッファ。</param>
    /// <param name="Descriptor">報告するルール。</param>
    /// <param name="Message">報告する文。サンプラーは、使用するテクスチャが決まってから判定するので <see langword="null"/>。</param>
    /// <param name="IsRejected">コンパイル先でエラーになるか。</param>
    private sealed record Candidate(VariableDeclaratorSyntax Variable, ShaderSyntaxNode Declaration, DiagnosticDescriptor Descriptor, string? Message, Func<HlslCompileTarget, bool> IsRejected);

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
            if (program.Tree.Language is HlslLanguageOptions)
            {
                AnalyzeProgram(compilation, program, environment.Options.VersionBand, reported);
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private static void AnalyzeProgram(ShaderCompilation compilation, AnalyzedProgram program, UnityVersionBand? band, ReportedLocations reported)
    {
        ImmutableArray<FunctionDeclarationSyntax> functions = [.. program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>()];
        HlslAggregateTypes types = new(compilation, program);
        HlslConstantEvaluator constants = new(compilation, program, types);
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        ConditionMapView conditions = new(compilation, program);

        foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
        {
            ImmutableArray<Candidate> candidates = [.. FindCandidates(compilation, program, stage == HlslShaderStage.Compute, band).Where(c => compilation.IsReportable(c.Variable))];

            if (candidates.IsEmpty)
            {
                continue;
            }

            SymbolCondition compiled = program.GetStageCondition(stage);
            (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
                StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, compiled);
            Dictionary<FunctionDeclarationSyntax, SymbolCondition> paths = new(ReferenceEqualityComparer.Instance) { [entry] = SymbolCondition.Always };

            foreach (CalledFunction called in compilation.EnumerateCallees(entry, program))
            {
                paths.TryAdd(called.Function, called.When);
            }

            HlslValueUse use = new(compilation, program, constants, types, entry);
            ILookup<string, (IdentifierExpressionSyntax Identifier, FunctionDeclarationSyntax Function)> references = reached
                .SelectMany(f => (f.Body?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>() ?? []).Select(i => (Identifier: i, Function: f)))
                .Where(r => compiled.IsAlways || conditions.IsPossible(r.Identifier, compiled))
                .ToLookup(r => r.Identifier.Name, StringComparer.Ordinal);

            foreach (Candidate candidate in candidates)
            {
                string? message = candidate.Message;
                Func<HlslCompileTarget, bool> isRejected = candidate.IsRejected;

                if (message is null)
                {
                    (message, bool fxcOnly) = DescribeSampler(candidate.Variable.Name, references, program);

                    if (message is null)
                    {
                        continue;
                    }

                    isRejected = t => !fxcOnly || t.Dialect.Compiler == HlslCompiler.Fxc;
                }

                foreach ((IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function) in references[candidate.Variable.Name].Concat(FindCopies(candidate.Variable.Name).SelectMany(copy => references[copy])))
                {
                    if (!paths.TryGetValue(function, out SymbolCondition path)
                        // 構造体の宣言に続けて宣言した変数は、名前の解決では見つからない。
                        || !(binder.ResolveName(identifier).Kind is var kind && (kind == DeclaredNameKind.Global || (kind == DeclaredNameKind.NotFound && candidate.Declaration is StructDeclarationSyntax)))
                        || !IsUsed(identifier, function, 0)
                        || !CompileTargets.Reaching(compilation, identifier, program).Any(t => t.IsUsable && isRejected(t))
                        || !CompileTargets.Reaching(compilation, candidate.Declaration, program).Any(t => t.IsUsable && isRejected(t)))
                    {
                        continue;
                    }

                    SymbolCondition when = path.And(compilation.GetEffectiveCondition(identifier, program));

                    if (when.IsUnknown || !compilation.GetConditionMap().IsPossible(when.And(compiled)) || candidate.Variable.NameToken.GetLocation() is not { } location)
                    {
                        continue;
                    }

                    reported.AddConditional(program, candidate.Declaration, when, candidate.Descriptor, location, message, condition => [ConditionalReports.Describe(condition) + message]);
                }
            }

            // 変数の値をそのまま初期値にした、書き換えない static の変数 (static Light s = _Light;)。
            IEnumerable<string> FindCopies(string name)
                => program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>()
                    .Where(d => d.HasModifier("static") && compilation.GetEffectiveCondition(d, program).IsAlways)
                    .SelectMany(d => d.Variables)
                    .Where(v => v.Initializer is IdentifierExpressionSyntax value && value.Name == name && !references[v.Name].Any(r => IsWritten(r.Identifier)))
                    .Select(v => v.Name);

            static bool IsWritten(IdentifierExpressionSyntax identifier)
                => identifier.Ancestors().Any(a => (a is AssignmentExpressionSyntax assignment && ReferenceEquals(HlslWrite.RootOf(assignment.Left), identifier)) || a is InvocationExpressionSyntax);

            // 仮引数に渡す場合は、呼び出す関数の中で使用されるかを調べる。
            bool IsUsed(IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function, int depth)
            {
                if (RegisterRangeAnalyzer.IsUsed(identifier, function, calls, use, constants))
                {
                    return true;
                }

                if (depth >= MaxDepth || identifier.Parent is not InvocationExpressionSyntax { Target: IdentifierExpressionSyntax } call)
                {
                    return false;
                }

                int index = call.ArgumentExpressions.ToList().FindIndex(a => ReferenceEquals(a, identifier));

                return index >= 0
                    && compilation.ResolveCall(call, program).Declaration is { Body: { } body } callee
                    && index < callee.ParameterList.Count()
                    && body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
                        .Any(i => i.Name == callee.ParameterList.ElementAt(index).Name && binder.ResolveName(i) is { Kind: DeclaredNameKind.Local } && IsUsed(i, callee, depth + 1));
            }
        }
    }

    /// <summary>関数の外で宣言した変数のうち、検査が必要なもの。</summary>
    private static IEnumerable<Candidate> FindCandidates(ShaderCompilation compilation, AnalyzedProgram program, bool isCompute, UnityVersionBand? band)
    {
        foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
        {
            if (declaration is ConstantBufferDeclarationSyntax buffer)
            {
                bool isTexture = buffer.Keyword.Text == "tbuffer";

                foreach ((VariableDeclarationSyntax field, VariableDeclaratorSyntax variable) in buffer.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables.Select(v => (f, v))))
                {
                    if (HasOtherSpace(buffer.Semantics))
                    {
                        yield return OtherSpace(variable, buffer, buffer.Name);
                    }

                    if (isTexture)
                    {
                        yield return TextureBuffer(variable, buffer, "tbuffer");
                    }
                    else if (!buffer.Name.StartsWith("UnityInstancing", StringComparison.Ordinal) && IsNumericStructure(field.Type.Name, 0))
                    {
                        yield return Structure(variable, buffer);
                    }
                    else if (LargeScalar(field) is { } fieldType)
                    {
                        yield return Large(variable, buffer, fieldType);
                    }
                }

                continue;
            }

            if (declaration is StructDeclarationSyntax inline && !inline.Modifiers.Any(m => m.Text is "static" or "groupshared") && IsNumeric(inline, 0))
            {
                foreach (VariableDeclaratorSyntax variable in inline.Declarators.Select(d => d.ToNodeOrToken().Node).OfType<VariableDeclaratorSyntax>())
                {
                    yield return Structure(variable, inline);
                }

                continue;
            }

            if (declaration is not VariableDeclarationSyntax variables || variables.HasModifier("static") || variables.HasModifier("groupshared"))
            {
                continue;
            }

            foreach (VariableDeclaratorSyntax variable in variables.Variables)
            {
                if (HasOtherSpace(variable.Semantics))
                {
                    yield return OtherSpace(variable, variables, variable.Name);
                }

                switch (variables.Type.Name)
                {
                    // tex2D に渡す sampler は、テクスチャと一体で宣言したものなので、使用の判定で除く。
                    case "SamplerState" or "SamplerComparisonState" or "sampler":
                        yield return new Candidate(variable, variables, UnityRuleDescriptors.UnrecognizedSampler, null, _ => true);
                        break;

                    case "Texture1D" or "Texture1DArray" when !isCompute:
                        yield return new Candidate(variable, variables, UnityRuleDescriptors.UnsupportedShaderVariable,
                            $"Unity は、{variables.Type.Name} の '{variable.Name}' にテクスチャを設定できません (DX11・DX12 でエラーになります)。高さが 1 の Texture2D を使用してください。", IsDirect3D);
                        break;

                    case "TextureBuffer":
                        yield return TextureBuffer(variable, variables, "TextureBuffer");
                        break;

                    case "ConstantBuffer" when variables.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } element] && IsNumericStructure(element.Text, 0):
                        yield return Structure(variable, variables);
                        break;

                    case var name when IsNumericStructure(name, 0):
                        yield return Structure(variable, variables);
                        break;

                    case var _ when LargeScalar(variables) is { } type:
                        yield return Large(variable, variables, type);
                        break;
                }
            }
        }

        // ラスタライズのステージでは、6.6 からエラーにならない。コンピュートシェーダーでは、FXC でコンパイルする場合だけエラーになる。
        Candidate Structure(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Unity は、構造体の変数 '{variable.Name}' に値を設定できません (DX11・DX12 でエラーになります)。メンバーを 1 つずつ定数バッファに宣言するか、StructuredBuffer を使用してください。",
                t => IsDirect3D(t) && (isCompute ? t.Dialect.Compiler == HlslCompiler.Fxc : band is UnityVersionBand.Unity2022_3 or UnityVersionBand.Unity2023_2To6_3));

        // 64 ビットの値を定数バッファに置けるのは、DX11・DX12 のラスタライズのステージと、DXC のコンピュートシェーダー。
        Candidate Large(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string type)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Unity は、{type} の変数 '{variable.Name}' に値を設定できません ({(isCompute ? "FXC のコンピュートシェーダー" : "Vulkan")}でエラーになります)。{(type.StartsWith("double", StringComparison.Ordinal) ? "float" : "uint2 など、32 ビットの整数")}で宣言してください。",
                t => isCompute ? IsDirect3D(t) && t.Dialect.Compiler == HlslCompiler.Fxc : IsVulkanDxc(t));

        // コンピュートシェーダーの Vulkan は測定していない。
        bool HasOtherSpace(IEnumerable<SemanticSyntax> annotations)
            => !isCompute && annotations.Any(s => s.HasArguments && s.Name == "register"
                                                 && s.ArgumentTokens.LastOrDefault()?.Text is { } space && space.StartsWith("space", StringComparison.Ordinal) && space != "space0");

        static Candidate OtherSpace(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string name)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Vulkan では、0 以外のレジスタースペースを指定した '{name}' を使用できません (エラーになります)。space の指定を削除してください。", IsVulkanDxc);

        string? LargeScalar(VariableDeclarationSyntax declaration)
            => compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out ShaderNumericShape shape)
               && shape.Kind != ShaderNumericKind.Matrix && shape.BaseName is "double" or "int64_t" or "uint64_t"
                ? declaration.Type.Name
                : null;

        static Candidate TextureBuffer(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string kind)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Unity は {kind} に対応していません (DX11・DX12 でエラーになります)。'{variable.Name}' を cbuffer に宣言するか、StructuredBuffer を使用してください。", IsDirect3D);

        // 数値のメンバーだけを持つ構造体か。
        bool IsNumericStructure(string name, int depth)
            => program.Structs.Where(s => s.Name == name).ToArray() is [{ } structure] && IsNumeric(structure, depth);

        bool IsNumeric(StructDeclarationSyntax structure, int depth)
            => depth < MaxDepth
               && (structure.BaseTypeName is { } parent ? IsNumericStructure(parent, depth + 1) : structure.Fields.Any())
               && structure.Fields.All(f => f.HasModifier("static") || compilation.TypeSystem.TryDescribeNumeric(f.Type.Name, out _) || IsNumericStructure(f.Type.Name, depth + 1));
    }

    /// <summary>DX11 か DX12 のコンパイル先か。</summary>
    internal static bool IsDirect3D(HlslCompileTarget target)
        => target.Platform == UnityGraphicsApis.GetName(UnityGraphicsApi.Direct3D11) || target.Platform == UnityGraphicsApis.GetName(UnityGraphicsApi.Direct3D12);

    /// <summary>Vulkan のコンパイル先か。</summary>
    internal static bool IsVulkan(HlslCompileTarget target) => target.Platform == UnityGraphicsApis.GetName(UnityGraphicsApi.Vulkan);

    /// <summary>DXC でコンパイルする Vulkan のコンパイル先か。</summary>
    internal static bool IsVulkanDxc(HlslCompileTarget target) => IsVulkan(target) && target.Dialect.Compiler == HlslCompiler.Dxc;

    /// <summary>サンプラーの名前を Unity が認識しない理由。認識する場合は <see langword="null"/>。</summary>
    /// <remarks>
    /// <c>sampler</c> か <c>sampler_</c> の後ろが、同じステージで使用するテクスチャの名前と一致する (大文字と小文字を区別する) か、
    /// フィルターとラップの指定を含む (区別しない) 場合に認識する。FXC では、配列のテクスチャの名前とは一致しない。
    /// </remarks>
    private static (string? Message, bool FxcOnly) DescribeSampler(
        string name, ILookup<string, (IdentifierExpressionSyntax Identifier, FunctionDeclarationSyntax Function)> references, AnalyzedProgram program)
    {
        bool fxcOnly = false;

        foreach (string prefix in (ReadOnlySpan<string>)["sampler_", "sampler"])
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length && references.Contains(name[prefix.Length..]))
            {
                string texture = name[prefix.Length..];
                fxcOnly = program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>().SelectMany(d => d.Variables).Where(v => v.Name == texture).ToArray() is [{ IsArray: true }];

                if (!fxcOnly)
                {
                    return (null, false);
                }
            }
        }

        string lower = name.ToLowerInvariant();
        string remaining = lower.Replace("trilinear", " ", StringComparison.Ordinal);
        int filters = (remaining.Length != lower.Length ? 1 : 0)
                      + (remaining.Contains("linear", StringComparison.Ordinal) ? 1 : 0)
                      + (remaining.Contains("point", StringComparison.Ordinal) ? 1 : 0);
        string[] wraps = [.. WrapMode().Matches(lower).Select(m => m.Groups["mode"].Value).Distinct()];
        string subject = $"サンプラー '{name}' ";

        if (filters == 0 || wraps.Length == 0)
        {
            return ($"{subject}の名前を Unity が認識しないため、コンパイルに失敗します。同じステージで使用するテクスチャの名前に sampler を付けた名前 (sampler_MainTex など) か、"
                    + "フィルター (point・linear・trilinear) とラップ (clamp・repeat・mirror・mirrorOnce) を含む名前 (sampler_LinearClamp など) にしてください。", fxcOnly);
        }

        if (filters > 1)
        {
            return ($"{subject}の名前に、フィルターの指定が 2 つ以上あります。point・linear・trilinear のうち 1 つだけを書いてください。", fxcOnly);
        }

        string[] whole = [.. WrapMode().Matches(lower).Where(m => m.Groups["axis"].Length == 0).Select(m => m.Groups["mode"].Value).Distinct()];

        if (whole.Contains("clamp") && whole.Length > 1)
        {
            return ($"{subject}の名前に、ラップの指定 {string.Join("・", whole)} が同時にあります。1 つだけを書くか、clampU_repeatV のように軸ごとに書いてください。", fxcOnly);
        }

        if (Anisotropy().Match(lower) is { Success: true } anisotropy && anisotropy.Groups["value"].Value is not ("2" or "4" or "8" or "16"))
        {
            return ($"{subject}の名前の異方性フィルターの指定が正しくありません。aniso2・aniso4・aniso8・aniso16 のどれかを書いてください。", fxcOnly);
        }

        return (null, false);
    }

    [GeneratedRegex("(?<mode>mirroronce|mirror|clamp|repeat)(?<axis>[uvw]?)")]
    private static partial Regex WrapMode();

    [GeneratedRegex("aniso(?<value>[0-9]*)")]
    private static partial Regex Anisotropy();

    /// <summary>木の中のノードが、ある構成に存在しうるかを判定する。</summary>
    private readonly record struct ConditionMapView(ShaderCompilation Compilation, AnalyzedProgram Program)
    {
        public bool IsPossible(ShaderSyntaxNode node, SymbolCondition configuration)
            => Compilation.GetConditionMap().IsPossible(Compilation.GetEffectiveCondition(node, Program).And(configuration));
    }
}
