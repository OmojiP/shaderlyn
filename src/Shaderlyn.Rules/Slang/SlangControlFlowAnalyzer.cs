using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の switch と break / continue の書き方 (SG0321)、条件の中の代入 (SG0343)、配列の定数でない大きさ (HL0406) を検査する。</summary>
/// <remarks>
/// 重複する <c>case</c> は両方を整数定数にできる場合に検査し、列挙子も値で比較する。
/// 条件の代入は制御文の条件で括弧で囲んでいない場合に報告し、三項演算子の条件は対象外。
/// </remarks>
internal sealed class SlangControlFlowAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.SwitchStatement, SlangRuleDescriptors.AssignmentInCondition, HlslRuleDescriptors.InvalidArraySize];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            SlangConstants constants = SlangConstants.Of(program.Tree.Root);
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            void Report(DiagnosticDescriptor descriptor, ShaderSyntaxToken at, string message)
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, message));
                }
            }

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                ExpressionSyntax? condition = node switch
                {
                    IfStatementSyntax statement => statement.Condition,
                    WhileStatementSyntax statement => statement.Condition,
                    DoWhileStatementSyntax statement => statement.Condition,
                    ForStatementSyntax statement => statement.Condition,
                    _ => null,
                };

                if (condition is AssignmentExpressionSyntax assignment)
                {
                    Report(SlangRuleDescriptors.AssignmentInCondition, assignment.OperatorToken,
                        "条件に代入は書けません。比較する場合は '==' を、代入した値を使用する場合は括弧で包んでください ((a = b))。");
                }

                switch (node)
                {
                    case VariableDeclaratorSyntax { AllArrayRanks.IsDefaultOrEmpty: false } array:
                        CheckArraySize(array, array.AllArrayRanks);
                        break;

                    case ParameterSyntax { AllArrayRanks.IsDefaultOrEmpty: false } array:
                        CheckArraySize(array, array.AllArrayRanks);
                        break;

                    case JumpStatementSyntax { Keyword.Text: "break" } jump when !Inside(jump, loopOrSwitch: true):
                        Report(SlangRuleDescriptors.SwitchStatement, jump.Keyword, "break はループか switch の中にだけ書けます。");
                        break;

                    case JumpStatementSyntax { Keyword.Text: "continue" } jump when !Inside(jump, loopOrSwitch: false):
                        Report(SlangRuleDescriptors.SwitchStatement, jump.Keyword, "continue はループの中にだけ書けます。");
                        break;

                    case SwitchStatementSyntax statement:
                        CheckSwitch(statement, constants, binder, compilation, program, Report);
                        break;
                }
            }

            void CheckArraySize(ShaderSyntaxNode declaration, ImmutableArray<ShaderSyntaxToken> ranks)
            {
                // ; を書き忘れた x[i] は、後ろの文と合わせて配列の宣言として解析される。
                if (!compilation.HasCompleteDependenciesAt(declaration))
                {
                    return;
                }

                foreach (ImmutableArray<ShaderSyntaxToken> dimension in ArraySizeAnalyzer.Split(ranks).Where(d => d.Length > 2))
                {
                    if (dimension[1..^1].TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenParenToken && t.Kind != ShaderSyntaxKind.LessThanToken).FirstOrDefault(t => t.Kind == ShaderSyntaxKind.CommaToken) is { } comma)
                    {
                        Report(HlslRuleDescriptors.InvalidArraySize, comma, "配列の大きさに , は使用できません。多次元の配列は [2][3] のように宣言してください。");
                        continue;
                    }

                    if (HlslTokenExpression.Create(dimension[1..^1], declaration, name => binder.TypeSystem.TryDescribeNumeric(name, out _)) is { } size
                        && SlangNonConstants.FindInvalidInteger(compilation, program, binder, size) is var (at, reason))
                    {
                        Report(HlslRuleDescriptors.InvalidArraySize, at, $"配列の大きさは、コンパイル時の定数でなければなりません ({reason})。");
                    }
                }
            }
        }
    }

    private static void CheckSwitch(SwitchStatementSyntax statement, SlangConstants constants, ExpressionTypeBinder binder, ShaderCompilation compilation, AnalyzedProgram program,
        Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        string? enumeration = EnumOf(statement.Expression);
        string? integer = null;

        if (binder.GetTypesByConfiguration(statement.Expression) is [{ Type: { } type }]
            && binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
        {
            if (shape.Kind != ShaderNumericKind.Scalar || shape.BaseName is "float" or "double" or "half" or "min16float" or "min10float")
            {
                report(SlangRuleDescriptors.SwitchStatement, statement.SwitchKeyword,
                    $"switch の値は整数か列挙型でなければなりません (今は {(shape.Kind == ShaderNumericKind.Scalar ? shape.BaseName : type)})。");
            }
            else
            {
                integer = shape.BaseName;
            }
        }
        else if (enumeration is null && NonNumericOf(statement.Expression) is { } other)
        {
            report(SlangRuleDescriptors.SwitchStatement, statement.SwitchKeyword, $"switch の値は整数か列挙型でなければなりません (今は {other})。");
        }

        bool defaultSeen = false;
        HashSet<long> values = [];

        foreach (SwitchLabelStatementSyntax label in statement.Statements.OfType<SwitchLabelStatementSyntax>())
        {
            if (label.Value is null)
            {
                if (defaultSeen)
                {
                    report(SlangRuleDescriptors.SwitchStatement, label.Keyword, "1 つの switch に default は 1 つしか書けません。");
                }

                defaultSeen = true;
            }
            else if (Mismatch(label.Value) is { } mismatch)
            {
                report(SlangRuleDescriptors.SwitchStatement, label.Keyword, mismatch);
            }
            else if (constants.Evaluate(label.Value) is { } raw && (integer is null ? raw : SlangConstants.TruncateTo(raw, integer)) is var value && !values.Add(value))
            {
                report(SlangRuleDescriptors.SwitchStatement, label.Keyword, $"case の値 {value} が、同じ switch の前の case と重なっています。");
            }
            else if (SlangNonConstants.FindInvalidInteger(compilation, program, binder, label.Value) is var (at, reason))
            {
                report(SlangRuleDescriptors.SwitchStatement, at, $"case の値は、コンパイル時の定数でなければなりません ({reason})。");
            }
        }

        // 列挙型の値は、基の型と同じ整数にだけ変換される。整数は、列挙型に変換されない。
        string? Mismatch(ExpressionSyntax value)
        {
            if (value is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken })
            {
                return "case の値に文字列は使用できません。";
            }

            string? label = EnumOf(value);

            if (enumeration is not null)
            {
                return label == enumeration ? null
                    : label is not null ? $"case の値の型 {label} が、switch の値の型 {enumeration} と一致しません。"
                    : constants.Evaluate(value) is not null || value is LiteralExpressionSyntax ? $"case の値が列挙型ではありません。{enumeration} の列挙子を書くか、{enumeration} に型変換してください。"
                    : null;
            }

            return label is not null && integer is not null and not "bool" && UnderlyingType(label) is { } underlying && underlying != integer
                ? $"{label} は {integer} に暗黙に変換できません (基の型は {underlying})。({integer}) を付けて型変換してください。"
                : null;
        }

        string? UnderlyingType(string name)
            => program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>().Where(e => e.Name == name).ToArray() is [var declaration]
                ? declaration.BaseTypeTokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken || char.IsAsciiLetter(t.Text[0])).ToArray() switch
                {
                    [] => "int",
                    [var tag] when binder.TypeSystem.TryDescribeNumeric(tag.Text, out ShaderNumericShape shape) => shape.BaseName,
                    [var tag] when SlangConstants.IsIntegerType(tag.Text) => tag.Text,
                    _ => null,
                }
                : null;

        // 式の列挙型の名前。型の別名は、元の列挙型の名前にする。
        string? EnumOf(ExpressionSyntax value)
        {
            string? type = value switch
            {
                ParenthesizedExpressionSyntax parenthesized => EnumOf(parenthesized.Expression),
                CastExpressionSyntax cast => cast.Type.Name,
                InvocationExpressionSyntax { Target: IdentifierExpressionSyntax called } => called.Name,
                MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax owner } => owner.Name,
                IdentifierExpressionSyntax name when binder.ResolveName(name).Candidates is [{ Type.TypeName: var declared }] => declared,
                IdentifierExpressionSyntax name when binder.ResolveName(name).Candidates.IsDefaultOrEmpty
                    && program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>()
                        .Where(e => !e.MembersNeedQualification && e.Members.Any(m => m.Name == name.Name)).ToArray() is [{ Name.Length: > 0 } unscoped] => unscoped.Name,
                _ => null,
            };

            return type is not null && binder.TryGetEnum(type, out _) ? type : null;
        }

        // 構造体かリソースの型の名前。
        string? NonNumericOf(ExpressionSyntax value)
            => binder.GetTypesByConfiguration(value) is [{ Type: { } known }] && binder.IsStructType(known)
               && program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == known).ToArray() is [{ Keyword.Text: "struct" }] ? known
                : value is IdentifierExpressionSyntax name && binder.ResolveName(name).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false } } resource]
                  && ResourceElementTypeAnalyzer.IsResource(resource.Type.TypeName) ? resource.Type.TypeName
                : null;
    }

    /// <summary>関数の中で、ループ (と、<paramref name="loopOrSwitch"/> なら switch) の中にあるか。分からない書き方の中にあれば、中にあるものとする。</summary>
    private static bool Inside(ShaderSyntaxNode node, bool loopOrSwitch)
    {
        for (ShaderSyntaxNode? current = node.Parent as ShaderSyntaxNode; current is not null; current = current.Parent as ShaderSyntaxNode)
        {
            switch (current)
            {
                case ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax:
                    return true;

                case SwitchStatementSyntax when loopOrSwitch:
                    return true;

                case IncompleteStatementSyntax or IncompleteExpressionSyntax or IncompleteDeclarationSyntax:
                    return true;

                case FunctionDeclarationSyntax:
                    return false;
            }
        }

        return true;
    }
}
