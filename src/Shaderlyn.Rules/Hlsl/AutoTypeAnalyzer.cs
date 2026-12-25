using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>HLSL 202x の <c>auto</c> の、使用できない場所と、型を推論できない値を報告する (HL0405)。</summary>
/// <remarks>規則は、DXC 1.10 の結果に基づく。HLSL 2021 以前と FXC では、<c>auto</c> を使用できない (HL0003)。</remarks>
internal sealed class AutoTypeAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidAutoType;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (!scope.Program.Tree.Hlsl().Dialects.Any(d => d.LanguageVersion >= HlslLanguageVersion.Hlsl202x))
        {
            return;
        }

        switch (node)
        {
            case VariableDeclarationSyntax { Type.NameToken: { Text: "auto" } type } declaration:
                CheckVariables(declaration, type, scope);
                break;

            case ParameterSyntax { Type.NameToken: { Text: "auto" } type }:
                Report(type, "仮引数の型に auto は使用できません。関数テンプレートを使用してください");
                break;

            case CastExpressionSyntax { Type.NameToken: { Text: "auto" } type }:
                Report(type, "型変換の型に auto は使用できません");
                break;

            case TypedefDeclarationSyntax typedef when typedef.Tokens.FirstOrDefault(t => t.Text == "auto") is { } type:
                Report(type, "typedef の型に auto は使用できません");
                break;

            case TypeSyntax { TemplateArguments: { IsDefaultOrEmpty: false } arguments } when arguments.FirstOrDefault(t => t.Text == "auto") is { } type:
                Report(type, "型引数に auto は使用できません");
                break;

            case ReturnStatementSyntax returned when HlslConstantEvaluator.FunctionOf(returned) is { ReturnType.Name: "auto" } function:
                CheckReturn(returned, function, scope);
                break;

            case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax target } call:
                CheckCall(call, target, scope);
                break;
        }

        void Report(ShaderSyntaxToken at, string message) => scope.Report(node, at, HlslCompilerSet.Dxc, message);
    }

    private static void CheckVariables(VariableDeclarationSyntax declaration, ShaderSyntaxToken type, Scope scope)
    {
        if (declaration.Parent is StructDeclarationSyntax && !declaration.HasModifier("static"))
        {
            scope.Report(declaration, type, HlslCompilerSet.Dxc, "構造体のフィールドの型に auto は使用できません");
            return;
        }

        (string Name, string Shape)? first = null;

        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
        {
            string? problem = variable switch
            {
                { IsArray: true } => $"auto の配列 '{variable.Name}' は宣言できません。要素の型を書いてください",
                { Initializer: null } => $"auto の変数 '{variable.Name}' には初期値が必要です",
                { Initializer: InitializerListExpressionSyntax } => $"初期化リストから、'{variable.Name}' の型は推論できません。型を書いてください",
                { Initializer: { } value } when value.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == variable.Name)
                    => $"auto の変数 '{variable.Name}' の初期値で、'{variable.Name}' 自身は使用できません",
                { Initializer: { } value } => Describe(value, scope) is { } source ? $"{source}から、auto の型は推論できません" : null,
            };

            if (problem is not null)
            {
                scope.Report(declaration, variable.NameToken, HlslCompilerSet.Dxc, problem);
                continue;
            }

            if (ShapeOf(variable.Initializer!, scope) is not { } shape)
            {
                continue;
            }

            if (first is { } earlier && earlier.Shape != shape)
            {
                scope.Report(declaration, type, HlslCompilerSet.Dxc, $"1 つの auto の宣言で、'{earlier.Name}' は {earlier.Shape}、'{variable.Name}' は {shape} と推論され、一致しません。宣言を分けてください");
                return;
            }

            first ??= (variable.Name, shape);
        }
    }

    private static void CheckReturn(ReturnStatementSyntax returned, FunctionDeclarationSyntax function, Scope scope)
    {
        ShaderSyntaxToken at = returned.DescendantTokens().First();

        if (returned.Expression is { } value && Describe(value, scope) is { } source)
        {
            scope.Report(returned, at, HlslCompilerSet.Dxc, $"{source}から、auto の型は推論できません");
            return;
        }

        if (TypeOf(returned) is not { } type)
        {
            return;
        }

        foreach (ReturnStatementSyntax earlier in function.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().TakeWhile(r => !ReferenceEquals(r, returned)))
        {
            if (TypeOf(earlier) is { } other && other != type)
            {
                scope.Report(returned, at, HlslCompilerSet.Dxc, $"戻り値の型が auto の関数 '{function.Name}' で、前の return は {other}、この return は {type} と推論され、一致しません");
                return;
            }
        }

        string? TypeOf(ReturnStatementSyntax statement) => statement.Expression is { } expression ? ShapeOf(expression, scope) : "void";
    }

    /// <summary>戻り値の型を推論する前の、<c>auto</c> の関数の呼び出しを検査する。</summary>
    private static void CheckCall(InvocationExpressionSyntax call, IdentifierExpressionSyntax target, Scope scope)
    {
        if (call.Ancestors().OfType<TemplateDeclarationSyntax>().Any()
            || scope.Compilation.GetFunctionDeclarations(target.Name, scope.Program) is not { IsDefaultOrEmpty: false } declared
            || !declared.All(d => d.ReturnType.Name == "auto" && d.Parent is CompilationUnitSyntax)
            || !scope.Binder.ResolveName(target).Candidates.IsDefaultOrEmpty
            || scope.Binder.CallsNonGlobalFunction(call, target.Name))
        {
            return;
        }

        FunctionDeclarationSyntax? caller = HlslConstantEvaluator.FunctionOf(call);
        FunctionDeclarationSyntax[] definitions = [.. scope.Program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
            .Where(f => f.Name == target.Name && f.IsDefinition)];

        // 呼び出しより前に定義しているか、再帰の前に値を返しているか。
        bool isDeduced = caller is null || definitions.Any(d => ReferenceEquals(d, caller)
            ? d.DescendantNodesAndSelf().TakeWhile(n => !ReferenceEquals(n, call)).OfType<ReturnStatementSyntax>().Any(r => !r.DescendantNodesAndSelf().Contains(call))
            : IsBefore(d, caller, scope));

        if (!isDeduced)
        {
            scope.Report(call, target.DescendantTokens().First(), HlslCompilerSet.Dxc, $"戻り値の型が auto の関数 '{target.Name}' は、定義より前に呼び出せません");
        }
    }

    private static bool IsBefore(FunctionDeclarationSyntax definition, FunctionDeclarationSyntax caller, Scope scope)
        => scope.Program.Tree.Root.DescendantNodesAndSelf().First(n => ReferenceEquals(n, definition) || ReferenceEquals(n, caller)) == definition;

    /// <summary>型を推論できない値の説明。推論できるか、特定できない場合は <see langword="null"/>。</summary>
    private static string? Describe(ExpressionSyntax value, Scope scope)
    {
        switch (value)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Describe(parenthesized.Expression, scope);

            case LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken }:
                return "文字列";

            case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "ResourceDescriptorHeap" or "SamplerDescriptorHeap" } heap }:
                return $"{heap.Name} の要素";

            case MemberAccessExpressionSyntax { Name: "mips" or "sample" } view when IsTexture(view, scope):
                return $".{view.Name} ";

            case ElementAccessExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "mips" or "sample" } view } when IsTexture(view, scope):
                return $".{view.Name}[…] ";

            case IdentifierExpressionSyntax identifier:
                NameResolution resolved = scope.Binder.ResolveName(identifier);

                if (resolved.Candidates.IsDefaultOrEmpty)
                {
                    return resolved.Kind != DeclaredNameKind.Local && scope.Compilation.GetFunctionDeclarations(identifier.Name, scope.Program) is { IsDefaultOrEmpty: false } ? $"関数 '{identifier.Name}' " : null;
                }

                return resolved.Candidates.All(c => c.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration }
                                                    && SubobjectAnalyzer.IsSubobject(declaration.Type.Name) && !scope.Binder.IsStructType(declaration.Type.Name))
                    ? $"サブオブジェクト '{identifier.Name}' "
                    : null;

            default:
                return null;
        }
    }

    private static bool IsTexture(MemberAccessExpressionSyntax view, Scope scope)
        => scope.Types.TypeOf(view.Target) is { IsArray: false } owner && ResourceIndexAnalyzer.HasView(owner.Name, view.Name);

    /// <summary>推論される数値の型。数値でないか、特定できない場合は <see langword="null"/>。</summary>
    private static string? ShapeOf(ExpressionSyntax value, Scope scope)
    {
        if (scope.Types.TypeOf(value) is not { IsArray: false } type || !scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape))
        {
            return null;
        }

        string? element = shape.BaseName switch
        {
            "bool" or "int" or "uint" or "float" or "double" => shape.BaseName,
            "dword" or "uint32_t" => "uint",
            "int32_t" => "int",
            "float32_t" => "float",
            _ => null,
        };

        return element is null ? null : shape.Kind switch
        {
            ShaderNumericKind.Scalar => element,
            ShaderNumericKind.Vector => $"{element}{shape.Rows * shape.Columns}",
            _ => $"{element}{shape.Rows}x{shape.Columns}",
        };
    }
}
