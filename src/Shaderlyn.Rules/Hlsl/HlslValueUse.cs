using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>式の値が、シェーダーの出力に確実に影響するかを判定する。</summary>
/// <remarks>コンパイラは、使用しない値を求める命令を取り除いた後に検証する。取り除かれないことを示せない場合は、影響しないものとする。</remarks>
internal sealed class HlslValueUse(ShaderCompilation compilation, AnalyzedProgram program, HlslConstantEvaluator constants, HlslAggregateTypes types, FunctionDeclarationSyntax entry)
{
    private const int MaxDepth = 12;

    /// <summary>値の全体を結果に使用する、引数が 1 つの組み込み関数。</summary>
    private static readonly FrozenSet<string> Unary = new[]
    {
        "abs", "acos", "all", "any", "asfloat", "asin", "asint", "asuint", "atan", "ceil", "cos", "cosh", "countbits", "ddx", "ddx_coarse", "ddx_fine", "ddy", "ddy_coarse", "ddy_fine",
        "degrees", "exp", "exp2", "f16tof32", "f32tof16", "firstbithigh", "firstbitlow", "floor", "frac", "fwidth", "isinf", "isnan", "length", "log", "log10", "log2", "normalize",
        "radians", "rcp", "reversebits", "round", "rsqrt", "saturate", "sign", "sin", "sinh", "sqrt", "tan", "tanh", "trunc",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>ほかの引数が 0 の場合と、同じ値の場合を除き、値を結果に使用する組み込み関数。</summary>
    private static readonly FrozenSet<string> Combining = new[] { "asdouble", "atan2", "cross", "distance", "dot", "fma", "fmod", "lerp", "mad", "max", "min", "mul", "pow", "reflect", "smoothstep", "step" }.ToFrozenSet(StringComparer.Ordinal);

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
    private readonly Dictionary<SyntaxNode, Dictionary<SyntaxNode, int>> _orders = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SyntaxNode> _visiting = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Question, Answer> _answers = [];
    private readonly Dictionary<Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>>, (object Origin, ImmutableSortedDictionary<int, int> Sites)> _origins = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(object Origin, string Sites), Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>>> _contexts = [];
    private readonly Dictionary<SyntaxNode, int> _numbers = new(ReferenceEqualityComparer.Instance);
    private Limits _limits = new();

    /// <summary>引数から結果を求めるだけの組み込み関数か。</summary>
    internal static bool IsPureFunction(string name) => Unary.Contains(name) || Combining.Contains(name) || name == "clamp" || (HlslTypeSystem.Instance.IsBuiltInTypeName(name) && char.IsAsciiDigit(name[^1]));

    /// <summary>値が出力に影響するか。</summary>
    /// <param name="value">値を求める式。</param>
    /// <param name="function">式を含む関数。</param>
    /// <param name="calls">エントリポイントから到達する、<paramref name="function"/> の呼び出し。</param>
    public bool IsOutput(ExpressionSyntax value, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls)
        => Reaches(value, function, calls, false, 0);

    /// <summary><c>GetDimensions</c> が引数に返す大きさを、シェーダーの出力に使用するか。</summary>
    public bool IsDimensionsOutput(InvocationExpressionSyntax call, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls)
        => function.Body is { } body && !StageRestrictedFeatureAnalyzer.MayBeRemoved(call, body, constants)
           && call.ArgumentExpressions.Any(a => IsReturned(a, call, body, function, calls, false, 0));

    /// <param name="node">値を持つ式。</param>
    /// <param name="function">式を含む関数。</param>
    /// <param name="calls">関数ごとの呼び出し。</param>
    /// <param name="isPartial">値が、式の成分の一部だけに含まれるか。</param>
    /// <param name="depth">値を受け渡した数。</param>
    private bool Reaches(ExpressionSyntax node, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, bool isPartial, int depth)
        => !IsTooDeep(depth) && Ask(new(string.Empty, node, null, function, calls, isPartial, null), depth, () => ReachesFrom(node, function, calls, isPartial, depth));

    private bool ReachesFrom(ExpressionSyntax node, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, bool isPartial, int depth)
    {
        if (function.Body is not { } body || StageRestrictedFeatureAnalyzer.MayBeRemoved(node, body, constants)
            || StageRestrictedFeatureAnalyzer.IsInBranchNotTaken(node, function, calls, () => _binder))
        {
            return false;
        }

        ExpressionSyntax child = node;

        while (true)
        {
            switch (child.Parent)
            {
                case ParenthesizedExpressionSyntax or PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "+" or "~" or "!" }:
                    break;

                case CastExpressionSyntax cast when !isPartial || HaveSameShape(cast, child):
                    break;

                case BinaryExpressionSyntax binary:
                    ExpressionSyntax other = ReferenceEquals(binary.Left, child) ? binary.Right : binary.Left;

                    if (binary.OperatorToken.Text == "," ? ReferenceEquals(binary.Left, child) : !Combines(binary.OperatorToken.Text, child, other))
                    {
                        return false;
                    }

                    break;

                case ConditionalExpressionSyntax conditional when ReferenceEquals(conditional.Condition, child)
                    ? isPartial || HaveSameTokens(conditional.WhenTrue, conditional.WhenFalse)
                    : constants.Evaluate(conditional.Condition) is { } chosen && chosen.Value != 0 != ReferenceEquals(conditional.WhenTrue, child):
                    return false;

                case ConditionalExpressionSyntax:
                    break;

                // 成分の一部だけに値を含む場合は、参照する成分に含まれるとは限らない。
                case MemberAccessExpressionSyntax member when !isPartial && ReferenceEquals(member.Target, child):
                    break;

                case ElementAccessExpressionSyntax element when !isPartial && ReferenceEquals(element.Target, child):
                    break;

                case ElementAccessExpressionSyntax element when ReferenceEquals(element.Index, child):
                    // 添字は、要素を使用する場合に使用される。
                    if (element.Parent is AssignmentExpressionSyntax stored && ReferenceEquals(stored.Left, element))
                    {
                        return IsResource(element.Target);
                    }

                    if (!IsResource(element.Target))
                    {
                        return false;
                    }

                    isPartial = false;
                    break;

                // ジオメトリシェーダーの出力。
                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Append" } stream } when IsOutputStream(stream.Target):
                    return true;

                // リソースのメソッドの呼び出しと、値をそのまま返す構造体のメソッドの呼び出し。
                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax called } invocation when ReferenceEquals(called, child):
                    if (IsResource(called.Target) ? called.Name.StartsWith("Load", StringComparison.Ordinal) || called.Name.StartsWith("Sample", StringComparison.Ordinal) || called.Name.StartsWith("Gather", StringComparison.Ordinal)
                        : ReturnsField(invocation))
                    {
                        child = invocation;
                        continue;
                    }

                    return IsResource(called.Target) && (called.Name.StartsWith("Store", StringComparison.Ordinal) || called.Name is "Append");

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax method } invocation when !ReferenceEquals(method, child):
                    if (!IsResource(method.Target))
                    {
                        return false;
                    }

                    if (method.Name.StartsWith("Store", StringComparison.Ordinal) || method.Name is "Append" || method.Name.StartsWith("Interlocked", StringComparison.Ordinal))
                    {
                        return true;
                    }

                    if (!method.Name.StartsWith("Sample", StringComparison.Ordinal) && !method.Name.StartsWith("Load", StringComparison.Ordinal) && !method.Name.StartsWith("Gather", StringComparison.Ordinal))
                    {
                        return false;
                    }

                    isPartial = false;
                    child = invocation;
                    continue;

                case InvocationExpressionSyntax { TargetName: { } name } invocation:
                    if (TryGetShape(name, out int rows, out int columns))
                    {
                        isPartial |= rows * columns > 1 && invocation.ArgumentExpressions.Count() > 1;
                        break;
                    }

                    if (compilation.GetFunctionDeclarations(name, program).IsEmpty)
                    {
                        if (name == "clip" || name.StartsWith("Interlocked", StringComparison.Ordinal))
                        {
                            return true;
                        }

                        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];

                        // 結果を out の引数に返す組み込み関数。
                        if (name is "sincos" or "modf" or "frexp" or "asuint" && arguments.Length > 1 && ReferenceEquals(arguments[0], child)
                            && arguments.Skip(1).Any(a => IsReturned(a, invocation, body, function, calls, isPartial, depth)))
                        {
                            return true;
                        }

                        if (!(arguments.Length == 1 && Unary.Contains(name))
                            && !(Combining.Contains(name) && arguments.All(a => ReferenceEquals(a, child) || (!HaveSameTokens(a, child) && (name == "max" || constants.Evaluate(a) is not { Value: 0 }))))
                            && !(name == "clamp" && arguments is [_, { } low, { } high] && !HaveSameTokens(low, high)))
                        {
                            return false;
                        }

                        isPartial &= name is not ("all" or "any" or "length" or "distance" or "dot");
                        break;
                    }

                    // 呼び出した関数が書き換えない inout の仮引数に渡した値は、呼び出した後も残る。
                    if (ModifiedParameterOf(invocation, child) is (_, { } modified) && modified.ModifierTokens.Any(m => m.Text == "inout"))
                    {
                        return (IsPreserved(invocation, child) && IsReturned(child, invocation, body, function, calls, isPartial, depth))
                               || (!isPartial && ModifiedParameterOf(invocation, child) is ({ Body: { } modifying } reading, _)
                                   && Visit(modified, () => IsVariableRead(modified.Name, null, null, modifying, reading, OnlyFrom(calls, reading, invocation), false, depth + 1)));
                    }

                    // 利用者の関数に渡した値は、仮引数の使用をたどる。
                    if (isPartial || ParameterOf(invocation, child) is not ({ } callee, { } parameter))
                    {
                        return false;
                    }

                    return callee.Body is { } inner
                           && Visit(parameter, () => IsVariableRead(parameter.Name, null, null, inner, callee, OnlyFrom(calls, callee, invocation), false, depth + 1));

                // 構造体の変数の初期値では、対応するフィールドの使用をたどる。
                case InitializerListExpressionSyntax { Parent: VariableDeclaratorSyntax initialized } list when FieldOf(list, child, initialized) is { } field:
                    return IsVariableRead(initialized.Name, null, list, body, function, calls, isPartial, depth, ["." + field]);

                case InitializerListExpressionSyntax list:
                    isPartial |= list.ChildNodes().Count() > 1;
                    break;

                case VariableDeclaratorSyntax declarator:
                    return IsVariableRead(declarator.Name, null, child, body, function, calls, isPartial, depth);

                case AssignmentExpressionSyntax assignment when ReferenceEquals(assignment.Right, child):
                    return IsStored(assignment, body, function, calls, isPartial, depth) || (assignment.Parent is not ExpressionStatementSyntax && Reaches(assignment, function, calls, isPartial, depth + 1));

                case ReturnStatementSyntax:
                    return ReferenceEquals(function, entry)
                           || (calls.TryGetValue(function, out List<InvocationExpressionSyntax>? sites)
                               && sites.Any(s => s.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } caller ? Reaches(s, caller, calls, isPartial, depth + 1) : IsInitialValueRead(s)));

                case IfStatementSyntax branch when ReferenceEquals(branch.Condition, child):
                    return !MayBeEquivalent(branch, body, calls, depth) && (HasEffect(branch.ThenStatement) || HasEffect(branch.ElseStatement));

                case ForStatementSyntax loop when ReferenceEquals(loop.Condition, child):
                    return HasEffect(loop.Body);

                case WhileStatementSyntax loop:
                    return HasEffect(loop.Body);

                case DoWhileStatementSyntax loop:
                    return HasEffect(loop.Body);

                case SwitchStatementSyntax choice when ReferenceEquals(choice.Expression, child):
                    return choice.Statements.Any(HasEffect);

                default:
                    return false;
            }

            child = (ExpressionSyntax)child.Parent;
        }

        // 呼び出しの結果を初期値にした static 変数を、出力に使用するか。
        bool IsInitialValueRead(InvocationExpressionSyntax site)
            => site.Parent is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable && declaration.HasModifier("static")
               && calls.Keys.Append(entry).Distinct().Any(f => f.Body?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
                   .Any(i => i.Name == variable.Name && _binder.ResolveName(i).Kind == DeclaredNameKind.Global && !IsWriteTarget(i) && Reaches(i, f, calls, isPartial, depth + 1)) == true);

        // 出力に直接影響する文を含むか。
        bool HasEffect(StatementSyntax? statement)
            => statement is not null && statement.DescendantNodesAndSelf().Any(n => n switch
            {
                InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax method } => method.Name.StartsWith("Store", StringComparison.Ordinal) && IsResource(method.Target),
                AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax element } => IsResource(element.Target),
                AssignmentExpressionSyntax { Right: { } right } assignment => constants.Evaluate(right) is null && Reaches(right, function, calls, false, depth + 1),
                ReturnStatementSyntax { Expression: not null } => ReferenceEquals(function, entry),
                JumpStatementSyntax jump => jump.Keyword.Text == "discard",
                _ => false,
            });
    }

    private bool IsOutputStream(ExpressionSyntax target)
        => target is IdentifierExpressionSyntax identifier
           && _binder.ResolveName(identifier).Candidates is [{ Type.TypeName: { } type }]
           && type.Split('<')[0] is "PointStream" or "LineStream" or "TriangleStream";

    /// <summary>条件が成り立つ場合と成り立たない場合に、同じ結果になる可能性があるか。</summary>
    /// <remarks>名前の違う関数が同じ計算をする場合があるため、両側に処理があり、利用者の関数を呼び出す分岐は区別できないものとする。</remarks>
    private bool MayBeEquivalent(IfStatementSyntax branch, BlockStatementSyntax body, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, int depth)
    {
        ReturnStatementSyntax[] returned = [.. branch.ThenStatement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>()];

        return HaveSameTokens(branch.ThenStatement, branch.ElseStatement)
               || ((branch.ElseStatement is not null || returned.Length > 0)
                   && !AreDistinctCalls(branch.ThenStatement, branch.ElseStatement ?? Following(branch), calls, depth)
                   && branch.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                       .Any(c => !ContainsNode(branch.Condition, c) && c.TargetName is { } name && !compilation.GetFunctionDeclarations(name, program).IsEmpty))
               || (returned.Length > 0
                   && body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Where(r => !ContainsNode(branch, r)).Any(r => returned.Any(t => HaveSameTokens(t, r))));
    }

    /// <summary><c>else</c> を省略した <c>if</c> の次の文。</summary>
    private static StatementSyntax? Following(IfStatementSyntax branch)
        => branch.Parent is BlockStatementSyntax block ? block.Statements.SkipWhile(s => !ReferenceEquals(s, branch)).ElementAtOrDefault(1) : null;

    /// <summary>利用者の関数を呼び出す分岐の、両側の結果が異なることを確認できるか。</summary>
    /// <remarks>
    /// 片側だけが定数を返す場合、関数がリソースへ書き込む場合、繰り返しの回数が実行時に決まるループを含む場合、使用するグローバル変数が異なる場合が対象になる。
    /// コンパイラは、書き込みとループを含む処理を 1 つにまとめない。
    /// </remarks>
    private bool AreDistinctCalls(StatementSyntax first, StatementSyntax? second, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, int depth)
    {
        if (second is null)
        {
            return false;
        }

        FunctionDeclarationSyntax[] left = CalleesOf(first);
        FunctionDeclarationSyntax[] right = CalleesOf(second);

        return left.Any(WritesResource) || right.Any(WritesResource)
            || left.Concat(right).Any(HasRuntimeLoop)
            || (IsReturn(first) && IsReturn(second) && left.Length == 1 && right.Length == 1 && !InputsOf(left[0]).SetEquals(InputsOf(right[0])))
            || (IsConstantReturn(second) && left is [{ } called] && ReturnsVariable(called))
            || (IsConstantReturn(first) && right is [{ } other] && ReturnsVariable(other));

        FunctionDeclarationSyntax[] CalleesOf(StatementSyntax statement)
            => [.. statement.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => c.TargetName is not null)
                .SelectMany(c => compilation.GetFunctionDeclarations(c.TargetName!, program).Where(d => d.Body is not null))];

        static bool IsReturn(StatementSyntax statement) => (statement is BlockStatementSyntax { Statements: [{ } only] } ? only : statement) is ReturnStatementSyntax;

        bool HasRuntimeLoop(FunctionDeclarationSyntax function)
            => function.Body!.DescendantNodesAndSelf().OfType<ForStatementSyntax>().Any(l => l.Condition is not null && IndexRangeAnalyzer.ValuesOf(l, constants) is null);

        // 戻り値を求めるために使用する、値が実行時に決まるグローバル変数。
        HashSet<string> InputsOf(FunctionDeclarationSyntax function) => function.Body!.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
            .Where(i => _binder.ResolveName(i) is { Kind: DeclaredNameKind.Global } && constants.Evaluate(i) is null && Reaches(i, function, calls, false, depth + 1))
            .Select(i => i.Name).ToHashSet(StringComparer.Ordinal);

        bool WritesResource(FunctionDeclarationSyntax function) => function.Body!.Statements.Any(s => s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax element } } && IsResource(element.Target));

        bool IsConstantReturn(StatementSyntax statement)
            => (statement is BlockStatementSyntax { Statements: [{ } only] } ? only : statement) is ReturnStatementSyntax { Expression: { } value } && constants.Evaluate(value) is not null;

        bool ReturnsVariable(FunctionDeclarationSyntax function)
            => first.DescendantNodesAndSelf().Concat(second.DescendantNodesAndSelf()).OfType<ReturnStatementSyntax>().Any(r => r.Expression is InvocationExpressionSyntax call && call.TargetName == function.Name)
               && function.Body!.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().All(r => r.Expression is { } value && constants.Evaluate(value) is null && value.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any());
    }

    /// <summary>代入先が、出力に影響するか。</summary>
    private bool IsStored(
        AssignmentExpressionSyntax assignment, BlockStatementSyntax body, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, bool isPartial, int depth)
    {
        if (HlslWrite.RootOf(assignment.Left) is not { } root)
        {
            return false;
        }

        if (assignment.Left.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Any(e => IsResource(e.Target)))
        {
            return true;
        }

        if (_binder.ResolveName(root) is not { Candidates: [{ } declared] })
        {
            return false;
        }

        bool isWhole = ReferenceEquals(assignment.Left, root);

        if (declared.Declarator is ParameterSyntax parameter)
        {
            if (!parameter.ModifierTokens.Any(m => m.Text is "out" or "inout"))
            {
                return IsVariableRead(root.Name, isWhole ? null : assignment.Left, assignment, body, function, calls, isPartial, depth);
            }

            return IsPassedBack(parameter, isWhole ? null : assignment.Left, assignment, body, function, calls, isPartial, depth);
        }

        return (declared.Declarator is VariableDeclaratorSyntax variable && variable.Ancestors().Contains(function) || IsPrivateStatic(root, function, calls))
               && IsVariableRead(root.Name, isWhole ? null : assignment.Left, assignment, body, function, calls, isPartial, depth);
    }

    /// <summary>呼び出しが引数の変数に返した値を、出力に使用するか。</summary>
    private bool IsReturned(
        ExpressionSyntax argument, InvocationExpressionSyntax call, BlockStatementSyntax body, FunctionDeclarationSyntax function,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, bool isPartial, int depth, string[]? path = null)
    {
        if (HlslWrite.RootOf(argument) is not { } root || _binder.ResolveName(root) is not { Candidates: [{ } declared] })
        {
            return false;
        }

        bool isWhole = ReferenceEquals(argument, root);

        // 関数の出力に直接返す場合。
        if (declared.Declarator is ParameterSyntax parameter && parameter.ModifierTokens.Any(m => m.Text is "out" or "inout"))
        {
            return IsPassedBack(parameter, isWhole ? null : argument, call, body, function, calls, isPartial, depth);
        }

        return (declared.Declarator is ParameterSyntax || (declared.Declarator is VariableDeclaratorSyntax variable && variable.Ancestors().Contains(function)) || IsPrivateStatic(root, function, calls))
            && (IsVariableRead(root.Name, isWhole ? null : argument, call, body, function, calls, isPartial || path is not null, depth)
                || (isWhole && path is not null && IsVariableRead(root.Name, null, call, body, function, calls, isPartial, depth, path)));
    }

    /// <summary><c>out</c> か <c>inout</c> の仮引数に入れた値を、関数の中か、呼び出し元で使用するか。</summary>
    private bool IsPassedBack(
        ParameterSyntax parameter, ExpressionSyntax? part, ExpressionSyntax writer, BlockStatementSyntax body, FunctionDeclarationSyntax function,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, bool isPartial, int depth)
    {
        if (IsTooDeep(depth))
        {
            return false;
        }

        if (!IsOverwritten(parameter.Name, part, writer, body))
        {
            if (ReferenceEquals(function, entry))
            {
                return true;
            }

            int index = function.ParameterList.TakeWhile(p => !ReferenceEquals(p, parameter)).Count();
            string[]? written = part is null ? null : PathOf(part);

            if (calls.TryGetValue(function, out List<InvocationExpressionSyntax>? sites)
                && sites.Any(s => s.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { Body: { } outer } caller && !ReferenceEquals(caller, function)
                    && s.ArgumentExpressions.ElementAtOrDefault(index) is { } argument
                    && IsReturned(argument, s, outer, caller, calls, isPartial || (part is not null && written is null), depth + 1, written)))
            {
                return true;
            }
        }

        return IsVariableRead(parameter.Name, part, writer, body, function, calls, isPartial, depth);
    }

    /// <summary>1 つの関数だけが使用する、関数の外の <c>static</c> 変数か。その関数のローカル変数と同じく値をたどれる。</summary>
    private bool IsPrivateStatic(IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls)
        => _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }] }
           && declaration.HasModifier("static")
           && calls.Keys.Append(entry).Where(f => !ReferenceEquals(f, function))
               .All(f => f.Body?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == identifier.Name) != true);

    /// <summary>構造体のメソッドが、書き換えていないフィールドの値を返すか。</summary>
    private bool ReturnsField(InvocationExpressionSyntax call)
        => compilation.ResolveCallee(call, program) is { Parent: StructDeclarationSyntax structure, Body: { } body }
           && body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().ToArray() is [{ Expression: { } value }]
           && !body.DescendantNodesAndSelf().Any(n => n is AssignmentExpressionSyntax or InvocationExpressionSyntax)
           && HlslWrite.RootOf(value) is { } root && structure.Fields.SelectMany(f => f.Variables).Any(v => v.Name == root.Name) && _binder.ResolveName(root).Kind != DeclaredNameKind.Local;

    /// <summary>構造体の変数の初期化子の要素に対応する、フィールドの名前。要素とフィールドが 1 つずつ対応しない場合は <see langword="null"/>。</summary>
    private string? FieldOf(InitializerListExpressionSyntax list, ExpressionSyntax element, VariableDeclaratorSyntax variable)
    {
        ExpressionSyntax[] values = [.. list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()];

        if (variable is not { IsArray: false, Parent: VariableDeclarationSyntax declaration }
            || program.Structs.Where(s => s.Name == declaration.Type.Name).ToArray() is not [{ BaseTypeName: null } structure])
        {
            return null;
        }

        (string Type, VariableDeclaratorSyntax Field)[] fields = [.. structure.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables.Select(v => (f.Type.Name, v)))];

        return fields.Length == values.Length && fields.Zip(values).All(p => !p.First.Field.IsArray && types.TypeOf(p.Second) is { IsArray: false } type && type.Name == p.First.Type)
            ? fields[Array.IndexOf(values, element)].Field.Name
            : null;
    }

    /// <summary>変数に入れた値を、後の式が読み取り、出力に使用するか。</summary>
    /// <param name="name">変数の名前。</param>
    /// <param name="part">成分に代入した場合は、代入先。</param>
    /// <param name="writer">値を入れる式。仮引数の場合は <see langword="null"/>。</param>
    /// <param name="body">関数の本体。</param>
    /// <param name="function">関数。</param>
    /// <param name="calls">関数ごとの呼び出し。</param>
    /// <param name="isPartial">値が、変数の成分の一部だけに含まれるか。</param>
    /// <param name="depth">値を受け渡した数。</param>
    /// <param name="path">値を入れたフィールドと要素の位置 (<see cref="PathOf"/>)。変数の全体に入れた場合は <see langword="null"/>。</param>
    private bool IsVariableRead(
        string name,
        ExpressionSyntax? part,
        ExpressionSyntax? writer,
        BlockStatementSyntax body,
        FunctionDeclarationSyntax function,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls,
        bool isPartial,
        int depth,
        string[]? path = null)
        => !IsTooDeep(depth) && Ask(new(name, part, writer, function, calls, isPartial, path is null ? null : string.Join(' ', path)), depth, () => IsReadAfter(name, part, writer, body, function, calls, isPartial, depth, path));

    private bool IsReadAfter(
        string name,
        ExpressionSyntax? part,
        ExpressionSyntax? writer,
        BlockStatementSyntax body,
        FunctionDeclarationSyntax function,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls,
        bool isPartial,
        int depth,
        string[]? path)
    {
        VariableDeclaratorSyntax[] declared = [.. body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Name == name)];

        if (declared.Length + function.ParameterList.Count(p => p.Name == name) > 1)
        {
            return false;
        }

        Dictionary<SyntaxNode, int> order = OrderOf(body);
        int start = writer is null ? -1 : order[writer];

        return body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
            .Where(i => i.Name == name && (order[i] > start || IsReadInNextIteration(i)) && (writer is null || !i.Ancestors().Contains(writer)) && !IsWriteTarget(i) && !IsOverwritten(name, part, writer, body, i))
            .Any(i =>
            {
                if (path is not null)
                {
                    return ReachesAt(i, path, function, calls, isPartial, depth);
                }

                if (part is null)
                {
                    return Reaches(i, function, calls, isPartial, depth + 1);
                }

                // 基底の型に変換した変数への代入は、同じ型に変換した値と、基底のフィールドを変える。
                if (part is CastExpressionSyntax { Operand: IdentifierExpressionSyntax } converted)
                {
                    return i.Parent switch
                    {
                        CastExpressionSyntax same when same.Type.Name == converted.Type.Name => Reaches(same, function, calls, isPartial, depth + 1),
                        MemberAccessExpressionSyntax inherited when ReferenceEquals(inherited.Target, i) && HasField(converted.Type.Name, inherited.Name) => Reaches(inherited, function, calls, isPartial, depth + 1),
                        _ => false,
                    };
                }

                ExpressionSyntax access = i;

                while (!HaveSameTokens(access, part) && access.Parent is ExpressionSyntax outer and (MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
                       && ReferenceEquals((outer as MemberAccessExpressionSyntax)?.Target ?? (outer as ElementAccessExpressionSyntax)?.Target, access))
                {
                    access = outer;
                }

                return HaveSameTokens(access, part)
                    ? Reaches(access, function, calls, isPartial, depth + 1)
                    : (ReferenceEquals(access, i) && Reaches(i, function, calls, true, depth + 1)) || (PathOf(part) is { } written && ReachesAt(i, written, function, calls, isPartial, depth));
            });

        // ループの外で宣言した変数の値は、次の繰り返しで、代入より前の式も読み取る。
        bool IsReadInNextIteration(IdentifierExpressionSyntax identifier)
            => writer?.Ancestors().FirstOrDefault(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax) is ShaderSyntaxNode loop
               && ContainsNode(loop, identifier) && declared is [{ } variable] && !ContainsNode(loop, variable)
               && (loop is not ForStatementSyntax counted || IndexRangeAnalyzer.ValuesOf(counted, constants)?.Count is null or > 1);
    }

    /// <summary>変数から順に参照するフィールドと要素の位置。要素の番号が不明の場合は <see langword="null"/>。</summary>
    /// <remarks>ループのカウンターで参照する要素は、すべての番号を <c>|</c> で並べる。</remarks>
    private string[]? PathOf(ExpressionSyntax part)
    {
        List<string> steps = [];

        for (ExpressionSyntax current = part; current is not IdentifierExpressionSyntax;)
        {
            switch (current)
            {
                case MemberAccessExpressionSyntax member:
                    steps.Insert(0, "." + member.Name);
                    current = member.Target;
                    break;

                case ElementAccessExpressionSyntax { Index: { } index } element when NumbersOf(index) is { } numbers:
                    steps.Insert(0, "|" + string.Join('|', numbers.Select(n => n.ToString(CultureInfo.InvariantCulture))) + "|");
                    current = element.Target;
                    break;

                default:
                    return null;
            }
        }

        return [.. steps];

        IEnumerable<double>? NumbersOf(ExpressionSyntax index)
            => constants.Evaluate(index) is { } constant ? [constant.Value]
                : index is IdentifierExpressionSyntax counter
                  && index.Ancestors().OfType<ForStatementSyntax>().FirstOrDefault(l => l.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Name == counter.Name)) is { } loop
                  && IndexRangeAnalyzer.CounterOf(loop)?.Name == counter.Name ? IndexRangeAnalyzer.ValuesOf(loop, constants) : null;
    }

    /// <summary>構造体や配列の <paramref name="path"/> の位置の値を、出力に使用するか。全体を渡す場合は、渡した先で同じ位置の読み取りをたどる。</summary>
    private bool ReachesAt(ExpressionSyntax whole, string[] path, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, bool isPartial, int depth)
    {
        if (IsTooDeep(depth) || function.Body is not { } body)
        {
            return false;
        }

        if (FindAt(whole, path) is { } found)
        {
            return Reaches(found, function, calls, isPartial, depth + 1);
        }

        switch (whole.Parent)
        {
            case InvocationExpressionSyntax passing when (ParameterOf(passing, whole) ?? ModifiedParameterOf(passing, whole)) is ({ Body: { } inner } callee, { } parameter):
                return !parameter.ModifierTokens.Any(m => m.Text == "out")
                       && Visit(parameter, () => IsVariableRead(parameter.Name, null, null, inner, callee, OnlyFrom(calls, callee, passing), isPartial, depth + 1, path));

            case ReturnStatementSyntax when calls.TryGetValue(function, out List<InvocationExpressionSyntax>? sites):
                return sites.Any(s => s.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } caller && ReachesAt(s, path, caller, calls, isPartial, depth + 1));

            case VariableDeclaratorSyntax declarator:
                return IsVariableRead(declarator.Name, null, whole, body, function, calls, isPartial, depth + 1, path);

            case AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax target } assignment when ReferenceEquals(assignment.Right, whole):
                return _binder.ResolveName(target) is { Candidates: [{ Declarator: VariableDeclaratorSyntax variable }] } && variable.Ancestors().Contains(function)
                       && IsVariableRead(target.Name, null, assignment, body, function, calls, isPartial, depth + 1, path);

            default:
                return false;
        }
    }

    /// <summary>構造体や配列の、<paramref name="path"/> の位置の値を読み取る式。</summary>
    private ExpressionSyntax? FindAt(ExpressionSyntax whole, string[] path)
    {
        ExpressionSyntax access = whole;

        foreach (string step in path)
        {
            switch (access.Parent)
            {
                case MemberAccessExpressionSyntax member when ReferenceEquals(member.Target, access) && "." + member.Name == step:
                    access = member;
                    break;

                case ElementAccessExpressionSyntax { Index: { } index } element when ReferenceEquals(element.Target, access) && constants.Evaluate(index) is { } number
                    && step.Contains(string.Create(CultureInfo.InvariantCulture, $"|{number.Value}|"), StringComparison.Ordinal):
                    access = element;
                    break;

                default:
                    return null;
            }
        }

        return access;
    }

    /// <summary>変数の値を、別の文が書き換える可能性があるか。</summary>
    /// <remarks>
    /// <c>else</c> のない <c>if</c> の中の代入は、前の値を残す場合があるので含めない。
    /// <paramref name="reader"/> を指定した場合は、値を入れてから読み取るまでの間の書き換えだけを調べる。
    /// </remarks>
    private bool IsOverwritten(string name, ExpressionSyntax? part, ExpressionSyntax? writer, BlockStatementSyntax body, IdentifierExpressionSyntax? reader = null)
        => body.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(n =>
        {
            ExpressionSyntax? target = n switch
            {
                AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment => HaveSameTokens(assignment.Left, assignment.Right) ? null : assignment.Left,
                // t *= 0 など、前の値によらない結果になる複合代入。
                AssignmentExpressionSyntax compound when !Combines(compound.OperatorToken.Text[..^1], compound.Left, compound.Right) => compound.Left,
                InvocationExpressionSyntax call when !IsReadOnly(call) => call.ArgumentExpressions.FirstOrDefault(a => HlslWrite.RootOf(a)?.Name == name && !IsPreserved(call, a)),
                _ => null,
            };

            return target is not null && HlslWrite.RootOf(target)?.Name == name && !(part is not null && AreDisjoint(part, target)) && !ReferenceEquals(n, writer) && (writer is null || !n.Ancestors().Contains(writer))
                   && (reader is not null
                       ? IsBetween(n, reader) && !(part is null or CastExpressionSyntax && LeavesOthers(target, reader))
                       : !(writer is not null && OrderOf(body)[n] < OrderOf(body)[writer] && !n.Ancestors().Any(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax)))
                   && !AreExclusive(n, writer)
                   && !n.Ancestors().TakeWhile(a => !ReferenceEquals(a, body)).OfType<IfStatementSyntax>()
                       .Any(b => b.ElseStatement is null && !(writer?.Ancestors().Contains(b) ?? false) && constants.Evaluate(b.Condition) is null && !ContainsNode(b.Condition, n));

            // 値を入れた後に読み取る場合は、その間にある式。次の繰り返しで読み取る場合は、ループの中のすべての式。
            bool IsBetween(ExpressionSyntax other, IdentifierExpressionSyntax read)
            {
                Dictionary<SyntaxNode, int> order = OrderOf(body);
                int start = writer is null ? -1 : order[writer];

                return order[read] < start || (order[other] > start && order[other] < order[read] && !ContainsNode(other, read));
            }
        });

    /// <summary>構造体の一部だけを書き換えた後に、書き換えていないフィールドを含む値を読み取るか。</summary>
    private bool LeavesOthers(ExpressionSyntax target, IdentifierExpressionSyntax reader)
    {
        if (HlslWrite.RootOf(target) is not { } root || ReferenceEquals(target, root)
            || types.TypeOf(root) is not { IsArray: false } type || program.Structs.Where(s => s.Name == type.Name).ToArray() is not [{ } structure]
            || (structure.BaseTypeName is null && structure.Fields.SelectMany(f => f.Variables).Count() < 2))
        {
            return false;
        }

        string written = FirstMember(root);
        string read = FirstMember(reader);

        // 全体の読み取りは、2 つ以上のフィールドを書き換えない場合だけを対象にする。
        return read.Length > 0 ? read != written : root.FirstAncestorOrDefault<FunctionDeclarationSyntax>()?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
            .Where(i => i.Name == root.Name && IsWriteTarget(i)).Select(FirstMember).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).Count() == 1;

        static string FirstMember(IdentifierExpressionSyntax identifier) => identifier.Parent is MemberAccessExpressionSyntax member && ReferenceEquals(member.Target, identifier) ? member.Name : string.Empty;
    }

    /// <summary>同じ <c>if</c> の別々の側にあり、どちらか一方だけを実行する式か。</summary>
    private static bool AreExclusive(ExpressionSyntax first, ExpressionSyntax? second)
        => second is not null && first.Ancestors().OfType<IfStatementSyntax>().Any(b => b.ElseStatement is { } other
            && ((ContainsNode(b.ThenStatement, first) && ContainsNode(other, second)) || (ContainsNode(other, first) && ContainsNode(b.ThenStatement, second))));

    private bool HasField(string structure, string name)
        => program.Structs.Any(s => s.Name == structure && s.Fields.SelectMany(f => f.Variables).Any(v => v.Name == name));

    /// <summary>引数の変数の値が、呼び出した後も必ず残るか。</summary>
    private bool IsPreserved(InvocationExpressionSyntax call, ExpressionSyntax argument)
        => ParameterOf(call, argument) is not null
           || (ModifiedParameterOf(call, argument) is ({ Body: { } body }, { } parameter) && parameter.ModifierTokens.Any(m => m.Text == "inout")
               && Visit(parameter, () => !IsOverwritten(parameter.Name, null, null, body)));

    /// <summary>同じ変数の、重ならないことが明らかな成分か。</summary>
    private static bool AreDisjoint(ExpressionSyntax left, ExpressionSyntax right)
    {
        ShaderSyntaxToken[] first = [.. left.DescendantTokens()];
        ShaderSyntaxToken[] second = [.. right.DescendantTokens()];

        for (int i = 0; i < Math.Min(first.Length, second.Length); i++)
        {
            if (first[i].Text != second[i].Text)
            {
                return (first[i].Kind, second[i].Kind) switch
                {
                    (ShaderSyntaxKind.NumericLiteralToken, ShaderSyntaxKind.NumericLiteralToken) => true,
                    (ShaderSyntaxKind.IdentifierToken, ShaderSyntaxKind.IdentifierToken) when i > 0 && first[i - 1].Text == "."
                        => !(IsSwizzle(first[i].Text) && IsSwizzle(second[i].Text)) || (first[i].Text + second[i].Text is var both && (both.All("xyzw".Contains) || both.All("rgba".Contains)) && !first[i].Text.Intersect(second[i].Text).Any()),
                    _ => false,
                };
            }
        }

        return false;

        static bool IsSwizzle(string text) => text.Length <= 4 && (text.All("xyzw".Contains) || text.All("rgba".Contains));
    }

    /// <summary>関数の本体のノードを、書いた順に並べた番号。</summary>
    private Dictionary<SyntaxNode, int> OrderOf(BlockStatementSyntax body)
    {
        if (!_orders.TryGetValue(body, out Dictionary<SyntaxNode, int>? order))
        {
            order = new(ReferenceEqualityComparer.Instance);

            foreach (SyntaxNode node in body.DescendantNodesAndSelf())
            {
                order.TryAdd(node, order.Count);
            }

            _orders.Add(body, order);
        }

        return order;
    }

    private bool TryGetShape(string name, out int rows, out int columns)
    {
        bool isNumeric = compilation.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape);
        (rows, columns) = (shape.Rows, shape.Columns);
        return isNumeric;
    }

    private static bool ContainsNode(ShaderSyntaxNode root, SyntaxNode node) => ReferenceEquals(root, node) || node.Ancestors().Contains(root);

    private bool IsReadOnly(InvocationExpressionSyntax call)
        => call.TargetName is { } name
           && (TryGetShape(name, out _, out _)
               || (compilation.GetFunctionDeclarations(name, program) is { IsEmpty: false } declarations
                   ? declarations.All(d => !d.ParameterList.Any(p => p.ModifierTokens.Any(m => m.Text is "out" or "inout")))
                   : name is not ("sincos" or "modf" or "frexp" or "asuint") && !name.StartsWith("Interlocked", StringComparison.Ordinal)))
           || (call.Target is MemberAccessExpressionSyntax method && (method.Name == "Append" || method.Name.StartsWith("Store", StringComparison.Ordinal) || (method.Name.StartsWith("Sample", StringComparison.Ordinal) && call.ArgumentExpressions.Count() < 4)));

    private static bool IsWriteTarget(IdentifierExpressionSyntax identifier)
    {
        SyntaxNode node = identifier;

        while ((node.Parent is MemberAccessExpressionSyntax member && ReferenceEquals(member.Target, node)) || (node.Parent is ElementAccessExpressionSyntax element && ReferenceEquals(element.Target, node)))
        {
            node = node.Parent;
        }

        return node.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, node);
    }

    private bool Combines(string operation, ExpressionSyntax value, ExpressionSyntax other) => operation switch
    {
        "+" => true,
        "*" or "/" or "<<" or ">>" => constants.Evaluate(other) is not { Value: 0 },
        "&" => constants.Evaluate(other) is not { Value: 0 },
        "|" => constants.Evaluate(other) is not { Value: -1 or uint.MaxValue },
        "%" => constants.Evaluate(other) is not { Value: 0 or 1 or -1 },
        "&&" or "||" => constants.Evaluate(other) is null,
        _ => !HaveSameTokens(value, other),
    };

    private (FunctionDeclarationSyntax Function, ParameterSyntax Parameter)? ModifiedParameterOf(InvocationExpressionSyntax call, ExpressionSyntax argument)
        => compilation.ResolveCallee(call, program) is { Body: not null } callee
           && callee.ParameterList.ElementAtOrDefault(call.ArgumentExpressions.TakeWhile(a => !ReferenceEquals(a, argument)).Count()) is { } parameter && parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
            ? (callee, parameter)
            : null;

    private (FunctionDeclarationSyntax Function, ParameterSyntax Parameter)? ParameterOf(InvocationExpressionSyntax call, ExpressionSyntax argument)
    {
        int index = call.ArgumentExpressions.TakeWhile(a => !ReferenceEquals(a, argument)).Count();

        return compilation.ResolveCallee(call, program) is { Body: not null } callee
               && callee.ParameterList.ElementAtOrDefault(index) is { } parameter && !parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
            ? (callee, parameter)
            : null;
    }

    /// <summary><paramref name="callee"/> を、<paramref name="call"/> だけから呼び出すものとした呼び出しの一覧。</summary>
    /// <remarks>同じ内容の一覧には同じインスタンスを返し、<see cref="Ask"/> が結果を再利用できるようにする。</remarks>
    private Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> OnlyFrom(
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, FunctionDeclarationSyntax callee, InvocationExpressionSyntax call)
    {
        (object origin, ImmutableSortedDictionary<int, int> sites) = _origins.TryGetValue(calls, out (object, ImmutableSortedDictionary<int, int>) known) ? known : (calls, ImmutableSortedDictionary<int, int>.Empty);
        sites = sites.SetItem(NumberOf(callee), NumberOf(call));
        (object, string) key = (origin, string.Join(',', sites.Select(s => $"{s.Key}:{s.Value}")));

        if (!_contexts.TryGetValue(key, out Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>>? context))
        {
            _contexts[key] = context = new(calls, ReferenceEqualityComparer.Instance) { [callee] = [call] };
            _origins[context] = (origin, sites);
        }

        return context;
    }

    private int NumberOf(SyntaxNode node)
    {
        _numbers.TryAdd(node, _numbers.Count);
        return _numbers[node];
    }

    private bool IsTooDeep(int depth)
    {
        _limits.IsDepthLimited |= depth > MaxDepth;
        return depth > MaxDepth;
    }

    /// <summary>仮引数をたどる。すでにたどっている仮引数の場合は <see langword="false"/>。</summary>
    private bool Visit(ParameterSyntax parameter, Func<bool> follow)
    {
        if (!_visiting.Add(parameter))
        {
            _limits.Visited.Add(parameter);
            return false;
        }

        bool result = follow();
        _visiting.Remove(parameter);
        _limits.Visited.Remove(parameter);
        return result;
    }

    /// <summary>同じ問いの結果を再利用する。</summary>
    /// <remarks>
    /// 同じ変数を <c>inout</c> で何度も渡すコードでは、経路の数が呼び出しの数に対して指数的に増える。
    /// 深さの上限か、すでにたどっている仮引数で打ち切った結果は、同じ条件で打ち切る場合だけ再利用する。
    /// </remarks>
    private bool Ask(Question question, int depth, Func<bool> answer)
    {
        if (!_answers.TryGetValue(question, out Answer known) || !(known.IsReached || ((!known.Limits.IsDepthLimited || depth >= known.Depth) && known.Limits.Visited.All(_visiting.Contains))))
        {
            Limits outer = _limits;
            _limits = new();
            known = new(answer(), depth, _limits);
            _answers[question] = known;
            _limits = outer;
        }

        _limits.IsDepthLimited |= known.Limits.IsDepthLimited;
        _limits.Visited.UnionWith(known.Limits.Visited);
        return known.IsReached;
    }

    /// <summary>値をたどる起点。<c>Name</c> が空の場合は式 <c>Part</c> の値、それ以外は <c>Writer</c> が変数に入れた値。</summary>
    private readonly record struct Question(string Name, ExpressionSyntax? Part, ExpressionSyntax? Writer, FunctionDeclarationSyntax Function, object Calls, bool IsPartial, string? Path);

    private readonly record struct Answer(bool IsReached, int Depth, Limits Limits);

    /// <summary>結果を求める途中で打ち切った理由。</summary>
    private sealed class Limits
    {
        public bool IsDepthLimited { get; set; }

        public HashSet<SyntaxNode> Visited { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private bool IsResource(ExpressionSyntax expression)
        => types.TypeOf(expression) is { IsArray: false } type && ResourceElementTypeAnalyzer.IsResource(type.Name);

    private bool HaveSameShape(CastExpressionSyntax cast, ExpressionSyntax value)
        => types.TypeOf(value) is { IsArray: false } from && TryGetShape(from.Name, out int rows, out int columns)
           && TryGetShape(cast.Type.Name, out int castRows, out int castColumns) && (rows, columns) == (castRows, castColumns);

    private static bool HaveSameTokens(ShaderSyntaxNode? left, ShaderSyntaxNode? right)
        => left is not null && right is not null && left.DescendantTokens().Select(t => t.Text).SequenceEqual(right.DescendantTokens().Select(t => t.Text));
}
