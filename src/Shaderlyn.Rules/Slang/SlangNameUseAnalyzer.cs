using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang で、変数の呼び出しと、値の代わりに使用した関数・型・定数バッファの名前を報告する (HL0420)。</summary>
/// <remarks>
/// 規則は、slangc 2026.19 の結果に基づく (E30015・E30016・E30019・E39999)。
/// Slang では関数を値として渡せるため、関数の実引数と <c>var</c> の初期化は対象外。変換できない代入と初期化は HL0512 が報告する。
/// </remarks>
internal sealed class SlangNameUseAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidNameUse];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            ShaderSyntaxNode[] nodes = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>()];
            HashSet<string> values = [.. nodes.OfType<VariableDeclaratorSyntax>().Select(v => v.Name), .. nodes.OfType<ParameterSyntax>().Select(p => p.NameToken?.Text ?? string.Empty),
                .. nodes.OfType<EnumMemberSyntax>().Select(m => m.Name)];
            HashSet<string> generics = [.. nodes.OfType<FunctionDeclarationSyntax>().SelectMany(f => Names(f.GenericParameterTokens)),
                .. nodes.OfType<StructDeclarationSyntax>().SelectMany(s => Names(s.GenericParameterTokens))];
            HashSet<string> buffers = [.. nodes.OfType<ConstantBufferDeclarationSyntax>().Select(b => b.NameToken?.Text ?? string.Empty)];
            bool isWhole = compilation.HasCompleteDependencies && !program.Tree.PreprocessResult.Tokens.Any(t => t.Text is "import" or "__include" or "implementing");

            foreach (IdentifierExpressionSyntax identifier in nodes.OfType<IdentifierExpressionSyntax>())
            {
                if (compilation.IsReportable(identifier) && !compilation.UnanalyzedIdentifiers.Contains(identifier.Name) && !generics.Contains(identifier.Name) && !binder.NamesOfSeveralKinds.Contains(identifier.Name)
                    && Describe(identifier) is { } message && identifier.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidNameUse, location, message));
                }
            }

            string? Describe(IdentifierExpressionSyntax identifier)
            {
                string name = identifier.Name;

                if (identifier.Parent is InvocationExpressionSyntax call && ReferenceEquals(call.Target, identifier))
                {
                    return !call.HasTypeArguments && IsUncallable(identifier) ? $"'{name}' は変数なので、呼び出せません。" : null;
                }

                if (values.Contains(name) || !IsValueUse(identifier, isType: false))
                {
                    return null;
                }

                if (program.Tree.Root.TypeAliases.ContainsKey(name) || binder.TryGetEnum(name, out _) || program.Structs.Any(s => s.Name == name) || compilation.TypeSystem.TryDescribeNumeric(name, out _) || ResourceElementTypeAnalyzer.IsResource(name))
                {
                    return IsValueUse(identifier, isType: true) || IsArgument(identifier) ? $"'{name}' は型の名前なので、値として使用できません。" : null;
                }

                if (buffers.Contains(name))
                {
                    return isWhole
                        ? $"'{name}' は定数バッファの名前なので、値として使用できません。" + (identifier.Parent is MemberAccessExpressionSyntax ? "メンバーは、定数バッファの名前を付けずに参照してください。" : string.Empty)
                        : null;
                }

                return (IsOperand(identifier) || IsBuiltinArgument(identifier)) && !IsFunctionChoice(identifier) && compilation.GetFunctionDeclarations(name, program) is { IsDefaultOrEmpty: false } functions && functions.All(f => f.Parent is CompilationUnitSyntax)
                    ? $"'{name}' は関数です。呼び出す場合は、() を付けてください。"
                    : null;
            }

            // 条件演算子で関数を選び、関数型の値として使用する式。
            bool IsFunctionChoice(IdentifierExpressionSyntax identifier)
                => Outermost(identifier).Parent is ConditionalExpressionSyntax { WhenTrue: IdentifierExpressionSyntax first, WhenFalse: IdentifierExpressionSyntax second } choice
                   && !compilation.GetFunctionDeclarations(first.Name, program).IsDefaultOrEmpty && !compilation.GetFunctionDeclarations(second.Name, program).IsDefaultOrEmpty
                   && OutermostOf(choice) is var value
                   && value.Parent switch
                   {
                       // let で宣言した変数を呼び出す場合は、関数の名前を報告する。
                       VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable => !compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out _)
                           && !(declaration.Type.Name is "let" or "var" && nodes.OfType<InvocationExpressionSyntax>().Any(c => c.Target is IdentifierExpressionSyntax called && called.Name == variable.Name)),
                       AssignmentExpressionSyntax assignment => ReferenceEquals(assignment.Right, value) && binder.GetEvaluatorFor(assignment.Left).Evaluate(assignment.Left) is null or "functype",
                       InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var called } } call => !ReferenceEquals(call.Target, value) && !compilation.GetFunctionDeclarations(called, program).IsDefaultOrEmpty,
                       _ => false,
                   };

            // 型の名前を書けない関数の実引数。型を受け取る組み込み関数 (sizeof など) と、ジェネリックの関数は対象外。
            bool IsArgument(IdentifierExpressionSyntax identifier)
                => IsBuiltinArgument(identifier)
                   || (Outermost(identifier) is { Parent: InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var called }, HasTypeArguments: false } call } argument
                       && !ReferenceEquals(call.Target, argument) && !values.Contains(called)
                       && compilation.GetFunctionDeclarations(called, program) is { IsDefaultOrEmpty: false } functions
                       && functions.All(f => f.Parent is CompilationUnitSyntax && f.GenericParameterTokens.IsDefaultOrEmpty));

            // 数値を受け取る組み込み関数と、数値の型の作成の実引数。
            bool IsBuiltinArgument(IdentifierExpressionSyntax identifier)
                => Outermost(identifier) is { Parent: InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var called }, HasTypeArguments: false } call } argument
                   && !ReferenceEquals(call.Target, argument) && !values.Contains(called)
                   && (compilation.TypeSystem.TryDescribeNumeric(called, out _)
                       || (called is "max" or "min" or "abs" or "dot" or "length" or "normalize" or "saturate" or "clamp" or "lerp" or "pow" or "sqrt" or "sin" or "cos" or "exp" or "log"
                               or "floor" or "frac" or "round" or "step" or "smoothstep" or "mul" or "cross" or "any" or "all" or "asuint" or "asint" or "asfloat"
                           && compilation.GetFunctionDeclarations(called, program).IsDefaultOrEmpty));

            // 数値・リソース・列挙型の変数。構造体の変数は operator() を持ちうる。
            bool IsUncallable(IdentifierExpressionSyntax identifier)
                => binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global, Candidates: [{ Type.TypeName: var type }] } resolution
                   && (compilation.TypeSystem.TryDescribeNumeric(type, out _) || ResourceElementTypeAnalyzer.IsResource(type) || binder.TryGetEnum(type, out _))
                   && (resolution.Kind == DeclaredNameKind.Local
                       || (compilation.GetFunctionDeclarations(identifier.Name, program).IsDefaultOrEmpty && !compilation.TypeSystem.IsKnownFunction(identifier.Name, program.Tree)));
        }

        static IEnumerable<string> Names(ImmutableArray<ShaderSyntaxToken> tokens) => tokens.IsDefaultOrEmpty ? [] : tokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text);
    }

    /// <summary>値が必要な位置か。</summary>
    /// <remarks>型の名前は、組み込み関数の型引数や <c>sizeof</c> の実引数にも書けるため、呼び出しの実引数は対象外にする。</remarks>
    private static bool IsValueUse(IdentifierExpressionSyntax identifier, bool isType)
    {
        ShaderSyntaxNode child = Outermost(identifier);

        return child.Parent switch
        {
            // (int)*p は、掛け算として解析される型変換。
            BinaryExpressionSyntax binary when isType && !ReferenceEquals(child, identifier) && ReferenceEquals(binary.Left, child) => false,

            // a < b の a と b は、型引数を書いた名前として解析すべきものを含みうる。
            BinaryExpressionSyntax binary => binary.OperatorToken.Text is "+" or "-" or "*" or "/" or "%" or "==" or "!=" or "&&" or "||" or "&" or "|" or "^",
            PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or ConditionalExpressionSyntax or AssignmentExpressionSyntax or ReturnStatementSyntax => true,
            IfStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or ForStatementSyntax => true,
            VariableDeclaratorSyntax variable => ReferenceEquals(variable.Initializer, child),
            ElementAccessExpressionSyntax element => !isType || !ReferenceEquals(element.Target, child),
            MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } => !isType,
            InvocationExpressionSyntax => !isType,
            ExpressionStatementSyntax => !isType,
            _ => false,
        };
    }

    /// <summary>関数の名前を値として使用できない位置か。</summary>
    private static bool IsOperand(IdentifierExpressionSyntax identifier)
        => Outermost(identifier) is var child
           && child.Parent is BinaryExpressionSyntax { OperatorToken.Text: not ("==" or "!=") } or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or ConditionalExpressionSyntax
               or IfStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or ElementAccessExpressionSyntax or MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken }
               or AssignmentExpressionSyntax or ForStatementSyntax
           && !(child.Parent is ForStatementSyntax loop && !ReferenceEquals(loop.Condition, child))
           && !(child.Parent is AssignmentExpressionSyntax assignment && !ReferenceEquals(assignment.Left, child));

    /// <summary>名前を囲む括弧の、いちばん外側の式。</summary>
    private static ShaderSyntaxNode Outermost(IdentifierExpressionSyntax identifier) => OutermostOf(identifier);

    private static ShaderSyntaxNode OutermostOf(ShaderSyntaxNode expression)
    {
        ShaderSyntaxNode child = expression;

        while (child.Parent is ParenthesizedExpressionSyntax parenthesized)
        {
            child = parenthesized;
        }

        return child;
    }
}
