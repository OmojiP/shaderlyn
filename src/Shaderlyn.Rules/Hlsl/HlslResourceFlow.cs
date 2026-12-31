using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>エントリポイントから関数を順にたどり、リソースの変数が指しうるグローバルなリソースを求める。</summary>
/// <remarks>
/// 条件が実行時に決まることと、使用した結果が出力に影響することを確認できる場合だけ、使用を見つけたものとする。
/// 同じシンボルに依存する条件どうしは、同時に成り立たない場合があるため判定しない。
/// </remarks>
/// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
/// <param name="program">対象の木。</param>
/// <param name="compilers">判定するコンパイラ。ループを展開する条件が異なるため、1 つずつ判定する。</param>
internal sealed class HlslResourceFlow(ShaderCompilation compilation, AnalyzedProgram program, HlslCompilerSet compilers)
{
    private const int MaxDepth = 24;

    /// <summary>1 つのエントリポイントでたどる関数の数の上限。超えた場合は残りを判定しない。</summary>
    private const int MaxCalls = 4000;

    /// <summary>取りうる値の範囲がコンパイル時に決まるシステム値。DXC は、範囲から条件の結果を決めない。</summary>
    private static readonly FrozenSet<string> BoundedSemantics = new[]
    {
        "SV_GroupThreadID", "SV_GroupIndex", "SV_SampleIndex", "SV_OutputControlPointID", "SV_GSInstanceID", "SV_RenderTargetArrayIndex", "SV_ViewportArrayIndex",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>何も代入していないことを表す、リソースの名前の代わり。</summary>
    private const string Unassigned = "";

    private static readonly Value Undefined = new([Unassigned], []);
    private static readonly Value Unknown = new(null, []);

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
    private readonly HlslAggregateTypes _types = new(compilation, program);
    private readonly HlslConstantEvaluator _constants = new(compilation, program, new HlslAggregateTypes(compilation, program));
    private readonly HlslWriteTarget _writes = new(compilation, program);
    private readonly ConditionMap _conditions = compilation.GetConditionMap();
    private readonly Dictionary<string, bool> _holdsResource = new(StringComparer.Ordinal);
    private readonly Dictionary<FunctionDeclarationSyntax, bool> _selects = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FunctionDeclarationSyntax, HashSet<string>> _written = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ShaderSyntaxNode> _unrolledForOffset = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _done = new(StringComparer.Ordinal);
    private readonly List<Finding> _findings = [];
    private readonly bool _usesFxc = compilers.HasFlag(HlslCompilerSet.Fxc);

    /// <summary>FXC のシェーダーモデル 5.0 以前で、リソースの配列の添字がコンパイル時に決まる必要があるか。</summary>
    private readonly bool _requiresLiteralIndex = compilers.HasFlag(HlslCompilerSet.Fxc)
        && program.Unit.Target is null or { Major: < 5 } or { Major: 5, Minor: 0 };

    private readonly bool _usesDxc = compilers.HasFlag(HlslCompilerSet.Dxc);

    private readonly Dictionary<FunctionDeclarationSyntax, HashSet<string>> _changed = new(ReferenceEqualityComparer.Instance);
    private ImmutableHashSet<ShaderSyntaxNode> _selectedBy = [];
    private ImmutableArray<VariableDeclaratorSyntax>? _statics;
    private HashSet<string>? _templates;
    private int _calls;

    /// <summary>見つけた使用。</summary>
    /// <param name="Node">報告する位置のノード。リソースを選ぶ条件の式か、特定できない場合は使用する式。</param>
    /// <param name="Access">リソースを使用する式。</param>
    /// <param name="Resources">指しうるグローバルなリソースの名前。代入していない変数の使用では空。</param>
    /// <param name="Rejecting">誤りにするコンパイラ。</param>
    /// <param name="Kind">誤りの種類。</param>
    public readonly record struct Finding(ShaderSyntaxNode Node, ShaderSyntaxNode Access, ImmutableArray<string> Resources, HlslCompilerSet Rejecting, FindingKind Kind);

    /// <summary>誤りの種類。</summary>
    public enum FindingKind
    {
        /// <summary>使用するリソースが 1 つに決まらない。</summary>
        Ambiguous,

        /// <summary>リソースを代入していない変数を使用する。</summary>
        Unassigned,

        /// <summary>グローバルなリソースへ代入する。</summary>
        GlobalAssignment,

        /// <summary>テクスチャのメソッドに、実行時に決まるオフセットを渡している。</summary>
        RuntimeOffset,

        /// <summary>テクスチャのメソッドに、範囲外のオフセットを渡している。</summary>
        OffsetOutOfRange,

        /// <summary>リソースの配列の添字が、実行時に決まる。</summary>
        RuntimeArrayIndex,

        /// <summary>書き込むベクトルか行列の成分の添字が、実行時に決まる。</summary>
        RuntimeComponentIndex,
    }

    /// <summary>リソースの値 1 つ。</summary>
    /// <param name="Roots">指しうるグローバルなリソース。<see cref="Unassigned"/> は未代入、<see langword="null"/> は特定できないことを表す。</param>
    /// <param name="Dependencies">どれを指すかを決めた条件が依存する変数の宣言。</param>
    /// <param name="Origin">どれを指すかを決めた条件の式。</param>
    private sealed record Value(ImmutableSortedSet<string>? Roots, ImmutableHashSet<ShaderSyntaxNode> Dependencies, ShaderSyntaxNode? Origin = null)
    {
        public bool SameRoots(Value other)
            => Roots is null ? other.Roots is null : other.Roots is not null && Roots.SetEquals(other.Roots);
    }

    /// <summary>変数か値の中の、リソースごとの値。キーはフィールドと配列の要素を並べた位置 (<c>.t[0]</c>)。値そのものの場合は空文字列。</summary>
    private sealed class Contents : Dictionary<string, Value>
    {
        public Contents()
            : base(StringComparer.Ordinal)
        {
        }

        public static Contents Of(Value value) => new() { [string.Empty] = value };

        /// <summary>位置の値。上の階層を特定できない場合は、その中も特定できない。</summary>
        public Value At(string path)
        {
            if (TryGetValue(path, out Value? value))
            {
                return value;
            }

            return this.Any(p => p.Value.Roots is null && path.StartsWith(p.Key, StringComparison.Ordinal)) ? Unknown : Undefined;
        }

        /// <summary>位置の中だけを取り出す。</summary>
        public Contents Under(string path)
        {
            Contents found = [];

            foreach ((string key, Value value) in this)
            {
                if (key.StartsWith(path, StringComparison.Ordinal))
                {
                    found[key[path.Length..]] = value;
                }
                else if (value.Roots is null && path.StartsWith(key, StringComparison.Ordinal))
                {
                    found[string.Empty] = Unknown;
                }
            }

            return found;
        }
    }

    /// <summary>文の前後の状態。</summary>
    private sealed class State
    {
        public Dictionary<ShaderSyntaxNode, Contents> Variables { get; init; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>この位置へ到達することを決めた条件が依存する変数の宣言。</summary>
        public ImmutableHashSet<ShaderSyntaxNode> Path { get; set; } = [];

        /// <summary>この位置に到達することを確認できないか。</summary>
        public bool Uncertain { get; set; }

        public State Copy() => new()
        {
            Variables = new Dictionary<ShaderSyntaxNode, Contents>(Variables, ReferenceEqualityComparer.Instance),
            Path = Path,
            Uncertain = Uncertain,
        };
    }

    /// <summary>関数の呼び出し 1 つ。</summary>
    private sealed class Frame
    {
        public required FunctionDeclarationSyntax Function { get; init; }

        public Frame? Caller { get; init; }

        /// <summary>関数を呼び出している式。エントリポイントでは <see langword="null"/>。</summary>
        public InvocationExpressionSyntax? Call { get; init; }

        /// <summary>戻り値が出力に影響するか。</summary>
        public bool ReturnObserved { get; init; }

        /// <summary>実行時に決まる値を渡した仮引数と、その値が依存する変数の宣言。</summary>
        public Dictionary<ShaderSyntaxNode, ImmutableHashSet<ShaderSyntaxNode>> Parameters { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>一部の成分だけが実行時に決まる場合を含む、オフセットとして使用すると誤りになる仮引数。</summary>
        public Dictionary<ShaderSyntaxNode, ImmutableHashSet<ShaderSyntaxNode>> Offsets { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>配列の添字として使用すると、実行時に決まる値になる仮引数。</summary>
        public Dictionary<ShaderSyntaxNode, ImmutableHashSet<ShaderSyntaxNode>> Indices { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>範囲外のオフセットになる定数を渡した仮引数。</summary>
        public HashSet<ShaderSyntaxNode> OutOfRange { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>展開されないループの変数。配列の添字に使用した場合だけ、実行時の値とみなす。</summary>
        public Dictionary<ShaderSyntaxNode, ImmutableHashSet<ShaderSyntaxNode>> Counters { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>2 回以上の決まった回数を繰り返すループの、繰り返しの変数とループ。</summary>
        public Dictionary<ShaderSyntaxNode, ForStatementSyntax> Counted { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>どのコンパイラでも展開されないループの、繰り返しの変数。</summary>
        public HashSet<ShaderSyntaxNode> KeptCounters { get; } = new(ReferenceEqualityComparer.Instance);

        public List<(State State, Contents? Value, ShaderSyntaxNode? Statement)> Returns { get; } = [];

        public Stack<(List<State> Breaks, List<State> Continues)> Jumps { get; } = [];
    }

    /// <summary>エントリポイントから到達する、1 つに決まらないリソースの使用を求める。</summary>
    public IReadOnlyList<Finding> Analyze(FunctionDeclarationSyntax entry)
    {
        _findings.Clear();
        _done.Clear();
        _calls = 0;

        if (entry.Body is null || !Selects(entry, []))
        {
            return [];
        }

        Frame frame = new() { Function = entry, ReturnObserved = true };

        foreach (ParameterSyntax parameter in entry.ParameterList)
        {
            if (!(_usesFxc && parameter.Semantics.Any(s => BoundedSemantics.Contains(s.Name))) && !IsResourceHolder(parameter.Type.Name))
            {
                frame.Parameters[parameter] = [parameter];
            }
        }

        State start = new();

        foreach (VariableDeclaratorSyntax variable in _statics ??= FindStatics())
        {
            start.Variables[variable] = variable.Initializer is { } value ? Resolve(value, start, frame) ?? Contents.Of(Unknown) : [];
        }

        Execute(entry.Body, start, frame);
        return [.. _findings];
    }

    /// <summary>文を実行する。</summary>
    /// <returns>次の文へ進む状態。進まない場合は <see langword="null"/>。</returns>
    private State? Execute(StatementSyntax statement, State state, Frame frame)
    {
        SymbolCondition present = _conditions.GetCondition(statement);

        if (present.IsAlways || present.Equals(_conditions.GetCondition((ShaderSyntaxNode)statement.Parent!)))
        {
            return ExecutePresent(statement, state, frame);
        }

        // 構成によって存在する文の後は、変わった変数の値を特定できない。
        State before = state.Copy();
        State? after = ExecutePresent(statement, state, frame);

        if (after is null)
        {
            before.Uncertain = true;
            return before;
        }

        return Join(before, after, null, before, null);
    }

    private State? ExecutePresent(StatementSyntax statement, State state, Frame frame)
    {
        switch (statement)
        {
            case BlockStatementSyntax block:
                return Sequence(block.Statements, state, frame);

            case ExpressionStatementSyntax expression:
                Visit(expression.Expression, state, frame);
                return state;

            case LocalDeclarationStatementSyntax { Declaration: VariableDeclarationSyntax declaration }:
                Declare(declaration, state, frame);
                return state;

            case LocalDeclarationStatementSyntax or EmptyStatementSyntax or SwitchLabelStatementSyntax:
                return state;

            case IfStatementSyntax branch:
                return If(branch, state, frame);

            case ForStatementSyntax loop:
                if (loop.Initializer is VariableDeclarationSyntax initializer)
                {
                    Declare(initializer, state, frame);
                }
                else if (loop.Initializer is ExpressionSyntax initial)
                {
                    Visit(initial, state, frame);
                }

                return Loop(loop, loop.Attributes, loop.Condition, loop.Body, runsFirst: RunsAtLeastOnce(loop), state, frame);

            case WhileStatementSyntax loop:
                return Loop(loop, loop.Attributes, loop.Condition, loop.Body, runsFirst: false, state, frame);

            case DoWhileStatementSyntax loop:
                return Loop(loop, loop.Attributes, loop.Condition, loop.Body, runsFirst: true, state, frame);

            case SwitchStatementSyntax body:
                return Switch(body, state, frame);

            case ReturnStatementSyntax { Expression: var value }:
                Contents? returned = null;

                if (value is not null)
                {
                    Visit(value, state, frame);
                    returned = Resolve(value, state, frame);
                }

                frame.Returns.Add((state, returned, statement));
                return null;

            case JumpStatementSyntax { Keyword.Text: "break" } when frame.Jumps.Count > 0:
                frame.Jumps.Peek().Breaks.Add(state);
                return null;

            case JumpStatementSyntax { Keyword.Text: "continue" } when frame.Jumps.Count > 0:
                frame.Jumps.Peek().Continues.Add(state);
                return null;

            // discard の後も実行は続くが、結果は出力されない場合がある。
            default:
                state.Uncertain = true;
                return state;
        }
    }

    private State? Sequence(ImmutableArray<StatementSyntax> statements, State state, Frame frame)
    {
        State? current = state;

        foreach (StatementSyntax statement in statements)
        {
            if (current is null)
            {
                return null;
            }

            current = Execute(statement, current, frame);
        }

        return current;
    }

    private State? If(IfStatementSyntax branch, State state, Frame frame)
    {
        Visit(branch.Condition, state, frame);

        if (Constant(branch.Condition) is { } known)
        {
            return known ? Execute(branch.ThenStatement, state, frame) : branch.ElseStatement is { } other ? Execute(other, state, frame) : state;
        }

        ImmutableHashSet<ShaderSyntaxNode>? dependencies = Undecided(branch.Condition, Runtime(branch.Condition, frame) ?? ComparedCounter(branch.Condition, frame), state);
        State then = Enter(state, dependencies);
        State otherwise = Enter(state, dependencies);
        State? afterThen = ExecuteBranch(branch, branch.ThenStatement, then, frame);
        State? afterElse = branch.ElseStatement is { } alternative ? ExecuteBranch(branch, alternative, otherwise, frame) : otherwise;

        return (afterThen, afterElse) switch
        {
            ({ } a, { } b) => Join(a, b, dependencies, state, branch.Condition),
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => null,
        };
    }

    /// <summary>条件が依存する変数のうち、すでに経由した条件で値の範囲が限られていないもの。2 つの変数の比較は、片方の範囲が決まっても結果が決まらない。</summary>
    private static ImmutableHashSet<ShaderSyntaxNode>? Undecided(ExpressionSyntax condition, ImmutableHashSet<ShaderSyntaxNode>? dependencies, State state)
        => dependencies is not null
            && dependencies.Overlaps(state.Path)
            && Unwrap(condition) is BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=" or ">" or ">=" or "==" or "!=", Left: IdentifierExpressionSyntax or MemberAccessExpressionSyntax, Right: IdentifierExpressionSyntax or MemberAccessExpressionSyntax }
            && dependencies.Except(state.Path) is { IsEmpty: false } free
                ? free
                : dependencies;

    /// <summary>条件の片方の経路を実行する。</summary>
    /// <remarks>
    /// DXC は、<c>if (index == i) { …; break; }</c> の中をループの外で実行するコードにするため、ループを展開しても <c>i</c> の値が決まらない。
    /// </remarks>
    private State? ExecuteBranch(IfStatementSyntax branch, StatementSyntax body, State state, Frame frame)
    {
        if (Unwrap(branch.Condition) is not BinaryExpressionSyntax { OperatorToken.Text: "==" or "!=" } condition
            || (CountedVariable(condition.Left, frame) ?? CountedVariable(condition.Right, frame)) is not { } counter
            || !Leaves(body)
            || !ReferenceEquals(frame.Counted[counter], branch.Ancestors().FirstOrDefault(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax)))
        {
            return Execute(body, state, frame);
        }

        bool isAdded = frame.Counters.TryAdd(counter, [counter]);
        State? after = Execute(body, state, frame);

        if (isAdded)
        {
            frame.Counters.Remove(counter);
        }

        return after;
    }

    /// <summary>必ず <c>break</c> か <c>return</c> で終わる文か。</summary>
    private static bool Leaves(StatementSyntax body)
        => body is ReturnStatementSyntax or JumpStatementSyntax { Keyword.Text: "break" } or BlockStatementSyntax { Statements: [.., ReturnStatementSyntax or JumpStatementSyntax { Keyword.Text: "break" }] };

    private ShaderSyntaxNode? CountedVariable(ExpressionSyntax expression, Frame frame)
        => Unwrap(expression) is IdentifierExpressionSyntax identifier
            && _binder.ResolveName(identifier) is { Candidates: [{ } candidate] }
            && frame.Counted.ContainsKey(candidate.Declarator)
                ? candidate.Declarator
                : null;

    private static State Enter(State state, ImmutableHashSet<ShaderSyntaxNode>? dependencies)
    {
        State entered = state.Copy();

        if (dependencies is null)
        {
            entered.Uncertain = true;
        }
        else
        {
            entered.Path = entered.Path.Union(dependencies);
        }

        return entered;
    }

    /// <summary>2 つの経路の状態を合わせる。</summary>
    /// <param name="first">状態。</param>
    /// <param name="second">もう 1 つの状態。</param>
    /// <param name="dependencies">どちらの経路を通るかを決める条件が依存する変数の宣言。実行時に決まることを確認できない場合は <see langword="null"/>。</param>
    /// <param name="before">分かれる前の状態。</param>
    /// <param name="origin">報告する位置とする条件。特定できない場合は <see langword="null"/>。</param>
    private static State Join(State first, State second, ImmutableHashSet<ShaderSyntaxNode>? dependencies, State before, ShaderSyntaxNode? origin)
    {
        // すでに通った条件と同じ変数に依存する条件は、結果が決まっている場合がある。
        dependencies = dependencies is not null && dependencies.Overlaps(before.Path) ? null : dependencies;

        State joined = new()
        {
            // どちらの経路も合流する場合は、分かれた条件によらずに到達する。
            Path = first.Path.Union(second.Path).Except(dependencies ?? []).Union(before.Path),
            Uncertain = before.Uncertain || (dependencies is not null && (first.Uncertain || second.Uncertain)),
        };

        foreach ((ShaderSyntaxNode variable, Contents contents) in first.Variables)
        {
            if (second.Variables.TryGetValue(variable, out Contents? others))
            {
                joined.Variables[variable] = ReferenceEquals(contents, others) ? contents : Join(contents, others, dependencies, origin);
            }
        }

        return joined;
    }

    private static Contents Join(Contents first, Contents second, ImmutableHashSet<ShaderSyntaxNode>? dependencies, ShaderSyntaxNode? origin)
    {
        Contents joined = [];

        foreach (string path in first.Keys.Union(second.Keys, StringComparer.Ordinal))
        {
            joined[path] = Join(first.At(path), second.At(path), dependencies, origin);
        }

        return joined;
    }

    private static Value Join(Value first, Value second, ImmutableHashSet<ShaderSyntaxNode>? dependencies, ShaderSyntaxNode? origin)
    {
        ImmutableHashSet<ShaderSyntaxNode> before = first.Dependencies.Union(second.Dependencies);

        if (first.SameRoots(second))
        {
            return first with { Dependencies = before };
        }

        // 同じ変数に依存する条件どうしでは、共通する候補だけが残る場合がある。どちらの値も条件で選んでいない場合は、配列の添字が同じ変数に依存するだけなので、候補は減らない。
        return first.Roots is null || second.Roots is null || dependencies is null
            || ((first.Origin ?? second.Origin) is not null && before.Overlaps(dependencies) && !IsIndependent(first.Origin ?? second.Origin, origin) && (first.Roots.Overlaps(second.Roots) || first.Roots.Contains(Unassigned) || second.Roots.Contains(Unassigned)))
            ? Unknown
            : new Value(first.Roots.Union(second.Roots), before.Union(dependencies), origin ?? first.Origin ?? second.Origin);
    }

    /// <summary>同じ変数を、異なるリテラルと比較する条件どうしか。片方の結果からもう片方の結果が決まる場合も、コンパイラは候補を減らさない。</summary>
    private static bool IsIndependent(ShaderSyntaxNode? first, ShaderSyntaxNode? second)
        => LimitOf(first) is { } left && LimitOf(second) is { } right && left != right;

    private static string? LimitOf(ShaderSyntaxNode? condition)
        => condition is ExpressionSyntax expression && Unwrap(expression) is BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=" or ">" or ">=" or "==" or "!=", Right: LiteralExpressionSyntax limit } ? limit.Token.Text : null;

    private State? Loop(
        ShaderSyntaxNode loop, ImmutableArray<AttributeSyntax> attributes, ExpressionSyntax? condition, StatementSyntax body, bool runsFirst, State state, Frame frame)
    {
        bool isUnrolled = Has(attributes, "unroll");
        VariableDeclaratorSyntax? stepped = isUnrolled || loop is ForStatementSyntax ? null : SteppedVariable(condition, body, frame);
        ImmutableHashSet<ShaderSyntaxNode>? dependencies = condition is null || isUnrolled
            ? null
            : stepped is not null ? Runtime(((BinaryExpressionSyntax)Unwrap(condition)).Right, frame)
            : Runtime(condition, frame, loop) ?? (IsKeptAsLoop(loop, attributes, condition, body) ? [] : null);

        if (dependencies is null)
        {
            // 回数がコンパイル時に決まるループは展開されるため、代入する変数の値は繰り返しごとに決まる。
            Forget(loop, state);
            State entered = state.Copy();
            entered.Uncertain |= !runsFirst;

            if (!_usesFxc && attributes.IsEmpty && loop is ForStatementSyntax unrolled && CountOf(unrolled) >= 2 && CounterOf(unrolled) is { } repeated)
            {
                frame.Counted[repeated] = unrolled;
            }

            frame.Jumps.Push(([], []));
            Execute(body, entered, frame);
            (List<State> left, _) = frame.Jumps.Pop();

            // return で抜ける場合と、抜ける条件が不明な場合がある。
            State after = state.Copy();
            after.Uncertain |= left.Count > 0 || loop.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any() || (!runsFirst && condition is null);
            return after;
        }

        ImmutableHashSet<ShaderSyntaxNode> repetition = [loop];
        State first = Enter(state, dependencies);

        if (dependencies.IsEmpty && !Has(attributes, "loop") && IsKeptAsLoop(loop, attributes, condition, body))
        {
            _unrolledForOffset.Add(loop);

            if (CounterOf(loop as ForStatementSyntax) is { } offsetCounter)
            {
                _unrolledForOffset.Add(offsetCounter);
            }
        }

        // FXC は、配列の長さから回数を決めて展開する場合がある。
        if (!_usesFxc && !Leaves(body) && CounterOf(loop as ForStatementSyntax) is { } counter)
        {
            frame.Counters[counter] = repetition;

            if (CountOf((ForStatementSyntax)loop) >= 2)
            {
                frame.Counted[counter] = (ForStatementSyntax)loop;
            }
        }

        if ((CounterOf(loop as ForStatementSyntax) ?? stepped) is { } kept && IsNeverUnrolled(attributes, condition, body, kept, frame))
        {
            frame.KeptCounters.Add(kept);
        }

        // 1 回目で、最初の繰り返しの使用と変数の値の変化を求め、2 回目で、前の繰り返しの値も含めて使用を判定する。
        (State? next, _) = RunBody(first.Copy());
        State? once = next;
        State head = next is null ? first : Join(first, next, repetition, first, null);
        (next, List<State> exits) = RunBody(head.Copy());

        if (next is not null)
        {
            exits.Add(next);
        }

        if (!runsFirst)
        {
            exits.Add(state);
        }

        if (exits.Count == 0)
        {
            return null;
        }

        State exit = exits[0];

        foreach (State other in exits.Skip(1))
        {
            exit = JoinCases(exit, other, repetition.Union(dependencies).Union(other.Path.Union(exit.Path).Except(state.Path)), state, condition);
        }

        // 繰り返しの後の値がすでに 1 つに決まらない場合は、ループを実行するかによらず決まらない。
        foreach (ShaderSyntaxNode variable in once is null || dependencies.IsEmpty ? [] : exit.Variables.Keys.ToArray())
        {
            if (once!.Variables.TryGetValue(variable, out Contents? repeated) && state.Variables.TryGetValue(variable, out Contents? initial))
            {
                foreach ((string path, Value value) in repeated.Where(p => p.Value.Roots is { Count: > 1 } roots && !roots.Contains(Unassigned)).ToArray())
                {
                    if (exit.Variables[variable].At(path).Roots is null && initial.At(path) is { Roots: { } roots } && !roots.Contains(Unassigned))
                    {
                        Contents replaced = [];

                        foreach ((string key, Value old) in exit.Variables[variable])
                        {
                            replaced[key] = old;
                        }

                        replaced[path] = value with { Roots = value.Roots!.Union(roots) };
                        exit.Variables[variable] = replaced;
                    }
                }
            }
        }

        // 前から条件に依存していた値は、ループの条件と打ち消し合う場合がある。
        foreach ((ShaderSyntaxNode variable, Contents contents) in state.Variables)
        {
            if (contents.Values.Any(v => v.Dependencies.Overlaps(dependencies)) && AssignedNames(loop).Contains(NameOf(variable)))
            {
                exit.Variables[variable] = Contents.Of(Unknown);
            }
        }

        return exit;

        (State? Next, List<State> Breaks) RunBody(State start)
        {
            frame.Jumps.Push(([], []));
            State? normal = Execute(body, start, frame);
            (List<State> breaks, List<State> continues) = frame.Jumps.Pop();

            foreach (State jumped in continues)
            {
                normal = normal is null ? jumped : Join(normal, jumped, jumped.Path.Except(start.Path), start, null);
            }

            return (normal, breaks);
        }
    }

    /// <summary>どのコンパイラでも展開されないループか。</summary>
    /// <remarks>FXC は、<c>[loop]</c> を付けていないループを、抜ける文か、繰り返しの変数で参照する配列の長さから回数を決めて展開する場合がある。</remarks>
    private bool IsNeverUnrolled(ImmutableArray<AttributeSyntax> attributes, ExpressionSyntax? limit, StatementSyntax body, VariableDeclaratorSyntax counter, Frame frame)
    {
        if (body.DescendantNodesAndSelf().Any(n => n is JumpStatementSyntax or ReturnStatementSyntax))
        {
            return false;
        }

        return Has(attributes, "loop")
            || !_usesFxc
            || (limit is BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=" or ">" or ">=" or "!=" } condition
                && ((IsCounter(condition.Left) && Runtime(condition.Right, frame) is not null) || (IsCounter(condition.Right) && Runtime(condition.Left, frame) is not null))
                && !body.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Any(e => NamesIn(e.Index).Contains(counter.Name)));

        bool IsCounter(ExpressionSyntax expression) => Unwrap(expression) is IdentifierExpressionSyntax identifier && identifier.Name == counter.Name;
    }

    /// <summary><c>int i = 0; while (i &lt; count) { …; i++; }</c> の形のループの、繰り返しの変数。<c>count</c> は、実行時に決まる値。</summary>
    private VariableDeclaratorSyntax? SteppedVariable(ExpressionSyntax? condition, StatementSyntax body, Frame frame)
    {
        if (condition is null
            || Unwrap(condition) is not BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=", Left: IdentifierExpressionSyntax counter } limit
            || Runtime(limit.Right, frame) is null)
        {
            return null;
        }

        return StepOf(counter, body, frame.Function);
    }

    /// <summary>ループの本体の 1 か所だけで値を増やす、リテラルで初期化した変数。</summary>
    private VariableDeclaratorSyntax? StepOf(IdentifierExpressionSyntax counter, StatementSyntax body, FunctionDeclarationSyntax function)
    {
        if (body is not BlockStatementSyntax block
            || _binder.ResolveName(counter) is not { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Initializer: LiteralExpressionSyntax } variable }] }
            || ChangedIn(function).Contains(counter.Name))
        {
            return null;
        }

        ShaderSyntaxNode[] steps = [.. function.Body!.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Where(n => n switch
        {
            PostfixUnaryExpressionSyntax postfix => RootOf(postfix.Operand)?.Name == counter.Name,
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix => RootOf(prefix.Operand)?.Name == counter.Name,
            AssignmentExpressionSyntax assignment => RootOf(assignment.Left)?.Name == counter.Name,
            _ => false,
        })];

        return steps is [{ Parent: ExpressionStatementSyntax statement } step]
            && step is PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" } or PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" } or AssignmentExpressionSyntax { OperatorToken.Text: "+=" }
            && ReferenceEquals(statement.Parent, block)
                ? variable
                : null;
    }

    /// <summary>ループの属性を付けているか。FXC は、属性の名前の大文字と小文字を区別する。</summary>
    private bool Has(ImmutableArray<AttributeSyntax> attributes, string name) => attributes.Any(a => _usesFxc ? a.Name == name : a.Is(name));

    /// <summary>回数が決まっていても、展開されないループか。<c>[loop]</c> を付けた場合と、回数が多い場合。</summary>
    /// <remarks>DXC は、リソースを使用するか途中で抜けるループを 4 回以上繰り返す場合に、リソースを決めた後で展開する。</remarks>
    private bool IsKeptAsLoop(ShaderSyntaxNode loop, ImmutableArray<AttributeSyntax> attributes, ExpressionSyntax? condition, StatementSyntax body)
    {
        int limit = Has(attributes, "loop") ? 2 : _usesFxc || !body.DescendantNodesAndSelf().Any(IsAccessOrExit) ? 100 : 4;
        return (loop is ForStatementSyntax counted ? IndexRangeAnalyzer.ValuesOf(counted, _constants, limit)?.Count : CountOfSteps(condition, body, limit)) >= limit;

        bool IsAccessOrExit(SyntaxNode node) => node switch
        {
            JumpStatementSyntax or ReturnStatementSyntax => true,
            ElementAccessExpressionSyntax element => IsResource(element.Target),
            InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax method } => IsResource(method.Target),
            InvocationExpressionSyntax { TargetName: { } name } => !compilation.GetFunctionDeclarations(name, program).IsEmpty,
            _ => false,
        };
    }

    /// <summary><c>uint i = 0; while (i &lt; 4) { …; i++; }</c> の形のループの、繰り返しの回数。</summary>
    /// <returns>回数。<paramref name="limit"/> を超える場合は <paramref name="limit"/>、形が異なる場合は <see langword="null"/>。</returns>
    private long? CountOfSteps(ExpressionSyntax? condition, StatementSyntax body, int limit)
        => condition is not null
            && Unwrap(condition) is BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=", Left: IdentifierExpressionSyntax counter } comparison
            && HlslConstantEvaluator.FunctionOf(body) is { } function
            && StepOf(counter, body, function) is { Initializer: { } initializer }
            && _constants.Evaluate(initializer) is { IsInteger: true } first
            && _constants.Evaluate(comparison.Right) is { IsInteger: true } last
                ? Math.Clamp((long)(last.Value - first.Value) + (comparison.OperatorToken.Text == "<=" ? 1 : 0), 0, limit)
                : null;

    private State? Switch(SwitchStatementSyntax body, State state, Frame frame)
    {
        Visit(body.Expression, state, frame);
        ImmutableHashSet<ShaderSyntaxNode>? dependencies = body.Expression.DescendantNodesAndSelf().Any(n => n is BinaryExpressionSyntax or CastExpressionSyntax)
            ? null
            : Runtime(body.Expression, frame);

        if (dependencies is null)
        {
            Forget(body, state);
        }

        frame.Jumps.Push(([], []));
        State? current = null;
        bool hasDefault = false;

        foreach (StatementSyntax statement in body.Statements)
        {
            if (statement is SwitchLabelStatementSyntax label)
            {
                hasDefault |= label.Value is null;
                State entered = Enter(state, dependencies);
                current = current is null ? entered : Join(current, entered, dependencies, entered, body.Expression);
            }
            else if (current is not null)
            {
                current = Execute(statement, current, frame);
            }
        }

        (List<State> breaks, List<State> continues) = frame.Jumps.Pop();

        if (frame.Jumps.Count > 0)
        {
            frame.Jumps.Peek().Continues.AddRange(continues);
        }

        if (!hasDefault)
        {
            breaks.Add(Enter(state, dependencies));
        }

        if (current is not null)
        {
            breaks.Add(current);
        }

        if (breaks.Count == 0)
        {
            return null;
        }

        // case の値の数だけ合流するが、どれを通るかを決める値は 1 つである。
        State joined = breaks[0];

        foreach (State other in breaks.Skip(1))
        {
            joined = JoinCases(joined, other, dependencies, state, body.Expression);
        }

        return joined;
    }

    private static State JoinCases(State first, State second, ImmutableHashSet<ShaderSyntaxNode>? dependencies, State before, ShaderSyntaxNode? origin)
    {
        State joined = Join(first, second, dependencies, before, origin);

        if (dependencies is null)
        {
            return joined;
        }

        foreach (ShaderSyntaxNode variable in joined.Variables.Keys.ToArray())
        {
            if (first.Variables.TryGetValue(variable, out Contents? a) && second.Variables.TryGetValue(variable, out Contents? b))
            {
                foreach (string path in joined.Variables[variable].Keys.ToArray())
                {
                    if (a.At(path) is { Roots: { } left } x && b.At(path) is { Roots: { } right } y && !left.SetEquals(right))
                    {
                        joined.Variables[variable][path] = new Value(left.Union(right), x.Dependencies.Union(y.Dependencies).Union(dependencies), origin);
                    }
                }
            }
        }

        return joined;
    }

    /// <summary>ノードの中で代入する可能性のある変数の値を、特定できないものにする。</summary>
    private void Forget(ShaderSyntaxNode node, State state)
    {
        HashSet<string> names = [.. AssignedNames(node)];

        if (node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(MayAssignStatics))
        {
            ForgetStatics(state);
        }

        foreach (ShaderSyntaxNode variable in state.Variables.Keys.ToArray())
        {
            if (names.Contains(NameOf(variable)))
            {
                state.Variables[variable] = Contents.Of(Unknown);
            }
        }
    }

    /// <summary>呼び出す関数が、<c>static</c> の変数のリソースを代入する可能性があるか。</summary>
    private bool MayAssignStatics(InvocationExpressionSyntax invocation)
        => invocation.TargetName is { } name && !_binder.CallsNonGlobalFunction(invocation, name)
            ? compilation.GetFunctionDeclarations(name, program) is { IsEmpty: false } declarations
                ? declarations.Any(f => Selects(f, []))
                : (_templates ??= FindTemplates()).Contains(name)
            : invocation.Target is not MemberAccessExpressionSyntax method || !IsResource(method.Target);

    /// <summary><c>static</c> の変数のリソースを、特定できないものにする。</summary>
    private void ForgetStatics(State state)
    {
        foreach (VariableDeclaratorSyntax variable in _statics ??= FindStatics())
        {
            state.Variables[variable] = Contents.Of(Unknown);
        }
    }

    private HashSet<string> FindTemplates()
        => [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Parent is TemplateDeclarationSyntax).Select(f => f.Name)];

    private ImmutableArray<VariableDeclaratorSyntax> FindStatics()
        => [.. program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>()
            .Where(d => d.Parent is CompilationUnitSyntax && d.HasModifier("static") && IsResourceHolder(d.Type.Name))
            .SelectMany(d => d.Variables)];

    private static string NameOf(ShaderSyntaxNode declarator) => declarator switch
    {
        VariableDeclaratorSyntax variable => variable.Name,
        ParameterSyntax parameter => parameter.Name,
        _ => string.Empty,
    };

    /// <summary>代入の左辺か、ユーザー定義の関数の引数に現れる名前。</summary>
    private IEnumerable<string> AssignedNames(ShaderSyntaxNode node, IReadOnlySet<ShaderSyntaxNode>? except = null)
        => node.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Where(n => except?.Contains(n) != true).SelectMany(n => n switch
        {
            AssignmentExpressionSyntax assignment => RootName(assignment.Left),
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } unary => RootName(unary.Operand),
            PostfixUnaryExpressionSyntax postfix => RootName(postfix.Operand),
            InvocationExpressionSyntax invocation => invocation.ArgumentExpressions.Where((_, i) => !IsReadOnlyArgument(invocation, i)).SelectMany(RootName),
            _ => [],
        });

    /// <summary>呼び出しが、引数へ書き込まないことを確認できるか。</summary>
    private bool IsReadOnlyArgument(InvocationExpressionSyntax invocation, int index)
    {
        if (invocation.TargetName is not { } name)
        {
            return invocation.Target is MemberAccessExpressionSyntax method
                && TypeOf(method.Target) is { IsArray: false } owner
                && HlslMethodSignatures.Types.TryGetValue(owner.Name, out FrozenDictionary<string, MethodOverload[]>? methods)
                && methods.TryGetValue(method.Name, out MethodOverload[]? overloads)
                && overloads.Where(o => o.Parameters.Length == invocation.ArgumentExpressions.Count()).ToArray() is { Length: > 0 } candidates
                && candidates.All(o => o.Parameters[index].Usage == IntrinsicParameterUsage.In);
        }

        ImmutableArray<FunctionDeclarationSyntax> declarations = compilation.GetFunctionDeclarations(name, program);

        return declarations.IsEmpty
            ? name is not ("sincos" or "modf" or "frexp" or "asuint") && !name.StartsWith("Interlocked", StringComparison.Ordinal) && !_binder.CallsNonGlobalFunction(invocation, name)
            : declarations.All(d => d.ParameterList.ElementAtOrDefault(index) is not { } parameter || !IsOutput(parameter));
    }

    private static IEnumerable<string> RootName(ExpressionSyntax expression)
        => RootOf(expression) is { } root ? [root.Name] : [];

    private static IdentifierExpressionSyntax? RootOf(ExpressionSyntax expression) => expression switch
    {
        IdentifierExpressionSyntax identifier => identifier,
        MemberAccessExpressionSyntax member => RootOf(member.Target),
        ElementAccessExpressionSyntax element => RootOf(element.Target),
        ParenthesizedExpressionSyntax parenthesized => RootOf(parenthesized.Expression),
        _ => null,
    };

    private void Declare(VariableDeclarationSyntax declaration, State state, Frame frame)
    {
        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
        {
            if (variable.Initializer is { } initializer)
            {
                Visit(initializer, state, frame);
            }

            if (IsResourceHolder(declaration.Type.Name))
            {
                state.Variables[variable] = variable.Initializer is { } value ? Resolve(value, state, frame) ?? Contents.Of(Unknown) : [];
            }
        }
    }

    /// <summary>式を評価し、リソースの使用・代入・関数の呼び出しを順に処理する。</summary>
    private void Visit(ExpressionSyntax expression, State state, Frame frame)
    {
        switch (expression)
        {
            case AssignmentExpressionSyntax assignment:
                Visit(assignment.Right, state, frame);
                Visit(assignment.Left, state, frame);

                if (HoldsResource(assignment.Left))
                {
                    Assign(assignment.Left, assignment.OperatorToken.Kind == ShaderSyntaxKind.EqualsToken ? Resolve(assignment.Right, state, frame) : null, state, frame);
                }

                break;

            case InvocationExpressionSyntax invocation:
                foreach (ExpressionSyntax argument in invocation.ArgumentExpressions)
                {
                    Visit(argument, state, frame);
                }

                if (compilation.IsSlang
                    && invocation.Target is IdentifierExpressionSyntax { Name: "TraceRay" } or MemberAccessExpressionSyntax { Name: "TraceRayInline" })
                {
                    foreach (ExpressionSyntax argument in invocation.ArgumentExpressions.Where(IsResource))
                    {
                        Use(invocation, argument, observed: true, state, frame);
                    }
                }

                if (invocation.Target is MemberAccessExpressionSyntax method)
                {
                    Visit(method.Target, state, frame);

                    if (!IsResource(method.Target))
                    {
                        // メンバー関数は、フィールド・引数・static の変数へ代入する場合がある。
                        ForgetStatics(state);

                        foreach (ExpressionSyntax changed in invocation.ArgumentExpressions.Append(method.Target).Where(HoldsResource))
                        {
                            Assign(changed, null, state, frame);
                        }
                    }

                    CheckOffset(invocation, state, frame);

                    if (IsResource(method.Target))
                    {
                        foreach (ExpressionSyntax argument in invocation.ArgumentExpressions.Where(IsResource))
                        {
                            Use(invocation, argument, observed: false, state, frame);
                        }

                        Use(invocation, method.Target, IsWrite(method.Name) || (method.Name == "GetDimensions" && invocation.ArgumentExpressions.Any(a => IsReadLater(a, invocation, frame))), state, frame);
                    }
                }
                else if (!HoldsResource(invocation))
                {
                    // リソースを返す関数は、値を使用する側 (Resolve) でたどる。
                    Call(invocation, state, frame);
                }

                break;

            case ElementAccessExpressionSyntax element:
                Visit(element.Index, state, frame);
                Visit(element.Target, state, frame);

                if (IsResource(element.Target))
                {
                    Use(element, element.Target, IsWritten(element), state, frame);
                }
                else if (!state.Uncertain
                    && LiteralIndexRequiredBy(element) is { } rejecting and not HlslCompilerSet.None
                    && RuntimeIndex(element.Index, frame) is { } dependencies
                    && !dependencies.Overlaps(state.Path)
                    && !HoldsSameResource(Resolve(element.Target, state, frame)))
                {
                    Add(element.Index, element, [], rejecting, FindingKind.RuntimeArrayIndex, frame);
                }
                else if (!state.Uncertain
                    && WritesComponent(element)
                    && RuntimeIndex(element.Index, frame) is { } index
                    && !index.Overlaps(state.Path))
                {
                    Add(element.Index, element, [], HlslCompilerSet.Fxc, FindingKind.RuntimeComponentIndex, frame);
                }

                break;

            default:
                foreach (ShaderSyntaxNode child in expression.ChildNodes().OfType<ShaderSyntaxNode>())
                {
                    if (child is ExpressionSyntax inner)
                    {
                        Visit(inner, state, frame);
                    }
                }

                break;
        }
    }

    /// <summary>FXC でコンパイルするコードの、リテラルでない添字での、ベクトルの成分か行列の行への書き込みか。</summary>
    private bool WritesComponent(ElementAccessExpressionSyntax element)
        => _usesFxc && element.Index is not LiteralExpressionSyntax && SelectsVariableComponent(element) && IsStored(element);

    /// <summary>添字が、変数のベクトルの成分・行列の行・構造体の配列のフィールドの要素を選ぶか。リソースと groupshared の変数は対象にしない。</summary>
    private bool SelectsVariableComponent(ElementAccessExpressionSyntax element)
    {
        ExpressionSyntax root = element.Target;
        bool isFieldArray = IsFieldArray(root);

        if (!isFieldArray
            && (_binder.GetEvaluatorFor(element).Evaluate(root) is not { } type
                || !compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
                || !(shape is { Kind: ShaderNumericKind.Vector, Columns: > 1 } or { Kind: ShaderNumericKind.Matrix, Rows: > 1 })))
        {
            return false;
        }

        while (root is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            root = root switch
            {
                MemberAccessExpressionSyntax member => member.Target,
                ElementAccessExpressionSyntax outer => outer.Target,
                ParenthesizedExpressionSyntax parenthesized => parenthesized.Expression,
                _ => root,
            };

            if (IsResource(root))
            {
                return false;
            }
        }

        return root is IdentifierExpressionSyntax identifier
            && _binder.ResolveName(identifier) is { Candidates: [{ Declarator: { } declarator }] }
            && (declarator is ParameterSyntax parameter
                    ? !parameter.ModifierTokens.Any(m => m.Text is "groupshared" or "ref")
                    : declarator.Parent is VariableDeclarationSyntax declaration
                        && !declaration.HasModifier("groupshared")
                        && (declaration.HasModifier("static") || declaration.Ancestors().OfType<FunctionDeclarationSyntax>().Any()));

        // 配列の変数の要素を経由する場合 (s[0].values[i]) は、誤りにならないことがある。
        bool IsFieldArray(ExpressionSyntax target)
        {
            if (target is not MemberAccessExpressionSyntax || TypeOf(target) is not { Dimensions: [not 1, ..] } array || !compilation.TypeSystem.TryDescribeNumeric(array.Name, out _))
            {
                return false;
            }

            while (target is MemberAccessExpressionSyntax member)
            {
                target = member.Target;
            }

            return target is IdentifierExpressionSyntax && TypeOf(target) is { IsArray: false };
        }
    }

    /// <summary>要素に、代入・増減・<c>out</c> の仮引数で値を書き込むか。</summary>
    private bool IsStored(ExpressionSyntax expression)
    {
        ExpressionSyntax written = expression;

        while (written.Parent is MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax
            || (written.Parent is ElementAccessExpressionSyntax outer && ReferenceEquals(outer.Target, written)))
        {
            written = (ExpressionSyntax)written.Parent;
        }

        SyntaxNode? user = written.Parent;

        // 呼び出しの実引数は、引数の並びのノードを挟む。
        while (user is not null and not (ExpressionSyntax or StatementSyntax))
        {
            user = user.Parent;
        }

        return user is ShaderSyntaxNode node && WriteTargetAnalyzer.FindWritten(compilation, program, node).Any(w => ReferenceEquals(w, written));
    }

    private static bool IsWrite(string method)
        => method is "Append" or "Store" or "Store2" or "Store3" or "Store4" or "IncrementCounter" or "DecrementCounter" || method.StartsWith("Interlocked", StringComparison.Ordinal);

    /// <summary>要素が代入の左辺か。</summary>
    private static bool IsWritten(ExpressionSyntax expression)
    {
        SyntaxNode node = expression;

        while (node.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            if (node.Parent is ElementAccessExpressionSyntax outer && ReferenceEquals(outer.Index, node))
            {
                return false;
            }

            node = node.Parent;
        }

        return node.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, node);
    }

    private void Use(ExpressionSyntax access, ExpressionSyntax resource, bool observed, State state, Frame frame)
    {
        if (state.Uncertain
            || Resolve(resource, state, frame)?.At(string.Empty) is not { Roots: { } roots } value
            || RejectingOf(roots) is var rejecting && rejecting == HlslCompilerSet.None
            || value.Dependencies.Overlaps(state.Path))
        {
            return;
        }

        _selectedBy = value.Dependencies;

        if (!observed && !IsObserved(access, frame, []))
        {
            return;
        }

        // DXC は、実行時の添字で参照する配列の要素が候補に含まれる場合に、条件ではなく使用する位置で報告する。
        bool isAtAccess = !_usesFxc && roots.Any(r => r.EndsWith(']') && r[r.IndexOf('[')..].Any(c => c is not ('[' or ']') && !char.IsAsciiDigit(c)));

        Add(
            !isAtAccess && value.Origin is { } origin && compilation.IsReportable(origin) ? origin : access,
            access,
            [.. roots.Where(r => r != Unassigned)],
            rejecting,
            roots.Contains(Unassigned) && roots.Count <= 2 ? FindingKind.Unassigned : FindingKind.Ambiguous,
            frame);
    }

    /// <summary>候補の組を誤りにするコンパイラ。</summary>
    /// <remarks>
    /// DXC は、同じ配列の要素どうしの選択と、シェーダーモデル 6.6 以降で代入していないリソースの使用を受け付ける。
    /// FXC は、一部の経路だけで代入していない場合に受け付けることがある。
    /// </remarks>
    private HlslCompilerSet RejectingOf(ImmutableSortedSet<string> roots)
    {
        int named = roots.Count(r => r != Unassigned);

        if (named > 1)
        {
            return roots.Where(r => r != Unassigned).Select(r => r.Split('[')[0]).Distinct().Count() > 1 ? HlslCompilerSet.Both : HlslCompilerSet.Fxc;
        }

        if (named == roots.Count)
        {
            return HlslCompilerSet.None;
        }

        return (HlslShaderModels.OfDxc(compilation, program) is < 66 ? HlslCompilerSet.Dxc : HlslCompilerSet.None)
            | (named == 0 ? HlslCompilerSet.Fxc : HlslCompilerSet.None);
    }

    private void Add(ShaderSyntaxNode node, ShaderSyntaxNode access, ImmutableArray<string> resources, HlslCompilerSet rejecting, FindingKind kind, Frame frame)
    {
        rejecting = compilation.IsSlang ? rejecting : rejecting & compilers;
        ShaderSyntaxNode? place = node;

        for (Frame? current = frame; place is not null && !compilation.IsReportable(place); current = current.Caller)
        {
            place = current?.Call;

            if (current is null)
            {
                return;
            }
        }

        if (place is not null && rejecting != HlslCompilerSet.None && !_findings.Any(f => ReferenceEquals(f.Node, place)))
        {
            _findings.Add(new Finding(place, access, resources, rejecting, kind));
        }
    }

    /// <summary>値が、出力かリソースへの書き込みに影響するか。確認できない場合は <see langword="false"/>。</summary>
    private bool IsObserved(ExpressionSyntax value, Frame frame, HashSet<ShaderSyntaxNode> visited)
    {
        SyntaxNode node = value;

        while (true)
        {
            switch (node.Parent)
            {
                case ParenthesizedExpressionSyntax or MemberAccessExpressionSyntax or CastExpressionSyntax or PrefixUnaryExpressionSyntax or InitializerListExpressionSyntax:
                    break;

                case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "/" } sum:
                    // 同じ変数どうしの演算は、打ち消し合う場合がある。
                    if (sum.OperatorToken.Text != "+" && NamesIn(sum.Left).Overlaps(NamesIn(sum.Right)) && node is not InvocationExpressionSyntax)
                    {
                        return false;
                    }

                    break;

                case ElementAccessExpressionSyntax element when ReferenceEquals(element.Index, node):
                    return IsResource(element.Target) && IsWritten(element);

                // 0 を掛けた結果は使用されない。
                case BinaryExpressionSyntax { OperatorToken.Text: "*" } product:
                    if (MayBeZero(ReferenceEquals(product.Left, node) ? product.Right : product.Left))
                    {
                        return false;
                    }

                    break;

                // 相手の引数が定数でなければ、結果は値によって変わる。
                case InvocationExpressionSyntax { TargetName: "dot" or "lerp" or "max" or "min" or "mul" or "pow" or "distance" } combined
                    when combined.ArgumentExpressions.All(a => ReferenceEquals(a, node) || (Runtime(a, frame) is not null && !NamesIn(a).Overlaps(NamesIn((ExpressionSyntax)node))))
                         && compilation.GetFunctionDeclarations(combined.TargetName!, program).IsEmpty:
                    break;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax method } write when !ReferenceEquals(method, node):
                    return IsWrite(method.Name) && IsResource(method.Target);

                case InvocationExpressionSyntax { TargetName: { } name } call when !ReferenceEquals(call.Target, node):
                    if (!compilation.GetFunctionDeclarations(name, program).IsEmpty || name is not ("saturate" or "abs" or "sqrt" or "exp" or "log" or "sin" or "cos" or "float" or "float2" or "float3" or "float4" or "half2" or "half3" or "half4"
                        or "normalize" or "length" or "frac" or "floor" or "ceil" or "uint" or "int" or "uint2" or "uint3" or "uint4" or "asuint" or "asfloat" or "asint" or "rcp"))
                    {
                        return false;
                    }

                    break;

                case ReturnStatementSyntax:
                    return frame.ReturnObserved;

                case VariableDeclaratorSyntax variable when ReferenceEquals(variable.Initializer, node):
                    return IsVariableObserved(variable, variable.Name, (ShaderSyntaxNode)node, frame, visited);

                case AssignmentExpressionSyntax assignment when ReferenceEquals(assignment.Right, node):
                    if (IsResourceElement(assignment.Left))
                    {
                        return true;
                    }

                    if (assignment.OperatorToken.Text == "*=" && MayBeZero(assignment.Left))
                    {
                        return false;
                    }

                    return RootOf(assignment.Left) is { } root
                        && _binder.ResolveName(root) is { Kind: DeclaredNameKind.Local, Candidates: [{ } target] }
                        && IsVariableObserved(target.Declarator, root.Name, assignment, frame, visited);

                default:
                    return false;
            }

            node = node.Parent;
        }
    }

    /// <summary>0 のリテラルか、0 で初期化した変数か。掛けた結果が 0 に決まる場合がある。</summary>
    private bool MayBeZero(ExpressionSyntax factor) => Unwrap(factor) switch
    {
        LiteralExpressionSyntax literal => !IsNonZero(literal),
        IdentifierExpressionSyntax identifier => _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: { } initializer } }] }
            && Unwrap(initializer) is LiteralExpressionSyntax value && !IsNonZero(value),
        _ => false,
    };

    private static HashSet<string> NamesIn(ExpressionSyntax expression)
        => [.. expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Select(i => i.Name)];

    /// <summary>後ろの位置が、値を選んだ条件とは無関係に実行されることを確認できるか。</summary>
    private bool IsExecuted(IdentifierExpressionSyntax identifier, ShaderSyntaxNode from, Frame frame)
    {
        HashSet<SyntaxNode> enclosing = new(from.Ancestors(), ReferenceEqualityComparer.Instance);
        HashSet<SyntaxNode> around = new(identifier.Ancestors(), ReferenceEqualityComparer.Instance);

        // 値を代入したブロックが return か break で終わる場合は、後ろの位置へ進まない。
        if (from.Ancestors().TakeWhile(a => !around.Contains(a)).Any(a => a is BlockStatementSyntax { Statements: [.., ReturnStatementSyntax] }
                || (a is BlockStatementSyntax { Statements: [.., JumpStatementSyntax] }
                    && a.Ancestors().FirstOrDefault(l => l is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax) is { } loop && around.Contains(loop))))
        {
            return false;
        }

        return identifier.Ancestors().TakeWhile(a => !enclosing.Contains(a)).All(a => a switch
        {
            IfStatementSyntax branch => Constant(branch.Condition) is null && Runtime(branch.Condition, frame) is { } dependencies && !dependencies.Overlaps(_selectedBy),
            ForStatementSyntax loop => CountOf(loop) > 0,
            WhileStatementSyntax or SwitchStatementSyntax => false,
            _ => true,
        });
    }

    /// <summary>代入した変数が、後ろで出力に影響するか。</summary>
    private bool IsVariableObserved(ShaderSyntaxNode variable, string name, ShaderSyntaxNode assignedAt, Frame frame, HashSet<ShaderSyntaxNode> visited)
    {
        if (!visited.Add(assignedAt) || visited.Count > 64)
        {
            return false;
        }

        List<IdentifierExpressionSyntax> later = [];
        bool passed = false;

        foreach (ShaderSyntaxNode node in frame.Function.Body!.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
        {
            if (ReferenceEquals(node, assignedAt))
            {
                passed = true;
            }
            else if (passed && node is IdentifierExpressionSyntax identifier && identifier.Name == name && !identifier.Ancestors().Contains(assignedAt)
                && _binder.ResolveName(identifier) is { Candidates: [{ } candidate] } && ReferenceEquals(candidate.Declarator, variable))
            {
                later.Add(identifier);
            }
        }

        // 値全体を代入し直す場合は、前の値が使用されない場合がある。
        if (later.Any(i => i.Parent is AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment && ReferenceEquals(assignment.Left, i)))
        {
            return false;
        }

        if (variable is ParameterSyntax parameter && frame.Caller is null && parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text is "out" or "inout"))
        {
            return true;
        }

        if (variable is ParameterSyntax output && frame is { Caller: { } caller, Call: { } call } && IsOutput(output))
        {
            int index = frame.Function.ParameterList.TakeWhile(p => !ReferenceEquals(p, output)).Count();
            return IsReadLater(call.ArgumentExpressions.ElementAt(index), call, caller);
        }

        return later.Any(i => IsExecuted(i, assignedAt, frame) && IsObserved(i, frame, visited));
    }

    /// <summary>出力の引数に渡した変数が、後ろで出力に影響するか。</summary>
    private bool IsReadLater(ExpressionSyntax argument, InvocationExpressionSyntax invocation, Frame frame)
        => RootOf(argument) is { } root
            && _binder.ResolveName(root) is { Kind: DeclaredNameKind.Local, Candidates: [{ } target] }
            && IsVariableObserved(target.Declarator, root.Name, invocation, frame, []);

    /// <summary>書き込みのできるリソースの要素か。</summary>
    private bool IsResourceElement(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax member => IsResourceElement(member.Target),
        ParenthesizedExpressionSyntax parenthesized => IsResourceElement(parenthesized.Expression),
        ElementAccessExpressionSyntax element => IsResource(element.Target) || IsResourceElement(element.Target),
        _ => false,
    };

    private void Assign(ExpressionSyntax target, Contents? value, State state, Frame frame)
    {
        if (RootOf(target) is not { } root || _binder.ResolveName(root) is not { Candidates: [{ } candidate] })
        {
            return;
        }

        if (candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax } global } && !global.HasModifier("static"))
        {
            // DXC は、同じリソースの代入を受け付ける。FXC の誤りは WriteTargetAnalyzer が報告する。
            if (!state.Uncertain
                && ResourceElementTypeAnalyzer.IsResource(candidate.Type.TypeName)
                && value is not null
                && value.TryGetValue(string.Empty, out Value? assignedValue)
                && assignedValue.Roots is { } roots
                && !roots.Contains(root.Name)
                && !roots.Contains(Unassigned))
            {
                Add(target, target, [root.Name], HlslCompilerSet.Dxc, FindingKind.GlobalAssignment, frame);
            }

            return;
        }

        if (!state.Variables.TryGetValue(candidate.Declarator, out Contents? before))
        {
            before = [];
        }

        string? path = PathOf(target);

        if (path is null)
        {
            state.Variables[candidate.Declarator] = AssignAnyElement(target, value, before, frame) ?? Contents.Of(Unknown);
            return;
        }

        Contents after = [];

        foreach ((string key, Value old) in before)
        {
            if (!key.StartsWith(path, StringComparison.Ordinal))
            {
                after[key] = old;
            }
        }

        foreach ((string key, Value assigned) in value ?? Contents.Of(Unknown))
        {
            after[path + key] = assigned;
        }

        state.Variables[candidate.Declarator] = after;
    }

    /// <summary>実行時に決まる添字の要素へ代入した後の、配列の値。特定できない場合は <see langword="null"/>。</summary>
    private Contents? AssignAnyElement(ExpressionSyntax target, Contents? value, Contents before, Frame frame)
    {
        if (value is null || !value.TryGetValue(string.Empty, out Value? assigned))
        {
            return null;
        }

        ImmutableHashSet<ShaderSyntaxNode> indexed = [];
        ExpressionSyntax array = target;

        while (array is ElementAccessExpressionSyntax element)
        {
            if ((CounterIndex(element.Index, frame) ?? Runtime(element.Index, frame)) is not { } index)
            {
                return null;
            }

            indexed = indexed.Union(index);
            array = element.Target;
        }

        if (array is not IdentifierExpressionSyntax)
        {
            return null;
        }

        Contents after = [];

        foreach ((string key, Value old) in before)
        {
            after[key] = Join(old, assigned, indexed, null);
        }

        return after;
    }

    /// <summary>変数の中の位置。添字が定数でない場合は <see langword="null"/>。</summary>
    private string? PathOf(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case IdentifierExpressionSyntax:
                return string.Empty;

            case ParenthesizedExpressionSyntax parenthesized:
                return PathOf(parenthesized.Expression);

            case MemberAccessExpressionSyntax member:
                return PathOf(member.Target) is { } owner ? $"{owner}.{member.Name}" : null;

            case ElementAccessExpressionSyntax element:
                return PathOf(element.Target) is { } array && IndexOf(element) is { } index ? string.Create(CultureInfo.InvariantCulture, $"{array}[{index}]") : null;

            default:
                return null;
        }
    }

    private long? IndexOf(ElementAccessExpressionSyntax element)
        => Unwrap(element.Index) is LiteralExpressionSyntax literal && _binder.GetLiteralValues(literal.Token, element) is [{ } only] ? only.Value
            : _constants.Evaluate(element.Index) is { IsInteger: true } constant ? (long)constant.Value
            : Unwrap(element.Index) is InvocationExpressionSyntax call && ReturnedConstant(call) is { } returned ? (long)returned
            : null;

    /// <summary>定数だけを渡した呼び出しの、戻り値。条件で分岐して値を返すだけの関数を対象とする。</summary>
    private double? ReturnedConstant(InvocationExpressionSyntax call)
    {
        ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

        if (call.TargetName is not { } name || _binder.CallsNonGlobalFunction(call, name)
            || compilation.GetFunctionDeclarations(name, program).Where(d => d.Body is not null).ToArray() is not [{ Parent: not TemplateDeclarationSyntax } function]
            || function.ParameterList.ToArray() is not { } parameters || parameters.Length != arguments.Length
            || parameters.Any(p => IsOutput(p) || WrittenIn(function).Contains(p.Name)))
        {
            return null;
        }

        List<ParameterSyntax> assumed = [];

        for (int i = 0; i < parameters.Length; i++)
        {
            if (_constants.Evaluate(arguments[i]) is { } passed && _constants.Convert(passed, parameters[i].Type.Name, literal: false) is { } converted && _constants.Assumed.TryAdd(parameters[i], converted.Value))
            {
                assumed.Add(parameters[i]);
            }
        }

        (bool isKnown, double? result) = Run(function.Body!.Statements);

        foreach (ParameterSyntax parameter in assumed)
        {
            _constants.Assumed.Remove(parameter);
        }

        return isKnown ? result : null;

        // 値を返した場合は値を、次の文に進む場合は null を返す。
        (bool IsKnown, double? Returned) Run(IEnumerable<StatementSyntax> statements)
        {
            foreach (StatementSyntax statement in statements)
            {
                (bool isKnown, double? value) = statement switch
                {
                    BlockStatementSyntax block => Run(block.Statements),
                    LocalDeclarationStatementSyntax or EmptyStatementSyntax or SwitchLabelStatementSyntax => (true, null),
                    ReturnStatementSyntax { Expression: { } expression } => _constants.Evaluate(expression) is { } constant && _constants.Convert(constant, function.ReturnType.Name, literal: false) is { } converted ? (true, converted.Value) : (false, null),
                    IfStatementSyntax branch => Constant(branch.Condition) is not { } chosen ? (false, null) : chosen ? Run([branch.ThenStatement]) : branch.ElseStatement is { } other ? Run([other]) : (true, null),
                    SwitchStatementSyntax body => Choose(body),
                    _ => (false, (double?)null),
                };

                if (!isKnown || value is not null)
                {
                    return (isKnown, value);
                }
            }

            return (true, null);
        }

        (bool IsKnown, double? Returned) Choose(SwitchStatementSyntax body)
        {
            if (_constants.Evaluate(body.Expression) is not { } selected)
            {
                return (false, null);
            }

            StatementSyntax[] statements = [.. body.Statements];
            double?[] labels = [.. statements.Select(s => s is SwitchLabelStatementSyntax { Value: { } value } ? _constants.Evaluate(value)?.Value : null)];

            if (statements.Where((s, i) => s is SwitchLabelStatementSyntax { Value: not null } && labels[i] is null).Any())
            {
                return (false, null);
            }

            int start = Array.IndexOf(labels, selected.Value);
            start = start >= 0 ? start : Array.FindIndex(statements, s => s is SwitchLabelStatementSyntax { Value: null });
            return start < 0 ? (true, null) : Run(statements.Skip(start).TakeWhile(s => s is not JumpStatementSyntax { Keyword.Text: "break" }));
        }
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
        => expression is ParenthesizedExpressionSyntax parenthesized ? Unwrap(parenthesized.Expression) : expression;

    /// <summary>式の値に含まれるリソースを求める。特定できない場合は <see langword="null"/>。</summary>
    private Contents? Resolve(ExpressionSyntax expression, State state, Frame frame)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Resolve(parenthesized.Expression, state, frame);

            case IdentifierExpressionSyntax identifier:
                if (_binder.ResolveName(identifier) is not { Candidates: [{ } candidate] } resolved)
                {
                    return null;
                }

                if (state.Variables.TryGetValue(candidate.Declarator, out Contents? contents))
                {
                    return contents;
                }

                return resolved.Kind == DeclaredNameKind.Global && candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration }
                    && !declaration.HasModifier("static")
                    && IsResourceType(candidate.Type.TypeName)
                        ? Contents.Of(new Value([identifier.Name], []))
                        : null;

            case MemberAccessExpressionSyntax member when IsResourceHolder(TypeName(member.Target)):
                return Resolve(member.Target, state, frame)?.Under("." + member.Name);

            case ElementAccessExpressionSyntax element when Resolve(element.Target, state, frame) is { } array:
                if (array.TryGetValue(string.Empty, out Value? whole))
                {
                    return Contents.Of(whole.Roots is { Count: 1 } roots && !roots.Contains(Unassigned) && TypeOf(element.Target) is { IsArray: true }
                        ? whole with { Roots = [$"{roots[0]}[{(_constants.Evaluate(element.Index) is { } constant ? constant.Value.ToString(CultureInfo.InvariantCulture) : string.Concat(element.Index.DescendantTokens().Select(t => t.Text)))}]"] }
                        : whole);
                }

                if (IndexOf(element) is { } index)
                {
                    return array.Under(string.Create(CultureInfo.InvariantCulture, $"[{index}]"));
                }

                return (CounterIndex(element.Index, frame) ?? Runtime(element.Index, frame)) is { } indexed ? AnyElement(array, indexed) : null;

            case ConditionalExpressionSyntax conditional:
                if (Constant(conditional.Condition) is { } known)
                {
                    return Resolve(known ? conditional.WhenTrue : conditional.WhenFalse, state, frame);
                }

                return Resolve(conditional.WhenTrue, state, frame) is { } whenTrue && Resolve(conditional.WhenFalse, state, frame) is { } whenFalse
                    ? Join(whenTrue, whenFalse, Runtime(conditional.Condition, frame) ?? ComparedCounter(conditional.Condition, frame), conditional.Condition)
                    : null;

            case InitializerListExpressionSyntax list when list.Parent is VariableDeclaratorSyntax { AllArrayRanks.IsEmpty: false }:
                Contents elements = [];
                int position = 0;

                foreach (ExpressionSyntax item in list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>())
                {
                    if (!IsResource(item) || Resolve(item, state, frame) is not { } single)
                    {
                        return null;
                    }

                    elements[string.Create(CultureInfo.InvariantCulture, $"[{position++}]")] = single.At(string.Empty);
                }

                return elements;

            case InvocationExpressionSyntax invocation:
                return Call(invocation, state, frame);

            default:
                return null;
        }
    }

    private ImmutableHashSet<ShaderSyntaxNode>? CounterIndex(ExpressionSyntax index, Frame frame)
        => Unwrap(index) switch
        {
            IdentifierExpressionSyntax identifier when _binder.ResolveName(identifier) is { Candidates: [{ } candidate] } => frame.Counters.GetValueOrDefault(candidate.Declarator),
            BinaryExpressionSyntax { OperatorToken.Text: "+" or "-", Right: LiteralExpressionSyntax } sum => CounterIndex(sum.Left, frame),
            _ => null,
        };

    private static Contents? AnyElement(Contents array, ImmutableHashSet<ShaderSyntaxNode> indexed)
    {
        Value? any = null;

        foreach ((string key, Value value) in array)
        {
            if (value.Roots is null || value.Dependencies.Overlaps(indexed) || key.Count(c => c == '[') != 1 || key[^1] != ']')
            {
                return null;
            }

            any = any is null ? value : new Value(any.Roots!.Union(value.Roots), any.Dependencies.Union(value.Dependencies), any.Origin ?? value.Origin);
        }

        return any is null ? null : Contents.Of(any.Roots!.Count > 1 ? any with { Dependencies = any.Dependencies.Union(indexed) } : any);
    }

    /// <summary>関数の呼び出しをたどる。</summary>
    /// <returns>戻り値に含まれるリソース。特定できない場合は <see langword="null"/>。</returns>
    private Contents? Call(InvocationExpressionSyntax invocation, State state, Frame frame)
    {
        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];

        if (invocation.TargetName is not { } name
            || _binder.CallsNonGlobalFunction(invocation, name)
            || compilation.GetFunctionDeclarations(name, program) is not { IsEmpty: false } declarations)
        {
            if (MayAssignStatics(invocation))
            {
                ForgetStatics(state);
            }

            foreach (ExpressionSyntax argument in arguments.Where(HoldsResource))
            {
                Assign(argument, null, state, frame);
            }

            return null;
        }

        FunctionDeclarationSyntax[] definitions = [.. declarations.Where(d => d.Body is not null && d.ParameterList.Count() == arguments.Length)];
        bool passesAmbiguous = arguments.Any(a => HoldsResource(a) && Resolve(a, state, frame) is { } passed && (passed.Count != 1 || passed.Values.Any(v => v.Roots is { } roots && RejectingOf(roots) != HlslCompilerSet.None)));

        if (definitions is not [{ } function]
            || function.Parent is TemplateDeclarationSyntax
            || Depth(frame) >= MaxDepth
            || _calls >= MaxCalls
            || (!passesAmbiguous && !Selects(function, [])))
        {
            if (MayAssignStatics(invocation))
            {
                ForgetStatics(state);
            }

            foreach (ExpressionSyntax argument in arguments.Where(HoldsResource))
            {
                // 書き込む仮引数を特定できない。
                if (definitions is not [{ } single] || single.ParameterList.Any(IsOutput))
                {
                    Assign(argument, null, state, frame);
                }
            }

            return null;
        }

        _calls++;
        ParameterSyntax[] parameters = [.. function.ParameterList];
        Frame called = new() { Function = function, Caller = frame, Call = invocation, ReturnObserved = IsObserved(invocation, frame, []) };
        State inner = new() { Path = state.Path, Uncertain = state.Uncertain };

        foreach ((ShaderSyntaxNode variable, Contents contents) in state.Variables)
        {
            if (variable.Parent?.Parent is CompilationUnitSyntax)
            {
                inner.Variables[variable] = contents;
            }
        }

        for (int i = 0; i < arguments.Length; i++)
        {
            ParameterSyntax parameter = parameters[i];

            if (IsResourceHolder(parameter.Type.Name))
            {
                inner.Variables[parameter] = parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text == "out")
                    ? []
                    : Resolve(arguments[i], state, frame) ?? Contents.Of(Unknown);
            }
            else if (!IsOutput(parameter) && Runtime(arguments[i], frame) is { } dependencies)
            {
                called.Parameters[parameter] = dependencies;
            }

            if ((_usesFxc || _requiresLiteralIndex) && !IsOutput(parameter) && RuntimeIndex(arguments[i], frame) is { } index)
            {
                called.Indices[parameter] = index;
            }

            if (!IsOutput(parameter) && !IsResourceHolder(parameter.Type.Name) && RuntimeOffset(arguments[i], frame) is { } offset)
            {
                called.Offsets[parameter] = offset;
            }
            else if (!IsOutput(parameter) && IsOutOfRange(arguments[i], frame))
            {
                called.OutOfRange.Add(parameter);
            }
        }

        // 呼び出しごとに渡した定数で、呼び出す関数の中の条件を判定する。
        ParameterSyntax[] constant = [.. parameters.Where((p, i) => !IsOutput(p) && p.AllArrayRanks.IsEmpty && !WrittenIn(function).Contains(p.Name) && !_constants.Assumed.ContainsKey(p)
            && _constants.Evaluate(arguments[i]) is { } passed && _constants.Convert(passed, p.Type.Name, literal: false) is { } converted && _constants.Assumed.TryAdd(p, converted.Value))];
        State? end = Execute(function.Body!, inner, called);

        foreach (ParameterSyntax parameter in constant)
        {
            _constants.Assumed.Remove(parameter);
        }

        List<(State State, Contents? Value, ShaderSyntaxNode? Statement)> exits = [.. called.Returns];

        if (end is not null)
        {
            exits.Add((end, null, null));
        }

        if (exits.Count == 0)
        {
            return null;
        }

        State joined = exits[0].State;
        Contents? returned = Returned(exits, state);

        foreach ((State other, _, _) in exits.Skip(1))
        {
            // 途中の return に進むかどうかは、その経路の条件で決まる。
            ImmutableHashSet<ShaderSyntaxNode>? dependencies = joined.Uncertain || other.Uncertain ? null : joined.Path.Union(other.Path).Except(state.Path);
            joined = Join(joined, other, dependencies, state, null);
        }

        foreach ((ShaderSyntaxNode variable, Contents contents) in joined.Variables)
        {
            if (variable.Parent?.Parent is CompilationUnitSyntax)
            {
                state.Variables[variable] = contents;
            }
        }

        for (int i = 0; i < arguments.Length; i++)
        {
            ParameterSyntax parameter = parameters[i];

            if (IsOutput(parameter) && IsResourceHolder(parameter.Type.Name))
            {
                Assign(arguments[i], joined.Variables.GetValueOrDefault(parameter), state, frame);
            }
        }

        return returned;
    }

    /// <summary>戻り値に含まれるリソースを、すべての <c>return</c> から求める。</summary>
    private static Contents? Returned(List<(State State, Contents? Value, ShaderSyntaxNode? Statement)> exits, State before)
    {
        if (exits.Any(e => e.Value is null))
        {
            return null;
        }

        if (exits.Count > 2
            && exits.All(e => !e.State.Uncertain && e.Value is { Count: 1 } only && only.TryGetValue(string.Empty, out Value? value) && value is { Roots.Count: 1, Dependencies.IsEmpty: true }))
        {
            // return に進む条件どうしが同じ変数に依存する場合も、最初と最後の return には進める。
            Value[] values = [.. exits.Select(e => e.Value![string.Empty])];

            return values[0].SameRoots(values[^1])
                ? values.All(v => v.SameRoots(values[0])) ? exits[0].Value : null
                : Contents.Of(new Value(
                    values[0].Roots!.Union(values.SelectMany(v => v.Roots!)),
                    exits.Aggregate(ImmutableHashSet<ShaderSyntaxNode>.Empty, (all, e) => all.Union(e.State.Path)).Except(before.Path),
                    ConditionOf(exits[0].Statement)));
        }

        Contents joined = exits[0].Value!;
        State previous = exits[0].State;
        ShaderSyntaxNode? statement = exits[0].Statement;

        foreach ((State other, Contents? value, ShaderSyntaxNode? next) in exits.Skip(1))
        {
            ImmutableHashSet<ShaderSyntaxNode>? dependencies = previous.Uncertain || other.Uncertain ? null : previous.Path.Union(other.Path).Except(before.Path);
            joined = Join(joined, value!, dependencies, ConditionOf(statement) ?? ConditionOf(next));
            statement = next;
            previous = other;
        }

        return joined;

        static ExpressionSyntax? ConditionOf(ShaderSyntaxNode? statement) => statement?.FirstAncestorOrDefault<IfStatementSyntax>()?.Condition;
    }

    private static int Depth(Frame frame)
    {
        int depth = 0;

        for (Frame? current = frame.Caller; current is not null; current = current.Caller)
        {
            depth++;
        }

        return depth;
    }

    private static bool IsOutput(ParameterSyntax parameter) => parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text is "out" or "inout");

    /// <summary>関数か、そこから呼び出す関数が、リソースを変数へ代入するか、条件で選ぶか、変数の添字で成分に書き込むか。</summary>
    private bool Selects(FunctionDeclarationSyntax function, HashSet<FunctionDeclarationSyntax> visiting)
    {
        if (_selects.TryGetValue(function, out bool known))
        {
            return known;
        }

        if (function.Body is null || !visiting.Add(function))
        {
            return false;
        }

        bool selects = IsResourceHolder(function.ReturnType.Name);

        foreach (ShaderSyntaxNode node in selects ? [] : function.Body.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
        {
            if (node switch
                {
                    VariableDeclarationSyntax declaration => IsResourceHolder(declaration.Type.Name),
                    ConditionalExpressionSyntax conditional => HoldsResource(conditional.WhenTrue),
                    ElementAccessExpressionSyntax element => LiteralIndexRequiredBy(element) != HlslCompilerSet.None || WritesComponent(element),
                    IdentifierExpressionSyntax identifier => IsStaticResource(identifier),
                    AssignmentExpressionSyntax assignment => assignment.OperatorToken.Kind == ShaderSyntaxKind.EqualsToken && HoldsResource(assignment.Left),
                    InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax } sampled => OffsetOf(sampled) is { } offset && Unwrap(offset) is not LiteralExpressionSyntax { Token.Text: ['0' or '1' or '2' or '3' or '4' or '5' or '6' or '7'] },
                    InvocationExpressionSyntax { TargetName: { } name } => compilation.GetFunctionDeclarations(name, program).Any(f => Selects(f, visiting)),
                    _ => false,
                })
            {
                selects = true;
                break;
            }
        }

        _selects[function] = selects;
        return selects;
    }

    /// <summary>テクスチャのメソッドに渡した、コンパイル時に決まる必要があるオフセット。</summary>
    /// <returns>オフセットの引数。渡していない場合と、<c>Gather</c> のように実行時の値を使用できる場合は <see langword="null"/>。</returns>
    private ExpressionSyntax? OffsetOf(InvocationExpressionSyntax invocation)
    {
        if (invocation.Target is not MemberAccessExpressionSyntax method)
        {
            return null;
        }

        int index = method.Name switch
        {
            "Load" => 1,
            "Sample" => 2,
            "SampleBias" or "SampleLevel" or "SampleCmp" or "SampleCmpLevelZero" => 3,
            "SampleGrad" or "SampleCmpLevel" or "SampleCmpBias" => 4,
            "SampleCmpGrad" => 5,
            _ => -1,
        };

        if (index < 0 || TypeOf(method.Target) is not { IsArray: false } texture)
        {
            return null;
        }

        return texture.Name switch
        {
            "Texture1D" or "Texture1DArray" or "Texture2D" or "Texture2DArray" or "Texture3D" => invocation.ArgumentExpressions.ElementAtOrDefault(index),
            "Texture2DMS" or "Texture2DMSArray" when method.Name == "Load" => invocation.ArgumentExpressions.ElementAtOrDefault(2),
            _ => null,
        };
    }

    /// <summary>オフセットが、コンパイル時に決まる -8 以上 7 以下の値かを検査する。シェーダーモデル 6.7 以降の DXC は、どの値も受け付ける。</summary>
    private void CheckOffset(InvocationExpressionSyntax invocation, State state, Frame frame)
    {
        if (state.Uncertain || OffsetOf(invocation) is not { } offset)
        {
            return;
        }

        HlslCompilerSet rejecting = HlslCompilerSet.Fxc | (HlslShaderModels.OfDxc(compilation, program) is < 67 ? HlslCompilerSet.Dxc : HlslCompilerSet.None);

        // 1 次元のテクスチャでは、2 つ目以降の成分は使用されない。
        bool truncated = TypeOf(((MemberAccessExpressionSyntax)invocation.Target).Target) is { Name: "Texture1D" or "Texture1DArray" }
            && !(TypeOf(offset) is { IsArray: false } type && compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar);

        ImmutableHashSet<ShaderSyntaxNode>? dependencies = truncated ? Runtime(offset, frame) : RuntimeOffset(offset, frame);

        // 回数が決まるループは、オフセットを決めるために展開される。
        if (dependencies?.Overlaps(_unrolledForOffset) == true)
        {
            dependencies = dependencies.Except(_unrolledForOffset) is { IsEmpty: false } remaining ? remaining : null;
        }

        if (dependencies is not null)
        {
            _selectedBy = dependencies;

            if (!dependencies.Overlaps(state.Path) && IsObserved(invocation, frame, []))
            {
                Add(offset, invocation, [], rejecting, FindingKind.RuntimeOffset, frame);
            }
        }
        else if (!truncated && (IsOutOfRange(offset, frame)
                                || ValuesOf(offset, 0)?.Take(TypeName(((MemberAccessExpressionSyntax)invocation.Target).Target)?.StartsWith("Texture3D", StringComparison.Ordinal) == true ? 3 : 2).Any(v => unchecked((int)(long)v) is < -8 or > 7) == true))
        {
            _selectedBy = [];

            if (IsObserved(invocation, frame, []))
            {
                Add(offset, invocation, [], rejecting, FindingKind.OffsetOutOfRange, frame);
            }
        }
    }

    /// <summary>オフセットの成分のどれかが、実行時に決まることを確認する。</summary>
    /// <returns>依存する変数の宣言。確認できない場合は <see langword="null"/>。</returns>
    private ImmutableHashSet<ShaderSyntaxNode>? RuntimeOffset(ExpressionSyntax expression, Frame frame)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return RuntimeOffset(parenthesized.Expression, frame);

            case CastExpressionSyntax { Type.ArrayRanks.IsEmpty: true } cast:
                return RuntimeOffset(cast.Operand, frame);

            case InvocationExpressionSyntax { TargetName: { } name } constructor when compilation.TypeSystem.TryDescribeNumeric(name, out _):
                return constructor.ArgumentExpressions.Select(a => RuntimeOffset(a, frame)).Where(d => d is not null).OrderBy(d => d!.Overlaps(_unrolledForOffset)).FirstOrDefault();

            // リソースから読み取った値。
            case ElementAccessExpressionSyntax element when IsResource(element.Target):
                return [];

            case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax array } element when TypeOf(array) is { IsArray: true } && HasDistinctElements(array):
                return Runtime(element.Index, frame);

            case ConditionalExpressionSyntax conditional
                when LiteralOffset(conditional.WhenTrue) is { } first && LiteralOffset(conditional.WhenFalse) is { } second && first != second:
                return Runtime(conditional.Condition, frame) ?? ComparedCounter(conditional.Condition, frame);

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" } unary:
                return RuntimeOffset(unary.Operand, frame);

            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" } binary
                when IsNonZeroLiteral(binary.Right) || IsNonZeroLiteral(binary.Left):
                return RuntimeOffset(IsNonZeroLiteral(binary.Right) ? binary.Left : binary.Right, frame);

            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" } binary:
                ImmutableHashSet<ShaderSyntaxNode>? left = RuntimeOffset(binary.Left, frame);
                ImmutableHashSet<ShaderSyntaxNode>? right = RuntimeOffset(binary.Right, frame);

                // 展開されるループの変数は、繰り返しごとに値が決まる。
                return left is null != right is null && IsUnrolledCounter(left is null ? binary.Left : binary.Right, frame) ? left ?? right
                    : left is not null && right is not null && binary.OperatorToken.Text != "*" && !left.Overlaps(right) ? left.Union(right)
                    : Runtime(expression, frame);

            case IdentifierExpressionSyntax counter
                when _binder.ResolveName(counter) is { Candidates: [{ } kept] } && frame.KeptCounters.Contains(kept.Declarator):
                return [kept.Declarator];

            case IdentifierExpressionSyntax identifier when BranchOf(identifier, frame.Function) is { } branch:
                return Runtime(branch.Condition, frame);

            case IdentifierExpressionSyntax identifier
                when _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ } candidate] } && !WrittenIn(frame.Function).Contains(identifier.Name):
                return candidate.Declarator switch
                {
                    ParameterSyntax parameter => frame.Parameters.GetValueOrDefault(parameter) ?? frame.Offsets.GetValueOrDefault(parameter),
                    VariableDeclaratorSyntax { Initializer: { } initializer and not InitializerListExpressionSyntax } => RuntimeOffset(initializer, frame),
                    _ => null,
                };

            default:
                return Runtime(expression, frame);
        }
    }

    /// <summary>2 回以上の決まった回数を繰り返し、展開されるループの変数か。</summary>
    private bool IsUnrolledCounter(ExpressionSyntax expression, Frame frame)
        => Unwrap(expression) is IdentifierExpressionSyntax identifier
            && _binder.ResolveName(identifier) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent.Parent: ForStatementSyntax loop } counter }] }
            && !frame.KeptCounters.Contains(counter)
            && ReferenceEquals(CounterOf(loop), counter)
            && CountOf(loop) >= 2;

    /// <summary>展開されないループの変数と、最初の値より後の定数の比較か。結果は繰り返しごとに異なる。</summary>
    private ImmutableHashSet<ShaderSyntaxNode>? ComparedCounter(ExpressionSyntax condition, Frame frame)
        => VaryingCounter(condition, frame) ?? (Unwrap(condition) is BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=" or ">" or ">=" or "==" or "!=", Left: IdentifierExpressionSyntax identifier, Right: LiteralExpressionSyntax limit } comparison
            && _binder.ResolveName(identifier) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: LiteralExpressionSyntax start } counter }] }
            && frame.KeptCounters.Contains(counter)
            && _binder.GetLiteralValues(start.Token, counter) is [{ } first]
            && _binder.GetLiteralValues(limit.Token, comparison) is [{ } last]
            && (last.Value > first.Value || (last.Value == first.Value && comparison.OperatorToken.Text is "==" or "!="))
                ? [counter]
                : null);

    /// <summary>回数の決まった展開されないループで、条件の結果が繰り返しごとに異なる場合の、ループの変数。</summary>
    private ImmutableHashSet<ShaderSyntaxNode>? VaryingCounter(ExpressionSyntax condition, Frame frame)
    {
        if (condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Select(i => _binder.ResolveName(i)).Select(r => r.Candidates is [{ } only] ? only.Declarator : null).FirstOrDefault(d => d is not null && frame.KeptCounters.Contains(d))
                is not VariableDeclaratorSyntax { Parent.Parent: ForStatementSyntax loop } counter
            || IndexRangeAnalyzer.ValuesOf(loop, _constants, stopAt: 64) is not { } values)
        {
            return null;
        }

        bool? first = null;

        try
        {
            foreach (double value in values)
            {
                _constants.Assumed[counter] = value;

                if (Constant(condition) is not { } result)
                {
                    return null;
                }

                if (first is not null && first != result)
                {
                    return [counter];
                }

                first = result;
            }

            return null;
        }
        finally
        {
            _constants.Assumed.Remove(counter);
        }
    }

    /// <summary>局所変数の値が、使用する前の <c>if</c> の条件によって異なるリテラルになる場合の、その <c>if</c>。</summary>
    private IfStatementSyntax? BranchOf(IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function)
    {
        if (!WrittenIn(function).Contains(identifier.Name)
            || _binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax { Parent: BlockStatementSyntax block } local } } variable }] })
        {
            return null;
        }

        HashSet<ShaderSyntaxNode> assignments = new(
            function.Body!.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
                .Where(a => a is { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax target, Parent: ExpressionStatementSyntax } && target.Name == variable.Name),
            ReferenceEqualityComparer.Instance);

        if (AssignedNames(function.Body!, assignments).Contains(variable.Name))
        {
            return null;
        }

        string? value = variable.Initializer is { } initializer ? IntegerOffset(initializer) : null;
        IfStatementSyntax? branch = null;

        foreach (StatementSyntax statement in block.Statements.SkipWhile(s => !ReferenceEquals(s, local)).Skip(1))
        {
            AssignmentExpressionSyntax[] written = [.. statement.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Where(assignments.Contains)];

            if (identifier.Ancestors().Contains(statement))
            {
                return written.Length == 0 ? branch : null;
            }

            if (written.Length == 0)
            {
                continue;
            }

            string? before = value;
            branch = null;
            value = null;

            if (written is [{ } only] && ReferenceEquals(only.Parent, statement))
            {
                value = IntegerOffset(only.Right);
            }
            else if (statement is IfStatementSyntax conditional
                && !conditional.DescendantNodesAndSelf().Any(n => n is JumpStatementSyntax or ReturnStatementSyntax)
                && ValueIn(conditional.ThenStatement) is { } whenTrue
                && ValueIn(conditional.ElseStatement) is { } whenFalse)
            {
                branch = whenTrue == whenFalse ? null : conditional;
                value = whenTrue == whenFalse ? whenTrue : null;
            }

            string? ValueIn(StatementSyntax? side)
            {
                AssignmentExpressionSyntax[] own = [.. written.Where(w => side is not null && w.Ancestors().Contains(side))];
                return own.Length == 0 ? before
                    : own is [{ } single] && (ReferenceEquals(single.Parent, side) || ReferenceEquals(single.Parent!.Parent, side)) ? IntegerOffset(single.Right)
                    : null;
            }
        }

        return null;
    }

    /// <summary>整数のリテラルだけで指定したオフセット。</summary>
    private string? IntegerOffset(ExpressionSyntax expression)
        => LiteralOffset(expression) is { } text && text.All(c => char.IsAsciiDigit(c) || c is '-' or ',') ? text : null;

    /// <summary>2 つ以上の要素を持つリソースの配列の添字に、コンパイル時に決まる値が必要なコンパイラ。</summary>
    /// <remarks>
    /// DXC は、cbuffer の中のリソースと、グローバル変数の構造体に含まれるリソースの配列だけを検査する。
    /// リソースを含む構造体の配列は、FXC ではシェーダーモデル 5.1 でも、どのフィールドを使用する場合でも検査する。
    /// </remarks>
    private HlslCompilerSet LiteralIndexRequiredBy(ElementAccessExpressionSyntax element)
    {
        if (element.Index is LiteralExpressionSyntax || TypeOf(element.Target) is not { Dimensions: [not 1, ..] } array)
        {
            return HlslCompilerSet.None;
        }

        bool isResource = IsResourceName(array.Name);

        if (!isResource && !IsResourceHolder(array.Name))
        {
            return HlslCompilerSet.None;
        }

        return (isResource && !_requiresLiteralIndex ? HlslCompilerSet.None : _usesFxc && (isResource || IsInConstantBuffer(element.Target)) ? HlslCompilerSet.Fxc : HlslCompilerSet.None)
            | (_usesDxc && (isResource || SelectsResource(element)) && IsInConstantBuffer(element.Target) ? HlslCompilerSet.Dxc : HlslCompilerSet.None);

        static bool IsResourceName(string type) => ResourceElementTypeAnalyzer.IsResource(type) || type.StartsWith("sampler", StringComparison.Ordinal);

        // DXC は、要素のリソースを使用する場合だけ検査する。
        bool SelectsResource(ExpressionSyntax value)
        {
            while (value.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax && value.Parent.ChildNodes().FirstOrDefault() == value)
            {
                value = (ExpressionSyntax)value.Parent;

                if (TypeOf(value) is { } type && IsResourceName(type.Name))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>cbuffer の変数か、static でないグローバル変数の構造体のフィールドか。</summary>
    private bool IsInConstantBuffer(ExpressionSyntax target)
    {
        ExpressionSyntax root = target;
        bool isField = false;

        while (root is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            isField |= root is MemberAccessExpressionSyntax;
            root = root switch
            {
                MemberAccessExpressionSyntax member => member.Target,
                ElementAccessExpressionSyntax element => element.Target,
                _ => ((ParenthesizedExpressionSyntax)root).Expression,
            };
        }

        return root is IdentifierExpressionSyntax identifier
            && _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }] }
            && !declaration.HasModifier("static")
            && (declaration.Parent is ConstantBufferDeclarationSyntax || isField || _binder.IsStructType(declaration.Type.Name));
    }

    /// <summary>どの要素も同じリソースを指すローカルの配列か。FXC は、添字によらずリソースが決まるため受け付ける。</summary>
    private static bool HoldsSameResource(Contents? array)
        => array is { Count: > 1 } && array.Values.All(v => v.Roots is { Count: 1 } && v.SameRoots(array.Values.First()));

    /// <summary>配列の添字が実行時に決まることを確認する。</summary>
    /// <returns>依存する変数の宣言。確認できない場合は <see langword="null"/>。</returns>
    private ImmutableHashSet<ShaderSyntaxNode>? RuntimeIndex(ExpressionSyntax expression, Frame frame)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return RuntimeIndex(parenthesized.Expression, frame);

            case CastExpressionSyntax { Type.ArrayRanks.IsEmpty: true } cast:
                return RuntimeIndex(cast.Operand, frame);

            case InvocationExpressionSyntax { TargetName: "int" or "uint" or "float" or "floor" or "ceil" or "round" or "abs" } conversion
                when conversion.ArgumentExpressions.ToArray() is [{ } converted] && compilation.GetFunctionDeclarations(conversion.TargetName!, program).IsEmpty:
                return RuntimeIndex(converted, frame);

            case InvocationExpressionSyntax { TargetName: "min" or "max" } limited
                when limited.ArgumentExpressions.ToArray() is [{ } value, { } limit] && IsNonZeroLiteral(limit) && compilation.GetFunctionDeclarations(limited.TargetName!, program).IsEmpty:
                return RuntimeIndex(value, frame);

            case MemberAccessExpressionSyntax { Target: ElementAccessExpressionSyntax or MemberAccessExpressionSyntax } member:
                return RuntimeIndex(member.Target, frame);

            // 繰り返しの変数に、実行時に決まる値を加えた添字。
            case BinaryExpressionSyntax { OperatorToken.Text: "+" } sum when IsLoopVariable(sum.Left) || IsLoopVariable(sum.Right):
                return RuntimeIndex(IsLoopVariable(sum.Left) ? sum.Right : sum.Left, frame);

            case BinaryExpressionSyntax { OperatorToken.Text: "%", Right: LiteralExpressionSyntax { Token.Text: not ("1" or "1u" or "1U") } } remainder:
                return RuntimeIndex(remainder.Left, frame);

            case IdentifierExpressionSyntax identifier
                when _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: ParameterSyntax parameter }] }
                    && !WrittenIn(frame.Function).Contains(identifier.Name)
                    && frame.Indices.TryGetValue(parameter, out ImmutableHashSet<ShaderSyntaxNode>? passed):
                return passed;

            case IdentifierExpressionSyntax identifier
                when _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: { } initializer and not InitializerListExpressionSyntax } }] }
                    && !WrittenIn(frame.Function).Contains(identifier.Name):
                return RuntimeIndex(initializer, frame);

            default:
                return RuntimeOffset(expression, frame);
        }

        bool IsLoopVariable(ExpressionSyntax term)
            => Unwrap(term) is IdentifierExpressionSyntax identifier
                && _binder.ResolveName(identifier) is { Candidates: [{ Declarator.Parent: VariableDeclarationSyntax { Parent: ForStatementSyntax } }] };
    }

    /// <summary>関数の外で宣言した、<c>static</c> のリソースの名前か。</summary>
    private bool IsStaticResource(IdentifierExpressionSyntax identifier)
        => (_statics ??= FindStatics()).Any(s => s.Name == identifier.Name)
            && _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global };

    /// <summary>どの成分も 0 でないリテラルか。</summary>
    private bool IsNonZeroLiteral(ExpressionSyntax expression) => Unwrap(expression) switch
    {
        LiteralExpressionSyntax literal => IsNonZero(literal),
        InvocationExpressionSyntax { TargetName: { } name } constructor => compilation.TypeSystem.TryDescribeNumeric(name, out _) && constructor.ArgumentExpressions.All(IsNonZeroLiteral),
        _ => false,
    };

    /// <summary>リテラルだけで書いたオフセットの成分。すべての成分が同じ場合は、<c>1</c> と <c>int2(1, 1)</c> を区別しない。</summary>
    private string? LiteralOffset(ExpressionSyntax expression)
    {
        switch (Unwrap(expression))
        {
            case LiteralExpressionSyntax literal:
                return literal.Token.Text;

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" } unary when Unwrap(unary.Operand) is LiteralExpressionSyntax literal && IsNonZero(literal):
                return "-" + literal.Token.Text;

            case InvocationExpressionSyntax { TargetName: { } name } constructor when compilation.TypeSystem.TryDescribeNumeric(name, out _):
                string?[] components = [.. constructor.ArgumentExpressions.Select(LiteralOffset)];
                return components.Contains(null) ? null : string.Join(',', components.Distinct().Count() == 1 ? components.Distinct() : components);

            default:
                return null;
        }
    }

    /// <summary>初期値の要素がすべて異なる、書き換えない配列か。同じ値だけの配列は、添字によらず値が決まる。</summary>
    private bool HasDistinctElements(IdentifierExpressionSyntax array)
        => _binder.ResolveName(array) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: InitializerListExpressionSyntax list } }] }
            && list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>().Select(e => string.Concat(e.DescendantTokens().Select(t => t.Text))).ToArray() is { Length: > 1 } texts
            && texts.Distinct().Count() == texts.Length;

    /// <summary>コンパイル時に決まる整数のベクトルの、成分ごとの値。特定できない場合は <see langword="null"/>。</summary>
    private double[]? ValuesOf(ExpressionSyntax expression, int depth)
    {
        if (depth > 16)
        {
            return null;
        }

        if (_constants.Evaluate(expression) is { } scalar)
        {
            return scalar.IsInteger ? [scalar.Value] : null;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return ValuesOf(parenthesized.Expression, depth + 1);

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" } unary:
                return ValuesOf(unary.Operand, depth + 1) is { } negated ? [.. negated.Select(v => -v)] : null;

            case InvocationExpressionSyntax { TargetName: { } name } constructor when compilation.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape) && shape.BaseName is "int":
                return Join(constructor.ArgumentExpressions);

            case InitializerListExpressionSyntax list:
                return Join(list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>());

            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" } binary
                when ValuesOf(binary.Left, depth + 1) is { Length: > 0 } left && ValuesOf(binary.Right, depth + 1) is { Length: > 0 } right:
                int length = left.Length == 1 ? right.Length : right.Length == 1 ? left.Length : Math.Min(left.Length, right.Length);
                return [.. Enumerable.Range(0, length).Select(i => (left[left.Length == 1 ? 0 : i], right[right.Length == 1 ? 0 : i]) switch
                {
                    var (a, b) => binary.OperatorToken.Text switch { "+" => a + b, "-" => a - b, "*" => a * b, _ => b == 0 ? 0 : Math.Truncate(a / b) },
                })];

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } swizzle when ValuesOf(swizzle.Target, depth + 1) is { } vector:
                int[] components = [.. swizzle.Name.Select(c => Math.Max("xyzw".IndexOf(c), "rgba".IndexOf(c)))];
                return components.All(c => c >= 0 && c < vector.Length) ? [.. components.Select(c => vector[c])] : null;

            case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax array } element
                when _constants.Evaluate(element.Index) is { IsInteger: true, Value: >= 0 } index && ConstantVariable(array) is { IsArray: true, Initializer: InitializerListExpressionSyntax rows }:
                ExpressionSyntax[] elements = [.. rows.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()];
                return TypeOf(element) is { IsArray: false } row && compilation.TypeSystem.TryDescribeNumeric(row.Name, out ShaderNumericShape each)
                       && index.Value < elements.Length && ValuesOf(elements[(int)index.Value], depth + 1) is { } values && values.Length == each.Rows * each.Columns
                    ? values : null;

            case IdentifierExpressionSyntax identifier when ConstantVariable(identifier) is { IsArray: false, Initializer: { } initializer }
                                                            && TypeOf(identifier) is { } type && compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape declared) && declared.BaseName is "int":
                return ValuesOf(initializer, depth + 1) is not { } initial ? null
                    : initial.Length == 1 ? [.. Enumerable.Repeat(initial[0], declared.Rows * declared.Columns)]
                    : initial;

            default:
                return null;
        }

        double[]? Join(IEnumerable<ExpressionSyntax> parts)
        {
            double[]?[] joined = [.. parts.Select(p => ValuesOf(p, depth + 1))];
            return joined.Contains(null) ? null : [.. joined.SelectMany(p => p!)];
        }
    }

    /// <summary>値を書き換えない、初期値を持つ変数。</summary>
    private VariableDeclaratorSyntax? ConstantVariable(IdentifierExpressionSyntax identifier)
        => _binder.ResolveName(identifier) is { Kind: var kind, Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: not null, Parent: VariableDeclarationSyntax declaration } variable }] }
           && (kind == DeclaredNameKind.Local || (kind == DeclaredNameKind.Global && declaration.HasModifier("static")))
           && (declaration.HasModifier("const") || !_constants.IsWritten(variable, kind == DeclaredNameKind.Global ? program.Tree.Root : HlslConstantEvaluator.FunctionOf(variable)))
            ? variable
            : null;

    /// <summary>オフセットの成分のどれかが、どの構成でも -8 以上 7 以下でない値か。</summary>
    private bool IsOutOfRange(ExpressionSyntax expression, Frame frame, bool negative = false) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsOutOfRange(parenthesized.Expression, frame, negative),
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" } unary => IsOutOfRange(unary.Operand, frame, !negative),
        InvocationExpressionSyntax { TargetName: { } name } constructor when !negative && compilation.TypeSystem.TryDescribeNumeric(name, out _)
            => constructor.ArgumentExpressions.Any(a => IsOutOfRange(a, frame)),
        IdentifierExpressionSyntax identifier when !negative
            => _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ } candidate] }
                && !WrittenIn(frame.Function).Contains(identifier.Name)
                && (frame.OutOfRange.Contains(candidate.Declarator)
                    || (candidate.Declarator is VariableDeclaratorSyntax { Initializer: { } initializer and not InitializerListExpressionSyntax } && IsOutOfRange(initializer, frame))),
        LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } literal
            => _binder.GetLiteralValues(literal.Token, literal) is { IsDefaultOrEmpty: false } values && values.All(v => unchecked((int)(negative ? -v.Value : v.Value)) is < -8 or > 7),
        _ => false,
    };

    private HlslValueType? TypeOf(ExpressionSyntax expression)
        => Unwrap(expression) is ConditionalExpressionSyntax conditional ? TypeOf(conditional.WhenTrue) : _types.TypeOf(expression);

    private string? TypeName(ExpressionSyntax expression) => TypeOf(expression)?.Name;

    /// <summary>配列でないリソースの値か。</summary>
    private bool IsResource(ExpressionSyntax expression)
        => TypeOf(expression) is { IsArray: false } type && IsResourceType(type.Name);

    private bool HoldsResource(ExpressionSyntax expression) => IsResourceHolder(TypeName(expression));

    /// <summary>リソースの型か。Slang では、局所変数に格納できないほかの型も含む。</summary>
    private bool IsResourceType(string type)
        => ResourceElementTypeAnalyzer.IsResource(type)
           || (compilation.IsSlang && (type is "RaytracingAccelerationStructure" || type.StartsWith("SubpassInput", StringComparison.Ordinal)));

    /// <summary>リソースか、リソースをフィールドに持つ構造体か。</summary>
    private bool IsResourceHolder(string? type)
    {
        if (type is null)
        {
            return false;
        }

        if (_holdsResource.TryGetValue(type, out bool holds))
        {
            return holds;
        }

        _holdsResource[type] = false;
        holds = IsResourceType(type)
            || program.Structs.Any(s => s.Name == type && s.Fields.Any(f => IsResourceHolder(f.Type.Name)));
        _holdsResource[type] = holds;
        return holds;
    }

    /// <summary>条件が定数の場合の値。</summary>
    private bool? Constant(ExpressionSyntax condition) => _constants.Evaluate(condition) is { } value ? value.Value != 0 : null;

    /// <summary><c>for</c> で宣言した、ただ 1 つの変数。</summary>
    private static VariableDeclaratorSyntax? CounterOf(ForStatementSyntax? loop)
        => loop?.Initializer is VariableDeclarationSyntax declaration && declaration.Variables.ToArray() is [{ } only] ? only : null;

    /// <summary>最初の繰り返しを必ず実行する <c>for</c> か (<c>for (i = 0; i &lt; 4; …)</c>)。</summary>
    private bool RunsAtLeastOnce(ForStatementSyntax loop) => CountOf(loop) > 0;

    /// <summary><c>for (i = 0; i &lt; 4; i++)</c> の形のループの、始まりと終わりの値の差。</summary>
    private long? CountOf(ForStatementSyntax loop)
        => CounterOf(loop) is { Initializer: LiteralExpressionSyntax start } variable
            && loop.Condition is BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=", Left: IdentifierExpressionSyntax counter, Right: LiteralExpressionSyntax end }
            && counter.Name == variable.Name
            && _binder.GetLiteralValues(start.Token, loop) is [{ } first]
            && _binder.GetLiteralValues(end.Token, loop) is [{ } last]
                ? last.Value - first.Value
                : null;

    /// <summary>式の値が、コンパイル時に決まらないことを確認する。</summary>
    /// <param name="expression">式。</param>
    /// <param name="frame">式を含む関数の呼び出し。</param>
    /// <param name="loop">式がループの条件の場合は、そのループ。中で書き換える変数との比較を、実行時の回数とみなすために使用する。</param>
    /// <returns>依存する変数の宣言。確認できない場合は <see langword="null"/>。</returns>
    private ImmutableHashSet<ShaderSyntaxNode>? Runtime(ExpressionSyntax expression, Frame frame, ShaderSyntaxNode? loop = null)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Runtime(parenthesized.Expression, frame, loop);

            case CastExpressionSyntax { Type.ArrayRanks.IsEmpty: true } cast:
                return Runtime(cast.Operand, frame);

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "!" or "-" or "+" or "~" } unary:
                return Runtime(unary.Operand, frame);

            case IdentifierExpressionSyntax identifier:
                return RuntimeVariable(identifier, frame);

            case MemberAccessExpressionSyntax member:
                return Runtime(member.Target, frame);

            case ElementAccessExpressionSyntax element:
                return IsResource(element.Target)
                    ? null
                    : Runtime(element.Target, frame);

            case BinaryExpressionSyntax binary:
                return RuntimeBinary(binary, frame, loop);

            default:
                return null;
        }
    }

    private ImmutableHashSet<ShaderSyntaxNode>? RuntimeVariable(IdentifierExpressionSyntax identifier, Frame frame)
    {
        if (_binder.ResolveName(identifier) is not { Candidates: [{ } candidate] } resolved || IsResourceHolder(candidate.Type.TypeName))
        {
            return null;
        }

        if (resolved.Kind == DeclaredNameKind.Global)
        {
            // static でないグローバル変数は、const と初期値を書いても定数バッファーの変数である。
            return candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax global }
                && !global.HasModifier("static")
                    ? [candidate.Declarator]
                    : null;
        }

        if (resolved.Kind != DeclaredNameKind.Local || ChangedIn(frame.Function).Contains(identifier.Name))
        {
            return null;
        }

        return candidate.Declarator switch
        {
            ParameterSyntax parameter => frame.Parameters.GetValueOrDefault(parameter),
            VariableDeclaratorSyntax { Initializer: { } initializer and not InitializerListExpressionSyntax } => Runtime(initializer, frame),
            _ => null,
        };
    }

    /// <summary>定数の増減のほかに、値を書き換える変数の名前。定数を増減しても、値は実行時に決まるままになる。</summary>
    private HashSet<string> ChangedIn(FunctionDeclarationSyntax function)
    {
        if (!_changed.TryGetValue(function, out HashSet<string>? names))
        {
            HashSet<ShaderSyntaxNode> steps = new(ReferenceEqualityComparer.Instance);

            foreach (ShaderSyntaxNode node in function.Body!.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                if (node is PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--", Operand: IdentifierExpressionSyntax }
                    or PostfixUnaryExpressionSyntax { Operand: IdentifierExpressionSyntax }
                    or AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=", Left: IdentifierExpressionSyntax, Right: LiteralExpressionSyntax })
                {
                    steps.Add(node);
                }
            }

            _changed[function] = names = [.. AssignedNames(function.Body!, steps)];
        }

        return names;
    }

    private HashSet<string> WrittenIn(FunctionDeclarationSyntax function)
    {
        if (!_written.TryGetValue(function, out HashSet<string>? names))
        {
            _written[function] = names = [.. AssignedNames(function.Body!)];
        }

        return names;
    }

    private ImmutableHashSet<ShaderSyntaxNode>? RuntimeBinary(BinaryExpressionSyntax binary, Frame frame, ShaderSyntaxNode? loop)
    {
        string symbol = binary.OperatorToken.Text;
        ImmutableHashSet<ShaderSyntaxNode>? left = Runtime(binary.Left, frame);
        ImmutableHashSet<ShaderSyntaxNode>? right = Runtime(binary.Right, frame);

        if (left is not null && right is not null)
        {
            // 同じ変数に依存する値どうしは、打ち消し合う場合がある。
            return left.Overlaps(right) ? null : left.Union(right);
        }

        if ((left ?? right) is not { } dependencies)
        {
            return null;
        }

        ExpressionSyntax dynamic = left is not null ? binary.Left : binary.Right;
        ExpressionSyntax other = Unwrap(left is not null ? binary.Right : binary.Left);

        // for (i = 0; i < count; i++) の回数は、count で決まる。
        if (loop is ForStatementSyntax { Incrementors: [_, ..] } counted
            && CounterOf(counted) is { Initializer: LiteralExpressionSyntax } counter
            && symbol is "<" or "<=" or "!="
            && right is not null
            && other is IdentifierExpressionSyntax compared
            && compared.Name == counter.Name)
        {
            return dependencies;
        }

        if (symbol is "&&" or "||")
        {
            return Constant(other) == (symbol == "&&") ? dependencies : null;
        }

        // 展開されないループの変数との比較は、繰り返しごとに結果が異なる。
        if (symbol is "==" or "!=" or "<" or ">" or "<=" or ">="
            && other is IdentifierExpressionSyntax kept
            && _binder.ResolveName(kept) is { Candidates: [{ } keptVariable] }
            && frame.KeptCounters.Contains(keptVariable.Declarator))
        {
            return dependencies;
        }

        if (symbol is "==" or "!=" or "<" or ">" or "<=" or ">="
            && CountedVariable(other, frame) is { } repeated
            && (symbol is "==" or "!=" || frame.Counters.ContainsKey(repeated)))
        {
            return dependencies;
        }

        if (other is not LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } literal)
        {
            return null;
        }

        switch (symbol)
        {
            case "+" or "-":
                return dependencies;

            case "*" or "/" or "&" or "|":
                return IsNonZero(literal) ? dependencies : null;

            case "%":
                return left is not null && IsNonZero(literal) && literal.Token.Text.TrimEnd('u', 'U') != "1" ? dependencies : null;

            case "==" or "!=" or "<" or ">" or "<=" or ">=":
                bool zero = !IsNonZero(literal);

                // 範囲の限られた値との比較は、結果が決まる場合がある。
                if (_binder.GetLiteralValues(literal.Token, binary) is [{ Value: < 0 or >= ushort.MaxValue }])
                {
                    return null;
                }

                if (zero && symbol is not ("==" or "!=") && Unwrap(dynamic) is BinaryExpressionSyntax or CastExpressionSyntax)
                {
                    return null;
                }

                if (Unwrap(dynamic) is BinaryExpressionSyntax { OperatorToken.Text: "&" or "|" or "/" or "*" or "%" } && !(zero && symbol is "==" or "!="))
                {
                    return null;
                }

                if (_types.TypeOf(dynamic) is not { IsArray: false } type || !compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) || shape.BaseName == "bool")
                {
                    return null;
                }

                // 符号なし整数の < 0 と >= 0 は、結果が決まっている。
                bool compares = left is not null ? symbol is "<" or ">=" : symbol is ">" or "<=";
                return zero && compares && shape.BaseName.Contains("uint", StringComparison.Ordinal) ? null : dependencies;

            default:
                return null;
        }
    }

    private static bool IsNonZero(LiteralExpressionSyntax literal) => literal.Token.Text.Any(c => c is >= '1' and <= '9');
}
