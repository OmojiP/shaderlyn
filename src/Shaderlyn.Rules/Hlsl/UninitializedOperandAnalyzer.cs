using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>値を代入していない変数を演算に使用し、その結果をエントリポイントが出力する場合に報告する (HL0607)。</summary>
/// <remarks>
/// DXC は、不定の値の多くを最適化で定数にするため、浮動小数の加算・減算・乗算、テクスチャの座標、配列の添字、UAV への書き込みに使用した場合だけ誤りにする。
/// FXC は、結果を使用しない演算と、演算をせずにコピーするだけの値を誤りにしない。一部の経路で代入している変数も、多くの場合は誤りにしない。
/// そのため、どの経路でも代入しておらず、結果を出力することが明らかな演算だけを報告する。
/// 関数の中の変数は、エントリポイントから到達する呼び出しをたどって、結果を出力するかを判定する。
/// </remarks>
internal sealed class UninitializedOperandAnalyzer : HlslNodeAnalyzer
{
    private static readonly ConditionalWeakTable<Scope, CallGraph> Graphs = [];

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.UninitializedOperand;

    /// <inheritdoc/>
    protected override bool IsDxilOnly => true;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not FunctionDeclarationSyntax { Body: { } body } function || Graphs.GetValue(scope, s => new CallGraph(s)).BodyOf(function) is not { } checkedBody)
        {
            return;
        }

        foreach (VariableDeclarationSyntax declaration in body.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>())
        {
            if (declaration.HasModifier("static") || declaration.HasModifier("const"))
            {
                continue;
            }

            foreach (VariableDeclaratorSyntax variable in declaration.Variables)
            {
                // float sum = sum + x; の初期値は、宣言した変数の値を使用する。
                if ((variable.Initializer is null || variable.Initializer.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == variable.Name))
                    && HlslComponent.Create(scope.Types.Declared(declaration.Type.Name, variable.AllArrayRanks), scope) is { } value
                    && checkedBody.FindOperand(variable.Name, (ShaderSyntaxNode?)variable.Initializer ?? body, value) is { } found)
                {
                    Report(variable.Name, found.Identifier, found.Missing, found.Rejecting);
                }
            }
        }

        // エントリポイントの出力は HL0606 が検査する。
        foreach (ParameterSyntax parameter in function.ParameterList.Where(p => p.ModifierTokens.Any(m => m.Text == "out") && !p.ModifierTokens.Any(m => m.Text is "in" or "inout")))
        {
            if (!checkedBody.IsEntry && HlslComponent.Create(scope.Types.Declared(parameter.Type.Name, parameter.AllArrayRanks), scope) is { } value
                && checkedBody.FindOperand(parameter.Name, body, value) is { } found)
            {
                Report(parameter.Name, found.Identifier, found.Missing, found.Rejecting);
            }
        }

        void Report(string name, IdentifierExpressionSyntax identifier, string missing, HlslCompilerSet rejecting)
            => scope.Report(identifier, identifier.Identifier, rejecting, $"{(missing.Length == 0 ? $"'{name}'" : $"'{name}' の '{missing}'")} に値を代入せずに、演算に使用しています");
    }

    /// <summary>配列かベクトルの範囲外の要素の不定の値を演算に使用し、その結果を出力するか。DXC が誤りにする演算だけを対象にする。</summary>
    /// <param name="access">範囲外の要素。</param>
    /// <param name="scope">調べる範囲。</param>
    /// <param name="alsoDefined">ループのほかの回で、範囲内の要素を使用するか。</param>
    internal static bool IsUndefinedOperand(ElementAccessExpressionSyntax access, Scope scope, bool alsoDefined = false)
        => HlslConstantEvaluator.FunctionOf(access) is { } function && Graphs.GetValue(scope, s => new CallGraph(s)).BodyOf(function)?.OperatesOn(access, alsoDefined) == true;

    /// <summary>関数の結果のうち、エントリポイントの出力に影響するもの。</summary>
    /// <param name="Returns">戻り値が影響するか。</param>
    /// <param name="ReturnsWhole">戻り値のすべての成分が不定の場合に、戻り値が影響するか。一部の成分だけを選ぶ場合を含む。</param>
    /// <param name="Outputs">影響する <c>out</c> と <c>inout</c> の仮引数の名前と、成分の番号。</param>
    private sealed record Liveness(bool Returns, bool ReturnsWhole, ImmutableHashSet<(string Name, int Leaf)> Outputs)
    {
        public static readonly Liveness None = new(false, false, []);
    }

    /// <summary>必要になったときに求める、関数の結果の影響。再帰する呼び出しの途中では、影響しないものとする。</summary>
    private sealed class DeferredLiveness(Func<Liveness> find)
    {
        private Liveness? _found;

        public Liveness Value
        {
            get
            {
                if (_found is null)
                {
                    _found = Liveness.None;
                    _found = find();
                }

                return _found;
            }
        }
    }

    /// <summary>エントリポイントから到達する関数の本体と、その呼び出し。</summary>
    private sealed class CallGraph(Scope scope)
    {
        private readonly IReadOnlySet<FunctionDeclarationSyntax>? _reachable = scope.Compilation.GetReachableFunctions(scope.Program);
        private readonly Dictionary<FunctionDeclarationSyntax, Body?> _bodies = [];
        private readonly ILookup<string, InvocationExpressionSyntax> _calls = scope.Program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Where(c => NameOf(c) is not null).ToLookup(c => NameOf(c)!, StringComparer.Ordinal);

        /// <summary>関数の本体。エントリポイントから到達しない関数と、解釈できない構文を含む関数では <see langword="null"/>。</summary>
        public Body? BodyOf(FunctionDeclarationSyntax function)
        {
            if (!_bodies.TryGetValue(function, out Body? found))
            {
                // 再帰するメソッドの途中では、到達しないものとする。
                _bodies.Add(function, null);
                bool isEntry = function.Parent is CompilationUnitSyntax && scope.Program.EntryPoints.Any(e => e.Name == function.Name);

                found = function.Body is { } body
                    && (isEntry || (!function.Ancestors().Any(a => a is TemplateDeclarationSyntax)
                        && (_reachable?.Contains(function) == true || (function.Parent is StructDeclarationSyntax && CallsTo(function).Any()))))
                    && !body.DescendantNodesAndSelf().Any(n => n is IncompleteStatementSyntax or IncompleteExpressionSyntax)
                        ? new Body(function, body, scope, this, isEntry ? null : new DeferredLiveness(() => LivenessOf(function)), isEntry ? [] : [.. CallsTo(function).Select(c => c.Call)], 0)
                        : null;
                _bodies[function] = found;
            }

            return found;
        }

        private Liveness LivenessOf(FunctionDeclarationSyntax function)
        {
            Liveness live = Liveness.None;

            foreach ((InvocationExpressionSyntax call, Body caller) in CallsTo(function))
            {
                Liveness at = caller.LiveAt(call, function);
                live = new Liveness(live.Returns || at.Returns, live.ReturnsWhole || at.ReturnsWhole, live.Outputs.Union(at.Outputs));
            }

            return live;
        }

        /// <summary>エントリポイントから到達する、関数の呼び出し。</summary>
        private IEnumerable<(InvocationExpressionSyntax Call, Body Caller)> CallsTo(FunctionDeclarationSyntax function)
        {
            foreach (InvocationExpressionSyntax call in _calls[function.Name])
            {
                if (HlslConstantEvaluator.FunctionOf(call) is { } caller && caller != function
                    && call.ArgumentExpressions.Count() == function.ParameterList.Count()
                    && BodyOf(caller) is { BranchesOnConstantArgument: false } outer
                    && !IndexRangeAnalyzer.IsDead(call, scope.Constants, HlslConstantForm.Propagated)
                    && UnwrittenOutputAnalyzer.Calls(call, function, scope))
                {
                    yield return (call, outer);
                }
            }
        }

        private static string? NameOf(InvocationExpressionSyntax call) => call.Target is MemberAccessExpressionSyntax member ? member.Name : call.TargetName;
    }

    /// <summary>関数の本体。</summary>
    /// <remarks>
    /// <c>live</c> は、関数の結果のうち出力に影響するもので、エントリポイントでは <see langword="null"/>。<c>calls</c> は、この関数の呼び出し。<c>level</c> は、仮引数の値をたどった関数の数。
    /// <c>receiver</c> は、メソッドの場合に、呼び出した構造体の値。
    /// </remarks>
    private sealed class Body(
        FunctionDeclarationSyntax function, BlockStatementSyntax body, Scope scope, CallGraph graph, DeferredLiveness? live, ImmutableArray<InvocationExpressionSyntax> calls, int level, HlslComponent? receiver = null)
    {
        private const int MaxDepth = 4;

        /// <summary>成分ごとに調べる仮引数の、成分の数の上限。</summary>
        private const int MaxLeaves = 32;

        private readonly Dictionary<ShaderSyntaxNode, int> _order = body.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Select((n, i) => (n, i)).ToDictionary(p => p.n, p => p.i);
        private readonly HlslWrite[] _writes = [.. HlslWrite.Enumerate(body, scope)];

        private bool? _branches;
        private (InvocationExpressionSyntax Call, FunctionDeclarationSyntax Callee)[]? _siblings;

        public bool IsEntry => live is null;

        /// <summary>呼び出しの結果のうち、出力に影響するもの。</summary>
        public Liveness LiveAt(InvocationExpressionSyntax call, FunctionDeclarationSyntax callee)
        {
            ImmutableHashSet<(string, int)> outputs = [];

            if (call.Parent is ExpressionStatementSyntax statement)
            {
                foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(call.ArgumentExpressions))
                {
                    if (parameter.ModifierTokens.Any(m => m.Text is "out" or "inout") && HlslWrite.RootOf(argument) is { } target && Declared(target.Name) is { } value
                        && value.Select(argument, scope) is ({ Length: <= MaxLeaves } leaves, true))
                    {
                        outputs = outputs.Union(Enumerable.Range(0, leaves.Length).Where(i => IsOutputLater(statement, target.Name, value, argument, 0, [leaves[i]])).Select(i => (parameter.Name, i)));
                    }
                }
            }

            return new Liveness(Climb(call).User is { } user && IsOutputBy(user, 0), Climb(call, isWhole: true) is ({ } selected, _, _, _) whole && IsOutputBy(selected, 0, whole.IsWhole), outputs);
        }

        /// <summary>値を代入していない成分を使用する、最初の演算を返す。</summary>
        /// <param name="name">変数か仮引数の名前。</param>
        /// <param name="within">使用を探す範囲。</param>
        /// <param name="value">変数の成分。</param>
        /// <param name="provided">呼び出し側が値を代入している成分の番号。</param>
        public (IdentifierExpressionSyntax Identifier, string Missing, HlslCompilerSet Rejecting)? FindOperand(string name, ShaderSyntaxNode within, HlslComponent value, HashSet<int>? provided = null)
        {
            HlslCompilerSet compilers = HlslCompilerSets.Of(scope.Program.Tree.Hlsl());

            if (!IsUnique(name) || BranchesOnConstantArgument)
            {
                return null;
            }

            foreach (IdentifierExpressionSyntax identifier in within.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == name))
            {
                ExpressionSyntax access = AccessOf(identifier);

                if (access is MemberAccessExpressionSyntax { Target: var target } && access.Parent is InvocationExpressionSyntax method && method.Target == access)
                {
                    if (FindInMethod(method, target, identifier, name, value, provided) is { } inMethod)
                    {
                        return inMethod with { Rejecting = inMethod.Rejecting & compilers };
                    }

                    continue;
                }

                (ImmutableArray<HlslComponent> read, bool isExact) = value.Select(access, scope);

                if (MayBeWrittenBySibling(identifier) || !isExact || IndexRangeAnalyzer.IsDead(identifier, scope.Constants, HlslConstantForm.Propagated))
                {
                    continue;
                }

                HashSet<HlslComponent> written = WrittenBefore(identifier, name, value);

                if (provided is not null)
                {
                    written.UnionWith(value.Leaves.Where((_, i) => provided.Contains(i)));
                }

                if (read.All(written.Contains))
                {
                    continue;
                }

                HlslCompilerSet rejecting = OutputOf(access, name, value, [.. read.Where(c => !written.Contains(c))]) & compilers;

                if (rejecting.HasFlag(HlslCompilerSet.Dxc) && IsAssignedConstantLater(identifier))
                {
                    rejecting &= HlslCompilerSet.Fxc;
                }

                if (rejecting.HasFlag(HlslCompilerSet.Dxc) && IsGuarded(identifier, body, [name, .. CopiesOf(name)]))
                {
                    rejecting &= HlslCompilerSet.Fxc;
                }

                if (rejecting.HasFlag(HlslCompilerSet.Fxc) && IsRepeatedByFxc(identifier))
                {
                    rejecting &= HlslCompilerSet.Dxc;
                }

                if (rejecting.HasFlag(HlslCompilerSet.Fxc) && IsAssignedInBranchLater(identifier))
                {
                    rejecting &= HlslCompilerSet.Dxc;
                }

                if (rejecting != HlslCompilerSet.None)
                {
                    HashSet<HlslComponent> others = [.. value.Leaves.Where(c => written.Contains(c) || !read.Contains(c))];
                    return (identifier, value.FindUnwritten(others) ?? string.Empty, rejecting);
                }
            }

            return null;
        }

        /// <summary>構造体の変数のメソッドが、値を代入していないフィールドを演算に使用し、結果を出力するか。</summary>
        private (IdentifierExpressionSyntax Identifier, string Missing, HlslCompilerSet Rejecting)? FindInMethod(
            InvocationExpressionSyntax call, ExpressionSyntax target, IdentifierExpressionSyntax identifier, string name, HlslComponent value, HashSet<int>? provided)
        {
            if (level >= MaxDepth || value.Single(target, scope) is not { } owner || IndexRangeAnalyzer.IsDead(call, scope.Constants, HlslConstantForm.Propagated)
                || scope.Compilation.ResolveCallee(call, scope.Program) is not { Parent: StructDeclarationSyntax } callee || callee == function || graph.BodyOf(callee) is not { IsEntry: false })
            {
                return null;
            }

            HashSet<HlslComponent> written = WrittenBefore(identifier, name, value, except: call);

            if (provided is not null)
            {
                written.UnionWith(value.Leaves.Where((_, i) => provided.Contains(i)));
            }

            HlslCompilerSet rejecting = OperatesInMethod(call, callee, owner, written);

            // フィールドの値を返すだけのメソッドの結果を演算に使用する。
            if (rejecting == HlslCompilerSet.None && callee.Body is { Statements: [ReturnStatementSyntax { Expression: { } returned }] }
                && HlslWrite.RootOf(returned) is { } field && callee.ParameterList.All(p => p.Name != field.Name) && returned == AccessOf(field)
                && owner.Field(field.Name)?.Select(returned, scope) is ({ } leaves, true) && leaves.Where(l => !written.Contains(l)).ToHashSet() is { Count: > 0 } missing)
            {
                rejecting = OutputOf(call, name, value, missing);
            }

            return rejecting == HlslCompilerSet.None
                ? null
                : (identifier, value.FindUnwritten(value.Leaves.Where(c => written.Contains(c) || !owner.Leaves.Contains(c)).ToHashSet()) ?? string.Empty, rejecting);
        }

        /// <summary>メソッドと、その中で呼び出す同じ構造体のメソッドが、値を代入していないフィールドを演算に使用する場合に、誤りにするコンパイラ。</summary>
        /// <param name="call">メソッドの呼び出し。</param>
        /// <param name="callee">メソッド。</param>
        /// <param name="owner">呼び出した構造体の値。</param>
        /// <param name="written">値を代入している成分。</param>
        private HlslCompilerSet OperatesInMethod(InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, HlslComponent owner, HashSet<HlslComponent> written)
            => level < MaxDepth && callee.Body is { } inner
                ? new Body(callee, inner, scope, graph, new DeferredLiveness(() => LiveAt(call, callee)), [call], level + 1, owner).FindInFields(written)
                : HlslCompilerSet.None;

        /// <summary>メソッドの本体で、値を代入していないフィールドを演算に使用する場合に、誤りにするコンパイラ。</summary>
        private HlslCompilerSet FindInFields(HashSet<HlslComponent> written)
        {
            // this を通した書き込みは、フィールドの名前の書き込みと対応付けない。
            if (receiver is null || _writes.Any(w => HlslWrite.RootOf(w.Target)?.Name == "this"))
            {
                return HlslCompilerSet.None;
            }

            foreach ((string name, HlslComponent field) in receiver.Children.Select(c => (c.Name.TrimStart('.'), c.Value)).Append(("this", receiver)))
            {
                if (IsUnique(name) && FindOperand(name, body, field, [.. field.Leaves.Select((c, i) => (c, i)).Where(p => written.Contains(p.c)).Select(p => p.i)]) is { } found)
                {
                    return found.Rejecting;
                }
            }

            foreach ((InvocationExpressionSyntax sibling, FunctionDeclarationSyntax callee) in Siblings)
            {
                var target = (IdentifierExpressionSyntax)sibling.Target;

                if (callee == function || MayBeWrittenBySibling(target) || IndexRangeAnalyzer.IsDead(sibling, scope.Constants, HlslConstantForm.Propagated))
                {
                    continue;
                }

                HashSet<HlslComponent> before = [.. written, .. receiver.Children.SelectMany(c => WrittenBefore(target, c.Name.TrimStart('.'), c.Value))];

                if (OperatesInMethod(sibling, callee, receiver, before) is var rejecting && rejecting != HlslCompilerSet.None)
                {
                    return rejecting;
                }
            }

            return HlslCompilerSet.None;
        }

        /// <summary>メソッドの本体の、同じ構造体のメソッドの呼び出し。</summary>
        private (InvocationExpressionSyntax Call, FunctionDeclarationSyntax Callee)[] Siblings
            => _siblings ??= receiver is null ? [] :
            [
                .. body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => c.Target is IdentifierExpressionSyntax)
                    .Select(c => (c, scope.Compilation.ResolveCallee(c, scope.Program))).Where(p => p.Item2 is { Parent: StructDeclarationSyntax }).Select(p => (p.c, p.Item2!)),
            ];

        /// <summary>メソッドの中で、前に呼び出した同じ構造体のメソッドが、フィールドに値を代入する可能性があるか。</summary>
        private bool MayBeWrittenBySibling(IdentifierExpressionSyntax identifier)
            => receiver is not null && Siblings.Any(s => s.Call.Target != identifier && _order[s.Call] < _order[identifier] && !identifier.Ancestors().Contains(s.Call) && MayWriteFields(s.Callee, 0));

        private bool MayWriteFields(FunctionDeclarationSyntax method, int depth)
            => method.Body is not { } inner || depth > MaxDepth
               || HlslWrite.Enumerate(inner, scope).Any(w => HlslWrite.RootOf(w.Target) is not { } root || root.Name == "this"
                    || (receiver!.Children.Any(c => c.Name == "." + root.Name) && method.ParameterList.All(p => p.Name != root.Name)))
               || inner.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(c => c.Target is IdentifierExpressionSyntax
                    && scope.Compilation.ResolveCallee(c, scope.Program) is { Parent: StructDeclarationSyntax } called && MayWriteFields(called, depth + 1));

        /// <summary>同じ変数に書き込むループの中か。FXC は、<c>[unroll]</c> を付けていないループの前の繰り返しで代入した値とみなす。</summary>
        private bool IsRepeatedByFxc(IdentifierExpressionSyntax identifier)
            => identifier.Ancestors().TakeWhile(a => a != body).Any(a => a is WhileStatementSyntax or DoWhileStatementSyntax || (a is ForStatementSyntax loop && !HasAttribute(loop, "unroll")))
               && _writes.Any(w => HlslWrite.RootOf(w.Target)?.Name == identifier.Name && w.Node.Ancestors().Any(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax && identifier.Ancestors().Contains(a)));

        /// <summary>定数を渡した仮引数の値で分岐するか。コンパイラは、呼び出しを展開して、実行しない分岐を取り除く。</summary>
        public bool BranchesOnConstantArgument => _branches ??= FindConstantBranch();

        private bool FindConstantBranch()
        {
            string[] constant = [.. function.ParameterList.Where((_, i) => calls.Any(c => scope.Constants.Evaluate(c.ArgumentExpressions.ElementAt(i)) is not null)).Select(p => p.Name)];

            return constant.Length > 0 && constant.Concat(constant.SelectMany(CopiesOf)).ToArray() is var names && body.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Any(n => n switch
            {
                IfStatementSyntax branch => names.Any(p => Mentions(branch.Condition, p)),
                ConditionalExpressionSyntax conditional => names.Any(p => Mentions(conditional.Condition, p)),
                BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" } logical => names.Any(p => Mentions(logical, p)),
                ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax => names.Any(p => Mentions(n, p)),
                _ => false,
            });
        }

        /// <summary>変数を読み取るより前に書き込む可能性のある成分。ループの中では、ループの全体の書き込みを含める。</summary>
        private HashSet<HlslComponent> WrittenBefore(IdentifierExpressionSyntax identifier, string name, HlslComponent value, InvocationExpressionSyntax? except = null)
        {
            ShaderSyntaxNode[] ancestors = [.. identifier.Ancestors().OfType<ShaderSyntaxNode>().TakeWhile(a => a != body)];
            ShaderSyntaxNode[] loops = [.. ancestors.Where(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax)];
            HashSet<HlslComponent> written = [];

            foreach (HlslWrite write in _writes.Where(w => w.Node != except && HlslWrite.RootOf(w.Target)?.Name == name))
            {
                bool isEarlier = _order[write.Node] < _order[identifier] && !ancestors.Contains(write.Node);

                // 回数の決まったループの中で加算するだけの変数は、最初の繰り返しで値を代入していない。
                if (!isEarlier && loops is [ForStatementSyntax counted] && ancestors.Contains(write.Node)
                    && write.Node is AssignmentExpressionSyntax accumulated
                    && !IsKept(counted)
                    && IndexRangeAnalyzer.ValuesOf(counted, scope.Constants) is { Count: > 0 }
                    && (HasAttribute(counted, "unroll") || IsUniform(accumulated, counted)))
                {
                    continue;
                }

                if (isEarlier || write.Node.Ancestors().Any(loops.Contains))
                {
                    written.UnionWith(value.Select(write.Target, scope).Leaves);
                }
            }

            return written;
        }

        private static bool IsKept(ForStatementSyntax loop) => HasAttribute(loop, "loop") || HasAttribute(loop, "fastopt");

        /// <summary>必ず実行され、どの繰り返しでも同じ値を加算するか。</summary>
        private static bool IsUniform(AssignmentExpressionSyntax assignment, ForStatementSyntax loop)
            => (assignment.Parent?.Parent == loop || (assignment.Parent?.Parent is BlockStatementSyntax block && block.Parent == loop))
               && loop.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().All(v => !Mentions(assignment.Right, v.Name));

        /// <summary>DXC が、ループを展開して、最初の繰り返しの値を誤りにするか。</summary>
        /// <remarks>DXC は、[unroll] を付けていないループも、繰り返しが少なく本体が小さい場合は展開する。</remarks>
        private bool IsUnrolledByDxc(AssignmentExpressionSyntax assignment, ForStatementSyntax loop)
        {
            const int SmallCount = 8;

            return IndexRangeAnalyzer.ValuesOf(loop, scope.Constants) is { Count: > 0 and var count }
                   && !IsKept(loop)
                   && (count > 1 || IsUniform(assignment, loop))
                   && (HasAttribute(loop, "unroll")
                       || (count <= SmallCount && IsUniform(assignment, loop)
                           && loop.Body is ExpressionStatementSyntax or BlockStatementSyntax { Statements.Length: 1 }
                           && !assignment.Right.DescendantNodesAndSelf().Any(n => n is InvocationExpressionSyntax)));
        }

        private static bool Mentions(ShaderSyntaxNode node, string name) => node.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == name);

        /// <summary>後で定数を代入する可能性があるか。DXC は、1 回だけ代入する変数に定数を代入すると、前の使用も同じ値とみなす。</summary>
        private bool IsAssignedConstantLater(IdentifierExpressionSyntax identifier)
            => _writes.Any(w => HlslWrite.RootOf(w.Target)?.Name == identifier.Name && _order[w.Node] > _order[identifier] && !identifier.Ancestors().Contains(w.Node)
                && !(w.Node is AssignmentExpressionSyntax { Right: { } right } && scope.Constants.Evaluate(right) is null && !right.DescendantNodesAndSelf().Any(n => n is LiteralExpressionSyntax or InvocationExpressionSyntax)));

        /// <summary>後の <c>if</c> の中で値を代入するか。FXC は、このような変数を誤りにしない場合がある。</summary>
        private bool IsAssignedInBranchLater(IdentifierExpressionSyntax identifier)
            => _writes.Any(w => HlslWrite.RootOf(w.Target)?.Name == identifier.Name && _order[w.Node] > _order[identifier]
                && w.Node.Ancestors().TakeWhile(a => a != body).OfType<IfStatementSyntax>().Any(b => !identifier.Ancestors().Contains(b)));

        private static bool HasAttribute(ForStatementSyntax loop, string name) => HlslLoop.Create(loop) is { } created && created.Attributes.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        /// <summary>値を演算に使用し、その結果を出力する場合に、誤りにするコンパイラ。</summary>
        /// <param name="access">変数の値。</param>
        /// <param name="name">変数の名前。</param>
        /// <param name="value">変数の成分。</param>
        /// <param name="missing">値を代入していない成分。</param>
        private HlslCompilerSet OutputOf(ExpressionSyntax access, string name, HlslComponent value, HashSet<HlslComponent> missing)
        {
            if (access.Parent is InvocationExpressionSyntax passed && passed.Target != access
                && OperatesInCallee(passed, access, [.. value.Select(access, scope).Leaves.Select((c, i) => (c, i)).Where(p => !missing.Contains(p.c)).Select(p => p.i)]) is var inCallee && inCallee != HlslCompilerSet.None)
            {
                return inCallee;
            }

            // color.rgb += x は、color の値を使用する演算。
            if (access.Parent is AssignmentExpressionSyntax { OperatorToken.Text: not "=" } compound && compound.Left == access)
            {
                if (compound.Right.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == name))
                {
                    return HlslCompilerSet.None;
                }

                string symbol = compound.OperatorToken.Text.TrimEnd('=');

                if (symbol == "*" && scope.Constants.Evaluate(compound.Right) is { Value: 0 })
                {
                    return HlslCompilerSet.None;
                }

                bool folds = !IsDxcOperation(symbol, access, compound.Right)
                    || compound.Ancestors().OfType<ForStatementSyntax>().Any(l => !IsUnrolledByDxc(compound, l));

                return compound.Parent is ExpressionStatementSyntax statement && IsOutputLater(statement, name, value, access, 0, missing)
                    ? HlslCompilerSet.Fxc | (folds && !(access is IdentifierExpressionSyntax && KeepsUndefined(symbol, access, compound.Right) && StoresUndefined(statement, name, [name])) ? HlslCompilerSet.None : HlslCompilerSet.Dxc)
                    : HlslCompilerSet.None;
            }

            if (access.Parent is PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax)
            {
                return access.Parent.Parent is ExpressionStatementSyntax statement && IsOutputLater(statement, name, value, access, 0, missing)
                    ? HlslCompilerSet.Fxc | (access is IdentifierExpressionSyntax && IsInteger(access) && StoresUndefined(statement, name, [name]) ? HlslCompilerSet.Dxc : HlslCompilerSet.None)
                    : HlslCompilerSet.None;
            }

            (ShaderSyntaxNode? user, HlslCompilerSet operated, bool isUndefined, bool isWhole) = Climb(access, isWhole: missing.IsSupersetOf(value.Select(access, scope).Leaves));

            if (user is null)
            {
                return HlslCompilerSet.None;
            }

            // a = a + x は、DXC が展開するループの最初の繰り返しで誤りになる。
            if (user is AssignmentExpressionSyntax { OperatorToken.Text: "=" } accumulated && HlslWrite.RootOf(accumulated.Left)?.Name == name
                && accumulated.Ancestors().OfType<ForStatementSyntax>().Any(l => !IsUnrolledByDxc(accumulated, l)))
            {
                operated &= HlslCompilerSet.Fxc;
                isUndefined = false;
            }

            // 不定の値は、演算をしなくても UAV に書き込めない。
            if (user is AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax } stored && IsWriteToResource(stored))
            {
                return HlslCompilerSet.Fxc | operated | (isUndefined && WritesUndefined(stored, access) ? HlslCompilerSet.Dxc : HlslCompilerSet.None);
            }

            // FXC は、値で決まる経路から値を返すと、演算をしなくても誤りにする。
            if (user is IfStatementSyntax branch && branch.ThenStatement is ReturnStatementSyntax { Expression: not null } or BlockStatementSyntax { Statements: [ReturnStatementSyntax { Expression: not null }] }
                && (live is null || live.Value.Returns))
            {
                return HlslCompilerSet.Fxc;
            }

            if (user is IfStatementSyntax or SwitchStatementSyntax or ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax && SelectsOutput((StatementSyntax)user))
            {
                return HlslCompilerSet.Fxc;
            }

            if (isUndefined && StoresUndefined(user, access, [name]))
            {
                return HlslCompilerSet.Both;
            }

            // FXC は、sum += x を演算とみなす。
            if (user is AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=" or "*=" or "/=", Left: IdentifierExpressionSyntax sum, Parent: ExpressionStatementSyntax } combined
                && (combined.OperatorToken.Text is "+=" or "-=" || !IsInteger(sum)))
            {
                operated = HlslCompilerSet.Fxc | (operated & HlslCompilerSet.Dxc);
            }

            if (operated == HlslCompilerSet.None && user is VariableDeclaratorSyntax { IsArray: false } or AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax, Parent: ExpressionStatementSyntax })
            {
                return OutputOfCopy(user, access, 0);
            }

            // t = t + x は、成分ごとの演算の結果を同じ変数に入れる。
            if (operated != HlslCompilerSet.None && access is IdentifierExpressionSyntax
                && user is AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax self, Parent: ExpressionStatementSyntax renewed } && self.Name == name
                && access.Ancestors().TakeWhile(a => a != user).All(a => a is BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" } or ParenthesizedExpressionSyntax))
            {
                return IsOutputLater(renewed, name, value, self, 0, missing) ? operated : HlslCompilerSet.None;
            }

            return operated != HlslCompilerSet.None && IsOutputBy(user, 0, isWhole) ? operated : HlslCompilerSet.None;
        }

        /// <summary>DXC が誤りにする演算に値を使用し、その結果を出力するか。</summary>
        public bool OperatesOn(ExpressionSyntax access, bool alsoDefined)
            => !BranchesOnConstantArgument && Climb(access, isElement: true, isWhole: true, alsoDefined: alsoDefined) is ({ } user, var operated, var isUndefined, var isWhole)
               && (operated.HasFlag(HlslCompilerSet.Dxc) ? IsOutputBy(user, 0, isWhole)
                   : isUndefined && user is VariableDeclaratorSyntax { IsArray: false } or AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax, Parent: ExpressionStatementSyntax }
                       && OutputOfCopy(user, access, 0, alsoDefined).HasFlag(HlslCompilerSet.Dxc));

        /// <summary>条件で実行を選ぶ文の中で、出力の値を変えるか。</summary>
        private bool SelectsOutput(StatementSyntax selection)
            => selection.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => a.Parent is ExpressionStatementSyntax statement
                && (IsWriteToResource(a)
                    || (HlslWrite.RootOf(a.Left) is { } target && !selection.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Name == target.Name)
                        && !(scope.Constants.Evaluate(a.Right) is { } assigned && InitialOf(target.Name) is { } initial && assigned.Value == initial)
                        && IsOutputLater(statement, target.Name, null, a.Left, 0))));

        /// <summary>局所変数の、定数の初期値。</summary>
        private double? InitialOf(string name)
            => body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Name == name)?.Initializer is { } initializer ? scope.Constants.Evaluate(initializer)?.Value : null;

        /// <summary>呼び出す関数が、渡した値を代入する前に演算に使用し、結果を出力する場合に、誤りにするコンパイラ。</summary>
        private HlslCompilerSet OperatesInCallee(InvocationExpressionSyntax call, ExpressionSyntax argument, HashSet<int> provided)
            => level < MaxDepth
               && scope.Compilation.ResolveCallee(call, scope.Program) is { Body: { } inner } callee && callee != function
               && graph.BodyOf(callee) is { IsEntry: false }
               && callee.ParameterList.ElementAtOrDefault(call.ArgumentExpressions.TakeWhile(a => a != argument).Count()) is { } parameter
               && !parameter.ModifierTokens.Any(m => m.Text == "out")
               && HlslComponent.Create(scope.Types.Declared(parameter.Type.Name, parameter.AllArrayRanks), scope) is { } value
               && new Body(callee, inner, scope, graph, new DeferredLiveness(() => LiveAt(call, callee)), [call], level + 1).FindOperand(parameter.Name, inner, value, provided) is { Rejecting: var rejecting }
                ? rejecting
                : HlslCompilerSet.None;

        /// <summary>不定の値をそのまま入れた変数を、続けて演算に使用する場合に、誤りにするコンパイラ。</summary>
        private HlslCompilerSet OutputOfCopy(ShaderSyntaxNode user, ExpressionSyntax access, int depth, bool alsoDefined = false)
        {
            string? copy = user is VariableDeclaratorSyntax declarator ? declarator.Name : ((IdentifierExpressionSyntax)((AssignmentExpressionSyntax)user).Left).Name;

            // コピーした後に書き込まず、1 回だけ使用する変数。
            if (copy is null || depth > MaxDepth || !IsUnique(copy) || function.ParameterList.Any(p => p.Name == copy)
                || (user is not VariableDeclaratorSyntax && user.Ancestors().TakeWhile(a => a != body).Any(a => a is not (LocalDeclarationStatementSyntax or VariableDeclarationSyntax or ExpressionStatementSyntax)))
                || _writes.Any(w => HlslWrite.RootOf(w.Target)?.Name == copy && _order[w.Node] > _order[user])
                || body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == copy && _order[i] > _order[user] && !i.Ancestors().Contains(user)).ToArray() is not [{ } use]
                || AccessOf(use) != use
                || IndexRangeAnalyzer.IsDead(use, scope.Constants, HlslConstantForm.Propagated))
            {
                return HlslCompilerSet.None;
            }

            (ShaderSyntaxNode? next, HlslCompilerSet operated, _, _) = Climb(use, alsoDefined: alsoDefined);
            HlslCompilerSet rejecting = scope.Types.TypeOf(use) is { } type && IsSameScalar(type, access) ? HlslCompilerSet.Both : HlslCompilerSet.Fxc;

            if (operated == HlslCompilerSet.None && next is AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax } stored && IsWriteToResource(stored))
            {
                return HlslCompilerSet.Fxc;
            }

            if (operated == HlslCompilerSet.None && next is VariableDeclaratorSyntax { IsArray: false } or AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax, Parent: ExpressionStatementSyntax })
            {
                return OutputOfCopy(next, use, depth + 1, alsoDefined) & rejecting;
            }

            operated &= rejecting;
            return next is not null && operated != HlslCompilerSet.None && IsOutputBy(next, 0) ? operated : HlslCompilerSet.None;
        }

        /// <summary>DXC で不定のままの値を、書き換えずに UAV に書き込むか。</summary>
        /// <param name="user">値を入れる宣言か代入。</param>
        /// <param name="source">不定の値。</param>
        /// <param name="names">不定の値を持つ変数。</param>
        private bool StoresUndefined(ShaderSyntaxNode user, ExpressionSyntax source, ImmutableArray<string> names)
        {
            (StatementSyntax? statement, string? name) = user switch
            {
                VariableDeclaratorSyntax { IsArray: false } variable => ((StatementSyntax?)variable.FirstAncestorOrDefault<LocalDeclarationStatementSyntax>(), (string?)variable.Name),
                AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax target, Parent: ExpressionStatementSyntax assigned } => (assigned, target.Name),
                AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=" or "^=", Left: IdentifierExpressionSyntax target, Parent: ExpressionStatementSyntax added } when IsInteger(target) && IsInteger(source) => (added, target.Name),
                _ => (null, null),
            };

            return statement is not null && name is not null && TypeOfLocal(name) is { } type && IsSameScalar(type, source) && StoresUndefined(statement, name, names.Add(name));
        }

        /// <summary>文で変数に入れた不定の値を、書き換えずに UAV に書き込むか。</summary>
        private bool StoresUndefined(StatementSyntax statement, string name, ImmutableArray<string> names)
        {
            // 一部の経路だけで不定になる値は、DXC がほかの経路の値に置き換える。
            if (names.Length > MaxDepth || !IsUnique(name) || statement.Parent is not BlockStatementSyntax block
                || _writes.Any(w => HlslWrite.RootOf(w.Target)?.Name == name && _order[w.Node] > _order[statement] && !w.Node.Ancestors().Contains(statement)
                    && !(w.Node is AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=", Left: IdentifierExpressionSyntax added, Parent: { } parent } && parent.Parent == block && IsInteger(added))))
            {
                return false;
            }

            return block.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
                .Where(i => i.Name == name && _order[i] > _order[statement] && !i.Ancestors().Contains(statement) && AccessOf(i) == i)
                .Any(use => !IndexRangeAnalyzer.IsDead(use, scope.Constants, HlslConstantForm.Propagated)
                    && Climb(use) is ({ } next, _, true, _)
                    && !IsGuarded(next, block, names)
                    && (next is AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax } stored && IsWriteToResource(stored)
                        ? WritesUndefined(stored, use)
                        : StoresUndefined(next, use, names)));
        }

        /// <summary>変数の値を使用して宣言するか代入する変数。</summary>
        private IEnumerable<string> CopiesOf(string name)
            => body.DescendantNodesAndSelf().Select(n => n switch
            {
                VariableDeclaratorSyntax { Initializer: { } initializer } variable when Mentions(initializer, name) => variable.Name,
                AssignmentExpressionSyntax assignment when Mentions(assignment.Right, name) => HlslWrite.RootOf(assignment.Left)?.Name,
                _ => null,
            }).OfType<string>();

        /// <summary>不定の値で決まる条件の中か。DXC は、このような経路を削除する。</summary>
        private static bool IsGuarded(ShaderSyntaxNode node, ShaderSyntaxNode within, ImmutableArray<string> names)
            => node.Ancestors().TakeWhile(a => a != within).OfType<ShaderSyntaxNode>().Any(a => a switch
            {
                IfStatementSyntax branch => !node.Ancestors().Contains(branch.Condition) && names.Any(n => Mentions(branch.Condition, n)),
                ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax => a.ChildNodesAndTokens().Any(c => c.Node is ExpressionSyntax condition && !node.Ancestors().Contains(condition) && names.Any(n => Mentions(condition, n))),
                _ => false,
            });

        /// <summary>UAV への代入が、不定の値を型を変換せずに書き込むか。</summary>
        private bool WritesUndefined(AssignmentExpressionSyntax stored, ExpressionSyntax value)
            => scope.Types.TypeOf(stored.Left) is { } element && IsSameScalar(element, value)
               && (stored.OperatorToken.Text is "=" or "+=" or "-=" || stored.OperatorToken.Text == (IsInteger(value) ? "^=" : "*="));

        /// <summary>局所変数の型。</summary>
        private HlslValueType? TypeOfLocal(string name)
            => body.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().SelectMany(d => d.Variables.Select(v => (d, v))).FirstOrDefault(p => p.v.Name == name) is ({ } declaration, { } variable)
                ? scope.Types.Declared(declaration.Type.Name, variable.AllArrayRanks)
                : null;

        /// <summary>DXC が、不定の値との演算の結果も不定とみなす、整数の演算か。</summary>
        private bool KeepsUndefined(string symbol, ExpressionSyntax value, ExpressionSyntax other) => symbol is "+" or "-" or "^" && IsInteger(value) && IsInteger(other);

        private bool IsInteger(ExpressionSyntax expression)
            => scope.Types.TypeOf(expression) is { IsArray: false } type
               && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape)
               && shape.BaseName is "int" or "uint";

        /// <summary>もう一方の値によって、不定の値に関係なく結果が決まるビット演算か。</summary>
        private bool IsFixedBitOperation(BinaryExpressionSyntax binary, ExpressionSyntax other)
            => scope.Constants.Evaluate(other) is { } constant && binary.OperatorToken.Text switch
            {
                "&" => constant.Value == 0,
                "|" => constant.Value is -1 or uint.MaxValue,
                "%" => constant.Value is 1 or -1 or 0,
                "<<" or ">>" => binary.Left == other && constant.Value == 0,
                _ => false,
            };

        /// <summary>必ず実行する、リソースの要素への代入か。</summary>
        private bool IsWriteToResource(AssignmentExpressionSyntax assignment)
            => ElementOf(assignment.Left) is ElementAccessExpressionSyntax { Target: var resource }
               && scope.Types.TypeOf(resource) is { IsArray: false } type
               && ResourceElementTypeAnalyzer.IsResource(type.Name)
               && !assignment.Ancestors().TakeWhile(a => a != body).Any(a => a is WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax)
               && !IndexRangeAnalyzer.IsDead(assignment, scope.Constants, HlslConstantForm.Propagated)
               && !StageRestrictedFeatureAnalyzer.MayBeRemoved(assignment, body, scope.Constants);

        /// <summary>要素のメンバーへの代入 (<c>buffer[i].color.x</c>) の、要素を表す部分。</summary>
        private static ExpressionSyntax ElementOf(ExpressionSyntax target)
        {
            while (target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member)
            {
                target = member.Target;
            }

            return target;
        }

        /// <summary>成分の型を変換せずに、式の値を入れられる型か。int と uint の間の変換は、値を変えない。</summary>
        private bool IsSameScalar(HlslValueType target, ExpressionSyntax value)
            => scope.Types.TypeOf(value) is { IsArray: false } type
               && scope.Compilation.TypeSystem.TryDescribeNumeric(target.Name, out ShaderNumericShape to)
               && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape from)
               && (to.BaseName == from.BaseName ? to.BaseName != "bool" : to.BaseName is "int" or "uint" && from.BaseName is "int" or "uint");

        /// <summary>DXC が、不定の値を使用しても定数にしない演算か。</summary>
        private bool IsDxcOperation(string symbol, ExpressionSyntax value, ExpressionSyntax other, bool isElement = false)
            => symbol is "+" or "-" or "*"
               && scope.Constants.Evaluate(other) is null
               && other is not LiteralExpressionSyntax
               && !IsConstantVector(other)
               && !HaveSameTokens(value, other)
               && (isElement || !value.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => Mentions(other, i.Name)))
               && IsFloat(value) && (IsFloat(other) || scope.Types.TypeOf(other) is { IsArray: false });

        /// <summary>代入する変数に、定数の初期値のほかに、まだ値を代入していないか。</summary>
        private bool IsConstantBefore(AssignmentExpressionSyntax assignment)
            => HlslWrite.RootOf(assignment.Left) is { } target && InitialOf(target.Name) is not null
               && !_writes.Any(w => HlslWrite.RootOf(w.Target)?.Name == target.Name && _order[w.Node] < _order[assignment]);

        private bool IsFloat(ExpressionSyntax expression)
            => scope.Types.TypeOf(expression) is { IsArray: false } type
               && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape)
               && shape.BaseName is "float" or "half" or "min16float" or "double";

        /// <summary>文か代入で使用した値を出力するか。</summary>
        private bool IsOutputBy(ShaderSyntaxNode user, int depth, bool isWhole = false) => user switch
        {
            ReturnStatementSyntax => live is null || live.Value.Returns || (isWhole && live.Value.ReturnsWhole),
            ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { TargetName: "clip" } } => true,
            IfStatementSyntax branch => branch.ThenStatement is JumpStatementSyntax or BlockStatementSyntax { Statements: [JumpStatementSyntax] }
                                        && branch.ThenStatement.DescendantTokens().Any(t => t.Text == "discard"),
            AssignmentExpressionSyntax stored when IsWriteToResource(stored) => true,
            AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax statement } assignment
                => HlslWrite.RootOf(assignment.Left) is { } target && IsOutputLater(statement, target.Name, null, assignment.Left, depth, isWhole: isWhole),
            VariableDeclaratorSyntax { IsArray: false } variable when variable.FirstAncestorOrDefault<LocalDeclarationStatementSyntax>() is { } statement
                => IsOutputLater(statement, variable.Name, null, null, depth, isWhole: isWhole),
            _ => false,
        };

        /// <summary>結果を、値を捨てない式だけを通して使用する文か代入。</summary>
        /// <param name="access">不定の値を持つ式。</param>
        /// <param name="depth">呼び出しをたどった深さ。</param>
        /// <param name="isElement">範囲外の要素の値か。同じ変数のほかの要素は、値が決まっている。</param>
        /// <param name="isWhole">すべての成分が不定か。</param>
        /// <param name="alsoDefined">ループのほかの回で、値が決まっている要素を使用するか。</param>
        /// <returns>文か代入、演算を誤りにするコンパイラ、DXC で値が不定のままか、結果のすべての成分が不定か。</returns>
        private (ShaderSyntaxNode? User, HlslCompilerSet Operated, bool IsUndefined, bool IsWhole) Climb(ExpressionSyntax access, int depth = 0, bool isElement = false, bool isWhole = false, bool alsoDefined = false)
        {
            HlslCompilerSet operated = HlslCompilerSet.None;

            // DXC は、最初の演算で不定の値が定数になる場合に、誤りにしない。FXC は、0 を掛けた値を定数とみなす。
            bool isFolded = false;
            bool isZero = false;
            bool isNegated = false;
            ShaderSyntaxNode child = access;

            while (child.Parent is ShaderSyntaxNode parent)
            {
                switch (parent)
                {
                    case ParenthesizedExpressionSyntax:
                        break;

                    // 範囲外の要素が構造体か配列の場合は、フィールドと要素も不定になる。
                    case MemberAccessExpressionSyntax or ElementAccessExpressionSyntax when isElement && operated == HlslCompilerSet.None && !isFolded
                        && (parent as ElementAccessExpressionSyntax)?.Index != child && (parent.Parent as InvocationExpressionSyntax)?.Target != parent
                        && scope.Types.TypeOf((ExpressionSyntax)child) is { } aggregate && (aggregate.IsArray || !scope.IsNumeric(aggregate.Name)):
                        break;

                    case CastExpressionSyntax cast when scope.IsNumeric(cast.Type.Name):
                        isFolded |= !operated.HasFlag(HlslCompilerSet.Dxc) && !IsSameScalar(new HlslValueType(cast.Type.Name, []), cast.Operand);
                        break;

                    case BinaryExpressionSyntax binary when binary.OperatorToken.Text is "+" or "-" or "^"
                                                            && (binary.OperatorToken.Text == "+" || !HaveSameTokens(binary.Left, binary.Right))
                                                            && KeepsUndefined(binary.OperatorToken.Text, (ExpressionSyntax)child, binary.Left == child ? binary.Right : binary.Left):
                        operated |= HlslCompilerSet.Fxc;
                        break;

                    case PrefixUnaryExpressionSyntax { OperatorToken.Text: "~" }:
                        operated |= HlslCompilerSet.Fxc;
                        break;

                    case BinaryExpressionSyntax binary when binary.OperatorToken.Text is "&" or "|" or "%" or "<<" or ">>"
                                                            && !HaveSameTokens(binary.Left, binary.Right) && !IsFixedBitOperation(binary, binary.Left == child ? binary.Right : binary.Left):
                        Operate(false);
                        break;

                    // x - x と x == x は、値に関係なく結果が決まる。
                    case BinaryExpressionSyntax binary when binary.OperatorToken.Text is "+" or "-" or "*" or "/" or "<" or ">" or "<=" or ">=" or "==" or "!=" or "&&" or "||"
                                                            && (binary.OperatorToken.Text is "+" or "*" or "/" || !HaveSameTokens(binary.Left, binary.Right))
                                                            && !(binary.OperatorToken.Text is "&&" or "||" && scope.Constants.Evaluate(binary.Left == child ? binary.Right : binary.Left) is not null):
                        ExpressionSyntax other = binary.Left == child ? binary.Right : binary.Left;
                        Operate(IsDxcOperation(binary.OperatorToken.Text, (ExpressionSyntax)child, other, isElement));

                        if (binary.OperatorToken.Text == "*" && scope.Constants.Evaluate(other) is { Value: 0 })
                        {
                            operated = HlslCompilerSet.None;
                            isZero = true;
                        }

                        break;

                    case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "!" }:
                        operated |= HlslCompilerSet.Fxc;
                        isNegated |= !IsInteger((ExpressionSyntax)child);
                        break;

                    case ConditionalExpressionSyntax conditional when scope.Constants.Evaluate(conditional.Condition) is null:
                        Operate(false);
                        break;

                    // 局所変数の配列の添字。
                    case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax array } element when element.Index == child
                        && scope.Types.TypeOf(array) is { IsArray: true } && scope.Binder.ResolveName(array).Kind == DeclaredNameKind.Local:
                        Operate(true);
                        break;

                    case InvocationExpressionSyntax { TargetName: { } called } invocation when child != invocation.Target:
                        if (scope.IsNumeric(called))
                        {
                            isWhole &= invocation.ArgumentExpressions.Count() == 1;
                            isFolded |= !operated.HasFlag(HlslCompilerSet.Dxc) && !IsSameScalar(new HlslValueType(called, []), (ExpressionSyntax)child);
                            break;
                        }

                        if (depth < MaxDepth && ClimbCallee(invocation, child, depth) is { } inner)
                        {
                            if (inner.IsUndefined)
                            {
                                operated |= inner.Operated;
                            }
                            else if (inner.Operated != HlslCompilerSet.None)
                            {
                                Operate(inner.Operated.HasFlag(HlslCompilerSet.Dxc) && IsFloat((ExpressionSyntax)child) && AreVariables(invocation, child));
                            }

                            break;
                        }

                        if (!HlslWrite.IsReadOnlyIntrinsic(called, scope) || HasFixedResult(invocation))
                        {
                            return (null, HlslCompilerSet.None, false, false);
                        }

                        Operate(IsDxcIntrinsic(called, invocation, (ExpressionSyntax)child));
                        break;

                    // 5 番目の引数は、読み取りの状態を受け取る出力。
                    case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Sample" or "SampleLevel" or "Load", Target: IdentifierExpressionSyntax texture } method } sample
                        when child != sample.Target && sample.ArgumentExpressions.Count() < 5
                            && (method.Name != "Load" || sample.ArgumentExpressions.First() == child)
                            && scope.Types.TypeOf(texture) is { IsArray: false } type && type.Name.StartsWith("Texture", StringComparison.Ordinal):
                        Operate(method.Name != "Load" && child == access && sample.ArgumentExpressions.ElementAtOrDefault(1) == child);
                        break;

                    // 結果のどの成分も、引数のすべての成分で決まる組み込み関数。
                    case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } or ElementAccessExpressionSyntax
                        when (isWhole || child is InvocationExpressionSyntax { TargetName: "mul" or "cross" or "normalize" or "reflect" or "refract" }) && scope.Types.TypeOf((ExpressionSyntax)child) is { IsArray: false } result
                            && scope.IsNumeric(result.Name) && (parent as ElementAccessExpressionSyntax)?.Index != child:
                        break;

                    case IfStatementSyntax branch when branch.Condition != child:
                        return (null, HlslCompilerSet.None, false, false);

                    case ExpressionSyntax and not AssignmentExpressionSyntax:
                        return (null, HlslCompilerSet.None, false, false);

                    case AssignmentExpressionSyntax assignment when assignment.Left == child:
                        return (null, HlslCompilerSet.None, false, false);

                    // 代入する変数の値が定数のままの場合は、結果も不定の値になり、演算は残らない。
                    case AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=" or "*=" } compound
                        when IsDxcOperation(compound.OperatorToken.Text[..1], (ExpressionSyntax)child, compound.Left, isElement) && (alsoDefined || !IsConstantBefore(compound)):
                        operated |= isFolded ? HlslCompilerSet.None : HlslCompilerSet.Dxc;
                        goto default;

                    default:
                        return (parent, isZero ? operated & HlslCompilerSet.Dxc : operated, !isFolded && !isZero && !isNegated && !operated.HasFlag(HlslCompilerSet.Dxc), isWhole);
                }

                child = parent;
            }

            return (null, HlslCompilerSet.None, false, false);

            void Operate(bool isDxc)
            {
                operated |= HlslCompilerSet.Fxc | (isDxc && !isFolded ? HlslCompilerSet.Dxc : HlslCompilerSet.None);
                isFolded |= !isDxc && !operated.HasFlag(HlslCompilerSet.Dxc);
            }
        }

        /// <summary>DXC が加算か乗算に展開し、不定の値を定数にしない組み込み関数か。</summary>
        private bool IsDxcIntrinsic(string name, InvocationExpressionSyntax invocation, ExpressionSyntax argument)
        {
            ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];
            ExpressionSyntax[] others = [.. arguments.Where(a => a != argument)];

            if (!IsFloat(argument) || others.Any(a => argument.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => Mentions(a, i.Name))))
            {
                return false;
            }

            return name switch
            {
                "normalize" or "reflect" or "refract" => true,
                "lerp" when arguments[^1] == argument => others.Any(IsVariable),
                "smoothstep" => others.Any(IsVariable),
                "pow" => arguments[^1] == argument && others.All(IsVariable),
                "lerp" or "distance" or "cross" or "dst" or "ldexp" => others.All(IsVariable),
                "mul" when others is [InvocationExpressionSyntax constant] && IsConstantVector(constant)
                    => KindOf(argument) == ShaderNumericKind.Matrix && KeepsUndefinedMatrix(constant),
                "mul" => others.All(IsVariable) && arguments.Select(KindOf).ToArray() is var kinds
                    && (kinds.Contains(ShaderNumericKind.Matrix) || kinds.Contains(ShaderNumericKind.Scalar)),
                _ => false,
            };

            bool IsVariable(ExpressionSyntax other) => scope.Constants.Evaluate(other) is null && !IsConstantVector(other)
                && !(other is BinaryExpressionSyntax { OperatorToken.Text: "*" } product && (scope.Constants.Evaluate(product.Left) ?? scope.Constants.Evaluate(product.Right)) is { Value: 0 });

            // DXC は、最初の 2 つの成分との積を定数にし、ほかの成分に 1 を掛けた値を不定のまま加算する。
            bool KeepsUndefinedMatrix(InvocationExpressionSyntax constant)
                => constant.ArgumentExpressions.All(a => KindOf(a) == ShaderNumericKind.Scalar) && constant.ArgumentExpressions.Skip(2).Any(a => scope.Constants.Evaluate(a) is { Value: 1 });

            ShaderNumericKind? KindOf(ExpressionSyntax value)
                => scope.Types.TypeOf(value) is { IsArray: false } type && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) ? shape.Kind : null;
        }

        /// <summary>成分がすべて定数の、ベクトルか行列の値を作成する式か。</summary>
        private bool IsConstantVector(ExpressionSyntax value)
            => value is InvocationExpressionSyntax { TargetName: { } constructor } created && scope.IsNumeric(constructor) && created.ArgumentExpressions.All(a => scope.Constants.Evaluate(a) is not null);

        /// <summary>ほかの引数が、どれも定数でなく、不定の値を持つ変数を使用しないか。</summary>
        private bool AreVariables(InvocationExpressionSyntax invocation, ShaderSyntaxNode argument)
            => invocation.ArgumentExpressions.Where(a => a != argument).All(a => scope.Constants.Evaluate(a) is null
                && !argument.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => Mentions(a, i.Name)));

        /// <summary>式を返すだけの利用者の関数が、仮引数の値を演算に使用して返す場合に、誤りにするコンパイラと、DXC で値が不定のままか。特定できない場合は <see langword="null"/>。</summary>
        private (HlslCompilerSet Operated, bool IsUndefined)? ClimbCallee(InvocationExpressionSyntax invocation, ShaderSyntaxNode argument, int depth)
        {
            int index = invocation.ArgumentExpressions.TakeWhile(a => a != argument).Count();

            if (scope.Compilation.ResolveCallee(invocation, scope.Program) is not { Body.Statements: [ReturnStatementSyntax { Expression: { } returned } statement] } callee
                || callee.ParameterList.ElementAtOrDefault(index) is not { } parameter
                || parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
                || returned.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == parameter.Name).ToArray() is not [{ } use])
            {
                return null;
            }

            (ShaderSyntaxNode? user, HlslCompilerSet operated, bool isUndefined, _) = Climb(use, depth + 1);

            return user != statement ? null
                : (operated, isUndefined && argument is ExpressionSyntax given && IsSameScalar(new HlslValueType(parameter.Type.Name, []), given)
                    && callee.ReturnType.ArrayRanks.IsDefaultOrEmpty && IsSameScalar(new HlslValueType(callee.ReturnType.Name, []), given));
        }

        /// <summary>文で変数に書き込んだ値が、その後に書き換えられずに出力されるか。</summary>
        /// <param name="statement">書き込む文。</param>
        /// <param name="name">書き込む変数。</param>
        /// <param name="value">変数の成分。<see langword="null"/> の場合は宣言から求める。</param>
        /// <param name="target">書き込み先の式。変数の全体の場合は <see langword="null"/>。</param>
        /// <param name="depth">値を受け渡した変数の数。</param>
        /// <param name="missing">結果も不定になる成分。どの成分かを特定できない場合は <see langword="null"/>。</param>
        /// <param name="isWhole">書き込んだすべての成分が不定になるか。</param>
        private bool IsOutputLater(StatementSyntax statement, string name, HlslComponent? value, ExpressionSyntax? target, int depth, HashSet<HlslComponent>? missing = null, bool isWhole = false)
        {
            if (depth > MaxDepth || !IsUnique(name) || (value ?? Declared(name)) is not { } components)
            {
                return false;
            }

            (ImmutableArray<HlslComponent> stored, bool isExact) = target is null ? (components.Leaves, true) : components.Select(target, scope);

            if (!isExact)
            {
                return false;
            }

            // この番号より後の使用は、書き込んだ値を読み取らない。
            int end = EndOf(statement);
            ShaderSyntaxNode[] loops = [.. statement.Ancestors().OfType<ShaderSyntaxNode>().Where(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax)];

            foreach (HlslWrite write in _writes.Where(w => HlslWrite.RootOf(w.Target)?.Name == name))
            {
                bool isLater = _order[write.Node] > _order[statement] && !write.Node.Ancestors().Contains(statement);
                bool keeps = write.Node is AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=" };

                if ((isLater || write.Node.Ancestors().Any(loops.Contains)) && !keeps && write.Node.Parent != statement && !IsInOtherBranch(write.Node, statement)
                    && components.Select(write.Target, scope).Leaves.Any(stored.Contains))
                {
                    // 一部の経路だけで実行する代入と、変数自身の値から求める代入の後には、不定の値が残る。
                    if (isLater ? IsConditional(write.Node, statement) : write.Node is AssignmentExpressionSyntax { Right: var right } && Mentions(right, name))
                    {
                        continue;
                    }

                    if (!isLater)
                    {
                        return false;
                    }

                    end = Math.Min(end, LastOf(write.Node));
                }
            }

            if (function.ParameterList.Any(p => p.Name == name)
                && (live is null || components.Leaves.Select((c, i) => (c, i)).Any(p => (missing is null ? stored.Contains(p.c) : missing.Contains(p.c)) && live.Value.Outputs.Contains((name, p.i)))))
            {
                return true;
            }

            // 書き込んだ成分の一部だけを使用する場合は、値を代入していない成分を使用しているとは限らない。
            return body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == name && _order[i] > _order[statement] && _order[i] <= end && !i.Ancestors().Contains(statement)).Any(i =>
            {
                ExpressionSyntax access = AccessOf(i);
                (ImmutableArray<HlslComponent> read, bool isReadExact) = components.Select(access, scope);

                // DXC は、ループの途中で返す値を、ほかの回の値に置き換える。
                return isReadExact && !(loops.Length > 0 && i.Ancestors().OfType<ReturnStatementSyntax>().Any(r => r.Ancestors().Contains(loops[0])))
                       && (missing is null ? (isWhole ? stored.Any(read.Contains) : stored.All(read.Contains)) : read.Any(missing.Contains))
                       && !IndexRangeAnalyzer.IsDead(i, scope.Constants, HlslConstantForm.Propagated)
                       && Climb(access).User is { } user && IsOutputBy(user, depth + 1);
            });
        }

        /// <summary>同じ <c>if</c> の、文を含まない方の分岐か。</summary>
        private static bool IsInOtherBranch(ShaderSyntaxNode node, StatementSyntax statement)
            => statement.Ancestors().OfType<IfStatementSyntax>().Any(b => node.Ancestors().Contains(b)
                && ((statement == b.ThenStatement || statement.Ancestors().Contains(b.ThenStatement)) ? b.ElseStatement is { } other && (node == other || node.Ancestors().Contains(other)) : node.Ancestors().Contains(b.ThenStatement)))
               && !statement.Ancestors().Any(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax);

        /// <summary>文の後に、条件によって実行されない代入か。</summary>
        private bool IsConditional(ShaderSyntaxNode write, StatementSyntax after)
            => write.Ancestors().TakeWhile(a => a != body && !after.Ancestors().Contains(a)).Any(a => a is IfStatementSyntax or SwitchStatementSyntax or ForStatementSyntax or WhileStatementSyntax);

        /// <summary>文の後に必ず実行される <c>return</c> と <c>discard</c> のうち、最初の文の最後の番号。</summary>
        private int EndOf(StatementSyntax statement)
            => statement.Ancestors().Prepend(statement).TakeWhile(a => a != body).OfType<StatementSyntax>()
                .Select(s => s.Parent is BlockStatementSyntax block ? block.Statements.SkipWhile(other => other != s).Skip(1).FirstOrDefault(other => other is ReturnStatementSyntax or JumpStatementSyntax { Keyword.Text: "discard" }) : null)
                .OfType<StatementSyntax>().Select(LastOf).DefaultIfEmpty(int.MaxValue).Min();

        private int LastOf(ShaderSyntaxNode node) => node.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Max(n => _order[n]);

        private HlslComponent? Declared(string name)
        {
            if (function.ParameterList.FirstOrDefault(p => p.Name == name) is { } parameter)
            {
                return parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
                    ? HlslComponent.Create(scope.Types.Declared(parameter.Type.Name, parameter.AllArrayRanks), scope)
                    : null;
            }

            return body.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().SelectMany(d => d.Variables.Select(v => (d, v))).FirstOrDefault(p => p.v.Name == name) is ({ } declaration, { } variable)
                ? HlslComponent.Create(scope.Types.Declared(declaration.Type.Name, variable.AllArrayRanks), scope)
                : null;
        }

        /// <summary>同じ名前の変数が、関数の中にほかに存在しないか。</summary>
        private bool IsUnique(string name)
            => function.ParameterList.Count(p => p.Name == name) + body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Count(v => v.Name == name)
               == (receiver is not null && (name == "this" || receiver.Children.Any(c => c.Name == "." + name)) ? 0 : 1);

        /// <summary>変数の、メンバーと添字を含む参照。</summary>
        private static ExpressionSyntax AccessOf(IdentifierExpressionSyntax identifier)
        {
            ExpressionSyntax access = identifier;

            while ((access.Parent is MemberAccessExpressionSyntax member && member.Target == access) || (access.Parent is ElementAccessExpressionSyntax element && element.Target == access))
            {
                access = (ExpressionSyntax)access.Parent;
            }

            return access;
        }

        /// <summary><c>pow(x, 0)</c> と <c>step(x, x)</c> のように、変数の値に関係なく結果が決まる可能性があるか。</summary>
        private bool HasFixedResult(InvocationExpressionSyntax invocation)
        {
            ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];

            return arguments.Length == 2
                   && ((invocation.TargetName is "step" or "distance" && HaveSameTokens(arguments[0], arguments[1]))
                       || (invocation.TargetName == "pow" && arguments.Any(a => scope.Constants.Evaluate(a) is { Value: 0 })));
        }

        private static bool HaveSameTokens(ExpressionSyntax left, ExpressionSyntax right)
            => left.DescendantTokens().Select(t => t.Text).SequenceEqual(right.DescendantTokens().Select(t => t.Text));
    }
}
