using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>式の値が、実行するまで決まらないことを判定する。</summary>
/// <remarks>
/// 定数バッファの変数、エントリポイントの入力、<c>GetDimensions</c> で受け取ったリソースの大きさから計算した値だけを対象にする。
/// 値の範囲が狭くなる演算 (<c>%</c>・<c>&amp;</c>・<c>?:</c> など) は、コンパイラがループの回数を特定できる可能性があるため対象にしない。
/// </remarks>
internal sealed class HlslRuntimeValues(ShaderCompilation compilation, AnalyzedProgram program, HlslConstantEvaluator constants)
{
    private const int MaxDepth = 8;

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);

    /// <summary>エントリポイントの名前。バリアントの木では、同じ単位の既定の木のものを使用する。</summary>
    private readonly HashSet<string> _entryPoints = [.. (program.EntryPoints.IsDefaultOrEmpty
        ? compilation.Programs.FirstOrDefault(p => p.Unit == program.Unit && p.BlockKey == program.BlockKey)?.EntryPoints ?? []
        : program.EntryPoints).Select(e => e.Name)];

    /// <summary>値を実行するまで特定できないコンパイラ。</summary>
    /// <param name="expression">式。</param>
    /// <param name="isNeutral">ループの変数のように、単独では判定に影響しない式か。</param>
    /// <param name="sources">値の元になった変数の名前と、それを使用する場所を受け取る。</param>
    /// <returns>特定できないコンパイラ。どのコンパイラが値を決められるか不明な場合は <see langword="null"/>。定数の場合は <see cref="HlslCompilerSet.None"/>。</returns>
    public HlslCompilerSet? Classify(ExpressionSyntax expression, Func<ExpressionSyntax, bool> isNeutral, List<(ShaderSyntaxNode Use, string Name)> sources)
        => Classify(expression, isNeutral, sources, 0);

    private HlslCompilerSet? Classify(ExpressionSyntax expression, Func<ExpressionSyntax, bool> isNeutral, List<(ShaderSyntaxNode Use, string Name)> sources, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        if (isNeutral(expression) || constants.Evaluate(expression) is not null)
        {
            return HlslCompilerSet.None;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Next(parenthesized.Expression);

            case CastExpressionSyntax { Type.ArrayRanks.IsEmpty: true } cast when IsNumber(cast.Type.Name):
                return Next(cast.Operand);

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "+" or "~" } unary:
                return Next(unary.Operand);

            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "<<" or ">>" or "|" or "^" } binary:
            {
                List<(ShaderSyntaxNode Use, string Name)> left = [];
                List<(ShaderSyntaxNode Use, string Name)> right = [];
                HlslCompilerSet? combined = Both(Classify(binary.Left, isNeutral, left, depth + 1), Classify(binary.Right, isNeutral, right, depth + 1));
                sources.AddRange([.. left, .. right]);

                // FXC は、同じ変数どうしの差が定数になる式を計算する。
                return left.Any(l => right.Any(r => r.Name == l.Name)) ? combined & HlslCompilerSet.Dxc : combined;
            }

            // 0 を掛けた値は定数になる。
            case BinaryExpressionSyntax { OperatorToken.Text: "*" } product when constants.Evaluate(product.Left)?.Value != 0 && constants.Evaluate(product.Right)?.Value != 0:
                return Both(Next(product.Left), Next(product.Right));

            case BinaryExpressionSyntax { OperatorToken.Text: "/" } quotient when constants.Evaluate(quotient.Right) is not null:
                return Next(quotient.Left);

            case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } call when compilation.GetFunctionDeclarations(name, program).IsDefaultOrEmpty:
                return Call(name, [.. call.ArgumentExpressions]);

            case IdentifierExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax:
                return Variable(expression, sources, depth);

            default:
                return null;
        }

        HlslCompilerSet? Next(ExpressionSyntax operand) => Classify(operand, isNeutral, sources, depth + 1);

        HlslCompilerSet? Call(string name, ExpressionSyntax[] arguments)
        {
            HlslCompilerSet? combined = HlslCompilerSet.None;

            foreach (ExpressionSyntax argument in arguments)
            {
                combined = Both(combined, Next(argument));
            }

            return name switch
            {
                "abs" or "asint" or "asuint" or "ceil" or "ddx" or "ddy" or "dot" or "floor" or "lerp" or "max" or "pow" or "round" or "sqrt" => combined,

                // FXC は、値の上限からループの回数を特定する。
                "clamp" or "min" or "saturate" => combined & HlslCompilerSet.Dxc,
                _ when arguments.Length == 1 && IsNumber(name) => combined,
                _ => null,
            };
        }
    }

    /// <summary>式が実行時の値を持つ <c>bool</c> の変数か。</summary>
    public HlslCompilerSet? ClassifyFlag(ExpressionSyntax expression, List<(ShaderSyntaxNode Use, string Name)> sources) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => ClassifyFlag(parenthesized.Expression, sources),
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "!" } not => ClassifyFlag(not.Operand, sources),
        IdentifierExpressionSyntax or MemberAccessExpressionSyntax when constants.Evaluate(expression) is null => Variable(expression, sources, 0, allowBool: true),
        _ => null,
    };

    private HlslCompilerSet? Variable(ExpressionSyntax expression, List<(ShaderSyntaxNode Use, string Name)> sources, int depth, bool allowBool = false)
    {
        string? type = _binder.GetEvaluatorFor(expression).Evaluate(expression);

        if (type is null || !IsNumber(type) || (type == "bool" && !allowBool))
        {
            return null;
        }

        ExpressionSyntax root = expression;

        while (root is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } or ElementAccessExpressionSyntax)
        {
            root = root is MemberAccessExpressionSyntax member ? member.Target : ((ElementAccessExpressionSyntax)root).Target;
        }

        if (root is not IdentifierExpressionSyntax identifier || _binder.ResolveName(identifier) is not { Candidates: [{ } declared] } resolved)
        {
            return null;
        }

        FunctionDeclarationSyntax? function = HlslConstantEvaluator.FunctionOf(expression);

        if (resolved.Kind == DeclaredNameKind.Global)
        {
            if (declared.Declarator is not VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration }
                || HasModifier(declaration, "static") || HasModifier(declaration, "groupshared")
                || IsChanged(program.Tree.Root, identifier.Name))
            {
                return null;
            }

            sources.Add((expression, identifier.Name));

            // DXC は、リソースから読み取った値による繰り返しは、展開せずに受け付ける。
            return !IsResource(declaration.Type.Name) ? HlslCompilerSet.Both
                : ResourceElementTypeAnalyzer.IsResource(declaration.Type.Name) && root != expression ? HlslCompilerSet.Fxc
                : null;
        }

        if (function?.Body is not { } body)
        {
            return null;
        }

        if (declared.Declarator is VariableDeclaratorSyntax { IsArray: false, Initializer: null } && AssignedOnce(identifier, TextOf(expression)) is { } assigned)
        {
            sources.Add((expression, identifier.Name));
            return Classify(assigned, static _ => false, sources, depth + 1);
        }

        if (IsChanged(body, identifier.Name))
        {
            return null;
        }

        sources.Add((expression, identifier.Name));

        return declared.Declarator switch
        {
            ParameterSyntax parameter when function.ParameterList.Contains(parameter) => Parameter(function, parameter, root == expression),
            VariableDeclaratorSyntax { IsArray: false } when Dimension(body, expression, identifier.Name) is { } dimension => dimension,
            VariableDeclaratorSyntax { IsArray: false, Initializer: { } initializer } when root == expression => Classify(initializer, static _ => false, sources, depth + 1),
            VariableDeclaratorSyntax { IsArray: false, Initializer: InitializerListExpressionSyntax list } when InitialOf(list, expression, identifier) is { } initial
                => Classify(initial, static _ => false, sources, depth + 1),
            _ => null,
        };

        // 値を並べた初期化子のうち、スカラーのメンバーに対応する値。
        ExpressionSyntax? InitialOf(InitializerListExpressionSyntax list, ExpressionSyntax member, IdentifierExpressionSyntax structure)
        {
            if (member is not MemberAccessExpressionSyntax { Name: { } name } access || access.Target != structure
                || _binder.GetEvaluatorFor(structure).Evaluate(structure) is not { } owner
                || program.Structs.Where(s => s.Name == owner).ToArray() is not [{ BaseType: null } definition])
            {
                return null;
            }

            (string Type, VariableDeclaratorSyntax Declarator)[] fields = [.. definition.Fields.SelectMany(f => f.Variables.Select(v => (f.Type.Name, v)))];
            int index = Array.FindIndex(fields, f => f.Declarator.Name == name);
            ExpressionSyntax[] values = [.. list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()];

            return index >= 0 && values.Length == fields.Length && fields.All(f => !f.Declarator.IsArray && IsScalarName(f.Type)) && values.All(v => v is not InitializerListExpressionSyntax)
                && values.All(v => _binder.GetEvaluatorFor(v).Evaluate(v) is { } type && IsScalarName(type))
                    ? values[index]
                    : null;
        }

        static bool IsScalarName(string type) => HlslTypeClassifier.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar;

        HlslCompilerSet? Parameter(FunctionDeclarationSyntax owner, ParameterSyntax parameter, bool isWhole)
        {
            if (IsResource(parameter.Type.Name))
            {
                return null;
            }

            // ライブラリの外部へ公開する関数は、呼び出し元の値が分からない。
            if (HlslLibrary.IsEmitted(program, owner))
            {
                return HlslCompilerSet.Both;
            }

            if (CallCompatibility.IsWriteback(parameter))
            {
                return null;
            }

            if (_entryPoints.Contains(owner.Name))
            {
                return HlslCompilerSet.Both;
            }

            if (compilation.GetReachableFunctions(program) is not { } reachable)
            {
                return null;
            }

            int index = owner.ParameterList.ToList().IndexOf(parameter);

            // 呼び出しごとに展開されるため、1 つでも実行時の値を渡していれば回数を特定できない。
            foreach (FunctionDeclarationSyntax caller in reachable.Where(f => f != owner))
            {
                foreach (InvocationExpressionSyntax call in caller.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => compilation.ResolveCallee(c, program) == owner))
                {
                    List<(ShaderSyntaxNode, string)> passed = [];

                    ExpressionSyntax? argument = call.ArgumentExpressions.ElementAtOrDefault(index);

                    // 構造体のメンバーは、渡した変数のメンバーに代入した値をたどる。
                    if (!isWhole)
                    {
                        argument = argument is IdentifierExpressionSyntax structure ? AssignedOnce(structure, structure.Name + TextOf(expression)[parameter.Name.Length..]) : null;
                    }

                    if (argument is not null
                        && Classify(argument, static _ => false, passed, depth + 1) is { } found and not HlslCompilerSet.None
                        && !IndexRangeAnalyzer.IsDead(call, constants, HlslConstantForm.Propagated))
                    {
                        sources.AddRange(passed);
                        return found;
                    }
                }
            }

            return null;
        }
    }

    /// <summary>リソースの <c>GetDimensions</c> だけが値を代入する変数か、そのメンバーの場合に、値を特定できないコンパイラ。</summary>
    /// <remarks>FXC は、構造化バッファの要素の大きさを定数として扱う。</remarks>
    private HlslCompilerSet? Dimension(BlockStatementSyntax body, ExpressionSyntax expression, string variable)
    {
        InvocationExpressionSyntax[] writers = [.. body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Where(c => c.ArgumentExpressions.Any(a => a.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == variable)))];

        if (writers is not [{ Target: MemberAccessExpressionSyntax { Name: "GetDimensions" } access } call]
            || call.DescendantTokens().Last().Span.Start > expression.DescendantTokens().First().Span.Start
            || _binder.GetEvaluatorFor(call).Evaluate(access.Target)?.Split('<')[0] is not { } resource
            || !IsResource(resource))
        {
            return null;
        }

        int index = call.ArgumentExpressions.ToList().FindIndex(a => TextOf(a) == TextOf(expression));

        return index < 0 ? null
            : index == 1 && resource.EndsWith("StructuredBuffer", StringComparison.Ordinal) ? HlslCompilerSet.Dxc
            : HlslCompilerSet.Both;

    }

    private static string TextOf(ExpressionSyntax value) => string.Concat(value.DescendantTokens().Select(t => t.Text));

    /// <summary>局所変数かそのメンバーに 1 回だけ代入した、使用する位置で必ず有効な値。</summary>
    /// <param name="use">変数を使用する位置。</param>
    /// <param name="path">変数の名前から始まる、値を参照する式の綴り。</param>
    private ExpressionSyntax? AssignedOnce(IdentifierExpressionSyntax use, string path)
    {
        if (HlslConstantEvaluator.FunctionOf(use)?.Body is not { } body
            || _binder.ResolveName(use) is not { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Initializer: null } }] })
        {
            return null;
        }

        IdentifierExpressionSyntax[] others = [.. body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == use.Name && !ReferenceEquals(i, use))];
        List<AssignmentExpressionSyntax> writers = [];

        foreach (IdentifierExpressionSyntax other in others)
        {
            ExpressionSyntax target = other;

            while (target.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax && (target.Parent is MemberAccessExpressionSyntax || ReferenceEquals(((ElementAccessExpressionSyntax)target.Parent).Target, target)))
            {
                target = (ExpressionSyntax)target.Parent;
            }

            switch (target.Parent)
            {
                case AssignmentExpressionSyntax assignment when ReferenceEquals(assignment.Left, target):
                    string written = TextOf(target);

                    // 別のメンバーへの代入は、値を変えない。
                    if (written == path || path.StartsWith(written + ".", StringComparison.Ordinal) || written.StartsWith(path + ".", StringComparison.Ordinal) || written.Contains('['))
                    {
                        writers.Add(assignment);
                    }

                    break;

                case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax:
                    return null;

                case InvocationExpressionSyntax call when compilation.ResolveCallee(call, program) is not { } callee || callee.ParameterList.Any(CallCompatibility.IsWriteback):
                    return null;
            }
        }

        return writers is [{ OperatorToken.Text: "=", Parent: ExpressionStatementSyntax { Parent: BlockStatementSyntax block } } only]
            && TextOf(only.Left) == path
            && use.Ancestors().Contains(block)
            && ReferenceEquals(only.OperatorToken.Source, use.Identifier.Source)
            && only.OperatorToken.Span.Start < use.Identifier.Span.Start
                ? only.Right
                : null;
    }

    /// <summary>変数か、そのメンバーを書き換える可能性があるか。</summary>
    private static bool IsChanged(ShaderSyntaxNode scope, string name)
    {
        return scope.DescendantNodesAndSelf().Any(node => node switch
        {
            AssignmentExpressionSyntax assignment => IsRoot(assignment.Left),
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } unary => IsRoot(unary.Operand),
            PostfixUnaryExpressionSyntax postfix => IsRoot(postfix.Operand),
            _ => false,
        });

        bool IsRoot(ExpressionSyntax target)
        {
            while (true)
            {
                switch (target)
                {
                    case ParenthesizedExpressionSyntax parenthesized:
                        target = parenthesized.Expression;
                        break;
                    case CastExpressionSyntax cast:
                        target = cast.Operand;
                        break;
                    case MemberAccessExpressionSyntax member:
                        target = member.Target;
                        break;
                    case ElementAccessExpressionSyntax element:
                        target = element.Target;
                        break;
                    default:
                        return target is IdentifierExpressionSyntax identifier && identifier.Name == name;
                }
            }
        }
    }

    private bool IsNumber(string type) => _binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Rows * shape.Columns == 1;

    private bool IsResource(string type) => !_binder.TypeSystem.TryDescribeNumeric(type, out _) && !_binder.IsStructType(type) && type is not "ConstantBuffer";

    private static bool HasModifier(VariableDeclarationSyntax declaration, string modifier)
        => declaration.HasModifier(modifier) || declaration.Type.ModifierTokens.Any(t => t.Text == modifier);

    private static HlslCompilerSet? Both(HlslCompilerSet? left, HlslCompilerSet? right) => (left, right) switch
    {
        (null, _) or (_, null) => null,
        (HlslCompilerSet.None, { } only) => only,
        ({ } only, HlslCompilerSet.None) => only,
        _ => left & right,
    };
}
