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
        "BlendState", "DepthStencilState", "RasterizerState");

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
    private static readonly FrozenSet<string> BuiltInNamespaces = Set("dx", "vk", "hlsl", "linalg");

    private HashSet<string>? _declared;
    private readonly Dictionary<(AnalyzedProgram, string), ImmutableArray<ShaderSyntaxNode>> _declarations = [];
    private readonly Dictionary<AnalyzedProgram, bool> _usesUsing = [];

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
            || name.StartsWith("__", StringComparison.Ordinal)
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
                    : IsInOtherNamespace(program, token, type) ? "この位置から参照できる範囲に" : null;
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

        return HlslKeywords.IsKnownTypeName(name) || CommonTypes.Contains(name) || MayComeFromBuiltInNamespace(program, name) ? null : "どこにも";
    }

    /// <summary><c>using namespace</c> で取り込んだ組み込みの名前空間の型か。<c>dx</c> 以外の名前空間の型は特定できない。</summary>
    private static bool MayComeFromBuiltInNamespace(AnalyzedProgram program, string name)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = [.. program.Tree.PreprocessResult.Tokens];

        return Enumerable.Range(0, Math.Max(tokens.Length - 2, 0)).Any(i => tokens[i].Text == "using"
            && tokens[i + 1].Text == "namespace"
            && BuiltInNamespaces.Contains(tokens[i + 2].Text)
            && (tokens[i + 2].Text != "dx" || name == "HitObject"));
    }

    /// <summary><c>using namespace</c> で、名前空間を取り込んでいるか。</summary>
    public static bool UsesNamespace(AnalyzedProgram program, string name)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = [.. program.Tree.PreprocessResult.Tokens];
        return Enumerable.Range(0, Math.Max(tokens.Length - 2, 0)).Any(i => tokens[i].Text == "using" && tokens[i + 1].Text == "namespace" && tokens[i + 2].Text == name);
    }

    /// <summary><c>struct T</c> の形で書いた名前。仮引数の型に書いた場合は、前方宣言を兼ねる。</summary>
    private static IEnumerable<ShaderSyntaxToken> ElaboratedNames(AnalyzedProgram program)
    {
        ShaderSyntaxToken? previous = null;

        foreach (ShaderSyntaxToken token in program.Tree.PreprocessResult.Tokens)
        {
            if (previous?.Text is "struct" or "class" && token.Kind == ShaderSyntaxKind.IdentifierToken)
            {
                yield return token;
            }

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
    private static bool RequiresCompleteType(ShaderSyntaxNode type) => type is TypeSyntax && type.Parent switch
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
            && !ElaboratedNames(program).Any(n => n.Text == token.Text && ReferenceEquals(n.Source, token.Source) && n.Span.Start <= token.Span.Start);
    }

    /// <summary>宣言がすべて、型を使用する位置を囲まない名前空間の中にあるか。</summary>
    private bool IsInOtherNamespace(AnalyzedProgram program, ShaderSyntaxToken token, ShaderSyntaxNode type)
    {
        if (DeclarationsOf(program, token.Text) is not { IsEmpty: false } declarations
            || !declarations.All(d => d.Parent is NamespaceDeclarationSyntax))
        {
            return false;
        }

        if (!_usesUsing.TryGetValue(program, out bool usesUsing))
        {
            _usesUsing.Add(program, usesUsing = program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "using"));
        }

        // 名前空間の関数を外で定義した場合と、基底の構造体の中の型は、囲む構文だけでは判定できない。
        if (usesUsing || type.Ancestors().Any(a => a is FunctionDeclarationSyntax { QualifierTokens.IsEmpty: false } or StructDeclarationSyntax { BaseType: not null }))
        {
            return false;
        }

        HashSet<string> enclosing = [.. type.Ancestors().OfType<NamespaceDeclarationSyntax>().Select(n => n.NameToken?.Text).OfType<string>()];
        return declarations.All(d => d.Parent is NamespaceDeclarationSyntax { NameToken: { } name } && !enclosing.Contains(name.Text));
    }

    /// <summary>木の中で、名前を型として宣言しているノード。</summary>
    private ImmutableArray<ShaderSyntaxNode> DeclarationsOf(AnalyzedProgram program, string name)
    {
        if (!_declarations.TryGetValue((program, name), out ImmutableArray<ShaderSyntaxNode> found))
        {
            found =
            [
                .. program.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>().Where(node => node switch
                {
                    StructDeclarationSyntax { NameToken: { } declared } => declared.Text == name,
                    EnumDeclarationSyntax or TypedefDeclarationSyntax or IncompleteDeclarationSyntax => node.DescendantTokens().Any(t => t.Text == name),
                    TemplateDeclarationSyntax template => template.ParameterNames.Contains(name),
                    _ => false,
                }),
            ];
            _declarations.Add((program, name), found);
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
                _declared.UnionWith(ElaboratedNames(tree).Select(t => t.Text));

                foreach (ShaderSyntaxNode node in tree.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
                {
                    switch (node)
                    {
                        case StructDeclarationSyntax { NameToken: { } name }:
                            _declared.Add(name.Text);
                            break;

                        case EnumDeclarationSyntax enumeration:
                            _declared.UnionWith(ShaderCompilation.DeclaredNamesOf(enumeration));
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
