using System.Globalization;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

internal sealed partial class HlslTemplates
{
    /// <summary>呼び出しに当てはまる関数。</summary>
    /// <param name="Function">関数の宣言。</param>
    /// <param name="Bindings">関数の中の名前に対応する、テンプレートの引数。</param>
    /// <param name="IsSpecialized">明示的な特殊化 (<c>template&lt;&gt;</c>) が、この関数の代わりに使用される可能性があるか。</param>
    internal sealed record Selected(FunctionDeclarationSyntax Function, HlslTemplateBindings Bindings, bool IsSpecialized = false);

    /// <summary>関数の呼び出しを解決した結果。</summary>
    /// <param name="Function">当てはまる関数。1 つに決まらない場合は <see langword="null"/>。</param>
    /// <param name="Rejection">候補のどれにも当てはまらない場合、その理由。</param>
    /// <param name="UsesTemplate">候補にテンプレートの関数か、テンプレートの構造体のメソッドがあるか。</param>
    /// <param name="IsCountMismatch">すべての候補の仮引数の数が、実引数の数と一致しないか。</param>
    /// <param name="IsAmbiguous">可変個の仮引数を持つ関数と、別の関数のどちらにも当てはまり、1 つに決まらないか。</param>
    internal readonly record struct CallResult(Selected? Function, string? Rejection, bool UsesTemplate = false, bool IsCountMismatch = false, bool IsAmbiguous = false);

    /// <summary>テンプレートの引数を当てはめずに、呼び出し先を特定できるか、当てはまる関数が存在しないと判明しているか。</summary>
    internal bool IsResolved(InvocationExpressionSyntax call)
    {
        lock (_values)
        {
            return ResolveCall(call, HlslTemplateBindings.Empty) is { Function: not null } or { Rejection: not null };
        }
    }

    /// <summary>実引数と仮引数の型から、テンプレートの引数を推論する。</summary>
    private sealed class Deduction(TemplateDeclarationSyntax template, HlslTemplateBindings outer)
    {
        private readonly ImmutableArray<HlslTemplateParameter> _parameters = HlslTemplateParameter.Read(template);
        private readonly Dictionary<string, HlslTemplateArgument> _found = new(StringComparer.Ordinal);

        private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);

        /// <summary>一致しなかった理由と修正方法の説明。末尾の句点は含まない。</summary>
        public string? Mismatch { get; private set; }

        /// <summary>当てはめている実引数の位置。</summary>
        public int Position { get; set; }

        /// <summary>接尾辞のないリテラルの実引数の文字列を取得する手段。</summary>
        public Func<int, string?>? LiteralText { get; init; }

        public bool Has(string name) => _found.ContainsKey(name);

        public HlslTemplateArgument Found(string name) => _found[name];

        public void Set(string name, HlslTemplateArgument argument) => _found[name] = argument;

        /// <summary>すべての仮引数が決まった場合に、その対応を返す。</summary>
        public HlslTemplateBindings? Complete()
        {
            HlslTemplateBindings bindings = outer;

            foreach (HlslTemplateParameter parameter in _parameters)
            {
                if (!_found.TryGetValue(parameter.Name, out HlslTemplateArgument argument) || !argument.IsKnown)
                {
                    return null;
                }

                bindings = bindings.With(parameter.Name, argument);
            }

            return bindings;
        }

        /// <summary>引数の並びを、順に当てはめる。</summary>
        /// <returns>当てはまるか。特定できない場合は <see langword="null"/>。</returns>
        public bool? UnifyAll(ImmutableArray<HlslTemplateArgument> patterns, ImmutableArray<HlslTemplateArgument> arguments)
        {
            if (patterns.Length != arguments.Length)
            {
                return null;
            }

            bool? result = true;

            for (int i = 0; i < patterns.Length; i++)
            {
                switch (Unify(patterns[i], arguments[i]))
                {
                    case false:
                        return false;

                    case null:
                        result = null;
                        break;
                }
            }

            return result;
        }

        private bool? Unify(HlslTemplateArgument pattern, HlslTemplateArgument argument)
        {
            if (pattern.Placeholder is { } name)
            {
                return argument.Value is null ? null : Observe(name, argument);
            }

            if (pattern.Type is { } type)
            {
                return argument.Type is { } actual ? Unify(type, actual) : null;
            }

            return pattern.Value is { } expected && argument.Value is { } value ? expected.Number == value.Number || Fail($"{expected}", $"{value}") : null;
        }

        /// <summary>仮引数の型の書き方に、実引数の型を当てはめる。</summary>
        public bool? Unify(HlslTemplateType pattern, HlslTemplateType actual)
        {
            if (!pattern.Dimensions.IsEmpty)
            {
                if (pattern.Dimensions.Length > actual.Dimensions.Length)
                {
                    return Fail(pattern, actual);
                }

                // 長さの仮引数は、UnifyLengths が当てはめる。
                for (int i = 0; i < pattern.Dimensions.Length; i++)
                {
                    if (pattern.Dimensions[i] is { } length && actual.Dimensions[i] is { } count && length != count)
                    {
                        return Fail(pattern, actual);
                    }
                }

                return Unify(pattern with { Dimensions = [] }, actual with { Dimensions = actual.Dimensions[pattern.Dimensions.Length..] });
            }

            if (pattern.Placeholder is { } name)
            {
                return Observe(name, actual);
            }

            if (pattern.Name != actual.Name || actual.IsArray)
            {
                // 派生した構造体は、基底の構造体の仮引数にも当てはまる。
                return actual.Declaration is not null && !actual.IsArray && HasBase(actual) ? null : Fail(pattern, actual);
            }

            bool? result = UnifyAll(pattern.Arguments, actual.Arguments);
            return result == false ? Fail(pattern, actual) : result;
        }

        private static bool HasBase(HlslTemplateType type)
            => (type.Declaration as StructDeclarationSyntax ?? (type.Declaration as TemplateDeclarationSyntax)?.Declaration as StructDeclarationSyntax)?.BaseType is not null;

        private bool? Observe(string name, HlslTemplateArgument argument)
        {
            if (!argument.IsKnown)
            {
                return null;
            }

            if (_found.TryGetValue(name, out HlslTemplateArgument known))
            {
                if (known.Key == argument.Key)
                {
                    return true;
                }

                Mismatch ??= DescribeConflict(name, known, argument);
                return false;
            }

            _found.Add(name, argument);
            _positions.Add(name, Position);
            return true;
        }

        private string DescribeConflict(string name, HlslTemplateArgument known, HlslTemplateArgument argument)
        {
            if (!_positions.TryGetValue(name, out int position))
            {
                return $"第 {Position + 1} 引数から決まる {name} は {argument} ですが、{known} を指定しています";
            }

            string reason = position == Position
                ? $"第 {Position + 1} 引数から、テンプレートの引数 {name} が {known} と {argument} の 2 通りに決まります。"
                : $"テンプレートの引数 {name} が、第 {position + 1} 引数では {known}、第 {Position + 1} 引数では {argument} になり、一致しません。";
            bool first = known.Type == HlslTemplateValue.LiteralFloat || known.Type == HlslTemplateValue.LiteralInteger;
            string? literal = first ? LiteralText?.Invoke(position)
                : argument.Type == HlslTemplateValue.LiteralFloat || argument.Type == HlslTemplateValue.LiteralInteger ? LiteralText?.Invoke(Position) : null;

            // 型引数を先頭から書く場合にだけ、書き方の例を示せる。
            string written = _parameters[0].Name == name ? $"{NameOf(template.Declaration)}<{(first ? argument : known)}>(...) のように、テンプレートの引数を書いてください" : "テンプレートの引数を書いてください";

            return reason + (literal switch
            {
                null => $"実引数の型を同じにするか、{written}",
                _ when literal.Contains('.', StringComparison.Ordinal) => $"{literal} のように f の付かない小数は、float とは別の型として推論されます。{literal}f と書くか、{written}",
                _ => $"{literal} のように接尾辞の付かない整数は、int とは別の型として推論されます。{written}",
            });
        }

        private bool Fail(object expected, object actual)
        {
            Mismatch = $"第 {Position + 1} 引数の {actual} は、仮引数の {expected} の形と一致しません。仮引数の形に合う値を渡してください";
            return false;
        }
    }

    /// <summary>関数の呼び出しに当てはまる宣言を求める。</summary>
    /// <param name="call">呼び出し。</param>
    /// <param name="bindings">呼び出しを囲むテンプレートの引数。</param>
    /// <param name="depth">呼び出しと型を解決した深さ。</param>
    internal CallResult ResolveCall(InvocationExpressionSyntax call, HlslTemplateBindings bindings, int depth = 0)
    {
        if (depth > MaxDepth || Candidates(call, bindings, depth) is not { } candidates || candidates.Nodes.Count == 0 || !candidates.Nodes.All(AlwaysExists))
        {
            return default;
        }

        ShaderSyntaxToken name = NameOf(call.Target)!;

        if (_compilation.MayLackOverloadsOf(name.Text, call))
        {
            return default;
        }

        Reader? written = call.HasTypeArguments ? new Reader(this, call.TypeArgumentTokens, call, bindings, depth) : null;

        // 書いた引数そのものの誤りは、呼び出しの検査とは別に扱う。
        if (written is not null && (written.ReadList() is null || written.Problems.Count > 0))
        {
            return default;
        }

        List<(HlslTemplateArgument Argument, ShaderSyntaxToken At)> explicitArguments = written is null ? [] : new Reader(this, call.TypeArgumentTokens, call, bindings, depth).ReadList()!;
        ImmutableArray<ExpressionSyntax> arguments = call.ArgumentArray;
        HlslTemplateType?[] types;

        if (arguments.Any(a => MentionsPack(a, bindings)))
        {
            // g(vals...) は、当てはめた引数の数だけ実引数を渡す。g(f(vals)...) のような展開は扱わない。
            (ExpressionSyntax Expression, HlslTemplateType? Type)[]? expanded = Expand(arguments, bindings, depth + 1);

            if (expanded is null)
            {
                return default;
            }

            arguments = [.. expanded.Select(e => e.Expression)];
            types = [.. expanded.Select(e => e.Type)];
        }
        else
        {
            types = [.. arguments.Select(a => TypeOf(a, bindings, depth + 1))];
        }

        List<Selected> accepted = [];
        List<string> rejections = [];
        List<FunctionDeclarationSyntax> specializations = [];
        bool unknown = false;

        foreach (SyntaxNode node in candidates.Nodes)
        {
            TemplateDeclarationSyntax? template = node as TemplateDeclarationSyntax;
            FunctionDeclarationSyntax function = (FunctionDeclarationSyntax)(template?.Declaration ?? node);

            // 明示的な特殊化は候補にならず、元のテンプレートが選ばれた後で使用される。
            if (template is { ParameterTokens.IsEmpty: true })
            {
                specializations.Add(function);
                continue;
            }

            if (template is null && call.HasTypeArguments)
            {
                continue;
            }

            (bool? accepts, HlslTemplateBindings? bound, string? reason) = Try(function, template, candidates.Bindings, explicitArguments, name, arguments, types, bindings, depth);

            if (accepts == true && !accepted.Any(a => SameSignature(a.Function, function)))
            {
                accepted.Add(new Selected(function, bound!));
            }
            else if (accepts is null)
            {
                unknown = true;
            }
            else if (accepts == false)
            {
                rejections.Add(reason!);
            }
        }

        if (unknown)
        {
            return default;
        }

        // DXC は、可変個の仮引数を持つ関数とほかの関数の間に、優先順位を付けない。
        if (accepted.Count == 2 && accepted.Count(a => a.Function.ParameterList.Any(p => p.IsPack)) == 1
            && accepted.First(a => !a.Function.ParameterList.Any(p => p.IsPack)) is var other
            && other.Function.ParameterList.Count() == types.Length
            && other.Function.ParameterList.Zip(types).All(p => p.Second is { } actual && DeclaredType(p.First, other.Bindings, depth + 1) is { } expected && (expected.Key == actual.Key || "literal " + expected.Key == actual.Key)))
        {
            return new CallResult(null, null, IsAmbiguous: true);
        }

        return accepted.Count == 1 ? new CallResult(accepted[0] with { IsSpecialized = specializations.Any(s => MayReplace(s, accepted[0])) }, null)
            : accepted.Count == 0 && rejections.Count > 0 ? new CallResult(null, DescribeRejections([.. rejections.Distinct()]), candidates.Nodes.Any(n => n.Ancestors().Prepend(n).Any(a => a is TemplateDeclarationSyntax)),
                candidates.Nodes.All(n => ((n as TemplateDeclarationSyntax)?.Declaration ?? n) is FunctionDeclarationSyntax f && !f.ParameterList.Any(p => p.IsPack) && !CallCompatibility.AcceptsArgumentCount(f.ParameterList, arguments.Length)))
            : default;
    }

    /// <summary>明示的な特殊化が、選ばれた関数の引数に当てはまる可能性があるか。</summary>
    private bool MayReplace(FunctionDeclarationSyntax specialization, Selected selected)
    {
        if (selected.Function.Parent is not TemplateDeclarationSyntax template || specialization.ParameterList.Count() != selected.Function.ParameterList.Count())
        {
            return false;
        }

        if (!specialization.SpecializationTokens.IsEmpty)
        {
            return new Reader(this, specialization.SpecializationTokens, specialization, HlslTemplateBindings.Empty, 0).ReadSpecialization() is not { } written
                   || HlslTemplateParameter.Read(template).Zip(written).All(p => !p.Second.IsKnown || !selected.Bindings.Values.TryGetValue(p.First.Name, out HlslTemplateArgument bound) || bound.Key == p.Second.Key);
        }

        return specialization.ParameterList.Zip(selected.Function.ParameterList).All(p =>
            DeclaredType(p.First, HlslTemplateBindings.Empty, 0) is not { IsKnown: true } own || DeclaredType(p.Second, selected.Bindings, 0) is not { IsKnown: true } general || own.Key == general.Key);
    }

    /// <summary>候補ごとの、当てはまらない理由。長くならないように 3 つまで書く。</summary>
    private static string DescribeRejections(ImmutableArray<string> reasons)
        => string.Join("。", reasons.Take(3)) + (reasons.Length > 3 ? $"。ほかに {reasons.Length - 3} 個の候補も当てはまりません" : string.Empty);

    /// <summary>同じ関数の宣言と定義か。</summary>
    private static bool SameSignature(FunctionDeclarationSyntax first, FunctionDeclarationSyntax second)
        => (first.Body is null || second.Body is null)
           && first.ReturnType.ToString() == second.ReturnType.ToString()
           && first.ParameterList.Select(p => p.Type.ToString()).SequenceEqual(second.ParameterList.Select(p => p.Type.ToString()));

    private static ShaderSyntaxToken? NameOf(ExpressionSyntax target) => target switch
    {
        IdentifierExpressionSyntax identifier => identifier.Identifier,
        MemberAccessExpressionSyntax member => member.NameToken,
        _ => null,
    };

    /// <summary>呼び出しの候補になる、同じ名前の関数を返す。</summary>
    /// <returns>候補を特定できない場合は <see langword="null"/>。</returns>
    private (IReadOnlyList<SyntaxNode> Nodes, HlslTemplateBindings Bindings)? Candidates(InvocationExpressionSyntax call, HlslTemplateBindings bindings, int depth)
    {
        switch (call.Target)
        {
            case IdentifierExpressionSyntax { Name: var name }:
                // 組み込み関数も候補になるため、同じ名前の関数は調べない。
                if (_compilation.TypeSystem.IsKnownFunction(name, _program.Tree) || Lookup(name, call, bindings) is not { Argument: null } found || !AreFunctions(found.Nodes))
                {
                    return null;
                }

                // 実引数の型を宣言した名前空間の関数も候補になる。
                IEnumerable<SyntaxNode> associated = found.Nodes.Any(n => n.Ancestors().Any(a => a is StructDeclarationSyntax))
                    ? []
                    : call.ArgumentExpressions.Select(a => TypeOf(a, bindings, depth + 1)).Where(t => t?.Declaration is not null)
                        .SelectMany(t => FindIn(PathOf(t!.Declaration!), name, [])).Where(n => AreFunctions([n]));
                return ([.. found.Nodes.Concat(associated).Distinct()], found.Bindings);

            // 名前空間の関数と、静的なメソッド。
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } member:
                if (new Reader(this, TokensOf(member.Target), call, bindings, depth).ReadWholeType() is { } type)
                {
                    return Methods(type, member.Name);
                }

                return SpaceNamed(member.Target, call, bindings) is { } path && FindIn(path, member.Name, []) is { Count: > 0 } functions && AreFunctions(functions)
                    ? (functions, HlslTemplateBindings.Empty)
                    : null;

            case MemberAccessExpressionSyntax member when TypeOf(member.Target, bindings, depth + 1) is { } receiver:
                return Methods(receiver, member.Name);

            default:
                return null;
        }

        (IReadOnlyList<SyntaxNode>, HlslTemplateBindings)? Methods(HlslTemplateType type, string name)
            => InstanceOf(type) is { } instance && MemberOf(instance.Structure, instance.Bindings, name, 0) is { Argument: null, IsMissing: false } methods && AreFunctions(methods.Nodes)
                ? (methods.Nodes, methods.Bindings)
                : null;

        static bool AreFunctions(IReadOnlyList<SyntaxNode> nodes)
            => nodes.Count > 0 && nodes.All(n => n is FunctionDeclarationSyntax { IsOperator: false } or TemplateDeclarationSyntax { Declaration: FunctionDeclarationSyntax { IsOperator: false } });
    }

    /// <summary>名前空間を表す式の、修飾した名前。</summary>
    private string? SpaceNamed(ExpressionSyntax expression, SyntaxNode at, HlslTemplateBindings bindings)
    {
        switch (expression)
        {
            case IdentifierExpressionSyntax identifier:
                return Lookup(identifier.Name, at, bindings) is { Argument: null, Nodes: [NamespaceDeclarationSyntax space, ..] }
                    ? string.Join("::", new[] { PathOf(space), space.Name }.Where(p => p.Length > 0))
                    : null;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } member when SpaceNamed(member.Target, at, bindings) is { } outer:
                return _namespaces.ContainsKey($"{outer}::{member.Name}") ? $"{outer}::{member.Name}" : null;

            default:
                return null;
        }
    }

    /// <summary>式が、可変個の仮引数を使用するか。</summary>
    private bool MentionsPack(ExpressionSyntax expression, HlslTemplateBindings bindings)
        => expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => PackNamed(i, bindings) is not null);

    private ParameterSyntax? PackNamed(IdentifierExpressionSyntax identifier, HlslTemplateBindings bindings)
        => Lookup(identifier.Name, identifier, bindings) is { Argument: null, Nodes: [ParameterSyntax { IsPack: true } pack] } ? pack : null;

    /// <summary>式の並びの、可変個の仮引数を展開する。展開した要素の型を特定できない場合は <see langword="null"/>。</summary>
    private (ExpressionSyntax Expression, HlslTemplateType? Type)[]? Expand(IEnumerable<ExpressionSyntax> expressions, HlslTemplateBindings bindings, int depth)
    {
        List<(ExpressionSyntax, HlslTemplateType?)> expanded = [];

        foreach (ExpressionSyntax expression in expressions)
        {
            if (!MentionsPack(expression, bindings))
            {
                expanded.Add((expression, TypeOf(expression, bindings, depth)));
            }
            else if (expression is IdentifierExpressionSyntax identifier && PackNamed(identifier, bindings) is { } pack && PackOf(pack, bindings) is { } types)
            {
                expanded.AddRange(types.Select(t => (expression, t.Type)));
            }
            else
            {
                return null;
            }
        }

        return [.. expanded];
    }

    /// <summary>可変個の仮引数 (<c>Ts... values</c>) に当てはめた型。</summary>
    private static ImmutableArray<HlslTemplateArgument>? PackOf(ParameterSyntax parameter, HlslTemplateBindings bindings)
        => TokensOf(parameter.Type) is [{ } name] && parameter.ArrayRankTokens.IsDefaultOrEmpty && bindings.Values.TryGetValue(name.Text, out HlslTemplateArgument bound) && !bound.Pack.IsDefault ? bound.Pack : null;

    /// <summary>可変個の仮引数を、実引数 1 つずつの仮引数に展開する。</summary>
    /// <param name="parameters">関数の仮引数。</param>
    /// <param name="own">関数のテンプレートの、可変個の仮引数の名前。</param>
    /// <param name="written">その仮引数に書いた引数。</param>
    /// <param name="types">実引数の型。</param>
    /// <param name="outer">関数を囲む構造体のテンプレートの引数。</param>
    /// <returns>展開した仮引数と型、テンプレートの仮引数に当てはめた引数。特定できない場合は <see langword="null"/>。</returns>
    private static (ParameterSyntax[] Parameters, HlslTemplateType?[] Types, ImmutableArray<HlslTemplateArgument> Pack)? ExpandParameters(
        ParameterSyntax[] parameters, string? own, ImmutableArray<HlslTemplateArgument> written, HlslTemplateType?[] types, HlslTemplateBindings outer)
    {
        List<(ParameterSyntax Parameter, HlslTemplateType? Type)> expanded = [];
        ImmutableArray<HlslTemplateArgument>? found = own is null ? [] : null;

        for (int i = 0; i < parameters.Length; i++)
        {
            ParameterSyntax parameter = parameters[i];

            if (!parameter.IsPack)
            {
                // Holder<Ts...> のような型は、当てはめた型を特定できない。
                if (own is not null && TokensOf(parameter.Type).Any(t => t.Text == own))
                {
                    return null;
                }

                expanded.Add((parameter, null));
            }
            else if (PackOf(parameter, outer) is { } fixedTypes)
            {
                expanded.AddRange(fixedTypes.Select(t => (parameter, t.Type)));
            }
            else if (own is not null && i == parameters.Length - 1 && TokensOf(parameter.Type) is [{ } name] && name.Text == own && parameter.ArrayRankTokens.IsDefaultOrEmpty)
            {
                HlslTemplateType?[] deduced = [.. types.Skip(expanded.Count + written.Length)];

                if (deduced.Any(t => t is not { IsKnown: true }))
                {
                    return null;
                }

                found = [.. written, .. deduced.Select(t => new HlslTemplateArgument(t))];
                expanded.AddRange(found.Value.Select(t => (parameter, t.Type)));
            }
            else
            {
                return null;
            }
        }

        return found is { } pack ? ([.. expanded.Select(e => e.Parameter)], [.. expanded.Select(e => e.Type)], pack) : null;
    }

    /// <summary>候補の関数 1 つに、呼び出しが当てはまるかを判定する。</summary>
    /// <returns>当てはまるか (特定できない場合は <see langword="null"/>)、決まった引数、当てはまらない理由。</returns>
    private (bool? Accepts, HlslTemplateBindings? Bindings, string? Reason) Try(
        FunctionDeclarationSyntax function,
        TemplateDeclarationSyntax? template,
        HlslTemplateBindings outer,
        List<(HlslTemplateArgument Argument, ShaderSyntaxToken At)> written,
        ShaderSyntaxToken name,
        ImmutableArray<ExpressionSyntax> arguments,
        HlslTemplateType?[] types,
        HlslTemplateBindings caller,
        int depth)
    {
        ParameterSyntax[] parameters = [.. function.ParameterList];
        HlslTemplateParameter? own = template is null ? null : HlslTemplateParameter.Read(template).FirstOrDefault(p => p.IsPack);
        HlslTemplateType?[] expandedTypes = new HlslTemplateType?[parameters.Length];
        ImmutableArray<HlslTemplateArgument> pack = [];

        if (own is not null || parameters.Any(p => p.IsPack))
        {
            // 最後の可変個の仮引数は、残りの実引数をすべて受け取る。
            if (parameters is [.., { IsPack: true } last] && last.ModifierTokens.Any(m => m.Text is "out" or "inout")
                && arguments.Skip(parameters.Length - 1).ToList().FindIndex(a => IsTemporary(a, isTemplate: true)) is >= 0 and var temporary)
            {
                return (false, null, $"第 {parameters.Length + temporary} 引数は out か inout なので、代入できる値を渡してください");
            }

            int fixedCount = own is null ? written.Count : HlslTemplateParameter.Read(template!).Length - 1;

            if (ExpandParameters(parameters, own?.Name, [.. written.Skip(fixedCount).Select(w => w.Argument)], types, outer) is not { } expanded)
            {
                return (null, null, null);
            }

            (parameters, expandedTypes, pack) = expanded;
        }

        if (arguments.Length > parameters.Length || parameters.Skip(arguments.Length).Any(p => p.DefaultValue is null))
        {
            return (false, null, $"実引数は {arguments.Length} 個ですが、仮引数は {parameters.Length} 個です");
        }

        for (int i = 0; i < arguments.Length; i++)
        {
            if (IsGroupShared(parameters[i]) && !MayBeGroupShared(arguments[i], caller))
            {
                return (false, null, $"第 {i + 1} 引数には、groupshared の変数を渡してください");
            }
        }

        HlslTemplateBindings bindings = outer;
        bool unknown = false;

        if (template is not null)
        {
            List<Problem> problems = [];

            if (Bind(template, written, name, outer, problems, depth, partial: true) is null)
            {
                return problems is [{ Message: var message }, ..] ? (false, null, message) : (null, null, null);
            }

            HlslTemplateBindings pattern = Placeholders(template, outer);
            Deduction deduction = new(template, outer) { LiteralText = i => arguments[i] is LiteralExpressionSyntax literal ? literal.Token.Text : null };
            ImmutableArray<HlslTemplateParameter> declared = HlslTemplateParameter.Read(template);

            for (int i = 0; i < Math.Min(written.Count, declared.Count(p => !p.IsPack)); i++)
            {
                if (!written[i].Argument.IsKnown)
                {
                    return (null, null, null);
                }

                deduction.Set(declared[i].Name, written[i].Argument);
                pattern = pattern.With(declared[i].Name, written[i].Argument);
            }

            // まだ決まっていない仮引数を含む型に、実引数の型を当てはめる。
            HashSet<string> open = [.. declared.Skip(written.Count).Where(p => !p.IsPack).Select(p => p.Name)];
            HashSet<string> undecided = new(StringComparer.Ordinal);

            for (int i = 0; i < arguments.Length; i++)
            {
                string[] mentioned = [.. TokensOf(parameters[i].Type).Concat(parameters[i].ArrayRankTokens).Select(t => t.Text).Where(open.Contains).Distinct()];

                if (mentioned.Length == 0)
                {
                    continue;
                }

                HlslTemplateType? expected = new Reader(this, TokensOf(parameters[i].Type), parameters[i], pattern, depth + 1).ReadWholeType();
                deduction.Position = i;
                bool? matches = expected is null || types[i] is not { } actual ? null : UnifyParameter(expected, parameters[i], actual);

                if (matches == false)
                {
                    return (false, null, deduction.Mismatch);
                }

                if (matches is null)
                {
                    undecided.UnionWith(mentioned);
                }
            }

            foreach (HlslTemplateParameter parameter in declared)
            {
                if (parameter.IsPack)
                {
                    bindings = bindings.With(parameter.Name, new HlslTemplateArgument(null) { Pack = pack });
                    continue;
                }

                if (deduction.Has(parameter.Name))
                {
                    HlslTemplateArgument found = deduction.Found(parameter.Name);
                    HlslTemplateType? type = parameter.IsType || found.Value is null ? null : new Reader(this, parameter.ValueType, template, bindings, depth + 1).ReadWholeType();
                    bindings = bindings.With(parameter.Name, type is not null ? found.Value!.Value.ConvertTo(type) : found);
                    continue;
                }

                if (undecided.Contains(parameter.Name))
                {
                    return (null, null, null);
                }

                if (parameter.Default.IsEmpty)
                {
                    return (false, null, $"テンプレートの引数 {parameter.Name} を、実引数から決められません");
                }

                Reader reader = new(this, parameter.Default, template, bindings, depth + 1);
                HlslTemplateArgument initial = parameter.IsType
                    ? new HlslTemplateArgument(reader.ReadWholeType())
                    : reader.ReadWholeValue() is { } value && new Reader(this, parameter.ValueType, template, bindings, depth + 1).ReadWholeType() is { } valueType ? value.ConvertTo(valueType) : default(HlslTemplateArgument);

                if (!initial.IsKnown)
                {
                    return (null, null, null);
                }

                bindings = bindings.With(parameter.Name, initial);
            }

            // 引数を当てはめた戻り値の型が存在しない関数は、候補から外れる (enable_if)。
            Reader returned = new(this, TokensOf(function.ReturnType), function, bindings, depth + 1);

            if (returned.ReadWholeType() is null && !(own is not null && TokensOf(function.ReturnType).Any(t => t.Text == own.Name)))
            {
                // リテラルから決まった型は、特殊化の選択では float や int として扱われる。
                if (returned.Problems.Count > 0 && bindings.Values.Values.Any(v => v.Type?.Name.StartsWith("literal", StringComparison.Ordinal) == true))
                {
                    return (null, null, null);
                }

                if (returned.Problems.Count > 0)
                {
                    return (false, null, $"{DescribeBindings(template, bindings)} では、戻り値の型が存在しません");
                }
            }

            bool? UnifyParameter(HlslTemplateType expected, ParameterSyntax parameter, HlslTemplateType actual)
            {
                ImmutableArray<ShaderSyntaxToken> ranks = parameter.ArrayRankTokens;

                if (ranks.IsDefaultOrEmpty)
                {
                    return deduction.Unify(expected, actual);
                }

                // T x[N] の N は、配列の長さから決まる。
                if (ranks is not [_, { } length, _] || actual.IsKnown is false)
                {
                    return actual.IsArray || !actual.IsKnown ? null : deduction.Unify(expected with { Dimensions = [null] }, actual);
                }

                bool open = pattern.Values.TryGetValue(length.Text, out HlslTemplateArgument size) && size.Placeholder is not null;

                if (deduction.Unify(expected with { Dimensions = [null] }, actual) is not true and var element)
                {
                    return element;
                }

                return open ? deduction.UnifyAll([size], [new HlslTemplateValue(actual.Dimensions[0]!.Value, HlslTemplateValue.Integer)]) : true;
            }
        }

        for (int i = 0; i < arguments.Length; i++)
        {
            List<Problem> problems = [];
            HlslTemplateType? expected = parameters[i].IsPack ? expandedTypes[i] : Declared(parameters[i].Type, parameters[i].ArrayRankTokens, parameters[i], bindings, depth + 1, problems);

            if (expected is null && template is not null && problems.Count > 0)
            {
                return (false, null, $"{DescribeBindings(template, bindings)} では、第 {i + 1} 引数の型が存在しません");
            }

            if (parameters[i].ModifierTokens.Any(m => m.Text is "out" or "inout") && (IsTemporary(arguments[i], template is not null) || new HlslWriteTarget(_compilation, _program).Describe(arguments[i], operand: null) is { } problem && problem.Rejecting.HasFlag(HlslCompilerSet.Dxc)))
            {
                return (false, null, $"第 {i + 1} 引数は out か inout なので、代入できる値を渡してください");
            }

            // groupshared の仮引数は変数そのものを参照するため、型を変換できない。
            if (IsGroupShared(parameters[i]) && expected is { IsKnown: true } && types[i] is { IsKnown: true } shared && shared.Key != expected.Key)
            {
                return (false, null, $"第 {i + 1} 引数の {shared} は、groupshared {expected} と同じ型ではありません");
            }

            switch (expected is null || types[i] is not { } actual ? null : IsConvertible(actual, expected))
            {
                case false:
                    return (false, null, $"第 {i + 1} 引数の {types[i]} は、{expected} へ変換できません");

                case null:
                    unknown = true;
                    break;
            }
        }

        return unknown ? (null, null, null) : (true, bindings, null);
    }

    private static bool IsGroupShared(ParameterSyntax parameter) => parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text == "groupshared");

    /// <summary>groupshared の変数か、そのフィールドを指す式か。特定できない場合も <see langword="true"/>。</summary>
    /// <remarks>配列の要素とベクトルの成分は、変数が groupshared でも渡せない。</remarks>
    private bool MayBeGroupShared(ExpressionSyntax expression, HlslTemplateBindings bindings) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => MayBeGroupShared(parenthesized.Expression, bindings),
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member => MayBeGroupShared(member.Target, bindings),
        IdentifierExpressionSyntax identifier when Lookup(identifier.Name, expression, bindings) is { Argument: null, Nodes: [{ } declaration] } => declaration switch
        {
            ParameterSyntax parameter => IsGroupShared(parameter),
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variables } => variables.HasModifier("groupshared") || variables.Type.ModifierTokens.Any(m => m.Text == "groupshared"),
            _ => true,
        },
        IdentifierExpressionSyntax => true,
        _ => false,
    };

    private static bool IsTemporary(ExpressionSyntax expression, bool isTemplate) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsTemporary(parenthesized.Expression, isTemplate),
        CastExpressionSyntax => isTemplate,
        LiteralExpressionSyntax or BinaryExpressionSyntax or InvocationExpressionSyntax or ConditionalExpressionSyntax => true,
        _ => false,
    };

    private static string DescribeBindings(TemplateDeclarationSyntax template, HlslTemplateBindings bindings)
        => string.Join(", ", template.ParameterNames.Where(bindings.Values.ContainsKey).Select(n => $"{n} = {bindings.Values[n]}"));

    /// <summary>値を、暗黙に変換できるか。</summary>
    /// <returns>変換できるか。特定できない場合は <see langword="null"/>。</returns>
    internal bool? IsConvertible(HlslTemplateType source, HlslTemplateType target)
    {
        if (source.Key == target.Key)
        {
            return true;
        }

        if (ShapeOf(source) is { } s && ShapeOf(target) is { } t)
        {
            // スカラーは、どの形にも複製される。成分を減らす変換は、行と列のどちらも増やさない場合だけできる。
            return (s is (1, 1) || (source.Name == target.Name && t.Rows <= s.Rows && t.Columns <= s.Columns)) ? true
                : source.Name == target.Name ? false
                : t is (1, 1) ? (source.Name == "matrix" ? null : true)
                : source.Name == "matrix" || target.Name == "matrix" ? (s.Rows * s.Columns < t.Rows * t.Columns || (s.Rows > 1 && s.Columns > 1 && target.Name == "vector" && s.Rows * s.Columns != t.Columns) ? false : null)
                : null;
        }

        if (!source.IsKnown || !target.IsKnown)
        {
            return source.Name != target.Name && Category(source) is { } a && Category(target) is { } b && a != b ? false : null;
        }

        return (Category(source), Category(target)) switch
        {
            (null, _) or (_, null) => null,
            ("enum", "number") => true,
            ("number", "enum") => null,
            ("struct", "struct") => source.IsArray || target.IsArray || HasBase(source) ? null : false,
            ("array", "array") => ShapeOf(source with { Dimensions = [] }) is not null && ShapeOf(target with { Dimensions = [] }) is not null ? false : null,
            ("object", "object") => source.Name != target.Name ? false : source.Name == "__builtin_LinAlgMatrix" ? false : null,
            var (first, second) => first != second ? false : null,
        };

        static string? Category(HlslTemplateType type)
            => type.IsArray ? "array"
                : type.Declaration is EnumDeclarationSyntax ? "enum"
                : type.Declaration is not null ? "struct"
                : ShapeOf(type) is not null ? "number"
                : ResourceElementTypeAnalyzer.IsResource(type.Name) || type.Name is "ConstantBuffer" or "TextureBuffer" or "RaytracingAccelerationStructure" or "__builtin_LinAlgMatrix" ? "object"
                : null;

        static bool HasBase(HlslTemplateType type)
            => (type.Declaration as StructDeclarationSyntax ?? (type.Declaration as TemplateDeclarationSyntax)?.Declaration as StructDeclarationSyntax)?.BaseType is not null;
    }

    private static readonly HashSet<string> Scalars = new(StringComparer.Ordinal)
    {
        "bool", "int", "uint", "float", "half", "double", "int16_t", "uint16_t", "int64_t", "uint64_t", "min16float", "min10float", "min16int", "min12int", "min16uint",
        "uint8_t4_packed", "int8_t4_packed", "literal int", "literal float",
    };

    /// <summary>数値の型の、行と列の数。数値でない型では <see langword="null"/>。</summary>
    private static (int Rows, int Columns)? ShapeOf(HlslTemplateType type) => type switch
    {
        { IsArray: true } => null,
        { Name: "vector", Arguments: [{ Type: { } element }, { Value: { } count }] } when Scalars.Contains(element.Name) => (1, (int)count.Number),
        { Name: "matrix", Arguments: [{ Type: { } element }, { Value: { } rows }, { Value: { } columns }] } when Scalars.Contains(element.Name) => ((int)rows.Number, (int)columns.Number),
        _ => Scalars.Contains(type.Name) ? (1, 1) : null,
    };

    /// <summary>式の値の型を求める。</summary>
    /// <returns>型。特定できない場合は <see langword="null"/>。</returns>
    internal HlslTemplateType? TypeOf(ExpressionSyntax expression, HlslTemplateBindings bindings, int depth = 0)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return TypeOf(parenthesized.Expression, bindings, depth + 1);

            case CastExpressionSyntax cast:
                return new Reader(this, TokensOf(cast.Type), expression, bindings, depth + 1).ReadWholeType();

            case LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } literal:
                return ShaderLiteral.GetTypeName(literal.Token) is not { } type ? null
                    : ShaderLiteral.GetSuffix(literal.Token).Length > 0 ? Numeric(type)
                    : _hasTypedLiterals ? TypedLiteral(literal, type)
                    : type == "float" ? HlslTemplateValue.LiteralFloat
                    : type == "int" ? HlslTemplateValue.LiteralInteger
                    : null;

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "+" or "-" } unary:
                return TypeOf(unary.Operand, bindings, depth + 1);

            case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment:
                return TypeOf(assignment.Left, bindings, depth + 1);

            // 接尾辞のないリテラルだけの演算の値も、リテラルとして扱われる。
            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" } binary when IsLiteralOperation(binary.Left) && IsLiteralOperation(binary.Right):
                return TypeOf(binary.Left, bindings, depth + 1) is { } first && TypeOf(binary.Right, bindings, depth + 1) is { } second
                    ? first.Name.EndsWith("float", StringComparison.Ordinal) ? first : second
                    : null;

            // 同じ型どうしか、接尾辞のないリテラルとの演算の値は、元の型になる。
            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" } binary when TypeOf(binary.Left, bindings, depth + 1) is { } left && TypeOf(binary.Right, bindings, depth + 1) is { } right:
                return Combine(left, right) ?? Combine(right, left);

            case ConditionalExpressionSyntax conditional when IsLiteralOperation(conditional.WhenTrue) && IsLiteralOperation(conditional.WhenFalse):
                return TypeOf(conditional.WhenTrue, bindings, depth + 1) is { } chosen && chosen.Key == TypeOf(conditional.WhenFalse, bindings, depth + 1)?.Key ? chosen : null;

            case IdentifierExpressionSyntax identifier when Lookup(identifier.Name, expression, bindings) is { } named:
                return named is { Argument: null, Nodes: [{ } declaration] } && AlwaysExists(declaration) ? DeclaredType(declaration, named.Bindings, depth) : named.Argument?.Value?.Type;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken }:
                return new Reader(this, TokensOf(expression), expression, bindings, depth + 1).ReadWholeValue()?.Type;

            case MemberAccessExpressionSyntax member:
                if (TypeOf(member.Target, bindings, depth + 1) is not { IsArray: false } target)
                {
                    return null;
                }

                if (target is { Name: "ConstantBuffer" or "TextureBuffer", Declaration: null, Arguments: [{ Type: { } content }] })
                {
                    target = content;
                }

                if (ShapeOf(target) is { } shape)
                {
                    HlslTemplateType element = target.Name is "vector" or "matrix" ? target.Arguments[0].Type! : target;
                    int count = member.Name.StartsWith('_') ? member.Name.Count(c => c == '_') : member.Name.Length;
                    return target.Name.StartsWith("literal", StringComparison.Ordinal) || shape is (> 1, _) && !member.Name.StartsWith('_') ? null : count == 1 ? element : Vector(element, count);
                }

                return InstanceOf(target) is { } instance && MemberOf(instance.Structure, instance.Bindings, member.Name, 0) is { Argument: null, Nodes: [VariableDeclaratorSyntax field] } found && AlwaysExists(field)
                    ? DeclaredType(field, found.Bindings, depth)
                    : null;

            case ElementAccessExpressionSyntax element:
                return TypeOf(element.Target, bindings, depth + 1) switch
                {
                    { IsArray: true } array => array with { Dimensions = array.Dimensions.RemoveAt(0) },
                    { Name: "vector", Arguments: [{ Type: { } component }, _] } => component,
                    { Name: "matrix", Arguments: [{ Type: { } component }, _, { Value: { } columns }] } => Vector(component, (int)columns.Number),
                    { Name: "StructuredBuffer" or "RWStructuredBuffer" or "Buffer" or "RWBuffer" or "Texture2D" or "RWTexture2D", Arguments: [{ Type: { } component }] } => component,
                    _ => null,
                };

            case InvocationExpressionSyntax call:
                if (call.Target is IdentifierExpressionSyntax or GenericNameExpressionSyntax)
                {
                    ImmutableArray<ShaderSyntaxToken> created = [.. TokensOf(call.Target), .. call.OpenAngle is { } open ? [open, .. call.TypeArgumentTokens, call.CloseAngle!] : ImmutableArray<ShaderSyntaxToken>.Empty];

                    if (new Reader(this, created, expression, bindings, depth + 1).ReadWholeType() is { } constructed)
                    {
                        return constructed;
                    }
                }

                if (ResolveCall(call, bindings, depth + 1).Function is { } function)
                {
                    return new Reader(this, TokensOf(function.Function.ReturnType), function.Function, function.Bindings, depth + 1).ReadWholeType();
                }

                // ByteAddressBuffer の Load<T> は、書いた型の値を返す。
                if (call is { HasTypeArguments: true, Target: MemberAccessExpressionSyntax { Name: "Load" } load } && TypeOf(load.Target, bindings, depth + 1) is { Name: "ByteAddressBuffer" or "RWByteAddressBuffer" })
                {
                    return new Reader(this, call.TypeArgumentTokens, expression, bindings, depth + 1).ReadWholeType();
                }

                // 引数と同じ型の値を返す組み込み関数。
                if (call is { TargetName: { } intrinsic, HasTypeArguments: false } && HlslIntrinsics.GetResultShape(intrinsic) == IntrinsicResultRule.SameAsArguments && _compilation.GetFunctionDeclarations(intrinsic, _program).IsDefaultOrEmpty
                    && call.ArgumentExpressions.ToArray() is [{ } argument] && TypeOf(argument, bindings, depth + 1) is { } source && IsFloating(source))
                {
                    return source;
                }

                return Fallback();

            default:
                return Fallback();
        }

        static bool IsFloating(HlslTemplateType type)
            => ShapeOf(type) is not null && (type.Name is "vector" or "matrix" ? type.Arguments[0].Type!.Name : type.Name) is "float" or "half" or "double" or "min16float" or "min10float" or "float16_t";

        static HlslTemplateType? Combine(HlslTemplateType type, HlslTemplateType other)
            => ShapeOf(type) is not null && (type.Name is "vector" or "matrix" ? type.Arguments[0].Type!.Name : type.Name) is not ("bool" or "literal int" or "literal float")
                && (type.Key == other.Key || other.Name == "literal int" || (other.Name == "literal float" && IsFloating(type))) ? type : null;

        // テンプレートに関わらない式の型は、通常の型の評価で求める。
        HlslTemplateType? Fallback()
        {
            if (bindings.Values.Count > 0 || expression.DescendantNodesAndSelf().All(n => n is not IdentifierExpressionSyntax)
                || expression.Ancestors().Any(a => a is TemplateDeclarationSyntax) || _types.TypeOf(expression) is not { } value)
            {
                return null;
            }

            return Numeric(value.Name) is { } numeric && value.Name != "vector" ? numeric with { Dimensions = value.Dimensions } : null;
        }
    }

    /// <summary>接尾辞のないリテラルか、リテラルだけの演算か。</summary>
    private static bool IsLiteralOperation(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsLiteralOperation(parenthesized.Expression),
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "+" or "-" } unary => IsLiteralOperation(unary.Operand),
        BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" } binary => IsLiteralOperation(binary.Left) && IsLiteralOperation(binary.Right),
        LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.NumericLiteralToken } token } => ShaderLiteral.GetSuffix(token).Length == 0,
        _ => false,
    };

    /// <summary>HLSL 202x の、接尾辞のないリテラルの型。値を表せる最初の型になる。</summary>
    private HlslTemplateType? TypedLiteral(LiteralExpressionSyntax literal, string type)
    {
        if (type == "float")
        {
            return HlslTemplateType.Of("float");
        }

        bool hexadecimal = literal.Token.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return type != "int" || _binder.GetLiteralValues(literal.Token, literal) is not [{ Value: >= 0 and var value }] ? null
            : HlslTemplateType.Of(value <= int.MaxValue ? "int" : hexadecimal && value <= uint.MaxValue ? "uint" : "int64_t");
    }

    /// <summary>変数・仮引数・列挙子の型。</summary>
    private HlslTemplateType? DeclaredType(SyntaxNode declaration, HlslTemplateBindings bindings, int depth)
    {
        switch (declaration)
        {
            case ParameterSyntax parameter:
                return Declared(parameter.Type, parameter.ArrayRankTokens, parameter, bindings, depth + 1);

            case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variables } variable:
                if (variables.Type.NameToken.Text is "auto" or "var")
                {
                    return null;
                }

                return Declared(variables.Type, variable.ArrayRankTokens, variables, bindings, depth + 1);

            case EnumMemberSyntax { Parent: EnumDeclarationSyntax enumeration }:
                return EnumType(enumeration, bindings);

            default:
                return null;
        }
    }
}
