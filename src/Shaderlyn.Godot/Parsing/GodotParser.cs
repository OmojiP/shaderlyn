using System.Collections.Immutable;
using Shaderlyn.CFamily.Parsing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Godot.Parsing;

// プリプロセス済みの Godot シェーダー言語のトークン列を構文木へ組み立てるパーサ。
// C 系の言語に共通の構文解析器 (ShaderParser) を使い、ここでは Godot の違いだけを答える。
// Godot シェーダー言語は GLSL ES 3.0 から派生した言語で、#version・layout・インターフェースブロックは無い。
// Godot に固有の構文は次のとおり。
// shader_type spatial;、render_mode unshaded, cull_disabled;、stencil_mode …;、group_uniforms a.b;。
// 構文木にしない宣言 (IncompleteDeclarationSyntax) として読み、中の語は意味解析と規則が読む
// uniform のヒント (uniform vec4 c : source_color, hint_range(0, 1) = vec4(1.0);)。
// セマンティクス (SemanticSyntax) の並びとして読む。2 つ目からの区切りはカンマである
// instance uniform / global uniform、varying、補間 (flat / smooth) と精度 (lowp など) の修飾子
internal sealed class GodotParser : ShaderParser
{
    // パーサを生成する。
    // tokens はプリプロセス済みのトークン列。
    public GodotParser(ImmutableArray<ShaderSyntaxToken> tokens)
        : base(tokens)
    {
    }

    // パーサを生成する。利用者のファイルでない取り込みの関数の中身は読み飛ばす。
    // tokens は解析するトークン列。
    // ownSource は解析しているファイル自身のテキスト。
    // isUserInclude は取り込んだファイルが利用者のものかをパスから判定する。
    public GodotParser(ImmutableArray<ShaderSyntaxToken> tokens, SourceText? ownSource, Func<string, bool>? isUserInclude = null)
        : base(tokens, ownSource, isUserInclude)
    {
    }

    // そのトークン列が、文・宣言として過不足なく閉じているかを判定する。
    // tokens は判定するトークン列。
    // 閉じていれば true。
    public static bool IsCompleteUnits(ImmutableArray<ShaderSyntaxToken> tokens)
        => IsCompleteUnits(tokens, static t => new GodotParser(t));

    protected override string UnavailableSubject => "Godot シェーダー言語";

    protected override bool AcceptsEnums => false;

    protected override bool AcceptsTemplates => false;

    protected override bool AcceptsOperatorOverloading => false;

    protected override bool AcceptsBitfields => false;

    // Godot は float[3] a; の書き方も読む。
    protected override bool AcceptsArrayTypes => true;

    protected override bool ReadsTypeNameCallAsExpression => true;

    // Godot の字句解析は、浮動小数点数の f と整数の u だけを接尾辞として読む。
    protected override bool IsNumericSuffixAccepted(string suffix, bool floating)
        => floating ? suffix is "f" or "F" : suffix is "u" or "U";

    protected override bool IsBuiltInTypeName(string name) => GodotKeywords.BuiltInTypes.Contains(name);

    // 仮引数の in / out / inout も、宣言の前の修飾子として読む (仮引数の前の修飾子の並びも同じ読み方をする)。
    protected override bool IsDeclarationModifier(string text)
        => GodotKeywords.Qualifiers.Contains(text) || GodotKeywords.ParameterQualifiers.Contains(text);

    protected override bool IsTypePrefixModifier(string text) => false;

    protected override bool IsParameterModifier(string text) => false;

    // uniform のヒントの並び (: source_color, filter_linear) は、カンマの後ろがヒントの名前なら続く。
    protected override bool ContinuesSemanticList(string name) => GodotKeywords.Hints.Contains(name);

    protected override DeclarationSyntax? TryParseLanguageDeclaration()
    {
        // shader_type spatial; / render_mode unshaded, cull_disabled; / stencil_mode read, compare_equal, 1; / group_uniforms a.b;
        if (Current.Kind == ShaderSyntaxKind.IdentifierToken && GodotKeywords.ModeDeclarations.Contains(Current.Text))
        {
            return SkipToSemicolon();
        }

        return null;
    }

    // セミコロンまでを、構文木にしない宣言として読む。
    // 読んだトークンを持つ宣言。
    private IncompleteDeclarationSyntax SkipToSemicolon()
    {
        ImmutableArray<ShaderSyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.SemicolonToken)
        {
            tokens.Add(Advance());
        }

        tokens.Add(Expect(ShaderSyntaxKind.SemicolonToken, "';'"));
        return new IncompleteDeclarationSyntax(tokens.ToImmutable());
    }
}
