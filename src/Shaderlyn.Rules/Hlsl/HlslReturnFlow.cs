using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>HLSL と Slang の関数の末尾に、値を返さずに到達できる構成の条件を求める。</summary>
/// <remarks>
/// 規則は DXC 1.10 と FXC 10.1 の実測に基づく。値が定数かどうかを特定できない条件は、到達しないものとして扱う (報告しない)。
/// FXC は、変数・仮引数・ループの値を展開してから判定するため、定数になりうる値の範囲が DXC より広い。
/// </remarks>
internal sealed class HlslReturnFlow(ShaderCompilation compilation, AnalyzedProgram program, HlslCompiler compiler)
{
    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
    private readonly HlslWriteTarget _variables = new(compilation, program);
    private ILookup<string, InvocationExpressionSyntax>? _calls;
    private ILookup<string, FunctionDeclarationSyntax>? _functions;
    private FrozenSet<string>? _writtenNames;

    /// <summary>条件の値の分類。</summary>
    private enum ConditionValue
    {
        /// <summary>実行時に決まる。</summary>
        Dynamic,

        /// <summary>常に真。</summary>
        True,

        /// <summary>常に偽。</summary>
        False,

        /// <summary>定数かもしれないが、値を特定できない。</summary>
        Unknown,
    }

    /// <summary>文の実行後に進む先と、そこへ進みうる構成の条件。</summary>
    /// <param name="Next">次の文へ進む条件。</param>
    /// <param name="Break">囲むループか switch を <c>break</c> で抜ける条件。</param>
    /// <param name="Continue">囲むループの次の繰り返しへ進む条件。</param>
    private readonly record struct Completion(SymbolCondition Next, SymbolCondition Break, SymbolCondition Continue)
    {
        public static Completion FallsThrough { get; } = new(SymbolCondition.Always, SymbolCondition.Never, SymbolCondition.Never);

        public static Completion Leaves { get; } = new(SymbolCondition.Never, SymbolCondition.Never, SymbolCondition.Never);

        public Completion Or(Completion other) => new(Next.Or(other.Next), Break.Or(other.Break), Continue.Or(other.Continue));

        public Completion And(Completion other) => new(Next.And(other.Next), Break.And(other.Break), Continue.And(other.Continue));
    }

    /// <summary>関数の末尾に、値を返さずに到達できる構成の条件を求める。</summary>
    /// <param name="body">関数の本体。</param>
    /// <param name="conditionOf">文が存在する構成の条件を返す関数。</param>
    /// <returns>条件。必ず値を返す場合は <see cref="SymbolCondition.Never"/>。</returns>
    public SymbolCondition ReachesEnd(BlockStatementSyntax body, Func<ShaderSyntaxNode, SymbolCondition> conditionOf)
        => body.Statements.Any(s => s is ReturnStatementSyntax && conditionOf(s).IsAlways)
            ? SymbolCondition.Never
            : Sequence(body.Statements, conditionOf).Next;

    private Completion Complete(StatementSyntax statement, Func<ShaderSyntaxNode, SymbolCondition> conditionOf)
    {
        SymbolCondition present = conditionOf(statement);

        if (present.IsNever)
        {
            return Completion.FallsThrough;
        }

        Completion completion = CompletePresent(statement, conditionOf);

        return present.IsAlways
            ? completion
            : new Completion(present.Negate().Or(present.And(completion.Next)), present.And(completion.Break), present.And(completion.Continue));
    }

    private Completion CompletePresent(StatementSyntax statement, Func<ShaderSyntaxNode, SymbolCondition> conditionOf)
    {
        switch (statement)
        {
            case ReturnStatementSyntax:
                return Completion.Leaves;

            case BlockStatementSyntax block:
                return Sequence(block.Statements, conditionOf);

            case IfStatementSyntax branch:
                Completion then = Complete(branch.ThenStatement, conditionOf);
                Completion otherwise = branch.ElseStatement is { } other ? Complete(other, conditionOf) : Completion.FallsThrough;

                // どちらの側も次の文へ進むだけなら、条件を評価しなくても結果は同じである。
                return then == otherwise
                    ? then
                    : Classify(branch.Condition) switch
                    {
                        ConditionValue.True => then,
                        ConditionValue.False => otherwise,
                        ConditionValue.Unknown => then.And(otherwise),
                        _ => then.Or(otherwise),
                    };

            case WhileStatementSyntax loop:
                return Loop(Complete(loop.Body, conditionOf), loop.Condition, runsFirst: false);

            case ForStatementSyntax loop:
                Completion repeated = Complete(loop.Body, conditionOf);

                // slangc は、開始の値が定数の for の 1 回目の条件を計算する。
                return Loop(repeated, loop.Condition, runsFirst: _binder.TypeSystem is SlangTypeSystem && repeated.Next.IsNever && repeated.Continue.IsNever);

            case DoWhileStatementSyntax loop:
                return Loop(Complete(loop.Body, conditionOf), loop.Condition, runsFirst: true);

            case SwitchStatementSyntax body:
                return Switch(body, conditionOf);

            case JumpStatementSyntax { Keyword.Text: "break" }:
                return new Completion(SymbolCondition.Never, SymbolCondition.Always, SymbolCondition.Never);

            case JumpStatementSyntax { Keyword.Text: "continue" }:
                return new Completion(SymbolCondition.Never, SymbolCondition.Never, SymbolCondition.Always);

            // discard の後も実行は続くものとして扱われる。
            case ExpressionStatementSyntax or LocalDeclarationStatementSyntax or EmptyStatementSyntax or JumpStatementSyntax or SwitchLabelStatementSyntax:
                return Completion.FallsThrough;

            // 構文の誤りから作られた文は判定しない。
            default:
                return Completion.Leaves;
        }
    }

    /// <summary>並んだ文を順に実行した結果を求める。switch のラベルには、直前の文からでなくても到達する。</summary>
    private Completion Sequence(ImmutableArray<StatementSyntax> statements, Func<ShaderSyntaxNode, SymbolCondition> conditionOf, bool isSwitch = false)
    {
        SymbolCondition reached = isSwitch ? SymbolCondition.Never : SymbolCondition.Always;
        SymbolCondition breaks = SymbolCondition.Never;
        SymbolCondition continues = SymbolCondition.Never;

        foreach (StatementSyntax statement in statements)
        {
            if (isSwitch && statement is SwitchLabelStatementSyntax)
            {
                reached = reached.Or(conditionOf(statement));
                continue;
            }

            if (reached.IsNever)
            {
                if (!isSwitch)
                {
                    break;
                }

                continue;
            }

            Completion completion = Complete(statement, conditionOf);
            breaks = breaks.Or(reached.And(completion.Break));
            continues = continues.Or(reached.And(completion.Continue));
            reached = reached.And(completion.Next);
        }

        return new Completion(reached, breaks, continues);
    }

    private Completion Loop(Completion body, ExpressionSyntax? condition, bool runsFirst)
    {
        SymbolCondition repeats = body.Next.Or(body.Continue);
        ConditionValue value = condition is null ? ConditionValue.True : Classify(condition);

        SymbolCondition ends = value switch
        {
            ConditionValue.True => SymbolCondition.Never,
            ConditionValue.False or ConditionValue.Dynamic => runsFirst ? repeats : SymbolCondition.Always,

            // FXC は回数の決まるループを展開するため、本体の末尾へ進める場合だけループの後へ進む。
            _ => compiler == HlslCompiler.Fxc ? repeats : SymbolCondition.Never,
        };

        return new Completion(ends.Or(body.Break), SymbolCondition.Never, SymbolCondition.Never);
    }

    private Completion Switch(SwitchStatementSyntax statement, Func<ShaderSyntaxNode, SymbolCondition> conditionOf)
    {
        if (Classify(statement.Expression) != ConditionValue.Dynamic)
        {
            return Completion.Leaves;
        }

        Completion sections = Sequence(statement.Statements, conditionOf, isSwitch: true);
        SymbolCondition hasDefault = SymbolCondition.Never;

        foreach (SwitchLabelStatementSyntax label in statement.Statements.OfType<SwitchLabelStatementSyntax>().Where(l => l.Value is null))
        {
            hasDefault = hasDefault.Or(conditionOf(label));
        }

        // enum と bool の switch は、すべての値の case を持つ場合に default がなくても値を返す。Slang の enum は対象外。
        SymbolCondition skipped = CoversEveryValue(statement.Expression) ? SymbolCondition.Never : hasDefault.Negate();
        return new Completion(sections.Next.Or(sections.Break).Or(skipped), SymbolCondition.Never, sections.Continue);
    }

    private bool CoversEveryValue(ExpressionSyntax value)
        => _binder.GetEvaluatorFor(value).Evaluate(value) is not { } type
           || (!compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
               ? !(_binder.TypeSystem is SlangTypeSystem && _binder.TryGetEnum(type, out _))
               : shape.BaseName == "bool");

    private ConditionValue Classify(ExpressionSyntax condition)
    {
        if (Evaluate(condition, depth: 0) is { } value)
        {
            return value != 0 ? ConditionValue.True : ConditionValue.False;
        }

        return IsDynamic(condition, depth: 0) ? ConditionValue.Dynamic : ConditionValue.Unknown;
    }

    /// <summary>定数の式の値を求める。</summary>
    /// <returns>値 (真偽値は 0 と 1)。定数でないか、特定できない場合は <see langword="null"/>。</returns>
    private double? Evaluate(ExpressionSyntax expression, int depth)
    {
        if (depth > 32)
        {
            return null;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Evaluate(parenthesized.Expression, depth + 1);

            case LiteralExpressionSyntax literal:
                return literal.Token.Text switch
                {
                    "true" => 1,
                    "false" => 0,
                    string text => ParseNumber(text),
                };

            case IdentifierExpressionSyntax { Name: "true" }:
                return 1;

            case IdentifierExpressionSyntax { Name: "false" }:
                return 0;

            case IdentifierExpressionSyntax identifier:
                return _binder.ResolveName(identifier) is { Candidates: [{ Type.IsArray: false } candidate] } resolved
                       && candidate.Declarator is VariableDeclaratorSyntax { Initializer: { } initializer, Parent: VariableDeclarationSyntax declaration }
                       && declaration.HasModifier("const")
                       && (resolved.Kind == DeclaredNameKind.Local || declaration.HasModifier("static"))
                       && compilation.TypeSystem.TryDescribeNumeric(candidate.Type.TypeName, out ShaderNumericShape shape)
                       && shape.Kind == ShaderNumericKind.Scalar
                       && Evaluate(initializer, depth + 1) is { } value
                    ? Convert(value, shape.BaseName)
                    : null;

            case PrefixUnaryExpressionSyntax unary when Evaluate(unary.Operand, depth + 1) is { } operand:
                return unary.OperatorToken.Text switch
                {
                    "!" => operand == 0 ? 1 : 0,
                    "-" => -operand,
                    "+" => operand,
                    _ => null,
                };

            case BinaryExpressionSyntax binary:
                return EvaluateBinary(binary.OperatorToken.Text, Evaluate(binary.Left, depth + 1), Evaluate(binary.Right, depth + 1));

            default:
                return null;
        }
    }

    private static double? EvaluateBinary(string symbol, double? left, double? right)
    {
        // 片方だけで結果が決まる論理演算は、もう片方が実行時の値でも定数として扱われる。
        if (symbol == "||" && (left is not (null or 0) || right is not (null or 0)))
        {
            return 1;
        }

        if (symbol == "&&" && (left == 0 || right == 0))
        {
            return 0;
        }

        return (left, right) is not ({ } a, { } b)
            ? null
            : symbol switch
            {
                "||" => 0,
                "&&" => 1,
                "==" => a == b ? 1 : 0,
                "!=" => a != b ? 1 : 0,
                "<" => a < b ? 1 : 0,
                ">" => a > b ? 1 : 0,
                "<=" => a <= b ? 1 : 0,
                ">=" => a >= b ? 1 : 0,
                "+" => a + b,
                "-" => a - b,
                "*" => a * b,
                _ => null,
            };
    }

    private static double? Convert(double value, string type) => type switch
    {
        "bool" => value != 0 ? 1 : 0,
        "float" or "half" or "double" => value,
        "int" or "uint" => Math.Truncate(value),
        _ => null,
    };

    private static double? ParseNumber(string text)
    {
        string digits = text.TrimEnd('u', 'U', 'l', 'L');

        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(digits.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long hexadecimal) ? hexadecimal : null;
        }

        // 0 で始まる整数は 8 進数になるため扱わない。
        return digits is ['0', >= '0' and <= '9', ..]
            ? null
            : double.TryParse(digits.TrimEnd('f', 'F', 'h', 'H'), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : null;
    }

    /// <summary>式の値が、実行時に決まると言い切れるか。</summary>
    private bool IsDynamic(ExpressionSyntax expression, int depth)
    {
        if (compiler == HlslCompiler.Dxc)
        {
            return _variables.DependsOnVariable(expression)
                   || expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(call => call.Target is IdentifierExpressionSyntax callee && FunctionsNamed(callee.Name).Any());
        }

        return depth < 8 && expression.DescendantNodesAndSelf().Any(node => node switch
        {
            IdentifierExpressionSyntax identifier => IsDynamicName(identifier, depth + 1),
            InvocationExpressionSyntax { Target: IdentifierExpressionSyntax callee } => FunctionsNamed(callee.Name).Any(ReadsExternalValue),
            _ => false,
        });
    }

    /// <summary>FXC が定数に展開できない変数か。</summary>
    private bool IsDynamicName(IdentifierExpressionSyntax identifier, int depth)
    {
        if (_binder.ResolveName(identifier) is not { Candidates: [{ } candidate] } resolved)
        {
            return false;
        }

        switch (candidate.Declarator)
        {
            case ParameterSyntax parameter when parameter.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function:
                // すべての呼び出しが定数を渡す仮引数は、FXC が値を展開する。
                int index = function.ParameterList.TakeWhile(p => !ReferenceEquals(p, parameter)).Count();
                InvocationExpressionSyntax[] calls = [.. (_calls ??= FindCalls())[function.Name]];
                return calls.Length == 0
                       || calls.Any(call => call.ArgumentExpressions.ElementAtOrDefault(index) is { } argument && argument.DescendantNodesAndSelf().Any(n => n is IdentifierExpressionSyntax or InvocationExpressionSyntax));

            case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } declarator:
                if (resolved.Kind == DeclaredNameKind.Global)
                {
                    return declaration.HasModifier("static")
                        ? !declaration.HasModifier("const") && (_writtenNames ??= FindWrittenNames()).Contains(declarator.Name)
                        : !declaration.HasModifier("const") || declarator.Initializer is null;
                }

                if (declarator.Initializer is { } initializer && IsDynamic(initializer, depth))
                {
                    return true;
                }

                return declarator.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } owner
                       && owner.DescendantNodesAndSelf().Any(node => node switch
                       {
                           AssignmentExpressionSyntax assignment => RootName(assignment.Left) == declarator.Name && IsDynamic(assignment.Right, depth),
                           InvocationExpressionSyntax call => call.ArgumentExpressions.Any(a => RootName(a) == declarator.Name) && call.ArgumentExpressions.Any(a => RootName(a) != declarator.Name && IsDynamic(a, depth)),
                           _ => false,
                       });

            default:
                return false;
        }
    }

    /// <summary>関数の本体が、関数の外の書き換えられる変数やリソースを参照するか。</summary>
    private bool ReadsExternalValue(FunctionDeclarationSyntax function)
        => function.Body is { } body && body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(identifier =>
            _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator.Parent: VariableDeclarationSyntax declaration }] }
            && !declaration.HasModifier("const") && !declaration.HasModifier("static"));

    private IEnumerable<FunctionDeclarationSyntax> FunctionsNamed(string name)
        => (_functions ??= EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).ToLookup(f => f.Name, StringComparer.Ordinal))[name];

    private ILookup<string, InvocationExpressionSyntax> FindCalls()
        => program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .ToLookup(call => call.Target switch
            {
                IdentifierExpressionSyntax callee => callee.Name,
                MemberAccessExpressionSyntax member => member.Name,
                _ => string.Empty,
            }, StringComparer.Ordinal);

    private FrozenSet<string> FindWrittenNames()
        => program.Tree.Root.DescendantNodesAndSelf()
            .SelectMany(node => node switch
            {
                AssignmentExpressionSyntax assignment => [RootName(assignment.Left)],
                InvocationExpressionSyntax call => call.ArgumentExpressions.Select(RootName),
                PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } unary => [RootName(unary.Operand)],
                PostfixUnaryExpressionSyntax postfix => [RootName(postfix.Operand)],
                _ => Enumerable.Empty<string?>(),
            })
            .OfType<string>()
            .ToFrozenSet(StringComparer.Ordinal);

    private static string? RootName(SyntaxNode expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => RootName(parenthesized.Expression),
        IdentifierExpressionSyntax identifier => identifier.Name,
        MemberAccessExpressionSyntax member => RootName(member.Target),
        ElementAccessExpressionSyntax element => RootName(element.Target),
        _ => null,
    };
}
