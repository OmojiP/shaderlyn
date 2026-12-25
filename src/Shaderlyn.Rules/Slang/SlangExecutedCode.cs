using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>コードが、エントリポイントから確実に実行され、最適化で取り除かれないかを判定する。</summary>
/// <remarks>slangc は、生成するコードに含まれない部分を検査しない。含まれることを示せない場合は <see langword="false"/> にする。</remarks>
internal sealed class SlangExecutedCode
{
    private readonly ExpressionTypeBinder _binder;
    private readonly HashSet<FunctionDeclarationSyntax> _entries;
    private readonly ILookup<string, FunctionDeclarationSyntax> _functions;
    private readonly ILookup<string, InvocationExpressionSyntax> _calls;

    public SlangExecutedCode(ShaderCompilation compilation, AnalyzedProgram program)
    {
        CompilationUnitSyntax root = program.Tree.Root;
        FunctionDeclarationSyntax[] functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.IsDefinition)];
        _binder = compilation.GetExpressionTypeBinder(program);
        _functions = functions.ToLookup(f => f.Name);
        _calls = root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => c.Target is IdentifierExpressionSyntax).ToLookup(c => c.TargetName!);
        _entries = [.. StageRestrictedFeatureAnalyzer.Entries(program, [.. EntryPointAnalyzer.EnumerateFunctions(root.Declarations).Where(f => f.IsDefinition)]).Select(e => e.Function)];
    }

    /// <summary>関数がエントリポイントか。</summary>
    public bool IsEntry(FunctionDeclarationSyntax function) => _entries.Contains(function);

    /// <summary>ノードが確実に実行されるか。</summary>
    public bool IsExecuted(ShaderSyntaxNode node) => IsExecuted(node, 0);

    private bool IsExecuted(ShaderSyntaxNode node, int depth)
    {
        SyntaxNode child = node;

        for (SyntaxNode? parent = node.Parent; parent is not null; child = parent, parent = parent.Parent)
        {
            switch (parent)
            {
                case BlockStatementSyntax block:
                    if (block.Statements.TakeWhile(s => s != child).SelectMany(s => s.DescendantNodesAndSelf())
                        .Any(n => n is ReturnStatementSyntax or JumpStatementSyntax or IncompleteStatementSyntax))
                    {
                        return false;
                    }

                    break;

                case IfStatementSyntax branch when child != branch.Condition && !DependsOnInput(branch.Condition):
                case StatementSyntax and not (IfStatementSyntax or ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax):
                case ConditionalExpressionSyntax:
                case BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken }:
                    return false;

                case FunctionDeclarationSyntax function:
                    return _entries.Contains(function)
                        || (depth < 8
                            && function.Parent is CompilationUnitSyntax
                            && _functions[function.Name].Count() == 1
                            && function.GenericParameterTokens.IsDefaultOrEmpty
                            && _calls[function.Name].Any(c => IsExecuted(c, depth + 1)));
            }
        }

        return false;
    }

    /// <summary>条件が、エントリポイントの入力と定数との 1 つの比較か。</summary>
    private bool DependsOnInput(ExpressionSyntax condition)
        => condition is BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.EqualsEqualsToken } comparison
           && IsInput(comparison.Left)
           && comparison.Right is LiteralExpressionSyntax { Token.Text: not "0" and not "0u" } or IdentifierExpressionSyntax;

    private bool IsInput(ExpressionSyntax value)
        => (value is MemberAccessExpressionSyntax member ? member.Target : value) is IdentifierExpressionSyntax identifier
           && _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: ParameterSyntax { Parent: FunctionDeclarationSyntax function } }] }
           && _entries.Contains(function);
}
