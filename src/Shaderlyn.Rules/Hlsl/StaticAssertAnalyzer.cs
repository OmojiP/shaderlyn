using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>条件が成り立たないか、条件が定数式ではない <c>_Static_assert</c> を報告する (HL0412)。</summary>
/// <remarks>規則は、DXC 1.10 の結果に基づく。DXC は、呼び出さない関数の中の表明も検査する。FXC は <c>_Static_assert</c> を認識しない (HL0003)。</remarks>
internal sealed class StaticAssertAnalyzer : HlslNodeAnalyzer
{
    private const int MaxDepth = 8;

    /// <summary>DXC が、定数の引数でも定数式として計算しないことを確認した組み込み関数。</summary>
    private static readonly FrozenSet<string> NonConstantIntrinsics = new[]
    {
        "abs", "all", "and", "any", "asfloat", "asint", "ceil", "clamp", "countbits", "dot", "exp", "f32tof16", "firstbithigh", "firstbitlow", "floor", "fmod",
        "frac", "isinf", "isnan", "ldexp", "length", "lerp", "log2", "mad", "or", "pow", "radians", "rcp", "reversebits", "round", "rsqrt", "saturate", "select",
        "sign", "sin", "sqrt", "step", "trunc",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.FailedStaticAssert;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not IncompleteDeclarationSyntax { Tokens: [{ Text: "_Static_assert" or "static_assert" } keyword, { Kind: ShaderSyntaxKind.OpenParenToken }, ..] tokens } declaration
            || Split(tokens) is not { } parts)
        {
            return;
        }

        if (parts.Message is [{ Kind: not ShaderSyntaxKind.StringLiteralToken }, ..] or [])
        {
            scope.Report(declaration, keyword, HlslCompilerSet.Dxc, $"{keyword.Text} の 2 番目の引数には、文字列を書いてください");
            return;
        }

        HashSet<string> dependent = [.. declaration.Ancestors().OfType<TemplateDeclarationSyntax>().SelectMany(t => t.ParameterNames)];

        // テンプレートの引数を使用する条件は、TemplateInstanceAnalyzer が検査する。
        if (parts.Condition.Any(t => dependent.Contains(t.Text)))
        {
            return;
        }

        if (DescribeDifferentTypes(parts.Condition, declaration, scope) is { } different)
        {
            scope.Report(declaration, keyword, HlslCompilerSet.Dxc, $"{keyword.Text} の条件が成り立ちません。{different}");
            return;
        }

        if (HlslTokenExpression.Create(parts.Condition, declaration, scope.IsNumeric) is not { } condition)
        {
            return;
        }

        if (UsesMember(condition))
        {
            if (dependent.Count == 0 && ValuesOfMembers(condition, scope) is { } members && Fails(condition, scope, new HlslTemplateArguments(ImmutableDictionary<string, HlslValueType>.Empty, members)))
            {
                scope.Report(declaration, keyword, HlslCompilerSet.Dxc, $"{keyword.Text} の条件が成り立ちません");
            }

            return;
        }

        if (dependent.Count == 0 && FindVariable(condition, scope) is { } variable)
        {
            scope.Report(declaration, keyword, HlslCompilerSet.Dxc, $"{keyword.Text} の条件は定数式にしてください。{variable} の値は、定数式では使用できません");
            return;
        }

        string message = parts.Message is { } text ? $" ({string.Concat(text.Select(t => t.Text))})" : string.Empty;

        foreach ((SymbolCondition when, bool _) in scope.Types.Find(declaration, () => Fails(condition, scope) ? [true] : Array.Empty<bool>()))
        {
            scope.Report(declaration, keyword, HlslCompilerSet.Dxc, $"{keyword.Text} の条件が成り立ちません{message}", when);
        }
    }

    /// <summary>括弧の中を、条件と文字列に分ける。</summary>
    /// <returns>条件と文字列のトークン。文字列を省略した場合、<c>Message</c> は <see langword="null"/>。括弧が閉じていない場合は <see langword="null"/>。</returns>
    internal static (ImmutableArray<ShaderSyntaxToken> Condition, ImmutableArray<ShaderSyntaxToken>? Message)? Split(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int depth = 0;
        int comma = -1;

        for (int i = 1; i < tokens.Length; i++)
        {
            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    depth++;
                    break;

                case ShaderSyntaxKind.CommaToken when depth == 1:
                    comma = i;
                    break;

                case ShaderSyntaxKind.CloseParenToken when --depth == 0:
                    return comma < 0 ? (tokens[2..i], null) : (tokens[2..comma], tokens[(comma + 1)..i]);
            }
        }

        return null;
    }

    /// <summary><c>is_same&lt;T, __decltype(式)&gt;::value</c> の 2 つの型が異なる場合に、その内容を返す。</summary>
    /// <remarks>変数を指す式 (<c>++i</c>・代入) の <c>__decltype</c> は参照の型になり、リテラルの型は使用する位置で変わるため、対象にしない。</remarks>
    private static string? DescribeDifferentTypes(ImmutableArray<ShaderSyntaxToken> condition, IncompleteDeclarationSyntax declaration, Scope scope)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = condition is [_, { Kind: ShaderSyntaxKind.ColonColonToken }, ..] ? condition[2..] : condition;

        if (tokens is [{ Text: "is_same" }, { Text: "<" }, { } first, { Kind: ShaderSyntaxKind.CommaToken }, { } second, { Text: ">" }, { Kind: ShaderSyntaxKind.ColonColonToken }, { Text: "value" }])
        {
            return IsDistinct(first.Text, out ShaderNumericShape one) && IsDistinct(second.Text, out ShaderNumericShape two) && one != two ? $"{first.Text} と {second.Text} は異なる型です" : null;
        }

        if (tokens is not [{ Text: "is_same" }, { Text: "<" }, { } written, { Kind: ShaderSyntaxKind.CommaToken }, { Text: "__decltype" }, { Kind: ShaderSyntaxKind.OpenParenToken }, .. { Length: > 0 } inner, { Kind: ShaderSyntaxKind.CloseParenToken }, { Text: ">" }, { Kind: ShaderSyntaxKind.ColonColonToken }, { Text: "value" }]
            || HlslTokenExpression.CreateOperand(inner, declaration, scope.IsNumeric) is not { } operand
            || (LiteralAwareType(operand, scope) is null && !(operand is IdentifierExpressionSyntax or InvocationExpressionSyntax { HasTypeArguments: false } or PrefixUnaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "~" or "!" } or BinaryExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.CommaToken }))
            || (LiteralAwareType(operand, scope) is null && operand.DescendantNodesAndSelf().Any(n => n is LiteralExpressionSyntax or IdentifierExpressionSyntax { Name: "true" or "false" })))
        {
            return null;
        }

        if (LiteralAwareType(operand, scope) is { } literal)
        {
            return IsDistinct(written.Text, out ShaderNumericShape named) && (literal.StartsWith("literal", StringComparison.Ordinal) || (IsDistinct(literal, out ShaderNumericShape typed) && typed != named))
                ? $"式の型は {literal} で、{written.Text} ではありません"
                : null;
        }

        ExpressionTypeEvaluator evaluator = scope.Binder.GetEvaluatorFor(declaration);

        return TypeOf(operand) is { } actual && IsDistinct(written.Text, out ShaderNumericShape expected) && IsDistinct(actual, out ShaderNumericShape found) && expected != found
            ? $"式の型は {actual} で、{written.Text} ではありません"
            : null;

        // half と、bool と half 以外の型の演算は、16 ビット型が有効な場合は half、無効な場合は float になる。
        string? TypeOf(ExpressionSyntax expression)
        {
            if (expression is ParenthesizedExpressionSyntax parenthesized)
            {
                return TypeOf(parenthesized.Expression);
            }

            string? type = evaluator.Evaluate(expression);

            if (expression is not BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" } binary
                || TypeOf(binary.Left) is not { } left || TypeOf(binary.Right) is not { } right
                || !scope.Compilation.TypeSystem.TryDescribeNumeric(left, out ShaderNumericShape one) || !scope.Compilation.TypeSystem.TryDescribeNumeric(right, out ShaderNumericShape two)
                || (one.BaseName != "half" && two.BaseName != "half"))
            {
                return type;
            }

            string other = one.BaseName == "half" ? two.BaseName : one.BaseName;

            if (other is "half" or "bool" or "float" or "double")
            {
                return type;
            }

            string? combined = IntrinsicArgumentTypeAnalyzer.SixteenBitTypes((HlslLanguageOptions)scope.Program.Tree.Language) switch { true => "half", false => "float", null => null };
            return combined is not null && one.Kind == ShaderNumericKind.Scalar && two.Kind == ShaderNumericKind.Scalar ? combined
                : combined is not null && type is not null && scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) ? combined + type[shape.BaseName.Length..] : null;
        }

        bool IsDistinct(string name, out ShaderNumericShape shape)
            => scope.Compilation.TypeSystem.TryDescribeNumeric(name, out shape) && shape.BaseName is "bool" or "int" or "uint" or "int64_t" or "uint64_t" or "float" or "double" or "half";
    }

    /// <summary>リテラルとその演算、リテラルを渡した関数の呼び出しの型。接尾辞のないリテラルは <c>literal int</c> か <c>literal float</c>。</summary>
    /// <returns>型の名前。リテラル以外を含む式と、特定できない場合は <see langword="null"/>。</returns>
    private static string? LiteralAwareType(ExpressionSyntax expression, Scope scope)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return LiteralAwareType(parenthesized.Expression, scope);

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "+" or "-" } unary:
                return LiteralAwareType(unary.Operand, scope);

            case LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.NumericLiteralToken } token }:
                bool isFloating = scope.Binder.GetFloatingLiteral(token) is not null;

                return ShaderLiteral.GetSuffix(token).ToLowerInvariant() switch
                {
                    "" => isFloating ? "literal float" : "literal int",
                    "f" => "float",
                    "l" => isFloating ? "double" : "int",
                    "u" or "ul" or "lu" => "uint",
                    "ll" => "int64_t",
                    "ull" or "llu" => "uint64_t",
                    _ => null,
                };

            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" } binary when LiteralAwareType(binary.Left, scope) is { } left && LiteralAwareType(binary.Right, scope) is { } right:
                // DXC は、int64_t と uint の演算を uint64_t で計算する。
                if ((left, right) is ("int64_t", "uint") or ("uint", "int64_t"))
                {
                    return "uint64_t";
                }

                string wider = Array.IndexOf(Ranks, left) >= Array.IndexOf(Ranks, right) ? left : right;

                // 型の決まった整数と literal float の演算は、float になる。
                return wider == "literal float" && !(left.StartsWith("literal", StringComparison.Ordinal) && right.StartsWith("literal", StringComparison.Ordinal))
                    ? "float"
                    : wider;

            // 型の決まった引数がどれも完全に一致する多重定義が 1 つの場合は、その関数を呼び出す。
            case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } call when scope.Compilation.GetFunctionDeclarations(name, scope.Program) is { IsDefaultOrEmpty: false } functions:
                string?[] arguments = [.. call.ArgumentExpressions.Select(a => LiteralAwareType(a, scope))];

                return arguments.Length > 0 && arguments.All(a => a is not null) && arguments.Any(a => !a!.StartsWith("literal", StringComparison.Ordinal))
                    && functions.Where(f => f.ParameterList.Count() == arguments.Length
                        && f.ParameterList.Zip(arguments).All(p => p.Second!.StartsWith("literal", StringComparison.Ordinal) || (!p.First.IsArray && p.First.Type.Name == p.Second))).ToArray() is [{ } called]
                        ? called.ReturnType.Name
                        : null;

            default:
                return null;
        }
    }

    /// <summary>リテラルの演算の型の強さ。後ろの型ほど強い。</summary>
    private static readonly string[] Ranks = ["literal int", "int", "uint", "int64_t", "uint64_t", "literal float", "float", "double"];

    /// <summary>テンプレートの引数を当てはめると、条件が成り立たないか。</summary>
    private static bool Fails(ExpressionSyntax condition, Scope scope, HlslTemplateArguments arguments)
    {
        (scope.Constants.AssumedNames, scope.Constants.AssumedTypes) = (arguments.Values, arguments.Types);
        bool fails = Fails(condition, scope);
        (scope.Constants.AssumedNames, scope.Constants.AssumedTypes) = (ImmutableDictionary<string, double>.Empty, ImmutableDictionary<string, HlslValueType>.Empty);
        return fails;
    }

    /// <summary>表明を含む構造体の <c>static const</c> のメンバーの値。値を特定できないメンバーを使用する場合は <see langword="null"/>。</summary>
    private static ImmutableDictionary<string, double>? ValuesOfMembers(ExpressionSyntax condition, Scope scope)
    {
        ImmutableDictionary<string, double> values = ImmutableDictionary<string, double>.Empty;

        if (condition.FirstAncestorOrDefault<StructDeclarationSyntax>() is not { BaseType: null, Name: { } owner } structure)
        {
            return null;
        }

        foreach (IdentifierExpressionSyntax identifier in condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => structure.Fields.Any(f => f.Variables.Any(v => v.Name == i.Name))))
        {
            if (!scope.Binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty || scope.Constants.Member(owner, identifier.Name) is not { IsInteger: true } value)
            {
                return null;
            }

            values = values.SetItem(identifier.Name, value.Value);
        }

        return values;
    }

    private static bool Fails(ExpressionSyntax condition, Scope scope)
        => condition is BinaryExpressionSyntax { OperatorToken.Text: "&&" } both
            ? Fails(both.Left, scope) || (scope.Constants.Evaluate(both.Left) is { Form: not HlslConstantForm.Propagated, Value: not 0 } && Fails(both.Right, scope))
            : scope.Constants.Evaluate(condition) is { Form: not HlslConstantForm.Propagated, Value: 0 }
           && !condition.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(e => IsInexact(e, scope));

    /// <summary>計算した値が、コンパイラの値と異なる可能性があるか。負の値は、符号なし整数では大きな値になる。</summary>
    private static bool IsInexact(ExpressionSyntax expression, Scope scope) => expression switch
    {
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "-", Operand: LiteralExpressionSyntax literal } => HasUnsignedSuffix(literal),
        BinaryExpressionSyntax { OperatorToken.Text: "==" or "!=" } binary => !IsInteger(binary.Left, scope) || !IsInteger(binary.Right, scope),
        BinaryExpressionSyntax { OperatorToken.Text: "-" or "*" or "/" or "+" or "%" } or PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "~" } or IdentifierExpressionSyntax or CastExpressionSyntax
            => scope.Constants.Evaluate(expression) is { Value: < 0 } && expression.DescendantNodesAndSelf().Any(n => n is IdentifierExpressionSyntax or CastExpressionSyntax || (n is LiteralExpressionSyntax literal && HasUnsignedSuffix(literal))),
        _ => false,
    };

    private static bool IsInteger(ExpressionSyntax expression, Scope scope) => scope.Constants.Evaluate(expression) is { IsInteger: true };

    private static bool HasUnsignedSuffix(LiteralExpressionSyntax literal) => literal.Token.Text.EndsWith("u", StringComparison.OrdinalIgnoreCase);

    /// <summary>条件の中の、定数式では使用できない値を探す。</summary>
    /// <returns>値の説明。存在しないか、特定できない場合は <see langword="null"/>。</returns>
    private static string? FindVariable(ExpressionSyntax expression, Scope scope, int depth = 0)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return FindVariable(parenthesized.Expression, scope, depth);

            case PrefixUnaryExpressionSyntax unary:
                return FindVariable(unary.Operand, scope, depth);

            case CastExpressionSyntax cast:
                return FindVariable(cast.Operand, scope, depth);

            // 左辺だけで結果が決まる場合、DXC は右辺を評価しない。
            case BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" } logical:
                return FindVariable(logical.Left, scope, depth)
                    ?? (scope.Constants.Evaluate(logical.Left) is { } left && (left.Value != 0) == (logical.OperatorToken.Text == "&&") ? FindVariable(logical.Right, scope, depth) : null);

            case BinaryExpressionSyntax binary:
                return FindVariable(binary.Left, scope, depth) ?? FindVariable(binary.Right, scope, depth);

            case ConditionalExpressionSyntax conditional:
                return FindVariable(conditional.Condition, scope, depth)
                    ?? (scope.Constants.Evaluate(conditional.Condition) is { } chosen ? FindVariable(chosen.Value != 0 ? conditional.WhenTrue : conditional.WhenFalse, scope, depth) : null);

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Target: IdentifierExpressionSyntax owner }:
                return Declarations(owner, scope) is { Length: > 0 } ? $"'{owner.Name}'" : null;

            case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax array }:
                return Declarations(array, scope) is { Length: > 0 } ? $"'{array.Name}'" : null;

            case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } call
                when !scope.Binder.CallsNonGlobalFunction(call, name) && !scope.IsNumeric(name)
                     && (scope.Compilation.TypeSystem.IsKnownFunction(name, scope.Program.Tree) ? NonConstantIntrinsics.Contains(name) : !scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsDefaultOrEmpty):
                return $"関数 '{name}'";

            case IdentifierExpressionSyntax identifier when Declarations(identifier, scope) is { Length: > 0 } declarations && declarations.All(d => IsVariable(d, scope, depth)):
                return $"'{identifier.Name}'";

            default:
                return null;
        }
    }

    /// <summary>条件の名前が、表明を含む構造体のメンバーを指す可能性があるか。メンバーは、同じ名前のグローバル変数より優先される。</summary>
    private static bool UsesMember(ExpressionSyntax condition)
        => condition.FirstAncestorOrDefault<StructDeclarationSyntax>() is { } structure
           && condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => structure.BaseType is not null || structure.Fields.Any(f => f.Variables.Any(v => v.Name == i.Name)));

    /// <summary>名前が指す変数と仮引数。構造体のメンバーの可能性がある場合は空。</summary>
    private static SyntaxNode[] Declarations(IdentifierExpressionSyntax identifier, Scope scope)
    {
        NameResolution resolved = scope.Binder.ResolveName(identifier);
        bool mayBeMember = resolved.Kind != DeclaredNameKind.Local && identifier.Ancestors().OfType<StructDeclarationSyntax>().Any();
        return mayBeMember || resolved.Candidates.IsDefaultOrEmpty ? [] : [.. resolved.Candidates.Select(c => c.Declarator)];
    }

    /// <summary>宣言した値を、DXC が定数式として扱わないか。浮動小数とベクトルの変数は、<c>static const</c> でも定数式ではない。</summary>
    private static bool IsVariable(SyntaxNode declarator, Scope scope, int depth) => declarator switch
    {
        ParameterSyntax => true,
        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable
            => !Has(declaration, "const")
               || (declaration.Parent is CompilationUnitSyntax or ConstantBufferDeclarationSyntax && !Has(declaration, "static"))
               || (scope.Compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out ShaderNumericShape shape) && (shape.Kind != ShaderNumericKind.Scalar || shape.BaseName is "float" or "half" or "double"))
               || (variable.Initializer is { } initializer && FindVariable(initializer, scope, depth + 1) is not null),
        _ => false,
    };

    private static bool Has(VariableDeclarationSyntax declaration, string modifier)
        => declaration.HasModifier(modifier) || declaration.Type.ModifierTokens.Any(t => t.Text == modifier);
}
