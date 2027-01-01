using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>名前空間と型で修飾した名前 (<c>N::T</c>・<c>N.T</c>) のうち、その中に宣言が存在しないもの (E30027) を検査する。</summary>
/// <remarks>
/// 型引数・継承の並び・別名のように構文木に含まれない位置も調べるため、トークンから検索する。
/// 範囲の中で使用した名前は、宣言した名前と区別せずに、存在するものとみなす。
/// </remarks>
internal sealed class SlangQualifiedNameAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.UndeclaredIdentifier];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang || !compilation.HasCompleteDependencies)
        {
            return;
        }

        Model model = new();
        List<(AnalyzedProgram Program, Scope[] Scopes)> read = [];

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            // 括弧が対応しない場合は、宣言の範囲を特定できない。
            if (model.Read(program.Tree.PreprocessResult.Tokens) is not { } scopes)
            {
                return;
            }

            read.Add((program, scopes));
            model.Values.UnionWith(program.Tree.PreprocessResult.Macros.Keys);
            model.Values.UnionWith(program.Tree.Root.DescendantNodesAndSelf().OfType<TemplateDeclarationSyntax>().SelectMany(t => t.ParameterNames));
        }

        HashSet<(string, int)> reported = [];

        foreach ((AnalyzedProgram program, Scope[] scopes) in read)
        {
            // 型の名前で修飾した式は、メンバーの検査 (CF0312) が調べる。
            HashSet<ShaderSyntaxToken> members = new(
                program.Tree.Root.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Select(m => m.NameToken), ReferenceEqualityComparer.Instance);

            foreach ((ShaderSyntaxToken name, Scope? owner) in model.FindMissing(program.Tree.PreprocessResult.Tokens, scopes))
            {
                if (compilation.IsReportable(name) && !compilation.AppearsOutsideAnalyzedCode(name.Text) && !(members.Contains(name) && owner is { IsNamespace: false })
                    && (owner is not null || IsUnknown(compilation, program, name.Text))
                    && !compilation.Environment.IsDefinedByEngine(name.Text)
                    && name.GetLocation() is { } location && reported.Add((location.FilePath, location.Span.Start)))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        HlslRuleDescriptors.UndeclaredIdentifier, location, name.Text, owner is null ? "どこにも" : $"{(owner.IsNamespace ? "名前空間" : "型")} {owner.Name} の中に"));
                }
            }
        }
    }

    /// <summary>組み込みの型・名前空間・関数・定数の名前でもないか。</summary>
    private static bool IsUnknown(ShaderCompilation compilation, AnalyzedProgram program, string name)
        => !name.StartsWith("__", StringComparison.Ordinal) && name is not ("This" or "this" or "vk" or "linalg" or "slang" or "glsl" or "nvapi")
           && !compilation.TypeSystem.ForTree(program.Tree).IsBuiltInTypeName(name)
           && !compilation.TypeSystem.IsKnownConstant(name) && !compilation.TypeSystem.IsKnownFunction(name, program.Tree);

    /// <summary>名前空間か型の範囲。同じ名前空間の宣言は 1 つにまとめる。</summary>
    private sealed class Scope(string name, Scope? parent, bool isNamespace)
    {
        public string Name => name;

        public Scope? Parent => parent;

        /// <summary>名前空間と、ファイルの全体か。</summary>
        public bool IsNamespace => isNamespace;

        /// <summary>本体に現れる名前。</summary>
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Scope> Children { get; } = new(StringComparer.Ordinal);

        /// <summary><c>using</c> で取り込んだ名前空間の名前。</summary>
        public List<string[]> Imports { get; } = [];

        /// <summary>継承の並びの名前。型引数と修飾は含まない。</summary>
        public HashSet<string> Bases { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>すべての木の宣言。</summary>
    private sealed class Model
    {
        /// <summary>識別子として分割され、名前を表さないキーワード。</summary>
        private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
        {
            "namespace", "struct", "class", "interface", "enum", "extension", "__extension", "return", "using", "in", "out", "inout",
            "ref", "__ref", "__constref", "borrow", "const", "static", "uniform", "public", "internal", "private", "groupshared", "export",
            "extern", "no_diff", "nointerpolation", "precise", "mutating", "inline", "override", "else", "new", "is", "as", "case",
            "where", "throws", "each", "expand", "some", "dyn", "row_major", "column_major", "globallycoherent", "typedef", "typealias", "associatedtype",
        };

        private readonly Scope _global = new(string.Empty, null, isNamespace: true);

        /// <summary>型の名前ごとの範囲。<c>extension</c> は、対象の型の名前に含める。</summary>
        private readonly Dictionary<string, List<Scope>> _types = new(StringComparer.Ordinal);

        /// <summary>対象の型を特定できない <c>extension</c> の中の名前。</summary>
        private readonly HashSet<string> _anywhere = new(StringComparer.Ordinal);

        /// <summary>修飾として以外に使用した名前。</summary>
        private readonly HashSet<string> _mentioned = new(StringComparer.Ordinal);

        /// <summary>変数・仮引数・別名・型引数として宣言した名前。</summary>
        public HashSet<string> Values { get; } = new(StringComparer.Ordinal);

        /// <summary>トークンの並びから宣言を追加し、トークンごとの範囲を返す。括弧が対応しない場合は <see langword="null"/>。</summary>
        public Scope[]? Read(ImmutableArray<ShaderSyntaxToken> tokens)
        {
            Scope[] scopes = new Scope[tokens.Length];
            Stack<(Scope Scope, bool IsBody)> open = new();
            Scope current = _global;
            bool isBody = false;
            int header = 0;

            for (int i = 0; i < tokens.Length; i++)
            {
                ShaderSyntaxToken token = tokens[i];
                scopes[i] = current;

                switch (token.Kind)
                {
                    case ShaderSyntaxKind.OpenBraceToken:
                        open.Push((current, isBody));
                        (current, isBody) = Enter(tokens, header, i, current, isBody);
                        header = i + 1;
                        break;

                    case ShaderSyntaxKind.CloseBraceToken:
                        if (open.Count == 0)
                        {
                            return null;
                        }

                        (current, isBody) = open.Pop();
                        header = i + 1;
                        break;

                    case ShaderSyntaxKind.SemicolonToken:
                        if (PathAfterUsing(tokens, header, i) is { Length: > 0 } path)
                        {
                            current.Imports.Add(path);
                        }

                        header = i + 1;
                        break;

                    case ShaderSyntaxKind.IdentifierToken:
                        bool isQualifier = i + 1 < tokens.Length && IsSeparator(tokens[i + 1]);

                        if (!isQualifier && !(i > 0 && IsSeparator(tokens[i - 1])))
                        {
                            _mentioned.Add(token.Text);

                            // 関数の本体で使用した名前は、外側の範囲の宣言ではない。
                            if (!isBody)
                            {
                                current.Names.Add(token.Text);
                            }

                            if (i > 0 && DeclaresValue(tokens[i - 1]))
                            {
                                Values.Add(token.Text);
                            }
                        }

                        break;

                    default:
                        break;
                }
            }

            return open.Count == 0 ? scopes : null;
        }

        /// <summary>修飾した名前のうち、修飾の範囲に存在しないものと、その範囲。修飾の最初の名前が存在しない場合の範囲は <see langword="null"/>。</summary>
        public IEnumerable<(ShaderSyntaxToken Name, Scope? Owner)> FindMissing(ImmutableArray<ShaderSyntaxToken> tokens, Scope[] scopes)
        {
            int ignoredUntil = 0;

            for (int i = 0; i + 2 < tokens.Length; i++)
            {
                // モジュールの名前と、SPIR-V の命令は、修飾した名前ではない。
                if (tokens[i].Text is "import" or "__import" or "__include" or "implementing" or "module" && (i == 0 || tokens[i - 1].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken || tokens[i - 1].Text is "__exported" or "public"))
                {
                    ignoredUntil = IndexOf(tokens, ShaderSyntaxKind.SemicolonToken, i);
                }
                else if (tokens[i].Text == "spirv_asm" && tokens[i + 1].Kind == ShaderSyntaxKind.OpenBraceToken)
                {
                    ignoredUntil = IndexOf(tokens, ShaderSyntaxKind.CloseBraceToken, i);
                }

                if (i < ignoredUntil || tokens[i].Kind != ShaderSyntaxKind.IdentifierToken || Keywords.Contains(tokens[i].Text) || (i > 0 && IsSeparator(tokens[i - 1]) && !IsGlobal(tokens, i - 1)))
                {
                    continue;
                }

                int at = i;
                Scope? owner = i > 0 && IsSeparator(tokens[i - 1]) ? _global.Children.GetValueOrDefault(tokens[i].Text) : Resolve(scopes[i], tokens[i].Text);

                // 値のメンバーとは異なり、:: の左は必ず宣言の名前である。
                if (owner is null && tokens[i + 1].Kind == ShaderSyntaxKind.ColonColonToken && !_mentioned.Contains(tokens[i].Text) && !Values.Contains(tokens[i].Text))
                {
                    yield return (tokens[i], null);
                }

                while (owner is not null)
                {
                    int next = at + 1;

                    // Box<int>.Value の型引数を省略する。
                    if (next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.LessThanToken && !owner.IsNamespace)
                    {
                        next = SkipTypeArguments(tokens, next);
                    }

                    if (next <= 0 || next + 1 >= tokens.Length || !IsSeparator(tokens[next]) || tokens[next + 1].Kind != ShaderSyntaxKind.IdentifierToken)
                    {
                        break;
                    }

                    at = next + 1;
                    ShaderSyntaxToken name = tokens[at];

                    if (owner.Children.TryGetValue(name.Text, out Scope? inner))
                    {
                        owner = inner;
                        continue;
                    }

                    if (!name.Text.StartsWith("__", StringComparison.Ordinal) && !MayContain(owner, name.Text))
                    {
                        yield return (name, owner);
                    }

                    break;
                }
            }
        }

        /// <summary>名前が指す名前空間か型を、内側の範囲から順に検索する。ほかの宣言を指す可能性がある場合は <see langword="null"/>。</summary>
        private Scope? Resolve(Scope from, string name)
        {
            if (name == "This")
            {
                return from.IsNamespace || from.Name.Length == 0 ? null : from;
            }

            if (Values.Contains(name))
            {
                return null;
            }

            for (Scope? scope = from; scope is not null; scope = scope.Parent)
            {
                Scope[] found = [.. scope.Imports.Select(path => Follow(scope, path)).OfType<Scope>().Prepend(scope).Select(s => s.Children.GetValueOrDefault(name)).OfType<Scope>().Distinct()];

                if (found.Length > 0)
                {
                    return found is [{ } only] ? only : null;
                }
            }

            return null;
        }

        private static Scope? Follow(Scope from, string[] path)
        {
            for (Scope? scope = from; scope is not null; scope = scope.Parent)
            {
                if (path.Aggregate((Scope?)scope, (s, name) => s?.Children.GetValueOrDefault(name)) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        /// <summary>範囲の中に、その名前の宣言が存在する可能性があるか。</summary>
        private bool MayContain(Scope owner, string name)
        {
            if (owner.Names.Contains(name) || owner.Imports.Count > 0)
            {
                return true;
            }

            if (owner.IsNamespace)
            {
                return false;
            }

            if (_anywhere.Contains(name))
            {
                return true;
            }

            // 継承した型と、同じ名前の型の extension。組み込みのインターフェースのメンバーは特定できない。
            HashSet<string> visited = new(StringComparer.Ordinal) { owner.Name };
            Queue<string> pending = new([owner.Name]);

            while (pending.TryDequeue(out string? type))
            {
                if (!_types.TryGetValue(type, out List<Scope>? declarations))
                {
                    return true;
                }

                if (declarations.Any(d => d.Names.Contains(name) || d.Children.ContainsKey(name)))
                {
                    return true;
                }

                foreach (string inherited in declarations.SelectMany(d => d.Bases).Where(visited.Add))
                {
                    pending.Enqueue(inherited);
                }
            }

            // どの型にも、微分の型を追加する宣言が存在する可能性がある。
            return name is "Differential" or "DifferentialPtr";
        }

        /// <summary><c>{</c> の前の宣言から、本体の範囲を決める。</summary>
        private (Scope Scope, bool IsBody) Enter(ImmutableArray<ShaderSyntaxToken> tokens, int start, int brace, Scope current, bool isBody)
        {
            int keyword = -1;

            for (int i = start; i < brace && keyword < 0; i++)
            {
                if (tokens[i].Text is "namespace" or "struct" or "class" or "interface" or "enum" or "extension" or "__extension")
                {
                    keyword = i;
                }
                else if (tokens[i].Kind is ShaderSyntaxKind.EqualsToken)
                {
                    break;
                }
            }

            if (keyword < 0)
            {
                // 関数の本体。cbuffer などの本体のメンバーは、外側の範囲の名前として参照できる。
                return isBody || tokens[start..brace].Any(t => t.Kind == ShaderSyntaxKind.OpenParenToken) ? (new Scope(string.Empty, current, isNamespace: true), true) : (current, false);
            }

            int at = keyword + 1;

            if (tokens[keyword].Text == "namespace")
            {
                for (; at < brace; at++)
                {
                    if (tokens[at].Kind == ShaderSyntaxKind.IdentifierToken)
                    {
                        string name = tokens[at].Text;

                        if (!current.Children.TryGetValue(name, out Scope? space))
                        {
                            current.Children.Add(name, space = new Scope(name, current, isNamespace: true));
                        }

                        current = space;
                    }
                }

                return (current, false);
            }

            bool isExtension = tokens[keyword].Text is "extension" or "__extension";
            at += tokens[at].Text == "class" ? 1 : 0;
            HashSet<string> parameters = new(StringComparer.Ordinal);

            if (isExtension && tokens[at].Kind == ShaderSyntaxKind.LessThanToken)
            {
                int end = SkipTypeArguments(tokens, at);
                parameters.UnionWith(tokens[at..Math.Max(at, end)].Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text));
                at = end;
            }

            if (at < 0 || at >= brace || tokens[at].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                return (new Scope(string.Empty, current, isNamespace: true), isBody);
            }

            // extension の対象は、修飾の最後の名前。
            string declared = tokens[at].Text;

            for (; at + 2 < brace && isExtension && IsSeparator(tokens[at + 1]) && tokens[at + 2].Kind == ShaderSyntaxKind.IdentifierToken; at += 2)
            {
                declared = tokens[at + 2].Text;
            }

            Scope body = new(declared, current, isNamespace: false);

            if (!_types.TryGetValue(declared, out List<Scope>? same))
            {
                _types.Add(declared, same = []);
            }

            same.Add(body);
            body.Bases.UnionWith(BasesOf(tokens, at + 1, brace));

            // 構文木にない木 (構成ごとの木) の同じ宣言と、条件で分けた宣言は、_types で 1 つの型とみなす。
            if (!isExtension)
            {
                current.Children.TryAdd(declared, body);
                Values.UnionWith(GenericNames(tokens, at + 1, brace));
            }

            // 属性を付けた enum の列挙子は、外側の範囲の名前として参照できる場合がある。
            if (tokens[keyword].Text == "enum" && tokens[start].Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                current.Names.UnionWith(tokens.Skip(brace).TakeWhile(t => t.Kind != ShaderSyntaxKind.CloseBraceToken).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text));
            }

            if (isExtension && (parameters.Contains(declared) || (keyword > start && tokens[keyword - 1].Kind == ShaderSyntaxKind.GreaterThanToken)))
            {
                int depth = 0;

                for (int i = brace; i < tokens.Length; i++)
                {
                    depth += tokens[i].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                    if (depth == 0)
                    {
                        break;
                    }

                    _anywhere.Add(tokens[i].Text);
                }
            }

            return (body, false);
        }

        /// <summary>継承の並びと <c>where</c> の中の名前。</summary>
        private static IEnumerable<string> BasesOf(ImmutableArray<ShaderSyntaxToken> tokens, int start, int brace)
        {
            int at = tokens[start].Kind == ShaderSyntaxKind.LessThanToken ? SkipTypeArguments(tokens, start) : start;

            if (at < 0 || at >= brace || tokens[at].Kind != ShaderSyntaxKind.ColonToken)
            {
                yield break;
            }

            for (at++; at < brace && tokens[at].Text != "where"; at++)
            {
                if (tokens[at].Kind == ShaderSyntaxKind.LessThanToken)
                {
                    at = SkipTypeArguments(tokens, at) - 1;

                    if (at < 0)
                    {
                        yield break;
                    }
                }
                else if (tokens[at].Kind != ShaderSyntaxKind.CommaToken && !IsSeparator(tokens[at]) && !IsSeparator(tokens[at + 1]))
                {
                    yield return tokens[at].Text;
                }
            }
        }

        private static IEnumerable<string> GenericNames(ImmutableArray<ShaderSyntaxToken> tokens, int start, int brace)
            => tokens[start].Kind != ShaderSyntaxKind.LessThanToken || SkipTypeArguments(tokens, start) is not (> 0 and var end) || end > brace
                ? []
                : Enumerable.Range(start + 1, end - start - 1).Where(i => tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken).Select(i => tokens[i].Text);

        private static string[] PathAfterUsing(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end)
            => start < end && tokens[start].Text == "using"
                ? [.. tokens[(start + 1)..end].Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && t.Text != "namespace").Select(t => t.Text)]
                : [];

        /// <summary>次の名前が、値か別名の宣言になるトークンか。</summary>
        private static bool DeclaresValue(ShaderSyntaxToken previous)
            => previous.Kind is ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseBracketToken or ShaderSyntaxKind.AsteriskToken
               || (previous.Kind != ShaderSyntaxKind.CommaToken && previous.Text.Length > 0 && (char.IsLetter(previous.Text[0]) || previous.Text[0] == '_')
                   && !Keywords.Contains(previous.Text));

        private static bool IsSeparator(ShaderSyntaxToken token) => token.Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken;

        /// <summary><c>::name</c> の形の、最初の <c>::</c> か。</summary>
        private static bool IsGlobal(ImmutableArray<ShaderSyntaxToken> tokens, int at)
            => tokens[at].Kind == ShaderSyntaxKind.ColonColonToken && (at == 0 || tokens[at - 1].Kind is not (ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken) || Keywords.Contains(tokens[at - 1].Text));

        private static int IndexOf(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxKind kind, int start)
        {
            for (int i = start; i < tokens.Length; i++)
            {
                if (tokens[i].Kind == kind)
                {
                    return i;
                }
            }

            return tokens.Length;
        }

        /// <summary><c>&lt;</c> に対応する <c>&gt;</c> の次の位置。型引数の並びでない場合は -1。</summary>
        private static int SkipTypeArguments(ImmutableArray<ShaderSyntaxToken> tokens, int start)
        {
            int depth = 0;

            for (int i = start; i < tokens.Length; i++)
            {
                switch (tokens[i].Kind)
                {
                    case ShaderSyntaxKind.LessThanToken:
                        depth++;
                        break;

                    case ShaderSyntaxKind.GreaterThanToken:
                        depth--;
                        break;

                    case ShaderSyntaxKind.GreaterThanGreaterThanToken:
                        depth -= 2;
                        break;

                    case ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken:
                        return -1;

                    default:
                        break;
                }

                if (depth <= 0)
                {
                    return i + 1;
                }
            }

            return -1;
        }
    }
}
