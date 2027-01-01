using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>変数の呼び出しと、値の代わりに使用した関数・型・定数バッファの名前を報告する (HL0420)。</summary>
/// <remarks>
/// 規則は、DXC 1.10 と FXC 10.1 の結果に基づく。どちらも、実行されない場所でも誤りにする。
/// 関数の名前を代入・初期化・実引数などに使用したコードは HL0512 が、列挙型の名前に . を付けたコードは HL0419 が報告する。
/// </remarks>
internal sealed class NameUseAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidNameUse;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        // メソッドの中の S::x は、自分のフィールドを指す。
        if (node is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax or GenericNameExpressionSyntax { QualifierTokens.IsEmpty: true } } member)
        {
            GenericNameExpressionSyntax? generic = member.Target as GenericNameExpressionSyntax;
            string type = generic?.Name ?? ((IdentifierExpressionSyntax)member.Target).Name;

            StructDeclarationSyntax[] structures = generic is null
                ? [.. scope.Program.Structs.Where(s => s.Name == type && s.Parent is not TemplateDeclarationSyntax)]
                : [.. ExpressionTypeBinder.TemplateStructsOf(scope.Program.Tree.Root.Declarations).Select(t => t.Structure).Where(s => s.Name == type)];

            if (structures is [{ BaseTypeName: null } structure]
                && structure.Fields.Any(f => !f.HasModifier("static") && f.Variables.Any(v => v.Name == member.Name))
                && !structure.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == member.Name)
                && !member.Ancestors().Any(a => a is StructDeclarationSyntax or FunctionDeclarationSyntax { QualifierTokens.IsEmpty: false }))
            {
                scope.Report(member, member.NameToken, HlslCompilerSet.Both, $"'{member.Name}' は構造体 '{type}' の static でないフィールドなので、{type}:: では参照できません。変数から '.' で参照してください。");
            }

            return;
        }

        if (node is InvocationExpressionSyntax { HasTypeArguments: false, Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } called })
        {
            if (scope.Types.TypeOf(called.Target) is { IsArray: false } owner && IsCallableField(owner.Name, called.Name, scope, 0) == false)
            {
                scope.Report(called, called.NameToken, HlslCompilerSet.Both, $"'{called.Name}' は構造体 '{owner.Name}' のフィールドなので、呼び出せません。");
            }

            return;
        }

        if (node is not IdentifierExpressionSyntax { Name: { } name } identifier
            || scope.Compilation.UnanalyzedIdentifiers.Contains(name)
            || scope.Compilation.Environment.IsDefinedByEngine(name))
        {
            return;
        }

        NameResolution resolution = scope.Binder.ResolveName(identifier);
        bool isCalled = identifier.Parent is InvocationExpressionSyntax call && ReferenceEquals(call.Target, identifier);

        if (isCalled)
        {
            if (!((InvocationExpressionSyntax)identifier.Parent!).HasTypeArguments && IsVariable(resolution, name, scope))
            {
                scope.Report(identifier, identifier.Identifier, HlslCompilerSet.Both, $"'{name}' は変数なので、呼び出せません。");
            }

            return;
        }

        if (resolution.Kind != DeclaredNameKind.NotFound || !resolution.Candidates.IsDefaultOrEmpty || IsMember(identifier, name)
            || identifier.Ancestors().OfType<TemplateDeclarationSyntax>().Any(t => t.ParameterNames.Contains(name)))
        {
            return;
        }

        if (!scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsDefaultOrEmpty)
        {
            CheckFunction(identifier, name, scope);
        }
        else
        {
            CheckTypeOrBuffer(identifier, name, scope);
        }
    }

    /// <summary>構造体のメンバーを呼び出せるか。数値のフィールドの場合は <see langword="false"/>、メソッドか、特定できない場合は <see langword="null"/>。</summary>
    private static bool? IsCallableField(string type, string name, Scope scope, int depth)
    {
        if (depth > 8 || scope.Program.Structs.Where(s => s.Name == type).ToArray() is not [{ Parent: not TemplateDeclarationSyntax } structure]
            || structure.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == name))
        {
            return null;
        }

        return structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == name)) is { } field
            ? scope.IsNumeric(field.Type.Name) ? false : null
            : structure.BaseTypeName is { } parent ? IsCallableField(parent, name, scope, depth + 1) : null;
    }

    /// <summary>どの構成でも、呼び出せない変数を指すか。</summary>
    private static bool IsVariable(NameResolution resolution, string name, Scope scope)
        => resolution.Kind is DeclaredNameKind.Local or DeclaredNameKind.Global
           && !resolution.Candidates.IsDefaultOrEmpty
           // operator() を持つ構造体の変数は呼び出せる (HLSL 2021)。
           && resolution.Candidates.All(c => !scope.Binder.IsStructType(c.Type.TypeName) && !c.Declarator.Ancestors().OfType<TemplateDeclarationSyntax>().Any())
           && (resolution.Kind == DeclaredNameKind.Local
               || (scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsDefaultOrEmpty && !scope.Compilation.TypeSystem.IsKnownFunction(name, scope.Program.Tree)));

    /// <summary>囲む構造体のメンバーか、継承したメンバーを指しうるか。</summary>
    private static bool IsMember(IdentifierExpressionSyntax identifier, string name)
        => identifier.Ancestors().OfType<StructDeclarationSyntax>().Any(s => s.BaseType is not null || s.Fields.Any(f => f.Variables.Any(v => v.Name == name)))
           || identifier.Ancestors().OfType<FunctionDeclarationSyntax>().Any(f => !f.QualifierTokens.IsDefaultOrEmpty);

    private static void CheckFunction(IdentifierExpressionSyntax identifier, string name, Scope scope)
    {
        ShaderSyntaxNode child = identifier;

        while (child.Parent is ParenthesizedExpressionSyntax parenthesized)
        {
            child = parenthesized;
        }

        HlslCompilerSet rejecting = child.Parent switch
        {
            BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or ConditionalExpressionSyntax => HlslCompilerSet.Both,
            AssignmentExpressionSyntax assignment when ReferenceEquals(assignment.Left, child) || assignment.OperatorToken.Text != "=" => HlslCompilerSet.Both,
            MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } or ElementAccessExpressionSyntax => HlslCompilerSet.Both,
            IfStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or ForStatementSyntax => HlslCompilerSet.Both,
            InvocationExpressionSyntax { TargetName: { } called } when scope.Compilation.TypeSystem.IsKnownFunction(called, scope.Program.Tree) && !scope.IsNumeric(called)
                && scope.Compilation.GetFunctionDeclarations(called, scope.Program).IsDefaultOrEmpty => HlslCompilerSet.Both,
            ExpressionStatementSyntax => HlslCompilerSet.Fxc,
            _ => HlslCompilerSet.None,
        };

        // for の初期化と更新の式は、値を使用しない。
        if (child.Parent is ForStatementSyntax loop && !ReferenceEquals(loop.Condition, child))
        {
            rejecting = HlslCompilerSet.Fxc;
        }

        if (rejecting != HlslCompilerSet.None)
        {
            scope.Report(identifier, identifier.Identifier, rejecting, $"'{name}' は関数です。呼び出す場合は、() を付けてください。");
        }
    }

    /// <summary><c>sizeof(S)</c> か <c>sizeof(S[2])</c> の型の名前か。</summary>
    private static bool IsSizeOperand(IdentifierExpressionSyntax identifier)
    {
        ShaderSyntaxNode? parent = identifier.Parent as ShaderSyntaxNode;

        while (parent is ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            parent = parent.Parent as ShaderSyntaxNode;
        }

        return parent is InvocationExpressionSyntax { TargetName: "sizeof" };
    }

    private static void CheckTypeOrBuffer(IdentifierExpressionSyntax identifier, string name, Scope scope)
    {
        // S::Value の S と、比較として解析される buffer.Load<S>(0) の S。
        if (identifier.Parent is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } or BinaryExpressionSyntax { OperatorToken.Text: "<" or ">" }
            || IsSizeOperand(identifier))
        {
            return;
        }

        if (scope.Binder.TryGetEnum(name, out _))
        {
            if (identifier.Parent is not MemberAccessExpressionSyntax)
            {
                scope.Report(identifier, identifier.Identifier, HlslCompilerSet.Dxc, $"'{name}' は型の名前なので、値として使用できません。");
            }
        }
        else if (scope.Program.Structs.Any(s => s.Name == name) || scope.Program.Tree.Root.TypeAliases.ContainsKey(name) || scope.IsNumeric(name) || ResourceElementTypeAnalyzer.IsResource(name))
        {
            // DXC は、名前だけの文を、変数のない宣言として受け付ける。
            scope.Report(identifier, identifier.Identifier, identifier.Parent is ExpressionStatementSyntax ? HlslCompilerSet.Fxc : HlslCompilerSet.Both,
                $"'{name}' は型の名前なので、値として使用できません。{name} の変数を使用してください。");
        }
        else if (scope.Program.Tree.Root.DescendantNodesAndSelf().OfType<ConstantBufferDeclarationSyntax>().Any(b => b.NameToken?.Text == name))
        {
            scope.Report(identifier, identifier.Identifier, HlslCompilerSet.Both,
                $"'{name}' は定数バッファの名前なので、値として使用できません。" + (identifier.Parent is MemberAccessExpressionSyntax ? "メンバーは、定数バッファの名前を付けずに参照してください。" : string.Empty));
        }
    }
}
