using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Glsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>
/// 値が受け取る側の型に収まっているかを検査する (CF0410 / CF0411)。
/// </summary>
/// <remarks>
/// <para>
/// 代入・初期化・<c>return</c> のいずれも「値を受け取る側へ渡す」点で同じであり、
/// 判定も引数の受け渡し (CF0401) と同じ規則で書ける。
/// </para>
/// <para>
/// <b>1 本の木で型が決まる場合、ここでは出現条件を見ない。</b>
/// 代入も <c>return</c> も、その場に書かれている型どうしの話であり、
/// 構成によって変わるのは<b>どの宣言が見えているか</b>だけである。
/// それは型の評価器が既に解いている。
/// </para>
/// <para>
/// 型が決まらなかったときだけ、構成ごとに求め直す (CF0413)。
/// 同じ名前を条件ごとに違う型で宣言していると 1 本の木では型が決まらず、
/// そのままでは成分が落ちる構成があっても何も言えない。
/// </para>
/// </remarks>
internal sealed class ValueConversionAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    /// <inheritdoc/>
    protected override bool AnalyzesGodot => true;



    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    protected override bool AnalyzesWgsl => true;

    /// <summary>値を返さない関数の戻り値の型名。</summary>
    private const string VoidTypeName = "void";

    /// <summary>
    /// 構造体の入れ子をたどる深さの上限。
    /// </summary>
    /// <remarks>
    /// 自分自身を含む構造体は書けないが、解析の途中では循環しうる。
    /// 打ち切っても「数えない」に倒れるだけで、誤検出にはならない。
    /// </remarks>
    private const int MaxStructDepth = 8;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        HlslRuleDescriptors.ValueNotConvertible,
        HlslRuleDescriptors.ReturnNotConvertible,
        HlslRuleDescriptors.MissingReturn,
        HlslRuleDescriptors.InitializerCountMismatch,
        HlslRuleDescriptors.ConditionalTruncation,
    ];

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CompilationUnitSyntax, HashSet<string>> ConstructedTypes = [];

    /// <summary>Slang の、__init を書いた構造体の名前 (ファイルごとに 1 度だけ集める)。</summary>
    private static HashSet<string> SlangConstructedTypes(CompilationUnitSyntax root)
        => ConstructedTypes.GetValue(root, r => [.. r.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
            .Where(s => s.NameToken is not null && s.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == "__init"))
            .Select(s => s.NameToken!.Text)]);

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じコードが Pass ごと・構成ごとに解析されるため、同じ位置を重ねて報告しない。
        // 構成ごとに型を求めて見つけた食い違いは、木をまたいで条件の和をとって 1 件にする。
        // 木の構成を掛け、#error に到達する構成を除くのも、そこで行う (ConditionalReports)。
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();

        // 構造体の波括弧による初期化は、メンバーを平らにして数える。
        // 構成をまたいで集めると、別の構成のメンバー数で数えることになる。
        // 初期化を書いた木と同じ木の宣言だけを見る。
        Dictionary<AnalyzedProgram, ProgramStructs> structsByProgram = [];

        foreach ((DeclarationSyntax declaration, AnalyzedProgram program) in compilation.EnumerateRuleDeclarations())
        {
            if (!structsByProgram.TryGetValue(program, out ProgramStructs? structs))
            {
                structs = structsByProgram[program] = CollectStructs(compilation, program);
            }

            // GLSL の関数の外の変数の初期値 (int a = true; など)。glslang は関数の中と同じく変換を検査する。WGSL の const・override・var も同じ (naga)。
            if ((compilation.IsGlsl || compilation.IsWgsl) && declaration is VariableDeclarationSyntax global && compilation.IsReportable(global))
            {
                AnalyzeInitializers(context, compilation, program, conditions, compilation.GetExpressionTypeBinder(program), global, structs.For(global, conditions), reported);
                continue;
            }

            if (declaration is not FunctionDeclarationSyntax { Body: not null } function)
            {
                continue;
            }

            AnalyzeReturnPaths(context, compilation, program, function, reported);
            AnalyzeFunction(
                context, compilation, program, conditions, compilation.GetExpressionTypeBinder(program), function, structs, reported);
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            // GLSL では、値を返さない経路があっても glslang は通す (返す値は不定)。誤りではなく警告にする。設定で重要度を書けば、そちらが勝つ。
            // Slang も同じく警告にとどめる (slangc 2026.19 の E41010)。
            context.ReportDiagnostic((compilation.IsGlsl || compilation.IsSlang) && diagnostic.Descriptor == HlslRuleDescriptors.MissingReturn
                ? diagnostic.WithSeverity(DiagnosticSeverity.Warning)
                : diagnostic);
        }
    }

    /// <summary>関数 1 つ分を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">関数がある木。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="function">検査する関数。</param>
    /// <param name="structs">このシェーダーが書いた構造体。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void AnalyzeFunction(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        FunctionDeclarationSyntax function,
        ProgramStructs structs,
        ReportedLocations reported)
    {
        foreach (SyntaxNode node in function.DescendantNodesAndSelf())
        {
            if (!compilation.IsReportable((ShaderSyntaxNode)node))
            {
                continue;
            }

            switch (node)
            {
                case VariableDeclarationSyntax declaration:
                    AnalyzeInitializers(context, compilation, program, conditions, binder, declaration, structs.For(declaration, conditions), reported);
                    break;

                case AssignmentExpressionSyntax assignment:
                    AnalyzeAssignment(context, conditions, binder, assignment, reported);
                    break;

                // 関数の中の構造体のメソッドの return は、そのメソッドのもの (外の関数の戻り値とは比べない)。
                case ReturnStatementSyntax statement when ReferenceEquals(statement.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault(), function):
                    AnalyzeReturn(context, conditions, binder, function, statement, reported);
                    break;

                default:
                    break;
            }
        }
    }

    /// <summary>
    /// 値を返さずに終わる経路が無いかを検査する。
    /// </summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">関数がある木。</param>
    /// <param name="function">検査する関数。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <para>
    /// 判定は <see cref="ControlFlow"/> にある。
    /// 知らない形の文は「抜ける」に倒すので、見落とすことはあっても誤って指摘はしない。
    /// </para>
    /// <para>
    /// <b>構成ごとに判定する。</b> 両方の分岐を並べた木には、同時には存在しない文が並んでいる。
    /// <c>#ifdef _B return 1; #endif</c> だけの関数を並べた木のまま見ると、<c>!_B</c> の構成でも返すように見える。
    /// 本体の文の出現条件から構成を列挙し (<see cref="ShaderCompilation.TryEnumerateConfigurations"/>)、
    /// 構成ごとに、その構成に存在する文だけで判定する。列挙できなければ、並べた木のまま判定する。
    /// </para>
    /// </remarks>
    private static void AnalyzeReturnPaths(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax function,
        ReportedLocations reported)
    {
        string returnType = function.ReturnType.Name;

        if (string.Equals(returnType, VoidTypeName, StringComparison.Ordinal)
            || function.Body is not { } body
            || function.NameToken.GetLocation() is not { } location
            || ReachesErrorInside(program, body)
            // Slang の __return_val は戻り値そのもので、書き込めば return を書かなくてよい ([__NonCopyableType] の型を返す関数)。
            || (compilation.IsSlang && body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == "__return_val")))
        {
            return;
        }

        // GLSL で値を返す return が 1 つも無い関数は、glslang が誤りにする (glslang.y の「function does not return a value」)。
        // 経路によらないので、値を返さない経路 (CF0501。GLSL では警告) としてでなく、戻り値の誤り (CF0411) として伝える。
        if (compilation.IsGlsl && !body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any(statement => statement.Expression is not null))
        {
            if (reported.Add(location))
            {
                Report(context, function.Name, returnType, "値を返す return がありません", location);
            }

            return;
        }

        if (FindConfigurationsWithoutReturn(compilation, program, function, body) is not { } missing)
        {
            return;
        }

        // 関数の先頭の条件と木の構成を掛けて報告する。構成ごとの木で見つけたものは、その木の構成のときの話である。
        string name = function.Name;
        reported.AddConditional(
            program,
            function.ReturnType,
            missing,
            HlslRuleDescriptors.MissingReturn,
            location,
            $"{name}\u0001{returnType}",
            when => [name, returnType, when.IsAlways ? string.Empty : $" (構成：{when} のとき)"]);
    }

    /// <summary>この木の展開が、関数の本体の中の <c>#error</c> に到達したかを判定する。</summary>
    /// <param name="program">関数がある木。</param>
    /// <param name="body">関数の本体。</param>
    /// <returns>届いたなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <c>#error</c> に到達した構成はコンパイルできない。その分岐に <c>return</c> が無いのは当たり前である。
    /// <c>#if METHOD == 1 return …; #elif METHOD == 2 return …; #else #error #endif</c> を、値を決めずに読んだ既定の構成で
    /// 「値を返さない経路がある」と報告していた (Unreal の DOFPostfiltering.usf の PostfilterInput)。
    /// </remarks>
    private static bool ReachesErrorInside(AnalyzedProgram program, BlockStatementSyntax body)
    {
        ImmutableArray<Location> errors = program.Tree.PreprocessResult.ReachedErrorDirectives;

        if (errors.IsDefaultOrEmpty || body.GetLocation() is not { } location)
        {
            return false;
        }

        return errors.Any(error => string.Equals(error.FilePath, location.FilePath, StringComparison.OrdinalIgnoreCase)
                                   && location.Span.Start <= error.Span.Start
                                   && error.Span.End <= location.Span.End);
    }

    /// <summary>値を返さずに終わる経路がある構成を求める。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">関数がある木。</param>
    /// <param name="function">関数。関数自身が存在しない構成は数えない。</param>
    /// <param name="body">関数の本体。</param>
    /// <returns>そういう構成の条件。どの構成でも必ず返すなら <see langword="null"/>。</returns>
    private static SymbolCondition? FindConfigurationsWithoutReturn(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax function,
        BlockStatementSyntax body)
    {
        // 構成ごとに判定するのは既定の木だけにする。ノードの出現条件は既定の木を基準にしたもので、
        // バリアントの木 (キーワードをまとめて有効にした木を含む) では、その木に実際にある文にも合わない条件が付きうる。
        // バリアントの木は、それ自身を 1 つの構成として判定する。
        if (!program.EnabledSymbols.IsDefaultOrEmpty)
        {
            return ControlFlow.AlwaysExits(body) ? null : SymbolCondition.Always;
        }

        List<ShaderSyntaxNode> statements = [.. body.DescendantNodesAndSelf().OfType<StatementSyntax>()];

        // 関数がある構成は、関数の先頭 (戻り値の型) の出現条件で代表させる。
        // 出現条件は #if の領域が内側の指令で切れた単位で付くので、関数全体のように複数の切れ目にまたがるノードには付かない。
        // 関数ごと #ifdef _BASE の中にあっても、関数の宣言そのものは「常に」になり、_BASE の無い構成で本体が空に見える。
        ShaderSyntaxNode head = function.ReturnType;

        if (!compilation.TryEnumerateConfigurations([head, .. statements], program, out ImmutableArray<NodeConfiguration> configurations)
            || configurations.Length <= 1)
        {
            // 構成が 1 つしか無いか、列挙できないなら、並べた木のまま判定する。
            return ControlFlow.AlwaysExits(body) ? null : SymbolCondition.Always;
        }

        // 関数自身が #if の中にあれば、関数が存在しない構成は数えない。本体の文が無いのは当たり前である。
        // その木が表さない構成も数えない (ShaderCompilation.GetTreeConfiguration)。
        // 既定の木には、別の構成で形の変わる文が「その構成では無い」という条件付きで並んでいる。
        // その構成の本当の中身は、そのキーワードを有効にしたバリアントの木にある。
        SymbolCondition tree = compilation.GetTreeConfiguration(program);
        configurations = [.. configurations.Where(c => c.Contains(head) && tree.IsSatisfiedBy(c.EnabledSymbols.Contains))];

        if (configurations.IsEmpty)
        {
            return null;
        }

        // 構成を表す条件を作るために、本体の条件に現れるシンボルを集める。
        SortedSet<string> symbols = new(StringComparer.Ordinal);

        foreach (ShaderSyntaxNode statement in statements)
        {
            symbols.UnionWith(compilation.GetEffectiveCondition(statement, program).EnumerateSymbols());
        }

        SymbolCondition missing = SymbolCondition.Never;
        int failed = 0;

        foreach (NodeConfiguration configuration in configurations)
        {
            if (ControlFlow.AlwaysExits(body, configuration.Contains))
            {
                continue;
            }

            failed++;
            SymbolCondition assignment = SymbolCondition.Always;

            foreach (string symbol in symbols)
            {
                assignment = assignment.And(SymbolCondition.Symbol(symbol, configuration.EnabledSymbols.Contains(symbol)));
            }

            missing = missing.Or(assignment);
        }

        return failed == 0
            ? null
            : failed == configurations.Length ? SymbolCondition.Always : compilation.GetConditionMap().Simplify(missing);
    }

    /// <summary>初期化子を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">宣言がある木。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="declaration">検査する宣言。</param>
    /// <param name="structs">このシェーダーが書いた構造体。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void AnalyzeInitializers(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        VariableDeclarationSyntax declaration,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs,
        ReportedLocations reported)
    {
        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
        {
            if (variable.Initializer is not { } initializer)
            {
                continue;
            }

            string target = $"{declaration.Type.Name} の '{variable.Name}'";

            // 波括弧による初期化は、型ではなく要素の個数で見る。
            // GLSL の空の波括弧 (S s = { };) は、すべてを 0 にする初期化である (GL_EXT_null_initializer)。拡張が要るかは別の検査が見る。
            if (initializer is InitializerListExpressionSyntax list)
            {
                // Slang の空の波括弧 (S s = {};) も、既定の値で作る。
                if (list.Elements.IsEmpty && (program.Tree.Language is Shaderlyn.Glsl.GlslLanguageOptions || compilation.IsSlang))
                {
                    continue;
                }

                // Slang の __init を書いた構造体の波括弧は、__init の呼び出しになる。要素の数はフィールドでなく __init の仮引数と比べる (SG0351)。
                if (compilation.IsSlang && SlangConstructedTypes(program.Tree.Root).Contains(declaration.Type.Name))
                {
                    continue;
                }

                // GLSL は波括弧を平らにしない。行列は列ごと、構造体はメンバーごとに、入れ子の波括弧で書く。
                if (binder.TypeSystem is GlslTypeSystem glsl
                    && FindGlslListMismatch(glsl, structs, list, declaration.Type.Name, variable.IsArray ? (variable.ArrayDimensions == 1 && variable.TryGetArrayLength(out int length) ? length : -2) : -1, target, 0) is { } mismatch)
                {
                    // glslang は入れ子の誤りも、宣言の波括弧の位置で報告する。
                    if (list.GetLocation() is { } mismatchLocation && reported.Add(mismatchLocation))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            HlslRuleDescriptors.InitializerCountMismatch, mismatchLocation, mismatch.What, mismatch.Wrote, mismatch.Need, string.Empty));
                    }

                    continue;
                }

                CheckInitializerList(
                    context, compilation, program, binder, list, declaration, variable, structs, target, reported);
                continue;
            }

            // 配列に単一の値を与える形は、規則が違う。踏み込まない。
            if (variable.IsArray)
            {
                continue;
            }

            Check(context, conditions, binder, initializer, declaration.Type.Name, target, reported);
        }
    }

    /// <summary>
    /// GLSL の波括弧の初期化子の形を、型に合わせて入れ子ごとに数える (glslang の convertInitializerList)。
    /// </summary>
    /// <param name="types">GLSL の型の仕組み。</param>
    /// <param name="structs">このシェーダーが書いた構造体。</param>
    /// <param name="list">波括弧の初期化子。</param>
    /// <param name="type">初期化する型の名前。</param>
    /// <param name="arrayLength">配列の大きさ。配列でなければ -1、大きさが分からなければ -2。</param>
    /// <param name="what">報告に出す初期化先の呼び名。</param>
    /// <param name="depth">入れ子の深さ。</param>
    /// <returns>数が合わない波括弧と、その数。合っているか分からなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 配列は要素の数、行列は列の数 (列ごとに入れ子の波括弧か列のベクトル)、ベクトルは成分の数、構造体はメンバーの数だけ書く。
    /// 平らにしては数えない (<c>mat2 m = { 1.0, 0.0, 0.0, 1.0 };</c> は誤り)。型が分からないところは見ない。
    /// </remarks>
    private static (InitializerListExpressionSyntax List, int Wrote, int Need, string What)? FindGlslListMismatch(
        GlslTypeSystem types,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs,
        InitializerListExpressionSyntax list,
        string type,
        int arrayLength,
        string what,
        int depth)
    {
        if (depth > 8 || arrayLength == -2)
        {
            return null;
        }

        ExpressionSyntax[] elements = [.. list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()];

        if (arrayLength >= 0)
        {
            if (elements.Length != arrayLength)
            {
                return (list, elements.Length, arrayLength, what);
            }

            return elements.OfType<InitializerListExpressionSyntax>()
                .Select(element => FindGlslListMismatch(types, structs, element, type, -1, $"{what} の要素", depth + 1))
                .FirstOrDefault(found => found is not null);
        }

        if (types.TryDescribeNumeric(type, out ShaderNumericShape shape))
        {
            switch (shape.Kind)
            {
                // matCxR は C 列 R 行。Rows に列の数、Columns に行の数を持つ。
                case ShaderNumericKind.Matrix:
                    if (elements.Length != shape.Rows)
                    {
                        return (list, elements.Length, shape.Rows, $"{what} の列");
                    }

                    foreach (InitializerListExpressionSyntax column in elements.OfType<InitializerListExpressionSyntax>())
                    {
                        int wrote = column.Elements.Count(e => e.Node is ExpressionSyntax);

                        if (wrote != shape.Columns)
                        {
                            return (column, wrote, shape.Columns, $"{what} の列の成分");
                        }
                    }

                    return null;

                case ShaderNumericKind.Vector:
                    return elements.Length != shape.Rows * shape.Columns ? (list, elements.Length, shape.Rows * shape.Columns, $"{what} の成分") : null;

                default:
                    return null;
            }
        }

        if (!structs.TryGetValue(type, out StructDeclarationSyntax? structure))
        {
            return null;
        }

        (string Type, VariableDeclaratorSyntax Field)[] fields = [.. structure.Fields.SelectMany(f => f.Variables.Select(v => (f.Type.Name, v)))];

        if (elements.Length != fields.Length)
        {
            return (list, elements.Length, fields.Length, $"{what} のメンバー");
        }

        for (int i = 0; i < fields.Length; i++)
        {
            if (elements[i] is InitializerListExpressionSyntax nested)
            {
                VariableDeclaratorSyntax field = fields[i].Field;
                int length = field.IsArray ? (field.ArrayDimensions == 1 && field.TryGetArrayLength(out int n) ? n : -2) : -1;

                if (FindGlslListMismatch(types, structs, nested, fields[i].Type, length, $"{what} のメンバー '{field.Name}'", depth + 1) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 波括弧による初期化の要素の個数を検査する。
    /// </summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">宣言がある木。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="list">検査する初期化子リスト。</param>
    /// <param name="declaration">対象の宣言。</param>
    /// <param name="variable">対象の宣言子。</param>
    /// <param name="structs">このシェーダーが書いた構造体。</param>
    /// <param name="target">報告に出す代入先の呼び名。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <para>
    /// HLSL の波括弧による初期化は、平らにした成分の個数がちょうど一致していなければならない。
    /// 入れ子の波括弧もベクトルも、成分に展開してから数える。
    /// </para>
    /// <para>
    /// <b>構成を仮定して、その構成にあるメンバーと要素だけを数えて比べる。</b>
    /// <c>#ifdef</c> で増えるメンバーは、同じ <c>#ifdef</c> で増える要素と釣り合っていればよい。
    /// 平らに合計すると、条件の付いた分が片側にだけ並んでいるときに食い違って見える。
    /// </para>
    /// <para>
    /// 以前は出現条件の組ごとに突き合わせ、片側にしか無い条件があれば判断しなかった。
    /// <c>float4 c = { 1, 2, 3 #ifdef _A , 4 #endif };</c> は、条件の付いた要素が書いた側にしか無いので、
    /// <c>!_A</c> の構成で 1 個足りないことを見逃していた。
    /// </para>
    /// <para>
    /// 仮定は、その木が表す構成 (<see cref="ShaderCompilation.GetTreeConfiguration"/>) に合うものだけにする。
    /// 同じシンボルの <c>#ifdef</c> でも、メンバーは 1 本の木に並び、要素は構成ごとの展開へ回ることがある。
    /// 展開へ回したシンボルを有効にした構成は、この木には要素が無いだけで、別の木にある。
    /// </para>
    /// </remarks>
    private static void CheckInitializerList(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ExpressionTypeBinder binder,
        InitializerListExpressionSyntax list,
        VariableDeclarationSyntax declaration,
        VariableDeclaratorSyntax variable,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs,
        string target,
        ReportedLocations reported)
    {
        ConditionMap conditions = compilation.GetConditionMap();
        SymbolCondition declared = conditions.GetCondition(declaration);

        if (declared.IsUnknown
            || CountRequiredComponents(compilation.TypeSystem, conditions, binder, declaration, variable, structs) is not { } required
            || CountWrittenComponents(conditions, binder, list) is not { } written
            || list.GetLocation() is not { } location
            || reported.Contains(location))
        {
            return;
        }

        SymbolCondition tree = compilation.GetTreeConfiguration(program);
        SymbolCondition mismatched = SymbolCondition.Never;
        (int Wrote, int Need)? first = null;
        int considered = 0;
        int failed = 0;

        // 配列の長さが値を持つシンボルの値で決まる (条件ごとの定数) なら、値ごとに数えて比べる。
        // 値の条件は仮定で決めてから、残りの記号の組み合わせを数える。数える記号は値ごとの木と同じになる。
        ImmutableArray<SymbolCondition> valueAssumptions =
            binder.EnumerateValueAssumptions(SymbolCondition.Always, [[.. required.Keys.Select(k => new ConstantChoice(k, 0))]]);

        foreach (SymbolCondition? valueAssumption in valueAssumptions.IsEmpty ? [null] : valueAssumptions.Select(a => (SymbolCondition?)a))
        {
            Dictionary<SymbolCondition, int> requiredUnder = valueAssumption is { } fixedValues ? Fix(required, fixedValues) : required;
            Dictionary<SymbolCondition, int> writtenUnder = valueAssumption is { } fixedWritten ? Fix(written, fixedWritten) : written;
            SymbolCondition declaredUnder = valueAssumption is { } fixedDeclared ? ExpressionTypeBinder.FixValues(declared, fixedDeclared) : declared;
            SymbolCondition treeUnder = valueAssumption is { } fixedTree ? ExpressionTypeBinder.FixValues(tree, fixedTree) : tree;

            if (!CountMismatches(requiredUnder, writtenUnder, declaredUnder, treeUnder, valueAssumption ?? SymbolCondition.Always))
            {
                return;
            }
        }

        // Slang は、足りないメンバーと要素を既定の値で埋める (slangc 2026.19)。多すぎるときだけ報告する。
        if (first is not { } counts || (compilation.IsSlang && counts.Wrote < counts.Need))
        {
            return;
        }

        // 宣言がある構成のどれでも食い違うなら、宣言の条件で示す。
        // 構成ごとに複製した文 (条件の巻き上げ) は、どれも同じ位置にあるので、条件が無いとどの複製の話か分からない。
        SymbolCondition shown = conditions.Simplify(failed == considered ? declared : mismatched);
        string where = shown.IsAlways ? string.Empty : $" (構成：{shown} のとき)";

        reported.Add(location);
        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.InitializerCountMismatch, location, target, counts.Wrote, counts.Need, where));

        static int Sum(Dictionary<SymbolCondition, int> counts, HashSet<string> enabled)
            => counts.Where(pair => pair.Key.IsSatisfiedBy(enabled.Contains)).Sum(pair => pair.Value);

        static Dictionary<SymbolCondition, int> Fix(Dictionary<SymbolCondition, int> counts, SymbolCondition assumption)
        {
            Dictionary<SymbolCondition, int> result = [];

            foreach ((SymbolCondition key, int count) in counts)
            {
                SymbolCondition fixedKey = ExpressionTypeBinder.FixValues(key, assumption);

                if (!fixedKey.IsNever)
                {
                    result[fixedKey] = result.GetValueOrDefault(fixedKey) + count;
                }
            }

            return result;
        }

        // 仮定の下で、残りの記号の組み合わせごとに数えて比べる。組み合わせが多すぎて判断できなければ false。
        bool CountMismatches(
            Dictionary<SymbolCondition, int> requiredCounts,
            Dictionary<SymbolCondition, int> writtenCounts,
            SymbolCondition declaredHere,
            SymbolCondition treeHere,
            SymbolCondition assumed)
        {
            SortedSet<string> symbols = new(StringComparer.Ordinal);

            foreach (SymbolCondition condition in requiredCounts.Keys.Concat(writtenCounts.Keys).Append(declaredHere))
            {
                symbols.UnionWith(condition.EnumerateSymbols());
            }

            // 組み合わせが多すぎるときは判断しない。
            if (symbols.Count > ShaderCompilation.MaxConfigurationSymbols)
            {
                return false;
            }

            string[] ordered = [.. symbols];

            for (int mask = 0; mask < 1 << ordered.Length; mask++)
            {
                HashSet<string> enabled = new(StringComparer.Ordinal);
                SymbolCondition assignment = SymbolCondition.Always;

                for (int i = 0; i < ordered.Length; i++)
                {
                    bool on = (mask & (1 << i)) != 0;

                    if (on)
                    {
                        enabled.Add(ordered[i]);
                    }

                    assignment = assignment.And(SymbolCondition.Symbol(ordered[i], on));
                }

                // 宣言そのものが無い構成と、この木が表さない構成は数えない。
                if (!declaredHere.IsSatisfiedBy(enabled.Contains) || !conditions.IsPossible(assignment.And(treeHere).And(assumed)))
                {
                    continue;
                }

                int need = Sum(requiredCounts, enabled);
                int wrote = Sum(writtenCounts, enabled);
                considered++;

                if (need != wrote)
                {
                    first ??= (wrote, need);
                    failed++;
                    mismatched = mismatched.Or(assignment.And(assumed));
                }
            }

            return true;
        }
    }

    /// <summary>
    /// 代入先が必要とする成分の個数を求める。
    /// </summary>
    /// <param name="types">型を尋ねる先。</param>
    /// <param name="conditions">ノードの出現条件。</param>
    /// <param name="binder">配列の長さを構成ごとに求める仕組み。</param>
    /// <param name="declaration">対象の宣言。</param>
    /// <param name="variable">対象の宣言子。</param>
    /// <param name="structs">このシェーダーが書いた構造体。</param>
    /// <returns>出現条件ごとの必要な個数。求められない場合は <see langword="null"/>。</returns>
    private static Dictionary<SymbolCondition, int>? CountRequiredComponents(
        ShaderTypeSystem types,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        VariableDeclarationSyntax declaration,
        VariableDeclaratorSyntax variable,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs)
    {
        if (CountElementComponents(types, conditions, binder, declaration.Type.Name, structs) is not { } perElement)
        {
            return null;
        }

        if (!variable.IsArray)
        {
            return perElement;
        }

        // 長さは構成ごとに求める (条件ごとの定数。ExpressionTypeBinder.GetArrayLengths)。値の条件は個数の条件に掛ける。
        if (binder.GetArrayLengths(variable) is not { IsEmpty: false } lengths)
        {
            return null;
        }

        return Multiply(conditions, perElement, lengths);
    }

    /// <summary>条件ごとの個数に、構成ごとの長さを掛ける。成り立たない組み合わせは除く。</summary>
    /// <param name="conditions">ノードの出現条件。</param>
    /// <param name="counts">条件ごとの個数。</param>
    /// <param name="lengths">構成ごとの長さ。</param>
    /// <returns>掛けた個数。</returns>
    private static Dictionary<SymbolCondition, int> Multiply(ConditionMap conditions, Dictionary<SymbolCondition, int> counts, ImmutableArray<ConstantChoice> lengths)
    {
        Dictionary<SymbolCondition, int> result = [];

        foreach ((SymbolCondition condition, int count) in counts)
        {
            foreach (ConstantChoice length in lengths)
            {
                SymbolCondition both = condition.And(length.Condition);

                if (both.IsAlways || both.IsUnknown || conditions.IsPossible(both))
                {
                    result[both] = result.GetValueOrDefault(both) + (count * (int)length.Value);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 要素 1 つ分の成分の個数を求める。
    /// </summary>
    /// <param name="types">型を尋ねる先。</param>
    /// <param name="conditions">ノードの出現条件。</param>
    /// <param name="binder">配列の長さを構成ごとに求める仕組み。</param>
    /// <param name="typeName">要素の型名。</param>
    /// <param name="structs">このシェーダーが書いた構造体。</param>
    /// <returns>出現条件ごとの個数。求められない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <b>構造体はメンバーを平らにして数える。</b>
    /// HLSL の波括弧による初期化は、構造体でも成分の個数がちょうど一致していなければならない。
    /// 入れ子の構造体もたどる。たどれない型が 1 つでもあれば数えない。
    /// </remarks>
    private static Dictionary<SymbolCondition, int>? CountElementComponents(
        ShaderTypeSystem types,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        string typeName,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs)
        => CountElementComponents(types, conditions, binder, typeName, structs, depth: 0);

    /// <summary>構造体の入れ子をたどりながら成分を数える。</summary>
    /// <param name="types">型を尋ねる先。</param>
    /// <param name="conditions">ノードの出現条件。</param>
    /// <param name="binder">配列の長さを構成ごとに求める仕組み。</param>
    /// <param name="typeName">要素の型名。</param>
    /// <param name="structs">このシェーダーが書いた構造体。</param>
    /// <param name="depth">たどった深さ。</param>
    /// <returns>出現条件ごとの個数。求められない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 自分自身を含む構造体は書けないが、解析の途中では循環しうる。深さで打ち切る。
    /// </para>
    /// <para>
    /// <b>条件ごとに分けて数える。</b>
    /// <c>#ifdef</c> で増えるメンバーは、同じ条件で増える初期化の要素と釣り合っていればよい。
    /// 合計して比べると、条件付きの分が片側にしか並んでいないときに食い違って見える。
    /// </para>
    /// </remarks>
    private static Dictionary<SymbolCondition, int>? CountElementComponents(
        ShaderTypeSystem types,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        string typeName,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs,
        int depth)
    {
        Dictionary<SymbolCondition, int> counts = [];

        if (types.TryDescribeNumeric(typeName, out ShaderNumericShape shape))
        {
            counts[SymbolCondition.Always] = shape.Rows * shape.Columns;
            return counts;
        }

        if (depth >= MaxStructDepth || !structs.TryGetValue(typeName, out StructDeclarationSyntax? structure))
        {
            return null;
        }

        // 継承した基底 (struct D : B) のフィールドが先に並ぶ。基底を数えられなければ、この構造体も数えない。
        if (structure.BaseTypeName is { } baseName)
        {
            if (CountElementComponents(types, conditions, binder, baseName, structs, depth + 1) is not { } inherited)
            {
                return null;
            }

            foreach ((SymbolCondition inner, int components) in inherited)
            {
                counts[inner] = counts.GetValueOrDefault(inner) + components;
            }
        }

        foreach (VariableDeclarationSyntax field in structure.Fields)
        {
            SymbolCondition condition = conditions.GetCondition(field);

            // 条件を追えなかったメンバーがあれば、この構造体は数えない。
            if (condition.IsUnknown)
            {
                return null;
            }

            if (CountElementComponents(types, conditions, binder, field.Type.Name, structs, depth + 1) is not { } perMember)
            {
                return null;
            }

            foreach (VariableDeclaratorSyntax member in field.Variables)
            {
                // 長さは構成ごとに求める (条件ごとの定数)。値の条件は個数の条件に掛ける。
                ImmutableArray<ConstantChoice> lengths = member.IsArray
                    ? binder.GetArrayLengths(member)
                    : [new ConstantChoice(SymbolCondition.Always, 1)];

                if (lengths.IsEmpty)
                {
                    return null;
                }

                foreach ((SymbolCondition inner, int components) in Multiply(conditions, perMember, lengths))
                {
                    SymbolCondition combined = condition.And(inner);
                    counts[combined] = counts.GetValueOrDefault(combined) + components;
                }
            }
        }

        return counts;
    }

    /// <summary>
    /// 波括弧の中に書かれた成分の個数を数える。
    /// </summary>
    /// <param name="conditions">ノードの出現条件。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="list">対象の初期化子リスト。</param>
    /// <returns>出現条件ごとの個数。1 つでも型が分からない要素があれば <see langword="null"/>。</returns>
    /// <remarks>代入先のメンバーと同じく、条件ごとに分けて数える。</remarks>
    private static Dictionary<SymbolCondition, int>? CountWrittenComponents(
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        InitializerListExpressionSyntax list)
    {
        Dictionary<SymbolCondition, int> counts = [];

        foreach (ShaderNodeOrTokenEntry item in list.Elements)
        {
            if (item.Node is not ExpressionSyntax element)
            {
                // 区切りのカンマ。
                continue;
            }

            SymbolCondition condition = conditions.GetCondition(element);

            // 条件を追えなかった要素があれば、この初期化は数えない。
            if (condition.IsUnknown)
            {
                return null;
            }

            if (element is InitializerListExpressionSyntax nested)
            {
                if (CountWrittenComponents(conditions, binder, nested) is not { } inner)
                {
                    return null;
                }

                foreach ((SymbolCondition innerCondition, int components) in inner)
                {
                    SymbolCondition combined = condition.And(innerCondition);
                    counts[combined] = counts.GetValueOrDefault(combined) + components;
                }

                continue;
            }

            if (binder.CountComponents(element) is not { } written)
            {
                return null;
            }

            counts[condition] = counts.GetValueOrDefault(condition) + written;
        }

        return counts;
    }

    /// <summary>代入を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="assignment">検査する代入。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <para>
    /// 複合代入 (<c>+=</c> など) も、右辺を左辺の型へ変換してから演算する。
    /// 判定は単純代入と同じでよい。
    /// ただし右辺がスカラーなら各成分に配られ、GLSL の <c>*=</c> の右辺の行列は行列の積になるので、変換の判定をしない
    /// (<see cref="IsDistributedOperand"/>)。GLSL はスカラーをベクトルへ変換しないので、単純代入と同じ判定では誤りになる。
    /// </para>
    /// <para>
    /// <b>代入先の型が構成によって変わるなら、構成ごとに両辺の型を求めて判定する。</b>
    /// 以前は代入先の型が決まらないと、そこで検査をやめていた。
    /// <c>#if _A</c> で <c>float a</c>、<c>#elif _B</c> で <c>float3 a</c> と宣言した名前へ
    /// <c>a = float4(...)</c> と代入すると、どちらの構成でも成分が落ちるのに何も報告しなかった。
    /// </para>
    /// </remarks>
    private static void AnalyzeAssignment(
        SyntaxTreeAnalysisContext context,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        AssignmentExpressionSyntax assignment,
        ReportedLocations reported)
    {
        if (IsDistributedOperand(binder, assignment))
        {
            return;
        }

        if (binder.GetEvaluatorFor(assignment).Evaluate(assignment.Left) is not { } targetType)
        {
            AnalyzeAssignmentByConfiguration(context, conditions, binder, assignment, reported);
            return;
        }

        Check(context, conditions, binder, assignment.Right, targetType, targetType, reported);
    }

    /// <summary>複合代入の右辺が、左辺の型へ変換されずに演算されるものかを判定する。</summary>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="assignment">代入。</param>
    /// <returns>右辺がスカラー (<c>v *= 2.0</c>) か、GLSL の <c>*=</c> の右辺が行列 (<c>v *= m</c>) なら <see langword="true"/>。</returns>
    /// <remarks>HLSL ではスカラーはどの数値型にも変換できるので、判定を飛ばしても結果は変わらない。</remarks>
    private static bool IsDistributedOperand(ExpressionTypeBinder binder, AssignmentExpressionSyntax assignment)
    {
        if (assignment.OperatorToken.Kind == ShaderSyntaxKind.EqualsToken
            || !binder.TypeSystem.TryDescribeNumeric(binder.GetEvaluatorFor(assignment).Evaluate(assignment.Right), out ShaderNumericShape right))
        {
            return false;
        }

        return right.Kind == ShaderNumericKind.Scalar
               || (right.Kind == ShaderNumericKind.Matrix
                   && assignment.OperatorToken.Kind == ShaderSyntaxKind.AsteriskEqualsToken
                   && binder.TypeSystem.MultipliesMatricesAlgebraically);
    }

    /// <summary>代入先の型が構成によって変わる代入を、構成ごとに検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="assignment">検査する代入。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <para>
    /// <b>仮定は両辺をまとめて立てる。</b>
    /// 左辺だけで仮定を立てると右辺の型が決まらないことがあり、
    /// 別々に立てると、同時には成り立たない構成どうしの型を比べることになる。
    /// </para>
    /// <para>
    /// 渡せない構成を、値が落ちる構成より先に報告する。
    /// 渡せない構成はコンパイルに失敗するので、警告の陰に隠してはならない。
    /// どの仮定でも両辺の型が決まらなければ、何も報告しない。
    /// </para>
    /// </remarks>
    private static void AnalyzeAssignmentByConfiguration(
        SyntaxTreeAnalysisContext context,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        AssignmentExpressionSyntax assignment,
        ReportedLocations reported)
    {
        if (assignment.Right.GetLocation() is not { } location)
        {
            return;
        }

        (SymbolCondition Assumption, string Target, string Value)? truncating = null;

        foreach (SymbolCondition assumption in binder.EnumerateAssumptions(
                     assignment, [assignment.Left, assignment.Right], conditions))
        {
            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(assignment, assumption, conditions);

            if (evaluator.Evaluate(assignment.Left) is not { } targetType
                || evaluator.Evaluate(assignment.Right) is not { } valueType)
            {
                continue;
            }

            if (!IsConvertibleAt(binder, valueType, targetType, assignment))
            {
                reported.AddConditional(
                    binder.Program,
                    assignment,
                    assumption,
                    HlslRuleDescriptors.ValueNotConvertible,
                    location,
                    $"{targetType}\u0001{valueType}",
                    when => [targetType, valueType, when.IsAlways ? string.Empty : $"構成：{when} のとき、代入先は {targetType} です。"],
                    withTreeConfiguration: false);

                return;
            }

            if (truncating is null && binder.TypeSystem.IsTruncating(valueType, targetType))
            {
                truncating = (assumption, targetType, valueType);
            }
        }

        if (truncating is { } finding)
        {
            string value = DescribeValue(assignment.Right);
            reported.AddConditional(
                binder.Program,
                assignment,
                finding.Assumption,
                HlslRuleDescriptors.ConditionalTruncation,
                location,
                $"{value}\u0001{finding.Value}\u0001{finding.Target}",
                when => [DescribeAssumption(when), value, finding.Value, $"代入先の {finding.Target}"],
                withTreeConfiguration: false);
        }
    }

    /// <summary>
    /// 暗黙に変換できるか。ES の GL_EXT_shader_implicit_conversions に頼る変換は、その位置で拡張が有効かも見る
    /// (型の体系はファイルのどこかで有効にした拡張で決まるので、#extension … : disable の後ろの位置をここで確かめる)。
    /// </summary>
    private static bool IsConvertibleAt(ExpressionTypeBinder binder, string? valueType, string? targetType, ShaderSyntaxNode at)
        => binder.TypeSystem.IsConvertible(valueType, targetType)
           && !(binder.TypeSystem is GlslTypeSystem glsl && glsl.NeedsImplicitConversionsExtension(valueType, targetType)
                && at.DescendantTokens().FirstOrDefault() is { } token
                && !new Glsl.GlslExtensionTimeline(binder.Program.Tree).IsOn("GL_EXT_shader_implicit_conversions", token));

    /// <summary>値が受け取る側に収まっているかを確かめ、収まらなければ報告する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="value">渡している値。</param>
    /// <param name="targetType">受け取る側の型名。</param>
    /// <param name="target">報告に出す受け取る側の呼び名。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void Check(
        SyntaxTreeAnalysisContext context,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        ExpressionSyntax value,
        string targetType,
        string target,
        ReportedLocations reported)
    {
        if (value.GetLocation() is not { } location)
        {
            return;
        }

        if (binder.GetEvaluatorFor(value).Evaluate(value) is not { } valueType)
        {
            if (FindByConfiguration(conditions, binder, value, targetType) is { } finding)
            {
                string shown = DescribeValue(value);

                if (finding.Convertible)
                {
                    reported.AddConditional(
                        binder.Program,
                        value,
                        finding.Assumption,
                        HlslRuleDescriptors.ConditionalTruncation,
                        location,
                        $"{shown}\u0001{finding.ValueType}\u0001{target}",
                        when => [DescribeAssumption(when), shown, finding.ValueType, target],
                        withTreeConfiguration: false);
                }
                else
                {
                    reported.AddConditional(
                        binder.Program,
                        value,
                        finding.Assumption,
                        HlslRuleDescriptors.ValueNotConvertible,
                        location,
                        $"{target}\u0001{finding.ValueType}",
                        when => [target, finding.ValueType, DescribeNote(finding with { Assumption = when })],
                        withTreeConfiguration: false);
                }
            }

            return;
        }

        if (IsConvertibleAt(binder, valueType, targetType, value))
        {
            return;
        }

        // 定義ごとに複製した文・関数の中なら、その複製の構成のときの誤りである。構成を添えて、複製をまたいで条件の和をとる。
        if (conditions.GetCopyCondition(value) is not null)
        {
            reported.AddConditional(
                binder.Program,
                value,
                SymbolCondition.Always,
                HlslRuleDescriptors.ValueNotConvertible,
                location,
                $"{target}\u0001{valueType}",
                when => [target, valueType, DescribeNote(new ConfigurationFinding(when, valueType, Convertible: false))]);
            return;
        }

        if (!reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.ValueNotConvertible, location, target, valueType, string.Empty));
    }

    /// <summary>構成ごとに型を求めて見つけた食い違い 1 件。</summary>
    /// <param name="Assumption">その食い違いが起きる構成。</param>
    /// <param name="ValueType">その構成での値の型。</param>
    /// <param name="Convertible">
    /// 渡せはするかどうか。<see langword="true"/> なら成分が落ちるだけ (CF0413)、
    /// <see langword="false"/> なら渡せない (CF0410 / CF0411)。
    /// </param>
    private readonly record struct ConfigurationFinding(
        SymbolCondition Assumption,
        string ValueType,
        bool Convertible);

    /// <summary>
    /// 構成ごとに型を求め、受け取る側と噛み合わない構成を探す。
    /// </summary>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="value">渡している値。</param>
    /// <param name="targetType">受け取る側の型名。</param>
    /// <returns>見つかった食い違い。どの構成でも噛み合っていれば <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>渡せない構成を、値が落ちる構成より先に返す。</b>
    /// 渡せない構成はコンパイルに失敗する。
    /// 値が落ちるだけの構成を先に報告すると、より重い誤りが警告の陰に隠れる。
    /// </para>
    /// <para>
    /// 見つけるのは 1 件だけである。
    /// 同じ 1 か所について構成の数だけ並べても、直し方は変わらない。
    /// </para>
    /// </remarks>
    private static ConfigurationFinding? FindByConfiguration(
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        ExpressionSyntax value,
        string targetType)
    {
        ConfigurationFinding? truncating = null;

        foreach (SymbolCondition assumption in binder.EnumerateAssumptions(value, value, conditions))
        {
            if (binder.GetEvaluatorFor(value, assumption, conditions).Evaluate(value) is not { } valueType)
            {
                continue;
            }

            if (!IsConvertibleAt(binder, valueType, targetType, value))
            {
                return new ConfigurationFinding(assumption, valueType, Convertible: false);
            }

            if (truncating is null && binder.TypeSystem.IsTruncating(valueType, targetType))
            {
                truncating = new ConfigurationFinding(assumption, valueType, Convertible: true);
            }
        }

        return truncating;
    }

    /// <summary>構成を文言にする。</summary>
    /// <param name="assumption">対象の構成。</param>
    /// <returns>画面に出す文字列。</returns>
    private static string DescribeAssumption(SymbolCondition assumption)
        => assumption.IsAlways ? "どの構成でも" : $"構成：{assumption} のとき";

    /// <summary>渡している値を文言にする。</summary>
    /// <param name="value">対象の値。</param>
    /// <returns>画面に出す文字列。</returns>
    /// <remarks>
    /// 長い式をそのまま載せると読めなくなる。名前で指せるときだけ名前を出す。
    /// </remarks>
    private static string DescribeValue(ExpressionSyntax value)
        => value is IdentifierExpressionSyntax identifier ? $"'{identifier.Name}'" : "この値";

    /// <summary>
    /// 「どの構成でそうなるか」の注記を作る。
    /// </summary>
    /// <param name="finding">対象の食い違い。</param>
    /// <returns>注記。構成を選ぶまでもない場合は空。</returns>
    /// <remarks>
    /// <b>文言を変えてはならない。</b>
    /// 並べる経路と並べない経路の指摘を突き合わせるテストが、
    /// この形の一文を注記として取り除いてから比べている
    /// (<c>BothBranchConsistencyTests.WithoutAssumptionNote</c>)。
    /// 構成ごとに展開した経路では、その構成の型がそのまま決まるので注記が付かない。
    /// </remarks>
    private static string DescribeNote(ConfigurationFinding finding)
        => finding.Assumption.IsAlways
            ? string.Empty
            : $"構成：{finding.Assumption} のとき、この式は {finding.ValueType} です。";

    /// <summary><c>return</c> を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="function">囲んでいる関数。</param>
    /// <param name="statement">検査する <c>return</c>。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void AnalyzeReturn(
        SyntaxTreeAnalysisContext context,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        FunctionDeclarationSyntax function,
        ReturnStatementSyntax statement,
        ReportedLocations reported)
    {
        string returnType = function.ReturnType.Name;
        bool isVoid = string.Equals(returnType, VoidTypeName, StringComparison.Ordinal);

        if (statement.GetLocation() is not { } location)
        {
            return;
        }

        if (statement.Expression is not { } value)
        {
            // 値を返す関数が、値なしで return している。
            if (!isVoid && reported.Add(location))
            {
                Report(context, function.Name, returnType, "値を返していません", location);
            }

            return;
        }

        if (isVoid)
        {
            // Slang は、void の関数から void の式を返せる (return f();)。値の型が分からないときも報告しない。
            if (binder.TypeSystem is SlangTypeSystem
                && binder.GetEvaluatorFor(value).Evaluate(value) is null or VoidTypeName)
            {
                return;
            }

            if (reported.Add(location))
            {
                Report(context, function.Name, returnType, "値を返しています", location);
            }

            return;
        }

        if (binder.GetEvaluatorFor(value).Evaluate(value) is not { } valueType)
        {
            // 1 本の木で型が決まらないなら、構成ごとに求め直す。
            AnalyzeReturnByConfiguration(
                context, conditions, binder, function, value, returnType, location, reported);
            return;
        }

        if (IsConvertibleAt(binder, valueType, returnType, value) && !IsGlslOpaqueMismatch(binder.TypeSystem, valueType, returnType)
            || !reported.Add(location))
        {
            return;
        }

        Report(context, function.Name, returnType, $"{valueType} を返しています", location);
    }

    /// <summary>
    /// GLSL で、片方が数でない組み込みの型 (サンプラー・イメージ・<c>atomic_uint</c> など) の、違う型どうしか。
    /// </summary>
    /// <param name="types">型の体系。</param>
    /// <param name="valueType">値の型。</param>
    /// <param name="targetType">受け取る側の型。</param>
    /// <returns>違う型どうしなら <see langword="true"/>。</returns>
    /// <remarks>
    /// glslang の暗黙の変換は数の型どうしだけで、これらの型は同じ型にしか渡せない (<c>handleReturnValue</c> の「type does not match, or is not convertible to」)。
    /// 型の体系の <see cref="ShaderTypeSystem.IsConvertible(string?, string?, bool)"/> は、数でない型を分からないものとして通す。
    /// </remarks>
    private static bool IsGlslOpaqueMismatch(ShaderTypeSystem types, string valueType, string targetType)
        => types is GlslTypeSystem
           && !string.Equals(valueType, targetType, StringComparison.Ordinal)
           && (IsOpaque(valueType) || IsOpaque(targetType));

    /// <summary>GLSL の組み込みの、サンプラー・イメージ・テクスチャ・<c>subpassInput</c>・<c>atomic_uint</c> の型の名前か。</summary>
    /// <param name="name">型の名前。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
    private static bool IsOpaque(string name)
        => GlslKeywords.IsBuiltInType(name)
           && (name == "atomic_uint" || name.Contains("sampler", StringComparison.Ordinal) || name.Contains("image", StringComparison.Ordinal)
               || name.Contains("texture", StringComparison.Ordinal) || name.Contains("subpassInput", StringComparison.Ordinal));

    /// <summary>
    /// 型が構成によって変わる <c>return</c> を検査する。
    /// </summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="function">囲んでいる関数。</param>
    /// <param name="value">返している値。</param>
    /// <param name="returnType">戻り値の型。</param>
    /// <param name="location"><c>return</c> の位置。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <b>渡せない構成は、1 本の木で型が決まる場合と同じ位置に報告する。</b>
    /// 構成ごとに展開した経路では同じ誤りが <c>return</c> の位置に出る。
    /// 位置がずれると、並べる経路と並べない経路の突き合わせで別の指摘に見える
    /// (<c>BothBranchConsistencyTests</c>)。
    /// 成分が落ちるだけの構成 (CF0413) は、
    /// どの構成でも展開した経路には出ないので式の位置を指す。
    /// </remarks>
    private static void AnalyzeReturnByConfiguration(
        SyntaxTreeAnalysisContext context,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        FunctionDeclarationSyntax function,
        ExpressionSyntax value,
        string returnType,
        Location location,
        ReportedLocations reported)
    {
        if (FindByConfiguration(conditions, binder, value, returnType) is not { } finding)
        {
            return;
        }

        if (!finding.Convertible)
        {
            string name = function.Name;
            reported.AddConditional(
                binder.Program,
                value,
                finding.Assumption,
                HlslRuleDescriptors.ReturnNotConvertible,
                location,
                $"{name}\u0001{returnType}\u0001{finding.ValueType}",
                when => [name, returnType, $"{finding.ValueType} を返しています", DescribeNote(finding with { Assumption = when })],
                withTreeConfiguration: false);

            return;
        }

        if (value.GetLocation() is { } valueLocation)
        {
            string shown = DescribeValue(value);
            reported.AddConditional(
                binder.Program,
                value,
                finding.Assumption,
                HlslRuleDescriptors.ConditionalTruncation,
                valueLocation,
                $"{shown}\u0001{finding.ValueType}\u0001{returnType}",
                when => [DescribeAssumption(when), shown, finding.ValueType, $"戻り値の {returnType}"],
                withTreeConfiguration: false);
        }
    }

    /// <summary><c>return</c> の食い違いを報告する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="returnType">戻り値の型。</param>
    /// <param name="reason">食い違いの中身。</param>
    /// <param name="location">報告位置。</param>
    /// <param name="note">「どの構成でそうなるか」の注記。構成によらない場合は空。</param>
    private static void Report(
        SyntaxTreeAnalysisContext context,
        string name,
        string returnType,
        string reason,
        Location location,
        string note = "")
        => context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.ReturnNotConvertible, location, name, returnType, reason, note));

    /// <summary>
    /// このシェーダーが書いた構造体を、名前で引けるように集める。
    /// </summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">対象のコードブロック。</param>
    /// <returns>構造体の名前と、その宣言。</returns>
    /// <remarks>
    /// <para>
    /// 取り込んだヘッダの構造体は入れない。
    /// ヘッダの構造体を波括弧で初期化する書き方は、指摘しても直しようがない。
    /// </para>
    /// <para>
    /// <b>1 つの構成の中だけで集める。</b>
    /// 構成をまたいで集めると、メンバーが条件付きの構造体で、
    /// 別の構成のメンバー数を使って数えることになる。
    /// <c>#ifdef</c> で増えるメンバーと、同じ <c>#ifdef</c> で増える初期化の要素は、
    /// どの構成でも釣り合っているのに食い違って見える。
    /// </para>
    /// </remarks>
    private static ProgramStructs CollectStructs(
        ShaderCompilation compilation,
        AnalyzedProgram program)
    {
        Dictionary<string, StructDeclarationSyntax> structs = new(StringComparer.Ordinal);
        Dictionary<string, List<StructDeclarationSyntax>> copies = new(StringComparer.Ordinal);

        foreach (StructDeclarationSyntax structure in program.Structs)
        {
            if (structure.Name.Length > 0 && compilation.IsReportable(structure))
            {
                if (structs.TryGetValue(structure.Name, out StructDeclarationSyntax? earlier))
                {
                    if (!copies.TryGetValue(structure.Name, out List<StructDeclarationSyntax>? list))
                    {
                        list = [earlier];
                        copies[structure.Name] = list;
                    }

                    list.Add(structure);
                }

                structs[structure.Name] = structure;
            }
        }

        return new ProgramStructs(structs, copies);
    }

    /// <summary>1 本の木の構造体。</summary>
    /// <param name="Named">名前ごとの、後に現れた宣言。</param>
    /// <param name="Copies">同じ名前の宣言が 2 つ以上ある構造体の、現れた順の宣言。</param>
    /// <remarks>
    /// <b>同じ名前の構造体が、条件の違う写しとして 1 本の木に並ぶことがある。</b>
    /// 両方の分岐を並べた木には、同じヘッダが分岐ごとに現れることがある。
    /// HDRP の Unlit.shader では、ACES.hlsl の構造体 <c>SegmentedSplineParams_c9</c> とその変数の初期化が、「常に」の写しと <c>!DEBUG_DISPLAY</c> の写しとして現れる。
    /// 名前で 1 つだけ覚えると、<c>DEBUG_DISPLAY</c> の初期化を <c>!DEBUG_DISPLAY</c> の写しのメンバーで数え、
    /// 要素が多すぎると報告していた (CF0412)。
    /// </remarks>
    private sealed record ProgramStructs(
        Dictionary<string, StructDeclarationSyntax> Named,
        Dictionary<string, List<StructDeclarationSyntax>> Copies)
    {
        /// <summary>宣言と同時に存在しうる構造体の宣言を、名前で引けるようにする。</summary>
        /// <param name="declaration">初期化を書いた宣言。</param>
        /// <param name="conditions">出現条件の索引。</param>
        /// <returns>名前から構造体の宣言への表。</returns>
        /// <remarks>
        /// 写しのうち、宣言があるどの構成にも存在するもの (宣言の条件を包むもの) の最後を選ぶ。
        /// 無ければ、宣言と同時に存在しうるものの最後を選ぶ。どれも存在しえなければ、後に現れた宣言のまま。
        /// 2 度目の取り込みを飛ばしたヘッダ (<c>#pragma once</c> かインクルードガード) の中の写しは、2 度目の条件を足すので、後の写しと条件が重なることがある
        /// (Unlit.shader の ACES.hlsl)。重なるだけの写しを選ぶと、包まない構成でメンバーが無いことになる。
        /// </remarks>
        public IReadOnlyDictionary<string, StructDeclarationSyntax> For(VariableDeclarationSyntax declaration, ConditionMap conditions)
        {
            if (Copies.Count == 0)
            {
                return Named;
            }

            SymbolCondition declared = conditions.GetCondition(declaration);

            if (declared.IsUnknown)
            {
                return Named;
            }

            // 宣言の条件が同じなら、選ぶ写しも同じである。写しの条件も 1 度だけ求める。
            // 宣言ごとにすべての写しの条件を引き直すと、Unreal の頂点ファクトリを並べた木では、このルールの時間の 2 割になっていた。
            if (_chosen.TryGetValue(declared, out IReadOnlyDictionary<string, StructDeclarationSyntax>? remembered))
            {
                return remembered;
            }

            Dictionary<string, StructDeclarationSyntax> chosen = new(Named, StringComparer.Ordinal);

            foreach ((string name, List<StructDeclarationSyntax> list) in Copies)
            {
                List<(StructDeclarationSyntax Structure, SymbolCondition Present)> known =
                [
                    .. list
                        .Select(structure => (Structure: structure, Present: PresentCondition(structure, conditions)))
                        .Where(copy => !copy.Present.IsUnknown && conditions.IsPossible(copy.Present.And(declared))),
                ];

                if (known.FindLast(copy => !conditions.IsPossible(declared.And(copy.Present.Negate()))) is { Structure: not null } covering)
                {
                    chosen[name] = covering.Structure;
                }
                else if (known.Count > 0)
                {
                    chosen[name] = known[^1].Structure;
                }
            }

            _chosen[declared] = chosen;
            return chosen;
        }

        /// <summary>宣言の条件ごとの、選んだ写し (<see cref="For"/>)。</summary>
        private readonly Dictionary<SymbolCondition, IReadOnlyDictionary<string, StructDeclarationSyntax>> _chosen = [];

        /// <summary>写しの出現条件。</summary>
        private readonly Dictionary<StructDeclarationSyntax, SymbolCondition> _present = new(ReferenceEqualityComparer.Instance);

        /// <summary>写しの出現条件を、1 度だけ求める。</summary>
        private SymbolCondition PresentCondition(StructDeclarationSyntax structure, ConditionMap conditions)
        {
            if (!_present.TryGetValue(structure, out SymbolCondition present))
            {
                present = conditions.GetCondition(structure);
                _present[structure] = present;
            }

            return present;
        }
    }

}
