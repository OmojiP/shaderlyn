using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>出力するコードに残る式で使用する変数を求める。</summary>
internal sealed class HlslConsumedVariables(ShaderCompilation compilation, AnalyzedProgram program)
{
    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
    private readonly HlslAggregateTypes _types = new(compilation, program);
    private readonly ConditionMap _conditions = compilation.GetConditionMap();

    private Dictionary<VariableDeclaratorSyntax, List<ExpressionSyntax>>? _uses;

    /// <summary>エントリポイントから到達する関数で、変数の値を使用しているか。</summary>
    public bool Contains(VariableDeclaratorSyntax variable) => Uses.ContainsKey(variable);

    /// <summary>変数の値を使用する式。</summary>
    public IReadOnlyList<ExpressionSyntax> UsesOf(VariableDeclaratorSyntax variable) => Uses.GetValueOrDefault(variable) ?? [];

    /// <summary>エントリポイントから到達する関数の、削除されない式で使用する変数。</summary>
    private Dictionary<VariableDeclaratorSyntax, List<ExpressionSyntax>> Uses
    {
        get
        {
            if (_uses is not null)
            {
                return _uses;
            }

            _uses = new(ReferenceEqualityComparer.Instance);
            HlslConstantEvaluator constants = new(compilation, program, _types);

            foreach (FunctionDeclarationSyntax function in compilation.GetReachableFunctions(program) ?? [])
            {
                if (function.Body is not { } body)
                {
                    continue;
                }

                foreach (ExpressionSyntax use in body.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
                {
                    if (DeclaratorOf(use) is { } variable
                        && (IsConsumed(use, body) || IsStaticMemberWrite(use, variable))
                        && _conditions.GetCondition(use).Equals(_conditions.GetCondition(function))
                        && !StageRestrictedFeatureAnalyzer.MayBeRemoved(use, body, constants))
                    {
                        if (!_uses.TryGetValue(variable, out List<ExpressionSyntax>? uses))
                        {
                            _uses.Add(variable, uses = []);
                        }

                        uses.Add(use);
                    }
                }
            }

            return _uses;
        }
    }

    /// <summary>式が指す変数。<c>S::x</c>・<c>s.x</c> と、メソッドの中の <c>x</c> は、構造体の静的なメンバーを指すことがある。</summary>
    private VariableDeclaratorSyntax? DeclaratorOf(ExpressionSyntax use) => use switch
    {
        IdentifierExpressionSyntax identifier => _binder.ResolveName(identifier).Candidates switch
        {
            [{ Declarator: VariableDeclaratorSyntax variable }] => variable,
            [] => StaticMember(identifier.FirstAncestorOrDefault<StructDeclarationSyntax>()?.Name, identifier.Name),
            _ => null,
        },
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax type } member
            => StaticMember(type.Name, member.Name),
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member => _types.TypeOf(member.Target) is { IsArray: false } owner ? StaticMember(owner.Name, member.Name) : null,
        _ => null,
    };

    private VariableDeclaratorSyntax? StaticMember(string? type, string name)
        => program.Structs.Where(s => s.Name == type).ToArray() is [var structure]
            ? structure.Fields.Where(f => f.HasModifier("static")).SelectMany(f => f.Variables).FirstOrDefault(v => v.Name == name)
            : null;

    /// <summary>静的なメンバーへの代入か。DXC は、値を参照しない場合も代入を取り除かない。</summary>
    private static bool IsStaticMemberWrite(ExpressionSyntax use, VariableDeclaratorSyntax variable)
        => use.Parent is AssignmentExpressionSyntax assignment && assignment.Left == use && variable.Parent?.Parent is StructDeclarationSyntax;

    /// <summary>読み取った値を、戻り値か、別の場所で参照する変数の計算に使用しているか。</summary>
    private bool IsConsumed(ExpressionSyntax use, BlockStatementSyntax body)
    {
        for (SyntaxNode child = use; !ReferenceEquals(child, body) && child.Parent is { } parent; child = parent)
        {
            switch (parent)
            {
                // 利用者の関数は、引数を使用しない場合がある。
                case InvocationExpressionSyntax { TargetName: { } called } when !compilation.GetFunctionDeclarations(called, program).IsDefaultOrEmpty:
                    return false;

                // 0 を掛けた値は、最適化で定数になる。
                case BinaryExpressionSyntax { OperatorToken.Text: "*" } product when new[] { product.Left, product.Right }.Any(o => o is LiteralExpressionSyntax zero && zero.DescendantTokens().First().Text.All(c => c is '0' or '.' or 'f')):
                    return false;

                case ReturnStatementSyntax:
                    return true;

                case AssignmentExpressionSyntax assignment:
                    ExpressionSyntax target = assignment.Left;

                    while (target is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
                    {
                        target = target is MemberAccessExpressionSyntax member ? member.Target : ((ElementAccessExpressionSyntax)target).Target;
                    }

                    return target is IdentifierExpressionSyntax written
                           && (IsReadAfter(written.Name, assignment)
                               || (_binder.ResolveName(written).Candidates is [{ Type.TypeName: { } type }] && type.StartsWith("RW", StringComparison.Ordinal)));

                case VariableDeclaratorSyntax variable:
                    return IsReadAfter(variable.Name, variable);
            }
        }

        return false;

        // 後の文で、値を上書きせずに参照しているか。
        bool IsReadAfter(string name, SyntaxNode definition)
        {
            IdentifierExpressionSyntax? next = body.DescendantNodesAndSelf().SkipWhile(n => !ReferenceEquals(n, definition))
                .OfType<IdentifierExpressionSyntax>().FirstOrDefault(i => i.Name == name && !i.Ancestors().Contains(definition));
            return next is not null && next.Ancestors().OfType<ReturnStatementSyntax>().Any();
        }
    }
}
