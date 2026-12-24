using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>値を代入していない変数を演算に使用し、その結果をエントリポイントが出力する場合に報告する (HL0391)。FXC だけが誤りにする。</summary>
/// <remarks>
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
            || !HlslCompilerSets.Of(scope.Program.Tree.Hlsl()).HasFlag(HlslCompilerSet.Fxc)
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
                if (variable.Initializer is null
                    && HlslComponent.Create(scope.Types.Declared(declaration.Type.Name, variable.AllArrayRanks), scope) is { } value
                    && checkedBody.FindOperand(variable.Name, value) is { } found)
                {
                    string subject = found.Missing.Length == 0 ? $"'{variable.Name}'" : $"'{variable.Name}' の '{found.Missing}'";
                    scope.Report(found.Identifier, found.Identifier.Identifier, HlslCompilerSet.Fxc, $"{subject} に値を代入せずに、演算に使用しています");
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
        public (IdentifierExpressionSyntax Identifier, string Missing)? FindOperand(string name, HlslComponent value)
        {
            if (!IsUnique(name))
            {
                return null;
            }

            foreach (IdentifierExpressionSyntax identifier in body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == name))
            {
                ExpressionSyntax access = AccessOf(identifier);
                (ImmutableArray<HlslComponent> read, bool isExact) = value.Select(access, scope);

                if (!isExact || IndexRangeAnalyzer.IsDead(identifier, scope.Constants, HlslConstantForm.Propagated))
                {
                    continue;
                }

                HashSet<HlslComponent> written = WrittenBefore(identifier, name, value);

                if (read.Any(c => !written.Contains(c)) && IsOutput(access, name, value))
                {
                    HashSet<HlslComponent> others = [.. value.Leaves.Where(c => written.Contains(c) || !read.Contains(c))];
                    return (identifier, value.FindUnwritten(others) ?? string.Empty);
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

                if (isEarlier || write.Node.Ancestors().Any(loops.Contains))
                {
                    written.UnionWith(value.Select(write.Target, scope).Leaves);
                }
            }

            return written;
        }

        /// <summary>値を演算に使用し、その結果を出力するか。</summary>
        private bool IsOutput(ExpressionSyntax access, string name, HlslComponent value)
        {
            // color.rgb += x は、color の値を使用する演算。
            if (access.Parent is AssignmentExpressionSyntax { OperatorToken.Text: not "=" } compound && compound.Left == access)
            {
                if (compound.Right.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == name))
                {
                    return false;
                }

                return compound.Parent is ExpressionStatementSyntax statement && IsOutputLater(statement, name, value, access, 0);
            }

            if (access.Parent is PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax)
            {
                return access.Parent.Parent is ExpressionStatementSyntax statement && IsOutputLater(statement, name, value, access, 0);
            }

            (ShaderSyntaxNode? user, bool isOperated) = Climb(access);

            return isOperated && user is not null && IsOutputBy(user, 0);
        }

        /// <summary>文か代入で使用した値を出力するか。</summary>
        private bool IsOutputBy(ShaderSyntaxNode user, int depth) => user switch
        {
            ReturnStatementSyntax => true,
            ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { TargetName: "clip" } } => true,
            IfStatementSyntax branch => branch.ThenStatement is JumpStatementSyntax or BlockStatementSyntax { Statements: [JumpStatementSyntax] }
                                        && branch.ThenStatement.DescendantTokens().Any(t => t.Text == "discard"),
            AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax statement } assignment
                => HlslWrite.RootOf(assignment.Left) is { } target && IsOutputLater(statement, target.Name, null, assignment.Left, depth),
            VariableDeclaratorSyntax { IsArray: false } variable when variable.Ancestors().OfType<LocalDeclarationStatementSyntax>().FirstOrDefault() is { } statement
                => IsOutputLater(statement, variable.Name, null, null, depth),
            _ => false,
        };

        /// <summary>結果を、値を捨てない式だけを通して使用する文か代入。</summary>
        private (ShaderSyntaxNode? User, bool IsOperated) Climb(ExpressionSyntax access)
        {
            bool isOperated = false;
            ShaderSyntaxNode child = access;

            while (child.Parent is ShaderSyntaxNode parent)
            {
                switch (parent)
                {
                    case ParenthesizedExpressionSyntax:
                        break;

                    case CastExpressionSyntax cast when scope.IsNumeric(cast.Type.Name):
                        break;

                    // x - x と x == x は、値に関係なく結果が決まる。
                    case BinaryExpressionSyntax binary when binary.OperatorToken.Text is "+" or "-" or "*" or "/" or "<" or ">" or "<=" or ">=" or "==" or "!=" or "&&" or "||"
                                                            && (binary.OperatorToken.Text is "+" or "*" or "/" || !HaveSameTokens(binary.Left, binary.Right))
                                                            && !(binary.OperatorToken.Text is "&&" or "||" && scope.Constants.Evaluate(binary.Left == child ? binary.Right : binary.Left) is not null):
                        isOperated = true;
                        break;

                    case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "!" }:
                        isOperated = true;
                        break;

                    case ConditionalExpressionSyntax conditional when scope.Constants.Evaluate(conditional.Condition) is null:
                        isOperated = true;
                        break;

                    case InvocationExpressionSyntax { TargetName: { } called } invocation when child != invocation.Target:
                        if (scope.IsNumeric(called))
                        {
                            break;
                        }

                        if (!HlslWrite.IsReadOnlyIntrinsic(called, scope) || HasFixedResult(invocation))
                        {
                            return (null, false);
                        }

                        isOperated = true;
                        break;

                    // 5 番目の引数は、読み取りの状態を受け取る出力。
                    case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Sample" or "SampleLevel", Target: IdentifierExpressionSyntax } } sample
                        when child != sample.Target && sample.ArgumentExpressions.Count() < 5:
                        isOperated = true;
                        break;

                    case IfStatementSyntax branch when branch.Condition != child:
                        return (null, false);

                    case ExpressionSyntax and not AssignmentExpressionSyntax:
                        return (null, false);

                    case AssignmentExpressionSyntax assignment when assignment.Left == child:
                        return (null, false);

                    default:
                        return (parent, isOperated);
                }

                child = parent;
            }

            return (null, false);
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
