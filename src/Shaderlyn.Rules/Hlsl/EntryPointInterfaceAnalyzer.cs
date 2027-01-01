using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>エントリポイントの、セマンティクスを付けていない入出力 (HL0214) と、ステージに必要な属性・仮引数の誤り (HL0701) を報告する。</summary>
/// <remarks>規則は DXC 1.10 と FXC 10.1 の実測に基づく。メッシュシェーダーの <c>[outputtopology]</c> の有無と、配列でない出力は CF0303 が報告する。</remarks>
internal sealed partial class EntryPointInterfaceAnalyzer : SemanticRuleAnalyzer
{
    /// <summary><c>[shader("…")]</c> に指定できるステージの名前。</summary>
    private static readonly string[] StageNames =
    [
        "compute", "vertex", "pixel", "hull", "domain", "geometry", "raygeneration", "intersection", "anyhit", "closesthit", "miss", "callable", "mesh", "amplification", "node",
    ];

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.MissingSemantic, HlslRuleDescriptors.InvalidEntryPointSignature, HlslRuleDescriptors.InvalidInterpolation, HlslRuleDescriptors.SystemValueSemanticNotAllowed];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            // 属性やセマンティクスを定義するマクロを読み込めていないかもしれない。
            if (program.Tree.Language is not HlslLanguageOptions || !program.UnresolvedIncludes.IsDefaultOrEmpty)
            {
                continue;
            }

            ImmutableArray<FunctionDeclarationSyntax> declared = [.. EntryPointAnalyzer.EnumerateFunctions(program)];
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. declared.Where(f => f.IsDefinition)];

            if (HlslCompilerSets.Of((HlslLanguageOptions)program.Tree.Language).HasFlag(HlslCompilerSet.Dxc))
            {
                foreach (FunctionDeclarationSyntax function in functions.Where(f => !f.Attributes.IsEmpty))
                {
                    CheckStageAttributes(compilation, program, function, reported);
                    CheckAttributeArguments(compilation, program, function, reported);
                    CheckRaytracing(compilation, program, function, reported);
                }
            }

            HashSet<FunctionDeclarationSyntax> entries = new(ReferenceEqualityComparer.Instance);
            HashSet<ShaderSyntaxToken> pixelOutputs = new(ReferenceEqualityComparer.Instance);

            foreach ((FunctionDeclarationSyntax function, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                entries.Add(function);

                if (stage == HlslShaderStage.Pixel)
                {
                    pixelOutputs.UnionWith(new EntrySemantics(compilation, program).SignaturesOf(function, stage).Where(s => s.IsOutput).SelectMany(s => s.Elements).Select(e => e.Semantic.NameToken));
                }

                HlslCompilerSet compilers = SystemValueSemanticAnalyzer.CompilersOf(compilation, function, program)
                    .Aggregate(HlslCompilerSet.None, (all, c) => all | (c == SystemValueCompiler.Fxc ? HlslCompilerSet.Fxc : c == SystemValueCompiler.Dxc ? HlslCompilerSet.Dxc : HlslCompilerSet.None));

                if (compilers != HlslCompilerSet.None)
                {
                    new Checker(compilation, program, stage, compilers, declared, reported).Check(function, functions);
                }
            }

            if (HlslCompilerSets.Of((HlslLanguageOptions)program.Tree.Language).HasFlag(HlslCompilerSet.Dxc))
            {
                if (program.Unit.Target is { Stage: HlslShaderStage.Library, IsOfflineLibrary: false })
                {
                    foreach (FunctionDeclarationSyntax function in functions.Where(f => HlslLibrary.IsExported(program, f)))
                    {
                        CheckExportedResources(compilation, program, function, "外部へ公開する関数", reported);
                    }

                    foreach (FunctionDeclarationSyntax function in UndefinedCallees(compilation, program, functions))
                    {
                        CheckExportedResources(compilation, program, function, "定義が存在しない関数", reported);
                    }
                }

                if (program.Unit.Target is { Stage: not HlslShaderStage.Library })
                {
                    foreach (FunctionDeclarationSyntax function in functions.Where(f => !entries.Contains(f)))
                    {
                        CheckDeclaredStage(compilation, program, function, reported);
                    }
                }

                if (program.Unit.Target is { Stage: HlslShaderStage.Library })
                {
                    foreach (FunctionDeclarationSyntax function in functions.Where(f => !entries.Contains(f) && !f.Attributes.Any(a => a.Is("shader"))))
                    {
                        if (InferredStageOf(function) is { } stage)
                        {
                            new Checker(compilation, program, stage, HlslCompilerSet.Dxc, declared, reported).CheckInferred(function, functions);
                        }
                    }
                }

                foreach (SemanticSyntax semantic in declared.SelectMany(f => f.Semantics.Concat(f.ParameterList.SelectMany(p => p.Semantics)))
                    .Concat(program.Structs.SelectMany(s => s.Fields).SelectMany(f => f.Variables).SelectMany(v => v.Semantics)))
                {
                    // エントリポイントの出力は、番号の範囲を配列の要素まで含めて検査する。
                    if (semantic.Name.StartsWith("SV_Target", StringComparison.OrdinalIgnoreCase) && int.TryParse(semantic.Name.AsSpan("SV_Target".Length), out int index) && index > 7 && !compilation.EmitsSpirv()
                        && !pixelOutputs.Contains(semantic.NameToken))
                    {
                        ReportDxc(compilation, program, semantic, semantic.NameToken, $"SV_Target の番号は 0 から 7 までです ('{semantic.Name}' を指定しています)。", reported);
                    }
                }

                foreach (ParameterSyntax parameter in declared.Where(f => !entries.Contains(f)).SelectMany(f => f.ParameterList))
                {
                    string[] modifiers = [.. parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text)];

                    if (parameter.Type.Name is "PointStream" or "LineStream" or "TriangleStream" && !modifiers.Contains("inout") && !(modifiers.Contains("in") && modifiers.Contains("out")))
                    {
                        ReportDxc(compilation, program, parameter, parameter.NameToken, $"ストリームの '{parameter.Name}' には inout を付けてください。", reported);
                    }
                }
            }

            if (HlslCompilerSets.Of((HlslLanguageOptions)program.Tree.Language).HasFlag(HlslCompilerSet.Fxc))
            {
                foreach (FunctionDeclarationSyntax function in declared.Where(f => !entries.Contains(f)))
                {
                    CheckVoidSemantic(compilation, program, function, HlslCompilerSet.Fxc, HlslCompilerSets.Of((HlslLanguageOptions)program.Tree.Language), reported);
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>値を返さない関数に付けたセマンティクスを報告する。</summary>
    private static void CheckVoidSemantic(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax function,
        HlslCompilerSet rejecting,
        HlslCompilerSet compilers,
        ReportedLocations reported)
    {
        if (!compilation.EmitsSpirv()
            && function.ReturnType is { Name: "void" }
            && function.Semantics.FirstOrDefault() is { } semantic
            && (rejecting & compilers) != HlslCompilerSet.None
            && compilation.IsReportable(function.NameToken)
            && function.NameToken.GetLocation() is { } location)
        {
            string text = $"値を返さない関数 '{function.Name}' には、セマンティクス '{semantic.Name}' を付けられません。" + rejecting.Suffix(compilers);
            reported.AddConditional(program, function, SymbolCondition.Always, HlslRuleDescriptors.InvalidEntryPointSignature, location, text, when => [ConditionalReports.Describe(when) + text]);
        }
    }

    /// <summary>1 つのステージを指定したコンパイルで、エントリポイントでない関数の、<c>[shader]</c> のステージに必要な属性を検査する。</summary>
    /// <remarks>DXC 1.8 以降が検査する。<c>[outputcontrolpoints]</c> は 1.10 から検査する。</remarks>
    private static void CheckDeclaredStage(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax function, ReportedLocations reported)
    {
        if (function.Attributes.FirstOrDefault(a => a.Is("shader")) is not { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal] }
            || SystemValueSemanticAnalyzer.StageOfAttribute(literal.Text.Trim('"')) is not { } stage)
        {
            return;
        }

        IHlslEnvironment? environment = compilation.Environment as IHlslEnvironment;
        int?[] versions = program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty
            ? [environment is null ? int.MaxValue : environment.GetDxilCompilerVersion(null)]
            : [.. CompileTargets.Reaching(compilation, function, program).Where(t => t.Dialect.Compiler == HlslCompiler.Dxc).Select(t => environment?.GetDxilCompilerVersion(t))];

        if (versions.Min() is not { } version || version < 108)
        {
            return;
        }

        (string Name, string Example)[] required = stage switch
        {
            HlslShaderStage.Hull => [("patchconstantfunc", "patchconstantfunc(\"関数の名前\")"), ("outputtopology", "outputtopology(\"triangle_cw\")"), .. version >= 110 ? [("outputcontrolpoints", "outputcontrolpoints(n)")] : Array.Empty<(string, string)>()],
            HlslShaderStage.Geometry => [("maxvertexcount", "maxvertexcount(n)")],
            HlslShaderStage.Mesh => [("numthreads", "numthreads(x, y, z)"), ("outputtopology", "outputtopology(\"triangle\")")],
            HlslShaderStage.Amplification => [("numthreads", "numthreads(x, y, z)")],
            _ => [],
        };

        foreach ((string name, string example) in required.Where(r => !function.Attributes.Any(a => a.Is(r.Name))))
        {
            ReportDxc(compilation, program, function, function.NameToken, $"[shader({literal.Text})] を付けた関数 '{function.Name}' に [{example}] の属性がありません。エントリポイントでない場合も必要です。", reported);
        }
    }

    private static void ReportDxc(ShaderCompilation compilation, AnalyzedProgram program, ShaderSyntaxNode node, ShaderSyntaxToken at, string message, ReportedLocations reported)
    {
        if (compilation.IsReportable(at) && at.GetLocation() is { } location)
        {
            string text = message + HlslCompilerSet.Dxc.Suffix(HlslCompilerSets.Of((HlslLanguageOptions)program.Tree.Language));
            reported.AddConditional(program, node, SymbolCondition.Always, HlslRuleDescriptors.InvalidEntryPointSignature, location, text, when => [ConditionalReports.Describe(when) + text]);
        }
    }

    /// <summary><c>[shader]</c> のない関数を、属性から DXC がエントリポイントとして扱うステージ。</summary>
    private static HlslShaderStage? InferredStageOf(FunctionDeclarationSyntax function)
    {
        foreach ((string name, HlslShaderStage stage) in InferringAttributes)
        {
            if (function.Attributes.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                return stage;
            }
        }

        return null;
    }

    private static readonly (string Name, HlslShaderStage Stage)[] InferringAttributes =
    [
        ("patchconstantfunc", HlslShaderStage.Hull),
        ("domain", HlslShaderStage.Domain),
        ("maxvertexcount", HlslShaderStage.Geometry),
        ("instance", HlslShaderStage.Geometry),
        ("clipplanes", HlslShaderStage.Vertex),
        ("earlydepthstencil", HlslShaderStage.Pixel),
    ];

    /// <summary>ライブラリに含まれる関数から呼び出す、定義の存在しない関数の宣言。リンクするまで外部の関数として扱われる。</summary>
    /// <remarks>DXC は、どこからも呼び出されない関数の中の呼び出しも対象にする。</remarks>
    private static HashSet<FunctionDeclarationSyntax> UndefinedCallees(ShaderCompilation compilation, AnalyzedProgram program, ImmutableArray<FunctionDeclarationSyntax> functions)
    {
        HashSet<FunctionDeclarationSyntax> found = new(ReferenceEqualityComparer.Instance);
        FunctionDeclarationSyntax[] undefined = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => !f.IsDefinition)];

        if (undefined.Length == 0)
        {
            return found;
        }

        HlslConstantEvaluator constants = new(compilation, program, new HlslAggregateTypes(compilation, program));

        foreach (FunctionDeclarationSyntax root in functions.Where(f => !f.ModifierTokens.Any(m => m.Text is "static" or "inline")))
        {
            (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
                StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, root, SymbolCondition.Always);

            foreach (FunctionDeclarationSyntax function in reached.Where(f => f.Body is not null))
            {
                foreach (InvocationExpressionSyntax call in function.Body!.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (undefined.Any(f => f.Name == call.TargetName)
                        && compilation.ResolveCallee(call, program) is { IsDefinition: false } callee
                        && !functions.Any(f => f.Name == callee.Name)
                        && !StageRestrictedFeatureAnalyzer.MayBeRemoved(call, function.Body!, constants)
                        && !StageRestrictedFeatureAnalyzer.IsInBranchNotTaken(call, function, calls, () => compilation.GetExpressionTypeBinder(program)))
                    {
                        found.Add(callee);
                    }
                }
            }
        }

        return found;
    }

    /// <summary>ライブラリの外部から参照できる関数で受け渡すリソースを報告する。</summary>
    private static void CheckExportedResources(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax function, string kind, ReportedLocations reported)
    {
        if (Find(function, function.ReturnType) is { } returned)
        {
            ReportDxc(compilation, program, function, function.NameToken, $"{kind} '{function.Name}' の戻り値では、リソース ({returned}) を受け渡せません。", reported);
        }

        foreach (ParameterSyntax parameter in function.ParameterList)
        {
            if (Find(parameter, parameter.Type) is { } resource)
            {
                ReportDxc(compilation, program, parameter, parameter.NameToken, $"{kind} '{function.Name}' の仮引数 '{parameter.Name}' では、リソース ({resource}) を受け渡せません。", reported);
            }
        }

        string? Find(ShaderSyntaxNode use, TypeSyntax type)
            => type.QualifierTokens.IsEmpty ? ResourceElementTypeAnalyzer.FindResource(compilation, program, use, type.NameToken.Text)?.Type : null;
    }

    /// <summary>レイトレーシングのエントリポイントの、仮引数の数・修飾子・型と戻り値を検査する。</summary>
    private static void CheckRaytracing(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax function, ReportedLocations reported)
    {
        ConditionMap conditions = compilation.GetConditionMap();
        SymbolCondition condition = conditions.GetCondition(function);

        if (function.Attributes.Where(a => a.Is("shader")).ToArray() is not [{ ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal] } attribute]
            || !conditions.GetCondition(attribute).Equals(condition)
            || function.ParameterList.Any(p => !conditions.GetCondition(p).Equals(condition)))
        {
            return;
        }

        string stage = literal.Text.Trim('"');
        string[]? expected = stage switch
        {
            "raygeneration" or "intersection" => [],
            "miss" => ["ペイロード"],
            "callable" => ["引数"],
            "anyhit" or "closesthit" => ["ペイロード", "交差の属性"],
            _ => null,
        };

        if (expected is null)
        {
            return;
        }

        if (function.ReturnType.Name != "void")
        {
            ReportDxc(compilation, program, function, function.NameToken, $"{stage} シェーダー '{function.Name}' は値を返せません。戻り値の型を void にしてください。", reported);
        }

        // main(void) の void は、仮引数が存在しないことを表す。
        ParameterSyntax[] parameters = [.. function.ParameterList.Where(p => p.Type.Name != "void")];

        if (parameters.Length != expected.Length)
        {
            string required = expected.Length == 0 ? "仮引数を使用できません" : $"{string.Join("と", expected)}の {expected.Length} 個の仮引数が必要です";
            ReportDxc(compilation, program, function, function.NameToken, $"{stage} シェーダー '{function.Name}' には{required} ({parameters.Length} 個を指定しています)。", reported);
            return;
        }

        for (int i = 0; i < parameters.Length; i++)
        {
            ParameterSyntax parameter = parameters[i];
            string[] modifiers = [.. parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text)];
            bool isInOut = modifiers.Contains("inout") || (modifiers.Contains("in") && modifiers.Contains("out"));

            if (i == 0 && !isInOut)
            {
                ReportDxc(compilation, program, parameter, parameter.NameToken, $"{expected[i]}の仮引数 '{parameter.Name}' には inout を付けてください。", reported);
            }
            else if (i == 1 && (isInOut || modifiers.Contains("out")))
            {
                ReportDxc(compilation, program, parameter, parameter.NameToken, $"{expected[i]}の仮引数 '{parameter.Name}' には out と inout を付けられません。", reported);
            }
            else if (parameter.IsArray
                || compilation.TypeSystem.TryDescribeNumeric(parameter.Type.Name, out _)
                || (parameter.Type.AliasOf ?? parameter.Type.NameToken.Text).Split('<')[0].Trim() is "PointStream" or "LineStream" or "TriangleStream" or "InputPatch" or "OutputPatch"
                || ResourceElementTypeAnalyzer.FindResource(compilation, program, parameter, parameter.Type.NameToken.Text) is not null)
            {
                ReportDxc(compilation, program, parameter, parameter.NameToken, $"{expected[i]}の仮引数 '{parameter.Name}' の型は、数値のフィールドだけを持つ構造体にしてください。", reported);
            }
        }
    }

    /// <summary><c>[shader("…")]</c> の値と、値の異なる <c>[shader]</c>・<c>[WaveSize]</c> の重複を検査する。どれも DXC だけの属性である。</summary>
    private static void CheckStageAttributes(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax function, ReportedLocations reported)
    {
        ConditionMap conditions = compilation.GetConditionMap();
        HlslCompilerSet compilers = HlslCompilerSets.Of((HlslLanguageOptions)program.Tree.Language);

        foreach (IGrouping<string, AttributeSyntax> attributes in function.Attributes.GroupBy(a => a.Name.ToLowerInvariant()).Where(g => g.Key is "shader" or "wavesize"))
        {
            List<AttributeSyntax> valid = [];

            foreach (AttributeSyntax attribute in attributes)
            {
                if (attributes.Key == "shader")
                {
                    if (attribute.ArgumentTokens is not [{ } argument])
                    {
                        Report(attribute, "[shader(\"…\")] には、ステージの名前を 1 つだけ指定してください。");
                        continue;
                    }

                    if (argument.Kind == ShaderSyntaxKind.StringLiteralToken && !StageNames.Contains(argument.Text.Trim('"')))
                    {
                        Report(attribute, $"[shader({argument.Text})] は指定できません。指定できるのは {string.Join("・", StageNames)} だけです (大文字と小文字を区別します)。");
                        continue;
                    }
                }

                // 構成によってどちらかだけが存在する属性は、重複しない。
                if (!conditions.GetCondition(attribute).Equals(conditions.GetCondition(function)))
                {
                    continue;
                }

                if (attributes.Key == "shader"
                    && attribute.ArgumentTokens is [{ Kind: ShaderSyntaxKind.StringLiteralToken } named]
                    && program.Unit.Target is { } target
                    && target.Stage != HlslShaderStage.Library
                    && program.EntryPoints.Any(e => e.Name == function.Name)
                    && StageNameOf(target.Stage) is { } compiled
                    && named.Text.Trim('"') != compiled)
                {
                    Report(attribute, $"{compiled} としてコンパイルするエントリポイント '{function.Name}' に、[shader({named.Text})] を付けることはできません。");
                }

                valid.Add(attribute);
            }

            // DXC は、最後に書いた属性と値の異なるものを、それぞれ誤りにする。
            foreach (AttributeSyntax attribute in valid.Where(a => Text(a) != Text(valid[^1])))
            {
                Report(attribute, $"[{Text(attribute)}] と [{Text(valid[^1])}] を、同じ関数に付けることはできません。");
            }
        }

        static string? StageNameOf(HlslShaderStage stage) => stage switch
        {
            HlslShaderStage.Compute => "compute",
            HlslShaderStage.Vertex => "vertex",
            HlslShaderStage.Pixel => "pixel",
            HlslShaderStage.Hull => "hull",
            HlslShaderStage.Domain => "domain",
            HlslShaderStage.Geometry => "geometry",
            HlslShaderStage.Mesh => "mesh",
            HlslShaderStage.Amplification => "amplification",
            _ => null,
        };

        static string Text(AttributeSyntax attribute) => $"{attribute.Name}({string.Concat(attribute.ArgumentTokens.Select(t => t.Text == "," ? ", " : t.Text))})";

        void Report(AttributeSyntax attribute, string message)
        {
            if (compilation.IsReportable(attribute.NameToken))
            {
                string text = message + HlslCompilerSet.Dxc.Suffix(compilers);
                reported.AddConditional(
                    program,
                    attribute,
                    SymbolCondition.Always,
                    HlslRuleDescriptors.InvalidEntryPointSignature,
                    attribute.NameToken.GetLocation(),
                    text,
                    when => [ConditionalReports.Describe(when) + text]);
            }
        }
    }

    /// <summary>エントリポイント 1 つを検査する。</summary>
    private sealed partial class Checker(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        HlslShaderStage stage,
        HlslCompilerSet compilers,
        ImmutableArray<FunctionDeclarationSyntax> declared,
        ReportedLocations reported)
    {
        private readonly ConditionMap _conditions = compilation.GetConditionMap();
        private readonly bool _emitsSpirv = compilation.EmitsSpirv();
        private readonly SymbolCondition _compiled = program.GetStageCondition(stage);
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);

        public void Check(FunctionDeclarationSyntax function, ImmutableArray<FunctionDeclarationSyntax> functions)
        {
            if (!compilation.IsReportable(function.NameToken))
            {
                return;
            }

            // メッシュシェーダーと増幅シェーダーの仮引数は、修飾子ごとの決まりを検査する。
            if (stage is not (HlslShaderStage.Mesh or HlslShaderStage.Amplification))
            {
                CheckSemantics(function);
            }

            CheckAttributes(function);
            CheckInterpolation(function);
            CheckValueTypes(function, isPatchConstant: false);

            if (stage is HlslShaderStage.Vertex or HlslShaderStage.Pixel or HlslShaderStage.Hull or HlslShaderStage.Domain or HlslShaderStage.Geometry)
            {
                CheckSignatures(function);
            }

            if (stage is not (HlslShaderStage.Hull or HlslShaderStage.Geometry) && function.ParameterList.FirstOrDefault(p => p.Type.Name == "InputPatch") is { } patch)
            {
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, patch.NameToken, HlslCompilerSet.Fxc,
                    "InputPatch を入力に使用できるのは、ハルシェーダーとジオメトリシェーダーだけです。");
            }

            switch (stage)
            {
                case HlslShaderStage.Mesh:
                    CheckMesh(function);
                    break;

                case HlslShaderStage.Amplification:
                    CheckAmplification(function);
                    break;

                case HlslShaderStage.Pixel:
                    CheckCoverage(function);
                    CheckPixelOutputs(function);
                    CheckDepthOutputs(function);
                    CheckConservativeDepth(function);
                    CheckBarycentrics(function);
                    break;

                case HlslShaderStage.Vertex:
                    CheckClipPlanes(function);
                    break;

                case HlslShaderStage.Compute:
                    CheckNumThreads(function);
                    CheckGroupShared(function, 32768);
                    break;

                case HlslShaderStage.Geometry:
                    CheckGeometry(function);
                    break;

                case HlslShaderStage.Hull:
                    CheckHull(function, functions);
                    break;

                case HlslShaderStage.Domain:
                    CheckChoice(function, "domain", "ドメインシェーダー", "tri", "quad", "isoline");
                    CheckTessellationFactors(function, Find(function, "domain"), isOutput: false);
                    CheckPatchDirections(function);
                    break;
            }
        }

        /// <summary><c>[shader]</c> のない関数で、属性からステージが決まる場合に、DXC が検査する範囲だけを検査する。</summary>
        public void CheckInferred(FunctionDeclarationSyntax function, ImmutableArray<FunctionDeclarationSyntax> functions)
        {
            if (!compilation.IsReportable(function.NameToken))
            {
                return;
            }

            CheckSemantics(function);

            if (stage == HlslShaderStage.Vertex)
            {
                CheckClipPlanes(function);
            }
            else if (stage == HlslShaderStage.Hull)
            {
                CheckPatches(function, PatchConstantOf(function, functions));
            }
        }

        /// <summary><c>[patchconstantfunc]</c> で指定した関数。</summary>
        private FunctionDeclarationSyntax? PatchConstantOf(FunctionDeclarationSyntax function, ImmutableArray<FunctionDeclarationSyntax> functions)
            => Find(function, "patchconstantfunc") is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal] }
               && SelectPatchConstant([.. functions.Where(f => f.Name == literal.Text.Trim('"'))]) is { } target
               && compilation.IsReportable(target.NameToken)
                   ? target
                   : null;

        /// <summary><c>SV_Coverage</c> と <c>SV_InnerCoverage</c> の両方の入力を報告する。</summary>
        private void CheckCoverage(FunctionDeclarationSyntax function)
        {
            if (_emitsSpirv)
            {
                return;
            }

            EntryElement[] inputs = [.. new EntrySemantics(compilation, program).SignaturesOf(function, stage).Where(s => !s.IsOutput).SelectMany(s => s.Elements)];

            if (inputs.FirstOrDefault(e => e.Name == "SV_COVERAGE") is { } coverage
                && inputs.FirstOrDefault(e => e.Name == "SV_INNERCOVERAGE") is { } inner
                && _conditions.IsPossible(coverage.Condition.And(inner.Condition).And(_compiled)))
            {
                ReportSignature(function, inner.Origin, "SV_Coverage と SV_InnerCoverage を、同じエントリポイントの入力に使用することはできません。");
            }
        }

        /// <summary>仮引数と戻り値の、セマンティクスを付けていない値を報告する。</summary>
        private void CheckSemantics(FunctionDeclarationSyntax function)
        {
            foreach (ParameterSyntax parameter in function.ParameterList)
            {
                string[] modifiers = [.. parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text)];

                string type = parameter.Type.Name;
                HlslCompilerSet rejecting = HlslCompilerSet.Both;

                // DXC での uniform の仮引数は HL0003 が報告する。
                if (modifiers.Contains("uniform"))
                {
                    continue;
                }

                if (ResourceElementTypeAnalyzer.IsResource(type) && parameter.Semantics.All(s => s.Name.Equals("register", StringComparison.OrdinalIgnoreCase)))
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, parameter.NameToken, HlslCompilerSet.Dxc,
                        $"エントリポイント '{function.Name}' の仮引数 '{parameter.Name}' では、リソース ({type}) を受け取れません。グローバル変数として宣言してください。");
                    continue;
                }

                if (HasNoOutput && (modifiers.Contains("out") || (modifiers.Contains("inout") && !type.EndsWith("Stream", StringComparison.Ordinal))))
                {
                    CheckOutput(function, parameter.NameToken, type, parameter.Semantics, $"仮引数 '{parameter.Name}'");
                    continue;
                }

                if (!parameter.Semantics.IsEmpty)
                {
                    if (stage == HlslShaderStage.Compute
                        && parameter.Semantics is [{ } semantic]
                        && !semantic.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase)
                        && compilation.TypeSystem.TryDescribeNumeric(type, out _))
                    {
                        ReportSignature(function, parameter.NameToken, $"コンピュートシェーダーの入力 '{parameter.Name}' には、'{semantic.Name}' を付けられません。SV_DispatchThreadID などのシステム値を付けてください。");
                    }

                    continue;
                }

                if (type is "InputPatch" or "OutputPatch" or "PointStream" or "LineStream" or "TriangleStream")
                {
                    type = parameter.Type.TemplateArguments.FirstOrDefault()?.Text ?? string.Empty;
                    rejecting = parameter.Type.Name.EndsWith("Stream", StringComparison.Ordinal) ? HlslCompilerSet.Dxc : HlslCompilerSet.Both;
                }

                string direction = modifiers.Contains("out") ? "出力" : modifiers.Contains("inout") ? "入出力" : "入力";
                CheckValue(parameter.NameToken, $"{direction} '{parameter.Name}'", type, function, rejecting);
            }

            if (function.ReturnType.Name == "void")
            {
                // DXC は、頂点シェーダーと、システム値の場合を受け付ける。
                bool accepted = stage is not (HlslShaderStage.Pixel or HlslShaderStage.Compute or HlslShaderStage.Geometry)
                    || function.Semantics.All(s => s.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase));
                CheckVoidSemantic(compilation, program, function, accepted ? HlslCompilerSet.Fxc : HlslCompilerSet.Both, compilers, reported);
                return;
            }

            if (HasNoOutput)
            {
                CheckOutput(function, function.NameToken, function.ReturnType.Name, function.Semantics, "戻り値");
            }
            else if (function.Semantics.IsEmpty)
            {
                CheckValue(function.NameToken, "戻り値", function.ReturnType.Name, function, HlslCompilerSet.Both);
            }
        }

        /// <summary>値を返せないステージか。</summary>
        private bool HasNoOutput => stage is HlslShaderStage.Compute or HlslShaderStage.Geometry;

        /// <summary>値を返せないステージの出力を報告する。</summary>
        private void CheckOutput(FunctionDeclarationSyntax function, ShaderSyntaxToken at, string type, ImmutableArray<SemanticSyntax> semantics, string subject)
        {
            bool numeric = compilation.TypeSystem.TryDescribeNumeric(type, out _);

            // フィールドが存在しない構造体は、どちらのコンパイラも受け付ける。
            if (!numeric && (program.Structs.Where(s => s.Name == type).ToArray() is not [{ } structure] || !structure.Fields.Any()))
            {
                return;
            }

            // コンピュートシェーダーの DXC での誤ったシステム値は CF0302 が報告する。
            bool reportedElsewhere = stage == HlslShaderStage.Compute && (!numeric || semantics.Any(s => s.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase)));
            string text = stage == HlslShaderStage.Compute
                ? $"コンピュートシェーダー '{function.Name}' は、{subject}で値を返せません。RWTexture2D や RWStructuredBuffer などのリソースに書き込んでください。"
                : $"ジオメトリシェーダー '{function.Name}' は、{subject}で値を返せません。ストリームに出力してください。";
            Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, at, reportedElsewhere ? HlslCompilerSet.Fxc : HlslCompilerSet.Both, text);
        }

        /// <summary>値 1 つについて、セマンティクスが不足していれば報告する。</summary>
        private void CheckValue(ShaderSyntaxToken name, string subject, string type, FunctionDeclarationSyntax function, HlslCompilerSet rejecting)
        {
            if (compilation.TypeSystem.TryDescribeNumeric(type, out _))
            {
                Report(HlslRuleDescriptors.MissingSemantic, function, SymbolCondition.Always, name, rejecting,
                    $"エントリポイント '{function.Name}' の{subject}{Space(subject)}にセマンティクスを付けていません。");
                return;
            }

            if (FindField(type, SymbolCondition.Always, depth: 0) is { } field)
            {
                Report(HlslRuleDescriptors.MissingSemantic, function, field.When, name, rejecting,
                    $"エントリポイント '{function.Name}' の{subject}{Space(subject)}に使用する構造体のフィールド '{field.Structure}.{field.Name}' に、セマンティクスを付けていません。");
            }
        }

        private static string Space(string subject) => subject.EndsWith('\'') ? " " : string.Empty;

        /// <summary>構造体のフィールドのうち、セマンティクスを付けていない最初の数値を探す。基底と入れ子の構造体もたどる。</summary>
        private (string Structure, string Name, SymbolCondition When)? FindField(string type, SymbolCondition when, int depth)
        {
            // 同じ名前の構造体が複数ある場合は、どれを使用するか特定できない。
            if (depth > 8 || program.Structs.Where(s => s.Name == type).ToArray() is not [{ } structure])
            {
                return null;
            }

            if (structure.BaseTypeName is { } parent && FindField(parent, when, depth + 1) is { } inherited)
            {
                return inherited;
            }

            foreach (VariableDeclarationSyntax field in structure.Fields)
            {
                SymbolCondition present = _conditions.Simplify(when.And(_conditions.GetCondition(field)));

                if (field.HasModifier("static")
                    || present.IsUnknown
                    || !_conditions.IsPossible(present)
                    || (!_compiled.IsAlways && !_conditions.IsPossible(compilation.GetEffectiveCondition(field, program).And(_compiled))))
                {
                    continue;
                }

                foreach (VariableDeclaratorSyntax declarator in field.Variables.Where(v => v.Semantics.IsEmpty))
                {
                    if (compilation.TypeSystem.TryDescribeNumeric(field.Type.Name, out _))
                    {
                        return (structure.Name, declarator.Name, present);
                    }

                    if (FindField(field.Type.Name, present, depth + 1) is { } nested)
                    {
                        return nested;
                    }
                }
            }

            return null;
        }

        /// <summary>コンピュートシェーダーの <c>[numthreads]</c> を検査する。</summary>
        private void CheckNumThreads(FunctionDeclarationSyntax function)
        {
            if (Find(function, "numthreads") is not { } attribute)
            {
                ReportSignature(function, function.NameToken, $"コンピュートシェーダー '{function.Name}' に [numthreads(x, y, z)] の属性がありません。");
                return;
            }

            if (attribute.ArgumentTokens.Any(t => t.Text == "-") && attribute.ArgumentTokens.All(t => t.Text == "-" || t.Kind is ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.CommaToken))
            {
                ReportSignature(function, attribute.NameToken, "[numthreads(x, y, z)] に負の値は指定できません。");
                return;
            }

            if (attribute.ArgumentTokens.Any(t => _binder.GetFloatingLiteral(t) is not null))
            {
                ReportSignature(function, attribute.NameToken, "[numthreads(x, y, z)] には整数を指定してください。");
                return;
            }

            if (attribute.Name != "numthreads" && function.Attributes.All(a => a.Name != "numthreads"))
            {
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, attribute.NameToken, HlslCompilerSet.Fxc,
                    $"FXC は属性の名前の大文字と小文字を区別します。[{attribute.Name}] は [numthreads] と書いてください。");
            }

            // 数値の並びだけを扱う。式や定数の名前は、値を求めない。
            ImmutableArray<ConstantChoice>[] arguments = [.. attribute.ArgumentTokens.Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Select(t => _binder.GetLiteralValues(t, function))];

            if (arguments.Any(a => a.IsEmpty))
            {
                return;
            }

            if (arguments.Length != 3)
            {
                ReportSignature(function, attribute.NameToken, "[numthreads(x, y, z)] には 3 つの値を指定してください。");
                return;
            }

            int depth = _emitsSpirv ? 1024 : 64;

            foreach ((SymbolCondition when, long[] sizes) in Values(function, arguments).Where(v => v.Values.Any(s => s is 0 or > 1024) || v.Values[0] * v.Values[1] * v.Values[2] > 1024 || v.Values[2] > depth))
            {
                ReportSignature(function, when, attribute.NameToken, $"[numthreads({string.Join(", ", sizes)})] は指定できません。どの値も 1 以上{(_emitsSpirv ? string.Empty : "、z は 64 以下")}、3 つの積は 1024 以下にしてください。");
            }
        }

        /// <summary>構成ごとの値の並びから、構成ごとの値の組を作る。値が 1 つに決まらない組は返さない。</summary>
        private IEnumerable<(SymbolCondition When, long[] Values)> Values(FunctionDeclarationSyntax function, params ImmutableArray<ConstantChoice>[] choices)
        {
            ImmutableArray<SymbolCondition> assumptions = _binder.EnumerateValueAssumptions(_binder.GetConditionAt(function), choices);

            foreach (SymbolCondition? assumption in assumptions.IsEmpty ? [null] : assumptions.Select(a => (SymbolCondition?)a))
            {
                long?[] values = [.. choices.Select(c => _binder.ValueUnder(c, assumption))];

                if (values.All(v => v is not null))
                {
                    yield return (assumption ?? SymbolCondition.Always, [.. values.Select(v => v!.Value)]);
                }
            }
        }

        /// <summary>ジオメトリシェーダーの属性と仮引数を検査する。</summary>
        private void CheckGeometry(FunctionDeclarationSyntax function)
        {
            if (Find(function, "maxvertexcount") is not { } count)
            {
                ReportSignature(function, function.NameToken, $"ジオメトリシェーダー '{function.Name}' に [maxvertexcount(n)] の属性がありません。");
            }
            else if (count.ArgumentTokens is [{ } number] && !_emitsSpirv)
            {
                int? components = OutputComponents(function);

                foreach ((SymbolCondition when, long[] maximum) in Values(function, _binder.GetLiteralValues(number, function)))
                {
                    if (maximum[0] is 0 or > 1024)
                    {
                        // DXC は 0 を受け付ける。
                        Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, count.NameToken, maximum[0] == 0 ? HlslCompilerSet.Fxc : HlslCompilerSet.Both,
                            $"[maxvertexcount({maximum[0]})] は指定できません。1 以上 1024 以下の値を指定してください。");
                    }
                    else if (maximum[0] * components > 1024)
                    {
                        ReportSignature(function, when, count.NameToken,
                            $"[maxvertexcount({maximum[0]})] は指定できません。出力する頂点は {components} 成分なので、頂点の数との積が 1024 を超えます。{1024 / components} 以下の値を指定してください。");
                    }
                }
            }

            CheckStreams(function);

            if (!function.ParameterList.Any(p => p.Type.Name == "InputPatch"
                || p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(t => t.Text is "point" or "line" or "triangle" or "lineadj" or "triangleadj")))
            {
                // DXC は、入力の頂点を 1 つも宣言しないジオメトリシェーダーを受け付ける。
                HlslCompilerSet rejecting = function.ParameterList.Any(p => p.IsArray) ? HlslCompilerSet.Both : HlslCompilerSet.Fxc;
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, function.NameToken, rejecting, $"ジオメトリシェーダー '{function.Name}' に、入力の頂点を受け取る仮引数がありません。point・line・triangle・lineadj・triangleadj のどれかを付けた配列の仮引数が必要です。");
            }

            string? declaredPrimitive = null;
            bool hasPrimitive = function.ParameterList.Any(p => PrimitiveOf(p) is not null);

            foreach (ParameterSyntax parameter in function.ParameterList)
            {
                string[] modifiers = [.. parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text)];

                if (parameter.Type.Name is "PointStream" or "LineStream" or "TriangleStream")
                {
                    if (!modifiers.Contains("inout"))
                    {
                        ReportSignature(function, parameter.NameToken, $"ストリームの '{parameter.Name}' には inout を付けてください。");
                    }

                    continue;
                }

                if (PrimitiveOf(parameter) is not { } primitive)
                {
                    if (hasPrimitive
                        && parameter.Type.Name != "InputPatch"
                        && !modifiers.Any(m => m is "uniform" or "out" or "inout"))
                    {
                        const string advice = "には、point・line・triangle・lineadj・triangleadj のどれかを付けて、頂点ごとの配列にしてください。";

                        if (UserSemantic(parameter.Type.Name, parameter.Semantics, 0) is { } semantic)
                        {
                            ReportSignature(function, parameter.NameToken,
                                $"'{semantic}' を付けた入力 '{parameter.Name}' {advice}付けずに受け取れるのは SV_PrimitiveID と SV_GSInstanceID だけです。");
                        }
                        else if (program.Structs.Any(s => s.Name == parameter.Type.Name))
                        {
                            // DXC は、SV_PrimitiveID と SV_GSInstanceID だけの構造体を受け付ける。
                            Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, parameter.NameToken, HlslCompilerSet.Fxc,
                                $"構造体の入力 '{parameter.Name}' {advice}");
                        }
                    }

                    continue;
                }

                if (declaredPrimitive is not null && declaredPrimitive != primitive.Primitive && !IsConditional(function, parameter))
                {
                    ReportSignature(function, parameter.NameToken, $"入力 '{parameter.Name}' に付けた {primitive.Primitive} が、前の入力に付けた {declaredPrimitive} と一致しません。");
                    continue;
                }

                declaredPrimitive ??= primitive.Primitive;

                if (_emitsSpirv)
                {
                    continue;
                }

                if (!parameter.IsArray)
                {
                    ReportSignature(function, parameter.NameToken, $"{primitive.Primitive} の入力 '{parameter.Name}' は、大きさが {primitive.Vertices} の配列にしてください。");
                }
                else
                {
                    foreach ((SymbolCondition when, long[] length) in Values(function, _binder.GetArrayLengths(parameter)).Where(v => v.Values[0] != primitive.Vertices))
                    {
                        ReportSignature(function, when, parameter.NameToken, $"{primitive.Primitive} の入力 '{parameter.Name}' の配列の大きさは {primitive.Vertices} にしてください ({length[0]} を指定しています)。");
                    }
                }
            }
        }

        /// <summary>仮引数に付けたプリミティブの種類と、その頂点の数。</summary>
        private static (string Primitive, int Vertices)? PrimitiveOf(ParameterSyntax parameter)
            => parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text switch
            {
                "point" => (t.Text, 1),
                "line" => (t.Text, 2),
                "triangle" => (t.Text, 3),
                "lineadj" => (t.Text, 4),
                "triangleadj" => (t.Text, 6),
                _ => ((string, int)?)null,
            }).FirstOrDefault(m => m is not null);

        /// <summary>値かフィールドに付けた、<c>SV_</c> で始まらない最初のセマンティクス。</summary>
        private string? UserSemantic(string type, ImmutableArray<SemanticSyntax> semantics, int depth)
        {
            if (!semantics.IsEmpty || depth > 8)
            {
                return semantics.FirstOrDefault(s => !s.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase))?.Name;
            }

            return program.Structs.Where(s => s.Name == type).ToArray() is [{ } structure]
                ? structure.Fields.SelectMany(f => f.Variables.Select(v => UserSemantic(f.Type.Name, v.Semantics, depth + 1))).FirstOrDefault(s => s is not null)
                : null;
        }

        /// <summary>ジオメトリシェーダーの出力ストリームの数と種類を検査する。</summary>
        private void CheckStreams(FunctionDeclarationSyntax function)
        {
            ParameterSyntax[] streams = [.. function.ParameterList.Where(IsStream)];

            // FXC は、出力ストリームが存在しない場合と、PointStream 以外のストリームが複数ある場合も受け付ける。
            if (streams.Length == 0)
            {
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, function.NameToken, HlslCompilerSet.Dxc,
                    $"ジオメトリシェーダー '{function.Name}' に、出力ストリームの仮引数がありません。inout を付けた PointStream・LineStream・TriangleStream の仮引数が必要です。");
            }
            else if (streams.Length > 1
                && !streams.Any(s => IsConditional(function, s))
                && streams.FirstOrDefault(s => s.Type.Name != "PointStream") is { } other)
            {
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, other.NameToken, HlslCompilerSet.Dxc,
                    $"出力ストリームを複数使用する場合は、'{other.Name}' もすべて PointStream にしてください。");
            }
        }

        private static bool IsStream(ParameterSyntax parameter) => parameter.Type.Name is "PointStream" or "LineStream" or "TriangleStream";

        /// <summary>仮引数が、関数の存在する構成の一部にだけ存在するか。</summary>
        private bool IsConditional(FunctionDeclarationSyntax function, ParameterSyntax parameter)
            => !_conditions.GetCondition(parameter).Equals(_conditions.GetCondition(function));

        /// <summary>出力する頂点の成分の数。ストリームが 1 つでないか、特定できない場合は <see langword="null"/>。</summary>
        private int? OutputComponents(FunctionDeclarationSyntax function)
            => function.ParameterList.Where(IsStream).ToArray() is [{ Type.TemplateArguments: [{ Kind: ShaderSyntaxKind.IdentifierToken } element] } stream]
                && program.Structs.Where(s => s.Name == element.Text).ToArray() is [{ } structure]
                && !structure.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Any(n => !_conditions.GetCondition(n).Equals(_conditions.GetCondition(structure)))
                    ? new HlslAggregateTypes(compilation, program).CountComponents(new HlslValueType(element.Text, []))
                    : null;

        /// <summary>ハルシェーダーの属性を検査する。</summary>
        private void CheckHull(FunctionDeclarationSyntax function, ImmutableArray<FunctionDeclarationSyntax> functions)
        {
            const string shader = "ハルシェーダー";
            CheckChoice(function, "domain", shader, "tri", "quad", "isoline");
            CheckChoice(function, "partitioning", shader, "integer", "fractional_even", "fractional_odd", "pow2");

            CheckChoice(function, "outputtopology", shader, "triangle_cw", "triangle_ccw", "line", "point");

            if (Find(function, "outputtopology") is { ArgumentTokens: [{ Text: "\"line\"" }] } topology
                && Find(function, "domain") is { ArgumentTokens: [{ Text: "\"tri\"" or "\"quad\"" } domain] })
            {
                ReportSignature(function, topology.NameToken, $"[outputtopology(\"line\")] は、[domain({domain.Text})] と組み合わせられません。[domain(\"isoline\")] だけで使用できます。");
            }

            if (Find(function, "outputcontrolpoints") is not { } points)
            {
                ReportSignature(function, function.NameToken, $"{shader} '{function.Name}' に [outputcontrolpoints(n)] の属性がありません。");
            }
            else if (points.ArgumentTokens is [{ } number])
            {
                foreach ((SymbolCondition when, long[] value) in Values(function, _binder.GetLiteralValues(number, function)).Where(v => v.Values[0] is 0 or > 32))
                {
                    if (value[0] == 0)
                    {
                        // FXC は 0 を受け付ける。
                        Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, points.NameToken, HlslCompilerSet.Dxc, "[outputcontrolpoints(0)] は指定できません。1 以上の値を指定してください。");
                        continue;
                    }

                    ReportSignature(function, when, points.NameToken, $"[outputcontrolpoints({value[0]})] は指定できません。制御点は 32 個までです。");
                }
            }

            FunctionDeclarationSyntax? patchConstant = null;

            if (Find(function, "patchconstantfunc") is not { } patch)
            {
                ReportSignature(function, function.NameToken, $"{shader} '{function.Name}' に [patchconstantfunc(\"関数の名前\")] の属性がありません。");
            }
            else if (patch.ArgumentTokens is [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal])
            {
                FunctionDeclarationSyntax[] targets = [.. functions.Where(f => f.Name == literal.Text.Trim('"'))];

                if (targets.Length == 0)
                {
                    ReportSignature(function, patch.NameToken, $"[patchconstantfunc] に指定した関数 {literal.Text} が存在しません。");
                }
                else if (PatchConstantOf(function, functions) is { } target)
                {
                    CheckSemantics(target);
                    CheckValueTypes(target, isPatchConstant: true);
                    CheckTessellationFactors(target, Find(function, "domain"), isOutput: true);
                    patchConstant = target;
                }
                else
                {
                    patchConstant = null;
                }

                // DXC は、多重定義のうち使用しない関数のパッチの仮引数も検査する。
                foreach (FunctionDeclarationSyntax overload in targets.Where(t => !ReferenceEquals(t, patchConstant)))
                {
                    CheckPatchDirections(overload);
                }
            }

            CheckPatches(function, patchConstant);
        }

        /// <summary>決まった文字列から 1 つを選ぶ属性を検査する。</summary>
        private void CheckChoice(FunctionDeclarationSyntax function, string name, string shader, params string[] choices)
        {
            if (Find(function, name) is not { } attribute)
            {
                ReportSignature(function, function.NameToken, $"{shader} '{function.Name}' に [{name}(\"{choices[0]}\")] などの属性がありません。");
            }
            else if (attribute.ArgumentTokens is [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal]
                     && !choices.Contains(literal.Text.Trim('"'), StringComparer.Ordinal))
            {
                ReportSignature(function, attribute.NameToken, $"[{name}({literal.Text})] は指定できません。{string.Join("・", choices.Select(c => $"\"{c}\""))} のどれかを指定してください。");
            }
        }

        /// <summary>関数の属性を探す。前方宣言だけに付けた属性も、定義に付けたものとして扱われる。</summary>
        private AttributeSyntax? Find(FunctionDeclarationSyntax function, string name)
            => function.Attributes.Concat(declared.Where(f => !f.IsDefinition && f.Name == function.Name).SelectMany(f => f.Attributes))
                .FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

        private void ReportSignature(FunctionDeclarationSyntax function, ShaderSyntaxToken at, string message)
            => ReportSignature(function, SymbolCondition.Always, at, message);

        private void ReportSignature(FunctionDeclarationSyntax function, SymbolCondition when, ShaderSyntaxToken at, string message)
            => Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, at, HlslCompilerSet.Both, message);

        private void Report(DiagnosticDescriptor descriptor, FunctionDeclarationSyntax function, SymbolCondition when, ShaderSyntaxToken at, HlslCompilerSet rejecting, string message)
        {
            if ((rejecting & compilers) == HlslCompilerSet.None || !compilation.IsReportable(at) || at.GetLocation() is not { } location)
            {
                return;
            }

            // CF0302 は、誤りにするコンパイラを 2 つ目の引数で示す。
            if (descriptor.Id == HlslRuleDescriptors.SystemValueSemanticNotAllowed.Id)
            {
                HlslCompilerSet used = rejecting & compilers;
                string names = used == HlslCompilerSet.Both ? "DXC・FXC" : used == HlslCompilerSet.Fxc ? "FXC" : "DXC";
                reported.AddConditional(program, function, when, descriptor, location, message, condition => [ConditionalReports.Describe(condition) + message, names]);
                return;
            }

            string text = message + rejecting.Suffix(compilers);
            reported.AddConditional(program, function, when, descriptor, location, text, condition => [ConditionalReports.Describe(condition) + text]);
        }
    }
}
