using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Semantics;

/// <summary>関数から呼ばれる関数をたどる。</summary>
public sealed partial class ShaderCompilation
{
    /// <summary>木ごとの、エントリポイントから届く関数 (<see cref="GetReachableFunctions"/>)。</summary>
    private Dictionary<AnalyzedProgram, FrozenSet<FunctionDeclarationSyntax>?>? _reachableFunctions;

    /// <summary>木ごとの、メソッドの名前と、名前空間の関数。</summary>
    private Dictionary<AnalyzedProgram, (HashSet<string> Methods, ILookup<string, FunctionDeclarationSyntax> Scoped)>? _memberFunctions;

    /// <summary>関数から呼ばれる関数を、呼び出しをたどって列挙する。</summary>
    /// <param name="function">たどり始める関数。</param>
    /// <param name="program">関数のある木。</param>
    /// <param name="maxDepth">たどる深さの上限。<paramref name="function"/> が直接呼ぶ関数が 1。</param>
    /// <returns>
    /// 呼ばれる関数と、その呼び出し、そこへ至る構成、深さ。同じ関数は最初に (浅いところで) 見つけた 1 件だけを返す。<paramref name="function"/> 自身は含まない。
    /// </returns>
    /// <remarks>
    /// <para>
    /// 呼び出しは <see cref="ResolveCall"/> で解決する。HLSL では、構造体のメソッドと名前空間の関数もたどる。多重定義が 1 つに決まらなければ、名前と引数の個数の合う候補をすべてたどる
    /// (届くかもしれない関数を落とさないため)。組み込み関数と、宣言の見つからない呼び出しはたどらない。
    /// </para>
    /// <para>
    /// 構成 (<see cref="CalledFunction.When"/>) は、たどった呼び出しのそれぞれの位置の条件と、呼ばれる関数の宣言の条件の積である。
    /// 木が表す構成は掛けていない。報告に使うときは <see cref="Analysis.ConditionalReports"/> を通すこと。
    /// 再帰 (HLSL では誤りだが書くことはできる) は、訪れた関数を覚えて止める。
    /// </para>
    /// </remarks>
    public IEnumerable<CalledFunction> EnumerateCallees(FunctionDeclarationSyntax function, AnalyzedProgram program, int maxDepth = 8)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(program);

        ConditionMap conditions = GetConditionMap();
        HashSet<FunctionDeclarationSyntax> visited = [function];
        Queue<(FunctionDeclarationSyntax Function, SymbolCondition When, int Depth)> pending = new();
        pending.Enqueue((function, SymbolCondition.Always, 0));

        while (pending.TryDequeue(out (FunctionDeclarationSyntax Function, SymbolCondition When, int Depth) current))
        {
            if (current.Depth >= maxDepth || current.Function.Body is null)
            {
                continue;
            }

            foreach (InvocationExpressionSyntax call in current.Function.Body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                IEnumerable<FunctionDeclarationSyntax> callees = ResolveCallees(call, program);
                SymbolCondition reached = current.When.And(conditions.GetCondition(call));

                foreach (FunctionDeclarationSyntax callee in callees)
                {
                    if (!visited.Add(callee))
                    {
                        continue;
                    }

                    SymbolCondition when = conditions.Simplify(reached.And(conditions.GetCondition(callee)));
                    yield return new CalledFunction(callee, call, when, current.Depth + 1);
                    pending.Enqueue((callee, when, current.Depth + 1));
                }
            }
        }
    }

    /// <summary>呼び出す可能性のある関数。HLSL では、構造体のメソッドと名前空間の関数を含む。</summary>
    internal IEnumerable<FunctionDeclarationSyntax> ResolveCallees(InvocationExpressionSyntax call, AnalyzedProgram program)
    {
        if (GetExpressionTypeBinder(program).TypeSystem is Symbols.HlslTypeSystem && ResolveMembers(call, program) is { Length: > 0 } members)
        {
            return members;
        }

        OverloadResolution resolution = ResolveCall(call, program);
        return resolution.Declaration is { } declaration ? [declaration] : resolution.Candidates;
    }

    /// <summary>呼び出す関数。1 つに特定できない場合は <see langword="null"/>。</summary>
    internal FunctionDeclarationSyntax? ResolveCallee(InvocationExpressionSyntax call, AnalyzedProgram program)
        => ResolveCallees(call, program).Take(2).ToArray() is [var only] ? only : null;

    private FunctionDeclarationSyntax[] ResolveMembers(InvocationExpressionSyntax call, AnalyzedProgram program)
    {
        _memberFunctions ??= [];

        if (!_memberFunctions.TryGetValue(program, out (HashSet<string> Methods, ILookup<string, FunctionDeclarationSyntax> Scoped) members))
        {
            members = ([.. program.Structs.SelectMany(s => s.Members).OfType<FunctionDeclarationSyntax>().Select(f => f.Name)],
                program.Tree.Root.DescendantNodesAndSelf().OfType<NamespaceDeclarationSyntax>().SelectMany(n => n.Members)
                    .Select(m => m as FunctionDeclarationSyntax ?? (m as TemplateDeclarationSyntax)?.Declaration as FunctionDeclarationSyntax).OfType<FunctionDeclarationSyntax>().ToLookup(f => f.Name, StringComparer.Ordinal));
            _memberFunctions[program] = members;
        }

        string? name = call.Target switch
        {
            MemberAccessExpressionSyntax member => member.Name,
            IdentifierExpressionSyntax identifier => identifier.Name,
            _ => null,
        };

        if (name is null || !(members.Methods.Contains(name) || members.Scoped.Contains(name)))
        {
            return [];
        }

        ExpressionTypeBinder binder = GetExpressionTypeBinder(program);
        IEnumerable<FunctionDeclarationSyntax> found = [];

        switch (call.Target)
        {
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access:
                found = MethodsOf(binder.GetEvaluatorFor(call).EvaluateReceiver(access.Target));
                break;

            // S::f() と A::B::f()。
            case MemberAccessExpressionSyntax qualified:
                string? scope = (qualified.Target as IdentifierExpressionSyntax)?.Name ?? (qualified.Target as MemberAccessExpressionSyntax)?.Name;
                found = MethodsOf(scope).Concat(members.Scoped[name].Where(f => f.Ancestors().OfType<NamespaceDeclarationSyntax>().FirstOrDefault()?.Name == scope));
                break;

            case IdentifierExpressionSyntax when binder.IsEnclosingStructFunction(call, name):
                found = MethodsOf(ExpressionTypeBinder.EnclosingStructOf(call));
                break;

            // 同じ名前空間の関数と、using namespace で参照できる関数。
            case IdentifierExpressionSyntax when ResolveCall(call, program) is { Declaration: null, Candidates.IsDefaultOrEmpty: true }:
                found = members.Scoped[name];
                break;
        }

        int count = call.ArgumentExpressions.Count();
        return [.. found.SelectMany(DefinitionsOf).Where(f => f.Body is not null && CallCompatibility.AcceptsArgumentCount(f.ParameterList, count))];

        // 構造体の外で定義したメソッド (void S::f() { … })。
        IEnumerable<FunctionDeclarationSyntax> DefinitionsOf(FunctionDeclarationSyntax method)
            => method.Body is null && method.FirstAncestorOrDefault<StructDeclarationSyntax>()?.Name is { } owner
                ? program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Where(f => f.IsMethodDefinition && f.Name == method.Name
                    && f.QualifierTokens.LastOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken)?.Text == owner && f.ParameterList.Count() == method.ParameterList.Count())
                : [method];

        IEnumerable<FunctionDeclarationSyntax> MethodsOf(string? type)
            => type is not null && binder.TryGetStructFunctions(type.Split('<')[0], name, out ImmutableArray<FunctionDeclarationSyntax> methods) ? methods : [];
    }

    /// <summary>木のエントリポイントから届く関数を返す。エントリポイントが分からなければ <see langword="null"/>。</summary>
    /// <param name="program">対象の木。</param>
    /// <returns>エントリポイントと、そこから届く関数。</returns>
    internal FrozenSet<FunctionDeclarationSyntax>? GetReachableFunctions(AnalyzedProgram program)
    {
        _reachableFunctions ??= [];

        if (_reachableFunctions.TryGetValue(program, out FrozenSet<FunctionDeclarationSyntax>? cached))
        {
            return cached;
        }

        FrozenSet<FunctionDeclarationSyntax>? reachable = null;

        // バリアントの木はエントリポイントを持たない。同じ単位の既定の木のものを使い、関数はその木の中で探す
        // (Unreal のパーミュテーションを、構成を切り替えるシンボルにした解析。値ごとの木で、届かない関数の中の呼び出しを CF0311 と報告していた)。
        ImmutableArray<Environments.ShaderEntryPoint> entryPoints = program.EntryPoints.IsDefaultOrEmpty
            ? Programs.FirstOrDefault(p => p.Unit == program.Unit && p.BlockKey == program.BlockKey)?.EntryPoints ?? []
            : program.EntryPoints;

        HashSet<string> names = entryPoints.IsDefaultOrEmpty ? [] : [.. entryPoints.Select(e => e.Name)];
        FunctionDeclarationSyntax[] roots =
        [
            .. program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Where(f => names.Contains(f.Name)),
            .. names.Count == 0 && !IsSlang ? HlslLibrary.RootsOf(program) : [],
        ];

        if (roots.Length > 0)
        {
            HashSet<FunctionDeclarationSyntax> found = [];

            foreach (FunctionDeclarationSyntax entry in roots)
            {
                found.Add(entry);
                found.UnionWith(EnumerateCallees(entry, program, int.MaxValue).Select(c => c.Function));
            }

            reachable = found.Count == 0 ? null : found.ToFrozenSet();
        }

        _reachableFunctions[program] = reachable;
        return reachable;
    }
}

/// <summary>呼ばれる関数 1 つ (<see cref="ShaderCompilation.EnumerateCallees"/>)。</summary>
/// <param name="Function">呼ばれる関数の宣言。</param>
/// <param name="Call">それを呼んでいる呼び出し (たどった中で最初に見つけたもの)。</param>
/// <param name="When">そこへ至る構成。</param>
/// <param name="Depth">たどり始めた関数からの深さ。直接呼ぶ関数が 1。</param>
public sealed record CalledFunction(FunctionDeclarationSyntax Function, InvocationExpressionSyntax Call, SymbolCondition When, int Depth);
