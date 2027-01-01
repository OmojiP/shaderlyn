using System.Collections.Immutable;
using System.Numerics;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の組み込みの機能のうち、生成するコードに含まれる場合だけ誤りになる使い方を検査する (SG0501・SG0502・SG0503)。</summary>
internal sealed class SlangBuiltinArgumentAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [SlangRuleDescriptors.InvalidAlignment, SlangRuleDescriptors.MeshOutputRead, SlangRuleDescriptors.InvalidAbortArgument];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HlslOutputUse outputs = new(compilation);
        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            FunctionDeclarationSyntax[] functions = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];
            SlangExecutedCode? executed = null;
            HlslConstantEvaluator? constants = null;

            void Report(DiagnosticDescriptor descriptor, ShaderSyntaxNode at, ShaderSyntaxNode node, string message)
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location
                    && (executed ??= new(compilation, program)).IsExecuted(node) && reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, message));
                }
            }

            void CheckOffset(ExpressionSyntax offset, long alignment, InvocationExpressionSyntax call, string name)
            {
                if ((constants ??= new(compilation, program, new HlslAggregateTypes(compilation, program))).Evaluate(offset) is { IsInteger: true } position && (long)position.Value % alignment != 0)
                {
                    Report(SlangRuleDescriptors.InvalidAlignment, offset, call, $"{name} の位置 {(long)position.Value} は、アラインメントの {alignment} の倍数ではありません。");
                }
            }

            // アラインメントを省略した場合は、型の大きさを使用する。大きさが 2 のべき乗でない型は、成分の大きさだけを要求する。
            long? NaturalAlignment(string type)
            {
                if (!compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
                {
                    return null;
                }

                int? width = shape.BaseName switch
                {
                    "int" or "uint" or "float" or "int32_t" or "uint32_t" or "float32_t" => 4,
                    "double" or "int64_t" or "uint64_t" or "float64_t" => 8,
                    "half" or "float16_t" or "int16_t" or "uint16_t" => 2,
                    _ => null,
                };
                long? size = width * shape.Rows * shape.Columns;
                return size is { } known && BitOperations.IsPow2(known) ? known : null;
            }

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                switch (node)
                {
                    case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "LoadAligned" or "StoreAligned" } method } call
                        when call.ArgumentExpressions.ToArray() is [var offset, ..] written
                             && written.Length == (method.Name == "LoadAligned" ? 1 : 2)
                             && binder.GetEvaluatorFor(method.Target).Evaluate(method.Target)?.EndsWith("ByteAddressBuffer", StringComparison.Ordinal) == true:
                        string? stored = call.TypeArgumentTokens is [var argumentType] ? argumentType.Text
                            : method.Target.Parent is MemberAccessExpressionSyntax && written.Length == 2 && !call.HasTypeArguments ? binder.GetEvaluatorFor(written[1]).Evaluate(written[1]) : null;

                        if (stored is not null && NaturalAlignment(stored) is { } natural)
                        {
                            CheckOffset(offset, natural, call, method.Name);
                        }

                        break;

                    case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "LoadAligned" or "Store" } method } call
                        when call.ArgumentExpressions.ToArray() is var arguments
                             && arguments.Length == (method.Name == "Store" ? 3 : 2)
                             && binder.GetEvaluatorFor(method.Target).Evaluate(method.Target)?.EndsWith("ByteAddressBuffer", StringComparison.Ordinal) == true:
                        if ((constants ??= new(compilation, program, new HlslAggregateTypes(compilation, program))).Evaluate(arguments[^1]) is { IsInteger: true } known
                            && (long)known.Value is > 2 and var alignment && !BitOperations.IsPow2(alignment))
                        {
                            Report(SlangRuleDescriptors.InvalidAlignment, arguments[^1], call, $"{method.Name} のアラインメントに {alignment} は指定できません。2 のべき乗の値を指定してください。");
                        }
                        else if (constants.Evaluate(arguments[^1]) is { IsInteger: true, Value: > 1 } given)
                        {
                            CheckOffset(arguments[0], (long)given.Value, call, method.Name);
                        }

                        break;

                    // 渡された文字列を、そのまま abort の書式にする関数。
                    case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var wrapper } } call
                        when wrapper != "abort" && call.ArgumentExpressions.Any(a => a is ConditionalExpressionSyntax) && functions.Where(f => f.Name == wrapper).ToArray() is [{ Body: { } body } passes]:
                        foreach ((ExpressionSyntax value, ParameterSyntax parameter) in call.ArgumentExpressions.Zip(passes.ParameterList))
                        {
                            if (value is ConditionalExpressionSyntax { WhenTrue: LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.StringLiteralToken } yes }, WhenFalse: LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.StringLiteralToken } no } }
                                && yes.Text != no.Text
                                && body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(c => c.TargetName == "abort" && c.ArgumentExpressions.FirstOrDefault() is IdentifierExpressionSyntax used && used.Name == parameter.Name))
                            {
                                Report(SlangRuleDescriptors.InvalidAbortArgument, value, call, $"'{wrapper}' が abort の書式に使用するため、文字列のリテラルを渡してください。条件によって書式を変える場合は、if で呼び出しを分けてください。");
                            }
                        }

                        break;

                    case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "abort" } } call when !functions.Any(f => f.Name == "abort"):
                        if (call.ArgumentExpressions.FirstOrDefault() is ConditionalExpressionSyntax { WhenTrue: LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.StringLiteralToken } one } } format
                            && format.WhenFalse is LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.StringLiteralToken } two } && one.Text != two.Text)
                        {
                            Report(SlangRuleDescriptors.InvalidAbortArgument, format, call, "abort の書式は、文字列のリテラルでなければなりません。条件によって書式を変える場合は、if で abort の呼び出しを分けてください");
                            break;
                        }

                        foreach (ExpressionSyntax argument in call.ArgumentExpressions.Skip(1))
                        {
                            if (DescribeAbortArgument(binder, argument, program.Tree.PreprocessResult.Tokens) is { } type)
                            {
                                Report(SlangRuleDescriptors.InvalidAbortArgument, argument, call, $"abort の引数に{type}は使用できません。スカラーかベクトルの値を渡してください。");
                                break;
                            }
                        }

                        break;

                    case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax output } access
                        when binder.ResolveName(output) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: ParameterSyntax parameter }] }
                             && IsMeshOutput(parameter)
                             && IsRead(access, functions, value => outputs.IsOutput(program, value) || IsCopiedToOutput(binder, value)):
                        Report(SlangRuleDescriptors.MeshOutputRead, access, access, $"メッシュシェーダーの出力 '{output.Name}' の値は読み取れません。読み取る値は、局所変数に保存してください。");
                        break;
                }
            }
        }
    }

    private static string? DescribeAbortArgument(ExpressionTypeBinder binder, ExpressionSyntax argument, ImmutableArray<ShaderSyntaxToken> tokens)
    {
        if (argument is IdentifierExpressionSyntax name
            && binder.ResolveName(name).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: true } }])
        {
            return "配列";
        }

        if (argument is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken })
        {
            return "文字列";
        }

        if (argument is IdentifierExpressionSyntax reference
            && binder.ResolveName(reference).Candidates is [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }])
        {
            if (declaration.Type.IsPointer)
            {
                return "ポインター";
            }

            // typealias M = linalg::CoopMat<…>;
            if (tokens.Where((_, i) => i > 1 && i + 1 < tokens.Length && tokens[i - 1].Text == declaration.Type.NameToken.Text && tokens[i - 2].Text == "typealias").FirstOrDefault() is { } equals
                && tokens.Skip(tokens.IndexOf(equals) + 1).TakeWhile(t => t.Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.ColonColonToken).LastOrDefault() is { Text: "CoopVec" or "CoopMat" } aliased)
            {
                return $" {aliased.Text} の値";
            }

            if (declaration.Type.NameToken.Text is "CoopVec" or "CoopMat" or "SamplerState" or "SamplerComparisonState" || SlangTypeContents.IsShaderResource(declaration.Type.NameToken.Text))
            {
                return $" {declaration.Type.NameToken.Text} の値";
            }
        }

        return binder.GetEvaluatorFor(argument).Evaluate(argument) is not { } type ? null
            : binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) ? (shape.Kind == ShaderNumericKind.Matrix ? $"行列 ({type}) " : null)
            : binder.IsStructType(type) && !binder.TryGetEnum(type, out _) ? $"構造体 ({type}) "
            : null;
    }

    private static bool IsMeshOutput(ParameterSyntax parameter)
        => parameter.Type.Name is "OutputVertices" or "OutputIndices" or "OutputPrimitives"
           || (parameter.ModifierTokens.Any(t => t.Text == "out") && parameter.ModifierTokens.Any(t => t.Text is "vertices" or "indices" or "primitives"));

    /// <summary>値か、値を使用した計算の結果を、別の出力に代入するか。</summary>
    private static bool IsCopiedToOutput(ExpressionTypeBinder binder, ExpressionSyntax value)
    {
        while (value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax
               || value.Parent is BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "/" }
               || (value.Parent is BinaryExpressionSyntax { OperatorToken.Text: "*" } product && (product.Left == value ? product.Right : product.Left) is not LiteralExpressionSyntax { Token.Text: "0" or "0.0" or "0.0f" })
               || (value.Parent is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax constructor } && binder.TypeSystem.TryDescribeNumeric(constructor.Name, out _)))
        {
            value = (ExpressionSyntax)value.Parent;
        }

        if (value.Parent is not AssignmentExpressionSyntax assignment || assignment.Right != value)
        {
            return false;
        }

        ExpressionSyntax target = assignment.Left;

        while (target is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
        {
            target = target is MemberAccessExpressionSyntax member ? member.Target : ((ElementAccessExpressionSyntax)target).Target;
        }

        return target is IdentifierExpressionSyntax name
            && binder.ResolveName(name) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: ParameterSyntax parameter }] }
            && IsMeshOutput(parameter);
    }

    /// <summary>出力の要素の値を、取り除かれない形で読み取るか。</summary>
    private static bool IsRead(ElementAccessExpressionSyntax access, FunctionDeclarationSyntax[] functions, Func<ExpressionSyntax, bool> isOutput)
    {
        ExpressionSyntax value = access;

        while (value.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax
               && (value.Parent as MemberAccessExpressionSyntax)?.Target == value | (value.Parent as ElementAccessExpressionSyntax)?.Target == value)
        {
            value = (ExpressionSyntax)value.Parent;
        }

        return value.Parent switch
        {
            AssignmentExpressionSyntax assignment when assignment.Left == value => assignment.OperatorToken.Kind != ShaderSyntaxKind.EqualsToken,
            PostfixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } => true,
            PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } => true,

            // メソッドの呼び出しは、要素の全体を読み取って渡す。
            InvocationExpressionSyntax call when call.Target == value && value is MemberAccessExpressionSyntax method
                => functions.Where(f => f.Name == method.Name && f.Parent is StructDeclarationSyntax).ToArray() is [{ } called] && !called.ModifierTokens.Any(t => t.Text == "static"),

            // out の仮引数に渡した場合は、値を読み取らない。
            InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name } } call when call.ArgumentExpressions.Contains(value)
                => functions.Where(f => f.Name == name).ToArray() is [{ } callee]
                   && callee.ParameterList.ElementAtOrDefault(call.ArgumentExpressions.ToList().IndexOf(value)) is { } parameter
                   && !parameter.ModifierTokens.Any(t => t.Text is "out" or "__ref" or "__constref" or "ref"),
            _ => isOutput(value),
        };
    }
}
