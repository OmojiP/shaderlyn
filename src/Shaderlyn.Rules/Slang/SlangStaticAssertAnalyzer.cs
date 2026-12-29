using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>成り立たない <c>static_assert</c> (標準ライブラリのものを含む) と、関数の外に書いた <c>static_assert</c> を検査する (SG0388)。</summary>
/// <remarks>slangc は、生成するコードに含まれる <c>static_assert</c> だけを、定数を伝播したあとに検査する。</remarks>
internal sealed partial class SlangStaticAssertAnalyzer : SemanticRuleAnalyzer
{
    private const string Name = "static_assert";

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.FailedStaticAssert];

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
            CompilationUnitSyntax root = program.Tree.Root;

            if (program.Tree.PreprocessResult.Tokens.Any(t => t.Text is "ResourceDescriptorHeap" or "SamplerDescriptorHeap"))
            {
                CheckHeapConversions(compilation, program, compilation.GetExpressionTypeBinder(program), new SlangExecutedCode(compilation, program), Report);
            }

            if (!program.Tree.PreprocessResult.Tokens.Any(t => t.Text == Name) || root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Any(f => f.Name == Name))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            HlslConstantEvaluator constants = new(compilation, program, new HlslAggregateTypes(compilation, program));
            SlangExecutedCode executed = new(compilation, program);
            SlangGenericValues generics = new(compilation, program, executed);

            foreach (IncompleteDeclarationSyntax declaration in root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>())
            {
                if (declaration.Tokens is not [{ Text: Name } keyword, { Kind: ShaderSyntaxKind.OpenParenToken }, ..] tokens)
                {
                    continue;
                }

                if (HlslConstantEvaluator.FunctionOf(declaration) is null)
                {
                    Report(keyword, "static_assert は、関数の中に書いてください。");
                    continue;
                }

                if (StaticAssertAnalyzer.Split(tokens) is not { Message: not null } parts)
                {
                    continue;
                }

                // static_assert(T is float) の T に、別の型を指定した呼び出し。
                if (parts.Condition is [{ Kind: ShaderSyntaxKind.IdentifierToken } parameter, { Text: "is" }, { Kind: ShaderSyntaxKind.IdentifierToken } type])
                {
                    if (OtherArgument(declaration, parameter.Text, type.Text) is { } other)
                    {
                        Report(keyword, $"static_assert の条件が成り立ちません。{parameter.Text} が {other} の呼び出しがあります。");
                    }

                    continue;
                }

                if (!IsExecuted(declaration)
                    || HlslTokenExpression.Create(parts.Condition, declaration, type => compilation.TypeSystem.TryDescribeNumeric(type, out _)) is not { } condition)
                {
                    continue;
                }

                if (Fails(condition, ImmutableDictionary<string, double>.Empty))
                {
                    Report(keyword, "static_assert の条件が成り立ちません。");
                }
                else if (generics.IsGeneric(declaration))
                {
                    if (generics.Of(declaration).FirstOrDefault(v => Fails(condition, v)) is { } values)
                    {
                        Report(keyword, $"static_assert の条件が成り立ちません。{string.Join("・", values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key} が {v.Value}"))} の呼び出しがあります。");
                    }
                }
                else if (DependsOnInput(condition))
                {
                    Report(keyword, "static_assert の条件は、定数式にしてください。エントリポイントの入力と、const でない変数の値は使用できません。");
                }
            }

            bool IsExecuted(IncompleteDeclarationSyntax declaration)
            {
                if (SlangCapabilityConflictAnalyzer.IsInTargetSwitch(declaration))
                {
                    return false;
                }

                // 初期化子のない変数と、引数のない作成 (M()) は、引数のない __init で作成される。
                return executed.IsExecuted(declaration)
                    || (HlslConstantEvaluator.FunctionOf(declaration) is { Name: "__init", Parent: StructDeclarationSyntax structure, Body: { } body } initializer
                        && !initializer.ParameterList.Any() && IsDirectlyIn(declaration, body)
                        && root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Count(s => s.Name == structure.Name) == 1
                        && root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().Any(v => v.Type.NameToken.Text == structure.Name && v.Type is { IsPointer: false, ArrayRanks.IsEmpty: true, QualifierTokens.IsEmpty: true, NestedTypeTokens.IsEmpty: true }
                            && v.Variables.Any(d => IsCreatedWithoutArguments(d, structure.Name)) && executed.IsExecuted(v)));
            }

            static ShaderNumericShape Normalize(ShaderNumericShape shape) => shape with { BaseName = SlangConformanceModel.Canonical(shape.BaseName) };

            static bool IsCreatedWithoutArguments(VariableDeclaratorSyntax variable, string type)
                => variable is { Initializer: null, IsArray: false }
                   || (variable.Initializer is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax target } created && target.Name == type && !created.ArgumentExpressions.Any());

            // 前に return などの文がない、関数の本体の直下の宣言。
            static bool IsDirectlyIn(IncompleteDeclarationSyntax declaration, BlockStatementSyntax body)
                => (ReferenceEquals(declaration.Parent, body) || ReferenceEquals(declaration.Parent?.Parent, body))
                   && !body.Statements.TakeWhile(s => !ReferenceEquals(s, declaration.Parent)).SelectMany(s => s.DescendantNodesAndSelf()).Any(n => n is ReturnStatementSyntax or JumpStatementSyntax);

            // ジェネリックの関数を呼び出す、型と異なる型引数。
            string? OtherArgument(IncompleteDeclarationSyntax declaration, string parameter, string type)
            {
                if (HlslConstantEvaluator.FunctionOf(declaration) is not { Parent: CompilationUnitSyntax, Body: { } body } function || !IsDirectlyIn(declaration, body)
                    || compilation.GetFunctionDeclarations(function.Name, program) is not [_]
                    || Array.IndexOf(SlangGenericNames.Of(program, function), parameter) is var index && index < 0
                    || !compilation.TypeSystem.TryDescribeNumeric(type, out var expected))
                {
                    return null;
                }

                return root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                    .Where(c => c.Target is GenericNameExpressionSyntax generic && generic.Name == function.Name && executed.IsExecuted(c))
                    .Select(c => ((GenericNameExpressionSyntax)c.Target).TypeArguments)
                    .Where(a => a.All(t => t.Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.CommaToken || t.Text.All(char.IsAsciiDigit)) && (index * 2) < a.Length)
                    .Select(a => a[index * 2].Text)
                    .FirstOrDefault(a => compilation.TypeSystem.TryDescribeNumeric(a, out var actual) && Normalize(actual) != Normalize(expected));
            }

            // 負の値は、符号なし整数では大きな値になるため、符号なし整数を含む条件では判定しない。
            bool Fails(ExpressionSyntax condition, ImmutableDictionary<string, double> values)
                => generics.Evaluate(condition, values) is { Value: 0 }
                   && condition.DescendantNodesAndSelf().OfType<ExpressionSyntax>().ToArray() is var parts
                   && !(parts.Any(p => generics.Evaluate(p, values) is { Value: < 0 })
                        && parts.Any(p => p is LiteralExpressionSyntax literal ? literal.Token.Text.Contains('u', StringComparison.OrdinalIgnoreCase)
                            : binder.GetEvaluatorFor(p).Evaluate(p)?.StartsWith("uint", StringComparison.Ordinal) == true));

            bool DependsOnInput(ExpressionSyntax condition)
                => condition is BinaryExpressionSyntax { OperatorToken.Kind: not (ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken) } comparison
                   && constants.Evaluate(condition) is null
                   && (IsInput(comparison.Left) || IsInput(comparison.Right));

            bool IsInput(ExpressionSyntax value) => IsMutableGlobal(value is MemberAccessExpressionSyntax member ? member.Target : value) || IsParameter(value);

            // 関数の外の、const でない変数。
            bool IsMutableGlobal(ExpressionSyntax value)
                => value is IdentifierExpressionSyntax identifier && binder.ResolveName(identifier).Kind != DeclaredNameKind.Local && !compilation.UnanalyzedIdentifiers.Contains(identifier.Name)
                   && root.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Name == identifier.Name).ToArray() is [{ Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax } global } variable]
                   && !global.ModifierTokens.Any(t => t.Text is "const" or "extern")
                   && (variable.Initializer is null || global.HasModifier("static"));

            bool IsParameter(ExpressionSyntax value)
                => (value is MemberAccessExpressionSyntax member ? member.Target : value) is IdentifierExpressionSyntax identifier
                   && binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: ParameterSyntax { Parent: FunctionDeclarationSyntax function } }] }
                   && executed.IsEntry(function);
        }

        void Report(ShaderSyntaxToken? token, string message)
        {
            if (token is not null && compilation.IsReportable(token) && token.GetLocation() is { } location && reported.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.FailedStaticAssert, location, message));
            }
        }
    }
}
