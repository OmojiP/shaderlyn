using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>定数でないか、範囲外か、省略できない場所で省略した配列の大きさを報告する (HL0406)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、大きさの式と宣言の場所を変えてコンパイルした結果に基づく。</remarks>
internal sealed class ArraySizeAnalyzer : HlslNodeAnalyzer
{
    private const int MaxElements = 65536;
    private const int MaxDepth = 8;
    private const string OmittedWithoutInitializer = "配列の大きさを省略できるのは、初期化子を書いた変数の、最初の次元だけです";

    /// <summary>FXC が、定数を渡しても整数の定数式として受け付けない組み込み関数。</summary>
    private static readonly FrozenSet<string> NonConstantInFxc = FrozenSet.Create(
        StringComparer.Ordinal, "asuint", "asint", "asfloat", "firstbithigh", "firstbitlow", "countbits", "reversebits", "mad");

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidArraySize;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case VariableDeclaratorSyntax { ArrayRankTokens.IsEmpty: false } variable:
                Check(variable, variable.ArrayRankTokens, scope);
                break;

            // typedef で大きさを省略した配列の型。FXC は、typedef の宣言を誤りにする。
            case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.ArrayRanks: [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }, ..] } declaration } aliased:
                if (declaration.Parent is StructDeclarationSyntax)
                {
                    scope.Report(aliased, declaration.Type.NameToken, HlslCompilerSet.Dxc, "構造体のフィールドの配列の大きさは省略できません");
                }
                else if (aliased.Initializer is null)
                {
                    scope.Report(aliased, declaration.Type.NameToken, HlslCompilerSet.Dxc, OmittedWithoutInitializer);
                }

                break;

            case ParameterSyntax { ArrayRankTokens.IsEmpty: false } parameter:
                Check(parameter, parameter.ArrayRankTokens, scope);
                break;

            case TypedefDeclarationSyntax typedef when typedef.Tokens.All(t => t.Kind != ShaderSyntaxKind.CommaToken):
                Check(typedef, [.. typedef.Tokens.SkipWhile(t => t.Kind != ShaderSyntaxKind.OpenBracketToken)], scope);
                break;
        }
    }

    private static void Check(ShaderSyntaxNode declaration, ImmutableArray<ShaderSyntaxToken> ranks, Scope scope)
    {
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>> dimensions = Split(ranks);
        HashSet<string> dependent = [.. declaration.Ancestors().OfType<TemplateDeclarationSyntax>().SelectMany(t => t.ParameterNames)];
        ImmutableArray<ExpressionSyntax?>.Builder sizes = ImmutableArray.CreateBuilder<ExpressionSyntax?>(dimensions.Length);

        for (int i = 0; i < dimensions.Length; i++)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = dimensions[i];
            ShaderSyntaxToken at = tokens.Length > 2 ? tokens[1] : tokens[0];

            if (tokens.Length <= 2)
            {
                CheckOmitted(declaration, at, isFirst: i == 0, scope);
                sizes.Add(null);
                continue;
            }

            if (tokens[1].Text is "const" or "static" || (tokens.Length == 3 && tokens[1].Kind == ShaderSyntaxKind.AsteriskToken))
            {
                scope.Report(declaration, at, HlslCompilerSet.Both, $"配列の大きさに '{at.Text}' は使用できません");
                sizes.Add(null);
                continue;
            }

            if (HasComma(tokens))
            {
                scope.Report(declaration, at, HlslCompilerSet.Both, "配列の大きさに ',' は使用できません。多次元の配列は、次元ごとに [ ] を付けてください");
                sizes.Add(null);
                continue;
            }

            if (tokens.Length > 3 && tokens[1].Kind == ShaderSyntaxKind.IdentifierToken && tokens.Any(t => t.Kind == ShaderSyntaxKind.EqualsToken))
            {
                scope.Report(declaration, at, HlslCompilerSet.Both, "配列の大きさに代入の式は使用できません");
                sizes.Add(null);
                continue;
            }

            if (tokens.Any(t => dependent.Contains(t.Text))
                || HlslTokenExpression.Create(tokens[1..^1], declaration, scope.IsNumeric) is not { } size)
            {
                sizes.Add(null);
                continue;
            }

            sizes.Add(size);

            (HlslCompilerSet rejecting, string? reason) = Merge(Classify(size, declaration, scope, 0), ClassifyShape(size, declaration, scope));

            if (reason is not null)
            {
                scope.Report(declaration, at, rejecting, reason);
            }

            foreach ((SymbolCondition when, (HlslCompilerSet outOfRange, string message)) in scope.Types.Find(declaration, () => CheckValue(size, scope).ToArray()))
            {
                if ((outOfRange & scope.Compilers & ~rejecting) is var remaining and not HlslCompilerSet.None)
                {
                    scope.Report(declaration, at, remaining, message, when);
                }
            }
        }

        if (sizes.Count > 1 && sizes.All(s => s is not null))
        {
            foreach ((SymbolCondition when, double total) in scope.Types.Find(declaration, () => Total() is { } total ? [total] : Array.Empty<double>()))
            {
                scope.Report(declaration, dimensions[0][0], HlslCompilerSet.Fxc, $"配列の要素の数は、すべての次元の合計で {MaxElements} 以下にしてください ({total:0} です)", when);
            }
        }

        double? Total()
        {
            double total = 1;

            foreach (ExpressionSyntax? size in sizes)
            {
                if (scope.Constants.Evaluate(size!) is not { Form: not HlslConstantForm.Propagated, Value: > 0 and <= MaxElements } value)
                {
                    return null;
                }

                total *= Math.Truncate(value.Value);
            }

            return total > MaxElements ? total : null;
        }
    }

    /// <summary>角括弧ごとのトークン。最初と最後は角括弧。</summary>
    internal static ImmutableArray<ImmutableArray<ShaderSyntaxToken>> Split(ImmutableArray<ShaderSyntaxToken> ranks)
    {
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>>.Builder dimensions = ImmutableArray.CreateBuilder<ImmutableArray<ShaderSyntaxToken>>();
        int depth = 0;
        int start = 0;

        for (int i = 0; i < ranks.Length; i++)
        {
            if (ranks[i].Kind == ShaderSyntaxKind.OpenBracketToken && depth++ == 0)
            {
                start = i;
            }
            else if (ranks[i].Kind == ShaderSyntaxKind.CloseBracketToken && --depth == 0)
            {
                dimensions.Add(ranks[start..(i + 1)]);
            }
        }

        return dimensions.ToImmutable();
    }

    /// <summary>括弧の外に <c>,</c> があるか。</summary>
    private static bool HasComma(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int depth = 0;

        foreach (ShaderSyntaxToken token in tokens)
        {
            depth += token.Kind switch
            {
                ShaderSyntaxKind.OpenParenToken => 1,
                ShaderSyntaxKind.CloseParenToken => -1,
                _ => 0,
            };

            if (depth == 0 && token.Kind == ShaderSyntaxKind.CommaToken)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>式の値が、コンパイル時に決まらない変数に依存するか。</summary>
    /// <param name="expression">式。</param>
    /// <param name="at">式を書いたノード。</param>
    /// <param name="scope">検査する木。</param>
    public static bool DependsOnVariable(ExpressionSyntax expression, ShaderSyntaxNode at, Scope scope)
        => Classify(expression, at, scope, 0) is { Reason: not null, Rejecting: HlslCompilerSet.Both };

    /// <summary>式を、整数の定数式として受け付けないコンパイラ。</summary>
    /// <param name="expression">式。</param>
    /// <param name="at">式を書いたノード。</param>
    /// <param name="scope">検査する木。</param>
    internal static HlslCompilerSet RejectingCompilers(ExpressionSyntax expression, ShaderSyntaxNode at, Scope scope)
        => Classify(expression, at, scope, 0).Rejecting;

    /// <summary>大きさを省略できる場所かを検査する。</summary>
    private static void CheckOmitted(ShaderSyntaxNode declaration, ShaderSyntaxToken at, bool isFirst, Scope scope)
    {
        if (!isFirst)
        {
            scope.Report(declaration, at, HlslCompilerSet.Both, "2 つ目以降の次元の大きさは省略できません");
            return;
        }

        switch (declaration)
        {
            case VariableDeclaratorSyntax { Initializer: InitializerListExpressionSyntax { Elements.IsEmpty: true } }:
                // DXC は、使用しない関数の中では警告だけを出す。
                bool isUsed = declaration.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is not { } function || scope.IsUsed(function);
                scope.Report(declaration, at, isUsed ? HlslCompilerSet.Both : HlslCompilerSet.Fxc, "大きさを省略した配列の初期化子には、1 つ以上の要素が必要です");
                break;

            case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: StructDeclarationSyntax } }:
                scope.Report(declaration, at, HlslCompilerSet.Both, "構造体のフィールドの配列の大きさは省略できません");
                break;

            case VariableDeclaratorSyntax { Initializer: null, Parent: VariableDeclarationSyntax { Type.Name: { } type } }:
                if (scope.IsNumeric(type) || scope.Binder.IsStructType(type))
                {
                    scope.Report(declaration, at, HlslCompilerSet.Both, OmittedWithoutInitializer);
                }
                else if (ResourceElementTypeAnalyzer.IsResource(type) && HlslShaderModels.Of(scope.Program) < 51)
                {
                    scope.Report(declaration, at, HlslCompilerSet.Fxc, "シェーダーモデル 5.1 より前では、リソースの配列の大きさは省略できません");
                }

                break;

            case ParameterSyntax parameter when parameter.ModifierTokens.Any(m => m.Text is "point" or "line" or "triangle" or "lineadj" or "triangleadj"):
                scope.Report(declaration, at, scope.Compilation.EmitsSpirv() ? HlslCompilerSet.None : HlslCompilerSet.Both, "ジオメトリシェーダーの入力の配列の大きさは省略できません");
                break;

            case ParameterSyntax { Type.Name: { } type } parameter
                when !parameter.ModifierTokens.Any(m => m.Text is "vertices" or "indices" or "primitives")
                     && (scope.IsNumeric(type) || scope.Binder.IsStructType(type) || (ResourceElementTypeAnalyzer.IsResource(type) && HlslShaderModels.Of(scope.Program) < 51)):
                scope.Report(declaration, at, HlslCompilerSet.Fxc, "仮引数の配列の大きさは省略できません");
                break;

            case TypedefDeclarationSyntax:
                scope.Report(declaration, at, HlslCompilerSet.Fxc, "typedef の配列の大きさは省略できません");
                break;
        }
    }

    /// <summary>大きさの式の型が、ベクトルか行列かを調べる。1 成分の <c>uint1</c> も使用できない。</summary>
    /// <remarks>FXC は、演算の結果のベクトルを受け付ける。</remarks>
    private static (HlslCompilerSet Rejecting, string? Reason) ClassifyShape(ExpressionSyntax size, ShaderSyntaxNode declaration, Scope scope)
        => IsVector(size, declaration, scope)
            ? (size is IdentifierExpressionSyntax or CastExpressionSyntax or InvocationExpressionSyntax ? HlslCompilerSet.Both : HlslCompilerSet.Dxc, "配列の大きさに、ベクトルと行列は使用できません。スカラーの整数にしてください")
            : default;

    private static bool IsVector(ExpressionSyntax expression, ShaderSyntaxNode declaration, Scope scope)
        => scope.Binder.GetEvaluatorFor(declaration).Evaluate(expression) is { } type
           && scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
           && shape.Kind is ShaderNumericKind.Vector or ShaderNumericKind.Matrix;

    /// <summary>定数式として使用できない部分を探す。</summary>
    /// <returns>誤りにするコンパイラと、誤りの説明。定数式の場合は <see langword="null"/>。</returns>
    private static (HlslCompilerSet Rejecting, string? Reason) Classify(ExpressionSyntax expression, ShaderSyntaxNode declaration, Scope scope, int depth)
    {
        if (depth > MaxDepth)
        {
            return default;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Next(parenthesized.Expression);

            case PrefixUnaryExpressionSyntax unary:
                return Next(unary.Operand);

            case CastExpressionSyntax cast:
                return Merge(Next(cast.Operand), IsVector(cast.Operand, declaration, scope) ? (HlslCompilerSet.Dxc, "配列の大きさに、ベクトルからの型変換は使用できません") : default);

            case BinaryExpressionSyntax binary:
                return Merge(
                    Merge(Next(binary.Left), Next(binary.Right)),
                    IsVector(binary.Left, declaration, scope) || IsVector(binary.Right, declaration, scope)
                        ? (HlslCompilerSet.Dxc, "配列の大きさに、ベクトルの演算は使用できません")
                        : default);

            // DXC は、選ばれない側の値を検査しない。FXC は、名前を使用した条件演算子を定数式として扱わない。
            case ConditionalExpressionSyntax conditional:
                (HlslCompilerSet Rejecting, string? Reason) chosen = scope.Constants.Evaluate(expression) is { Form: not HlslConstantForm.Propagated }
                    ? default
                    : Merge(Next(conditional.Condition), Merge(Next(conditional.WhenTrue), Next(conditional.WhenFalse)));
                return conditional.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any()
                    ? Merge(chosen, (HlslCompilerSet.Fxc, "配列の大きさに、変数を使用した条件演算子は使用できません"))
                    : chosen;

            case IdentifierExpressionSyntax identifier:
                return ClassifyName(identifier, declaration, scope, depth);

            // 名前空間か、構造体の static const のメンバー。
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken }:
                return default;

            case MemberAccessExpressionSyntax member:
                return Merge(Next(member.Target), (HlslCompilerSet.Dxc, "配列の大きさに、成分やメンバーの参照は使用できません"));

            case ElementAccessExpressionSyntax element:
                return Merge(Next(element.Target), (HlslCompilerSet.Dxc, "配列の大きさに、配列やベクトルの要素の参照は使用できません"));

            case InvocationExpressionSyntax { TargetName: "sizeof" }:
                return (HlslCompilerSet.Fxc, "sizeof は使用できません");

            case InvocationExpressionSyntax { TargetName: { } name } call when scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsDefaultOrEmpty:
                (HlslCompilerSet Rejecting, string? Reason) arguments = call.ArgumentExpressions.Aggregate(((HlslCompilerSet, string?))default, (all, a) => Merge(all, Next(a)));

                if (NonConstantInFxc.Contains(name))
                {
                    arguments = Merge(arguments, (HlslCompilerSet.Fxc, $"配列の大きさに、関数 '{name}' の呼び出しは使用できません"));
                }

                return scope.IsNumeric(name)
                    || (name is "min" or "max" or "asuint" && call.ArgumentExpressions.All(a => a is LiteralExpressionSyntax))
                    || !scope.Compilation.TypeSystem.TryGetIntrinsicArity(name, out _)
                    ? arguments
                    : Merge(arguments, (HlslCompilerSet.Dxc, $"配列の大きさに、関数 '{name}' の呼び出しは使用できません"));

            default:
                return default;
        }

        (HlslCompilerSet, string?) Next(ExpressionSyntax inner) => Classify(inner, declaration, scope, depth + 1);
    }

    private static (HlslCompilerSet Rejecting, string? Reason) ClassifyName(IdentifierExpressionSyntax identifier, ShaderSyntaxNode declaration, Scope scope, int depth)
    {
        (HlslCompilerSet, string?) variable = (HlslCompilerSet.Both, $"配列の大きさ '{identifier.Name}' は定数ではありません。static const の変数か、マクロにしてください");
        NameResolution resolved = scope.Binder.ResolveName(identifier);

        // 構造体のメンバーは、グローバル変数より優先される。
        if (resolved.Kind != DeclaredNameKind.Local
            && declaration.FirstAncestorOrDefault<StructDeclarationSyntax>() is { } structure)
        {
            if (structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == identifier.Name)) is { } field)
            {
                return field.HasModifier("static") ? default : variable;
            }

            if (structure.BaseType is not null)
            {
                return default;
            }
        }

        if (resolved.Candidates.IsDefaultOrEmpty || resolved.Candidates.Any(c => ReferenceEquals(c.Declarator, declaration)))
        {
            return default;
        }

        (HlslCompilerSet Rejecting, string? Reason)? common = null;

        foreach (DeclaredName candidate in resolved.Candidates)
        {
            (HlslCompilerSet Rejecting, string? Reason) each = candidate.Declarator switch
            {
                ParameterSyntax => variable,
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax written } declarator =>
                    !Has(written, "const") || (resolved.Kind == DeclaredNameKind.Global && !Has(written, "static")) ? variable
                    : declarator is { Initializer: { } initializer, IsArray: false } ? Classify(initializer, declarator, scope, depth + 1)
                    : default,
                _ => default,
            };

            if (each.Reason is null)
            {
                return default;
            }

            common = common is { } known ? (known.Rejecting & each.Rejecting, known.Reason) : each;
        }

        return common is { Rejecting: not HlslCompilerSet.None } found ? (found.Rejecting, found.Rejecting == HlslCompilerSet.Both ? variable.Item2 : found.Reason) : default;

        static bool Has(VariableDeclarationSyntax written, string modifier) => written.HasModifier(modifier) || written.Type.ModifierTokens.Any(t => t.Text == modifier);
    }

    private static (HlslCompilerSet Rejecting, string? Reason) Merge((HlslCompilerSet Rejecting, string? Reason) first, (HlslCompilerSet Rejecting, string? Reason) second)
        => first.Reason is null || (second.Reason is not null && second.Rejecting == HlslCompilerSet.Both && first.Rejecting != HlslCompilerSet.Both)
            ? (first.Rejecting | second.Rejecting, second.Reason)
            : (first.Rejecting | second.Rejecting, first.Reason);

    /// <summary>大きさの値が、使用できる範囲にあるかを検査する。</summary>
    private static IEnumerable<(HlslCompilerSet Rejecting, string Message)> CheckValue(ExpressionSyntax size, Scope scope)
    {
        if (scope.Constants.Evaluate(size) is not { Form: not HlslConstantForm.Propagated } value)
        {
            yield break;
        }

        if (value.Value < 0)
        {
            yield return (HlslCompilerSet.Both, $"配列の大きさ ({value.Value}) を負の値にはできません");
        }
        else if (Math.Truncate(value.Value) is < 1 or > MaxElements)
        {
            yield return (HlslCompilerSet.Fxc, $"配列の大きさは 1 以上 {MaxElements} 以下にしてください ({value.Value} です)");
        }

        if (!value.IsInteger && value.Value >= 0)
        {
            yield return (HlslCompilerSet.Dxc, "配列の大きさは整数にしてください");
        }
    }
}
