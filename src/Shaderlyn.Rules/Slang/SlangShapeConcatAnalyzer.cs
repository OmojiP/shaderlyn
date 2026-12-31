using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の <c>__shapeConcat(A, B, axis)</c> で連結できない大きさの並びを渡す、ジェネリックの関数の呼び出しを検査する (SG0349)。</summary>
/// <remarks>slangc は、連結した大きさを使用するときに計算する。戻り値を使用しない呼び出しは誤りにならない。</remarks>
internal sealed class SlangShapeConcatAnalyzer : SemanticRuleAnalyzer
{
    private const string Operation = "__shapeConcat";
    private const int MaximumDepth = 6;

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.ConstraintNotSatisfied, HlslRuleDescriptors.ValueNotConvertible];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (!program.Tree.PreprocessResult.Tokens.Any(t => t.Text == Operation))
            {
                continue;
            }

            ILookup<string, FunctionDeclarationSyntax> functions = SlangExecutedCode.FunctionsOf(program.Tree.Root).Where(f => f.Body is not null).ToLookup(f => f.Name);
            SlangExecutedCode executed = new(compilation, program);

            foreach (FunctionDeclarationSyntax entry in executed.Entries)
            {
                Visit(entry, new Dictionary<string, long[]>(StringComparer.Ordinal), 0);
            }

            // 結果を引数に渡す呼び出しは、エントリポイントから到達しない関数でも検査される。
            foreach (FunctionDeclarationSyntax function in functions.SelectMany(g => g).Where(f => f.GenericParameterTokens.IsDefaultOrEmpty))
            {
                foreach (InvocationExpressionSyntax call in function.Body!.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (call.FirstAncestorOrDefault<InvocationExpressionSyntax>() is { } receiver && receiver.ArgumentExpressions.Contains(call) && SlangExecutedCode.CalleeName(call) is { } name
                        && functions[name].ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: false } callee] && Bind(call, callee, function, new(StringComparer.Ordinal)) is { } bound)
                    {
                        CheckResult(call, name, callee, bound);
                        CheckPassed(receiver, call, callee, bound);
                    }
                }
            }

            // 連結した大きさと、渡す仮引数の型 (Tile<float, 16, 64>) の大きさ。
            void CheckPassed(InvocationExpressionSyntax receiver, InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, Dictionary<string, long[]> bound)
            {
                if (SlangExecutedCode.CalleeName(receiver) is { } name && functions[name].ToArray() is [{ } target] && target.ParameterList.ElementAtOrDefault(receiver.ArgumentExpressions.ToList().IndexOf(call)) is { } parameter
                    && parameter.Type.NameToken.Text == callee.ReturnType.NameToken.Text && Concatenate(callee.ReturnType.DescendantTokens(), bound) is { } result
                    && parameter.Type.TemplateArguments.Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Skip(1).Select(Number).ToArray() is { Length: > 0 } declared && declared.All(d => d is not null)
                    && !declared.Select(d => d!.Value).SequenceEqual(result) && compilation.IsReportable(call) && call.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ValueNotConvertible, location, $"({string.Join(", ", declared)}) の {parameter.Type.NameToken.Text}", $"({string.Join(", ", result)}) の {parameter.Type.NameToken.Text}", "大きさの違う型は、暗黙に変換されません。"));
                }
            }

            void CheckResult(InvocationExpressionSyntax call, string name, FunctionDeclarationSyntax callee, Dictionary<string, long[]> bound)
            {
                if (Mismatch(callee.ReturnType.DescendantTokens(), bound) is { } problem && call.Target.FirstToken is { } at && compilation.IsReportable(at) && at.GetLocation() is { } location && reported.Add(at))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ConstraintNotSatisfied, location, $"'{name}' の {Operation} で、{problem}。"));
                }
            }

            void Visit(FunctionDeclarationSyntax function, Dictionary<string, long[]> generics, int depth)
            {
                if (depth > MaximumDepth || function.Body is not { } body)
                {
                    return;
                }

                foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (SlangExecutedCode.CalleeName(call) is not { } name || functions[name].ToArray() is not [{ GenericParameterTokens: var parameters } callee] || !executed.IsKept(call))
                    {
                        continue;
                    }

                    if (parameters.IsDefaultOrEmpty)
                    {
                        if (depth < MaximumDepth && callee != function && callee.DescendantTokens().Any(t => functions.Contains(t.Text)))
                        {
                            Visit(callee, new(StringComparer.Ordinal), depth + 1);
                        }

                        continue;
                    }

                    if (Bind(call, callee, function, generics) is not { } bound)
                    {
                        continue;
                    }

                    if (call.Parent is MemberAccessExpressionSyntax)
                    {
                        CheckResult(call, name, callee, bound);
                    }

                    if (callee != function)
                    {
                        Visit(callee, bound, depth + 1);
                    }
                }
            }
        }
    }

    /// <summary>連結した大きさ。戻り値の型が連結だけの形でない場合と、連結できない場合は <see langword="null"/>。</summary>
    private static long[]? Concatenate(IEnumerable<ShaderSyntaxToken> type, Dictionary<string, long[]> bound)
    {
        ShaderSyntaxToken[] tokens = [.. type];

        // Tile<T, __shapeConcat(A, B, Axis)>
        return tokens is [_, _, _, _, { Text: Operation }, _, var left, _, var right, _, var axis, _, _] && Mismatch(tokens, bound) is null
               && bound.TryGetValue(left.Text, out long[]? first) && bound.TryGetValue(right.Text, out long[]? second)
               && (Number(axis) ?? (bound.TryGetValue(axis.Text, out long[]? given) && given is [var single] ? single : null)) is { } index
            ? [.. first.Select((d, i) => i == index ? d + second[i] : d)] : null;
    }

    /// <summary>連結できない理由。</summary>
    private static string? Mismatch(IEnumerable<ShaderSyntaxToken> type, Dictionary<string, long[]> bound)
    {
        ShaderSyntaxToken[] tokens = [.. type];
        int at = Array.FindIndex(tokens, t => t.Text == Operation);

        if (at < 0 || tokens.Skip(at + 1).Take(7).ToArray() is not [{ Kind: ShaderSyntaxKind.OpenParenToken }, var left, { Kind: ShaderSyntaxKind.CommaToken }, var right, { Kind: ShaderSyntaxKind.CommaToken }, var axis, { Kind: ShaderSyntaxKind.CloseParenToken }]
            || !bound.TryGetValue(left.Text, out long[]? first) || !bound.TryGetValue(right.Text, out long[]? second))
        {
            return null;
        }

        long? position = Number(axis) ?? (bound.TryGetValue(axis.Text, out long[]? given) && given is [var single] ? single : null);

        return first.Length != second.Length ? $"次元の数が異なる並び ({List(first)}) と ({List(second)}) は連結できません"
            : position is not { } index ? null
            : index < 0 || index >= first.Length ? $"連結する次元 {index} が、並び ({List(first)}) の範囲に含まれません"
            : first.Index().Any(d => d.Index != index && d.Item != second[d.Index]) ? $"連結する次元 {index} 以外の大きさが異なる並び ({List(first)}) と ({List(second)}) は連結できません"
            : null;

        static string List(long[] shape) => string.Join(", ", shape);
    }

    /// <summary>呼び出しから決まる、ジェネリックの仮引数の値。数の仮引数は 1 つの値、<c>let each</c> の仮引数は並びとする。</summary>
    private static Dictionary<string, long[]>? Bind(InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, FunctionDeclarationSyntax caller, Dictionary<string, long[]> outer)
    {
        Dictionary<string, long[]> bound = new(StringComparer.Ordinal);
        string[] names = SlangGenericNames.Of(callee.GenericParameterTokens);
        ImmutableArray<ShaderSyntaxToken> written = call.Target is GenericNameExpressionSyntax generic ? generic.TypeArguments : call.TypeArgumentTokens;
        ShaderSyntaxToken[] arguments = [.. written.Where(t => t.Kind != ShaderSyntaxKind.CommaToken)];

        // 明示した型引数。並びには、呼び出す側の並びの名前だけを当てはめる。
        for (int i = 0; i < Math.Min(names.Length, arguments.Length); i++)
        {
            if (Number(arguments[i]) is { } number && !IsPack(callee, names[i]))
            {
                bound[names[i]] = [number];
            }
            else if (outer.TryGetValue(arguments[i].Text, out long[]? passed))
            {
                bound[names[i]] = passed;
            }
        }

        // 仮引数の型 (Tile<T, A>) と、実引数の型 (Tile<float, 16, 32>)。
        foreach ((ExpressionSyntax value, ParameterSyntax parameter) in call.ArgumentExpressions.Zip(callee.ParameterList))
        {
            ShaderSyntaxToken[] declared = [.. parameter.Type.TemplateArguments.Where(t => t.Kind != ShaderSyntaxKind.CommaToken)];

            if (declared is not [.., var pack] || !IsPack(callee, pack.Text) || TypeOf(value, caller) is not var (type, given) || type != parameter.Type.NameToken.Text)
            {
                continue;
            }

            long[]? shape = null;

            if (given.Length == declared.Length && outer.TryGetValue(given[^1].Text, out long[]? forwarded))
            {
                shape = forwarded;
            }
            else if (given.Skip(declared.Length - 1).Select(Number).ToArray() is { Length: > 0 } sizes && sizes.All(s => s is not null))
            {
                shape = [.. sizes.Select(s => s!.Value)];
            }

            if (shape is not null)
            {
                bound[pack.Text] = shape;
            }
        }

        return bound.Count == 0 ? null : bound;
    }

    /// <summary>作成する式 (<c>Tile&lt;float, 16, 32&gt;()</c>) か、宣言した変数と仮引数の、型の名前と型引数。</summary>
    private static (string Name, ShaderSyntaxToken[] Arguments)? TypeOf(ExpressionSyntax value, FunctionDeclarationSyntax caller)
    {
        (string? name, ImmutableArray<ShaderSyntaxToken> arguments) = value switch
        {
            InvocationExpressionSyntax { Target: GenericNameExpressionSyntax created } => (created.Name, created.TypeArguments),
            IdentifierExpressionSyntax variable when (caller.ParameterList.FirstOrDefault(p => p.Name == variable.Name)?.Type
                ?? (caller.Body!.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Name == variable.Name)?.Parent as VariableDeclarationSyntax)?.Type) is { } type
                => (type.NameToken.Text, type.TemplateArguments),
            _ => (null, []),
        };

        return name is null || arguments.IsDefaultOrEmpty ? null : (name, [.. arguments.Where(t => t.Kind != ShaderSyntaxKind.CommaToken)]);
    }

    private static bool IsPack(FunctionDeclarationSyntax function, string name)
        => function.GenericParameterTokens.Index().Any(t => t.Item.Text == name && t.Index > 0 && function.GenericParameterTokens[t.Index - 1].Text == "each");

    private static long? Number(ShaderSyntaxToken token)
        => token.Kind == ShaderSyntaxKind.NumericLiteralToken && long.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out long number) ? number : null;
}
