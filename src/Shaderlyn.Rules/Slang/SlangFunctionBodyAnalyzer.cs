using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>宣言だけで本体が存在しない関数の呼び出しを検査する (SG0508)。</summary>
/// <remarks>slangc は、生成するコードに含まれる呼び出しだけを検査し、関数の宣言の位置に誤りを出力する。</remarks>
internal sealed class SlangFunctionBodyAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.FunctionWithoutBody];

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
            ILookup<string, FunctionDeclarationSyntax> functions = program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().ToLookup(f => f.Name);

            // extension の、本体が存在しないメソッド。構造体のメンバーには追加されない。
            ILookup<string, (IncompleteDeclarationSyntax Extension, FunctionDeclarationSyntax Method)> extended = program.Tree.Root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>()
                .SelectMany(e => e.BodyMembers.OfType<FunctionDeclarationSyntax>().Where(f => f.Parent == e).Select(f => (e, f))).ToLookup(m => m.f.Name);

            if (!functions.Any(g => g.All(IsBodyless)) && !extended.Any(g => g.All(m => IsBodyless(m.Method))))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangExecutedCode executed = new(compilation, program);

            foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if ((FindCallee(binder, functions, call) ?? FindExtensionMethod(binder, functions, extended, call)) is not { } callee
                    || !compilation.IsReportable(callee.NameToken)
                    || callee.NameToken.GetLocation() is not { } location
                    || reported.Contains(location)
                    || !executed.IsExecuted(call)
                    || HasExternalImplementation(program.Tree.PreprocessResult.Tokens, callee))
                {
                    continue;
                }

                reported.Add(location);
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.FunctionWithoutBody, location,
                    $"呼び出している関数 '{callee.Name}' に、本体が存在しません。関数の本体を書いてください。"));
            }
        }
    }

    /// <summary>呼び出す関数の、本体が存在しない宣言を探す。同じ名前の宣言が複数ある場合は、多重定義と区別できないので <see langword="null"/>。</summary>
    private static FunctionDeclarationSyntax? FindCallee(ExpressionTypeBinder binder, ILookup<string, FunctionDeclarationSyntax> functions, InvocationExpressionSyntax call)
    {
        if (SlangExecutedCode.CalleeName(call) is { } name)
        {
            return functions[name].ToArray() is [{ Parent: CompilationUnitSyntax } function] && IsBodyless(function)
                   && !binder.TypeSystem.IsKnownFunction(name, binder.Program.Tree)
                ? function
                : null;
        }

        if (call.Target is not MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access
            || functions[access.Name].Where(f => f.Parent is not StructDeclarationSyntax { Keyword.Text: "interface" }).ToArray() is not [{ Parent: StructDeclarationSyntax { Keyword.Text: "struct" } owner } method]
            || !IsBodyless(method))
        {
            return null;
        }

        string? type = access.Target is IdentifierExpressionSyntax identifier && binder.ResolveName(identifier).Kind == DeclaredNameKind.NotFound
            ? identifier.Name
            : binder.GetEvaluatorFor(access.Target).Evaluate(access.Target);

        return type is not null && type == owner.NameToken?.Text ? method : null;
    }

    /// <summary>呼び出す <c>extension</c> のメソッドの、本体が存在しない宣言を探す。</summary>
    private static FunctionDeclarationSyntax? FindExtensionMethod(ExpressionTypeBinder binder, ILookup<string, FunctionDeclarationSyntax> functions, ILookup<string, (IncompleteDeclarationSyntax Extension, FunctionDeclarationSyntax Method)> extended, InvocationExpressionSyntax call)
    {
        if (call.Target is not MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access
            || extended[access.Name].ToArray() is not [var (extension, method)] || !IsBodyless(method)
            || functions[access.Name].Any(f => f.Parent is not StructDeclarationSyntax { Keyword.Text: "interface" })
            || binder.TypeSystem.IsKnownFunction(access.Name, binder.Program.Tree)
            || ExtendedType(extension.Tokens) is not var (target, parameters))
        {
            return null;
        }

        // extension<T : I> T のメソッドは、制約を満たすどの型の値からも呼び出せる。
        return parameters.Contains(target) || binder.GetEvaluatorFor(access.Target).Evaluate(access.Target) == target ? method : null;
    }

    /// <summary><c>extension&lt;T, U&gt; Name</c> の、拡張する型の名前と、ジェネリックの仮引数の名前。</summary>
    private static (string Target, string[] Parameters)? ExtendedType(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int next = 1;
        string[] parameters = [];

        if (tokens is [_, { Kind: ShaderSyntaxKind.LessThanToken }, ..])
        {
            int depth = 0;

            do
            {
                depth += tokens[next].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, ShaderSyntaxKind.GreaterThanGreaterThanToken => -2, _ => 0 };
                next++;
            }
            while (depth > 0 && next < tokens.Length);

            parameters = SlangGenericNames.Of(tokens[1..next]);
        }

        return next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.IdentifierToken ? (tokens[next].Text, parameters) : null;
    }

    /// <summary>[[vk::spirv_instruction(…)]] などで、外部の実装を指定しているか。[[…]] は構文木の属性に含まれないため、宣言の前のトークンを見る。</summary>
    private static bool HasExternalImplementation(ImmutableArray<ShaderSyntaxToken> tokens, FunctionDeclarationSyntax function)
    {
        for (int i = tokens.IndexOf(function.NameToken) - 1; i >= 0 && tokens[i].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken); i--)
        {
            if (tokens[i].Text.Contains("spirv", StringComparison.Ordinal) || tokens[i].Text.StartsWith("ext_", StringComparison.Ordinal) || tokens[i].Text.Contains("intrinsic", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>本体が存在せず、コンパイラが実装を持つ関数でもないか。</summary>
    private static bool IsBodyless(FunctionDeclarationSyntax function)
        => !function.IsDefinition
           && !function.Attributes.Any(a => a.Name is "DllImport" or "CudaDeviceExport" or "TorchEntryPoint")
           // extern の関数の本体は、リンクする別のモジュールに書ける。
           && !function.ModifierTokens.Any(t => t.Text is "extern" || t.Text.StartsWith("__", StringComparison.Ordinal));
}
