using System.Collections.Frozen;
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
    private static readonly FrozenSet<string> Combining = new[] { "atan2", "cross", "distance", "dot", "fma", "fmod", "lerp", "mad", "max", "min", "mul", "pow", "reflect", "smoothstep", "step" }.ToFrozenSet(StringComparer.Ordinal);

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
    private readonly Dictionary<SyntaxNode, Dictionary<SyntaxNode, int>> _orders = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SyntaxNode> _visiting = new(ReferenceEqualityComparer.Instance);

    /// <summary>引数から結果を求めるだけの組み込み関数か。</summary>
    internal static bool IsPureFunction(string name) => Unary.Contains(name) || Combining.Contains(name) || name == "clamp" || (HlslTypeSystem.Instance.IsBuiltInTypeName(name) && char.IsAsciiDigit(name[^1]));

    /// <summary>値が出力に影響するか。</summary>
    /// <param name="value">値を求める式。</param>
    /// <param name="function">式を含む関数。</param>
    /// <param name="calls">エントリポイントから到達する、<paramref name="function"/> の呼び出し。</param>
    public bool IsOutput(ExpressionSyntax value, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls)
        => Reaches(value, function, calls, false, 0);

    /// <param name="node">値を持つ式。</param>
    /// <param name="function">式を含む関数。</param>
    /// <param name="calls">関数ごとの呼び出し。</param>
    /// <param name="isPartial">値が、式の成分の一部だけに含まれるか。</param>
    /// <param name="depth">値を受け渡した数。</param>
    private bool Reaches(ExpressionSyntax node, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, bool isPartial, int depth)
    {
        if (depth > MaxDepth || function.Body is not { } body || StageRestrictedFeatureAnalyzer.MayBeRemoved(node, body, constants)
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

                        if (!(arguments.Length == 1 && Unary.Contains(name))
                            && !(Combining.Contains(name) && arguments.All(a => ReferenceEquals(a, child) || (!HaveSameTokens(a, child) && (name == "max" || constants.Evaluate(a) is not { Value: 0 }))))
                            && !(name == "clamp" && arguments is [_, { } low, { } high] && !HaveSameTokens(low, high)))
                        {
                            return false;
                        }

                        isPartial &= name is not ("all" or "any" or "length" or "distance" or "dot");
                        break;
                    }

                    // 利用者の関数に渡した値は、仮引数の使用をたどる。
                    if (isPartial || ParameterOf(invocation, child) is not ({ } callee, { } parameter))
                    {
                        return false;
                    }

                    return callee.Body is { } inner && _visiting.Add(parameter)
                           && IsVariableRead(parameter.Name, null, null, inner, callee, OnlyFrom(calls, callee, invocation), false, depth + 1) & _visiting.Remove(parameter);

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
                               && sites.Any(s => s.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } caller && Reaches(s, caller, calls, isPartial, depth + 1)));

                case IfStatementSyntax branch when ReferenceEquals(branch.Condition, child):
                    return !MayBeEquivalent(branch, body) && (HasEffect(branch.ThenStatement) || HasEffect(branch.ElseStatement));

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
    private bool MayBeEquivalent(IfStatementSyntax branch, BlockStatementSyntax body)
    {
        ReturnStatementSyntax[] returned = [.. branch.ThenStatement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>()];

        return HaveSameTokens(branch.ThenStatement, branch.ElseStatement)
               || ((branch.ElseStatement is not null || returned.Length > 0)
                   && branch.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                       .Any(c => !ContainsNode(branch.Condition, c) && c.TargetName is { } name && !compilation.GetFunctionDeclarations(name, program).IsEmpty))
               || (returned.Length > 0
                   && body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Where(r => !ContainsNode(branch, r)).Any(r => returned.Any(t => HaveSameTokens(t, r))));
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

            return ReferenceEquals(function, entry) && !IsOverwritten(root.Name, isWhole ? null : assignment.Left, assignment, body);
        }

        return declared.Declarator is VariableDeclaratorSyntax variable && variable.Ancestors().Contains(function)
               && IsVariableRead(root.Name, isWhole ? null : assignment.Left, assignment, body, function, calls, isPartial, depth);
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
    private bool IsVariableRead(
        string name,
        ExpressionSyntax? part,
        ExpressionSyntax? writer,
        BlockStatementSyntax body,
        FunctionDeclarationSyntax function,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls,
        bool isPartial,
        int depth)
    {
        if (depth > MaxDepth || IsOverwritten(name, part, writer, body)
            || body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Count(v => v.Name == name) + function.ParameterList.Count(p => p.Name == name) != 1)
        {
            return false;
        }

        Dictionary<SyntaxNode, int> order = OrderOf(body);
        int start = writer is null ? -1 : order[writer];

        return body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
            .Where(i => i.Name == name && order[i] > start && (writer is null || !i.Ancestors().Contains(writer)) && !IsWriteTarget(i))
            .Any(i =>
            {
                if (part is null)
                {
                    return Reaches(i, function, calls, isPartial, depth + 1);
                }

                ExpressionSyntax access = i;

                while (!HaveSameTokens(access, part) && access.Parent is ExpressionSyntax outer and (MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
                       && ReferenceEquals((outer as MemberAccessExpressionSyntax)?.Target ?? (outer as ElementAccessExpressionSyntax)?.Target, access))
                {
                    access = outer;
                }

                return HaveSameTokens(access, part) ? Reaches(access, function, calls, isPartial, depth + 1) : ReferenceEquals(access, i) && Reaches(i, function, calls, true, depth + 1);
            });
    }

    /// <summary>変数の値を、別の文が書き換える可能性があるか。</summary>
    /// <remarks><c>else</c> のない <c>if</c> の中の代入は、前の値を残す場合があるので含めない。</remarks>
    private bool IsOverwritten(string name, ExpressionSyntax? part, ExpressionSyntax? writer, BlockStatementSyntax body)
        => body.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(n =>
        {
            ExpressionSyntax? target = n switch
            {
                AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment => assignment.Left,
                // t *= 0 など、前の値によらない結果になる複合代入。
                AssignmentExpressionSyntax compound when !Combines(compound.OperatorToken.Text[..^1], compound.Left, compound.Right) => compound.Left,
                InvocationExpressionSyntax call when !IsReadOnly(call) => call.ArgumentExpressions.FirstOrDefault(a => HlslWrite.RootOf(a)?.Name == name),
                _ => null,
            };

            return target is not null && HlslWrite.RootOf(target)?.Name == name && !(part is not null && AreDisjoint(part, target)) && !ReferenceEquals(n, writer) && (writer is null || !n.Ancestors().Contains(writer))
                   && !(writer is not null && OrderOf(body)[n] < OrderOf(body)[writer] && !n.Ancestors().Any(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax))
                   && !n.Ancestors().TakeWhile(a => !ReferenceEquals(a, body)).OfType<IfStatementSyntax>()
                       .Any(b => b.ElseStatement is null && !(writer?.Ancestors().Contains(b) ?? false) && constants.Evaluate(b.Condition) is null && !ContainsNode(b.Condition, n));
        });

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
        "&" or "|" or "%" or "&&" or "||" => constants.Evaluate(other) is null,
        _ => !HaveSameTokens(value, other),
    };

    private (FunctionDeclarationSyntax Function, ParameterSyntax Parameter)? ParameterOf(InvocationExpressionSyntax call, ExpressionSyntax argument)
    {
        int index = call.ArgumentExpressions.TakeWhile(a => !ReferenceEquals(a, argument)).Count();

        return compilation.ResolveCallee(call, program) is { Body: not null } callee
               && callee.ParameterList.ElementAtOrDefault(index) is { } parameter && !parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
            ? (callee, parameter)
            : null;
    }

    private static Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> OnlyFrom(
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, FunctionDeclarationSyntax callee, InvocationExpressionSyntax call)
        => new(calls, ReferenceEqualityComparer.Instance) { [callee] = [call] };

    private bool IsResource(ExpressionSyntax expression)
        => types.TypeOf(expression) is { IsArray: false } type && ResourceElementTypeAnalyzer.IsResource(type.Name);

    private bool HaveSameShape(CastExpressionSyntax cast, ExpressionSyntax value)
        => types.TypeOf(value) is { IsArray: false } from && TryGetShape(from.Name, out int rows, out int columns)
           && TryGetShape(cast.Type.Name, out int castRows, out int castColumns) && (rows, columns) == (castRows, castColumns);

    private static bool HaveSameTokens(ShaderSyntaxNode? left, ShaderSyntaxNode? right)
        => left is not null && right is not null && left.DescendantTokens().Select(t => t.Text).SequenceEqual(right.DescendantTokens().Select(t => t.Text));
}
