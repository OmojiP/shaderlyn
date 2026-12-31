using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary><c>OutputComplete</c> で出力を終えたレコードを使用する位置を、ノードシェーダーの実行の順に調べる。</summary>
/// <remarks>
/// レコードの変数を関数に渡すと、値渡しの仮引数でも、呼び出し元の変数と同じレコードを指す (DXC 1.10 の実測)。
/// 片方の分岐だけで出力を終えた場合も、合流した後の使用はエラーになる。
/// </remarks>
internal sealed class HlslCompletedRecords(ShaderCompilation compilation, AnalyzedProgram program, HlslConstantEvaluator constants)
{
    private const int MaxDepth = 8;

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
    private readonly HlslUnusedValue _unused = new(constants, program);
    private readonly Dictionary<ShaderSyntaxToken, string> _found = new(ReferenceEqualityComparer.Instance);

    /// <summary>出力を終えたレコードの使用を集める。</summary>
    /// <returns>レコードの変数のトークンと、その名前。</returns>
    public IReadOnlyDictionary<ShaderSyntaxToken, string> Find(FunctionDeclarationSyntax entry)
    {
        if (entry.Body is { } body)
        {
            Frame frame = new(body, new Dictionary<ShaderSyntaxNode, ShaderSyntaxNode>(ReferenceEqualityComparer.Instance), 0);
            Walk(body, ImmutableDictionary.Create<ShaderSyntaxNode, bool>(ReferenceEqualityComparer.Instance), frame);
        }

        return _found;
    }

    /// <summary>関数の本体 1 つを調べる間の状態。</summary>
    /// <param name="Body">関数の本体。</param>
    /// <param name="Arguments">仮引数と、呼び出し元で渡したレコードの変数。</param>
    /// <param name="Depth">呼び出しの深さ。</param>
    private sealed record Frame(BlockStatementSyntax Body, Dictionary<ShaderSyntaxNode, ShaderSyntaxNode> Arguments, int Depth)
    {
        /// <summary><c>return</c> に到達したときの状態。</summary>
        public List<ImmutableDictionary<ShaderSyntaxNode, bool>> Returned { get; } = [];

        /// <summary>囲むループと <c>switch</c> ごとの、<c>break</c> と <c>continue</c> に到達したときの状態。</summary>
        public Stack<(bool IsLoop, List<ImmutableDictionary<ShaderSyntaxNode, bool>> Breaks, List<ImmutableDictionary<ShaderSyntaxNode, bool>> Continues)> Jumps { get; } = new();
    }

    /// <summary>文を実行した後の、出力を終えたレコードの変数と、どの経路でも終えているか。後の文を実行しない場合は <see langword="null"/>。</summary>
    private ImmutableDictionary<ShaderSyntaxNode, bool>? Walk(ShaderSyntaxNode? node, ImmutableDictionary<ShaderSyntaxNode, bool>? state, Frame frame)
    {
        if (node is null || state is null)
        {
            return state;
        }

        switch (node)
        {
            case BlockStatementSyntax block:
                return block.Statements.Aggregate((ImmutableDictionary<ShaderSyntaxNode, bool>?)state, (current, statement) => Walk(statement, current, frame));

            case IfStatementSyntax branch:
                state = Evaluate(branch.Condition, state, frame);
                return Join(Walk(branch.ThenStatement, state, frame), branch.ElseStatement is { } other ? Walk(other, state, frame) : state);

            case ForStatementSyntax loop:
                state = Evaluate(loop.Initializer, state, frame);
                return Repeat(loop.Condition, loop.Body, [.. loop.Incrementors.Select(i => i.Node).OfType<ShaderSyntaxNode>()], state, IndexRangeAnalyzer.ValuesOf(loop, constants)?.Count, frame);

            case WhileStatementSyntax loop:
                return Repeat(loop.Condition, loop.Body, [], state, null, frame);

            case DoWhileStatementSyntax loop:
                return Repeat(null, loop.Body, [loop.Condition], state, null, frame);

            case SwitchStatementSyntax choice:
                return WalkSwitch(choice, Evaluate(choice.Expression, state, frame), frame);

            case ReturnStatementSyntax result:
                frame.Returned.Add(Evaluate(result.Expression, state, frame));
                return null;

            case JumpStatementSyntax jump:
                if (jump.Keyword.Text == "break" && frame.Jumps.TryPeek(out var inner))
                {
                    inner.Breaks.Add(state);
                }
                else if (jump.Keyword.Text == "continue" && frame.Jumps.FirstOrDefault(j => j.IsLoop) is { Continues: { } continues })
                {
                    continues.Add(state);
                }

                return null;

            default:
                return Evaluate(node, state, frame);
        }
    }

    /// <summary>ループを実行した後の状態。2 回目の繰り返しは、1 回目の後の状態から調べる。</summary>
    private ImmutableDictionary<ShaderSyntaxNode, bool>? Repeat(
        ExpressionSyntax? condition, StatementSyntax body, ImmutableArray<ShaderSyntaxNode> afterEach, ImmutableDictionary<ShaderSyntaxNode, bool> state, int? count, Frame frame)
    {
        if (count == 0)
        {
            return state;
        }

        List<ImmutableDictionary<ShaderSyntaxNode, bool>> breaks = [];
        List<ImmutableDictionary<ShaderSyntaxNode, bool>> continues = [];
        ImmutableDictionary<ShaderSyntaxNode, bool>? current = Evaluate(condition, state, frame);
        ImmutableDictionary<ShaderSyntaxNode, bool>? after = count is null && condition is not null ? current : null;

        frame.Jumps.Push((true, breaks, continues));

        for (int pass = 0; pass < (count == 1 ? 1 : 2) && current is not null; pass++)
        {
            current = Join(Walk(body, current, frame), JoinAll(continues));
            continues.Clear();

            foreach (ShaderSyntaxNode step in afterEach.Append(condition).OfType<ShaderSyntaxNode>())
            {
                current = Walk(step, current, frame);
            }

            after = Join(after, current);
            current = count is null ? Join(state, current) : current;
        }

        frame.Jumps.Pop();
        return Join(after, JoinAll(breaks));
    }

    private ImmutableDictionary<ShaderSyntaxNode, bool>? WalkSwitch(SwitchStatementSyntax choice, ImmutableDictionary<ShaderSyntaxNode, bool> state, Frame frame)
    {
        List<ImmutableDictionary<ShaderSyntaxNode, bool>> breaks = [];
        ImmutableDictionary<ShaderSyntaxNode, bool>? current = null;
        bool hasDefault = false;
        frame.Jumps.Push((false, breaks, []));

        foreach (StatementSyntax statement in choice.Statements)
        {
            if (statement is SwitchLabelStatementSyntax label)
            {
                hasDefault |= label.Value is null;
                current = Join(current, state);
            }
            else
            {
                current = Walk(statement, current, frame);
            }
        }

        frame.Jumps.Pop();
        return Join(Join(current, JoinAll(breaks)), hasDefault ? null : state);
    }

    /// <summary>式と宣言の中の、レコードの使用と代入と呼び出しを順に調べる。</summary>
    private ImmutableDictionary<ShaderSyntaxNode, bool> Evaluate(ShaderSyntaxNode? node, ImmutableDictionary<ShaderSyntaxNode, bool> state, Frame frame)
    {
        if (node is null)
        {
            return state;
        }

        // 代入は右辺、呼び出しは引数を先に評価する。
        if (node is AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax left } assignment && VariableOf(left, frame) is { } assigned)
        {
            state = Evaluate(assignment.Right, state, frame);
            return StateOf(assignment.Right, state, frame) is { } copied ? state.SetItem(assigned, copied) : state.Remove(assigned);
        }

        foreach (SyntaxNode child in node.ChildNodes())
        {
            state = child is ShaderSyntaxNode inner ? Evaluate(inner, state, frame) : state;
        }

        switch (node)
        {
            case VariableDeclaratorSyntax { Initializer: ExpressionSyntax initial } declarator when StateOf(initial, state, frame) is { } copied:
                return state.SetItem(declarator, copied);

            // ループの中の宣言は、繰り返しごとに新しい変数になる。
            case VariableDeclaratorSyntax declarator:
                return state.Remove(declarator);

            case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax records } element:
                Use(records, element, state, frame);
                return state;

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax records, Name: "Get" } } call:
                Use(records, call, state, frame);
                return state;

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax records, Name: "OutputComplete" } } call
                when VariableOf(records, frame) is { } variable && !StageRestrictedFeatureAnalyzer.MayBeRemoved(call, frame.Body, constants):
                // どの経路でも出力を終えている場合は、もう一度呼び出してもエラーにならない。
                if (state.TryGetValue(variable, out bool always) && !always)
                {
                    _found.TryAdd(records.Identifier, records.Name);
                }

                return state.SetItem(variable, true);

            case InvocationExpressionSyntax call when frame.Depth < MaxDepth
                && compilation.ResolveCallee(call, program) is { Body: { } body } callee
                && !StageRestrictedFeatureAnalyzer.MayBeRemoved(call, frame.Body, constants):
                return Enter(call, callee, body, state, frame);

            default:
                return state;
        }
    }

    private ImmutableDictionary<ShaderSyntaxNode, bool> Enter(
        InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, BlockStatementSyntax body, ImmutableDictionary<ShaderSyntaxNode, bool> state, Frame frame)
    {
        Frame inner = new(body, new Dictionary<ShaderSyntaxNode, ShaderSyntaxNode>(ReferenceEqualityComparer.Instance), frame.Depth + 1);

        foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(call.ArgumentExpressions))
        {
            if (argument is IdentifierExpressionSyntax identifier && VariableOf(identifier, frame) is { } variable)
            {
                inner.Arguments[parameter] = variable;
            }
        }

        // レコードを渡さない呼び出しでは、呼び出し元のレコードの状態は変わらない。
        if (inner.Arguments.Count == 0 && !body.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Any(m => m.Name == "OutputComplete"))
        {
            return state;
        }

        return Join(Walk(body, state, inner), JoinAll(inner.Returned)) ?? state;
    }

    private void Use(IdentifierExpressionSyntax records, ExpressionSyntax access, ImmutableDictionary<ShaderSyntaxNode, bool> state, Frame frame)
    {
        if (VariableOf(records, frame) is { } variable
            && state.ContainsKey(variable)
            && !StageRestrictedFeatureAnalyzer.MayBeRemoved(access, frame.Body, constants)
            && !_unused.IsUnused(access, frame.Body))
        {
            _found.TryAdd(records.Identifier, records.Name);
        }
    }

    private bool? StateOf(ExpressionSyntax value, ImmutableDictionary<ShaderSyntaxNode, bool> state, Frame frame)
        => value is IdentifierExpressionSyntax source && VariableOf(source, frame) is { } variable && state.TryGetValue(variable, out bool always) ? always : null;

    /// <summary>レコードを持つ変数の宣言。関数の仮引数は、呼び出し元で渡した変数にする。</summary>
    private ShaderSyntaxNode? VariableOf(IdentifierExpressionSyntax identifier, Frame frame)
        => _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: { } declared }] }
            ? frame.Arguments.GetValueOrDefault(declared, declared)
            : null;

    private static ImmutableDictionary<ShaderSyntaxNode, bool>? JoinAll(List<ImmutableDictionary<ShaderSyntaxNode, bool>> states)
        => states.Aggregate((ImmutableDictionary<ShaderSyntaxNode, bool>?)null, Join);

    private static ImmutableDictionary<ShaderSyntaxNode, bool>? Join(ImmutableDictionary<ShaderSyntaxNode, bool>? first, ImmutableDictionary<ShaderSyntaxNode, bool>? second)
    {
        if (first is null || second is null)
        {
            return first ?? second;
        }

        ImmutableDictionary<ShaderSyntaxNode, bool>.Builder joined = first.ToBuilder();

        foreach (ShaderSyntaxNode variable in first.Keys.Union(second.Keys))
        {
            joined[variable] = first.GetValueOrDefault(variable) && second.GetValueOrDefault(variable);
        }

        return joined.ToImmutable();
    }
}
