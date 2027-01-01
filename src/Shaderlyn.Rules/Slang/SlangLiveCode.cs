using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>配列の要素の読み書きが、生成するコードに残るかを判定する。</summary>
/// <remarks>slangc は、呼び出されない関数、使用しない値の読み取り、実行されない場所を取り除いてから、添字の範囲を検査する (E30029)。</remarks>
internal sealed class SlangLiveCode
{
    private const int MaxDepth = 12;

    private static readonly ConditionalWeakTable<AnalyzedProgram, SlangLiveCode> Instances = [];

    private readonly ExpressionTypeBinder _binder;
    private readonly SlangConstants _constants;
    private readonly SlangExecutedCode _executed;
    private readonly ILookup<string, FunctionDeclarationSyntax> _functions;
    private readonly ILookup<string, InvocationExpressionSyntax> _calls;
    private readonly Dictionary<FunctionDeclarationSyntax, bool> _effects = new(ReferenceEqualityComparer.Instance);

    private SlangLiveCode(ShaderCompilation compilation, AnalyzedProgram program)
    {
        CompilationUnitSyntax root = program.Tree.Root;
        _binder = compilation.GetExpressionTypeBinder(program);
        _constants = SlangConstants.Of(root);
        _executed = new SlangExecutedCode(compilation, program);
        _functions = root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.IsDefinition).ToLookup(f => f.Name, StringComparer.Ordinal);
        _calls = root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => NameOf(c) is not null).ToLookup(c => NameOf(c)!, StringComparer.Ordinal);
    }

    /// <summary>値を追跡している呼び出し。関数の結果は、この呼び出しの結果としてだけ追跡する。</summary>
    private sealed record Frame(InvocationExpressionSyntax Call, Frame? Outer);

    /// <summary>範囲を超えた添字の重要度。</summary>
    /// <returns>生成するコードに残る場合はエラー、残ることを示せない場合は情報、実行されない場所の場合は <see langword="null"/>。</returns>
    public static DiagnosticSeverity? SeverityOf(ShaderCompilation compilation, AnalyzedProgram program, ElementAccessExpressionSyntax element)
    {
        SlangLiveCode code = Instances.GetValue(program, p => new SlangLiveCode(compilation, p));
        return code.IsNeverExecuted(element) ? null : code.IsUsed(element, isElement: true, isPart: false, null, 0) ? DiagnosticSeverity.Error : DiagnosticSeverity.Info;
    }

    /// <summary>情報として報告する場合に、メッセージに添える説明。</summary>
    public static string NoteOf(DiagnosticSeverity severity)
        => severity == DiagnosticSeverity.Info ? " (slangc は、値を使用する場合に誤りにします)" : string.Empty;

    private static string? NameOf(InvocationExpressionSyntax call)
        => SlangExecutedCode.CalleeName(call) ?? (call.Target as MemberAccessExpressionSyntax)?.Name;

    /// <summary>定数の条件で選択されない可能性がある場所か、<c>return</c> などの後の文か。</summary>
    private bool IsNeverExecuted(SyntaxNode node)
    {
        SyntaxNode child = node;

        for (SyntaxNode? parent = node.Parent; parent is not null and not FunctionDeclarationSyntax; child = parent, parent = parent.Parent)
        {
            if (parent switch
            {
                BlockStatementSyntax block => block.Statements.TakeWhile(s => s != child).Any(s => s is ReturnStatementSyntax or JumpStatementSyntax),
                IfStatementSyntax branch => child != branch.Condition && IsConstant(branch.Condition),
                SwitchStatementSyntax selection => child != selection.Expression && IsConstant(selection.Expression),
                WhileStatementSyntax loop => child != loop.Condition && loop.Condition is not LiteralExpressionSyntax { Token.Text: "true" or "1" } && IsConstant(loop.Condition),
                ConditionalExpressionSyntax conditional => child != conditional.Condition && IsConstant(conditional.Condition),
                BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken } logical => child == logical.Right && IsConstant(logical.Left),
                ForStatementSyntax loop => child != loop.Initializer && !MayIterate(loop),
                _ => false,
            })
            {
                return true;
            }
        }

        return false;
    }

    private bool IsConstant(ExpressionSyntax condition)
        => _constants.Evaluate(condition) is not null || condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().All(i => _binder.ResolveName(i).Candidates.IsDefaultOrEmpty);

    /// <summary>1 回以上繰り返す可能性があるか。変数の初期値と上限が定数の場合だけ判定する。</summary>
    private bool MayIterate(ForStatementSyntax loop)
    {
        if (loop.Condition is not { } condition)
        {
            return true;
        }

        if (condition is not BinaryExpressionSyntax { Left: IdentifierExpressionSyntax counter } comparison || _constants.Evaluate(comparison.Right) is not { } limit)
        {
            return !IsConstant(condition);
        }

        return loop.Initializer?.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Name == counter.Name)?.Initializer is { } initial
               && _constants.Evaluate(initial) is { } first
               && comparison.OperatorToken.Text switch
               {
                   "<" => first < limit,
                   "<=" => first <= limit,
                   ">" => first > limit,
                   ">=" => first >= limit,
                   "!=" => first != limit,
                   _ => false,
               };
    }

    /// <summary>関数がエントリポイントから実行され、呼び出しが取り除かれないか。</summary>
    private bool IsReached(FunctionDeclarationSyntax? function, Frame? frame, int depth)
    {
        if (function is null || depth > MaxDepth)
        {
            return false;
        }

        // export の関数は、エントリポイントから呼び出さなくても生成するコードに残る。
        if (_executed.IsEntry(function) || function.ModifierTokens.Any(t => t.Text == "export"))
        {
            return true;
        }

        return CallsOf(function, frame).Any(c => !IsNeverExecuted(c)
            && ((HasEffect(function, depth + 1) && IsReached(HlslConstantEvaluator.FunctionOf(c), frame?.Outer, depth + 1)) || IsUsed(c, isElement: false, isPart: false, frame?.Outer, depth + 1)));
    }

    /// <summary>関数を確実に呼び出す式。同じ名前の関数が複数ある場合は特定しない。</summary>
    private IEnumerable<InvocationExpressionSyntax> CallsOf(FunctionDeclarationSyntax function, Frame? frame)
        => _functions[function.Name].Count() != 1 ? [] : frame is not null ? [frame.Call] : _calls[function.Name];

    /// <summary>関数の本体が、資源か groupshared の変数を書き換えるか。</summary>
    private bool HasEffect(FunctionDeclarationSyntax function, int depth)
    {
        if (!_effects.TryGetValue(function, out bool effect))
        {
            _effects[function] = false;
            effect = function.Body is { } body && HasEffect(body, depth);
            _effects[function] = effect;
        }

        return effect;
    }

    private bool HasEffect(SyntaxNode code, int depth)
        => depth <= MaxDepth && code.DescendantNodesAndSelf().Any(n => n switch
        {
            AssignmentExpressionSyntax assignment => IsOutput(assignment.Left) && !IsNeverExecuted(assignment),
            InvocationExpressionSyntax call => (WritesMemory(call) || (_functions[NameOf(call) ?? string.Empty].ToArray() is [var callee] && HasEffect(callee, depth + 1))) && !IsNeverExecuted(call),
            _ => false,
        });

    /// <summary>資源への書き込みを行う、組み込みの関数とメソッドか。</summary>
    private bool WritesMemory(InvocationExpressionSyntax call)
        => NameOf(call) is { } name && !_functions.Contains(name)
           && (call.Target is MemberAccessExpressionSyntax
               ? name.StartsWith("Store", StringComparison.Ordinal) || name.StartsWith("Interlocked", StringComparison.Ordinal) || name is "Append"
               : name.StartsWith("Interlocked", StringComparison.Ordinal) && call.ArgumentExpressions.FirstOrDefault() is { } target && IsOutput(target));

    /// <summary>代入した値が、関数の外から参照できるか。</summary>
    private bool IsOutput(ExpressionSyntax target)
        => RootOf(target) is { } root && _binder.ResolveName(root) is { Candidates: [{ Declarator: var declarator }] } resolution
           && declarator switch
           {
               ParameterSyntax parameter => parameter.ModifierTokens.Any(t => t.Text is "out" or "inout") && parameter.Parent is FunctionDeclarationSyntax function && _executed.IsEntry(function),
               VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => resolution.Kind == DeclaredNameKind.Global && !declaration.HasModifier("static"),
               _ => false,
           };

    private static IdentifierExpressionSyntax? RootOf(ExpressionSyntax target)
    {
        while (true)
        {
            switch (target)
            {
                case IdentifierExpressionSyntax identifier:
                    return identifier;
                case ParenthesizedExpressionSyntax parenthesized:
                    target = parenthesized.Expression;
                    break;
                case MemberAccessExpressionSyntax member:
                    target = member.Target;
                    break;
                case ElementAccessExpressionSyntax element:
                    target = element.Target;
                    break;
                default:
                    return null;
            }
        }
    }

    /// <summary>値が、出力か、出力する文の条件に使用されるか。</summary>
    /// <param name="value">値の式。</param>
    /// <param name="isElement">範囲を検査する要素か。要素への書き込みは、配列を使用しなくても残る。</param>
    /// <param name="isPart">値が、ベクトルや配列の一部になっているか。その一部を参照する式は、どの部分を使用するかを特定できない。</param>
    /// <param name="frame">値を渡した呼び出し。</param>
    /// <param name="depth">たどった深さ。</param>
    private bool IsUsed(ExpressionSyntax value, bool isElement, bool isPart, Frame? frame, int depth)
    {
        if (depth > MaxDepth || IsNeverExecuted(value) || HlslConstantEvaluator.FunctionOf(value) is not { } function)
        {
            return false;
        }

        SyntaxNode child = value;

        for (SyntaxNode? parent = value.Parent; parent is not null; child = parent, parent = parent.Parent)
        {
            switch (parent)
            {
                case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" }:
                case PostfixUnaryExpressionSyntax:
                    return isElement && IsReached(function, frame, depth + 1);

                case ParenthesizedExpressionSyntax or CastExpressionSyntax or PrefixUnaryExpressionSyntax or BinaryExpressionSyntax or ConditionalExpressionSyntax:
                    break;

                case MemberAccessExpressionSyntax:
                    if (isPart)
                    {
                        return false;
                    }

                    break;

                case ElementAccessExpressionSyntax access:
                    if (isPart && child == access.Target)
                    {
                        return false;
                    }

                    break;

                case InitializerListExpressionSyntax:
                    isPart = true;
                    break;

                case AssignmentExpressionSyntax assignment when child == assignment.Left:
                    return isElement && IsReached(function, frame, depth + 1);

                case AssignmentExpressionSyntax assignment:
                    return IsOutput(assignment.Left)
                        ? IsReached(function, frame, depth + 1)
                        : RootOf(assignment.Left) is { } target && IsVariableUsed(target.Name, function, isPart || target != assignment.Left, frame, depth + 1);

                case VariableDeclaratorSyntax variable:
                    return IsVariableUsed(variable.Name, function, isPart, frame, depth + 1);

                case ReturnStatementSyntax:
                    return _executed.IsEntry(function) || function.ModifierTokens.Any(t => t.Text == "export") || CallsOf(function, frame).Any(c => IsUsed(c, isElement: false, isPart, frame?.Outer, depth + 1));

                case IfStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or ForStatementSyntax or SwitchStatementSyntax:
                    return HasEffect(parent, depth + 1) && IsReached(function, frame, depth + 1);

                case InvocationExpressionSyntax call when child == call.Target:
                    break;

                case InvocationExpressionSyntax call:
                    if (WritesMemory(call))
                    {
                        return IsReached(function, frame, depth + 1);
                    }

                    if (NameOf(call) is not { } name || _functions[name].ToArray() is not { } callees)
                    {
                        return false;
                    }

                    if (callees.Length > 0)
                    {
                        return IsArgumentUsed(call, (ExpressionSyntax)child, callees, isElement, isPart, frame, depth);
                    }

                    if (name is "GetDimensions")
                    {
                        return false;
                    }

                    // float2(x, 1) は、x を結果の一部にする。
                    isPart |= _binder.TypeSystem.TryDescribeNumeric(name, out Semantics.Symbols.ShaderNumericShape shape) && shape.Kind != Semantics.Symbols.ShaderNumericKind.Scalar;
                    break;

                default:
                    return false;
            }
        }

        return false;
    }

    private bool IsArgumentUsed(InvocationExpressionSyntax call, ExpressionSyntax argument, FunctionDeclarationSyntax[] callees, bool isElement, bool isPart, Frame? frame, int depth)
    {
        int index = call.ArgumentExpressions.TakeWhile(a => a != argument).Count();

        if (callees is not [var callee] || callee.ParameterList.ElementAtOrDefault(index) is not { } parameter)
        {
            return false;
        }

        return parameter.ModifierTokens.Any(t => t.Text is "out" or "inout")
            ? isElement && IsReached(HlslConstantEvaluator.FunctionOf(call), frame, depth + 1)
            : IsVariableUsed(parameter.Name, callee, isPart, new Frame(call, frame), depth + 1);
    }

    /// <summary>変数の値が使用されるか。値を設定する場所が複数ある変数は、どの値を参照するかを特定できない。</summary>
    private bool IsVariableUsed(string name, FunctionDeclarationSyntax function, bool isPart, Frame? frame, int depth)
    {
        if (depth > MaxDepth || function.Body is not { } body)
        {
            return false;
        }

        int declarations = function.ParameterList.Count(p => p.Name == name);
        int values = declarations;
        List<IdentifierExpressionSyntax> reads = [];

        foreach (SyntaxNode node in body.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case VariableDeclaratorSyntax variable when variable.Name == name:
                    declarations++;
                    values += variable.Initializer is null ? 0 : 1;
                    break;

                case IdentifierExpressionSyntax identifier when identifier.Name == name && !(identifier.Parent is MemberAccessExpressionSyntax member && member.Target != identifier):
                    if (IsWritten(identifier))
                    {
                        values++;
                    }
                    else
                    {
                        reads.Add(identifier);
                    }

                    break;
            }
        }

        return declarations == 1 && values == 1 && reads.Any(r => IsUsed(r, isElement: false, isPart, frame, depth + 1));
    }

    private bool IsWritten(IdentifierExpressionSyntax identifier)
    {
        SyntaxNode child = identifier;
        SyntaxNode? parent = identifier.Parent;

        while (parent is ParenthesizedExpressionSyntax or MemberAccessExpressionSyntax || (parent is ElementAccessExpressionSyntax access && access.Target == child))
        {
            child = parent;
            parent = parent.Parent;
        }

        return parent switch
        {
            AssignmentExpressionSyntax assignment => assignment.Left == child,
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax => true,
            InvocationExpressionSyntax call when call.Target == child => child is MemberAccessExpressionSyntax { Name: var method } && _functions.Contains(method),
            InvocationExpressionSyntax call => NameOf(call) is not { } name || name is "GetDimensions" or "sincos" or "modf" or "frexp" || name.StartsWith("Interlocked", StringComparison.Ordinal)
                || _functions[name].Any(f => f.ParameterList.Any(p => p.ModifierTokens.Any(t => t.Text is "out" or "inout"))),
            _ => false,
        };
    }
}
