using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の標準ライブラリの関数に、どの多重定義も受け付けない型の引数を渡している呼び出しを検査する (SG0391)。</summary>
/// <remarks>引数の数の誤りは CF0402 が報告する。</remarks>
internal sealed class SlangLibraryCallAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>名前を C++ のコードで組み立てるため、関数の表に含まれない Interlocked の関数。</summary>
    private static readonly FrozenSet<string> Interlocked = FrozenSet.Create(
        StringComparer.Ordinal, "InterlockedAdd", "InterlockedAnd", "InterlockedOr", "InterlockedXor", "InterlockedMin", "InterlockedMax");

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.LibraryArgumentMismatch];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            // 標準モジュール (import slang.numerics.differentiable;) は、dot などに利用者の型を受け付ける多重定義を追加する。
            if (ImportsStandardModule(program.Tree.PreprocessResult.Tokens))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            SlangArguments shapes = new(compilation, program);

            foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (call.Target is not IdentifierExpressionSyntax { Name: { } name } target)
                {
                    continue;
                }

                if (name == "printf" && call.ArgumentExpressions.FirstOrDefault() is { } format && shapes.Describe(format) is { Shape: not null } numeric
                    && compilation.IsReportable(call) && compilation.GetFunctionDeclarations(name).IsEmpty && !compilation.MayLackOverloadsOf(name, call)
                    && target.GetLocation() is { } printLocation && reported.Add(printLocation))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LibraryArgumentMismatch, printLocation, $"printf の最初の引数には、{numeric.Type} の値ではなく文字列のリテラルを渡してください。"));
                    continue;
                }

                bool isInterlocked = Interlocked.Contains(name);

                if ((isInterlocked ? [] : SlangFunctionSignatures.Find(name)) is var overloads && overloads.IsDefaultOrEmpty && !isInterlocked
                    || !compilation.IsReportable(call)
                    || compilation.MayLackOverloadsOf(name, call)
                    || !compilation.GetFunctionDeclarations(name).IsEmpty
                    || compilation.IsFunctionLikeMacro(name)
                    || compilation.TypeSystem.IsBuiltInTypeName(name)
                    || binder.CallsNonGlobalFunction(call, name)
                    || binder.TryGetTemplateFunctions(name, out _))
                {
                    continue;
                }

                ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

                if (isInterlocked)
                {
                    if (DescribeInterlocked(arguments) is { } problem && target.GetLocation() is { } interlockedLocation && reported.Add(interlockedLocation))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LibraryArgumentMismatch, interlockedLocation, $"組み込み関数 '{name}' の{problem}。"));
                    }

                    continue;
                }

                if (!overloads.Any(o => SlangFunctionSignatures.AcceptsCount(o, arguments.Length)) || SlangArguments.ExpandsPack(arguments))
                {
                    continue;
                }

                SlangFunctionSignatures.Argument?[] described = [.. arguments.Select(shapes.Describe)];

                if (overloads.Any(o => SlangFunctionSignatures.MayAccept(o, described, compilation.TypeSystem))
                    || target.GetLocation() is not { } location
                    || !reported.Add(location))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LibraryArgumentMismatch, location,
                    $"組み込み関数 '{name}' に、型の組み合わせが ({SlangArguments.List(described)}) の引数は渡せません。引数の型と、ベクトルや行列の成分の数を確認してください。"));
            }

            string? DescribeInterlocked(ExpressionSyntax[] arguments)
            {
                if (arguments.Length is not (2 or 3))
                {
                    return $"引数は 2 個か 3 個ですが、{arguments.Length} 個渡しています";
                }

                for (int i = 0; i < arguments.Length; i++)
                {
                    if (shapes.Describe(arguments[i]) is { } argument && argument.Shape is not { Kind: ShaderNumericKind.Scalar } && argument.Shape is not { Rows: 1, Columns: 1 })
                    {
                        return $"第 {i + 1} 引数に {argument.Type} の値は渡せません。スカラーの値を渡してください";
                    }
                }

                return null;
            }
        }
    }

    /// <summary>標準のモジュール (<c>import slang.functional;</c> など) を import しているか。その <c>extension</c> が追加するメンバーは解析しない。</summary>
    internal static bool ImportsStandardModule(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Text == "import" && tokens[i + 1].Text == "slang" && tokens[i + 2].Kind == ShaderSyntaxKind.DotToken)
            {
                return true;
            }
        }

        return false;
    }
}
