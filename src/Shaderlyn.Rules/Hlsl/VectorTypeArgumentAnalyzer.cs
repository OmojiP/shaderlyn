using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>vector&lt;T, N&gt;</c> と <c>matrix&lt;T, R, C&gt;</c> の、使用できない要素の型と要素の数を報告する (HL0374)。</summary>
/// <remarks>規則は DXC 1.10 と FXC 10.1 の実測に基づく。要素の数がリテラルでない場合は報告しない。</remarks>
internal sealed class VectorTypeArgumentAnalyzer : SemanticRuleAnalyzer
{
    private const int MaxLongVector = 1024;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidVectorArgument];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (program.Tree.Language is not HlslLanguageOptions language || !compilation.IsReportable(node))
            {
                continue;
            }

            ImmutableArray<ShaderSyntaxToken> tokens = node switch
            {
                TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true, OpenAngle: { } open } type => [type.NameToken, open, .. type.TemplateArguments, .. type.CloseAngle is { } close ? [close] : ImmutableArray<ShaderSyntaxToken>.Empty],
                TypedefDeclarationSyntax typedef => typedef.Tokens,
                _ => [],
            };

            for (int i = 0; i + 2 < tokens.Length; i++)
            {
                if (tokens[i].Text is "vector" or "matrix" && tokens[i + 1].Text == "<" && !compilation.GetExpressionTypeBinder(program).IsStructType(tokens[i].Text))
                {
                    Check(compilation, program, language, node, tokens, i, reported);
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private static void Check(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        HlslLanguageOptions language,
        ShaderSyntaxNode node,
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        ReportedLocations reported)
    {
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        string name = tokens[start].Text;
        List<ImmutableArray<ShaderSyntaxToken>> arguments = ReadArguments(tokens, start + 2);

        if (arguments is not [[{ } element], ..])
        {
            return;
        }

        bool isNumeric = compilation.TypeSystem.TryDescribeNumeric(element.Text, out ShaderNumericShape shape);

        if (isNumeric ? shape.Kind != ShaderNumericKind.Scalar : element.Text == "string" || ResourceElementTypeAnalyzer.IsResource(element.Text) || (binder.IsStructType(element.Text) && !binder.IsTemplateStruct(element.Text)))
        {
            Report(element, SymbolCondition.Always, HlslCompilerSet.Both, $"{name} の要素に {element.Text} は使用できません。要素にはスカラーの型を使用してください。");
            return;
        }

        // シェーダーモデル 6.9 以降の DXC は、長いベクトルを受け付ける。シェーダーモデルが不明な場合は、受け付けるものとして扱う。
        int dxcMaximum = name == "vector" && program.Unit.Target is null or { Major: > 6 } or { Major: 6, Minor: >= 9 } ? MaxLongVector : 4;

        foreach (ImmutableArray<ShaderSyntaxToken> argument in arguments.Skip(1))
        {
            if (FindVariable(argument) is { } variable)
            {
                Report(variable.Token, SymbolCondition.Always, variable.Rejecting, $"{name} の{(name == "vector" ? "要素の数" : "行と列の数")}に、コンパイル時に決まらない値 '{variable.Token.Text}' は指定できません。リテラルか static const の整数を使用してください。");
                continue;
            }

            if (argument is [{ Text: "-" } sign, { Kind: ShaderSyntaxKind.NumericLiteralToken } negated])
            {
                foreach (ConstantChoice choice in binder.GetLiteralValues(negated, node).Where(c => c.Value > 0))
                {
                    ReportCount(sign, choice.Condition, HlslCompilerSet.Both, -choice.Value);
                }
            }
            else if (argument is [{ Kind: ShaderSyntaxKind.IdentifierToken } constant])
            {
                if (ValueOf(constant) is { } value and (< 1 or > 4))
                {
                    ReportCount(constant, SymbolCondition.Always, (value < 1 || value > dxcMaximum ? HlslCompilerSet.Dxc : HlslCompilerSet.None) | HlslCompilerSet.Fxc, value);
                }
            }
            else if (argument is [{ } count])
            {
                foreach (ConstantChoice choice in binder.GetLiteralValues(count, node))
                {
                    HlslCompilerSet rejecting = (choice.Value < 1 || choice.Value > dxcMaximum ? HlslCompilerSet.Dxc : HlslCompilerSet.None)
                        | (choice.Value is < 1 or > 4 ? HlslCompilerSet.Fxc : HlslCompilerSet.None);
                    ReportCount(count, choice.Condition, rejecting, choice.Value);
                }
            }
        }

        // 型引数の中の、定数式に使用できない変数を探す。
        (ShaderSyntaxToken Token, HlslCompilerSet Rejecting)? FindVariable(ImmutableArray<ShaderSyntaxToken> argument)
        {
            if (!argument.Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken)
                || argument.Any(t => t.Kind == ShaderSyntaxKind.ColonColonToken)
                || node.Ancestors().OfType<TemplateDeclarationSyntax>().Any()
                || HlslTokenExpression.Create(argument, node, t => compilation.TypeSystem.TryDescribeNumeric(t, out _)) is not { } expression)
            {
                return null;
            }

            foreach (IdentifierExpressionSyntax identifier in expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
            {
                if (binder.ResolveName(identifier) is not { Kind: var kind and (DeclaredNameKind.Local or DeclaredNameKind.Global), Candidates: [{ Declarator: { } declarator, Condition.IsAlways: true }] })
                {
                    continue;
                }

                if (!IsConstant(declarator, kind, 0))
                {
                    return (identifier.Identifier, HlslCompilerSet.Both);
                }

                // DXC は、const のベクトルの成分も定数式として扱わない。
                if (identifier.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
                {
                    return (identifier.Identifier, HlslCompilerSet.Dxc);
                }
            }

            return null;
        }

        // 値を特定できない書き方の初期化子は、定数として扱う。
        bool IsConstant(ShaderSyntaxNode declarator, DeclaredNameKind kind, int depth)
            => declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } declared
               && declaration.HasModifier("const")
               && (kind == DeclaredNameKind.Local || declaration.HasModifier("static"))
               && (depth > 8 || declared.Initializer is not { } initializer
                   || initializer is not IdentifierExpressionSyntax copied
                   || binder.ResolveName(copied) is not { Kind: var source and (DeclaredNameKind.Local or DeclaredNameKind.Global), Candidates: [{ Declarator: { } next, Condition.IsAlways: true }] }
                   || IsConstant(next, source, depth + 1));

        // テンプレートの仮引数の値は、呼び出しごとに異なる。
        long? ValueOf(ShaderSyntaxToken constant)
            => node.Ancestors().OfType<TemplateDeclarationSyntax>().Any(t => t.ParameterNames.Contains(constant.Text))
               || HlslTokenExpression.Create([constant], node, t => compilation.TypeSystem.TryDescribeNumeric(t, out _)) is not { } expression
               || new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program)).Evaluate(expression) is not { IsInteger: true, Form: HlslConstantForm.Integer } known
                ? null
                : (long)known.Value;

        void ReportCount(ShaderSyntaxToken token, SymbolCondition when, HlslCompilerSet rejecting, long value)
        {
            HlslCompilerSet compilers = HlslCompilerSets.Of(language);
            int maximum = (rejecting & compilers).HasFlag(HlslCompilerSet.Fxc) ? 4 : dxcMaximum;
            Report(token, when, rejecting, $"{name} の{(name == "vector" ? "要素の数" : "行と列の数")}に {value} は指定できません。1 以上 {maximum} 以下の値を指定してください。");
        }

        void Report(ShaderSyntaxToken token, SymbolCondition when, HlslCompilerSet rejecting, string message)
        {
            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            // コマンドラインで定義したマクロの値は、ソースに位置がない。
            if (!compilation.IsReportable(token))
            {
                token = tokens[start];
            }

            if ((rejecting & compilers) == HlslCompilerSet.None || !compilation.IsReportable(token))
            {
                return;
            }

            string text = message + rejecting.Suffix(compilers);
            reported.AddConditional(program, node, when, HlslRuleDescriptors.InvalidVectorArgument, token.GetLocation(), text, condition => [ConditionalReports.Describe(condition) + text]);
        }
    }

    /// <summary>山括弧の中の引数を、カンマで分けて返す。</summary>
    private static List<ImmutableArray<ShaderSyntaxToken>> ReadArguments(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        List<ImmutableArray<ShaderSyntaxToken>> arguments = [];
        ImmutableArray<ShaderSyntaxToken>.Builder current = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        int depth = 0;

        for (int i = start; i < tokens.Length; i++)
        {
            string text = tokens[i].Text;

            if (depth == 0 && text is "," or ">" or ">>")
            {
                arguments.Add(current.ToImmutable());
                current.Clear();

                if (text != ",")
                {
                    break;
                }

                continue;
            }

            depth += text is "<" or "(" ? 1 : text is ">" or ")" ? -1 : 0;
            current.Add(tokens[i]);
        }

        return arguments;
    }
}
