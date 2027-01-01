using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>GLSL の書き方の <c>buffer</c> のブロックと画像の、<c>readonly</c> の値への書き込み (SG0309) と、<c>writeonly</c> の値の読み取り (SG0506) を検査する。</summary>
/// <remarks>slangc が誤りにするブロックのメンバーの読み取りは、変数の初期値か <c>=</c> の右辺に直接書いたものだけである。</remarks>
internal sealed class SlangBufferQualifierAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.WriteOnlyRead, SlangRuleDescriptors.NotWritable];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            bool isGlsl = SlangBufferBlocks.IsGlslFile(program);

            if (!program.Tree.PreprocessResult.Tokens.Any(t => t.Text is "readonly" or "writeonly" || (isGlsl && t.Text == "uniform")))
            {
                continue;
            }

            SlangBufferBlocks blocks = new(program.Tree.PreprocessResult.Tokens);

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                ExpressionSyntax? written = node switch
                {
                    AssignmentExpressionSyntax assignment => assignment.Left,
                    PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } prefix => prefix.Operand,
                    PostfixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } postfix => postfix.Operand,
                    InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name } } call when SlangAtomicTargetAnalyzer.IsGlslAtomic(name) => call.ArgumentExpressions.FirstOrDefault(),
                    _ => null,
                };
                ExpressionSyntax? read = node switch
                {
                    AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment => assignment.Right,
                    VariableDeclaratorSyntax variable => variable.Initializer,
                    _ => null,
                };

                if (node is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "imageLoad" or "imageStore" } access } image
                    && image.ArgumentExpressions.FirstOrDefault() is IdentifierExpressionSyntax used
                    && binder.ResolveName(used) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }] }
                    && declaration.HasModifier(access.Name == "imageLoad" ? "writeonly" : "readonly")
                    && compilation.IsReportable(used) && used.GetLocation() is { } passed)
                {
                    context.ReportDiagnostic(access.Name == "imageLoad"
                        ? Diagnostic.Create(SlangRuleDescriptors.WriteOnlyRead, passed, $"'{used.Name}' は writeonly なので、imageLoad で値を読み取れません。")
                        : Diagnostic.Create(SlangRuleDescriptors.NotWritable, passed, $"'{used.Name}' は readonly なので、imageStore で書き込めません。"));
                }

                if (written is not null && blocks.Find(binder, written, allowElements: true) is { Member.IsReadOnly: true } target
                    && compilation.IsReportable(written) && written.GetLocation() is { } writing)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.NotWritable, writing, target.Member.IsUniform
                        ? $"'{target.Name}' は uniform のブロックのメンバーなので、書き込めません。"
                        : $"バッファのメンバー '{target.Name}' は readonly なので、書き込めません。"));
                }

                if (read is not null && blocks.Find(binder, read, allowElements: false) is { Member.IsWriteOnly: true } source && !IsSwizzle(binder, read)
                    && compilation.IsReportable(read) && read.GetLocation() is { } reading)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WriteOnlyRead, reading, $"バッファのメンバー '{source.Name}' は writeonly なので、値を読み取れません。"));
                }
            }
        }
    }

    /// <summary>ベクトルの成分を選ぶ式か。型を特定できない、ベクトルの成分の名前だけの式も含む。</summary>
    private static bool IsSwizzle(ExpressionTypeBinder binder, ExpressionSyntax value)
    {
        while (value is ParenthesizedExpressionSyntax parenthesized)
        {
            value = parenthesized.Expression;
        }

        return value is MemberAccessExpressionSyntax { Target: MemberAccessExpressionSyntax } member
               && (binder.GetEvaluatorFor(member.Target).Evaluate(member.Target) is not { } type
                   ? member.Name.All(c => "xyzwrgbastpq".Contains(c, StringComparison.Ordinal))
                   : binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape _));
    }
}
