using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>名前空間の中で宣言した名前を、修飾せずに参照できる位置かを判定する。</summary>
/// <remarks><c>using</c> は構文木に残らないため、トークンの並びから有効範囲を求める。規則は DXC 1.10 と FXC 10.1 の結果に合わせている。</remarks>
internal sealed class HlslNamespaces
{
    private readonly ShaderCompilation _compilation;
    private readonly AnalyzedProgram _program;
    private readonly Dictionary<ShaderSyntaxToken, (int Index, Scope Scope)> _positions = new(ReferenceEqualityComparer.Instance);
    private readonly List<(int Index, Scope Scope, string Name, bool IsNamespace)> _usings = [];
    private readonly Dictionary<string, HashSet<string>> _owners = new(StringComparer.Ordinal);
    private readonly HashSet<string> _spaces = new(StringComparer.Ordinal);
    private readonly HashSet<string> _scopedTypes = new(StringComparer.Ordinal);
    private HlslAggregateTypes? _types;
    private HashSet<string>? _valueNames;

    /// <summary>木の名前空間の宣言と <c>using</c> を集める。</summary>
    public HlslNamespaces(ShaderCompilation compilation, AnalyzedProgram program)
    {
        _compilation = compilation;
        _program = program;

        foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
        {
            Collect(declaration, string.Empty);
        }

        ShaderSyntaxToken[] tokens = [.. program.Tree.PreprocessResult.Tokens];

        // 有効範囲が必要なのは、名前空間か using を使用する木だけである。
        if (!tokens.Any(t => t.Text is "namespace" or "using"))
        {
            return;
        }

        Scope scope = new(null, null);

        for (int i = 0; i < tokens.Length; i++)
        {
            switch (tokens[i].Text)
            {
                case "{":
                    scope = new Scope(scope, NamespaceBefore(tokens, i));
                    break;

                case "}":
                    scope = scope.Parent ?? scope;
                    break;

                case "using" when i + 1 < tokens.Length:
                    int end = Array.FindIndex(tokens, i, t => t.Kind == ShaderSyntaxKind.SemicolonToken);

                    if (end > i + 1)
                    {
                        _usings.Add((end, scope, tokens[end - 1].Text, tokens[i + 1].Text == "namespace"));
                    }

                    break;

                default:
                    break;
            }

            _positions.TryAdd(tokens[i], (i, scope));
        }
    }

    /// <summary><c>using namespace</c> で取り込んだ名前空間の名前を、修飾せずに参照できる位置か。位置を特定できない場合は、どこかで取り込んでいるか。</summary>
    public bool Imports(string name, ShaderSyntaxToken at)
        => _positions.TryGetValue(at, out (int Index, Scope Scope) position)
            ? VisibleNamespaces(position.Index, position.Scope, []).Contains(name)
            : _usings.Any(u => u.IsNamespace && u.Name == name);

    /// <summary>名前を <c>using</c> で取り込んでいるか。</summary>
    public bool IsImported(string name) => _usings.Any(u => !u.IsNamespace && u.Name == name);

    /// <summary>識別子の宣言がすべて、参照できない名前空間の中にあるか。</summary>
    public bool Hides(IdentifierExpressionSyntax identifier)
    {
        if (!_owners.TryGetValue(identifier.Name, out HashSet<string>? owners)
            || !IsOutside(identifier.Identifier, identifier, owners)
            || identifier.Parent is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken }
            || IsPredefined(identifier.Name)
            || _program.Tree.PreprocessResult.Macros.ContainsKey(identifier.Name)
            || _compilation.GetExpressionTypeBinder(_program).ResolveName(identifier).Kind is DeclaredNameKind.Local or DeclaredNameKind.Undecidable)
        {
            return false;
        }

        // 囲む構造体とその基底のメンバーは、修飾せずに参照できる。
        if (identifier.Ancestors().Any(a => a is StructDeclarationSyntax or FunctionDeclarationSyntax { QualifierTokens.IsEmpty: false })
            && _program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.DescendantTokens().Any(t => t.Text == identifier.Name)))
        {
            return false;
        }

        // DXC は、実引数の型を宣言した名前空間からも関数を探す。
        return identifier.Parent is not InvocationExpressionSyntax call
            || !ReferenceEquals(call.Target, identifier)
            || call.ArgumentExpressions.All(a => (_types ??= new HlslAggregateTypes(_compilation, _program)).TypeOf(a) is { } type
                && _compilation.TypeSystem.TryDescribeNumeric(type.Name, out _));
    }

    /// <summary>配列の長さに書いた名前の宣言がすべて、参照できない名前空間の中にあるか。</summary>
    public bool HidesLength(ShaderSyntaxToken token, VariableDeclaratorSyntax array)
        => token.Kind == ShaderSyntaxKind.IdentifierToken
            && _owners.TryGetValue(token.Text, out HashSet<string>? owners)
            && IsOutside(token, array, owners)
            && !IsPredefined(token.Text)
            && !_program.Tree.PreprocessResult.Macros.ContainsKey(token.Text)
            && !_program.Tree.Root.DescendantNodesAndSelf().Any(n => n switch
            {
                VariableDeclaratorSyntax variable => variable.Name == token.Text && !variable.Ancestors().All(a => a is VariableDeclarationSyntax or NamespaceDeclarationSyntax or CompilationUnitSyntax),
                ParameterSyntax parameter => parameter.Name == token.Text,
                TemplateDeclarationSyntax template => template.ParameterNames.Contains(token.Text),
                _ => false,
            });

    /// <summary><c>C::X</c> の <c>C</c> が、定数バッファか変数だけの名前か。</summary>
    public bool IsValueOnly(IdentifierExpressionSyntax identifier)
    {
        string name = identifier.Name;

        if (_spaces.Contains(name) || _scopedTypes.Contains(name) || HlslDeclaredTypes.BuiltInNamespaces.Contains(name)
            || _compilation.UnanalyzedIdentifiers.Contains(name) || _program.Tree.PreprocessResult.Macros.ContainsKey(name))
        {
            return false;
        }

        _valueNames ??= ValueNames();
        return _valueNames.Contains(name);

        HashSet<string> ValueNames()
        {
            HashSet<string> values = [];
            HashSet<string> types = [];

            foreach (SyntaxNode node in _program.Tree.Root.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case ConstantBufferDeclarationSyntax { NameToken: { } buffer }:
                        values.Add(buffer.Text);
                        break;

                    case VariableDeclaratorSyntax variable:
                        values.Add(variable.Name);
                        break;

                    case StructDeclarationSyntax { Name: { } type }:
                        types.Add(type);
                        break;

                    case TemplateDeclarationSyntax template:
                        types.UnionWith(template.ParameterNames);
                        break;
                }
            }

            // enum と typedef の名前は、構文木の種類に関係なくトークンから集める。
            ShaderSyntaxToken[] tokens = [.. _program.Tree.Root.DescendantTokens()];

            bool isTypedef = false;

            for (int i = 1; i < tokens.Length; i++)
            {
                isTypedef |= tokens[i - 1].Text == "typedef";

                if (tokens[i - 1].Text is "enum" or "class" or "struct" or "interface" or "using")
                {
                    types.Add(tokens[i].Text);
                }
                else if (tokens[i].Kind == ShaderSyntaxKind.SemicolonToken)
                {
                    if (isTypedef)
                    {
                        types.Add(tokens[i - 1].Text);
                    }

                    isTypedef = false;
                }
            }

            values.ExceptWith(types);
            return values;
        }
    }

    /// <summary><c>M::X</c> の <c>X</c> が、名前空間 <c>M</c> に存在しないか。</summary>
    public bool LacksMember(MemberAccessExpressionSyntax access)
    {
        string? space = access.Target switch
        {
            IdentifierExpressionSyntax identifier => identifier.Name,
            MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } nested => nested.Name,
            _ => null,
        };

        return space is not null
            && access.DotToken.Kind == ShaderSyntaxKind.ColonColonToken
            && _spaces.Contains(space)
            && !HlslDeclaredTypes.BuiltInNamespaces.Contains(space)
            && !_scopedTypes.Contains(space)
            && !_usings.Any(u => u.Scope.Namespace == space)
            && !_compilation.UnanalyzedIdentifiers.Contains(access.Name)
            && !_program.Tree.PreprocessResult.Macros.ContainsKey(access.Name)
            && !(_owners.TryGetValue(access.Name, out HashSet<string>? owners) && owners.Contains(space))
            && !IsBufferMember(space, access);
    }

    /// <summary>FXC だけでコンパイルするか。</summary>
    private bool IsFxcOnly => _program.Tree.Language is HlslLanguageOptions options && HlslCompilerSets.Of(options) == HlslCompilerSet.Fxc;

    /// <summary>名前空間の中の <c>cbuffer</c> のメンバーで、<c>N::x</c> で参照できるものか。</summary>
    /// <remarks>DXC は、名前空間の最初の (<c>cbuffer</c> 以外の) 宣言より前にある <c>cbuffer</c> だけを参照できる。</remarks>
    private bool IsBufferMember(string space, MemberAccessExpressionSyntax access)
    {
        NamespaceDeclarationSyntax[] spaces = [.. _program.Tree.Root.DescendantNodesAndSelf().OfType<NamespaceDeclarationSyntax>().Where(n => n.Name == space)];

        return spaces.SelectMany(n => n.Members).OfType<ConstantBufferDeclarationSyntax>()
            .Any(b => b.Fields.Any(f => f.Variables.Any(v => v.Name == access.Name))
                && (IsFxcOnly || (spaces.SelectMany(n => n.Members).FirstOrDefault(d => d is not ConstantBufferDeclarationSyntax) is { } first && b.Span.Start < first.Span.Start && first.Span.Start < access.Span.Start)));
    }

    /// <summary>宣言しなくても参照できる名前か、宣言の位置を特定できない名前か。</summary>
    private bool IsPredefined(string name)
        => _compilation.UnanalyzedIdentifiers.Contains(name)
            || _compilation.Environment.IsDefinedByEngine(name)
            || _compilation.TypeSystem.ForTree(_program.Tree) is var types
                && (types.IsKnownFunction(name, _program.Tree) || types.IsKnownConstant(name) || types.IsBuiltInTypeName(name));

    /// <summary>名前を宣言した名前空間のすべてが、参照できない位置か。</summary>
    /// <param name="token">名前。</param>
    /// <param name="node">名前を含むノード。</param>
    /// <param name="owners">名前を宣言した名前空間。</param>
    public bool IsOutside(ShaderSyntaxToken token, ShaderSyntaxNode node, IReadOnlyCollection<string> owners)
    {
        if (owners.Contains(string.Empty) || !_positions.TryGetValue(token, out (int Index, Scope Scope) position))
        {
            return false;
        }

        // 名前空間の関数を外で定義した場合は、修飾に書いた名前空間の中と同じ名前を参照できる。
        HashSet<string> visible = VisibleNamespaces(
            position.Index,
            position.Scope,
            node.Ancestors().OfType<FunctionDeclarationSyntax>().SelectMany(f => f.QualifierTokens).Select(t => t.Text));

        return !owners.Any(visible.Contains)
            && !_usings.Any(u => !u.IsNamespace && u.Name == token.Text && u.Index < position.Index && Reaches(u.Scope, position.Scope, visible));
    }

    /// <summary>位置を囲む名前空間と、その位置で有効な <c>using namespace</c> の名前。</summary>
    private HashSet<string> VisibleNamespaces(int index, Scope scope, IEnumerable<string> qualifiers)
    {
        HashSet<string> visible = [.. qualifiers];

        for (Scope? current = scope; current is not null; current = current.Parent)
        {
            if (current.Namespace is { } name)
            {
                visible.Add(name);
            }
        }

        // 取り込んだ名前空間の中の using も有効になる。
        while (_usings.Any(u => u.IsNamespace && u.Index < index && Reaches(u.Scope, scope, visible) && visible.Add(u.Name)))
        {
        }

        return visible;
    }

    /// <summary><c>using</c> を書いた範囲が、位置を囲むか、参照できる名前空間か。</summary>
    private static bool Reaches(Scope declared, Scope position, HashSet<string> visible)
    {
        for (Scope? current = position; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, declared))
            {
                return true;
            }
        }

        return declared.Namespace is { } name && visible.Contains(name);
    }

    /// <summary>波括弧の前に書いた名前空間の名前。名前空間でない場合は <see langword="null"/>。</summary>
    private static string? NamespaceBefore(ShaderSyntaxToken[] tokens, int brace)
    {
        int first = brace - 1;

        while (first > 0 && (tokens[first].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.ColonColonToken) && tokens[first].Text != "namespace")
        {
            first--;
        }

        return first >= 0 && first < brace - 1 && tokens[first].Text == "namespace" ? tokens[brace - 1].Text : null;
    }

    private void Collect(DeclarationSyntax declaration, string owner)
    {
        switch (declaration)
        {
            case NamespaceDeclarationSyntax space:
                Add(space.Name, owner);
                _spaces.Add(space.Name);

                foreach (DeclarationSyntax member in space.Members)
                {
                    Collect(member, space.Name);
                }

                break;

            case TemplateDeclarationSyntax template:
                Collect(template.Declaration, owner);
                break;

            case FunctionDeclarationSyntax { QualifierTokens.IsEmpty: true } function:
                Add(function.Name, owner);
                break;

            case VariableDeclarationSyntax variables:
                foreach (VariableDeclaratorSyntax variable in variables.Variables)
                {
                    Add(variable.Name, owner);
                }

                break;

            // 名前空間の中の cbuffer のメンバーは、外からも修飾せずに参照する。HLSL 202x では、名前空間で修飾して参照する。
            case ConstantBufferDeclarationSyntax buffer:
                Add(buffer.Name, string.Empty);

                foreach (DeclarationSyntax member in buffer.Members)
                {
                    Collect(member, string.Empty);

                    if (Is202x)
                    {
                        Collect(member, owner);
                    }
                }

                break;

            case EnumDeclarationSyntax enumeration:
                Add(enumeration.Name, owner);
                _scopedTypes.Add(enumeration.Name);

                if (!enumeration.MembersNeedQualification)
                {
                    foreach (EnumMemberSyntax member in enumeration.Members)
                    {
                        Add(member.Name, owner);
                    }
                }

                break;

            case StructDeclarationSyntax structure:
                Add(structure.Name, owner);
                _scopedTypes.Add(structure.Name);
                break;

            // 内容を特定できない宣言の名前は、どこからでも参照できるものとする。
            default:
                foreach (ShaderSyntaxToken token in declaration.DescendantTokens())
                {
                    Add(token.Text, declaration is TypedefDeclarationSyntax ? owner : string.Empty);
                }

                break;
        }
    }

    private bool Is202x => _program.Tree.Language is HlslLanguageOptions { Dialects: { IsDefaultOrEmpty: false } dialects } && dialects.Any(d => d.LanguageVersion == HlslLanguageVersion.Hlsl202x);

    private void Add(string name, string owner)
    {
        if (!_owners.TryGetValue(name, out HashSet<string>? owners))
        {
            _owners[name] = owners = new HashSet<string>(StringComparer.Ordinal);
        }

        owners.Add(owner);
    }

    /// <summary>波括弧の範囲。</summary>
    private sealed class Scope(Scope? parent, string? name)
    {
        public Scope? Parent { get; } = parent;

        public string? Namespace { get; } = name;
    }
}
