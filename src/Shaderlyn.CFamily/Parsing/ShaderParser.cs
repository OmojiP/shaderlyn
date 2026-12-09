using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Parsing;

// 前処理済みの C 系シェーダー言語を解析する再帰下降パーサ。言語固有の構文は派生型で判定する。
// 欠落トークンを補い、解釈できない範囲は Incomplete 系のノードへ回収する。
internal abstract class ShaderParser
{
    // マクロ展開に失敗したファイルの構文エラーで、他の診断が埋もれるのを防ぐ。
    public const int MaxReportedErrors = 32;

    // マクロ展開で長くなった二項式を走査するときの再帰深度を制限する。
    public const int MaxBinaryOperands = 8192;

    private readonly ImmutableArray<ShaderSyntaxToken> _tokens;
    private readonly SourceText? _ownSource;
    private readonly Func<string, bool>? _isUserInclude;
    private readonly Dictionary<SourceText, bool> _ownSources = [];
    private readonly ImmutableArray<Diagnostic>.Builder _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();

    // ここまでに読んだ typedef の、別名から元の型の名前への対応。
    private readonly Dictionary<string, string> _typeAliases = new(StringComparer.Ordinal);
    private int _index;
    private int _reportedErrors;

    // 最後に構文エラーを報告した位置のトークン。同じ位置で重ねて報告しないために使う。
    private ShaderSyntaxToken? _lastErrorToken;

    // 前処理済みのトークン列を受け取る。
    protected ShaderParser(ImmutableArray<ShaderSyntaxToken> tokens)
        => _tokens = tokens.IsDefault ? [] : tokens;

    // 診断対象となる利用者のファイルだけ、関数の本体を解析する。isUserInclude が null の場合は入力ファイルに限る。
    // 外部ヘッダは宣言と波括弧を残す。CF0311 の実装判定と位置の取得に必要。
    // Unity 同梱シェーダー 200 件では、構文解析と親ノードの設定が CPU 時間の半分を占めた。
    protected ShaderParser(ImmutableArray<ShaderSyntaxToken> tokens, SourceText? ownSource, Func<string, bool>? isUserInclude = null)
        : this(tokens)
    {
        _ownSource = ownSource;
        _isUserInclude = isUserInclude;
    }

    // --------------------------------------------------------------------
    // 言語ごとの違い
    // --------------------------------------------------------------------

    // 使えない構文の報告 (HL0003) に入れる、どこで使えないかを伝える語 (FXC / Unity)。
    protected abstract string UnavailableSubject { get; }

    // enum を読むか。読まなければ、報告して読み飛ばす。
    protected abstract bool AcceptsEnums { get; }

    // template を読むか。読まなければ、報告して読み飛ばす。
    protected abstract bool AcceptsTemplates { get; }

    // 演算子の多重定義を読むか。
    protected abstract bool AcceptsOperatorOverloading { get; }

    // ビットフィールドを読むか。
    protected abstract bool AcceptsBitfields { get; }

    // 型の側の配列 (GLSL の vec4[3] positions) と、配列のコンストラクタ (float[](0.1, 0.2)) を読むか。既定は読まない。
    protected virtual bool AcceptsArrayTypes => false;

    // ファイルの終わりで足りないもの (; や }) を、ファイルの本当の終わりで伝えるか。偽なら、最後のトークンの直後で伝える。
    // slangc は、ファイルの終わりの位置 (最後の改行の後ろ) で伝える。
    protected virtual bool ReportsEndOfFileAtTextEnd => false;

    // 名前の無い宣言 (GLSL の uniform atomic_uint;) を、型の無い宣言と同じく読むか。
    protected virtual bool AcceptsDeclarationWithoutName => false;

    // 二重角括弧の属性 (GLSL の [[unroll]]) を、読み飛ばさずに構文木に残すか。
    protected virtual bool KeepsDoubleBracketAttributes => false;

    // discard と同じ形で、語と ; だけで書く文 (GLSL の ignoreIntersectionEXT;) の語かを判定する。既定は無い。
    // text は判定する語。
    // その文の語なら true。
    protected virtual bool IsLanguageJumpKeyword(string text) => false;

    // 数値リテラルの接尾辞を、この言語で書けるかを判定する。
    // suffix は接尾辞 (空でない)。
    // floating は小数点か指数を持つリテラルか。
    // 書ければ true。
    // 既定は HLSL の接尾辞 (f h u l の並び)。字句解析は GLSL の接尾辞 (3s など) も 1 つのトークンにする。
    protected virtual bool IsNumericSuffixAccepted(string suffix, bool floating)
        => suffix.All(c => c is 'f' or 'F' or 'h' or 'H' or 'u' or 'U' or 'l' or 'L');

    // 文の先頭の、組み込みの型の名前に開き括弧が続く形 (vec4(x);) を、値の作成の式として読むか。
    // 既定は宣言として読む。GLSL には括弧で囲んだ宣言子が無いので、式である。
    protected virtual bool ReadsTypeNameCallAsExpression => false;

    // 型の名前の後ろに、括弧で囲んだ引数を取る型か (GL_EXT_spirv_intrinsics の spirv_type(id = 30))。
    // name は型の名前。
    // 取るなら true。
    protected virtual bool TakesParenthesizedTypeArguments(string name) => false;

    // 括弧の型引数の後ろに、-> と戻り値の型が続く型か (Slang の functype(int) -> int)。
    // name は型の名前。
    // 続くなら true。既定は false。
    protected virtual bool TypeArgumentsTakeReturnType(string name) => false;

    // セマンティクスの後ろのカンマに続く語を、同じ並びの続きとして読むか (Godot の uniform vec4 c : source_color, filter_linear;)。既定は読まない。
    // name はカンマの後ろの語。
    // 続きとして読むなら true。読まなければ、カンマは次の宣言子の区切りである。
    protected virtual bool ContinuesSemanticList(string name) => false;

    // 組み込みの型の名前かを判定する。
    // 組み込みの型なら true。
    protected abstract bool IsBuiltInTypeName(string name);

    // 宣言の前に置ける修飾子 (static・uniform など) かを判定する。
    // text は判定する語。
    // 修飾子なら true。
    protected abstract bool IsDeclarationModifier(string text);

    // 型名の前に置ける修飾子 (const・unsigned など) かを判定する。
    // text は判定する語。
    // 修飾子なら true。
    protected abstract bool IsTypePrefixModifier(string text);

    // 仮引数の前にだけ置ける修飾子 (HLSL のメッシュシェーダーの vertices など) かを判定する。
    // text は判定する語。
    // 修飾子なら true。
    protected abstract bool IsParameterModifier(string text);

    // 同じ型の別の書き方を、短い名前にする (TypeSyntax.CanonicalName)。
    // name は型名のトークン。
    // openAngle はテンプレート引数の開き山括弧。無い場合は null。
    // templateArguments はテンプレート引数のトークン。カンマを含む。
    // 短い名前。当てはまらなければ null。
    protected virtual string? GetCanonicalTypeName(
        ShaderSyntaxToken name,
        ShaderSyntaxToken? openAngle,
        ImmutableArray<ShaderSyntaxToken> templateArguments)
        => null;

    // 型引数を書いて値を作れる組み込みの型 (HLSL の vector<float, 2>(x, y) の vector) かを判定する。
    // そうなら true。言語のバージョンに関わらず、式の中で型引数付きの呼び出しとして読む。
    protected virtual bool IsBuiltInTemplateTypeName(string name) => false;

    // 1 語ではない修飾 (GLSL の layout(location = 0) など) を、今の位置から読む。
    // modifiers は読んだトークンを足す先。
    // 読んだら true。今の位置がそうでなければ false (何も読まない)。
    // 宣言の前の修飾子の並びの中で、1 語の修飾子 (IsDeclarationModifier) と交互に尋ねる。
    protected virtual bool TryParseModifierGroup(ImmutableArray<ShaderSyntaxToken>.Builder modifiers) => false;

    // その言語にだけある宣言 (HLSL の cbuffer など) を読む。
    // 読んだ宣言。今の位置がそうでなければ null (何も読まない)。
    // 属性・enum・template・typedef・static_assert の後、修飾子の前に尋ねる。
    protected virtual DeclarationSyntax? TryParseLanguageDeclaration() => null;

    // 言語に固有の宣言を読む。属性を読んだ後に呼ぶ。既定は TryParseLanguageDeclaration() を呼ぶ。
    // attributes は宣言の前の属性 (Slang の [shader("compute")] など)。
    // 読んだ宣言。その言語の宣言でなければ null。
    protected virtual DeclarationSyntax? TryParseLanguageDeclaration(ImmutableArray<AttributeSyntax> attributes) => TryParseLanguageDeclaration();

    // 修飾子と同じ綴りの語 (out・point・buffer) を、後ろに名前が続かないときは変数の名前として読むか (Slang)。
    protected virtual bool ModifierWordsCanBeNames => false;

    // 型の名前を . で修飾してよいか (Slang の BCTile.Differential)。型引数を書いた型の後ろの . も静的なメンバーとして読む (MLVec<4>.fromArray)。
    protected virtual bool AcceptsDottedTypeNames => false;

    // 型引数を書いて呼べる名前 (ジェネリックの関数と型) として覚える。
    protected void RegisterTemplateName(string name) => _templateNames.Add(name);

    // 構造体と列挙型の閉じ波括弧の後ろの ; を省いてよいか (Slang)。
    protected virtual bool AllowsOmittedTypeSemicolon => false;

    // 型の宣言の終わりの ; を読む。省いてよい言語で無ければ、省いたことにする。
    // 読んだ ;。省いたなら、欠けたトークン。
    private ShaderSyntaxToken ExpectTypeSemicolon()
        => AllowsOmittedTypeSemicolon && Current.Kind != ShaderSyntaxKind.SemicolonToken
            ? CreateMissingToken(ShaderSyntaxKind.SemicolonToken)
            : Expect(ShaderSyntaxKind.SemicolonToken, "';'");

    // 言語に固有の文を読む (Slang の let / var など)。文の属性を読んだ後、ほかの文より先に呼ぶ。
    // 読んだ文。その言語の文でなければ null (位置を動かさない)。
    protected virtual StatementSyntax? TryParseLanguageStatement() => null;

    // 宣言の名前の後ろのジェネリックの仮引数 (Slang の T f<T : IFoo>(T x)、struct Box<T>) を読む。
    // 読んだなら true。
    protected virtual bool TryParseGenericParameters() => false;

    // 読んだジェネリックの仮引数の並び。次に作る関数か構造体の宣言に付ける (TakeGenericParameters)。
    private ImmutableArray<ShaderSyntaxToken> _pendingGenericParameters = [];

    // 読んだジェネリックの仮引数の並びを、次に作る関数か構造体の宣言のために覚える。
    // tokens は山括弧を含むトークン。
    protected void RememberGenericParameters(ImmutableArray<ShaderSyntaxToken> tokens) => _pendingGenericParameters = tokens;

    // 覚えたジェネリックの仮引数の並びを取り出す (取り出したら忘れる)。
    // 覚えた並び。無ければ空。
    protected ImmutableArray<ShaderSyntaxToken> TakeGenericParameters()
    {
        ImmutableArray<ShaderSyntaxToken> tokens = _pendingGenericParameters;
        _pendingGenericParameters = [];
        return tokens;
    }

    // 関数の仮引数の後ろと構造体の基底の後ろに書く、言語に固有のもの (Slang の -> T、where T : IFoo、2 つ目からの基底) を読み飛ばす。
    protected virtual void SkipDeclarationSuffix()
    {
    }

    // 型の後ろの * をポインターの型として読むか (Slang の float4* p)。
    protected virtual bool AcceptsPointerTypes => false;

    // 文の先頭が、言語に固有の形の宣言か (Slang の float4* p = …;)。
    // 宣言なら true。
    protected virtual bool LooksLikeLanguageDeclaration() => false;

    // 文の先頭が、型の名前で始まっても、言語に固有の形の式か (Slang の Texture2D(h).GetDimensions(…);)。
    // 式なら true。
    protected virtual bool LooksLikeLanguageExpression() => false;

    // 式の後ろに続く、言語に固有のもの (Slang の x is T、x as T、p->x) を読む。
    // expression はここまでの式。
    // 読んだ式。続くものが無ければ null (位置を動かさない)。
    protected virtual ExpressionSyntax? TryParseLanguagePostfix(ExpressionSyntax expression) => null;

    // 式の先頭の、言語に固有の形 (Slang のラムダ式 (int x) => x など) を読む。
    // 読んだ式。その形でなければ null (位置を動かさない)。
    protected virtual ExpressionSyntax? TryParseLanguagePrimary() => null;

    // if・while などの条件の、言語に固有の形 (Slang の if (let x = optional)) を読む。
    // 読んだ条件。その形でなければ null (位置を動かさない)。
    protected virtual ExpressionSyntax? TryParseLanguageCondition() => null;

    // 今の位置。トークン列 (プリプロセスの出力) の中の番号。言語に固有の形を先読みして、違えば戻すためにも使う。
    protected int Position
    {
        get => _index;
        set => _index = value;
    }

    // 構文木にせずに解析を省略したトークンの識別子を、名前を解析していない場所の名前として残す。
    // tokens は解析を省略したトークン。
    protected void MarkUnanalyzed(IEnumerable<ShaderSyntaxToken> tokens)
        => _unanalyzedIdentifiers.AddRange(tokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken));

    // 構文木にせずに解析を省略した宣言に現れた識別子。ParseCompilationUnit のあとで揃う。
    // 報告せずに解析を省略した宣言のためにある。HLSL 2021 の class や template の明示的な特殊化は構文木にしないので、その名前はどこにも宣言されていないことになる。
    // 呼び出しを「宣言されていない関数」と報告すると、正しいコードを誤りとして指摘することになる。
    // 読み飛ばした #if の分岐と同じく、解析していない場所に現れた名前として扱う。
    // 報告して解析を省略した宣言 (どのコンパイラと HLSL のバージョンでも使えない構文) では、ブロックの解析そのものが不完全になるので集めない。
    public ImmutableArray<ShaderSyntaxToken> UnanalyzedIdentifiers => [.. _unanalyzedIdentifiers];

    private readonly List<ShaderSyntaxToken> _unanalyzedIdentifiers = [];

    // そのトークン列が、文・宣言として過不足なく閉じているかを判定する。
    // tokens は判定するトークン列。
    // create はトークン列を読むパーサを作る (シェーダー言語ごとの派生した型)。
    // 閉じていれば true。
    // 括弧の数では判定できない。float v = ; は括弧が釣り合い末尾も ; だが、文ではない。
    // 中身が構成によって変わるマクロを複製すると、この形が現れる(#define VAL と #define VAL 1 を切り替えた場合)。
    // 文法で確かめれば、あとで本番の構文解析が見るものと同じ入力を、同じ規則で読むことになる。判断がずれる余地が無い。
    // 1 つに限らない。マクロが 2 つの文に展開されることはあり、どちらも閉じているならそのまま並べてよい。
    protected static bool IsCompleteUnits(
        ImmutableArray<ShaderSyntaxToken> tokens,
        Func<ImmutableArray<ShaderSyntaxToken>, ShaderParser> create)
    {
        if (tokens.IsDefaultOrEmpty)
        {
            return true;
        }

        int consumed = 0;

        while (consumed < tokens.Length)
        {
            if (!TryParseSingleUnit(tokens[consumed..], create, out int length))
            {
                return false;
            }

            consumed += length;
        }

        return true;
    }

    // トークン列の先頭から、文・宣言を 1 つだけ読む。
    // tokens は読むトークン列。
    // create はトークン列を読むパーサを作る (シェーダー言語ごとの派生した型)。
    // consumed は読んだトークンの数。読めなかった場合は 0。
    // 誤り無く読めた場合は true。
    // 文として読めなければ宣言として読み直す。関数の中なら文、ファイルの直下なら宣言だが、どちらの位置のトークン列かは呼び出し側にも分からないことがある。
    protected static bool TryParseSingleUnit(
        ImmutableArray<ShaderSyntaxToken> tokens,
        Func<ImmutableArray<ShaderSyntaxToken>, ShaderParser> create,
        out int consumed)
    {
        if (TryParseOne(tokens, create, asStatement: true, out consumed))
        {
            return true;
        }

        return TryParseOne(tokens, create, asStatement: false, out consumed);
    }

    // 1 つ分を読んでみる。
    // tokens は読むトークン列。
    // create はトークン列を読むパーサを作る (シェーダー言語ごとの派生した型)。
    // asStatement は文として読むなら true、宣言なら false。
    // consumed は読んだトークンの数。
    // 誤り無く読めた場合は true。
    // 解析は失敗しても例外を投げない。誤りは診断として溜まり、読めなかった部分は IncompleteDeclarationSyntax になる。そのため、診断の有無と進んだ量の両方を見る。
    private static bool TryParseOne(
        ImmutableArray<ShaderSyntaxToken> tokens,
        Func<ImmutableArray<ShaderSyntaxToken>, ShaderParser> create,
        bool asStatement,
        out int consumed)
    {
        ShaderParser parser = create(tokens);
        ShaderSyntaxNode unit = asStatement ? parser.ParseStatement() : parser.ParseDeclaration();

        consumed = parser._index;

        if (parser._diagnostics.Count > 0 || consumed == 0 || unit is IncompleteDeclarationSyntax)
        {
            consumed = 0;
            return false;
        }

        return true;
    }

    protected ShaderSyntaxToken Current => Peek(0);


    protected bool AtEnd => _index >= _tokens.Length || Current.Kind == ShaderSyntaxKind.EndOfFileToken;

    // ファイル全体を解析する。
    // diagnostics は解析中に検出した構文エラー。
    // 構文木の根。
    public CompilationUnitSyntax ParseCompilationUnit(out ImmutableArray<Diagnostic> diagnostics)
    {
        ImmutableArray<DeclarationSyntax>.Builder declarations =
            ImmutableArray.CreateBuilder<DeclarationSyntax>();

        int transparent = 0;

        while (!AtEnd)
        {
            if (TryParseTransparentBrace(declarations, ref transparent))
            {
                continue;
            }

            int positionBefore = _index;
            declarations.Add(ParseDeclaration());

            // 解析が 1 トークンも進まなかった場合は無限ループになる。
            // 文法の想定外に落ちた時の最後の防壁。
            if (_index == positionBefore)
            {
                declarations.Add(new IncompleteDeclarationSyntax([Advance()]));
            }
        }

        diagnostics = _diagnostics.ToImmutable();
        return new CompilationUnitSyntax(declarations.ToImmutable(), Current)
        {
            TypeAliases = _typeAliases.ToFrozenDictionary(StringComparer.Ordinal),
        };
    }

    // --------------------------------------------------------------------
    // 宣言
    // --------------------------------------------------------------------

    // トップレベルまたはブロック内の宣言を 1 つ解析する。
    // 解析した宣言。
    // 文法: Declaration := Attribute* Modifier* (StructDeclaration | LanguageDeclaration | Typedef | FunctionOrVariable)
    protected DeclarationSyntax ParseDeclaration()
    {
        if (Current.Kind == ShaderSyntaxKind.SemicolonToken)
        {
            // 余分なセミコロン。誤りではないので、報告せずに読み飛ばす。
            return new IncompleteDeclarationSyntax([Advance()]);
        }

        ImmutableArray<AttributeSyntax> attributes = ParseAttributes();

        // enum は DXC 2017 から使える。どのコンパイラと HLSL のバージョンでも使えなければ、報告して読み飛ばす (FXC / DXC 2016)。
        if (CurrentTextIs("enum"))
        {
            return AcceptsEnums
                ? ParseEnum(attributes)
                : ParseUnsupportedTypeDeclaration(endsWithSemicolon: true, report: true);
        }

        // template は DXC 2021 から使える。どのコンパイラと HLSL のバージョンでも使えなければ、報告して読み飛ばす。
        // 使えるのに型引数の並びを読めない形 (既定値の中の >>) は、報告せずに読み飛ばす。
        if (CurrentTextIs("template"))
        {
            return AcceptsTemplates && TryParseTemplate() is { } template
                ? template
                : ParseUnsupportedTypeDeclaration(endsWithSemicolon: false, report: !AcceptsTemplates);
        }

        if (CurrentTextIs("typedef"))
        {
            return ParseTypedef();
        }

        if (IsStaticAssert())
        {
            return ParseStaticAssert();
        }

        if (TryParseLanguageDeclaration(attributes) is { } languageDeclaration)
        {
            return languageDeclaration;
        }

        // using namespace dx; (シェーダーモデル 6.9 の dx::HitObject など)。名前の引き方には関わらないので読み飛ばす。
        // 修飾した名前 (dx::HitObject) は今までどおり読める。
        if (CurrentTextIs("using"))
        {
            ImmutableArray<ShaderSyntaxToken>.Builder skipped = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

            while (!AtEnd && Current.Kind != ShaderSyntaxKind.SemicolonToken)
            {
                skipped.Add(Advance());
            }

            if (Current.Kind == ShaderSyntaxKind.SemicolonToken)
            {
                skipped.Add(Advance());
            }

            return new IncompleteDeclarationSyntax(skipped.ToImmutable());
        }

        ImmutableArray<ShaderSyntaxToken> modifiers = ParseModifiers();

        // 修飾子の後ろの enum (Slang の public enum Mode { … })。
        if (!modifiers.IsEmpty && AcceptsEnums && CurrentTextIs("enum"))
        {
            return ParseEnum(attributes);
        }

        // 前方宣言 (struct Light; / class ObjModelLoader;)。名前を知らせるだけで中身は無い。
        if ((CurrentTextIs("struct") || CurrentTextIs("class") || CurrentTextIs("interface"))
            && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken
            && Peek(2).Kind == ShaderSyntaxKind.SemicolonToken)
        {
            return new IncompleteDeclarationSyntax([Advance(), Advance(), Advance()]);
        }

        // class と interface は、構造体と同じ形で構文木にする。FXC でも DXC のどの版でも使える (Unity でも使える)。
        // 前の修飾子は、続けて宣言する変数に付く (GLSL の const struct S { ... } s = ...;)。
        if (CurrentTextIs("class") || CurrentTextIs("interface") || CurrentTextIs("struct"))
        {
            return ParseStruct(modifiers);
        }

        return ParseFunctionOrVariable(attributes, modifiers);
    }

    // 今の位置が _Static_assert(...) / static_assert(...) かを判定する。
    // そうなら true。
    private bool IsStaticAssert()
        => (CurrentTextIs("_Static_assert") || CurrentTextIs("static_assert"))
           && Peek(1).Kind == ShaderSyntaxKind.OpenParenToken;

    // コンパイル時の表明 (_Static_assert(式, "文")) を読み飛ばす。
    // 解析を省略した宣言。
    // DXC は C11 の _Static_assert を受け付け、HLSL 2021 では static_assert も使える。
    // Unreal Engine のシェーダーは HLSL_STATIC_ASSERT マクロを通して、DXC のときにこれを書く(Shared/HLSLStaticAssert.h)。
    // 読めずにいると、関数の外の表明が構文エラー (CF0001) になっていた。
    // 式は評価しない。何も宣言しないので、名前の引き方にも関わらない。
    private IncompleteDeclarationSyntax ParseStaticAssert()
    {
        ImmutableArray<ShaderSyntaxToken>.Builder skipped = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        skipped.Add(Advance());

        int depth = 0;

        while (!AtEnd)
        {
            ShaderSyntaxToken token = Advance();
            skipped.Add(token);

            if (token.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (token.Kind == ShaderSyntaxKind.CloseParenToken && --depth == 0)
            {
                break;
            }
        }

        skipped.Add(Expect(ShaderSyntaxKind.SemicolonToken, "';'"));
        return new IncompleteDeclarationSyntax(skipped.ToImmutable());
    }

    // 修飾子の並びを読み取る。
    // 修飾子のトークン。
    protected ImmutableArray<ShaderSyntaxToken> ParseModifiers()
    {
        ImmutableArray<ShaderSyntaxToken>.Builder modifiers = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (true)
        {
            if (Current.Kind == ShaderSyntaxKind.IdentifierToken && IsDeclarationModifier(Current.Text))
            {
                modifiers.Add(Advance());
            }
            else if (!TryParseModifierGroup(modifiers))
            {
                break;
            }
        }

        return modifiers.ToImmutable();
    }

    // この解析ツールが解釈しない宣言 (class / interface、HLSL 2018 の enum / template / operator、HLSL 2021 の template の明示的な特殊化) を読み飛ばす。
    // endsWithSemicolon は宣言がセミコロンで終わるかどうか。型宣言は class Foo { ... } bar; のように波括弧の後ろに宣言子が続きうるので真にする。
    // template が導くのは関数か変数で、関数は波括弧で終わるため偽にする。真のまま読み飛ばすと、次のセミコロンまで、つまり後ろの宣言を丸ごと捨ててしまう。
    // report はHL0003 として報告するか。どのコンパイラと HLSL のバージョンでも使えない構文なら報告する。
    // 使えるが読めない形 (型引数の並びを読めない template) なら報告せず、名前を解析していない場所の名前として残す。
    // 解析を省略したトークンを保持するノード。
    // 何も伝えずに読み飛ばしてはならない。
    // この経路が無かったとき、interface IBase { ... }; はParseFunctionOrVariable に落ちて「interface 型の変数 IBase」として解析され、波括弧の中身は ParseDeclaratorRest のsampler_state { ... } を読み飛ばす経路が捨てていた。
    // 診断は 1 件も出ず、中のメソッドもフィールドも無かったことになる。
    // 報告は HL0003 で行う。
    // これはブロックの診断として残るため、ShaderCompilation.HasCompleteDependencies が偽になり、「無いこと」を根拠とするルールはこのブロックで報告しない。
    // 読み飛ばしは宣言の終わりまで行う。中身を変数宣言として取り込むと、存在しない uniform を一覧に載せることになる。class Foo { ... } bar; の bar も取り込まない。
    // このブロックでは「宣言が見つからない」を根拠にする検査が働かないため、取りこぼしても誤検出にはならない。
    private IncompleteDeclarationSyntax ParseUnsupportedTypeDeclaration(bool endsWithSemicolon, bool report)
    {
        ShaderSyntaxToken keyword = Current;
        bool reported = report;

        if (reported)
        {
            string description = keyword.Text == "operator"
                ? "operator による演算子の多重定義"
                : $"{keyword.Text} 宣言";

            _diagnostics.Add(Diagnostic.Create(
                ShaderDescriptors.UnsupportedDeclaration, keyword.GetLocation(), description, UnavailableSubject));
        }

        ImmutableArray<ShaderSyntaxToken>.Builder skipped = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        skipped.Add(Advance());

        // 波括弧に入るまで (名前と継承指定) を読む。
        while (!AtEnd
               && Current.Kind != ShaderSyntaxKind.OpenBraceToken
               && Current.Kind != ShaderSyntaxKind.SemicolonToken)
        {
            skipped.Add(Advance());
        }

        if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
        {
            int depth = 0;

            do
            {
                if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
                {
                    depth++;
                }
                else if (Current.Kind == ShaderSyntaxKind.CloseBraceToken)
                {
                    depth--;
                }

                skipped.Add(Advance());
            }
            while (!AtEnd && depth > 0);
        }

        // 波括弧の後ろに続く宣言子と、閉じるセミコロン。
        while (endsWithSemicolon && !AtEnd && Current.Kind != ShaderSyntaxKind.SemicolonToken)
        {
            skipped.Add(Advance());
        }

        if (Current.Kind == ShaderSyntaxKind.SemicolonToken)
        {
            skipped.Add(Advance());
        }

        // 報告しない (受け付ける構文だが、まだ構文木にしない) なら、名前を解析していない場所の名前として残す。
        if (!reported)
        {
            _unanalyzedIdentifiers.AddRange(skipped.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken));
        }

        return new IncompleteDeclarationSyntax(skipped.ToImmutable());
    }

    // 関数宣言か変数宣言かを判別して解析する。
    // attributes は先に読み取った属性。
    // modifiers は先に読み取った修飾子。
    // 解析した宣言。
    // 型と名前を読んだあとの記号で判別する。開き括弧が続けば関数、それ以外なら変数である。
    private DeclarationSyntax ParseFunctionOrVariable(
        ImmutableArray<AttributeSyntax> attributes,
        ImmutableArray<ShaderSyntaxToken> modifiers)
    {
        // 大域の名前空間の :: で始まる型 (Slang の static ::Number foo) は、型として読む。
        if (Current.Kind != ShaderSyntaxKind.IdentifierToken
            && !(AcceptsDottedTypeNames && Current.Kind == ShaderSyntaxKind.ColonColonToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken))
        {
            return RecoverDeclaration(DescribeExpected("型名"));
        }

        TypeSyntax type = ParseType();

        // operator による演算子の多重定義 (S operator+(S other) { ... }) は DXC 2021 から使える。
        if (CurrentTextIs("operator"))
        {
            return AcceptsOperatorOverloading
                ? ParseOperatorFunction(attributes, modifiers, type)
                : ParseUnsupportedTypeDeclaration(endsWithSemicolon: false, report: true);
        }

        // GLSL の名前の無い宣言 (layout(binding = 0, offset = 4) uniform atomic_uint;)。型の無い宣言と同じく読む。
        if (AcceptsDeclarationWithoutName && Current.Kind == ShaderSyntaxKind.SemicolonToken && type.ArrayRanks.IsEmpty)
        {
            return new IncompleteDeclarationSyntax([.. modifiers, .. type.ModifierTokens, type.NameToken, Advance()]);
        }

        if (Current.Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return RecoverDeclaration(DescribeExpected("宣言する名前"));
        }

        ShaderSyntaxToken name = Advance();
        _ = TryParseGenericParameters();

        // 構造体の外でのメソッドの定義: uint Wave::GetIndex() { ... }
        // 修飾の後ろは関数名で、必ず関数の宣言になる。
        if (Current.Kind == ShaderSyntaxKind.ColonColonToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            ImmutableArray<ShaderSyntaxToken>.Builder qualifiers = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
            qualifiers.Add(name);

            while (Current.Kind == ShaderSyntaxKind.ColonColonToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
            {
                qualifiers.Add(Advance());
                name = Advance();

                if (Current.Kind == ShaderSyntaxKind.ColonColonToken)
                {
                    qualifiers.Add(name);
                }
            }

            if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                return ParseFunctionRest(attributes, modifiers, type, name, qualifiers.ToImmutable());
            }

            return RecoverDeclaration(DescribeExpected("'('"));
        }

        // 明示的な特殊化の関数名に付く型引数 (template<> float Twice<float>(float x))。
        if (AcceptsTemplates
            && Current.Kind == ShaderSyntaxKind.LessThanToken
            && FindTypeArgumentsEnd() is int close)
        {
            ImmutableArray<ShaderSyntaxToken>.Builder specialization = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

            for (int i = 0; i <= close; i++)
            {
                specialization.Add(Advance());
            }

            return ParseFunctionRest(attributes, modifiers, type, name, specializationTokens: specialization.ToImmutable());
        }

        return Current.Kind == ShaderSyntaxKind.OpenParenToken
            ? ParseFunctionRest(attributes, modifiers, type, name)
            : ParseVariableRest(modifiers, type, name);
    }

    // 関数宣言の残りの部分を解析する。
    // modifiers は修飾子。
    // returnType は戻り値の型。
    // name は関数名。
    // qualifiers は構造体の外でのメソッドの定義なら、関数名の前の修飾 (Wave と ::)。
    // operatorTokens は演算子の多重定義なら、operator に続く記号。
    // specializationTokens は明示的な特殊化なら、関数名に付く型引数 (山括弧を含む)。
    // 解析した宣言。
    // 文法: Function := Type (Identifier '::')* Identifier '(' ParameterList ')' Semantic* (Block | ';')
    private FunctionDeclarationSyntax ParseFunctionRest(
        ImmutableArray<AttributeSyntax> attributes,
        ImmutableArray<ShaderSyntaxToken> modifiers,
        TypeSyntax returnType,
        ShaderSyntaxToken name,
        ImmutableArray<ShaderSyntaxToken> qualifiers = default,
        ImmutableArray<ShaderSyntaxToken> operatorTokens = default,
        ImmutableArray<ShaderSyntaxToken> specializationTokens = default)
    {
        // 本体の中の宣言が上書きする前に、この関数のジェネリックの仮引数を取り出す。
        ImmutableArray<ShaderSyntaxToken> genericParameters = TakeGenericParameters();
        ShaderSyntaxToken openParen = Advance();
        ImmutableArray<ShaderNodeOrTokenEntry>.Builder parameters =
            ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.CloseParenToken)
        {
            int positionBefore = _index;
            parameters.Add(ShaderNodeOrTokenEntry.FromNode(ParseParameter()));

            if (Current.Kind == ShaderSyntaxKind.CommaToken)
            {
                parameters.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
                continue;
            }

            if (_index == positionBefore)
            {
                parameters.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
            }

            if (Current.Kind != ShaderSyntaxKind.CloseParenToken && Current.Kind != ShaderSyntaxKind.CommaToken)
            {
                break;
            }
        }

        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        ImmutableArray<SemanticSyntax> semantics = ParseSemantics();
        SkipDeclarationSuffix();

        // 仮引数の後ろの属性 (GLSL の GL_EXT_maximal_reconvergence の void main() [[maximally_reconverges]])。
        while (Current.Kind == ShaderSyntaxKind.OpenBracketToken && Peek(1).Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            SkipDoubleBracketAnnotation();
        }

        if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
        {
            BlockStatementSyntax body = IsFromOwnSource(Current) ? ParseBlock() : SkipBlock();
            return new FunctionDeclarationSyntax(
                attributes, modifiers, returnType, name, openParen,
                parameters.ToImmutable(), closeParen, semantics, body, null, qualifiers, operatorTokens, specializationTokens)
            {
                GenericParameterTokens = genericParameters,
            };
        }

        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");
        return new FunctionDeclarationSyntax(
            attributes, modifiers, returnType, name, openParen,
            parameters.ToImmutable(), closeParen, semantics, null, semicolon, qualifiers, operatorTokens, specializationTokens)
        {
            GenericParameterTokens = genericParameters,
        };
    }

    // HLSL 2021 の演算子の多重定義 (Complex operator+(Complex other) { ... }) を関数として解析する。
    // modifiers は修飾子。
    // returnType は戻り値の型。
    // 解析した宣言。
    // 記号は 1 トークンが基本で、operator[] と operator() と Slang の operator?: だけが 2 トークンになる。
    // operator() の後ろにはもう 1 組の括弧 (仮引数) が続く。
    private DeclarationSyntax ParseOperatorFunction(
        ImmutableArray<AttributeSyntax> attributes,
        ImmutableArray<ShaderSyntaxToken> modifiers,
        TypeSyntax returnType)
    {
        ShaderSyntaxToken keyword = Advance();
        ImmutableArray<ShaderSyntaxToken>.Builder symbols = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        if ((Current.Kind == ShaderSyntaxKind.OpenBracketToken && Peek(1).Kind == ShaderSyntaxKind.CloseBracketToken)
            || (Current.Kind == ShaderSyntaxKind.OpenParenToken && Peek(1).Kind == ShaderSyntaxKind.CloseParenToken
                && Peek(2).Kind == ShaderSyntaxKind.OpenParenToken)
            || (Current.Kind == ShaderSyntaxKind.QuestionToken && Peek(1).Kind == ShaderSyntaxKind.ColonToken))
        {
            symbols.Add(Advance());
            symbols.Add(Advance());
        }
        else if (!AtEnd && Current.Kind is not (ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.IdentifierToken))
        {
            symbols.Add(Advance());
        }

        _ = TryParseGenericParameters();

        if (symbols.Count == 0 || Current.Kind != ShaderSyntaxKind.OpenParenToken)
        {
            return RecoverDeclaration(DescribeExpected("演算子と '('"));
        }

        return ParseFunctionRest(attributes, modifiers, returnType, keyword, operatorTokens: symbols.ToImmutable());
    }

    // 関数の仮引数を 1 つ解析する。
    // 解析した仮引数。
    protected ParameterSyntax ParseParameter()
    {
        // 引数に付ける属性 (ワークグラフの [MaxRecords(2)] NodeOutput<T> output)。型の判定には関わらないので読み飛ばす。
        if (Current.Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            _ = ParseAttributes();
        }

        ImmutableArray<ShaderSyntaxToken> modifiers = ParseModifiers();

        // メッシュシェーダーの出力・増幅シェーダーの受け渡し (out vertices Vertex verts[64])。
        // 変数名としてもよく使う語なので、引数の中で、後ろに型と名前が続くときだけ修飾子として読む。
        if (Current.Kind == ShaderSyntaxKind.IdentifierToken
            && IsParameterModifier(Current.Text)
            && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken
            && Peek(2).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            modifiers = modifiers.Add(Advance());
        }

        // 型の前の struct (C の書き方。static bool F(struct P p))。DXC 1.8 と FXC が受け付ける (Unreal の bend_sss_gpu.ush)。
        // 型は struct の後ろの名前なので、修飾子として読み飛ばす。
        if (Current.Kind == ShaderSyntaxKind.IdentifierToken
            && Current.Text == "struct"
            && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken
            && Peek(2).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            modifiers = modifiers.Add(Advance());
        }

        TypeSyntax type = ParseType();

        ShaderSyntaxToken name = Current.Kind == ShaderSyntaxKind.IdentifierToken
            ? Advance()
            : CreateMissingToken(ShaderSyntaxKind.IdentifierToken);

        ImmutableArray<ShaderSyntaxToken> arrayRanks = ParseArrayRanks();
        ImmutableArray<SemanticSyntax> semantics = ParseSemantics();

        ShaderSyntaxToken? equals = null;
        ExpressionSyntax? defaultValue = null;

        if (Current.Kind == ShaderSyntaxKind.EqualsToken)
        {
            equals = Advance();
            defaultValue = ParseExpression();
        }

        return new ParameterSyntax(modifiers, type, name, arrayRanks, semantics, equals, defaultValue);
    }

    // 変数宣言の残りの部分を解析する。
    // modifiers は修飾子。
    // firstName は最初の変数名。
    // 解析した宣言。
    // 文法: Variable := Type Declarator (',' Declarator)* ';'
    private VariableDeclarationSyntax ParseVariableRest(
        ImmutableArray<ShaderSyntaxToken> modifiers,
        TypeSyntax type,
        ShaderSyntaxToken firstName)
    {
        _ = TakeGenericParameters();
        ImmutableArray<ShaderNodeOrTokenEntry>.Builder declarators =
            ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();

        declarators.Add(ShaderNodeOrTokenEntry.FromNode(ParseDeclaratorRest(firstName)));

        while (Current.Kind == ShaderSyntaxKind.CommaToken)
        {
            declarators.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));

            ShaderSyntaxToken name = Current.Kind == ShaderSyntaxKind.IdentifierToken
                ? Advance()
                : CreateMissingToken(ShaderSyntaxKind.IdentifierToken);

            declarators.Add(ShaderNodeOrTokenEntry.FromNode(ParseDeclaratorRest(name)));
        }

        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");
        return new VariableDeclarationSyntax(modifiers, type, declarators.ToImmutable(), semicolon);
    }

    // 変数名より後の、配列・セマンティクス・初期化子を解析する。
    // name は変数名。
    // 解析した宣言子。
    protected VariableDeclaratorSyntax ParseDeclaratorRest(ShaderSyntaxToken name)
    {
        ImmutableArray<ShaderSyntaxToken> arrayRanks = ParseArrayRanks();
        ImmutableArray<SemanticSyntax> semantics = ParseSemantics();

        ShaderSyntaxToken? equals = null;
        ExpressionSyntax? initializer = null;

        if (Current.Kind == ShaderSyntaxKind.EqualsToken)
        {
            equals = Advance();

            // sampler_state { ... } は値ではなくサンプラ状態の指定である。名前として読むと、宣言されていない名前 (CF0310) になる。
            if (Current.Text == "sampler_state" && Peek(1).Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                Advance();
            }
            else
            {
                initializer = ParseInitializer();
            }
        }

        // sampler_state { ... } のようなサンプラ状態の指定。
        // 中身は Cg 時代の記法であり構文木にする価値が無いため、括弧ごと読み飛ばす。
        if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
        {
            SkipBalancedBraces();
        }

        return new VariableDeclaratorSyntax(name, arrayRanks, semantics, equals, initializer);
    }

    // 初期化子を解析する。
    // 解析した式。
    protected ExpressionSyntax ParseInitializer()
        => Current.Kind == ShaderSyntaxKind.OpenBraceToken ? ParseInitializerList() : ParseExpression();

    // 波括弧による初期化子を解析する。
    // 解析した式。
    private InitializerListExpressionSyntax ParseInitializerList()
    {
        ShaderSyntaxToken openBrace = Advance();
        ImmutableArray<ShaderNodeOrTokenEntry>.Builder elements =
            ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.CloseBraceToken)
        {
            int positionBefore = _index;
            elements.Add(ShaderNodeOrTokenEntry.FromNode(ParseInitializer()));

            if (Current.Kind == ShaderSyntaxKind.CommaToken)
            {
                elements.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
                continue;
            }

            if (_index == positionBefore)
            {
                elements.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
            }
        }

        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");
        return new InitializerListExpressionSyntax(openBrace, elements.ToImmutable(), closeBrace);
    }

    // template の宣言を読む (HLSL 2021)。
    // 読んだ宣言。この形では読めない場合は null で、何も読み進めない。
    // 文法: template '<' TemplateParameter (',' TemplateParameter)* '>' Declaration。
    // 型引数の並びは名前だけを読み、続く関数か構造体はふつうの宣言として読む。
    // 明示的な特殊化 (template<> float Twice<float>(float x)) は読まない。関数名の後ろに型引数が付く形を関数の宣言が持たないためで、今までどおり読み飛ばす。
    private TemplateDeclarationSyntax? TryParseTemplate()
    {
        if (Peek(1).Kind != ShaderSyntaxKind.LessThanToken)
        {
            return null;
        }

        // 閉じ山括弧の位置を先に確かめる。閉じられなければ読み進めない。
        int depth = 0;
        int close = -1;

        for (int offset = 1; close < 0; offset++)
        {
            switch (Peek(offset).Kind)
            {
                case ShaderSyntaxKind.LessThanToken:
                    depth++;
                    break;

                case ShaderSyntaxKind.GreaterThanToken:
                    if (--depth == 0)
                    {
                        close = offset;
                    }

                    break;

                case ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken
                    or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.EndOfFileToken:
                    return null;

                default:
                    break;
            }
        }

        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openAngle = Advance();
        ImmutableArray<ShaderSyntaxToken>.Builder parameters = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        for (int i = 2; i < close; i++)
        {
            parameters.Add(Advance());
        }

        ShaderSyntaxToken closeAngle = Advance();
        DeclarationSyntax declaration = ParseDeclaration();

        switch (declaration)
        {
            case FunctionDeclarationSyntax function:
                _templateNames.Add(function.Name);
                break;

            case StructDeclarationSyntax structure:
                _templateNames.Add(structure.Name);
                break;
        }

        return new TemplateDeclarationSyntax(keyword, openAngle, parameters.ToImmutable(), closeAngle, declaration);
    }

    // ここまでに template として宣言した関数と構造体の名前。
    // 名前の後ろの < を型引数の始まりと読むのは、template の名前のときだけにする。a < b, c > (d) は、a が template なら呼び出し、そうでなければ比較の並びである。
    // C++ と同じく、名前の宣言を知らないと決められない。
    // Unreal Engine の VirtualShadowMapDebug.usf の or(OutputPixel < BorderWidth, OutputPixel >(…)) を呼び出しと読み、引数の個数を誤って報告していた (CF0402)。
    private readonly HashSet<string> _templateNames = new(StringComparer.Ordinal);

    // 列挙子を、enum class と書かなくても型の名前で修飾しないと書けないか (Slang は [UnscopedEnum] を付けなければそう)。
    protected virtual bool EnumMembersNeedQualificationByDefault => false;

    // enum の宣言を読む (HLSL 2021)。
    // attributes は宣言の前の属性。
    // 読んだ宣言。
    // 文法: enum [class|struct] Name [: Type] { A [= 式], ... } ;。列挙子の値の式は定数の式で、カンマで区切るので代入の式 (カンマ演算子を含まない) として読む。
    private EnumDeclarationSyntax ParseEnum(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken? scope = CurrentTextIs("class") || CurrentTextIs("struct") ? Advance() : null;
        ShaderSyntaxToken? name = Current.Kind == ShaderSyntaxKind.IdentifierToken ? Advance() : null;

        ImmutableArray<ShaderSyntaxToken>.Builder baseType = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        if (Current.Kind == ShaderSyntaxKind.ColonToken)
        {
            while (!AtEnd && Current.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))
            {
                baseType.Add(Advance());
            }
        }

        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<EnumMemberSyntax>.Builder members = ImmutableArray.CreateBuilder<EnumMemberSyntax>();

        while (!AtEnd && Current.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            ShaderSyntaxToken memberName = Advance();
            ShaderSyntaxToken? equals = null;
            ExpressionSyntax? value = null;

            if (Current.Kind == ShaderSyntaxKind.EqualsToken)
            {
                equals = Advance();
                value = ParseExpression();
            }

            ShaderSyntaxToken? comma = Current.Kind == ShaderSyntaxKind.CommaToken ? Advance() : null;
            members.Add(new EnumMemberSyntax(memberName, equals, value, comma));

            if (comma is null)
            {
                break;
            }
        }

        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");
        ShaderSyntaxToken semicolon = ExpectTypeSemicolon();

        return new EnumDeclarationSyntax(keyword, scope, name, baseType.ToImmutable(), openBrace, members.ToImmutable(), closeBrace, semicolon)
        {
            // 名前の無い enum の列挙子は、修飾する名前が無いので、そのまま書ける。
            QualifiedByDefault = EnumMembersNeedQualificationByDefault && name is not null && !attributes.Any(a => a.Name == "UnscopedEnum"),
        };
    }

    // 構造体宣言を解析する。
    // modifiers はキーワードの前の修飾子。
    // 解析した宣言。
    // 文法: Struct := 'struct' Identifier? '{' Declaration* '}' Declarator* ';'無名構造体と、宣言に続けて変数を宣言する形の両方に対応する。
    private StructDeclarationSyntax ParseStruct(ImmutableArray<ShaderSyntaxToken> modifiers)
    {
        ShaderSyntaxToken keyword = Advance();

        // 構造体に付ける属性 (struct [raypayload] RayPayload)。読み飛ばす。
        if (Current.Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            _ = ParseAttributes();
        }

        ShaderSyntaxToken? name = Current.Kind == ShaderSyntaxKind.IdentifierToken ? Advance() : null;
        bool generic = name is not null && TryParseGenericParameters();
        ImmutableArray<ShaderSyntaxToken> genericParameters = TakeGenericParameters();

        // 明示的な特殊化の構造体名に付く型引数 (template<> struct Box<float> { ... })。
        ImmutableArray<ShaderSyntaxToken>.Builder specialization = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        if (name is not null && !generic && AcceptsTemplates && Current.Kind == ShaderSyntaxKind.LessThanToken)
        {
            int depth = 0;

            do
            {
                depth += Current.Kind switch
                {
                    ShaderSyntaxKind.LessThanToken => 1,
                    ShaderSyntaxKind.GreaterThanToken => -1,
                    _ => 0,
                };
                specialization.Add(Advance());
            }
            while (!AtEnd && depth > 0 && Current.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken));
        }

        // struct の継承 (HLSL 2021 の struct D : B)。基底のメンバーも使えるので、名前を残す。
        // 基底は型引数を持ちうる (struct Derived : Box<T>)。
        ShaderSyntaxToken? colon = null;
        TypeSyntax? baseType = null;

        if (Current.Kind == ShaderSyntaxKind.ColonToken)
        {
            colon = Advance();

            if (Current.Kind == ShaderSyntaxKind.IdentifierToken)
            {
                baseType = ParseType();
            }
        }

        SkipDeclarationSuffix();

        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<DeclarationSyntax> members = ParseMemberDeclarations();
        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");

        ImmutableArray<ShaderNodeOrTokenEntry>.Builder declarators =
            ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();

        // ; を省ける言語では、閉じ波括弧の後ろの名前は、; ・ ,・ =・ [ が続くときだけ変数の宣言である (struct A { } struct B { } を読み違えない)。
        while (Current.Kind == ShaderSyntaxKind.IdentifierToken
               && (!AllowsOmittedTypeSemicolon
                   || Peek(1).Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.OpenBracketToken))
        {
            declarators.Add(ShaderNodeOrTokenEntry.FromNode(ParseDeclaratorRest(Advance())));

            if (Current.Kind != ShaderSyntaxKind.CommaToken)
            {
                break;
            }

            declarators.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
        }

        ShaderSyntaxToken semicolon = declarators.Count > 0
            ? Expect(ShaderSyntaxKind.SemicolonToken, "';'")
            : ExpectTypeSemicolon();

        return new StructDeclarationSyntax(
            keyword, name, openBrace, members, closeBrace, declarators.ToImmutable(), semicolon, colon, baseType,
            specialization.ToImmutable())
        {
            Modifiers = modifiers,
            GenericParameterTokens = genericParameters,
        };
    }

    // 波括弧の中の宣言を、閉じ波括弧 (含まない) まで読む。
    // 読んだ宣言。
    // 言語にだけある宣言 (HLSL の cbuffer / namespace) の中身を読むためにある。
    protected ImmutableArray<DeclarationSyntax> ParseMemberDeclarations()
    {
        ImmutableArray<DeclarationSyntax>.Builder members =
            ImmutableArray.CreateBuilder<DeclarationSyntax>();

        int transparent = 0;

        while (!AtEnd && (Current.Kind != ShaderSyntaxKind.CloseBraceToken || transparent > 0))
        {
            if (TryParseTransparentBrace(members, ref transparent))
            {
                continue;
            }

            int positionBefore = _index;
            members.Add(ParseDeclaration());

            if (_index == positionBefore)
            {
                members.Add(new IncompleteDeclarationSyntax([Advance()]));
            }
        }

        return members.ToImmutable();
    }

    // 今の位置が、中の宣言を外側の宣言として読むブロック (Slang の __transparent_block { … }) の始まりか。
    // 始まりなら true。そのとき、ブロックの名前と { の 2 つのトークンを読む。
    protected virtual bool OpensTransparentBlock() => false;

    // 中の宣言を外側の宣言として読むブロックの、始まり (名前と {) か終わり (}) を読む。
    // into は読んだトークンを、宣言の形にせずに入れる先。
    // open は開いているブロックの数。
    // 読んだなら true。
    private bool TryParseTransparentBrace(ImmutableArray<DeclarationSyntax>.Builder into, ref int open)
    {
        if (open > 0 && Current.Kind == ShaderSyntaxKind.CloseBraceToken)
        {
            into.Add(new IncompleteDeclarationSyntax([Advance()]));
            open--;
            return true;
        }

        if (OpensTransparentBlock())
        {
            ShaderSyntaxToken keyword = Advance();
            into.Add(new IncompleteDeclarationSyntax([keyword, Advance()]));
            open++;
            return true;
        }

        return false;
    }

    // typedef に別名の名前が要るか (名前の無い typedef int; を構文の誤りにするか)。既定は false (C と同じく読み流す)。
    protected virtual bool RequiresTypedefName => false;

    // typedef を解析する。
    // 解析した宣言。
    // 別名を覚え、以降の型の記述では元の型の名前として扱う。typedef float3 V3; の後の V3 v; は float3 v; と同じ型であり、型の分類も成分の数も float3 として判定できる。
    // 覚えるのは typedef 型 別名; の形だけにする。配列 (typedef float A[4];) などは、別名を型として扱わないだけで、今までどおり分からない型になる。
    protected TypedefDeclarationSyntax ParseTypedef()
    {
        ShaderSyntaxToken keyword = Advance();
        int start = _index;
        ImmutableArray<ShaderSyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        TypeSyntax? target = Current.Kind == ShaderSyntaxKind.IdentifierToken ? ParseType() : null;

        // 別名の名前の無い typedef (typedef int;)。
        if (RequiresTypedefName && target is not null && Current.Kind == ShaderSyntaxKind.SemicolonToken)
        {
            ReportError("typedef には、型の後ろに別名の名前が必要です。");
        }

        if (target is not null
            && Current.Kind == ShaderSyntaxKind.IdentifierToken
            && Peek(1).Kind == ShaderSyntaxKind.SemicolonToken
            && !target.NameToken.IsMissing)
        {
            _typeAliases[Current.Text] = target.Name;
        }

        for (int i = start; i < _index; i++)
        {
            tokens.Add(_tokens[i]);
        }

        // ; を省ける言語 (Slang の typedef uint Type の後ろに改行だけ) では、型と名前の後ろに ; が無ければ、そこで終わる。
        if (AllowsOmittedTypeSemicolon
            && target is not null
            && Current.Kind == ShaderSyntaxKind.IdentifierToken
            && Peek(1).Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.CommaToken))
        {
            _typeAliases[Current.Text] = target.Name;
            tokens.Add(Advance());
            return new TypedefDeclarationSyntax(keyword, tokens.ToImmutable(), CreateMissingToken(ShaderSyntaxKind.SemicolonToken));
        }

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.SemicolonToken)
        {
            tokens.Add(Advance());
        }

        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");
        return new TypedefDeclarationSyntax(keyword, tokens.ToImmutable(), semicolon);
    }

    // 組み込み型か、組み込み型への typedef の別名かを判定する。
    // 確実に型なら true。
    private bool IsKnownTypeName(string name)
        => IsBuiltInTypeName(name)
           || (_typeAliases.TryGetValue(name, out string? target) && IsBuiltInTypeName(target));

    // --------------------------------------------------------------------
    // 型・セマンティクス・属性
    // --------------------------------------------------------------------

    // 型を解析する。
    // 解析した型。
    // 文法: Type := (Identifier '::')* Identifier ('<' Token* '>')?名前空間の修飾に対応するのは、Unity のレイトレーシング関連のコードがUnifiedRT::InstanceData のような修飾名を使うためである。
    protected TypeSyntax ParseType()
    {
        // 型名の前に置かれた修飾子を先に取る。
        // (const int) や (unsigned int) の形で型変換の中にも現れる。
        // 次も識別子であることを条件にするのは、
        // 修飾子と同じ綴りの型名だけが書かれている場合に食べ過ぎないためである。
        ImmutableArray<ShaderSyntaxToken>.Builder modifiers = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (Current.Kind == ShaderSyntaxKind.IdentifierToken
               && IsTypePrefixModifier(Current.Text)
               && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            modifiers.Add(Advance());
        }

        // 大域の名前空間を指す :: (Slang の static ::Number foo)。
        if (AcceptsDottedTypeNames && Current.Kind == ShaderSyntaxKind.ColonColonToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            modifiers.Add(Advance());
        }

        ShaderSyntaxToken name = Current.Kind == ShaderSyntaxKind.IdentifierToken
            ? Advance()
            : CreateMissingToken(ShaderSyntaxKind.IdentifierToken);

        ImmutableArray<ShaderSyntaxToken>.Builder qualifiers = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (Current.Kind == ShaderSyntaxKind.ColonColonToken
               || (AcceptsDottedTypeNames && Current.Kind == ShaderSyntaxKind.DotToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken))
        {
            qualifiers.Add(name);
            qualifiers.Add(Advance());

            name = Current.Kind == ShaderSyntaxKind.IdentifierToken
                ? Advance()
                : CreateMissingToken(ShaderSyntaxKind.IdentifierToken);
        }

        ShaderSyntaxToken? openAngle = null;
        ShaderSyntaxToken? closeAngle = null;
        ImmutableArray<ShaderSyntaxToken>.Builder templateArguments =
            ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        // 括弧で引数を取る型 (spirv_type(id = 30))。引数は型の引数として持つ (型の名前としては読まない)。
        if (Current.Kind == ShaderSyntaxKind.OpenParenToken && TakesParenthesizedTypeArguments(name.Text))
        {
            openAngle = Advance();
            int depth = 1;

            while (!AtEnd)
            {
                if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    depth++;
                }
                else if (Current.Kind == ShaderSyntaxKind.CloseParenToken && --depth == 0)
                {
                    break;
                }

                templateArguments.Add(Advance());
            }

            closeAngle = Expect(ShaderSyntaxKind.CloseParenToken, "')'");

            // 関数の型の戻り値 (Slang の functype(int) -> int)。型引数の続きとして読む。
            if (TypeArgumentsTakeReturnType(name.Text)
                && Current.Kind == ShaderSyntaxKind.MinusToken
                && Peek(1).Kind == ShaderSyntaxKind.GreaterThanToken)
            {
                templateArguments.Add(Advance());
                templateArguments.Add(Advance());
                TypeSyntax returned = ParseType();
                templateArguments.AddRange(returned.DescendantTokens());
            }
        }
        else if (Current.Kind == ShaderSyntaxKind.LessThanToken)
        {
            openAngle = Advance();
            int depth = 0;

            // 括弧の中の > は比較である (GLSL の coopmat<float, gl_ScopeSubgroup, 16, (2>1?8:4)>)。
            int parenthesisDepth = 0;

            while (!AtEnd)
            {
                if (Current.Kind == ShaderSyntaxKind.GreaterThanToken && depth == 0 && parenthesisDepth == 0)
                {
                    break;
                }

                // 入れ子の型引数を閉じる >> (Box<Pair<T>>)。内側と外側を一度に閉じる。
                if (Current.Kind == ShaderSyntaxKind.GreaterThanGreaterThanToken && depth == 1 && parenthesisDepth == 0)
                {
                    break;
                }

                // さらに深い入れ子の >> (A<B<C<T>>>) は、内側の 2 つを閉じる。
                if (Current.Kind == ShaderSyntaxKind.GreaterThanGreaterThanToken && depth >= 2 && parenthesisDepth == 0)
                {
                    depth -= 2;
                    templateArguments.Add(Advance());
                    continue;
                }

                if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    parenthesisDepth++;
                }
                else if (Current.Kind == ShaderSyntaxKind.CloseParenToken)
                {
                    parenthesisDepth--;
                }
                else if (parenthesisDepth > 0)
                {
                }
                else if (Current.Kind == ShaderSyntaxKind.LessThanToken)
                {
                    depth++;
                }
                else if (Current.Kind == ShaderSyntaxKind.GreaterThanToken)
                {
                    depth--;
                }

                // セミコロンや波括弧に達したら、山括弧ではなく比較演算子だったとみなす。
                // ここで止めないと、閉じられない山括弧がファイル全体を飲み込む。
                if (Current.Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken)
                {
                    break;
                }

                templateArguments.Add(Advance());
            }

            closeAngle = Current.Kind is ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken
                ? Advance()
                : CreateMissingToken(ShaderSyntaxKind.GreaterThanToken);
        }

        // typedef の別名は、元の型の名前として扱う。
        string? aliasOf = openAngle is null && qualifiers.Count == 0 && _typeAliases.TryGetValue(name.Text, out string? target)
            ? target
            : null;

        ImmutableArray<ShaderSyntaxToken> arguments = templateArguments.ToImmutable();

        // 型引数を書いた型の中の型 (Slang の RWStructuredBuffer<float>.Handle)。
        ImmutableArray<ShaderSyntaxToken>.Builder nested = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (AcceptsDottedTypeNames && openAngle is not null && Current.Kind == ShaderSyntaxKind.DotToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            nested.Add(Advance());
            nested.Add(Advance());
        }

        // ポインターの型 (Slang の float4* p)。
        ImmutableArray<ShaderSyntaxToken>.Builder pointers = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (AcceptsPointerTypes && Current.Kind == ShaderSyntaxKind.AsteriskToken)
        {
            pointers.Add(Advance());
        }

        // 型の側の配列 (GLSL の vec4[3] positions)。
        ImmutableArray<ShaderSyntaxToken> arrayRanks = AcceptsArrayTypes && Current.Kind == ShaderSyntaxKind.OpenBracketToken
            ? ParseArrayRanks()
            : [];

        return new TypeSyntax(
            modifiers.ToImmutable(),
            name,
            qualifiers.ToImmutable(),
            openAngle,
            arguments,
            closeAngle,
            aliasOf,
            GetCanonicalTypeName(name, openAngle, arguments))
        {
            ArrayRanks = arrayRanks,
            PointerTokens = pointers.ToImmutable(),
            NestedTypeTokens = nested.ToImmutable(),
        };
    }

    // 配列の次元指定を読み取る。
    // 角括弧と大きさの式を含むトークン列。
    protected ImmutableArray<ShaderSyntaxToken> ParseArrayRanks()
    {
        ImmutableArray<ShaderSyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (Current.Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            int depth = 0;

            do
            {
                if (Current.Kind == ShaderSyntaxKind.OpenBracketToken)
                {
                    depth++;
                }
                else if (Current.Kind == ShaderSyntaxKind.CloseBracketToken)
                {
                    depth--;
                }

                tokens.Add(Advance());
            }
            while (!AtEnd && depth > 0);
        }

        return tokens.ToImmutable();
    }

    // セマンティクスやレジスタ指定の並びを解析する。
    // 解析したセマンティクス。
    // コロンの後ろが数値なら、C のビットフィールド (uint a : 8;) を書いたものとしてその数値の位置で報告する。HLSL にビットフィールドは無い。
    // コロンをそのまま残すと、コロンを「余計なもの」として 1 行に 2 件報告することになり、しかも本当におかしい数値ではなく、正しい記法であるコロンを指してしまう。
    protected ImmutableArray<SemanticSyntax> ParseSemantics()
    {
        ImmutableArray<SemanticSyntax>.Builder semantics = ImmutableArray.CreateBuilder<SemanticSyntax>();

        // 構造体のビットフィールド (uint a : 4;) は Unity では使えない。
        if (Current.Kind == ShaderSyntaxKind.ColonToken
            && Peek(1).Kind == ShaderSyntaxKind.NumericLiteralToken)
        {
            // Unity も数値を指して拒む ("unexpected integer constant")。コロン自体はセマンティクスの記法として正しい。
            Advance();
            ShaderSyntaxToken width = Advance();

            // DXC 2021 では正しい書き方である。幅は型の判定に関わらないので、読み飛ばすだけでよい。
            if (!AcceptsBitfields)
            {
                _diagnostics.Add(Diagnostic.Create(
                    ShaderDescriptors.UnsupportedDeclaration, width.GetLocation(), "ビットフィールド", UnavailableSubject));
            }
        }

        while ((Current.Kind == ShaderSyntaxKind.ColonToken
                || (Current.Kind == ShaderSyntaxKind.CommaToken && semantics.Count > 0 && ContinuesSemanticList(Peek(1).Text)))
            && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            // Godot のヒントの並びでは、2 つ目からはカンマで区切る。区切りの記号をコロンの位置に置く。
            ShaderSyntaxToken colon = Advance();
            ShaderSyntaxToken name = Advance();

            ShaderSyntaxToken? openParen = null;
            ShaderSyntaxToken? closeParen = null;
            ImmutableArray<ShaderSyntaxToken>.Builder arguments = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

            if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                openParen = Advance();

                // 引数の中にも括弧が来る。
                // [numthreads(GROUP_SIZE, GROUP_SIZE, 1)] の GROUP_SIZE が
                // (TILE_SIZE / 2) のようなマクロだと、展開後は括弧を含む式になる。
                // 深さを数えないと、内側の閉じ括弧で属性が終わったと読んでしまう。
                int depth = 0;

                while (!AtEnd && (depth > 0 || Current.Kind != ShaderSyntaxKind.CloseParenToken))
                {
                    if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
                    {
                        depth++;
                    }
                    else if (Current.Kind == ShaderSyntaxKind.CloseParenToken)
                    {
                        depth--;
                    }

                    arguments.Add(Advance());
                }

                closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
            }

            semantics.Add(new SemanticSyntax(colon, name, openParen, arguments.ToImmutable(), closeParen));
        }

        return semantics.ToImmutable();
    }

    // 属性の並びを解析する。
    // 解析した属性。
    protected ImmutableArray<AttributeSyntax> ParseAttributes()
    {
        ImmutableArray<AttributeSyntax>.Builder attributes =
            ImmutableArray.CreateBuilder<AttributeSyntax>();

        // 1 つの角括弧に , で並べた属性の 2 つ目から (Slang の [shader("compute"), numthreads(1, 1, 1)])。
        bool continued = false;

        while (continued || Current.Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            // [[vk::binding(0, 0)]] のような二重角括弧の注釈は読み飛ばす。
            // SPIR-V 向けの割り当てを指示するもので、この解析ツールが見る意味を持たない。
            if (!continued && Peek(1).Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                if (KeepsDoubleBracketAttributes && Peek(2).Kind == ShaderSyntaxKind.IdentifierToken && Peek(3).Kind != ShaderSyntaxKind.ColonColonToken)
                {
                    attributes.Add(ParseDoubleBracketAttribute());
                    continue;
                }

                SkipDoubleBracketAnnotation();
                continue;
            }

            ShaderSyntaxToken openBracket = continued ? CreateMissingToken(ShaderSyntaxKind.OpenBracketToken) : Advance();

            if (!continued && Current.Kind != ShaderSyntaxKind.IdentifierToken)
            {
                // 属性ではなかった。読み過ぎた開き角括弧を戻す。
                _index--;
                break;
            }

            continued = false;
            ShaderSyntaxToken name = Advance();

            // 名前空間の付いた属性 (Slang の [vk::binding(0)])。名前は最後の部分にする。
            while (AcceptsDottedTypeNames && Current.Kind == ShaderSyntaxKind.ColonColonToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
            {
                Advance();
                name = Advance();
            }

            ShaderSyntaxToken? openParen = null;
            ShaderSyntaxToken? closeParen = null;
            ImmutableArray<ShaderSyntaxToken>.Builder arguments = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

            if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                openParen = Advance();

                // 引数の中にも括弧が来る。
                // [numthreads(GROUP_SIZE, GROUP_SIZE, 1)] の GROUP_SIZE が
                // (TILE_SIZE / 2) のようなマクロだと、展開後は括弧を含む式になる。
                // 深さを数えないと、内側の閉じ括弧で属性が終わったと読んでしまう。
                int depth = 0;

                while (!AtEnd && (depth > 0 || Current.Kind != ShaderSyntaxKind.CloseParenToken))
                {
                    if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
                    {
                        depth++;
                    }
                    else if (Current.Kind == ShaderSyntaxKind.CloseParenToken)
                    {
                        depth--;
                    }

                    arguments.Add(Advance());
                }

                closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
            }

            if (AcceptsDottedTypeNames && Current.Kind == ShaderSyntaxKind.CommaToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
            {
                Advance();
                attributes.Add(new AttributeSyntax(
                    openBracket, name, openParen, arguments.ToImmutable(), closeParen, CreateMissingToken(ShaderSyntaxKind.CloseBracketToken)));
                continued = true;
                continue;
            }

            ShaderSyntaxToken closeBracket = Expect(ShaderSyntaxKind.CloseBracketToken, "']'");
            attributes.Add(new AttributeSyntax(
                openBracket, name, openParen, arguments.ToImmutable(), closeParen, closeBracket));
        }

        return attributes.ToImmutable();
    }

    // 二重角括弧の属性 (GLSL の [[unroll]]、[[dependency_length(4)]]) を読む。
    // 最初の属性。開き角括弧は外側の [、閉じ角括弧は外側の ] にする。
    // [[unroll, dependency_infinite]] のように並べた 2 つ目からと、内側の角括弧は構文木に残さない (今までどおり読み飛ばす)。
    // 残すのは、属性があること (要る拡張の検査) と最初の属性の値を見るためである。
    private AttributeSyntax ParseDoubleBracketAttribute()
    {
        ShaderSyntaxToken openBracket = Advance();
        Advance();
        ShaderSyntaxToken name = Advance();
        ShaderSyntaxToken? openParen = null;
        ShaderSyntaxToken? closeParen = null;
        ImmutableArray<ShaderSyntaxToken>.Builder arguments = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
        {
            openParen = Advance();
            int depth = 0;

            while (!AtEnd && (depth > 0 || Current.Kind != ShaderSyntaxKind.CloseParenToken))
            {
                depth += Current.Kind switch
                {
                    ShaderSyntaxKind.OpenParenToken => 1,
                    ShaderSyntaxKind.CloseParenToken => -1,
                    _ => 0,
                };

                arguments.Add(Advance());
            }

            closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        }

        // 並べた残りの属性と、閉じる 2 つの角括弧まで読む。最後の ] を閉じ角括弧にする。
        ShaderSyntaxToken closeBracket = Current;
        int brackets = 2;

        while (!AtEnd && brackets > 0)
        {
            if (Current.Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                brackets++;
            }
            else if (Current.Kind == ShaderSyntaxKind.CloseBracketToken)
            {
                brackets--;
            }

            closeBracket = Advance();
        }

        return new AttributeSyntax(openBracket, name, openParen, arguments.ToImmutable(), closeParen, closeBracket);
    }

    // [[vk::binding(0, 0)]] のような二重角括弧の注釈を読み飛ばす。
    // 報告しない。 この注釈が指示するのはレジスタやディスクリプタの割り当てで、この解析ツールはそれを検査しない(docs/rules/README.md の「報告しないもの」)。読み飛ばしても、見送る検査は 1 つも無い。
    // 読み飛ばさないと、後ろの宣言が丸ごと CF0001 になる。
    // [[vk::binding(0, 0)]] Texture2D _Tex; の _Tex が宣言として拾われず、使っている場所が「宣言されていない」ことになっていた。
    private void SkipDoubleBracketAnnotation()
    {
        int depth = 0;

        do
        {
            if (Current.Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                depth++;
            }
            else if (Current.Kind == ShaderSyntaxKind.CloseBracketToken)
            {
                depth--;
            }

            Advance();
        }
        while (!AtEnd && depth > 0);
    }

    // --------------------------------------------------------------------
    // 文
    // --------------------------------------------------------------------

    // 波括弧で囲まれた文の並びを解析する。
    // 解析したブロック。
    protected BlockStatementSyntax ParseBlock()
    {
        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<StatementSyntax>.Builder statements =
            ImmutableArray.CreateBuilder<StatementSyntax>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.CloseBraceToken)
        {
            int positionBefore = _index;
            statements.Add(ParseStatement());

            if (_index == positionBefore)
            {
                statements.Add(new IncompleteStatementSyntax([Advance()]));
            }
        }

        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");
        return new BlockStatementSyntax(openBrace, statements.ToImmutable(), closeBrace);
    }

    // そのトークンが、利用者のファイル (解析しているファイルと利用者のヘッダ) のものかを判定する。
    // 利用者のものであれば true。
    // 自身のテキストを渡されていない場合 (ヘッダ単体の解析など) は、すべてを自身のものとして扱う。読み飛ばさない側へ倒す。
    protected bool IsFromOwnSource(ShaderSyntaxToken token)
    {
        // 同じファイルを別にマスクしたテキスト (Unity の HLSLINCLUDE を先に読むもの) も、このファイルのものである。
        if (_ownSource is null
            || ReferenceEquals(token.Source, _ownSource)
            || string.Equals(token.Source.FilePath, _ownSource.FilePath, StringComparison.Ordinal))
        {
            return true;
        }

        if (_isUserInclude is null)
        {
            return false;
        }

        if (!_ownSources.TryGetValue(token.Source, out bool own))
        {
            own = _isUserInclude(token.Source.FilePath);
            _ownSources[token.Source] = own;
        }

        return own;
    }

    // 波括弧の対応だけを取って、中の文を作らずに読み飛ばす。
    // 中身が空のブロック。波括弧は本物である。
    // ノードを作らないことが目的である。取り込んだヘッダの関数の中身は、どのルールも見ていない。作れば構文解析でも親の設定でも走査でも費用がかかる。
    protected BlockStatementSyntax SkipBlock()
    {
        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        int depth = 1;

        while (!AtEnd && depth > 0)
        {
            if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                depth++;
            }
            else if (Current.Kind == ShaderSyntaxKind.CloseBraceToken)
            {
                depth--;

                if (depth == 0)
                {
                    break;
                }
            }

            Advance();
        }

        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");
        return new BlockStatementSyntax(openBrace, [], closeBrace);
    }

    // 文を 1 つ解析する。
    // 解析した文。
    protected StatementSyntax ParseStatement()
    {
        ImmutableArray<AttributeSyntax> attributes = ParseAttributes();

        if (TryParseLanguageStatement() is { } languageStatement)
        {
            return languageStatement;
        }

        switch (Current.Kind)
        {
            case ShaderSyntaxKind.OpenBraceToken:
                return ParseBlock();

            case ShaderSyntaxKind.SemicolonToken:
                return new EmptyStatementSyntax(Advance());
        }

        if (Current.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            switch (Current.Text)
            {
                case "if": return ParseIf(attributes);
                case "for": return ParseFor(attributes);
                case "while": return ParseWhile(attributes);
                case "do": return ParseDoWhile(attributes);
                case "switch": return ParseSwitch(attributes);
                case "return": return ParseReturn();
                case "break":
                case "continue":
                case "discard":
                    return new JumpStatementSyntax(Advance(), Expect(ShaderSyntaxKind.SemicolonToken, "';'"));

                case { } keyword when IsLanguageJumpKeyword(keyword) && Peek(1).Kind == ShaderSyntaxKind.SemicolonToken:
                    return new JumpStatementSyntax(Advance(), Expect(ShaderSyntaxKind.SemicolonToken, "';'"));
                case "case":
                case "default":
                    return ParseSwitchLabel();
            }
        }

        if (LooksLikeDeclaration() || IsStaticAssert())
        {
            return new LocalDeclarationStatementSyntax(ParseDeclaration());
        }

        ExpressionSyntax expression = ParseCommaExpression();
        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");
        return new ExpressionStatementSyntax(expression, semicolon);
    }

    // 現在位置が宣言の始まりに見えるかを判定する。
    // 宣言に見える場合は true。
    // float4 x; と foo(x); はどちらも識別子で始まるため、先読みで区別する必要がある。判定の根拠は次のとおり。
    // 修飾子・struct で始まる → 宣言
    // 組み込み型名で始まる → 宣言
    // 識別子 識別子 の並び → 宣言 (利用者定義の型)
    // 識別子 < ... > 識別子 の並び → 宣言 (テンプレート型)
    // いずれにも当てはまらなければ式として扱う。利用者定義型を使った宣言のうち MyType x; の形はここで拾えるが、より複雑な形は式と誤判定しうる。その場合も構文エラーとして報告されるだけで、解析全体は継続する。
    private bool LooksLikeDeclaration()
    {
        if (Current.Kind != ShaderSyntaxKind.IdentifierToken || LooksLikeLanguageExpression())
        {
            return false;
        }

        if ((IsDeclarationModifier(Current.Text) && !(ModifierWordsCanBeNames && Peek(1).Kind != ShaderSyntaxKind.IdentifierToken))
            || Current.Text == "struct"
            || LooksLikeLanguageDeclaration())
        {
            return true;
        }

        if (TakesParenthesizedTypeArguments(Current.Text) && Peek(1).Kind == ShaderSyntaxKind.OpenParenToken)
        {
            return true;
        }

        // 型と同じ綴りの変数 (Slang の sampler.GetDimensions(…))。
        if (ModifierWordsCanBeNames && IsKnownTypeName(Current.Text) && Peek(1).Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.EqualsToken)
        {
            return false;
        }

        if (IsKnownTypeName(Current.Text))
        {
            return !(ReadsTypeNameCallAsExpression && IsTypeNameFollowedByCall());
        }

        if (Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            return true;
        }

        // 型の側の配列 (GLSL の S[10] values;)。式なら、閉じ角括弧の後ろに名前は来ない。
        if (AcceptsArrayTypes && Peek(1).Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            int depth = 0;

            for (int offset = 1; offset < 64; offset++)
            {
                ShaderSyntaxKind kind = Peek(offset).Kind;

                if (kind == ShaderSyntaxKind.OpenBracketToken)
                {
                    depth++;
                }
                else if (kind == ShaderSyntaxKind.CloseBracketToken && --depth == 0
                         && Peek(offset + 1).Kind != ShaderSyntaxKind.OpenBracketToken)
                {
                    return Peek(offset + 1).Kind == ShaderSyntaxKind.IdentifierToken;
                }
                else if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.EndOfFileToken)
                {
                    return false;
                }
            }

            return false;
        }

        // 名前空間で修飾された型 (UnifiedRT::InstanceData x) を探す。
        if (Peek(1).Kind == ShaderSyntaxKind.ColonColonToken)
        {
            int offset = 1;

            while (Peek(offset).Kind == ShaderSyntaxKind.ColonColonToken
                && Peek(offset + 1).Kind == ShaderSyntaxKind.IdentifierToken)
            {
                offset += 2;
            }

            return Peek(offset).Kind == ShaderSyntaxKind.IdentifierToken;
        }

        // 識別子 < ... > 識別子 の形 (テンプレート型の宣言) を探す。
        if (Peek(1).Kind == ShaderSyntaxKind.LessThanToken)
        {
            int depth = 0;

            for (int offset = 1; offset < 32; offset++)
            {
                ShaderSyntaxKind kind = Peek(offset).Kind;

                if (kind == ShaderSyntaxKind.LessThanToken)
                {
                    depth++;
                }
                else if (kind == ShaderSyntaxKind.GreaterThanToken)
                {
                    depth--;

                    if (depth == 0)
                    {
                        return Peek(offset + 1).Kind == ShaderSyntaxKind.IdentifierToken;
                    }
                }
                else if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken
                    or ShaderSyntaxKind.EndOfFileToken)
                {
                    return false;
                }
            }
        }

        return false;
    }

    // 今の位置の型の名前の後ろに、型の引数 (<…>) と配列 ([…]) を挟んで、開き括弧が続くかを判定する。
    // 続けば true (vec4(x)、coopmat<…>(x)、ivec2[2](a, b) の値の作成)。
    private bool IsTypeNameFollowedByCall()
    {
        int offset = 1;

        if (Peek(offset).Kind == ShaderSyntaxKind.LessThanToken && IsBuiltInTemplateTypeName(Current.Text))
        {
            int depth = 0;
            int parenthesisDepth = 0;

            for (; offset < 64; offset++)
            {
                ShaderSyntaxKind kind = Peek(offset).Kind;

                if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.EndOfFileToken)
                {
                    return false;
                }

                if (kind == ShaderSyntaxKind.OpenParenToken)
                {
                    parenthesisDepth++;
                }
                else if (kind == ShaderSyntaxKind.CloseParenToken)
                {
                    parenthesisDepth--;
                }
                else if (parenthesisDepth == 0 && kind == ShaderSyntaxKind.LessThanToken)
                {
                    depth++;
                }
                else if (parenthesisDepth == 0 && kind == ShaderSyntaxKind.GreaterThanToken && --depth == 0)
                {
                    offset++;
                    break;
                }
            }
        }

        while (Peek(offset).Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            int depth = 0;

            do
            {
                ShaderSyntaxKind kind = Peek(offset).Kind;

                if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EndOfFileToken)
                {
                    return false;
                }

                if (kind == ShaderSyntaxKind.OpenBracketToken)
                {
                    depth++;
                }
                else if (kind == ShaderSyntaxKind.CloseBracketToken)
                {
                    depth--;
                }

                offset++;
            }
            while (depth > 0);
        }

        return Peek(offset).Kind == ShaderSyntaxKind.OpenParenToken;
    }

    // if 文を解析する。
    // 解析した文。
    private IfStatementSyntax ParseIf(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");
        ExpressionSyntax condition = TryParseLanguageCondition() ?? ParseCommaExpression();
        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        StatementSyntax thenStatement = ParseStatement();

        ShaderSyntaxToken? elseKeyword = null;
        StatementSyntax? elseStatement = null;

        if (CurrentTextIs("else"))
        {
            elseKeyword = Advance();
            elseStatement = ParseStatement();
        }

        return new IfStatementSyntax(
            attributes, keyword, openParen, condition, closeParen, thenStatement, elseKeyword, elseStatement);
    }

    // for 文を解析する。
    // 解析した文。
    private ForStatementSyntax ParseFor(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");

        ShaderSyntaxNode? initializer = null;
        ShaderSyntaxToken? firstSemicolon = null;

        if (Current.Kind == ShaderSyntaxKind.SemicolonToken)
        {
            firstSemicolon = Advance();
        }
        else if (LooksLikeDeclaration())
        {
            // 宣言はセミコロンまでを含んで解析される。
            initializer = ParseDeclaration();
        }
        else
        {
            initializer = ParseCommaExpression();
            firstSemicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");
        }

        ExpressionSyntax? condition = Current.Kind == ShaderSyntaxKind.SemicolonToken
            ? null
            : ParseCondition();

        ShaderSyntaxToken secondSemicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");

        ImmutableArray<ShaderNodeOrTokenEntry>.Builder incrementors =
            ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.CloseParenToken)
        {
            int positionBefore = _index;
            incrementors.Add(ShaderNodeOrTokenEntry.FromNode(ParseExpression()));

            if (Current.Kind == ShaderSyntaxKind.CommaToken)
            {
                incrementors.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
                continue;
            }

            if (_index == positionBefore)
            {
                incrementors.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
            }
            else
            {
                break;
            }
        }

        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        StatementSyntax body = ParseStatement();

        return new ForStatementSyntax(
            attributes, keyword, openParen, initializer, firstSemicolon,
            condition, secondSemicolon, incrementors.ToImmutable(), closeParen, body);
    }

    // while 文を解析する。
    // 解析した文。
    private WhileStatementSyntax ParseWhile(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");
        ExpressionSyntax condition = ParseCondition();
        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        StatementSyntax body = ParseStatement();

        return new WhileStatementSyntax(attributes, keyword, openParen, condition, closeParen, body);
    }

    // do while 文を解析する。
    // 解析した文。
    private DoWhileStatementSyntax ParseDoWhile(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken doKeyword = Advance();
        StatementSyntax body = ParseStatement();
        ShaderSyntaxToken whileKeyword = CurrentTextIs("while")
            ? Advance()
            : CreateMissingToken(ShaderSyntaxKind.IdentifierToken);
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");
        ExpressionSyntax condition = ParseCommaExpression();
        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");

        return new DoWhileStatementSyntax(
            attributes, doKeyword, body, whileKeyword, openParen, condition, closeParen, semicolon);
    }

    // switch 文を解析する。
    // 解析した文。
    private SwitchStatementSyntax ParseSwitch(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");
        ExpressionSyntax expression = ParseCommaExpression();
        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");

        ImmutableArray<StatementSyntax>.Builder statements =
            ImmutableArray.CreateBuilder<StatementSyntax>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.CloseBraceToken)
        {
            int positionBefore = _index;
            statements.Add(ParseStatement());

            if (_index == positionBefore)
            {
                statements.Add(new IncompleteStatementSyntax([Advance()]));
            }
        }

        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");

        return new SwitchStatementSyntax(
            attributes, keyword, openParen, expression, closeParen, openBrace, statements.ToImmutable(), closeBrace);
    }

    // case / default ラベルを解析する。
    // 解析した文。
    private SwitchLabelStatementSyntax ParseSwitchLabel()
    {
        ShaderSyntaxToken keyword = Advance();
        ExpressionSyntax? value = keyword.TextIs("case") ? ParseExpression() : null;
        ShaderSyntaxToken colon = Expect(ShaderSyntaxKind.ColonToken, "':'");
        return new SwitchLabelStatementSyntax(keyword, value, colon);
    }

    // return 文を解析する。
    // 解析した文。
    private ReturnStatementSyntax ParseReturn()
    {
        ShaderSyntaxToken keyword = Advance();
        ExpressionSyntax? expression = Current.Kind == ShaderSyntaxKind.SemicolonToken
            ? null
            : ParseCommaExpression();
        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");
        return new ReturnStatementSyntax(keyword, expression, semicolon);
    }

    // --------------------------------------------------------------------
    // 式
    // --------------------------------------------------------------------

    // 式を解析する。
    // 解析した式。
    protected ExpressionSyntax ParseExpression() => ParseAssignment();

    // while と for の条件を解析する。GLSL では変数の宣言も書ける (while (bool b = x < 45))。
    // 解析した式。宣言なら ConditionDeclarationExpressionSyntax。
    private ExpressionSyntax ParseCondition()
    {
        if (TryParseLanguageCondition() is { } language)
        {
            return language;
        }

        if (!ReadsTypeNameCallAsExpression || !LooksLikeDeclaration())
        {
            return ParseCommaExpression();
        }

        ImmutableArray<ShaderSyntaxToken> modifiers = ParseModifiers();
        TypeSyntax type = ParseType();
        ShaderSyntaxToken name = Current.Kind == ShaderSyntaxKind.IdentifierToken
            ? Advance()
            : CreateMissingToken(ShaderSyntaxKind.IdentifierToken);

        if (name.IsMissing)
        {
            ReportError(DescribeExpected("宣言する名前"));
        }

        VariableDeclaratorSyntax declarator = ParseDeclaratorRest(name);
        return new ConditionDeclarationExpressionSyntax(new VariableDeclarationSyntax(
            modifiers, type, [ShaderNodeOrTokenEntry.FromNode(declarator)], CreateMissingToken(ShaderSyntaxKind.SemicolonToken)));
    }

    // カンマ演算子でつないだ式 (a = 1, b = 2) を解析する。文の式と、条件の式に使う。
    // 解析した式。カンマがあれば、カンマを演算子とする二項演算の式。
    // 宣言の初期値・関数の実引数・仮引数の既定値では、カンマは区切りなので使わない。
    private ExpressionSyntax ParseCommaExpression()
    {
        ExpressionSyntax expression = ParseExpression();

        while (Current.Kind == ShaderSyntaxKind.CommaToken)
        {
            ShaderSyntaxToken comma = Advance();
            expression = new BinaryExpressionSyntax(expression, comma, ParseExpression());
        }

        return expression;
    }

    // 代入式を解析する。
    // 解析した式。
    // 代入は右結合であるため、右辺を再帰的に解析する。
    private ExpressionSyntax ParseAssignment()
    {
        ExpressionSyntax left = ParseConditional();

        if (!IsAssignmentOperator(Current.Kind))
        {
            return left;
        }

        ShaderSyntaxToken operatorToken = Advance();
        ExpressionSyntax right = ParseAssignment();
        return new AssignmentExpressionSyntax(left, operatorToken, right);
    }

    // 三項条件式を解析する。
    // 解析した式。
    private ExpressionSyntax ParseConditional()
    {
        ExpressionSyntax condition = ParseBinary(0);

        if (Current.Kind != ShaderSyntaxKind.QuestionToken)
        {
            return condition;
        }

        ShaderSyntaxToken question = Advance();
        ExpressionSyntax whenTrue = ParseAssignment();
        ShaderSyntaxToken colon = Expect(ShaderSyntaxKind.ColonToken, "':'");
        ExpressionSyntax whenFalse = ParseAssignment();

        return new ConditionalExpressionSyntax(condition, question, whenTrue, colon, whenFalse);
    }

    // 優先順位つきで二項演算式を解析する。
    // minimumPrecedence はこの優先順位以上の演算子だけを処理する。
    // 解析した式。
    private ExpressionSyntax ParseBinary(int minimumPrecedence)
    {
        ExpressionSyntax left = ParseUnary();
        int operands = 1;

        while (!AtEnd)
        {
            int precedence = GetBinaryPrecedence(Current.Kind);
            if (precedence < 0 || precedence < minimumPrecedence)
            {
                break;
            }

            // 長さに上限を置く。二項演算の連なりは左へ伸びる木になり、
            // その木を歩く処理は深さだけ再帰する。
            // マクロを重ねれば 1 行から何十万項でも作れるため、
            // 上限が無いとスタックを使い切ってプロセスごと落ちる。
            if (++operands > MaxBinaryOperands)
            {
                ReportError($"1 つの式に演算子を {MaxBinaryOperands} 個以上つなげることはできません。");
                break;
            }

            ShaderSyntaxToken operatorToken = Advance();
            ExpressionSyntax right = ParseBinary(precedence + 1);
            left = new BinaryExpressionSyntax(left, operatorToken, right);
        }

        return left;
    }

    // 単項式を解析する。
    // 解析した式。
    protected ExpressionSyntax ParseUnary()
    {
        if (Current.Kind is ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken
            or ShaderSyntaxKind.ExclamationToken or ShaderSyntaxKind.TildeToken
            or ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken)
        {
            ShaderSyntaxToken operatorToken = Advance();
            return new PrefixUnaryExpressionSyntax(operatorToken, ParseUnary());
        }

        if (Current.Kind == ShaderSyntaxKind.OpenParenToken && LooksLikeCast())
        {
            ShaderSyntaxToken openParen = Advance();
            TypeSyntax type = ParseType();
            ParseArrayRanks();
            ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
            return new CastExpressionSyntax(openParen, type, closeParen, ParseUnary());
        }

        return ParsePostfix(ParsePrimary());
    }

    // 開き括弧から始まる式が型変換かどうかを判定する。
    // 型変換に見える場合は true。
    // (float4)x は型変換、(a)*b は括弧つきの式と乗算である。構文だけでは区別できず、型の情報が必要になる。
    // 判定は 2 段構えにしている。括弧の中が組み込み型なら型変換とみなす。利用者定義の型名の場合は、閉じ括弧の次が識別子・リテラル・開き括弧のいずれかのときだけ型変換とみなす。
    // - や + を含めていないのは、(a) - b という減算のほうが(MyType)-x という型変換より圧倒的に多いためである。
    private bool LooksLikeCast()
    {
        if (Peek(1).Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return false;
        }

        // 括弧の中を読み飛ばして閉じ括弧を探す。
        int offset = 1;

        // (const int) や (unsigned int) の形では、型名の前に修飾子が並ぶ。
        // 組み込み型かどうかは、修飾子を越えた先の名前で判定する。
        while (IsTypePrefixModifier(Peek(offset).Text)
               && Peek(offset + 1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            offset++;
        }

        bool isKnownType = IsKnownTypeName(Peek(offset).Text);
        int angleDepth = 0;

        while (offset < 32)
        {
            ShaderSyntaxKind kind = Peek(offset).Kind;

            if (kind == ShaderSyntaxKind.LessThanToken)
            {
                angleDepth++;
            }
            else if (kind == ShaderSyntaxKind.GreaterThanToken)
            {
                angleDepth--;
            }
            else if (kind == ShaderSyntaxKind.GreaterThanGreaterThanToken && angleDepth >= 2)
            {
                // 入れ子の型引数を一度に閉じる >> ((Box<Pair<T>>)x)。
                angleDepth -= 2;
            }
            else if (kind == ShaderSyntaxKind.CloseParenToken && angleDepth == 0)
            {
                break;
            }
            else if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EndOfFileToken
                or ShaderSyntaxKind.OpenBraceToken)
            {
                return false;
            }
            else if (kind == ShaderSyntaxKind.CommaToken)
            {
                // 山括弧の中のカンマは型引数の区切りである ((vector<float, 3>) x)。外のカンマは型の記述に現れない。
                if (angleDepth == 0)
                {
                    return false;
                }
            }
            else if (kind is not (ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.OpenBracketToken
                or ShaderSyntaxKind.CloseBracketToken or ShaderSyntaxKind.NumericLiteralToken

                // 名前空間で修飾した型 ((AnalyticPrimitive::Enum) x)。
                or ShaderSyntaxKind.ColonColonToken))
            {
                // 型の記述に現れない記号があれば型変換ではない。
                return false;
            }

            offset++;
        }

        if (Peek(offset).Kind != ShaderSyntaxKind.CloseParenToken)
        {
            return false;
        }

        ShaderSyntaxKind following = Peek(offset + 1).Kind;

        if (isKnownType)
        {
            // 組み込み型なら、後ろが式を始めうる形かどうかだけを見る。
            return following is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken
                or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.MinusToken
                or ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.ExclamationToken
                or ShaderSyntaxKind.TildeToken;
        }

        return following is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken
            or ShaderSyntaxKind.OpenParenToken;
    }

    // 今の位置の [..] (続く [..] も含む) の直後が ( かを、読み進めずに判定する。
    // 配列のコンストラクタの形なら true。
    private bool IsArrayTypeFollowedByCall()
    {
        int depth = 0;

        for (int offset = 0; ; offset++)
        {
            ShaderSyntaxKind kind = Peek(offset).Kind;

            if (kind == ShaderSyntaxKind.OpenBracketToken)
            {
                depth++;
            }
            else if (kind == ShaderSyntaxKind.CloseBracketToken && --depth == 0)
            {
                // 多次元の配列 (float[2][3](...)) は、続く [..] も読む。
                if (Peek(offset + 1).Kind == ShaderSyntaxKind.OpenBracketToken)
                {
                    continue;
                }

                return Peek(offset + 1).Kind == ShaderSyntaxKind.OpenParenToken;
            }
            else if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken
                or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.EndOfFileToken)
            {
                return false;
            }
        }
    }

    // 後置演算 (呼び出し・添字・メンバーアクセス・増減) を解析する。
    // 解析した式。
    private ExpressionSyntax ParsePostfix(ExpressionSyntax expression)
    {
        while (!AtEnd)
        {
            if (TryParseLanguagePostfix(expression) is { } extended)
            {
                expression = extended;
                continue;
            }

            switch (Current.Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    expression = ParseInvocation(expression);
                    break;

                // 配列のコンストラクタ (GLSL の float[](0.1, 0.2))。名前の後ろの [..] の直後が ( なら、配列の型として読む。
                case ShaderSyntaxKind.OpenBracketToken
                    when AcceptsArrayTypes
                         && expression is IdentifierExpressionSyntax elementType
                         && IsArrayTypeFollowedByCall():
                    expression = new ArrayTypeExpressionSyntax(elementType, ParseArrayRanks());
                    break;

                case ShaderSyntaxKind.OpenBracketToken:
                {
                    ShaderSyntaxToken openBracket = Advance();

                    // 複数の添字 (Slang の tensor[0, 1])。
                    ExpressionSyntax index = AcceptsDottedTypeNames ? ParseCommaExpression() : ParseExpression();
                    ShaderSyntaxToken closeBracket = Expect(ShaderSyntaxKind.CloseBracketToken, "']'");
                    expression = new ElementAccessExpressionSyntax(expression, openBracket, index, closeBracket);
                    break;
                }

                case ShaderSyntaxKind.DotToken:

                // 名前空間で修飾された関数呼び出し (UnifiedRT::TraceRay(...)) に対応する。
                // 構文の形はメンバーアクセスと同じなので同じノードで表す。
                case ShaderSyntaxKind.ColonColonToken:
                {
                    ShaderSyntaxToken separator = Advance();

                    // x.; (名前の無いメンバー) は構文の誤り。構文木には名前の欠けたメンバーアクセスを残す (補完が x の型を引く)。
                    ShaderSyntaxToken name = Expect(ShaderSyntaxKind.IdentifierToken, "メンバーの名前");
                    expression = new MemberAccessExpressionSyntax(expression, separator, name);
                    break;
                }

                case ShaderSyntaxKind.PlusPlusToken:
                case ShaderSyntaxKind.MinusMinusToken:
                    expression = new PostfixUnaryExpressionSyntax(expression, Advance());
                    break;

                // 型引数を書いた型の静的メンバー (HLSL 2021 の TLaneVector2D<float, 2>::Const(1.0))。
                // 比較の連なりとして読むと、:: から先が式にならない。
                // 型でない引数の式 (Unreal の LaneVectorization.ush の TENSOR_REGISTER_LAYOUT<T, N, X * Y>::RegisterRowSize) も許す。
                // > の直後に :: が続く比較は書けないので、比較の連なりと取り違えない。
                case ShaderSyntaxKind.LessThanToken
                    when AcceptsTemplates
                         && expression is IdentifierExpressionSyntax identifier
                         && (_templateNames.Contains(identifier.Name) || (AcceptsDottedTypeNames && IsKnownTypeName(identifier.Name)))
                         && (FindTypeArgumentsEnd(ShaderSyntaxKind.ColonColonToken, allowsValues: true)
                             ?? (AcceptsDottedTypeNames ? FindTypeArgumentsEnd(ShaderSyntaxKind.DotToken, allowsValues: true) : null)) is int qualifiedClose:
                {
                    ShaderSyntaxToken openAngle = Advance();
                    ImmutableArray<ShaderSyntaxToken>.Builder typeArguments = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

                    for (int i = 1; i < qualifiedClose; i++)
                    {
                        typeArguments.Add(Advance());
                    }

                    expression = new GenericNameExpressionSyntax(identifier.Identifier, openAngle, typeArguments.ToImmutable(), Advance());
                    break;
                }

                // 型引数を書いた呼び出し (HLSL 2021 の Twice<float4>(x)、buffer.Load<float4>(i))。
                // 名前だけのときは、template として宣言した名前に限る (_templateNames)。メソッド (buffer.Load<float4>) は問わない。
                // 組み込みの型の値の作成 (vector<ScalarType, VectorSize>(x)) は、HLSL 2021 より前でも書ける。
                // 比較の連なりとして読むと、カンマで引数が割れる (Unreal の LaneVectorization.ush)。
                case ShaderSyntaxKind.LessThanToken
                    when ((AcceptsTemplates
                           && (expression is MemberAccessExpressionSyntax
                               || (expression is IdentifierExpressionSyntax { Name: var calledName } && _templateNames.Contains(calledName))))
                          || expression is IdentifierExpressionSyntax { Name: var typeName } && IsBuiltInTemplateTypeName(typeName))
                         && FindTypeArgumentsEnd(allowsValues: expression is IdentifierExpressionSyntax) is int close:
                {
                    ShaderSyntaxToken openAngle = Advance();
                    ImmutableArray<ShaderSyntaxToken>.Builder typeArguments = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

                    for (int i = 1; i < close; i++)
                    {
                        typeArguments.Add(Advance());
                    }

                    ShaderSyntaxToken closeAngle = Advance();
                    expression = ParseInvocation(expression, openAngle, typeArguments.ToImmutable(), closeAngle);
                    break;
                }

                default:
                    return expression;
            }
        }

        return expression;
    }

    // 現在の < から型引数の並びが始まり、閉じ山括弧の直後に開き括弧 (または following) が続くかを調べる。
    // following は閉じ山括弧の直後に続く記号。
    // allowsValues は型でない引数の式 (単項・二項の演算と括弧) も許すか。template として宣言した名前の呼び出しにだけ許す。
    // メソッド (buffer.Load<float4>) で許すと、比較の連なり (a.b < (c + d) > (e)) を取り違える。
    // 閉じ山括弧の位置 (現在からの距離)。型引数の並びでなければ null。
    // a < b > (c) という比較の連なりと形が同じになる。比較の結果をさらに比べる書き方はまず無いので、型の記述に現れるトークンだけで閉じていれば呼び出しとみなす。
    private int? FindTypeArgumentsEnd(ShaderSyntaxKind following = ShaderSyntaxKind.OpenParenToken, bool allowsValues = false)
    {
        int depth = 0;

        // 型でない引数の括弧の中は、どんな式でもよい (GLSL の coopmat<float, gl_ScopeSubgroup, 16, (2>1?8:4)>(x))。
        int parenthesisDepth = 0;

        for (int offset = 0; offset < 64; offset++)
        {
            ShaderSyntaxKind kind = Peek(offset).Kind;

            if (allowsValues && kind == ShaderSyntaxKind.OpenParenToken)
            {
                parenthesisDepth++;
                continue;
            }

            if (parenthesisDepth > 0)
            {
                if (kind == ShaderSyntaxKind.CloseParenToken)
                {
                    parenthesisDepth--;
                }
                else if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken
                         or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.EndOfFileToken)
                {
                    return null;
                }

                continue;
            }

            switch (kind)
            {
                case ShaderSyntaxKind.LessThanToken:
                    depth++;
                    break;

                case ShaderSyntaxKind.GreaterThanToken:
                    if (--depth == 0)
                    {
                        return offset > 1 && Peek(offset + 1).Kind == following ? offset : null;
                    }

                    break;

                // 入れ子の型引数を一度に閉じる >> (f<Box<T>>(x))。型引数を読める言語でだけ。
                case ShaderSyntaxKind.GreaterThanGreaterThanToken when AcceptsDottedTypeNames && depth == 2:
                    return Peek(offset + 1).Kind == following ? offset : null;

                case ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken
                    or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.ColonColonToken:
                    break;

                // 型でない template 引数の式 (Unreal の SetupTriangle< NANITE_SUBPIXEL_SAMPLES, !NANITE_TWO_SIDED >(...)。
                // NANITE_SUBPIXEL_SAMPLES は (1 << NANITE_SUBPIXEL_BITS) に展開する)。
                case ShaderSyntaxKind.ExclamationToken or ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.TildeToken
                    or ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.SlashToken
                    or ShaderSyntaxKind.PercentToken or ShaderSyntaxKind.LessThanLessThanToken
                    or ShaderSyntaxKind.AmpersandToken or ShaderSyntaxKind.BarToken or ShaderSyntaxKind.CaretToken
                    or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CloseParenToken
                    when allowsValues:
                    break;

                default:
                    return null;
            }
        }

        return null;
    }

    // 関数呼び出しを解析する。
    // target は呼び出す対象。
    // openAngle は型引数の開き山括弧。書いていなければ null。
    // typeArguments は型引数のトークン。
    // closeAngle は型引数の閉じ山括弧。書いていなければ null。
    // 解析した式。
    private InvocationExpressionSyntax ParseInvocation(
        ExpressionSyntax target,
        ShaderSyntaxToken? openAngle = null,
        ImmutableArray<ShaderSyntaxToken> typeArguments = default,
        ShaderSyntaxToken? closeAngle = null)
    {
        ShaderSyntaxToken openParen = Advance();
        ImmutableArray<ShaderNodeOrTokenEntry>.Builder arguments =
            ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.CloseParenToken)
        {
            int positionBefore = _index;
            arguments.Add(ShaderNodeOrTokenEntry.FromNode(ParseAssignment()));

            if (Current.Kind == ShaderSyntaxKind.CommaToken)
            {
                arguments.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
                continue;
            }

            if (_index == positionBefore)
            {
                arguments.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
                continue;
            }

            break;
        }

        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        return new InvocationExpressionSyntax(
            target, openParen, arguments.ToImmutable(), closeParen, openAngle, typeArguments, closeAngle);
    }

    // 基本要素を解析する。
    // 解析した式。
    private ExpressionSyntax ParsePrimary()
    {
        if (TryParseLanguagePrimary() is { } language)
        {
            return language;
        }

        switch (Current.Kind)
        {
            case ShaderSyntaxKind.NumericLiteralToken:
            {
                ShaderSyntaxToken literal = Advance();
                string suffix = ShaderLiteral.GetSuffix(literal);

                if (suffix.Length > 0 && !IsNumericSuffixAccepted(suffix, ShaderLiteral.GetKind(literal) == ShaderLiteralKind.Floating))
                {
                    _diagnostics.Add(Diagnostic.Create(
                        ShaderDescriptors.SyntaxError, literal.GetLocation(), $"数値リテラルの接尾辞 '{suffix}' は {UnavailableSubject} では使用できません。"));
                }

                return new LiteralExpressionSyntax(literal);
            }

            case ShaderSyntaxKind.StringLiteralToken:
            case ShaderSyntaxKind.CharacterLiteralToken:
                return new LiteralExpressionSyntax(Advance());

            case ShaderSyntaxKind.IdentifierToken:
                return new IdentifierExpressionSyntax(Advance());

            // 大域の名前 (::AddLobeWithMIS(...))。構造体のメソッドから、同じ名前の大域の関数を呼ぶのに使う (HLSL 2021)。
            // メソッドは大域の関数の候補に入らないので、名前の参照として読めば大域の関数を引く。
            // 先頭の :: は木に残さない (名前の引き方に関わらない)。
            case ShaderSyntaxKind.ColonColonToken when Peek(1).Kind == ShaderSyntaxKind.IdentifierToken:
                Advance();
                return new IdentifierExpressionSyntax(Advance());

            case ShaderSyntaxKind.OpenParenToken:
            {
                ShaderSyntaxToken openParen = Advance();
                ExpressionSyntax inner = ParseExpression();

                // 括弧の中のカンマ演算子 ((0.1, 0.1, 0.1, 1) は 1 になる)。左から順に二項演算として読む。値の型は決めない。
                while (Current.Kind == ShaderSyntaxKind.CommaToken)
                {
                    ShaderSyntaxToken comma = Advance();
                    inner = new BinaryExpressionSyntax(inner, comma, ParseExpression());
                }

                ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
                return new ParenthesizedExpressionSyntax(openParen, inner, closeParen);
            }

            case ShaderSyntaxKind.OpenBraceToken:
                return ParseInitializerList();

            // 式の無い } と ; (return x + }) は読み進めない。} はブロックを、; は文を閉じる (読み進めると、後ろの宣言を本体に飲み込む)。
            // ブロックと関数の外の繰り返しは、進まなければ 1 トークン読み飛ばすので、止まらない。
            case ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.SemicolonToken:
                ReportError(DescribeExpected("式"));
                return new IncompleteExpressionSyntax([CreateMissingToken(ShaderSyntaxKind.IdentifierToken)]);

            default:
                ReportError(DescribeExpected("式"));
                return new IncompleteExpressionSyntax([AdvanceIfPossible()]);
        }
    }

    // 代入演算子かどうかを判定する。
    // kind は判定するトークン種別。
    // 代入演算子の場合は true。
    private static bool IsAssignmentOperator(ShaderSyntaxKind kind) => ShaderSyntaxFacts.IsAssignmentOperator(kind);

    // 二項演算子の優先順位を返す。値が大きいほど強く結合する。
    // kind は演算子の種別。
    // 優先順位。二項演算子でない場合は負の値。
    private static int GetBinaryPrecedence(ShaderSyntaxKind kind) => kind switch
    {
        ShaderSyntaxKind.BarBarToken => 1,

        // GLSL の ^^ は || と && の間 (GLSL 4.60 の 5.1 節)。
        ShaderSyntaxKind.CaretCaretToken => 2,
        ShaderSyntaxKind.AmpersandAmpersandToken => 3,
        ShaderSyntaxKind.BarToken => 4,
        ShaderSyntaxKind.CaretToken => 5,
        ShaderSyntaxKind.AmpersandToken => 6,
        ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken => 7,
        ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken
            or ShaderSyntaxKind.LessThanEqualsToken or ShaderSyntaxKind.GreaterThanEqualsToken => 8,
        ShaderSyntaxKind.LessThanLessThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken => 9,
        ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken => 10,
        ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken => 11,
        _ => -1,
    };

    // --------------------------------------------------------------------
    // 補助とエラー回復
    // --------------------------------------------------------------------

    // 宣言として解釈できない区間を、次の宣言が始まりそうな位置まで読み飛ばす。
    // message は報告するエラーの内容。
    // 解析を省略したトークンを保持するノード。
    // 同期点はセミコロンと波括弧である。宣言はこのいずれかで終わるため、そこまで捨てれば次の宣言から解析を再開できる。
    protected IncompleteDeclarationSyntax RecoverDeclaration(string message)
    {
        ReportError(message);

        ImmutableArray<ShaderSyntaxToken>.Builder skipped = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        int braceDepth = 0;

        while (!AtEnd)
        {
            if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                braceDepth++;
            }
            else if (Current.Kind == ShaderSyntaxKind.CloseBraceToken)
            {
                if (braceDepth == 0)
                {
                    break;
                }

                braceDepth--;
                skipped.Add(Advance());

                if (braceDepth == 0)
                {
                    break;
                }

                continue;
            }
            else if (Current.Kind == ShaderSyntaxKind.SemicolonToken && braceDepth == 0)
            {
                skipped.Add(Advance());
                break;
            }

            skipped.Add(Advance());
        }

        if (skipped.Count == 0 && !AtEnd)
        {
            skipped.Add(Advance());
        }

        return new IncompleteDeclarationSyntax(skipped.ToImmutable());
    }

    // 対応の取れた波括弧の組を読み飛ばす。
    protected void SkipBalancedBraces()
    {
        int depth = 0;

        do
        {
            if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                depth++;
            }
            else if (Current.Kind == ShaderSyntaxKind.CloseBraceToken)
            {
                depth--;
            }

            Advance();
        }
        while (!AtEnd && depth > 0);
    }

    // 現在のトークンを返して 1 つ進む。
    // 進む前のトークン。
    protected ShaderSyntaxToken Advance()
    {
        ShaderSyntaxToken current = Current;

        if (_index < _tokens.Length)
        {
            _index++;
        }

        return current;
    }

    // 終端でなければ 1 つ進む。
    // 進む前のトークン。
    private ShaderSyntaxToken AdvanceIfPossible() => AtEnd ? Current : Advance();

    // 指定した相対位置のトークンを取得する。
    // offset は現在位置からの相対オフセット。
    // その位置のトークン。範囲外の場合は終端トークン。
    protected ShaderSyntaxToken Peek(int offset)
    {
        int index = _index + offset;

        if (index < _tokens.Length)
        {
            return _tokens[index];
        }

        return _tokens.Length > 0
            ? CreateEndOfFileToken(_tokens[^1])
            : CreateEndOfFileToken(null);
    }

    // 現在のトークンが指定した文字列かどうかを判定する。
    // text は比較する文字列。
    // 一致する場合は true。
    protected bool CurrentTextIs(string text)
        => Current.Kind == ShaderSyntaxKind.IdentifierToken && Current.TextIs(text);

    // 期待する種別のトークンを消費する。無い場合は欠落トークンを合成する。
    // kind は期待するトークン種別。
    // expectation はエラーメッセージに出す「何が必要だったか」。
    // 消費したトークン、または合成した欠落トークン。
    // 期待外れの場合にトークンを消費しない。消費してしまうと、本来そのトークンで始まるはずだった後続の構文まで巻き添えで壊れる。
    protected ShaderSyntaxToken Expect(ShaderSyntaxKind kind, string expectation)
    {
        if (Current.Kind == kind)
        {
            return Advance();
        }

        ReportError(DescribeExpected(expectation));
        return CreateMissingToken(kind);
    }

    // 現在のトークンを説明する文字列を返す。
    // エラーメッセージに埋め込む文字列。
    private string DescribeCurrent()
        => Current.Kind == ShaderSyntaxKind.EndOfFileToken ? "ファイルの終わり" : Current.Text;

    // 今の位置で何かが要ることを伝える文を作る。
    // expectation は要るもの (';' / 式 など)。
    // 文。ファイルの終わりなら「ファイルの末尾には … が必要です。」
    protected string DescribeExpected(string expectation)
        => Current.Kind == ShaderSyntaxKind.EndOfFileToken
            ? $"ファイルの末尾には {expectation}{Space(expectation)}が必要です。"
            : $"{expectation}{Space(expectation)}が必要ですが '{Current.Text}' がありました。";

    // 今の位置の ( が、定義されていない関数形式のマクロの呼び出しに見えるなら、そう伝える文を作る。
    // 文。名前( の形でなければ null。
    // 宣言の位置 (ファイルの直下・構造体のメンバー・引数の並び) で NAME(...) が構文エラーになるのは、ほとんどが NAME がマクロとして展開されなかったときである(定義がこの位置より後にある、使われない #if の分岐にある、定義を含むヘッダを取り込めていない)。
    // 「宣言する名前が必要ですが '(' がありました」では、マクロのことだと気付きにくい。
    private string? DescribeUndefinedMacroCall()
    {
        if (Current.Kind != ShaderSyntaxKind.OpenParenToken || _index == 0)
        {
            return null;
        }

        ShaderSyntaxToken name = Peek(-1);

        if (name.Kind != ShaderSyntaxKind.IdentifierToken || name.IsMissing || IsBuiltInTypeName(name.Text))
        {
            return null;
        }

        return $"'{name.Text}(' を宣言として解析できません。'{name.Text}' はここではマクロとして定義されていません。"
            + $"'{name.Text}' を定義する #define (またはそれを含む #include) がこの位置より前にあり、この構成で有効か確認してください。";
    }

    // 要るものの名前と「が」の間の空白。記号や英字 ('}' / HLSLPROGRAM) なら空け、日本語 (式 / 型名) なら詰める。
    // expectation は要るもの。
    // 空白か空。
    private static string Space(string expectation)
        => expectation.Length > 0 && char.IsAscii(expectation[^1]) ? " " : string.Empty;

    // 欠落トークンを合成する。
    // kind は合成するトークンの種別。
    // 合成したトークン。
    protected ShaderSyntaxToken CreateMissingToken(ShaderSyntaxKind kind)
        => new(kind, Current.Source, new TextSpan(Current.Span.Start, 0), string.Empty, isMissing: true);

    // 終端トークンを合成する。
    // last は直前のトークン。位置の基準に使う。
    // 合成したトークン。
    private ShaderSyntaxToken CreateEndOfFileToken(ShaderSyntaxToken? last)
        => last is not null
            ? new ShaderSyntaxToken(ShaderSyntaxKind.EndOfFileToken, last.Source,
                new TextSpan(ReportsEndOfFileAtTextEnd && last.Source.Length >= last.Span.End ? last.Source.Length : last.Span.End, 0), string.Empty)
            : new ShaderSyntaxToken(ShaderSyntaxKind.EndOfFileToken,
                SourceText.From(string.Empty, "<空>"), new TextSpan(0, 0), string.Empty);

    // 構文エラーを記録する。
    // message はエラーの内容。
    // 報告数に上限を設けている。マクロが期待どおり展開されないと1 ファイルから数千件のエラーが出ることがあり、そのすべてを報告しても読み手の役に立たないためである。
    protected void ReportError(string message)
    {
        if (_reportedErrors >= MaxReportedErrors)
        {
            return;
        }

        // 立て直しのために同じ位置で何度もつまずくことがある。読み手に要るのは最初の 1 件だけである。
        if (_lastErrorToken is not null
            && ReferenceEquals(_lastErrorToken.Source, Current.Source)
            && _lastErrorToken.Span.Start == Current.Span.Start)
        {
            return;
        }

        _lastErrorToken = Current;

        if (DescribeUndefinedMacroCall() is { } undefinedMacro)
        {
            message = undefinedMacro;
        }

        _reportedErrors++;
        _diagnostics.Add(Diagnostic.Create(
            ShaderDescriptors.SyntaxError, Current.GetLocation(), message));
    }
}
