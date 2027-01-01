using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Unreal.Rules;

/// <summary>Direct3D 12 の SM6 向けのコンパイルで、エンジンか DXC が異常終了する書き方を報告する (UE0006)。</summary>
/// <remarks>規則は、Unreal Engine 5.5 の実測に基づく。単体の DXC では、どれも成功する。</remarks>
internal sealed class Direct3DLimitAnalyzer : SemanticRuleAnalyzer
{
    private const int MeasuredCompiler = 108;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnrealRuleDescriptors.UnsupportedInDirect3D];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.Environment is not HlslEnvironment { Name: UnrealOptions.EnvironmentName, Options.DxilCompilerVersion: MeasuredCompiler })
        {
            return;
        }

        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in (IEnumerable<AnalyzedProgram>)[.. compilation.Programs, .. compilation.SymbolVariants])
        {
            // エントリポイントが不明なファイルは、コンパイルされる関数を特定できない。
            if (program.Tree.Language is HlslLanguageOptions && !program.EntryPoints.IsDefaultOrEmpty)
            {
                new Check(compilation, program, reported).Run();
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private sealed class Check(ShaderCompilation compilation, AnalyzedProgram program, ReportedLocations reported)
    {
        private readonly HlslAggregateTypes _types = new(compilation, program);

        public void Run()
        {
            HlslConstantEvaluator constants = new(compilation, program, _types);

            CheckTemplateMembers();

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, [.. program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Where(f => f.IsDefinition)]))
            {
                SymbolCondition compiled = program.GetStageCondition(stage);
                (List<FunctionDeclarationSyntax> reached, _) = StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, compiled);
                Dictionary<FunctionDeclarationSyntax, SymbolCondition> paths = new(ReferenceEqualityComparer.Instance) { [entry] = SymbolCondition.Always };

                CheckPreciseOutput(entry, constants, compiled);

                foreach (CalledFunction called in compilation.EnumerateCallees(entry, program))
                {
                    paths.TryAdd(called.Function, called.When);
                }

                foreach (FunctionDeclarationSyntax function in reached)
                {
                    if (function.Body is { } body && paths.TryGetValue(function, out SymbolCondition reaching))
                    {
                        CheckArrays(body, constants, reaching.And(compiled));
                    }
                }
            }
        }

        /// <summary>使用する、関数の外のリソースの配列。要素が 1 つの配列は、1 つのレジスタだけを使用する。</summary>
        private void CheckArrays(BlockStatementSyntax body, HlslConstantEvaluator constants, SymbolCondition path)
        {
            foreach (IdentifierExpressionSyntax use in body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
            {
                if (compilation.GetExpressionTypeBinder(program).ResolveName(use) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax } declaration } variable }] }
                    && !declaration.HasModifier("static") && !declaration.HasModifier("groupshared")
                    && _types.TypeOf(use) is { IsArray: true } type && type.Name is not ("ConstantBuffer" or "TextureBuffer") && (ResourceElementTypeAnalyzer.IsResource(type.Name) || type.Name == "RaytracingAccelerationStructure" || type.Name.StartsWith("RasterizerOrdered", StringComparison.Ordinal))
                    && !IsSingle(variable, type) && !IsInOtherSpace(variable) && !IsDiscarded(use, body, constants) && !StageRestrictedFeatureAnalyzer.MayBeRemoved(use, body, constants))
                {
                    Report(variable, variable.NameToken, path, $"Direct3D 12 の SM6 では、リソースの配列 '{variable.Name}' を使用できません。エンジンのコンパイルが異常終了します。リソースごとに変数を宣言してください。");
                }
            }
        }

        /// <summary><c>space0</c> 以外のレジスタに割り当てた変数か。エンジンは、リソースの一覧に含めない。</summary>
        private static bool IsInOtherSpace(VariableDeclaratorSyntax variable)
            => variable.Semantics.Any(s => s.Name == "register" && s.ArgumentTokens.Any(t => t.Text.StartsWith("space", StringComparison.Ordinal) && t.Text != "space0"));

        /// <summary>要素の数が 1 つの配列か。大きさを特定できない場合も 1 つとする。</summary>
        private bool IsSingle(VariableDeclaratorSyntax variable, HlslValueType type)
            => variable.AllArrayRanks is not [{ Text: "[" }, { Text: "]" }, ..]
               && (variable.IsArray ? compilation.GetExpressionTypeBinder(program).GetArrayLengths(variable) is not [{ Condition.IsAlways: true, Value: > 1 }] : IndexRangeAnalyzer.LengthOf(_types, type) is null or 1);

        /// <summary>結果を使用しない読み取りか。最適化で除かれ、リソースの一覧に含まれない。</summary>
        private bool IsDiscarded(IdentifierExpressionSyntax use, BlockStatementSyntax body, HlslConstantEvaluator constants)
        {
            ShaderSyntaxNode value = use;

            while (value.Parent is ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax
                or MemberAccessExpressionSyntax { Name: "Load" or "Sample" or "SampleLevel" or "SampleBias" or "SampleGrad" or "Gather" }
                || (value is MemberAccessExpressionSyntax && value.Parent is InvocationExpressionSyntax))
            {
                value = (ShaderSyntaxNode)value.Parent;
            }

            return value.Parent switch
            {
                ExpressionStatementSyntax => true,
                VariableDeclaratorSyntax copy => !IsKept(copy.Name),
                AssignmentExpressionSyntax assignment when assignment.Right == value => HlslWrite.RootOf(assignment.Left) is { } target && IsLocal(target) is { } isLocal && (!isLocal || !IsKept(target.Name)),
                _ => false,
            };

            // 関数の外の static 変数は、値を使用するかを特定できない。バッファーなどへの書き込みは、結果に含まれる。
            bool? IsLocal(IdentifierExpressionSyntax target)
                => compilation.GetExpressionTypeBinder(program).ResolveName(target) is not { Candidates: [{ Declarator: { } declarator }] } resolved || declarator is ParameterSyntax ? null
                    : resolved.Kind != DeclaredNameKind.Global ? true
                    : declarator.Parent is VariableDeclarationSyntax shared && shared.HasModifier("static") ? false : null;

            // 後で必ず代入し直す変数は、値を使用しない。実行時に決まる条件の代入では、代入しない場合に使用する。
            bool IsKept(string name)
            {
                IdentifierExpressionSyntax[] uses = [.. body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == name)];
                AssignmentExpressionSyntax[] replaced = [.. uses.Select(i => i.Parent).OfType<AssignmentExpressionSyntax>().Where(a => a.OperatorToken.Text == "=" && a.Left is IdentifierExpressionSyntax left && left.Name == name)];

                return uses.Any(i => HlslWrite.RootOf(i) is not null && !i.Ancestors().OfType<AssignmentExpressionSyntax>().Any(a => a.Left == i || a.Left.DescendantNodesAndSelf().Contains(i)))
                    && replaced.All(a => a.Right.DescendantNodesAndSelf().Contains(use) || a.Span.End <= use.Span.Start || a.Ancestors().TakeWhile(n => n != body).OfType<IfStatementSyntax>().Any(b => IsRuntime(b.Condition)));
            }

            bool IsRuntime(ExpressionSyntax condition) => constants.Evaluate(condition) is null && condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
                .Any(i => compilation.GetExpressionTypeBinder(program).ResolveName(i) is { Candidates: [{ Declarator: { } source }] } resolved
                    && (source is ParameterSyntax || (resolved.Kind == DeclaredNameKind.Global && source.Parent is VariableDeclarationSyntax shared && !shared.HasModifier("static"))));
        }

        /// <summary>関数の中で宣言した構造体の、<c>precise</c> を付けたベクトルに、コンパイル時に決まる値だけを代入しているか。</summary>
        /// <remarks>実行時に決まる値か、条件で分かれる代入が 1 つでもある場合は、成功する。</remarks>
        private void CheckPreciseOutput(FunctionDeclarationSyntax entry, HlslConstantEvaluator constants, SymbolCondition path)
        {
            if (entry.Body is not { } body)
            {
                return;
            }

            foreach (VariableDeclaratorSyntax output in body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>())
            {
                if (output.IsArray || output.Parent is not VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } declaration
                    || program.Structs.Where(s => s.Name == declaration.Type.Name).ToArray() is not [{ } structure])
                {
                    continue;
                }

                AssignmentExpressionSyntax[] writes = [.. body.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Where(a => HlslWrite.RootOf(a.Left)?.Name == output.Name)];
                bool isPassed = body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().SelectMany(c => c.ArgumentExpressions).Any(a => HlslWrite.RootOf(a)?.Name == output.Name);

                if (isPassed || !(output.Initializer is { } initial ? IsConstant(initial) : writes.Any(w => w.Left is IdentifierExpressionSyntax))
                    || !writes.All(w => IsConstant(w.Right) && w.Ancestors().TakeWhile(n => n != body).All(n => n is ExpressionStatementSyntax or BlockStatementSyntax)))
                {
                    continue;
                }

                foreach (MemberAccessExpressionSyntax target in writes.SelectMany(w => w.Left.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()).Where(m => m.Target is IdentifierExpressionSyntax))
                {
                    if (structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == target.Name)) is { } field && (field.HasModifier("precise") || declaration.HasModifier("precise"))
                        && _types.TypeOf(target) is { } type && _types.Describe(type) is { Kind: ShaderNumericKind.Vector })
                    {
                        Report(target, target.NameToken, path, $"Direct3D 12 の SM6 では、precise を付けた '{target.Name}' に、コンパイル時に決まる値だけを代入できません。DXC が異常終了します。precise を外してください。");
                        break;
                    }
                }
            }

            bool IsWritten(VariableDeclaratorSyntax variable, ShaderSyntaxNode scope) => constants.IsWritten(variable, scope)
                || scope.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => HlslWrite.RootOf(a.Left)?.Name == variable.Name);

            // 書き込まない static の変数と、その構造体のコピーの値は、コンパイル時に決まる。
            bool IsConstant(ExpressionSyntax value) => value.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Parent is not InvocationExpressionSyntax call || call.Target != i).All(i =>
                compilation.GetExpressionTypeBinder(program).ResolveName(i) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax source } variable }] } resolved
                    && (source.HasModifier("const") || !IsWritten(variable, resolved.Kind == DeclaredNameKind.Global ? program.Tree.Root : body))
                    && (variable.IsArray || _types.TypeOf(i) is not { } used || _types.Describe(used) is null)
                    && (source.HasModifier("static") || (resolved.Kind != DeclaredNameKind.Global && variable.Initializer is IdentifierExpressionSyntax copied && _types.TypeOf(copied) is { } type && _types.Describe(type) is null && IsConstant(copied))))
                && value.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().All(c => c.Target is IdentifierExpressionSyntax { Name: { } name }
                    && compilation.GetFunctionDeclarations(name, program).All(f => f.ParameterList.Count() == 0 && f.Body is { } inner && inner.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().All(r => r.Expression is { } returned && IsConstant(returned))));
        }

        /// <summary>構造体の外で定義した、構造体のテンプレートのメンバー。</summary>
        private void CheckTemplateMembers()
        {
            foreach (TemplateDeclarationSyntax template in program.Tree.Root.Declarations.OfType<TemplateDeclarationSyntax>())
            {
                (string? owner, ShaderSyntaxToken? name) = template.Declaration switch
                {
                    FunctionDeclarationSyntax { IsMethodDefinition: true } method => (method.OwnerName, method.NameToken),
                    IncompleteDeclarationSyntax { Tokens: [{ } type, { Text: "::" }, { } member, ..] } => (type.Text, member),
                    _ => (null, null),
                };

                if (owner is not null && name is not null && !template.ParameterTokens.IsEmpty && compilation.GetExpressionTypeBinder(program).IsTemplateStruct(owner))
                {
                    Report(template, name, SymbolCondition.Always, $"Direct3D 12 の SM6 では、テンプレートのメンバー '{name.Text}' を構造体の外で定義できません。DXC が異常終了します。構造体の中で定義してください。");
                }
            }
        }

        private void Report(ShaderSyntaxNode node, ShaderSyntaxToken at, SymbolCondition path, string message)
        {
            if (compilation.IsReportable(node) && at.GetLocation() is { } location)
            {
                reported.AddConditional(program, node, path, UnrealRuleDescriptors.UnsupportedInDirect3D, location, message, when => [ConditionalReports.Describe(when) + message]);
            }
        }
    }
}
