using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Semantics.Symbols;

// template の関数と同じ名前を持つ関数 1 つの、戻り値の型の決まり方 (HLSL 2021)。
// Declaration は関数の宣言。
// TypeParameters は型引数の名前。template でない関数では空。
// ReturnType は戻り値の型名。型引数を含む型 (vector<T, 3>) で決められなければ null。
internal readonly record struct TemplateFunctionCandidate(
    FunctionDeclarationSyntax Declaration,
    ImmutableArray<string> TypeParameters,
    string? ReturnType)
{
    // template の関数かどうか。
    public bool IsTemplate => !TypeParameters.IsEmpty;
}

// 同じ型引数が、2 つの実引数から違う型に決まったこと。
// TypeParameter は型引数の名前。
// FirstIndex は先に型を決めた実引数の位置 (0 から)。
// FirstType は先に決まった型。
// SecondIndex は食い違った実引数の位置 (0 から)。
// SecondType は食い違った型。
internal readonly record struct TemplateDeductionConflict(
    string TypeParameter,
    int FirstIndex,
    string FirstType,
    int SecondIndex,
    string SecondType);

// 実引数の形が、仮引数の形 (vector<T, 3>) に合わないこと。
// ArgumentIndex は実引数の位置 (0 から)。
// ArgumentType は実引数の型。
// ParameterType は仮引数の型の書き方 (vector<T, 3>)。
internal readonly record struct TemplateDeductionMismatch(int ArgumentIndex, string ArgumentType, string ParameterType);

// 推論の結果。
// Bindings は型引数の名前から、決まった型への対応。決められなかった型引数は null。
// Conflict は同じ型引数が違う型に決まった場合、その中身。
// Mismatch は実引数の形が仮引数の形に合わない場合、その中身。
internal readonly record struct TemplateDeductionResult(
    FrozenDictionary<string, string?> Bindings,
    TemplateDeductionConflict? Conflict,
    TemplateDeductionMismatch? Mismatch = null)
{
    // その関数を呼べないことが確かかどうか。
    public bool Fails => Conflict is not null || Mismatch is not null;
}

// template の関数の呼び出しで、型引数を実引数から決める (HLSL 2021)。
// 規則は DXC (-HV 2021) で確かめた。仮引数の型が型引数そのもの (T a) なら、実引数の型がそのまま型引数になる。同じ型引数に当たる実引数の型は完全に一致しなければならない。
// float と half、float3 と float、int と uint はどれも呼び出せない。typedef で同じ型 (dword と uint、float32_t と float) は一致する。
// 接尾辞の無い数は、float / int とは別の型として推論される。MaxOf(1.0, k) (k は float) も MaxOf(1, 2.0) も呼び出せない。
// 括弧や符号 (-1.0) を付けてもリテラルのままである。式 (k * 2.0) は式の型になる。
// 仮引数が vector<T, N> なら、実引数のベクトルの基本型が T、成分の数が N になる。ベクトルでない実引数 (スカラー・行列) や、成分の数が書かれた数と違う実引数は呼び出せない。
// 型を比べてよいときだけ食い違いと言う。数値型の基本型が確かめた範囲 (ComparableBaseNames) にあるものと、リテラルだけを比べる。
// 構造体や 16 ビットの型の別名は、同じ型かどうかを決めきれないので比べない。
// HLSL の型の表 (HlslTypeClassifier) を直接引く。
// template は HLSL 2021 にしか無く、ほかの言語の木にこの推論は現れないためである(言語の型システムは ShaderTypeSystem から尋ねるのが原則)。
internal static class TemplateDeduction
{
    // 接尾辞の無い浮動小数点数のリテラルの型を表す名前。
    internal const string LiteralFloat = "literal float";

    // 接尾辞の無い整数のリテラルの型を表す名前。
    internal const string LiteralInt = "literal int";

    // typedef で同じ型になる名前。
    private static readonly FrozenDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["dword"] = "uint",
        ["float32_t"] = "float",
        ["int32_t"] = "int",
        ["uint32_t"] = "uint",
        ["float64_t"] = "double",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // 食い違いを判断してよい基本型。どれも DXC で互いに別の型であることを確かめた。
    private static readonly FrozenSet<string> ComparableBaseNames = new[]
    {
        "bool", "int", "uint", "float", "double", "half", "min16float", "min16int", "min16uint",
    }.ToFrozenSet(StringComparer.Ordinal);

    // 推論に使う実引数の型を求める。
    // evaluator は実引数の位置の評価器。
    // argument は実引数。
    // 型名。接尾辞の無い数なら LiteralFloat / LiteralInt。分からなければ null。
    internal static string? ArgumentType(ExpressionTypeEvaluator evaluator, ExpressionSyntax argument)
    {
        ArgumentNullException.ThrowIfNull(evaluator);

        if (AsLiteral(argument) is { } token)
        {
            // 接尾辞の無い数だけがリテラルの型になる。1.0f や 1u はふつうの型である。
            if (ShaderLiteral.GetDigits(token).Length == token.Text.Length)
            {
                return ShaderLiteral.GetTypeName(token) switch
                {
                    "float" => LiteralFloat,
                    "int" => LiteralInt,
                    _ => null,
                };
            }

            // 整数に付く l の型は決めきれない (幅の指定)。
            if (ShaderLiteral.GetTypeName(token) is "int")
            {
                return null;
            }
        }

        return evaluator.Evaluate(argument) is { } type ? Canonicalize(type) : null;
    }

    // 実引数が、括弧と符号を除けば数のリテラルかを調べる。
    // argument は実引数。
    // リテラルのトークン。リテラルでなければ null。
    internal static ShaderSyntaxToken? AsLiteral(ExpressionSyntax argument)
    {
        ExpressionSyntax current = argument;

        while (true)
        {
            switch (current)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    current = parenthesized.Expression;
                    continue;

                case PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken } unary:
                    current = unary.Operand;
                    continue;

                case LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } literal:
                    return literal.Token;

                default:
                    return null;
            }
        }
    }

    // 型引数を実引数から決める。
    // candidate はtemplate の関数。
    // invocation は呼び出し。
    // argumentType は実引数の型を求める関数 (ArgumentType)。
    // 決まった型引数と、食い違い。
    // 書いた型引数 (MaxOf<float>) は推論しない。実引数はその型へ変換される。仮引数の型が型引数そのものか vector<T, N> のときだけ推論する。ほかの形 (行列・配列・構造体) からは推論しない。
    internal static TemplateDeductionResult Deduce(
        TemplateFunctionCandidate candidate,
        InvocationExpressionSyntax invocation,
        Func<ExpressionSyntax, string?> argumentType)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(argumentType);

        Dictionary<string, string?> bindings = new(StringComparer.Ordinal);
        Dictionary<string, int> boundAt = new(StringComparer.Ordinal);
        ImmutableArray<string?> written = SplitTypeArguments(invocation.TypeArgumentTokens);

        for (int i = 0; i < written.Length && i < candidate.TypeParameters.Length; i++)
        {
            bindings[candidate.TypeParameters[i]] = written[i];
        }

        HashSet<string> explicitlyWritten = [.. bindings.Keys];
        HashSet<string> undecided = new(StringComparer.Ordinal);
        ParameterSyntax[] parameters = [.. candidate.Declaration.ParameterList];
        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];
        TemplateDeductionConflict? conflict = null;
        TemplateDeductionMismatch? mismatch = null;

        bool IsDeducible(string name)
            => candidate.TypeParameters.Contains(name) && !explicitlyWritten.Contains(name);

        // 実引数 1 つから、型引数 1 つの値が分かった。
        void Observe(string name, string? value, int index)
        {
            if (undecided.Contains(name))
            {
                return;
            }

            if (value is null)
            {
                undecided.Add(name);
                return;
            }

            if (!boundAt.TryGetValue(name, out int first))
            {
                bindings[name] = value;
                boundAt[name] = index;
                return;
            }

            string previous = bindings[name]!;

            if (previous == value)
            {
                return;
            }

            if (IsComparable(previous) && IsComparable(value))
            {
                conflict ??= new TemplateDeductionConflict(name, first, previous, index, value);
            }
            else
            {
                undecided.Add(name);
            }
        }

        for (int i = 0; i < parameters.Length && i < arguments.Length && conflict is null && mismatch is null; i++)
        {
            ParameterSyntax parameter = parameters[i];
            TypeSyntax type = parameter.Type;

            if (parameter.IsArray || !type.QualifierTokens.IsEmpty)
            {
                continue;
            }

            // 型引数そのもの (T a)。
            if (type.OpenAngle is null)
            {
                if (IsDeducible(type.NameToken.Text))
                {
                    Observe(type.NameToken.Text, argumentType(arguments[i]), i);
                }

                continue;
            }

            // vector<T, N> a。
            if (type.NameToken.Text != "vector"
                || type.TemplateArguments is not [var element, { Kind: ShaderSyntaxKind.CommaToken }, var count])
            {
                continue;
            }

            bool deducesElement = IsDeducible(element.Text);
            bool deducesCount = IsDeducible(count.Text);

            if (!deducesElement && !deducesCount)
            {
                continue;
            }

            if (argumentType(arguments[i]) is not { } argument
                || IsLiteral(argument)
                || !HlslTypeClassifier.TryDescribeNumeric(argument, out ShaderNumericShape shape)
                || !ComparableBaseNames.Contains(shape.BaseName))
            {
                if (deducesElement)
                {
                    undecided.Add(element.Text);
                }

                if (deducesCount)
                {
                    undecided.Add(count.Text);
                }

                continue;
            }

            string parameterType = $"vector<{element.Text}, {count.Text}>";

            // ベクトルでない値、書かれた基本型や成分の数と違う値は、この仮引数に合わない。
            if (shape.Kind != ShaderNumericKind.Vector
                || (!deducesElement && IsComparable(element.Text) && Canonicalize(element.Text) != shape.BaseName)
                || (!deducesCount && int.TryParse(count.Text, out int columns) && columns != shape.Columns))
            {
                mismatch = new TemplateDeductionMismatch(i, argument, parameterType);
                break;
            }

            if (deducesElement)
            {
                Observe(element.Text, shape.BaseName, i);
            }

            if (deducesCount)
            {
                Observe(count.Text, shape.Columns.ToString(System.Globalization.CultureInfo.InvariantCulture), i);
            }
        }

        foreach (string name in candidate.TypeParameters)
        {
            if (undecided.Contains(name) || !bindings.ContainsKey(name))
            {
                bindings[name] = null;
            }
        }

        return new TemplateDeductionResult(bindings.ToFrozenDictionary(StringComparer.Ordinal), conflict, mismatch);
    }

    // 決まった型引数で、戻り値の型を置き換える。
    // candidate はtemplate の関数。
    // result は推論の結果。
    // 戻り値の型。決まらない、またはリテラルの型なら null。
    internal static string? ReturnTypeOf(TemplateFunctionCandidate candidate, TemplateDeductionResult result)
    {
        if (candidate.ReturnType is not { } returnType)
        {
            return ComposedReturnType(candidate, result);
        }

        if (!candidate.TypeParameters.Contains(returnType))
        {
            return returnType;
        }

        // リテラルから決まった型 (One(1.0)) は、使う場所で float などになる。ここでは主張しない。
        return result.Bindings.GetValueOrDefault(returnType) is { } bound && !IsLiteral(bound) ? bound : null;
    }

    // 戻り値の vector<T, N> を、決まった型引数で組み立てる。
    // candidate はtemplate の関数。
    // result は推論の結果。
    // 組み立てた型 (float3)。決まらなければ null。
    private static string? ComposedReturnType(TemplateFunctionCandidate candidate, TemplateDeductionResult result)
    {
        TypeSyntax type = candidate.Declaration.ReturnType;

        if (type.NameToken.Text != "vector"
            || type.TemplateArguments is not [var element, { Kind: ShaderSyntaxKind.CommaToken }, var count])
        {
            return null;
        }

        string? baseName = candidate.TypeParameters.Contains(element.Text)
            ? result.Bindings.GetValueOrDefault(element.Text)
            : element.Text;
        string? columns = candidate.TypeParameters.Contains(count.Text)
            ? result.Bindings.GetValueOrDefault(count.Text)
            : count.Text;

        return baseName is not null
               && !IsLiteral(baseName)
               && int.TryParse(columns, out int n)
               && n is >= 1 and <= 4
            ? HlslTypeClassifier.ComposeNumeric(baseName, n)
            : null;
    }

    // 型名が、リテラルの型を表すかを調べる。
    // リテラルの型なら true。
    internal static bool IsLiteral(string type) => type is LiteralFloat or LiteralInt;

    // 型引数のトークンを、カンマで区切った 1 つずつの型名にする。
    // tokens は型引数のトークン。
    // 型名。1 つの名前で書かれていないもの (vector<float, 3> や数) は null。
    internal static ImmutableArray<string?> SplitTypeArguments(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        if (tokens.IsEmpty)
        {
            return [];
        }

        ImmutableArray<string?>.Builder arguments = ImmutableArray.CreateBuilder<string?>();
        List<ShaderSyntaxToken> current = [];
        int depth = 0;

        foreach (ShaderSyntaxToken token in tokens)
        {
            if (token.Kind == ShaderSyntaxKind.CommaToken && depth == 0)
            {
                arguments.Add(AsTypeName(current));
                current.Clear();
                continue;
            }

            depth += token.Kind switch
            {
                ShaderSyntaxKind.LessThanToken => 1,
                ShaderSyntaxKind.GreaterThanToken => -1,
                _ => 0,
            };
            current.Add(token);
        }

        arguments.Add(AsTypeName(current));
        return arguments.ToImmutable();

        static string? AsTypeName(List<ShaderSyntaxToken> argument)
            => argument is [{ Kind: ShaderSyntaxKind.IdentifierToken } single] ? single.Text : null;
    }

    // typedef で同じになる型を、1 つの名前に揃える。
    // 揃えた型名。
    private static string Canonicalize(string type)
        => HlslTypeClassifier.TryDescribeNumeric(type, out ShaderNumericShape shape)
           && Aliases.TryGetValue(shape.BaseName, out string? baseName)
            ? HlslTypeClassifier.Compose(shape with { BaseName = baseName }) ?? type
            : type;

    // 型が違うことを根拠にしてよい型かを調べる。
    // 比べてよければ true。
    private static bool IsComparable(string type)
        => IsLiteral(type)
           || int.TryParse(type, out _)
           || (HlslTypeClassifier.TryDescribeNumeric(type, out ShaderNumericShape shape) && ComparableBaseNames.Contains(shape.BaseName));
}
