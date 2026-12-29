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

/// <summary>Slang の標準ライブラリの関数に、どの多重定義も受け付けない型の引数を渡している呼び出しを検査する (SG0509)。</summary>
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
            bool usesGlsl = SlangTypeSystem.UsesGlsl(program.Tree);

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

                if ((isInterlocked ? [] : SlangFunctionSignatures.Find(name, usesGlsl)) is var overloads && overloads.IsDefaultOrEmpty && !isInterlocked && name is not ("InterlockedExchange" or "InterlockedCompareExchange")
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

                if (name is "InterlockedExchange" or "InterlockedCompareExchange" && DescribeOriginal(arguments, name == "InterlockedExchange" ? 2 : 3) is { } mismatch && target.GetLocation() is { } exchangeLocation && reported.Add(exchangeLocation))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LibraryArgumentMismatch, exchangeLocation, $"組み込み関数 '{name}' の{mismatch}。"));
                    continue;
                }

                if (isInterlocked)
                {
                    if ((DescribeInterlocked(arguments) ?? DescribeOriginal(arguments, 2)) is { } problem && target.GetLocation() is { } interlockedLocation && reported.Add(interlockedLocation))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LibraryArgumentMismatch, interlockedLocation, $"組み込み関数 '{name}' の{problem}。"));
                    }

                    continue;
                }

                // atan(y, x) のように、GLSL の書き方を有効にした場合だけ使用できる多重定義。ほかの引数の数の誤りは CF0402 が報告する。
                if (!usesGlsl && !overloads.IsDefaultOrEmpty && !SlangArguments.ExpandsPack(arguments)
                    && !overloads.Any(o => SlangFunctionSignatures.AcceptsCount(o, arguments.Length))
                    && SlangFunctionSignatures.Find(name).Any(o => SlangFunctionSignatures.AcceptsCount(o, arguments.Length))
                    && target.GetLocation() is { } glslLocation && reported.Add(glslLocation))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LibraryArgumentMismatch, glslLocation,
                        $"組み込み関数 '{name}' に引数を {arguments.Length} 個渡せるのは、GLSL の書き方を有効にした場合 (import glsl;) だけです。{(name == "atan" ? "atan2 を使用してください。" : string.Empty)}"));
                    continue;
                }

                if (overloads.IsDefaultOrEmpty || !overloads.Any(o => SlangFunctionSignatures.AcceptsCount(o, arguments.Length)) || SlangArguments.ExpandsPack(arguments))
                {
                    continue;
                }

                SlangFunctionSignatures.Argument?[] described = [.. arguments.Select(shapes.Describe)];

                // diffPair は、整数のスカラーを浮動小数点数に変換するが、整数のベクトルと bool だけの引数は受け付けない。
                bool isIntegerPair = name == "diffPair" && described.All(a => a?.Shape is { } shape
                    && (shape.BaseName == "bool" || (shape.Kind != ShaderNumericKind.Scalar && shape.BaseName is "int" or "uint")));

                if ((!isIntegerPair && overloads.Any(o => SlangFunctionSignatures.MayAccept(o, described, compilation.TypeSystem)))
                    || target.GetLocation() is not { } location
                    || !reported.Add(location))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LibraryArgumentMismatch, location,
                    $"組み込み関数 '{name}' に、型の組み合わせが ({SlangArguments.List(described)}) の引数は渡せません。引数の型と、ベクトルや行列の成分の数を確認してください。"));
            }

            // 元の値を受け取る引数は、対象と同じ型の書き換えられる変数。uint の対象では int の変数も渡せる。
            string? DescribeOriginal(ExpressionSyntax[] arguments, int index)
            {
                if (arguments.Length <= index)
                {
                    return null;
                }

                ExpressionSyntax original = arguments[index];

                while (original is ParenthesizedExpressionSyntax parenthesized)
                {
                    original = parenthesized.Expression;
                }

                if (original is LiteralExpressionSyntax or BinaryExpressionSyntax or CastExpressionSyntax
                    || (original is IdentifierExpressionSyntax identifier
                        && binder.ResolveName(identifier) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: { } parent } }] } resolution
                        && parent is VariableDeclarationSyntax declaration
                        && (declaration.HasModifier("const") || declaration.Type.Name == "let" || (resolution.Kind == DeclaredNameKind.Global && !declaration.HasModifier("static") && !declaration.HasModifier("groupshared")))))
                {
                    return $"第 {index + 1} 引数は元の値を受け取るので、書き換えられる変数を渡してください";
                }

                return shapes.Describe(arguments[0]) is { Shape: { Kind: ShaderNumericKind.Scalar } to } && shapes.Describe(original) is { Shape: { Kind: ShaderNumericKind.Scalar } from }
                       && to.BaseName != from.BaseName && !(to.BaseName == "uint" && from.BaseName == "int")
                       && Atomics.Contains(to.BaseName) && Atomics.Contains(from.BaseName)
                    ? $"第 {index + 1} 引数には、対象と同じ {to.BaseName} の変数を渡してください ({from.BaseName} の変数は渡せません)"
                    : null;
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

    private static readonly HashSet<string> Atomics = new(StringComparer.Ordinal) { "int", "uint", "float", "int64_t", "uint64_t", "bool" };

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
