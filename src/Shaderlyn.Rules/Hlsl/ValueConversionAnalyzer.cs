using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Glsl.Parsing;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Slang;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>代入・初期化・戻り値の型変換を検査する。</summary>
/// <remarks>単一の構文木で型を特定できない場合は、構成ごとに型を評価する。</remarks>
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

    /// <summary>解析中は構造体の参照が循環しうるため、深さの上限で成分数の集計を打ち切る。</summary>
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
        // 同じ位置の条件付き診断は、Pass や構成をまたいで統合する。
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();

        Dictionary<AnalyzedProgram, ProgramStructs> structsByProgram = [];
        FxcReachability fxc = new(compilation);
        Dictionary<(AnalyzedProgram, HlslCompiler), HlslReturnFlow> flows = [];

        foreach ((DeclarationSyntax declaration, AnalyzedProgram program) in compilation.EnumerateRuleDeclarations())
        {
            if (!structsByProgram.TryGetValue(program, out ProgramStructs? structs))
            {
                structs = structsByProgram[program] = CollectStructs(compilation, program);
            }

            // glslang と naga は、関数外の初期化子にも型変換を検査する。
            if ((compilation.IsGlsl || compilation.IsWgsl) && declaration is VariableDeclarationSyntax global && compilation.IsReportable(global))
            {
                AnalyzeInitializers(context, compilation, program, conditions, compilation.GetExpressionTypeBinder(program), global, structs.For(global, conditions), reported);
                continue;
            }

            // HLSL と Slang は、関数の外の変数の初期化子 (Slang はフィールドも) と既定の引数にも、関数の中と同じ型変換を検査する。
            if (compilation.IsSlang || program.Tree.Language is HlslLanguageOptions)
            {
                AnalyzeOutsideFunctions(context, compilation, program, conditions, declaration, structs, reported);
            }

            foreach (FunctionDeclarationSyntax function in FunctionsIn(declaration, program))
            {
                // FXC は、エントリポイントから届かない関数の値を返さない経路を誤りにしない (DXC は誤りにする)。
                if (fxc.IsCompiled(program, function))
                {
                    AnalyzeReturnPaths(context, compilation, program, function, flows, reported);
                }

                AnalyzeFunction(
                    context, compilation, program, conditions, compilation.GetExpressionTypeBinder(program), function, structs, reported);
            }
        }

        HashSet<(string, int)> rejected = compilation.Environment is Shaderlyn.Semantics.Environments.SlangEnvironment { Target: "spirv" or "glsl" or "wgsl" }
            ? [.. compilation.Programs.SelectMany(p => FindCalledFunctions(compilation, p)).Select(f => f.NameToken.GetLocation()).OfType<Location>().Select(l => (l.FilePath, l.Span.Start))]
            : [];

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            // glslang と slangc (E41010) は値を返さない経路を許容するため、警告にする。slangc は、SPIR-V・GLSL・WGSL に含まれる関数だけを誤りにする (E41009)。
            context.ReportDiagnostic((compilation.IsGlsl || compilation.IsSlang) && diagnostic.Descriptor == HlslRuleDescriptors.MissingReturn && !rejected.Contains((diagnostic.Location.FilePath, diagnostic.Location.Span.Start))
                ? diagnostic.WithSeverity(DiagnosticSeverity.Warning)
                : diagnostic);
        }
    }

    /// <summary>エントリポイントから確実に呼び出され、ジェネリックの仮引数とコンパイル先の分岐を使用しない関数。</summary>
    private static IEnumerable<FunctionDeclarationSyntax> FindCalledFunctions(ShaderCompilation compilation, AnalyzedProgram program)
    {
        Slang.SlangExecutedCode executed = new(compilation, program);
        Dictionary<(FunctionDeclarationSyntax, int), bool> reached = [];

        bool IsReached(FunctionDeclarationSyntax function, int depth)
        {
            if (!reached.TryGetValue((function, depth), out bool result))
            {
                result = executed.IsCalled(function, caller => depth < 8 && IsReached(caller, depth + 1));
                reached.Add((function, depth), result);
            }

            return result;
        }

        return program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
            .Where(f => f.Body is { } body && IsReached(f, 0)
                        && !body.DescendantTokens().Any(t => t.Text is "__target_switch" or "__stage_switch" or "__intrinsic_asm" or "throw" or "spirv_asm" || f.GenericParameterTokens.Any(g => g.Text == t.Text)));
    }

    /// <summary>宣言に含まれる、本体を持つ関数を列挙する。HLSL と Slang では、構造体のメソッドと名前空間・template の中の関数を含む。</summary>
    private static IEnumerable<FunctionDeclarationSyntax> FunctionsIn(DeclarationSyntax declaration, AnalyzedProgram program)
    {
        if (declaration is FunctionDeclarationSyntax { Body: not null } function)
        {
            return [function];
        }

        // 関数の中の構造体のメソッドは、囲む関数と一緒に検査する。
        return program.Tree.Language is HlslLanguageOptions or SlangLanguageOptions
            ? declaration.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
                .Where(f => f.Body is not null && !f.Ancestors().OfType<FunctionDeclarationSyntax>().Any())
            : [];
    }

    /// <summary>関数の外の変数とフィールドの初期化子、既定の引数を検査する。</summary>
    private static void AnalyzeOutsideFunctions(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ConditionMap conditions,
        DeclarationSyntax declaration,
        ProgramStructs structs,
        ReportedLocations reported)
    {
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        foreach (SyntaxNode node in declaration.DescendantNodesAndSelf())
        {
            if (node is not ShaderSyntaxNode { } written || !compilation.IsReportable(written))
            {
                continue;
            }

            switch (node)
            {
                // template の引数で決まる型は特定できない。
                case VariableDeclarationSyntax variable when !variable.Ancestors().Any(a => a is FunctionDeclarationSyntax or TemplateDeclarationSyntax)
                                                             && (compilation.IsSlang || variable.Parent is not StructDeclarationSyntax):
                    AnalyzeInitializers(context, compilation, program, conditions, binder, variable, structs.For(variable, conditions), reported);
                    break;

                case ParameterSyntax { DefaultValue: { } value and not InitializerListExpressionSyntax, IsArray: false } parameter when !parameter.Ancestors().OfType<TemplateDeclarationSyntax>().Any():
                    Check(context, conditions, binder, value, parameter.Type.Name, $"{parameter.Type.Name} の仮引数 '{parameter.Name}'", reported);
                    break;
            }
        }
    }

    /// <summary>関数本体の初期化、代入、戻り値を検査する。</summary>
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
        StructDeclarationSyntax[] locals = [.. function.DescendantNodesAndSelf().OfType<LocalDeclarationStatementSyntax>().Select(s => s.Declaration).OfType<StructDeclarationSyntax>().Where(s => s.Name.Length > 0)];

        foreach (SyntaxNode node in function.DescendantNodesAndSelf())
        {
            if (!compilation.IsReportable((ShaderSyntaxNode)node))
            {
                continue;
            }

            switch (node)
            {
                case VariableDeclarationSyntax declaration:
                    AnalyzeInitializers(context, compilation, program, conditions, binder, declaration, WithLocalStructures(structs.For(declaration, conditions), locals, declaration), reported);
                    break;

                case AssignmentExpressionSyntax assignment:
                    AnalyzeAssignment(context, conditions, binder, assignment, reported);
                    break;

                // ローカル構造体のメソッドは、外側の関数とは戻り値の型が異なりうる。
                case ReturnStatementSyntax statement when ReferenceEquals(statement.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault(), function):
                    AnalyzeReturn(context, conditions, binder, function, statement, reported);
                    break;

                default:
                    break;
            }
        }
    }

    /// <summary>宣言から参照できる、関数の中で宣言した構造体を加える。同じ名前の構造体を 2 つ以上参照できる場合は、どれを指すかを特定できないため除く。</summary>
    private static IReadOnlyDictionary<string, StructDeclarationSyntax> WithLocalStructures(
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs, StructDeclarationSyntax[] locals, VariableDeclarationSyntax declaration)
    {
        if (locals.Length == 0)
        {
            return structs;
        }

        Dictionary<string, StructDeclarationSyntax> visible = new(structs, StringComparer.Ordinal);

        foreach (IGrouping<string, StructDeclarationSyntax> named in locals.Where(s => s.Parent?.Parent is { } block && declaration.Ancestors().Contains(block)).GroupBy(s => s.Name, StringComparer.Ordinal))
        {
            _ = visible.Remove(named.Key);

            if (named.Count() == 1)
            {
                visible.Add(named.Key, named.First());
            }
        }

        return visible;
    }

    /// <summary>template の関数のうち、実体化されるか、戻り値の型が void になるかを特定できないもの。</summary>
    /// <remarks>DXC は、呼び出されて実体化された template の関数だけについて、値を返さない経路を検査する。</remarks>
    private static bool IsUnverifiableTemplate(AnalyzedProgram program, FunctionDeclarationSyntax function)
    {
        TemplateDeclarationSyntax[] templates = [.. function.Ancestors().OfType<TemplateDeclarationSyntax>()];

        if (templates.Length == 0)
        {
            return false;
        }

        if (!function.ReturnType.QualifierTokens.IsEmpty
            || !function.ReturnType.NestedTypeTokens.IsEmpty
            || templates.Any(t => t.ParameterNames.Contains(function.ReturnType.Name)))
        {
            return true;
        }

        FunctionDeclarationSyntax[] sameName = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Name == function.Name)];

        return sameName.Length != 1
            || !program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(i =>
                (i.TargetName ?? (i.Target as MemberAccessExpressionSyntax)?.Name) == function.Name
                && !i.Ancestors().OfType<TemplateDeclarationSyntax>().Any());
    }

    /// <summary>別々の構成に属する return を同時に評価すると、値を返さない経路を見逃す。</summary>
    private static void AnalyzeReturnPaths(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax function,
        Dictionary<(AnalyzedProgram, HlslCompiler), HlslReturnFlow> flows,
        ReportedLocations reported)
    {
        string returnType = function.ReturnType.Name;

        if (string.Equals(returnType, VoidTypeName, StringComparison.Ordinal)
            || function.Body is not { } body
            || function.NameToken.GetLocation() is not { } location
            || ReachesErrorInside(program, body)
            // Slang では __return_val への書き込みで戻り値を指定できる。
            || (compilation.IsSlang && body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == "__return_val"))
            // auto の関数に値を返す return が無ければ、戻り値の型は void になる (DXC)。
            || (program.Tree.Language is HlslLanguageOptions && IsUnverifiableTemplate(program, function))
            || (returnType == "auto" && !body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any(statement => statement.Expression is not null)))
        {
            return;
        }

        // glslang は値を返す return が 1 つも存在しない関数を拒否するため、CF0411 を報告する。
        if (compilation.IsGlsl && !body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any(statement => statement.Expression is not null))
        {
            if (reported.Add(location))
            {
                Report(context, function.Name, returnType, "値を返す return がありません", location);
            }

            return;
        }

        SymbolCondition? found;
        string suffix = string.Empty;

        // 到達する経路の規則は、Slang と DXC で同じである (slangc 2026.19)。
        if (program.Tree.Language is HlslLanguageOptions or SlangLanguageOptions)
        {
            HlslCompilerSet compilers = program.Tree.Language is HlslLanguageOptions language ? HlslCompilerSets.Of(language) : HlslCompilerSet.Dxc;
            SymbolCondition? FindFor(HlslCompiler compiler)
            {
                if (!flows.TryGetValue((program, compiler), out HlslReturnFlow? flow))
                {
                    flow = flows[(program, compiler)] = new HlslReturnFlow(compilation, program, compiler);
                }

                return FindConfigurationsWithoutReturn(compilation, program, function, body, conditionOf => flow.ReachesEnd(body, conditionOf));
            }

            bool dxc = compilers.HasFlag(HlslCompilerSet.Dxc);
            found = FindFor(dxc ? HlslCompiler.Dxc : HlslCompiler.Fxc);

            if (found is not null && dxc && compilers.HasFlag(HlslCompilerSet.Fxc) && FindFor(HlslCompiler.Fxc) is null)
            {
                suffix = HlslCompilerSet.Dxc.Suffix(compilers);
            }
        }
        else
        {
            found = FindConfigurationsWithoutReturn(compilation, program, function, body, conditionOf => ControlFlow.ExitCondition(body, conditionOf).Negate());
        }

        if (found is not { } missing)
        {
            return;
        }

        string name = function.Name;
        reported.AddConditional(
            program,
            function.ReturnType,
            missing,
            HlslRuleDescriptors.MissingReturn,
            location,
            $"{name}\u0001{returnType}",
            when => [name, returnType, (when.IsAlways ? string.Empty : $" (構成：{when} のとき)") + suffix]);
    }

    /// <summary>#error に到達した構成はコンパイルできないため、戻り値の欠落を報告しない (Unreal の PostfilterInput)。</summary>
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
    /// <param name="reachesEnd">文の出現条件を返す関数を受け取り、値を返さずに末尾へ到達する条件を求める関数。</param>
    /// <returns>そういう構成の条件。どの構成でも必ず返すなら <see langword="null"/>。</returns>
    private static SymbolCondition? FindConfigurationsWithoutReturn(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax function,
        BlockStatementSyntax body,
        Func<Func<ShaderSyntaxNode, SymbolCondition>, SymbolCondition> reachesEnd)
    {
        SymbolCondition? WithoutConditions() => reachesEnd(static _ => SymbolCondition.Always).IsNever ? null : SymbolCondition.Always;

        // 出現条件は既定の木を基準とする。バリアントの木は展開済みの構成としてそのまま判定する。
        if (!program.EnabledSymbols.IsDefaultOrEmpty)
        {
            return WithoutConditions();
        }

        ConditionMap conditions = compilation.GetConditionMap();

        // 関数全体は複数の条件範囲にまたがりうるため、戻り値の型の位置で関数の出現条件を取得する。
        // 関数が存在し、かつこの木が表す構成だけを評価する。別の構成で構文が変わる文は対応するバリアントの木にある。
        SymbolCondition scope = compilation.GetEffectiveCondition(function.ReturnType, program)
            .And(compilation.GetTreeConfiguration(program))
            .And(program.AnalyzedCondition);
        SymbolCondition ends = reachesEnd(statement => compilation.GetEffectiveCondition(statement, program));
        SymbolCondition missing = scope.And(ends);

        if (scope.IsUnknown || missing.IsUnknown)
        {
            return WithoutConditions();
        }

        if (!conditions.IsPossible(missing))
        {
            return null;
        }

        if (!conditions.IsPossible(scope.And(ends.Negate())))
        {
            return SymbolCondition.Always;
        }

        // 利用者に示す条件は、文の出現条件に現れるシンボルだけで書く。関数やこの木の条件のシンボルは、どの値でもよいとして消す。
        HashSet<string> symbols = new(StringComparer.Ordinal);

        foreach (StatementSyntax statement in body.DescendantNodesAndSelf().OfType<StatementSyntax>())
        {
            symbols.UnionWith(compilation.GetEffectiveCondition(statement, program).EnumerateSymbols());
        }

        SymbolCondition shown = missing;

        foreach (string symbol in missing.EnumerateSymbols().Where(s => !symbols.Contains(s)).ToList())
        {
            shown = shown.Assume(s => s == symbol ? true : null).Or(shown.Assume(s => s == symbol ? false : null));
        }

        return conditions.Simplify(shown.IsUnknown ? missing : shown);
    }

    /// <summary>初期化子を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">宣言がある木。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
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

            // GLSL の空の波括弧はゼロ初期化を表す。拡張の有無は別のルールで検査する。
            if (initializer is InitializerListExpressionSyntax list)
            {
                if (list.Elements.IsEmpty && (program.Tree.Language is Shaderlyn.Glsl.GlslLanguageOptions || compilation.IsSlang))
                {
                    continue;
                }

                // Slang で __init が定義されている場合、要素数は仮引数に照らして SG0351 で検査する。
                if (compilation.IsSlang && SlangConstructedTypes(program.Tree.Root).Contains(declaration.Type.Name))
                {
                    continue;
                }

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

                // Slang は、1 つの行列から、行と列の少ない行列を初期化できる。
                if (compilation.IsSlang && !variable.IsArray && list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>().ToArray() is [var only]
                    && binder.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out ShaderNumericShape matrix) && matrix.Kind == ShaderNumericKind.Matrix
                    && binder.TypeSystem.TryDescribeNumeric(binder.GetEvaluatorFor(only).Evaluate(only), out ShaderNumericShape larger)
                    && Slang.SlangShapeConversion.IsConvertible(larger, matrix) is not false)
                {
                    continue;
                }

                CheckInitializerList(
                    context, compilation, program, binder, list, declaration, variable, structs, target, reported);
                continue;
            }

            if (variable.IsArray)
            {
                continue;
            }

            Check(context, conditions, binder, initializer, declaration.Type.Name, target, reported);
        }
    }

    /// <summary>glslang の convertInitializerList に従い、行列は列、構造体はメンバーごとに入れ子を検査する。</summary>
    /// <remarks>arrayLength の -1 は非配列、-2 は長さ不明。</remarks>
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

    /// <summary>HLSL の波括弧初期化は、入れ子やベクトルを成分に展開し、同じ構成に存在する要素とメンバーを比較する。</summary>
    /// <remarks>メンバーと要素で分岐の展開方法が異なる場合があるため、この木が表す構成だけを検査する。</remarks>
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
        SymbolCondition writtenAt = conditions.GetCondition(declaration);
        SymbolCondition declared = writtenAt;

        // 選んだ構造体が存在しない構成では、別の写しが使用されるため、メンバーを数えられない。
        foreach (StructDeclarationSyntax structure in StructuresOf(declaration.Type.Name, structs, []))
        {
            declared = declared.And(ConditionOf(structure, conditions));
        }

        if (declared.IsUnknown
            || CountRequiredComponents(compilation.TypeSystem, conditions, binder, declaration, variable, structs) is not { } required
            || CountWrittenComponents(conditions, binder, compilation.IsSlang || program.Tree.Language is not Shaderlyn.Hlsl.Parsing.HlslLanguageOptions ? null : new HlslAggregateTypes(compilation, program), list) is not { } written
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

        // slangc は不足するメンバーや要素を既定値で初期化する。
        if (first is not { } counts || (compilation.IsSlang && counts.Wrote < counts.Need))
        {
            return;
        }

        // 構成ごとの複製はソース位置が同じなので、対象を区別できるように診断に条件を付ける。
        SymbolCondition shown = conditions.Simplify(failed == considered ? writtenAt : mismatched);
        string where = shown.IsAlways ? string.Empty : $" (構成：{shown} のとき)";

        reported.Add(location);
        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.InitializerCountMismatch, location, target, counts.Wrote, counts.Need, where));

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

        // 仮定の下で、必要な個数と書いた個数がどれも決まる構成ごとに数えて比べる。
        // すべての組み合わせを試すと、シンボルの数だけ 2 倍に増える。数える条件の真偽を決めるシンボルだけを決めて分ける。
        bool CountMismatches(
            Dictionary<SymbolCondition, int> requiredCounts,
            Dictionary<SymbolCondition, int> writtenCounts,
            SymbolCondition declaredHere,
            SymbolCondition treeHere,
            SymbolCondition assumed)
        {
            if (declaredHere.IsUnknown)
            {
                return false;
            }

            (SymbolCondition Condition, int Required, int Written)[] parts =
            [
                .. requiredCounts.Select(pair => (pair.Key, pair.Value, 0)),
                .. writtenCounts.Select(pair => (pair.Key, 0, pair.Value)),
            ];

            // 報告する個数は、すべての組み合わせを順に試したときに最初に合わない構成のものにする。分ける順によらず同じ構成を選ぶ。
            (int Wrote, int Need)? earliest = null;
            ImmutableHashSet<string> earliestEnabled = [];

            Split([.. parts.Select(p => p.Condition.IsUnknown ? SymbolCondition.Never : p.Condition)], declaredHere, SymbolCondition.Always, []);
            first ??= earliest;
            return true;

            void Split(SymbolCondition[] present, SymbolCondition declaredIn, SymbolCondition assignment, ImmutableHashSet<string> enabled)
            {
                // 宣言そのものが無い構成と、この木が表さない構成は数えない。
                if (declaredIn.IsNever || !conditions.IsPossible(assignment.And(treeHere).And(assumed)))
                {
                    return;
                }

                string? symbol = ConditionMap.ChooseSplitSymbol([.. present, declaredIn]);

                if (symbol is null)
                {
                    int need = 0;
                    int wrote = 0;

                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (present[i].IsAlways)
                        {
                            need += parts[i].Required;
                            wrote += parts[i].Written;
                        }
                    }

                    considered++;

                    if (need != wrote)
                    {
                        if (earliest is null || ComesFirst(enabled, earliestEnabled))
                        {
                            earliest = (wrote, need);
                            earliestEnabled = enabled;
                        }

                        failed++;
                        mismatched = mismatched.Or(assignment.And(assumed));
                    }

                    return;
                }

                foreach (bool value in (ReadOnlySpan<bool>)[false, true])
                {
                    bool? ValueOf(string name) => name == symbol ? value : null;
                    Split(
                        [.. present.Select(c => c.Assume(ValueOf))],
                        declaredIn.Assume(ValueOf),
                        assignment.And(SymbolCondition.Symbol(symbol, value)),
                        value ? enabled.Add(symbol) : enabled);
                }
            }
        }

        // シンボルを名前の順にビットとした数で比べる。有効なシンボルのうち、片方にしか無い名前の最も後ろのものが後の側にある。
        static bool ComesFirst(ImmutableHashSet<string> enabled, ImmutableHashSet<string> other)
            => enabled.SymmetricExcept(other).Max(StringComparer.Ordinal) is { } last && other.Contains(last);
    }

    /// <summary>構造体と、いずれかのフィールドが存在する条件。</summary>
    /// <remarks>フィールドの型のマクロが構成ごとに異なると、同じ位置の写しがフィールドを条件ごとに分けて持ち、構造体の条件だけでは区別できない (Unity の <c>real</c>)。</remarks>
    private static SymbolCondition ConditionOf(StructDeclarationSyntax structure, ConditionMap conditions)
    {
        SymbolCondition present = conditions.GetCondition(structure);
        SymbolCondition fields = SymbolCondition.Never;
        bool hasField = false;

        foreach (VariableDeclarationSyntax field in structure.Fields)
        {
            hasField = true;
            fields = fields.Or(conditions.GetCondition(field));

            if (fields.IsAlways || fields.IsUnknown)
            {
                return present;
            }
        }

        return hasField ? present.And(fields) : present;
    }

    /// <summary>型の成分を数えるときに参照する構造体。基底とフィールドの構造体も含む。</summary>
    private static HashSet<StructDeclarationSyntax> StructuresOf(string typeName, IReadOnlyDictionary<string, StructDeclarationSyntax> structs, HashSet<StructDeclarationSyntax> found)
    {
        if (structs.TryGetValue(typeName, out StructDeclarationSyntax? structure) && found.Add(structure))
        {
            foreach (string inner in structure.Fields.Where(f => !f.HasModifier("static")).Select(f => f.Type.Name).Append(structure.BaseTypeName).OfType<string>())
            {
                StructuresOf(inner, structs, found);
            }
        }

        return found;
    }

    /// <summary>代入先が必要とする成分の個数を求める。</summary>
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

    /// <summary>要素 1 つ分の成分の個数を求める。</summary>
    /// <param name="types">型を尋ねる先。</param>
    /// <param name="conditions">ノードの出現条件。</param>
    /// <param name="binder">配列の長さを構成ごとに求める仕組み。</param>
    /// <param name="typeName">要素の型名。</param>
    /// <param name="structs">このシェーダーが書いた構造体。</param>
    /// <returns>出現条件ごとの個数。求められない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 構造体はメンバーを平らにして数える。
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
    /// 自己参照する型は深さで打ち切る。
    /// 条件付きメンバーは構成ごとに数え、対応する初期化子と同じ条件で比較する。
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

        return structs.TryGetValue(typeName, out StructDeclarationSyntax? structure)
            ? CountStructureComponents(types, conditions, binder, structure, structs, depth)
            : null;
    }

    /// <summary>構造体 1 つの成分の個数を、出現条件ごとに求める。求められない場合は <see langword="null"/>。</summary>
    private static Dictionary<SymbolCondition, int>? CountStructureComponents(
        ShaderTypeSystem types,
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        StructDeclarationSyntax structure,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs,
        int depth)
    {
        if (depth >= MaxStructDepth)
        {
            return null;
        }

        Dictionary<SymbolCondition, int> counts = [];

        // 基底構造体のフィールドを先に数える。基底を解決できない場合、派生型の成分数も不明。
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

        foreach (DeclarationSyntax field in structure.Members)
        {
            // struct { … } s; のように、型の宣言に続けて書いたメンバーも数える。
            ImmutableArray<VariableDeclaratorSyntax> members = field switch
            {
                VariableDeclarationSyntax variables when !variables.HasModifier("static") => [.. variables.Variables],
                StructDeclarationSyntax inline => [.. inline.Declarators.Select(d => d.ToNodeOrToken().Node).OfType<VariableDeclaratorSyntax>()],
                _ => [],
            };

            if (members.IsEmpty)
            {
                continue;
            }

            SymbolCondition condition = conditions.GetCondition(field);

            if (condition.IsUnknown)
            {
                return null;
            }

            if ((field is StructDeclarationSyntax nested
                    ? CountStructureComponents(types, conditions, binder, nested, structs, depth + 1)
                    : CountElementComponents(types, conditions, binder, ((VariableDeclarationSyntax)field).Type.Name, structs, depth + 1)) is not { } perMember)
            {
                return null;
            }

            foreach (VariableDeclaratorSyntax member in members)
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

    /// <summary>波括弧の中に書かれた成分の個数を数える。</summary>
    /// <param name="conditions">ノードの出現条件。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="aggregates">構造体と配列の成分を数える仕組み。HLSL 以外では <see langword="null"/>。</param>
    /// <param name="list">対象の初期化子リスト。</param>
    /// <returns>出現条件ごとの個数。1 つでも型が分からない要素があれば <see langword="null"/>。</returns>
    /// <remarks>代入先のメンバーと同じく、条件ごとに分けて数える。</remarks>
    private static Dictionary<SymbolCondition, int>? CountWrittenComponents(
        ConditionMap conditions,
        ExpressionTypeBinder binder,
        HlslAggregateTypes? aggregates,
        InitializerListExpressionSyntax list)
    {
        Dictionary<SymbolCondition, int> counts = [];

        foreach (ShaderNodeOrTokenEntry item in list.Elements)
        {
            if (item.Node is not ExpressionSyntax element)
            {
                continue;
            }

            SymbolCondition condition = conditions.GetCondition(element);

            if (condition.IsUnknown)
            {
                return null;
            }

            if (element is InitializerListExpressionSyntax nested)
            {
                if (CountWrittenComponents(conditions, binder, aggregates, nested) is not { } inner)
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

            if ((binder.CountComponents(element) ?? aggregates?.CountComponents(element)) is not { } written)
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
    /// <param name="binder">式の型を取得する仕組み。</param>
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
    /// 代入先の型が構成によって変わるなら、構成ごとに両辺の型を求めて判定する。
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

    /// <summary>GLSL のスカラーや行列の演算を単純代入と同じ変換規則で検査すると、誤検出になる。</summary>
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

    /// <summary>両辺を同じ構成で評価するため、構成の列挙に両辺の条件を使用する。</summary>
    /// <remarks>コンパイルエラーを警告で隠さないよう、成分の切り捨てより変換不能を優先する。</remarks>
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

    /// <summary>型システムはファイル全体の拡張を参照するため、使用箇所で GL_EXT_shader_implicit_conversions が有効かも確認する。</summary>
    private static bool IsConvertibleAt(ExpressionTypeBinder binder, string? valueType, string? targetType, ShaderSyntaxNode at)
        => binder.TypeSystem.IsConvertible(valueType, targetType)
           && !(binder.TypeSystem is GlslTypeSystem glsl && glsl.NeedsImplicitConversionsExtension(valueType, targetType)
                && at.DescendantTokens().FirstOrDefault() is { } token
                && !new Glsl.GlslExtensionTimeline(binder.Program.Tree).IsOn("GL_EXT_shader_implicit_conversions", token));

    /// <summary>暗黙の型変換と、変換で失われる成分を検査する。</summary>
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

    /// <summary>Convertible が true の場合は成分の切り捨て、false の場合は変換不能。</summary>
    private readonly record struct ConfigurationFinding(
        SymbolCondition Assumption,
        string ValueType,
        bool Convertible);

    /// <summary>同じ箇所の診断は 1 件に絞る。変換不能を優先し、該当しなければ成分が失われる構成を返す。</summary>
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

    /// <summary>診断文の長さを抑えるため、名前で参照できる値だけを表示する。</summary>
    private static string DescribeValue(ExpressionSyntax value)
        => value is IdentifierExpressionSyntax identifier ? $"'{identifier.Name}'" : "この値";

    /// <summary>BothBranchConsistencyTests.WithoutAssumptionNote は、この書式の注記を除いて診断を比較する。</summary>
    private static string DescribeNote(ConfigurationFinding finding)
        => finding.Assumption.IsAlways
            ? string.Empty
            : $"構成：{finding.Assumption} のとき、この式は {finding.ValueType} です。";

    /// <summary><c>return</c> を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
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
            if (!isVoid && reported.Add(location))
            {
                Report(context, function.Name, returnType, "値を返していません", location);
            }

            return;
        }

        // Slang の __init は、作成する構造体か、それから派生した構造体の値を返せる。
        if (binder.TypeSystem is SlangTypeSystem && function.Name == "__init")
        {
            StructDeclarationSyntax? owner = function.Ancestors().OfType<StructDeclarationSyntax>().FirstOrDefault();

            if (owner is not null
                && !owner.DescendantTokens().Any(t => t.Text == "__implicit_conversion")
                && binder.GetEvaluatorFor(value).Evaluate(value) is { } created
                && created != owner.Name
                && (binder.TypeSystem.TryDescribeNumeric(created, out _) || (binder.IsStructType(created) && binder.IsDerivedFrom(created, owner.Name) is false))
                && reported.Add(location))
            {
                Report(context, function.Name, owner.Name, $"{created} を返しています", location);
            }

            return;
        }

        if (isVoid)
        {
            // Slang は void 関数で void の式を返せる。
            if (binder.TypeSystem is SlangTypeSystem
                && binder.GetEvaluatorFor(value).Evaluate(value) is null or VoidTypeName)
            {
                return;
            }

            string suffix = string.Empty;

            // DXC は void の関数で void の式を返せる。型を特定できない呼び出しも、void の可能性がある。
            if (binder.Program.Tree.Language is HlslLanguageOptions language
                && HlslCompilerSets.Of(language) is var compilers
                && compilers.HasFlag(HlslCompilerSet.Dxc)
                && binder.GetEvaluatorFor(value).Evaluate(value) is var valueOfVoid
                && (valueOfVoid == VoidTypeName || (valueOfVoid is null && value is InvocationExpressionSyntax)))
            {
                if (valueOfVoid is null || !compilers.HasFlag(HlslCompilerSet.Fxc))
                {
                    return;
                }

                suffix = HlslCompilerSet.Fxc.Suffix(compilers);
            }

            if (reported.Add(location))
            {
                Report(context, function.Name, returnType, "値を返しています" + suffix, location);
            }

            return;
        }

        if (binder.GetEvaluatorFor(value).Evaluate(value) is not { } valueType)
        {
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

    /// <summary>glslang はサンプラーなどの組み込み型を同じ型にしか渡せない。型システムでは判断できないためここで検査する。</summary>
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

    /// <summary>変換不能は構成ごとに展開した場合と同じ return の位置に報告する (BothBranchConsistencyTests)。</summary>
    /// <remarks>CF0413 は展開した場合に報告されないため、式の位置を使用する。</remarks>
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

    /// <summary>同じ木の宣言から収集し、別の構成のメンバーを数える誤検出を防ぐ。</summary>
    private static ProgramStructs CollectStructs(
        ShaderCompilation compilation,
        AnalyzedProgram program)
    {
        Dictionary<string, StructDeclarationSyntax> structs = new(StringComparer.Ordinal);
        Dictionary<string, List<StructDeclarationSyntax>> copies = new(StringComparer.Ordinal);

        foreach (StructDeclarationSyntax structure in program.Structs)
        {
            // 構文木にしなかったメンバー (名前の無いビットフィールド int : 0; など) を持つ構造体は、初期化子の要素の数が決まらない。
            // DXC は名前の無いビットフィールドも初期化子の要素として数える。
            if (structure.Name.Length > 0 && compilation.IsReportable(structure) && !structure.Members.Any(m => m is IncompleteDeclarationSyntax incomplete && incomplete.Tokens.Any(t => t.Kind != ShaderSyntaxKind.SemicolonToken)))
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

    /// <summary>分岐間で同じヘッダが現れる場合、同名の構造体をすべて保持し、初期化子の条件に合う宣言を選ぶ。</summary>
    /// <remarks>HDRP の ACES.hlsl では名前だけで選ぶと、別の条件のメンバー数で初期化子を検査していた (CF0412)。</remarks>
    private sealed record ProgramStructs(
        Dictionary<string, StructDeclarationSyntax> Named,
        Dictionary<string, List<StructDeclarationSyntax>> Copies)
    {
        /// <summary>初期化子の条件を包含する最後の宣言を優先し、次に条件が重なる最後の宣言を選ぶ。</summary>
        /// <remarks>インクルードガードなどで省略した取り込みの条件が加わると、複製の条件が重なることがある。</remarks>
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

            // Unreal の頂点ファクトリでは、複製の条件の再計算がルール実行時間の 2 割を占めた。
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
                present = ConditionOf(structure, conditions);
                _present[structure] = present;
            }

            return present;
        }
    }

}
