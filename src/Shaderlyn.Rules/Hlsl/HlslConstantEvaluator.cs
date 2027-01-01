using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>値を定数とみなすコンパイラの範囲。後ろのものほど狭い。</summary>
internal enum HlslConstantForm
{
    /// <summary>整数の定数式。DXC は、配列・ベクトル・行列のどの添字でも値を調べる。</summary>
    Integer,

    /// <summary>浮動小数を含む定数式。DXC は、ベクトルと行列の添字でだけ値を調べる。</summary>
    Floating,

    /// <summary>書き換えられていない変数の値。FXC だけが値を調べる。</summary>
    Propagated,
}

/// <summary>コンパイル時に決まる値。</summary>
/// <param name="Value">値。</param>
/// <param name="IsInteger">整数か <c>bool</c> の値か。</param>
/// <param name="Form">値を定数とみなすコンパイラの範囲。</param>
internal readonly record struct HlslConstant(double Value, bool IsInteger, HlslConstantForm Form);

/// <summary>スカラーの式の、コンパイル時に決まる値を求める。</summary>
/// <remarks>対象の式の形は、DXC 1.10 と FXC 10.1 の添字の検査の実測に基づく。</remarks>
internal sealed class HlslConstantEvaluator(ShaderCompilation compilation, AnalyzedProgram program, HlslAggregateTypes types)
{
    private const int MaxDepth = 32;

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
    private readonly Dictionary<ShaderSyntaxNode, HashSet<string>> _written = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AnalyzedProgram, ILookup<string, InvocationExpressionSyntax>> CallsByName = [];

    private readonly Dictionary<ParameterSyntax, HlslConstant?> _arguments = [];
    private ImmutableArray<EnumDeclarationSyntax>? _enumerations;

    /// <summary><c>abs</c> と <c>clamp</c> の結果を計算するか。</summary>
    public bool FoldsIntrinsics { get; init; } = !compilation.EmitsSpirv();

    /// <summary>ループの変数など、値を仮定する宣言。</summary>
    public Dictionary<ShaderSyntaxNode, double> Assumed { get; } = [];

    /// <summary>ジェネリックとテンプレートの仮引数に仮定する値。</summary>
    public ImmutableDictionary<string, double> AssumedNames { get; set; } = ImmutableDictionary<string, double>.Empty;

    /// <summary>ジェネリックとテンプレートの仮引数に仮定する型。</summary>
    public ImmutableDictionary<string, HlslValueType> AssumedTypes { get; set; } = ImmutableDictionary<string, HlslValueType>.Empty;

    /// <summary>ベクトルの成分と配列の要素の値を、初期化子から求めるか。Slang の、定数を伝播したあとの検査で使用する。</summary>
    public bool ResolvesComponents { get; init; }

    /// <summary>式の値を求める。</summary>
    /// <returns>値。コンパイル時に決まらない場合は <see langword="null"/>。</returns>
    public HlslConstant? Evaluate(ExpressionSyntax expression) => Evaluate(expression, 0);

    private HlslConstant? Evaluate(ExpressionSyntax expression, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Evaluate(parenthesized.Expression, depth + 1);

            case LiteralExpressionSyntax { Token.Text: "true" } or IdentifierExpressionSyntax { Name: "true" }:
                return Integer(1);

            case LiteralExpressionSyntax { Token.Text: "false" } or IdentifierExpressionSyntax { Name: "false" }:
                return Integer(0);

            case LiteralExpressionSyntax literal:
                return types.LiteralOf(literal.Token) is { } value ? Integer(value)
                    : _binder.GetFloatingLiteral(literal.Token) is { } floating ? new HlslConstant(floating, false, HlslConstantForm.Floating)
                    : null;

            case IdentifierExpressionSyntax identifier:
                return Variable(identifier, depth);

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax type } member:
                return Member(type.Name, member.Name, depth);

            // Slang の列挙子は、E.A とも書ける。
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Target: IdentifierExpressionSyntax type } member
                when compilation.IsSlang && _binder.ResolveName(type).Candidates.IsDefaultOrEmpty:
                return Enumerator(member.Name, type.Name, depth);

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Name: [var component] } member when ResolvesComponents:
                return Component(member.Target, ComponentIndex(component), depth);

            case ElementAccessExpressionSyntax element when ResolvesComponents && Evaluate(element.Index, depth + 1) is { IsInteger: true, Value: >= 0 and < 65536 and var index }:
                return Component(element.Target, (int)index, depth);

            case PrefixUnaryExpressionSyntax unary when Evaluate(unary.Operand, depth + 1) is { } operand:
                return unary.OperatorToken.Text switch
                {
                    "+" => operand,
                    "-" => operand with { Value = -operand.Value },
                    "!" => new HlslConstant(operand.Value == 0 ? 1 : 0, true, operand.Form),
                    "~" when operand.IsInteger => operand with { Value = ~(long)operand.Value },
                    _ => null,
                };

            case BinaryExpressionSyntax binary when Evaluate(binary.Right, depth + 1) is { } right && Evaluate(binary.Left, depth + 1) is { } left:
                return Combine(binary.OperatorToken.Text, left, right);

            case ConditionalExpressionSyntax conditional
                when Evaluate(conditional.Condition, depth + 1) is { } condition
                    && Evaluate(condition.Value != 0 ? conditional.WhenTrue : conditional.WhenFalse, depth + 1) is { } chosen:
                return chosen with { Form = Max(chosen.Form, condition.Form) };

            case CastExpressionSyntax { Type: { ArrayRanks.IsEmpty: true } type } cast when Evaluate(cast.Operand, depth + 1) is { } operand:
                return Convert(operand, type.Name, literal: cast.Operand is LiteralExpressionSyntax);

            case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } invocation:
                return Call(name, [.. invocation.ArgumentExpressions], depth);

            default:
                return null;
        }
    }

    private HlslConstant? Call(string name, ExpressionSyntax[] arguments, int depth)
    {
        if (arguments is [{ } only] && IsScalar(name))
        {
            return Evaluate(only, depth + 1) is { } operand ? Convert(operand, name, literal: only is LiteralExpressionSyntax) : null;
        }

        if (name == "sizeof")
        {
            return arguments is not [{ } operand] ? null
                : (operand is IdentifierExpressionSyntax parameter && AssumedTypes.TryGetValue(parameter.Name, out HlslValueType assumed) ? types.SizeOf(assumed) : types.SizeOf(operand)) is { } size ? Integer(size)
                : null;
        }

        if (ReturnedBy(name) is { Body: { } body } function)
        {
            return Execute(body, depth + 1) is { Returned: { } returned } && Evaluate(returned, depth + 1) is { } result && Convert(result, function.ReturnType.Name, literal: false) is { } converted
                ? converted with { Form = HlslConstantForm.Propagated }
                : null;
        }

        // SPIR-V を出力する場合は、リソースの選択を調べる時点で計算しない。
        if (name is "abs" or "clamp" && FoldsIntrinsics && arguments.Length == (name == "abs" ? 1 : 3) && _binder.TypeSystem is HlslTypeSystem
            && compilation.GetFunctionDeclarations(name, program).IsDefaultOrEmpty
            && arguments.Select(a => Evaluate(a, depth + 1)).ToArray() is var operands && operands.All(o => o is not null))
        {
            double value = operands[0]!.Value.Value;
            return new HlslConstant(
                name == "abs" ? Math.Abs(value) : Math.Min(Math.Max(value, operands[1]!.Value.Value), operands[2]!.Value.Value),
                operands.All(o => o!.Value.IsInteger),
                HlslConstantForm.Propagated);
        }

        // DXC も、min と max は定数式として計算する。
        return name is "min" or "max"
            && arguments.Length == 2
            && compilation.GetFunctionDeclarations(name, program).IsDefaultOrEmpty
            && Evaluate(arguments[0], depth + 1) is { } first
            && Evaluate(arguments[1], depth + 1) is { } second
                ? new HlslConstant(
                    name == "min" ? Math.Min(first.Value, second.Value) : Math.Max(first.Value, second.Value),
                    first.IsInteger && second.IsInteger,
                    Max(first.Form, second.Form))
                : null;
    }

    /// <summary>スカラーを返す、<c>return</c>・<c>if</c>・<c>switch</c> だけの関数。</summary>
    private FunctionDeclarationSyntax? ReturnedBy(string name)
        => _binder.TypeSystem is HlslTypeSystem && compilation.GetFunctionDeclarations(name, program).Where(f => f.IsDefinition).ToArray() is [{ Body: { } body } function] && IsScalar(function.ReturnType.Name)
            && body.DescendantNodesAndSelf().OfType<StatementSyntax>().All(s => s is BlockStatementSyntax or ReturnStatementSyntax or IfStatementSyntax or SwitchStatementSyntax or SwitchLabelStatementSyntax or JumpStatementSyntax { Keyword.Text: "break" })
                ? function
                : null;

    /// <summary>文を実行した結果。条件の値を特定できない場合は <see langword="null"/>。</summary>
    private (ExpressionSyntax? Returned, bool IsBroken)? Execute(StatementSyntax? statement, int depth)
    {
        switch (statement)
        {
            case null:
            case SwitchLabelStatementSyntax:
                return (null, false);

            case ReturnStatementSyntax { Expression: { } value }:
                return (value, false);

            case JumpStatementSyntax { Keyword.Text: "break" }:
                return (null, true);

            case BlockStatementSyntax block:
                return ExecuteAll(block.Statements, depth);

            case IfStatementSyntax branch:
                return Evaluate(branch.Condition, depth + 1) is { } condition ? Execute(condition.Value != 0 ? branch.ThenStatement : branch.ElseStatement, depth + 1) : null;

            case SwitchStatementSyntax choice when Evaluate(choice.Expression, depth + 1) is { } selected:
                int start = -1;

                for (int i = 0; i < choice.Statements.Length; i++)
                {
                    if (choice.Statements[i] is not SwitchLabelStatementSyntax label)
                    {
                        continue;
                    }

                    if (label.Value is null)
                    {
                        start = start < 0 ? i : start;
                        continue;
                    }

                    if (Evaluate(label.Value, depth + 1) is not { } candidate)
                    {
                        return null;
                    }

                    if (candidate.Value == selected.Value)
                    {
                        start = i;
                        break;
                    }
                }

                return start < 0 ? (null, false) : ExecuteAll(choice.Statements.RemoveRange(0, start), depth) is { } run ? run with { IsBroken = false } : null;

            default:
                return null;
        }
    }

    private (ExpressionSyntax? Returned, bool IsBroken)? ExecuteAll(ImmutableArray<StatementSyntax> statements, int depth)
    {
        foreach (StatementSyntax statement in statements)
        {
            if (depth > MaxDepth || Execute(statement, depth + 1) is not { } result)
            {
                return null;
            }

            if (result.Returned is not null || result.IsBroken)
            {
                return result;
            }
        }

        return (null, false);
    }

    /// <summary>変数の値を、初期化子から求める。</summary>
    private HlslConstant? Variable(IdentifierExpressionSyntax identifier, int depth)
    {
        NameResolution resolved = _binder.ResolveName(identifier);

        if (resolved.Candidates.IsDefaultOrEmpty && AssumedNames.TryGetValue(identifier.Name, out double argument))
        {
            return new HlslConstant(argument, true, HlslConstantForm.Integer);
        }

        if (resolved.Kind == DeclaredNameKind.NotFound)
        {
            return Enumerator(identifier.Name, type: null, depth);
        }

        if (resolved.Candidates is not [{ } candidate])
        {
            return null;
        }

        if (Assumed.TryGetValue(candidate.Declarator, out double assumed))
        {
            return new HlslConstant(assumed, true, HlslConstantForm.Propagated);
        }

        if (candidate.Declarator is ParameterSyntax parameter)
        {
            return ArgumentOf(parameter, depth);
        }

        if (candidate.Declarator is not VariableDeclaratorSyntax { IsArray: false, Initializer: { } initializer, Parent: VariableDeclarationSyntax declaration } variable
            || !IsScalar(declaration.Type.Name))
        {
            return null;
        }

        bool isConst = Has("const");
        bool isStatic = Has("static");

        // static でないグローバル変数は、const でも定数バッファーの変数である。
        if (resolved.Kind == DeclaredNameKind.Global && !isStatic)
        {
            return null;
        }

        if (!isConst && IsWritten(variable, resolved.Kind == DeclaredNameKind.Global ? program.Tree.Root : FunctionOf(variable)))
        {
            return null;
        }

        return Evaluate(initializer, depth + 1) is { } value && Convert(value, declaration.Type.Name, literal: false) is { } converted
            ? isConst ? converted : converted with { Form = HlslConstantForm.Propagated }
            : null;

        bool Has(string modifier) => declaration.HasModifier(modifier) || declaration.Type.ModifierTokens.Any(t => t.Text == modifier);
    }

    private static int ComponentIndex(char component) => "xyzw".IndexOf(component, StringComparison.Ordinal) is >= 0 and var index ? index : "rgba".IndexOf(component, StringComparison.Ordinal);

    /// <summary>その名前の関数かメソッドの呼び出し。</summary>
    public static IEnumerable<InvocationExpressionSyntax> CallsTo(AnalyzedProgram program, string name)
        => CallsByName.GetValue(program, p => p.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Select(c => (Name: c.Target is MemberAccessExpressionSyntax member ? member.Name : c.TargetName, Call: c)).Where(c => c.Name is not null).ToLookup(c => c.Name!, c => c.Call, StringComparer.Ordinal))[name];

    /// <summary>HLSL の仮引数の値。エントリポイントから到達するどの呼び出しも、同じ定数を渡す場合だけ求める。</summary>
    /// <remarks>FXC と DXC は、呼び出しを展開してから値を調べる。</remarks>
    private HlslConstant? ArgumentOf(ParameterSyntax parameter, int depth)
    {
        if (_arguments.TryGetValue(parameter, out HlslConstant? known))
        {
            return known;
        }

        _arguments.Add(parameter, null);

        if (_binder.TypeSystem is not HlslTypeSystem || parameter.Parent is not FunctionDeclarationSyntax { Body: not null } function || !IsScalar(parameter.Type.Name) || !parameter.AllArrayRanks.IsEmpty
            || program.EntryPoints.IsDefaultOrEmpty || program.EntryPoints.Any(e => e.Name == function.Name)
            || parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text is "out" or "inout") || IsWritten(parameter.Name, function))
        {
            return null;
        }

        int index = function.ParameterList.ToList().IndexOf(parameter);
        KeyValuePair<ShaderSyntaxNode, double>[] assumed = [.. Assumed];
        Assumed.Clear();
        HlslConstant? found = null;

        FrozenSet<FunctionDeclarationSyntax>? reachable = compilation.GetReachableFunctions(program);

        foreach (InvocationExpressionSyntax call in CallsTo(program, function.Name))
        {
            // 実行されない関数の中の呼び出しは、値に影響しない。
            if (reachable is not null && call.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } caller && !reachable.Contains(caller))
            {
                continue;
            }

            if (call.ArgumentExpressions.ElementAtOrDefault(index) is not { } argument || Evaluate(argument, depth + 1) is not { } value
                || Convert(value, parameter.Type.Name, literal: false) is not { } converted || (found is { } other && other.Value != converted.Value))
            {
                found = null;
                break;
            }

            found = converted with { Form = HlslConstantForm.Propagated };
        }

        foreach ((ShaderSyntaxNode variable, double value) in assumed)
        {
            Assumed[variable] = value;
        }

        _arguments[parameter] = found;
        return found;
    }

    /// <summary>整数のベクトルか配列の、番号で指定した要素の値を求める。</summary>
    /// <remarks>変数は、書き換えないもののうち、要素を並べた初期化子があるものだけを対象にする。</remarks>
    private HlslConstant? Component(ExpressionSyntax target, int index, int depth)
    {
        if (depth > MaxDepth || index < 0)
        {
            return null;
        }

        switch (target)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Component(parenthesized.Expression, index, depth + 1);

            // v.yx.x
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Name: { Length: > 1 and <= 4 } swizzle } member:
                return index < swizzle.Length ? Component(member.Target, ComponentIndex(swizzle[index]), depth + 1) : null;

            case InvocationExpressionSyntax created:
                return Element(created, index, depth);
        }

        if (target is not IdentifierExpressionSyntax name || _binder.ResolveName(name) is not { Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: { } initializer, Parent: VariableDeclarationSyntax declaration } variable }] } resolved
            || (resolved.Kind == DeclaredNameKind.Global && !(declaration.HasModifier("static") && declaration.HasModifier("const")))
            || (resolved.Kind != DeclaredNameKind.Global && (FunctionOf(variable) is not { } function || IsWritten(variable, function)
                || function.DescendantNodesAndSelf().Any(n => (n switch
                {
                    AssignmentExpressionSyntax assignment => assignment.Left,
                    PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } unary => unary.Operand,
                    PostfixUnaryExpressionSyntax postfix => postfix.Operand,
                    _ => null,
                }) is { } target && HlslWrite.RootOf(target)?.Name == name.Name))))
        {
            return null;
        }

        // let v = …; の型は、初期化子から決まる。
        return declaration.Type.Name is "let" or "var" ? Element(initializer, index, depth)
            : compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out ShaderNumericShape shape) && Element(initializer, index, depth) is { } value
                && Convert(value, shape.BaseName, literal: false) is { IsInteger: true } converted ? converted with { Form = HlslConstantForm.Propagated }
            : null;
    }

    /// <summary>要素を並べた初期化子か、ベクトルの作成の、番号で指定した要素の値。</summary>
    private HlslConstant? Element(ExpressionSyntax initializer, int index, int depth)
    {
        (ExpressionSyntax[] Elements, string? Type)? list = initializer switch
        {
            InitializerListExpressionSyntax listed => ([.. listed.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()], null),
            InvocationExpressionSyntax { TargetName: { } type } created when compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Vector
                && created.ArgumentExpressions.Count() == shape.Columns => ([.. created.ArgumentExpressions], shape.BaseName),
            _ => null,
        };

        return list is ({ } elements, var element) && index < elements.Length && (element is not null || elements.All(e => Evaluate(e, depth + 1) is not null))
            && Evaluate(elements[index], depth + 1) is { } value && (element is null ? value : Convert(value, element, literal: false)) is { IsInteger: true } converted
                ? converted with { Form = HlslConstantForm.Propagated }
                : null;
    }

    /// <summary><c>型::名前</c> の、列挙子か <c>static const</c> のメンバーの値を求める。</summary>
    public HlslConstant? Member(string type, string name) => Member(type, name, 0);

    private HlslConstant? Member(string type, string name, int depth)
    {
        if (program.Structs.Where(s => s.Name == type).ToArray() is not [{ } structure])
        {
            return Enumerator(name, type, depth);
        }

        return structure.Fields.Where(f => f.HasModifier("static") && f.HasModifier("const") && f.Variables.Any(v => v.Name == name)).ToArray() is [{ } field]
            && field.Variables.First(v => v.Name == name) is { IsArray: false, Initializer: { } initializer }
            && Evaluate(initializer, depth + 1) is { } value
                ? Convert(value, field.Type.Name, literal: false)
                : null;
    }

    /// <summary>列挙子の値を求める。</summary>
    /// <param name="name">列挙子の名前。</param>
    /// <param name="type">修飾した型の名前。修飾していない場合は <see langword="null"/>。</param>
    /// <param name="depth">式をたどった深さ。</param>
    private HlslConstant? Enumerator(string name, string? type, int depth)
    {
        _enumerations ??= [.. program.Tree.Root.Declarations.OfType<EnumDeclarationSyntax>()];

        if (_enumerations.Value.Where(e => e.Members.Any(m => m.Name == name) && (type is null ? !e.IsScoped : e.Name == type)).ToArray() is not [{ } enumeration])
        {
            return null;
        }

        HlslConstant value = Integer(-1);

        foreach (EnumMemberSyntax member in enumeration.Members)
        {
            if (member.Value is null)
            {
                value = value with { Value = value.Value + 1 };
            }
            else if (Evaluate(member.Value, depth + 1) is { IsInteger: true } written)
            {
                value = written;
            }
            else
            {
                return null;
            }

            if (member.Name == name)
            {
                return compilation.IsSlang && MayDiffer(enumeration, value.Value) ? null : value;
            }
        }

        return null;
    }

    /// <summary>Slang の列挙子の値が、前の値に 1 を加えた値にならない可能性があるか。</summary>
    /// <remarks><c>[Flags]</c> の列挙子は 2 倍ずつ増え、基になる型を指定した列挙子は、型の範囲を超えると先頭に戻る。</remarks>
    private bool MayDiffer(EnumDeclarationSyntax enumeration, double value)
        => (!enumeration.BaseTypeTokens.IsDefaultOrEmpty && (enumeration.BaseTypeTokens.Any(t => t.Text == "bool") || value is < 0 or > sbyte.MaxValue))
           || value is < int.MinValue or > int.MaxValue
           || (enumeration.Members.Any(m => m.Value is null) && program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "Flags"));

    /// <summary>定数式に使用できる変数か。初期化子の値を特定できない場合は、使用できるものとして扱う。</summary>
    internal static bool IsConstantVariable(ExpressionTypeBinder binder, ShaderSyntaxNode declarator, DeclaredNameKind kind, int depth = 0)
        => declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } declared
           && declaration.HasModifier("const")
           && (kind == DeclaredNameKind.Local || declaration.HasModifier("static"))
           && (depth > 8 || declared.Initializer is not IdentifierExpressionSyntax copied
               || binder.ResolveName(copied) is not { Kind: var source and (DeclaredNameKind.Local or DeclaredNameKind.Global), Candidates: [{ Declarator: { } next, Condition.IsAlways: true }] }
               || IsConstantVariable(binder, next, source, depth + 1));

    /// <summary>変数の値を、宣言した後で書き換える可能性があるか。</summary>
    /// <param name="variable">変数の宣言子。</param>
    /// <param name="scope">変数を使用できる範囲。</param>
    /// <returns>同じ名前の変数への代入か、値を書き戻す可能性がある関数の実引数があれば <see langword="true"/>。</returns>
    public bool IsWritten(VariableDeclaratorSyntax variable, ShaderSyntaxNode? scope) => IsWritten(variable.Name, scope);

    /// <summary>その名前の変数か仮引数の値を、書き換える可能性があるか。</summary>
    public bool IsWritten(string variable, ShaderSyntaxNode? scope)
    {
        if (scope is null)
        {
            return true;
        }

        if (!_written.TryGetValue(scope, out HashSet<string>? names))
        {
            _written.Add(scope, names = []);

            foreach (ShaderSyntaxNode node in scope.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax assignment:
                        Add(assignment.Left);
                        break;

                    case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } unary:
                        Add(unary.Operand);
                        break;

                    case PostfixUnaryExpressionSyntax postfix:
                        Add(postfix.Operand);
                        break;

                    case InvocationExpressionSyntax invocation when invocation.TargetName is not { } name || !(compilation.TypeSystem.TryDescribeNumeric(name, out _) || name is "GetAttributeAtVertex" or "clip" || AttributeAtVertexAnalyzer.Evaluations.Contains(name)):
                        ImmutableArray<FunctionDeclarationSyntax> callees = invocation.TargetName is { } called ? compilation.GetFunctionDeclarations(called, program) : [];

                        if (callees.IsEmpty && invocation.TargetName is { } intrinsic && HlslWrite.IsReadOnlyIntrinsicName(intrinsic))
                        {
                            break;
                        }

                        int index = 0;

                        foreach (ExpressionSyntax argument in invocation.ArgumentExpressions)
                        {
                            int position = index++;

                            // どの多重定義も値を書き戻さない仮引数。
                            if (!callees.IsEmpty && callees.All(f => f.ParameterList.ElementAtOrDefault(position) is not { } parameter
                                || !parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text is "out" or "inout")))
                            {
                                continue;
                            }

                            Add(argument);
                        }

                        break;

                    default:
                        break;
                }
            }
        }

        return names.Contains(variable);

        void Add(ExpressionSyntax expression)
        {
            while (true)
            {
                switch (expression)
                {
                    case ParenthesizedExpressionSyntax parenthesized:
                        expression = parenthesized.Expression;
                        continue;

                    case CastExpressionSyntax cast:
                        expression = cast.Operand;
                        continue;

                    case IdentifierExpressionSyntax identifier:
                        names.Add(identifier.Name);
                        return;

                    default:
                        return;
                }
            }
        }
    }

    /// <summary>ノードを含む関数。</summary>
    public static FunctionDeclarationSyntax? FunctionOf(ShaderSyntaxNode node) => node.FirstAncestorOrDefault<FunctionDeclarationSyntax>();

    private static HlslConstant? Combine(string symbol, HlslConstant left, HlslConstant right)
    {
        bool integer = left.IsInteger && right.IsInteger;
        HlslConstantForm form = Max(left.Form, right.Form);

        if (symbol == ",")
        {
            return right;
        }

        double? value = symbol switch
        {
            "+" => left.Value + right.Value,
            "-" => left.Value - right.Value,
            "*" => left.Value * right.Value,
            "/" when right.Value != 0 => integer ? Math.Truncate(left.Value / right.Value) : left.Value / right.Value,
            "%" when right.Value != 0 => left.Value % right.Value,
            "<<" when integer && right.Value is >= 0 and < 32 => (long)left.Value << (int)right.Value,
            ">>" when integer && right.Value is >= 0 and < 32 => (long)left.Value >> (int)right.Value,
            "&" when integer => (long)left.Value & (long)right.Value,
            "|" when integer => (long)left.Value | (long)right.Value,
            "^" when integer => (long)left.Value ^ (long)right.Value,
            _ => null,
        };

        if (value is { } number)
        {
            // 32 ビットに収まらない整数は、符号の有無によって値が変わる。
            return integer && number is < int.MinValue or > uint.MaxValue ? null : new HlslConstant(number, integer, form);
        }

        bool? truth = symbol switch
        {
            "<" => left.Value < right.Value,
            "<=" => left.Value <= right.Value,
            ">" => left.Value > right.Value,
            ">=" => left.Value >= right.Value,
            "==" => left.Value == right.Value,
            "!=" => left.Value != right.Value,
            "&&" => left.Value != 0 && right.Value != 0,
            "||" => left.Value != 0 || right.Value != 0,
            _ => null,
        };

        return truth is { } known ? new HlslConstant(known ? 1 : 0, true, form) : null;
    }

    /// <summary>値を、スカラーの型へ変換する。</summary>
    /// <param name="value">値。</param>
    /// <param name="type">型の名前。</param>
    /// <param name="literal">リテラルを直接変換しているか。DXC は、浮動小数のリテラルを直接整数にした値を整数の定数式とみなす。</param>
    public HlslConstant? Convert(HlslConstant value, string type, bool literal)
    {
        if (!compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) || shape.Kind != ShaderNumericKind.Scalar)
        {
            return null;
        }

        if (shape.BaseName == "bool")
        {
            return new HlslConstant(value.Value != 0 ? 1 : 0, true, value.Form);
        }

        if (!shape.BaseName.Contains("int", StringComparison.Ordinal) && shape.BaseName != "dword")
        {
            return new HlslConstant(value.Value, false, Max(value.Form, HlslConstantForm.Floating));
        }

        double truncated = Math.Truncate(value.Value);

        // 負の整数は、符号なし整数への変換で 2 の 32 乗を加えた値になる。
        if (value.IsInteger && truncated is < 0 and >= int.MinValue && shape.BaseName is "uint" or "dword" or "uint32_t")
        {
            truncated += 4294967296;
        }

        return truncated is < int.MinValue or > uint.MaxValue
            ? null
            : new HlslConstant(truncated, true, literal && value.Form == HlslConstantForm.Floating ? HlslConstantForm.Integer : value.Form);
    }

    private bool IsScalar(string type)
        => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar;

    private static HlslConstant Integer(long value) => new(value, true, HlslConstantForm.Integer);

    private static HlslConstantForm Max(HlslConstantForm first, HlslConstantForm second) => first > second ? first : second;
}
