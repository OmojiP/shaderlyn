using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>HLSL の配列・ベクトル・行列の、範囲を超えた定数の添字を報告する (CF0510)。</summary>
/// <remarks>
/// 規則は DXC 1.10 と FXC 10.1 の実測に基づく。DXC は、値を直接読み書きする場所の添字だけを調べる。
/// 実行されない場所では、ベクトルと行列の添字だけを調べる。FXC は、実行するコードの添字を、変数の値と回数の決まったループをたどって調べる。
/// </remarks>
internal sealed class IndexRangeAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>値を順に調べる、ループの繰り返しの上限。</summary>
    private const int MaxIterations = 4096;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.ArrayIndexOutOfBounds];

    /// <summary>範囲を超えた添字。</summary>
    private readonly record struct Violation(string Target, int Length, long Index, HlslCompilerSet Compilers, bool IsWarning);

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        FxcReachability fxc = new(compilation);
        HlslOutputUse outputs = new(compilation);
        Dictionary<AnalyzedProgram, (HlslAggregateTypes Types, HlslConstantEvaluator Constants, HlslConstantEvaluator Components, HlslNodeAnalyzer.Scope Scope, PackOffsetAnalyzer.Layout Layout)> modelOf = [];
        HashSet<(string File, int Start)> warnings = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not ElementAccessExpressionSyntax access
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(access)
                || access.GetLocation() is not { } location)
            {
                continue;
            }

            if (!modelOf.TryGetValue(program, out var model))
            {
                HlslAggregateTypes types = new(compilation, program);
                modelOf.Add(program, model = (
                    types,
                    new HlslConstantEvaluator(compilation, program, types),
                    new HlslConstantEvaluator(compilation, program, types) { ResolvesComponents = true },
                    new HlslNodeAnalyzer.Scope(HlslRuleDescriptors.ArrayIndexOutOfBounds, compilation, program, HlslCompilerSets.Of(language), reported),
                    new PackOffsetAnalyzer.Layout(compilation, program, language)));
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            foreach ((SymbolCondition assumed, Violation found) in model.Types.Find(access, () => Find(program, language, compilers, model.Types, model.Constants, model.Components, model.Scope, model.Layout, fxc, outputs, access)))
            {
                if (assumed.IsAlways && reported.Contains(location))
                {
                    continue;
                }

                if (found.IsWarning)
                {
                    warnings.Add((location.FilePath, location.Span.Start));
                }

                string suffix = found.Compilers.Suffix(compilers);

                if (!assumed.IsAlways || conditions.GetCopyCondition(access) is not null)
                {
                    reported.AddConditional(
                        program,
                        access,
                        assumed,
                        HlslRuleDescriptors.ArrayIndexOutOfBounds,
                        location,
                        $"{found.Length}/{found.Index}",
                        when => [found.Target, found.Length, found.Index, (when.IsAlways ? string.Empty : $" ({ConditionalReports.Describe(when).TrimEnd('、')})") + suffix]);
                    continue;
                }

                reported.Add(location);
                context.ReportDiagnostic(WithSeverity(
                    Diagnostic.Create(HlslRuleDescriptors.ArrayIndexOutOfBounds, location, found.Target, found.Length, found.Index, suffix)));
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(WithSeverity(diagnostic));
        }

        // DXC の HLSL 2016 は、配列の範囲外の添字を警告にしてコンパイルする。
        Diagnostic WithSeverity(Diagnostic diagnostic)
            => warnings.Contains((diagnostic.Location.FilePath, diagnostic.Location.Span.Start)) ? diagnostic.WithSeverity(DiagnosticSeverity.Warning) : diagnostic;
    }

    private static IEnumerable<Violation> Find(
        AnalyzedProgram program,
        HlslLanguageOptions language,
        HlslCompilerSet compilers,
        HlslAggregateTypes types,
        HlslConstantEvaluator constants,
        HlslConstantEvaluator components,
        HlslNodeAnalyzer.Scope scope,
        PackOffsetAnalyzer.Layout layout,
        FxcReachability fxc,
        HlslOutputUse outputs,
        ElementAccessExpressionSyntax access)
    {
        HlslConstant? constant = constants.Evaluate(access.Index) ?? components.Evaluate(access.Index);
        bool isDxc2016 = language.Dialects is { IsDefaultOrEmpty: false } dialects
            && dialects.All(d => d.Compiler == HlslCompiler.Dxc && d.LanguageVersion == HlslLanguageVersion.Hlsl2016);

        // 値が決まらない添字も、ループの変数をたどって調べる。
        if (constant is null && (!access.Index.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any() || !access.Ancestors().TakeWhile(a => a is not FunctionDeclarationSyntax).Any(a => a is ForStatementSyntax)))
        {
            return [];
        }

        if (types.TypeOf(access.Target) is not { } target || (LengthOf(types, target) ?? (target.IsArray ? types.LengthOfInitializer(access.Target, target) : null)) is not { } length)
        {
            return [];
        }

        if (constant is null)
        {
            if (!fxc.IsCompiled(program, access))
            {
                return [];
            }

            long? inFxc = compilers.HasFlag(HlslCompilerSet.Fxc) && !IsDead(access, constants, HlslConstantForm.Propagated) ? FindInLoop(constants, access, length) : null;
            long? inDxc = !compilers.HasFlag(HlslCompilerSet.Dxc) ? null
                : IsLocalResourceArray(outputs.BinderOf(program), access.Target) ? FindInUnrolledLoop(program, constants, access, length, isDxc2016)
                : scope.Compilation.EmitsSpirv(program) ? null
                : FindUndefinedInUnrolledLoop(outputs.BinderOf(program), constants, types, access, length, ReadsOutsideBuffer, alsoDefined => AccessesMemory() || ReadsUndefined(alsoDefined));
            return (inFxc ?? inDxc) is { } outside
                ? [new Violation(Describe(access.Target), length, outside, (inFxc is null ? HlslCompilerSet.None : HlslCompilerSet.Fxc) | (inDxc is null ? HlslCompilerSet.None : HlslCompilerSet.Dxc), IsWarning: false)]
                : [];
        }

        long index = (long)Math.Truncate(constant.Value.Value);

        // 負の浮動小数は、符号なし整数への変換で 0 になる。
        if ((index >= 0 && index < length) || (index < 0 && constant.Value.Form == HlslConstantForm.Floating))
        {
            return [];
        }

        HlslCompilerSet rejecting = HlslCompilerSet.None;

        if (compilers.HasFlag(HlslCompilerSet.Dxc)
            && IsDirectUse(types, access, isMatrix: types.Describe(target) is { Kind: ShaderNumericKind.Matrix })
            && (target.IsArray
                ? constant.Value.Form == HlslConstantForm.Integer && !IsDead(access, constants, HlslConstantForm.Integer)
                : constant.Value.Form != HlslConstantForm.Propagated))
        {
            rejecting |= HlslCompilerSet.Dxc;
        }

        // DXIL を出力する DXC は、変数の値も調べる。
        bool checksValues = compilers.HasFlag(HlslCompilerSet.Dxc) && !scope.Compilation.EmitsSpirv(program);

        // 関数の中で宣言した配列のリソースは、最適化の後で、外のリソースに置き換えられる。
        if (checksValues
            && IsOwnResourceArray(outputs.BinderOf(program), access.Target)
            && !IsDead(access, constants, HlslConstantForm.Propagated)
            && fxc.IsCompiled(program, access)
            && HlslConstantEvaluator.FunctionOf(access)?.Body is { } body
            && IsKept(access, body, new HlslUnusedValue(constants, program)))
        {
            rejecting |= HlslCompilerSet.Dxc;
        }

        // DXC は、定数バッファから読み取る命令を作るときに、変数の値も調べる。
        if (checksValues
            && constant.Value.Form == HlslConstantForm.Propagated
            && !IsDead(access, constants, HlslConstantForm.Propagated)
            && ReadsOutsideBuffer())
        {
            rejecting |= HlslCompilerSet.Dxc;
        }

        // 範囲外の要素の値は不定になる。DXC は、不定の値を使用する演算を誤りにする。
        if (checksValues
            && rejecting == HlslCompilerSet.None
            && constant.Value.IsInteger
            && !IsDead(access, constants, HlslConstantForm.Propagated)
            && (AccessesMemory() || ReadsUndefined()))
        {
            rejecting |= HlslCompilerSet.Dxc;
        }

        if (compilers.HasFlag(HlslCompilerSet.Fxc)
            && fxc.IsCompiled(program, access)
            && !IsDead(access, constants, HlslConstantForm.Propagated))
        {
            rejecting |= HlslCompilerSet.Fxc;
        }

        return rejecting == HlslCompilerSet.None
            ? []
            : [new Violation(
                Describe(access.Target),
                length,
                index,
                rejecting,
                target.IsArray && isDxc2016)];

        bool ReadsOutsideBuffer()
            => (target.IsArray
                    ? layout.IsOutsideBuffer(Whole(access), constants)
                    : types.Describe(target) is { Kind: ShaderNumericKind.Vector } && IsConstantBufferValue(outputs.BinderOf(program), access.Target))
               && outputs.IsOutput(program, access);

        // 構造体の配列では、要素のどのフィールドを読み取るかで、範囲外かどうかが決まる。
        static ExpressionSyntax Whole(ExpressionSyntax part)
        {
            while (part.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax && (part.Parent as ElementAccessExpressionSyntax)?.Index != part && (part.Parent.Parent as InvocationExpressionSyntax)?.Target != part.Parent)
            {
                part = (ExpressionSyntax)part.Parent;
            }

            return part;
        }

        // 値が決まらない添字で書き込む配列は、最適化の後もメモリに残る。DXC は、範囲外のメモリの読み書きを誤りにする。
        bool AccessesMemory()
            => access.Target is IdentifierExpressionSyntax array && target.IsArray
               && outputs.BinderOf(program).ResolveName(array).Kind == DeclaredNameKind.Local
               && HlslConstantEvaluator.FunctionOf(access)?.Body is { } body
               && HlslWrite.Enumerate(body, scope).Any(w => w.Target is ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax written } element && written.Name == array.Name
                    && constants.Evaluate(element.Index) is null && !IsCounter(element.Index) && !IsDead(element, constants, HlslConstantForm.Propagated))
               && (HlslWrite.Enumerate(body, scope).Any(w => w.Target == access)
                    ? body.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Any(e => e.Target is IdentifierExpressionSyntax read && read.Name == array.Name && !HlslWrite.Enumerate(body, scope).Any(w => w.Target == e) && !new HlslUnusedValue(constants, program).IsUnused(e, body))
                    : !new HlslUnusedValue(constants, program).IsUnused(access, body));

        // ループを展開すると値が決まる可能性がある添字か。
        static bool IsCounter(ExpressionSyntax index)
            => index.Ancestors().OfType<ForStatementSyntax>().Select(CounterOf).OfType<VariableDeclaratorSyntax>()
                .Any(c => index.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == c.Name));

        bool ReadsUndefined(bool alsoDefined = false)
            => (target.IsArray || types.Describe(target) is not { Kind: ShaderNumericKind.Matrix })
               && IsOutsideWhole(constants, types, access)
               && !(HlslWrite.RootOf(access.Target) is { } variable && target.IsArray && outputs.BinderOf(program).ResolveName(variable) is { Kind: DeclaredNameKind.Global } global
                    && !(global.Candidates is [{ Declarator.Parent: VariableDeclarationSyntax shared }] && shared.HasModifier("static") && shared.HasModifier("const")))
               && !(HlslWrite.RootOf(access.Target) is { } root && IsConstantBufferValue(outputs.BinderOf(program), root))
               && UninitializedOperandAnalyzer.IsUndefinedOperand(access, scope, alsoDefined);
    }

    /// <summary>リソースの、局所変数か仮引数の配列か。</summary>
    private static bool IsLocalResourceArray(ExpressionTypeBinder binder, ExpressionSyntax target)
        => target is IdentifierExpressionSyntax identifier
           && binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ } candidate] }
           && ResourceElementTypeAnalyzer.IsResource(candidate.Type.TypeName);

    /// <summary>リソースに書き込むか、リソースから読み取った値を使用しているか。</summary>
    private static bool IsKept(ElementAccessExpressionSyntax access, BlockStatementSyntax body, HlslUnusedValue unused)
        => access.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } method
            ? call.Parent is ExpressionStatementSyntax ? method.Name is not ("Load" or "Sample" or "SampleLevel" or "SampleGrad" or "SampleBias" or "Gather") : !unused.IsUnused(call, body)
            : !unused.IsUnused(access, body);

    /// <summary>リソースの、局所変数か仮引数か、関数の外の <c>static</c> の配列か。</summary>
    private static bool IsOwnResourceArray(ExpressionTypeBinder binder, ExpressionSyntax target)
        => IsLocalResourceArray(binder, target)
           || (target is IdentifierExpressionSyntax identifier && binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator.Parent: VariableDeclarationSyntax shared } candidate] }
               && shared.HasModifier("static") && ResourceElementTypeAnalyzer.IsResource(candidate.Type.TypeName));

    /// <summary>DXC が展開するループで、リソースの配列の範囲を超える添字の値。</summary>
    /// <remarks>
    /// <c>[unroll]</c> を付けたループでは、<c>if</c> で範囲を確認していても誤りになる。
    /// 付けていないループは、繰り返しが 3 回以下の場合に展開され、実行される添字だけが誤りになる。
    /// </remarks>
    private static long? FindInUnrolledLoop(AnalyzedProgram program, HlslConstantEvaluator constants, ElementAccessExpressionSyntax access, int length, bool isDxc2016)
    {
        ForStatementSyntax? loop = access.Ancestors().TakeWhile(a => a is not FunctionDeclarationSyntax).OfType<ForStatementSyntax>()
            .FirstOrDefault(l => l.Body.Span.Start <= access.Span.Start && CounterOf(l) is { } own && access.Index.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == own.Name));

        if (loop is null || CounterOf(loop) is not { } counter || ValuesOf(loop, constants) is not { } values
            || HlslConstantEvaluator.FunctionOf(access)?.Body is not { } body || new HlslUnusedValue(constants, program).IsUnused(access, body))
        {
            return null;
        }

        bool isUnrolled = loop.Attributes.Any(a => a.Is("unroll"));

        // HLSL 2016 では、範囲を超える添字がある場合に、[unroll] を無視してコンパイルする。
        if (isUnrolled && isDxc2016)
        {
            return null;
        }

        if (!isUnrolled && (values.Count > 3 || HasJump(loop.Body) || !loop.Attributes.IsEmpty))
        {
            return null;
        }

        try
        {
            foreach (double value in values)
            {
                constants.Assumed[counter] = value;

                if (constants.Evaluate(access.Index) is { IsInteger: true } index && (index.Value < 0 || index.Value >= length)
                    && (isUnrolled || !IsDead(access, constants, HlslConstantForm.Propagated)))
                {
                    return (long)index.Value;
                }
            }

            return null;
        }
        finally
        {
            constants.Assumed.Remove(counter);
        }
    }

    /// <summary>DXC が展開するループの中で、範囲を超えて読み取る添字の値。</summary>
    /// <remarks>DXC は、ループを展開した後に残った、範囲外の値を使用する演算を誤りにする。その判定を <c>isRejected</c> で、定数バッファの外を読み取るかの判定を <c>readsOutsideBuffer</c> で受け取る。展開しないループの添字は調べない。</remarks>
    private static long? FindUndefinedInUnrolledLoop(ExpressionTypeBinder binder, HlslConstantEvaluator constants, HlslAggregateTypes types, ElementAccessExpressionSyntax access, int length, Func<bool> readsOutsideBuffer, Func<bool, bool> isRejected)
    {
        List<(ForStatementSyntax Loop, VariableDeclaratorSyntax Counter, List<double> Values)> loops = [];

        foreach (ForStatementSyntax loop in access.Ancestors().TakeWhile(a => a is not FunctionDeclarationSyntax).OfType<ForStatementSyntax>())
        {
            if (loop.Body.Span.Start <= access.Span.Start && CounterOf(loop) is { } counter && ValuesOf(loop, constants) is { Count: > 0 } values && IsUnrolledByDxc(loop, values.Count, types, constants))
            {
                loops.Insert(0, (loop, counter, values));
            }
        }

        if (loops.Count == 0 || loops.Aggregate(1L, (total, l) => Math.Min(total * l.Values.Count, MaxIterations + 1L)) > MaxIterations)
        {
            return null;
        }

        long? outside = null;
        long? outsideBuffer = null;
        bool alsoDefined = false;
        Search(0);

        return outsideBuffer ?? (outside is { } found && isRejected(alsoDefined) ? found : null);

        // 初期化子の定数のほかに、値を代入していない配列の要素か。
        bool IsConstantElement(ElementAccessExpressionSyntax element)
            => element.Target is IdentifierExpressionSyntax array && binder.ResolveName(array) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: { } initializer } declarator }] }
               && initializer.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().All(i => constants.Evaluate(i) is not null)
               && !constants.IsWritten(declarator, HlslConstantEvaluator.FunctionOf(access)!.Body!);

        // 実行されるすべての回で、添字の値を求める。
        void Search(int depth)
        {
            if (depth == loops.Count)
            {
                if (constants.Evaluate(access.Index) is { IsInteger: true } index && !IsDead(access, constants, HlslConstantForm.Propagated, isFxc: false))
                {
                    bool isInside = (index.Value >= 0 && index.Value < length) || !IsOutsideWhole(constants, types, access);
                    alsoDefined |= isInside && constants.Evaluate(access) is null && !IsConstantElement(access);
                    outside ??= isInside ? null : (long)index.Value;
                    outsideBuffer ??= (index.Value < 0 || index.Value >= length) && readsOutsideBuffer() ? (long)index.Value : null;
                }

                return;
            }

            (ForStatementSyntax loop, VariableDeclaratorSyntax counter, List<double> values) = loops[depth];
            ShaderSyntaxNode[] jumps = [.. loop.Body.DescendantNodesAndSelf().OfType<StatementSyntax>().Where(s => s is ReturnStatementSyntax || (s is JumpStatementSyntax { Keyword.Text: "break" }
                && s.Ancestors().First(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax) == loop))];

            try
            {
                foreach (double value in values)
                {
                    constants.Assumed[counter] = value;

                    Search(depth + 1);

                    if (jumps.Any(j => IsExecuted(j, loop)))
                    {
                        return;
                    }
                }
            }
            finally
            {
                constants.Assumed.Remove(counter);
            }
        }

        // 条件の値が決まる if だけをたどって、必ず実行される文か。
        bool IsExecuted(ShaderSyntaxNode jump, ForStatementSyntax loop)
            => !IsDead(jump, constants, HlslConstantForm.Propagated, isFxc: false)
               && jump.Ancestors().TakeWhile(a => a != loop).All(a => a is BlockStatementSyntax || (a is IfStatementSyntax branch && constants.Evaluate(branch.Condition) is not null));
    }

    /// <summary>多次元の配列の、すべての要素の範囲外か。DXC は、多次元の配列を 1 次元の配列として扱う。</summary>
    internal static bool IsOutsideWhole(HlslConstantEvaluator constants, HlslAggregateTypes types, ElementAccessExpressionSyntax access)
    {
        double position = 0;
        double size = 1;

        for (ExpressionSyntax target = access; target is ElementAccessExpressionSyntax element && (target == access || types.TypeOf(element.Target) is { IsArray: true }); target = element.Target)
        {
            if (types.TypeOf(element.Target) is not { } type || LengthOf(types, type) is not { } length || constants.Evaluate(element.Index) is not { IsInteger: true } index)
            {
                return element == access;
            }

            position += index.Value * size;
            size *= length;
        }

        return position < 0 || position >= size;
    }

    /// <summary>DXC がループをすべて展開するか。</summary>
    /// <remarks>
    /// <c>[unroll]</c> を付けていないループは、展開後の命令の数が上限以下の場合に展開される。
    /// 命令の数は演算の成分の数から多めに見積もり、展開することが確実なループだけを対象にする。
    /// </remarks>
    private static bool IsUnrolledByDxc(ForStatementSyntax loop, int count, HlslAggregateTypes types, HlslConstantEvaluator constants)
    {
        const int MaxInstructions = 150;
        const int UnknownCost = 40;

        if (loop.Attributes.FirstOrDefault(a => a.Is("unroll")) is { } unroll)
        {
            return unroll.ArgumentTokens.IsDefaultOrEmpty || (HlslTokenExpression.Create(unroll.ArgumentTokens, unroll, _ => false) is { } limit && constants.Evaluate(limit)?.Value >= count);
        }

        return loop.Attributes.IsEmpty && count * (3 + loop.Body.DescendantNodesAndSelf().Sum(Cost)) <= MaxInstructions;

        int Cost(SyntaxNode node) => node switch
        {
            ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax => MaxInstructions,
            InvocationExpressionSyntax { TargetName: "sin" or "cos" or "tan" or "sqrt" or "exp" or "exp2" or "log" or "log2" or "abs" or "min" or "max" or "saturate" or "frac" or "floor" or "ceil" } simple => Components(simple),
            InvocationExpressionSyntax => UnknownCost,
            BinaryExpressionSyntax or AssignmentExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or ElementAccessExpressionSyntax or ConditionalExpressionSyntax => Components((ExpressionSyntax)node),
            StatementSyntax and not (BlockStatementSyntax or ExpressionStatementSyntax) => 2,
            _ => 0,
        };

        int Components(ExpressionSyntax expression)
            => types.TypeOf(expression) is { } type && types.Describe(type) is { } shape ? Math.Max(1, shape.Columns * Math.Max(1, shape.Rows)) : UnknownCost;
    }

    /// <summary>構造体を含まない、定数バッファの変数か。</summary>
    private static bool IsConstantBufferValue(ExpressionTypeBinder binder, ExpressionSyntax target)
        => target is IdentifierExpressionSyntax identifier
           && binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax or ConstantBufferDeclarationSyntax } declaration } }] }
           && !declaration.HasModifier("static")
           && !declaration.HasModifier("groupshared")
           && binder.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out _);

    /// <summary>1 つの添字で選択できる要素の数。</summary>
    internal static int? LengthOf(HlslAggregateTypes types, HlslValueType type)
        => type.IsArray
            ? type.Dimensions[0]
            : types.Describe(type) switch
            {
                { Kind: ShaderNumericKind.Vector } vector => vector.Columns,
                { Kind: ShaderNumericKind.Matrix } matrix => matrix.Rows,
                _ => null,
            };

    /// <summary>添字を付ける式の綴り。</summary>
    private static string Describe(ExpressionSyntax target) => string.Concat(target.DescendantTokens().Select(t => t.Text));

    /// <summary>DXC が添字の値を調べる、要素の値を直接読み書きする場所か。</summary>
    /// <remarks>
    /// 要素のメンバー・添字・メソッドの対象、型変換・コンストラクタ・初期化子の値、別の添字の値では調べない。
    /// 行列の行の添字は、続けて列の添字を付けた式でも調べる。
    /// </remarks>
    private static bool IsDirectUse(HlslAggregateTypes types, ExpressionSyntax access, bool isMatrix)
    {
        SyntaxNode use = access;

        while (use.Parent is ParenthesizedExpressionSyntax
               || (use.Parent is ConditionalExpressionSyntax conditional && conditional.Condition != use))
        {
            use = use.Parent;
        }

        if (isMatrix && use.Parent is ElementAccessExpressionSyntax column && column.Target == use)
        {
            return IsDirectUse(types, column, isMatrix: false);
        }

        return use.Parent switch
        {
            MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or CastExpressionSyntax or InitializerListExpressionSyntax => false,
            InvocationExpressionSyntax { TargetName: { } name } => name != "sizeof" && types.Describe(new HlslValueType(name, [])) is null,
            _ => true,
        };
    }

    /// <summary>定数の条件か、必ず抜ける文によって、実行されない場所か。</summary>
    /// <param name="node">対象のノード。</param>
    /// <param name="constants">条件の値を求める仕組み。</param>
    /// <param name="form">条件を定数とみなす範囲。</param>
    /// <param name="isFxc">FXC として判定するか。省略した場合は、<paramref name="form"/> が <see cref="HlslConstantForm.Propagated"/> の場合に FXC とする。</param>
    internal static bool IsDead(ShaderSyntaxNode node, HlslConstantEvaluator constants, HlslConstantForm form, bool? isFxc = null)
    {
        bool evaluatesAllOperands = isFxc ?? (form == HlslConstantForm.Propagated);

        for (ShaderSyntaxNode child = node; child.Parent is ShaderSyntaxNode parent && child is not FunctionDeclarationSyntax; child = parent)
        {
            switch (parent)
            {
                case IfStatementSyntax branch when child != branch.Condition:
                    if (Truth(branch.Condition) is { } taken && taken != (child == branch.ThenStatement))
                    {
                        return true;
                    }

                    break;

                case WhileStatementSyntax loop when child != loop.Condition && Truth(loop.Condition) == false:
                case ForStatementSyntax { Condition: { } condition } counted when child == counted.Body
                    && (Truth(condition) == false || (evaluatesAllOperands && ValuesOf(counted, constants) is { Count: 0 })):
                    return true;

                // どの case を実行するかは調べない。
                case SwitchStatementSyntax selection when child != selection.Expression && Value(selection.Expression) is not null:
                    return true;

                // FXC は、選択されない側の式も調べる。
                case ConditionalExpressionSyntax conditional when !evaluatesAllOperands && child != conditional.Condition
                    && Truth(conditional.Condition) is { } chosen && chosen != (child == conditional.WhenTrue):
                case BinaryExpressionSyntax { OperatorToken.Text: "&&" } both when !evaluatesAllOperands && child == both.Right && Truth(both.Left) == false:
                case BinaryExpressionSyntax { OperatorToken.Text: "||" } either when !evaluatesAllOperands && child == either.Right && Truth(either.Left) == true:
                    return true;

                case BlockStatementSyntax block when Exits(block.Statements, child):
                case SwitchStatementSyntax cases when Exits(cases.Statements, child):
                    return true;

                default:
                    break;
            }
        }

        return false;

        bool Exits(ImmutableArray<StatementSyntax> statements, ShaderSyntaxNode before)
        {
            bool exited = false;

            foreach (StatementSyntax statement in statements)
            {
                if (statement == before)
                {
                    return exited;
                }

                exited = statement is not SwitchLabelStatementSyntax && (exited || AlwaysExits(statement));
            }

            return false;
        }

        bool AlwaysExits(StatementSyntax statement) => statement switch
        {
            ReturnStatementSyntax => true,
            JumpStatementSyntax jump => jump.Keyword.Text is "break" or "continue",
            BlockStatementSyntax block => block.Statements.Any(AlwaysExits),
            IfStatementSyntax branch => Truth(branch.Condition) switch
            {
                true => AlwaysExits(branch.ThenStatement),
                false => branch.ElseStatement is { } only && AlwaysExits(only),
                null => AlwaysExits(branch.ThenStatement) && branch.ElseStatement is { } other && AlwaysExits(other),
            },
            _ => false,
        };

        HlslConstant? Value(ExpressionSyntax expression) => constants.Evaluate(expression) is { } value && value.Form <= form ? value : null;

        bool? Truth(ExpressionSyntax condition)
        {
            switch (condition)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return Truth(parenthesized.Expression);

                case BinaryExpressionSyntax { OperatorToken.Text: "&&" } both when Truth(both.Left) == false || Truth(both.Right) == false:
                    return false;

                case BinaryExpressionSyntax { OperatorToken.Text: "||" } either when Truth(either.Left) == true || Truth(either.Right) == true:
                    return true;

                default:
                    return Value(condition) is { } value ? value.Value != 0 : null;
            }
        }
    }

    /// <summary>必ず実行される、回数の決まったループの中の添字について、範囲を超える最初の値を求める (FXC)。</summary>
    private static long? FindInLoop(HlslConstantEvaluator constants, ElementAccessExpressionSyntax access, int length)
    {
        List<(VariableDeclaratorSyntax Counter, List<double> Values)> loops = [];

        for (ShaderSyntaxNode child = access; child.Parent is ShaderSyntaxNode parent && child is not FunctionDeclarationSyntax; child = parent)
        {
            if (parent is ForStatementSyntax loop && child == loop.Body)
            {
                if (HasJump(loop.Body) || ValuesOf(loop, constants) is not { Count: > 0 } values || CounterOf(loop) is not { } counter)
                {
                    break;
                }

                loops.Add((counter, values));
            }
            else if (parent is IfStatementSyntax or SwitchStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or ForStatementSyntax)
            {
                break;
            }
        }

        List<(VariableDeclaratorSyntax Counter, List<double> Values)> enclosing = [.. loops];

        // 添字に直接書いた変数のループがあれば、それだけを組み合わせる。
        if (loops.RemoveAll(l => !Uses(l.Counter)) is var removed && loops.Count == 0 && removed > 0)
        {
            loops.AddRange(enclosing);
        }

        if (loops.Count == 0 || loops.Aggregate(1L, (total, l) => Math.Min(total * l.Values.Count, MaxIterations + 1L)) > MaxIterations)
        {
            return null;
        }

        bool unknown = false;
        return Search(0);

        bool Uses(VariableDeclaratorSyntax counter)
            => access.Index.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == counter.Name);

        long? Search(int depth)
        {
            if (depth == loops.Count)
            {
                if (constants.Evaluate(access.Index) is not { } value)
                {
                    unknown = true;
                    return null;
                }

                long index = (long)Math.Truncate(value.Value);
                return index < 0 || index >= length ? index : null;
            }

            try
            {
                foreach (double value in loops[depth].Values)
                {
                    constants.Assumed[loops[depth].Counter] = value;

                    if (Search(depth + 1) is { } found)
                    {
                        return found;
                    }

                    if (unknown)
                    {
                        return null;
                    }
                }

                return null;
            }
            finally
            {
                constants.Assumed.Remove(loops[depth].Counter);
            }
        }
    }

    internal static bool HasJump(StatementSyntax body)
        => body.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or JumpStatementSyntax);

    internal static VariableDeclaratorSyntax? CounterOf(ForStatementSyntax loop)
        => loop.Initializer is VariableDeclarationSyntax declaration && declaration.Variables.ToArray() is [{ IsArray: false } only] ? only : null;

    /// <summary><c>for (int i = 0; i &lt; 4; i++)</c> の形のループで、変数がとる値を順に求める。</summary>
    /// <param name="loop">ループ。</param>
    /// <param name="constants">式の値を求める仕組み。</param>
    /// <param name="stopAt">求める値の数の上限。省略した場合は、上限を超えるループの値を返さない。</param>
    /// <returns>値。形が異なる場合と、値が決まらないか多すぎる場合は <see langword="null"/>。</returns>
    internal static List<double>? ValuesOf(ForStatementSyntax loop, HlslConstantEvaluator constants, int stopAt = int.MaxValue)
    {
        if (CounterOf(loop) is not { Initializer: { } initializer } counter
            || constants.Evaluate(initializer) is not { IsInteger: true } first
            || loop.Condition is not { } condition
            || StepOf(loop, counter.Name, constants) is not { } step
            || step == 0
            || constants.IsWritten(counter, loop.Body))
        {
            return null;
        }

        List<double> values = [];

        try
        {
            for (double value = first.Value; values.Count <= MaxIterations; value += step)
            {
                constants.Assumed[counter] = value;

                if (constants.Evaluate(condition) is not { } goes)
                {
                    return null;
                }

                if (goes.Value == 0)
                {
                    return values;
                }

                values.Add(value);

                // 0 から減らした uint の変数は、最大の値になる。
                if (value + step < 0 && ((VariableDeclarationSyntax)loop.Initializer!).Type.Name is "uint" or "uint32_t" or "dword")
                {
                    value += 4294967296;
                }

                if (values.Count >= stopAt)
                {
                    return values;
                }
            }

            return null;
        }
        finally
        {
            constants.Assumed.Remove(counter);
        }
    }

    /// <summary>ループの 1 回ごとに、変数に加える値。</summary>
    private static double? StepOf(ForStatementSyntax loop, string counter, HlslConstantEvaluator constants)
        => loop.Incrementors.Select(i => i.Node).OfType<ExpressionSyntax>().ToArray() is not [{ } only] ? null : only switch
        {
            PrefixUnaryExpressionSyntax { Operand: IdentifierExpressionSyntax operand } unary when operand.Name == counter => Unit(unary.OperatorToken.Text),
            PostfixUnaryExpressionSyntax { Operand: IdentifierExpressionSyntax operand } postfix when operand.Name == counter => Unit(postfix.OperatorToken.Text),
            AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax target, OperatorToken.Text: "+=" } add when target.Name == counter
                => constants.Evaluate(add.Right) is { IsInteger: true } value ? value.Value : null,
            AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax target, OperatorToken.Text: "-=" } subtract when target.Name == counter
                => constants.Evaluate(subtract.Right) is { IsInteger: true } value ? -value.Value : null,
            _ => null,
        };

    private static double? Unit(string symbol) => symbol switch
    {
        "++" => 1,
        "--" => -1,
        _ => null,
    };
}
