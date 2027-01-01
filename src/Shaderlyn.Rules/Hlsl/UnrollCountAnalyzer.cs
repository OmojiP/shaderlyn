using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Rules;

/// <summary>回数を特定できないため、<c>[unroll]</c> で展開できないループを報告する (HL0604)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、条件・本体・呼び出し方の組をコンパイルした結果に基づく。</remarks>
internal sealed class UnrollCountAnalyzer : HlslNodeAnalyzer
{
    /// <summary>FXC が、回数を指定していないループを展開できる繰り返しの上限。</summary>
    private const int FxcMaxIterations = 1024;

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.UnknownUnrollCount;

    /// <inheritdoc/>
    protected override bool IsDxilOnly => true;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (HlslLoop.Create(node) is not { Condition: { } condition } loop
            || loop.Attributes.FirstOrDefault(a => a.Is("unroll")) is not { } unroll
            || !(unroll.ArgumentTokens.IsEmpty || unroll.ArgumentTokens is [{ Text: "0" }])
            || !loop.IsReached(scope)
            // FXC は、大文字を含む名前の属性を無視する。
            || (unroll.Name != "unroll" && !scope.Compilers.HasFlag(HlslCompilerSet.Dxc)))
        {
            return;
        }

        if (node is ForStatementSyntax counted && scope.Constants.Evaluate(condition) is null && IndexRangeAnalyzer.ValuesOf(counted, scope.Constants, FxcMaxIterations) is { } values)
        {
            if (values.Count >= FxcMaxIterations && !IndexRangeAnalyzer.HasJump(loop.Body))
            {
                scope.Report(node, unroll.NameToken, HlslCompilerSet.Fxc, $"ループの回数が {FxcMaxIterations} 回以上のため、[unroll] で展開できません。[unroll(n)] で回数を指定するか、[unroll] を削除してください");
            }

            return;
        }

        if (node is ForStatementSyntax inner && CounterOfKeptLoop(inner, condition, loop) is { } outer && !loop.Exits(scope).Any())
        {
            scope.Report(node, unroll.NameToken, HlslCompilerSet.Dxc, $"ループの回数が、展開されない外側のループの変数 '{outer}' で変わるため、[unroll] で展開できません。外側のループにも [unroll] を付けるか、[unroll(n)] で最大の回数を指定してください");
            return;
        }

        HlslRuntimeValues runtime = new(scope.Compilation, scope.Program, scope.Constants);
        List<(ShaderSyntaxNode Use, string Name)> sources = [];

        if (ClassifyCondition(condition, loop, runtime, sources, scope) is not { } rejecting || rejecting == HlslCompilerSet.None || AlwaysLeaves(loop.Body, scope))
        {
            return;
        }

        // FXC は、変数の値の上限を、囲む条件とループを抜ける条件からも求める。
        if (sources.Any(s => IsBounded(s.Use, s.Name)) || sources.Any(s => IsBounded(node, s.Name)) || loop.Exits(scope).Any(e => !IsRuntimeExit(e, loop, runtime, scope, [])))
        {
            rejecting &= HlslCompilerSet.Dxc;
        }

        // DXC は、HLSL 2016 以前では警告にする。
        if (scope.Program.Tree.Language is HlslLanguageOptions { Dialects.IsDefaultOrEmpty: false } language
            && language.Dialects.Where(d => d.Compiler == HlslCompiler.Dxc).All(d => d.LanguageVersion < HlslLanguageVersion.Hlsl2017))
        {
            rejecting &= HlslCompilerSet.Fxc;
        }

        // DXC は、変数の値を変えない空のループを取り除く。
        if (node is ForStatementSyntax { Body: BlockStatementSyntax { Statements.IsEmpty: true } } empty && !empty.Incrementors.Any(i => i.Node is not null))
        {
            rejecting &= HlslCompilerSet.Fxc;
        }

        string bound = string.Join("', '", sources.Select(s => s.Name).Distinct());
        scope.Report(node, unroll.NameToken, rejecting, $"ループの回数が '{bound}' の値で変わるため、[unroll] で展開できません。[unroll(n)] で最大の回数を指定するか、[unroll] を削除してください");
    }

    /// <summary>条件が比較する、<c>[unroll]</c> を付けていない外側のループの変数。</summary>
    private static string? CounterOfKeptLoop(ForStatementSyntax inner, ExpressionSyntax condition, HlslLoop loop)
    {
        if (condition is not BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=" } comparison || loop.DirectionOf(comparison.Left) != 1)
        {
            return null;
        }

        string? bound = comparison.Right switch
        {
            IdentifierExpressionSyntax identifier => identifier.Name,
            BinaryExpressionSyntax { OperatorToken.Text: "+", Left: IdentifierExpressionSyntax identifier, Right: LiteralExpressionSyntax } => identifier.Name,
            _ => null,
        };

        return inner.Ancestors().OfType<ForStatementSyntax>().Any(outer =>
                outer.Initializer is VariableDeclarationSyntax declaration
                && declaration.Variables.Any(v => v.Name == bound)
                && HlslLoop.Create(outer) is { } kept
                && kept.DirectionOf(comparison.Right is BinaryExpressionSyntax sum ? sum.Left : comparison.Right) != 0
                && !kept.Attributes.Any(a => a.Is("unroll")))
            ? bound
            : null;
    }

    /// <summary>ループの条件が、実行時の値で決まるか。</summary>
    private static HlslCompilerSet? ClassifyCondition(ExpressionSyntax condition, HlslLoop loop, HlslRuntimeValues runtime, List<(ShaderSyntaxNode Use, string Name)> sources, HlslNodeAnalyzer.Scope scope, bool negated = false)
    {
        switch (condition)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return ClassifyCondition(parenthesized.Expression, loop, runtime, sources, scope, negated);

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "!", Operand: ParenthesizedExpressionSyntax inner }:
                return ClassifyCondition(inner, loop, runtime, sources, scope, !negated);

            case BinaryExpressionSyntax { OperatorToken.Text: "<" or "<=" or ">" or ">=" or "!=" } comparison:
            {
                int direction = 0;
                HlslCompilerSet? left = runtime.Classify(comparison.Left, IsCounter, sources);
                bool hasCounter = direction != 0;
                HlslCompilerSet? right = runtime.Classify(comparison.Right, IsCounter, sources);

                if (left is not { } a || right is not { } b)
                {
                    return null;
                }

                if (direction == 0)
                {
                    return a == HlslCompilerSet.None ? b : b == HlslCompilerSet.None ? a : a & b;
                }

                // 変数の初期値か増分だけが実行時の値の場合も、回数は決まらない。
                HlslCompilerSet bound = a == HlslCompilerSet.None ? b : b == HlslCompilerSet.None ? a : a & b;

                if (bound == HlslCompilerSet.None)
                {
                    return ClassifyCounter(loop, runtime, sources);
                }

                // 1 回も繰り返さないことが分かる向きの比較では、展開できる。
                bool isUpper = (comparison.OperatorToken.Text is "<" or "<=") == (hasCounter != negated);

                if (comparison.OperatorToken.Text != "!=" && isUpper != (direction > 0))
                {
                    return null;
                }

                // FXC は、初期値と上限の差が定数の場合に、回数を特定できる。
                return ClassifyStart(loop, runtime, []) is not HlslCompilerSet.None ? bound & HlslCompilerSet.Dxc : bound;

                bool IsCounter(ExpressionSyntax expression)
                {
                    if (loop.DirectionOf(expression) is not (not 0 and var found))
                    {
                        return false;
                    }

                    direction = found;
                    return true;
                }
            }

            // 条件が常に真の場合は、ループを抜ける条件で回数が決まる。
            case var always when !negated && scope.Constants.Evaluate(always) is { Value: not 0 }:
                return loop.Exits(scope).ToArray() is { Length: > 0 } exits && exits.All(e => IsRuntimeExit(e, loop, runtime, scope, sources)) ? HlslCompilerSet.Both : null;

            default:
                return runtime.ClassifyFlag(condition, sources);
        }
    }

    /// <summary><c>for</c> の変数の初期値が、実行時の値で決まるか。</summary>
    private static HlslCompilerSet? ClassifyStart(HlslLoop loop, HlslRuntimeValues runtime, List<(ShaderSyntaxNode Use, string Name)> sources)
        => loop.Node is ForStatementSyntax { Initializer: VariableDeclarationSyntax declaration } && declaration.Variables.ToArray() is [{ Initializer: { } initializer }]
            ? runtime.Classify(initializer, static _ => false, sources)
            : HlslCompilerSet.None;

    /// <summary><c>for</c> の変数の初期値と増分が、実行時の値で決まるか。</summary>
    private static HlslCompilerSet? ClassifyCounter(HlslLoop loop, HlslRuntimeValues runtime, List<(ShaderSyntaxNode Use, string Name)> sources)
    {
        if (loop.Node is not ForStatementSyntax { Initializer: VariableDeclarationSyntax declaration, Incrementors: [{ Node: ExpressionSyntax incrementor }] }
            || declaration.Variables.ToArray() is not [{ Initializer: not null }])
        {
            return HlslCompilerSet.None;
        }

        HlslCompilerSet? start = ClassifyStart(loop, runtime, sources);
        HlslCompilerSet? step = incrementor is AssignmentExpressionSyntax assignment ? runtime.Classify(assignment.Right, static _ => false, sources) : HlslCompilerSet.None;
        HlslCompilerSet? both = start | step;

        // 本体で、変数に実行時の値を代入する場合も、回数は決まらない。
        return both != HlslCompilerSet.None ? both : loop.Body.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
            .Where(a => a.Left is IdentifierExpressionSyntax target && loop.DirectionOf(target) != 0)
            .Select(a => runtime.Classify(a.Right, static _ => false, sources))
            .FirstOrDefault(found => found is not null and not HlslCompilerSet.None, HlslCompilerSet.None);
    }

    /// <summary>本体の最後に到達する前に、必ずループを抜けるか。</summary>
    private static bool AlwaysLeaves(StatementSyntax statement, HlslNodeAnalyzer.Scope scope) => statement switch
    {
        ReturnStatementSyntax => true,
        JumpStatementSyntax jump => jump.Keyword.Text == "break",
        BlockStatementSyntax block => block.Statements.Any(s => AlwaysLeaves(s, scope)),
        IfStatementSyntax branch => scope.Constants.Evaluate(branch.Condition) is not null && AlwaysLeaves(branch.ThenStatement, scope),
        _ => false,
    };

    /// <summary>ループを抜ける文が、実行時の値の条件だけで実行されるか。</summary>
    private static bool IsRuntimeExit(StatementSyntax exit, HlslLoop loop, HlslRuntimeValues runtime, HlslNodeAnalyzer.Scope scope, List<(ShaderSyntaxNode Use, string Name)> sources)
    {
        return exit.Ancestors().TakeWhile(a => a != loop.Node).OfType<IfStatementSyntax>().Any(
            branch => scope.Constants.Evaluate(branch.Condition) is null
                      && (ClassifyExit(branch.Condition) is { } found ? found.HasFlag(HlslCompilerSet.Fxc) : runtime.ClassifyFlag(branch.Condition, sources) is not null));

        HlslCompilerSet? ClassifyExit(ExpressionSyntax condition) => condition switch
        {
            ParenthesizedExpressionSyntax parenthesized => ClassifyExit(parenthesized.Expression),
            BinaryExpressionSyntax { OperatorToken.Text: "==" or "!=" or "<" or "<=" or ">" or ">=" } comparison => runtime.Classify(comparison.Left, IsCounter, sources) | runtime.Classify(comparison.Right, IsCounter, sources),
            _ => null,
        };

        bool IsCounter(ExpressionSyntax expression) => loop.DirectionOf(expression) != 0;
    }

    /// <summary>囲む <c>if</c> の条件が、変数の値の上限を決める可能性があるか。</summary>
    private static bool IsBounded(ShaderSyntaxNode node, string name)
    {
        return node.Ancestors().OfType<IfStatementSyntax>().Any(branch => !node.Ancestors().Contains(branch.Condition) && Mentions(branch.Condition) && !IsLowerBound(branch.Condition));

        bool Mentions(ExpressionSyntax condition) => condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == name);

        bool IsLowerBound(ExpressionSyntax condition) => condition switch
        {
            ParenthesizedExpressionSyntax parenthesized => IsLowerBound(parenthesized.Expression),
            BinaryExpressionSyntax { OperatorToken.Text: ">" or ">=" or "!=" } comparison => Mentions(comparison.Left) && !Mentions(comparison.Right),
            _ => false,
        };
    }
}
