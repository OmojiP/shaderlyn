using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>エントリポイントから到達する、直接または間接に自分自身を呼び出す関数を報告する (HL0601)。</summary>
/// <remarks>
/// DXC と FXC のどちらも、到達しない関数の再帰は誤りにしない。エントリポイントが不明な場合は報告しない。
/// FXC は、実行されないことがコンパイル時に決まる呼び出しを除いてから判定する。
/// </remarks>
internal sealed class RecursiveCallAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>関数の中の呼び出し 1 つ。</summary>
    /// <param name="Callee">呼び出す関数。</param>
    /// <param name="When">呼び出しと関数の両方が有効な構成。</param>
    private readonly record struct Edge(FunctionDeclarationSyntax Callee, SymbolCondition When);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.RecursiveCall];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (program.Tree.Language is HlslLanguageOptions language)
            {
                new Walker(compilation, program, language, reported).Run();
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>木 1 つの再帰を探す。</summary>
    private sealed class Walker(ShaderCompilation compilation, AnalyzedProgram program, HlslLanguageOptions language, ReportedLocations reported)
    {
        private readonly ConditionMap _conditions = compilation.GetConditionMap();
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly Dictionary<FunctionDeclarationSyntax, List<Edge>> _edges = [];
        private readonly bool _ignoresDeadCalls = HlslCompilerSets.Of(language) == HlslCompilerSet.Fxc;

        private readonly Lazy<ILookup<(string Space, string Name), FunctionDeclarationSyntax>> _namespaceFunctions = new(() => program.Tree.Root.DescendantNodesAndSelf()
            .OfType<FunctionDeclarationSyntax>()
            .Where(f => f.Body is not null && f.Parent is NamespaceDeclarationSyntax)
            .ToLookup(f => (((NamespaceDeclarationSyntax)f.Parent!).Name, f.Name)));

        /// <summary>構造体の外で定義したメソッド。</summary>
        private readonly Lazy<ILookup<(string Owner, string Name), FunctionDeclarationSyntax>> _methodDefinitions = new(() => program.Tree.Root.DescendantNodesAndSelf()
            .OfType<FunctionDeclarationSyntax>()
            .Where(f => f.Body is not null && f.OwnerName is not null)
            .ToLookup(f => (f.OwnerName!, f.Name)));

        /// <summary>再帰する関数を報告する。</summary>
        public void Run()
        {
            // 呼び出しの解決は時間がかかる。名前だけで見て循環が存在しない木は、ここで終える。
            if (!HasCycleByName())
            {
                return;
            }

            HashSet<FunctionDeclarationSyntax> done = [];

            foreach (FunctionDeclarationSyntax root in Roots())
            {
                Queue<(FunctionDeclarationSyntax Function, SymbolCondition When)> pending = new([(root, SymbolCondition.Always)]);
                HashSet<FunctionDeclarationSyntax> visited = [root];

                while (pending.TryDequeue(out (FunctionDeclarationSyntax Function, SymbolCondition When) current))
                {
                    if (!done.Contains(current.Function) && FindCycle(current.Function, current.When) is { } cycle)
                    {
                        Report(current.Function, cycle.Path, cycle.When);
                        done.UnionWith(cycle.Path);
                    }

                    foreach (Edge edge in EdgesOf(current.Function))
                    {
                        SymbolCondition when = _conditions.Simplify(current.When.And(edge.When));

                        if (_conditions.IsPossible(when) && visited.Add(edge.Callee))
                        {
                            pending.Enqueue((edge.Callee, when));
                        }
                    }
                }
            }
        }

        /// <summary>同じ名前の関数を 1 つとみなした呼び出しの関係に、循環が存在するか。</summary>
        private bool HasCycleByName()
        {
            Dictionary<string, HashSet<string>> calls = new(StringComparer.Ordinal);

            foreach (FunctionDeclarationSyntax function in program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>())
            {
                if (function.Body is null)
                {
                    continue;
                }

                if (!calls.TryGetValue(function.Name, out HashSet<string>? names))
                {
                    names = calls[function.Name] = new HashSet<string>(StringComparer.Ordinal);
                }

                foreach (InvocationExpressionSyntax call in function.Body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (NameOf(call) is { } name)
                    {
                        names.Add(name);
                    }
                }
            }

            // 呼び出す関数がどれも調べ終わった関数を取り除いていき、残れば循環が存在する。
            HashSet<string> remaining = [.. calls.Keys];
            bool removed = true;

            while (removed)
            {
                removed = remaining.RemoveWhere(name => !calls[name].Any(remaining.Contains)) > 0;
            }

            return remaining.Count > 0;
        }

        /// <summary>コンパイルの起点になる関数。</summary>
        private IEnumerable<FunctionDeclarationSyntax> Roots()
        {
            FunctionDeclarationSyntax[] functions = [.. program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Where(f => f.Body is not null)];
            ImmutableArray<ShaderEntryPoint> entries = program.EntryPoints.IsDefaultOrEmpty
                ? compilation.Programs.FirstOrDefault(p => p.Unit == program.Unit && p.BlockKey == program.BlockKey)?.EntryPoints ?? []
                : program.EntryPoints;

            FunctionDeclarationSyntax[] roots = program.Unit.Target is { Stage: HlslShaderStage.Library }
                ? [.. HlslLibrary.RecursionRoots(program)]
                : [.. functions.Where(f => entries.Any(e => e.Name == f.Name))];

            // ハルシェーダーのパッチ定数関数は、属性で指定する別の起点である。
            string[] patches =
            [
                .. roots.SelectMany(f => f.Attributes)
                    .Where(a => a.Is("patchconstantfunc"))
                    .SelectMany(a => a.ArgumentTokens)
                    .Where(t => t.Kind == ShaderSyntaxKind.StringLiteralToken)
                    .Select(t => t.Text.Trim('"')),
            ];

            return roots.Concat(functions.Where(f => patches.Contains(f.Name))).Distinct();
        }

        /// <summary>関数から自分自身へ戻る、最短の呼び出しの経路を探す。</summary>
        /// <param name="start">関数。</param>
        /// <param name="reached">関数に到達する構成。</param>
        /// <returns>経路の関数 (最初が <paramref name="start"/>) と、その構成。</returns>
        private (List<FunctionDeclarationSyntax> Path, SymbolCondition When)? FindCycle(FunctionDeclarationSyntax start, SymbolCondition reached)
        {
            Queue<(List<FunctionDeclarationSyntax> Path, SymbolCondition When)> pending = new([([start], reached)]);
            HashSet<FunctionDeclarationSyntax> visited = [];

            while (pending.TryDequeue(out (List<FunctionDeclarationSyntax> Path, SymbolCondition When) current))
            {
                foreach (Edge edge in EdgesOf(current.Path[^1]))
                {
                    SymbolCondition when = _conditions.Simplify(current.When.And(edge.When));

                    if (when.IsUnknown || !compilation.IsPossibleIn(program, when) || !_conditions.IsPossible(when))
                    {
                        continue;
                    }

                    if (edge.Callee == start)
                    {
                        return (current.Path, when);
                    }

                    if (visited.Add(edge.Callee))
                    {
                        pending.Enqueue(([.. current.Path, edge.Callee], when));
                    }
                }
            }

            return null;
        }

        /// <summary>関数が呼び出す、1 つに特定できた関数。</summary>
        private List<Edge> EdgesOf(FunctionDeclarationSyntax function)
        {
            if (_edges.TryGetValue(function, out List<Edge>? edges))
            {
                return edges;
            }

            edges = _edges[function] = [];

            if (function.Body is null)
            {
                return edges;
            }

            foreach (InvocationExpressionSyntax call in function.Body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (ResolveCallee(function, call) is { Body: not null } callee && !(_ignoresDeadCalls && MayBeDead(call)))
                {
                    edges.Add(new Edge(callee, _conditions.GetCondition(call).And(_conditions.GetCondition(callee))));
                }
            }

            return edges;
        }

        private FunctionDeclarationSyntax? ResolveCallee(FunctionDeclarationSyntax caller, InvocationExpressionSyntax call)
        {
            if (call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access)
            {
                return _binder.GetEvaluatorFor(call).Evaluate(access.Target) is { } type ? MethodOf(type, access.Name, call) : null;
            }

            if (call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax { Name: var qualifier } } qualified)
            {
                return call.HasTypeArguments ? null
                    : _binder.IsStructType(qualifier) ? MethodOf(qualifier, qualified.Name, call)
                    : InNamespace(qualifier, qualified.Name, call);
            }

            if (call.TargetName is not { } name)
            {
                return null;
            }

            bool isGlobal = call.Target is IdentifierExpressionSyntax { IsGloballyQualified: true };

            if (Template(name) is { } template)
            {
                return Instantiates(caller, call, template) ? (FunctionDeclarationSyntax)template.Declaration : null;
            }

            if (!isGlobal && call.FirstAncestorOrDefault<NamespaceDeclarationSyntax>() is { } space && InNamespace(space.Name, name, call) is { } sibling)
            {
                return sibling;
            }

            if (_binder.IsEnclosingStructFunction(call, name))
            {
                string? owner = caller.OwnerName ?? caller.FirstAncestorOrDefault<StructDeclarationSyntax>()?.Name;
                return owner is null ? null : MethodOf(owner, name, call);
            }

            return _binder.CallsNonGlobalFunction(call, name) || _binder.TryGetTemplateFunctions(name, out _) || compilation.MayLackOverloadsOf(name, call)
                ? null
                : compilation.ResolveCall(call, program).Declaration is { } declaration ? DefinitionOf(declaration) : null;
        }

        /// <summary>名前空間の関数のうち、実引数の個数が合うものが 1 つだけならそれを返す。</summary>
        private FunctionDeclarationSyntax? InNamespace(string space, string name, InvocationExpressionSyntax call)
            => _namespaceFunctions.Value[(space, name)].Where(f => CallCompatibility.AcceptsArgumentCount(f.ParameterList, call.ArgumentExpressions.Count())).ToList() is [{ } single]
                ? single
                : null;

        /// <summary>同じ名前の関数がほかに存在しない、template の関数。特殊化がある場合は、再帰が終わる可能性がある。</summary>
        private TemplateDeclarationSyntax? Template(string name)
            => program.Tree.Root.Declarations.Where(d => (d is TemplateDeclarationSyntax { Declaration: FunctionDeclarationSyntax { Body: not null } inner } && inner.Name == name) || (d is FunctionDeclarationSyntax function && function.Name == name)).ToList()
                is [TemplateDeclarationSyntax { ParameterNames.IsEmpty: false } single]
                ? single
                : null;

        /// <summary>呼び出しが、同じ実体への再帰になるか。値の型引数が変わる呼び出し (<c>f&lt;N - 1&gt;()</c>) は、別の実体を呼び出す。</summary>
        private static bool Instantiates(FunctionDeclarationSyntax caller, InvocationExpressionSyntax call, TemplateDeclarationSyntax template)
            => caller.Parent is not TemplateDeclarationSyntax outer
               || template.ParameterTokens.Count(t => t.Text is "typename" or "class") == template.ParameterNames.Length
               || call.TypeArgumentTokens.Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Select(t => t.Text).SequenceEqual(outer.ParameterNames);

        /// <summary>構造体のメソッドのうち、実引数の個数が合うものが 1 つだけならそれを返す。</summary>
        private FunctionDeclarationSyntax? MethodOf(string type, string name, InvocationExpressionSyntax call)
            => _binder.TryGetStructFunctions(type, name, out ImmutableArray<FunctionDeclarationSyntax> overloads)
               && overloads.Where(o => CallCompatibility.AcceptsArgumentCount(o.ParameterList, call.ArgumentExpressions.Count())).ToList() is [{ } single]
                ? DefinitionOf(single, type)
                : null;

        /// <summary>前方宣言から、同じ形の定義を探す。候補が 1 つでない場合は、宣言をそのまま返す。</summary>
        /// <param name="declaration">宣言。</param>
        /// <param name="owner">メソッドの場合は、構造体の名前。</param>
        private FunctionDeclarationSyntax DefinitionOf(FunctionDeclarationSyntax declaration, string? owner = null)
        {
            if (declaration.Body is not null)
            {
                return declaration;
            }

            string[] Shape(FunctionDeclarationSyntax f) => [.. f.ParameterList.Select(p => $"{p.Type.Name}{p.ArrayDimensions}")];

            string[] shape = Shape(declaration);
            IEnumerable<FunctionDeclarationSyntax> candidates = owner is null
                ? compilation.GetFunctionDeclarations(declaration.Name, program)
                : _methodDefinitions.Value[(owner, declaration.Name)];

            return candidates.Where(f => f.Body is not null && Shape(f).SequenceEqual(shape)).ToList() is [{ } single]
                ? single
                : declaration;
        }

        /// <summary>呼び出しを囲む条件に、変数に依存しないものがあるか。FXC は、条件が定数の分岐を取り除いてから再帰を判定する。</summary>
        private bool MayBeDead(InvocationExpressionSyntax call)
        {
            HlslWriteTarget values = new(compilation, program);

            foreach (SyntaxNode ancestor in call.Ancestors())
            {
                ExpressionSyntax? condition = ancestor switch
                {
                    IfStatementSyntax conditional => conditional.Condition,
                    ConditionalExpressionSyntax conditional => conditional.Condition,
                    WhileStatementSyntax loop => loop.Condition,
                    ForStatementSyntax loop => loop.Condition,
                    BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" } binary => binary.Left,
                    _ => null,
                };

                if (condition is not null && !values.DependsOnVariable(condition))
                {
                    return true;
                }

                if (ancestor is FunctionDeclarationSyntax)
                {
                    return false;
                }
            }

            return false;
        }

        private void Report(FunctionDeclarationSyntax function, List<FunctionDeclarationSyntax> path, SymbolCondition when)
        {
            if (!compilation.IsReportable(function.NameToken) || function.NameToken.GetLocation() is not { } location)
            {
                return;
            }

            string message = path.Count == 1
                ? $"関数 '{function.Name}' が自分自身を呼び出しています。HLSL では再帰を使用できません。ループに書き換えてください。"
                : $"関数 '{function.Name}' が、ほかの関数を経由して自分自身を呼び出しています ({string.Join(" → ", path.Append(function).Select(f => f.Name))})。HLSL では再帰を使用できません。";

            reported.AddConditional(
                program,
                function,
                when,
                HlslRuleDescriptors.RecursiveCall,
                location,
                message,
                condition => [ConditionalReports.Describe(condition) + message]);
        }

        private static string? NameOf(InvocationExpressionSyntax call)
            => call.TargetName ?? (call.Target as MemberAccessExpressionSyntax)?.Name;
    }
}
