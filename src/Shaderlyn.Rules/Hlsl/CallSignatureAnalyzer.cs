using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

// 呼び出しが、その構成に存在する宣言と噛み合っているかを検査する(CF0401 / CF0402 / CF0403 / CF0405 / HL0345)。
// 3 つの検査を 1 つのアナライザに置いている。どれも「その構成に存在する宣言はどれか」を決めたあとの話であり、そこが最も手のかかる部分だからである。分けると同じ絞り込みを 3 回書くことになる。
// 候補はその構成に存在する宣言だけに絞る。#ifdef で仮引数が切り替わる関数では、条件を見ないと別の構成の宣言が候補に混ざり、合わない呼び出しが合っているように見える。
// 候補が 1 つも無い場合はここでは何も言わない。その構成に定義が存在しないという話であり、CF0311 の担当である。
internal sealed class CallSignatureAnalyzer : SemanticRuleAnalyzer
{
    protected override bool AnalyzesGlsl => true;

    protected override bool AnalyzesGodot => true;



    protected override bool AnalyzesSlang => true;

    protected override bool AnalyzesWgsl => true;

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        HlslRuleDescriptors.ArgumentNotConvertible,
        HlslRuleDescriptors.ArgumentCountMismatch,
        HlslRuleDescriptors.ArgumentNotAssignable,
        HlslRuleDescriptors.ArrayArgumentMismatch,
        HlslRuleDescriptors.TemplateArgumentConflict,
    ];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ConditionMap condition = compilation.GetConditionMap();

        // 配列は式で作れないので、渡せるのは配列として宣言された名前だけである。
        // 名前はその位置で指している宣言から引く (ExpressionTypeBinder.ResolveName)。
        bool declaresArrays = DeclaresArrays(compilation);

        // 同じコードが Pass ごと・構成ごとに解析されるため、同じ位置を重ねて報告しない。
        // 既定の木の報告 (構成の条件が付くもの) は、木をまたいで条件の和をとって 1 件にする。
        ReportedLocations reported = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            // Slang の、値の並びを広げる実引数 (f(expand each x)) と、読み飛ばしたラムダ式は、引数の数と型を決められない。
            if (node is InvocationExpressionSyntax invocation && !invocation.ArgumentExpressions.Any(IsUncountedArgument))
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
                    reported);
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    // 呼び出し 1 か所を検査する。
    // condition は出現条件の索引。
    // invocation は検査する呼び出し。
    // declaresArrays はこのシェーダーが長さの書かれた配列を 1 つでも宣言しているか。
    // analyzed はこの木が表す構成の条件 (ShaderCompilation.GetTreeConfiguration)。
    private static void AnalyzeCall(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ConditionMap condition,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        bool declaresArrays,
        SymbolCondition analyzed,
        ReportedLocations reported)
    {
        if (!compilation.IsReportable(invocation))
        {
            return;
        }

        // 構造体のメソッド (s.Get()、HLSL 2021)。
        if (invocation.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access)
        {
            AnalyzeMethodCall(context, compilation, condition, binder, invocation, access, reported);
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

        ImmutableArray<ExpressionSyntax> arguments = [.. invocation.ArgumentExpressions];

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
            AnalyzeCallInVariant(binder, invocation, name, candidates, arguments, intrinsicAccepts, declaresArrays, reported);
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

        if (fitting.Count == 0)
        {
            return;
        }

        // 実引数の型は候補ごとに変わらない。先に 1 度だけ求める。
        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);
        string?[] argumentTypes = [.. arguments.Select(evaluator.Evaluate)];

        List<FunctionDeclarationSyntax> accepting = [];
        List<(FunctionDeclarationSyntax Declaration, Mismatch Mismatch)> rejecting = [];

        foreach (FunctionDeclarationSyntax declaration in fitting)
        {
            if (FindMismatch([.. declaration.ParameterList], arguments, argumentTypes, binder, declaresArrays) is { } mismatch)
            {
                rejecting.Add((declaration, mismatch));
            }
            else
            {
                accepting.Add(declaration);
            }
        }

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

    // 数えられない実引数 (Slang の expand / each を含む式と、読み飛ばしたラムダ式など)。
    // argument は実引数。
    // 数えられなければ true。
    private static bool IsUncountedArgument(ExpressionSyntax argument)
        => argument is IncompleteExpressionSyntax
           || argument.DescendantTokens().Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken && t.Text is "expand" or "each");

    // 宣言が、その数の実引数を受け付けるか。
    // binder は式の型を取得する仕組み。言語を見る。
    // declaration は関数の宣言。
    // count は実引数の数。
    // 受け付ければ true。
    // GLSL には仮引数の既定値が無い (書けば構文の誤り CF0001)。
    // glslang は既定値を数えず、引数を省いた呼び出しを「no matching overloaded function found」にするので、仮引数と同じ数だけを受け付ける。
    private static bool AcceptsArgumentCount(ExpressionTypeBinder binder, FunctionDeclarationSyntax declaration, int count)
        => HonorsDefaults(binder)
            ? CallCompatibility.AcceptsArgumentCount([.. declaration.ParameterList], count)
            : declaration.ParameterList.Count() == count;

    // バリアントの木の呼び出しを、その木を 1 つの構成として検査する。
    // invocation は検査する呼び出し。
    // name は関数の名前。
    // candidates はその構成に存在しうる宣言。
    // intrinsicAccepts は同じ名前の組み込み関数がその個数を受け付けるか。
    // declaresArrays はこのシェーダーが長さの書かれた配列を 1 つでも宣言しているか。
    private static void AnalyzeCallInVariant(
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        List<FunctionDeclarationSyntax> candidates,
        ImmutableArray<ExpressionSyntax> arguments,
        bool intrinsicAccepts,
        bool declaresArrays,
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

        foreach (FunctionDeclarationSyntax declaration in fitting)
        {
            if (FindMismatch([.. declaration.ParameterList], arguments, argumentTypes, binder, declaresArrays) is not { } mismatch)
            {
                return;
            }

            first ??= (declaration, mismatch);
        }

        if (first is { } rejected && arguments[rejected.Mismatch.Index].GetLocation() is { } location)
        {
            AddMismatch(reported, binder.Program, arguments[rejected.Mismatch.Index], SymbolCondition.Always, location, name, rejected.Declaration, rejected.Mismatch);
        }
    }

    // 食い違いを、木をまたいで条件の和をとる報告に足す。照らした宣言と食い違いの種類が違えば別の報告にする。
    // reported は報告を集める先。
    // program は実引数のある木。
    // argument は合わない実引数。
    // when は報告する構成。
    // location は報告位置。
    // name は関数の名前。
    // declaration は照らした宣言。
    // found は食い違いの中身。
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

    // 呼び出しのある構成のうち、受け付ける宣言がどれも存在しない構成を求める。
    // program は呼び出しのある木。その単位の制約でも、構成がありうるかを確認する。
    // condition は出現条件の索引。
    // call は呼び出しの出現条件。
    // accepting は受け付ける宣言。
    // そういう構成があればその条件 (読める形に簡約したもの)。無いか、判断できなければ null。
    // 条件の分からない宣言は、どの構成にもあるものとして扱う。分からないものを根拠に報告しない。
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

    // 宣言のどれかが存在する条件 (それぞれの条件の和) を求める。
    // condition は出現条件の索引。
    // declarations は宣言。
    // 条件。条件の分からない宣言があれば null。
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

    // 組み込み関数の呼び出しの引数の個数を検査する。
    // invocation は検査する呼び出し。
    // name は関数の名前。
    // 受け付ける個数は DirectXShaderCompiler の組み込み関数の表から作った (HlslIntrinsicArity)。表に無い名前は見ない。
    // 同じ名前の関数がどこかで宣言されていれば見ない。 ヘッダも含めて、取り込めなかったヘッダがあれば見ない。そこに同じ名前の関数やマクロがあるかもしれない。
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

    // 食い違いを報告するルールと、構成の条件からメッセージの引数を作る手続きを返す。
    // found は食い違いの中身。
    // name は関数の名前。
    // ルールと手続き。
    private static (DiagnosticDescriptor Descriptor, Func<SymbolCondition, object?[]> Arguments) Describe(Mismatch found, string name)
        => found.Kind switch
        {
            MismatchKind.ArrayMismatch => (
                HlslRuleDescriptors.ArrayArgumentMismatch,
                _ => [name, found.Index + 1, found.ParameterType, found.ArgumentType]),
            MismatchKind.NotAssignable => (
                HlslRuleDescriptors.ArgumentNotAssignable,
                call => [name, found.Index + 1, found.ParameterType, DescribeCondition(call)]),
            _ => (
                HlslRuleDescriptors.ArgumentNotConvertible,
                call => [name, found.Index + 1, found.ArgumentType, found.ParameterType, DescribeCondition(call)]),
        };

    // template の関数と同じ名前の関数の呼び出しを検査する (CF0402 / HL0345)。
    // condition は出現条件の索引。
    // invocation は検査する呼び出し。
    // name は関数の名前。
    // candidates は同じ名前の関数すべて (template でないものを含む)。
    // 候補は宣言の出現条件で絞らない。そのため、宣言にも呼び出しにも条件が付いていないときだけ報告する。取り込みを解決できていなければ、ほかの多重定義があるかもしれないので報告しない。
    // 型引数の食い違い (HL0345) は、同じ名前の関数が template の関数 1 つだけのときに見る。候補が複数あれば、どれが選ばれるかは実引数の型の変換で決まり、その規則は扱わない。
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
        ImmutableArray<ExpressionSyntax> arguments = [.. invocation.ArgumentExpressions];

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

        if (pool is not [{ IsTemplate: true } single])
        {
            return;
        }

        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);
        TemplateDeductionResult deduced = TemplateDeduction.Deduce(
            single, invocation, argument => TemplateDeduction.ArgumentType(evaluator, argument));

        if (!deduced.Fails || !reported.Add(location))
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

    // 構造体のメソッドの呼び出しで、引数の個数を検査する (CF0402、HLSL 2021)。
    // condition は出現条件の索引。
    // invocation は検査する呼び出し。
    // access は呼び出しの対象 (s.Get)。
    // 宣言は出現条件で絞らない。そのため、宣言にも呼び出しにも条件が付いていないときだけ報告する。template のメソッドがあれば、型引数で形が変わりうるので見ない。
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
            || binder.GetEvaluatorFor(invocation).Evaluate(access.Target) is not { } receiver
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
        if (compilation.IsSlang && MayBeExtended(binder.Program.Tree.PreprocessResult.Tokens, receiver))
        {
            return;
        }

        ReportArity(context, invocation, $"{receiver}.{access.Name}", [.. overloads], actual, SymbolCondition.Always, reported);
    }

    // Slang の extension で、型にメソッドを足しうるか (その型の extension か、ジェネリックの extension がある)。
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

    // 推論に使った実引数の型を、画面に出す形にする。
    // type は推論に使った型。
    // argument は実引数。
    // 画面に出す文字列。
    private static string DescribeDeduced(string type, ExpressionSyntax argument)
        => TemplateDeduction.IsLiteral(type)
            ? TemplateDeduction.AsLiteral(argument)?.Text ?? type
            : type;

    // 引数の個数が合わないことを報告する。
    // invocation は対象の呼び出し。
    // name は関数の名前。
    // candidates はその構成に存在する宣言。
    // actual は渡している引数の個数。
    // call は呼び出しの出現条件。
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

    // 宣言が受け付ける引数の個数を並べる。同じ個数の宣言が複数あっても 1 度だけ書く。
    // candidates はその構成に存在する宣言。
    // honorDefaults は既定値のある仮引数を省けるか (GLSL では省けない)。
    // 「必要な引数は … です」。
    private static string DescribeAccepted(List<FunctionDeclarationSyntax> candidates, bool honorDefaults)
    {
        IEnumerable<string> accepted = candidates
            .Select(c => (ImmutableArray<ParameterSyntax>)[.. c.ParameterList])
            .Select(p => honorDefaults ? DescribeArity(p) : $"{p.Length} 個")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        return $"必要な引数は {string.Join(" / ", accepted)}です";
    }

    // 仮引数の既定値を数えるか。GLSL には既定値が無い (AcceptsArgumentCount(ExpressionTypeBinder, FunctionDeclarationSyntax, int))。
    // binder は式の型を取得する仕組み。言語を見る。
    // 数えるなら true。
    private static bool HonorsDefaults(ExpressionTypeBinder binder) => binder.TypeSystem is not GlslTypeSystem;

    // 宣言が受け付ける引数の個数を表す文字列を返す。
    // parameters は仮引数。
    // 画面に出す文字列。
    private static string DescribeArity(ImmutableArray<ParameterSyntax> parameters)
    {
        int required = parameters.Count(p => p.DefaultValue is null);

        return required == parameters.Length
            ? $"{parameters.Length} 個"
            : $"{required}〜{parameters.Length} 個";
    }

    // どの構成での話かを添える。
    // call は呼び出しの出現条件。
    // 添える文字列。無条件なら空。
    private static string DescribeCondition(SymbolCondition call)
        => call.IsAlways ? string.Empty : $" (構成：{call} のとき)";

    // 食い違いの種類。
    private enum MismatchKind
    {
        // 仮引数の型へ変換できない。
        NotConvertible,

        // 書き戻す先が無い。
        NotAssignable,

        // 配列の形が合わない。
        ArrayMismatch,
    }

    // 合わない引数 1 つ分。
    // Kind は食い違いの種類。
    // Index は何番目の引数か。
    // ArgumentType は渡している値の型。
    // ParameterType は仮引数の型。
    private readonly record struct Mismatch(
        MismatchKind Kind,
        int Index,
        string ArgumentType,
        string ParameterType);

    // 渡せない引数を探す。
    // parameters は仮引数。
    // arguments は実引数の式。
    // argumentTypes は実引数の型。分からないものは null。
    // binder は名前が指す宣言を引く仕組み。
    // declaresArrays はこのシェーダーが長さの書かれた配列を 1 つでも宣言しているか。
    // 見つかった食い違い。無ければ null。
    // 分からないものは合っているとみなす。型が分からないことは「合っていない」ことの証拠にならない。
    private static Mismatch? FindMismatch(
        ImmutableArray<ParameterSyntax> parameters,
        ImmutableArray<ExpressionSyntax> arguments,
        string?[] argumentTypes,
        ExpressionTypeBinder binder,
        bool declaresArrays)
    {
        for (int i = 0; i < argumentTypes.Length && i < parameters.Length; i++)
        {
            ParameterSyntax parameter = parameters[i];
            bool writeback = CallCompatibility.IsWriteback(parameter);

            if (writeback && !CallCompatibility.IsAssignable(arguments[i]))
            {
                return new Mismatch(
                    MismatchKind.NotAssignable, i, argumentTypes[i] ?? string.Empty, DescribeModifier(parameter));
            }

            // 配列は要素の型と長さの両方が一致していなければならない。
            if (parameter.IsArray)
            {
                if (DescribeArrayMismatch(parameter, arguments[i], binder, declaresArrays) is { } reason)
                {
                    return new Mismatch(
                        MismatchKind.ArrayMismatch, i, reason, DescribeArrayParameter(parameter));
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
                continue;
            }

            return new Mismatch(
                MismatchKind.NotConvertible, i, argumentTypes[i]!, parameter.Type.Name);
        }

        return null;
    }

    // GLSL で、構造体の値と、別の型 (別の構造体か数値の型) の間で渡そうとしているか。
    // binder は名前が指す宣言を引く仕組み。
    // argumentType は実引数の型。分からなければ null。
    // parameterType は仮引数の型。
    // そうなら true。
    // GLSL の暗黙の変換は数値の型にしかない。構造体の仮引数には、同じ構造体の値しか渡せない。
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

    // 書き戻す修飾の名前を返す。
    // parameter は対象の仮引数。
    // 修飾の名前。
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

    // 配列の仮引数に対して、実引数の形が合わない理由を返す。
    // parameter は対象の仮引数。
    // argument は渡している実引数。
    // binder は名前が指す宣言を引く仕組み。
    // declaresArrays はこのシェーダーが長さの書かれた配列を 1 つでも宣言しているか。
    // 合わない理由。合っているか判断できない場合は null。
    // 実引数が名前で書かれている場合は、その位置で指している宣言の形で判断する。別の関数に同じ名前で長さの違う配列があっても、取り違えない。名前が何を指すか決められない、または候補の形が 1 つに決まらないなら報告しない。
    // 構造体の配列のフィールド (data.v) も配列である。 フィールドの宣言の形で判断する。
    // それ以外の式は、型が数値型などと分かったときだけ「配列ではない」とする。多次元配列の一部 (a[0]) のように、型が分からない式は配列かもしれない。報告するのは、このシェーダーが配列を宣言している場合だけにしている。
    private static string? DescribeArrayMismatch(
        ParameterSyntax parameter,
        ExpressionSyntax argument,
        ExpressionTypeBinder binder,
        bool declaresArrays)
    {
        if (argument is MemberAccessExpressionSyntax member)
        {
            return DescribeFieldArrayMismatch(parameter, member, binder, declaresArrays);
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

        if (resolution.Kind is not (DeclaredNameKind.Local or DeclaredNameKind.Global)
            || !resolution.TryGetArrayLength(out int actualLength)
            || resolution.Candidates.Select(c => c.Type.TypeName).Distinct(StringComparer.Ordinal).ToArray()
                is not [string elementType])
        {
            return null;
        }

        if (!parameter.TryGetArrayLength(out int expected))
        {
            return null;
        }

        if (actualLength != expected)
        {
            return $"{elementType}[{actualLength}] を渡しています";
        }

        return string.Equals(elementType, parameter.Type.Name, StringComparison.Ordinal)
            ? null
            : $"{elementType}[{actualLength}] を渡しています";
    }

    // 構造体のフィールドを配列の仮引数へ渡す実引数を検査する。
    // parameter は配列の仮引数。
    // member は実引数のメンバー参照。
    // declaresArrays はこのシェーダーが長さの書かれた配列を宣言しているか。
    // 合わない理由。合っているか判断できない場合は null。
    private static string? DescribeFieldArrayMismatch(
        ParameterSyntax parameter,
        MemberAccessExpressionSyntax member,
        ExpressionTypeBinder binder,
        bool declaresArrays)
    {
        if (binder.GetEvaluatorFor(member).Evaluate(member.Target) is not { } structType
            || !binder.TryGetStructField(structType, member.Name, out VariableDeclaratorSyntax? field, out string? elementType))
        {
            // 構造体のフィールドでなければ、成分の取り出し (v.xyz) などである。型が分かれば配列ではない。
            return declaresArrays && binder.GetEvaluatorFor(member).Evaluate(member) is not null
                ? "配列ではない値を渡しています"
                : null;
        }

        if (!field.IsArray)
        {
            return declaresArrays ? "配列ではない値を渡しています" : null;
        }

        if (!field.TryGetArrayLength(out int actualLength) || !parameter.TryGetArrayLength(out int expected))
        {
            return null;
        }

        if (actualLength != expected)
        {
            return $"{elementType}[{actualLength}] を渡しています";
        }

        return string.Equals(elementType, parameter.Type.Name, StringComparison.Ordinal)
            ? null
            : $"{elementType}[{actualLength}] を渡しています";
    }

    // GLSL で、実引数が添字を付けない配列なら、その形 (float[5]) を返す。
    // argument は実引数。
    // binder は名前が指す宣言を引く仕組み。
    // 配列なら形。配列でないか、分からなければ null。
    // 名前の候補がどれも配列のときと、構造体の配列のフィールドだけを配列とする。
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

    // GLSL の、大きさを書かずに宣言した配列の変数か (外側の次元を [] と書き、初期化子が無い)。
    // variable は変数の宣言子。
    // そうなら true。
    // 入力と出力の変数 (ジオメトリシェーダーの in の配列など) は glslang が別に大きさを決めるので除く。宣言の型の側に書いた次元 (float[] a) も見る。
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

    // 配列の仮引数を表す文字列を返す。
    // parameter は対象の仮引数。
    // 画面に出す文字列。
    private static string DescribeArrayParameter(ParameterSyntax parameter)
        => parameter.TryGetArrayLength(out int length)
            ? $"{parameter.Type.Name}[{length}]"
            : $"{parameter.Type.Name} の配列";

    // このシェーダーが、長さの書かれた配列を 1 つでも宣言しているかを調べる。
    // 宣言していれば true。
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
}
