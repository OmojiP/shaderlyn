using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>コンパイル先が CUDA の Slang の、協調行列 (<c>CoopMat</c>) の要素の型・大きさと、<c>coopMatMulAdd</c> に渡す型の組み合わせを検査する (SG0411)。</summary>
/// <remarks>slangc 2026.19 は、CUDA の 16×16 の行列だけを出力する (E50000・E50001・E50002)。</remarks>
internal sealed class SlangCudaMatrixAnalyzer : SemanticRuleAnalyzer
{
    private const string MatrixType = "CoopMat";

    /// <summary>積の入力 (<c>MatrixA</c>・<c>MatrixB</c>) に使用できる要素の型と、加える行列と結果に使用できる型。</summary>
    private static readonly Dictionary<string, string[]> Accumulators = new(StringComparer.Ordinal)
    {
        ["half"] = ["half", "float"],
        ["int8_t"] = ["int"],
        ["uint8_t"] = ["int"],
        ["BFloat16"] = ["float"],
        ["FloatE4M3"] = ["half", "float"],
        ["FloatE5M2"] = ["half", "float"],
    };

    /// <summary><c>CoopMat&lt;T, scope, R, C, use&gt;</c> の、要素の型・大きさ・用途。</summary>
    private sealed record Matrix(string Element, string Rows, string Columns, string Use);

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.UnsupportedDeclaration];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang || compilation.Environment is not SlangEnvironment { Target: "cuda" or "ptx" })
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (!program.Tree.PreprocessResult.Tokens.Any(t => t.Text == MatrixType))
            {
                continue;
            }

            SlangExecutedCode executed = new(compilation, program);
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(executed.IsExecuted))
            {
                if (call.Target is GenericNameExpressionSyntax { Name: MatrixType } created && Read(created.TypeArguments) is { } matrix)
                {
                    if (Problem(matrix) is { } problem)
                    {
                        Report(call, problem);
                    }
                }
                else if (call.Target is GenericNameExpressionSyntax { Name: "coopMatMulAdd", TypeArguments: [{ Text: var result }, ..] } && call.ArgumentExpressions.Select(MatrixOf).ToArray() is [{ } a, { } b, { } c]
                         && Problem(a) is null && Problem(b) is null && Problem(c) is null && Accumulators.TryGetValue(a.Element, out string[]? accumulators) && Canonical(result) is var output
                         && !(a.Element == b.Element && accumulators.Contains(c.Element) && accumulators.Contains(output) && (a.Element == "half" || c.Element == output)))
                {
                    Report(call, $"コンパイル先 CUDA の coopMatMulAdd は、{a.Element}・{b.Element}・{c.Element} の行列から {output} の行列を計算できません。"
                                 + (a.Element != b.Element ? "積の 2 つの行列には、同じ要素の型を使用してください。" : $"{a.Element} の積に加える行列と結果には、{string.Join(" か ", accumulators)} を使用してください。"));
                }
            }

            Matrix? MatrixOf(ExpressionSyntax value) => value switch
            {
                InvocationExpressionSyntax { Target: GenericNameExpressionSyntax { Name: MatrixType } created } => Read(created.TypeArguments),
                IdentifierExpressionSyntax identifier when binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } variable }]
                    => declaration.Type.NameToken.Text == MatrixType ? Read(declaration.Type.TemplateArguments)
                        : declaration.Type.NameToken.Text is "let" or "var" && variable.Initializer is InvocationExpressionSyntax initializer ? MatrixOf(initializer) : null,
                _ => null,
            };

            void Report(ExpressionSyntax at, string message)
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.UnsupportedDeclaration, location, message));
                }
            }
        }
    }

    private static string? Problem(Matrix matrix)
    {
        bool isAccumulator = matrix.Use == "MatrixAccumulator";
        string[] elements = isAccumulator ? ["half", "float", "int"] : [.. Accumulators.Keys];

        return !elements.Contains(matrix.Element) ? $"コンパイル先 CUDA では、{matrix.Use} の協調行列の要素に {matrix.Element} を使用できません。{string.Join("・", elements)} のどれかを使用してください。"
            : matrix is not { Rows: "16", Columns: "16" } ? $"コンパイル先 CUDA では、16×16 の協調行列だけを使用できます ({matrix.Rows}×{matrix.Columns} は使用できません)。"
            : null;
    }

    /// <summary>型引数。数と名前で書いていない場合は <see langword="null"/>。</summary>
    private static Matrix? Read(ImmutableArray<ShaderSyntaxToken> arguments)
    {
        ShaderSyntaxToken[][] parts = [.. Split(arguments)];
        return parts is [[var element], _, [{ Kind: ShaderSyntaxKind.NumericLiteralToken } rows], [{ Kind: ShaderSyntaxKind.NumericLiteralToken } columns], [.., { Text: "MatrixA" or "MatrixB" or "MatrixAccumulator" } use]]
               && Canonical(element.Text) is "half" or "float" or "double" or "int" or "uint" or "int8_t" or "uint8_t" or "int16_t" or "uint16_t" or "int64_t" or "uint64_t" or "BFloat16" or "FloatE4M3" or "FloatE5M2"
            ? new Matrix(Canonical(element.Text), rows.Text, columns.Text, use.Text) : null;
    }

    private static IEnumerable<ShaderSyntaxToken[]> Split(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<ShaderSyntaxToken> part = [];

        foreach (ShaderSyntaxToken token in tokens)
        {
            if (token.Kind == ShaderSyntaxKind.CommaToken)
            {
                yield return [.. part];
                part.Clear();
            }
            else
            {
                part.Add(token);
            }
        }

        yield return [.. part];
    }

    private static string Canonical(string name) => name switch { "float16_t" => "half", "float32_t" => "float", "float64_t" => "double", "int32_t" => "int", "uint32_t" => "uint", "bfloat16_t" => "BFloat16", _ => name };
}
