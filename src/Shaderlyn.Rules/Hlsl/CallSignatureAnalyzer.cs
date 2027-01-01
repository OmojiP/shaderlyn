using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>関数呼び出しを、その構成で有効な宣言のシグネチャと照合する (CF0401 / CF0402 / CF0403 / CF0405 / HL0345 / HL0511)。</summary>
/// <remarks>
/// 検査で宣言候補の絞り込みを共有する。
/// 別の構成の宣言を候補にすると型や個数の不一致を見逃す。
/// 今の構成に宣言候補がない場合は CF0311 が報告する。
/// </remarks>
internal sealed class CallSignatureAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    /// <inheritdoc/>
    protected override bool AnalyzesGodot => true;



    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    protected override bool AnalyzesWgsl => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        HlslRuleDescriptors.ArgumentNotConvertible,
        HlslRuleDescriptors.ArgumentCountMismatch,
        HlslRuleDescriptors.ArgumentNotAssignable,
        HlslRuleDescriptors.ArrayArgumentMismatch,
        HlslRuleDescriptors.TemplateArgumentConflict,
        HlslRuleDescriptors.AmbiguousCall,
    ];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ConditionMap condition = compilation.GetConditionMap();

        // 配列は式で作れないので、渡せるのは配列として宣言された名前だけである。
        // 名前はその位置で指している宣言から引く (ExpressionTypeBinder.ResolveName)。
        bool declaresArrays = compilation.TypeSystem is HlslTypeSystem || DeclaresArrays(compilation);

        // 同じコードが Pass ごと・構成ごとに解析されるため、同じ位置を重ねて報告しない。
        // 既定の木の報告 (構成の条件が付くもの) は、木をまたいで条件の和をとって 1 件にする。
        ReportedLocations reported = new(compilation);
        AmbiguousCallFinder ambiguous = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            // Slang の、値の並びを広げる実引数 (f(expand each x)) と、読み飛ばしたラムダ式は、引数の数と型を決められない。
            if (node is InvocationExpressionSyntax invocation && !invocation.ArgumentExpressions.Any(IsUncountedArgument) && !ExpandsPack(invocation))
            {
                AnalyzeCall(
                    context,
                    compilation,
                    condition,
                    compilation.GetExpressionTypeBinder(program),
                    invocation,
                    declaresArrays,

                    // その木が表す構成 (解析した構成と、ほかの木の構成を除いたもの)。実引数の型はその構成のものである。
                    // 解析した構成だけにすると、既定の木の実引数の型をほかの値の構成にも当てはめ、
                    // その構成の多重定義と食い違うと報告していた (Unreal の TSRUpdateHistory.usf の DIM_ALPHA_CHANNEL)。
                    compilation.GetTreeConfiguration(program),
                    ambiguous,
                    reported);
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>可変個の仮引数 (HLSL 202x の <c>Ts... values</c>) を実引数に展開するか。引数の数は、テンプレートの使用ごとに決まる。</summary>
    private static bool ExpandsPack(InvocationExpressionSyntax invocation)
        => invocation.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function
           && function.ParameterList.Any(p => p.IsPack)
           && invocation.ArgumentExpressions.SelectMany(a => a.DescendantNodesAndSelf()).OfType<IdentifierExpressionSyntax>().Any(i => function.ParameterList.Any(p => p.IsPack && p.Name == i.Name));

    /// <summary>呼び出し 1 か所を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="invocation">検査する呼び出し。</param>
    /// <param name="declaresArrays">このシェーダーが長さの書かれた配列を 1 つでも宣言しているか。</param>
    /// <param name="analyzed">この木が表す構成の条件 (<see cref="ShaderCompilation.GetTreeConfiguration"/>)。</param>
    /// <param name="ambiguous">あいまいな呼び出しを探す仕組み。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void AnalyzeCall(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ConditionMap condition,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        bool declaresArrays,
        SymbolCondition analyzed,
        AmbiguousCallFinder ambiguous,
        ReportedLocations reported)
    {
        if (!compilation.IsReportable(invocation))
        {
            return;
        }

        if (HlslMemberCall.Find(compilation, binder.Program, invocation) is { } member)
        {
            AnalyzeMemberCall(context, compilation, binder, invocation, member, declaresArrays, reported);
        }

        // 構造体のメソッド (s.Get()、HLSL 2021)。
        if (invocation.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access)
        {
            AnalyzeMethodCall(context, compilation, condition, binder, invocation, access, reported);
            AnalyzeMethodAmbiguity(
                compilation, condition, binder, invocation, binder.GetEvaluatorFor(invocation).Evaluate(access.Target), access.Name, declaresArrays, ambiguous, reported);
            return;
        }

        if (invocation.TargetName is not { } name)
        {
            return;
        }

        // this. を省いた囲む構造体のメソッドや、関数の中の変数 (関数オブジェクト) の呼び出し。
        // 大域の同じ名前の関数とは照らさない (HLSL 2021)。
        if (binder.CallsNonGlobalFunction(invocation, name))
        {
            AnalyzeMethodAmbiguity(
                compilation, condition, binder, invocation, ExpressionTypeBinder.EnclosingStructOf(invocation), name, declaresArrays, ambiguous, reported);
            return;
        }

        // template の関数と同じ名前なら、型引数の推論を含めて別に見る (HLSL 2021)。
        if (binder.TryGetTemplateFunctions(name, out ImmutableArray<TemplateFunctionCandidate> templates))
        {
            AnalyzeTemplateCall(context, compilation, condition, binder, invocation, name, templates, reported);
            return;
        }

        if (compilation.GetFunctionDeclarations(name, binder.Program) is not { IsEmpty: false } all)
        {
            AnalyzeIntrinsicCall(context, compilation, invocation, name, reported);
            return;
        }

        // 取り込みを解決できていなければ、見えていない多重定義があるかもしれない (template の関数の呼び出しと同じ)。
        // Unreal Engine の LumenCardComputeShader.usf は、生成される VertexFactory.ush を通して取り込む多重定義
        // GetInstanceSceneData(inout FVisibleCluster, bool) を呼んでおり、見えている多重定義と照らして誤りと言っていた。
        if (compilation.MayLackOverloadsOf(name, invocation))
        {
            return;
        }

        // バリアントの木では、条件が付いていないことは「どの構成でも」を意味しない。
        SymbolCondition call = condition.GetCondition(invocation).And(analyzed);

        if (call.IsUnknown)
        {
            return;
        }

        // その構成に存在する宣言だけを候補にする。
        List<FunctionDeclarationSyntax> candidates =
            [.. all.Where(c => CallCompatibility.IsPresentWith(condition, c, call))];

        if (candidates.Count == 0)
        {
            // その構成には定義そのものが無い。CF0311 の担当である。
            return;
        }

        ImmutableArray<ExpressionSyntax> arguments = invocation.ArgumentArray;

        List<FunctionDeclarationSyntax> fitting =
            [.. candidates.Where(c => AcceptsArgumentCount(binder, c, arguments.Length))];

        // 組み込み関数と同じ名前で多重定義していれば、組み込み関数の側が受け付けることもある。
        bool intrinsicAccepts = compilation.TypeSystem.TryGetIntrinsicArity(name, out IntrinsicArity intrinsic)
                                && intrinsic.Accepts(arguments.Length);

        // 構成ごとに覆えているかを見るのは既定の木だけにする。出現条件は既定の木を基準にしたもので、
        // バリアントの木 (キーワードをまとめて有効にした木を含む) の中では合わないことがある。
        // バリアントの木は、それ自身を 1 つの構成として、合う宣言が 1 つでもあれば通す。
        if (!binder.Program.EnabledSymbols.IsDefaultOrEmpty)
        {
            AnalyzeCallInVariant(compilation, binder, invocation, name, candidates, arguments, intrinsicAccepts, declaresArrays, ambiguous, reported);
            return;
        }

        // 個数の合う宣言が、呼び出しのあるすべての構成に存在するか。
        // 存在しうる宣言のどれか 1 つが合えば通すと、構成 _B でだけ 2 個受け付ける関数に
        // 2 個渡す呼び出しを、!_B でも通してしまう。
        // 宣言が 1 つも無い構成は CF0311 の担当である。宣言のある構成だけで比べる。
        if (!intrinsicAccepts
            && PresentCondition(condition, candidates) is { } anyPresent
            && FindUncovered(compilation, binder.Program, condition, call.And(anyPresent), fitting) is { } arityMissing)
        {
            // 合わない構成は、木ごとにその一部しか見えない。木をまたいで和をとる。照らした宣言が違えば別の報告にする。
            string accepted = DescribeAccepted([.. candidates.Where(c => CallCompatibility.IsPresentWith(condition, c, arityMissing))], HonorsDefaults(binder));
            int actual = arguments.Length;

            if (invocation.GetLocation() is { } arityLocation)
            {
                reported.AddConditional(
                    binder.Program,
                    invocation,
                    arityMissing,
                    HlslRuleDescriptors.ArgumentCountMismatch,
                    arityLocation,
                    accepted,
                    missing => [name, actual, accepted, DescribeCondition(missing)]);
            }

            return;
        }

        // 組み込み関数の側が個数を受け付けるなら、型の合う組み込み関数が選ばれうる (利用者の abs(Struct) と組み込みの abs(-1))。型は照らさない。
        if (fitting.Count == 0 || intrinsicAccepts)
        {
            return;
        }

        // 実引数の型は候補ごとに変わらない。先に 1 度だけ求める。
        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);
        string?[] argumentTypes = [.. arguments.Select(evaluator.Evaluate)];

        // 配列の長さが値を持つシンボルの値で決まる実引数・仮引数 (条件ごとの定数。[NUM_SAMPLES] など) があれば、値ごとに照らす。
        // 値ごとの木では、木ごとに長さが決まって照らしていた。値を分けずに照らすと、ほかの値の構成の検査が抜ける。
        if (binder.EnumerateValueAssumptions(call, ArrayLengthChoices(binder, fitting, arguments)) is { IsEmpty: false } valueAssumptions)
        {
            ImmutableArray<SymbolCondition> typeAssumptions = argumentTypes.Any(type => type is null)
                ? binder.EnumerateAssumptions(invocation, arguments, condition)
                : [];
            ImmutableArray<SymbolCondition> combined = typeAssumptions.IsEmpty
                ? valueAssumptions
                : [.. typeAssumptions.SelectMany(t => valueAssumptions.Select(v => t.And(v))).Where(a => a.IsUnknown || condition.IsPossible(a))];

            AnalyzeCallByAssumption(compilation, condition, binder, invocation, name, call, fitting, arguments, combined, declaresArrays, ambiguous, reported);
            return;
        }

        // 型の分からない実引数に、型が構成によって変わる名前 (条件ごとに違う型で宣言した変数やフィールド) があれば、仮定ごとに照らす。
        // どの実引数も型が分かれば、仮定を分けても同じ型になるので分けない (呼び出しは多いので、仮定を求める費用を省く)。
        if (argumentTypes.Any(type => type is null)
            && binder.EnumerateAssumptions(invocation, arguments, condition) is { IsEmpty: false } assumptions)
        {
            AnalyzeCallByAssumption(compilation, condition, binder, invocation, name, call, fitting, arguments, assumptions, declaresArrays, ambiguous, reported);
            return;
        }

        List<FunctionDeclarationSyntax> accepting = [];
        List<(FunctionDeclarationSyntax Declaration, Mismatch Mismatch)> rejecting = [];

        foreach (FunctionDeclarationSyntax declaration in fitting)
        {
            if (FindMismatch(compilation, declaration.ParameterArray, arguments, argumentTypes, binder, declaresArrays) is { } mismatch)
            {
                rejecting.Add((declaration, mismatch));
            }
            else
            {
                accepting.Add(declaration);
            }
        }

        ReportAmbiguity(compilation, condition, binder, invocation, name, call, ambiguous.Find(binder, invocation, accepting, arguments, argumentTypes, literalTargets: LiteralTargets(rejecting, arguments)), reported);

        // 受け付ける宣言が、呼び出しのあるすべての構成に存在するか。個数と同じ理由で、1 つあれば通すのでは足りない。
        // 個数の合う宣言がある構成だけで比べる。個数の合わない構成は上で報告している。
        if (PresentCondition(condition, fitting) is not { } fittingPresent
            || FindUncovered(compilation, binder.Program, condition, call.And(fittingPresent), accepting) is not { } typeMissing)
        {
            return;
        }

        // 報告するのは、受け付ける宣言が無い構成に存在する宣言の食い違いである。
        if (rejecting.FirstOrDefault(r => CallCompatibility.IsPresentWith(condition, r.Declaration, typeMissing))
                is not { Declaration: not null } rejected
            || arguments[rejected.Mismatch.Index].GetLocation() is not { } location)
        {
            return;
        }

        AddMismatch(reported, binder.Program, arguments[rejected.Mismatch.Index], typeMissing, location, name, rejected.Declaration, rejected.Mismatch);
    }

    /// <summary>リテラルを <c>out</c>・<c>inout</c> の仮引数に渡すことだけが理由で、受け付けない宣言。</summary>
    private static IEnumerable<FunctionDeclarationSyntax> LiteralTargets(List<(FunctionDeclarationSyntax Declaration, Mismatch Mismatch)> rejecting, ImmutableArray<ExpressionSyntax> arguments)
        => rejecting.Where(r => r.Mismatch.Kind == MismatchKind.NotAssignable && AmbiguousCallFinder.IsLiteral(arguments[r.Mismatch.Index])).Select(r => r.Declaration);

    /// <summary>実引数の型が構成によって変わる呼び出しを、仮定ごとに検査する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="invocation">検査する呼び出し。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="call">呼び出しの出現条件 (木の構成を掛けたもの)。</param>
    /// <param name="fitting">個数の合う宣言。</param>
    /// <param name="arguments">実引数。</param>
    /// <param name="assumptions">仮定 (<see cref="ExpressionTypeBinder.EnumerateAssumptions(ShaderSyntaxNode, ImmutableArray{ExpressionSyntax}, ConditionMap)"/>)。</param>
    /// <param name="declaresArrays">このシェーダーが長さの書かれた配列を 1 つでも宣言しているか。</param>
    /// <param name="ambiguous">あいまいな呼び出しを探す仕組み。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// 定義ごとに複製した宣言を一つの木で扱うため、仮定ごとに有効な宣言と実引数の型だけを照合する。
    /// 適合する宣言がない仮定の条件は論理和でまとめる。
    /// </remarks>
    private static void AnalyzeCallByAssumption(
        ShaderCompilation compilation,
        ConditionMap condition,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        SymbolCondition call,
        List<FunctionDeclarationSyntax> fitting,
        ImmutableArray<ExpressionSyntax> arguments,
        ImmutableArray<SymbolCondition> assumptions,
        bool declaresArrays,
        AmbiguousCallFinder ambiguous,
        ReportedLocations reported)
    {
        foreach (SymbolCondition assumption in assumptions)
        {
            SymbolCondition under = call.And(assumption);
            List<FunctionDeclarationSyntax> present = [.. fitting.Where(c => CallCompatibility.IsPresentWith(condition, c, under))];

            if (present.Count == 0)
            {
                continue;
            }

            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation, assumption, condition);
            string?[] argumentTypes = [.. arguments.Select(evaluator.Evaluate)];
            List<FunctionDeclarationSyntax> accepting = [];
            List<(FunctionDeclarationSyntax Declaration, Mismatch Mismatch)> rejecting = [];

            foreach (FunctionDeclarationSyntax declaration in present)
            {
                if (FindMismatch(compilation, declaration.ParameterArray, arguments, argumentTypes, binder, declaresArrays, (assumption, condition)) is { } mismatch)
                {
                    rejecting.Add((declaration, mismatch));
                }
                else
                {
                    accepting.Add(declaration);
                }
            }

            ReportAmbiguity(compilation, condition, binder, invocation, name, under, ambiguous.Find(binder, invocation, accepting, arguments, argumentTypes, literalTargets: LiteralTargets(rejecting, arguments)), reported);

            if (PresentCondition(condition, present) is not { } presentCondition
                || FindUncovered(compilation, binder.Program, condition, under.And(presentCondition), accepting) is not { } typeMissing
                || rejecting.FirstOrDefault(r => CallCompatibility.IsPresentWith(condition, r.Declaration, typeMissing)) is not { Declaration: not null } rejected
                || arguments[rejected.Mismatch.Index].GetLocation() is not { } location)
            {
                continue;
            }

            AddMismatch(reported, binder.Program, arguments[rejected.Mismatch.Index], typeMissing, location, name, rejected.Declaration, rejected.Mismatch);
        }
    }

    /// <summary>数えられない実引数 (Slang の expand / each を含む式と、読み飛ばしたラムダ式など)。</summary>
    /// <param name="argument">実引数。</param>
    /// <returns>数えられなければ <see langword="true"/>。</returns>
    private static bool IsUncountedArgument(ExpressionSyntax argument)
        => argument is IncompleteExpressionSyntax
           || argument.DescendantTokens().Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken && t.Text is "expand" or "each");

    /// <summary>宣言が、その数の実引数を受け付けるか。</summary>
    /// <param name="binder">式の型を取得する仕組み。言語を見る。</param>
    /// <param name="declaration">関数の宣言。</param>
    /// <param name="count">実引数の数。</param>
    /// <returns>受け付ければ <see langword="true"/>。</returns>
    /// <remarks>
    /// GLSL には仮引数の既定値が無い (書けば構文の誤り CF0001)。glslang は既定値を数えず、引数を省いた呼び出しを
    /// 「no matching overloaded function found」にするので、仮引数と同じ数だけを受け付ける。
    /// </remarks>
    private static bool AcceptsArgumentCount(ExpressionTypeBinder binder, FunctionDeclarationSyntax declaration, int count)
        => HonorsDefaults(binder)
            ? CallCompatibility.AcceptsArgumentCount(declaration.ParameterArray, count)
            : declaration.ParameterList.Count() == count;

    /// <summary>バリアントの木の呼び出しを、その木を 1 つの構成として検査する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="invocation">検査する呼び出し。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="candidates">その構成に存在しうる宣言。</param>
    /// <param name="arguments">実引数。</param>
    /// <param name="intrinsicAccepts">同じ名前の組み込み関数がその個数を受け付けるか。</param>
    /// <param name="declaresArrays">このシェーダーが長さの書かれた配列を 1 つでも宣言しているか。</param>
    /// <param name="ambiguous">あいまいな呼び出しを探す仕組み。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void AnalyzeCallInVariant(
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        List<FunctionDeclarationSyntax> candidates,
        ImmutableArray<ExpressionSyntax> arguments,
        bool intrinsicAccepts,
        bool declaresArrays,
        AmbiguousCallFinder ambiguous,
        ReportedLocations reported)
    {
        List<FunctionDeclarationSyntax> fitting =
            [.. candidates.Where(c => AcceptsArgumentCount(binder, c, arguments.Length))];

        // 報告は、木の構成を掛けて木をまたいで和をとる (値ごとの木は、それぞれ値 1 つ分の構成しか表さない)。
        if (fitting.Count == 0)
        {
            string accepted = DescribeAccepted(candidates, HonorsDefaults(binder));
            int actual = arguments.Length;

            if (!intrinsicAccepts && invocation.GetLocation() is { } arityLocation)
            {
                reported.AddConditional(
                    binder.Program,
                    invocation,
                    SymbolCondition.Always,
                    HlslRuleDescriptors.ArgumentCountMismatch,
                    arityLocation,
                    accepted,
                    missing => [name, actual, accepted, DescribeCondition(missing)]);
            }

            return;
        }

        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);
        string?[] argumentTypes = [.. arguments.Select(evaluator.Evaluate)];
        (FunctionDeclarationSyntax Declaration, Mismatch Mismatch)? first = null;
        List<FunctionDeclarationSyntax> accepting = [];

        foreach (FunctionDeclarationSyntax declaration in fitting)
        {
            if (FindMismatch(compilation, declaration.ParameterArray, arguments, argumentTypes, binder, declaresArrays) is { } mismatch)
            {
                first ??= (declaration, mismatch);
            }
            else
            {
                accepting.Add(declaration);
            }
        }

        if (accepting.Count > 0)
        {
            foreach (AmbiguousCall found in ambiguous.Find(binder, invocation, accepting, arguments, argumentTypes).Where(f => f.Better.Count == 0).Take(1))
            {
                AddAmbiguity(reported, binder.Program, invocation, name, found, SymbolCondition.Always);
            }

            return;
        }

        if (first is { } rejected && arguments[rejected.Mismatch.Index].GetLocation() is { } location)
        {
            AddMismatch(reported, binder.Program, arguments[rejected.Mismatch.Index], SymbolCondition.Always, location, name, rejected.Declaration, rejected.Mismatch);
        }
    }

    /// <summary>食い違いを、木をまたいで条件の和をとる報告に足す。照らした宣言と食い違いの種類が違えば別の報告にする。</summary>
    /// <param name="reported">報告を集める先。</param>
    /// <param name="program">実引数のある木。</param>
    /// <param name="argument">合わない実引数。</param>
    /// <param name="when">報告する構成。</param>
    /// <param name="location">報告位置。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="declaration">照らした宣言。</param>
    /// <param name="found">食い違いの中身。</param>
    private static void AddMismatch(
        ReportedLocations reported,
        AnalyzedProgram program,
        ExpressionSyntax argument,
        SymbolCondition when,
        Location location,
        string name,
        FunctionDeclarationSyntax declaration,
        Mismatch found)
    {
        (DiagnosticDescriptor descriptor, Func<SymbolCondition, object?[]> describe) = Describe(found, name);
        reported.AddConditional(
            program,
            argument,
            when,
            descriptor,
            location,
            $"{found.Kind}\u0001{found.ArgumentType}\u0001{found.ParameterType}\u0001{declaration.Span.Start}",
            describe);
    }

    /// <summary>同じ優先順位の宣言が一緒に存在し、より優先される宣言が存在しない構成があれば、あいまいな呼び出しとして報告する。</summary>
    private static void ReportAmbiguity(
        ShaderCompilation compilation,
        ConditionMap condition,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        SymbolCondition call,
        IEnumerable<AmbiguousCall> found,
        ReportedLocations reported)
    {
        foreach (AmbiguousCall ambiguity in found)
        {
            SymbolCondition both = call.And(condition.GetCondition(ambiguity.First)).And(condition.GetCondition(ambiguity.Second));

            if (!both.IsUnknown && FindUncovered(compilation, binder.Program, condition, both, ambiguity.Better) is { } when)
            {
                AddAmbiguity(reported, binder.Program, invocation, name, ambiguity, when);
                return;
            }
        }
    }

    private static void AddAmbiguity(
        ReportedLocations reported, AnalyzedProgram program, InvocationExpressionSyntax invocation, string name, AmbiguousCall found, SymbolCondition when)
    {
        if (invocation.GetLocation() is { } location)
        {
            string suffix = found.Compilers.Suffix(HlslCompilerSets.Of(program.Tree.Hlsl()));
            reported.AddConditional(
                program,
                invocation,
                when,
                HlslRuleDescriptors.AmbiguousCall,
                location,
                found.Description,
                condition => [name, found.Description, suffix + DescribeCondition(condition)]);
        }
    }

    /// <summary>呼び出しのある構成のうち、受け付ける宣言がどれも存在しない構成を求める。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">呼び出しのある木。その単位の制約でも、構成がありうるかを確認する。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="call">呼び出しの出現条件。</param>
    /// <param name="accepting">受け付ける宣言。</param>
    /// <returns>そういう構成があればその条件 (読める形に簡約したもの)。無いか、判断できなければ <see langword="null"/>。</returns>
    /// <remarks>条件の分からない宣言は、どの構成にもあるものとして扱う。分からないものを根拠に報告しない。</remarks>
    private static SymbolCondition? FindUncovered(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ConditionMap condition,
        SymbolCondition call,
        List<FunctionDeclarationSyntax> accepting)
    {
        if (PresentCondition(condition, accepting) is not { } covered)
        {
            return null;
        }

        SymbolCondition missing = call.And(covered.Negate());

        return !missing.IsUnknown && compilation.IsPossibleIn(program, missing)
            ? condition.Simplify(missing)
            : null;
    }

    /// <summary>宣言のどれかが存在する条件 (それぞれの条件の和) を求める。</summary>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="declarations">宣言。</param>
    /// <returns>条件。条件の分からない宣言があれば <see langword="null"/>。</returns>
    private static SymbolCondition? PresentCondition(ConditionMap condition, List<FunctionDeclarationSyntax> declarations)
    {
        SymbolCondition present = SymbolCondition.Never;

        foreach (FunctionDeclarationSyntax declaration in declarations)
        {
            SymbolCondition one = condition.GetCondition(declaration);

            if (one.IsUnknown)
            {
                return null;
            }

            present = present.Or(one);
        }

        return present;
    }

    /// <summary>組み込み関数の呼び出しの引数の個数を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="invocation">検査する呼び出し。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <para>
    /// 受け付ける個数は DirectXShaderCompiler の組み込み関数の表から作った (<see cref="HlslIntrinsicArity"/>)。
    /// 表に無い名前は見ない。
    /// </para>
    /// <para>
    /// 同じ名前の関数がどこかで宣言されていれば見ない。 ヘッダも含めて、取り込めなかったヘッダがあれば見ない。
    /// そこに同じ名前の関数やマクロがあるかもしれない。
    /// </para>
    /// </remarks>
    private static void AnalyzeIntrinsicCall(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        InvocationExpressionSyntax invocation,
        string name,
        ReportedLocations reported)
    {
        if (compilation.MayLackOverloadsOf(name, invocation)
            || !compilation.TypeSystem.TryGetIntrinsicArity(name, out IntrinsicArity arity)
            || !compilation.GetFunctionDeclarations(name).IsEmpty
            || compilation.IsFunctionLikeMacro(name)
            || compilation.TypeSystem.IsBuiltInTypeName(name))
        {
            return;
        }

        int actual = invocation.ArgumentExpressions.Count();

        if (arity.Accepts(actual)
            || invocation.GetLocation() is not { } location
            || !reported.Add(location))
        {
            return;
        }

        string accepted = string.Join(" / ", arity.Counts.Select(c => $"{c} 個"));

        if (arity.VariadicFrom >= 0)
        {
            accepted = $"{arity.VariadicFrom} 個以上";
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.ArgumentCountMismatch,
            location,
            name,
            actual,
            $"必要な引数は {accepted}です",
            string.Empty));
    }

    /// <summary>食い違いを報告するルールと、構成の条件からメッセージの引数を作る手続きを返す。</summary>
    /// <param name="found">食い違いの中身。</param>
    /// <param name="name">関数の名前。</param>
    /// <returns>ルールと手続き。</returns>
    private static (DiagnosticDescriptor Descriptor, Func<SymbolCondition, object?[]> Arguments) Describe(Mismatch found, string name)
        => found.Kind switch
        {
            MismatchKind.ArrayMismatch => (
                HlslRuleDescriptors.ArrayArgumentMismatch,
                _ => [name, found.Index + 1, found.ParameterType, found.ArgumentType]),
            MismatchKind.NotAssignable => (
                HlslRuleDescriptors.ArgumentNotAssignable,
                call => [name, found.Index + 1, found.ParameterType, DescribeCondition(call) + found.Suffix]),
            _ => (
                HlslRuleDescriptors.ArgumentNotConvertible,
                call => [name, found.Index + 1, found.ArgumentType, found.ParameterType, DescribeCondition(call) + found.Suffix]),
        };

    /// <summary>template の関数と同じ名前の関数の呼び出しを検査する (CF0402 / HL0345)。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="invocation">検査する呼び出し。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="candidates">同じ名前の関数すべて (template でないものを含む)。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <para>
    /// 候補は宣言の出現条件で絞らない。そのため、宣言にも呼び出しにも条件が付いていないときだけ報告する。
    /// 取り込みを解決できていなければ、ほかの多重定義があるかもしれないので報告しない。
    /// </para>
    /// <para>
    /// 型引数の食い違い (HL0345) は、同じ名前の関数が template の関数 1 つだけのときに見る。
    /// 候補が複数あれば、どれが選ばれるかは実引数の型の変換で決まり、その規則は扱わない。
    /// </para>
    /// </remarks>
    private static void AnalyzeTemplateCall(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ConditionMap condition,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        ImmutableArray<TemplateFunctionCandidate> candidates,
        ReportedLocations reported)
    {
        if (compilation.MayLackOverloadsOf(name, invocation)
            || !binder.Program.EnabledSymbols.IsDefaultOrEmpty
            || !condition.GetCondition(invocation).IsAlways
            || candidates.Any(c => !condition.GetCondition(c.Declaration).IsAlways))
        {
            return;
        }

        // 型引数を書いた呼び出しは、template の関数だけが候補になる。
        TemplateFunctionCandidate[] pool = invocation.HasTypeArguments ? [.. candidates.Where(c => c.IsTemplate)] : [.. candidates];
        ImmutableArray<ExpressionSyntax> arguments = invocation.ArgumentArray;

        if (pool.Length == 0 || invocation.GetLocation() is not { } location || reported.Contains(location))
        {
            return;
        }

        if (!pool.Any(c => CallCompatibility.AcceptsArgumentCount(c.Declaration.ParameterList, arguments.Length)))
        {
            ReportArity(
                context, invocation, name, [.. pool.Select(c => c.Declaration)], arguments.Length, SymbolCondition.Always, reported);
            return;
        }

        // 呼び出し先が決まる場合は、TemplateInstanceAnalyzer が検査する。
        if (pool is not [{ IsTemplate: true } single] || HlslTemplates.For(compilation, binder.Program)?.IsResolved(invocation) == true)
        {
            return;
        }

        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);
        TemplateDeductionResult deduced = TemplateDeduction.Deduce(
            single, invocation, argument => TemplateDeduction.ArgumentType(evaluator, argument));

        // HLSL 202x のリテラルの型は、テンプレートの引数を決めるときも int か float である。
        bool isTypedLiteral = deduced.Conflict is { } literal && (TemplateDeduction.IsLiteral(literal.FirstType) || TemplateDeduction.IsLiteral(literal.SecondType)) && HlslTemplates.HasTypedLiterals(binder.Program);

        if (!deduced.Fails || isTypedLiteral || !reported.Add(location))
        {
            return;
        }

        string message;

        if (deduced.Mismatch is { } mismatch)
        {
            message = $"template の関数 '{name}' の型引数を推論できません。"
                      + $"第 {mismatch.ArgumentIndex + 1} 引数 ({mismatch.ArgumentType}) は仮引数 {mismatch.ParameterType} の形と一致しません。"
                      + "仮引数の形に合う値を渡してください。";
        }
        else
        {
            TemplateDeductionConflict conflict = deduced.Conflict!.Value;
            string? literalText = TemplateDeduction.IsLiteral(conflict.FirstType)
                ? TemplateDeduction.AsLiteral(arguments[conflict.FirstIndex])?.Text
                : TemplateDeduction.IsLiteral(conflict.SecondType)
                    ? TemplateDeduction.AsLiteral(arguments[conflict.SecondIndex])?.Text
                    : null;
            string? otherType = TemplateDeduction.IsLiteral(conflict.FirstType)
                ? (TemplateDeduction.IsLiteral(conflict.SecondType) ? null : conflict.SecondType)
                : conflict.FirstType;
            string typeArgument = otherType ?? "float";

            // 何ができないか、なぜか、どう直すかを分けて書く。
            string reason = $"第 {conflict.FirstIndex + 1} 引数 ({DescribeDeduced(conflict.FirstType, arguments[conflict.FirstIndex])}) と"
                            + $"第 {conflict.SecondIndex + 1} 引数 ({DescribeDeduced(conflict.SecondType, arguments[conflict.SecondIndex])}) で"
                            + $" {conflict.TypeParameter} の型が一致しません。";
            string fix = literalText is null
                ? $"実引数の型を揃えるか、{name}<{typeArgument}>(...) のように型引数を書いてください。"
                : literalText.Contains('.', StringComparison.Ordinal)
                    ? $"{literalText} のように f の付かない小数は、float とは別の型として推論されます。"
                      + $"{literalText}f と書くか、{name}<{typeArgument}>(...) のように型引数を書いてください。"
                    : $"{literalText} のように接尾辞の付かない整数は、int とは別の型として推論されます。"
                      + $"{name}<{typeArgument}>(...) のように型引数を書いてください。";

            message = $"template の関数 '{name}' の型引数 {conflict.TypeParameter} を推論できません。{reason}{fix}";
        }

        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.TemplateArgumentConflict, location, message));
    }

    /// <summary>構造体のメソッドの呼び出しで、引数の個数を検査する (CF0402、HLSL 2021)。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="invocation">検査する呼び出し。</param>
    /// <param name="access">呼び出しの対象 (<c>s.Get</c>)。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>宣言は出現条件で絞らない。そのため、宣言にも呼び出しにも条件が付いていないときだけ報告する。template のメソッドがあれば、型引数で形が変わりうるので見ない。</remarks>
    private static void AnalyzeMethodCall(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ConditionMap condition,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        MemberAccessExpressionSyntax access,
        ReportedLocations reported)
    {
        if (compilation.MayLackOverloadsOf(access.Name, invocation)
            || !binder.Program.EnabledSymbols.IsDefaultOrEmpty
            || !condition.GetCondition(invocation).IsAlways
            || binder.GetEvaluatorFor(invocation).EvaluateReceiver(access.Target) is not { } receiver
            || !binder.TryGetStructFunctions(receiver, access.Name, out ImmutableArray<FunctionDeclarationSyntax> overloads)
            || overloads.Any(o => o.Parent is TemplateDeclarationSyntax || !condition.GetCondition(o).IsAlways))
        {
            return;
        }

        int actual = invocation.ArgumentExpressions.Count();

        if (overloads.Any(o => CallCompatibility.AcceptsArgumentCount(o.ParameterList, actual)))
        {
            return;
        }

        // Slang の extension (extension Test { … }・extension<T> T) は、型のメソッドの多重定義を足しうる。
        if (compilation.IsSlang && MayBeExtended(binder.Program.Tree.PreprocessResult.Tokens, receiver) && HlslMemberCall.Find(compilation, binder.Program, invocation) is null)
        {
            return;
        }

        ReportArity(context, invocation, $"{receiver}.{access.Name}", [.. overloads], actual, SymbolCondition.Always, reported);
    }

    /// <summary>HLSL と Slang のメソッドと名前空間の関数の呼び出しで、実引数の数と型を検査する。</summary>
    private static void AnalyzeMemberCall(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        HlslMemberCall member,
        bool declaresArrays,
        ReportedLocations reported)
    {
        ImmutableArray<ExpressionSyntax> arguments = invocation.ArgumentArray;
        FunctionDeclarationSyntax[] fitting = [.. member.Declarations.Where(d => AcceptsArgumentCount(binder, d, arguments.Length))];

        if (fitting.Length == 0)
        {
            // 値を通した呼び出しは AnalyzeMethodCall が報告する。
            if (!member.IsInstance)
            {
                ReportArity(context, invocation, member.Name, [.. member.Declarations], arguments.Length, SymbolCondition.Always, reported);
            }

            return;
        }

        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);
        string?[] argumentTypes = [.. arguments.Select(evaluator.Evaluate)];
        (FunctionDeclarationSyntax Declaration, Mismatch Mismatch)? first = null;

        foreach (FunctionDeclarationSyntax declaration in fitting)
        {
            if (FindMismatch(compilation, declaration.ParameterArray, arguments, argumentTypes, binder, declaresArrays) is not { } mismatch)
            {
                return;
            }

            first ??= (declaration, mismatch);
        }

        if (first is not { } found || arguments[found.Mismatch.Index] is not { } argument || argument.GetLocation() is not { } location)
        {
            return;
        }

        Mismatch problem = found.Mismatch;

        if (problem.Kind == MismatchKind.NotAssignable && !compilation.IsSlang && !IsRejectedByDxc(compilation, binder.Program, argument))
        {
            HlslCompilerSet compilers = HlslCompilerSets.Of(binder.Program.Tree.Hlsl());

            if (!compilers.HasFlag(HlslCompilerSet.Fxc))
            {
                return;
            }

            problem = problem with { Suffix = HlslCompilerSet.Fxc.Suffix(compilers) };
        }

        AddMismatch(reported, binder.Program, argument, SymbolCondition.Always, location, member.Name, found.Declaration, problem);
    }

    /// <summary>メソッドの <c>out</c> の仮引数に渡した変数でない値を、DXC が誤りにするか。</summary>
    /// <remarks>
    /// DXC は意味解析では検査せず、エントリポイントから到達する関数のコード生成に失敗する。
    /// 演算の結果と同じ型への型変換は、一時的な変数として受け付ける。
    /// </remarks>
    private static bool IsRejectedByDxc(ShaderCompilation compilation, AnalyzedProgram program, ExpressionSyntax argument)
        => Unwrap(argument) is LiteralExpressionSyntax or PrefixUnaryExpressionSyntax or InvocationExpressionSyntax
           && compilation.GetReachableFunctions(program) is { } reachable
           && argument.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function
           && reachable.Contains(function);

    /// <summary>構造体のメソッドの呼び出しが、どの多重定義を選ぶかを決められないものかを検査する。</summary>
    /// <remarks>派生した構造体のメソッドは、基底の同じ名前のメソッドを隠す。両方にある場合は検査しない。</remarks>
    private static void AnalyzeMethodAmbiguity(
        ShaderCompilation compilation,
        ConditionMap condition,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string? receiver,
        string name,
        bool declaresArrays,
        AmbiguousCallFinder ambiguous,
        ReportedLocations reported)
    {
        if (binder.TypeSystem is not HlslTypeSystem
            || receiver is null
            || compilation.MayLackOverloadsOf(name, invocation)
            || !condition.GetCondition(invocation).IsAlways
            || !binder.TryGetStructFunctions(receiver, name, out ImmutableArray<FunctionDeclarationSyntax> overloads)
            || overloads.Any(o => !condition.GetCondition(o).IsAlways)
            || overloads.Select(o => o.Parent).OfType<StructDeclarationSyntax>().Distinct().Count() != 1)
        {
            return;
        }

        ImmutableArray<ExpressionSyntax> arguments = invocation.ArgumentArray;
        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);
        string?[] argumentTypes = [.. arguments.Select(evaluator.Evaluate)];
        List<FunctionDeclarationSyntax> accepting =
        [
            .. overloads.Where(o => o.Parent is StructDeclarationSyntax
                                    && AcceptsArgumentCount(binder, o, arguments.Length)
                                    && FindMismatch(compilation, o.ParameterArray, arguments, argumentTypes, binder, declaresArrays) is null),
        ];

        if (ambiguous.Find(binder, invocation, accepting, arguments, argumentTypes, isMethod: true).FirstOrDefault(f => f.Better.Count == 0) is { } found)
        {
            AddAmbiguity(reported, binder.Program, invocation, name, found, SymbolCondition.Always);
        }
    }

    /// <summary>Slang の extension で、型にメソッドを足しうるか (その型の extension か、ジェネリックの extension がある)。</summary>
    private static bool MayBeExtended(ImmutableArray<ShaderSyntaxToken> tokens, string receiver)
    {
        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text is "extension" or "__extension"
                && (tokens[i + 1].Kind == ShaderSyntaxKind.LessThanToken || tokens[i + 1].Text == receiver))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>推論に使った実引数の型を、画面に出す形にする。</summary>
    /// <param name="type">推論に使った型。</param>
    /// <param name="argument">実引数。</param>
    /// <returns>画面に出す文字列。</returns>
    private static string DescribeDeduced(string type, ExpressionSyntax argument)
        => TemplateDeduction.IsLiteral(type)
            ? TemplateDeduction.AsLiteral(argument)?.Text ?? type
            : type;

    /// <summary>引数の個数が合わないことを報告する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="invocation">対象の呼び出し。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="candidates">その構成に存在する宣言。</param>
    /// <param name="actual">渡している引数の個数。</param>
    /// <param name="call">呼び出しの出現条件。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void ReportArity(
        SyntaxTreeAnalysisContext context,
        InvocationExpressionSyntax invocation,
        string name,
        List<FunctionDeclarationSyntax> candidates,
        int actual,
        SymbolCondition call,
        ReportedLocations reported)
    {
        if (invocation.GetLocation() is not { } location || !reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.ArgumentCountMismatch,
            location,
            name,
            actual,
            DescribeAccepted(candidates, honorDefaults: true),
            DescribeCondition(call)));
    }

    /// <summary>宣言が受け付ける引数の個数を並べる。同じ個数の宣言が複数あっても 1 度だけ書く。</summary>
    /// <param name="candidates">その構成に存在する宣言。</param>
    /// <param name="honorDefaults">既定値のある仮引数を省けるか (GLSL では省けない)。</param>
    /// <returns>「必要な引数は … です」。</returns>
    private static string DescribeAccepted(List<FunctionDeclarationSyntax> candidates, bool honorDefaults)
    {
        IEnumerable<string> accepted = candidates
            .Select(c => (ImmutableArray<ParameterSyntax>)[.. c.ParameterList])
            .Select(p => honorDefaults ? DescribeArity(p) : $"{p.Length} 個")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        return $"必要な引数は {string.Join(" / ", accepted)}です";
    }

    /// <summary>仮引数の既定値を数えるか。GLSL には既定値が無い (<see cref="AcceptsArgumentCount(ExpressionTypeBinder, FunctionDeclarationSyntax, int)"/>)。</summary>
    /// <param name="binder">式の型を取得する仕組み。言語を見る。</param>
    /// <returns>数えるなら <see langword="true"/>。</returns>
    private static bool HonorsDefaults(ExpressionTypeBinder binder) => binder.TypeSystem is not GlslTypeSystem;

    /// <summary>宣言が受け付ける引数の個数を表す文字列を返す。</summary>
    /// <param name="parameters">仮引数。</param>
    /// <returns>画面に出す文字列。</returns>
    private static string DescribeArity(ImmutableArray<ParameterSyntax> parameters)
    {
        int required = parameters.Count(p => p.DefaultValue is null);

        return required == parameters.Length
            ? $"{parameters.Length} 個"
            : $"{required}〜{parameters.Length} 個";
    }

    /// <summary>どの構成での話かを添える。</summary>
    /// <param name="call">呼び出しの出現条件。</param>
    /// <returns>添える文字列。無条件なら空。</returns>
    private static string DescribeCondition(SymbolCondition call)
        => call.IsAlways ? string.Empty : $" (構成：{call} のとき)";

    /// <summary>食い違いの種類。</summary>
    private enum MismatchKind
    {
        /// <summary>仮引数の型へ変換できない。</summary>
        NotConvertible,

        /// <summary>書き戻す先が無い。</summary>
        NotAssignable,

        /// <summary>配列の形が合わない。</summary>
        ArrayMismatch,
    }

    /// <summary>合わない引数 1 つ分。</summary>
    /// <param name="Kind">食い違いの種類。</param>
    /// <param name="Index">何番目の引数か。</param>
    /// <param name="ArgumentType">渡している値の型。</param>
    /// <param name="ParameterType">仮引数の型。</param>
    /// <param name="Suffix">一部のコンパイラだけが誤りにする場合の、メッセージの末尾。</param>
    private readonly record struct Mismatch(
        MismatchKind Kind,
        int Index,
        string ArgumentType,
        string ParameterType,
        string Suffix = "");

    /// <summary>渡せない引数を探す。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="parameters">仮引数。</param>
    /// <param name="arguments">実引数の式。</param>
    /// <param name="argumentTypes">実引数の型。分からないものは <see langword="null"/>。</param>
    /// <param name="binder">名前が指す宣言を引く仕組み。</param>
    /// <param name="declaresArrays">このシェーダーが長さの書かれた配列を 1 つでも宣言しているか。</param>
    /// <param name="assumption">実引数の型を求めた仮定と、出現条件の索引。仮定を立てていなければ <see langword="null"/>。</param>
    /// <returns>見つかった食い違い。無ければ <see langword="null"/>。</returns>
    /// <remarks>分からないものは合っているとみなす。型が分からないことは「合っていない」ことの証拠にならない。</remarks>
    private static Mismatch? FindMismatch(
        ShaderCompilation compilation,
        ImmutableArray<ParameterSyntax> parameters,
        ImmutableArray<ExpressionSyntax> arguments,
        string?[] argumentTypes,
        ExpressionTypeBinder binder,
        bool declaresArrays,
        (SymbolCondition Assumption, ConditionMap Conditions)? assumption = null)
    {
        for (int i = 0; i < argumentTypes.Length && i < parameters.Length; i++)
        {
            ParameterSyntax parameter = parameters[i];
            bool writeback = CallCompatibility.IsWriteback(parameter);

            HlslLanguageOptions? hlsl = compilation.IsSlang ? null : binder.Program.Tree.Language as HlslLanguageOptions;

            if (writeback && !CallCompatibility.IsAssignable(arguments[i], castsKeepVariable: hlsl is not null))
            {
                return new Mismatch(
                    MismatchKind.NotAssignable, i, argumentTypes[i] ?? string.Empty, DescribeModifier(parameter));
            }

            // 型変換が元の変数を指すかは、型とコンパイラによって変わる。
            if (writeback && hlsl is not null && !parameter.IsArray && Unwrap(arguments[i]) is CastExpressionSyntax
                && new HlslWriteTarget(compilation, binder.Program).Describe(arguments[i], operand: null) is { IsValue: true } problem
                && (problem.Rejecting & HlslCompilerSets.Of(hlsl)) != HlslCompilerSet.None)
            {
                return new Mismatch(
                    MismatchKind.NotAssignable, i, argumentTypes[i] ?? string.Empty, DescribeModifier(parameter), problem.Rejecting.Suffix(HlslCompilerSets.Of(hlsl)));
            }

            // 配列は要素の型と長さの両方が一致していなければならない。
            if (parameter.IsArray)
            {
                if (!AcceptsFlattenedArray(compilation, binder, parameter, arguments[i], assumption?.Assumption)
                    && DescribeArrayMismatch(parameter, arguments[i], binder, declaresArrays, assumption) is { } reason)
                {
                    return new Mismatch(
                        MismatchKind.ArrayMismatch, i, reason, DescribeArrayParameter(parameter, binder, assumption?.Assumption));
                }

                continue;
            }

            // GLSL の配列は、配列でない仮引数へは渡せない (暗黙の変換は数値の型にしかない)。
            if (binder.TypeSystem is GlslTypeSystem && DescribeGlslArrayArgument(arguments[i], binder) is { } array)
            {
                return new Mismatch(MismatchKind.ArrayMismatch, i, $"{array} を渡しています", parameter.Type.Name);
            }

            if ((binder.TypeSystem.IsConvertible(argumentTypes[i], parameter.Type.Name, writeback)
                 || (!writeback && binder.TypeSystem.ConvertsLiteralArgument(arguments[i], parameter.Type.Name)))
                && !IsGlslStructMismatch(binder, argumentTypes[i], parameter.Type.Name))
            {
                if (writeback && hlsl is not null && HlslCompilerSets.Of(hlsl) is var set && set.HasFlag(HlslCompilerSet.Fxc) && LosesWrittenComponents(argumentTypes[i], parameter.Type.Name))
                {
                    return new Mismatch(MismatchKind.NotConvertible, i, argumentTypes[i]!, parameter.Type.Name, HlslCompilerSet.Fxc.Suffix(set));
                }

                continue;
            }

            if (writeback && hlsl is not null && StoresIntoFirstComponent(argumentTypes[i], parameter.Type.Name))
            {
                HlslCompilerSet compilers = HlslCompilerSets.Of(hlsl);
                HlslCompilerSet rejecting = HlslCompilerSet.Fxc | (FailsToWriteBackInDxc(compilation, binder, parameter, arguments[i], argumentTypes[i]) ? HlslCompilerSet.Dxc : HlslCompilerSet.None);

                if ((rejecting & compilers) == HlslCompilerSet.None)
                {
                    continue;
                }

                return new Mismatch(MismatchKind.NotConvertible, i, argumentTypes[i]!, parameter.Type.Name, rejecting.Suffix(compilers));
            }

            return new Mismatch(
                MismatchKind.NotConvertible, i, argumentTypes[i]!, parameter.Type.Name);
        }

        return null;

        // FXC は、2 つ以上の成分を書き込む仮引数に、スカラーの変数を受け付けない。
        bool LosesWrittenComponents(string? argument, string target)
            => binder.TypeSystem.TryDescribeNumeric(argument, out ShaderNumericShape from) && binder.TypeSystem.TryDescribeNumeric(target, out ShaderNumericShape to)
               && from.Rows * from.Columns == 1 && to.Rows * to.Columns > 1;

        // DXC の意味解析は、スカラーを書き込む仮引数に、成分の型が異なるベクトルの変数を受け付ける。
        bool StoresIntoFirstComponent(string? argument, string target)
            => binder.TypeSystem.TryDescribeNumeric(argument, out ShaderNumericShape from) && binder.TypeSystem.TryDescribeNumeric(target, out ShaderNumericShape to)
               && from.Kind == ShaderNumericKind.Vector && to.Rows * to.Columns == 1 && from.BaseName != to.BaseName;
    }

    /// <summary>スカラーを書き込む仮引数に渡したベクトルの変数へ、DXC が値を書き戻せずに失敗するか。</summary>
    /// <remarks>
    /// 失敗するのは、到達する関数の中で、浮動小数・整数・bool の区分が異なる場合である。
    /// <c>out</c> では、変数の値を使用しなければ書き戻しも取り除かれ、コンパイルに成功する。
    /// </remarks>
    private static bool FailsToWriteBackInDxc(
        ShaderCompilation compilation, ExpressionTypeBinder binder, ParameterSyntax parameter, ExpressionSyntax argument, string? argumentType)
    {
        if (!binder.TypeSystem.TryDescribeNumeric(argumentType, out ShaderNumericShape from)
            || !binder.TypeSystem.TryDescribeNumeric(parameter.Type.Name, out ShaderNumericShape to)
            || to.Kind != ShaderNumericKind.Scalar
            || Category(from.BaseName) is not { } source || Category(to.BaseName) is not { } target || source == target
            || Unwrap(argument) is not IdentifierExpressionSyntax variable
            || argument.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { Body: { } body } function
            || compilation.GetReachableFunctions(binder.Program)?.Contains(function) != true)
        {
            return false;
        }

        // 定数の 0 は、型の変換ごと取り除かれる。
        if (parameter.Parent is FunctionDeclarationSyntax { Body: { } callee }
            && callee.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Where(a => a.Left is IdentifierExpressionSyntax written && written.Name == parameter.Name).ToArray() is { Length: > 0 } writes
            && (writes.All(IsZero) || (IsZero(writes[^1]) && writes[^1].Parent is ExpressionStatementSyntax { Parent: BlockStatementSyntax outer } && ReferenceEquals(outer, callee))))
        {
            return false;
        }

        bool isLocal = function.ParameterList.Any(p => p.Name == variable.Name)
                       || body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Name == variable.Name);

        return isLocal && (DescribeModifier(parameter) == "inout" || body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(IsRead));

        bool IsRead(IdentifierExpressionSyntax reference)
            => reference.Name == variable.Name && reference != variable
               && reference.Parent is not (InvocationExpressionSyntax or AssignmentExpressionSyntax or ParenthesizedExpressionSyntax)
               && !reference.Ancestors().OfType<AssignmentExpressionSyntax>().Any(a => a.Left.DescendantNodesAndSelf().Contains(reference));

        static bool IsZero(AssignmentExpressionSyntax write) => write is { OperatorToken.Text: "=", Right: LiteralExpressionSyntax { Token.Text: "0" or "0.0" or "0u" or "0.0f" } };

        static char? Category(string name) => name switch
        {
            "float" or "half" or "double" => 'f',
            "int" or "uint" => 'i',
            "bool" => 'b',
            _ => null,
        };
    }

    /// <summary>HLSL で、中身の並びが同じ別の配列か構造体を、配列の仮引数へ渡せる可能性があるか。</summary>
    /// <remarks>
    /// <c>int2[2]</c> の値は <c>int[4]</c> の仮引数へ渡せる (DXC と FXC の実測)。中身を特定できない構造体が関わる場合も、渡せる可能性があるとする。
    /// </remarks>
    private static bool AcceptsFlattenedArray(
        ShaderCompilation compilation, ExpressionTypeBinder binder, ParameterSyntax parameter, ExpressionSyntax argument, SymbolCondition? assumption)
    {
        if (binder.TypeSystem is not HlslTypeSystem)
        {
            return false;
        }

        HlslAggregateTypes types = new(compilation, binder.Program);

        return types.Under(argument, assumption, () =>
        {
            HlslValueType target = types.Declared(parameter.Type.Name, parameter.AllArrayRanks);

            return types.TypeOf(argument) is { } source
                && (types.IsConvertible(source, target)
                    ?? (source.Name != target.Name && (binder.IsStructType(source.Name) || binder.IsStructType(target.Name))));
        });
    }

    /// <summary>GLSL で、構造体の値と、別の型 (別の構造体か数値の型) の間で渡そうとしているか。</summary>
    /// <param name="binder">名前が指す宣言を引く仕組み。</param>
    /// <param name="argumentType">実引数の型。分からなければ <see langword="null"/>。</param>
    /// <param name="parameterType">仮引数の型。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
    /// <remarks>GLSL の暗黙の変換は数値の型にしかない。構造体の仮引数には、同じ構造体の値しか渡せない。</remarks>
    private static bool IsGlslStructMismatch(ExpressionTypeBinder binder, string? argumentType, string parameterType)
    {
        if (binder.TypeSystem is not GlslTypeSystem types || argumentType is null || argumentType == parameterType)
        {
            return false;
        }

        bool argumentIsStruct = IsStruct(argumentType);
        bool parameterIsStruct = IsStruct(parameterType);

        return (argumentIsStruct && (parameterIsStruct || types.TryDescribeNumeric(parameterType, out _)))
               || (parameterIsStruct && types.TryDescribeNumeric(argumentType, out _));

        bool IsStruct(string name) => binder.Program.Structs.Any(s => s.Keyword.Text == "struct" && s.Name == name);
    }

    /// <summary>書き戻す修飾の名前を返す。</summary>
    /// <param name="parameter">対象の仮引数。</param>
    /// <returns>修飾の名前。</returns>
    private static string DescribeModifier(ParameterSyntax parameter)
    {
        foreach (ShaderSyntaxToken modifier in parameter.ModifierTokens)
        {
            if (CallCompatibility.IsWritebackModifier(modifier.Text))
            {
                return modifier.Text;
            }
        }

        return "out";
    }

    /// <summary>配列の仮引数に対して、実引数の形が合わない理由を返す。</summary>
    /// <param name="parameter">対象の仮引数。</param>
    /// <param name="argument">渡している実引数。</param>
    /// <param name="binder">名前が指す宣言を引く仕組み。</param>
    /// <param name="declaresArrays">このシェーダーが長さの書かれた配列を 1 つでも宣言しているか。</param>
    /// <param name="assumption">実引数の型を求めた仮定と、出現条件の索引。仮定を立てていなければ <see langword="null"/>。</param>
    /// <returns>合わない理由。合っているか判断できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 実引数が名前で書かれている場合は、その位置で指している宣言の形で判断する。
    /// 別の関数に同じ名前で長さの違う配列があっても、取り違えない。
    /// 名前が何を指すか決められない、または候補の形が 1 つに決まらないなら報告しない。
    /// </para>
    /// <para>
    /// 構造体の配列のフィールド (<c>data.v</c>) も配列である。 フィールドの宣言の形で判断する。
    /// </para>
    /// <para>
    /// それ以外の式は、型が数値型などと分かったときだけ「配列ではない」とする。
    /// 多次元配列の一部 (<c>a[0]</c>) のように、型が分からない式は配列かもしれない。
    /// HLSL 以外では、このシェーダーが配列を宣言している場合だけ報告する。
    /// </para>
    /// </remarks>
    private static string? DescribeArrayMismatch(
        ParameterSyntax parameter,
        ExpressionSyntax argument,
        ExpressionTypeBinder binder,
        bool declaresArrays,
        (SymbolCondition Assumption, ConditionMap Conditions)? assumption = null)
    {
        if (argument is MemberAccessExpressionSyntax member)
        {
            return DescribeFieldArrayMismatch(parameter, member, binder, declaresArrays, assumption);
        }

        if (argument is not IdentifierExpressionSyntax identifier)
        {
            return declaresArrays && binder.GetEvaluatorFor(argument).Evaluate(argument) is not null
                ? "配列ではない値を渡しています"
                : null;
        }

        NameResolution resolution = binder.ResolveName(identifier);

        // GLSL の大きさの決まっていない配列 (float a[];) は、定数の添字で引いて大きさが暗に決まっても、関数には渡せない
        // (glslang は「no matching overloaded function found」)。
        if (binder.TypeSystem is GlslTypeSystem
            && resolution.Kind is DeclaredNameKind.Local or DeclaredNameKind.Global
            && !resolution.Candidates.IsEmpty
            && resolution.Candidates.All(c => c.Declarator is VariableDeclaratorSyntax variable && IsGlslUnsizedVariable(variable)))
        {
            return "大きさの決まっていない配列を渡しています";
        }

        if (declaresArrays
            && binder.TypeSystem is HlslTypeSystem
            && binder.GetEvaluatorFor(identifier).Evaluate(identifier) is not null
            && resolution.Candidates is [{ Type.IsArray: false }])
        {
            return "配列ではない値を渡しています";
        }

        // 長さは構成ごとに求め、仮定の下の値で照らす (条件ごとの定数。ExpressionTypeBinder.GetArrayLengths)。
        if (resolution.Kind is not (DeclaredNameKind.Local or DeclaredNameKind.Global)
            || binder.ValueUnder(binder.GetArrayLengths(resolution), assumption?.Assumption) is not { } actualLength
            || resolution.Candidates.Select(c => c.Type.TypeName).Distinct(StringComparer.Ordinal).ToArray()
                is not [string elementType])
        {
            return null;
        }

        if (binder.ValueUnder(binder.GetArrayLengths(parameter), assumption?.Assumption) is not { } expected)
        {
            return null;
        }

        if (actualLength != expected)
        {
            return $"{elementType}[{actualLength}] を渡しています";
        }

        return string.Equals(elementType, parameter.Type.Name, StringComparison.Ordinal) || HasGenericElement(parameter)
            ? null
            : $"{elementType}[{actualLength}] を渡しています";
    }

    /// <summary>要素の型が、Slang の関数か型のジェネリックの仮引数か (<c>void f&lt;T&gt;(T a[2])</c>)。</summary>
    private static bool HasGenericElement(ParameterSyntax parameter)
        => parameter.Ancestors().Any(a => a switch
        {
            FunctionDeclarationSyntax function => function.GenericParameterTokens,
            StructDeclarationSyntax structure => structure.GenericParameterTokens,
            _ => default,
        } is { IsDefaultOrEmpty: false } generic && generic.Any(t => t.Text == parameter.Type.Name));

    /// <summary>構造体のフィールドを配列の仮引数へ渡す実引数を検査する。</summary>
    /// <param name="parameter">配列の仮引数。</param>
    /// <param name="member">実引数のメンバー参照。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="declaresArrays">このシェーダーが長さの書かれた配列を宣言しているか。</param>
    /// <param name="assumption">実引数の型を求めた仮定と、出現条件の索引。仮定を立てていなければ <see langword="null"/>。</param>
    /// <returns>合わない理由。合っているか判断できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 仮定の下では、条件ごとに違う長さで宣言したフィールドも、その仮定で見える宣言の長さで判断する。
    /// </remarks>
    private static string? DescribeFieldArrayMismatch(
        ParameterSyntax parameter,
        MemberAccessExpressionSyntax member,
        ExpressionTypeBinder binder,
        bool declaresArrays,
        (SymbolCondition Assumption, ConditionMap Conditions)? assumption = null)
    {
        ExpressionTypeEvaluator evaluator = assumption is { } under
            ? binder.GetEvaluatorFor(member, under.Assumption, under.Conditions)
            : binder.GetEvaluatorFor(member);
        VariableDeclaratorSyntax? field = null;
        string? elementType = null;

        if (evaluator.Evaluate(member.Target) is not { } structType
            || !(assumption is { } found
                ? binder.TryGetStructField(structType, member.Name, found.Assumption, found.Conditions, out field, out elementType)
                : binder.TryGetStructField(structType, member.Name, out field, out elementType)))
        {
            // 構造体のフィールドでなければ、成分の取り出し (v.xyz) などである。型が分かれば配列ではない。
            return declaresArrays && evaluator.Evaluate(member) is not null
                ? "配列ではない値を渡しています"
                : null;
        }

        if (!field.IsArray)
        {
            return declaresArrays ? "配列ではない値を渡しています" : null;
        }

        if (binder.ValueUnder(binder.GetArrayLengths(field), assumption?.Assumption) is not { } actualLength
            || binder.ValueUnder(binder.GetArrayLengths(parameter), assumption?.Assumption) is not { } expected)
        {
            return null;
        }

        if (actualLength != expected)
        {
            return $"{elementType}[{actualLength}] を渡しています";
        }

        return string.Equals(elementType, parameter.Type.Name, StringComparison.Ordinal) || HasGenericElement(parameter)
            ? null
            : $"{elementType}[{actualLength}] を渡しています";
    }

    /// <summary>GLSL で、実引数が添字を付けない配列なら、その形 (<c>float[5]</c>) を返す。</summary>
    /// <param name="argument">実引数。</param>
    /// <param name="binder">名前が指す宣言を引く仕組み。</param>
    /// <returns>配列なら形。配列でないか、分からなければ <see langword="null"/>。</returns>
    /// <remarks>名前の候補がどれも配列のときと、構造体の配列のフィールドだけを配列とする。</remarks>
    private static string? DescribeGlslArrayArgument(ExpressionSyntax argument, ExpressionTypeBinder binder)
    {
        switch (argument)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return DescribeGlslArrayArgument(parenthesized.Expression, binder);

            case IdentifierExpressionSyntax identifier:
            {
                NameResolution resolution = binder.ResolveName(identifier);

                if (resolution.Kind is not (DeclaredNameKind.Local or DeclaredNameKind.Global)
                    || resolution.Candidates.IsEmpty
                    || !resolution.Candidates.All(c => c.Type.IsArray)
                    || resolution.Candidates.Select(c => c.Type.TypeName).Distinct(StringComparer.Ordinal).ToArray() is not [string element])
                {
                    return null;
                }

                return resolution.TryGetArrayLength(out int length) ? $"{element}[{length}]" : $"{element} の配列";
            }

            case MemberAccessExpressionSyntax member
                when binder.GetEvaluatorFor(member).Evaluate(member.Target) is { } structType
                     && binder.TryGetStructField(structType, member.Name, out VariableDeclaratorSyntax? field, out string? element)
                     && field.IsArray:
                return field.TryGetArrayLength(out int fieldLength) ? $"{element}[{fieldLength}]" : $"{element} の配列";

            default:
                return null;
        }
    }

    /// <summary>GLSL の、大きさを書かずに宣言した配列の変数か (外側の次元を <c>[]</c> と書き、初期化子が無い)。</summary>
    /// <param name="variable">変数の宣言子。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
    /// <remarks>
    /// 入力と出力の変数 (ジオメトリシェーダーの <c>in</c> の配列など) は glslang が別に大きさを決めるので除く。
    /// 宣言の型の側に書いた次元 (<c>float[] a</c>) も見る。
    /// </remarks>
    private static bool IsGlslUnsizedVariable(VariableDeclaratorSyntax variable)
    {
        if (variable.Initializer is not null
            || variable.Parent is not VariableDeclarationSyntax declaration
            || declaration.ModifierTokens.Any(m => m.Text is "in" or "out" or "inout" or "attribute" or "varying" or "patch"))
        {
            return false;
        }

        ImmutableArray<ShaderSyntaxToken> ranks = [.. variable.ArrayRankTokens, .. declaration.Type.ArrayRanks];
        return ranks.Length >= 2
               && ranks[0].Kind == ShaderSyntaxKind.OpenBracketToken
               && ranks[1].Kind == ShaderSyntaxKind.CloseBracketToken;
    }

    /// <summary>配列の仮引数を表す文字列を返す。</summary>
    /// <param name="parameter">対象の仮引数。</param>
    /// <param name="binder">長さを構成ごとに求める仕組み。</param>
    /// <param name="assumption">照らした仮定。仮定を立てていなければ <see langword="null"/>。</param>
    /// <returns>画面に出す文字列。長さは仮定の下の値で書く (値ごとの木の報告と同じ文面になる)。</returns>
    private static string DescribeArrayParameter(ParameterSyntax parameter, ExpressionTypeBinder binder, SymbolCondition? assumption)
        => binder.ValueUnder(binder.GetArrayLengths(parameter), assumption) is { } length
            ? $"{parameter.Type.Name}[{length}]"
            : $"{parameter.Type.Name} の配列";

    /// <summary>
    /// 配列の仮引数に渡す実引数と、その仮引数の、構成ごとの長さを集める (<see cref="ExpressionTypeBinder.EnumerateValueAssumptions"/> に渡す)。
    /// </summary>
    /// <param name="binder">長さを構成ごとに求める仕組み。</param>
    /// <param name="fitting">個数の合う宣言。</param>
    /// <param name="arguments">実引数。</param>
    /// <returns>構成ごとの長さの並び。</returns>
    private static IEnumerable<ImmutableArray<ConstantChoice>> ArrayLengthChoices(
        ExpressionTypeBinder binder,
        List<FunctionDeclarationSyntax> fitting,
        ImmutableArray<ExpressionSyntax> arguments)
    {
        // 値の出どころで長さを書いた配列が無ければ、長さはどの構成でも 1 つに決まる (実引数の型を求める手間を省く)。
        if (!binder.HasValueConstantArrayLengths)
        {
            yield break;
        }

        foreach (FunctionDeclarationSyntax declaration in fitting)
        {
            ImmutableArray<ParameterSyntax> parameters = declaration.ParameterArray;

            for (int i = 0; i < parameters.Length && i < arguments.Length; i++)
            {
                if (!parameters[i].IsArray)
                {
                    continue;
                }

                yield return binder.GetArrayLengths(parameters[i]);

                switch (arguments[i])
                {
                    case IdentifierExpressionSyntax identifier:
                        yield return binder.GetArrayLengths(binder.ResolveName(identifier));
                        break;

                    case MemberAccessExpressionSyntax member
                        when binder.GetEvaluatorFor(member).Evaluate(member.Target) is { } structType
                             && binder.TryGetStructField(structType, member.Name, out VariableDeclaratorSyntax? field, out _):
                        yield return binder.GetArrayLengths(field);
                        break;

                    default:
                        break;
                }
            }
        }
    }

    /// <summary>このシェーダーが、長さの書かれた配列を 1 つでも宣言しているかを調べる。</summary>
    /// <returns>宣言していれば <see langword="true"/>。</returns>
    private static bool DeclaresArrays(ShaderCompilation compilation)
    {
        foreach ((ShaderSyntaxNode node, AnalyzedProgram _) in compilation.EnumerateRuleNodes())
        {
            if (node is VariableDeclarationSyntax declaration
                && compilation.IsReportable(declaration)
                && declaration.Variables.Any(v => v.IsArray && v.TryGetArrayLength(out _)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>括弧を外した式を返す。</summary>
    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
        => expression is ParenthesizedExpressionSyntax parenthesized ? Unwrap(parenthesized.Expression) : expression;
}
