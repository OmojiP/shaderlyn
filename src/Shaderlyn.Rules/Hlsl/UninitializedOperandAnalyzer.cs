using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>値を代入していない変数を演算に使用し、その結果をエントリポイントが出力する場合に報告する (HL0391)。</summary>
/// <remarks>
/// DXC は、不定の値の多くを最適化で定数にするため、浮動小数の加算・減算・乗算、テクスチャの座標、配列の添字、UAV への書き込みに使用した場合だけ誤りにする。
/// FXC は、結果を使用しない演算と、演算をせずにコピーするだけの値を誤りにしない。一部の経路で代入している変数も、多くの場合は誤りにしない。
/// そのため、どの経路でも代入しておらず、結果を出力することが明らかな演算だけを報告する。
/// </remarks>
internal sealed class UninitializedOperandAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.UninitializedOperand;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not FunctionDeclarationSyntax { Body: { } body, Parent: CompilationUnitSyntax } function
            || !scope.Program.EntryPoints.Any(e => e.Name == function.Name)
            || body.DescendantNodesAndSelf().Any(n => n is IncompleteStatementSyntax or IncompleteExpressionSyntax))
        {
            return;
        }

        Body checkedBody = new(function, body, scope);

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
                    && checkedBody.FindOperand(variable, value) is { } found)
                {
                    string subject = found.Missing.Length == 0 ? $"'{variable.Name}'" : $"'{variable.Name}' の '{found.Missing}'";
                    scope.Report(found.Identifier, found.Identifier.Identifier, found.Rejecting, $"{subject} に値を代入せずに、演算に使用しています");
                }
            }
        }
    }

    /// <summary>エントリポイントの本体。</summary>
    private sealed class Body(FunctionDeclarationSyntax function, BlockStatementSyntax body, Scope scope)
    {
        private const int MaxDepth = 4;

        private readonly Dictionary<ShaderSyntaxNode, int> _order = body.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Select((n, i) => (n, i)).ToDictionary(p => p.n, p => p.i);
        private readonly HlslWrite[] _writes = [.. HlslWrite.Enumerate(body, scope)];

        /// <summary>値を代入していない成分を使用する、最初の演算を返す。</summary>
        public (IdentifierExpressionSyntax Identifier, string Missing, HlslCompilerSet Rejecting)? FindOperand(VariableDeclaratorSyntax variable, HlslComponent value)
        {
            string name = variable.Name;
            HlslCompilerSet compilers = HlslCompilerSets.Of(scope.Program.Tree.Hlsl());

            if (!IsUnique(name))
            {
                return null;
            }

            foreach (IdentifierExpressionSyntax identifier in ((ShaderSyntaxNode?)variable.Initializer ?? body).DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == name))
            {
                ExpressionSyntax access = AccessOf(identifier);
                (ImmutableArray<HlslComponent> read, bool isExact) = value.Select(access, scope);

                if (!isExact || IndexRangeAnalyzer.IsDead(identifier, scope.Constants, HlslConstantForm.Propagated))
                {
                    continue;
                }

                HashSet<HlslComponent> written = WrittenBefore(identifier, name, value);

                if (read.All(written.Contains))
                {
                    continue;
                }

                HlslCompilerSet rejecting = OutputOf(access, name, value) & compilers;

                if (rejecting.HasFlag(HlslCompilerSet.Dxc) && IsAssignedConstantLater(identifier))
                {
                    rejecting &= HlslCompilerSet.Fxc;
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

        /// <summary>変数を読み取るより前に書き込む可能性のある成分。ループの中では、ループの全体の書き込みを含める。</summary>
        private HashSet<HlslComponent> WrittenBefore(IdentifierExpressionSyntax identifier, string name, HlslComponent value)
        {
            ShaderSyntaxNode[] ancestors = [.. identifier.Ancestors().OfType<ShaderSyntaxNode>().TakeWhile(a => a != body)];
            ShaderSyntaxNode[] loops = [.. ancestors.Where(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax)];
            HashSet<HlslComponent> written = [];

            foreach (HlslWrite write in _writes.Where(w => HlslWrite.RootOf(w.Target)?.Name == name))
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
        private HlslCompilerSet OutputOf(ExpressionSyntax access, string name, HlslComponent value)
        {
            // color.rgb += x は、color の値を使用する演算。
            if (access.Parent is AssignmentExpressionSyntax { OperatorToken.Text: not "=" } compound && compound.Left == access)
            {
                if (compound.Right.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == name))
                {
                    return HlslCompilerSet.None;
                }

                bool folds = !IsDxcOperation(compound.OperatorToken.Text.TrimEnd('='), access, compound.Right)
                    || compound.Ancestors().OfType<ForStatementSyntax>().Any(l => !IsUnrolledByDxc(compound, l));

                return compound.Parent is ExpressionStatementSyntax statement && IsOutputLater(statement, name, value, access, 0)
                    ? HlslCompilerSet.Fxc | (folds ? HlslCompilerSet.None : HlslCompilerSet.Dxc)
                    : HlslCompilerSet.None;
            }

            if (access.Parent is PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax)
            {
                return access.Parent.Parent is ExpressionStatementSyntax statement && IsOutputLater(statement, name, value, access, 0) ? HlslCompilerSet.Fxc : HlslCompilerSet.None;
            }

            (ShaderSyntaxNode? user, HlslCompilerSet operated, bool isFolded) = Climb(access);

            if (user is null)
            {
                return HlslCompilerSet.None;
            }

            // a = a + x は、DXC が展開するループの最初の繰り返しで誤りになる。
            if (user is AssignmentExpressionSyntax { OperatorToken.Text: "=" } accumulated && HlslWrite.RootOf(accumulated.Left)?.Name == name
                && accumulated.Ancestors().OfType<ForStatementSyntax>().Any(l => !IsUnrolledByDxc(accumulated, l)))
            {
                operated &= HlslCompilerSet.Fxc;
            }

            // 不定の値は、演算をしなくても UAV に書き込めない。
            if (user is AssignmentExpressionSyntax { OperatorToken.Text: "=", Parent: ExpressionStatementSyntax, Left: ElementAccessExpressionSyntax } stored && IsWriteToResource(stored))
            {
                return operated != HlslCompilerSet.None ? operated
                    : isFolded || scope.Types.TypeOf(stored.Left) is not { } element || !IsSameScalar(element, access) ? HlslCompilerSet.Fxc
                    : HlslCompilerSet.Both;
            }

            // FXC は、値で決まる経路から値を返すと、演算をしなくても誤りにする。
            if (user is IfStatementSyntax branch && branch.ThenStatement is ReturnStatementSyntax { Expression: not null } or BlockStatementSyntax { Statements: [ReturnStatementSyntax { Expression: not null }] })
            {
                return HlslCompilerSet.Fxc;
            }

            if (operated == HlslCompilerSet.None && user is VariableDeclaratorSyntax { IsArray: false } or AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax, Parent: ExpressionStatementSyntax })
            {
                return OutputOfCopy(user, access);
            }

            return operated != HlslCompilerSet.None && IsOutputBy(user, 0) ? operated : HlslCompilerSet.None;
        }

        /// <summary>不定の値をそのまま入れた変数を、続けて演算に使用する場合に、誤りにするコンパイラ。</summary>
        private HlslCompilerSet OutputOfCopy(ShaderSyntaxNode user, ExpressionSyntax access)
        {
            string? copy = user is VariableDeclaratorSyntax declarator ? declarator.Name : ((IdentifierExpressionSyntax)((AssignmentExpressionSyntax)user).Left).Name;

            // 1 回だけ書き込み、1 回だけ使用する変数。
            if (copy is null || !IsUnique(copy) || function.ParameterList.Any(p => p.Name == copy)
                || user.Ancestors().TakeWhile(a => a != body).Any(a => a is not (LocalDeclarationStatementSyntax or VariableDeclarationSyntax or ExpressionStatementSyntax))
                || _writes.Count(w => HlslWrite.RootOf(w.Target)?.Name == copy) > (user is VariableDeclaratorSyntax ? 0 : 1)
                || body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == copy && _order[i] > _order[user] && !i.Ancestors().Contains(user)).ToArray() is not [{ } use]
                || AccessOf(use) != use
                || IndexRangeAnalyzer.IsDead(use, scope.Constants, HlslConstantForm.Propagated))
            {
                return HlslCompilerSet.None;
            }

            (ShaderSyntaxNode? next, HlslCompilerSet operated, bool isFolded) = Climb(use);

            if (scope.Types.TypeOf(use) is not { } type || !IsSameScalar(type, access))
            {
                operated &= HlslCompilerSet.Fxc;
            }
            else if (operated == HlslCompilerSet.None && !isFolded
                && next is AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: ElementAccessExpressionSyntax } stored && IsWriteToResource(stored)
                && scope.Types.TypeOf(stored.Left) is { } element && IsSameScalar(element, use))
            {
                return HlslCompilerSet.Both;
            }

            return next is not null && operated != HlslCompilerSet.None && IsOutputBy(next, 0) ? operated : HlslCompilerSet.None;
        }

        /// <summary>必ず実行する、リソースの要素への代入か。</summary>
        private bool IsWriteToResource(AssignmentExpressionSyntax assignment)
            => assignment.Left is ElementAccessExpressionSyntax { Target: var resource }
               && scope.Types.TypeOf(resource) is { IsArray: false } type
               && ResourceElementTypeAnalyzer.IsResource(type.Name)
               && !assignment.Ancestors().TakeWhile(a => a != body).Any(a => a is WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax)
               && !IndexRangeAnalyzer.IsDead(assignment, scope.Constants, HlslConstantForm.Propagated)
               && !StageRestrictedFeatureAnalyzer.MayBeRemoved(assignment, body, scope.Constants);

        /// <summary>成分の型を変換せずに、式の値を入れられる型か。</summary>
        private bool IsSameScalar(HlslValueType target, ExpressionSyntax value)
            => scope.Types.TypeOf(value) is { IsArray: false } type
               && scope.Compilation.TypeSystem.TryDescribeNumeric(target.Name, out ShaderNumericShape to)
               && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape from)
               && to.BaseName == from.BaseName && to.BaseName != "bool";

        /// <summary>DXC が、不定の値を使用しても定数にしない演算か。</summary>
        private bool IsDxcOperation(string symbol, ExpressionSyntax value, ExpressionSyntax other)
            => symbol is "+" or "-" or "*"
               && scope.Constants.Evaluate(other) is null
               && other is not LiteralExpressionSyntax
               && !value.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => Mentions(other, i.Name))
               && IsFloat(value) && (IsFloat(other) || scope.Types.TypeOf(other) is { IsArray: false });

        private bool IsFloat(ExpressionSyntax expression)
            => scope.Types.TypeOf(expression) is { IsArray: false } type
               && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape)
               && shape.BaseName is "float" or "half" or "min16float" or "double";

        /// <summary>文か代入で使用した値を出力するか。</summary>
        private bool IsOutputBy(ShaderSyntaxNode user, int depth) => user switch
        {
            ReturnStatementSyntax => true,
            ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { TargetName: "clip" } } => true,
            IfStatementSyntax branch => branch.ThenStatement is JumpStatementSyntax or BlockStatementSyntax { Statements: [JumpStatementSyntax] }
                                        && branch.ThenStatement.DescendantTokens().Any(t => t.Text == "discard"),
            AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: ElementAccessExpressionSyntax } stored when IsWriteToResource(stored) => true,
            AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax statement } assignment
                => HlslWrite.RootOf(assignment.Left) is { } target && IsOutputLater(statement, target.Name, null, assignment.Left, depth),
            VariableDeclaratorSyntax { IsArray: false } variable when variable.Ancestors().OfType<LocalDeclarationStatementSyntax>().FirstOrDefault() is { } statement
                => IsOutputLater(statement, variable.Name, null, null, depth),
            _ => false,
        };

        /// <summary>結果を、値を捨てない式だけを通して使用する文か代入。</summary>
        private (ShaderSyntaxNode? User, HlslCompilerSet Operated, bool IsFolded) Climb(ExpressionSyntax access, int depth = 0)
        {
            HlslCompilerSet operated = HlslCompilerSet.None;

            // DXC は、最初の演算で不定の値が定数になる場合に、誤りにしない。
            bool isFolded = false;
            ShaderSyntaxNode child = access;

            while (child.Parent is ShaderSyntaxNode parent)
            {
                switch (parent)
                {
                    case ParenthesizedExpressionSyntax:
                        break;

                    case CastExpressionSyntax cast when scope.IsNumeric(cast.Type.Name):
                        isFolded |= !operated.HasFlag(HlslCompilerSet.Dxc) && !IsSameScalar(new HlslValueType(cast.Type.Name, []), cast.Operand);
                        break;

                    // x - x と x == x は、値に関係なく結果が決まる。
                    case BinaryExpressionSyntax binary when binary.OperatorToken.Text is "+" or "-" or "*" or "/" or "<" or ">" or "<=" or ">=" or "==" or "!=" or "&&" or "||"
                                                            && (binary.OperatorToken.Text is "+" or "*" or "/" || !HaveSameTokens(binary.Left, binary.Right))
                                                            && !(binary.OperatorToken.Text is "&&" or "||" && scope.Constants.Evaluate(binary.Left == child ? binary.Right : binary.Left) is not null):
                        ExpressionSyntax other = binary.Left == child ? binary.Right : binary.Left;
                        Operate(IsDxcOperation(binary.OperatorToken.Text, (ExpressionSyntax)child, other));

                        if (binary.OperatorToken.Text == "*" && scope.Constants.Evaluate(other) is { Value: 0 })
                        {
                            operated &= HlslCompilerSet.Fxc;
                        }

                        break;

                    case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "!" }:
                        operated |= HlslCompilerSet.Fxc;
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
                            break;
                        }

                        if (depth < MaxDepth && ClimbCallee(invocation, child, depth) is { } inner)
                        {
                            if (inner != HlslCompilerSet.None)
                            {
                                Operate(inner.HasFlag(HlslCompilerSet.Dxc) && IsFloat((ExpressionSyntax)child) && AreVariables(invocation, child));
                            }

                            break;
                        }

                        if (!HlslWrite.IsReadOnlyIntrinsic(called, scope) || HasFixedResult(invocation))
                        {
                            return (null, HlslCompilerSet.None, false);
                        }

                        Operate(called == "lerp" && IsFloat((ExpressionSyntax)child) && AreVariables(invocation, child));
                        break;

                    // 5 番目の引数は、読み取りの状態を受け取る出力。
                    case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Sample" or "SampleLevel" or "Load", Target: IdentifierExpressionSyntax texture } method } sample
                        when child != sample.Target && sample.ArgumentExpressions.Count() < 5
                            && (method.Name != "Load" || sample.ArgumentExpressions.First() == child)
                            && scope.Types.TypeOf(texture) is { IsArray: false } type && type.Name.StartsWith("Texture", StringComparison.Ordinal):
                        Operate(method.Name != "Load" && child == access && sample.ArgumentExpressions.ElementAtOrDefault(1) == child);
                        break;

                    case IfStatementSyntax branch when branch.Condition != child:
                        return (null, HlslCompilerSet.None, false);

                    case ExpressionSyntax and not AssignmentExpressionSyntax:
                        return (null, HlslCompilerSet.None, false);

                    case AssignmentExpressionSyntax assignment when assignment.Left == child:
                        return (null, HlslCompilerSet.None, false);

                    default:
                        return (parent, operated, isFolded);
                }

                child = parent;
            }

            return (null, HlslCompilerSet.None, false);

            void Operate(bool isDxc)
            {
                operated |= HlslCompilerSet.Fxc | (isDxc && !isFolded ? HlslCompilerSet.Dxc : HlslCompilerSet.None);
                isFolded |= !isDxc && !operated.HasFlag(HlslCompilerSet.Dxc);
            }
        }

        /// <summary>ほかの引数が、どれも定数でなく、不定の値を持つ変数を使用しないか。</summary>
        private bool AreVariables(InvocationExpressionSyntax invocation, ShaderSyntaxNode argument)
            => invocation.ArgumentExpressions.Where(a => a != argument).All(a => scope.Constants.Evaluate(a) is null
                && !argument.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => Mentions(a, i.Name)));

        /// <summary>式を返すだけの利用者の関数が、仮引数の値を演算に使用して返す場合に、誤りにするコンパイラ。特定できない場合は <see langword="null"/>。</summary>
        private HlslCompilerSet? ClimbCallee(InvocationExpressionSyntax invocation, ShaderSyntaxNode argument, int depth)
        {
            int index = invocation.ArgumentExpressions.TakeWhile(a => a != argument).Count();

            if (scope.Compilation.ResolveCall(invocation, scope.Program).Declaration is not { Body.Statements: [ReturnStatementSyntax { Expression: { } returned } statement] } callee
                || callee.ParameterList.ElementAtOrDefault(index) is not { } parameter
                || parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
                || returned.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == parameter.Name).ToArray() is not [{ } use])
            {
                return null;
            }

            (ShaderSyntaxNode? user, HlslCompilerSet operated, _) = Climb(use, depth + 1);

            return user == statement ? operated : null;
        }

        /// <summary>文で変数に書き込んだ値が、その後に書き換えられずに出力されるか。</summary>
        /// <param name="statement">書き込む文。</param>
        /// <param name="name">書き込む変数。</param>
        /// <param name="value">変数の成分。<see langword="null"/> の場合は宣言から求める。</param>
        /// <param name="target">書き込み先の式。変数の全体の場合は <see langword="null"/>。</param>
        /// <param name="depth">値を受け渡した変数の数。</param>
        private bool IsOutputLater(StatementSyntax statement, string name, HlslComponent? value, ExpressionSyntax? target, int depth)
        {
            if (depth > MaxDepth || !IsUnique(name) || (value ?? Declared(name)) is not { } components || LeavesBody(statement))
            {
                return false;
            }

            (ImmutableArray<HlslComponent> stored, bool isExact) = target is null ? (components.Leaves, true) : components.Select(target, scope);

            if (!isExact)
            {
                return false;
            }

            ShaderSyntaxNode[] loops = [.. statement.Ancestors().OfType<ShaderSyntaxNode>().Where(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax)];

            foreach (HlslWrite write in _writes.Where(w => HlslWrite.RootOf(w.Target)?.Name == name))
            {
                bool isLater = _order[write.Node] > _order[statement] && !write.Node.Ancestors().Contains(statement);
                bool keeps = write.Node is AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=" };

                if ((isLater || write.Node.Ancestors().Any(loops.Contains)) && !keeps && write.Node.Parent != statement
                    && components.Select(write.Target, scope).Leaves.Any(stored.Contains))
                {
                    return false;
                }
            }

            if (function.ParameterList.Any(p => p.Name == name))
            {
                return true;
            }

            // 書き込んだ成分の一部だけを使用する場合は、値を代入していない成分を使用しているとは限らない。
            return body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == name && _order[i] > _order[statement] && !i.Ancestors().Contains(statement)).Any(i =>
            {
                ExpressionSyntax access = AccessOf(i);
                (ImmutableArray<HlslComponent> read, bool isReadExact) = components.Select(access, scope);

                return isReadExact && stored.All(read.Contains)
                       && !IndexRangeAnalyzer.IsDead(i, scope.Constants, HlslConstantForm.Propagated)
                       && Climb(access).User is { } user && IsOutputBy(user, depth + 1);
            });
        }

        /// <summary>文を囲むブロックの続きに、本体の最後まで到達しない文が存在するか。</summary>
        private bool LeavesBody(StatementSyntax statement)
            => statement.Ancestors().TakeWhile(a => a != body).OfType<BlockStatementSyntax>()
                .Any(b => b.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or JumpStatementSyntax));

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
            => function.ParameterList.Count(p => p.Name == name) + body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Count(v => v.Name == name) == 1;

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
                   && ((invocation.TargetName == "step" && HaveSameTokens(arguments[0], arguments[1]))
                       || (invocation.TargetName == "pow" && arguments.Any(a => scope.Constants.Evaluate(a) is { Value: 0 })));
        }

        private static bool HaveSameTokens(ExpressionSyntax left, ExpressionSyntax right)
            => left.DescendantTokens().Select(t => t.Text).SequenceEqual(right.DescendantTokens().Select(t => t.Text));
    }
}
