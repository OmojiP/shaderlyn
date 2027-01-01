using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

/// <summary>HLSL の型の名前が、宣言されているか、コンパイラに組み込まれているかを判定する。</summary>
/// <remarks>
/// 組み込みの型は DXC 1.10 と FXC 10.1 の実測に基づく。
/// 宣言は有効範囲と構成を区別せずに集める。明示のビット幅の型と DX9 のサンプラーは CompileTargetAnalyzer が報告する。
/// </remarks>
internal sealed class HlslDeclaredTypes(ShaderCompilation compilation)
{
    /// <summary>どちらのコンパイラでも使用できる型のうち、<see cref="HlslKeywords"/> に含まれないもの。</summary>
    private static readonly FrozenSet<string> CommonTypes = Set(
        "vector", "matrix", "ConstantBuffer", "TextureBuffer",
        "Texture", "texture", "PixelShader", "pixelshader", "VertexShader", "vertexshader", "GeometryShader", "HullShader", "DomainShader", "ComputeShader",
        "PixelFragment", "pixelfragment", "VertexFragment", "vertexfragment",
        "BlendState", "DepthStencilState", "RasterizerState", "DepthStencilView", "RenderTargetView");

    /// <summary>エフェクトの型。HLSL 202x の DXC では使用できない。</summary>
    private static readonly FrozenSet<string> EffectTypes = Set(
        "Texture", "texture", "PixelShader", "VertexShader", "GeometryShader", "HullShader", "DomainShader", "ComputeShader",
        "BlendState", "DepthStencilState", "RasterizerState", "RenderTargetView", "DepthStencilView", "pixelfragment", "vertexfragment");

    /// <summary>FXC だけが、大文字と小文字を区別せずに受け付ける型。</summary>
    private static readonly FrozenSet<string> FxcTypes = new[]
    {
        "float", "dword", "vector", "matrix", "string", "texture", "pixelshader", "vertexshader", "pixelfragment", "vertexfragment",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>FXC だけが受け付ける、DX9 の書き方の型。</summary>
    private static readonly FrozenSet<string> FxcLegacyTypes = Set("texture1D", "texture2D", "texture3D", "textureCUBE", "stateblock");

    /// <summary>Unity のヘッダが定義する型。HLSL には存在しない。</summary>
    private static readonly FrozenSet<string> UnityTypes = Set("sampler2D_float", "sampler2D_half", "samplerCUBE_half", "sampler2D_shadow", "samplerCUBE_shadow");

    /// <summary>DXC だけで使用できる型。</summary>
    private static readonly FrozenSet<string> DxcTypes = Set(
        "auto", "RaytracingPipelineConfig", "RaytracingPipelineConfig1", "RaytracingShaderConfig", "StateObjectConfig", "GlobalRootSignature", "LocalRootSignature",
        "SubobjectToExportsAssociation", "TriangleHitGroup", "ProceduralPrimitiveHitGroup",
        "RAY_FLAG", "RAYQUERY_FLAG", "COMMITTED_STATUS", "CANDIDATE_TYPE", "RAYTRACING_PIPELINE_FLAG", "HIT_GROUP_TYPE", "STATE_OBJECT_FLAGS", "DXC_CompType",
        "uint8_t4_packed", "int8_t4_packed", "SAMPLER_FEEDBACK_MIN_MIP", "SAMPLER_FEEDBACK_MIP_REGION_USED",
        "RayDesc", "RayQuery", "RaytracingAccelerationStructure", "BuiltInTriangleIntersectionAttributes", "BuiltInTrianglePositions", "CLUSTER_ID_CONSTANTS", "FeedbackTexture2D", "FeedbackTexture2DArray",
        "RWTexture2DMS", "RWTexture2DMSArray",
        "DispatchNodeInputRecord", "RWDispatchNodeInputRecord", "GroupNodeInputRecords", "RWGroupNodeInputRecords",
        "ThreadNodeInputRecord", "RWThreadNodeInputRecord", "EmptyNodeInput", "NodeOutput", "NodeOutputArray", "EmptyNodeOutput", "EmptyNodeOutputArray",
        "ThreadNodeOutputRecords", "GroupNodeOutputRecords");

    /// <summary>コンパイラに組み込まれた名前空間。</summary>
    internal static readonly FrozenSet<string> BuiltInNamespaces = Set("dx", "vk", "hlsl", "linalg");

    private HashSet<string>? _declared;
    private readonly Dictionary<(AnalyzedProgram, string), ImmutableArray<ShaderSyntaxNode>> _declarations = [];
    private readonly Dictionary<AnalyzedProgram, ShaderSyntaxNode[]> _typeDeclarations = [];
    private readonly Dictionary<AnalyzedProgram, HlslNamespaces> _namespaces = [];
    private readonly Dictionary<AnalyzedProgram, ILookup<string, ShaderSyntaxToken>> _elaborated = [];
    private readonly Dictionary<AnalyzedProgram, ILookup<string, StructDeclarationSyntax?>> _values = [];

    /// <summary>型を使用できない場合に、その範囲を表す言葉を返す。</summary>
    /// <param name="program">型を使用する木。</param>
    /// <param name="token">型の名前。</param>
    /// <param name="type">型の構文。型の実引数と <c>typedef</c> の場合は、それを含むノード。</param>
    /// <returns>「どこにも」など。使用できるか、特定できない場合は <see langword="null"/>。</returns>
    public string? DescribeMissing(AnalyzedProgram program, ShaderSyntaxToken token, ShaderSyntaxNode type)
    {
        string name = token.Text;

        if (token.Kind != ShaderSyntaxKind.IdentifierToken
            || token.IsMissing
            || program.Tree.Language is not HlslLanguageOptions language
            || name is "void" or "struct" or "class" or "interface"
            || (name.StartsWith("__", StringComparison.Ordinal) && (type is not TypeSyntax and not TypedefDeclarationSyntax || IsDxcExtension(name, language)))
            || compilation.UnanalyzedIdentifiers.Contains(name)
            || compilation.Environment.IsDefinedByEngine(name))
        {
            return null;
        }

        if (Declared.Contains(name) || program.Tree.Root.TypeAliases.ContainsKey(name))
        {
            if (DescribeIncomplete(program, token, type) is { } incomplete)
            {
                return incomplete;
            }

            return IsOwnField(token, type)
                ? "自身の定義の中ではまだ"
                : IsDeclaredLater(program, token, type)
                    ? "この位置より前に"
                    : IsInOtherNamespace(program, token, type) || IsNestedElsewhere(program, token, type) ? "この位置から参照できる範囲に"
                    : IsUndefinedElaborated(program, token, type, HlslCompilerSets.Of(language)) ? "どこにも" : null;
        }

        HlslCompilerSet compilers = HlslCompilerSets.Of(language);

        if (compilers.HasFlag(HlslCompilerSet.Fxc) && (FxcTypes.Contains(name) || FxcLegacyTypes.Contains(name)))
        {
            return null;
        }

        if (EffectTypes.Contains(name)
            && !language.Dialects.IsDefaultOrEmpty
            && language.Dialects.All(d => d is { Compiler: HlslCompiler.Dxc, LanguageVersion: HlslLanguageVersion.Hlsl202x }))
        {
            return "HLSL 202x では型として";
        }

        if (DxcTypes.Contains(name) || (name.StartsWith("dword", StringComparison.Ordinal) && HlslKeywords.IsKnownTypeName(name)))
        {
            return compilers == HlslCompilerSet.Fxc && name != "dword" ? "FXC では型として" : null;
        }

        // fixed は Unity のヘッダが定義する。
        if (compilation.Environment is HlslEnvironment && (UnityTypes.Contains(name) || name.StartsWith("fixed", StringComparison.Ordinal)))
        {
            return "どこにも";
        }

        return HlslKeywords.IsKnownTypeName(name) || CommonTypes.Contains(name) || MayComeFromBuiltInNamespace(program, token) ? null : "どこにも";
    }

    /// <summary>名前が <c>__</c> で始まる、DXC が型か修飾子として受け付ける語か。FXC は、どれも受け付けない。</summary>
    private static bool IsDxcExtension(string name, HlslLanguageOptions language)
        => HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Dxc)
           && (name is "__fp16" or "__const" or "__const__" or "__decltype" or "__extension__" or "__attribute" or "__attribute__" or "__inline" or "__inline__"
               || name.StartsWith("__builtin_LinAlg", StringComparison.Ordinal));

    /// <summary><c>using namespace</c> で取り込んだ組み込みの名前空間の型か。<c>dx</c> 以外の名前空間の型は特定できない。</summary>
    private bool MayComeFromBuiltInNamespace(AnalyzedProgram program, ShaderSyntaxToken token)
        => BuiltInNamespaces.Any(n => (n != "dx" || token.Text == "HitObject") && NamespacesOf(program).Imports(n, token));

    /// <summary>木の名前空間の有効範囲。</summary>
    public HlslNamespaces NamespacesOf(AnalyzedProgram program)
    {
        if (!_namespaces.TryGetValue(program, out HlslNamespaces? namespaces))
        {
            _namespaces[program] = namespaces = new HlslNamespaces(compilation, program);
        }

        return namespaces;
    }

    /// <summary><c>struct T</c> の形で書いた名前。仮引数の型に書いた場合は、前方宣言を兼ねる。</summary>
    private ILookup<string, ShaderSyntaxToken> ElaboratedNames(AnalyzedProgram program)
    {
        if (!_elaborated.TryGetValue(program, out ILookup<string, ShaderSyntaxToken>? names))
        {
            _elaborated[program] = names = FindElaboratedNames(program).ToLookup(t => t.Text, StringComparer.Ordinal);
        }

        return names;
    }

    private static IEnumerable<ShaderSyntaxToken> FindElaboratedNames(AnalyzedProgram program)
    {
        ShaderSyntaxToken? previous = null;
        bool isEnumeration = false;

        foreach (ShaderSyntaxToken token in program.Tree.PreprocessResult.Tokens)
        {
            if (previous?.Text is "struct" or "class" && !isEnumeration && token.Kind == ShaderSyntaxKind.IdentifierToken)
            {
                yield return token;
            }

            isEnumeration = previous?.Text == "enum";
            previous = token;
        }
    }

    /// <summary>名前空間を指定した型 (<c>NS::T</c>) のうち、宣言が存在しない名前を返す。</summary>
    public ShaderSyntaxToken? FindMissingQualified(AnalyzedProgram program, TypeSyntax type)
    {
        ShaderSyntaxToken[] names = [.. type.QualifierTokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken), type.NameToken];

        return names.Any(n => BuiltInNamespaces.Contains(n.Text) || compilation.UnanalyzedIdentifiers.Contains(n.Text) || compilation.Environment.IsDefinedByEngine(n.Text))
            || program.Tree.Language is not HlslLanguageOptions
                ? null
                : names.FirstOrDefault(n => n.Kind == ShaderSyntaxKind.IdentifierToken && !n.IsMissing && !Declared.Contains(n.Text));
    }

    /// <summary>前方宣言だけの構造体を、中身の必要な位置で使用している場合に、その範囲を表す言葉を返す。</summary>
    private string? DescribeIncomplete(AnalyzedProgram program, ShaderSyntaxToken token, ShaderSyntaxNode type)
    {
        if (program.Tree.Language is not HlslLanguageOptions language
            || !HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Dxc)
            || !RequiresCompleteType(type)
            || token.IsFromMacroExpansion
            || type.Ancestors().Any(a => a is TemplateDeclarationSyntax))
        {
            return null;
        }

        ILookup<bool, ShaderSyntaxNode> declarations = DeclarationsOf(program, token.Text).ToLookup(IsForwardDeclaration);
        ShaderSyntaxNode[] definitions = [.. declarations[false]];

        if (!declarations[true].Any())
        {
            return null;
        }

        if (definitions.Length == 0)
        {
            // ほかの構成の木だけにある定義は、この位置で参照できるかを特定できない。
            return compilation.Programs.Concat(compilation.SymbolVariants).Any(p => DeclarationsOf(p, token.Text).Any(d => !IsForwardDeclaration(d)))
                ? null
                : "前方宣言だけで、構造体の中身がどこにも";
        }

        return definitions.All(d => d is StructDeclarationSyntax { Parent: CompilationUnitSyntax, NameToken: { IsFromMacroExpansion: false } name }
                && ReferenceEquals(name.Source, token.Source)
                && name.Span.Start > token.Span.Start)
            ? "前方宣言だけで、構造体の中身がこの位置より前に"
            : null;
    }

    private static bool IsForwardDeclaration(ShaderSyntaxNode node)
        => node is IncompleteDeclarationSyntax { Tokens: [{ Text: "struct" or "class" }, { Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.SemicolonToken }] };

    /// <summary>構造体の中身の宣言が必要な位置か。本体のない関数の宣言と <c>typedef</c> には必要でない。</summary>
    internal static bool RequiresCompleteType(ShaderSyntaxNode type) => type is TypeSyntax && type.Parent switch
    {
        VariableDeclarationSyntax or CastExpressionSyntax or StructDeclarationSyntax => true,
        FunctionDeclarationSyntax function => function.IsDefinition,
        ParameterSyntax { Parent: FunctionDeclarationSyntax function } => function.IsDefinition,
        _ => false,
    };

    /// <summary>構造体が、自身の型の値をフィールドに持つか。</summary>
    private static bool IsOwnField(ShaderSyntaxToken token, ShaderSyntaxNode type)
        => type is TypeSyntax { Parent: VariableDeclarationSyntax { Parent: StructDeclarationSyntax { NameToken: { } owner } structure } field }
            && owner.Text == token.Text
            && structure.Parent is CompilationUnitSyntax
            && !field.HasModifier("static");

    /// <summary>グローバルな宣言がすべて、同じファイルの後ろの位置にあるか。</summary>
    private bool IsDeclaredLater(AnalyzedProgram program, ShaderSyntaxToken token, ShaderSyntaxNode type)
    {
        // 構造体の中では、後ろで宣言したメンバーの型も使用できる。マクロの中の型の位置は、宣言と比較できない。
        if (token.IsFromMacroExpansion || type.Ancestors().Any(a => a is StructDeclarationSyntax or TemplateDeclarationSyntax))
        {
            return false;
        }

        // 入れ子の宣言は、位置によらず参照できる場合がある。
        return DeclarationsOf(program, token.Text) is { IsEmpty: false } declarations
            && declarations.All(d => d is StructDeclarationSyntax { Parent: CompilationUnitSyntax, NameToken: { IsFromMacroExpansion: false } name }
                && ReferenceEquals(name.Source, token.Source)
                && name.Span.Start > token.Span.Start)
            && !ElaboratedNames(program)[token.Text].Any(n => ReferenceEquals(n.Source, token.Source) && n.Span.Start <= token.Span.Start);
    }

    /// <summary>宣言がすべて、型を使用する位置を囲まない名前空間の中にあるか。</summary>
    private bool IsInOtherNamespace(AnalyzedProgram program, ShaderSyntaxToken token, ShaderSyntaxNode type)
    {
        if (DeclarationsOf(program, token.Text) is not { IsEmpty: false } declarations
            || !declarations.All(d => d.Parent is NamespaceDeclarationSyntax))
        {
            return false;
        }

        // 基底の構造体の中の型は、囲む構文だけでは判定できない。
        return !type.Ancestors().Any(a => a is StructDeclarationSyntax { BaseType: not null })
            && NamespacesOf(program).IsOutside(token, type, [.. declarations.Select(d => ((NamespaceDeclarationSyntax)d.Parent!).Name)]);
    }

    /// <summary>名前の宣言がすべて、使用する位置から参照できない構造体の中にあるか。</summary>
    /// <remarks>FXC は、名前を付けた構造体と列挙型を、構造体の中で宣言できない。</remarks>
    public bool IsNestedElsewhere(AnalyzedProgram program, ShaderSyntaxToken token, ShaderSyntaxNode use)
    {
        if (token.Kind != ShaderSyntaxKind.IdentifierToken
            || program.Tree.Language is not HlslLanguageOptions language
            || !HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Dxc)
            || program.Tree.PreprocessResult.Macros.ContainsKey(token.Text)
            || !Declared.Contains(token.Text)
            || HlslKeywords.IsKnownTypeName(token.Text)
            || compilation.TypeSystem.IsKnownFunction(token.Text, program.Tree))
        {
            return false;
        }

        // 名前を使用しているだけの宣言を除く。
        ShaderSyntaxNode[] declarations =
        [
            .. DeclarationsOf(program, token.Text).Where(d => d switch
            {
                EnumDeclarationSyntax enumeration => enumeration.Name == token.Text || enumeration.Members.Any(m => m.Name == token.Text) || enumeration.AliasTokens.Any(a => a.Text == token.Text),
                IncompleteDeclarationSyntax { Parent: StructDeclarationSyntax } => false,
                _ => true,
            }),
        ];

        if (declarations.Length == 0)
        {
            return false;
        }

        StructDeclarationSyntax?[] owners = [.. declarations.Select(OwnerOf)];

        // 前方宣言を兼ねる書き方 (struct T x) は、囲む範囲にも名前を宣言する。
        if (owners.Contains(null)
            || ElaboratedNames(program)[token.Text].Any(n => !declarations.Any(d => d is StructDeclarationSyntax { NameToken: { } name } && ReferenceEquals(name, n)))
            || NamespacesOf(program).IsImported(token.Text))
        {
            return false;
        }

        // 構造体の外で定義したメソッドでも、戻り値の型からは参照できない。
        return !use.Ancestors().Any(a => owners.Contains(a) || a is StructDeclarationSyntax { BaseType: not null })
            && (use.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { QualifierTokens.IsDefaultOrEmpty: false } method || use == method.ReturnType || use.Ancestors().Contains(method.ReturnType));

        static StructDeclarationSyntax? OwnerOf(ShaderSyntaxNode declaration)
        {
            for (SyntaxNode? parent = declaration.Parent; parent is not null; parent = parent.Parent)
            {
                switch (parent)
                {
                    case StructDeclarationSyntax owner:
                        return owner;

                    case VariableDeclarationSyntax or TypeSyntax:
                        break;

                    default:
                        return null;
                }
            }

            return null;
        }
    }

    /// <summary>値の名前の宣言がすべて、参照できない構造体の中の列挙型か、静的なメンバーであるか。</summary>
    public bool IsMemberElsewhere(AnalyzedProgram program, ShaderSyntaxToken token, ShaderSyntaxNode use)
    {
        if (token.Kind != ShaderSyntaxKind.IdentifierToken || compilation.TypeSystem.IsKnownConstant(token.Text) || compilation.TypeSystem.IsKnownFunction(token.Text, program.Tree)
            || compilation.TypeSystem.IsBuiltInTypeName(token.Text) || compilation.UnanalyzedIdentifiers.Contains(token.Text) || compilation.Environment.IsDefinedByEngine(token.Text))
        {
            return false;
        }

        if (!_values.TryGetValue(program, out ILookup<string, StructDeclarationSyntax?>? values))
        {
            _values[program] = values = program.Tree.Root.DescendantNodesAndSelf().Select(n => n switch
            {
                VariableDeclaratorSyntax variable => (variable.Name, Owner: variable.Parent?.Parent as StructDeclarationSyntax),
                ParameterSyntax { NameToken: { } parameter } => (Name: parameter.Text, Owner: null),
                FunctionDeclarationSyntax function => (function.Name, Owner: function.Parent as StructDeclarationSyntax),
                _ => (Name: string.Empty, Owner: null),
            }).Where(v => v.Name.Length > 0).ToLookup(v => v.Name, v => v.Owner, StringComparer.Ordinal);
        }

        StructDeclarationSyntax?[] owners = [.. values[token.Text]];
        bool isVisible = owners.Contains(null) || use.Ancestors().Any(a => owners.Contains(a) || a is StructDeclarationSyntax { BaseType: not null } or FunctionDeclarationSyntax { QualifierTokens.IsDefaultOrEmpty: false });

        return !isVisible && (Declared.Contains(token.Text)
            ? IsNestedElsewhere(program, token, use)
            : owners.Length > 0 && !program.Tree.PreprocessResult.Macros.ContainsKey(token.Text) && !NamespacesOf(program).IsImported(token.Text));
    }

    /// <summary><c>struct T x</c> の <c>T</c> の中身が、どこにも宣言されていないか。</summary>
    /// <remarks>DXC は、中身の必要な位置だけを誤りにする。</remarks>
    private bool IsUndefinedElaborated(AnalyzedProgram program, ShaderSyntaxToken token, ShaderSyntaxNode type, HlslCompilerSet compilers)
        => (type is TypeSyntax || (type is TypedefDeclarationSyntax && compilers == HlslCompilerSet.Fxc))
           && (compilers == HlslCompilerSet.Fxc || RequiresCompleteType(type))
           && ElaboratedNames(program)[token.Text].Any(n => ReferenceEquals(n, token))
           && !type.Ancestors().Any(a => a is TemplateDeclarationSyntax)
           && !program.Tree.PreprocessResult.Macros.ContainsKey(token.Text)
           && !program.Tree.Root.TypeAliases.ContainsKey(token.Text)
           && compilation.Programs.Concat(compilation.SymbolVariants).All(p => DeclarationsOf(p, token.Text).All(d => ReferenceEquals(d, type)));

    /// <summary>木の中で、名前を型として宣言しているノード。</summary>
    private ImmutableArray<ShaderSyntaxNode> DeclarationsOf(AnalyzedProgram program, string name)
    {
        if (!_declarations.TryGetValue((program, name), out ImmutableArray<ShaderSyntaxNode> found))
        {
            found =
            [
                .. TypeDeclarationsOf(program).Where(node => node switch
                {
                    StructDeclarationSyntax { NameToken: { } declared } => declared.Text == name,
                    TemplateDeclarationSyntax template => template.ParameterNames.Contains(name),
                    IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, var alias, { Text: "=" }, ..] } => alias.Text == name,
                    _ => node.DescendantTokens().Any(t => t.Text == name),
                }),
            ];
            _declarations.Add((program, name), found);
        }

        return found;
    }

    /// <summary>木の中の、型の名前を宣言できるノード。</summary>
    private ShaderSyntaxNode[] TypeDeclarationsOf(AnalyzedProgram program)
    {
        if (!_typeDeclarations.TryGetValue(program, out ShaderSyntaxNode[]? found))
        {
            found =
            [
                .. program.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Where(node => node
                    is StructDeclarationSyntax { NameToken: not null }
                    or EnumDeclarationSyntax or TypedefDeclarationSyntax or IncompleteDeclarationSyntax or TemplateDeclarationSyntax),
            ];
            _typeDeclarations.Add(program, found);
        }

        return found;
    }

    /// <summary>どれかの木で宣言した型・仮引数・マクロ・名前空間の名前。</summary>
    private HashSet<string> Declared
    {
        get
        {
            if (_declared is not null)
            {
                return _declared;
            }

            _declared = new HashSet<string>(StringComparer.Ordinal);

            foreach (AnalyzedProgram tree in compilation.Programs.Concat(compilation.SymbolVariants))
            {
                _declared.UnionWith(tree.Tree.PreprocessResult.Macros.Keys);
                _declared.UnionWith(ElaboratedNames(tree).Select(names => names.Key));

                foreach (ShaderSyntaxNode node in tree.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
                {
                    switch (node)
                    {
                        case StructDeclarationSyntax { NameToken: { } name }:
                            _declared.Add(name.Text);
                            _declared.UnionWith(((StructDeclarationSyntax)node).AliasTokens.Select(t => t.Text));
                            break;

                        case StructDeclarationSyntax { AliasTokens: { IsEmpty: false } aliases }:
                            _declared.UnionWith(aliases.Select(t => t.Text));
                            break;

                        case EnumDeclarationSyntax enumeration:
                            _declared.UnionWith(ShaderCompilation.DeclaredNamesOf(enumeration));
                            _declared.UnionWith(enumeration.AliasTokens.Select(t => t.Text));
                            break;

                        // 別名は並びの最後の名前 (配列の場合は [ の前)。
                        case TypedefDeclarationSyntax typedef:
                            _declared.UnionWith(typedef.Tokens
                                .Where((t, i) => t.Kind == ShaderSyntaxKind.IdentifierToken && i > 0
                                    && (i + 1 == typedef.Tokens.Length || typedef.Tokens[i + 1].Kind is ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.CommaToken))
                                .Select(t => t.Text));
                            break;

                        case TemplateDeclarationSyntax template:
                            _declared.UnionWith(template.ParameterNames);
                            break;

                        case NamespaceDeclarationSyntax { NameToken: { } name }:
                            _declared.Add(name.Text);
                            break;

                        case IncompleteDeclarationSyntax incomplete:
                            _declared.UnionWith(incomplete.Tokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text));
                            break;
                    }
                }
            }

            return _declared;
        }
    }

    private static FrozenSet<string> Set(params string[] items) => items.ToFrozenSet(StringComparer.Ordinal);
}
