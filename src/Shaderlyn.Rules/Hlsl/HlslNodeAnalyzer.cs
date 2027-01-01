using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>ノードを 1 つずつ検査し、誤りにするコンパイラを付けて報告するルールの基底クラス。</summary>
internal abstract class HlslNodeAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>報告するルール。</summary>
    protected abstract DiagnosticDescriptor Descriptor { get; }

    /// <inheritdoc/>
    public sealed override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Descriptor];

    /// <summary>DXIL の検証でだけ誤りになる検査か。</summary>
    protected virtual bool IsDxilOnly => false;

    /// <summary>ノードを検査する。</summary>
    protected abstract void Check(ShaderSyntaxNode node, Scope scope);

    /// <inheritdoc/>
    protected sealed override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (IsDxilOnly && compilation.EmitsSpirv())
        {
            return;
        }

        ReportedLocations reported = new(compilation);
        Dictionary<AnalyzedProgram, Scope> scopes = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (program.Tree.Language is not HlslLanguageOptions language || !compilation.IsReportable(node))
            {
                continue;
            }

            if (!scopes.TryGetValue(program, out Scope? scope))
            {
                HlslCompilerSet compilers = HlslCompilerSets.Of(language);
                scopes.Add(program, scope = new Scope(Descriptor, compilation, program, IsDxilOnly && compilation.EmitsSpirv(program) ? compilers & ~HlslCompilerSet.Dxc : compilers, reported));
            }

            if (scope.Compilers != HlslCompilerSet.None)
            {
                Check(node, scope);
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>検査する木と、報告先。</summary>
    internal sealed class Scope(DiagnosticDescriptor descriptor, ShaderCompilation compilation, AnalyzedProgram program, HlslCompilerSet compilers, ReportedLocations reported)
    {
        private HlslAggregateTypes? _types;
        private HlslConstantEvaluator? _constants;
        private HlslConsumedVariables? _consumed;

        public ShaderCompilation Compilation => compilation;

        public AnalyzedProgram Program => program;

        /// <summary>木をコンパイルするコンパイラ。</summary>
        public HlslCompilerSet Compilers => compilers;

        public ExpressionTypeBinder Binder { get; } = compilation.GetExpressionTypeBinder(program);

        public HlslAggregateTypes Types => _types ??= new HlslAggregateTypes(compilation, program);

        public HlslConstantEvaluator Constants => _constants ??= new HlslConstantEvaluator(compilation, program, Types);

        public HlslConsumedVariables Consumed => _consumed ??= new HlslConsumedVariables(compilation, program);

        /// <summary>型の名前が、数値のスカラー・ベクトル・行列を表すか。</summary>
        public bool IsNumeric(string type) => compilation.TypeSystem.TryDescribeNumeric(type, out _);

        /// <summary>エントリポイントから到達する関数か。エントリポイントを特定できないライブラリとテンプレートでは、呼び出しが存在する関数。</summary>
        public bool IsUsed(FunctionDeclarationSyntax function)
            => compilation.GetReachableFunctions(program) is { } reachable && function.Parent is not TemplateDeclarationSyntax
                ? reachable.Contains(function)
                : HlslConstantEvaluator.CallsTo(program, function.Name).Any();

        /// <summary>木をコンパイルするコンパイラのどれかが誤りにする場合に、報告する。</summary>
        /// <param name="node">誤りのあるノード。</param>
        /// <param name="at">報告する位置。</param>
        /// <param name="rejecting">誤りにするコンパイラ。</param>
        /// <param name="message">誤りの説明。</param>
        /// <param name="when">誤りになる構成。省略した場合は、ノードが存在するすべての構成。</param>
        public void Report(ShaderSyntaxNode node, ShaderSyntaxToken at, HlslCompilerSet rejecting, string message, SymbolCondition? when = null)
        {
            if ((rejecting & compilers) != HlslCompilerSet.None && at.GetLocation() is { } location)
            {
                string text = message + rejecting.Suffix(compilers);
                reported.AddConditional(program, node, when ?? SymbolCondition.Always, descriptor, location, text, condition => [ConditionalReports.Describe(condition) + text]);
            }
        }
    }
}
