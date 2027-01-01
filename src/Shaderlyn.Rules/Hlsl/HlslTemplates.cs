using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>HLSL 2021 のテンプレートの引数を宣言に当てはめて、型と定数式の値を求める。</summary>
/// <remarks>
/// 部分特殊化・型の別名・<c>static const</c> のメンバーを、C++ と同じ規則で解決する。規則は DXC 1.10 の結果で確認した。
/// 構成によって異なる宣言と、可変長の仮引数を使用する場合は、特定できないものとして扱う。
/// </remarks>
internal sealed partial class HlslTemplates
{
    private const int MaxDepth = 48;

    private static readonly ConditionalWeakTable<AnalyzedProgram, StrongBox<HlslTemplates?>> Cache = [];

    private readonly ShaderCompilation _compilation;
    private readonly AnalyzedProgram _program;
    private readonly ConditionMap _conditions;
    private readonly ExpressionTypeBinder _binder;
    private readonly HlslAggregateTypes _types;
    private readonly Dictionary<string, Space> _namespaces = new(StringComparer.Ordinal);
    private readonly Dictionary<SyntaxNode, Space> _structures = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, (StructDeclarationSyntax Structure, HlslTemplateBindings Bindings)?> _instances = new(StringComparer.Ordinal);
    private readonly Dictionary<(SyntaxNode Declaration, string Bindings), HlslTemplateValue?> _values = [];
    private readonly HashSet<(SyntaxNode Declaration, string Bindings)> _evaluating = [];

    /// <summary>接尾辞のないリテラルの型が、int か float に決まるか (HLSL 202x)。</summary>
    private readonly bool _hasTypedLiterals;

    /// <summary>前方宣言だけで、引数に当てはまる中身の宣言が存在しない型。</summary>
    private readonly HashSet<string> _undefined = new(StringComparer.Ordinal);

    private HlslTemplates(ShaderCompilation compilation, AnalyzedProgram program)
    {
        _compilation = compilation;
        _program = program;
        _conditions = compilation.GetConditionMap();
        _binder = compilation.GetExpressionTypeBinder(program);
        _types = new HlslAggregateTypes(compilation, program);
        _hasTypedLiterals = HasTypedLiterals(program);
        Collect(NamespaceOf(string.Empty), program.Tree.Root.Declarations);
    }

    /// <summary>木をコンパイルする HLSL のバージョンが、すべて 202x か。</summary>
    internal static bool HasTypedLiterals(AnalyzedProgram program)
        => program.Tree.Language is Shaderlyn.Hlsl.Parsing.HlslLanguageOptions { Dialects: { IsDefaultOrEmpty: false } dialects }
           && dialects.All(d => d.LanguageVersion >= Shaderlyn.Hlsl.Parsing.HlslLanguageVersion.Hlsl202x);

    /// <summary>木のテンプレートを解決する仕組みを返す。テンプレートも線形代数の行列と変換も使用しない木では <see langword="null"/>。</summary>
    public static HlslTemplates? For(ShaderCompilation compilation, AnalyzedProgram program)
        => Cache.GetValue(program, p => new(
            !compilation.IsSlang && p.Tree.Language is Shaderlyn.Hlsl.Parsing.HlslLanguageOptions && p.Tree.Root.DescendantNodesAndSelf().Any(n => n is TemplateDeclarationSyntax or TypeSyntax { NameToken.Text: "__builtin_LinAlgMatrix" } or MemberAccessExpressionSyntax { NameToken.Text: "__builtin_LinAlg_Convert" })
                ? new HlslTemplates(compilation, p)
                : null)).Value;

    /// <summary>名前空間か構造体の中で宣言した名前。</summary>
    private sealed class Space(string path)
    {
        /// <summary>名前空間の修飾した名前。構造体では空。</summary>
        public string Path { get; } = path;

        public Dictionary<string, List<SyntaxNode>> Members { get; } = new(StringComparer.Ordinal);

        /// <summary><c>using namespace</c> で取り込んだ名前空間の、書かれた名前。</summary>
        public List<string> Imports { get; } = [];

        public void Add(string name, SyntaxNode node)
        {
            if (!Members.TryGetValue(name, out List<SyntaxNode>? nodes))
            {
                Members.Add(name, nodes = []);
            }

            nodes.Add(node);
        }
    }

    private Space NamespaceOf(string path)
    {
        if (!_namespaces.TryGetValue(path, out Space? space))
        {
            _namespaces.Add(path, space = new Space(path));
        }

        return space;
    }

    private Space SpaceOf(StructDeclarationSyntax structure)
    {
        if (!_structures.TryGetValue(structure, out Space? space))
        {
            _structures.Add(structure, space = new Space(string.Empty));
            Collect(space, structure.Members.OfType<DeclarationSyntax>());
        }

        return space;
    }

    private void Collect(Space space, IEnumerable<DeclarationSyntax> declarations)
    {
        foreach (DeclarationSyntax declaration in declarations)
        {
            switch (declaration)
            {
                case NamespaceDeclarationSyntax nested:
                    string path = space.Path.Length == 0 ? nested.Name : $"{space.Path}::{nested.Name}";
                    space.Add(nested.Name, nested);
                    Collect(NamespaceOf(path), nested.Members.OfType<DeclarationSyntax>());
                    break;

                case TemplateDeclarationSyntax template when NameOf(template.Declaration) is { } name:
                    space.Add(name, template);
                    break;

                case FunctionDeclarationSyntax { QualifierTokens.IsEmpty: false }:
                    break;

                case VariableDeclarationSyntax variables:
                    foreach (VariableDeclaratorSyntax variable in variables.Variables)
                    {
                        space.Add(variable.Name, variable);
                    }

                    break;

                case ConstantBufferDeclarationSyntax buffer:
                    Collect(space, buffer.Members.OfType<DeclarationSyntax>());
                    break;

                case EnumDeclarationSyntax enumeration:
                    space.Add(enumeration.Name, enumeration);

                    if (!enumeration.MembersNeedQualification)
                    {
                        foreach (EnumMemberSyntax member in enumeration.Members)
                        {
                            space.Add(member.Name, member);
                        }
                    }

                    break;

                case IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, { Text: "namespace" }, .. var imported, _] }:
                    space.Imports.Add(string.Concat(imported.Select(t => t.Text)));
                    break;

                case IncompleteDeclarationSyntax { Tokens: [{ Text: "_Static_assert" or "static_assert" }, ..] }:
                    break;

                // 内容を特定できない宣言の名前は、特定できないものとして扱う。
                case IncompleteDeclarationSyntax incomplete when AliasTokens(incomplete) is null && !IsForward(incomplete):
                    foreach (ShaderSyntaxToken token in incomplete.Tokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken))
                    {
                        space.Add(token.Text, incomplete);
                    }

                    break;

                default:
                    if (NameOf(declaration) is { } declared)
                    {
                        space.Add(declared, declaration);
                    }

                    break;
            }
        }
    }

    /// <summary>構造体・関数・型の別名の名前。</summary>
    private static string? NameOf(DeclarationSyntax declaration) => declaration switch
    {
        StructDeclarationSyntax structure => structure.Name,
        FunctionDeclarationSyntax function => function.Name,
        TypedefDeclarationSyntax typedef => AliasName(typedef.Tokens),
        IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, { Kind: ShaderSyntaxKind.IdentifierToken } name, { Kind: ShaderSyntaxKind.EqualsToken }, ..] } => name.Text,
        IncompleteDeclarationSyntax { Tokens: [_, { } name, ..] } when IsForward(declaration) => name.Text,
        _ => null,
    };

    /// <summary>構造体の前方宣言 (<c>struct S;</c>) か。テンプレートの場合も含む。</summary>
    private static bool IsForward(SyntaxNode declaration)
        => (declaration is TemplateDeclarationSyntax template ? template.Declaration : declaration)
            is IncompleteDeclarationSyntax { Tokens: [{ Text: "struct" or "class" }, { Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.SemicolonToken }] };

    /// <summary>型の別名が表す型のトークン。別名の宣言でなければ <see langword="null"/>。</summary>
    internal static ImmutableArray<ShaderSyntaxToken>? AliasTokens(SyntaxNode declaration)
    {
        switch (declaration)
        {
            case IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, { Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.EqualsToken }, .. var aliased, { Kind: ShaderSyntaxKind.SemicolonToken }] }:
                return aliased;

            // typedef float A[2]; の A は、float[2] の別名である。
            case TypedefDeclarationSyntax { Tokens: var tokens } when AliasName(tokens) is not null:
                int name = AliasIndex(tokens);
                return [.. tokens[..name], .. tokens[(name + 1)..]];

            default:
                return null;
        }
    }

    private static string? AliasName(ImmutableArray<ShaderSyntaxToken> tokens) => AliasNameToken(tokens)?.Text;

    /// <summary><c>typedef</c> で宣言する名前。</summary>
    internal static ShaderSyntaxToken? AliasNameToken(ImmutableArray<ShaderSyntaxToken> tokens)
        => AliasIndex(tokens) is > 0 and var index && tokens[index].Kind == ShaderSyntaxKind.IdentifierToken ? tokens[index] : null;

    private static int AliasIndex(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int index = tokens.Length - 1;

        while (index > 0 && tokens[index].Kind == ShaderSyntaxKind.CloseBracketToken)
        {
            while (index > 0 && tokens[index].Kind != ShaderSyntaxKind.OpenBracketToken)
            {
                index--;
            }

            index--;
        }

        return index;
    }

    /// <summary>宣言が、どの構成にも同じ内容で存在するか。</summary>
    private bool AlwaysExists(SyntaxNode node) => node is not ShaderSyntaxNode shader || _conditions.GetCondition(shader).IsAlways;

    /// <summary>構造体の引数に当てはまる宣言と、その中の名前に対応する引数を返す。</summary>
    /// <returns>特殊化を含めて 1 つに決まらない場合は <see langword="null"/>。</returns>
    private (StructDeclarationSyntax Structure, HlslTemplateBindings Bindings)? InstanceOf(HlslTemplateType type)
    {
        if (type.IsArray || type.Declaration is null || !type.IsKnown)
        {
            return null;
        }

        string key = type.Key;

        if (!_instances.TryGetValue(key, out (StructDeclarationSyntax, HlslTemplateBindings)? instance))
        {
            _instances[key] = null;
            _instances[key] = instance = SelectInstance(type);
        }

        return instance;
    }

    private (StructDeclarationSyntax, HlslTemplateBindings)? SelectInstance(HlslTemplateType type)
    {
        if (type.Declaration is StructDeclarationSyntax plain)
        {
            return AlwaysExists(plain) ? (plain, type.Outer with { This = type }) : null;
        }

        if (type.Declaration is not TemplateDeclarationSyntax primary || !AlwaysExists(primary) || NameOf(primary.Declaration) is not { } name)
        {
            return null;
        }

        List<(TemplateDeclarationSyntax Template, StructDeclarationSyntax Structure, HlslTemplateBindings Bindings)> matches = [];

        foreach (TemplateDeclarationSyntax candidate in SiblingsOf(primary, name).OfType<TemplateDeclarationSyntax>())
        {
            if (candidate.Declaration is not StructDeclarationSyntax { SpecializationTokens: { IsEmpty: false } written } specialized)
            {
                continue;
            }

            if (!AlwaysExists(candidate))
            {
                return null;
            }

            HlslTemplateBindings pattern = Placeholders(candidate, type.Outer);
            Reader reader = new(this, written, candidate, pattern, 0);

            if (reader.ReadSpecialization() is not { } arguments || arguments.Length != type.Arguments.Length)
            {
                return null;
            }

            Deduction deduction = new(candidate, type.Outer);

            switch (deduction.UnifyAll(arguments, type.Arguments))
            {
                case null:
                    return null;

                case true when deduction.Complete() is { } bindings:
                    matches.Add((candidate, specialized, bindings with { This = type }));
                    break;
            }
        }

        if (matches.Count == 0)
        {
            if (primary.Declaration is not StructDeclarationSyntax general)
            {
                _undefined.Add(type.Key);
                return null;
            }

            ImmutableArray<HlslTemplateParameter> parameters = HlslTemplateParameter.Read(primary);
            HlslTemplateBindings bindings = type.Outer with { This = type };

            for (int i = 0; i < parameters.Length && i < type.Arguments.Length; i++)
            {
                bindings = bindings.With(parameters[i].Name, type.Arguments[i]);
            }

            return (general, bindings);
        }

        // 当てはまる特殊化が複数ある場合は、仮引数を持たないもの (template <>) が優先される。それ以外の優先順は求めない。
        return matches.Count == 1 ? (matches[0].Structure, matches[0].Bindings)
            : matches.Where(m => m.Template.ParameterNames.IsEmpty).ToArray() is [{ } full] ? (full.Structure, full.Bindings)
            : null;
    }

    /// <summary>同じ場所で宣言した、同じ名前の宣言。</summary>
    private IEnumerable<SyntaxNode> SiblingsOf(SyntaxNode declaration, string name)
    {
        Space space = declaration.Parent is StructDeclarationSyntax owner ? SpaceOf(owner) : NamespaceOf(PathOf(declaration));
        return space.Members.TryGetValue(name, out List<SyntaxNode>? nodes) ? nodes : [];
    }

    /// <summary>宣言を囲む名前空間の、修飾した名前。</summary>
    private static string PathOf(SyntaxNode node)
        => string.Join("::", node.Ancestors().OfType<NamespaceDeclarationSyntax>().Select(n => n.Name).Reverse());

    /// <summary>仮引数をまだ決まっていないものとした対応。</summary>
    private static HlslTemplateBindings Placeholders(TemplateDeclarationSyntax template, HlslTemplateBindings outer)
    {
        foreach (HlslTemplateParameter parameter in HlslTemplateParameter.Read(template))
        {
            outer = outer.With(parameter.Name, parameter.IsType
                ? HlslTemplateType.Of(parameter.Name) with { Placeholder = parameter.Name }
                : new HlslTemplateArgument(null) { Placeholder = parameter.Name });
        }

        return outer;
    }

    /// <summary>名前が表すもの。</summary>
    /// <param name="Nodes">宣言。テンプレートの仮引数・組み込みの型・見つからない名前では空。</param>
    /// <param name="Bindings">宣言の位置の、テンプレートの引数。</param>
    /// <param name="Argument">テンプレートの仮引数の場合、対応する引数。</param>
    private readonly record struct Named(IReadOnlyList<SyntaxNode> Nodes, HlslTemplateBindings Bindings, HlslTemplateArgument? Argument = null)
    {
        /// <summary>名前が存在しないと判明したか。修飾した名前だけで判定する。</summary>
        public bool IsMissing { get; init; }
    }

    /// <summary>修飾していない名前を、位置から外側へ順に探す。</summary>
    /// <returns>見つからない場合は <see langword="null"/>。</returns>
    private Named? Lookup(string name, SyntaxNode at, HlslTemplateBindings bindings)
    {
        HashSet<string> imported = new(StringComparer.Ordinal);

        foreach (SyntaxNode scope in at.Ancestors().Prepend(at))
        {
            switch (scope)
            {
                case TemplateDeclarationSyntax template when HlslTemplateParameter.Read(template).Any(p => p.Name == name):
                    return new Named([], bindings, bindings.Values.TryGetValue(name, out HlslTemplateArgument argument) ? argument : default);

                case BlockStatementSyntax block:
                    foreach (DeclarationSyntax local in block.ChildNodesAndTokens().Select(c => c.Node).OfType<LocalDeclarationStatementSyntax>().Select(s => s.Declaration))
                    {
                        if (local is IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, { Text: "namespace" }, .. var space, _] })
                        {
                            imported.Add(string.Concat(space.Select(t => t.Text)));
                        }
                        else if (NameOf(local) == name || local is EnumDeclarationSyntax { Name: var enumeration } && enumeration == name)
                        {
                            return new Named([local], bindings);
                        }
                        else if (local is EnumDeclarationSyntax { MembersNeedQualification: false } members && members.Members.FirstOrDefault(m => m.Name == name) is { } enumerator)
                        {
                            return new Named([enumerator], bindings);
                        }
                    }

                    break;

                case FunctionDeclarationSyntax function:
                    if (LocalVariable(name, at) is { } variable)
                    {
                        return new Named([variable], bindings);
                    }

                    // 構造体の外で定義したメソッドの中の名前は、構造体のメンバーも指しうる。
                    if (!function.QualifierTokens.IsEmpty)
                    {
                        return new Named([], bindings, default(HlslTemplateArgument));
                    }

                    break;

                case StructDeclarationSyntax structure:
                    if (structure.Name == name)
                    {
                        // 特殊化の中でも、名前は特殊化の元のテンプレートを指す。
                        return new Named(structure.Parent is TemplateDeclarationSyntax own ? [.. SiblingsOf(own, name)] : [structure], bindings);
                    }

                    Named member = MemberOf(structure, bindings, name, 0);

                    if (!member.IsMissing)
                    {
                        return member;
                    }

                    break;

                case NamespaceDeclarationSyntax or CompilationUnitSyntax:
                    string path = scope is NamespaceDeclarationSyntax inner ? string.Join("::", new[] { PathOf(inner), inner.Name }.Where(p => p.Length > 0)) : string.Empty;

                    if (FindIn(path, name, [], imported) is { Count: > 0 } nodes)
                    {
                        return new Named(nodes, HlslTemplateBindings.Empty);
                    }

                    break;
            }
        }

        return null;
    }

    /// <summary>名前空間と、そこで取り込んだ名前空間から名前を探す。</summary>
    private List<SyntaxNode> FindIn(string path, string name, HashSet<string> visited, HashSet<string>? imported = null)
    {
        List<SyntaxNode> found = [];

        if (!visited.Add(path) || !_namespaces.TryGetValue(path, out Space? space))
        {
            return found;
        }

        if (space.Members.TryGetValue(name, out List<SyntaxNode>? own))
        {
            found.AddRange(own);
        }

        foreach (string import in space.Imports.Concat(imported ?? []))
        {
            foreach (string target in Enclosing(path).Select(p => p.Length == 0 ? import : $"{p}::{import}").Where(_namespaces.ContainsKey).Take(1))
            {
                found.AddRange(FindIn(target, name, visited));
            }
        }

        // 前方宣言は、中身の宣言が存在しない場合だけ使用する。
        return found.Any(n => !IsForward(n)) && !found.TrueForAll(n => n is TemplateDeclarationSyntax { Declaration: StructDeclarationSyntax { SpecializationTokens.IsEmpty: false } } || IsForward(n))
            ? [.. found.Where(n => !IsForward(n)).Distinct()]
            : [.. found.Where((n, i) => !IsForward(n) || found.FindIndex(IsForward) == i).Distinct()];
    }

    /// <summary>名前が型の別名の場合に、別名が表す型のトークンを返す。</summary>
    internal ImmutableArray<ShaderSyntaxToken>? AliasedTokens(string name, SyntaxNode at)
    {
        lock (_values)
        {
            return Lookup(name, at, HlslTemplateBindings.Empty) is { Argument: null, Nodes: [{ } declaration] } ? AliasTokens(declaration) : null;
        }
    }

    /// <summary>組み込みの型か構造体のテンプレートの、指定した位置の仮引数が型を受け取るか。特定できない場合も <see langword="false"/>。</summary>
    /// <param name="path"><c>::</c> で区切った、テンプレートの名前。</param>
    /// <param name="index">仮引数の位置。</param>
    /// <param name="at">名前を解決する位置。</param>
    internal bool IsTypeParameter(ImmutableArray<string> path, int index, SyntaxNode at)
    {
        IReadOnlyList<SyntaxNode> declarations;

        lock (_values)
        {
            declarations = path is [{ } only]
                ? Lookup(only, at, HlslTemplateBindings.Empty)?.Nodes ?? []
                : FindIn(string.Join("::", path.SkipLast(1)), path[^1], []);
        }

        return declarations.Count == 0
            ? path.Length == 1 && BuiltInTypeArgumentAnalyzer.IsTypeParameter(path[0], index)
            : declarations.All(d => d is TemplateDeclarationSyntax { Declaration: StructDeclarationSyntax { SpecializationTokens.IsEmpty: true } or IncompleteDeclarationSyntax } template
                                    && HlslTemplateParameter.Read(template) is var parameters && index < parameters.Length && parameters[index].IsType);
    }

    /// <summary>値を通して呼び出す、テンプレートの構造体のメソッドの宣言。特定できない場合は <see langword="null"/>。</summary>
    internal (string Owner, ImmutableArray<FunctionDeclarationSyntax> Methods)? MethodsOf(MemberAccessExpressionSyntax access)
    {
        lock (_values)
        {
            return FindMethods(access);
        }
    }

    private (string Owner, ImmutableArray<FunctionDeclarationSyntax> Methods)? FindMethods(MemberAccessExpressionSyntax access)
        => TypeOf(access.Target, access.Ancestors().OfType<TemplateDeclarationSyntax>().Reverse().Aggregate(HlslTemplateBindings.Empty, (outer, t) => Placeholders(t, outer))) is { IsArray: false } declared
           && (declared is { Name: "ConstantBuffer" or "TextureBuffer", Declaration: null, Arguments: [{ Type: { } element }] } ? element : declared) is { Declaration: TemplateDeclarationSyntax template } type
           && (type.IsKnown ? InstanceOf(type) : GeneralOf(template)) is { } instance
           && MemberOf(instance.Structure, instance.Bindings, access.Name, 0).Nodes is { Count: > 0 } nodes && nodes.All(AlwaysExists)
           && nodes.Select(n => n as FunctionDeclarationSyntax ?? (n as TemplateDeclarationSyntax)?.Declaration as FunctionDeclarationSyntax).ToArray() is var methods && methods.All(m => m is not null)
                ? (type.ToString(), [.. methods!])
                : null;

    /// <summary>特殊化の存在しない構造体のテンプレートの中身。引数が決まっていない場合に使用する。</summary>
    private (StructDeclarationSyntax Structure, HlslTemplateBindings Bindings)? GeneralOf(TemplateDeclarationSyntax template)
        => template.Declaration is StructDeclarationSyntax { NameToken: { } name } structure && SiblingsOf(template, name.Text).Count() == 1
            ? (structure, Placeholders(template, HlslTemplateBindings.Empty))
            : null;

    /// <summary>型の中身が、どこにも宣言されていないか。</summary>
    private bool IsUndefined(HlslTemplateType type)
        => type.Declaration is { } declaration && type.IsKnown
           && (declaration is IncompleteDeclarationSyntax || (InstanceOf(type with { Dimensions = [] }) is null && _undefined.Contains((type with { Dimensions = [] }).Key)));

    /// <summary>名前空間と、それを囲む名前空間の名前を、内側から順に返す。</summary>
    private static IEnumerable<string> Enclosing(string path)
    {
        while (path.Length > 0)
        {
            yield return path;
            path = path.LastIndexOf("::", StringComparison.Ordinal) is >= 0 and var index ? path[..index] : string.Empty;
        }

        yield return string.Empty;
    }

    /// <summary>構造体と、その基底の構造体のメンバーを探す。</summary>
    /// <returns>基底の構造体を特定できず、メンバーがあるか不明な場合は、宣言も引数もない結果。</returns>
    private Named MemberOf(StructDeclarationSyntax structure, HlslTemplateBindings bindings, string name, int depth)
    {
        if (SpaceOf(structure).Members.TryGetValue(name, out List<SyntaxNode>? nodes))
        {
            return new Named(nodes, bindings);
        }

        if (structure.BaseType is not { } parent)
        {
            return new Named([], bindings) { IsMissing = true };
        }

        return depth < 8 && new Reader(this, TokensOf(parent), structure.Parent is TemplateDeclarationSyntax template ? template : structure.Parent!, bindings, depth).ReadWholeType() is { } type && InstanceOf(type) is { } instance
            ? MemberOf(instance.Structure, instance.Bindings, name, depth + 1)
            : new Named([], bindings, default(HlslTemplateArgument));
    }

    /// <summary>位置から参照できる、関数の中の変数か仮引数。</summary>
    private SyntaxNode? LocalVariable(string name, SyntaxNode at)
    {
        if (at is not ShaderSyntaxNode node)
        {
            return null;
        }

        FunctionDeclarationSyntax? function = node.Ancestors().Prepend(node).OfType<FunctionDeclarationSyntax>().FirstOrDefault();

        // 仮引数と変数の宣言を先に調べる。ほとんどの名前は、関数の中の変数ではない。
        if (function is null || !LocalNames(function).TryGetValue(name, out List<SyntaxNode>? declared))
        {
            return null;
        }

        if (declared.Count == 1)
        {
            return declared[0];
        }

        // 内側のブロックの宣言を優先する。
        HashSet<SyntaxNode> enclosing = [.. node.Ancestors()];
        return declared.Where(d => d is ParameterSyntax || d.Ancestors().FirstOrDefault(a => a is BlockStatementSyntax or ForStatementSyntax) is { } block && enclosing.Contains(block))
            .MaxBy(d => d.Ancestors().Count());
    }

    private readonly Dictionary<FunctionDeclarationSyntax, Dictionary<string, List<SyntaxNode>>> _locals = [];

    private Dictionary<string, List<SyntaxNode>> LocalNames(FunctionDeclarationSyntax function)
    {
        if (!_locals.TryGetValue(function, out Dictionary<string, List<SyntaxNode>>? names))
        {
            _locals.Add(function, names = new(StringComparer.Ordinal));

            foreach (SyntaxNode node in function.ParameterList.Cast<SyntaxNode>().Concat(function.Body?.DescendantNodesAndSelf().Where(n => n is VariableDeclaratorSyntax && !n.Ancestors().TakeWhile(a => a != function).Any(a => a is StructDeclarationSyntax)) ?? []))
            {
                string name = node is ParameterSyntax parameter ? parameter.Name : ((VariableDeclaratorSyntax)node).Name;

                if (!names.TryGetValue(name, out List<SyntaxNode>? nodes))
                {
                    names.Add(name, nodes = []);
                }

                nodes.Add(node);
            }
        }

        return names;
    }

    /// <summary>型の構文のトークンを、書いた順に返す。</summary>
    internal static ImmutableArray<ShaderSyntaxToken> TokensOf(TypeSyntax type)
        =>
        [
            .. type.ModifierTokens.Where(t => t.Text is "unsigned"),
            .. type.QualifierTokens,
            type.NameToken,
            .. type.OpenAngle is { } open ? [open, .. type.TemplateArguments, .. type.CloseAngle is { } close ? [close] : ImmutableArray<ShaderSyntaxToken>.Empty] : ImmutableArray<ShaderSyntaxToken>.Empty,
            .. type.NestedTypeTokens,
            .. type.AnnotationTokens,
            .. type.ArrayRanks.IsDefaultOrEmpty ? [] : type.ArrayRanks[..^type.AliasedRankCount],
        ];

    /// <summary>式のトークンを、名前の修飾を含めて返す。</summary>
    internal static ImmutableArray<ShaderSyntaxToken> TokensOf(ExpressionSyntax expression)
    {
        ImmutableArray<ShaderSyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        Append(expression);
        return tokens.ToImmutable();

        void Append(ShaderSyntaxNode node)
        {
            if (node is GenericNameExpressionSyntax generic)
            {
                tokens.AddRange(generic.QualifierTokens);
            }

            foreach (ShaderNodeOrToken child in node.ChildNodesAndTokens())
            {
                if (child.Token is { } token)
                {
                    tokens.Add(token);
                }
                else if (child.Node is { } inner)
                {
                    Append(inner);
                }
            }
        }
    }
}
