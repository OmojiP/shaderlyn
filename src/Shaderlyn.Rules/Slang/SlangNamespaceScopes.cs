using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Conditional;

namespace Shaderlyn.Rules.Slang;

/// <summary>名前空間・ファイル・ブロックの宣言と、<c>using namespace</c> で取り込んだ宣言から、名前の候補を求める。</summary>
/// <remarks>
/// slangc 2026.19 は、名前を内側の範囲から順に検索し、最初に見つかった範囲の候補だけを使用する。
/// <c>using namespace</c> の名前空間の宣言は、<c>using</c> を書いた範囲の宣言と同じ範囲になる。書いた位置の前後は影響しない。
/// </remarks>
internal sealed class SlangNamespaceScopes
{
    /// <summary>名前の候補。</summary>
    /// <param name="Namespace">名前空間 (<c>A.B</c>)。名前空間の外の宣言では空。</param>
    /// <param name="Declaration">宣言。</param>
    /// <param name="Name">宣言の名前のトークン。</param>
    public readonly record struct Candidate(string Namespace, ShaderSyntaxNode Declaration, ShaderSyntaxToken Name);

    private readonly ImmutableArray<ShaderSyntaxToken> _tokens;
    private readonly ConditionMap _conditions;
    private readonly Dictionary<ShaderSyntaxToken, int> _index = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<DeclarationSyntax>> _namespaces = new(StringComparer.Ordinal);
    private readonly Dictionary<SyntaxNode, List<string[]>> _imports = new(ReferenceEqualityComparer.Instance);

    public SlangNamespaceScopes(CompilationUnitSyntax root, ImmutableArray<ShaderSyntaxToken> tokens, ConditionMap conditions)
    {
        _tokens = tokens;
        _conditions = conditions;

        for (int i = 0; i < tokens.Length; i++)
        {
            _index[tokens[i]] = i;
        }

        Collect(root.Declarations, string.Empty);
        CollectImports(root);
    }

    /// <summary>ブロックの外で 2 回以上宣言した名前と、using namespace のブロックの中でも宣言した名前。</summary>
    public HashSet<string> RepeatedNames
    {
        get
        {
            HashSet<string> seen = new(StringComparer.Ordinal);
            HashSet<string> repeated = new(StringComparer.Ordinal);

            foreach (string name in _namespaces.Values.SelectMany(d => d).SelectMany(NamesOf).Concat(_imports.Keys.OfType<BlockStatementSyntax>()
                .SelectMany(b => b.Statements.OfType<LocalDeclarationStatementSyntax>()).SelectMany(s => NamesOf(s.Declaration))).Select(n => n.Name.Text))
            {
                if (!seen.Add(name))
                {
                    repeated.Add(name);
                }
            }

            return repeated;
        }
    }

    /// <summary>名前空間の宣言の名前。<c>namespace a.b { … }</c> では <c>.a.b</c>。</summary>
    public static string PathOf(NamespaceDeclarationSyntax declaration, ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int start = tokens.IndexOf(declaration.Keyword);
        string path = string.Empty;

        for (int i = start + 1; start >= 0 && i < tokens.Length && !ReferenceEquals(tokens[i], declaration.OpenBrace); i++)
        {
            path += tokens[i].Kind == ShaderSyntaxKind.IdentifierToken ? $".{tokens[i].Text}" : string.Empty;
        }

        return path;
    }

    /// <summary>トークンの前に、名前の修飾 (<c>N.</c>・<c>N::</c>) があるか。</summary>
    public bool IsQualified(ShaderSyntaxToken name)
        => _index.TryGetValue(name, out int at) && at > 0 && _tokens[at - 1].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken && !IsGlobal(at);

    /// <summary><c>::name</c> の形か。</summary>
    private bool IsGlobal(int at)
        => at > 0 && _tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken && (at < 2 || _tokens[at - 2].Kind is not (ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken));

    /// <summary>名前を最初に含む、名前空間かブロックの範囲の候補。</summary>
    /// <param name="node">名前を使用するノード。</param>
    /// <param name="token">名前。</param>
    /// <returns>候補。関数の仮引数・構造体のメンバー・型引数を指すか、候補が存在しない場合は空。</returns>
    public IReadOnlyList<Candidate> Find(ShaderSyntaxNode node, ShaderSyntaxToken token)
    {
        string name = token.Text;
        bool isGlobal = _index.TryGetValue(token, out int at) && IsGlobal(at);
        SyntaxNode inner = node;

        foreach (SyntaxNode scope in node.Ancestors())
        {
            List<Candidate> found = [];

            if (isGlobal && scope is not CompilationUnitSyntax)
            {
                continue;
            }

            switch (scope)
            {
                case BlockStatementSyntax block:
                    // 局所変数は、宣言した後だけで使用できる。
                    foreach (StatementSyntax statement in block.Statements.TakeWhile(s => !ReferenceEquals(s, inner) || s is LocalDeclarationStatementSyntax))
                    {
                        if (statement is LocalDeclarationStatementSyntax { Declaration: var declaration })
                        {
                            found.AddRange(Named(declaration, name).Where(t => !t.Ancestors(node)).Select(t => new Candidate(string.Empty, t.Declaration, t.Name)));
                        }
                    }

                    break;

                case ForStatementSyntax { Initializer: { } initializer } when initializer.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Name == name):
                case IfStatementSyntax branch when branch.Condition.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Name == name):
                case FunctionDeclarationSyntax function when function.ParameterList.Any(p => p.Name == name) || function.GenericParameterTokens.Any(t => t.Text == name):
                case StructDeclarationSyntax structure when structure.GenericParameterTokens.Any(t => t.Text == name) || structure.BaseType is not null
                    || structure.Members.Any(m => Named(m, name).Any() || m is IncompleteDeclarationSyntax incomplete && incomplete.Tokens.Any(t => t.Text == name)):
                    return [];

                case NamespaceDeclarationSyntax or CompilationUnitSyntax:
                    found.AddRange(Members(FullPath(scope), name));
                    break;
            }

            foreach (string path in (_imports.GetValueOrDefault(scope) ?? []).Select(p => Resolve(p, scope)).OfType<string>().Distinct(StringComparer.Ordinal))
            {
                found.AddRange(Members(path, name).Where(m => !found.Any(f => ReferenceEquals(f.Declaration, m.Declaration))).ToArray());
            }

            if (found.Count > 0)
            {
                return found;
            }

            inner = scope;
        }

        return [];
    }

    private IEnumerable<Declared> Named(DeclarationSyntax declaration, string name) => NamesOf(declaration).Where(n => n.Name.Text == name);

    private IEnumerable<Declared> NamesOf(DeclarationSyntax declaration)
    {
        IEnumerable<(ShaderSyntaxNode Declaration, ShaderSyntaxToken? Name)> names = declaration switch
        {
            FunctionDeclarationSyntax { OwnerName: null } function => [(function, function.NameToken)],
            VariableDeclarationSyntax variables => variables.Variables.Select(v => ((ShaderSyntaxNode)v, (ShaderSyntaxToken?)v.NameToken)),
            StructDeclarationSyntax structure => [(structure, structure.NameToken)],
            ConstantBufferDeclarationSyntax buffer => buffer.Members.OfType<VariableDeclarationSyntax>().SelectMany(m => m.Variables).Select(v => ((ShaderSyntaxNode)v, (ShaderSyntaxToken?)v.NameToken)),
            TypedefDeclarationSyntax typedef => [(typedef, SlangRedeclarationAnalyzer.AliasOf(typedef.Tokens))],
            IncompleteDeclarationSyntax { Tokens: [{ Text: "typealias" or "struct" or "class" }, { } alias, ..] } => [(declaration, alias)],
            EnumDeclarationSyntax enumeration =>
                enumeration.MembersNeedQualification ? [(enumeration, enumeration.NameToken)] : [(enumeration, enumeration.NameToken), .. enumeration.Members.Select(m => ((ShaderSyntaxNode)m, (ShaderSyntaxToken?)m.NameToken))],
            _ => [],
        };

        return names.Where(n => n.Name is { IsMissing: false } && !IsExtern(declaration) && _conditions.IsAlwaysPresent(n.Declaration)).Select(n => new Declared(n.Declaration, n.Name!));
    }

    /// <summary>別のモジュールの <c>export</c> の宣言で定義する、<c>extern</c> の宣言か。</summary>
    private bool IsExtern(DeclarationSyntax declaration)
    {
        if (declaration.FirstToken is not { } first || !_index.TryGetValue(first, out int start))
        {
            return false;
        }

        while (start > 0 && _tokens[start - 1].Kind == ShaderSyntaxKind.IdentifierToken)
        {
            start--;
        }

        return _tokens.Skip(start).TakeWhile(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Any(t => t.Text == "extern");
    }

    private readonly record struct Declared(ShaderSyntaxNode Declaration, ShaderSyntaxToken Name)
    {
        /// <summary>宣言が、名前を使用するノードを含むか。</summary>
        public bool Ancestors(ShaderSyntaxNode node)
        {
            ShaderSyntaxNode declaration = Declaration;
            return node.Ancestors().Any(a => ReferenceEquals(a, declaration));
        }
    }

    private IEnumerable<Candidate> Members(string path, string name)
        => (_namespaces.GetValueOrDefault(path) ?? []).SelectMany(d => Named(d, name)).Select(d => new Candidate(path.TrimStart('.'), d.Declaration, d.Name));

    private void Collect(ImmutableArray<DeclarationSyntax> declarations, string path)
    {
        if (!_namespaces.TryGetValue(path, out List<DeclarationSyntax>? members))
        {
            _namespaces.Add(path, members = []);
        }

        members.AddRange(declarations);

        foreach (NamespaceDeclarationSyntax inner in declarations.OfType<NamespaceDeclarationSyntax>().Where(n => n.NameToken is not null))
        {
            Collect(inner.Members, path + PathOf(inner, _tokens));
        }
    }

    private string FullPath(SyntaxNode scope)
        => string.Concat(new[] { scope }.Concat(scope.Ancestors()).OfType<NamespaceDeclarationSyntax>().Reverse().Select(n => PathOf(n, _tokens)));

    /// <summary><c>using</c> の名前空間を、書いた範囲から外側に向かって検索する。取り込んだ名前空間の中の名前空間も指定できる。</summary>
    private string? Resolve(string[] name, SyntaxNode scope)
    {
        string suffix = "." + string.Join('.', name);

        foreach (SyntaxNode outer in new[] { scope }.Concat(scope.Ancestors()).Where(s => s is NamespaceDeclarationSyntax or CompilationUnitSyntax || _imports.ContainsKey(s)))
        {
            string path = FullPath(outer);

            foreach (string candidate in (_imports.GetValueOrDefault(outer) ?? []).Where(i => !ReferenceEquals(i, name)).Select(i => $"{path}.{string.Join('.', i)}").Prepend(path))
            {
                if (_namespaces.ContainsKey(candidate + suffix))
                {
                    return candidate + suffix;
                }
            }
        }

        return null;
    }

    /// <summary><c>using namespace A.B;</c> と <c>using A;</c> を、囲む範囲ごとに集める。</summary>
    private void CollectImports(CompilationUnitSyntax root)
    {
        List<(int Start, int End, SyntaxNode Node)>? scopes = null;

        for (int i = 0; i + 2 < _tokens.Length; i++)
        {
            if (_tokens[i].Text != "using")
            {
                continue;
            }

            int end = _tokens[i + 1].Text == "namespace" ? i + 2 : i + 1;
            List<string> name = [];

            while (end + 1 < _tokens.Length && _tokens[end].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                name.Add(_tokens[end++].Text);

                if (_tokens[end].Kind is not (ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken))
                {
                    break;
                }

                end++;
            }

            if (name.Count == 0 || end >= _tokens.Length || _tokens[end].Kind != ShaderSyntaxKind.SemicolonToken)
            {
                continue;
            }

            scopes ??= [.. root.DescendantNodesAndSelf().Select(n => (Node: (SyntaxNode)n, Braces: BracesOf(n))).Where(n => n.Braces is not null)
                .Select(n => (_index.GetValueOrDefault(n.Braces!.Value.Open, -1), _index.GetValueOrDefault(n.Braces!.Value.Close, -1), n.Node)).Where(n => n.Item1 >= 0 && n.Item2 >= 0)];

            SyntaxNode scope = scopes.Where(s => s.Start < i && i < s.End).OrderByDescending(s => s.Start).Select(s => s.Node).FirstOrDefault() ?? root;

            if (!_imports.TryGetValue(scope, out List<string[]>? names))
            {
                _imports.Add(scope, names = []);
            }

            names.Add([.. name]);
        }
    }

    private static (ShaderSyntaxToken Open, ShaderSyntaxToken Close)? BracesOf(SyntaxNode node) => node switch
    {
        NamespaceDeclarationSyntax declaration => (declaration.OpenBrace, declaration.CloseBrace),
        BlockStatementSyntax block => (block.OpenBrace, block.CloseBrace),
        _ => null,
    };
}
