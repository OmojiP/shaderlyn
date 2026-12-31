using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Conditional;

namespace Shaderlyn.Semantics.Programs;

/// <summary>呼び出しが宣言に合うかを判定する、小さな規則の集まり。</summary>
/// <remarks>
/// <para>
/// 1 か所に置く。
/// 呼び出しの誤りを報告するルール (CF0401 / CF0402 / CF0403) と、
/// 呼び出しを宣言へ結びつける <see cref="ShaderCompilation.ResolveCall"/> は、同じ判定を使う。
/// 書き写すと、片方だけを直したときにルールの指摘と解決の結果が食い違う。
/// </para>
/// <para>
/// 公開しているのは、自作ルールも同じ判定で書けるようにするためである。
/// </para>
/// </remarks>
public static class CallCompatibility
{
    /// <summary>Slang の可変長の仮引数か (<c>expand each T values</c>、ジェネリックの <c>each T</c> の型 <c>T</c> の仮引数)。</summary>
    /// <param name="parameter">仮引数。</param>
    /// <returns>可変長なら <see langword="true"/>。</returns>
    public static bool IsVariadic(ParameterSyntax parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        return parameter.IsPack
               || parameter.ModifierTokens.Any(m => m.Text is "expand" or "each")
               || (parameter.Parent is FunctionDeclarationSyntax function && function.GenericPackNames.Contains(parameter.Type.Name, StringComparer.Ordinal));
    }

    /// <summary>実引数の個数が、仮引数の並びに収まるかを判定する。</summary>
    /// <param name="parameters">仮引数。</param>
    /// <param name="count">実引数の個数。</param>
    /// <returns>収まれば <see langword="true"/>。</returns>
    /// <remarks>既定値のある仮引数は省略できる。</remarks>
    public static bool AcceptsArgumentCount(IEnumerable<ParameterSyntax> parameters, int count)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        int total = 0;
        int required = 0;

        foreach (ParameterSyntax parameter in parameters)
        {
            // Slang の可変長の仮引数 (expand each T values、<each T> の T の仮引数) は、0 個以上の実引数を受け取る。
            if (IsVariadic(parameter))
            {
                return count >= required;
            }

            total++;

            if (parameter.DefaultValue is null)
            {
                required++;
            }
        }

        return count >= required && count <= total;
    }

    /// <summary>呼び出し側の変数へ値を書き戻す修飾 (<c>out</c> / <c>inout</c>) かどうかを判定する。</summary>
    /// <param name="modifier">修飾の語。</param>
    /// <returns>書き戻す修飾なら <see langword="true"/>。</returns>
    public static bool IsWritebackModifier(string modifier)
        => modifier is "out" or "inout";

    /// <summary>呼び出し側の変数へ値を書き戻す仮引数かどうかを判定する。</summary>
    /// <param name="parameter">対象の仮引数。</param>
    /// <returns>書き戻すなら <see langword="true"/>。</returns>
    public static bool IsWriteback(ParameterSyntax parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);

        return parameter.ModifierTokens.Any(t => IsWritebackModifier(t.Text));
    }

    /// <summary>値を渡す向きを返す。</summary>
    /// <param name="parameter">対象の仮引数。</param>
    /// <returns><c>out</c> か <c>inout</c> (<c>in out</c> を含む)。渡すだけの仮引数なら空。</returns>
    internal static string DirectionOf(ParameterSyntax parameter)
        => !IsWriteback(parameter) ? string.Empty
            : parameter.ModifierTokens.Any(t => t.Text is "in" or "inout") ? "inout"
            : "out";

    /// <summary>HLSL で、同じ型の仮引数を別のものとして区別する修飾を返す。</summary>
    /// <param name="parameter">対象の仮引数。</param>
    /// <param name="fxc">FXC の規則で区別するか。FXC は、<c>const</c> などの修飾子が 1 つでも違えば別の関数とみなす。DXC は、値を渡す向きだけを区別する。</param>
    /// <returns>修飾を並べた文字列。</returns>
    internal static string DescribeHlslModifiers(ParameterSyntax parameter, bool fxc)
        => string.Join(' ', parameter.ModifierTokens
            .Select(t => t.Text)
            .Where(t => fxc && t is not ("in" or "out" or "inout"))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .Append(DirectionOf(parameter)));

    /// <summary>式が書き戻せる先かどうかを判定する。</summary>
    /// <returns>書き戻せるなら <see langword="true"/>。</returns>
    /// <remarks>
    /// 書き戻せないと言い切れる形だけを false にする。リテラル、関数の戻り値、演算の結果には書き戻す先が無い。それ以外は分からないものとして扱う。
    /// 構造体の型への型変換 (<c>(Base)derived</c>) は、DXC では元の変数の基底の部分を指すので、書き戻せる。
    /// </remarks>
    public static bool IsAssignable(ExpressionSyntax expression) => IsAssignable(expression, castsKeepVariable: false);

    /// <summary>式が書き戻せる先かどうかを判定する。</summary>
    /// <param name="expression">式。</param>
    /// <param name="castsKeepVariable">数値の型への型変換が、元の変数を指す可能性があるか。HLSL では、型の組み合わせによって元の変数を指す。</param>
    internal static bool IsAssignable(ExpressionSyntax expression, bool castsKeepVariable) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsAssignable(parenthesized.Expression, castsKeepVariable),
        LiteralExpressionSyntax => false,
        IdentifierExpressionSyntax { Name: "true" or "false" } => false,
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "+" or "!" or "~" } => false,
        PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } => false,
        InvocationExpressionSyntax => false,
        BinaryExpressionSyntax => false,
        CastExpressionSyntax cast => (castsKeepVariable || !HlslKeywords.IsKnownTypeName(cast.Type.Name)) && IsAssignable(cast.Operand, castsKeepVariable),
        ConditionalExpressionSyntax => false,

        // HLSL の関数とコンストラクターが返す値の成分とメンバーは、変数を指さない。
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member when castsKeepVariable => !IsCallResult(member.Target),
        _ => true,
    };

    /// <summary>関数かコンストラクターの戻り値か、その成分とメンバーか。レコードの <c>Get()</c> のようなメソッドは、変数を指す値を返す。</summary>
    private static bool IsCallResult(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsCallResult(parenthesized.Expression),
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member => IsCallResult(member.Target),
        InvocationExpressionSyntax { Target: IdentifierExpressionSyntax } => true,
        _ => false,
    };

    /// <summary>呼び出しの構成に、その宣言が存在しうるかを判定する。</summary>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="declaration">対象の宣言。</param>
    /// <param name="call">呼び出しの出現条件。</param>
    /// <returns>存在しうるなら <see langword="true"/>。</returns>
    /// <remarks>条件が分からない宣言は、あるものとして扱う。無いことにすると、追えなかっただけの宣言を候補から外したうえで「合う宣言が無い」「1 つに決まった」と言うことになる。</remarks>
    public static bool IsPresentWith(ConditionMap conditions, ShaderSyntaxNode declaration, SymbolCondition call)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        ArgumentNullException.ThrowIfNull(declaration);

        SymbolCondition declared = conditions.GetCondition(declaration);

        return declared.IsUnknown || conditions.IsPossible(call.And(declared));
    }
}
