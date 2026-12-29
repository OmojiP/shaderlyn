using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>コードが、エントリポイントから到達し、定数の伝播で取り除かれないかを判定する。</summary>
/// <remarks>
/// slangc 2026.19 は、呼び出されない関数と、関数の中の定数の伝播で実行されないことが決まる部分を、検査の前に取り除く。
/// 実引数の値は関数の中に伝播しない。取り除かれないことを示せない場合は <see langword="false"/> にする。
/// </remarks>
internal sealed class SlangExecutedCode
{
    private const int MaxDepth = 8;
    private const string Operator = "operator";
    private const string Subscript = "__subscript";

    private readonly ExpressionTypeBinder _binder;
    private readonly HashSet<FunctionDeclarationSyntax> _entries;
    private readonly ILookup<string, FunctionDeclarationSyntax> _functions;
    private readonly HashSet<string> _structures;
    private readonly HlslConstantEvaluator _constants;
    private readonly ShaderCompilation _compilation;
    private readonly AnalyzedProgram _program;
    private readonly HashSet<string> _accessors;
    private readonly HashSet<string> _operators;
    private readonly Dictionary<FunctionDeclarationSyntax, (InvocationExpressionSyntax Call, FunctionDeclarationSyntax Callee)[]> _calls = [];
    private readonly Dictionary<FunctionDeclarationSyntax, (ExpressionSyntax Use, FunctionDeclarationSyntax Callee)[]> _uses = [];

    private readonly Dictionary<FunctionDeclarationSyntax, List<VariableDeclarationSyntax>> _creations = [];

    /// <summary>エントリポイントから到達する関数。</summary>
    private HashSet<FunctionDeclarationSyntax>? _reached;

    public SlangExecutedCode(ShaderCompilation compilation, AnalyzedProgram program)
    {
        _compilation = compilation;
        _program = program;
        CompilationUnitSyntax root = program.Tree.Root;
        FunctionDeclarationSyntax[] functions = [.. FunctionsOf(root).Where(f => f.IsDefinition)];
        _binder = compilation.GetExpressionTypeBinder(program);
        _functions = functions.ToLookup(f => NameOf(f));
        _accessors = [.. functions.Where(f => f.Name.EndsWith(".get", StringComparison.Ordinal) || f.Name.EndsWith(".set", StringComparison.Ordinal)).Select(f => f.Name[..^4])];
        _operators = [.. functions.Select(NameOf).Where(n => n.StartsWith(Operator, StringComparison.Ordinal)).Select(n => n[Operator.Length..])];
        _structures = [.. root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Select(s => s.Name).OfType<string>()];
        _constants = new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program)) { ResolvesComponents = true };
        _entries = [.. StageRestrictedFeatureAnalyzer.Entries(program, [.. EntryPointAnalyzer.EnumerateFunctions(root.Declarations).Where(f => f.IsDefinition)]).Select(e => e.Function)];

        // units: の entry で指定した関数。レイトレーシングのステージは、属性がない場合も実行される。
        if (!program.Unit.EntryPoints.IsDefaultOrEmpty)
        {
            _entries.UnionWith(functions.Where(f => f.Parent is CompilationUnitSyntax && program.Unit.EntryPoints.Any(e => e.Name == f.Name)));
        }

        // slangc は、エントリポイントを指定しない場合、[numthreads] だけを付けた関数もエントリポイントとして扱う。
        if (program.Unit.Target is null)
        {
            _entries.UnionWith(functions.Where(f => f.Parent is CompilationUnitSyntax && f.Attributes.Any(a => a.Name == "numthreads")));
        }
    }

    /// <summary>木の中の関数。数値の型の <c>extension</c> の関数を含む。</summary>
    public static IEnumerable<FunctionDeclarationSyntax> FunctionsOf(CompilationUnitSyntax root)
        => root.DescendantNodesAndSelf().SelectMany(n => n switch
        {
            FunctionDeclarationSyntax function => [function],
            IncompleteDeclarationSyntax { BodyMembers.IsDefaultOrEmpty: false } extension => extension.BodyMembers.OfType<FunctionDeclarationSyntax>().Where(f => f.Parent == extension),
            _ => Enumerable.Empty<FunctionDeclarationSyntax>(),
        });

    /// <summary>呼び出す関数の名前。メンバーの呼び出しの場合は <see langword="null"/>。</summary>
    public static string? CalleeName(InvocationExpressionSyntax call) => call.Target switch
    {
        IdentifierExpressionSyntax identifier => identifier.Name,
        GenericNameExpressionSyntax generic => generic.Name,
        _ => null,
    };

    /// <summary>エントリポイント。</summary>
    public IReadOnlyCollection<FunctionDeclarationSyntax> Entries => _entries;

    /// <summary>エントリポイントから到達する関数の、取り除かれない呼び出し。</summary>
    public Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> CallsByCallee()
        => Reached.SelectMany(CallsIn).GroupBy(c => c.Callee, c => c.Call).ToDictionary(g => g.Key, g => g.ToList());

    /// <summary>関数がエントリポイントか。</summary>
    public bool IsEntry(FunctionDeclarationSyntax function) => _entries.Contains(function);

    /// <summary>ノードが、エントリポイントから到達する関数の、取り除かれない場所にあるか。</summary>
    public bool IsExecuted(ShaderSyntaxNode node)
        => HlslConstantEvaluator.FunctionOf(node) is { } function && Reached.Contains(function) && IsKept(node, function);

    /// <summary>ノードが、関数の中の定数の伝播で取り除かれない場所にあるか。関数が呼び出されるかは判定しない。</summary>
    public bool IsKept(ShaderSyntaxNode node) => HlslConstantEvaluator.FunctionOf(node) is not { } function || IsKept(node, function);

    /// <summary>エントリポイントから到達する関数の中の、取り除かれない呼び出し。</summary>
    public IEnumerable<InvocationExpressionSyntax> CallsTo(FunctionDeclarationSyntax function)
        => Reached.SelectMany(CallsIn).Where(c => c.Callee == function).Select(c => c.Call);

    /// <summary>初期化子がないか、初期化子の並びで宣言して、<c>__init</c> を呼び出す変数。</summary>
    public IReadOnlyList<VariableDeclarationSyntax> CreationsBy(FunctionDeclarationSyntax initializer)
        => Reached.Contains(initializer) && _creations.TryGetValue(initializer, out List<VariableDeclarationSyntax>? declarations) ? declarations : [];

    /// <summary>関数がエントリポイントか、条件を満たす関数の中に、取り除かれない呼び出しがあるか。</summary>
    public bool IsCalled(FunctionDeclarationSyntax function, Func<FunctionDeclarationSyntax, bool> from)
        => _entries.Contains(function)
           || Reached.Any(caller => from(caller) && UsesIn(caller).Any(c => c.Callee == function))
           || CreationsBy(function).Any(d => HlslConstantEvaluator.FunctionOf(d) is { } creator && from(creator));

    /// <summary>関数の中の、取り除かれない呼び出し、プロパティと添字の参照、演算子と、実行される関数。</summary>
    public IEnumerable<(ExpressionSyntax Use, FunctionDeclarationSyntax Callee)> UsesIn(FunctionDeclarationSyntax function)
    {
        if (!_uses.TryGetValue(function, out (ExpressionSyntax, FunctionDeclarationSyntax)[]? uses))
        {
            uses = [.. CallsIn(function).Select(c => ((ExpressionSyntax)c.Call, c.Callee))];

            if (_accessors.Count + _operators.Count > 0 && function.Body is { } body)
            {
                uses = [.. uses, .. body.DescendantNodesAndSelf().OfType<ExpressionSyntax>().SelectMany(e => CalleesOf(e, function).Select(c => (Use: e, Callee: c))).Where(u => IsKept(u.Use, function))];
            }

            _uses.Add(function, uses);
        }

        return uses;
    }

    /// <summary>関数を最初に実行するときの、式の値。値を特定できない場合と、その値ではノードが実行されない場合は <see langword="null"/>。</summary>
    /// <remarks>slangc は、ループの最初の繰り返しに、ループの前の変数の値を伝播する。</remarks>
    public HlslConstant? FirstValueOf(ExpressionSyntax value, ShaderSyntaxNode node)
    {
        if (HlslConstantEvaluator.FunctionOf(node) is not { Body: { } body } function)
        {
            return null;
        }

        // for (i = 0; …) の、ループに入るときの代入。
        AssignmentExpressionSyntax[] entered = [.. node.Ancestors().OfType<ForStatementSyntax>().Reverse()
            .SelectMany(l => l.Initializer?.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>() ?? []).Where(a => a is { Left: IdentifierExpressionSyntax, OperatorToken.Text: "=" })];
        List<ShaderSyntaxNode> before = [];
        int end = node.DescendantTokens().Last().Span.End;

        foreach (ShaderSyntaxNode written in body.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Where(n => n is AssignmentExpressionSyntax or PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax or InvocationExpressionSyntax))
        {
            // 繰り返しの最後に実行する式は、最初の値に影響しない。
            if (written.DescendantTokens().First().Span.Start < end && !entered.Contains(written)
                && !node.Ancestors().OfType<ForStatementSyntax>().Any(l => l.Incrementors.Any(s => s.Node is { } step && (step == written || written.Ancestors().Contains(step)))))
            {
                before.Add(written);
            }
        }

        try
        {
            foreach (VariableDeclaratorSyntax variable in body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>()
                         .Where(v => v is { IsArray: false, Initializer: not null } && v.NameToken is { } name && name.Span.End < end && _constants.IsWritten(v, function)))
            {
                if (!before.Any(b => _constants.IsWritten(variable.Name, b)) && variable.Parent is VariableDeclarationSyntax declaration
                    && _constants.Evaluate(variable.Initializer!) is { } initial && (declaration.Type.Name is "let" or "var" ? initial : _constants.Convert(initial, declaration.Type.Name, literal: false)) is { IsInteger: true } first)
                {
                    _constants.Assumed[variable] = first.Value;
                }
            }

            foreach (AssignmentExpressionSyntax assignment in entered)
            {
                if (_binder.ResolveName((IdentifierExpressionSyntax)assignment.Left) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } variable }] })
                {
                    _constants.Assumed.Remove(variable);

                    if (!before.Any(b => _constants.IsWritten(variable.Name, b)) && _constants.Evaluate(assignment.Right) is { } entering
                        && _constants.Convert(entering, declaration.Type.Name, literal: false) is { IsInteger: true } first)
                    {
                        _constants.Assumed[variable] = first.Value;
                    }
                }
            }

            return _constants.Assumed.Count > 0 && _constants.Evaluate(value) is { } known && IsKept(node, function) ? known : null;
        }
        finally
        {
            _constants.Assumed.Clear();
        }
    }

    /// <summary>関数の中の、取り除かれない呼び出しと、呼び出す関数。</summary>
    public IEnumerable<(InvocationExpressionSyntax Call, FunctionDeclarationSyntax Callee)> CallsIn(FunctionDeclarationSyntax function)
    {
        if (!_calls.TryGetValue(function, out (InvocationExpressionSyntax, FunctionDeclarationSyntax)[]? calls))
        {
            calls = function.Body is not { } body ? [] : [.. body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                .Select(c => (Call: c, Callee: CalleeOf(c)))
                .Where(c => c.Callee is not null && IsKept(c.Call, function))
                .Select(c => (c.Call, c.Callee!))];
            _calls.Add(function, calls);
        }

        return calls;
    }

    private HashSet<FunctionDeclarationSyntax> Reached
    {
        get
        {
            if (_reached is null)
            {
                _reached = [.. _entries];
                Queue<FunctionDeclarationSyntax> pending = new(_entries);

                while (pending.TryDequeue(out FunctionDeclarationSyntax? function))
                {
                    // S s; は、引数のない __init を、S s = { a, b }; は、引数が 2 つの __init を呼び出す。
                    foreach (VariableDeclarationSyntax declaration in function.Body?.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>() ?? [])
                    {
                        if (_structures.Contains(declaration.Type.Name) && declaration.Type is { IsPointer: false, ArrayRanks.IsEmpty: true } && declaration.Variables.FirstOrDefault(v => v is { Initializer: null or InitializerListExpressionSyntax, IsArray: false }) is { } created
                            && Initializer(declaration.Type.Name, (created.Initializer as InitializerListExpressionSyntax)?.Elements.Count(e => e.Node is ExpressionSyntax) ?? 0) is { } initializer && IsKept(declaration, function))
                        {
                            if (!_creations.TryGetValue(initializer, out List<VariableDeclarationSyntax>? declarations))
                            {
                                _creations.Add(initializer, declarations = []);
                            }

                            declarations.Add(declaration);
                        }
                    }

                    IEnumerable<FunctionDeclarationSyntax> initializers = _creations.Where(c => c.Value.Any(d => HlslConstantEvaluator.FunctionOf(d) == function)).Select(c => c.Key);

                    foreach (FunctionDeclarationSyntax callee in UsesIn(function).Select(c => c.Callee).Concat([.. initializers]))
                    {
                        if (_reached.Add(callee))
                        {
                            pending.Enqueue(callee);
                        }
                    }
                }
            }

            return _reached;
        }
    }

    /// <summary>呼び出す関数。多重定義などのために 1 つに決まらない場合は <see langword="null"/>。</summary>
    private FunctionDeclarationSyntax? CalleeOf(InvocationExpressionSyntax call)
    {
        int count = call.ArgumentExpressions.Count();

        switch (call.Target)
        {
            case IdentifierExpressionSyntax or GenericNameExpressionSyntax:
                string name = CalleeName(call)!;
                FunctionDeclarationSyntax[] named = [.. _functions[name].Where(f => Accepts(f, count))];
                StructDeclarationSyntax? owner = call.FirstAncestorOrDefault<StructDeclarationSyntax>();

                // ほかの構造体のメソッドは、名前だけでは呼び出せない。
                named = [.. named.Where(f => f.Parent is not StructDeclarationSyntax || f.Parent == owner)];

                // S(…) は、構造体の __init を呼び出す。
                if (named.Length == 0 && _structures.Contains(name))
                {
                    return Initializer(name, count);
                }

                // 組み込みの関数と同じ名前の関数は、実引数の型が仮引数と一致する場合だけ、呼び出す関数とみなす。
                if (_compilation.TypeSystem.ForTree(_program.Tree).IsKnownFunction(name, _program.Tree)
                    && !(named is [var overload] && overload.ParameterList.Zip(call.ArgumentExpressions).All(p => _binder.GetEvaluatorFor(p.Second).Evaluate(p.Second) == p.First.Type.Name)))
                {
                    return null;
                }

                return named is [var only] ? only
                    : named.All(f => f.Parent is CompilationUnitSyntax) && _compilation.ResolveCall(call, _program).Declaration is { } resolved ? named.FirstOrDefault(f => f == resolved)
                    : null;

            case MemberAccessExpressionSyntax { Name: { } method } access:
                string? type = access.Target switch
                {
                    // R.f() と N::f()。
                    IdentifierExpressionSyntax { Name: not "this" } identifier when _binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty => identifier.Name,
                    { } receiver => TypeOf(receiver),
                };

                return type is null ? null
                    : _functions[method].Where(f => Accepts(f, count) && OwnerName(f) == type).ToArray() is [var member] ? member
                    : null;

            default:
                return null;
        }

    }

    private static string? OwnerName(FunctionDeclarationSyntax function) => function.Parent switch
    {
        StructDeclarationSyntax structure => structure.Keyword.Text == "interface" ? null : structure.Name,
        NamespaceDeclarationSyntax space => space.Name,
        IncompleteDeclarationSyntax { Tokens: [_, { Kind: ShaderSyntaxKind.IdentifierToken } extended, { Kind: ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken }, ..] } => extended.Text,
        _ => null,
    };

    private static string NameOf(FunctionDeclarationSyntax function)
        => function.Name.StartsWith(Operator, StringComparison.Ordinal) ? Operator + function.Name[Operator.Length..].Trim() : function.Name;

    /// <summary>式が実行する、プロパティと添字の <c>get</c>・<c>set</c> と、利用者が定義した演算子の関数。1 つに特定できない場合は空。</summary>
    private IEnumerable<FunctionDeclarationSyntax> CalleesOf(ExpressionSyntax expression, FunctionDeclarationSyntax function)
    {
        switch (expression)
        {
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member when _accessors.Contains(member.Name):
                return Accessors(member.Name, TypeOf(member.Target));

            // this を省略したプロパティ。
            case IdentifierExpressionSyntax identifier when _accessors.Contains(identifier.Name) && _binder.ResolveName(identifier).Kind != DeclaredNameKind.Local:
                return Accessors(identifier.Name, OwnerName(function));

            case ElementAccessExpressionSyntax element when _accessors.Contains(Subscript):
                return Accessors(Subscript, TypeOf(element.Target));

            case BinaryExpressionSyntax binary when _operators.Contains(binary.OperatorToken.Text):
                return Operators(binary.OperatorToken.Text, [binary.Left, binary.Right]);

            case PrefixUnaryExpressionSyntax unary when _operators.Contains(unary.OperatorToken.Text):
                return Operators(unary.OperatorToken.Text, [unary.Operand]);

            default:
                return [];
        }

        IEnumerable<FunctionDeclarationSyntax> Accessors(string name, string? type)
        {
            (bool isRead, bool isWritten) = expression.Parent switch
            {
                AssignmentExpressionSyntax assignment when assignment.Left == expression => (assignment.OperatorToken.Text != "=", true),
                PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax => (true, true),
                _ => (true, false),
            };

            return type is null ? [] : (isRead ? Named(".get") : []).Concat(isWritten ? Named(".set") : []);

            FunctionDeclarationSyntax[] Named(string accessor)
                => _functions[name + accessor].Where(f => OwnerName(f) == type).ToArray() is [var only] ? [only] : [];
        }

        FunctionDeclarationSyntax[] Operators(string symbol, ExpressionSyntax[] operands)
            => _functions[Operator + symbol].Where(f => f.Parent is CompilationUnitSyntax && f.GenericParameterTokens.IsDefaultOrEmpty && f.ParameterList.Count() == operands.Length
                && f.ParameterList.Zip(operands).All(p => TypeOf(p.Second) == p.First.Type.Name)).ToArray() is [var only] ? [only] : [];
    }

    /// <summary>式の型の、型引数を除いた名前。</summary>
    private string? TypeOf(ExpressionSyntax expression)
        => expression is IdentifierExpressionSyntax { Name: "this" } && HlslConstantEvaluator.FunctionOf(expression) is { } function ? OwnerName(function)
            : _binder.GetEvaluatorFor(expression).Evaluate(expression)?.Split('<')[0];

    private static bool Accepts(FunctionDeclarationSyntax function, int count)
        => count <= function.ParameterList.Count() && function.ParameterList.Skip(count).All(p => p.DefaultValue is not null);

    /// <summary>実引数の数に合う <c>__init</c>。1 つに決まらない場合は <see langword="null"/>。</summary>
    private FunctionDeclarationSyntax? Initializer(string type, int count)
        => _functions["__init"].Where(f => f.Parent is StructDeclarationSyntax owner && owner.Name == type && Accepts(f, count)).ToArray() is [var only] ? only : null;

    /// <summary>slangc が、関数の中の定数の伝播によってノードを取り除かないと言い切れるか。</summary>
    private bool IsKept(ShaderSyntaxNode node, FunctionDeclarationSyntax function)
    {
        SyntaxNode child = node;

        for (SyntaxNode? parent = node.Parent; parent is not null && parent != function; child = parent, parent = parent.Parent)
        {
            bool isKept = parent switch
            {
                BlockStatementSyntax block => block.Statements.TakeWhile(s => s != child).All(s => Continues(s, function)),
                IfStatementSyntax branch => child == branch.Condition || Selects(branch.Condition, child == branch.ThenStatement, function),
                ConditionalExpressionSyntax conditional => child == conditional.Condition || Selects(conditional.Condition, child == conditional.WhenTrue, function),
                BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken } logical
                    => child == logical.Left || Selects(logical.Left, logical.OperatorToken.Kind == ShaderSyntaxKind.AmpersandAmpersandToken, function),
                ForStatementSyntax loop => child == loop.Initializer || child == loop.Condition || Iterates(loop, function),
                WhileStatementSyntax loop => child == loop.Condition || Selects(loop.Condition, true, function),
                DoWhileStatementSyntax => true,
                SwitchStatementSyntax selection => child == selection.Expression
                    || (_constants.Evaluate(selection.Expression) is null && Varies(selection.Expression, function, 0)
                        && selection.Statements.TakeWhile(s => s != child).Reverse().TakeWhile(s => s is not SwitchLabelStatementSyntax).All(s => Continues(s, function))),
                IncompleteStatementSyntax or IncompleteExpressionSyntax => false,
                _ => true,
            };

            if (!isKept)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>条件によって、その値の分岐が選択される可能性が残るか。</summary>
    private bool Selects(ExpressionSyntax condition, bool value, FunctionDeclarationSyntax function)
        => _constants.Evaluate(condition) is { } known ? (known.Value != 0) == value : Varies(condition, function, 0);

    private bool Iterates(ForStatementSyntax loop, FunctionDeclarationSyntax function)
        => loop.Condition is not { } condition
           || (IndexRangeAnalyzer.ValuesOf(loop, _constants, stopAt: 1) is { } values ? values.Count > 0 : Varies(condition, function, 0));

    /// <summary>文の次の文に進む可能性が残るか。</summary>
    private bool Continues(StatementSyntax statement, FunctionDeclarationSyntax function) => statement switch
    {
        ReturnStatementSyntax or JumpStatementSyntax or IncompleteStatementSyntax => false,
        BlockStatementSyntax block => block.Statements.All(s => Continues(s, function)),
        IfStatementSyntax branch => _constants.Evaluate(branch.Condition) is { } known
            ? known.Value != 0 ? Continues(branch.ThenStatement, function) : branch.ElseStatement is not { } otherwise || Continues(otherwise, function)
            : (Continues(branch.ThenStatement, function), branch.ElseStatement is not { } other || Continues(other, function)) switch
            {
                (true, true) => true,
                (false, false) => false,
                _ => Varies(branch.Condition, function, 0),
            },
        ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax
            => !statement.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or IncompleteStatementSyntax)
               && statement is not (ForStatementSyntax { Condition: null } or WhileStatementSyntax { Condition: LiteralExpressionSyntax }),
        _ => true,
    };

    /// <summary>式の値が、実行時の入力によって変わり、定数の伝播で決まらないと言い切れるか。</summary>
    private bool Varies(ExpressionSyntax expression, FunctionDeclarationSyntax function, int depth)
    {
        if (depth > MaxDepth)
        {
            return false;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Varies(parenthesized.Expression, function, depth + 1);

            case PrefixUnaryExpressionSyntax unary:
                return Varies(unary.Operand, function, depth + 1);

            case PostfixUnaryExpressionSyntax unary:
                return Varies(unary.Operand, function, depth + 1);

            case CastExpressionSyntax cast:
                return Varies(cast.Operand, function, depth + 1);

            case MemberAccessExpressionSyntax member:
                return Varies(member.Target, function, depth + 1);

            // リソースの要素と、実行時に決まる配列の要素。
            case ElementAccessExpressionSyntax element:
                return Varies(element.Target, function, depth + 1);

            case BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" } logical:
                // もう一方だけで結果が決まる場合を除く。
                return (Varies(logical.Left, function, depth + 1) && !Decides(logical.Right)) || (Varies(logical.Right, function, depth + 1) && !Decides(logical.Left));

                bool Decides(ExpressionSyntax other)
                    => _constants.Evaluate(other) is { } known ? (known.Value != 0) == (logical.OperatorToken.Text == "||") : !Varies(other, function, depth + 1);

            case BinaryExpressionSyntax binary:
                return !HaveSameTokens(binary.Left, binary.Right) && (Keeps(binary.Left, binary.Right) || Keeps(binary.Right, binary.Left));

                // 0 との乗算と論理積、1 での剰余は、もう一方の値によらず決まる。
                bool Keeps(ExpressionSyntax varying, ExpressionSyntax other)
                    => Varies(varying, function, depth + 1)
                       && (binary.OperatorToken.Text is not ("*" or "&" or "%" or "|" or "<<" or ">>" or "/") || Varies(other, function, depth + 1)
                           || _constants.Evaluate(other) is { Value: not (0 or 1 or -1) } || (_constants.Evaluate(other) is { Value: 1 } && binary.OperatorToken.Text is "*" or "&" or "/"));

            case ConditionalExpressionSyntax conditional:
                return Varies(conditional.Condition, function, depth + 1)
                       && (_constants.Evaluate(conditional.WhenTrue) is not { } first || _constants.Evaluate(conditional.WhenFalse) is not { } second
                           ? Varies(conditional.WhenTrue, function, depth + 1) && Varies(conditional.WhenFalse, function, depth + 1)
                           : first.Value != second.Value);

            // 数値の作成と、リソースのメソッドの呼び出し。
            case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax target } call when _compilation.TypeSystem.TryDescribeNumeric(target.Name, out _) && call.ArgumentExpressions.Any():
                return call.ArgumentExpressions.All(a => Varies(a, function, depth + 1));

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax resource } }:
                return _binder.ResolveName(resource) is { Kind: DeclaredNameKind.Global, Candidates: [{ Type.TypeName: { } type }] } && !_structures.Contains(type) && Varies(resource, function, depth + 1);

            case IdentifierExpressionSyntax identifier:
                return _binder.ResolveName(identifier) switch
                {
                    { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax global } }] }
                        => !global.ModifierTokens.Concat(global.Type.ModifierTokens).Any(t => t.Text is "static" or "const" or "extern" or "groupshared" or "specialization_constant" or "constexpr"),
                    { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: ParameterSyntax parameter }] } => !parameter.ModifierTokens.Any(t => t.Text == "constexpr") && AssignsVarying(identifier.Name, function, depth),
                    { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false } variable }] }
                        => IsCounter(variable) || (variable.Initializer is { } initializer && Varies(initializer, function, depth + 1) && AssignsVarying(identifier.Name, function, depth)),

                    // メソッドを呼び出す値は、仮引数と同様に、メソッドの中に伝播しない。
                    { Kind: not DeclaredNameKind.Local } when IsOwnValue(identifier.Name, function) => AssignsVarying(identifier.Name, function, depth),
                    _ => false,
                };

            default:
                return false;
        }
    }

    /// <summary><c>this</c>、メソッドを持つ構造体のフィールド、<c>set</c> の <c>newValue</c> のどれかの名前か。</summary>
    private static bool IsOwnValue(string name, FunctionDeclarationSyntax function)
        => name == "this" ? OwnerName(function) is not null
            : (function.Parent is StructDeclarationSyntax structure && structure.Fields.Any(f => !f.HasModifier("static") && !f.HasModifier("const") && f.Variables.Any(v => v.Name == name)))
              || (name == "newValue" && function.Name.EndsWith(".set", StringComparison.Ordinal));

    /// <summary>2 回以上繰り返すループの変数か。</summary>
    private bool IsCounter(VariableDeclaratorSyntax variable)
        => variable.Parent?.Parent is ForStatementSyntax loop && IndexRangeAnalyzer.ValuesOf(loop, _constants, stopAt: 2) is { Count: > 1 };

    /// <summary>変数に代入する値が、すべて実行時の入力によって変わるか。</summary>
    private bool AssignsVarying(string name, FunctionDeclarationSyntax function, int depth)
    {
        foreach (AssignmentExpressionSyntax assignment in function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
        {
            if (HlslWrite.RootOf(assignment.Left)?.Name == name
                && (assignment.OperatorToken.Text is not ("=" or "+=" or "-=")
                    || (assignment.OperatorToken.Text == "=" && (assignment.Left is not IdentifierExpressionSyntax || assignment.Right.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == name)
                        || !Varies(assignment.Right, function, depth + 1)))))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HaveSameTokens(ExpressionSyntax left, ExpressionSyntax right)
        => left.DescendantTokens().Select(t => t.Text).SequenceEqual(right.DescendantTokens().Select(t => t.Text), StringComparer.Ordinal);
}
