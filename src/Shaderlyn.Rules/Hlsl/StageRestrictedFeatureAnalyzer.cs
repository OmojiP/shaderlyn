using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;
using System.Collections.Immutable;

namespace Shaderlyn.Rules;

/// <summary>エントリポイントから直接または間接に使用される、ステージで禁止された破棄・微分・暗黙 LOD・順序付きリソースの命令を報告する。</summary>
/// <remarks>
/// 判定条件は FXC、DXC 1.8、slangc 2026.19 の実測に基づく。HLSL (HL0356) は使用箇所、Slang (SG0365) はエントリポイント名に報告する。
/// FXC ではコンピュートシェーダーの微分と暗黙 LOD も対象になる。slangc は暗黙 LOD を補い、レイトレーシングとメッシュのステージでは微分も受理する。
/// </remarks>
internal sealed class StageRestrictedFeatureAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>微分を使う組み込み関数。</summary>
    private static readonly ImmutableHashSet<string> Derivatives = ["ddx", "ddy", "ddx_coarse", "ddx_fine", "ddy_coarse", "ddy_fine", "fwidth"];

    /// <summary>LOD を指定しないテクスチャのメソッド。</summary>
    private static readonly ImmutableHashSet<string> ImplicitLodMethods = ["Sample", "SampleBias", "SampleCmp", "CalculateLevelOfDetail", "CalculateLevelOfDetailUnclamped"];

    /// <summary>LOD を指定しない DX9 の組み込み関数 (2 つの実引数の形。4 つの形は勾配を渡すので通る)。</summary>
    private static readonly ImmutableHashSet<string> ImplicitLodIntrinsics =
        ["tex1D", "tex2D", "tex3D", "texCUBE", "tex1Dbias", "tex2Dbias", "tex3Dbias", "texCUBEbias", "tex1Dproj", "tex2Dproj", "tex3Dproj", "texCUBEproj"];

    /// <summary>このアナライザーが Slang のステージを検査する、組み込みの関数か。</summary>
    internal static bool ChecksStage(string name) => name == "clip" || Derivatives.Contains(name);

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.StageRestrictedFeature, Slang.SlangRuleDescriptors.StageRestrictedFeature];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じ関数を複数のエントリポイントやバリアントの木から呼ぶので、同じ位置には 1 度だけ報告する。
        HashSet<Location> reported = [];
        ConditionalReports reports = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => f.IsDefinition)];
            HashSet<string> userFunctions = [.. functions.Select(f => f.Name)];
            ExpressionTypeBinder? binder = null;
            HlslConstantEvaluator? constants = null;
            HlslUnusedValue? unused = null;
            bool isLibrary = program.Unit.Target is { Stage: HlslShaderStage.Library };

            foreach ((FunctionDeclarationSyntax entry, string stage) in Entries(program, functions).Concat(compilation.IsSlang ? [] : StageIntrinsicAnalyzer.Nodes(functions)).Concat(StageIntrinsicAnalyzer.Exported(program, functions)))
            {
                ImmutableArray<SystemValueCompiler> compilers = SystemValueSemanticAnalyzer.CompilersOf(compilation, entry, program);

                if (compilers.IsEmpty)
                {
                    continue;
                }

                SymbolCondition compiled = StageOf(stage) is { } known ? program.GetStageCondition(known) : SymbolCondition.Always;
                (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites) =
                    ReachThroughTakenBranches(compilation, program, entry, compiled);
                Dictionary<FunctionDeclarationSyntax, SymbolCondition> paths = new(ReferenceEqualityComparer.Instance) { [entry] = SymbolCondition.Always };

                foreach (FunctionDeclarationSyntax function in reached)
                {
                    // Slang の [require(fragment)] (ステージを 1 つだけ書いた要件) の関数に、別のステージから届くもの (E36107)。
                    // [require] を 2 つ書いた関数は、どちらかを満たせばよいので見ない。
                    if (compilation.IsSlang
                        && function.Attributes.Where(a => a.Name == "require").ToArray() is [{ ArgumentTokens: [{ Kind: ShaderSyntaxKind.IdentifierToken } required] }]
                        && RequiredStage(required.Text) is { } requiredStage
                        && requiredStage != stage
                        && entry.NameToken.GetLocation() is { } entryLocation
                        && compilation.IsReportable(entry.NameToken)
                        && reported.Add(entryLocation))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(Slang.SlangRuleDescriptors.StageRestrictedFeature, entryLocation,
                            $"{StageName(stage)}のエントリポイント '{entry.Name}' から、[require({required.Text})] の関数 '{function.Name}' に届きます ({StageName(requiredStage)}でしか使用できません)。"));
                    }

                    if (function.Body is null)
                    {
                        continue;
                    }

                    foreach (ShaderSyntaxNode node in function.Body.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
                    {
                        bool isDeclared = false;

                        if (Classify(node, userFunctions, compilation.IsSlang, () => binder ??= compilation.GetExpressionTypeBinder(program), compilation.GetConditionMap()) is not { } feature
                            || !compilation.IsReportable(node)
                            // このステージのコンパイルに無いコード (#ifdef SHADER_STAGE_FRAGMENT の中など) は届かない。
                            || (!compiled.IsAlways && !compilation.GetConditionMap().IsPossible(compilation.GetEffectiveCondition(node, program).And(compiled)))
                            || (!(isDeclared = !compilation.IsSlang && ComparesLevelOfDetail(node, () => binder ??= compilation.GetExpressionTypeBinder(program)))
                                && IsInBranchNotTaken(node, function, callSites, () => binder ??= compilation.GetExpressionTypeBinder(program)))
                            // DXC は、ライブラリの中のラスタライザー順序付きビューを検査しない。
                            || (isLibrary && feature.Kind == Feature.RasterizerOrdered)
                            || (!compilation.IsSlang && !isDeclared && IsRemoved(node, feature.Kind, function.Body)))
                        {
                            continue;
                        }

                        if (compilation.IsSlang)
                        {
                            ReportSlang(context, entry, stage, function, node, feature, reported);
                        }
                        else
                        {
                            // FXC は、入力に依存しない値の微分を 0 に置き換える。
                            ImmutableArray<SystemValueCompiler> rejecting = feature.Kind == Feature.Derivative && compilers.Contains(SystemValueCompiler.Fxc)
                                    && !((InvocationExpressionSyntax)node).ArgumentExpressions.Any(a => VariesWithInput(a, function, compilation, program))
                                || (node is InvocationExpressionSyntax { TargetName: "clip" } discarding && discarding.ArgumentExpressions.All(IsUnsigned))
                                ? compilers.Remove(SystemValueCompiler.Fxc)
                                : compilers;

                            // FXC は、符号なしの値の clip を取り除く。
                            bool IsUnsigned(ExpressionSyntax argument)
                                => (binder ??= compilation.GetExpressionTypeBinder(program)).GetEvaluatorFor(argument).Evaluate(argument) is { } type
                                   && compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.BaseName is "uint" or "bool";

                            ReportHlsl(reports, program, entry, isDeclared && LaunchesCoalescing(entry, stage) ? "node-coalescing" : stage, node, PathCondition(function, callSites, compilation, program, paths), feature, rejecting);
                        }

                        // コンパイラは、結果を使用しない微分とサンプリングを、検査の前に取り除く。
                        bool IsRemoved(ShaderSyntaxNode used, Feature kind, BlockStatementSyntax body)
                        {
                            constants ??= new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program));
                            unused ??= new HlslUnusedValue(constants, program);

                            return MayBeRemoved(used, body, constants)
                                || (kind == Feature.Discard && used is InvocationExpressionSyntax clip && clip.ArgumentExpressions.All(a => IsNonNegative(a, constants)))
                                || (kind is Feature.Derivative or Feature.ImplicitLod
                                    && used is InvocationExpressionSyntax call
                                    && !HasStatus(call)
                                    && unused.IsUnused(call, body))
                                || (kind == Feature.RasterizerOrdered
                                    && used is ElementAccessExpressionSyntax or InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Load" } }
                                    && unused.IsUnused((ExpressionSyntax)used, body));
                        }
                    }
                }
            }
        }

        foreach (Diagnostic diagnostic in reports.Build())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>コンパイル時に、すべての成分が 0 以上に決まる値か。</summary>
    private static bool IsNonNegative(ExpressionSyntax value, HlslConstantEvaluator constants)
        => constants.Evaluate(value) is { Value: >= 0 }
           || (value is InvocationExpressionSyntax { TargetName: { } name } vector && name.StartsWith("float", StringComparison.Ordinal) && vector.ArgumentExpressions.All(a => IsNonNegative(a, constants)));

    /// <summary>エントリポイントから関数に到達する構成。特定できない場合はどの構成でも到達するものとする。</summary>
    private static SymbolCondition PathCondition(
        FunctionDeclarationSyntax function,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        Dictionary<FunctionDeclarationSyntax, SymbolCondition> known)
    {
        if (known.TryGetValue(function, out SymbolCondition path))
        {
            return path;
        }

        // 再帰する呼び出しでは、計算中の関数を「どの構成でも到達する」とみなす。
        known[function] = SymbolCondition.Always;

        SymbolCondition combined = SymbolCondition.Never;

        foreach (InvocationExpressionSyntax call in callSites.GetValueOrDefault(function) ?? [])
        {
            SymbolCondition caller = call.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } from
                ? PathCondition(from, callSites, compilation, program, known)
                : SymbolCondition.Always;

            combined = combined.Or(compilation.GetEffectiveCondition(call, program).And(caller));
        }

        return known[function] = combined.IsUnknown ? SymbolCondition.Always : combined;
    }

    /// <summary>タイル リソースの状態を受け取る、サンプリングの多重定義か。</summary>
    private static bool HasStatus(InvocationExpressionSyntax call)
        => call.Target is MemberAccessExpressionSyntax method && call.ArgumentExpressions.Count() == (method.Name == "Sample" ? 5 : 6);

    /// <summary>式の値が、エントリポイントの入力によって変わる可能性があるか。</summary>
    internal static bool VariesWithInput(ExpressionSyntax value, FunctionDeclarationSyntax function, ShaderCompilation compilation, AnalyzedProgram program)
        => VariesWithInput(value, function, compilation, program, new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance));

    private static bool VariesWithInput(ExpressionSyntax value, FunctionDeclarationSyntax function, ShaderCompilation compilation, AnalyzedProgram program, HashSet<SyntaxNode> visited)
        => value.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(identifier =>
        {
            if (compilation.GetExpressionTypeBinder(program).ResolveName(identifier) is not { Candidates: { IsDefaultOrEmpty: false } candidates })
            {
                return false;
            }

            if (candidates is not [{ Declarator: VariableDeclaratorSyntax variable }]
                || variable.FirstAncestorOrDefault<VariableDeclarationSyntax>() is not { } declaration
                || declaration.HasModifier("groupshared"))
            {
                return true;
            }

            bool isLocal = variable.Ancestors().Contains(function);

            if ((!isLocal && !declaration.HasModifier("static")) || !visited.Add(variable))
            {
                return false;
            }

            // 初期値のほかに書き込みが存在する変数は、入力によって変わるものとする。
            return MayWrite(isLocal ? function : program.Tree.Root, variable.Name, compilation, program)
                   || variable.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(e => VariesWithInput(e, function, compilation, program, visited));
        });

    private static bool MayWrite(ShaderSyntaxNode root, string name, ShaderCompilation compilation, AnalyzedProgram program)
        => root.DescendantNodesAndSelf().Any(n => n switch
        {
            AssignmentExpressionSyntax assignment => HlslWrite.RootOf(assignment.Left)?.Name == name,
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix => HlslWrite.RootOf(prefix.Operand)?.Name == name,
            PostfixUnaryExpressionSyntax postfix => HlslWrite.RootOf(postfix.Operand)?.Name == name,
            InvocationExpressionSyntax call => (call.TargetName is not { } called || !Derivatives.Contains(called) || !compilation.GetFunctionDeclarations(called, program).IsEmpty)
                                               && call.ArgumentExpressions.Any(a => HlslWrite.RootOf(a)?.Name == name),
            _ => false,
        });

    /// <summary>コンパイラが、条件の定数の値か前の <c>return</c> によって取り除く可能性のあるコードか。</summary>
    internal static bool MayBeRemoved(ShaderSyntaxNode node, BlockStatementSyntax body, HlslConstantEvaluator constants)
    {
        for (SyntaxNode child = node; !ReferenceEquals(child, body) && child.Parent is { } parent; child = parent)
        {
            bool isRemoved = parent switch
            {
                ConditionalExpressionSyntax choice when !ReferenceEquals(child, choice.Condition) => IsNotChosen(choice.Condition, ReferenceEquals(child, choice.WhenTrue)),
                IfStatementSyntax branch when !ReferenceEquals(child, branch.Condition) => IsNotChosen(branch.Condition, ReferenceEquals(child, branch.ThenStatement)),
                WhileStatementSyntax loop when !ReferenceEquals(child, loop.Condition) => IsNotChosen(loop.Condition, whenTrue: true),
                ForStatementSyntax { Condition: { } condition } loop when ReferenceEquals(child, loop.Body)
                    => IsNotChosen(condition, whenTrue: true) || IndexRangeAnalyzer.ValuesOf(loop, constants) is { Count: 0 },
                BlockStatementSyntax block => block.Statements.TakeWhile(s => !ReferenceEquals(s, child)).Any(Leaves),
                _ => false,
            };

            if (isRemoved)
            {
                return true;
            }
        }

        return false;

        bool IsNotChosen(ExpressionSyntax condition, bool whenTrue) => constants.Evaluate(condition) is { } value && value.Value != 0 != whenTrue;

        bool Leaves(ShaderSyntaxNode statement) => statement switch
        {
            JumpStatementSyntax or ReturnStatementSyntax => true,
            IfStatementSyntax exit when constants.Evaluate(exit.Condition) is { } value
                => (value.Value != 0 ? exit.ThenStatement : exit.ElseStatement)?.DescendantNodesAndSelf().Any(n => n is JumpStatementSyntax or ReturnStatementSyntax) == true,
            _ => false,
        };
    }

    /// <summary>エントリポイントから到達するすべての呼び出しで実行されない分岐かを判定する。</summary>
    /// <param name="node">到達可能性を調べるノード。</param>
    /// <param name="function">ノードを含む関数。</param>
    /// <param name="callSites">エントリポイントから到達する呼び出しを関数ごとにまとめたもの。</param>
    /// <param name="binder">必要時に作成する、構成ごとの定数値の評価器。</param>
    /// <remarks>
    /// FXC は定数の実引数により到達しない分岐を、ステージの制約に違反する命令の生成前に削除する。
    /// <c>if</c> と三項演算子で、条件が書き換えられていない仮引数またはその否定であり、すべての呼び出しで定数または定数の既定値を使用する場合に判定する。
    /// </remarks>
    internal static bool IsInBranchNotTaken(
        ShaderSyntaxNode node,
        FunctionDeclarationSyntax function,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites,
        Func<ExpressionTypeBinder> binder)
    {
        if (function.Body is not { } body)
        {
            return false;
        }

        SyntaxNode child = node;

        while (!ReferenceEquals(child, body) && child.Parent is { } parent)
        {
            (ExpressionSyntax Condition, bool WhenTrue)? branch = parent switch
            {
                ConditionalExpressionSyntax conditional when ReferenceEquals(child, conditional.WhenTrue) => (conditional.Condition, true),
                ConditionalExpressionSyntax conditional when ReferenceEquals(child, conditional.WhenFalse) => (conditional.Condition, false),
                IfStatementSyntax statement when ReferenceEquals(child, statement.ThenStatement) => (statement.Condition, true),
                IfStatementSyntax statement when ReferenceEquals(child, statement.ElseStatement) => (statement.Condition, false),
                _ => null,
            };

            if (branch is { } found && IsNeverTaken(function, body, found.Condition, found.WhenTrue, callSites, binder))
            {
                return true;
            }

            child = parent;
        }

        return false;
    }

    /// <summary>仮引数を条件にした分岐の片側が、どの呼び出しでも通らないかを判定する (<see cref="IsInBranchNotTaken"/>)。</summary>
    /// <param name="function">分岐を含む関数。</param>
    /// <param name="body">その本体。</param>
    /// <param name="condition">分岐の条件。</param>
    /// <param name="whenTrue">条件が成り立つ側か。</param>
    /// <param name="callSites">関数ごとの呼び出し。</param>
    /// <param name="binder">リテラルの構成ごとの値を求める仕組み (必要になったときに作る)。</param>
    /// <returns>どの呼び出しでも通らなければ <see langword="true"/>。</returns>
    private static bool IsNeverTaken(
        FunctionDeclarationSyntax function,
        BlockStatementSyntax body,
        ExpressionSyntax condition,
        bool whenTrue,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites,
        Func<ExpressionTypeBinder> binder)
    {
        bool negated = false;
        ExpressionSyntax operand = Unparenthesize(condition);

        while (operand is PrefixUnaryExpressionSyntax { OperatorToken.Text: "!" } not)
        {
            negated = !negated;
            operand = Unparenthesize(not.Operand);
        }

        if (operand is not IdentifierExpressionSyntax { Name: var name })
        {
            return false;
        }

        ParameterSyntax[] parameters = [.. function.ParameterList];
        int index = Array.FindIndex(parameters, p => p.Name == name);

        if (index < 0
            || IsAssigned(body, name)
            || !callSites.TryGetValue(function, out List<InvocationExpressionSyntax>? calls)
            || calls.Count == 0)
        {
            return false;
        }

        foreach (InvocationExpressionSyntax call in calls)
        {
            ExpressionSyntax? argument = call.ArgumentExpressions.ElementAtOrDefault(index) ?? parameters[index].DefaultValue;

            // 条件の値がこの側を選ぶ呼び出しがあれば、通る。値を持つシンボルの値 (条件ごとの定数) は構成ごとに見て、
            // どれかの構成でこの側を選べば通る (値ごとの木では、その値の木で通り、このルールは構成の条件を添えずに報告する)。
            if (ConstantTruths(argument, call, binder) is not { IsEmpty: false } values || values.Any(value => (value != negated) == whenTrue))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>関数の本体で、その名前に代入しているかを判定する。</summary>
    /// <param name="body">関数の本体。</param>
    /// <param name="name">仮引数の名前。</param>
    /// <returns>代入・増減していれば <see langword="true"/>。</returns>
    private static bool IsAssigned(BlockStatementSyntax body, string name)
    {
        ShaderSyntaxToken? previous = null;
        bool previousIsName = false;

        foreach (ShaderSyntaxToken token in body.DescendantTokens())
        {
            if (previousIsName && token.Text is "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=" or "<<=" or ">>=" or "++" or "--")
            {
                return true;
            }

            if (token.Text == name && previous?.Text is "++" or "--")
            {
                return true;
            }

            previousIsName = token.Kind == ShaderSyntaxKind.IdentifierToken && token.Text == name;
            previous = token;
        }

        return false;
    }

    /// <summary>実引数が定数の真偽なら、構成ごとの真偽を返す。</summary>
    /// <param name="argument">実引数 (省略した場合は既定値)。</param>
    /// <param name="call">実引数を書いた呼び出し。整数のリテラルの、構成ごとの値を求める位置。</param>
    /// <param name="binder">リテラルの構成ごとの値を求める仕組み。</param>
    /// <returns><c>true</c>・<c>false</c>・整数のリテラルなら、構成ごとの真偽 (重複を除く)。それ以外は空。</returns>
    /// <remarks>
    /// <c>true</c>・<c>false</c> は識別子の式として解析される。
    /// 整数のリテラルは、値を持つシンボルから展開した値 (条件ごとの定数) なら構成ごとに値が違う (<see cref="ExpressionTypeBinder.GetLiteralValues"/>)。
    /// </remarks>
    private static ImmutableArray<bool> ConstantTruths(ExpressionSyntax? argument, InvocationExpressionSyntax call, Func<ExpressionTypeBinder> binder)
        => (argument is null ? null : Unparenthesize(argument)) switch
        {
            IdentifierExpressionSyntax { Name: "true" } => [true],
            IdentifierExpressionSyntax { Name: "false" } => [false],
            // 書き方は今までどおり、接尾辞の無い 10 進の整数に限る。値は構成ごとに求める。
            LiteralExpressionSyntax literal
                when long.TryParse(literal.Token.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _)
                => [.. binder().GetLiteralValues(literal.Token, call).Select(c => c.Value != 0).Distinct()],
            _ => [],
        };

    /// <summary>括弧を外した式を返す。</summary>
    private static ExpressionSyntax Unparenthesize(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }

    /// <summary>エントリポイントから、どれかの呼び出しで通る分岐の中の呼び出しだけをたどって、届く関数とその呼び出しを求める。</summary>
    /// <param name="compilation">コンパイル。</param>
    /// <param name="program">木。</param>
    /// <param name="entry">エントリポイント。</param>
    /// <param name="compiled">エントリポイントのステージをコンパイルする構成の条件。この構成に無い呼び出しはたどらない。</param>
    /// <returns>エントリポイントと、そこから届く関数 (たどった順)。呼ばれる関数ごとの、たどった呼び出し (多重定義が 1 つに決まらない呼び出しは、候補のすべてに入れる)。</returns>
    /// <remarks>
    /// <para>
    /// 報告する箇所と、通らない分岐は、別の関数にあることが多い。
    /// HDRP の <c>GetBlendMask</c> の通らない側が呼ぶ <c>SampleUVMapping</c> の中の SampleBias は、<c>SampleUVMapping</c> の中だけを見ても通らないと分からない。
    /// 通らない分岐の中の呼び出し (<see cref="IsInBranchNotTaken"/>) はたどらない。
    /// </para>
    /// <para>
    /// 呼び出しを外すと、呼ばれる関数の呼び出しが減り、別の分岐も通らなくなることがある。変わらなくなるまで、たどり直す。
    /// 外すのは呼び出しだけなので、繰り返すたびに外す呼び出しは増えるだけで、必ず終わる。
    /// </para>
    /// </remarks>
    internal static (List<FunctionDeclarationSyntax> Reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> CallSites) ReachThroughTakenBranches(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax entry,
        SymbolCondition compiled)
    {
        Dictionary<InvocationExpressionSyntax, IEnumerable<FunctionDeclarationSyntax>> resolved = new(ReferenceEqualityComparer.Instance);
        HashSet<InvocationExpressionSyntax> notTaken = new(ReferenceEqualityComparer.Instance);
        ExpressionTypeBinder? binder = null;

        while (true)
        {
            List<FunctionDeclarationSyntax> reached = [entry];
            HashSet<FunctionDeclarationSyntax> visited = new(ReferenceEqualityComparer.Instance) { entry };
            Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> sites = new(ReferenceEqualityComparer.Instance);

            for (int i = 0; i < reached.Count; i++)
            {
                if (reached[i].Body is not { } body)
                {
                    continue;
                }

                foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (notTaken.Contains(call)
                        || (!compiled.IsAlways && !compilation.GetConditionMap().IsPossible(compilation.GetEffectiveCondition(call, program).And(compiled))))
                    {
                        continue;
                    }

                    if (!resolved.TryGetValue(call, out IEnumerable<FunctionDeclarationSyntax>? callees))
                    {
                        callees = [.. compilation.ResolveCallees(call, program)];
                        resolved[call] = callees;
                    }

                    foreach (FunctionDeclarationSyntax callee in callees)
                    {
                        if (!sites.TryGetValue(callee, out List<InvocationExpressionSyntax>? list))
                        {
                            list = [];
                            sites[callee] = list;
                        }

                        list.Add(call);

                        if (visited.Add(callee))
                        {
                            reached.Add(callee);
                        }
                    }
                }
            }

            bool changed = false;

            foreach (FunctionDeclarationSyntax function in reached)
            {
                if (function.Body is not { } body)
                {
                    continue;
                }

                foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (!notTaken.Contains(call) && resolved.ContainsKey(call) && IsInBranchNotTaken(call, function, sites, () => binder ??= compilation.GetExpressionTypeBinder(program)))
                    {
                        notTaken.Add(call);
                        changed = true;
                    }
                }
            }

            if (!changed)
            {
                return (reached, sites);
            }
        }
    }

    /// <summary><c>[require(…)]</c> に書いたステージの名前を、<see cref="Entries"/> のステージの名前にする。ステージでなければ <see langword="null"/>。</summary>
    private static string? RequiredStage(string atom) => atom switch
    {
        "fragment" or "pixel" => "pixel",
        "raygen" or "raygeneration" => "raygeneration",
        "vertex" or "compute" or "geometry" or "hull" or "domain" or "mesh" or "amplification" or "intersection" or "anyhit" or "closesthit" or "miss" or "callable" => atom,
        _ => null,
    };

    /// <summary>機能の種類。</summary>
    private enum Feature
    {
        /// <summary><c>discard</c> と <c>clip</c>。</summary>
        Discard,

        /// <summary>微分。</summary>
        Derivative,

        /// <summary>LOD を指定しないサンプリング。</summary>
        ImplicitLod,

        /// <summary><c>RasterizerOrdered</c> で始まるリソースの要素の読み取りと書き込み。</summary>
        RasterizerOrdered,

        /// <summary><c>EvaluateAttribute</c> で始まる入力の補間と、レンダーターゲットのサンプルの情報。</summary>
        AttributeEvaluation,
    }

    /// <summary>ステージで制限される機能か。違えば <see langword="null"/>。</summary>
    private static (Feature Kind, string Name)? Classify(SyntaxNode node, HashSet<string> userFunctions, bool slang, Func<ExpressionTypeBinder> binder, ConditionMap conditions)
    {
        switch (node)
        {
            case JumpStatementSyntax { Keyword.Text: "discard" }:
                return (Feature.Discard, "discard");

            case InvocationExpressionSyntax { TargetName: { } name } call when !userFunctions.Contains(name):
                if (name == "clip")
                {
                    return (Feature.Discard, "clip");
                }

                if (!slang && (AttributeAtVertexAnalyzer.Evaluations.Contains(name) || name is "GetRenderTargetSampleCount" or "GetRenderTargetSamplePosition") && !AttributeAtVertexAnalyzer.IsUnused(call))
                {
                    return (Feature.AttributeEvaluation, name);
                }

                if (Derivatives.Contains(name))
                {
                    return (Feature.Derivative, name);
                }

                if (!slang && name.StartsWith("Interlocked", StringComparison.Ordinal) && call.ArgumentExpressions.FirstOrDefault() is { } destination)
                {
                    return Ordered(destination, binder);
                }

                return !slang && ImplicitLodIntrinsics.Contains(name) && call.ArgumentExpressions.Count() == 2 ? (Feature.ImplicitLod, name) : null;

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access }
                when !slang && ImplicitLodMethods.Contains(access.Name)
                     && IsTexture(binder(), conditions, access):
                return (Feature.ImplicitLod, access.Name);

            case AssignmentExpressionSyntax assignment when !slang:
                return Ordered(assignment.Left, binder);

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix when !slang:
                return Ordered(prefix.Operand, binder);

            case PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } postfix when !slang:
                return Ordered(postfix.Operand, binder);

            case ElementAccessExpressionSyntax read when !slang && !IsWriteTarget(read):
                return OrderedType(read.Target, binder);

            // GetDimensions の結果は引数に書き込むため、使用しない場合と区別できない。
            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } method }
                when !slang && (method.Name == "Load" || method.Name.StartsWith("Store", StringComparison.Ordinal) || method.Name.StartsWith("Interlocked", StringComparison.Ordinal)):
                return OrderedType(method.Target, binder);

            default:
                return null;
        }
    }

    /// <summary>書き込む先が <c>RasterizerOrdered</c> で始まるリソースの要素なら、その機能を返す。</summary>
    private static (Feature Kind, string Name)? Ordered(ExpressionSyntax target, Func<ExpressionTypeBinder> binder)
    {
        while (true)
        {
            switch (target)
            {
                case ElementAccessExpressionSyntax element:
                    if (OrderedType(element.Target, binder) is { } found)
                    {
                        return found;
                    }

                    target = element.Target;
                    break;

                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                    target = member.Target;
                    break;

                case ParenthesizedExpressionSyntax parenthesized:
                    target = parenthesized.Expression;
                    break;

                default:
                    return null;
            }
        }
    }

    /// <summary>代入・増減・Interlocked の関数の対象に含まれる要素か。</summary>
    private static bool IsWriteTarget(ExpressionSyntax element)
    {
        ExpressionSyntax node = element;

        while (node.Parent is MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax || (node.Parent is ElementAccessExpressionSyntax outer && ReferenceEquals(outer.Target, node)))
        {
            node = (ExpressionSyntax)node.Parent;
        }

        return node.Parent switch
        {
            AssignmentExpressionSyntax assignment => ReferenceEquals(assignment.Left, node),
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax => true,
            InvocationExpressionSyntax { TargetName: { } name } => name.StartsWith("Interlocked", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static (Feature Kind, string Name)? OrderedType(ExpressionSyntax resource, Func<ExpressionTypeBinder> binder)
        => binder().GetEvaluatorFor(resource).Evaluate(resource) is { } type && type.StartsWith("RasterizerOrdered", StringComparison.Ordinal)
            ? (Feature.RasterizerOrdered, type)
            : null;

    /// <summary>メソッドを呼ぶ値がテクスチャーか。</summary>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="access">メソッドを選ぶ <c>.</c> の式。</param>
    /// <returns>テクスチャーなら <see langword="true"/>。</returns>
    /// <remarks>
    /// 型が構成によって変わる値 (<c>#ifdef _A</c> で <c>Texture2D</c>、<c>#else</c> で <c>Texture2DArray</c> と宣言した変数) は、
    /// 構成ごとに型を求め、どれかの構成でテクスチャーになれば使用しているものとする。
    /// このルールは、条件の中の機能も構成の条件を添えずに報告するので、それと揃える。
    /// </remarks>
    private static bool IsTexture(ExpressionTypeBinder binder, ConditionMap conditions, MemberAccessExpressionSyntax access)
    {
        if (binder.GetEvaluatorFor(access.Target).Evaluate(access.Target) is { } receiver)
        {
            return receiver.StartsWith("Texture", StringComparison.Ordinal);
        }

        return binder.EnumerateAssumptions(access, access.Target, conditions)
            .Any(assumption => binder.GetEvaluatorFor(access, assumption, conditions).Evaluate(access.Target) is { } type
                               && type.StartsWith("Texture", StringComparison.Ordinal));
    }

    /// <summary>比較サンプラーを渡した <c>CalculateLevelOfDetail</c> か。DXC は、実行されない分岐の中でも検査する。</summary>
    private static bool ComparesLevelOfDetail(ShaderSyntaxNode node, Func<ExpressionTypeBinder> binder)
        => node is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "CalculateLevelOfDetail" or "CalculateLevelOfDetailUnclamped" } } call
           && call.ArgumentExpressions.FirstOrDefault() is { } sampler
           && binder().GetEvaluatorFor(sampler).Evaluate(sampler) == "SamplerComparisonState";

    private static bool LaunchesCoalescing(FunctionDeclarationSyntax entry, string stage)
        => stage == "node" && entry.Attributes.Any(a => a.Is("NodeLaunch") && a.ArgumentTokens.Any(t => string.Equals(t.Text, "\"coalescing\"", StringComparison.OrdinalIgnoreCase)));

    /// <summary>ステージの名前 (<see cref="Entries"/>) に当たるステージ。</summary>
    internal static HlslShaderStage? StageOf(string stage) => stage switch
    {
        "vertex" => HlslShaderStage.Vertex,
        "pixel" => HlslShaderStage.Pixel,
        "geometry" => HlslShaderStage.Geometry,
        "hull" => HlslShaderStage.Hull,
        "domain" => HlslShaderStage.Domain,
        "raygeneration" or "intersection" or "anyhit" or "closesthit" or "miss" or "callable" => HlslShaderStage.Library,
        _ => null,
    };

    /// <summary>ステージの分かるエントリポイントと、ステージの名前 (<c>[shader("…")]</c> に書く名前。ピクセルシェーダーは pixel)。</summary>
    internal static IEnumerable<(FunctionDeclarationSyntax Function, string Stage)> Entries(AnalyzedProgram program, ImmutableArray<FunctionDeclarationSyntax> functions)
    {
        HashSet<FunctionDeclarationSyntax> seen = new(ReferenceEqualityComparer.Instance);

        // レイトレーシングのステージ ([shader("closesthit")] など) は EntryFunctions が返さないので、属性から読む。
        // ステージを 1 つ指定してコンパイルする場合は、[shader] を付けたほかの関数をエントリポイントとして扱わない。
        foreach (FunctionDeclarationSyntax function in program.Unit.Target is null or { Stage: HlslShaderStage.Library } ? functions : [])
        {
            if (function.Attributes.FirstOrDefault(a => a.Is("shader")) is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal] }
                && literal.Text.Trim('"') is var name
                && name is "raygeneration" or "intersection" or "anyhit" or "closesthit" or "miss" or "callable"
                && seen.Add(function))
            {
                yield return (function, name);
            }
        }

        foreach ((FunctionDeclarationSyntax function, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
        {
            if (seen.Add(function))
            {
                yield return (function, stage switch
                {
                    HlslShaderStage.Vertex => "vertex",
                    HlslShaderStage.Pixel => "pixel",
                    HlslShaderStage.Compute => "compute",
                    HlslShaderStage.Geometry => "geometry",
                    HlslShaderStage.Hull => "hull",
                    HlslShaderStage.Domain => "domain",
                    HlslShaderStage.Mesh => "mesh",
                    _ => "amplification",
                });
            }

            // パッチ定数関数も、ハルシェーダーとしてコンパイルする。
            if (stage == HlslShaderStage.Hull
                && function.Attributes.FirstOrDefault(a => a.Is("patchconstantfunc")) is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } patch] }
                && functions.Where(f => f.Name == patch.Text.Trim('"')).ToArray() is [{ } constant]
                && seen.Add(constant))
            {
                yield return (constant, "hull");
            }
        }
    }

    /// <summary>HLSL: 使用した箇所に報告する。</summary>
    private static void ReportHlsl(
        ConditionalReports reports,
        AnalyzedProgram program,
        FunctionDeclarationSyntax entry,
        string stage,
        ShaderSyntaxNode node,
        SymbolCondition path,
        (Feature Kind, string Name) feature,
        ImmutableArray<SystemValueCompiler> compilers)
    {
        // 微分と LOD を指定しないサンプリングは、頂点・ジオメトリ・ハル・ドメインとレイトレーシングのシェーダーではどのコンパイラも誤りにする。
        // コンピュートシェーダーのサンプリングは FXC だけ (DXC はシェーダーモデル 6.6 から使用できる)。FXC はコンピュートシェーダーの微分を誤りにしない。
        string[] rejecting = feature.Kind switch
        {
            Feature.Discard or Feature.RasterizerOrdered or Feature.AttributeEvaluation when stage != "pixel" => [.. compilers.Select(NameOf)],
            Feature.Derivative or Feature.ImplicitLod when stage is "vertex" or "geometry" or "hull" or "domain"
                or "raygeneration" or "intersection" or "anyhit" or "closesthit" or "miss" or "callable" or "node-thread" or "node-coalescing" => [.. compilers.Select(NameOf)],
            Feature.ImplicitLod when stage == "compute" => [.. compilers.Where(c => c == SystemValueCompiler.Fxc).Select(NameOf)],
            _ => [],
        };

        if (rejecting.Length == 0 || Location(node) is not { } location)
        {
            return;
        }

        string what = feature.Kind switch
        {
            Feature.Discard or Feature.AttributeEvaluation => $"{feature.Name} はピクセルシェーダーでしか使用できません",
            Feature.RasterizerOrdered => $"{feature.Name} はピクセルシェーダーでしか使用できません",
            Feature.Derivative => $"{feature.Name} (微分) は{StageName(stage)}では使用できません",
            _ => $"{feature.Name} (LOD を指定しないサンプリング) は{StageName(stage)}では使用できません",
        };

        string fix = feature.Kind switch
        {
            Feature.ImplicitLod when feature.Name.StartsWith("tex", StringComparison.Ordinal) => $"LOD を指定する {feature.Name.Replace("bias", string.Empty, StringComparison.Ordinal).Replace("proj", string.Empty, StringComparison.Ordinal)}lod を使用してください。",
            Feature.ImplicitLod when feature.Name.StartsWith("SampleCmp", StringComparison.Ordinal) => "SampleCmpLevelZero を使用してください。",
            Feature.ImplicitLod when feature.Name.StartsWith("Calculate", StringComparison.Ordinal) => string.Empty,
            Feature.ImplicitLod => "LOD を指定する SampleLevel を使用してください。",
            Feature.RasterizerOrdered => $"{feature.Name.Replace("RasterizerOrdered", "RW", StringComparison.Ordinal)} を使用してください。",
            _ => string.Empty,
        };

        string message = $"{what}。{StageName(stage)}{(stage == StageIntrinsicAnalyzer.Library ? string.Empty : "のエントリポイント")} '{entry.Name}' から届きます ({string.Join("・", rejecting)} がコンパイルの誤りにします)。{fix}".TrimEnd();

        // 複数の Pass とエントリポイントから到達する箇所は、最初のエントリポイントの名前で 1 件にまとめる。
        reports.Add(program, node, path, HlslRuleDescriptors.StageRestrictedFeature, location, string.Empty, when => [ConditionalReports.Describe(when) + message]);
    }

    /// <summary>Slang: slangc と同じく、エントリポイントの名前に報告する。</summary>
    private static void ReportSlang(
        SyntaxTreeAnalysisContext context,
        FunctionDeclarationSyntax entry,
        string stage,
        FunctionDeclarationSyntax function,
        SyntaxNode node,
        (Feature Kind, string Name) feature,
        HashSet<Location> reported)
    {
        // discard と clip はフラグメントシェーダーだけ。微分は頂点・ジオメトリ・ハル・ドメインのシェーダーで誤り
        // (レイトレーシングとメッシュは slangc が通し、コンピュートは [numthreads] の大きさで決まる)。
        bool rejected = feature.Kind switch
        {
            Feature.Discard => stage != "pixel",
            Feature.Derivative => stage is "vertex" or "geometry" or "hull" or "domain",
            _ => false,
        };

        if (!rejected || entry.NameToken.GetLocation() is not { } location || !reported.Add(location))
        {
            return;
        }

        string where = ReferenceEquals(function, entry)
            ? $"{Line(node)} 行目"
            : $"'{function.Name}' の {Line(node)} 行目";

        string what = feature.Kind == Feature.Discard ? "フラグメントシェーダーでしか使用できない" : $"{StageName(stage)}では使用できない微分の";

        context.ReportDiagnostic(Diagnostic.Create(Slang.SlangRuleDescriptors.StageRestrictedFeature, location,
            $"{StageName(stage)}のエントリポイント '{entry.Name}' から、{what} {feature.Name} ({where}) に届きます。"));
    }

    private static Location? Location(SyntaxNode node) => node switch
    {
        JumpStatementSyntax jump => jump.Keyword.GetLocation(),
        ShaderSyntaxNode shader => shader.GetLocation(),
        _ => null,
    };

    private static int Line(SyntaxNode node) => Location(node) is { } location ? location.LineSpan.Start.Line + 1 : 0;

    private static string NameOf(SystemValueCompiler compiler) => compiler switch
    {
        SystemValueCompiler.Fxc => "FXC",
        SystemValueCompiler.Dxc => "DXC",
        _ => "slangc",
    };

    internal static string StageName(string stage) => stage switch
    {
        "vertex" => "頂点シェーダー",
        "pixel" => "ピクセルシェーダー",
        "compute" => "コンピュートシェーダー",
        "geometry" => "ジオメトリシェーダー",
        "hull" => "ハルシェーダー",
        "domain" => "ドメインシェーダー",
        "mesh" => "メッシュシェーダー",
        "amplification" => "増幅シェーダー",
        "node" => "ノードシェーダー",
        "node-thread" => "thread で起動するノードシェーダー",
        StageIntrinsicAnalyzer.Library => "ライブラリからエクスポートされる関数",
        _ => $"{stage} シェーダー",
    };
}
