using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Analysis;

namespace Shaderlyn.Cookbook;

// 使ってはいけない演算子を報告する。
// 演算子は 4 つのノードに分かれて現れる。二項演算・代入・前置・後置のどれかを忘れると、「% を禁じたのに %= が素通りする」という穴になる。
// 複合代入は同じ演算として扱う。% を渡せば %= も報告する。末尾の等号を自分で落としてはいけない。<= まで巻き込む。
// 複合代入かどうかはShaderSyntaxFacts.IsCompoundAssignment が答える。
public sealed class BannedOperatorAnalyzer(params string[] banned) : ShaderRuleAnalyzer
{
    private readonly ImmutableHashSet<string> _banned = [.. banned];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.BannedOperator];

    protected override void InitializeShader(ShaderAnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<BinaryExpressionSyntax>(c => Check(c, c.Node.OperatorToken));
        context.RegisterNodeAction<AssignmentExpressionSyntax>(c => Check(c, c.Node.OperatorToken));
        context.RegisterNodeAction<PrefixUnaryExpressionSyntax>(c => Check(c, c.Node.OperatorToken));
        context.RegisterNodeAction<PostfixUnaryExpressionSyntax>(c => Check(c, c.Node.OperatorToken));
    }

    // 演算子のトークンを照合して報告する。
    // TNode は対象ノードの型。
    // operatorToken は演算子のトークン。
    private void Check<TNode>(ShaderNodeAnalysisContext<TNode> context, ShaderSyntaxToken operatorToken)
        where TNode : ShaderSyntaxNode
    {
        string text = operatorToken.Text;

        // 複合代入なら、それが行う演算の綴りでも照合する。
        string root = ShaderSyntaxFacts.IsCompoundAssignment(operatorToken.Kind) ? text[..^1] : text;

        if (!_banned.Contains(text) && !_banned.Contains(root))
        {
            return;
        }

        if (!context.Compilation.IsReportable(operatorToken))
        {
            return;
        }

        context.ReportDiagnostic(CookbookRules.BannedOperator, operatorToken.Span, text);
    }
}
