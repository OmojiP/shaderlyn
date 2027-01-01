using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>列挙子の値の誤りと、使用できない場所の列挙型の値を報告する (HL0419)。</summary>
/// <remarks>規則は DXC 1.10 の実測に基づく。基になる型を指定した列挙型と <c>enum class</c> は、値の変換の決まりが <c>enum</c> より厳しい。</remarks>
internal sealed class EnumUseAnalyzer : HlslNodeAnalyzer
{
    /// <summary>これより絶対値の大きい整数は、<c>double</c> で正確に表せない。</summary>
    private const double MaxExact = 9007199254740992;

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidEnumUse;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case EnumDeclarationSyntax enumeration when !enumeration.Ancestors().OfType<TemplateDeclarationSyntax>().Any():
                CheckMembers(enumeration, scope);
                break;

            // enum E e; は、宣言した列挙型だけに使用できる。
            case VariableDeclarationSyntax variable
                when variable.ModifierTokens.Concat(variable.Type.ModifierTokens).Any(m => m.Text == "enum")
                    && !scope.Binder.TryGetEnum(variable.Type.Name, out _)
                    && !scope.Program.Tree.Root.DescendantNodesAndSelf().OfType<TypedefDeclarationSyntax>().Any(t => t.Tokens is [.., { } alias] && alias.Text == variable.Type.Name):
                scope.Report(variable, variable.Type.NameToken, HlslCompilerSet.Dxc, $"列挙型 '{variable.Type.Name}' が宣言されていません。");
                break;

            case SwitchLabelStatementSyntax { Value: { } value } label when label.FirstAncestorOrDefault<SwitchStatementSyntax>() is { } parent:
                CheckLabel(value, parent.Expression, scope);
                break;

            case ElementAccessExpressionSyntax { Index: { } index } access when ScopedEnumOf(index, scope) is { } type && IsNumericAccess(access, scope):
                Report(index, $"enum class の {type} の値は、添字に使用できません。(int) で整数に変換してください。", scope);
                break;

            case VariableDeclaratorSyntax { ArrayRankTokens: [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { } type, { Kind: ShaderSyntaxKind.ColonColonToken }, { }, { Kind: ShaderSyntaxKind.CloseBracketToken }, ..] } variable
                when scope.Binder.TryGetEnum(type.Text, out EnumInfo? info) && info.IsScoped:
                scope.Report(variable, type, HlslCompilerSet.Dxc, $"enum class の {type.Text} の値は、配列の大きさに使用できません。(int) で整数に変換してください。");
                break;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Target: IdentifierExpressionSyntax target } member
                when scope.Binder.TryGetEnum(target.Name, out EnumInfo? owner) && owner.Members.Contains(member.Name) && scope.Binder.ResolveName(target).Kind == DeclaredNameKind.NotFound:
                Report(member, $"列挙子は '.' で参照できません。{target.Name}::{member.Name} と書いてください。", scope);
                break;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } component when EnumOf(component.Target, scope) is { } valued:
                scope.Report(component, component.NameToken, HlslCompilerSet.Dxc, $"列挙型の {valued} の値に、メンバー '{component.Name}' は存在しません。");
                break;

            case ElementAccessExpressionSyntax element when EnumOf(element.Target, scope) is { } subscripted && scope.Types.TypeOf(element.Target) is not { IsArray: true }:
                Report(element, $"列挙型の {subscripted} の値に、添字は使用できません。", scope);
                break;
        }
    }

    private static void CheckMembers(EnumDeclarationSyntax enumeration, Scope scope)
    {
        bool isStrict = enumeration.IsScoped || !enumeration.BaseTypeTokens.IsDefaultOrEmpty;
        string based = enumeration.BaseTypeTokens.IsDefaultOrEmpty ? "int" : enumeration.BaseTypeTokens[^1].Text;
        double? maximum = !isStrict ? null : based switch { "int" => int.MaxValue, "uint" => uint.MaxValue, _ => null };
        double? previous = -1;

        for (int i = 0; i < enumeration.Members.Length; i++)
        {
            EnumMemberSyntax member = enumeration.Members[i];

            if (member.Value is not { } value)
            {
                if (previous is { } last && last == maximum)
                {
                    scope.Report(member, member.NameToken, HlslCompilerSet.Dxc, $"列挙子 '{member.Name}' の値 ({last + 1:F0}) は、基になる型 {based} の範囲を超えています。値を指定してください。");
                }

                previous++;
                continue;
            }

            if (FindError(value, enumeration, i, isStrict, scope) is { } message)
            {
                Report(value, $"列挙子 '{member.Name}' の値が正しくありません。{message}", scope);
                previous = null;
                continue;
            }

            previous = scope.Constants.Evaluate(value) is { IsInteger: true, Value: > -MaxExact and < MaxExact } constant
                ? based switch { "int" => (int)(long)constant.Value, "uint" => (uint)(long)constant.Value, _ => constant.Value }
                : null;
        }
    }

    /// <summary>列挙子の値の誤り。</summary>
    private static string? FindError(ExpressionSyntax value, EnumDeclarationSyntax enumeration, int index, bool isStrict, Scope scope)
    {
        if (value is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken })
        {
            return "整数を指定してください。";
        }

        foreach (ExpressionSyntax node in value.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            // 計算されない部分の式と、sizeof の実引数の値は、定数でなくても誤りにならない。
            if (node.Ancestors().TakeWhile(a => !ReferenceEquals(a, enumeration)).Any(a => a is ConditionalExpressionSyntax
                or BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" } or InvocationExpressionSyntax { TargetName: "sizeof" }))
            {
                continue;
            }

            switch (node)
            {
                case IdentifierExpressionSyntax identifier when scope.Binder.ResolveName(identifier) is var resolved:
                    if (resolved is { Kind: DeclaredNameKind.Global or DeclaredNameKind.Local, Candidates: [{ Declarator: { } declarator, Condition.IsAlways: true } found] })
                    {
                        if (!HlslConstantEvaluator.IsConstantVariable(scope.Binder, declarator, resolved.Kind)
                            || identifier.Parent is ElementAccessExpressionSyntax or MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken }
                            || (isStrict && !found.Type.IsArray && IsFloating(found.Type.TypeName, scope)))
                        {
                            return $"'{identifier.Name}' の値はコンパイル時に決まりません。リテラルか static const の整数を使用してください。";
                        }
                    }
                    else if (resolved.Kind == DeclaredNameKind.NotFound && IsDeclaredLater(identifier.Name, enumeration, index, scope))
                    {
                        return $"列挙子 '{identifier.Name}' は、まだ宣言されていません。";
                    }

                    break;

                case BinaryExpressionSyntax { OperatorToken.Text: "/" or "%" } division
                    when scope.Constants.Evaluate(division.Right) is { IsInteger: true, Value: 0 } && scope.Constants.Evaluate(division.Left) is { IsInteger: true }:
                    return "0 で割ることはできません。";

                case InvocationExpressionSyntax { TargetName: { } name } when scope.Compilation.GetFunctionDeclarations(name, scope.Program) is { IsDefaultOrEmpty: false }:
                    return $"関数 '{name}' の呼び出しは、コンパイル時に決まる値として扱われません。";
            }
        }

        string? type = scope.Binder.GetEvaluatorFor(value).Evaluate(value);

        return IsFloating(type, scope) ? "浮動小数の値は使用できません。整数を指定してください。"
            : type is not null && type != enumeration.Name && scope.Binder.TryGetEnum(type, out EnumInfo? other) && other.IsScoped
                ? $"enum class の {type} の値は、整数に変換されません。(int) で変換してください。"
                : null;
    }

    /// <summary>名前が、同じ列挙型でその位置以降に宣言した列挙子だけを指すか。</summary>
    private static bool IsDeclaredLater(string name, EnumDeclarationSyntax enumeration, int index, Scope scope)
        => enumeration.Members.Skip(index).Any(m => m.Name == name)
           && !enumeration.Members.Take(index).Any(m => m.Name == name)
           && !scope.Program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>().Any(e => !ReferenceEquals(e, enumeration) && e.Members.Any(m => m.Name == name));

    private static void CheckLabel(ExpressionSyntax value, ExpressionSyntax switched, Scope scope)
    {
        if (scope.Binder.GetEvaluatorFor(switched).Evaluate(switched) is not { } target
            || scope.Binder.GetEvaluatorFor(value).Evaluate(value) is not { } type
            || type == target)
        {
            return;
        }

        if (scope.Binder.TryGetEnum(target, out _))
        {
            if (scope.Binder.TryGetEnum(type, out _) || IsInteger(type, scope))
            {
                Report(value, $"switch の値の型は列挙型の {target} です。case には {target} の列挙子を指定してください。", scope);
            }
        }
        else if (IsInteger(target, scope) && scope.Binder.TryGetEnum(type, out EnumInfo? label) && label.IsScoped)
        {
            Report(value, $"enum class の {type} の値は、{target} に変換されません。switch の値を {type} に変換してください。", scope);
        }
    }

    private static string? EnumOf(ExpressionSyntax expression, Scope scope)
        => (scope.Types.TypeOf(expression)?.Name ?? scope.Binder.GetEvaluatorFor(expression).Evaluate(expression)) is { } type && !scope.Binder.IsStructType(type) && scope.Binder.TryGetEnum(type.Split("::")[^1], out _) ? type : null;

    private static string? ScopedEnumOf(ExpressionSyntax expression, Scope scope)
        => scope.Binder.GetEvaluatorFor(expression).Evaluate(expression) is { } type && scope.Binder.TryGetEnum(type, out EnumInfo? info) && info.IsScoped ? type : null;

    /// <summary>数値の配列・ベクトル・行列の要素の参照か。構造体の <c>operator[]</c> を除く。</summary>
    private static bool IsNumericAccess(ElementAccessExpressionSyntax access, Scope scope)
    {
        ExpressionTypeEvaluator evaluator = scope.Binder.GetEvaluatorFor(access);
        string? target = evaluator.Evaluate(access.Target);
        return (target is null || scope.IsNumeric(target)) && evaluator.Evaluate(access) is { } element && scope.IsNumeric(element);
    }

    private static bool IsFloating(string? type, Scope scope)
        => scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar
           && (shape.BaseName.Contains("float", StringComparison.Ordinal) || shape.BaseName is "half" or "double" or "min10float");

    private static bool IsInteger(string type, Scope scope)
        => scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar && !IsFloating(type, scope) && shape.BaseName != "bool";

    private static void Report(ExpressionSyntax expression, string message, Scope scope)
    {
        if (expression.DescendantTokens().FirstOrDefault() is { } at)
        {
            scope.Report(expression, at, HlslCompilerSet.Dxc, message);
        }
    }
}
