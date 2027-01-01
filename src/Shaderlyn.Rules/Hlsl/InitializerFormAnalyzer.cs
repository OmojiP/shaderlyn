using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>HLSL では使用できない、初期化とコンストラクターの書き方を報告する (HL0407)。</summary>
/// <remarks>規則は、C++ で使用できる書き方を DXC 1.10 と FXC 10.1 でコンパイルした結果に基づく。</remarks>
internal sealed class InitializerFormAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidInitializerForm;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case InitializerListExpressionSyntax { Parent: ParameterSyntax } list:
                scope.Report(list, list.OpenBrace, HlslCompilerSet.Dxc, "仮引数の既定の値に { … } は使用できません");
                break;

            case InitializerListExpressionSyntax { Parent: not (VariableDeclaratorSyntax or InitializerListExpressionSyntax) } list:
                scope.Report(list, list.OpenBrace, HlslCompilerSet.Both, "{ … } は、変数の初期化子としてだけ使用できます");
                break;

            // 値が 1 つの場合は、型変換として扱われる。
            case InvocationExpressionSyntax { HasTypeArguments: true, Target: IdentifierExpressionSyntax generic } call
                when call.ArgumentExpressions.Count() != 1 && scope.Binder.IsTemplateStruct(generic.Name) && scope.Compilation.GetFunctionDeclarations(generic.Name, scope.Program).IsDefaultOrEmpty:
                scope.Report(call, generic.DescendantTokens().First(), HlslCompilerSet.Dxc, $"構造体 '{generic.Name}' に、コンストラクターは使用できません。{{ … }} で変数を初期化するか、({string.Concat(generic.DescendantTokens().Select(t => t.Text))})0 と書いてください");
                break;

            case InvocationExpressionSyntax { HasTypeArguments: false, Target: IdentifierExpressionSyntax { Name: { } type } target } call:
                CheckConstructor(call, target, type, scope);
                break;

            case InvocationExpressionSyntax { Target: ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: { } element } target } } call when scope.IsNumeric(element):
                scope.Report(call, target.Identifier, HlslCompilerSet.Both, $"'{element}[…](…)' のような、配列のコンストラクターは使用できません。{{ … }} で変数を初期化してください");
                break;

            case VariableDeclaratorSyntax { IsArray: false, Initializer: InitializerListExpressionSyntax { Elements.IsEmpty: false } list, Parent: VariableDeclarationSyntax { Type: { ArrayRanks.IsEmpty: true, Name: { } grouped } } }
                when HasUnnamedBitfield(grouped, scope, 0) && scope.Types.CountComponents(new HlslValueType(grouped, [])) is { } expected && CountOf(list, scope) is { } given && given != expected:
                scope.Report(list, list.OpenBrace, HlslCompilerSet.Dxc, $"初期化子の成分の数 ({given}) が、構造体 '{grouped}' の成分の数 ({expected}) と一致しません。名前のないビットフィールドにも、値が 1 つ必要です");
                break;

            case VariableDeclaratorSyntax { Initializer: InitializerListExpressionSyntax { Elements.IsEmpty: false } list, Parent: VariableDeclarationSyntax { Type: { ArrayRanks.IsEmpty: true, Name: { } element } } } variable
                when variable.ArrayRankTokens is [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }]
                     && scope.Types.CountComponents(new HlslValueType(element, [])) is > 1 and { } size
                     && CountOf(list, scope) is { } written && written % size != 0:
                scope.Report(variable, variable.NameToken, HlslCompilerSet.Both, $"配列 '{variable.Name}' の初期化子の成分の数 ({written}) が、要素の型 {element} の成分の数 ({size}) の倍数ではないため、配列の大きさが決まりません");
                break;

            case VariableDeclaratorSyntax { BraceInitializerToken: { } brace, Initializer: { } } variable:
                scope.Report(variable, brace, HlslCompilerSet.Both, "型を付けた { … } は使用できません。型を省略してください");
                break;

            case VariableDeclaratorSyntax { BraceInitializerToken: { } brace, EqualsToken: null, Parent: VariableDeclarationSyntax { Type.Name: { } type } } variable
                when scope.IsNumeric(type) || scope.Binder.IsStructType(type):
                scope.Report(variable, brace, HlslCompilerSet.Fxc, $"'{variable.Name}' の初期化子には = が必要です");
                break;

            case VariableDeclaratorSyntax { EqualsToken: { } equals, Parent: VariableDeclarationSyntax { Parent: StructDeclarationSyntax } field } variable when !field.HasModifier("static"):
                scope.Report(variable, equals, HlslCompilerSet.Both, $"構造体のフィールド '{variable.Name}' に、既定の値は指定できません");
                break;

            case FunctionDeclarationSyntax { Body: null, IsOperator: false } function:
                CheckDirectInitialization(function, scope);
                break;
        }
    }

    /// <summary>名前のないビットフィールド (<c>int : 4;</c>) を持つ構造体か。</summary>
    private static bool HasUnnamedBitfield(string type, Scope scope, int depth)
        => depth < 8 && scope.Program.Structs.Where(s => s.Name == type).Any(s => s.Members.Any(m => m is IncompleteDeclarationSyntax { Tokens: [.., { Kind: ShaderSyntaxKind.ColonToken }, { Kind: ShaderSyntaxKind.NumericLiteralToken }, { Kind: ShaderSyntaxKind.SemicolonToken }] })
            || s.Fields.Any(f => HasUnnamedBitfield(f.Type.Name, scope, depth + 1)) || (s.BaseTypeName is { } parent && HasUnnamedBitfield(parent, scope, depth + 1)));

    /// <summary>初期化子の成分の数。特定できない場合は <see langword="null"/>。</summary>
    private static int? CountOf(InitializerListExpressionSyntax list, Scope scope)
    {
        int total = 0;

        foreach (ExpressionSyntax element in list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>())
        {
            if ((element is InitializerListExpressionSyntax nested ? CountOf(nested, scope) : scope.Types.CountComponents(element)) is not { } count)
            {
                return null;
            }

            total += count;
        }

        return total;
    }

    private static void CheckConstructor(InvocationExpressionSyntax call, IdentifierExpressionSyntax target, string type, Scope scope)
    {
        if (scope.IsNumeric(type))
        {
            if (!call.ArgumentExpressions.Any())
            {
                scope.Report(call, target.Identifier, HlslCompilerSet.Both, $"'{type}()' には引数が必要です。0 で初期化する場合は ({type})0 と書いてください");
            }
        }
        else if (scope.Binder.IsStructType(type)
                 && !scope.Binder.IsTemplateStruct(type)
                 && scope.Compilation.GetFunctionDeclarations(type, scope.Program).IsDefaultOrEmpty
                 && !scope.Binder.CallsNonGlobalFunction(call, type))
        {
            // DXC は、成分の数が一致する値 1 つから作成できる。
            bool isConversion = call.ArgumentExpressions.ToArray() is [{ } value]
                && !(scope.Types.CountComponents(new HlslValueType(type, [])) is { } expected && scope.Types.CountComponents(value) is { } actual && expected != actual);
            scope.Report(call, target.Identifier, isConversion ? HlslCompilerSet.Fxc : HlslCompilerSet.Both, $"構造体 '{type}' に、コンストラクターは使用できません。{{ … }} で変数を初期化するか、({type})0 と書いてください");
        }
    }

    /// <summary><c>float2 v(1, 2);</c> を検査する。構文木では、本体のない関数の宣言になる。</summary>
    private static void CheckDirectInitialization(FunctionDeclarationSyntax function, Scope scope)
    {
        if (!function.SpecializationTokens.IsEmpty || !function.QualifierTokens.IsEmpty)
        {
            return;
        }

        if (function.Parameters.Any(p => p.Token?.Kind == ShaderSyntaxKind.NumericLiteralToken) || function.ParameterList.Any(NamesVariable))
        {
            scope.Report(function, function.NameToken, HlslCompilerSet.Both, $"'{function.Name}(…)' の形では変数を初期化できません。= を使用してください");
        }
        else if (function.Parent is LocalDeclarationStatementSyntax)
        {
            scope.Report(function, function.NameToken, HlslCompilerSet.Fxc, $"関数の中で、関数 '{function.Name}' を宣言できません");
        }

        // 型の代わりに変数の名前を書いた仮引数。
        bool NamesVariable(ParameterSyntax parameter)
        {
            if (parameter.NameToken.Text.Length > 0 || parameter.Type.NameToken.Text is not { Length: > 0 } name || function.Parent is not ShaderSyntaxNode parent)
            {
                return false;
            }

            if (scope.IsNumeric(parameter.Type.Name) || scope.Binder.IsStructType(name) || ResourceElementTypeAnalyzer.IsResource(name))
            {
                return false;
            }

            IdentifierExpressionSyntax reference = new(parameter.Type.NameToken);
            reference.SetParent(parent);
            return !scope.Binder.ResolveName(reference).Candidates.IsDefaultOrEmpty;
        }
    }
}
