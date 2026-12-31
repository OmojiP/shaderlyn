using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>微分する関数の戻り値に流れ込む、微分しない関数の呼び出し (E41022)。</summary>
internal sealed partial class SlangCustomDerivativeAnalyzer
{
    /// <summary>微分しない組み込みの関数。slangc 2026.19 の結果から作成した。</summary>
    private static readonly HashSet<string> NonDifferentiableBuiltins = new(StringComparer.Ordinal)
    {
        "ceil", "floor", "fract", "round", "trunc", "step", "smoothstep", "ldexp", "powr", "fdim", "nextafter", "cospi", "modf",
        "ddx", "ddy", "fwidth", "QuadReadAcrossX", "QuadReadAcrossY", "QuadReadAcrossDiagonal", "WaveActiveSum", "WaveReadLaneFirst", "WavePrefixSum",
    };

    /// <summary>微分可能な関数の戻り値に、必要な微分を提供しない利用者定義関数の結果が流れる場合を報告する。</summary>
    /// <remarks>
    /// slangc 2026.19 の E41022 に基づく。
    /// <c>no_diff</c>、微分対象の実引数がすべてリテラル相当の場合、カスタム微分や <c>PrimalSubstitute</c> がある場合は除く。
    /// 対象は組み込みの微分可能な型を返すグローバル関数。
    /// </remarks>
    private static void CheckNonDifferentiableCalls(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax[] all, ImmutableArray<ShaderSyntaxToken> tokens, SyntaxTreeAnalysisContext context)
    {
        Dictionary<ShaderSyntaxToken, int> positions = new(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < tokens.Length; i++)
        {
            positions[tokens[i]] = i;
        }

        // 自分で書いた微分の関数を指す属性 ([ForwardDerivativeOf(f)] など) の、指された関数の名前と強さ。
        Dictionary<string, int> customOf = new(StringComparer.Ordinal);

        foreach (AttributeSyntax attribute in all.SelectMany(f => f.Attributes))
        {
            if (attribute.Name is "ForwardDerivativeOf" or "BackwardDerivativeOf" or "PrimalSubstituteOf"
                && attribute.ArgumentTokens is [{ Kind: ShaderSyntaxKind.IdentifierToken } target])
            {
                customOf[target.Text] = customOf.GetValueOrDefault(target.Text) | (attribute.Name switch { "ForwardDerivativeOf" => 1, "BackwardDerivativeOf" => 2, _ => 4 });
            }
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        foreach (FunctionDeclarationSyntax caller in all)
        {
            if (caller.Body is not { } body || DifferentiabilityLevel(caller) is not (1 or 2))
            {
                continue;
            }

            // 1 つの値をすべての成分に入れる CoopVec の作成は、微分しない。
            foreach (ExpressionSyntax creation in FlowingExpressions(body))
            {
                if (BroadcastValue(creation) is { } component && !IsLiteralValue(component) && !all.Any(f => f.Name == "CoopVec")
                    && IsFloatingComponent(component, caller)
                    && !IsNoDiff(creation, tokens, positions) && creation.FirstToken is { } created && compilation.IsReportable(created) && created.GetLocation() is { } createdAt)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.CustomDerivative, createdAt,
                        $"微分する関数 '{caller.Name}' の戻り値に、1 つの値から作成した CoopVec が流れ込みます。この作成は微分しないため、成分を 1 つずつ渡すか、no_diff を付けてください。"));
                }
            }

            if (!caller.GenericParameterTokens.IsDefaultOrEmpty)
            {
                continue;
            }

            int required = DifferentiabilityLevel(caller);

            foreach (InvocationExpressionSyntax call in FlowingCalls(body))
            {
                if (call.Target is IdentifierExpressionSyntax { Name: var builtin } function && NonDifferentiableBuiltins.Contains(builtin) && !all.Any(f => f.Name == builtin))
                {
                    if (!call.ArgumentExpressions.All(IsLiteralValue) && !IsNoDiff(call, tokens, positions) && compilation.IsReportable(function) && function.GetLocation() is { } at)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.CustomDerivative, at,
                            $"微分する関数 '{caller.Name}' の戻り値に、微分しない組み込みの関数 '{builtin}' の結果が流れ込みます。微分しない場合は no_diff {builtin}(…) と書いてください。"));
                    }

                    continue;
                }

                FunctionDeclarationSyntax? generic = FindGeneric(call);

                if (call.Target is not (IdentifierExpressionSyntax or GenericNameExpressionSyntax) || call.Target.FirstToken is not { } target
                    || (generic ?? compilation.ResolveCall(call, program).Declaration) is not { Parent: CompilationUnitSyntax or NamespaceDeclarationSyntax } callee
                    || callee != generic && !callee.GenericParameterTokens.IsDefaultOrEmpty
                    || !(DifferentiableType().IsMatch(callee.ReturnType.Name)
                        || (callee == generic && GenericParameters(callee).Contains(callee.ReturnType.Name) && callee.ParameterList.All(p => p.Type.Name == callee.ReturnType.Name)))
                    || callee.Attributes.Any(a => a.Name is "ForwardDerivative" or "BackwardDerivative" or "PrimalSubstitute"))
                {
                    continue;
                }

                int custom = customOf.GetValueOrDefault(callee.Name);

                if ((custom & 4) != 0 || Math.Max(DifferentiabilityLevel(callee), (custom & 2) != 0 ? 2 : custom & 1) >= required
                    || OnlyLiterals(call, callee, body, binder)
                    || IsNoDiff(call, tokens, positions)
                    || !compilation.IsReportable(target)
                    || target.GetLocation() is not { } location)
                {
                    continue;
                }

                string kind = required == 2 ? "後ろ向き" : "前向き";
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.CustomDerivative, location,
                    $"{kind}に微分する関数 '{caller.Name}' の戻り値に、{kind}に微分しない関数 '{callee.Name}' の結果が流れ込みます。"
                    + $"'{callee.Name}' に [{(required == 2 ? "Differentiable" : "ForwardDifferentiable")}] を書くか、微分しない場合は no_diff {callee.Name}(…) と書いてください。"));
            }
        }

        // CoopVec の作成 (関数の形とキャストの形) に渡す、1 つの値。
        static ExpressionSyntax? BroadcastValue(ExpressionSyntax creation) => creation switch
        {
            InvocationExpressionSyntax call when SlangExecutedCode.CalleeName(call) == "CoopVec" && call.ArgumentExpressions.ToArray() is [{ } single] => single,
            CastExpressionSyntax { Type.NameToken.Text: "CoopVec" } cast => cast.Operand,
            _ => null,
        };

        // 浮動小数点数の 1 つの値か。型引数の型の値と、CoopVec の仮引数の要素を含む。
        bool IsFloatingComponent(ExpressionSyntax value, FunctionDeclarationSyntax caller)
        {
            while (value is ParenthesizedExpressionSyntax || (value is InvocationExpressionSyntax { TargetName: "detach" } detached && detached.ArgumentExpressions.Count() == 1))
            {
                value = value is ParenthesizedExpressionSyntax parenthesized ? parenthesized.Expression : ((InvocationExpressionSyntax)value).ArgumentExpressions.First();
            }

            string? type = value is ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var owner } }
                           && caller.ParameterList.FirstOrDefault(p => p.Name == owner)?.Type is { NameToken.Text: "CoopVec", TemplateArguments: [{ } element, ..] }
                ? element.Text
                : binder.GetEvaluatorFor(value).Evaluate(value);

            return type is not null && (IsFloatingScalar(type) || GenericParameters(caller).Contains(type));
        }

        bool IsFloatingScalar(string type)
            => binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar && shape.BaseName is "float" or "half" or "double" or "float16_t";

        // 名前が 1 つの関数に決まる、ジェネリックな関数の呼び出し。
        FunctionDeclarationSyntax? FindGeneric(InvocationExpressionSyntax call)
            => SlangExecutedCode.CalleeName(call) is { } name && all.Where(f => f.Name == name).ToArray() is [{ Parent: CompilationUnitSyntax, Body: not null, GenericParameterTokens.IsDefaultOrEmpty: false } function]
               && function.ParameterList.Count() == call.ArgumentExpressions.Count() ? function : null;
    }

    /// <summary>戻り値に流れ込む式の中の呼び出し (比較・条件・添字・整数への変換の中のものを除く)。</summary>
    private static IEnumerable<InvocationExpressionSyntax> FlowingCalls(BlockStatementSyntax body) => FlowingExpressions(body).OfType<InvocationExpressionSyntax>();

    /// <summary>戻り値に流れ込む式の中の、呼び出しとキャスト。</summary>
    private static IEnumerable<ExpressionSyntax> FlowingExpressions(BlockStatementSyntax body)
    {
        List<ExpressionSyntax> roots = [.. body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Select(r => r.Expression).OfType<ExpressionSyntax>()];
        HashSet<string> flowing = new(StringComparer.Ordinal);
        VariableDeclaratorSyntax[] locals = [.. body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>()];
        AssignmentExpressionSyntax[] assignments = [.. body.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()];

        // 戻り値の式が使う局所変数と、その初期値・代入の式が使う局所変数を、増えなくなるまで集める。
        bool changed = true;

        while (changed)
        {
            changed = false;

            foreach (string name in roots.SelectMany(r => r.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()).Select(i => i.Name).ToArray())
            {
                if (!flowing.Add(name))
                {
                    continue;
                }

                changed = true;
                roots.AddRange(locals.Where(l => l.Name == name).Select(l => l.Initializer).OfType<ExpressionSyntax>());
                roots.AddRange(assignments.Where(a => a.Left is IdentifierExpressionSyntax { Name: var left } && left == name).Select(a => a.Right));
            }
        }

        HashSet<ExpressionSyntax> seen = new(ReferenceEqualityComparer.Instance);

        foreach (ExpressionSyntax root in roots)
        {
            foreach (ExpressionSyntax call in root.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Where(e => e is InvocationExpressionSyntax or CastExpressionSyntax))
            {
                if (seen.Add(call) && Flows(call, root))
                {
                    yield return call;
                }
            }
        }
    }

    /// <summary>呼び出しの値が、根の式の値まで微分を運ぶか (比較・論理・条件・添字・整数への変換を通らないか)。</summary>
    private static bool Flows(ExpressionSyntax call, ExpressionSyntax root)
    {
        Shaderlyn.Core.Syntax.SyntaxNode child = call;

        for (Shaderlyn.Core.Syntax.SyntaxNode? parent = call.Parent; parent is not null && !ReferenceEquals(child, root); child = parent, parent = parent.Parent)
        {
            switch (parent)
            {
                case BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.LessThanEqualsToken or ShaderSyntaxKind.GreaterThanToken
                    or ShaderSyntaxKind.GreaterThanEqualsToken or ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken
                    or ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken }:
                case ConditionalExpressionSyntax conditional when ReferenceEquals(conditional.Condition, child):
                case ElementAccessExpressionSyntax access when ReferenceEquals(access.Index, child):
                case CastExpressionSyntax cast when !DifferentiableType().IsMatch(cast.Type.Name):
                case InvocationExpressionSyntax { TargetName: { } name } when PlainType().IsMatch(name):
                    return false;
            }
        }

        return true;
    }

    /// <summary>微分する型の仮引数への実引数が、どれもリテラル (か、リテラルで初期化して代入し直さない局所変数) か。</summary>
    private static bool OnlyLiterals(InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, BlockStatementSyntax body, ExpressionTypeBinder binder)
    {
        ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];
        ParameterSyntax[] parameters = [.. callee.ParameterList];

        for (int i = 0; i < arguments.Length; i++)
        {
            if (i < parameters.Length && (parameters[i].ModifierTokens.Any(t => t.Text == "no_diff") || parameters[i].Type.ModifierTokens.Any(t => t.Text == "no_diff")))
            {
                continue;
            }

            // 整数の仮引数と、ジェネリックな型の仮引数に渡す整数は、微分しない。
            if (i < parameters.Length && (PlainType().IsMatch(parameters[i].Type.Name)
                || (!callee.GenericParameterTokens.IsDefaultOrEmpty && !DifferentiableType().IsMatch(parameters[i].Type.Name)
                    && !(binder.GetEvaluatorFor(arguments[i]).Evaluate(arguments[i]) is { } type && DifferentiableType().IsMatch(type)))))
            {
                continue;
            }

            if (!IsLiteral(arguments[i])
                && !(arguments[i] is IdentifierExpressionSyntax { Name: var name }
                     && body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Name == name).ToArray() is [{ Initializer: { } initializer }]
                     && IsLiteral(initializer)
                     && !body.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is IdentifierExpressionSyntax { Name: var left } && left == name)))
            {
                return false;
            }
        }

        return true;

        static bool IsLiteral(ExpressionSyntax expression) => IsLiteralValue(expression);
    }

    private static bool IsLiteralValue(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax => true,
        PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax } => true,
        ParenthesizedExpressionSyntax { Expression: var inner } => IsLiteralValue(inner),
        _ => false,
    };

    /// <summary>呼び出しの前に no_diff を書いたか (<c>no_diff g(x)</c>・<c>no_diff(g(x))</c>)。構文木は no_diff を残さないので、トークンを読む。</summary>
    private static bool IsNoDiff(ExpressionSyntax call, ImmutableArray<ShaderSyntaxToken> tokens, Dictionary<ShaderSyntaxToken, int> positions)
    {
        if (call.FirstToken is not { } first || !positions.TryGetValue(first, out int index))
        {
            return true;
        }

        for (int i = index - 1; i >= 0; i--)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.OpenParenToken)
            {
                continue;
            }

            return tokens[i].Text == "no_diff";
        }

        return false;
    }
}
