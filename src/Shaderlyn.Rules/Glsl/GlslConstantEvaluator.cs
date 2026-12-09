using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Glsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Glsl;

// GLSL の定数の式の値。
// Value は値。整数と真偽値も double で持つ (真は 1)。
// Kind は値の種類。
// IsLiteral はリテラルをそのまま書いたものか (glslang の isLiteral。layout の値はリテラルでなければ 4.40 から)。
internal readonly record struct GlslConstant(double Value, GlslConstantKind Kind, bool IsLiteral)
{
    // 整数の値。
    public long Integer => (long)Value;
}

// 定数の値の種類。
internal enum GlslConstantKind
{
    // 符号付きの整数。
    Int,

    // 符号無しの整数。
    Uint,

    // 浮動小数点数。
    Float,

    // 真偽値。
    Bool,
}

// GLSL の定数の式の値を求める (glslang の定数の畳み込みのうち、スカラーのもの)。
// リテラル、const の変数 (初期値が定数のもの)、単項・二項・条件の演算子、スカラーの値の作成 (int(x)) を畳む。ベクトル・行列・配列・関数の呼び出しの値は求めない (null)。
// 求められなければ null を返す。定数でないと言うのではなく、分からないということである。定数でないと言い切れるか (IsCertainlyNotConstant) は別に答える。
// binder は名前を解決する型の推論。
// builtins は組み込みの変数の表。渡せば、定数でない組み込みの変数 (gl_FrontFacing など) も定数でないと言い切る。
internal sealed class GlslConstantEvaluator(ExpressionTypeBinder binder, GlslBuiltinView? builtins = null)
{
    private const int MaxDepth = 32;

    // 式の値を求める。
    // 値。求められなければ null。
    public GlslConstant? Evaluate(ExpressionSyntax expression) => Evaluate(expression, 0);

    // 式が定数でないと言い切れるかを判定する。const でない変数や、関数の呼び出しを含む式である。コンマの演算子と、定数でない式で初期化した const の変数 (4.20 からのローカル変数) も定数でない。
    // 言い切れれば true。
    public bool IsCertainlyNotConstant(ExpressionSyntax expression) => IsNotConstant(expression, 0);

    private bool IsNotConstant(ExpressionSyntax expression, int depth) => depth <= MaxDepth && expression switch
    {
        LiteralExpressionSyntax => false,
        ParenthesizedExpressionSyntax parenthesized => IsNotConstant(parenthesized.Expression, depth),
        PrefixUnaryExpressionSyntax unary => unary.OperatorToken.Kind is ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken
                                             || IsNotConstant(unary.Operand, depth),
        PostfixUnaryExpressionSyntax => true,
        AssignmentExpressionSyntax => true,
        BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.CommaToken } => true,
        BinaryExpressionSyntax binary => IsNotConstant(binary.Left, depth) || IsNotConstant(binary.Right, depth),
        ConditionalExpressionSyntax conditional => IsNotConstant(conditional.Condition, depth)
                                                   || IsNotConstant(conditional.WhenTrue, depth)
                                                   || IsNotConstant(conditional.WhenFalse, depth),
        IdentifierExpressionSyntax identifier => IsNonConstantVariable(identifier, depth),
        MemberAccessExpressionSyntax member => IsNotConstant(member.Target, depth),
        ElementAccessExpressionSyntax element => IsNotConstant(element.Target, depth) || IsNotConstant(element.Index, depth),

        // 値の作成 (ivec2(x, 1)、S(x, 1)) と関数の呼び出しは、実引数のどれかが定数でなければ定数でない。
        InvocationExpressionSyntax { Target: IdentifierExpressionSyntax } invocation
            => invocation.ArgumentExpressions.Any(argument => IsNotConstant(argument, depth)),
        _ => false,
    };

    // 式の成分ごとの値を求める。スカラーなら 1 つ、ivec2(1, -2) のような値の作成なら成分ごと。
    // 成分ごとの値。どれか 1 つでも求められなければ null。
    public ImmutableArray<GlslConstant>? EvaluateComponents(ExpressionSyntax expression)
    {
        if (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            return EvaluateComponents(parenthesized.Expression);
        }

        if (Evaluate(expression) is { } scalar)
        {
            return [scalar];
        }

        // const の変数 (const ivec2 o = ivec2(1, 2);) と、const の配列の要素 (offsets[2]) は、初期値からたどる。
        if (ConstantInitializer(expression) is { } initializer)
        {
            return EvaluateComponents(initializer);
        }

        if (expression is not InvocationExpressionSyntax { Target: IdentifierExpressionSyntax callee } invocation || !GlslKeywords.IsBuiltInType(callee.Name))
        {
            return null;
        }

        ImmutableArray<GlslConstant>.Builder components = ImmutableArray.CreateBuilder<GlslConstant>();

        foreach (ExpressionSyntax argument in invocation.ArgumentExpressions)
        {
            if (Evaluate(argument) is not { } value)
            {
                return null;
            }

            components.Add(value);
        }

        return components.ToImmutable();
    }

    private GlslConstant? Evaluate(ExpressionSyntax expression, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        switch (expression)
        {
            case LiteralExpressionSyntax literal:
                return EvaluateLiteral(literal.Token);

            case ParenthesizedExpressionSyntax parenthesized:
                return Evaluate(parenthesized.Expression, depth + 1) is { } inner ? inner with { IsLiteral = false } : null;

            case PrefixUnaryExpressionSyntax unary when Evaluate(unary.Operand, depth + 1) is { } operand:
                return ApplyUnary(unary.OperatorToken.Kind, operand);

            case BinaryExpressionSyntax binary:
                return Evaluate(binary.Left, depth + 1) is { } left && Evaluate(binary.Right, depth + 1) is { } right
                    ? ApplyBinary(binary.OperatorToken.Kind, left, right)
                    : null;

            case ConditionalExpressionSyntax conditional when Evaluate(conditional.Condition, depth + 1) is { Kind: GlslConstantKind.Bool } condition:
                return Evaluate(condition.Value != 0 ? conditional.WhenTrue : conditional.WhenFalse, depth + 1) is { } chosen ? chosen with { IsLiteral = false } : null;

            case IdentifierExpressionSyntax identifier:
                return EvaluateVariable(identifier, depth);

            // スカラーの値の作成 (int(x)、uint(x)、float(x)、bool(x))。
            case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "int" or "uint" or "float" or "bool" or "double" } callee } invocation
                when invocation.ArgumentExpressions.ToArray() is [{ } argument] && Evaluate(argument, depth + 1) is { } value:
                return Construct(callee.Name, value);

            default:
                return null;
        }
    }

    // スカラーの値の作成 (int(x) など) を畳む。
    // type は型の名前 (int、uint、bool、float、double)。
    // value は引数の値。
    // 値。
    public static GlslConstant Construct(string type, GlslConstant value) => type switch
    {
        "int" => new GlslConstant(value.Kind == GlslConstantKind.Float ? Math.Truncate(value.Value) : (int)value.Integer, GlslConstantKind.Int, false),
        "uint" => new GlslConstant(value.Kind == GlslConstantKind.Float ? Math.Truncate(value.Value) : (uint)value.Integer, GlslConstantKind.Uint, false),
        "bool" => new GlslConstant(value.Value != 0 ? 1 : 0, GlslConstantKind.Bool, false),
        _ => new GlslConstant(value.Value, GlslConstantKind.Float, false),
    };

    // リテラルのトークンの値 (true / false を含む)。
    // 値。リテラルでなければ null。
    public static GlslConstant? EvaluateLiteral(ShaderSyntaxToken token)
    {
        if (token.Kind == ShaderSyntaxKind.IdentifierToken && token.Text is "true" or "false")
        {
            return new GlslConstant(token.Text == "true" ? 1 : 0, GlslConstantKind.Bool, true);
        }

        if (token.Kind != ShaderSyntaxKind.NumericLiteralToken)
        {
            return null;
        }

        if (ShaderLiteral.GetKind(token) == ShaderLiteralKind.Floating)
        {
            return ShaderLiteral.TryGetDouble(token, out double floating) ? new GlslConstant(floating, GlslConstantKind.Float, true) : null;
        }

        if (!ShaderLiteral.TryGetInt64(token, out long integer))
        {
            return null;
        }

        bool unsigned = ShaderLiteral.GetSuffix(token).Contains('u', StringComparison.OrdinalIgnoreCase);
        return new GlslConstant(integer, unsigned ? GlslConstantKind.Uint : GlslConstantKind.Int, true);
    }

    // 単項の演算子を畳む。
    // kind は演算子のトークンの種類。
    // operand は値。
    // 結果。畳めなければ null。
    public static GlslConstant? ApplyUnary(ShaderSyntaxKind kind, GlslConstant operand) => kind switch
    {
        ShaderSyntaxKind.MinusToken => operand with { Value = operand.Kind == GlslConstantKind.Uint ? unchecked((uint)-(long)operand.Value) : -operand.Value, IsLiteral = false },
        ShaderSyntaxKind.PlusToken => operand with { IsLiteral = false },
        ShaderSyntaxKind.ExclamationToken when operand.Kind == GlslConstantKind.Bool => new GlslConstant(operand.Value == 0 ? 1 : 0, GlslConstantKind.Bool, false),
        ShaderSyntaxKind.TildeToken when operand.Kind is GlslConstantKind.Int => new GlslConstant(~operand.Integer, GlslConstantKind.Int, false),
        ShaderSyntaxKind.TildeToken when operand.Kind is GlslConstantKind.Uint => new GlslConstant(~(uint)operand.Integer, GlslConstantKind.Uint, false),
        _ => null,
    };

    // 二項の演算子を畳む。
    // kind は演算子のトークンの種類。
    // left は左の値。
    // right は右の値。
    // 結果。畳めなければ (整数の 0 での割り算など) null。
    public static GlslConstant? ApplyBinary(ShaderSyntaxKind kind, GlslConstant left, GlslConstant right)
    {
        bool integer = left.Kind is GlslConstantKind.Int or GlslConstantKind.Uint && right.Kind is GlslConstantKind.Int or GlslConstantKind.Uint;
        GlslConstantKind arithmetic = left.Kind == GlslConstantKind.Float || right.Kind == GlslConstantKind.Float ? GlslConstantKind.Float
            : left.Kind == GlslConstantKind.Uint || right.Kind == GlslConstantKind.Uint ? GlslConstantKind.Uint
            : GlslConstantKind.Int;

        GlslConstant Make(double value, GlslConstantKind kind) => new(kind switch
        {
            GlslConstantKind.Int => unchecked((int)(long)value),
            GlslConstantKind.Uint => unchecked((uint)(long)value),
            _ => value,
        }, kind, false);

        GlslConstant Boolean(bool value) => new(value ? 1 : 0, GlslConstantKind.Bool, false);

        return kind switch
        {
            ShaderSyntaxKind.PlusToken => Make(left.Value + right.Value, arithmetic),
            ShaderSyntaxKind.MinusToken => Make(left.Value - right.Value, arithmetic),
            ShaderSyntaxKind.AsteriskToken => Make(left.Value * right.Value, arithmetic),
            ShaderSyntaxKind.SlashToken when integer && right.Value == 0 => null,
            ShaderSyntaxKind.SlashToken => Make(integer ? Math.Truncate(left.Value / right.Value) : left.Value / right.Value, arithmetic),
            ShaderSyntaxKind.PercentToken when integer && right.Value != 0 => Make(left.Integer % right.Integer, arithmetic),
            ShaderSyntaxKind.LessThanLessThanToken when integer => Make(left.Integer << (int)right.Integer, left.Kind),
            ShaderSyntaxKind.GreaterThanGreaterThanToken when integer => Make(left.Integer >> (int)right.Integer, left.Kind),
            ShaderSyntaxKind.AmpersandToken when integer => Make(left.Integer & right.Integer, arithmetic),
            ShaderSyntaxKind.BarToken when integer => Make(left.Integer | right.Integer, arithmetic),
            ShaderSyntaxKind.CaretToken when integer => Make(left.Integer ^ right.Integer, arithmetic),
            ShaderSyntaxKind.EqualsEqualsToken => Boolean(left.Value == right.Value),
            ShaderSyntaxKind.ExclamationEqualsToken => Boolean(left.Value != right.Value),
            ShaderSyntaxKind.LessThanToken => Boolean(left.Value < right.Value),
            ShaderSyntaxKind.GreaterThanToken => Boolean(left.Value > right.Value),
            ShaderSyntaxKind.LessThanEqualsToken => Boolean(left.Value <= right.Value),
            ShaderSyntaxKind.GreaterThanEqualsToken => Boolean(left.Value >= right.Value),
            ShaderSyntaxKind.AmpersandAmpersandToken => Boolean(left.Value != 0 && right.Value != 0),
            ShaderSyntaxKind.BarBarToken => Boolean(left.Value != 0 || right.Value != 0),
            ShaderSyntaxKind.CaretCaretToken => Boolean((left.Value != 0) != (right.Value != 0)),
            _ => null,
        };
    }

    // const の変数の初期値 (配列でないもの) か、const の配列を定数の添字で引いた要素の式 (配列を作る式の実引数)。分からなければ null。
    private ExpressionSyntax? ConstantInitializer(ExpressionSyntax expression)
    {
        IdentifierExpressionSyntax? name = expression switch
        {
            IdentifierExpressionSyntax identifier => identifier,
            ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax target } => target,
            _ => null,
        };

        if (name is null
            || binder.ResolveName(name) is not { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax declarator }] }
            || declarator.Parent is not VariableDeclarationSyntax declaration
            || !declaration.HasModifier("const")
            || declarator.Initializer is not { } initializer)
        {
            return null;
        }

        if (expression is ElementAccessExpressionSyntax element)
        {
            return declarator.IsArray
                   && Evaluate(element.Index) is { Kind: GlslConstantKind.Int or GlslConstantKind.Uint } index
                   && initializer is InvocationExpressionSyntax constructor
                   && constructor.ArgumentExpressions.ElementAtOrDefault((int)index.Integer) is { } item
                ? item
                : null;
        }

        return declarator.IsArray ? null : initializer;
    }

    // const の変数の値を、初期値から求める。組み込みの整数の定数は、glslang の既定の資源の値にする。
    private GlslConstant? EvaluateVariable(IdentifierExpressionSyntax identifier, int depth)
    {
        // 組み込みの整数の定数 (gl_MaxSamples など) は、glslang の既定の資源の値にする。
        if (identifier.Name.StartsWith("gl_", StringComparison.Ordinal)
            && GlslResourceLimits.Values.TryGetValue(identifier.Name, out int limit)
            && binder.ResolveName(identifier) is { Kind: DeclaredNameKind.NotFound })
        {
            return new GlslConstant(limit, GlslConstantKind.Int, IsLiteral: false);
        }

        if (binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax declarator }] }
            || declarator.Parent is not VariableDeclarationSyntax declaration
            || !declaration.HasModifier("const")
            || declarator.IsArray
            || declarator.Initializer is not { } initializer)
        {
            return null;
        }

        return Evaluate(initializer, depth + 1) is { } value ? value with { IsLiteral = false } : null;
    }

    // const でない変数と言い切れるか。
    private bool IsNonConstantVariable(IdentifierExpressionSyntax identifier, int depth)
        => binder.ResolveName(identifier) is { Kind: DeclaredNameKind.NotFound }
            ? builtins is not null && identifier.Name.StartsWith("gl_", StringComparison.Ordinal)
              && builtins.GetVariables(identifier.Name) is { IsEmpty: false } variables && variables.All(v => v.Storage != "const")
            : binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global, Candidates: { IsEmpty: false } candidates }
           && candidates.All(c => c.Declarator is ParameterSyntax
                                  || c.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } declarator
                                     && (!declaration.HasModifier("const")
                                         || declarator.Initializer is { } initializer && IsNotConstant(initializer, depth + 1)));
}
