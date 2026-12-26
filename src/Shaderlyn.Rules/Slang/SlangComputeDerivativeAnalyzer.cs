using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>微分を使用するコンピュートシェーダーの、スレッドのグループの大きさと、微分の方式の指定を検査する (SG0386)。</summary>
/// <remarks>slangc は、SPIR-V と GLSL で、方式の指定が存在しない場合に 2x2 の組で微分する (E31210)。方式を 2 つ指定すると、どのコンパイル先でも誤りになる (E31212)。</remarks>
internal sealed class SlangComputeDerivativeAnalyzer : SemanticRuleAnalyzer
{
    private static readonly HashSet<string> Functions = new(StringComparer.Ordinal)
    {
        "ddx", "ddy", "ddx_fine", "ddy_fine", "ddx_coarse", "ddy_coarse", "fwidth", "fwidth_fine", "fwidth_coarse",
    };

    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "Sample", "SampleBias", "SampleCmp", "CalculateLevelOfDetail", "CalculateLevelOfDetailUnclamped" };

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.ComputeDerivative];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        bool checksSize = compilation.Environment is not SlangEnvironment { Target: { } target } || target is "spirv" or "glsl";
        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            SlangExecutedCode executed = new(compilation, program);
            FunctionDeclarationSyntax[] functions = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Body is not null)];
            HashSet<string> declared = [.. functions.Select(f => f.Name)];
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangConstants constants = SlangConstants.Of(program.Tree.Root);
            FunctionDeclarationSyntax[] entries = [.. functions.Where(executed.IsEntry)];

            foreach (FunctionDeclarationSyntax entry in entries)
            {
                if (entry.Attributes.Any(a => a.Name == "DerivativeGroupQuad") && entry.Attributes.Any(a => a.Name == "DerivativeGroupLinear"))
                {
                    Report(entry.NameToken, $"エントリポイント '{entry.Name}' に、[DerivativeGroupQuad] と [DerivativeGroupLinear] の両方を指定しています。どちらか 1 つにしてください。");
                }
            }

            // 関数の中の微分は、呼び出すエントリポイントを特定できる場合だけ検査する。
            if (!checksSize || entries is not [{ } single] || single.Attributes.Any(a => a.Name is "DerivativeGroupQuad" or "DerivativeGroupLinear")
                || (single.Attributes.FirstOrDefault(a => a.Name == "shader") is { } shader && !shader.ArgumentTokens.Any(t => t.Text == "\"compute\""))
                || SizeOf(single, constants) is not { } size || (size.X % 2 == 0 && size.Y % 2 == 0))
            {
                continue;
            }

            foreach (InvocationExpressionSyntax call in functions.SelectMany(f => f.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()))
            {
                if (IsDerivative(call) && !SlangCapabilityConflictAnalyzer.IsInTargetSwitch(call) && IsUsed(call) && executed.IsExecuted(call))
                {
                    Report(call.FirstToken, $"微分を使用するコンピュートシェーダーの [numthreads] の X と Y ({size.X}, {size.Y}) は、2 の倍数でなければなりません。");
                }
            }

            bool IsDerivative(InvocationExpressionSyntax call) => call.Target is MemberAccessExpressionSyntax access
                ? Methods.Contains(access.Name) && binder.GetEvaluatorFor(access.Target).Evaluate(access.Target) is { } type
                  && (type.StartsWith("Texture", StringComparison.Ordinal) || type.StartsWith("Sampler", StringComparison.Ordinal))
                : SlangExecutedCode.CalleeName(call) is { } name && Functions.Contains(name) && !declared.Contains(name);
        }

        void Report(ShaderSyntaxToken? token, string message)
        {
            if (token is not null && compilation.IsReportable(token) && token.GetLocation() is { } location && reported.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ComputeDerivative, location, message));
            }
        }
    }

    /// <summary>結果を使用しない呼び出しと、使用しない変数の初期値は、検査の前に取り除かれる。</summary>
    private static bool IsUsed(InvocationExpressionSyntax call)
    {
        if (call.Parent is ExpressionStatementSyntax)
        {
            return false;
        }

        return call.Ancestors().OfType<VariableDeclaratorSyntax>().FirstOrDefault() is not { } variable
               || (HlslConstantEvaluator.FunctionOf(call)?.Body is { } body && body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == variable.Name));
    }

    private static (long X, long Y)? SizeOf(FunctionDeclarationSyntax entry, SlangConstants constants)
    {
        if (entry.Attributes.FirstOrDefault(a => a.Name == "numthreads") is not { } attribute)
        {
            return null;
        }

        ShaderSyntaxToken[] values = [.. attribute.ArgumentTokens.Where(t => t.Kind != ShaderSyntaxKind.CommaToken)];
        return values.Length == 3 && attribute.ArgumentTokens.Length == 5 && Read(values[0]) is { } x && Read(values[1]) is { } y ? (x, y) : null;

        long? Read(ShaderSyntaxToken token) => token.Kind == ShaderSyntaxKind.IdentifierToken ? constants.Evaluate(new IdentifierExpressionSyntax(token))
            : ShaderLiteral.TryGetInt64(token, out long value) ? value : null;
    }
}
