using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の関数型 (<c>functype</c>) の変数の、できない呼び出しと使用を検査する (SG0504)。</summary>
/// <remarks>関数型の値を呼び出せるのは仮引数だけであり、値はコンパイル時に 1 つの関数に決まる必要がある。</remarks>
internal sealed class SlangFunctionValueAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.FunctionValueUse];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        string? target = (compilation.Environment as SlangEnvironment)?.Target;

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

            if (!tokens.Any(t => t.Text == "functype"))
            {
                continue;
            }

            HashSet<string> aliases = [.. tokens.Where((t, i) => i >= 2 && i + 1 < tokens.Length && tokens[i - 2].Text == "typealias" && tokens[i].Kind == ShaderSyntaxKind.EqualsToken && tokens[i + 1].Text == "functype")
                .Select(t => tokens[tokens.IndexOf(t) - 1].Text)];
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangExecutedCode executed = new(compilation, program);
            HashSet<string> functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Select(f => f.Name)];

            // すべての構造体で関数型のフィールドだけを指す名前。
            HashSet<string> fields = [.. root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().SelectMany(s => s.Fields).SelectMany(f => f.Variables.Select(v => (v.Name, f.Type)))
                .GroupBy(f => f.Name, StringComparer.Ordinal).Where(g => g.All(f => IsFunctionType(f.Type)) && !functions.Contains(g.Key)).Select(g => g.Key)];
            HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

            void Report(ShaderSyntaxToken at, string message)
            {
                if (reported.Add(at) && compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.FunctionValueUse, location, message));
                }
            }

            foreach (InvocationExpressionSyntax call in root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                ExpressionSyntax callee = call.Target;

                while (callee is ParenthesizedExpressionSyntax parenthesized)
                {
                    callee = parenthesized.Expression;
                }

                if (callee is IdentifierExpressionSyntax called && FunctionVariable(called) is { } variable)
                {
                    Report(called.Identifier, $"関数型の変数 '{variable.Name}' は呼び出せません。関数を直接呼び出すか、関数型の仮引数に渡してください。");
                }

                if (callee is MemberAccessExpressionSyntax member && fields.Contains(member.Name))
                {
                    Report(member.NameToken, $"関数型のフィールド '{member.Name}' は呼び出せません。関数を直接呼び出すか、関数型の仮引数に渡してください。");
                }

                // 条件演算子で選んだ関数を、そのまま渡す呼び出し。
                foreach (ConditionalExpressionSyntax choice in call.ArgumentExpressions.OfType<ConditionalExpressionSyntax>())
                {
                    if (target is not (null or "hlsl" or "dxil") && choice is { WhenTrue: IdentifierExpressionSyntax first, WhenFalse: IdentifierExpressionSyntax second } && first.Name != second.Name
                        && functions.Contains(first.Name) && functions.Contains(second.Name) && SlangExecutedCode.CalleeName(call) is { } receiver && functions.Contains(receiver) && executed.IsExecuted(call))
                    {
                        Report(first.Identifier, "条件によって変わる関数は渡せません。条件ごとに分けて、関数を直接渡してください。");
                    }
                }

                foreach (IdentifierExpressionSyntax argument in call.ArgumentExpressions.OfType<IdentifierExpressionSyntax>())
                {
                    if (FunctionVariable(argument) is { Parent: VariableDeclarationSyntax declaration } passed && executed.IsExecuted(call))
                    {
                        CheckPassed(argument, passed, declaration);
                    }
                }
            }

            // 関数型の値を格納する、実行時の変数が必要になるコンパイル先。
            if (target is "metal" or "wgsl" or "cpp")
            {
                foreach (AssignmentExpressionSyntax assignment in root.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
                {
                    ExpressionSyntax destination = assignment.Left is ElementAccessExpressionSyntax index ? index.Target : assignment.Left;

                    if (destination is IdentifierExpressionSyntax written && binder.ResolveName(written) is { Kind: DeclaredNameKind.Global }
                        && FunctionVariable(written) is { } variable && executed.IsExecuted(assignment))
                    {
                        Report(variable.NameToken, $"このコンパイル先では、関数型の値を変数 '{variable.Name}' に格納できません。");
                    }
                }
            }

            void CheckPassed(IdentifierExpressionSyntax argument, VariableDeclaratorSyntax variable, VariableDeclarationSyntax declaration)
            {
                if (binder.ResolveName(argument) is { Kind: DeclaredNameKind.Global })
                {
                    if ((declaration.HasModifier("static") && !declaration.HasModifier("const") && target is not ("hlsl" or "dxil"))
                        || (declaration.HasModifier("groupshared") && target is not (null or "hlsl" or "dxil")))
                    {
                        Report(variable.NameToken, $"関数型のグローバル変数 '{variable.Name}' の値は、コンパイル時に決まりません。const を付けるか、関数を直接渡してください。");
                    }
                }
                else if (target is not (null or "hlsl" or "dxil") && variable.Initializer is { } initializer
                         && initializer.DescendantNodesAndSelf().OfType<ConditionalExpressionSyntax>().Any())
                {
                    Report(variable.NameToken, $"関数型の変数 '{variable.Name}' の値は、コンパイル時に決まりません。条件ごとに分けて、関数を直接渡してください。");
                }
            }

            // 関数型の変数の宣言。仮引数・フィールドと、型を特定できない変数の場合は null。
            VariableDeclaratorSyntax? FunctionVariable(IdentifierExpressionSyntax use)
                => binder.ResolveName(use) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable }] }
                   && IsFunctionType(declaration.Type)
                    ? variable
                    : null;

            bool IsFunctionType(TypeSyntax type) => type.NameToken.Text == "functype" || aliases.Contains(type.NameToken.Text);
        }
    }
}
