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
    /// <param name="Member">構造体の変数の中のサンプラーとテクスチャを検査する場合の、メンバーの名前。</param>
    /// <param name="IsBroken">使用する位置で結果が変わる場合の、エラーになる使用か。</param>
    private sealed record Candidate(
        VariableDeclaratorSyntax Variable, ShaderSyntaxNode Declaration, DiagnosticDescriptor Descriptor, string? Message, Func<HlslCompileTarget, bool> IsRejected, string? Member = null,
        Func<IdentifierExpressionSyntax, bool>? IsBroken = null);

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
            ImmutableArray<Candidate> candidates = [.. FindCandidates(compilation, program, constants, stage == HlslShaderStage.Compute, band).Where(c => compilation.IsReportable(c.Variable))];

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

            ReachThroughInitialValues(reached, calls, paths);
            HlslValueUse use = new(compilation, program, constants, types, entry);
            ILookup<string, (IdentifierExpressionSyntax Identifier, FunctionDeclarationSyntax Function)> references = reached
                .SelectMany(f => (f.Body?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>() ?? []).Select(i => (Identifier: i, Function: f)))
                .Where(r => compiled.IsAlways || conditions.IsPossible(r.Identifier, compiled))
                .ToLookup(r => r.Identifier.Name, StringComparer.Ordinal);

            // [clipplanes(…)] に書いた値は、必ず使用される。
            HashSet<string> clipped = [.. entry.Attributes.Where(a => a.Is("clipplanes")).SelectMany(a => a.ArgumentTokens).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text)];

            foreach (Candidate candidate in candidates)
            {
                string? message = candidate.Message;
                Func<HlslCompileTarget, bool> isRejected = candidate.IsRejected;

                if (message is null)
                {
                    (message, bool fxcOnly) = DescribeSampler(candidate.Member is { } member ? $"{candidate.Variable.Name}.{member}" : candidate.Variable.Name, references, program);

                    if (message is null)
                    {
                        continue;
                    }

                    isRejected = t => !fxcOnly || t.Dialect.Compiler == HlslCompiler.Fxc;
                }

                if (clipped.Contains(candidate.Variable.Name) && entry.Attributes.FirstOrDefault(a => a.Is("clipplanes")) is { } planes
                    && CompileTargets.Reaching(compilation, planes, program).Any(t => t.IsUsable && isRejected(t))
                    && candidate.Variable.NameToken.GetLocation() is { } declaredAt)
                {
                    reported.AddConditional(program, candidate.Declaration, SymbolCondition.Always, candidate.Descriptor, declaredAt, message, condition => [ConditionalReports.Describe(condition) + message]);
                    continue;
                }

                foreach ((IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function) in references[candidate.Variable.Name].Concat(FindCopies(candidate.Variable.Name).SelectMany(copy => references[copy.Name].Where(r => copy.Field is null || IsFieldAccess(r.Identifier, copy.Field)))))
                {
                    if ((candidate.Member ?? (candidate.Variable.Name != identifier.Name ? FieldOfCopy(identifier) : null)) is { } accessed && !IsMemberUsed(identifier, function, accessed))
                    {
                        continue;
                    }

                    if (candidate.IsBroken?.Invoke(identifier) == false)
                    {
                        continue;
                    }

                    if (!paths.TryGetValue(function, out SymbolCondition path)
                        // 構造体の宣言に続けて宣言した変数は、名前の解決では見つからない。
                        || !(binder.ResolveName(identifier).Kind is var kind && (kind == DeclaredNameKind.Global || (kind == DeclaredNameKind.NotFound && (candidate.Declaration is StructDeclarationSyntax || candidate.Variable.Name != identifier.Name))))
                        || (candidate.Member is null && (candidate.Variable.Name == identifier.Name || FieldOfCopy(identifier) is null) && !IsUsed(identifier, function, 0))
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
            // 構造体の変数の初期化子に書いた場合は、対応するフィールドの名前も返す。
            IEnumerable<(string Name, string? Field)> FindCopies(string name)
            {
                foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations.Where(d => compilation.GetEffectiveCondition(d, program).IsAlways))
                {
                    (IEnumerable<VariableDeclaratorSyntax> variables, StructDeclarationSyntax? structure) = declaration switch
                    {
                        VariableDeclarationSyntax plain when plain.HasModifier("static") => (plain.Variables, program.Structs.Where(s => s.Name == plain.Type.Name).ToArray() is [{ } single] ? single : null),
                        StructDeclarationSyntax inline when inline.Modifiers.Any(m => m.Text == "static") => (inline.Declarators.Select(d => d.ToNodeOrToken().Node).OfType<VariableDeclaratorSyntax>(), inline),
                        _ => ([], null),
                    };

                    foreach (VariableDeclaratorSyntax variable in variables.Where(v => !references[v.Name].Any(r => IsWritten(r.Identifier))))
                    {
                        if (variable.Initializer is { } value && Unwrap(value) is IdentifierExpressionSyntax whole && whole.Name == name)
                        {
                            yield return (variable.Name, null);
                        }
                        else if (variable is { IsArray: false, Initializer: InitializerListExpressionSyntax list } && structure is { BaseTypeName: null })
                        {
                            ExpressionSyntax[] values = [.. list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()];
                            VariableDeclaratorSyntax[] fields = [.. structure.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables)];
                            int index = Array.FindIndex(values, v => v is IdentifierExpressionSyntax part && part.Name == name);

                            if (index >= 0 && values.Length == fields.Length)
                            {
                                yield return (variable.Name, fields[index].Name);
                            }
                        }
                    }
                }
            }

            // 構造体の変数の中のサンプラーとテクスチャを参照するフィールドの名前。
            string? FieldOfCopy(IdentifierExpressionSyntax identifier)
                => types.TypeOf(identifier) is { IsArray: false } && identifier.Parent is MemberAccessExpressionSyntax { Parent: not InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax } } member && ReferenceEquals(member.Target, identifier)
                   && !(types.TypeOf(member) is { } field && compilation.TypeSystem.TryDescribeNumeric(field.Name, out _)) ? member.Name : null;

            static ExpressionSyntax Unwrap(ExpressionSyntax value) => value switch
            {
                CastExpressionSyntax cast => Unwrap(cast.Operand),
                ParenthesizedExpressionSyntax parenthesized => Unwrap(parenthesized.Expression),
                _ => value,
            };

            static bool IsFieldAccess(IdentifierExpressionSyntax identifier, string field)
                => identifier.Parent is MemberAccessExpressionSyntax member && ReferenceEquals(member.Target, identifier) && member.Name == field;

            bool IsWritten(IdentifierExpressionSyntax identifier)
                => identifier.Ancestors().Any(a => (a is AssignmentExpressionSyntax assignment && ReferenceEquals(HlslWrite.RootOf(assignment.Left), identifier))
                    || (a is InvocationExpressionSyntax call && call.ArgumentExpressions.ToList().FindIndex(p => ReferenceEquals(HlslWrite.RootOf(p), identifier)) is >= 0 and var index
                        && (compilation.ResolveCall(call, program).Declaration is not { } callee ? call.TargetName is "sincos" or "modf" or "frexp" or "asuint" || call.TargetName?.StartsWith("Interlocked", StringComparison.Ordinal) == true
                            : callee.ParameterList.ElementAtOrDefault(index)?.ModifierTokens.Any(m => m.Text is "out" or "inout") != false)));

            // 構造体の変数の中のサンプラーとテクスチャを使用するメソッドの結果を、使用するか。変数を仮引数に渡す場合は、呼び出す関数の中を調べる。
            bool IsMemberUsed(IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function, string member, int depth = 0)
            {
                ExpressionSyntax access = identifier;

                while (access.Parent is ElementAccessExpressionSyntax element && ReferenceEquals(element.Target, access))
                {
                    access = element;
                }

                if (access.Parent is MemberAccessExpressionSyntax field && ReferenceEquals(field.Target, access) && field.Name == member)
                {
                    if (field.Parent is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax } passing)
                    {
                        int position = passing.ArgumentExpressions.ToList().FindIndex(a => ReferenceEquals(a, field));
                        return position >= 0 && compilation.ResolveCall(passing, program).Declaration is { Body: { } used } called && called.ParameterList.ElementAtOrDefault(position) is { } received
                            && used.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == received.Name && binder.ResolveName(i) is { Kind: DeclaredNameKind.Local } && IsUsed(i, called, depth + 1));
                    }

                    InvocationExpressionSyntax? sampling = field.Parent as InvocationExpressionSyntax ?? (field.Parent as MemberAccessExpressionSyntax)?.Parent as InvocationExpressionSyntax;
                    return sampling is { Target: MemberAccessExpressionSyntax } && use.IsOutput(sampling, function, calls);
                }

                return depth < MaxDepth && access.Parent is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax } call
                    && call.ArgumentExpressions.ToList().FindIndex(a => ReferenceEquals(a, access)) is >= 0 and var index
                    && compilation.ResolveCall(call, program).Declaration is { Body: { } body } callee && callee.ParameterList.ElementAtOrDefault(index) is { } parameter
                    && body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == parameter.Name && IsMemberUsed(i, callee, member, depth + 1));
            }

            // 使用する static 変数の初期値を求める関数も、エントリポイントで実行される。
            void ReachThroughInitialValues(
                List<FunctionDeclarationSyntax> functions, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> sites, Dictionary<FunctionDeclarationSyntax, SymbolCondition> reaching)
            {
                VariableDeclaratorSyntax[] initialized = [.. program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>().Where(d => d.HasModifier("static") && compilation.GetEffectiveCondition(d, program).IsAlways)
                    .SelectMany(d => d.Variables).Where(v => v.Initializer?.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any() == true)];

                foreach (VariableDeclaratorSyntax variable in initialized.Where(v => functions.Any(f => f.Body?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == v.Name) == true)))
                {
                    foreach (InvocationExpressionSyntax call in variable.Initializer!.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                    {
                        if (compilation.ResolveCall(call, program).Declaration is { Body: not null } callee && !functions.Contains(callee))
                        {
                            functions.Add(callee);
                            reaching.TryAdd(callee, SymbolCondition.Always);
                            sites[callee] = [call];
                        }
                    }
                }
            }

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
    private static IEnumerable<Candidate> FindCandidates(ShaderCompilation compilation, AnalyzedProgram program, HlslConstantEvaluator constants, bool isCompute, UnityVersionBand? band)
    {
        bool isOld = band is UnityVersionBand.Unity2022_3 or UnityVersionBand.Unity2023_2To6_3;
        ConstantBufferLayouts layouts = new(compilation, program, constants);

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
                    else if (ObjectOf(field.Type.Name, variable, buffer) is { } contained)
                    {
                        yield return contained;
                    }
                    else if (!buffer.Name.StartsWith("UnityInstancing", StringComparison.Ordinal) && IsNumericStructure(field.Type.Name, 0))
                    {
                        yield return Structure(variable, buffer);

                        if (LargeStructure(field.Type.Name, variable, buffer) is { } wide)
                        {
                            yield return wide;
                        }
                    }
                    else if (LargeScalar(field) is { } fieldType)
                    {
                        yield return Large(variable, buffer, fieldType);
                    }
                    else if (isCompute && IsSmall(field.Type.Name, field))
                    {
                        yield return Small(variable, buffer, $"16 ビットの符号なし整数の変数 '{variable.Name}' ");
                    }

                    if (UnsupportedNesting(field.Type.Name, variable, buffer) is { } nested)
                    {
                        yield return nested;
                    }
                }

                // 使用する変数とは別に、定数バッファの全体がエラーになる宣言。空の構造体の変数の使用だけでは、定数バッファが最適化で取り除かれる。
                foreach (VariableDeclaratorSyntax variable in buffer.Fields.Where(f => !f.HasModifier("static") && !layouts.IsEmpty(f.Type.Name)).SelectMany(f => f.Variables))
                {
                    if (layouts.FindEmpty([.. buffer.Fields], variable, band) is { } empty)
                    {
                        yield return Empty(variable, buffer, empty, buffer.Name, IsVulkanDxc);
                    }

                    if (layouts.FindMixed([.. buffer.Fields]) is { } mixed)
                    {
                        yield return Empty(variable, buffer, mixed, buffer.Name, IsVulkanFxc);
                    }

                    if (layouts.FindDouble([.. buffer.Fields]) is { } wide && layouts.FindDouble([(VariableDeclarationSyntax)variable.Parent!]) is null)
                    {
                        yield return new Candidate(variable, buffer, UnityRuleDescriptors.UnsupportedShaderVariable,
                            $"Vulkan では、FXC でコンパイルする場合に、double の変数 '{wide}' を含む定数バッファ '{buffer.Name}' を使用できません (エラーになります)。float で宣言するか、#pragma use_dxc を指定してください。", IsVulkanFxc);
                    }
                }

                continue;
            }

            if (declaration is StructDeclarationSyntax holder && !holder.Modifiers.Any(m => m.Text is "static" or "groupshared") && !IsNumeric(holder, 0))
            {
                foreach (Candidate member in holder.Declarators.Select(d => d.ToNodeOrToken().Node).OfType<VariableDeclaratorSyntax>().SelectMany(v => MembersOf(holder, v, holder)))
                {
                    yield return member;
                }

                continue;
            }

            if (declaration is StructDeclarationSyntax inline && !inline.Modifiers.Any(m => m.Text is "static" or "groupshared"))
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

                if (UnsupportedNesting(variables.Type.Name, variable, variables) is { } nested)
                {
                    yield return nested;
                }

                switch (variables.Type.Name)
                {
                    // tex2D に渡す sampler は、テクスチャと一体で宣言したものなので、使用の判定で除く。
                    case "SamplerState" or "SamplerComparisonState" or "sampler":
                        yield return new Candidate(variable, variables, UnityRuleDescriptors.UnrecognizedSampler, null, _ => true);
                        break;

                    case "Texture1D" or "Texture1DArray" when !isCompute || variables.Type.Name == "Texture1DArray":
                        if (!isCompute)
                        {
                            yield return new Candidate(variable, variables, UnityRuleDescriptors.UnsupportedShaderVariable,
                                $"Unity は、{variables.Type.Name} の '{variable.Name}' にテクスチャを設定できません (DX11・DX12 でエラーになります)。高さが 1 の Texture2D を使用してください。", IsDirect3D);
                        }

                        if (variables.Type.Name == "Texture1DArray")
                        {
                            yield return VulkanFxc(variable, variables, "Texture1DArray", "高さが 1 の Texture2DArray を使用してください。");
                        }

                        break;

                    case "RWTexture1D":
                        yield return VulkanFxc(variable, variables, "RWTexture1D の GetDimensions", "大きさを定数バッファで渡してください。") with
                        {
                            IsBroken = i => i.Parent is MemberAccessExpressionSyntax { Name: "GetDimensions" } method && method.Target == i,
                        };
                        break;

                    case "RWTexture1DArray" when band == UnityVersionBand.Unity2022_3:
                        yield return VulkanFxc(variable, variables, "RWTexture1DArray", "高さが 1 の RWTexture2DArray を使用してください。");
                        break;

                    case "TextureBuffer":
                        yield return TextureBuffer(variable, variables, "TextureBuffer");
                        break;

                    case "ConstantBuffer" when variables.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } element] && IsNumericStructure(element.Text, 0):
                        yield return Structure(variable, variables) with { IsRejected = t => !IsVulkanDxc(t) && IsStructureRejected(t) };

                        foreach (Candidate view in FindViews(variable, variables, element.Text))
                        {
                            yield return view;
                        }

                        break;

                    case "ConstantBuffer" when variables.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } element]
                            && program.Structs.Where(s => s.Name == element.Text).ToArray() is [{ } holding] && layouts.FindEmpty([.. holding.Fields], null, band) is { } hollow:
                        yield return Empty(variable, variables, hollow, variable.Name, IsVulkanDxc);
                        break;

                    case var name when IsNumericStructure(name, 0):
                        yield return Structure(variable, variables);

                        if (LargeStructure(name, variable, variables) is { } wide)
                        {
                            yield return wide;
                        }

                        break;

                    case var _ when LargeScalar(variables) is { } type:
                        yield return Large(variable, variables, type);
                        break;

                    case var small when isCompute && IsSmall(small, variables):
                        yield return Small(variable, variables, $"16 ビットの符号なし整数の変数 '{variable.Name}' ");
                        break;

                    case var name when program.Structs.Where(s => s.Name == name).ToArray() is [{ } structure]:
                        foreach (Candidate member in MembersOf(structure, variable, variables))
                        {
                            yield return member;
                        }

                        break;
                }
            }
        }

        // 定数バッファに書いたサンプラーと Texture1D。
        Candidate? ObjectOf(string type, VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string? member = null) => type switch
        {
            "SamplerState" or "SamplerComparisonState" => new Candidate(variable, owner, UnityRuleDescriptors.UnrecognizedSampler, null, _ => true, member),
            "Texture1D" or "Texture1DArray" when !isCompute => new Candidate(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Unity は、{type} の '{variable.Name}{(member is null ? string.Empty : "." + member)}' にテクスチャを設定できません (DX11・DX12 でエラーになります)。高さが 1 の Texture2D を使用してください。", IsDirect3D, member),
            _ => null,
        };

        IEnumerable<Candidate> MembersOf(StructDeclarationSyntax structure, VariableDeclaratorSyntax variable, ShaderSyntaxNode owner)
            => structure.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables.Select(v => ObjectOf(f.Type.Name, variable, owner, v.Name))).OfType<Candidate>();

        static Candidate Empty(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string structure, string name, Func<HlslCompileTarget, bool> isRejected)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Vulkan では、メンバーが存在しない構造体 '{structure}' を含む定数バッファ '{name}' を使用できません (エラーになります)。構造体の変数を削除してください。", isRejected);

        static Candidate VulkanFxc(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string kind, string advice)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Vulkan では、FXC でコンパイルする場合に {kind} を使用できません ('{variable.Name}' の使用がエラーになります)。{advice}", IsVulkanFxc);

        // ConstantBuffer<T> の、使用する位置で結果が変わるもの。
        IEnumerable<Candidate> FindViews(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string structure)
        {
            if (variable.IsArray)
            {
                yield return new Candidate(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                    $"Vulkan では、ConstantBuffer の配列 '{variable.Name}' の要素を参照できません (エラーになります)。要素ごとに変数を宣言するか、StructuredBuffer を使用してください。", IsVulkanDxc,
                    IsBroken: i => layouts.IsBrokenElement(i, variable, structure, band));
            }

            if (layouts.HasMember(structure, IsLarge))
            {
                yield return new Candidate(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                    $"Unity は、ConstantBuffer '{variable.Name}' の 64 ビットのメンバーに値を設定できません (Vulkan でエラーになります)。float か uint2 で宣言してください。", IsVulkanDxc,
                    IsBroken: i => layouts.UsesMember(i, structure, IsLarge));
            }

            if (isCompute && layouts.HasMember(structure, t => IsSmall(t, owner)))
            {
                yield return Small(variable, owner, $"ConstantBuffer '{variable.Name}' の 16 ビットの符号なし整数のメンバー") with { IsBroken = i => layouts.UsesMember(i, structure, t => IsSmall(t, owner)) };
            }

            if (isCompute && layouts.HasMember(structure, IsNested))
            {
                yield return Structure(variable, owner) with { IsRejected = IsVulkanDxc, IsBroken = i => layouts.UsesMember(i, structure, IsNested) };
            }
        }

        bool IsNested(string type) => program.Structs.Any(s => s.Name == type);

        bool IsLarge(string type) => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.BaseName is "double" or "int64_t" or "uint64_t";

        // 16 ビットの符号なし整数。最小精度の型は、16 ビットの型を有効にした場合だけ 16 ビットになる。
        bool IsSmall(string type, ShaderSyntaxNode at)
            => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind != ShaderNumericKind.Matrix
               && (shape.BaseName == "uint16_t" || (shape.BaseName == "min16uint" && CompileTargets.Reaching(compilation, at, program).Any(t => IsVulkanDxc(t) && t.Dialect.Enable16BitTypes)));

        static Candidate Small(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string subject)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable, $"Unity は、{subject}に値を設定できません (コンピュートシェーダーの Vulkan でエラーになります)。uint で宣言してください。", IsVulkanDxc);

        // 定数バッファに置いた、構造体のフィールドを持つ構造体。
        Candidate? UnsupportedNesting(string type, VariableDeclaratorSyntax variable, ShaderSyntaxNode owner)
            => !isCompute && IsNumericStructure(type, 0) && program.Structs.First(s => s.Name == type).Fields.FirstOrDefault(f => !f.HasModifier("static") && program.Structs.Any(s => s.Name == f.Type.Name)) is { } inner
                ? new Candidate(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                    $"Vulkan では、構造体のフィールド '{inner.Variables.FirstOrDefault()?.Name}' を持つ構造体の変数 '{variable.Name}' に値を設定できません (エラーになります)。入れ子にしない構造体を使用するか、StructuredBuffer を使用してください。", t => IsVulkanDxc(t) && isOld)
                : null;

        // ラスタライズのステージでは、6.6 からエラーにならない。コンピュートシェーダーでは、DXC でコンパイルする DX11・DX12 の場合だけエラーにならない。
        Candidate Structure(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Unity は、構造体の変数 '{variable.Name}' に値を設定できません ({(isCompute ? "FXC と Vulkan のコンピュートシェーダー" : "DX11・DX12")}でエラーになります)。メンバーを 1 つずつ定数バッファに宣言するか、StructuredBuffer を使用してください。",
                IsStructureRejected);

        bool IsStructureRejected(HlslCompileTarget target)
            => isCompute ? target.Dialect.Compiler == HlslCompiler.Fxc || IsVulkanDxc(target) : IsDirect3D(target) && isOld;

        // 64 ビットの値を定数バッファに置けるのは、DX11・DX12 のラスタライズのステージと、DX11・DX12 の DXC のコンピュートシェーダー。
        Candidate Large(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string type)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Unity は、{type} の変数 '{variable.Name}' に値を設定できません ({(isCompute ? "FXC と Vulkan のコンピュートシェーダー" : "Vulkan")}でエラーになります)。{(type.StartsWith("double", StringComparison.Ordinal) ? "float" : "uint2 など、32 ビットの整数")}で宣言してください。",
                t => IsVulkanDxc(t) || (t.Dialect.Compiler == HlslCompiler.Fxc && (IsDirect3D(t) ? isCompute : type.Contains('x', StringComparison.Ordinal))));

        // ラスタライズのステージで使用する、64 ビットのメンバーを持つ構造体。コンピュートシェーダーでは、構造体の変数がエラーになる。
        Candidate? LargeStructure(string type, VariableDeclaratorSyntax variable, ShaderSyntaxNode owner)
        {
            bool hasDouble = layouts.HasMember(type, t => IsLarge(t) && t.StartsWith("double", StringComparison.Ordinal));

            return !isCompute && (hasDouble || layouts.HasMember(type, t => IsLarge(t) && !t.Contains('x', StringComparison.Ordinal)))
                ? new Candidate(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                    $"Unity は、64 ビットのメンバーを持つ構造体の変数 '{variable.Name}' に値を設定できません (Vulkan でエラーになります)。メンバーを float か uint2 で宣言してください。", t => IsVulkanDxc(t) || (hasDouble && IsVulkanFxc(t)))
                : null;
        }

        static bool HasOtherSpace(IEnumerable<SemanticSyntax> annotations)
            => annotations.Any(s => s.HasArguments && s.Name == "register"
                                                 && s.ArgumentTokens.LastOrDefault()?.Text is { } space && space.StartsWith("space", StringComparison.Ordinal) && space != "space0");

        static Candidate OtherSpace(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string name)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Vulkan では、0 以外のレジスタースペースを指定した '{name}' を使用できません (エラーになります)。space の指定を削除してください。", IsVulkanDxc);

        string? LargeScalar(VariableDeclarationSyntax declaration)
            => compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out ShaderNumericShape shape)
               && shape.BaseName is "double" or "int64_t" or "uint64_t" && (shape.Kind != ShaderNumericKind.Matrix || shape.BaseName == "double")
                ? declaration.Type.Name
                : null;

        static Candidate TextureBuffer(VariableDeclaratorSyntax variable, ShaderSyntaxNode owner, string kind)
            => new(variable, owner, UnityRuleDescriptors.UnsupportedShaderVariable,
                $"Unity は {kind} に対応していません (DX11・DX12 と、FXC でコンパイルする Vulkan でエラーになります)。'{variable.Name}' を cbuffer に宣言するか、StructuredBuffer を使用してください。", t => IsDirect3D(t) || IsVulkanFxc(t));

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

    /// <summary>FXC でコンパイルする Vulkan のコンパイル先か。</summary>
    internal static bool IsVulkanFxc(HlslCompileTarget target) => IsVulkan(target) && target.Dialect.Compiler == HlslCompiler.Fxc;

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
