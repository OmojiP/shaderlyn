using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>実引数以外の、コンパイル時の定数でなければならない値。</summary>
internal sealed partial class SlangConstantArgumentAnalyzer
{
    /// <summary>成分の並びへの書き込みの添字 (<c>v.yx[i] = 1</c>。E40012)。</summary>
    /// <remarks>slangc は、<c>static const</c> の変数や <c>0 + 1</c> も誤りにし、リテラルだけを受け付ける。</remarks>
    private static void CheckSwizzleIndices(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, AnalyzedProgram program, ExpressionTypeBinder binder)
    {
        foreach (ElementAccessExpressionSyntax access in program.Tree.Root.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
        {
            if (access.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Name: { Length: >= 2 } swizzle } vector
                && access.Index is not LiteralExpressionSyntax
                && (swizzle[0] == '_' || (swizzle.Length <= 4 && swizzle.All("xyzwrgba".Contains)))
                && binder.GetEvaluatorFor(vector.Target).Evaluate(vector.Target) is { } type
                && compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind is ShaderNumericKind.Vector or ShaderNumericKind.Matrix
                && IsWritten(access)
                && compilation.IsReportable(access.Index) && access.Index.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ArgumentMustBeConstant, location,
                    $"成分の並び '.{swizzle}' に書き込む場合、添字は整数のリテラルでなければなりません。"));
            }
        }

        bool IsWritten(ElementAccessExpressionSyntax access)
        {
            if (access.Parent is AssignmentExpressionSyntax assignment)
            {
                return assignment.Left == access;
            }

            if (access.Parent is not InvocationExpressionSyntax call || compilation.ResolveCall(call, program).Declaration is not { } callee)
            {
                return false;
            }

            int position = call.ArgumentExpressions.TakeWhile(a => a != access).Count();
            return callee.ParameterList.ElementAtOrDefault(position) is { } parameter && parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(t => t.Text is "out" or "inout");
        }
    }

    /// <summary>ジェネリックの値の引数に書いた、定数でない変数 (<c>vector&lt;float, n&gt;</c>。E39999)。</summary>
    private static void CheckGenericArguments(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, AnalyzedProgram program)
    {
        CompilationUnitSyntax root = program.Tree.Root;
        ILookup<string, VariableDeclarationSyntax>? globals = null;
        HashSet<string>? types = null;

        foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
        {
            ImmutableArray<ShaderSyntaxToken> arguments = node switch
            {
                TypeSyntax { TemplateArguments: { IsDefaultOrEmpty: false } template } => template,
                GenericNameExpressionSyntax generic => generic.TypeArguments,
                _ => [],
            };

            // 型引数の中のジェネリックは、区切りを特定できないため対象にしない。
            if (arguments.IsDefaultOrEmpty || arguments.Any(t => t.Text is "<" or ">" or ">>"))
            {
                continue;
            }

            for (int i = 0; i < arguments.Length; i++)
            {
                if (arguments[i].Kind == ShaderSyntaxKind.IdentifierToken
                    && (i == 0 || arguments[i - 1].Kind == ShaderSyntaxKind.CommaToken) && (i + 1 == arguments.Length || arguments[i + 1].Kind == ShaderSyntaxKind.CommaToken)
                    && Describe(node, arguments[i].Text) is { } what)
                {
                    if (compilation.IsReportable(arguments[i]) && arguments[i].GetLocation() is { } location)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ArgumentMustBeConstant, location,
                            $"型引数は、コンパイル時の定数でなければなりません ({what}を使用しています)。static const の変数にしてください。"));
                    }

                    continue;
                }

                if ((i == 0 || arguments[i - 1].Kind == ShaderSyntaxKind.CommaToken) && FindInvalid(node, arguments, i) is var (at, reason)
                    && compilation.IsReportable(at) && at.GetLocation() is { } reasonLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ArgumentMustBeConstant, reasonLocation, $"型引数は、コンパイル時の定数でなければなりません ({reason})。"));
                }
            }
        }

        // 整数の定数にできない式 (関数の呼び出し、浮動小数点数の定数など)。
        (ShaderSyntaxToken At, string Reason)? FindInvalid(ShaderSyntaxNode node, ImmutableArray<ShaderSyntaxToken> arguments, int start)
        {
            int end = start;

            for (int depth = 0; end < arguments.Length && (depth > 0 || arguments[end].Kind != ShaderSyntaxKind.CommaToken); end++)
            {
                depth += arguments[end].Kind == ShaderSyntaxKind.OpenParenToken ? 1 : arguments[end].Kind == ShaderSyntaxKind.CloseParenToken ? -1 : 0;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            return HlslTokenExpression.Create(arguments[start..end], node, name => binder.TypeSystem.TryDescribeNumeric(name, out _)) is { } expression
                   && SlangNonConstants.Find(binder, expression) is null
                ? SlangNonConstants.FindInvalidInteger(compilation, program, binder, expression)
                : null;
        }

        string? Describe(ShaderSyntaxNode node, string name)
        {
            if (HlslConstantEvaluator.FunctionOf(node) is { } function)
            {
                if (function.GenericParameterTokens is { IsDefaultOrEmpty: false } generic && generic.Any(t => t.Text == name))
                {
                    return null;
                }

                VariableDeclarationSyntax[] locals = [.. function.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().Where(d => d.Variables.Any(v => v.Name == name))];

                if (locals.Length > 0)
                {
                    return locals is [var local] && !local.ModifierTokens.Concat(local.Type.ModifierTokens).Any(t => t.Text is "const" or "constexpr" or "static") && !IsType(name) ? $"局所変数 '{name}' " : null;
                }

                if (function.ParameterList.Any(p => p.Name == name))
                {
                    return IsType(name) ? null : $"仮引数 '{name}' ";
                }
            }

            globals ??= root.Declarations.OfType<VariableDeclarationSyntax>().SelectMany(d => d.Variables.Select(v => (v.Name, d))).ToLookup(p => p.Name, p => p.d);
            return node.Ancestors().OfType<StructDeclarationSyntax>().Any() || globals[name].ToArray() is not [var global] || IsType(name)
                   || global.ModifierTokens.Concat(global.Type.ModifierTokens).Any(t => t.Text is "const" or "constexpr" or "extern")
                ? null
                : $"グローバル変数 '{name}' ";
        }

        bool IsType(string name)
        {
            types ??= [.. root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Select(s => s.Name), .. root.DescendantNodesAndSelf().OfType<TypedefDeclarationSyntax>().SelectMany(t => t.DescendantTokens()).Select(t => t.Text)];
            return types.Contains(name);
        }
    }

    /// <summary><c>getStringHash</c> に渡した、文字列のリテラルに決まらない値 (E41023)。</summary>
    private static void CheckStringHashes(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, AnalyzedProgram program, ExpressionTypeBinder binder)
    {
        // C++ では、実行時に計算できる。
        if (compilation.Environment is SlangEnvironment { Target: "cpp" })
        {
            return;
        }

        foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => c.TargetName == "getStringHash"))
        {
            if (call.ArgumentExpressions.ToArray() is not [IdentifierExpressionSyntax argument]
                || binder.ResolveName(argument) is not { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable }] } resolved
                || !compilation.IsReportable(call.Target) || call.Target.GetLocation() is not { } location)
            {
                continue;
            }

            bool isMutableGlobal = resolved.Kind == DeclaredNameKind.Global && declaration.ModifierTokens.Any(t => t.Text == "static") && !declaration.ModifierTokens.Concat(declaration.Type.ModifierTokens).Any(t => t.Text == "const");

            if (isMutableGlobal
                || (resolved.Kind == DeclaredNameKind.Local && variable.Initializer is ConditionalExpressionSyntax { Condition: not LiteralExpressionSyntax } choice
                    && HlslConstantEvaluator.FunctionOf(call) is { } function && FindNonConstant(binder, function, choice.Condition, 0) is not null))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ArgumentMustBeConstant, location,
                    $"getStringHash の実引数 '{argument.Name}' を、文字列のリテラルに特定できません。リテラルか static const の変数を渡してください。"));
            }
        }
    }
}
