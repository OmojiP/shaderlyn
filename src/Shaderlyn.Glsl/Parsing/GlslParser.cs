using System.Collections.Immutable;
using Shaderlyn.CFamily.Parsing;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Glsl.Syntax;

namespace Shaderlyn.Glsl.Parsing;

// プリプロセス済みの GLSL トークン列を構文木へ組み立てるパーサ。
// C 系の言語に共通の構文解析器 (ShaderParser) を使い、ここでは GLSL の違いだけを答える。
// 組み込みの型と修飾子、layout(...)、インターフェースブロック、precision 文、修飾子だけの宣言である。
// HLSL にだけある構文 (template・enum・演算子の多重定義・ビットフィールド) は読まない。
internal sealed class GlslParser : ShaderParser
{
    // 語がキーワードかを決める規則。言語のバージョンが分からなければ無い (表の語はすべてキーワード)。
    private readonly GlslWordRules? _rules;

    // 語と、今の位置より前の #extension の数ごとの、キーワードかの答え。
    private readonly Dictionary<(string Word, int Directives), bool> _keywords = [];

    // #extension の指令。出力の中の位置 (この位置から後ろのトークンに効く)、拡張の名前 (all を含む)、有効にするか。出力の中の位置の順。
    // 無ければ、ファイルのどこかで有効にした拡張 (GlslLanguageOptions.Extensions) を見る。
    private readonly ImmutableArray<(int OutputIndex, string Name, bool On)> _extensionDirectives = [];

    // ファイルのどこかで有効にした拡張。_extensionDirectives が無いときに見る。
    private readonly GlslExtensionSet _extensions = GlslExtensionSet.Empty;

    // パーサを生成する。
    // tokens はプリプロセス済みのトークン列。
    public GlslParser(ImmutableArray<ShaderSyntaxToken> tokens)
        : base(tokens)
    {
    }

    // 解析ツールを生成する。利用者のファイルでないヘッダの関数の中身は読み飛ばす。
    // tokens は解析するトークン列。
    // ownSource は解析しているファイル自身のテキスト。
    // isUserInclude は取り込んだファイルが利用者のものかをパスから判定する。
    // language は言語の設定。バージョンと拡張で、語がキーワードかが変わる (GlslWordRules)。
    // directives はプリプロセッサが覚えた #version と #extension。#extension は書いた位置より後ろのトークンにだけ効く (glslang)。
    // 渡さなければ、ファイルのどこかで有効にした拡張をどの位置でも有効とする。
    public GlslParser(
        ImmutableArray<ShaderSyntaxToken> tokens,
        SourceText? ownSource,
        Func<string, bool>? isUserInclude = null,
        GlslLanguageOptions? language = null,
        ImmutableArray<RecordedDirective> directives = default)
        : base(tokens, ownSource, isUserInclude)
    {
        _extensions = language?.Extensions ?? GlslExtensionSet.Empty;
        _extensionDirectives =
        [
            .. (directives.IsDefault ? [] : directives)
                .Where(d => d.Directive.Text == "extension" && d.Tokens is [_, { Kind: ShaderSyntaxKind.ColonToken }, _, ..])
                .Select(d => (d.OutputIndex, d.Tokens[0].Text, d.Tokens[2].Text != "disable")),
        ];
        _rules = language is { Version: { } version }
            ? new GlslWordRules(version, language.Profile == GlslProfile.Es, language.Stage, language.Vulkan, IsExtensionOnHere)
            : null;
    }

    // 今の位置で拡張が有効か。今の位置より前の、最後のその拡張 (か all) の #extension で決まる。
    private bool IsExtensionOnHere(string name)
    {
        if (_extensionDirectives.IsEmpty)
        {
            return _extensions.Contains(name);
        }

        bool on = false;

        foreach ((int outputIndex, string extension, bool enabled) in _extensionDirectives)
        {
            if (outputIndex > Position)
            {
                break;
            }

            if (extension == name || extension == "all")
            {
                on = enabled;
            }
        }

        return on;
    }

    // 今の位置より前にある #extension の数。
    private int DirectivesBefore()
    {
        int count = 0;

        while (count < _extensionDirectives.Length && _extensionDirectives[count].OutputIndex <= Position)
        {
            count++;
        }

        return count;
    }

    // 語が、言語のバージョンと有効にした拡張でキーワードかを判定する。4.00 より前の sample や、拡張を有効にしていない rayPayloadEXT は名前である。
    // word は語。
    // キーワードなら true。予約語は名前として読む (誤りは別に報告する)。
    private bool IsKeyword(string word)
    {
        if (_rules is null)
        {
            return true;
        }

        int directives = DirectivesBefore();

        if (!_keywords.TryGetValue((word, directives), out bool keyword))
        {
            keyword = _keywords[(word, directives)] = _rules.Classify(word).Kind == GlslWordKind.Keyword;
        }

        return keyword;
    }

    protected override string UnavailableSubject => "GLSL";

    protected override bool AcceptsEnums => false;

    protected override bool AcceptsTemplates => false;

    protected override bool AcceptsOperatorOverloading => false;

    protected override bool AcceptsBitfields => false;

    protected override bool AcceptsArrayTypes => true;

    // 文の属性 (GL_EXT_control_flow_attributes) に要る拡張と値を検査するため。
    protected override bool KeepsDoubleBracketAttributes => true;

    // glslang の single_declaration の fully_specified_type だけの形 (declarationWithoutName)。
    protected override bool AcceptsDeclarationWithoutName => true;

    // レイトレーシングの ignoreIntersectionEXT; / terminateRayEXT; (GL_EXT_ray_tracing)、demote; (GL_EXT_demote_to_helper_invocation)、terminateInvocation; (GL_EXT_terminate_invocation)。
    protected override bool IsLanguageJumpKeyword(string text)
        => text is "ignoreIntersectionEXT" or "terminateRayEXT" or "demote" or "terminateInvocation" && IsKeyword(text);

    // glslang 16.6.0 の字句解析と同じ。整数は u・l・s をこの順に組み合わせたもの (u、ul、us、uls、l、s)。
    // 浮動小数点数は f、lf (double)、hf (float16_t) と、8 ビットの浮動小数点数の fe2m1 などである。
    // 小数点も指数も無い 1f は誤り (glslang の「float literal needs a decimal point or exponent」)。
    protected override bool IsNumericSuffixAccepted(string suffix, bool floating)
    {
        string lower = suffix.ToLowerInvariant();

        return floating
            ? lower is "f" or "lf" or "hf" || suffix is "fe2m1" or "fe3m2" or "fe2m3" or "fue8m0" or "fmxint8"
            : lower is "u" or "ul" or "us" or "uls" or "l" or "s";
    }

    // そのトークン列が、文・宣言として過不足なく閉じているかを判定する。
    // tokens は判定するトークン列。
    // 閉じていれば true。
    public static bool IsCompleteUnits(ImmutableArray<ShaderSyntaxToken> tokens)
        => IsCompleteUnits(tokens, static t => new GlslParser(t));

    protected override bool IsBuiltInTypeName(string name) => GlslKeywords.IsBuiltInType(name) && IsKeyword(name);

    // 型の引数を取る型 (coopmat<…>(x)、vector<float, 5>(x)) の値の作成を、比較の連なりと取り違えないために使う。
    protected override bool IsBuiltInTemplateTypeName(string name) => GlslKeywords.ParameterizedTypes.Contains(name) && IsKeyword(name);

    protected override bool ReadsTypeNameCallAsExpression => true;

    protected override bool TakesParenthesizedTypeArguments(string name) => name == "spirv_type" && IsKeyword(name);

    // nonuniformEXT は修飾子 (nonuniformEXT in vec4 v;) にも、値に付ける関数のような書き方 (nonuniformEXT(i)) にもなる。開き括弧が続けば式として読む。
    protected override bool IsDeclarationModifier(string text)
        => GlslKeywords.Qualifiers.Contains(text) && IsKeyword(text) && !(text == "nonuniformEXT" && Peek(1).Kind == ShaderSyntaxKind.OpenParenToken);

    protected override bool IsTypePrefixModifier(string text) => false;

    protected override bool IsParameterModifier(string text) => false;

    // layout(...) と、GL_EXT_spirv_intrinsics の spirv_decorate(...) などを括弧ごと修飾子として読む。中の値は構文木にしない。
    protected override bool TryParseModifierGroup(ImmutableArray<ShaderSyntaxToken>.Builder modifiers)
    {
        if (!IsQualifierGroup(Current.Text) || Peek(1).Kind != ShaderSyntaxKind.OpenParenToken)
        {
            return false;
        }

        modifiers.Add(Advance());
        int depth = 0;

        while (!AtEnd)
        {
            ShaderSyntaxToken token = Advance();
            modifiers.Add(token);

            if (token.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (token.Kind == ShaderSyntaxKind.CloseParenToken && --depth == 0)
            {
                break;
            }
        }

        return true;
    }

    protected override DeclarationSyntax? TryParseLanguageDeclaration()
    {
        // precision highp float;
        if (CurrentTextIs("precision") && IsKeyword("precision"))
        {
            return SkipToSemicolon();
        }

        int afterModifiers = SkipModifiersAhead(out bool hasBlockQualifier, out int modifierCount);

        if (modifierCount == 0)
        {
            return null;
        }

        ShaderSyntaxToken next = Peek(afterModifiers);

        // 修飾子だけの宣言: layout(local_size_x = 16) in; / layout(triangles) in;
        if (next.Kind == ShaderSyntaxKind.SemicolonToken)
        {
            return SkipToSemicolon();
        }

        // 既にある名前に修飾子を足す宣言: invariant gl_Position; / precise x, y;
        if (next.Kind == ShaderSyntaxKind.IdentifierToken
            && !IsBuiltInTypeName(next.Text)
            && Peek(afterModifiers + 1).Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CommaToken)
        {
            return SkipToSemicolon();
        }

        // インターフェースブロック: uniform UBO { ... } ubo;
        // ディスクリプターヒープの中には、名前の無いブロックも置ける (GL_EXT_structured_descriptor_heap の layout(buffer_reference) buffer { ... } inlineRef;)。
        if (hasBlockQualifier
            && ((next.Kind == ShaderSyntaxKind.IdentifierToken && Peek(afterModifiers + 1).Kind == ShaderSyntaxKind.OpenBraceToken)
                || next.Kind == ShaderSyntaxKind.OpenBraceToken))
        {
            return ParseInterfaceBlock();
        }

        return null;
    }

    // 今の位置から、修飾子 (1 語と layout(...)) の並びを読み進めずに数える。
    // hasBlockQualifier はインターフェースブロックを作る修飾子があったか。
    // modifierCount は修飾子の数。
    // 修飾子の並びの直後のトークンの、今の位置からの距離。
    private int SkipModifiersAhead(out bool hasBlockQualifier, out int modifierCount)
    {
        hasBlockQualifier = false;
        modifierCount = 0;
        int offset = 0;

        while (true)
        {
            ShaderSyntaxToken token = Peek(offset);

            if (token.Kind != ShaderSyntaxKind.IdentifierToken)
            {
                return offset;
            }

            if (IsQualifierGroup(token.Text) && Peek(offset + 1).Kind == ShaderSyntaxKind.OpenParenToken)
            {
                int depth = 0;
                offset++;

                while (Peek(offset).Kind != ShaderSyntaxKind.EndOfFileToken)
                {
                    ShaderSyntaxKind kind = Peek(offset).Kind;
                    offset++;

                    if (kind == ShaderSyntaxKind.OpenParenToken)
                    {
                        depth++;
                    }
                    else if (kind == ShaderSyntaxKind.CloseParenToken && --depth == 0)
                    {
                        break;
                    }
                }

                modifierCount++;
                continue;
            }

            if (!GlslKeywords.Qualifiers.Contains(token.Text)
                || !IsKeyword(token.Text)
                || (token.Text == "nonuniformEXT" && Peek(offset + 1).Kind == ShaderSyntaxKind.OpenParenToken))
            {
                return offset;
            }

            hasBlockQualifier |= GlslKeywords.BlockQualifiers.Contains(token.Text);
            modifierCount++;
            offset++;
        }
    }

    // 括弧に値を取る修飾子か (GlslKeywords.QualifierGroups と、関数と宣言に付く GL_EXT_spirv_intrinsics の指定)。
    // text はトークンの文字列。
    // そうなら true。
    // spirv_instruction(...) は関数の宣言の前に、spirv_execution_mode(...) は修飾子だけの宣言として書く。
    // どちらも宣言の修飾子として読めば、それぞれ関数の宣言と、読み飛ばす宣言になる。
    private bool IsQualifierGroup(string text)
        => (GlslKeywords.QualifierGroups.Contains(text) || text is "spirv_instruction" or "spirv_execution_mode" or "spirv_execution_mode_id")
           && IsKeyword(text);

    // インターフェースブロックを読む。
    // 読んだ宣言。
    // インスタンスの名前があるブロック (uniform UBO { mat4 m; } ubo;) は、構造体の宣言として読む。
    // 構造体とそれに続けて宣言した変数 (struct UBO { mat4 m; } ubo;) と同じく、ubo.m で使うからである。
    // 最後の修飾子をキーワードに、それより前の修飾子を StructDeclarationSyntax.Modifiers に置く。
    // インスタンスの名前が無いブロックは、メンバーがそのまま外側の名前になる (HLSL の cbuffer と同じ)。InterfaceBlockDeclarationSyntax として読む。
    private DeclarationSyntax ParseInterfaceBlock()
    {
        ImmutableArray<ShaderSyntaxToken> modifiers = ParseModifiers();
        ShaderSyntaxToken? name = Current.Kind == ShaderSyntaxKind.OpenBraceToken ? null : Advance();
        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<DeclarationSyntax> members = ParseMemberDeclarations();
        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");

        // layout(buffer_reference) のブロックは型を宣言する (GL_EXT_buffer_reference)。Vertices v = Vertices(address); と使う。
        // layout(buffer_type) のブロックも、ディスクリプターヒープの中に置く型を宣言する (GL_EXT_structured_descriptor_heap)。
        bool declaresType = modifiers.Any(m => m.Text is "buffer_reference" or "buffer_type");

        if (Current.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            VariableDeclaratorSyntax instance = ParseDeclaratorRest(Advance());
            ShaderSyntaxToken end = Expect(ShaderSyntaxKind.SemicolonToken, "';'");

            // ブロックの名前は型の名前ではなく、入力と出力で同じ名前を使える。修飾子と合わせた名前 (in block) を型の名前にする。
            // 名前の無いブロックは、変数の名前と合わせる。型を宣言するブロックの名前は、そのまま型の名前である。
            return new StructDeclarationSyntax(
                modifiers[^1], name, openBrace, members, closeBrace, [ShaderNodeOrTokenEntry.FromNode(instance)], end)
            {
                Modifiers = modifiers[..^1],
                NameOverride = name is null ? $"{modifiers[^1].Text} {instance.Name}"
                    : declaresType ? null
                    : $"{modifiers[^1].Text} {name.Text}",
            };
        }

        name ??= Expect(ShaderSyntaxKind.IdentifierToken, "ブロックの変数の名前");
        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");

        if (declaresType)
        {
            return new StructDeclarationSyntax(modifiers[^1], name, openBrace, members, closeBrace, [], semicolon)
            {
                Modifiers = modifiers[..^1],
            };
        }

        return new InterfaceBlockDeclarationSyntax(modifiers, name, openBrace, members, closeBrace, semicolon);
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
