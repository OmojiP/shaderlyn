using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の標準ライブラリの機能のうち、渡した値かコンパイル先によって使用できないものを検査する (SG0349・SG0411・SG0413 と、MapElement に渡すラムダ式)。</summary>
internal sealed class SlangLibraryRestrictionAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.UnsupportedDeclaration, SlangRuleDescriptors.FailedStaticAssert, SlangRuleDescriptors.LambdaForm, SlangRuleDescriptors.ConstraintNotSatisfied];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        SlangEnvironment? environment = compilation.Environment as SlangEnvironment;
        string? target = environment?.Target;
        bool isCuda = target is "cuda" or "ptx";
        bool isNvapi = target is "hlsl" or "dxil" && environment!.Capabilities.Any(c => c is "ser_nvapi" or "ser_hlsl_nvapi" or "hlsl_nvapi");
        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CheckMappedElements(program);

            // 層の大きさは 2 つ以上必要 (E30075)。
            CheckSharedMemorySizes(program);

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangExecutedCode? executed = null;
            bool usesFunctional = Imports(program, "functional");
            bool usesNeural = Imports(program, "neural");
            FunctionDeclarationSyntax[] functions = [.. SlangExecutedCode.FunctionsOf(program.Tree.Root)];

            foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                (string? name, ExpressionSyntax? receiver) = call.Target is MemberAccessExpressionSyntax access ? (access.Name, access.Target) : (SlangExecutedCode.CalleeName(call), null);

                if (name is null)
                {
                    continue;
                }

                // OptiX の行列とベクトルの積は、転置した行列と、詰めた形の入力を受け取れない。
                if (isCuda && name is "coopVecMatMul" or "coopVecMatMulPacked" or "coopVecMatMulAdd" or "coopVecMatMulAddPacked"
                        or "matMulAccum" or "matMulAccumPacked" or "matMulAddAccum" or "matMulAddAccumPacked" && !functions.Any(f => f.Name == name))
                {
                    if (call.ArgumentExpressions.Any(a => a is LiteralExpressionSyntax { Token.Text: "true" } or IdentifierExpressionSyntax { Name: "true" }))
                    {
                        Report(SlangRuleDescriptors.UnsupportedDeclaration, call, $"コンパイル先 {target} では、{name} で行列を転置できません。");
                    }
                    else if (call.ArgumentExpressions.Any(a => a.LastToken is { } last && last.Text.EndsWith("Packed", StringComparison.Ordinal) && a.FirstToken?.Text == "CoopVecComponentType"))
                    {
                        Report(SlangRuleDescriptors.UnsupportedDeclaration, call, $"コンパイル先 {target} では、{name} に詰めた形 (…Packed) の入力を渡せません。");
                    }
                }
                else if (isNvapi && name == "Invoke" && receiver?.LastToken?.Text == "HitObject" && call.ArgumentExpressions.Count() == 2)
                {
                    Report(SlangRuleDescriptors.FailedStaticAssert, call, "NVAPI では、引数が 2 つの HitObject::Invoke を使用できません。HitObject::Invoke(accelerationStructure, hitObject, payload) を使用してください。");
                }
                else if (usesFunctional && name == "map" && receiver is IdentifierExpressionSyntax array && IsUnsized(binder, array))
                {
                    Report(SlangRuleDescriptors.FailedStaticAssert, call, $"配列 '{array.Name}' は大きさを書かずに宣言しているため、map を使用できません。配列の大きさを書いてください。");
                }
                else if (usesFunctional && functions.Where(f => f.Name == name).ToArray() is [{ Body: { } body } callee] && FindGenerated(callee, body) is { } generated
                         && call.ArgumentExpressions.Zip(callee.ParameterList).Any(p => p.Second.Type is { NameToken.Text: "Array", TemplateArguments: [.., var size] } && size.Text == generated.Length
                                                                                      && p.First is IdentifierExpressionSyntax passed && IsUnsized(binder, passed))
                         && (executed ??= new(compilation, program)).IsExecuted(call))
                {
                    Report(SlangRuleDescriptors.FailedStaticAssert, generated.Call, $"'{name}' に大きさを書いていない配列を渡しているため、generate を使用できません。配列の大きさを書いてください。");
                }
                else if (usesNeural && name is "toOptimalLayout" or "toPortableLayout" && target is not (null or "spirv" or "metal" or "cuda" or "ptx")
                         && receiver?.FirstToken?.Text == "NetworkParameterLayoutConverter")
                {
                    Report(SlangRuleDescriptors.UnsupportedDeclaration, call, $"コンパイル先 {target} では、NetworkParameterLayoutConverter の {name} を使用できません。");
                }
            }

            if (target is "cpp" || isCuda)
            {
                CheckStrings(program, functions, executed ??= new(compilation, program));
            }

            void Report(DiagnosticDescriptor descriptor, ShaderSyntaxNode at, string message)
            {
                if ((executed ??= new(compilation, program)).IsExecuted(at) && at.FirstToken is { } token)
                {
                    ReportAt(descriptor, token, at, message);
                }
            }
        }

        // String の値は、CPU と CUDA のコードに変換できない (E55213)。NativeString と printf の書式は変換できる。
        void CheckStrings(AnalyzedProgram program, FunctionDeclarationSyntax[] functions, SlangExecutedCode executed)
        {
            foreach (FunctionDeclarationSyntax function in functions.Where(f => f.Body is not null && (executed.IsExecuted(f.Body) || f.Attributes.Any(a => a.Name == "CudaKernel"))))
            {
                foreach (ParameterSyntax parameter in function.ParameterList.Where(p => p.Type.NameToken.Text == "String" && p.NameToken is not null))
                {
                    ReportAt(SlangRuleDescriptors.UnsupportedDeclaration, parameter.NameToken!, parameter, $"コンパイル先 {target} では、String の仮引数 '{parameter.Name}' を使用できません。NativeString を使用してください。");
                }

                foreach (VariableDeclarationSyntax local in function.Body!.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().Where(d => d.Type.NameToken.Text == "String"))
                {
                    ReportAt(SlangRuleDescriptors.UnsupportedDeclaration, local.Type.NameToken, local, $"コンパイル先 {target} では、String の変数を使用できません。NativeString を使用してください。");
                }

                // ジェネリックの仮引数に渡した文字列のリテラルは、String になる。
                foreach (InvocationExpressionSyntax call in function.Body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => executed.IsExecuted(c)))
                {
                    if (call.ArgumentExpressions.FirstOrDefault(a => a is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken }) is { } text
                        && SlangExecutedCode.CalleeName(call) is { } name && functions.Where(f => f.Name == name).ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: false } generic]
                        && generic.ParameterList.Any(p => p.DescendantTokens().Any(t => SlangGenericNames.Of(generic.GenericParameterTokens).Contains(t.Text)))
                        && !generic.ParameterList.Any(p => p.Type.NameToken.Text == "NativeString"))
                    {
                        ReportAt(SlangRuleDescriptors.UnsupportedDeclaration, text.FirstToken!, text, $"コンパイル先 {target} では、ジェネリックの関数 '{name}' に文字列を渡せません (String として扱われます)。");
                    }
                }
            }
        }

        // m.MapElement((uint r, uint c, int x) => x + cb) の、関数の仮引数か局所変数のリソース (E51701)。
        void CheckMappedElements(AnalyzedProgram program)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

            for (int i = 1; i + 2 < tokens.Length; i++)
            {
                if (tokens[i].Text != "MapElement" || tokens[i - 1].Kind != ShaderSyntaxKind.DotToken || tokens[i + 1].Kind != ShaderSyntaxKind.OpenParenToken)
                {
                    continue;
                }

                int depth = 0, end = i + 1;

                do
                {
                    depth += tokens[end].Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };
                    end++;
                }
                while (depth > 0 && end < tokens.Length);

                int arrow = Enumerable.Range(i + 2, Math.Max(0, end - i - 3)).FirstOrDefault(j => tokens[j].Kind == ShaderSyntaxKind.EqualsToken && tokens[j + 1].Kind == ShaderSyntaxKind.GreaterThanToken);

                if (arrow == 0 || SlangExecutedCode.FunctionsOf(program.Tree.Root).FirstOrDefault(f => f.Body is not null && f.DescendantTokens().Contains(tokens[i])) is not { } function)
                {
                    continue;
                }

                HashSet<string> resources = [.. function.ParameterList.Where(p => IsResource(p.Type)).Select(p => p.Name),
                    .. function.Body!.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().Where(d => IsResource(d.Type)).SelectMany(d => d.Variables).Select(v => v.Name)];

                if (tokens.Take(end).Skip(arrow).FirstOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken && resources.Contains(t.Text)) is { } captured && !resources.Overlaps(tokens.Take(arrow).Skip(i + 2).Select(t => t.Text)))
                {
                    ReportAt(SlangRuleDescriptors.LambdaForm, captured, function, $"MapElement に渡すラムダ式から、関数の中のリソース '{captured.Text}' を使用できません。リソースは関数の外で宣言してください。");
                }
            }

            static bool IsResource(TypeSyntax type) => SlangTypeContents.IsShaderResource(type.NameToken.Text) || type.NameToken.Text is "ConstantBuffer" or "ParameterBlock" or "SamplerState" or "SamplerComparisonState";
        }

        void CheckSharedMemorySizes(AnalyzedProgram program)
        {
            if (!Imports(program, "neural"))
            {
                return;
            }

            foreach ((ShaderSyntaxToken name, int count) in GenericUses(program.Tree.PreprocessResult.Tokens, "SharedMemorySize"))
            {
                if (count is > 0 and < 7 && compilation.IsReportable(name) && name.GetLocation() is { } location && reported.Add(name))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ConstraintNotSatisfied, location, "SharedMemorySize には、層の入力と出力の大きさを 2 つ以上書いてください。"));
                }
            }
        }

        void ReportAt(DiagnosticDescriptor descriptor, ShaderSyntaxToken token, ShaderSyntaxNode node, string message)
        {
            if (compilation.IsReportable(node) && token.GetLocation() is { } location && reported.Add(token))
            {
                context.ReportDiagnostic(Diagnostic.Create(descriptor, location, message));
            }
        }
    }

    /// <summary>型引数を書いた名前と、その型引数の数。</summary>
    private static IEnumerable<(ShaderSyntaxToken Name, int Count)> GenericUses(ImmutableArray<ShaderSyntaxToken> tokens, string name)
    {
        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text != name || tokens[i + 1].Kind != ShaderSyntaxKind.LessThanToken)
            {
                continue;
            }

            int depth = 0, count = 1, j = i + 1;

            do
            {
                depth += tokens[j].Kind switch { ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseParenToken => -1, ShaderSyntaxKind.GreaterThanGreaterThanToken => -2, _ => 0 };
                count += depth == 1 && tokens[j].Kind == ShaderSyntaxKind.CommaToken ? 1 : 0;
                // 可変長の並びを広げる場合は、数を特定できない。
                count = tokens[j].Text is "expand" or "each" ? int.MinValue / 2 : count;
                j++;
            }
            while (depth > 0 && j < tokens.Length);

            yield return (tokens[i], count);
        }
    }

    /// <summary>標準のモジュール (<c>import slang.functional;</c>) を取り込んでいるか。</summary>
    private static bool Imports(AnalyzedProgram program, string module)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
        return Enumerable.Range(0, Math.Max(0, tokens.Length - 3)).Any(i => tokens[i].Text == "import" && tokens[i + 1].Text == "slang" && tokens[i + 3].Text == module);
    }

    /// <summary>大きさを書いていない配列 (<c>int values[]</c>) の変数か。</summary>
    private static bool IsUnsized(ExpressionTypeBinder binder, IdentifierExpressionSyntax name)
        => binder.ResolveName(name).Candidates is [{ Declarator: ParameterSyntax { ArrayRankTokens: [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }] } }];

    /// <summary>配列の大きさに型引数を使用する <c>Array&lt;T, N&gt;.generate(…)</c> の呼び出しと、その型引数の名前。</summary>
    private static (InvocationExpressionSyntax Call, string Length)? FindGenerated(FunctionDeclarationSyntax function, BlockStatementSyntax body)
    {
        string[] generics = function.GenericParameterTokens.IsDefaultOrEmpty ? [] : SlangGenericNames.Of(function.GenericParameterTokens);

        foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (call.Target is MemberAccessExpressionSyntax { Name: "generate", Target: GenericNameExpressionSyntax { Name: "Array", TypeArguments: [.., var length] } } && generics.Contains(length.Text))
            {
                return (call, length.Text);
            }
        }

        return null;
    }
}
