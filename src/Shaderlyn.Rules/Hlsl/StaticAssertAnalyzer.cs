using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>条件が成り立たないか、条件が定数式ではない <c>_Static_assert</c> を報告する (HL0396)。</summary>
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

        if (parts.Condition.Any(t => dependent.Contains(t.Text)))
        {
            CheckInstances(declaration, keyword, parts.Condition, (tokens[1], tokens.Last(t => t.Kind == ShaderSyntaxKind.CloseParenToken)), scope);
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

    /// <summary>テンプレートの引数を書いた使用のそれぞれについて、引数を条件に当てはめて検査する。</summary>
    private static void CheckInstances(IncompleteDeclarationSyntax declaration, ShaderSyntaxToken keyword, ImmutableArray<ShaderSyntaxToken> condition, (ShaderSyntaxToken Open, ShaderSyntaxToken Close) parentheses, Scope scope)
    {
        if (declaration.Ancestors().OfType<TemplateDeclarationSyntax>().ToArray() is not [{ Declaration: { } templated } template])
        {
            return;
        }

        string? name = (templated as FunctionDeclarationSyntax)?.Name ?? (templated as StructDeclarationSyntax)?.Name;
        CompilationUnitSyntax root = scope.Program.Tree.Root;

        // 特殊化した宣言は、別の本体を持つ。
        if (name is null || root.DescendantNodesAndSelf().OfType<TemplateDeclarationSyntax>().Count(t => ((t.Declaration as FunctionDeclarationSyntax)?.Name ?? (t.Declaration as StructDeclarationSyntax)?.Name) == name) != 1)
        {
            return;
        }

        foreach (ShaderSyntaxNode use in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Where(n => !n.Ancestors().Any(a => a is TemplateDeclarationSyntax)))
        {
            // f(v) は、実引数の型から引数が決まる。
            if (use is InvocationExpressionSyntax { HasTypeArguments: false, Target: IdentifierExpressionSyntax called } deduced && called.Name == name && templated is FunctionDeclarationSyntax function
                && HlslTokenExpression.Create(condition, declaration, scope.IsNumeric) is { } general
                && root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Count(f => f.Name == name) == 1
                && HlslTemplateArguments.Infer(template.ParameterNames, function, deduced, scope.Types, scope.Compilation) is { } inferred
                && Fails(general, scope, inferred))
            {
                string written = string.Join(", ", template.ParameterNames.Select(p => inferred.Types.TryGetValue(p, out HlslValueType type) ? type.ToString() : inferred.Values.TryGetValue(p, out double value) ? value.ToString(CultureInfo.InvariantCulture) : p));
                scope.Report(declaration, keyword, HlslCompilerSet.Dxc, $"{keyword.Text} の条件が成り立ちません。{name}<{written}> を使用しています");
                return;
            }

            ImmutableArray<ShaderSyntaxToken> arguments = use switch
            {
                GenericNameExpressionSyntax generic when generic.Name == name && templated is FunctionDeclarationSyntax => generic.TypeArguments,
                InvocationExpressionSyntax { HasTypeArguments: true } call when call.TargetName == name && templated is FunctionDeclarationSyntax => call.TypeArgumentTokens,
                TypeSyntax type when type.NameToken.Text == name && templated is StructDeclarationSyntax => type.TemplateArguments,
                _ => [],
            };

            // 引数が 1 つのトークンの場合だけ当てはめる。
            ShaderSyntaxToken[] values = [.. arguments.IsDefault ? [] : arguments.Where(t => t.Kind != ShaderSyntaxKind.CommaToken)];

            if (values.Length == 0 || values.Length != template.ParameterNames.Length || arguments.Length != (values.Length * 2) - 1)
            {
                continue;
            }

            ImmutableArray<ShaderSyntaxToken> substituted = [.. condition.SelectMany(t => template.ParameterNames.IndexOf(t.Text) is >= 0 and var index
                ? values[index].Kind == ShaderSyntaxKind.IdentifierToken || scope.IsNumeric(values[index].Text) ? [values[index]] : new[] { parentheses.Open, values[index], parentheses.Close }
                : [t])];

            if (HlslTokenExpression.Create(substituted, use, scope.IsNumeric) is { } instance && Fails(instance, scope))
            {
                scope.Report(declaration, keyword, HlslCompilerSet.Dxc, $"{keyword.Text} の条件が成り立ちません。{name}<{string.Join(", ", values.Select(v => v.Text))}> を使用しています");
                return;
            }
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
