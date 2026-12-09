using System.Collections.Immutable;
using Shaderlyn.CFamily.Parsing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Syntax;

namespace Shaderlyn.Hlsl.Parsing;

// プリプロセス済みの HLSL トークン列を構文木へ組み立てるパーサ。
// C 系の言語に共通の構文解析器 (ShaderParser) を使い、ここでは HLSL に固有の部分(組み込みの型と修飾子、cbuffer / tbuffer と namespace、vector<T, N> / matrix<T, R, C> の短い名前) と、コンパイラと HLSL のバージョンで使える構文の違いを答える。
internal sealed class HlslParser : ShaderParser
{
    // パーサを生成する。
    // tokens はプリプロセス済みのトークン列。
    public HlslParser(ImmutableArray<ShaderSyntaxToken> tokens)
        : base(tokens)
    {
    }

    // 解析ツールを生成する。利用者のファイルでないヘッダの関数の中身は読み飛ばす。
    // tokens は解析するトークン列。
    // ownSource は解析しているファイル自身のテキスト。
    // isUserInclude は取り込んだファイルが利用者のものかをパスから判定する。利用者のヘッダの関数は中身まで作る。null なら、解析しているファイルの関数だけを作る。
    public HlslParser(ImmutableArray<ShaderSyntaxToken> tokens, SourceText? ownSource, Func<string, bool>? isUserInclude = null)
        : base(tokens, ownSource, isUserInclude)
    {
    }

    // 受け付ける構文。このコードをコンパイルするコンパイラと HLSL のバージョンのどれかで使えるもの (HlslLanguageFeatures.Any)。既定は FXC で使えるもの。
    public HlslLanguageFeatures Features { get; init; } = HlslDialect.Fxc.Features;

    // 使えない構文の報告 (HL0003) に入れる、どこで使えないかを伝える語 (HlslLanguageOptions.DescribeUnavailable)。
    public string DialectSubject { get; init; } = "FXC";

    protected override string UnavailableSubject => DialectSubject;

    protected override bool AcceptsEnums => Features.Enums;

    protected override bool AcceptsTemplates => Features.Templates;

    protected override bool AcceptsOperatorOverloading => Features.OperatorOverloading;

    protected override bool AcceptsBitfields => Features.Bitfields;

    // そのトークン列が、文・宣言として過不足なく閉じているかを判定する。
    // tokens は判定するトークン列。
    // features は受け付ける構文 (コンパイラと HLSL のバージョンで決まる)。null なら FXC。
    // 閉じていれば true。
    // 構文解析と同じ構文で読む。FXC で読むと、HLSL 2021 の構文 (ビットフィールドなど) を含む文を閉じていないと判断し、条件の巻き上げで文を複製できなかった。
    public static bool IsCompleteUnits(ImmutableArray<ShaderSyntaxToken> tokens, HlslLanguageFeatures? features = null)
    {
        HlslLanguageFeatures accepted = features ?? HlslDialect.Fxc.Features;
        return IsCompleteUnits(tokens, t => new HlslParser(t) { Features = accepted });
    }

    // トークン列の先頭から、文・宣言を 1 つだけ読む (コンパイラは FXC)。
    // tokens は読むトークン列。
    // consumed は読んだトークンの数。読めなかった場合は 0。
    // 誤り無く読めた場合は true。
    public static bool TryParseSingleUnit(ImmutableArray<ShaderSyntaxToken> tokens, out int consumed)
        => TryParseSingleUnit(tokens, static t => new HlslParser(t), out consumed);

    protected override bool IsBuiltInTypeName(string name) => HlslKeywords.IsKnownTypeName(name);

    protected override bool IsDeclarationModifier(string text) => HlslKeywords.DeclarationModifiers.Contains(text);

    protected override bool IsTypePrefixModifier(string text) => HlslKeywords.TypePrefixModifiers.Contains(text);

    protected override bool IsParameterModifier(string text) => HlslKeywords.MeshParameterModifiers.Contains(text);

    // vector<float, 3> と matrix<half, 4, 4> は float3 / half4x4、引数の無い vector / matrix は float4 / float4x4 にする。
    // 引数を読み取れない形は、短い名前にしない。
    protected override string? GetCanonicalTypeName(
        ShaderSyntaxToken name,
        ShaderSyntaxToken? openAngle,
        ImmutableArray<ShaderSyntaxToken> templateArguments)
    {
        bool isVector = name.Text == "vector";

        if (!isVector && name.Text != "matrix")
        {
            return null;
        }

        if (openAngle is null)
        {
            return isVector ? "float4" : "float4x4";
        }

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

    protected override bool IsBuiltInTemplateTypeName(string name) => name is "vector" or "matrix";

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

        return null;
    }

    // 定数バッファの宣言を解析する。
    // 解析した宣言。
    private ConstantBufferDeclarationSyntax ParseConstantBuffer()
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken? name = Current.Kind == ShaderSyntaxKind.IdentifierToken ? Advance() : null;
        ImmutableArray<SemanticSyntax> semantics = ParseSemantics();

        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<DeclarationSyntax> members = ParseMemberDeclarations();
        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");

        // cbuffer のセミコロンは省略できる。
        ShaderSyntaxToken? semicolon = Current.Kind == ShaderSyntaxKind.SemicolonToken ? Advance() : null;

        return new ConstantBufferDeclarationSyntax(keyword, name, semantics, openBrace, members, closeBrace, semicolon);
    }

    // namespace の宣言を解析する。
    // 解析した宣言。
    // 文法: Namespace := 'namespace' Identifier? '{' Declaration* '}'構造体や定数バッファと違い、終端のセミコロンは付かない。
    private NamespaceDeclarationSyntax ParseNamespace()
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken? name = Current.Kind == ShaderSyntaxKind.IdentifierToken ? Advance() : null;
        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<DeclarationSyntax> members = ParseMemberDeclarations();
        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");

        return new NamespaceDeclarationSyntax(keyword, name, openBrace, members, closeBrace);
    }
}
