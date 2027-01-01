using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang のインターフェイスの適合の循環を検査する (SG0342)。</summary>
/// <remarks>
/// 適合する構造体のフィールドから別のインターフェイスに依存辺を張る。
/// 配列・<c>Optional</c>・入れ子の構造体もたどる。
/// 循環で値のサイズが確定しないインターフェイスは E41002、循環に戻るフィールドを持つ適合型は E41003 に相当する。
/// slangc と同じく、エントリポイントから届くコードで使用される適合 (値をインターフェイスの型やジェネリックの型の仮引数へ渡すもの) だけを数える。
/// 使用されない適合は動的なディスパッチの値に入らないので、循環していても値の大きさは決まる。
/// </remarks>
internal sealed class SlangConformanceCycleAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.CyclicConformance];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            StructDeclarationSyntax[] all = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.NameToken is not null)];
            Dictionary<string, StructDeclarationSyntax> interfaces = new(StringComparer.Ordinal);
            Dictionary<string, StructDeclarationSyntax> structs = new(StringComparer.Ordinal);

            foreach (StructDeclarationSyntax declaration in all)
            {
                (declaration.Keyword.Text == "interface" ? interfaces : structs).TryAdd(declaration.NameToken!.Text, declaration);
            }

            if (interfaces.Count == 0)
            {
                continue;
            }

            CheckInheritance();
            CheckEnumerations();

            // 構造体ごとの、フィールドからたどれるインターフェイスと、適合するインターフェイス。
            Dictionary<string, HashSet<string>> reached = structs.ToDictionary(s => s.Key, s => FieldInterfaces(s.Value, interfaces, structs), StringComparer.Ordinal);
            Dictionary<string, string[]> declared = structs.ToDictionary(s => s.Key, s => Bases(s.Value).Where(interfaces.ContainsKey).ToArray(), StringComparer.Ordinal);
            HashSet<string> used = UsedConformances(compilation, program, interfaces, declared);
            Dictionary<string, string[]> conforms = declared.Where(c => used.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);

            Dictionary<string, HashSet<string>> edges = interfaces.Keys.ToDictionary(i => i, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);

            foreach ((string name, string[] bases) in conforms)
            {
                foreach (string conformed in bases)
                {
                    edges[conformed].UnionWith(reached[name]);
                }
            }

            HashSet<string> cyclic = [.. interfaces.Keys.Where(i => Reaches(edges, i, i))];

            if (cyclic.Count == 0)
            {
                continue;
            }

            void Report(ShaderSyntaxToken token, string message)
            {
                if (compilation.IsReportable(token) && token.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.CyclicConformance, location, message));
                }
            }

            // enum E : I<E> の I が型引数を制約する場合は、E の適合を調べるために E の適合が必要になる (E40002)。
            void CheckEnumerations()
            {
                foreach (EnumDeclarationSyntax enumeration in program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>().Where(e => e.NameToken is not null))
                {
                    ShaderSyntaxToken[] header = [.. enumeration.DescendantTokens().TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken)];
                    int colon = Array.FindIndex(header, t => t.Kind == ShaderSyntaxKind.ColonToken);

                    if (colon >= 0 && colon + 3 < header.Length && header[colon + 2].Kind == ShaderSyntaxKind.LessThanToken && header.Skip(colon + 3).Any(t => t.Text == enumeration.NameToken!.Text)
                        && interfaces.TryGetValue(header[colon + 1].Text, out StructDeclarationSyntax? conformed)
                        && IsConstrained(conformed))
                    {
                        Report(enumeration.NameToken!, $"'{enumeration.NameToken!.Text}' は、自分自身を型引数にした '{conformed.Name}' に適合できません。'{conformed.Name}' の型引数の制約を調べるために、'{enumeration.NameToken.Text}' の適合が必要になります。");
                    }
                }
            }

            // where T : I か <T : I> の制約を持つか。
            bool IsConstrained(StructDeclarationSyntax type)
            {
                ImmutableArray<ShaderSyntaxToken> source = program.Tree.PreprocessResult.Tokens;
                int start = source.IndexOf(type.NameToken!), end = source.IndexOf(type.OpenBrace);
                return start >= 0 && end > start && (type.GenericParameterTokens.Any(t => t.Kind == ShaderSyntaxKind.ColonToken) || source[start..end].Any(t => t.Text == "where"));
            }

            // 自分自身を継承するインターフェイス。slangc は、循環の中で最初に宣言したものだけを報告する。
            void CheckInheritance()
            {
                Dictionary<string, HashSet<string>> inherited = interfaces.ToDictionary(i => i.Key, i => Bases(i.Value).Where(interfaces.ContainsKey).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
                HashSet<string> visited = new(StringComparer.Ordinal);

                foreach (string name in all.Select(s => s.NameToken!.Text).Where(n => interfaces.ContainsKey(n) && Reaches(inherited, n, n)))
                {
                    if (visited.Add(name))
                    {
                        visited.UnionWith(interfaces.Keys.Where(i => Reaches(inherited, name, i) && Reaches(inherited, i, name)));
                        Report(interfaces[name].NameToken!, $"インターフェイス '{name}' の継承をたどると、'{name}' に戻ります。");
                    }
                }
            }

            // 輪に入る構造体: 適合するインターフェイスへ、フィールドから戻るもの。
            HashSet<string> cyclicStructs = new(StringComparer.Ordinal);

            foreach ((string name, string[] bases) in conforms)
            {
                if (bases.Any(cyclic.Contains) && reached[name].Any(i => cyclic.Contains(i) && bases.Any(b => b == i || Reaches(edges, i, b))))
                {
                    cyclicStructs.Add(name);
                    Report(structs[name].NameToken!, $"構造体 '{name}' のフィールドが、適合するインターフェイス ({string.Join("・", bases.Where(cyclic.Contains))}) へ循環して戻ります。");
                }
            }

            // インターフェイスそのものは、適合する型がどれも輪に入るときだけ報告する (循環しない実装が 1 つでもあれば、値の大きさは決まりうる。slangc と同じ)。
            foreach (string name in cyclic)
            {
                string[] implementations = [.. conforms.Where(c => c.Value.Contains(name)).Select(c => c.Key)];

                if (implementations.Length > 0 && implementations.All(cyclicStructs.Contains))
                {
                    Report(interfaces[name].NameToken!, $"インターフェイス '{name}' に適合する型のフィールドをたどると、どれも '{name}' に戻ります。値の大きさが決まりません。");
                }
            }
        }
    }

    /// <summary>エントリポイントから届く関数の中で、値をインターフェイスの型かジェネリックの型の仮引数へ渡している構造体。</summary>
    /// <remarks>エントリポイントが存在しない場合は空 (slangc もモジュールだけのコンパイルでは循環を誤りにしない)。</remarks>
    private static HashSet<string> UsedConformances(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        Dictionary<string, StructDeclarationSyntax> interfaces,
        Dictionary<string, string[]> conforms)
    {
        HashSet<string> used = new(StringComparer.Ordinal);
        FunctionDeclarationSyntax[] functions = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Body is not null)];
        HashSet<string> entryNames = [.. program.EntryPoints.Select(e => e.Name)];
        FunctionDeclarationSyntax[] entries = [.. functions.Where(f => entryNames.Contains(f.Name) || f.Attributes.Any(a => a.Is("shader") || a.Is("numthreads")))];

        if (entries.Length == 0)
        {
            return used;
        }

        HashSet<FunctionDeclarationSyntax> reachable = [.. entries];

        foreach (FunctionDeclarationSyntax entry in entries)
        {
            reachable.UnionWith(compilation.EnumerateCallees(entry, program, int.MaxValue).Select(c => c.Function));
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        // Optional<I> や I[] のように、インターフェイスの値を持つ型か。
        bool HoldsInterface(string? typeName)
            => typeName is not null && typeName.Split(['<', '>', ',', '[', ']', ' '], StringSplitOptions.RemoveEmptyEntries).Any(interfaces.ContainsKey);

        void Mark(ExpressionSyntax? value)
        {
            if (value is InitializerListExpressionSyntax list)
            {
                foreach (ExpressionSyntax element in list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>())
                {
                    Mark(element);
                }
            }
            else if (value is not null)
            {
                // 型が求まらない式は、式に書いた構造体の名前で判断する。
                if (binder.GetEvaluatorFor(value).Evaluate(value) is { } type)
                {
                    if (conforms.ContainsKey(type))
                    {
                        used.Add(type);
                    }
                }
                else
                {
                    used.UnionWith(value.DescendantTokens().Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && conforms.ContainsKey(t.Text)).Select(t => t.Text));
                }
            }
        }

        foreach (FunctionDeclarationSyntax function in reachable)
        {
            bool returnsInterface = HoldsInterface(function.ReturnType.Name);

            foreach (Shaderlyn.Core.Syntax.SyntaxNode node in function.Body!.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case ReturnStatementSyntax ret when returnsInterface:
                        Mark(ret.Expression);
                        break;
                    case VariableDeclarationSyntax declaration when HoldsInterface(declaration.Type.Name):
                        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                        {
                            Mark(variable.Initializer);
                        }

                        break;
                    case AssignmentExpressionSyntax assignment when HoldsInterface(binder.GetEvaluatorFor(assignment).Evaluate(assignment.Left)):
                        Mark(assignment.Right);
                        break;
                    case InvocationExpressionSyntax call:
                        used.UnionWith(call.TypeArgumentTokens.Where(t => conforms.ContainsKey(t.Text)).Select(t => t.Text));

                        if (call.TargetName is not { } name)
                        {
                            break;
                        }

                        ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

                        foreach (FunctionDeclarationSyntax callee in compilation.GetFunctionDeclarations(name, program))
                        {
                            ParameterSyntax[] parameters = [.. callee.ParameterList];
                            HashSet<string> generics = [.. callee.GenericParameterTokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text)];

                            for (int i = 0; i < parameters.Length && i < arguments.Length; i++)
                            {
                                string parameterType = parameters[i].Type.Name;

                                if (HoldsInterface(parameterType) || (generics.Contains(parameterType) && !conforms.ContainsKey(parameterType)))
                                {
                                    Mark(arguments[i]);
                                }
                            }
                        }

                        break;
                }
            }
        }

        return used;
    }

    /// <summary>構造体のフィールド (入れ子の構造体のフィールドを含む) の、インターフェイス型。</summary>
    private static HashSet<string> FieldInterfaces(
        StructDeclarationSyntax structure,
        Dictionary<string, StructDeclarationSyntax> interfaces,
        Dictionary<string, StructDeclarationSyntax> structs)
    {
        HashSet<string> found = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        Stack<StructDeclarationSyntax> pending = new([structure]);

        while (pending.Count > 0)
        {
            StructDeclarationSyntax current = pending.Pop();

            foreach (VariableDeclarationSyntax field in current.Members.OfType<VariableDeclarationSyntax>())
            {
                if (field.ModifierTokens.Any(t => t.Text == "static") || field.Type.IsPointer)
                {
                    continue;
                }

                // Optional<J>・J[] の J も、値として持つ (ポインターは値を持たないので、static のフィールドと同じく外す)。
                IEnumerable<string> names = [field.Type.NameToken.Text, .. field.Type.TemplateArguments.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text)];

                foreach (string name in names)
                {
                    if (interfaces.ContainsKey(name))
                    {
                        found.Add(name);
                    }
                    else if (structs.TryGetValue(name, out StructDeclarationSyntax? nested) && visited.Add(name))
                    {
                        pending.Push(nested);
                    }
                }
            }
        }

        return found;
    }

    /// <summary>構造体の基底の並び (<c>struct S : IA, IB</c> の IA と IB)。</summary>
    private static IEnumerable<string> Bases(StructDeclarationSyntax structure)
    {
        bool afterColon = false;
        int depth = 0;

        foreach (ShaderSyntaxToken token in structure.DescendantTokens())
        {
            if (token.Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                yield break;
            }

            switch (token.Kind)
            {
                case ShaderSyntaxKind.ColonToken when depth == 0:
                    afterColon = true;
                    continue;
                case ShaderSyntaxKind.LessThanToken:
                    depth++;
                    continue;
                case ShaderSyntaxKind.GreaterThanToken:
                    depth--;
                    continue;
                case ShaderSyntaxKind.IdentifierToken when afterColon && depth == 0:
                    yield return token.Text;
                    continue;
            }
        }
    }

    private static bool Reaches(Dictionary<string, HashSet<string>> edges, string from, string target)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        Stack<string> pending = new(edges[from]);

        while (pending.Count > 0)
        {
            string current = pending.Pop();

            if (current == target)
            {
                return true;
            }

            if (seen.Add(current) && edges.TryGetValue(current, out HashSet<string>? next))
            {
                foreach (string n in next)
                {
                    pending.Push(n);
                }
            }
        }

        return false;
    }
}
