using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>微分できない関数の <c>fwd_diff</c>・<c>bwd_diff</c>、微分の関数の型引数、<c>__func_extension</c> の書式を検査する。</summary>
internal sealed partial class SlangCustomDerivativeAnalyzer
{
    /// <summary><c>fwd_diff(f)</c>・<c>bwd_diff(f)</c> が微分する関数の名前と、後ろ向きか。型引数を指定した場合を含む。</summary>
    internal static (ExpressionSyntax Function, string Name, bool Backward)? DifferentiatedFunction(InvocationExpressionSyntax call)
        => call.Target is IdentifierExpressionSyntax { Name: "fwd_diff" or "bwd_diff" or "__fwd_diff" or "__bwd_diff" } target && call.ArgumentExpressions.ToArray() is [var function]
           && function switch { IdentifierExpressionSyntax identifier => identifier.Name, GenericNameExpressionSyntax generic => generic.Name, _ => null } is { } name
            ? (function, name, target.Name.EndsWith("bwd_diff", StringComparison.Ordinal))
            : null;

    /// <summary>関数に指定した、指定の向きの微分の関数。存在しない場合は <see langword="null"/>。</summary>
    internal static FunctionDeclarationSyntax? DerivativeOf(FunctionDeclarationSyntax function, bool backward, IReadOnlyCollection<FunctionDeclarationSyntax> all)
    {
        string name = backward ? "BackwardDerivative" : "ForwardDerivative";
        ShaderSyntaxToken? target = function.Attributes.Where(a => a.Name == name).Select(a => a.ArgumentTokens.FirstOrDefault()).FirstOrDefault();
        FunctionDeclarationSyntax[] found = [.. all.Where(f => target is not null
            ? f.Name == target.Text
            : f.Attributes.Any(a => a.Name == name + "Of" && a.ArgumentTokens.FirstOrDefault()?.Text == function.Name))];
        return found is [var derivative] ? derivative : null;
    }

    /// <summary>微分できない関数の微分の呼び出し (E30027) と、後ろ向きに微分する関数の <c>abort</c> (E55212)。</summary>
    private static void CheckDifferentiatedFunctions(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax[] all, ImmutableArray<ShaderSyntaxToken> tokens,
        Action<ShaderSyntaxToken, string> report)
    {
        InvocationExpressionSyntax[] uses = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Where(c => c.Parent is InvocationExpressionSyntax call && call.Target == c && DifferentiatedFunction(c) is not null)];

        if (uses.Length == 0)
        {
            return;
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        SlangExecutedCode executed = new(compilation, program);
        SlangTypeContents types = new(program);
        Dictionary<ShaderSyntaxToken, int> positions = new(ReferenceEqualityComparer.Instance);
        HashSet<string> extended = new(StringComparer.Ordinal);
        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < tokens.Length; i++)
        {
            positions[tokens[i]] = i;

            // __func_extension fwd_diff(f)(…) で、微分の関数を追加した関数。
            if (tokens[i].Text == "__func_extension" && ExtensionTarget(tokens, i) is var kind && kind + 2 < tokens.Length)
            {
                // __func_extension fwd_diff(f<float>) は、その型引数の関数だけに追加する。
                bool isSpecialized = kind == i + 1 && kind + 5 < tokens.Length && tokens[kind + 3].Kind == ShaderSyntaxKind.LessThanToken && tokens[kind + 5].Kind == ShaderSyntaxKind.GreaterThanToken
                                     && binder.TypeSystem.TryDescribeNumeric(tokens[kind + 4].Text, out _);
                extended.Add(tokens[kind + 2].Text + (isSpecialized ? $"<{tokens[kind + 4].Text}>" : ""));
            }
        }

        foreach (InvocationExpressionSyntax use in uses)
        {
            (ExpressionSyntax target, string name, bool backward) = DifferentiatedFunction(use)!.Value;

            if (all.Where(f => f.Name == name).ToArray() is not [{ Parent: CompilationUnitSyntax, Body: not null } function]
                || extended.Contains(name)
                || (extended.Any(e => e.StartsWith(name + "<", StringComparison.Ordinal))
                    && !(target is GenericNameExpressionSyntax { TypeArguments: [var argument] } && binder.TypeSystem.TryDescribeNumeric(argument.Text, out _) && !extended.Contains($"{name}<{argument.Text}>")))
                || (target is IdentifierExpressionSyntax identifier && binder.ResolveName(identifier).Kind is DeclaredNameKind.Local or DeclaredNameKind.Global))
            {
                continue;
            }

            if (!CanDifferentiate(function, backward, all))
            {
                report(target.FirstToken!, $"関数 '{name}' は{(backward ? "後ろ向き" : "前向き")}に微分できません。'{name}' に [{(backward ? "Differentiable" : "ForwardDifferentiable")}] を付けてください。");
            }
            else if (DerivativeOf(function, backward, all) is null && executed.IsExecuted(use)
                     && function.Body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault(ReturnsPointerAndValue) is { } mixed && reported.Add(mixed.FirstToken!))
            {
                report(mixed.FirstToken!, $"微分するポインターの型の out・inout の仮引数を持つ関数 '{mixed.TargetName}' は、微分する値を返せません。関数を分けてください。");
            }
            else if (backward && DifferentiabilityLevel(function) == 2 && DerivativeOf(function, backward: true, all) is null && executed.IsExecuted(use)
                     && !all.Any(f => f.Name == "abort"))
            {
                foreach (ShaderSyntaxToken abort in Aborts(function, []).Where(reported.Add))
                {
                    report(abort, $"後ろ向きに微分する関数 '{name}' から到達する abort は使用できません。");
                }
            }
        }

        // IDifferentiablePtrType の型の out・inout の仮引数を持ち、微分する値を返す関数の呼び出しか (E30118)。
        bool ReturnsPointerAndValue(InvocationExpressionSyntax call)
            => compilation.ResolveCall(call, program).Declaration is { } callee && DifferentiabilityLevel(callee) is 1 or 2 && DifferentiableType().IsMatch(callee.ReturnType.Name)
               && callee.ParameterList.Any(p => p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(t => t.Text is "out" or "inout")
                   && types.Find(p.Type.Name) is { } structure && structure.BaseTypes.Any(b => b.Name == "IDifferentiablePtrType"));

        IEnumerable<ShaderSyntaxToken> Aborts(FunctionDeclarationSyntax function, HashSet<FunctionDeclarationSyntax> visited)
        {
            if (!visited.Add(function))
            {
                yield break;
            }

            foreach (InvocationExpressionSyntax call in function.Body!.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => !IsNoDiff(c, tokens, positions)))
            {
                // 引数のない abort() は、別の関数。
                if (call is { Target: IdentifierExpressionSyntax { Name: "abort", Identifier: var abort } } && call.ArgumentExpressions.Any())
                {
                    yield return abort;
                }
                else if (compilation.ResolveCall(call, program).Declaration is { Body: not null } callee && DifferentiabilityLevel(callee) == 2 && DerivativeOf(callee, backward: true, all) is null)
                {
                    foreach (ShaderSyntaxToken inner in Aborts(callee, visited))
                    {
                        yield return inner;
                    }
                }
            }
        }
    }

    /// <summary>関数を、指定の向きに微分できるか。特定できない属性がある場合は、微分できるものとして扱う。</summary>
    private static bool CanDifferentiate(FunctionDeclarationSyntax function, bool backward, FunctionDeclarationSyntax[] all)
    {
        int level = DifferentiabilityLevel(function);
        string[] attributes = [.. function.Attributes.Select(a => a.Name),
            .. all.SelectMany(f => f.Attributes).Where(a => a.Name.EndsWith("Of", StringComparison.Ordinal) && a.ArgumentTokens.FirstOrDefault()?.Text == function.Name).Select(a => a.Name[..^2])];

        return level >= (backward ? 2 : 1) || attributes.Contains(backward ? "BackwardDerivative" : "ForwardDerivative")
            || attributes.Any(a => a is not ("ForwardDerivative" or "BackwardDerivative" or "ForwardDifferentiable" or "BackwardDifferentiable" or "Differentiable")
                && (a.Contains("Diff", StringComparison.Ordinal) || a.Contains("Deriv", StringComparison.Ordinal) || a.Contains("PrimalSubstitute", StringComparison.Ordinal)));
    }

    /// <summary>
    /// ジェネリックな微分の関数の、仮引数から特定できない型の仮引数 (E31151)。
    /// 元の関数もジェネリックな場合、元の関数に書いた属性では、元の関数の型引数を使用する。
    /// </summary>
    private static void CheckDerivativeGenerics(FunctionDeclarationSyntax function, FunctionDeclarationSyntax[] all, Action<ShaderSyntaxToken, string> report)
    {
        foreach (AttributeSyntax attribute in function.Attributes.Where(a => a.Name is "ForwardDerivative" or "BackwardDerivative" or "ForwardDerivativeOf" or "BackwardDerivativeOf"))
        {
            bool of = attribute.Name.EndsWith("Of", StringComparison.Ordinal);

            if (attribute.ArgumentTokens is not [{ Kind: ShaderSyntaxKind.IdentifierToken } target]
                || (!of && !function.GenericParameterTokens.IsDefaultOrEmpty)
                || all.Where(f => f.Name == target.Text).ToArray() is not [{ Parent: CompilationUnitSyntax } deduced]
                || deduced.GenericParameterTokens.IsDefaultOrEmpty)
            {
                continue;
            }

            HashSet<string> used = [.. deduced.ParameterList.SelectMany(p => p.DescendantTokens()).Select(t => t.Text)];

            if (GenericParameters(deduced).FirstOrDefault(p => !used.Contains(p)) is { } missing)
            {
                report(target, $"'{target.Text}' の型の仮引数 '{missing}' は、関数の仮引数から特定できません。型引数を指定してください。");
            }
        }
    }

    /// <summary>既定値のない型の仮引数の名前。ほかの仮引数の制約に使用する名前と、パックを除く。</summary>
    private static IEnumerable<string> GenericParameters(FunctionDeclarationSyntax function)
    {
        List<ShaderSyntaxToken[]> parameters = [];
        List<ShaderSyntaxToken> current = [];
        int depth = 0;

        foreach (ShaderSyntaxToken token in function.GenericParameterTokens)
        {
            if (token.Kind == ShaderSyntaxKind.CommaToken && depth <= 1)
            {
                parameters.Add([.. current]);
                current.Clear();
                continue;
            }

            depth += token.Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, _ => 0 };
            current.Add(token);
        }

        parameters.Add([.. current]);

        foreach (ShaderSyntaxToken[] parameter in parameters)
        {
            if (!parameter.Any(t => t.Kind == ShaderSyntaxKind.EqualsToken || t.Text == "each")
                && parameter.TakeWhile(t => t.Kind != ShaderSyntaxKind.ColonToken).LastOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken) is { } name
                && function.GenericParameterTokens.Count(t => t.Text == name.Text) == 1)
            {
                yield return name.Text;
            }
        }
    }

    /// <summary><c>__func_extension</c> の対象 (<c>fwd_diff</c> など) の位置。型の仮引数の並びは飛ばす。</summary>
    private static int ExtensionTarget(ImmutableArray<ShaderSyntaxToken> tokens, int extension)
    {
        int at = extension + 1;
        int depth = 0;

        for (; at < tokens.Length; at++)
        {
            depth += tokens[at].Text switch { "<" => 1, ">" => -1, ">>" => -2, _ => 0 };

            if (depth <= 0 && tokens[at].Text is not (">" or ">>"))
            {
                break;
            }
        }

        return at;
    }

    /// <summary>存在しない関数の微分を追加する <c>__func_extension fwd_diff(f)</c> (E30015)。</summary>
    private static void CheckExtensionTargets(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax[] all, ImmutableArray<ShaderSyntaxToken> tokens, Action<ShaderSyntaxToken, string> report)
    {
        if (tokens.Any(t => t.Text is "import" or "__include" or "using"))
        {
            return;
        }

        for (int i = 0; i + 4 < tokens.Length; i++)
        {
            if (tokens[i].Text == "__func_extension" && ExtensionTarget(tokens, i) is var at && at + 3 < tokens.Length && tokens[at].Text is "fwd_diff" or "bwd_diff" && tokens[at + 1].Kind == ShaderSyntaxKind.OpenParenToken
                && tokens[at + 2] is { Kind: ShaderSyntaxKind.IdentifierToken } name && tokens[at + 3].Kind is ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.LessThanToken
                && all.All(f => f.Name != name.Text) && !compilation.AllDeclaredNames.Contains(name.Text) && !MayBeDeclared(name.Text)
                && !compilation.TypeSystem.IsKnownFunction(name.Text, program.Tree) && !compilation.TypeSystem.IsBuiltInTypeName(name.Text))
            {
                report(name, $"{tokens[at].Text} の対象の関数 '{name.Text}' は、宣言されていません。");
            }

            // fwd_diff(S::m)・fwd_diff(S::__subscript::m) の m が、ほかのどこにも存在しない場合。
            if (tokens[i].Text == "__func_extension" && ExtensionTarget(tokens, i) is var kind && kind + 5 < tokens.Length && tokens[kind].Text is "fwd_diff" or "bwd_diff" && tokens[kind + 1].Kind == ShaderSyntaxKind.OpenParenToken
                && tokens[kind + 3].Kind is ShaderSyntaxKind.ColonColonToken or ShaderSyntaxKind.DotToken
                && (tokens[kind + 4].Text == "__subscript" && kind + 7 < tokens.Length ? kind + 6 : kind + 4) is var last
                && tokens[last] is { Kind: ShaderSyntaxKind.IdentifierToken } member && tokens[last + 1].Kind == ShaderSyntaxKind.CloseParenToken && tokens.Count(t => t.Text == member.Text) == 1
                && program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Count(s => s.Name == tokens[kind + 2].Text && s.Keyword.Text is "struct" or "class" && s.BaseType is null) == 1)
            {
                report(member, $"型 '{tokens[kind + 2].Text}' に、{tokens[kind].Text} の対象の '{member.Text}' は存在しません。");
            }
        }

        // 解析を省略した宣言の可能性がある、型の名前の後ろの名前か。
        bool MayBeDeclared(string name)
            => Enumerable.Range(1, tokens.Length - 1).Any(i => tokens[i].Text == name && tokens[i - 1].Kind != ShaderSyntaxKind.OpenParenToken);
    }

    /// <summary><c>vector&lt;T, N&gt;</c> と <c>T</c> をそれぞれ受け取る、ジェネリックの多重定義があるか。</summary>
    private static bool AcceptsVectorAndAny(AnalyzedProgram program, FunctionDeclarationSyntax[] all, string name, FunctionDeclarationSyntax derivative)
    {
        FunctionDeclarationSyntax[] overloads = [.. all.Where(f => f.Name == name && ReferenceEquals(f.Parent, derivative.Parent))];
        return overloads.Length > 1 && overloads.All(f => f.ParameterList.Count() == 1 && SlangGenericNames.Of(program, f).Length > 0)
               && SlangGenericNames.Of(program, derivative).Length == 2 && derivative.ParameterList.FirstOrDefault() is { } first && first.Type.DescendantTokens().Any(t => t.Text == "vector")
               && overloads.Any(f => f.ParameterList.First().Type.NameToken.Text == "vector")
               && overloads.Any(f => f.ParameterList.First().Type is { OpenAngle: null } type && SlangGenericNames.Of(program, f) is [var only] && only == type.NameToken.Text);
    }

    /// <summary><c>__func_extension</c> の対象と戻り値、<c>__apply</c> の使用箇所。</summary>
    private static void CheckFunctionExtensions(FunctionDeclarationSyntax[] all, ImmutableArray<ShaderSyntaxToken> tokens, bool isExperimental, Action<ShaderSyntaxToken, string> report)
    {
        HashSet<string> applied = new(StringComparer.Ordinal);
        HashSet<int> declared = [];

        for (int i = 0; i + 3 < tokens.Length; i++)
        {
            if (tokens[i].Text == "__func_extension" && ExtensionTarget(tokens, i) is var target && target + 2 < tokens.Length && tokens[target].Text == "__apply")
            {
                applied.Add(tokens[target + 2].Text);
                declared.Add(target);
            }
        }

        for (int i = 0; i + 3 < tokens.Length; i++)
        {
            // 整数の CoopVec の要素の読み取りには、微分の関数が存在しない。
            if (tokens[i].Text is "fwd_diff" or "bwd_diff" && i + 5 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken && tokens[i + 2].Text == "CoopVec" && tokens[i + 3].Text == "<"
                && (tokens[i + 4].Text is "bool" or "int" or "uint" || (tokens[i + 4].Text.Contains("int", StringComparison.Ordinal) && tokens[i + 4].Text.EndsWith("_t", StringComparison.Ordinal)))
                && tokens.Skip(i + 5).SkipWhile(t => t.Text != ">").Skip(1).Take(4).Select(t => t.Text).SequenceEqual(["::", "__subscript", "::", "get"]))
            {
                report(tokens[i], $"CoopVec<{tokens[i + 4].Text}, …> の要素は微分しない型のため、__subscript の {tokens[i].Text} は存在しません。");
                continue;
            }

            if (tokens[i].Text == "__apply" && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken && !declared.Contains(i) && !all.Any(f => f.Name == "__apply"))
            {
                int close = CloseOf(i + 1);

                if (close + 1 < tokens.Length && tokens[close + 1].Kind != ShaderSyntaxKind.OpenParenToken)
                {
                    // slangc は、-experimental-feature を指定しない場合は警告だけにする。
                    if (!isExperimental && !tokens.Any(t => t.Text == "__func_extension"))
                    {
                        continue;
                    }

                    report(tokens[i], "__apply(…) の結果は値として使用できません。__apply(f)(…) のように、直接呼び出してください。");
                }
                // 実験中の機能を有効にした場合は、微分する関数の __apply を slangc が作成する。
                else if (close == i + 3 && all.Any(f => f.Name == tokens[i + 2].Text && f.Parent is CompilationUnitSyntax && !(isExperimental && DifferentiabilityLevel(f) > 0)) && !applied.Contains(tokens[i + 2].Text)
                         && !tokens.Any(t => t.Text is "import" or "__include"))
                {
                    report(tokens[i], $"関数 '{tokens[i + 2].Text}' には __apply が存在しません。__func_extension __apply({tokens[i + 2].Text}) を宣言してください。");
                }

                continue;
            }

            if (tokens[i].Text != "__func_extension")
            {
                continue;
            }

            int at = ExtensionTarget(tokens, i);

            if (at + 2 >= tokens.Length)
            {
                continue;
            }

            ShaderSyntaxToken kind = tokens[at];

            if (kind.Text is "sizeof" or "__dispatch_kernel")
            {
                report(kind, $"__func_extension の対象に {kind.Text} は使用できません。fwd_diff・bwd_diff・__apply を使用できます。");
            }
            else if (kind.Text is "fwd_diff" or "bwd_diff" or "__apply" && tokens[at + 1].Kind == ShaderSyntaxKind.OpenParenToken)
            {
                if (tokens[at + 2].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    report(tokens[at + 2], $"{kind.Text} の対象の関数の名前を、括弧で囲めません。");
                }
                else if (kind.Text == "__apply" && CloseOf(CloseOf(at + 1) + 1) + 1 is var arrow && ReturnType(arrow) is { Length: > 0 } type && !IsApplyResult(type))
                {
                    report(type[0], "__apply の戻り値の型は、Tuple<元の関数の戻り値, 微分に渡す値> にしてください。");
                }
            }
        }

        int CloseOf(int open)
        {
            int depth = 0;

            for (int i = open; i < tokens.Length; i++)
            {
                depth += tokens[i].Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };

                if (depth == 0)
                {
                    return i;
                }
            }

            return tokens.Length;
        }

        ShaderSyntaxToken[] ReturnType(int at)
        {
            int start = at < tokens.Length && tokens[at].Text == "->" ? at + 1 : at + 1 < tokens.Length && tokens[at].Text == "-" && tokens[at + 1].Text == ">" ? at + 2 : tokens.Length;
            return [.. tokens.Skip(start).TakeWhile(t => t.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))];
        }

        // 別名などの特定できない型は、条件を満たすものとして扱う。
        static bool IsApplyResult(ShaderSyntaxToken[] type)
        {
            if (type[0].Text != "Tuple")
            {
                return type.Length != 1 || !(type[0].Text == "void" || DifferentiableType().IsMatch(type[0].Text) || PlainType().IsMatch(type[0].Text));
            }

            int depth = 0;
            int commas = 0;

            foreach (ShaderSyntaxToken token in type)
            {
                depth += token.Text switch { "<" => 1, ">" => -1, ">>" => -2, _ => 0 };
                commas += depth == 1 && token.Kind == ShaderSyntaxKind.CommaToken ? 1 : 0;
            }

            return commas == 1 || type.Any(t => t.Text is "expand" or "each");
        }
    }
}
