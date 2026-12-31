using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang で、コンパイル時の定数が必要な式に含まれる、定数でない変数を探す。</summary>
internal static class SlangNonConstants
{
    /// <summary>式に含まれる、定数でない変数を探す。</summary>
    /// <param name="binder">名前の宣言を取得する仕組み。</param>
    /// <param name="expression">定数が必要な式。</param>
    /// <returns>変数の名前と、その種類の説明。存在しないか、特定できない場合は <see langword="null"/>。</returns>
    /// <remarks>関数とメソッドの呼び出しの引数は、値を使用しない呼び出し (<c>sizeof(x)</c>・<c>a.getCount()</c>) がありうるため、検査しない。</remarks>
    public static (IdentifierExpressionSyntax Name, string Kind)? Find(ExpressionTypeBinder binder, ExpressionSyntax expression)
    {
        foreach (IdentifierExpressionSyntax name in Identifiers(expression))
        {
            if (Describe(binder, name) is { } kind)
            {
                return (name, kind);
            }
        }

        return null;
    }

    /// <summary>式を整数の定数にできない理由を探す (定数でない変数・関数の呼び出し・浮動小数点数の計算など)。</summary>
    /// <param name="compilation">式を含むコンパイル。</param>
    /// <param name="program">式を含むプログラム。</param>
    /// <param name="binder">名前の宣言を取得する仕組み。</param>
    /// <param name="expression">整数の定数が必要な式。</param>
    /// <returns>報告する位置と理由。定数にできるか、特定できない場合は <see langword="null"/>。</returns>
    /// <remarks>slangc 2026.19 で確認した規則。浮動小数点数のリテラルは、1 つだけの場合と、整数に型変換する場合に受け付ける。</remarks>
    public static (ShaderSyntaxToken At, string Reason)? FindInvalidInteger(ShaderCompilation compilation, AnalyzedProgram program, ExpressionTypeBinder binder, ExpressionSyntax expression)
    {
        if (Find(binder, expression) is var (variable, kind))
        {
            return (variable.Identifier, $"{kind} '{variable.Name}' は定数ではありません");
        }

        return Walk(expression, 0);

        (ShaderSyntaxToken At, string Reason)? Walk(ExpressionSyntax node, int depth)
        {
            switch (node)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return Walk(parenthesized.Expression, depth);

                case CastExpressionSyntax cast:
                    return Walk(cast.Operand, depth);

                case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "+" or "~" } unary:
                    return Walk(unary.Operand, depth);

                case ConditionalExpressionSyntax conditional:
                    return Walk(conditional.Condition, depth) ?? Walk(conditional.WhenTrue, depth) ?? Walk(conditional.WhenFalse, depth);

                case PrefixUnaryExpressionSyntax { OperatorToken: { Text: "!" } not, Operand: LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } }:
                    return (not, "整数に ! を付けた式は使用できません");

                case BinaryExpressionSyntax { OperatorToken: { Kind: ShaderSyntaxKind.CommaToken } comma }:
                    return (comma, ", を使用した式は使用できません");

                case BinaryExpressionSyntax { OperatorToken: { Text: "&&" or "||" } logical } joined when IsNumberLiteral(joined.Left) || IsNumberLiteral(joined.Right):
                    return (logical, "整数に && と || は使用できません");

                case BinaryExpressionSyntax binary:
                    return IsFloatLiteral(binary.Left) || IsFloatLiteral(binary.Right)
                        ? (binary.OperatorToken, "浮動小数点数の計算は使用できません")
                        : Walk(binary.Left, depth) ?? Walk(binary.Right, depth);

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax called } call:
                    if (compilation.TypeSystem.TryDescribeNumeric(called.Name, out ShaderNumericShape shape))
                    {
                        if (shape.Kind != ShaderNumericKind.Scalar)
                        {
                            return (called.Identifier, $"{called.Name} の値は整数ではありません");
                        }

                        return call.ArgumentExpressions.Select(a => Walk(a, depth)).FirstOrDefault(r => r is not null);
                    }

                    return called.Name is not ("sizeof" or "alignof" or "countof") && !called.Name.StartsWith("__", StringComparison.Ordinal)
                           && binder.ResolveName(called).Candidates.IsDefaultOrEmpty
                           && (compilation.TypeSystem.IsKnownFunction(called.Name, program.Tree)
                               || compilation.GetFunctionDeclarations(called.Name, program) is { IsDefaultOrEmpty: false } functions && functions.All(f => f.Parent is CompilationUnitSyntax))
                        ? (called.Identifier, $"関数 '{called.Name}' の呼び出しは、定数として計算されません")
                        : null;

                case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax vector } member when Constant(vector) is { } value && ShapeOf(value.Type) is ShaderNumericKind.Vector:
                    return (member.NameToken, $"定数 '{vector.Name}' の成分は、整数の定数として使用できません");

                case MemberAccessExpressionSyntax { Target: InvocationExpressionSyntax { Target: IdentifierExpressionSyntax constructed } } component
                    when compilation.TypeSystem.TryDescribeNumeric(constructed.Name, out ShaderNumericShape built) && built.Kind == ShaderNumericKind.Vector:
                    return (component.NameToken, "ベクトルの成分は、整数の定数として使用できません");

                case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax indexed } when Constant(indexed) is { Declarator.IsArray: false } value && ShapeOf(value.Type) is ShaderNumericKind.Vector:
                    return (indexed.Identifier, $"定数 '{indexed.Name}' の成分は、整数の定数として使用できません");

                // S.F の static const の変数。
                case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax owner } member when StaticField(owner, member.Name) is { } type && IsFloat(type):
                    return (member.NameToken, $"浮動小数点数の定数 '{owner.Name}.{member.Name}' は、整数の定数として使用できません");

                case MemberAccessExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax owner } member } when StaticField(owner, member.Name) is { } type && ShapeOf(type) is ShaderNumericKind.Vector:
                    return (member.NameToken, $"定数 '{owner.Name}.{member.Name}' の成分は、整数の定数として使用できません");

                case IdentifierExpressionSyntax identifier when Constant(identifier) is { } constant:
                    if (constant.Declarator.IsArray || ShapeOf(constant.Type) is not ShaderNumericKind.Scalar)
                    {
                        return null;
                    }

                    if (IsFloat(constant.Type))
                    {
                        return (identifier.Identifier, $"浮動小数点数の定数 '{identifier.Name}' は、整数の定数として使用できません");
                    }

                    return constant.Declarator.Initializer is { } initializer && depth < 8 && Walk(initializer, depth + 1) is var (_, reason)
                        ? (identifier.Identifier, $"'{identifier.Name}' の値は、コンパイル時の定数ではありません ({reason})")
                        : null;

                default:
                    return null;
            }
        }

        static bool IsNumberLiteral(ExpressionSyntax value) => value is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken };

        // const で宣言した変数。
        (TypeSyntax Type, VariableDeclaratorSyntax Declarator)? Constant(IdentifierExpressionSyntax name)
            => !IsGenericParameter(name)
               && binder.ResolveName(name).Candidates is [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } declarator }]
               && !declaration.Type.IsPointer && declaration.Type.ArrayRanks.IsDefaultOrEmpty
                ? (declaration.Type, declarator)
                : null;

        TypeSyntax? StaticField(IdentifierExpressionSyntax owner, string field)
            => binder.ResolveName(owner).Candidates.IsDefaultOrEmpty && program.Structs.Where(s => s.Name == owner.Name).ToArray() is [var structure]
               && structure.Fields.Where(f => f.Variables.Any(v => v.Name == field && !v.IsArray)).ToArray() is [var declaration]
               && declaration.ModifierTokens.Concat(declaration.Type.ModifierTokens).Any(t => t.Text == "const")
                ? declaration.Type
                : null;

        ShaderNumericKind? ShapeOf(TypeSyntax type) => compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) ? shape.Kind : null;

        bool IsFloat(TypeSyntax type) => compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar && shape.BaseName is "float" or "half" or "double" or "min16float";

        static bool IsFloatLiteral(ExpressionSyntax node) => node switch
        {
            ParenthesizedExpressionSyntax parenthesized => IsFloatLiteral(parenthesized.Expression),
            PrefixUnaryExpressionSyntax unary => IsFloatLiteral(unary.Operand),
            LiteralExpressionSyntax literal => ShaderLiteral.GetTypeName(literal.Token) is "float" or "half" or "double",
            _ => false,
        };
    }

    private static IEnumerable<IdentifierExpressionSyntax> Identifiers(SyntaxNode node)
        => node switch
        {
            IdentifierExpressionSyntax identifier => [identifier],
            InvocationExpressionSyntax => [],
            _ => node.ChildNodes().SelectMany(Identifiers),
        };

    /// <summary>定数でない変数の説明 (uniform・仮引数・局所変数・static の変数)。</summary>
    private static string? Describe(ExpressionTypeBinder binder, IdentifierExpressionSyntax name)
    {
        // 型の仮引数 (<let N : int>) は、外側の同じ名前の変数を隠す。
        if (IsGenericParameter(name) || binder.ResolveName(name).Candidates is not [{ Declarator: var declarator }])
        {
            return null;
        }

        return declarator switch
        {
            ParameterSyntax parameter when !parameter.ModifierTokens.Any(IsConstant) => "仮引数",
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax or ConstantBufferDeclarationSyntax } global }
                when !global.ModifierTokens.Concat(global.Type.ModifierTokens).Any(IsConstant)
                => global.ModifierTokens.Any(t => t.Text == "static") ? "const でない static の変数" : "uniform の変数",
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } local }
                when !local.ModifierTokens.Concat(local.Type.ModifierTokens).Any(IsConstant) => "局所変数",
            _ => null,
        };

        static bool IsConstant(ShaderSyntaxToken token) => token.Text is "const" or "constexpr";
    }

    private static bool IsGenericParameter(IdentifierExpressionSyntax name)
    {
        return name.Ancestors().Any(a => a is FunctionDeclarationSyntax function && Contains(function.GenericParameterTokens)
                                         || a is StructDeclarationSyntax structure && Contains(structure.GenericParameterTokens));

        bool Contains(ImmutableArray<ShaderSyntaxToken> tokens) => !tokens.IsDefaultOrEmpty && tokens.Any(t => t.Text == name.Name);
    }
}
