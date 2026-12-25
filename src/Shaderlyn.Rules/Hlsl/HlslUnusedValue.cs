using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>式の値を使用しないことが明らかで、コンパイラが式を取り除くかを判定する。</summary>
/// <remarks>値が出力に影響すると言い切れる場合を探す <see cref="HlslValueUse"/> と異なり、判断できない式は使用するものとして扱う。</remarks>
/// <param name="constants">定数を評価する仕組み。</param>
/// <param name="program">対象の木。戻り値と <c>out</c> の仮引数の値は、呼び出し元での使用を調べる。</param>
internal sealed class HlslUnusedValue(HlslConstantEvaluator constants, AnalyzedProgram program)
{
    private readonly Lazy<ILookup<string, InvocationExpressionSyntax>> _calls = new(() => program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
        .Where(c => c.TargetName is not null).ToLookup(c => c.TargetName!, StringComparer.Ordinal));
    private readonly HashSet<ExpressionSyntax> _visiting = new(ReferenceEqualityComparer.Instance);

    /// <param name="value">値を求める式。</param>
    /// <param name="body">式を含む関数の本体。</param>
    public bool IsUnused(ExpressionSyntax value, BlockStatementSyntax body)
    {
        ExpressionSyntax node = value;

        while (true)
        {
            switch (node.Parent)
            {
                case ParenthesizedExpressionSyntax or CastExpressionSyntax or MemberAccessExpressionSyntax or PrefixUnaryExpressionSyntax:
                case InvocationExpressionSyntax { TargetName: { } name } when HlslValueUse.IsPureFunction(name):
                    break;

                case BinaryExpressionSyntax binary:
                    ExpressionSyntax other = ReferenceEquals(binary.Left, node) ? binary.Right : binary.Left;

                    if (binary.OperatorToken.Text == "*" && constants.Evaluate(other) is { Value: 0 })
                    {
                        return true;
                    }

                    break;

                case ExpressionStatementSyntax:
                    return true;

                case ReturnStatementSyntax:
                    return CallersOf(body) is { } callers && _visiting.Add(node) && Leave(node, callers.All(c => BodyOf(c) is { } caller && IsUnused(c, caller)));

                case VariableDeclaratorSyntax declarator when declarator.Ancestors().Contains(body):
                    return IsVariableUnused(declarator.Name, value, true, body);

                case AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax } assignment when ReferenceEquals(assignment.Right, node):
                    return IsStoredValueUnused(assignment.Left, value, body);

                default:
                    return false;
            }

            node = (ExpressionSyntax)node.Parent;
        }
    }

    /// <summary>局所変数か <c>out</c> の仮引数に代入した値を、この関数と呼び出し元が使用しないか。</summary>
    private bool IsStoredValueUnused(ExpressionSyntax target, ExpressionSyntax value, BlockStatementSyntax body)
    {
        if (HlslWrite.RootOf(target) is not { } root || target.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Any())
        {
            return false;
        }

        if (body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Name == root.Name && v.Parent is VariableDeclarationSyntax declaration && !declaration.HasModifier("static")))
        {
            return IsVariableUnused(root.Name, value, ReferenceEquals(root, target), body);
        }

        if (body.Parent is not FunctionDeclarationSyntax function
            || function.ParameterList.ToArray() is not { } parameters
            || Array.FindIndex(parameters, p => p.Name == root.Name) is not (>= 0 and var index)
            || !parameters[index].ModifierTokens.Concat(parameters[index].Type.ModifierTokens).Any(m => m.Text is "out" or "inout")
            || CallersOf(body) is not { } callers
            || !IsVariableUnused(root.Name, value, ReferenceEquals(root, target), body))
        {
            return false;
        }

        return callers.All(call => BodyOf(call) is { } caller
            && call.ArgumentExpressions.ElementAtOrDefault(index) is { } argument
            && IsStoredValueUnused(argument, argument, caller));
    }

    /// <summary>関数を呼び出す式。エントリポイントの場合と、呼び出しを特定できない場合は <see langword="null"/>。</summary>
    private InvocationExpressionSyntax[]? CallersOf(BlockStatementSyntax body)
        => body.Parent is FunctionDeclarationSyntax { Parent: CompilationUnitSyntax } function
           && program.EntryPoints.All(e => e.Name != function.Name)
           && function.Attributes.IsEmpty
           && !function.ModifierTokens.Any(m => m.Text == "export")
           && _calls.Value[function.Name].ToArray() is { Length: > 0 } callers
               ? callers
               : null;

    private static BlockStatementSyntax? BodyOf(ShaderSyntaxNode node)
        => node.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault()?.Body;

    private bool Leave(ExpressionSyntax node, bool result)
    {
        _visiting.Remove(node);
        return result;
    }

    /// <summary>変数に入れた値を、後の文が使用しないか。</summary>
    private bool IsVariableUnused(string name, ExpressionSyntax value, bool isWhole, BlockStatementSyntax body)
    {
        if (!_visiting.Add(value))
        {
            return true;
        }

        try
        {
            ShaderSyntaxNode[] nodes = [.. body.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>()];
            bool isInLoop = value.Ancestors().Any(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax);
            int start = isInLoop ? -1 : Array.FindIndex(nodes, n => ReferenceEquals(n, value));
            IdentifierExpressionSyntax[] references = [.. nodes.Skip(start + 1).OfType<IdentifierExpressionSyntax>().Where(i => i.Name == name)];

            // 次の参照が、必ず実行される代入の場合は、前の値を使用しない。
            if (isWhole && !isInLoop
                && references.FirstOrDefault() is { Parent: AssignmentExpressionSyntax { OperatorToken.Text: "=", Parent: ExpressionStatementSyntax overwriting } overwrite } target
                && ReferenceEquals(overwrite.Left, target)
                && value.Ancestors().Contains(overwriting.Parent)
                && !overwrite.Right.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == name))
            {
                return true;
            }

            return references.All(r => IsWriteTarget(r) || IsUnused(r, body));
        }
        finally
        {
            _visiting.Remove(value);
        }
    }

    private static bool IsWriteTarget(IdentifierExpressionSyntax identifier)
        => identifier.Ancestors().OfType<AssignmentExpressionSyntax>().FirstOrDefault() is { Parent: ExpressionStatementSyntax } assignment
           && ReferenceEquals(HlslWrite.RootOf(assignment.Left), identifier);
}
