using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>void</c>・<c>sizeof</c> の対象・組み込み関数に渡す構造体など、書いた場所で使用できない型を報告する (HL0405)。</summary>
/// <remarks>規則は DXC 1.10 と FXC 10.1 の実測に基づく。</remarks>
internal sealed class TypeUseAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.RestrictedTypePlacement;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case ParameterSyntax { Type: { Name: "void", IsPointer: false } type, Parent: FunctionDeclarationSyntax function } parameter:
                CheckVoidParameter(function, parameter, type, scope);
                break;

            case VariableDeclarationSyntax { Type: { Name: "void", IsPointer: false } type } declaration:
                bool isField = declaration.Parent is StructDeclarationSyntax;
                scope.Report(declaration, type.NameToken, isField || declaration.Variables.Any(v => v.IsArray) ? HlslCompilerSet.Both : HlslCompilerSet.Dxc, $"{(isField ? "フィールド" : "変数")}の型に void は使用できません。");
                break;

            case EnumDeclarationSyntax { BaseTypeTokens: { IsDefaultOrEmpty: false } tokens } enumeration when tokens.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken) is { } based && IsNotInteger(based, scope):
                scope.Report(enumeration, based, HlslCompilerSet.Dxc, $"列挙型の基になる型に {based.Text} は使用できません。整数のスカラーの型を指定してください。");
                break;

            case TypedefDeclarationSyntax { Parent: StructDeclarationSyntax } typedef:
                scope.Report(typedef, typedef.Keyword, typedef.Keyword.Text == "typedef" ? HlslCompilerSet.Both : HlslCompilerSet.Fxc, $"構造体の中で {typedef.Keyword.Text} は使用できません。構造体の外で宣言してください。");
                break;

            case StructDeclarationSyntax { AliasTokens.IsEmpty: false, Parent: StructDeclarationSyntax } nested:
                scope.Report(nested, nested.Modifiers[0], HlslCompilerSet.Both, "構造体の中で typedef は使用できません。構造体の外で宣言してください。");
                break;

            case CastExpressionSyntax { Type: { Name: "void", IsPointer: false } type } cast when scope.Binder.GetEvaluatorFor(cast).Evaluate(cast.Operand) is { } operand && operand != "void":
                scope.Report(cast, type.NameToken, HlslCompilerSet.Fxc, "値を void へ型変換できません。");
                break;

            case InvocationExpressionSyntax { TargetName: "sizeof", Target: IdentifierExpressionSyntax target } call:
                CheckSizeOf(call, target.Identifier, scope);
                break;

            // 組み込みの型を引数にした sizeof は、構文木にならない。
            case IncompleteExpressionSyntax { Tokens: [{ Text: "sizeof" } at, { Kind: ShaderSyntaxKind.OpenParenToken }, { } type, ..] } incomplete:
                scope.Report(incomplete, at, type.Text == "void" || ResourceElementTypeAnalyzer.IsResource(type.Text) ? HlslCompilerSet.Both : HlslCompilerSet.Fxc,
                    type.Text == "void" || ResourceElementTypeAnalyzer.IsResource(type.Text) ? $"{type.Text} の大きさは、sizeof で取得できません。" : "sizeof は使用できません。");
                break;

            case InvocationExpressionSyntax { TargetName: "TraceRay" or "CallShader" or "ReportHit" or "DispatchMesh", HasTypeArguments: false } call:
                CheckStructArgument(call, scope);
                break;
        }
    }

    private static void CheckVoidParameter(FunctionDeclarationSyntax function, ParameterSyntax parameter, TypeSyntax type, Scope scope)
    {
        if (!parameter.IsAbsenceMarker)
        {
            scope.Report(parameter, type.NameToken, HlslCompilerSet.Both, "仮引数の型に void は使用できません。");
        }
        else if (function.Parameters.Length > 1)
        {
            scope.Report(parameter, type.NameToken, HlslCompilerSet.Both, "void は、仮引数が存在しないことを表す (void) の形だけで使用できます。");
        }
        else if (parameter.ModifierTokens.Concat(type.ModifierTokens).FirstOrDefault() is { } modifier)
        {
            scope.Report(parameter, modifier, modifier.Text == "const" ? HlslCompilerSet.Both : HlslCompilerSet.Fxc, $"仮引数が存在しないことを表す void に、'{modifier.Text}' は付けられません。");
        }
    }

    private static void CheckSizeOf(InvocationExpressionSyntax call, ShaderSyntaxToken at, Scope scope)
    {
        if (call.ArgumentExpressions.ToArray() is not [{ } operand])
        {
            return;
        }

        string? name = (operand as IdentifierExpressionSyntax)?.Name;
        DeclaredName[] declared = operand is IdentifierExpressionSyntax identifier && scope.Binder.ResolveName(identifier) is { } resolved ? [.. resolved.Candidates] : [];
        string? type = declared is [{ Type.TypeName: { } variable }] ? variable : declared.Length > 0 ? null : name ?? scope.Binder.GetEvaluatorFor(call).Evaluate(operand);

        string? problem = name == "void" ? "void の大きさは、sizeof で取得できません。"
            : BitfieldIn(operand) is { } member && IsBitfield(member, scope) ? $"ビットフィールド '{member.Name}' の大きさは、sizeof で取得できません。"
            : type is not null && ResourceElementTypeAnalyzer.FindResource(scope.Compilation, scope.Program, call, type) is { } resource
                ? $"{(resource.Field is { } field ? $"リソースのフィールド '{field}' を含む {type}" : type)} の大きさは、sizeof で取得できません。sizeof は数値の型と、数値だけを含む構造体に使用してください。"
            : type is not null && scope.Compilation.Environment is IHlslEnvironment { SupportsSizeOfEnumerations: false } && HoldsEnumeration(type, scope, 0)
                ? $"{type} の大きさは、sizeof で取得できません。sizeof は、数値の型と、数値だけを含む構造体に使用してください。"
                : null;

        if (problem is not null)
        {
            scope.Report(call, at, HlslCompilerSet.Both, problem);
        }
        else
        {
            scope.Report(call, at, HlslCompilerSet.Fxc, "sizeof は使用できません。");
        }
    }

    /// <summary>列挙型か、列挙型のフィールドを含む構造体か。</summary>
    private static bool HoldsEnumeration(string type, Scope scope, int depth)
        => depth < 8
           && (scope.Program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>().Any(e => e.NameToken?.Text == type)
               || scope.Program.Structs.Any(s => s.Name == type && s.Fields.Any(f => !f.HasModifier("static") && HoldsEnumeration(f.Type.Name, scope, depth + 1))));

    /// <summary>式が指すメンバー。DXC では、複合代入の結果も左辺のメンバーを指すが、<c>=</c> の結果は指さない。</summary>
    private static MemberAccessExpressionSyntax? BitfieldIn(ExpressionSyntax operand) => operand switch
    {
        ParenthesizedExpressionSyntax parenthesized => BitfieldIn(parenthesized.Expression),
        AssignmentExpressionSyntax { OperatorToken.Text: not "=" } assignment => BitfieldIn(assignment.Left),
        _ => operand as MemberAccessExpressionSyntax,
    };

    private static bool IsNotInteger(ShaderSyntaxToken type, Scope scope)
        => scope.Compilation.TypeSystem.TryDescribeNumeric(type.Text, out ShaderNumericShape shape)
            ? shape.Kind != ShaderNumericKind.Scalar || shape.BaseName.Contains("float", StringComparison.Ordinal) || shape.BaseName is "half" or "double"
            : type.Text is "void" or "vector" or "matrix" || ResourceElementTypeAnalyzer.IsResource(type.Text) || (scope.Binder.IsStructType(type.Text) && !scope.Binder.IsTemplateStruct(type.Text));

    private static bool IsBitfield(MemberAccessExpressionSyntax member, Scope scope)
        => scope.Binder.GetEvaluatorFor(member).Evaluate(member.Target) is { } owner
           && scope.Program.Structs.Where(s => s.Name == owner).ToArray() is [{ } structure]
           && structure.Fields.SelectMany(f => f.Variables).Any(v => v.Name == member.Name && v.IsBitfield);

    /// <summary>ペイロードなどの構造体を受け取る最後の引数に、数値を渡している呼び出しを検査する。</summary>
    private static void CheckStructArgument(InvocationExpressionSyntax call, Scope scope)
    {
        string name = call.TargetName!;
        ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

        if (arguments.Length == (name switch { "TraceRay" => 8, "CallShader" => 2, "ReportHit" => 3, _ => 4 })
            && scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsEmpty
            && scope.Binder.GetEvaluatorFor(call).Evaluate(arguments[^1]) is { } type
            && scope.IsNumeric(type)
            && !(arguments[^1] is IdentifierExpressionSyntax identifier && scope.Binder.ResolveName(identifier) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: true } }] })
            && arguments[^1].DescendantTokens().FirstOrDefault() is { } at)
        {
            scope.Report(call, at, HlslCompilerSet.Dxc, $"{name} の最後の引数に {type} の値は使用できません。構造体の変数を渡してください。");
        }
    }
}
