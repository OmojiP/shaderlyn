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

// 代入・初期化・戻り値の型変換を検査する。単一の構文木で型を特定できない場合は、構成ごとに評価する。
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

    private const string VoidTypeName = "void";

    // 解析中は構造体の参照が循環しうるため、深さの上限で成分数の集計を打ち切る。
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
            // glslang と slangc (E41010) は値を返さない経路を許容するため、警告にする。
            context.ReportDiagnostic((compilation.IsGlsl || compilation.IsSlang) && diagnostic.Descriptor == HlslRuleDescriptors.MissingReturn
                ? diagnostic.WithSeverity(DiagnosticSeverity.Warning)
                : diagnostic);
        }
    }

    // 関数本体の初期化、代入、戻り値を検査する。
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

                // ローカル構造体のメソッドは、外側の関数とは戻り値の型が異なりうる。
                case ReturnStatementSyntax statement when ReferenceEquals(statement.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault(), function):
                    AnalyzeReturn(context, conditions, binder, function, statement, reported);
                    break;

                default:
                    break;
            }
        }
    }

    // 別々の構成に属する return を同時に評価すると、値を返さない経路を見逃す。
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
            // Slang では __return_val への書き込みで戻り値を指定できる。
            || (compilation.IsSlang && body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == "__return_val")))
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

        if (FindConfigurationsWithoutReturn(compilation, program, function, body) is not { } missing)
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
            when => [name, returnType, when.IsAlways ? string.Empty : $" (構成：{when} のとき)"]);
    }

    // #error に到達した構成はコンパイルできないため、戻り値の欠落を報告しない (Unreal の PostfilterInput)。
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

    private static SymbolCondition? FindConfigurationsWithoutReturn(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax function,
        BlockStatementSyntax body)
    {
        // 出現条件は既定の木を基準とする。バリアントの木は展開済みの構成としてそのまま判定する。
        if (!program.EnabledSymbols.IsDefaultOrEmpty)
        {
            return ControlFlow.AlwaysExits(body) ? null : SymbolCondition.Always;
        }

        List<ShaderSyntaxNode> statements = [.. body.DescendantNodesAndSelf().OfType<StatementSyntax>()];

        // 関数全体は複数の条件範囲にまたがりうるため、戻り値の型の位置で関数の出現条件を取得する。
        ShaderSyntaxNode head = function.ReturnType;

        if (!compilation.TryEnumerateConfigurations([head, .. statements], program, out ImmutableArray<NodeConfiguration> configurations)
            || configurations.Length <= 1)
        {
            return ControlFlow.AlwaysExits(body) ? null : SymbolCondition.Always;
        }

        // 関数が存在し、かつこの木が表す構成だけを評価する。別の構成で構文が変わる文は対応するバリアントの木にある。
        SymbolCondition tree = compilation.GetTreeConfiguration(program);
        configurations = [.. configurations.Where(c => c.Contains(head) && tree.IsSatisfiedBy(c.EnabledSymbols.Contains))];

        if (configurations.IsEmpty)
        {
            return null;
        }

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

    // glslang の convertInitializerList に従い、行列は列、構造体はメンバーごとに入れ子を検査する。
    // arrayLength の -1 は非配列、-2 は長さ不明。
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

    // HLSL の波括弧初期化は、入れ子やベクトルを成分に展開し、同じ構成に存在する要素とメンバーを比較する。
    // メンバーと要素で分岐の展開方法が異なる場合があるため、この木が表す構成だけを検査する。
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
            || CountRequiredComponents(compilation.TypeSystem, conditions, declaration, variable, structs) is not { } required
            || CountWrittenComponents(conditions, binder, list) is not { } written
            || list.GetLocation() is not { } location
            || reported.Contains(location))
        {
            return;
        }

        SortedSet<string> symbols = new(StringComparer.Ordinal);

        foreach (SymbolCondition condition in required.Keys.Concat(written.Keys).Append(declared))
        {
            symbols.UnionWith(condition.EnumerateSymbols());
        }

        if (symbols.Count > ShaderCompilation.MaxConfigurationSymbols)
        {
            return;
        }

        string[] ordered = [.. symbols];
        SymbolCondition tree = compilation.GetTreeConfiguration(program);
        SymbolCondition mismatched = SymbolCondition.Never;
        (int Wrote, int Need)? first = null;
        int considered = 0;
        int failed = 0;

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

            if (!declared.IsSatisfiedBy(enabled.Contains) || !conditions.IsPossible(assignment.And(tree)))
            {
                continue;
            }

            int need = Sum(required, enabled);
            int wrote = Sum(written, enabled);
            considered++;

            if (need != wrote)
            {
                first ??= (wrote, need);
                failed++;
                mismatched = mismatched.Or(assignment);
            }
        }

        // slangc は不足するメンバーや要素を既定値で初期化する。
        if (first is not { } counts || (compilation.IsSlang && counts.Wrote < counts.Need))
        {
            return;
        }

        // 巻き上げによる複製はソース位置が同じなので、対象を区別できるように診断に条件を付ける。
        SymbolCondition shown = conditions.Simplify(failed == considered ? declared : mismatched);
        string where = shown.IsAlways ? string.Empty : $" (構成：{shown} のとき)";

        reported.Add(location);
        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.InitializerCountMismatch, location, target, counts.Wrote, counts.Need, where));

        static int Sum(Dictionary<SymbolCondition, int> counts, HashSet<string> enabled)
            => counts.Where(pair => pair.Key.IsSatisfiedBy(enabled.Contains)).Sum(pair => pair.Value);
    }

    private static Dictionary<SymbolCondition, int>? CountRequiredComponents(
        ShaderTypeSystem types,
        ConditionMap conditions,
        VariableDeclarationSyntax declaration,
        VariableDeclaratorSyntax variable,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs)
    {
        if (CountElementComponents(types, conditions, declaration.Type.Name, structs) is not { } perElement)
        {
            return null;
        }

        if (!variable.IsArray)
        {
            return perElement;
        }

        if (!variable.TryGetArrayLength(out int length))
        {
            return null;
        }

        return perElement.ToDictionary(pair => pair.Key, pair => pair.Value * length);
    }

    private static Dictionary<SymbolCondition, int>? CountElementComponents(
        ShaderTypeSystem types,
        ConditionMap conditions,
        string typeName,
        IReadOnlyDictionary<string, StructDeclarationSyntax> structs)
        => CountElementComponents(types, conditions, typeName, structs, depth: 0);

    // 入れ子の構造体も展開し、条件ごとの成分数を集計する。
    private static Dictionary<SymbolCondition, int>? CountElementComponents(
        ShaderTypeSystem types,
        ConditionMap conditions,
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

        // 基底構造体のフィールドを先に数える。基底を解決できない場合、派生型の成分数も不明。
        if (structure.BaseTypeName is { } baseName)
        {
            if (CountElementComponents(types, conditions, baseName, structs, depth + 1) is not { } inherited)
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

            if (condition.IsUnknown)
            {
                return null;
            }

            if (CountElementComponents(types, conditions, field.Type.Name, structs, depth + 1) is not { } perMember)
            {
                return null;
            }

            foreach (VariableDeclaratorSyntax member in field.Variables)
            {
                int count = member.IsArray ? (member.TryGetArrayLength(out int length) ? length : 0) : 1;

                if (count == 0)
                {
                    return null;
                }

                foreach ((SymbolCondition inner, int components) in perMember)
                {
                    SymbolCondition combined = condition.And(inner);
                    counts[combined] = counts.GetValueOrDefault(combined) + (components * count);
                }
            }
        }

        return counts;
    }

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
                continue;
            }

            SymbolCondition condition = conditions.GetCondition(element);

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

    // GLSL のスカラーや行列の演算を単純代入と同じ変換規則で検査すると、誤検出になる。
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

    // 両辺を同じ構成で評価するため、構成の列挙に両辺の条件を使用する。
    // コンパイルエラーを警告で隠さないよう、成分の切り捨てより変換不能を優先する。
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

    // 型システムはファイル全体の拡張を参照するため、使用箇所で GL_EXT_shader_implicit_conversions が有効かも確認する。
    private static bool IsConvertibleAt(ExpressionTypeBinder binder, string? valueType, string? targetType, ShaderSyntaxNode at)
        => binder.TypeSystem.IsConvertible(valueType, targetType)
           && !(binder.TypeSystem is GlslTypeSystem glsl && glsl.NeedsImplicitConversionsExtension(valueType, targetType)
                && at.DescendantTokens().FirstOrDefault() is { } token
                && !new Glsl.GlslExtensionTimeline(binder.Program.Tree).IsOn("GL_EXT_shader_implicit_conversions", token));

    // 暗黙の型変換と、変換で失われる成分を検査する。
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

        if (IsConvertibleAt(binder, valueType, targetType, value) || !reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.ValueNotConvertible, location, target, valueType, string.Empty));
    }

    // Convertible が true の場合は成分の切り捨て、false の場合は変換不能。
    private readonly record struct ConfigurationFinding(
        SymbolCondition Assumption,
        string ValueType,
        bool Convertible);

    // 同じ箇所の診断は 1 件に絞る。変換不能を優先し、該当しなければ成分が失われる構成を返す。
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

    private static string DescribeAssumption(SymbolCondition assumption)
        => assumption.IsAlways ? "どの構成でも" : $"構成：{assumption} のとき";

    // 診断文の長さを抑えるため、名前で参照できる値だけを表示する。
    private static string DescribeValue(ExpressionSyntax value)
        => value is IdentifierExpressionSyntax identifier ? $"'{identifier.Name}'" : "この値";

    // BothBranchConsistencyTests.WithoutAssumptionNote は、この書式の注記を除いて診断を比較する。
    private static string DescribeNote(ConfigurationFinding finding)
        => finding.Assumption.IsAlways
            ? string.Empty
            : $"構成：{finding.Assumption} のとき、この式は {finding.ValueType} です。";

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

        if (isVoid)
        {
            // Slang は void 関数で void の式を返せる。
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

    // glslang はサンプラーなどの組み込み型を同じ型にしか渡せない。型システムでは判断できないためここで検査する。
    private static bool IsGlslOpaqueMismatch(ShaderTypeSystem types, string valueType, string targetType)
        => types is GlslTypeSystem
           && !string.Equals(valueType, targetType, StringComparison.Ordinal)
           && (IsOpaque(valueType) || IsOpaque(targetType));

    private static bool IsOpaque(string name)
        => GlslKeywords.IsBuiltInType(name)
           && (name == "atomic_uint" || name.Contains("sampler", StringComparison.Ordinal) || name.Contains("image", StringComparison.Ordinal)
               || name.Contains("texture", StringComparison.Ordinal) || name.Contains("subpassInput", StringComparison.Ordinal));

    // 変換不能は構成ごとに展開した場合と同じ return の位置に報告する (BothBranchConsistencyTests)。
    // CF0413 は展開した場合に報告されないため、式の位置を使用する。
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

    private static void Report(
        SyntaxTreeAnalysisContext context,
        string name,
        string returnType,
        string reason,
        Location location,
        string note = "")
        => context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.ReturnNotConvertible, location, name, returnType, reason, note));

    // 同じ木の宣言から収集し、別の構成のメンバーを数える誤検出を防ぐ。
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

    // 分岐間で同じヘッダが現れる場合、同名の構造体をすべて保持し、初期化子の条件に合う宣言を選ぶ。
    // HDRP の ACES.hlsl では名前だけで選ぶと、別の条件のメンバー数で初期化子を検査していた (CF0412)。
    private sealed record ProgramStructs(
        Dictionary<string, StructDeclarationSyntax> Named,
        Dictionary<string, List<StructDeclarationSyntax>> Copies)
    {
        // 初期化子の条件を包含する最後の宣言を優先し、次に条件が重なる最後の宣言を選ぶ。
        // インクルードガードなどで省略した取り込みの条件が加わると、複製の条件が重なることがある。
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

        private readonly Dictionary<SymbolCondition, IReadOnlyDictionary<string, StructDeclarationSyntax>> _chosen = [];

        private readonly Dictionary<StructDeclarationSyntax, SymbolCondition> _present = new(ReferenceEqualityComparer.Instance);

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
