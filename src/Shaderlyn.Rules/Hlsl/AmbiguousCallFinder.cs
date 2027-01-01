using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>同じ優先順位の多重定義が複数ある呼び出し。</summary>
/// <param name="First">一方の候補。</param>
/// <param name="Second">もう一方の候補。</param>
/// <param name="Better">2 つの候補より優先される候補。これが存在する構成では、あいまいにならない。</param>
/// <param name="Compilers">あいまいな呼び出しとみなすコンパイラ。</param>
internal sealed record AmbiguousCall(
    FunctionDeclarationSyntax First, FunctionDeclarationSyntax Second, List<FunctionDeclarationSyntax> Better, HlslCompilerSet Compilers)
{
    /// <summary>候補を、画面に出す形にする。</summary>
    public string Description => $"{Describe(First)} と {Describe(Second)}";

    private static string Describe(FunctionDeclarationSyntax function)
        => $"{function.Name}({string.Join(", ", function.ParameterList.Select(p => string.Join(' ', p.ModifierTokens.Select(m => m.Text).Append(p.Type.Name)) + (p.IsArray ? "[]" : string.Empty)))})";
}

/// <summary>HLSL の関数の呼び出しのうち、どの多重定義を選ぶかをコンパイラが決められないものを探す。</summary>
internal sealed class AmbiguousCallFinder(ShaderCompilation compilation)
{
    /// <summary>数値と構造体のように、暗黙に変換できない組の費用。ほかのどの変換よりも大きい。</summary>
    private const ulong Unconvertible = 1UL << 56;

    /// <summary>float の値を返し、実引数がすべてリテラルなら、結果もリテラルとして扱われる組み込み関数。</summary>
    private static readonly FrozenSet<string> LiteralFunctions = new[]
    {
        "abs", "atan2", "clamp", "dot", "exp2", "floor", "fmod", "frac", "length", "lerp", "mad", "max", "min", "mul", "pow", "radians", "rcp",
        "round", "saturate", "sin", "sqrt", "step",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly Dictionary<AnalyzedProgram, Dictionary<DeclarationSyntax, int>> _order = [];

    /// <summary>あいまいな呼び出しかを判定する。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="invocation">対象の呼び出し。</param>
    /// <param name="accepting">実引数を渡せる宣言。</param>
    /// <param name="arguments">実引数。</param>
    /// <param name="argumentTypes">実引数の型。</param>
    /// <param name="isMethod">構造体のメソッドの呼び出しか。メソッドは、宣言の順序に関係なく候補になる。</param>
    /// <param name="literalTargets">リテラルを <c>out</c>・<c>inout</c> の仮引数に渡すために、受け付けない宣言。FXC は、候補に含める。</param>
    /// <returns>あいまいな候補の組。あいまいでない場合と、優先順位を特定できない場合は空。</returns>
    public IEnumerable<AmbiguousCall> Find(
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        List<FunctionDeclarationSyntax> accepting,
        ImmutableArray<ExpressionSyntax> arguments,
        string?[] argumentTypes,
        bool isMethod = false,
        IEnumerable<FunctionDeclarationSyntax>? literalTargets = null)
    {
        List<FunctionDeclarationSyntax> all = [.. accepting, .. literalTargets ?? []];

        if (binder.TypeSystem is not HlslTypeSystem || all.Count < 2 || arguments.IsEmpty)
        {
            return [];
        }

        List<FunctionDeclarationSyntax> visible = isMethod ? all : DeclaredBefore(binder.Program, invocation, all);

        if (visible.Count < 2)
        {
            return [];
        }

        HlslLanguageOptions language = binder.Program.Tree.Hlsl();
        Dictionary<(FunctionDeclarationSyntax First, FunctionDeclarationSyntax Second), AmbiguousCall> found = [];

        foreach (HlslDialect dialect in language.Dialects)
        {
            HlslCompilerSet compiler = dialect.Compiler == HlslCompiler.Fxc ? HlslCompilerSet.Fxc : HlslCompilerSet.Dxc;
            List<FunctionDeclarationSyntax> candidates = [.. visible.Where(f => (compiler == HlslCompilerSet.Fxc || accepting.Contains(f)) && CanWriteBack(binder, f, arguments, compiler))];

            if (candidates.Count < 2)
            {
                continue;
            }

            foreach (AmbiguousCall call in FindIn(binder, dialect, candidates, arguments, argumentTypes))
            {
                found[(call.First, call.Second)] = found.TryGetValue((call.First, call.Second), out AmbiguousCall? known)
                    ? known with { Compilers = known.Compilers | call.Compilers, Better = [.. known.Better.Union(call.Better)] }
                    : call;
            }
        }

        return found.Values;
    }

    /// <summary><c>out</c>・<c>inout</c> の仮引数に渡す実引数に、書き込めるか。const の変数などに書き込む候補は、選ばれない。</summary>
    private bool CanWriteBack(ExpressionTypeBinder binder, FunctionDeclarationSyntax function, ImmutableArray<ExpressionSyntax> arguments, HlslCompilerSet compiler)
        => function.ParameterList.Zip(arguments).All(p => CallCompatibility.DirectionOf(p.First).Length == 0
            || IsLiteral(p.Second)
            || new HlslWriteTarget(compilation, binder.Program).Describe(p.Second, operand: null) is not { } problem
            || !problem.Rejecting.HasFlag(compiler));

    /// <summary>符号も演算も付けていないリテラルか。</summary>
    public static bool IsLiteral(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsLiteral(parenthesized.Expression),
        LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } => true,
        _ => false,
    };

    private IEnumerable<AmbiguousCall> FindIn(
        ExpressionTypeBinder binder,
        HlslDialect dialect,
        List<FunctionDeclarationSyntax> visible,
        ImmutableArray<ExpressionSyntax> arguments,
        string?[] argumentTypes)
    {
        string[] signatures = [.. visible.Select(f => DescribeSignature(f, dialect.Compiler == HlslCompiler.Fxc))];

        if (signatures.Distinct(StringComparer.Ordinal).Count() < 2)
        {
            yield break;
        }

        ulong[] costs = new ulong[visible.Count];
        ImmutableArray<ParameterSyntax>[] parameters = [.. visible.Select(f => f.ParameterList.ToImmutableArray())];

        for (int i = 0; i < arguments.Length; i++)
        {
            // どの候補の仮引数も同じ型なら、型を特定できない実引数でも、優先順位に影響しない。
            if (parameters.Select(p => DescribeParameter(p[i], fxc: false)).Distinct(StringComparer.Ordinal).Count() == 1)
            {
                continue;
            }

            for (int c = 0; c < visible.Count; c++)
            {
                if (CostOf(binder, arguments[i], argumentTypes[i], parameters[c][i], dialect) is not { } cost)
                {
                    yield break;
                }

                costs[c] += cost;
            }
        }

        HlslCompilerSet compiler = dialect.Compiler == HlslCompiler.Fxc ? HlslCompilerSet.Fxc : HlslCompilerSet.Dxc;

        for (int a = 0; a < visible.Count; a++)
        {
            for (int b = a + 1; b < visible.Count; b++)
            {
                if (costs[a] == costs[b] && costs[a] < Unconvertible && signatures[a] != signatures[b])
                {
                    yield return new AmbiguousCall(visible[a], visible[b], [.. visible.Where((_, i) => costs[i] < costs[a])], compiler);
                }
            }
        }
    }

    private ulong? CostOf(
        ExpressionTypeBinder binder, ExpressionSyntax argument, string? argumentType, ParameterSyntax parameter, HlslDialect dialect)
    {
        if (parameter.IsArray || argumentType is null)
        {
            return null;
        }

        bool numericArgument = HlslTypeClassifier.TryDescribeNumeric(argumentType, out ShaderNumericShape value);
        bool numericParameter = HlslTypeClassifier.TryDescribeNumeric(parameter.Type.Name, out ShaderNumericShape target);

        if (!numericArgument || !numericParameter)
        {
            return (numericArgument && binder.IsStructType(parameter.Type.Name)) || (numericParameter && binder.IsStructType(argumentType)) ? Unconvertible : null;
        }

        bool fxc = dialect.Compiler == HlslCompiler.Fxc;
        string? literal = LiteralTypeOf(argument, fxc);

        if (literal is not null)
        {
            value = value with { BaseName = literal };
        }
        else if (TypedLiteralOf(argument, dialect) is { } typed)
        {
            value = value with { BaseName = typed };
        }
        else if (ContainsCompilerSpecificLiteral(argument))
        {
            return null;
        }

        string direction = CallCompatibility.DirectionOf(parameter);

        // out は書き戻す変換だけを、inout は渡す変換と書き戻す変換の両方を数える。
        ulong? pass = direction == "out" ? 0 : HlslOverloadCost.Of(value, isLiteral: literal is not null and not "uint", target, dialect);
        ulong? writeBack = direction.Length == 0 || IsLiteral(argument) ? 0 : HlslOverloadCost.Of(target, isLiteral: false, value, dialect);
        return pass + writeBack;
    }

    /// <summary>リテラルだけから作る式の成分の型を求める。</summary>
    /// <param name="expression">対象の式。</param>
    /// <param name="fxc">FXC の規則で求めるか。FXC は、16 進数と 8 進数を uint の値とみなす。</param>
    /// <returns><c>int</c>・<c>float</c>・<c>uint</c>。リテラルとして扱われない式の場合は <see langword="null"/>。</returns>
    private string? LiteralTypeOf(ExpressionSyntax expression, bool fxc)
    {
        switch (expression)
        {
            // FXC は、整数の l を無視する。
            case LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.NumericLiteralToken } token } when IsUntyped(token, fxc):
                return IsRadixPrefixed(token.Text) ? (fxc && ShaderLiteral.GetSuffix(token).Length == 0 ? "uint" : "int") : token.Text.AsSpan().ContainsAny('.', 'e', 'E') ? "float" : "int";

            case ParenthesizedExpressionSyntax { Expression: { } inner }:
                return LiteralTypeOf(inner, fxc);

            case PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.TildeToken } unary:
                return LiteralTypeOf(unary.Operand, fxc);

            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" or "<<" or ">>" or "&" or "|" or "^" } binary:
                return Combine(LiteralTypeOf(binary.Left, fxc), LiteralTypeOf(binary.Right, fxc));

            case ConditionalExpressionSyntax conditional:
                return Combine(LiteralTypeOf(conditional.WhenTrue, fxc), LiteralTypeOf(conditional.WhenFalse, fxc));

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } swizzle when swizzle.Name.All(c => c is 'x' or 'r'):
                return LiteralTypeOf(swizzle.Target, fxc);

            case InvocationExpressionSyntax { TargetName: { } name } call when LiteralFunctions.Contains(name) && compilation.GetFunctionDeclarations(name).IsEmpty:
                string?[] types = [.. call.ArgumentExpressions.Select(a => LiteralTypeOf(a, fxc))];

                return types.Any(t => t is null or "uint") ? null
                    : types.Contains("float") ? "float"
                    : name is "abs" or "clamp" or "max" or "min" ? "int"
                    : null;

            default:
                return null;
        }
    }

    private static bool IsUntyped(ShaderSyntaxToken token, bool fxc)
        => ShaderLiteral.GetSuffix(token) is var suffix
           && (suffix.Length == 0 || (fxc && suffix is "l" or "L" && (IsRadixPrefixed(token.Text) || !token.Text.AsSpan().ContainsAny('.', 'e', 'E'))));

    /// <summary><c>1.0h</c>・<c>1.0l</c>・<c>1l</c> の成分の型。ほかの式では <see langword="null"/>。</summary>
    private string? TypedLiteralOf(ExpressionSyntax expression, HlslDialect dialect) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => TypedLiteralOf(parenthesized.Expression, dialect),
        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken } unary => TypedLiteralOf(unary.Operand, dialect),
        LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.NumericLiteralToken } token } when !IsRadixPrefixed(token.Text) => ShaderLiteral.GetSuffix(token) switch
        {
            "h" or "H" => dialect.Compiler == HlslCompiler.Fxc || dialect.Features.SixteenBitTypes ? "half" : "float",
            "l" or "L" => token.Text.AsSpan().ContainsAny('.', 'e', 'E') ? "double" : "int",
            _ => null,
        },
        BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" } binary => (TypedLiteralOf(binary.Left, dialect), TypedLiteralOf(binary.Right, dialect)) switch
        {
            ({ } left, null) when LiteralTypeOf(binary.Right, dialect.Compiler == HlslCompiler.Fxc) is { } right && (left != "int" || right == "int") => left,
            (null, { } right) when LiteralTypeOf(binary.Left, dialect.Compiler == HlslCompiler.Fxc) is { } left && (right != "int" || left == "int") => right,
            ({ } left, { } right) when left == right => left,
            _ => null,
        },
        _ => null,
    };

    private static string? Combine(string? left, string? right)
        => left is null || right is null || left == "uint" || right == "uint" ? null : left == "float" || right == "float" ? "float" : "int";

    /// <summary>コンパイラと HLSL のバージョンで型の変わるリテラル (<c>1.0h</c>・<c>1L</c>・16 進数) を含むか。</summary>
    private static bool ContainsCompilerSpecificLiteral(ExpressionSyntax argument)
        => argument.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>().Any(l =>
            l.Token.Kind == ShaderSyntaxKind.NumericLiteralToken
            && (IsRadixPrefixed(l.Token.Text) || ShaderLiteral.GetSuffix(l.Token).Any(c => c is 'h' or 'H' or 'l' or 'L')));

    private static bool IsRadixPrefixed(string text) => text.Length > 1 && text[0] == '0' && (char.IsAsciiDigit(text[1]) || text[1] is 'x' or 'X') && !text.Contains('.');

    private static string DescribeSignature(FunctionDeclarationSyntax function, bool fxc)
        => string.Join(',', function.ParameterList.Select(p => DescribeParameter(p, fxc)));

    private static string DescribeParameter(ParameterSyntax parameter, bool fxc)
        => string.Join(' ', parameter.Type.DescendantTokens().Concat(parameter.AllArrayRanks).Select(t => t.Text).Prepend(CallCompatibility.DescribeHlslModifiers(parameter, fxc)));

    /// <summary>呼び出しより前に宣言した関数だけに絞る。後の宣言は、コンパイラの候補にならない。</summary>
    private List<FunctionDeclarationSyntax> DeclaredBefore(
        AnalyzedProgram program, InvocationExpressionSyntax invocation, List<FunctionDeclarationSyntax> declarations)
    {
        if (!_order.TryGetValue(program, out Dictionary<DeclarationSyntax, int>? order))
        {
            order = new(ReferenceEqualityComparer.Instance);

            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                order.TryAdd(declaration, order.Count);
            }

            _order.Add(program, order);
        }

        return invocation.Ancestors().OfType<DeclarationSyntax>().LastOrDefault() is { } container && order.TryGetValue(container, out int position)
            ? [.. declarations.Where(d => order.TryGetValue(d, out int at) && at <= position)]
            : [];
    }
}
