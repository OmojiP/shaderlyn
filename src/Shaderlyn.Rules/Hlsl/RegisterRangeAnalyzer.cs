using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>リソースの配列と空間の指定を含めて、使用するレジスタの範囲の重なりを報告する (HL0211)。</summary>
/// <remarks>
/// 出力に影響しないリソースはコンパイラが割り当ての前に取り除くため、使用が確実なリソースだけを対象にする。
/// 番号が同じで空間を指定しない組は <see cref="DeclarationSyntaxAnalyzer"/> が報告する。
/// FXC のシェーダーモデル 5.0 以前は、配列のうち使用する要素だけを割り当てるため対象にしない。
/// </remarks>
internal sealed class RegisterRangeAnalyzer : SemanticRuleAnalyzer
{
    private const string FirstSpace = "space0";

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.DuplicateRegister];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.EmitsSpirv())
        {
            return;
        }

        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (program.Tree.Language is not HlslLanguageOptions language
                || HlslCompilerSets.Of(language) is var compilers && compilers is not (HlslCompilerSet.Dxc or HlslCompilerSet.Fxc)
                || (compilers == HlslCompilerSet.Fxc && HlslShaderModels.Of(program) is not >= 51))
            {
                continue;
            }

            bool isDxc = compilers == HlslCompilerSet.Dxc;
            Resource[] resources = [.. program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>().SelectMany(d => ResourcesOf(compilation, program, d))];

            if (!resources.Any(r => r.Length > 1 || r.Annotation?.ArgumentTokens.Length > 1))
            {
                continue;
            }

            foreach (Resource[] used in UsedIn(compilation, program, resources))
            {
                for (int i = 1; i < used.Length; i++)
                {
                    if (used.Take(i).Select(other => (Other: other, Register: FindConflict(other, used[i], used, isDxc))).FirstOrDefault(c => c.Register is not null) is not ({ } conflict, { } register)
                        || !compilation.IsReportable(used[i].Variable)
                        || (used[i].Annotation?.GetLocation() ?? used[i].Variable.NameToken.GetLocation()) is not { } location
                        || !compilation.GetConditionMap().IsPossible(conflict.Condition.And(used[i].Condition))
                        || !reported.Add(location))
                    {
                        continue;
                    }

                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.DuplicateRegister, location, register, conflict.Variable.Name));
                }
            }
        }
    }

    /// <summary>2 つのリソースが同じレジスタを必要とする場合に、そのレジスタを返す。</summary>
    /// <remarks>DXC は、番号を指定した宣言の後で、指定しない宣言に書いた順で割り当てる。大きさを指定しない配列は、末尾までのすべての番号を使用する。</remarks>
    private static string? FindConflict(Resource first, Resource second, Resource[] used, bool isDxc)
    {
        if (first.Letter != second.Letter || first.Space != second.Space || first.Variable.Name == second.Variable.Name)
        {
            return null;
        }

        if (first.IsUnbounded || second.IsUnbounded)
        {
            // FXC は、既定では大きさを指定しない配列を受け付けない (X3596)。
            if (!isDxc)
            {
                return null;
            }

            if (first.IsUnbounded && second.IsUnbounded)
            {
                return Describe(first.Letter, Math.Max(first.Start ?? 0, second.Start ?? 0), first.Space);
            }

            Resource unbounded = first.IsUnbounded ? first : second;
            Resource other = first.IsUnbounded ? second : first;

            if (unbounded.Start is { } start && other.Start is null)
            {
                return other.Length > start ? Describe(first.Letter, start, first.Space) : null;
            }

            if (unbounded.Start is null)
            {
                return other.Start is null && first.IsUnbounded && !used.Any(r => r.Letter == first.Letter && r.Space == first.Space && r.Start is not null)
                    ? Describe(first.Letter, 0, first.Space)
                    : null;
            }
        }

        // 番号が同じで空間を指定しない組は、DeclarationSyntaxAnalyzer が報告する。
        return first.Start is { } one && second.Start is { } two && one < two + second.Length && two < one + first.Length
               && !(one == two && first.Annotation!.ArgumentTokens.Length == 1 && second.Annotation!.ArgumentTokens.Length == 1)
            ? Describe(first.Letter, Math.Max(one, two), first.Space)
            : null;
    }

    private static string Describe(char letter, long number, string space)
        => string.Create(CultureInfo.InvariantCulture, $"{letter}{number}{(space == FirstSpace ? string.Empty : ", " + space)}");

    /// <summary>エントリポイントごとの、使用が確実なリソース。書いた順に並べる。</summary>
    private static IEnumerable<Resource[]> UsedIn(ShaderCompilation compilation, AnalyzedProgram program, Resource[] resources)
    {
        ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => f.IsDefinition)];
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        HlslAggregateTypes types = new(compilation, program);
        HlslConstantEvaluator constants = new(compilation, program, types);

        foreach (FunctionDeclarationSyntax entry in StageRestrictedFeatureAnalyzer.Entries(program, functions).Select(e => e.Function).Distinct())
        {
            (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls) =
                StageRestrictedFeatureAnalyzer.ReachThroughTakenBranches(compilation, program, entry, SymbolCondition.Always);
            HlslValueUse use = new(compilation, program, constants, types, entry);
            HashSet<string> names = new(StringComparer.Ordinal);

            foreach (FunctionDeclarationSyntax function in reached)
            {
                foreach (IdentifierExpressionSyntax identifier in function.Body?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>() ?? [])
                {
                    if (!names.Contains(identifier.Name)
                        && resources.Any(r => r.Variable.Name == identifier.Name)
                        && binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global }
                        && IsUsed(identifier, function, calls, use, constants))
                    {
                        names.Add(identifier.Name);
                    }
                }
            }

            yield return [.. resources.Where(r => names.Contains(r.Variable.Name))];
        }
    }

    /// <summary>リソースから読み取った値が出力に影響するか、リソースに書き込むか。</summary>
    internal static bool IsUsed(
        IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, HlslValueUse use, HlslConstantEvaluator constants)
    {
        ExpressionSyntax value = identifier;

        while (value.Parent is ElementAccessExpressionSyntax element && ReferenceEquals(element.Target, value))
        {
            value = element;
        }

        if (value.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } method && ReferenceEquals(call.Target, method))
        {
            if (method.Name.StartsWith("Store", StringComparison.Ordinal) || method.Name.StartsWith("Interlocked", StringComparison.Ordinal) || method.Name is "Append" or "IncrementCounter" or "DecrementCounter")
            {
                return IsKept(call);
            }

            if (method.Name == "GetDimensions")
            {
                return use.IsDimensionsOutput(call, function, calls);
            }

            value = call;
        }
        else if (value is ElementAccessExpressionSyntax && value.Parent is InvocationExpressionSyntax { TargetName: { } name } atomic && name.StartsWith("Interlocked", StringComparison.Ordinal))
        {
            return IsKept(atomic);
        }
        else if (ReferenceEquals(value, identifier) && value.Parent is InvocationExpressionSyntax outer)
        {
            // サンプラーは、テクスチャのメソッドの結果を使用する場合に使用される。
            if (outer.Target is not MemberAccessExpressionSyntax sampling)
            {
                return false;
            }

            // 書き込む値は、そのまま使用される。
            if (sampling.Name.StartsWith("Store", StringComparison.Ordinal) || sampling.Name is "Append")
            {
                return IsKept(outer);
            }

            if (!(sampling.Name.StartsWith("Sample", StringComparison.Ordinal) || sampling.Name.StartsWith("Gather", StringComparison.Ordinal) || sampling.Name.StartsWith("CalculateLevelOfDetail", StringComparison.Ordinal)))
            {
                return false;
            }

            value = outer;
        }

        // 同じ要素への代入は、コンパイラが取り除く。
        if (value.Parent is AssignmentExpressionSyntax { OperatorToken.Text: "=" } copy
            && copy.Left.DescendantTokens().Select(t => t.Text).SequenceEqual(copy.Right.DescendantTokens().Select(t => t.Text)))
        {
            return false;
        }

        return value.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, value) ? IsKept(assignment) : use.IsOutput(value, function, calls);

        bool IsKept(ExpressionSyntax written)
            => !StageRestrictedFeatureAnalyzer.MayBeRemoved(written, function.Body!, constants)
                && IsReached(written, function, calls, constants, 0);
    }

    /// <summary>条件によらず実行されるか、実行時の値だけで決まる 1 つの条件で実行されるか。</summary>
    private static bool IsReached(ShaderSyntaxNode node, FunctionDeclarationSyntax function, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> calls, HlslConstantEvaluator constants, int depth)
    {
        SyntaxNode[] branches = [.. node.Ancestors().TakeWhile(a => !ReferenceEquals(a, function)).Where(a => a is IfStatementSyntax or ForStatementSyntax or WhileStatementSyntax or SwitchStatementSyntax)];

        if (!calls.TryGetValue(function, out List<InvocationExpressionSyntax>? sites) || sites.Count == 0)
        {
            return branches.Length == 0 || (branches is [IfStatementSyntax branch] && IsRuntimeCondition(branch.Condition, function, constants));
        }

        return branches.Length == 0 && depth < 8
            && sites.Any(c => c.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } caller && IsReached(c, caller, calls, constants, depth + 1));
    }

    /// <summary>入力の値と定数の比較で、コンパイル時に結果が決まらないものか。</summary>
    /// <remarks>符号なしの値の範囲で結果が決まる比較 (<c>i &gt;= 0</c> など) を除く。</remarks>
    private static bool IsRuntimeCondition(ExpressionSyntax condition, FunctionDeclarationSyntax entry, HlslConstantEvaluator constants)
        => condition is BinaryExpressionSyntax { OperatorToken.Text: "==" or "!=" or ">" or "<=", Right: LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } } comparison
            && constants.Evaluate(comparison.Right) is { Value: >= 0 and < int.MaxValue } limit
            && (comparison.OperatorToken.Text is ">" or "<=" || limit.Value == Math.Floor(limit.Value))
            && comparison.Left.DescendantNodesAndSelf().All(n => n is IdentifierExpressionSyntax or MemberAccessExpressionSyntax)
            && comparison.Left.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().ToArray() is [{ } input]
            && entry.ParameterList.Any(p => p.NameToken?.Text == input.Name && !p.ModifierTokens.Any(m => m.Text is "out" or "inout"))
            && !entry.Body!.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(n => n.Name == input.Name && !IsRead(n));

    /// <summary>変数の値を変更しないことを、書き方から確認できるか。</summary>
    private static bool IsRead(IdentifierExpressionSyntax identifier)
    {
        ExpressionSyntax value = identifier;

        while (value.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
        {
            value = (ExpressionSyntax)value.Parent;
        }

        return value.Parent is BinaryExpressionSyntax or ReturnStatementSyntax or ParenthesizedExpressionSyntax
            || (value.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Right, value));
    }

    /// <summary>リソースの宣言が使用するレジスタ。書き方を特定できないものは返さない。</summary>
    internal static IEnumerable<Resource> ResourcesOf(ShaderCompilation compilation, AnalyzedProgram program, VariableDeclarationSyntax declaration)
    {
        string type = declaration.Type.Name;

        if (declaration.HasModifier("static") || declaration.HasModifier("groupshared") || (!ResourceElementTypeAnalyzer.IsResource(type) && type != "ConstantBuffer"))
        {
            yield break;
        }

        SymbolCondition condition = compilation.GetEffectiveCondition(declaration, program).And(compilation.GetTreeConfiguration(program));

        if (condition.IsUnknown)
        {
            yield break;
        }

        char letter = type.StartsWith("RW", StringComparison.Ordinal) || type.StartsWith("Rasterizer", StringComparison.Ordinal) || type.StartsWith("Append", StringComparison.Ordinal) || type.StartsWith("Consume", StringComparison.Ordinal) ? 'u'
            : type.StartsWith("Sampler", StringComparison.OrdinalIgnoreCase) ? 's'
            : type == "ConstantBuffer" ? 'b' : 't';

        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
        {
            bool isUnbounded = variable.AllArrayRanks is [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }, ..];

            // 大きさを特定できない配列は、先頭の 1 つだけを使用するものとする。
            long length = isUnbounded ? uint.MaxValue
                : variable.IsArray && compilation.GetExpressionTypeBinder(program).GetArrayLengths(variable) is [{ Condition.IsAlways: true } known] ? known.Value : 1;

            switch (variable.Semantics.Where(s => s.Name == "register").ToArray())
            {
                case []:
                    yield return new Resource(variable, null, letter, FirstSpace, null, length, isUnbounded, condition);
                    break;

                case [{ } annotation] when Parse(annotation, letter) is { } register:
                    yield return new Resource(variable, annotation, letter, register.Space, register.Start, length, isUnbounded, condition);
                    break;

                default:
                    break;
            }
        }
    }

    /// <summary><c>register(t0)</c>・<c>register(t0, space1)</c>・<c>register(space1)</c> の番号と空間。</summary>
    internal static (long? Start, string Space)? Parse(SemanticSyntax annotation, char letter)
    {
        (string register, string space) = annotation.ArgumentTokens switch
        {
            [{ } only] when IsSpace(only.Text) => (string.Empty, only.Text),
            [{ } only] => (only.Text, FirstSpace),
            [{ } first, { Kind: ShaderSyntaxKind.CommaToken }, { } second] when IsSpace(second.Text) => (first.Text, second.Text),
            _ => ("?", string.Empty),
        };

        return register.Length == 0 ? (null, space)
            : register.Length > 1 && char.ToLowerInvariant(register[0]) == letter && uint.TryParse(register[1..], NumberStyles.None, CultureInfo.InvariantCulture, out uint number) ? (number, space)
            : null;

        static bool IsSpace(string text) => text.StartsWith("space", StringComparison.Ordinal);
    }

    /// <summary>リソースの宣言 1 つ。</summary>
    /// <param name="Variable">変数。</param>
    /// <param name="Annotation"><c>register</c> の注釈。</param>
    /// <param name="Letter">レジスタの種類。</param>
    /// <param name="Space">レジスタの空間。</param>
    /// <param name="Start">先頭の番号。コンパイラが割り当てる場合は <see langword="null"/>。</param>
    /// <param name="Length">使用する番号の数。</param>
    /// <param name="IsUnbounded">大きさを指定しない配列か。</param>
    /// <param name="Condition">宣言が存在する構成。</param>
    internal sealed record Resource(VariableDeclaratorSyntax Variable, SemanticSyntax? Annotation, char Letter, string Space, long? Start, long Length, bool IsUnbounded, SymbolCondition Condition);
}
