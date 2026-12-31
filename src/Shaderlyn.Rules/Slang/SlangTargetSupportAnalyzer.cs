using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>設定ファイルの <c>slang: target</c> のコンパイル先で使用できない機能に、エントリポイントから到達するかを検査する (SG0703)。</summary>
/// <remarks>
/// どのコンパイル先でもステージで使用できない関数は、コンパイル先を指定していない場合も報告する (SG0365)。
/// slangc は、実行されない分岐の中の使用も誤りにする。<c>__target_switch</c> の中は、分岐ごとにコンパイル先が異なるため検査しない。
/// </remarks>
internal sealed class SlangTargetSupportAnalyzer : SemanticRuleAnalyzer
{
    private const string Khronos = "spirv glsl";
    private const string Graphics = "spirv glsl hlsl";

    /// <summary>ディスクリプタヒープを使用できるコンパイル先。</summary>
    private const string Heap = Graphics + " wgsl";

    /// <summary>一部のコンパイル先だけで使用できる組み込みの関数と型。ステージごとの差は <see cref="SlangStageSupport"/> に記録する。slangc 2026.19 の結果から作成した。</summary>
    private static readonly Dictionary<string, int> Functions = Table(
        (Khronos, ["abort"]),
        ("hlsl cuda", ["WaveMultiPrefixCountBits"]),
        ("spirv hlsl", ["CheckAccessFullyMapped"]),
        ("glsl hlsl cpp cuda", ["debugBreak"]),
        ("hlsl metal", ["GetRenderTargetSamplePosition"]),
        (Khronos + " cuda", ["WaveClusteredRotate"]),
        (Khronos + " metal cuda", ["WaveRotate"]),
        (Graphics + " metal wgsl cuda", ["WaveShuffle"]),
        (Graphics + " metal cuda", ["WaveGetActiveMask"]),
        (Graphics + " cuda",
        [
            "WaveMultiPrefixSum", "WaveMultiPrefixProduct", "WaveMultiPrefixBitAnd", "WaveMultiPrefixBitOr", "WaveMultiPrefixBitXor",
            "WaveMultiPrefixExclusiveSum", "WaveMultiPrefixInclusiveSum", "WaveGetConvergedMask",
        ]),
        (Graphics + " cpp cuda", ["msad4", "getRealtimeClockLow", "asfloat16"]),
        (Heap, ["UntypedResourceHandle", "UntypedSamplerHandle"]));

    private static readonly int HeapTargets = Bits(Heap);
    private static readonly int WideHandleTargets = Bits("spirv cuda");
    private static readonly int AtomicTargets = Bits(Graphics + " metal cuda");
    private static readonly int WideAtomicTargets = Bits(Graphics + " cuda");
    private static readonly int PointerTargets = Bits("spirv cpp cuda");
    private static readonly int SubpassTargets = Bits(Graphics + " metal");

    private static readonly Dictionary<string, int> Types = Table(
        (Graphics + " metal cpp", ["Buffer", "RWBuffer", "RasterizerOrderedBuffer"]),
        (Graphics + " metal", ["RayQuery"]),
        (Graphics + " cpp cuda", ["CoopVec"]),
        ("spirv hlsl metal cuda", ["CoopMat"]),
        (Graphics + " metal wgsl cpp", ["Texture2DMS"]));

    /// <summary>ポインターの型引数に指定する、データの配置の型。</summary>
    private static readonly Dictionary<string, int> Layouts = Table(
        (Khronos, ["Std430DataLayout"]),
        ("spirv cpp cuda", ["CDataLayout"]));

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
            HlslOutputUse outputs = new(compilation);
            Dictionary<FunctionDeclarationSyntax, string?> missing = new(ReferenceEqualityComparer.Instance);
            Dictionary<FunctionDeclarationSyntax, string> stages = new(ReferenceEqualityComparer.Instance);
            bool importsGlsl = program.Tree.PreprocessResult.Tokens is var tokens && Enumerable.Range(0, Math.Max(0, tokens.Length - 1)).Any(i => tokens[i].Text == "import" && tokens[i + 1].Text == "glsl");
            bool importsWorkgraph = tokens.Any(t => t.Text == "workgraph");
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
                stage = stages.GetValueOrDefault(entry) ?? (entry.Attributes.Any(a => a.Is("numthreads")) ? "compute" : null);

                if ((ExcludedModule() ?? FindMissing(entry)) is { } feature && compilation.IsReportable(entry.NameToken) && entry.NameToken.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(everywhere || name is null
                        ? Diagnostic.Create(SlangRuleDescriptors.StageRestrictedFeature, location, $"エントリポイント '{entry.Name}' から到達する{feature}は、このステージでは使用できません。")
                        : Diagnostic.Create(SlangRuleDescriptors.UnsupportedOnTarget, location, $"エントリポイント '{entry.Name}' から到達する{feature}は、コンパイル先 {name} では使用できません。"));
                }
            }

            // [require(glsl)] module m; の、コンパイル先を許さないモジュールの宣言。
            string? ExcludedModule()
            {
                List<SlangSupport> supports = [];
                int i = 0;

                while (i + 2 < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.OpenBracketToken && tokens[i + 1].Text == "require" && tokens[i + 2].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    ShaderSyntaxToken[] names = [.. tokens.Skip(i + 3).TakeWhile(t => t.Kind != ShaderSyntaxKind.CloseParenToken)];

                    if (SlangSupport.Read(names) is not { } support)
                    {
                        return null;
                    }

                    supports.Add(support);
                    i += names.Length + 5;
                }

                return supports.Count > 0 && name is not null && i + 1 < tokens.Length && tokens[i].Text == "module" && supports.All(s => (s.Targets & target) == 0) ? $"モジュール '{tokens[i + 1].Text}' " : null;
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
                    if (node is InvocationExpressionSyntax or ElementAccessExpressionSyntax && !SlangCapabilityConflictAnalyzer.IsInTargetSwitch(node)
                        && ((SlangTextureSupport.Find(node, TypeOf, ElementOf, target, stage is "raygeneration" or "closesthit" or "anyhit" or "intersection" or "miss" or "callable") is { } texture && (!texture.OnlyExecuted || IsGenerated((ExpressionSyntax)node)) ? texture.Feature : null)
                            ?? MissingMember(function, (ExpressionSyntax)node)) is { } member)
                    {
                        return member;
                    }

                    switch (node)
                    {
                        case PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandToken } address when (PointerTargets & target) == 0 && !SlangCapabilityConflictAnalyzer.IsInTargetSwitch(address):
                            return "アドレスの取得 (&) ";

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

                        case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "SubpassLoad" } } when (SubpassTargets & target) == 0 || stage is not (null or "pixel"):
                            everywhere = stage is not (null or "pixel");
                            return "SubpassInput のメソッド 'SubpassLoad' ";

                        // 自分で書いた微分の関数は、元の関数と微分の関数の両方の機能を使用する。
                        case InvocationExpressionSyntax derivative when SlangCustomDerivativeAnalyzer.DifferentiatedFunction(derivative) is { } differentiated && !SlangCapabilityConflictAnalyzer.IsInTargetSwitch(derivative):
                            if (unique.TryGetValue(differentiated.Name, out FunctionDeclarationSyntax? original)
                                && SlangCustomDerivativeAnalyzer.DerivativeOf(original, differentiated.Backward, functions) is { } custom
                                && (FindMissing(custom) ?? FindMissing(original)) is { } required)
                            {
                                return required;
                            }

                            break;

                        case InvocationExpressionSyntax call when SlangExecutedCode.CalleeName(call) is { } callee && !SlangCapabilityConflictAnalyzer.IsInTargetSwitch(call):
                            // 引数のない abort() は、どのコンパイル先でも使用できる別の関数。
                            if (!declared.Contains(callee) && !(callee == "abort" && !call.ArgumentExpressions.Any()) && ((Functions.TryGetValue(callee, out int supported) && (supported & target) == 0) || Lacks(callee)))
                            {
                                return $"組み込みの関数 '{callee}' ";
                            }

                            if (callee == "Barrier" && importsWorkgraph && !declared.Contains(callee) && (SlangSupport.TargetBit("hlsl") & target) == 0)
                            {
                                return $"組み込みの関数 '{callee}' ";
                            }

                            if (!declared.Contains(callee) && MissingOverload(call, callee) is { } overload)
                            {
                                return overload;
                            }

                            if (AllExclude(functions.Where(f => f.Name == callee && f.Parent is CompilationUnitSyntax))
                                || (types.Find(callee) is { } constructed && AllExclude(constructed.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == "__init"))))
                            {
                                return $"'{callee}' ";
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

            string? TypeOf(ExpressionSyntax value) => binder.GetEvaluatorFor(value).Evaluate(value);

            // テクスチャかテクスチャの配列の変数の、型引数に書いた要素の型。
            string? ElementOf(ExpressionSyntax texture)
            {
                while (texture is ElementAccessExpressionSyntax element)
                {
                    texture = element.Target;
                }

                TypeSyntax? type = texture is IdentifierExpressionSyntax name && binder.ResolveName(name).Candidates is [{ Declarator: { } declarator }]
                    ? declarator is ParameterSyntax parameter ? parameter.Type : (declarator.Parent as VariableDeclarationSyntax)?.Type
                    : null;
                return type is null || type.TemplateArguments.IsDefaultOrEmpty ? null : string.Concat(type.TemplateArguments.Select(t => t.Text));
            }

            // 組み込みの関数のうち、引数の型によって使用できなくなるもの。
            string? MissingOverload(InvocationExpressionSyntax call, string callee)
                => call.ArgumentExpressions.FirstOrDefault() is { } first
                   && ((callee == "DescriptorHandle" && ((TypeOf(first) switch { "uint64_t" => WideHandleTargets, "uint2" => HeapTargets, _ => HeapTargets | WideHandleTargets }) & target) == 0)
                       || (callee == "WaveRotate" && target == SlangSupport.TargetBit("metal")
                            && TypeOf(first) is { } rotated && (rotated.StartsWith("bool", StringComparison.Ordinal) || SlangTextureSupport.ScalarOf(rotated) is "uint8_t" or "int8_t" or "uint64_t" or "int64_t" or "double")
                            && IsGenerated(call))
                       || (callee == "InterlockedAdd" && target == SlangSupport.TargetBit("hlsl") && TypeOf(first) == "float" && executed.IsExecuted(call)))
                    ? $"第 1 引数が {TypeOf(first)} の組み込みの関数 '{callee}' " : null;

            // 生成するコードに含まれるか。書き込みは、実行される場合に必ず含まれる。
            bool IsGenerated(ExpressionSyntax use)
                => executed.IsExecuted(use)
                   && (use is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Store" } }
                       || (use.Parent is AssignmentExpressionSyntax assignment && assignment.Left == use)
                       || outputs.IsOutput(program, use));

            // コンパイル先で使用できない、組み込みの型のメソッドと添字、[require] を付けたメソッド。
            string? MissingMember(FunctionDeclarationSyntax function, ExpressionSyntax use)
            {
                if (use is ElementAccessExpressionSyntax element)
                {
                    return element.Target is IdentifierExpressionSyntax { Name: "ResourceDescriptorHeap" or "SamplerDescriptorHeap" } heap ? (HeapTargets & target) == 0 ? $"'{heap.Name}' " : null
                        : target == SlangSupport.TargetBit("metal") && IsCoopMat(TypeOf(element.Target)) ? "CoopMat の添字"
                        : null;
                }

                if (use is not InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax access })
                {
                    return null;
                }

                string method = access.Name;

                if (method == "getLength" && target != SlangSupport.AllTargets
                    && (access.Target is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken } || TypeOf(access.Target) == "String"))
                {
                    return "String のメソッド 'getLength' ";
                }

                if (method == "getLength" && target != SlangSupport.AllTargets && target != SlangSupport.TargetBit("cpp") && TypeOf(access.Target) == "NativeString")
                {
                    return "NativeString のメソッド 'getLength' ";
                }

                if (method is "getCount" or "copyFrom" && target == SlangSupport.TargetBit("metal") && IsCoopMat(TypeOf(access.Target)))
                {
                    return $"CoopMat のメソッド '{method}' ";
                }

                if (method.StartsWith("Interlocked", StringComparison.Ordinal))
                {
                    int supported = method.EndsWith("F16", StringComparison.Ordinal) ? Bits("spirv hlsl cuda")
                        : method.EndsWith("64", StringComparison.Ordinal) || method.EndsWith("Float", StringComparison.Ordinal) || method.EndsWith("FloatBitwise", StringComparison.Ordinal) ? WideAtomicTargets
                        : AtomicTargets;
                    return (supported & target) == 0 && TypeOf(access.Target) == "RWByteAddressBuffer" ? $"RWByteAddressBuffer のメソッド '{method}' " : null;
                }

                if (method is "load" or "store" or "exchange" or "compareExchange" && target == SlangSupport.TargetBit("cpp")
                    && TypeOf(access.Target)?.Split('<')[0] == "Atomic")
                {
                    return $"Atomic のメソッド '{method}' ";
                }

                if (!functions.Any(f => f.Name == method && f.Parent is StructDeclarationSyntax))
                {
                    return null;
                }

                string? owner = access.Target is IdentifierExpressionSyntax name && types.Find(name.Name) is not null ? name.Name : TypeOf(access.Target)?.Split('<')[0];

                if (owner is null || types.Find(owner) is not { Keyword.Text: "struct" or "class" } structure)
                {
                    return null;
                }

                FunctionDeclarationSyntax[] methods = [.. structure.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == method)];
                return AllExclude(methods) ? $"メソッド '{method}' "
                    : methods is [{ Body: not null } single] && single != function ? FindMissing(single)
                    : null;
            }

            bool AllExclude(IEnumerable<FunctionDeclarationSyntax> overloads) => overloads.ToArray() is { Length: > 0 } all && all.All(f => Excludes(f.Attributes));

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
                => !declared.Contains(type.NameToken.Text) && Types.TryGetValue(type.NameToken.Text, out int supported) && (supported & target) == 0 ? $"組み込みの型 '{type.NameToken.Text}' "
                    : type.DescendantTokens().Select(MissingTypeName).FirstOrDefault(n => n is not null);

            // ConstantBuffer<T> のような型引数に書いた型も、使用した扱いになる。
            string? MissingTypeName(ShaderSyntaxToken token)
                => types.Find(token.Text) is { Keyword.Text: "struct" or "class" } structure ? Excludes(structure.LeadingAttributes) ? $"型 '{structure.Name}' " : null
                    : Layouts.TryGetValue(token.Text, out int supported) && (supported & target) == 0 ? $"組み込みの型 '{token.Text}' "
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

    /// <summary><c>__target_switch</c> の、コンパイル先で選択される <c>case</c> の中のトークン。機能の名前の <c>case</c> がある場合と、選択される部分が存在しない場合は空。</summary>
    internal static ShaderSyntaxToken[] SelectedCase(ImmutableArray<ShaderSyntaxToken> tokens, int target)
    {
        List<(List<int> Labels, List<ShaderSyntaxToken> Body)> sections = [];
        int depth = 0;

        for (int i = 1; i < tokens.Length; i++)
        {
            depth += tokens[i].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

            if (depth == 1 && tokens[i].Text is "case" or "default")
            {
                // case hlsl: case glsl: のように続けて書いた場合は、同じ部分を指す。
                if (sections.Count == 0 || sections[^1].Body.Count > 0)
                {
                    sections.Add(([], []));
                }

                int colon = tokens[i].Text == "case" ? i + 2 : i + 1;

                if (colon >= tokens.Length || tokens[colon].Kind != ShaderSyntaxKind.ColonToken)
                {
                    return [];
                }

                sections[^1].Labels.Add(tokens[i].Text == "default" ? -1 : SlangSupport.TargetBit(tokens[i + 1].Text));
                i = colon;
            }
            else if (sections.Count > 0 && depth > 0)
            {
                sections[^1].Body.Add(tokens[i]);
            }
        }

        if (target == 0 || sections.Any(s => s.Labels.Contains(0)))
        {
            return [];
        }

        int selected = sections.FindIndex(s => s.Labels.Any(l => l > 0 && (l & target) != 0));
        selected = selected >= 0 ? selected : sections.FindIndex(s => s.Labels.Contains(-1));
        return selected < 0 ? [] : [.. sections[selected].Body];
    }

    private static bool IsCoopMat(string? type) => type?.Split('<')[0] == "CoopMat";

    private static int Bits(string targets) => targets.Split(' ').Sum(SlangSupport.TargetBit);

    private static Dictionary<string, int> Table(params (string Targets, string[] Names)[] rows)
        => rows.SelectMany(r => r.Names.Select(n => (n, Bits(r.Targets)))).ToDictionary(r => r.n, r => r.Item2, StringComparer.Ordinal);
}
