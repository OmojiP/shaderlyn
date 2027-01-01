using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>GetAttributeAtVertex</c> の実引数が補間しない入力でないものと、<c>EvaluateAttribute*</c> の実引数が補間する入力でないものを報告する (HLSL は HL0355、Slang は SG0364)。</summary>
/// <remarks>
/// DXC 1.8 (ps_6_1) と slangc 2026.19 (-target spirv) の実測に基づく。
/// DXC は補間ありの入力を型によらず拒否し、slangc はスカラーだけを拒否する。
/// 局所変数経由の入力は DXC が受理し、slangc は拒否する。
/// どちらもグローバル変数は拒否し、ベクトル成分は slangc だけが報告する。
/// HLSL では、エントリポイントから到達する関数の呼び出しも、仮引数に渡した値をたどって検査する。
/// Slang の <c>pervertex</c> は <c>nointerpolation</c> と同様に扱う。
/// </remarks>
internal sealed class AttributeAtVertexAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>スカラーの型。</summary>
    private static readonly ImmutableHashSet<string> Scalars =
        ["float", "half", "double", "int", "uint", "bool", "int16_t", "uint16_t", "int64_t", "uint64_t", "float16_t", "float64_t", "min16float", "min16int", "min16uint"];

    private const string ConstantValue = "定数を渡しています";
    private const string SelectedValue = "条件によって異なる値を渡しています";
    private const string ComputedValue = "計算した値を渡しています";

    /// <summary>位置を指定して入力を補間する組み込み関数。</summary>
    internal static readonly ImmutableHashSet<string> Evaluations = ["EvaluateAttributeCentroid", "EvaluateAttributeAtSample", "EvaluateAttributeSnapped"];

    /// <summary>入力の値を計算し直す組み込み関数。結果は入力ではなくなる。</summary>
    private static readonly ImmutableHashSet<string> Computations = ["normalize", "saturate", "abs"];

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.AttributeAtVertexInput, Slang.SlangRuleDescriptors.AttributeAtVertexInput];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => f.IsDefinition)];

            if (functions.Any(f => f.Name == "GetAttributeAtVertex"))
            {
                continue;
            }

            ExpressionTypeBinder? binder = null;
            HlslConstantEvaluator? constants = null;

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                if (stage != HlslShaderStage.Pixel || entry.Body is null)
                {
                    continue;
                }

                Frame frame = new(entry, [], constants ??= new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program)));
                List<FunctionDeclarationSyntax> reached = [entry];

                if (!compilation.IsSlang && functions.Any(f => !ReferenceEquals(f, entry) && f.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(c => c.TargetName is { } name && (name == "GetAttributeAtVertex" || Evaluations.Contains(name)))))
                {
                    (reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> sites) = StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, SymbolCondition.Always);
                    frame = frame with { CallSites = sites };
                }

                foreach (BlockStatementSyntax body in compilation.IsSlang || compilation.EmitsSpirv() ? [] : reached.Select(f => f.Body).OfType<BlockStatementSyntax>())
                {
                    foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                    {
                        if (call.TargetName is not { } name
                            || !Evaluations.Contains(name)
                            || functions.Any(f => f.Name == name)
                            || call.ArgumentExpressions.FirstOrDefault() is not { } value
                            || !compilation.IsReportable(value)
                            || value.GetLocation() is not { } location
                            || IsUnused(call)
                            || StageRestrictedFeatureAnalyzer.MayBeRemoved(call, body, constants)
                            || EvaluationProblem(compilation, binder ??= compilation.GetExpressionTypeBinder(program), frame, program, value, [], 0) is not { } problem
                            || (problem == ConstantValue && DependsOnParameter(call, entry))
                            || !reported.Add(location))
                        {
                            continue;
                        }

                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.AttributeAtVertexInput, location,
                            $"{name} には、補間するエントリポイントの入力を直接渡してください ({problem})。"));
                    }
                }

                if ((!compilation.IsSlang && !SystemValueSemanticAnalyzer.CompilersOf(compilation, entry, program).Contains(SystemValueCompiler.Dxc)))
                {
                    continue;
                }

                foreach (InvocationExpressionSyntax call in reached.SelectMany(f => f.Body?.DescendantNodesAndSelf() ?? []).OfType<InvocationExpressionSyntax>())
                {
                    if (call.TargetName != "GetAttributeAtVertex"
                        || (!compilation.IsSlang && IsUnused(call))
                        || call.ArgumentExpressions.FirstOrDefault() is not { } value
                        || !compilation.IsReportable(value)
                        || value.GetLocation() is not { } location
                        || (compilation.EmitsSpirv()
                            ? SpirvProblem(binder ??= compilation.GetExpressionTypeBinder(program), program, value)
                            : Problem(binder ??= compilation.GetExpressionTypeBinder(program), program, frame, value, [], compilation.IsSlang, 0)) is not { } problem
                        || (problem == ConstantValue && DependsOnParameter(call, entry))
                        || !reported.Add(location))
                    {
                        continue;
                    }

                    context.ReportDiagnostic(compilation.IsSlang
                        ? Diagnostic.Create(Slang.SlangRuleDescriptors.AttributeAtVertexInput, location,
                            $"GetAttributeAtVertex には、nointerpolation か pervertex を付けたエントリポイントの入力を直接渡してください ({problem})。")
                        : Diagnostic.Create(HlslRuleDescriptors.AttributeAtVertexInput, location,
                            $"GetAttributeAtVertex には、nointerpolation を付けたエントリポイントの入力を直接渡してください ({problem}。DXC がコンパイルの誤りにします)。"));
                }
            }
        }
    }

    /// <summary>呼び出しを実行するかが、呼び出される関数の仮引数で決まるか。定数を渡した場合は、コンパイラが分岐を取り除く場合がある。</summary>
    private static bool DependsOnParameter(InvocationExpressionSyntax call, FunctionDeclarationSyntax entry)
        => HlslConstantEvaluator.FunctionOf(call) is { } function
           && !ReferenceEquals(function, entry)
           && call.Ancestors().TakeWhile(a => !ReferenceEquals(a, function))
               .Select(a => a switch { IfStatementSyntax branch => branch.Condition, ConditionalExpressionSyntax conditional => conditional.Condition, _ => null })
               .OfType<ExpressionSyntax>()
               .Any(c => c.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => function.ParameterList.Any(p => p.Name == i.Name)));

    /// <summary>整数と浮動小数の間の型変換か。</summary>
    private static bool IsNumberConversion(ExpressionTypeBinder binder, CastExpressionSyntax cast)
        => IsFloat(binder, cast) is { } to && IsFloat(binder, cast.Operand) is { } from && to != from;

    /// <summary>浮動小数の加算か。0 を加えた場合も、計算は取り除かれない。</summary>
    private static bool IsFloatSum(ExpressionTypeBinder binder, BinaryExpressionSyntax binary)
        => binary.OperatorToken.Text == "+" && IsFloat(binder, binary) == true;

    /// <summary>ベクトルの成分か行列の行を、関数の外の変数で選んでいるか。</summary>
    private static bool IsRuntimeComponent(ExpressionTypeBinder binder, ElementAccessExpressionSyntax element, HlslConstantEvaluator constants)
        => element.Index is { } index && constants.Evaluate(index) is null && IsFloat(binder, element.Target) is not null
           && index.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => binder.ResolveName(i) is
           {
               Kind: DeclaredNameKind.Global,
               Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }],
           } && !declaration.HasModifier("static"));

    /// <summary>スカラー・ベクトル・行列の成分が浮動小数か。数値ではない場合は <see langword="null"/>。</summary>
    private static bool? IsFloat(ExpressionTypeBinder binder, ExpressionSyntax expression)
        => binder.GetEvaluatorFor(expression).Evaluate(expression) is { } type && binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
            ? shape.BaseName switch
            {
                "float" or "half" or "double" or "float16_t" or "min16float" or "min10float" => true,
                "int" or "uint" or "int16_t" or "uint16_t" or "min16int" or "min16uint" or "min12int" or "int64_t" or "uint64_t" => false,
                _ => null,
            }
            : null;

    /// <summary>呼び出しの結果を使用していないか。DXC は、結果を使用しない呼び出しを検査の前に取り除く。</summary>
    internal static bool IsUnused(InvocationExpressionSyntax call)
    {
        SyntaxNode node = call;

        while (node.Parent is ExpressionSyntax and not AssignmentExpressionSyntax)
        {
            node = node.Parent;
        }

        string? target = node.Parent switch
        {
            VariableDeclaratorSyntax declarator => declarator.Name,
            AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax identifier } => identifier.Name,
            ExpressionStatementSyntax => string.Empty,
            _ => null,
        };

        return target is not null
               && (target.Length == 0
                   || call.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { Body: { } body }
                   || !body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == target && i.Parent is not AssignmentExpressionSyntax { OperatorToken.Text: "=" }));
    }

    /// <summary>入力を補間する関数に渡した値の問題。DXC と FXC の両方が誤りにすることを確認したものだけを返す。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="frame">エントリポイントと、到達する呼び出し。</param>
    /// <param name="program">対象の木。</param>
    /// <param name="value">渡した式。</param>
    /// <param name="members">式の値から参照するメンバー。</param>
    /// <param name="depth">局所変数の初期値をたどった回数。</param>
    private static string? EvaluationProblem(
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        Frame frame,
        AnalyzedProgram program,
        ExpressionSyntax value,
        ImmutableArray<string> members,
        int depth)
    {
        string? Next(ExpressionSyntax inner, ImmutableArray<string> path) => EvaluationProblem(compilation, binder, frame, program, inner, path, depth + 1);
        HlslConstantEvaluator constants = frame.Constants;

        if (depth > 16)
        {
            return null;
        }

        switch (value)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Next(parenthesized.Expression, members);

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                return Next(member.Target, members.Insert(0, member.Name));

            case CastExpressionSyntax cast:
                return IsNumberConversion(binder, cast) ? ComputedValue : Next(cast.Operand, members);

            case ElementAccessExpressionSyntax element when IsRuntimeComponent(binder, element, constants):
                return ComputedValue;

            case LiteralExpressionSyntax:
                return ConstantValue;

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" }:
                return "計算した値を渡しています";

            // 1 倍や 0 の加減算は、DXC が取り除く場合がある。
            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" } binary when IsFloatSum(binder, binary) || (!IsNeutral(binary.Left, binary) && !IsNeutral(binary.Right, binary)):
                return "計算した値を渡しています";

            case InvocationExpressionSyntax { TargetName: { } numeric } constructor when !members.IsEmpty && compilation.TypeSystem.TryDescribeNumeric(numeric, out _):
                return constructor.ArgumentExpressions.All(a => constants.Evaluate(a) is not null) ? ConstantValue : null;

            case InvocationExpressionSyntax { TargetName: { } name } call when members.IsEmpty:
                if (Computations.Contains(name) && compilation.GetFunctionDeclarations(name).IsEmpty)
                {
                    return "計算した値を渡しています";
                }

                return compilation.TypeSystem.TryDescribeNumeric(name, out _)
                    ? call.ArgumentExpressions.Select(a => Next(a, [])).FirstOrDefault(p => p is not null)
                    : null;

            case ConditionalExpressionSyntax conditional when IsRuntimeCondition(conditional.Condition) && !IsSame(conditional.WhenTrue, conditional.WhenFalse):
                return SelectedValue;

            case IdentifierExpressionSyntax identifier when binder.ResolveName(identifier).Candidates is [var candidate]:
                switch (candidate.Declarator)
                {
                    case ParameterSyntax parameter when frame.Entry.ParameterList.Contains(parameter):
                        return InterpolationProblem(compilation, program, parameter, members);

                    case ParameterSyntax parameter:
                        return frame.ArgumentsOf(parameter).Select(a => Next(a, members)).FirstOrDefault(p => p is not null);

                    case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax }, IsArray: false, Initializer: { } initializer } variable
                        when !constants.IsWritten(variable, HlslConstantEvaluator.FunctionOf(variable)?.Body) || IsWrittenOnlyAfter(identifier, variable):
                        return Next(initializer, members);

                    case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax }, IsArray: false, Initializer: { } first } variable
                        when IsReplacedInBranch(identifier, variable, first):
                        return SelectedValue;

                    case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax or ConstantBufferDeclarationSyntax } global } variable
                        when !global.HasModifier("static") && !global.HasModifier("groupshared")
                             && compilation.TypeSystem.TryDescribeNumeric(global.Type.Name, out _):
                        return $"定数バッファの変数 '{variable.Name}' を渡しています";

                    default:
                        return null;
                }

            default:
                return null;
        }

        bool IsNeutral(ExpressionSyntax operand, BinaryExpressionSyntax binary)
            => constants.Evaluate(operand) is { Value: var known } && (known == 0 || (binary.OperatorToken.Text is "*" or "/" && known is 1 or -1));

        // 結果がコンパイル時に決まらないことを確認できる、入力か定数バッファの変数とリテラルの比較。
        bool IsRuntimeCondition(ExpressionSyntax condition)
            => condition is BinaryExpressionSyntax { OperatorToken.Text: "==" or "!=" or "<" or ">" or "<=" or ">=", Right: LiteralExpressionSyntax } comparison
                && constants.Evaluate(condition) is null
                && (comparison.OperatorToken.Text is "==" or "!=" || constants.Evaluate(comparison.Right) is { Value: > 0 })
                && comparison.Left.DescendantNodesAndSelf().All(n => n is IdentifierExpressionSyntax or MemberAccessExpressionSyntax)
                && comparison.Left.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().ToArray() is [{ } compared]
                && binder.ResolveName(compared).Candidates is [var source]
                && (source.Declarator is ParameterSyntax parameter
                    ? frame.Entry.ParameterList.Contains(parameter) && !constants.IsWritten(parameter.Name, frame.Entry.Body)
                    : source.Declarator is VariableDeclaratorSyntax { Initializer: null, Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax or ConstantBufferDeclarationSyntax } shared }
                        && !shared.HasModifier("static") && !shared.HasModifier("groupshared"));

        // 変数への書き込みが、どれも使用より後にあるか。ループの中でも、最初の繰り返しでは初期値を使用する。
        bool IsWrittenOnlyAfter(IdentifierExpressionSyntax used, VariableDeclaratorSyntax variable)
            => (HlslConstantEvaluator.FunctionOf(variable)?.Body?.DescendantNodesAndSelf() ?? []).OfType<IdentifierExpressionSyntax>()
                .Where(i => i.Name == variable.Name && !IsReadOnly(i))
                .All(i => ReferenceEquals(i.Identifier.Source, used.Identifier.Source)
                    && (i.Identifier.Span.Start > used.Identifier.Span.Start
                        || (i.Ancestors().OfType<AssignmentExpressionSyntax>().FirstOrDefault() is { } assignment && used.Ancestors().Contains(assignment.Right))));

        // float2 v = a; if (条件) { v = b; } の後で使用しているか。
        bool IsReplacedInBranch(IdentifierExpressionSyntax used, VariableDeclaratorSyntax variable, ExpressionSyntax first)
        {
            IdentifierExpressionSyntax[] written =
            [
                .. (HlslConstantEvaluator.FunctionOf(variable)?.Body?.DescendantNodesAndSelf() ?? []).OfType<IdentifierExpressionSyntax>()
                    .Where(i => i.Name == variable.Name && !IsReadOnly(i)),
            ];

            if (written is not [{ Parent: AssignmentExpressionSyntax { OperatorToken.Text: "=", Parent: ExpressionStatementSyntax statement } assignment } target]
                || !ReferenceEquals(assignment.Left, target)
                || IsSame(first, assignment.Right)
                || (statement.Parent is BlockStatementSyntax ? statement.Parent.Parent : statement.Parent) is not IfStatementSyntax { Parent: BlockStatementSyntax outer } branch
                || !IsRuntimeCondition(branch.Condition)
                || branch.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or JumpStatementSyntax))
            {
                return false;
            }

            return used.Ancestors().Contains(outer)
                && !used.Ancestors().Contains(branch)
                && used.Identifier.Span.Start > target.Identifier.Span.Start
                && ReferenceEquals(used.Identifier.Source, target.Identifier.Source);
        }

        static bool IsReadOnly(IdentifierExpressionSyntax identifier)
        {
            ExpressionSyntax value = identifier;

            while (value.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
            {
                value = (ExpressionSyntax)value.Parent;
            }

            return value.Parent is not (PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax)
                && !(value.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, value))
                && !(value.Parent is InvocationExpressionSyntax { TargetName: { } name } && !Evaluations.Contains(name));
        }

        static bool IsSame(ExpressionSyntax first, ExpressionSyntax second)
            => first.DescendantTokens().Select(t => t.Text).SequenceEqual(second.DescendantTokens().Select(t => t.Text));
    }

    /// <summary>SPIR-V に変換する場合の、渡した値の問題。</summary>
    /// <remarks>変数を直接渡す場合に、その変数かメンバーの宣言に付けた <c>nointerpolation</c> だけを確認する。計算した値は受け付ける。</remarks>
    private static string? SpirvProblem(ExpressionTypeBinder binder, AnalyzedProgram program, ExpressionSyntax value)
    {
        List<string> members = [];

        while (value is MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax or ElementAccessExpressionSyntax)
        {
            if (value is MemberAccessExpressionSyntax { Name: var member })
            {
                members.Insert(0, member);
            }

            value = value switch
            {
                MemberAccessExpressionSyntax access => access.Target,
                ElementAccessExpressionSyntax element => element.Target,
                _ => ((ParenthesizedExpressionSyntax)value).Expression,
            };
        }

        if (value is not IdentifierExpressionSyntax identifier || binder.ResolveName(identifier).Candidates is not [{ Declarator: { } declarator }])
        {
            return null;
        }

        (TypeSyntax Type, IEnumerable<ShaderSyntaxToken> Modifiers)? declared = declarator switch
        {
            ParameterSyntax parameter => (parameter.Type, parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens)),
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable } => (variable.Type, variable.ModifierTokens.Concat(variable.Type.ModifierTokens)),
            _ => null,
        };

        foreach (string member in members)
        {
            if (declared is not { } current || program.Structs.Where(s => s.Name == current.Type.Name).ToArray() is not [{ } structure])
            {
                break;
            }

            if (structure.Fields.Where(f => f.Variables.Any(v => v.Name == member)).ToArray() is not [{ } field])
            {
                return null;
            }

            declared = (field.Type, field.ModifierTokens.Concat(field.Type.ModifierTokens));
        }

        return declared is { } last && !IsNotInterpolated(last.Modifiers) ? $"'{members.LastOrDefault() ?? identifier.Name}' の宣言に nointerpolation がありません" : null;
    }

    /// <summary>補間しない入力の問題。</summary>
    private static string? InterpolationProblem(ShaderCompilation compilation, AnalyzedProgram program, ParameterSyntax parameter, ImmutableArray<string> members)
    {
        IEnumerable<ShaderSyntaxToken> modifiers = parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens);

        if (modifiers.Any(t => t.Text is "out" or "inout" or "uniform"))
        {
            return null;
        }

        bool notInterpolated = IsNotInterpolated(modifiers);
        string type = parameter.Type.Name;
        ImmutableArray<SemanticSyntax> semantics = parameter.Semantics;

        foreach (string member in members)
        {
            if (program.Structs.Where(s => s.Name == type).ToArray() is not [{ } structure])
            {
                break;
            }

            if (structure.Fields.Where(f => f.Variables.Any(v => v.Name == member)).ToArray() is not [{ } field])
            {
                return null;
            }

            notInterpolated |= IsNotInterpolated(field.ModifierTokens.Concat(field.Type.ModifierTokens));
            type = field.Type.Name;
            semantics = semantics.IsEmpty ? field.Variables.First(v => v.Name == member).Semantics : semantics;
        }

        if (!compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
        {
            return null;
        }

        return notInterpolated ? "nointerpolation を付けた入力を渡しています"
            : shape.BaseName is "int" or "uint" or "bool" ? $"補間できない {type} の入力を渡しています"
            : semantics.Any(s => s.Name.Equals("SV_Position", StringComparison.OrdinalIgnoreCase)) ? "SV_Position の入力を渡しています"
            : null;
    }

    /// <summary>渡した値の問題。問題がなければ (か判断できなければ) <see langword="null"/>。</summary>
    private static string? Problem(ExpressionTypeBinder binder, AnalyzedProgram program, Frame frame, ExpressionSyntax value, ImmutableArray<string> path, bool slang, int depth)
    {
        // s.a.b のメンバーの並びを、根の名前から順に集める。
        List<string> members = [.. path];
        ExpressionSyntax root = value;

        while (root is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access)
        {
            members.Insert(0, access.Name);
            root = access.Target;
        }

        switch (value)
        {
            case ParenthesizedExpressionSyntax parenthesized when !slang && depth <= 16:
                return Problem(binder, program, frame, parenthesized.Expression, path, slang, depth + 1);

            case CastExpressionSyntax cast when !slang && IsNumberConversion(binder, cast):
                return ComputedValue;

            case ElementAccessExpressionSyntax element when !slang && IsRuntimeComponent(binder, element, frame.Constants):
                return ComputedValue;

            case CastExpressionSyntax cast when !slang && depth <= 16:
                return Problem(binder, program, frame, cast.Operand, path, slang, depth + 1);

            case LiteralExpressionSyntax when !slang:
                return ConstantValue;

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" } when !slang:
                return "計算した値を渡しています";

            // 1 倍や 0 の加減算は、DXC が取り除く場合がある。
            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" } binary when !slang && (IsFloatSum(binder, binary) || (!IsNeutral(binary.Left, binary) && !IsNeutral(binary.Right, binary))):
                return "計算した値を渡しています";

            case InvocationExpressionSyntax { TargetName: { } name } call when !slang && depth <= 16:
                return !program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Any(f => f.Name == name) && Computations.Contains(name) ? "計算した値を渡しています"
                    : binder.TypeSystem.TryDescribeNumeric(name, out _) ? call.ArgumentExpressions.Select(a => Problem(binder, program, frame, a, [], slang, depth + 1)).FirstOrDefault(p => p is not null)
                    : null;

            default:
                break;
        }

        bool IsNeutral(ExpressionSyntax operand, BinaryExpressionSyntax binary)
            => frame.Constants.Evaluate(operand) is { Value: var known } && (known == 0 || (binary.OperatorToken.Text is "*" or "/" && known is 1 or -1));

        if (depth > 16 || root is not IdentifierExpressionSyntax identifier || binder.ResolveName(identifier).Candidates is not [var candidate])
        {
            return null;
        }

        switch (candidate.Declarator)
        {
            case ParameterSyntax parameter when frame.Entry.ParameterList.Contains(parameter):
                return InputProblem(program, parameter, members, slang);

            case ParameterSyntax parameter when !slang:
                return frame.ArgumentsOf(parameter).Select(a => Problem(binder, program, frame, a, [.. members], slang, depth + 1)).FirstOrDefault(p => p is not null);

            case VariableDeclaratorSyntax { IsArray: false, Initializer: { } initializer, Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } } local
                when !slang && !frame.Constants.IsWritten(local, HlslConstantEvaluator.FunctionOf(local)?.Body):
                return Problem(binder, program, frame, initializer, [.. members], slang, depth + 1);

            case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable:
                return declaration.Parent switch
                {
                    LocalDeclarationStatementSyntax when slang => $"局所変数 '{variable.Name}' を渡しています",
                    CompilationUnitSyntax or NamespaceDeclarationSyntax or ConstantBufferDeclarationSyntax => $"グローバル変数 '{variable.Name}' を渡しています",
                    _ => null,
                };

            default:
                return null;
        }
    }

    /// <summary>エントリポイントの仮引数 (とそのフィールド) の問題。</summary>
    private static string? InputProblem(AnalyzedProgram program, ParameterSyntax parameter, List<string> members, bool slang)
    {
        bool interpolationFree = IsNotInterpolated(parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens));
        string type = parameter.Type.Name;
        string name = parameter.Name;

        foreach (string member in members)
        {
            if (program.Structs.FirstOrDefault(s => s.Keyword.Text is "struct" && s.Name == type) is not { } structure)
            {
                // ベクトルの成分 (c.x)。slangc は誤りにする。DXC は、ベクトルの補間を確認する。
                if (slang)
                {
                    return $"入力 '{name}' の成分 '{member}' を渡しています";
                }

                break;
            }

            if (structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == member)) is not { } field)
            {
                return null;
            }

            interpolationFree |= IsNotInterpolated(field.ModifierTokens.Concat(field.Type.ModifierTokens));
            type = field.Type.Name;
            name = $"{name}.{member}";
        }

        if (interpolationFree || (slang && !Scalars.Contains(type)) || program.Structs.Any(s => s.Name == type))
        {
            return null;
        }

        return $"入力 '{name}' に nointerpolation がありません";
    }

    /// <summary>検査するエントリポイントと、そこから到達する呼び出し。</summary>
    /// <param name="Entry">エントリポイント。</param>
    /// <param name="CallSites">関数ごとの、到達する呼び出し。</param>
    /// <param name="Constants">変数を書き換えるかを判定する仕組み。</param>
    private sealed record Frame(FunctionDeclarationSyntax Entry, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> CallSites, HlslConstantEvaluator Constants)
    {
        /// <summary>書き換えない仮引数に渡した、取り除かれない呼び出しの実引数。</summary>
        public IEnumerable<ExpressionSyntax> ArgumentsOf(ParameterSyntax parameter)
        {
            if (parameter.Parent is not FunctionDeclarationSyntax { Body: { } body } function
                || parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(t => t.Text is "out" or "inout")
                || Constants.IsWritten(parameter.Name, body)
                || !CallSites.TryGetValue(function, out List<InvocationExpressionSyntax>? calls))
            {
                yield break;
            }

            int index = function.ParameterList.ToList().IndexOf(parameter);

            foreach (InvocationExpressionSyntax call in calls)
            {
                if (HlslConstantEvaluator.FunctionOf(call)?.Body is { } caller
                    && !IsUnused(call)
                    && !StageRestrictedFeatureAnalyzer.MayBeRemoved(call, caller, Constants)
                    && call.ArgumentExpressions.ElementAtOrDefault(index) is { } argument)
                {
                    yield return argument;
                }
            }
        }
    }

    private static bool IsNotInterpolated(IEnumerable<ShaderSyntaxToken> modifiers) => modifiers.Any(t => t.Text is "nointerpolation" or "pervertex");
}
