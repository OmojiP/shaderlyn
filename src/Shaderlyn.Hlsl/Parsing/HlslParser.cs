using System.Collections.Immutable;
using Shaderlyn.CFamily.Parsing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Syntax;

namespace Shaderlyn.Hlsl.Parsing;

/// <summary>プリプロセス済みの HLSL トークン列を構文木へ組み立てるパーサ。</summary>
/// <remarks>
/// C 系の言語に共通の構文解析器 (<see cref="ShaderParser"/>) を使い、ここでは HLSL に固有の部分
/// (組み込みの型と修飾子、<c>cbuffer</c> / <c>tbuffer</c> と <c>namespace</c>、
/// <c>vector&lt;T, N&gt;</c> / <c>matrix&lt;T, R, C&gt;</c> の短い名前) と、
/// コンパイラと HLSL のバージョンで使える構文の違いを答える。
/// </remarks>
internal sealed class HlslParser : ShaderParser
{
    /// <summary>パーサを生成する。</summary>
    /// <param name="tokens">プリプロセス済みのトークン列。</param>
    public HlslParser(ImmutableArray<ShaderSyntaxToken> tokens)
        : base(tokens)
    {
    }

    /// <summary>解析ツールを生成する。利用者のファイルでないヘッダの関数の中身は読み飛ばす。</summary>
    /// <param name="tokens">解析するトークン列。</param>
    /// <param name="ownSource">解析しているファイル自身のテキスト。</param>
    /// <param name="isUserInclude">
    /// 取り込んだファイルが利用者のものかをパスから判定する。利用者のヘッダの関数は中身まで作る。
    /// <see langword="null"/> なら、解析しているファイルの関数だけを作る。
    /// </param>
    public HlslParser(ImmutableArray<ShaderSyntaxToken> tokens, SourceText? ownSource, Func<string, bool>? isUserInclude = null)
        : base(tokens, ownSource, isUserInclude)
    {
    }

    /// <summary>
    /// 受け付ける構文。このコードをコンパイルするコンパイラと HLSL のバージョンのどれかで使えるもの (<see cref="HlslLanguageFeatures.Any"/>)。
    /// 既定は FXC で使えるもの。
    /// </summary>
    public HlslLanguageFeatures Features { get; init; } = HlslDialect.Fxc.Features;

    /// <summary>使えない構文の報告 (HL0003) に入れる、どこで使えないかを伝える語 (<see cref="HlslLanguageOptions.DescribeUnavailable"/>)。</summary>
    public string DialectSubject { get; init; } = "FXC";

    /// <summary>DXC だけでコンパイルするか。</summary>
    internal bool IsDxcOnly { get; init; }

    /// <summary>DXC だけが受け付ける <c>__decltype(式)</c> を解析するか。</summary>
    internal bool AcceptsTypeOperands { get; init; }

    /// <summary>effect の構文 (状態の指定と注釈) を取り除いたバージョンだけでコンパイルするか。</summary>
    internal bool RemovesEffectSyntax { get; init; }

    /// <inheritdoc/>
    private protected override bool RejectsEffectSyntax => RemovesEffectSyntax;

    /// <inheritdoc/>
    protected override string UnavailableSubject => DialectSubject;

    /// <inheritdoc/>
    protected override bool AcceptsCommaInIndex => true;

    /// <inheritdoc/>
    protected override bool AcceptsEnums => Features.Enums;

    /// <inheritdoc/>
    protected override bool AcceptsGlobalTypeNames => true;

    /// <inheritdoc/>
    protected override bool AcceptsTemplates => Features.Templates;

    /// <inheritdoc/>
    /// <remarks>DXC は、HLSL 2021 より前でもバッファのメソッドの型引数を解析する。FXC は比較の式として解析する。</remarks>
    protected override bool AcceptsMethodTypeArguments(string name)
        => IsDxcOnly && (name.StartsWith("Load", StringComparison.Ordinal) || name.StartsWith("Store", StringComparison.Ordinal));

    /// <inheritdoc/>
    private protected override bool ChecksTemplateSyntax => AcceptsTemplates;

    /// <inheritdoc/>
    private protected override bool TakesTypeOperand(string name) => name == "__decltype" && AcceptsTypeOperands;

    /// <inheritdoc/>
    protected override bool AcceptsOperatorOverloading => Features.OperatorOverloading;

    /// <inheritdoc/>
    protected override bool AcceptsBitfields => Features.Bitfields;

    /// <inheritdoc/>
    /// <remarks>DXC は、名前のない宣言 (<c>float4 ;</c>) を警告にとどめる。FXC は誤りにする。</remarks>
    private protected override bool AcceptsOmittedName(string type) => IsDxcOnly && IsBuiltInTypeName(type);

    /// <inheritdoc/>
    /// <remarks>DXC はどのバージョンでも、条件に変数の宣言を受け付ける。FXC は受け付けない。</remarks>
    protected override ExpressionSyntax? TryParseLanguageCondition()
        => Features.Int64Types ? TryParseConditionDeclaration() : null;

    /// <inheritdoc/>
    protected override bool RestrictsAnnotationArguments => true;

    /// <inheritdoc/>
    protected override bool IsBuiltInTypeName(string name) => HlslKeywords.IsKnownTypeName(name);

    /// <inheritdoc/>
    protected override bool IsDeclarationModifier(string text) => HlslKeywords.DeclarationModifiers.Contains(text);

    /// <inheritdoc/>
    /// <remarks>DXC は、<c>const</c>・<c>static</c> などのほかは誤りにする (HL0401)。変数の名前にも使用できる <c>precise</c>・<c>sample</c> などは含めない。</remarks>
    private protected override bool IsTrailingTypeModifier(string text)
        => text is "const" or "static" or "extern" or "inline" or "unsigned" or "shared" or "groupshared" or "uniform" or "export" or "in" or "out" or "inout"
            or "linear" or "centroid" or "noperspective" or "nointerpolation" or "row_major" or "column_major" or "snorm" or "unorm";

    /// <inheritdoc/>
    /// <remarks>DXC は <c>sample</c>・<c>precise</c>・<c>center</c>・<c>globallycoherent</c> を変数の名前にも使える (<c>sample = 1.0f;</c>)。</remarks>
    protected override bool ModifierWordsCanBeNames => true;

    /// <inheritdoc/>
    protected override bool AcceptsArrayReturnSuffix => true;

    /// <inheritdoc/>
    protected override bool AcceptsMultipleBaseTypes => true;

    /// <inheritdoc/>
    protected override bool AcceptsTypedefDeclarators => true;

    /// <inheritdoc/>
    /// <remarks>
    /// 大きさを書いた浮動小数の接尾辞 (DXC の 1.0f32・1.0f16・1.0f64)。字句解析は 1.0f と 32 に分けるので、続けて書いたものを 1 つのリテラルとして読む。
    /// DXC は HLSL 2021 では警告を出して、202x では何も言わずに受け付ける。
    /// </remarks>
    protected override ExpressionSyntax? TryParseLanguagePrimary()
    {
        if (Current.Kind == ShaderSyntaxKind.NumericLiteralToken
            && Current.Text.Length > 1
            && Current.Text[^1] is 'f' or 'F'
            && Peek(1) is { Kind: ShaderSyntaxKind.NumericLiteralToken, Text: "16" or "32" or "64" } size
            && ReferenceEquals(size.Source, Current.Source)
            && size.Span.Start == Current.Span.End)
        {
            ShaderSyntaxToken literal = Advance();
            _ = Advance();
            return new LiteralExpressionSyntax(literal);
        }

        return null;
    }

    /// <inheritdoc/>
    /// <remarks>DXC は警告を出して読み飛ばし、FXC は受け付ける。</remarks>
    protected override bool AcceptsEffectAnnotations => true;

    /// <inheritdoc/>
    /// <remarks>型の名前の前の <c>struct</c> / <c>class</c> (<c>struct B b;</c>) と、テンプレートの依存する型の <c>typename</c> (<c>typename T::Type f()</c>) も、型の前の修飾子として読む。</remarks>
    protected override bool IsTypePrefixModifier(string text) => text is "struct" or "class" or "typename" || (text == "enum" && AcceptsEnums) || HlslKeywords.TypePrefixModifiers.Contains(text);

    /// <inheritdoc/>
    protected override bool IsParameterModifier(string text) => HlslKeywords.MeshParameterModifiers.Contains(text);

    /// <inheritdoc/>
    /// <remarks>
    /// <c>vector&lt;float, 3&gt;</c> と <c>matrix&lt;half, 4, 4&gt;</c> は <c>float3</c> / <c>half4x4</c>、
    /// 引数の無い <c>vector</c> / <c>matrix</c> は <c>float4</c> / <c>float4x4</c> にする。
    /// 引数を読み取れない形は、短い名前にしない。
    /// DXC は <c>unsigned int</c>・<c>unsigned int2</c>・<c>unsigned int2x2</c> を <c>uint</c>・<c>uint2</c>・<c>uint2x2</c> として扱う。
    /// </remarks>
    protected override string? GetCanonicalTypeName(
        ImmutableArray<ShaderSyntaxToken> modifiers,
        ShaderSyntaxToken name,
        ShaderSyntaxToken? openAngle,
        ImmutableArray<ShaderSyntaxToken> templateArguments)
    {
        if (openAngle is null && modifiers.Any(m => m.Text == "unsigned") && IsSignedIntegerTypeName(name.Text))
        {
            return "u" + name.Text;
        }

        bool isVector = name.Text == "vector";

        if (!isVector && name.Text != "matrix")
        {
            return null;
        }

        if (openAngle is null)
        {
            return isVector ? "float4" : "float4x4";
        }

        HasNamedShape |= templateArguments.Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken && !HlslKeywords.BuiltInTypes.Contains(t.Text)) || templateArguments.Length > 5;

        // vector<T, N> は 3 個、matrix<T, R, C> は 5 個のトークン (カンマを含む) になる。
        int expected = isVector ? 3 : 5;

        // 要素の型はスカラーの基底名に限る (float4 のような名前が作れるもの)。
        if (templateArguments.Length != expected
            || !HlslKeywords.BuiltInTypes.Contains(templateArguments[0].Text + "4"))
        {
            return null;
        }

        for (int i = 1; i < expected; i += 2)
        {
            if (templateArguments[i].Kind != ShaderSyntaxKind.CommaToken
                || templateArguments[i + 1].Text is not { Length: 1 } digit
                || digit[0] is < '1' or > '4')
            {
                return null;
            }
        }

        return isVector
            ? templateArguments[0].Text + templateArguments[2].Text
            : templateArguments[0].Text + templateArguments[2].Text + "x" + templateArguments[4].Text;
    }

    /// <summary>大きさを数で書いていない <c>vector&lt;T, N&gt;</c> か <c>matrix&lt;T, R, C&gt;</c> を解析したか。</summary>
    internal bool HasNamedShape { get; private set; }

    /// <summary>名前が <c>int</c> とそのベクトル・行列の型か (<c>int</c>・<c>int3</c>・<c>int2x4</c>)。</summary>
    private static bool IsSignedIntegerTypeName(string name)
        => name == "int"
           || (name.Length == 4 && name.StartsWith("int", StringComparison.Ordinal) && name[3] is >= '1' and <= '4')
           || (name.Length == 6 && name.StartsWith("int", StringComparison.Ordinal) && name[3] is >= '1' and <= '4' && name[4] == 'x' && name[5] is >= '1' and <= '4');

    /// <inheritdoc/>
    /// <remarks><c>RayQuery&lt;RAY_FLAG_FORCE_OPAQUE&gt;()</c> も値の作成として書ける (DXC 1.8 以降)。</remarks>
    protected override bool IsBuiltInTemplateTypeName(string name) => name is "vector" or "matrix" or "RayQuery";

    /// <inheritdoc/>
    protected override DeclarationSyntax? TryParseLanguageDeclaration()
    {
        if (CurrentTextIs("cbuffer") || CurrentTextIs("tbuffer"))
        {
            return ParseConstantBuffer();
        }

        if (CurrentTextIs("namespace"))
        {
            return ParseNamespace();
        }

        if (IsEffectTechnique())
        {
            return SkipEffectTechnique();
        }

        return null;
    }

    /// <summary>今の位置が、effect の構文の technique (<c>technique T0 { pass P0 { … } }</c>) かを判定する。</summary>
    /// <returns>そうなら <see langword="true"/>。</returns>
    private bool IsEffectTechnique()
        => (CurrentTextIs("technique") || CurrentTextIs("technique10") || CurrentTextIs("technique11"))
           && (Peek(1).Kind == ShaderSyntaxKind.OpenBraceToken
               || (Peek(1).Kind == ShaderSyntaxKind.IdentifierToken && Peek(2).Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.LessThanToken));

    /// <summary>effect の構文の technique を読み飛ばす。</summary>
    /// <returns>解析を省略した宣言。</returns>
    /// <remarks>DXC と FXC は、シェーダーのコンパイルでは technique を無視する (DXC は警告を出す)。名前は何も宣言しない。</remarks>
    private IncompleteDeclarationSyntax SkipEffectTechnique()
    {
        ImmutableArray<ShaderSyntaxToken>.Builder skipped = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.OpenBraceToken)
        {
            skipped.Add(Advance());
        }

        int depth = 0;

        do
        {
            depth += Current.Kind switch
            {
                ShaderSyntaxKind.OpenBraceToken => 1,
                ShaderSyntaxKind.CloseBraceToken => -1,
                _ => 0,
            };
            skipped.Add(Advance());
        }
        while (!AtEnd && depth > 0);

        if (Current.Kind == ShaderSyntaxKind.SemicolonToken)
        {
            skipped.Add(Advance());
        }

        return new IncompleteDeclarationSyntax(skipped.ToImmutable());
    }

    /// <summary>定数バッファの宣言を解析する。</summary>
    /// <returns>解析した宣言。</returns>
    private ConstantBufferDeclarationSyntax ParseConstantBuffer()
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken? name = TakeBlockName();
        ImmutableArray<SemanticSyntax> semantics = ParseSemantics();

        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<DeclarationSyntax> members = ParseMemberDeclarations();
        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");

        // cbuffer のセミコロンは省略できる。
        ShaderSyntaxToken? semicolon = Current.Kind == ShaderSyntaxKind.SemicolonToken ? Advance() : null;

        return new ConstantBufferDeclarationSyntax(keyword, name, semantics, openBrace, members, closeBrace, semicolon);
    }

    /// <summary>cbuffer と namespace の名前を取り出す。DXC も FXC も、名前を省略すると誤りにする。</summary>
    private ShaderSyntaxToken? TakeBlockName()
    {
        if (Current.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            return Advance();
        }

        ReportError(DescribeExpected("名前"));
        return null;
    }

    /// <summary><c>namespace</c> の宣言を解析する。</summary>
    /// <returns>解析した宣言。</returns>
    /// <remarks>
    /// 文法: <c>Namespace := 'namespace' Identifier ('::' Identifier)* '{' Declaration* '}'</c>。構造体や定数バッファと違い、終端のセミコロンは付かない。
    /// <c>A::B</c> は入れ子の名前空間にする。内側のキーワードは <c>::</c> で、外側の波括弧は存在しない。
    /// </remarks>
    private NamespaceDeclarationSyntax ParseNamespace()
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken? name = TakeBlockName();

        if (Current.Kind == ShaderSyntaxKind.ColonColonToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            ShaderSyntaxToken open = CreateMissingToken(ShaderSyntaxKind.OpenBraceToken);
            NamespaceDeclarationSyntax inner = ParseNamespace();
            return new NamespaceDeclarationSyntax(keyword, name, open, [inner], CreateMissingToken(ShaderSyntaxKind.CloseBraceToken));
        }

        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<DeclarationSyntax> members = ParseMemberDeclarations();
        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");

        return new NamespaceDeclarationSyntax(keyword, name, openBrace, members, closeBrace);
    }
}
