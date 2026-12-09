using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;

namespace Shaderlyn.Rules;

// 呼んでいる関数の定義が、その構成に存在するかを検査する (CF0311)。
// これは出現条件を見なければ判定できないルールである。定義が #ifdef の中にあると、宣言だけを見れば揃っているように見える。シンボルを 1 つずつ有効にした木を別々に見ても、どれかには必ず定義がある。
// 食い違いは「呼ぶ側の条件」と「定義がある条件」の組み合わせにしか現れない。
// 宣言が見えている関数を対象にする。取り込んだヘッダの宣言も含む。宣言が見えていて実装がどこにも無いなら、その構成ではリンクできない。宣言をこのファイルに書いたかどうかは、その判断と関係がない。
// 組み込み関数は対象外である。どこにも宣言が存在しないので、そもそもこの表に載らない。載せてしまうと、あらゆる呼び出しが「定義が無い」になる。
// 報告するのは、利用者がこのファイルに書いた呼び出しだけである。ヘッダの中の呼び出しは直せないので報告しない。
internal sealed class FunctionDefinitionAnalyzer : SemanticRuleAnalyzer
{
    protected override bool AnalyzesGlsl => true;

    protected override bool AnalyzesGodot => true;



    // Slang では働かせない。本体の無い宣言は、別のモジュールの定義とリンクのときに結び付く (extern、export)。

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [HlslRuleDescriptors.FunctionDefinitionNotFound];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ConditionMap condition = compilation.GetConditionMap();

        // コードブロックごとに、名前ごとの「定義がある条件」を求める。
        // 同じ名前の定義が複数の条件の下にあるなら、その和が定義のある条件である。
        // 別の Pass やカーネルの定義は、その呼び出しからは見えない。
        Dictionary<(int Start, string? Kernel), Dictionary<string, SymbolCondition>> definedByBlock = [];

        foreach (IGrouping<(int Start, string? Kernel), AnalyzedProgram> block in EnumeratePrograms(compilation).GroupBy(p => p.BlockKey))
        {
            HashSet<string> declared = CollectDeclared(block);

            if (declared.Count > 0)
            {
                definedByBlock[block.Key] = CollectDefinitionConditions(block, condition, declared);
            }
        }

        if (definedByBlock.Count == 0)
        {
            return;
        }

        // 同じコードが Pass ごと・構成ごとに解析される。同じ位置の報告は、木をまたいで条件の和をとって 1 件にする。
        // 木の構成を掛け、#error に到達する構成を除くのも ConditionalReports が行う。
        ConditionalReports reports = new(compilation);

        foreach (AnalyzedProgram program in EnumeratePrograms(compilation))
        {
            // ほかのライブラリとリンクする単位 (lib_6_x など) では、定義はほかのライブラリにありうる。宣言だけでも誤りではない。
            if (program.Unit.AllowsExternalDefinitions)
            {
                continue;
            }

            if (!definedByBlock.TryGetValue(program.BlockKey, out Dictionary<string, SymbolCondition>? defined))
            {
                continue;
            }

            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                if (!compilation.IsReportable(declaration))
                {
                    continue;
                }

                foreach (SyntaxNode node in declaration.DescendantNodesAndSelf())
                {
                    if (node is InvocationExpressionSyntax invocation)
                    {
                        AnalyzeCall(compilation, defined, invocation, program, reports);
                    }
                }
            }
        }

        foreach (Diagnostic diagnostic in reports.Build())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    // 呼び出し 1 つ分を検査する。
    // defined は名前ごとの、定義がある条件。
    // invocation は検査する呼び出し。
    // program は呼び出しのある木。
    // reports は報告を集める先。
    private static void AnalyzeCall(
        ShaderCompilation compilation,
        Dictionary<string, SymbolCondition> defined,
        InvocationExpressionSyntax invocation,
        AnalyzedProgram program,
        ConditionalReports reports)
    {
        if (invocation.TargetName is not { } name
            || !defined.TryGetValue(name, out SymbolCondition definition)
            || !compilation.IsReportable(invocation)
            || compilation.Environment.IsFunctionDefinedByEngine(name))
        {
            return;
        }

        // 条件が分かっていないなら報告しない。
        // 分からないものを根拠に「定義が無い」と言ってはならない。
        if (definition.IsUnknown || invocation.GetLocation() is not { } location)
        {
            return;
        }

        // エントリポイントから届かない関数の中の呼び出しは、コンパイラが関数ごと捨てるので誤りにならない
        // (UE 5.5 の SubstrateSubsurface.ush の SubstrateSubsurfaceExtrasSetBaseColor。Substrate を使わない構成では、
        // 宣言だけの PackColorLinearToGamma2AlphaLinear を呼ぶが、どのエントリポイントからも呼ばれない)。
        // エントリポイントが分からない単位 (取り込まれる断片を単体で解析したときなど) は、今までどおり報告する。
        if (invocation.Ancestors().OfType<FunctionDeclarationSyntax>().LastOrDefault() is { } caller
            && compilation.GetReachableFunctions(program) is { } reachable
            && !reachable.Contains(caller))
        {
            return;
        }

        // 呼ぶ構成 (呼び出しの条件 × 木の構成) のうち、定義が無い構成を報告する。成り立たなければ報告しない。
        // どの構成にも定義が無いなら、木の構成は掛けない。どの構成についても正しく、掛けると「どの構成でも」と言えず、
        // 木の構成を並べた長い条件になる (調べきれなかった構成があると、木の構成の和は「常に」にならない)。
        reports.Add(
            program,
            invocation,
            definition.Negate(),
            HlslRuleDescriptors.FunctionDefinitionNotFound,
            location,
            name,
            missing => [name, Describe(missing)],
            withTreeConfiguration: !definition.IsNever);
    }

    // 定義が存在しない構成を、利用者に読める形にする。
    // missing は定義が存在しない構成を表す条件。
    // 画面に出す文字列。
    private static string Describe(SymbolCondition missing)
        => missing.IsAlways ? "どの構成でも" : $" 構成：{missing} で";

    // 宣言が見えている関数の名前を集める。
    // programs は1 つのコードブロックの、既定の構成とバリアントの木。
    // 関数の名前。
    // 宣言だけの形 (プロトタイプ) も定義も、どちらもここに含める。「実装があるかどうかを問える関数か」を決めるためのものである。組み込み関数はここに載らないので、自然に対象外になる。
    private static HashSet<string> CollectDeclared(IEnumerable<AnalyzedProgram> programs)
    {
        HashSet<string> declared = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram program in programs)
        {
            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                if (declaration is FunctionDeclarationSyntax function
                    && !function.NameToken.IsMissing)
                {
                    declared.Add(function.Name);
                }
            }
        }

        return declared;
    }

    // 名前ごとに「定義がある条件」を求める。
    // programs は1 つのコードブロックの、既定の構成とバリアントの木。
    // condition は出現条件の索引。
    // names は対象の名前。
    // 名前と、その定義がある条件。
    // 取り込んだヘッダの定義も数える。このファイルが宣言だけを書き、定義はヘッダにある形は正しい。
    // 定義が 1 つも無い名前は「決して成り立たない」を持つ。これで「どこにも定義が無い」も同じ判定に載る。
    private static Dictionary<string, SymbolCondition> CollectDefinitionConditions(
        IEnumerable<AnalyzedProgram> programs,
        ConditionMap condition,
        HashSet<string> names)
    {
        Dictionary<string, SymbolCondition> defined = new(StringComparer.Ordinal);

        foreach (string name in names)
        {
            defined[name] = SymbolCondition.Never;
        }

        foreach (AnalyzedProgram program in programs)
        {
            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                if (declaration is not FunctionDeclarationSyntax { IsDefinition: true } function
                    || !names.Contains(function.Name))
                {
                    continue;
                }

                defined[function.Name] = defined[function.Name].Or(condition.GetCondition(function));
            }
        }

        return defined;
    }

    // 検査の対象になるコードブロックを列挙する。
    // 既定の構成と、まとめられなかったシンボルのバリアント。
    // まとめられなかった #ifdef の中の定義はバリアントの木にしか無い。既定の木だけを見ると、その定義を「無い」と数えてしまう。
    private static IEnumerable<AnalyzedProgram> EnumeratePrograms(ShaderCompilation compilation)
        => compilation.Programs.Concat(compilation.SymbolVariants);
}
