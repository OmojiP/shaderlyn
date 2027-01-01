using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Parsing;

/// <summary>前処理済みのトークン列を構文木へ組み立てる再帰下降パーサー。</summary>
/// <remarks>言語固有の構文は派生型で判定する。欠落トークンを補い、解釈できない範囲は <c>Incomplete</c> 系のノードに格納する。</remarks>
internal abstract class ShaderParser
{
    /// <summary>マクロ展開に失敗したファイルの構文エラーで、他の診断が埋もれるのを防ぐ。</summary>
    public const int MaxReportedErrors = 32;

    /// <summary>マクロ展開で長くなった二項式を走査するときの再帰深度を制限する。</summary>
    public const int MaxBinaryOperands = 8192;

    private readonly ImmutableArray<ShaderSyntaxToken> _tokens;
    private readonly SourceText? _ownSource;
    private readonly Func<string, bool>? _isUserInclude;
    private readonly Dictionary<SourceText, bool> _ownSources = [];
    private readonly ImmutableArray<Diagnostic>.Builder _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();

    /// <summary>ここまでに読んだ typedef の、別名から元の型の名前への対応。</summary>
    private readonly Dictionary<string, string> _typeAliases = new(StringComparer.Ordinal);

    /// <summary>配列に付けた typedef の別名から、要素の型と次元への対応。異なる内容で再定義した別名は <see langword="null"/>。</summary>
    private readonly Dictionary<string, (string Name, ImmutableArray<ShaderSyntaxToken> Ranks)?> _arrayAliases = new(StringComparer.Ordinal);
    private int _index;
    private int _reportedErrors;

    /// <summary>最後に構文エラーを報告した位置のトークン。同じ位置で重ねて報告しないために使う。</summary>
    private ShaderSyntaxToken? _lastErrorToken;

    /// <summary>前処理済みのトークン列を受け取る。</summary>
    protected ShaderParser(ImmutableArray<ShaderSyntaxToken> tokens)
        => _tokens = tokens.IsDefault ? [] : tokens;

    /// <summary>入力ファイルと、利用者が編集できるヘッダの関数本体を解析するパーサーを作成する。</summary>
    /// <remarks>
    /// <paramref name="isUserInclude"/> が <see langword="null"/> の場合は、入力ファイルの関数本体だけを解析する。
    /// 外部ヘッダの関数は実装の有無 (CF0311) と位置を取得できるよう、宣言と波括弧を残す。
    /// Unity 同梱シェーダー 200 件では、構文解析と親ノードの設定が CPU 時間の半分を占めた。
    /// </remarks>
    protected ShaderParser(ImmutableArray<ShaderSyntaxToken> tokens, SourceText? ownSource, Func<string, bool>? isUserInclude = null)
        : this(tokens)
    {
        _ownSource = ownSource;
        _isUserInclude = isUserInclude;
    }

    // --------------------------------------------------------------------
    // 言語ごとの違い
    // --------------------------------------------------------------------

    /// <summary>使えない構文の報告 (HL0003) に入れる、どこで使えないかを伝える語 (<c>FXC</c> / <c>Unity</c>)。</summary>
    protected abstract string UnavailableSubject { get; }

    /// <summary><c>enum</c> を読むか。読まなければ、報告して読み飛ばす。</summary>
    protected abstract bool AcceptsEnums { get; }

    /// <summary><c>template</c> を読むか。読まなければ、報告して読み飛ばす。</summary>
    protected abstract bool AcceptsTemplates { get; }

    /// <summary>テンプレートを使用できないバージョンでも、組み込みの型のメソッドに型引数を書けるか (<c>buffer.Load&lt;float4&gt;(0)</c>)。</summary>
    /// <param name="name">メソッドの名前。</param>
    protected virtual bool AcceptsMethodTypeArguments(string name) => false;

    /// <summary>演算子の多重定義を読むか。</summary>
    protected abstract bool AcceptsOperatorOverloading { get; }

    /// <summary>ビットフィールドを読むか。</summary>
    protected abstract bool AcceptsBitfields { get; }

    /// <summary>括弧を伴う注釈を register・packoffset とペイロードのアクセス修飾子 (read・write) だけに限るか (HLSL)。既定は限らない。</summary>
    /// <remarks>DXC も FXC も、ほかの名前の注釈の括弧と、括弧を付けていない register・packoffset を構文の誤りにする。名前は小文字だけを受け付ける。</remarks>
    protected virtual bool RestrictsAnnotationArguments => false;

    /// <summary>型の側の配列 (GLSL の <c>vec4[3] positions</c>) と、配列のコンストラクタ (<c>float[](0.1, 0.2)</c>) を読むか。既定は読まない。</summary>
    protected virtual bool AcceptsArrayTypes => false;

    /// <summary>1 つの typedef に、配列の別名 (<c>typedef int A[2];</c>) と複数の別名 (<c>typedef int A[2], B;</c>) を書けるか。</summary>
    protected virtual bool AcceptsTypedefDeclarators => false;

    /// <summary>ファイルの終わりで足りないもの (; や }) を、ファイルの本当の終わりで伝えるか。偽なら、最後のトークンの直後で伝える。</summary>
    /// <remarks>slangc は、ファイルの終わりの位置 (最後の改行の後ろ) で伝える。</remarks>
    protected virtual bool ReportsEndOfFileAtTextEnd => false;

    /// <summary>名前の無い宣言 (GLSL の <c>uniform atomic_uint;</c>) を、型の無い宣言と同じく読むか。</summary>
    protected virtual bool AcceptsDeclarationWithoutName => false;

    /// <summary>名前のない宣言 (<c>float4 ;</c>) を、この型で受け付けるか。</summary>
    private protected virtual bool AcceptsOmittedName(string type) => AcceptsDeclarationWithoutName;

    /// <summary>二重角括弧の属性 (GLSL の <c>[[unroll]]</c>) を、読み飛ばさずに構文木に残すか。</summary>
    protected virtual bool KeepsDoubleBracketAttributes => false;

    /// <summary><c>discard</c> と同じ形で、語と <c>;</c> だけで書く文 (GLSL の <c>ignoreIntersectionEXT;</c>) の語かを判定する。既定は無い。</summary>
    /// <param name="text">判定する語。</param>
    /// <returns>その文の語なら <see langword="true"/>。</returns>
    protected virtual bool IsLanguageJumpKeyword(string text) => false;

    /// <summary>数値リテラルの接尾辞を、この言語で書けるかを判定する。</summary>
    /// <param name="suffix">接尾辞 (空でない)。</param>
    /// <param name="floating">小数点か指数を持つリテラルか。</param>
    /// <returns>書ければ <see langword="true"/>。</returns>
    /// <remarks>既定は HLSL の接尾辞 (<c>f</c> <c>h</c> <c>u</c> <c>l</c> の並び)。字句解析は GLSL の接尾辞 (<c>3s</c> など) も 1 つのトークンにする。</remarks>
    protected virtual bool IsNumericSuffixAccepted(string suffix, bool floating)
        => suffix.All(c => c is 'f' or 'F' or 'h' or 'H' or 'u' or 'U' or 'l' or 'L') || (floating && ShaderLiteral.SizedFloatSuffixes.Contains(suffix));

    /// <summary>文の先頭の、組み込みの型の名前に開き括弧が続く形 (<c>vec4(x);</c>) を、値の作成の式として読むか。</summary>
    /// <remarks>既定は宣言として読む。GLSL には括弧で囲んだ宣言子が無いので、式である。</remarks>
    protected virtual bool ReadsTypeNameCallAsExpression => false;

    /// <summary>型の名前の後ろに、括弧で囲んだ引数を取る型か (GL_EXT_spirv_intrinsics の <c>spirv_type(id = 30)</c>)。</summary>
    /// <param name="name">型の名前。</param>
    /// <returns>取るなら <see langword="true"/>。</returns>
    protected virtual bool TakesParenthesizedTypeArguments(string name) => false;

    /// <summary>テンプレートの構文を、DXC と同じ条件で検査するか。</summary>
    private protected virtual bool ChecksTemplateSyntax => false;

    /// <summary>括弧の中の式の型になる型か (DXC の <c>__decltype(式)</c>)。</summary>
    private protected virtual bool TakesTypeOperand(string name) => false;

    /// <summary>括弧の型引数の後ろに、<c>-&gt;</c> と戻り値の型が続く型か (Slang の <c>functype(int) -&gt; int</c>)。</summary>
    /// <param name="name">型の名前。</param>
    /// <returns>続くなら <see langword="true"/>。既定は <see langword="false"/>。</returns>
    protected virtual bool TypeArgumentsTakeReturnType(string name) => false;

    /// <summary>
    /// セマンティクスの後ろのカンマに続く語を、同じ並びの続きとして読むか (Godot の <c>uniform vec4 c : source_color, filter_linear;</c>)。既定は読まない。
    /// </summary>
    /// <param name="name">カンマの後ろの語。</param>
    /// <returns>続きとして読むなら <see langword="true"/>。読まなければ、カンマは次の宣言子の区切りである。</returns>
    protected virtual bool ContinuesSemanticList(string name) => false;

    /// <summary>組み込みの型の名前かを判定する。</summary>
    /// <returns>組み込みの型なら <see langword="true"/>。</returns>
    protected abstract bool IsBuiltInTypeName(string name);

    /// <summary>宣言の前に置ける修飾子 (<c>static</c>・<c>uniform</c> など) かを判定する。</summary>
    /// <param name="text">判定する語。</param>
    /// <returns>修飾子なら <see langword="true"/>。</returns>
    protected abstract bool IsDeclarationModifier(string text);

    /// <summary>型名の前に置ける修飾子 (<c>const</c>・<c>unsigned</c> など) かを判定する。</summary>
    /// <param name="text">判定する語。</param>
    /// <returns>修飾子なら <see langword="true"/>。</returns>
    protected abstract bool IsTypePrefixModifier(string text);

    /// <summary>型名の後ろに書いた修飾子 (HLSL の <c>float const x</c> の <c>const</c>) として読む語か。</summary>
    private protected virtual bool IsTrailingTypeModifier(string text) => false;

    /// <summary>仮引数の前にだけ置ける修飾子 (HLSL のメッシュシェーダーの <c>vertices</c> など) かを判定する。</summary>
    /// <param name="text">判定する語。</param>
    /// <returns>修飾子なら <see langword="true"/>。</returns>
    protected abstract bool IsParameterModifier(string text);

    /// <summary>同じ型の別の書き方を、短い名前にする (<see cref="TypeSyntax.CanonicalName"/>)。</summary>
    /// <param name="modifiers">型名の前に置かれた修飾子。</param>
    /// <param name="name">型名のトークン。</param>
    /// <param name="openAngle">テンプレート引数の開き山括弧。無い場合は <see langword="null"/>。</param>
    /// <param name="templateArguments">テンプレート引数のトークン。カンマを含む。</param>
    /// <returns>短い名前。当てはまらなければ <see langword="null"/>。</returns>
    protected virtual string? GetCanonicalTypeName(
        ImmutableArray<ShaderSyntaxToken> modifiers,
        ShaderSyntaxToken name,
        ShaderSyntaxToken? openAngle,
        ImmutableArray<ShaderSyntaxToken> templateArguments)
        => null;

    /// <summary>型引数を書いて値を作れる組み込みの型 (HLSL の <c>vector&lt;float, 2&gt;(x, y)</c> の <c>vector</c>) かを判定する。</summary>
    /// <returns>そうなら <see langword="true"/>。言語のバージョンに関わらず、式の中で型引数付きの呼び出しとして読む。</returns>
    protected virtual bool IsBuiltInTemplateTypeName(string name) => false;

    /// <summary>1 語ではない修飾 (GLSL の <c>layout(location = 0)</c> など) を、今の位置から読む。</summary>
    /// <param name="modifiers">読んだトークンを足す先。</param>
    /// <returns>読んだら <see langword="true"/>。今の位置がそうでなければ <see langword="false"/> (何も読まない)。</returns>
    /// <remarks>宣言の前の修飾子の並びの中で、1 語の修飾子 (<see cref="IsDeclarationModifier"/>) と交互に尋ねる。</remarks>
    protected virtual bool TryParseModifierGroup(ImmutableArray<ShaderSyntaxToken>.Builder modifiers) => false;

    /// <summary>その言語にだけある宣言 (HLSL の <c>cbuffer</c> など) を読む。</summary>
    /// <returns>読んだ宣言。今の位置がそうでなければ <see langword="null"/> (何も読まない)。</returns>
    /// <remarks>属性・<c>enum</c>・<c>template</c>・<c>typedef</c>・<c>static_assert</c> の後、修飾子の前に尋ねる。</remarks>
    protected virtual DeclarationSyntax? TryParseLanguageDeclaration() => null;

    /// <summary>言語に固有の宣言を読む。属性を読んだ後に呼ぶ。既定は <see cref="TryParseLanguageDeclaration()"/> を呼ぶ。</summary>
    /// <param name="attributes">宣言の前の属性 (Slang の <c>[shader("compute")]</c> など)。</param>
    /// <returns>読んだ宣言。その言語の宣言でなければ <see langword="null"/>。</returns>
    protected virtual DeclarationSyntax? TryParseLanguageDeclaration(ref ImmutableArray<AttributeSyntax> attributes) => TryParseLanguageDeclaration();

    /// <summary>修飾子と同じ綴りの語 (<c>out</c>・<c>point</c>・<c>buffer</c>、HLSL の <c>sample</c>・<c>precise</c>) を、後ろに名前が続かないときは変数の名前として読むか (Slang・HLSL)。</summary>
    protected virtual bool ModifierWordsCanBeNames => false;

    /// <summary>添字の中にカンマ演算子を書けるか (HLSL の <c>a[x, y]</c>)。</summary>
    protected virtual bool AcceptsCommaInIndex => false;

    /// <summary>型の名前を <c>.</c> で修飾してよいか (Slang の <c>BCTile.Differential</c>)。型引数を書いた型の後ろの <c>.</c> も静的なメンバーとして読む (<c>MLVec&lt;4&gt;.fromArray</c>)。</summary>
    protected virtual bool AcceptsDottedTypeNames => false;

    /// <summary>型の名前の前に、大域の名前空間を指す <c>::</c> を書けるか (<c>static ::Light light;</c>)。</summary>
    protected virtual bool AcceptsGlobalTypeNames => AcceptsDottedTypeNames;

    /// <summary>指定した位置から、<c>::名前</c> の形の型が始まる可能性があるか。</summary>
    private bool IsGlobalTypeName(int offset)
        => AcceptsGlobalTypeNames && Peek(offset).Kind == ShaderSyntaxKind.ColonColonToken && Peek(offset + 1).Kind == ShaderSyntaxKind.IdentifierToken;

    /// <summary>型引数を書いて呼べる名前 (ジェネリックの関数と型) として覚える。</summary>
    protected void RegisterTemplateName(string name) => _templateNames.Add(name);

    /// <summary>構造体と列挙型の閉じ波括弧の後ろの <c>;</c> を省いてよいか (Slang)。</summary>
    protected virtual bool AllowsOmittedTypeSemicolon => false;

    /// <summary>型の宣言の終わりの <c>;</c> を読む。省いてよい言語で無ければ、省いたことにする。</summary>
    /// <returns>読んだ <c>;</c>。省いたなら、欠けたトークン。</returns>
    private ShaderSyntaxToken ExpectTypeSemicolon()
        => AllowsOmittedTypeSemicolon && Current.Kind != ShaderSyntaxKind.SemicolonToken
            ? CreateMissingToken(ShaderSyntaxKind.SemicolonToken)
            : Expect(ShaderSyntaxKind.SemicolonToken, "';'");

    /// <summary>言語に固有の文を読む (Slang の <c>let</c> / <c>var</c> など)。文の属性を読んだ後、ほかの文より先に呼ぶ。</summary>
    /// <returns>読んだ文。その言語の文でなければ <see langword="null"/> (位置を動かさない)。</returns>
    protected virtual StatementSyntax? TryParseLanguageStatement() => null;

    /// <summary>宣言の名前の後ろのジェネリックの仮引数 (Slang の <c>T f&lt;T : IFoo&gt;(T x)</c>、<c>struct Box&lt;T&gt;</c>) を読む。</summary>
    /// <returns>読んだなら <see langword="true"/>。</returns>
    protected virtual bool TryParseGenericParameters() => false;

    /// <summary>読んだジェネリックの仮引数の並び。次に作る関数か構造体の宣言に付ける (<see cref="TakeGenericParameters"/>)。</summary>
    private ImmutableArray<ShaderSyntaxToken> _pendingGenericParameters = [];

    /// <summary>読んだジェネリックの仮引数の並びを、次に作る関数か構造体の宣言のために覚える。</summary>
    /// <param name="tokens">山括弧を含むトークン。</param>
    protected void RememberGenericParameters(ImmutableArray<ShaderSyntaxToken> tokens) => _pendingGenericParameters = tokens;

    /// <summary>覚えたジェネリックの仮引数の並びを取り出す (取り出したら忘れる)。</summary>
    /// <returns>覚えた並び。無ければ空。</returns>
    protected ImmutableArray<ShaderSyntaxToken> TakeGenericParameters()
    {
        ImmutableArray<ShaderSyntaxToken> tokens = _pendingGenericParameters;
        _pendingGenericParameters = [];

        // 構造体の中で宣言した別名は、同じ名前のジェネリックの型の仮引数に影響しない。
        if (_typeAliases.Count > 0)
        {
            for (int i = 1; i < tokens.Length; i++)
            {
                if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken)
                {
                    _typeAliases.Remove(tokens[i].Text);
                }
            }
        }

        return tokens;
    }

    /// <summary>関数の仮引数の後ろと構造体の基底の後ろに書く、言語に固有のもの (Slang の <c>-&gt; T</c>、<c>where T : IFoo</c>、2 つ目からの基底) を読み飛ばす。</summary>
    protected virtual void SkipDeclarationSuffix()
    {
    }

    /// <summary>変数の名前とセマンティクスの後ろの、effect の構文の注釈 (<c>&lt; string Name = "t"; &gt;</c>) を読み飛ばすか (HLSL)。</summary>
    protected virtual bool AcceptsEffectAnnotations => false;

    /// <summary>effect の構文を使用できない場合に、報告するか (HLSL 202x)。</summary>
    private protected virtual bool RejectsEffectSyntax => false;

    private void ReportEffectSyntax(ShaderSyntaxToken token, string description)
    {
        if (RejectsEffectSyntax)
        {
            _diagnostics.Add(Diagnostic.Create(ShaderDescriptors.UnsupportedDeclaration, token.GetLocation(), description, UnavailableSubject));
        }
    }

    /// <summary>仮引数の後ろの配列の次元を、戻り値の型の配列として読むか (HLSL の <c>int getA() [2]</c>)。</summary>
    protected virtual bool AcceptsArrayReturnSuffix => false;

    /// <summary>構造体の継承元を、カンマで区切って複数書けるか (<c>struct A : Base, IFoo</c>)。</summary>
    protected virtual bool AcceptsMultipleBaseTypes => false;

    /// <summary>継承元に、インターフェイスより構造体を優先するか。<see langword="false"/> の場合は、最初に書いたものを継承元とする。</summary>
    protected virtual bool InheritsFromFirstStruct => true;

    /// <summary>ここまでに宣言したインターフェイスの名前。</summary>
    private readonly HashSet<string> _interfaceNames = new(StringComparer.Ordinal);

    /// <summary>型の後ろの <c>*</c> をポインターの型として読むか (Slang の <c>float4* p</c>)。</summary>
    protected virtual bool AcceptsPointerTypes => false;

    /// <summary>変数の初期値以外の式に、波括弧の初期化子を書ける言語か。</summary>
    protected virtual bool AcceptsInitializerListExpression => true;

    /// <summary>文の先頭が、言語に固有の形の宣言か (Slang の <c>float4* p = …;</c>)。</summary>
    /// <returns>宣言なら <see langword="true"/>。</returns>
    protected virtual bool LooksLikeLanguageDeclaration() => false;

    /// <summary>文の先頭が、型の名前で始まっても、言語に固有の形の式か (Slang の <c>Texture2D(h).GetDimensions(…);</c>)。</summary>
    /// <returns>式なら <see langword="true"/>。</returns>
    protected virtual bool LooksLikeLanguageExpression() => false;

    /// <summary>式の後ろに続く、言語に固有のもの (Slang の <c>x is T</c>、<c>x as T</c>、<c>p-&gt;x</c>) を読む。</summary>
    /// <param name="expression">ここまでの式。</param>
    /// <returns>読んだ式。続くものが無ければ <see langword="null"/> (位置を動かさない)。</returns>
    protected virtual ExpressionSyntax? TryParseLanguagePostfix(ExpressionSyntax expression) => null;

    /// <summary>式の先頭の、言語に固有の形 (Slang のラムダ式 <c>(int x) =&gt; x</c> など) を読む。</summary>
    /// <returns>読んだ式。その形でなければ <see langword="null"/> (位置を動かさない)。</returns>
    protected virtual ExpressionSyntax? TryParseLanguagePrimary() => null;

    /// <summary>if・while などの条件の、言語に固有の形 (Slang の <c>if (let x = optional)</c>) を読む。</summary>
    /// <returns>読んだ条件。その形でなければ <see langword="null"/> (位置を動かさない)。</returns>
    protected virtual ExpressionSyntax? TryParseLanguageCondition() => null;

    /// <summary>条件に書いた変数の宣言 (<c>if (float q = f(x))</c>) を解析する。</summary>
    /// <returns>解析した宣言。初期値を持つ宣言の形でなければ <see langword="null"/> (位置を動かさない)。</returns>
    protected ExpressionSyntax? TryParseConditionDeclaration()
    {
        int name = 0;

        // 名前が 2 つ以上続く並び (修飾子・型・変数) は、式には現れない。
        while (Peek(name).Kind == ShaderSyntaxKind.IdentifierToken
               && Peek(name + 1).Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.ColonColonToken)
        {
            name += Peek(name + 1).Kind == ShaderSyntaxKind.ColonColonToken ? 2 : 1;
        }

        if (Peek(name).Kind == ShaderSyntaxKind.IdentifierToken && Peek(name + 1).Kind == ShaderSyntaxKind.LessThanToken)
        {
            int depth = 0;

            do
            {
                name++;
                ShaderSyntaxKind kind = Peek(name).Kind;

                if (kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EndOfFileToken)
                {
                    return null;
                }

                depth += kind == ShaderSyntaxKind.LessThanToken ? 1 : kind == ShaderSyntaxKind.GreaterThanToken ? -1 : 0;
            }
            while (depth > 0);

            name++;
        }

        return name > 0 && Peek(name).Kind == ShaderSyntaxKind.IdentifierToken && Peek(name + 1).Kind == ShaderSyntaxKind.EqualsToken
            ? ParseConditionDeclaration()
            : null;
    }

    /// <summary>今の位置。トークン列 (プリプロセスの出力) の中の番号。言語に固有の形を先読みして、違えば戻すためにも使う。</summary>
    protected int Position
    {
        get => _index;
        set => _index = value;
    }

    /// <summary>構文木にせずに解析を省略したトークンの識別子を、名前を解析していない場所の名前として残す。</summary>
    /// <param name="tokens">解析を省略したトークン。</param>
    protected void MarkUnanalyzed(IEnumerable<ShaderSyntaxToken> tokens)
        => _unanalyzedIdentifiers.AddRange(tokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken));

    /// <summary>構文木にせずに解析を省略した宣言に現れた識別子。<see cref="ParseCompilationUnit"/> のあとで揃う。</summary>
    /// <remarks>
    /// <para>
    /// 報告せずに解析を省略した宣言のためにある。
    /// HLSL 2021 の <c>class</c> や <c>template</c> の明示的な特殊化は構文木にしないので、その名前はどこにも宣言されていないことになる。
    /// 呼び出しを「宣言されていない関数」と報告すると、正しいコードを誤りとして指摘することになる。
    /// </para>
    /// <para>
    /// 読み飛ばした <c>#if</c> の分岐と同じく、解析していない場所に現れた名前として扱う。
    /// 報告して解析を省略した宣言 (どのコンパイラと HLSL のバージョンでも使えない構文) では、ブロックの解析そのものが不完全になるので集めない。
    /// </para>
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> UnanalyzedIdentifiers => [.. _unanalyzedIdentifiers];

    private readonly List<ShaderSyntaxToken> _unanalyzedIdentifiers = [];

    protected ShaderSyntaxToken Current => Peek(0);


    protected bool AtEnd => _index >= _tokens.Length || Current.Kind == ShaderSyntaxKind.EndOfFileToken;

    /// <summary>ファイル全体を解析する。</summary>
    /// <param name="diagnostics">解析中に検出した構文エラー。</param>
    /// <returns>構文木の根。</returns>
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
            OperandTypes = _operandTypes.ToImmutable(),
        };
    }

    // --------------------------------------------------------------------
    // 宣言
    // --------------------------------------------------------------------

    /// <summary>トップレベルまたはブロック内の宣言を 1 つ解析する。</summary>
    /// <returns>解析した宣言。</returns>
    /// <remarks>
    /// 文法:
    /// <c>Declaration := Attribute* Modifier* (StructDeclaration | LanguageDeclaration | Typedef | FunctionOrVariable)</c>
    /// </remarks>
    protected DeclarationSyntax ParseDeclaration()
    {
        if (Current.Kind == ShaderSyntaxKind.SemicolonToken)
        {
            // 余分なセミコロン。誤りではないので、報告せずに読み飛ばす。
            return new IncompleteDeclarationSyntax([Advance()]);
        }

        ImmutableArray<AttributeSyntax> attributes = ParseAttributes();
        DeclarationSyntax declaration = ParseDeclaration(ref attributes);

        if (!attributes.IsEmpty && declaration is not FunctionDeclarationSyntax)
        {
            declaration.LeadingAttributes = attributes;
        }

        return declaration;
    }

    private DeclarationSyntax ParseDeclaration(ref ImmutableArray<AttributeSyntax> attributes)
    {
        // enum は DXC 2017 から使える。どのコンパイラと HLSL のバージョンでも使えなければ、報告して読み飛ばす (FXC / DXC 2016)。
        if (CurrentTextIs("enum") && !IsElaboratedEnum())
        {
            return AcceptsEnums
                ? ParseEnum(attributes)
                : ParseUnsupportedTypeDeclaration(endsWithSemicolon: true, report: true);
        }

        // template は DXC 2021 から使える。どのコンパイラと HLSL のバージョンでも使えなければ、報告して読み飛ばす。
        // 使えるのに型引数の並びを読めない形 (既定値の中の >>) は、報告せずに読み飛ばす。
        if (CurrentTextIs("template"))
        {
            if (ChecksTemplateSyntax)
            {
                CheckTemplateSpecifiers(attributes);
            }

            return AcceptsTemplates && TryParseTemplate() is { } template
                ? template
                : ParseUnsupportedTypeDeclaration(endsWithSemicolon: false, report: !AcceptsTemplates);
        }

        if (CurrentTextIs("typedef"))
        {
            // typedef struct { … } S; は、構造体の中の ; で typedef を終えないよう、構造体として読む。
            if (IsTypedefOfEnumBody())
            {
                ShaderSyntaxToken typedefKeyword = Advance();
                return AcceptsEnums ? ParseEnum(attributes, typedefKeyword) : ParseUnsupportedTypeDeclaration(endsWithSemicolon: true, report: true);
            }

            return IsTypedefOfStructBody() ? ParseTypedefOfStruct()
                : ParseTypedef();
        }

        if (IsStaticAssert())
        {
            return ParseStaticAssert();
        }

        if (TryParseLanguageDeclaration(ref attributes) is { } languageDeclaration)
        {
            return languageDeclaration;
        }

        RecordUsingAlias();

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
        if (!modifiers.IsEmpty && AcceptsEnums && CurrentTextIs("enum") && !IsElaboratedEnum())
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
            // struct B b; と struct S F() { … } は、struct を型の前の修飾子として、変数か関数として読む (HLSL)。
            return IsTypePrefixModifier(Current.Text) && IsElaboratedTypeSpecifier()
                ? ParseFunctionOrVariable(attributes, modifiers)
                : ParseStruct(modifiers);
        }

        return ParseFunctionOrVariable(attributes, modifiers);
    }

    /// <summary>今の位置の <c>struct</c> が、構造体の定義でなく型の名前の前に付いたもの (<c>struct B b;</c>・<c>struct Box&lt;float&gt; b;</c>) かを判定する。</summary>
    /// <returns>名前 (と型引数) の後ろに識別子が続くなら <see langword="true"/>。</returns>
    private bool IsElaboratedTypeSpecifier()
    {
        if (Peek(1).Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return false;
        }

        int offset = 2;

        if (Peek(offset).Kind == ShaderSyntaxKind.LessThanToken)
        {
            int depth = 0;

            do
            {
                depth += Peek(offset).Kind switch
                {
                    ShaderSyntaxKind.LessThanToken => 1,
                    ShaderSyntaxKind.GreaterThanToken => -1,
                    ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                    _ => 0,
                };
                offset++;
            }
            while (depth > 0 && offset < 64 && Peek(offset).Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EndOfFileToken));
        }

        // struct static P { … } は、構造体の定義の誤りである。
        return Peek(offset).Kind == ShaderSyntaxKind.IdentifierToken && Peek(offset + 1).Kind != ShaderSyntaxKind.OpenBraceToken;
    }

    /// <summary>今の位置が、本体を持つ構造体の typedef (<c>typedef struct { … } S;</c>・<c>typedef struct Foo { … } S;</c>) かを判定する。</summary>
    /// <returns>そうなら <see langword="true"/>。</returns>
    private bool IsTypedefOfStructBody()
    {
        int offset = PeekTextIs(1, "const") ? 2 : 1;

        return (PeekTextIs(offset, "struct") || PeekTextIs(offset, "class") || PeekTextIs(offset, "interface"))
            && (Peek(offset + 1).Kind == ShaderSyntaxKind.OpenBraceToken
                || (Peek(offset + 1).Kind == ShaderSyntaxKind.IdentifierToken && Peek(offset + 2).Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken));
    }

    private StructDeclarationSyntax ParseTypedefOfStruct()
    {
        ShaderSyntaxToken keyword = Advance();
        return ParseStruct(CurrentTextIs("const") ? [Advance()] : [], typedefKeyword: keyword);
    }

    /// <summary>今の位置が、列挙子を持つ列挙型の typedef (<c>typedef enum { … } E;</c>) かを判定する。</summary>
    private bool IsTypedefOfEnumBody()
    {
        int offset = !PeekTextIs(1, "enum") ? 0 : PeekTextIs(2, "class") || PeekTextIs(2, "struct") ? 3 : 2;

        return offset > 0
            && (Peek(offset).Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken
                || (Peek(offset).Kind == ShaderSyntaxKind.IdentifierToken && Peek(offset + 1).Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken));
    }

    /// <summary>今の位置が <c>_Static_assert(...)</c> / <c>static_assert(...)</c> かを判定する。</summary>
    /// <returns>そうなら <see langword="true"/>。</returns>
    private bool IsStaticAssert()
        => (CurrentTextIs("_Static_assert") || CurrentTextIs("static_assert"))
           && Peek(1).Kind == ShaderSyntaxKind.OpenParenToken;

    /// <summary>コンパイル時の表明 (<c>_Static_assert(式, "文")</c>) を読み飛ばす。</summary>
    /// <returns>解析を省略した宣言。</returns>
    /// <remarks>
    /// <para>
    /// DXC は C11 の <c>_Static_assert</c> を受け付け、HLSL 2021 では <c>static_assert</c> も使える。
    /// Unreal Engine のシェーダーは <c>HLSL_STATIC_ASSERT</c> マクロを通して、DXC のときにこれを書く
    /// (<c>Shared/HLSLStaticAssert.h</c>)。読めずにいると、関数の外の表明が構文エラー (CF0001) になっていた。
    /// </para>
    /// <para>
    /// 式は評価しない。何も宣言しないので、名前の引き方にも関わらない。
    /// </para>
    /// </remarks>
    private IncompleteDeclarationSyntax ParseStaticAssert()
    {
        ImmutableArray<ShaderSyntaxToken>.Builder skipped = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        skipped.Add(Advance());

        int depth = 0;
        ImmutableArray<(int Start, int Length, ExpressionSyntax Expression)>.Builder operands = ImmutableArray.CreateBuilder<(int, int, ExpressionSyntax)>();

        while (!AtEnd)
        {
            // 式の型 (is_same<float, __decltype(x)>)。
            if (Current.Kind == ShaderSyntaxKind.OpenParenToken && TakesTypeOperand(skipped[^1].Text))
            {
                (ShaderSyntaxToken open, ExpressionSyntax operand, ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxToken close) = ParseTypeOperand();
                skipped.Add(open);
                skipped.AddRange(tokens);
                skipped.Add(close);
                operands.Add((skipped.Count - tokens.Length - 1, tokens.Length, operand));
                continue;
            }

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
        return new IncompleteDeclarationSyntax(skipped.ToImmutable()) { TypeOperands = operands.ToImmutable() };
    }

    /// <summary>修飾子の並びを読み取る。</summary>
    /// <returns>修飾子のトークン。</returns>
    protected ImmutableArray<ShaderSyntaxToken> ParseModifiers()
    {
        ImmutableArray<ShaderSyntaxToken>.Builder modifiers = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (true)
        {
            // unsigned は型の一部である (HLSL の unsigned int は uint)。型名と一緒に型として読む (ParseType)。
            // DXC は、unsigned の後ろに static などの宣言の修飾子を書くことも受け付ける。
            if (Current.Text == "unsigned" && IsTypePrefixModifier(Current.Text) && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken
                && (!IsDeclarationModifier(Peek(1).Text) || IsTypePrefixModifier(Peek(1).Text)))
            {
                break;
            }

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

    /// <summary>解析できない宣言を、不完全な宣言ノードとして保持する。</summary>
    /// <param name="endsWithSemicolon">型宣言は波括弧の後ろに宣言子が続きうるため真。関数本体で終われる template 宣言では偽。</param>
    /// <param name="report">対象のコンパイラと HLSL バージョンで使用できない構文を HL0003 として報告するか。</param>
    /// <remarks>解析されなかった名前を保持し、不完全な宣言の不在を根拠とした誤報告を防ぐ。</remarks>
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

    /// <summary>関数宣言か変数宣言かを判別して解析する。</summary>
    /// <param name="attributes">先に読み取った属性。</param>
    /// <param name="modifiers">先に読み取った修飾子。</param>
    /// <returns>解析した宣言。</returns>
    /// <remarks>型と名前を読んだあとの記号で判別する。開き括弧が続けば関数、それ以外なら変数である。</remarks>
    private DeclarationSyntax ParseFunctionOrVariable(
        ImmutableArray<AttributeSyntax> attributes,
        ImmutableArray<ShaderSyntaxToken> modifiers)
    {
        if (Current.Kind != ShaderSyntaxKind.IdentifierToken && !IsGlobalTypeName(0))
        {
            return RecoverDeclaration(DescribeExpected("型名"));
        }

        TypeSyntax type = ParseType();

        // 型の後ろの二重角括弧の属性 (DXC の __builtin_LinAlgMatrix [[__LinAlgMatrix_Attributes(5, 4, 4, 0, 1)]] m)。読み飛ばす。
        while (Current.Kind == ShaderSyntaxKind.OpenBracketToken && Peek(1).Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            SkipDoubleBracketAnnotation();
        }

        // operator による演算子の多重定義 (S operator+(S other) { ... }) は DXC 2021 から使える。
        if (CurrentTextIs("operator"))
        {
            return AcceptsOperatorOverloading
                ? ParseOperatorFunction(attributes, modifiers, type)
                : ParseUnsupportedTypeDeclaration(endsWithSemicolon: false, report: true);
        }

        // GLSL の名前の無い宣言 (layout(binding = 0, offset = 4) uniform atomic_uint;)。型の無い宣言と同じく読む。
        if (Current.Kind == ShaderSyntaxKind.SemicolonToken && AcceptsOmittedName(type.NameToken.Text) && type.ArrayRanks.IsEmpty)
        {
            return new IncompleteDeclarationSyntax([.. modifiers, .. type.ModifierTokens, type.NameToken, Advance()]);
        }

        // 名前の無いビットフィールド (int : 4;)。後ろのメンバーを次の単位から詰めるために書く。
        if (AcceptsBitfields && Current.Kind == ShaderSyntaxKind.ColonToken)
        {
            ImmutableArray<ShaderSyntaxToken>.Builder padding = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
            padding.AddRange(modifiers);
            padding.AddRange(type.ModifierTokens);
            padding.Add(type.NameToken);

            while (!AtEnd && Current.Kind != ShaderSyntaxKind.SemicolonToken)
            {
                padding.Add(Advance());
            }

            padding.Add(Expect(ShaderSyntaxKind.SemicolonToken, "';'"));
            return new IncompleteDeclarationSyntax(padding.ToImmutable());
        }

        if (!AcceptsDottedTypeNames && Current.Kind == ShaderSyntaxKind.ColonColonToken && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken && Peek(2).Kind == ShaderSyntaxKind.ColonColonToken)
        {
            _ = Advance();
        }

        if (Current.Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return RecoverDeclaration(DescribeExpected("宣言する名前"));
        }

        ShaderSyntaxToken name = Advance();
        _ = TryParseGenericParameters();

        // テンプレートの構造体の外でのメソッドの定義 (template <class T> C<T> C<T>::cast())。構造体の名前の型引数は読み飛ばす。
        if (AcceptsTemplates
            && Current.Kind == ShaderSyntaxKind.LessThanToken
            && FindTypeArgumentsEnd(ShaderSyntaxKind.ColonColonToken) is int ownerClose)
        {
            for (int i = 0; i <= ownerClose; i++)
            {
                _ = Advance();
            }
        }

        // 構造体の外でのメソッドの定義: uint Wave::GetIndex() { ... }
        // 修飾の後ろは関数名で、関数の宣言か、静的なメンバーの定義 (int S::count = 1;) になる。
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

            // 静的なメンバーの定義 (float4 S::data = 0.25f;)。新しい名前を宣言しないので、構文木にせずに解析を省略する。
            if (Current.Kind is ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBracketToken)
            {
                ImmutableArray<ShaderSyntaxToken>.Builder definition = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
                definition.AddRange(qualifiers);
                definition.Add(name);

                while (!AtEnd && Current.Kind != ShaderSyntaxKind.SemicolonToken)
                {
                    definition.Add(Advance());
                }

                MarkUnanalyzed(definition);
                definition.Add(Expect(ShaderSyntaxKind.SemicolonToken, "';'"));
                return new IncompleteDeclarationSyntax(definition.ToImmutable());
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

    /// <summary>関数宣言の残りの部分を解析する。</summary>
    /// <param name="attributes">属性。</param>
    /// <param name="modifiers">修飾子。</param>
    /// <param name="returnType">戻り値の型。</param>
    /// <param name="name">関数名。</param>
    /// <param name="qualifiers">構造体の外でのメソッドの定義なら、関数名の前の修飾 (<c>Wave</c> と <c>::</c>)。</param>
    /// <param name="operatorTokens">演算子の多重定義なら、<c>operator</c> に続く記号。</param>
    /// <param name="specializationTokens">明示的な特殊化なら、関数名に付く型引数 (山括弧を含む)。</param>
    /// <returns>解析した宣言。</returns>
    /// <remarks>
    /// 文法:
    /// <c>Function := Type (Identifier '::')* Identifier '(' ParameterList ')' Semantic* (Block | ';')</c>
    /// </remarks>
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

            // 型の無い ... (C の可変長引数)。テンプレートのパック (Rest... Others) は型の後ろに書く。
            if (AcceptsTemplates && IsEllipsis(0))
            {
                ReportError("可変長引数 (...) は使用できません。");
            }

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

        // 仮引数の後ろに書いた配列の次元 (DXC のライブラリの、配列を返す関数 int getA() [2])。戻り値の型の配列にする。
        if (AcceptsArrayReturnSuffix && Current.Kind == ShaderSyntaxKind.OpenBracketToken && Peek(1).Kind != ShaderSyntaxKind.OpenBracketToken)
        {
            returnType = returnType.WithArrayRanks(ParseArrayRanks());
        }

        // const のメソッド (HLSL 202x の int get() const)。const を重ねて書いても (const const) DXC は警告にするだけである。
        int constCount = 0;

        while (AcceptsTemplates && PeekTextIs(constCount, "const"))
        {
            constCount++;
        }

        bool isConstMethod = constCount > 0
                             && Peek(constCount).Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.ColonToken;

        for (int i = 0; isConstMethod && i < constCount; i++)
        {
            _ = Advance();
        }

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
                IsConstMethod = isConstMethod,
            };
        }

        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");
        return new FunctionDeclarationSyntax(
            attributes, modifiers, returnType, name, openParen,
            parameters.ToImmutable(), closeParen, semantics, null, semicolon, qualifiers, operatorTokens, specializationTokens)
        {
            IsConstMethod = isConstMethod,
            GenericParameterTokens = genericParameters,
        };
    }

    /// <summary>HLSL 2021 の演算子の多重定義 (<c>Complex operator+(Complex other) { ... }</c>) を関数として解析する。</summary>
    /// <param name="attributes">属性。</param>
    /// <param name="modifiers">修飾子。</param>
    /// <param name="returnType">戻り値の型。</param>
    /// <returns>解析した宣言。</returns>
    /// <remarks>
    /// 記号は 1 トークンが基本で、<c>operator[]</c> と <c>operator()</c> と Slang の <c>operator?:</c> だけが 2 トークンになる。
    /// <c>operator()</c> の後ろにはもう 1 組の括弧 (仮引数) が続く。
    /// </remarks>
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

    /// <summary>関数の仮引数を 1 つ解析する。</summary>
    /// <returns>解析した仮引数。</returns>
    protected ParameterSyntax ParseParameter()
    {
        // 仮引数の属性 (ワークグラフの [MaxRecords(2)] NodeOutput<T> output)。
        ImmutableArray<AttributeSyntax> attributes = Current.Kind == ShaderSyntaxKind.OpenBracketToken ? ParseAttributes() : [];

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

        // 型の後ろの二重角括弧の属性 (DXC の __builtin_LinAlgMatrix [[__LinAlgMatrix_Attributes(…)]] m)。読み飛ばす。
        while (Current.Kind == ShaderSyntaxKind.OpenBracketToken && Peek(1).Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            SkipDoubleBracketAnnotation();
        }

        // 可変長テンプレートの仮引数のパック (HLSL 202x の Rest... Others)。
        bool pack = AcceptsTemplates && IsEllipsis(0);

        if (pack)
        {
            CheckExpansion(type.DescendantTokens());
            _packs.Add(Peek(3).Text);
        }


        if (pack)
        {
            _ = Advance();
            _ = Advance();
            _ = Advance();
        }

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

        return new ParameterSyntax(modifiers, type, name, arrayRanks, semantics, equals, defaultValue) { IsPack = pack, Attributes = attributes };
    }

    /// <summary>変数宣言の残りの部分を解析する。</summary>
    /// <param name="modifiers">修飾子。</param>
    /// <param name="type">型。</param>
    /// <param name="firstName">最初の変数名。</param>
    /// <returns>解析した宣言。</returns>
    /// <remarks>文法: <c>Variable := Type Declarator (',' Declarator)* ';'</c> </remarks>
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

    /// <summary>変数名より後の、配列・セマンティクス・初期化子を解析する。</summary>
    /// <param name="name">変数名。</param>
    /// <returns>解析した宣言子。</returns>
    protected VariableDeclaratorSyntax ParseDeclaratorRest(ShaderSyntaxToken name)
    {
        ImmutableArray<ShaderSyntaxToken> arrayRanks = ParseArrayRanks();
        ShaderSyntaxToken? bitfieldWidth = Current.Kind == ShaderSyntaxKind.ColonToken && Peek(1).Kind == ShaderSyntaxKind.NumericLiteralToken ? Peek(1) : null;
        ImmutableArray<SemanticSyntax> semantics = ParseSemantics();

        // effect の構文の注釈 (Texture2D t < string Name = "t"; int Size = 3; > ;)。中は宣言の並びで、> で始まる所で閉じる。
        // 宣言の中に > を書ける (< bool foo = 1 > 2; >) ので、; までを 1 つの宣言として読み飛ばす。
        if (AcceptsEffectAnnotations && Current.Kind == ShaderSyntaxKind.LessThanToken)
        {
            ReportEffectSyntax(Current, "effect の注釈 (< … >)");
            _ = Advance();

            while (!AtEnd && Current.Kind != ShaderSyntaxKind.GreaterThanToken)
            {
                while (!AtEnd && Current.Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken))
                {
                    _ = Advance();
                }

                if (Current.Kind != ShaderSyntaxKind.SemicolonToken)
                {
                    break;
                }

                _ = Advance();
            }

            _ = Expect(ShaderSyntaxKind.GreaterThanToken, "'>'");
        }

        ShaderSyntaxToken? equals = null;
        ExpressionSyntax? initializer = null;
        bool hasSamplerState = false;

        if (Current.Kind == ShaderSyntaxKind.EqualsToken)
        {
            equals = Advance();

            // sampler_state { ... } は値ではなくサンプラ状態の指定である。名前として読むと、宣言されていない名前 (CF0310) になる。
            if (Current.Text == "sampler_state" && Peek(1).Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                ReportEffectSyntax(Advance(), "sampler_state");
                hasSamplerState = true;
            }
            else
            {
                initializer = ParseInitializer();
            }
        }

        // sampler_state { ... } のようなサンプラ状態の指定。
        // 中身は Cg 時代の記法であり構文木にする価値が無いため、括弧ごと読み飛ばす。
        ShaderSyntaxToken? brace = null;

        if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
        {
            // 名前 = 値 の並びは、効果 (effect) の構文の状態の指定である。FXC も DXC も読み飛ばす。
            bool isStateBlock = Peek(1).Kind == ShaderSyntaxKind.CloseBraceToken || (Peek(1).Kind == ShaderSyntaxKind.IdentifierToken && Peek(2).Kind == ShaderSyntaxKind.EqualsToken);
            brace = isStateBlock ? null : Current;

            if (isStateBlock && !hasSamplerState)
            {
                ReportEffectSyntax(Current, "effect の状態の指定 ({ … })");
            }

            SkipBalancedBraces();
        }

        return new VariableDeclaratorSyntax(name, arrayRanks, semantics, equals, initializer) { BraceInitializerToken = brace, BitfieldWidth = bitfieldWidth };
    }

    /// <summary>初期化子を解析する。</summary>
    /// <returns>解析した式。</returns>
    protected ExpressionSyntax ParseInitializer()
        => Current.Kind == ShaderSyntaxKind.OpenBraceToken ? ParseInitializerList() : ParseExpression();

    /// <summary>波括弧による初期化子を解析する。</summary>
    /// <returns>解析した式。</returns>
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

    /// <summary><c>template</c> の宣言を読む (HLSL 2021)。</summary>
    /// <returns>読んだ宣言。この形では読めない場合は <see langword="null"/> で、何も読み進めない。</returns>
    /// <remarks>
    /// <para>
    /// 文法: <c>template '&lt;' TemplateParameter (',' TemplateParameter)* '&gt;' Declaration</c>。
    /// 型引数の並びは名前だけを読み、続く関数か構造体はふつうの宣言として読む。
    /// </para>
    /// <para>
    /// 明示的な特殊化 (<c>template&lt;&gt; float Twice&lt;float&gt;(float x)</c>) は読まない。
    /// 関数名の後ろに型引数が付く形を関数の宣言が持たないためで、今までどおり読み飛ばす。
    /// </para>
    /// </remarks>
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

        HashSet<string> outerPacks = _packs;
        _packs = [.. _packs, .. parameters.Where((t, i) => i >= 3 && t.Kind == ShaderSyntaxKind.IdentifierToken && parameters[i - 1].Kind == ShaderSyntaxKind.DotToken).Select(t => t.Text)];

        // 構造体の中で自分の名前を型引数付きで書ける (enum { value = Ackermann<M - 1, N>::value })。中を読む前に覚える。
        if ((CurrentTextIs("struct") || CurrentTextIs("class")) && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            _templateNames.Add(Peek(1).Text);
        }
        else if (NameOfFunctionAhead() is { } function)
        {
            // 関数も、本体の中で自分の名前を型引数付きで呼び出せる (f<N - 1>())。
            _templateNames.Add(function);
        }

        DeclarationSyntax declaration = ParseDeclaration();
        _packs = outerPacks;

        switch (declaration)
        {
            case FunctionDeclarationSyntax { Name: var name }:
                _templateNames.Add(name);
                break;

            case StructDeclarationSyntax structure:
                _templateNames.Add(structure.Name);
                break;
        }

        return new TemplateDeclarationSyntax(keyword, openAngle, parameters.ToImmutable(), closeAngle, declaration);
    }

    /// <summary><c>template</c> の前に書いた属性と、明示的なインスタンス化 (<c>template void f&lt;float&gt;(float a);</c>) に書いた属性と <c>static</c> を報告する。</summary>
    private void CheckTemplateSpecifiers(ImmutableArray<AttributeSyntax> attributes)
    {
        if (!attributes.IsEmpty)
        {
            ReportErrorAt(attributes[0].NameToken, "template の前に属性は書けません。template<…> の後ろに書いてください。");
        }
        else if (Peek(1).Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            ReportErrorAt(Peek(1), "テンプレートの明示的なインスタンス化に、属性は書けません。");
        }
        else if (PeekTextIs(1, "static"))
        {
            ReportErrorAt(Peek(1), "テンプレートの明示的なインスタンス化に、static は書けません。");
        }
    }

    /// <summary>展開できる、可変長のテンプレートの引数と仮引数の名前。</summary>
    private HashSet<string> _packs = new(StringComparer.Ordinal);

    /// <summary><c>...</c> で展開する式と型引数に、可変長の引数が含まれるかを検査する。</summary>
    private void CheckExpansion(IEnumerable<ShaderSyntaxToken> pattern)
    {
        if (ChecksTemplateSyntax && !pattern.Any(t => _packs.Contains(t.Text)))
        {
            ReportError("'...' で展開できるのは、可変長のテンプレートの引数を含む式と型だけです。");
        }
    }

    /// <summary>今の位置から始まる関数の宣言の名前。関数の宣言でない場合は <see langword="null"/>。</summary>
    private string? NameOfFunctionAhead()
    {
        for (int offset = 0; ; offset++)
        {
            switch (Peek(offset).Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    return offset > 0 && Peek(offset - 1).Kind == ShaderSyntaxKind.IdentifierToken ? Peek(offset - 1).Text : null;

                case ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken
                    or ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.EndOfFileToken:
                    return null;
            }
        }
    }

    /// <summary>ここまでに template として宣言した関数と構造体の名前。</summary>
    /// <remarks>
    /// 名前の後ろの <c>&lt;</c> を型引数の始まりと読むのは、template の名前のときだけにする。
    /// <c>a &lt; b, c &gt; (d)</c> は、<c>a</c> が template なら呼び出し、そうでなければ比較の並びである。
    /// C++ と同じく、名前の宣言を知らないと決められない。
    /// Unreal Engine の VirtualShadowMapDebug.usf の <c>or(OutputPixel &lt; BorderWidth, OutputPixel &gt;(…))</c> を呼び出しと読み、
    /// 引数の個数を誤って報告していた (CF0402)。
    /// </remarks>
    private readonly HashSet<string> _templateNames = new(StringComparer.Ordinal);

    /// <summary>列挙子を、<c>enum class</c> と書かなくても型の名前で修飾しないと書けないか (Slang は <c>[UnscopedEnum]</c> を付けなければそう)。</summary>
    protected virtual bool EnumMembersNeedQualificationByDefault => false;

    /// <summary><c>enum</c> の宣言を読む (HLSL 2021)。</summary>
    /// <param name="attributes">宣言の前の属性。</param>
    /// <param name="typedefKeyword">列挙型の typedef (<c>typedef enum { … } E;</c>) の <c>typedef</c>。閉じ波括弧の後ろの名前を、型の別名として解析する。</param>
    /// <returns>読んだ宣言。</returns>
    /// <remarks>
    /// 文法: <c>enum [class|struct] Name [: Type] { A [= 式], ... } ;</c>。
    /// 列挙子の値の式は定数の式で、カンマで区切るので代入の式 (カンマ演算子を含まない) として読む。
    /// </remarks>
    private EnumDeclarationSyntax ParseEnum(ImmutableArray<AttributeSyntax> attributes, ShaderSyntaxToken? typedefKeyword = null)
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
        ImmutableArray<ShaderNodeOrTokenEntry> declarators = [];
        ImmutableArray<ShaderSyntaxToken> aliases = [];
        string? element = null;

        if (typedefKeyword is not null && AcceptsTypedefDeclarators)
        {
            (aliases, element) = ParseBodyAliases(ref name);
        }
        else if (!AllowsOmittedTypeSemicolon)
        {
            declarators = ParseTypeDeclarators();
        }

        ShaderSyntaxToken semicolon = ExpectTypeSemicolon();

        return new EnumDeclarationSyntax(keyword, scope, name, baseType.ToImmutable(), openBrace, members.ToImmutable(), closeBrace, semicolon)
        {
            // 名前の無い enum の列挙子は、修飾する名前が無いので、そのまま書ける。
            Declarators = declarators,
            AliasTokens = aliases,
            NameOverride = element,
            QualifiedByDefault = EnumMembersNeedQualificationByDefault && name is not null && !attributes.Any(a => a.Name == "UnscopedEnum"),
        };
    }

    /// <summary>構造体宣言を解析する。</summary>
    /// <param name="modifiers">キーワードの前の修飾子。</param>
    /// <param name="typedefKeyword">構造体の typedef (<c>typedef struct { … } S;</c>) なら、<c>typedef</c>。閉じ波括弧の後ろの名前を、変数でなく型の別名として読む。</param>
    /// <returns>解析した宣言。</returns>
    /// <remarks>
    /// 文法: <c>Struct := 'struct' Identifier? '{' Declaration* '}' Declarator* ';'</c>
    /// 無名構造体と、宣言に続けて変数を宣言する形の両方に対応する。
    /// 名前の無い構造体の typedef で別名が 1 つなら、別名を構造体の名前にする。
    /// </remarks>
    private StructDeclarationSyntax ParseStruct(ImmutableArray<ShaderSyntaxToken> modifiers, ShaderSyntaxToken? typedefKeyword = null)
    {
        ShaderSyntaxToken keyword = Advance();

        // 構造体に付ける属性 (struct [raypayload] RayPayload)。
        ImmutableArray<AttributeSyntax> attributes = Current.Kind == ShaderSyntaxKind.OpenBracketToken ? ParseAttributes() : [];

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
        ImmutableArray<TypeSyntax>.Builder baseTypes = ImmutableArray.CreateBuilder<TypeSyntax>();

        if (Current.Kind == ShaderSyntaxKind.ColonToken)
        {
            colon = Advance();

            if (IsBaseType(0))
            {
                baseTypes.Add(ParseType());
            }

            while (AcceptsMultipleBaseTypes && Current.Kind == ShaderSyntaxKind.CommaToken && IsBaseType(1))
            {
                _ = Advance();
                baseTypes.Add(ParseType());
            }
        }

        bool IsBaseType(int offset) => Peek(offset).Kind == ShaderSyntaxKind.IdentifierToken || IsGlobalTypeName(offset);

        if (keyword.Text == "interface" && name is not null)
        {
            _interfaceNames.Add(name.Text);
        }

        // フィールドを持つのは構造体だけなので、インターフェイスより構造体を優先して継承元とする。
        TypeSyntax? baseType = (InheritsFromFirstStruct ? baseTypes.FirstOrDefault(t => !_interfaceNames.Contains(t.NameToken.Text)) : null) ?? baseTypes.FirstOrDefault();

        SkipDeclarationSuffix();

        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<DeclarationSyntax> members = ParseMemberDeclarations();
        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");

        if (typedefKeyword is not null)
        {
            return FinishTypedefOfStruct(typedefKeyword, keyword, name, openBrace, members, closeBrace, colon, baseTypes.ToImmutable(), baseType, specialization.ToImmutable(), modifiers);
        }

        ImmutableArray<ShaderNodeOrTokenEntry> declarators = ParseTypeDeclarators();

        ShaderSyntaxToken semicolon = declarators.Length > 0
            ? Expect(ShaderSyntaxKind.SemicolonToken, "';'")
            : ExpectTypeSemicolon();

        return new StructDeclarationSyntax(
            keyword, name, openBrace, members, closeBrace, declarators, semicolon, colon, baseType,
            specialization.ToImmutable())
        {
            BaseTypes = baseTypes.ToImmutable(),
            Attributes = attributes,
            Modifiers = modifiers,
            GenericParameterTokens = genericParameters,
        };
    }

    /// <summary>今の位置が、型の名前の前に付けた <c>enum</c> (<c>enum Mode m;</c>) か。</summary>
    private bool IsElaboratedEnum()
        => IsTypePrefixModifier("enum")
           && Peek(1) is { Kind: ShaderSyntaxKind.IdentifierToken, Text: not ("class" or "struct") }
           && Peek(2).Kind == ShaderSyntaxKind.IdentifierToken;

    /// <summary>構造体と列挙型の閉じ波括弧の後ろの、変数の宣言 (<c>struct Light { … } g_light;</c>) を読む。</summary>
    private ImmutableArray<ShaderNodeOrTokenEntry> ParseTypeDeclarators()
    {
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

        return declarators.ToImmutable();
    }

    /// <summary>構造体の typedef の、閉じ波括弧の後ろの別名と <c>;</c> を読み、構造体の宣言を作る。</summary>
    /// <returns>構造体の宣言。名前の無い構造体で別名が 1 つなら、別名を名前にする。</returns>
    /// <remarks>
    /// 名前のある構造体の別名 (<c>typedef struct Foo { … } S;</c>) は、型の別名として覚える。
    /// 配列の別名 (<c>typedef struct { … } T[3];</c>) と、名前の無い構造体の 2 つ目からの別名は型として扱えないので、名前を解析していない場所の名前として残す。
    /// </remarks>
    private StructDeclarationSyntax FinishTypedefOfStruct(
        ShaderSyntaxToken typedefKeyword,
        ShaderSyntaxToken keyword,
        ShaderSyntaxToken? name,
        ShaderSyntaxToken openBrace,
        ImmutableArray<DeclarationSyntax> members,
        ShaderSyntaxToken closeBrace,
        ShaderSyntaxToken? colon,
        ImmutableArray<TypeSyntax> baseTypes,
        TypeSyntax? baseType,
        ImmutableArray<ShaderSyntaxToken> specialization,
        ImmutableArray<ShaderSyntaxToken> modifiers)
    {
        if (AcceptsTypedefDeclarators)
        {
            (ImmutableArray<ShaderSyntaxToken> aliases, string? element) = ParseBodyAliases(ref name);

            return new StructDeclarationSyntax(keyword, name, openBrace, members, closeBrace, [], Expect(ShaderSyntaxKind.SemicolonToken, "';'"), colon, baseType, specialization)
            {
                BaseTypes = baseTypes,
                Modifiers = [typedefKeyword, .. modifiers],
                AliasTokens = aliases,
                NameOverride = element,
            };
        }

        if (name is null && Current.Kind == ShaderSyntaxKind.IdentifierToken && Peek(1).Kind == ShaderSyntaxKind.SemicolonToken)
        {
            name = Advance();
        }

        ImmutableArray<ShaderSyntaxToken>.Builder rest = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (!AtEnd && Current.Kind != ShaderSyntaxKind.SemicolonToken)
        {
            if (name is not null
                && Current.Kind == ShaderSyntaxKind.IdentifierToken
                && Peek(1).Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CommaToken
                && (rest.Count == 0 || rest[^1].Kind == ShaderSyntaxKind.CommaToken))
            {
                _typeAliases[Current.Text] = name.Text;
            }

            rest.Add(Advance());
        }

        MarkUnanalyzed(rest);
        ShaderSyntaxToken semicolon = Expect(ShaderSyntaxKind.SemicolonToken, "';'");

        return new StructDeclarationSyntax(keyword, name, openBrace, members, closeBrace, [], semicolon, colon, baseType, specialization)
        {
            Modifiers = [.. modifiers, typedefKeyword],
        };
    }

    /// <summary>本体を持つ構造体と列挙型の typedef の、閉じ波括弧の後ろの別名の並びを、<c>;</c> の前まで解析する。</summary>
    /// <param name="name">型の名前。存在しない場合は、配列でない最初の別名になる。</param>
    /// <returns>別名と、配列の別名だけを付けた名前のない型に使用する名前。</returns>
    private (ImmutableArray<ShaderSyntaxToken> Aliases, string? Element) ParseBodyAliases(ref ShaderSyntaxToken? name)
    {
        List<(ShaderSyntaxToken Alias, ImmutableArray<ShaderSyntaxToken> Ranks)> aliases = [];

        while (Current.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            aliases.Add((Advance(), ParseArrayRanks()));

            if (Current.Kind != ShaderSyntaxKind.CommaToken)
            {
                break;
            }

            Advance();
        }

        name ??= aliases.FirstOrDefault(a => a.Ranks.IsEmpty).Alias;
        string? element = name is null && aliases.Count > 0 ? $"{aliases[0].Alias.Text} の要素" : null;

        foreach ((ShaderSyntaxToken alias, ImmutableArray<ShaderSyntaxToken> ranks) in aliases)
        {
            if (alias.Text != name?.Text)
            {
                RecordAlias(alias.Text, name?.Text ?? element!, ranks, isKnown: true);
            }
        }

        return ([.. aliases.Select(a => a.Alias)], element);
    }

    /// <summary>波括弧の中の宣言を、閉じ波括弧 (含まない) まで読む。</summary>
    /// <returns>読んだ宣言。</returns>
    /// <remarks>言語にだけある宣言 (HLSL の <c>cbuffer</c> / <c>namespace</c>) の中身を読むためにある。</remarks>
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
            DeclarationSyntax member = ParseDeclaration();
            members.Add(member);

            if (member is IncompleteDeclarationSyntax { AccessorFunctions: { IsEmpty: false } accessors })
            {
                members.AddRange(accessors);
            }

            if (_index == positionBefore)
            {
                members.Add(new IncompleteDeclarationSyntax([Advance()]));
            }
        }

        return members.ToImmutable();
    }

    /// <summary>今の位置が、中の宣言を外側の宣言として読むブロック (Slang の <c>__transparent_block { … }</c>) の始まりか。</summary>
    /// <returns>始まりなら <see langword="true"/>。そのとき、ブロックの名前と <c>{</c> の 2 つのトークンを読む。</returns>
    protected virtual bool OpensTransparentBlock() => false;

    /// <summary>中の宣言を外側の宣言として読むブロックの、始まり (名前と <c>{</c>) か終わり (<c>}</c>) を読む。</summary>
    /// <param name="into">読んだトークンを、宣言の形にせずに入れる先。</param>
    /// <param name="open">開いているブロックの数。</param>
    /// <returns>読んだなら <see langword="true"/>。</returns>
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

    /// <summary>typedef に別名の名前が要るか (名前の無い typedef int; を構文の誤りにするか)。既定は <see langword="false"/> (C と同じく読み流す)。</summary>
    protected virtual bool RequiresTypedefName => false;

    /// <summary><c>typedef</c> を解析する。</summary>
    /// <returns>解析した宣言。</returns>
    /// <remarks>
    ///
    /// 別名を覚え、以降の型の記述では元の型の名前として扱う。
    /// <c>typedef float3 V3;</c> の後の <c>V3 v;</c> は <c>float3 v;</c> と同じ型であり、
    /// 型の分類も成分の数も <c>float3</c> として判定できる。
    /// 覚えるのは <c>typedef 型 別名;</c> の形と、<see cref="AcceptsTypedefDeclarators"/> の言語の配列だけにする。
    /// それ以外は、別名を型として扱わないだけで、今までどおり分からない型になる。
    ///
    /// </remarks>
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

        if (AcceptsTypedefDeclarators && target is not null && !target.NameToken.IsMissing
            && (!AllowsOmittedTypeSemicolon || Peek(1).Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBracketToken))
        {
            ParseTypedefDeclarators(target);
        }
        else if (target is not null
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

    /// <summary>解析するトークンの数。</summary>
    protected int TokenCount => _tokens.Length;

    /// <summary>位置を指定してトークンを取得する。</summary>
    protected ShaderSyntaxToken TokenAt(int index) => _tokens[index];

    /// <summary>今の位置が <c>using 名前 = 型;</c> か <c>typealias 名前 = 型;</c> の場合に、typedef と同じく別名を記録する。位置は進めない。</summary>
    /// <remarks>テンプレートの引数で決まる型・関数の型・参照の型は、別名に写せないため記録しない。</remarks>
    protected void RecordUsingAlias()
    {
        bool isTypealias = CurrentTextIs("typealias");

        if (!(isTypealias || CurrentTextIs("using")) || Peek(1).Kind != ShaderSyntaxKind.IdentifierToken || Peek(2).Kind != ShaderSyntaxKind.EqualsToken
            || Peek(3).Kind != ShaderSyntaxKind.IdentifierToken || PeekTextIs(3, "typename"))
        {
            return;
        }

        int length = 4;

        while (Peek(length).Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.CommaToken
               or ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.ColonColonToken)
        {
            length++;
        }

        if (Peek(length).Kind != ShaderSyntaxKind.SemicolonToken)
        {
            return;
        }

        int start = _index;
        string alias = Peek(1).Text;
        _index += 3;

        if (ParseType() is { NameToken.IsMissing: false } target && Current.Kind == ShaderSyntaxKind.SemicolonToken
            // 型引数は別名に写せない。
            && !(isTypealias && !target.TemplateArguments.IsEmpty && target.Name == target.NameToken.Text))
        {
            _typeAliases[alias] = target.Name;
        }

        _index = start;
    }

    /// <summary>typedef の別名の並び (<c>A[2], B</c>) を読み取り、元の型を記録する。</summary>
    /// <param name="target">別名を付ける型。</param>
    private void ParseTypedefDeclarators(TypeSyntax target)
    {
        while (Current.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            string alias = Advance().Text;
            ImmutableArray<ShaderSyntaxToken> ranks = [.. ParseArrayRanks(), .. target.ArrayRanks];

            if (Current.Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CommaToken))
            {
                return;
            }

            // template の型引数は別名に写せない。
            RecordAlias(alias, target.Name, ranks, isKnown: target.TemplateArguments.IsEmpty || target.Name != target.NameToken.Text);

            if (Current.Kind == ShaderSyntaxKind.SemicolonToken)
            {
                return;
            }

            Advance();
        }
    }

    private void RecordAlias(string alias, string target, ImmutableArray<ShaderSyntaxToken> ranks, bool isKnown)
    {
        if (ranks.IsEmpty)
        {
            _typeAliases[alias] = target;
            _arrayAliases.Remove(alias);
            return;
        }

        // #if の選択肢ごとに異なる別名は、どちらを指すか決まらない。
        bool known = isKnown
            && !_typeAliases.ContainsKey(alias)
            && (!_arrayAliases.TryGetValue(alias, out var earlier)
                || (earlier is { } same && same.Name == target && same.Ranks.Select(t => t.Text).SequenceEqual(ranks.Select(t => t.Text))));
        _arrayAliases[alias] = known ? (target, ranks) : null;
    }

    /// <summary>組み込み型か、組み込み型への typedef の別名かを判定する。</summary>
    /// <returns>確実に型なら <see langword="true"/>。</returns>
    private bool IsKnownTypeName(string name)
        => IsBuiltInTypeName(name)
           || (_typeAliases.TryGetValue(name, out string? target) && IsBuiltInTypeName(target))
           || (_arrayAliases.GetValueOrDefault(name) is { } array && IsBuiltInTypeName(array.Name));

    // --------------------------------------------------------------------
    // 型・セマンティクス・属性
    // --------------------------------------------------------------------

    /// <summary>型を解析する。</summary>
    /// <returns>解析した型。</returns>
    /// <remarks>
    /// 文法: <c>Type := (Identifier '::')* Identifier ('&lt;' Token* '&gt;')?</c>
    /// 名前空間の修飾に対応するのは、Unity のレイトレーシング関連のコードが
    /// <c>UnifiedRT::InstanceData</c> のような修飾名を使うためである。
    /// </remarks>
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

        if (IsGlobalTypeName(0))
        {
            modifiers.Add(Advance());
        }

        ShaderSyntaxToken name = Current.Kind == ShaderSyntaxKind.IdentifierToken
            ? Advance()
            : CreateMissingToken(ShaderSyntaxKind.IdentifierToken);

        ImmutableArray<ShaderSyntaxToken>.Builder qualifiers = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        // 組み込みの型は修飾に使用できないので、後ろの :: は宣言する名前の修飾である (float ::S::f())。
        while ((Current.Kind == ShaderSyntaxKind.ColonColonToken && (AcceptsDottedTypeNames || !IsBuiltInTypeName(name.Text)))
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

        ExpressionSyntax? operand = null;

        // 式の型 (__decltype(x))。
        if (Current.Kind == ShaderSyntaxKind.OpenParenToken && TakesTypeOperand(name.Text))
        {
            (openAngle, operand, ImmutableArray<ShaderSyntaxToken> operandTokens, closeAngle) = ParseTypeOperand();
            templateArguments.AddRange(operandTokens);
        }

        // 括弧で引数を取る型 (spirv_type(id = 30))。引数は型の引数として持つ (型の名前としては読まない)。
        else if (Current.Kind == ShaderSyntaxKind.OpenParenToken && TakesParenthesizedTypeArguments(name.Text))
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

                if (AcceptsTemplates && IsEllipsis(0))
                {
                    // sizeof...(Args) は、展開ではなく要素の数を求める。
                    if (templateArguments is not [.., { Text: "sizeof" }])
                    {
                        CheckExpansion(templateArguments.AsEnumerable().Reverse().TakeWhile(t => t.Kind != ShaderSyntaxKind.CommaToken));
                    }

                    templateArguments.Add(Advance());
                    templateArguments.Add(Advance());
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
        (string Name, ImmutableArray<ShaderSyntaxToken> Ranks)? aliasedArray = openAngle is null && qualifiers.Count == 0 && aliasOf is null
            ? _arrayAliases.GetValueOrDefault(name.Text)
            : null;

        ImmutableArray<ShaderSyntaxToken> arguments = templateArguments.ToImmutable();

        // 型引数を書いた型の中の型 (Slang の RWStructuredBuffer<float>.Handle、HLSL 2021 の hlsl::enable_if<B, T>::type)。
        ImmutableArray<ShaderSyntaxToken>.Builder nested = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (openAngle is not null
               && ((AcceptsDottedTypeNames && Current.Kind == ShaderSyntaxKind.DotToken) || (AcceptsTemplates && Current.Kind == ShaderSyntaxKind.ColonColonToken))
               && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            nested.Add(Advance());
            nested.Add(Advance());
        }

        // 配列を指すポインターの型 (Slang の int[4]* p)。
        ImmutableArray<ShaderSyntaxToken> pointee = AcceptsPointerTypes && Current.Kind == ShaderSyntaxKind.OpenBracketToken && Peek(OffsetAfterRanks(0)).Kind == ShaderSyntaxKind.AsteriskToken ? ParseArrayRanks() : [];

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

        // 型名の後ろの修飾子 (HLSL の float const x)。
        int trailing = 0;

        while (IsTrailingTypeModifier(Current.Text)
               && (Peek(1).Kind == ShaderSyntaxKind.IdentifierToken || (Current.Text == "const" && Peek(1).Kind == ShaderSyntaxKind.CloseParenToken)))
        {
            modifiers.Add(Advance());
            trailing++;
        }

        ImmutableArray<ShaderSyntaxToken> modifierTokens = modifiers.ToImmutable();

        // 型の後ろの二重角括弧の属性 (DXC の __builtin_LinAlgMatrix [[__LinAlgMatrix_Attributes(5, 4, 4, 0, 1)]] m)。
        ImmutableArray<ShaderSyntaxToken>.Builder annotation = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (AcceptsTemplates && Current.Kind == ShaderSyntaxKind.OpenBracketToken && Peek(1).Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            SkipDoubleBracketAnnotation(annotation);
        }

        TypeSyntax parsed = new(
            modifierTokens,
            name,
            qualifiers.ToImmutable(),
            openAngle,
            arguments,
            closeAngle,
            aliasOf ?? aliasedArray?.Name,
            GetCanonicalTypeName(modifierTokens, name, openAngle, arguments))
        {
            ArrayRanks = aliasedArray is { } array ? [.. arrayRanks, .. array.Ranks] : arrayRanks,
            AliasedRankCount = aliasedArray?.Ranks.Length ?? 0,
            PointerTokens = pointers.ToImmutable(),
            PointeeRanks = pointee,
            NestedTypeTokens = nested.ToImmutable(),
            Operand = operand,
            AnnotationTokens = annotation.ToImmutable(),
            TrailingModifierCount = trailing,
        };

        if (operand is not null)
        {
            _operandTypes.Add(parsed);
        }

        return parsed;
    }

    private readonly ImmutableArray<TypeSyntax>.Builder _operandTypes = ImmutableArray.CreateBuilder<TypeSyntax>();

    private (ShaderSyntaxToken Open, ExpressionSyntax Operand, ImmutableArray<ShaderSyntaxToken> Tokens, ShaderSyntaxToken Close) ParseTypeOperand()
    {
        ShaderSyntaxToken open = Advance();
        int start = _index;
        ExpressionSyntax operand = ParseCommaExpression();
        ImmutableArray<ShaderSyntaxToken> tokens = _tokens[start.._index];

        return (open, operand, tokens, Expect(ShaderSyntaxKind.CloseParenToken, "')'"));
    }

    /// <summary>指定した位置から続く角括弧の、後ろの位置。閉じていない場合は、ファイルの末尾かセミコロンの位置。</summary>
    private int OffsetAfterRanks(int offset)
    {
        for (int depth = 0; Peek(offset).Kind is not (ShaderSyntaxKind.EndOfFileToken or ShaderSyntaxKind.SemicolonToken); offset++)
        {
            if (depth == 0 && Peek(offset).Kind != ShaderSyntaxKind.OpenBracketToken)
            {
                break;
            }

            depth += Peek(offset).Kind switch { ShaderSyntaxKind.OpenBracketToken => 1, ShaderSyntaxKind.CloseBracketToken => -1, _ => 0 };
        }

        return offset;
    }

    /// <summary>配列の次元指定を読み取る。</summary>
    /// <returns>角括弧と大きさの式を含むトークン列。</returns>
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

    /// <summary>セマンティクスやレジスタ指定の並びを解析する。</summary>
    /// <returns>解析したセマンティクス。</returns>
    /// <remarks>
    /// コロンの後ろが数値なら、C のビットフィールド (<c>uint a : 8;</c>) を書いたものとして
    /// その数値の位置で報告する。HLSL にビットフィールドは無い。
    /// コロンをそのまま残すと、コロンを「余計なもの」として 1 行に 2 件報告することになり、
    /// しかも本当におかしい数値ではなく、正しい記法であるコロンを指してしまう。
    /// </remarks>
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

            if (RestrictsAnnotationArguments)
            {
                bool takesArguments = name.Text is "register" or "packoffset" or "read" or "write";

                if (Current.Kind == ShaderSyntaxKind.OpenParenToken && !takesArguments)
                {
                    ReportError($"注釈 '{name.Text}' には括弧を付けられません。括弧を伴う注釈は register・packoffset と、ペイロードのアクセス修飾子 (read・write) だけです。");
                }
                else if (Current.Kind != ShaderSyntaxKind.OpenParenToken && name.Text is "register" or "packoffset")
                {
                    ReportError($"'{name.Text}' の後ろには '(' が必要です。");
                }
            }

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

    /// <summary>属性の並びを解析する。</summary>
    /// <returns>解析した属性。</returns>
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

    /// <summary>二重角括弧の属性 (GLSL の <c>[[unroll]]</c>、<c>[[dependency_length(4)]]</c>) を読む。</summary>
    /// <returns>最初の属性。開き角括弧は外側の <c>[</c>、閉じ角括弧は外側の <c>]</c> にする。</returns>
    /// <remarks>
    /// <c>[[unroll, dependency_infinite]]</c> のように並べた 2 つ目からと、内側の角括弧は構文木に残さない (今までどおり読み飛ばす)。
    /// 残すのは、属性があること (要る拡張の検査) と最初の属性の値を見るためである。
    /// </remarks>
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

    /// <summary><c>[[vk::binding(0, 0)]]</c> のような二重角括弧の注釈を読み飛ばす。</summary>
    /// <remarks>
    /// <para>
    /// 報告しない。 この注釈が指示するのはレジスタやディスクリプタの割り当てで、
    /// この解析ツールはそれを検査しない
    /// (<c>docs/rules/README.md</c> の「報告しないもの」)。
    /// 読み飛ばしても、見送る検査は 1 つも無い。
    /// </para>
    /// <para>
    /// 読み飛ばさないと、後ろの宣言が丸ごと <c>CF0001</c> になる。
    /// <c>[[vk::binding(0, 0)]] Texture2D _Tex;</c> の <c>_Tex</c> が
    /// 宣言として拾われず、使っている場所が「宣言されていない」ことになっていた。
    /// </para>
    /// </remarks>
    private void SkipDoubleBracketAnnotation(ImmutableArray<ShaderSyntaxToken>.Builder? skipped = null)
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

            ShaderSyntaxToken token = Advance();
            skipped?.Add(token);
        }
        while (!AtEnd && depth > 0);
    }

    // --------------------------------------------------------------------
    // 文
    // --------------------------------------------------------------------

    /// <summary>波括弧で囲まれた文の並びを解析する。</summary>
    /// <returns>解析したブロック。</returns>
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

    /// <summary>そのトークンが、利用者のファイル (解析しているファイルと利用者のヘッダ) のものかを判定する。</summary>
    /// <returns>利用者のものであれば <see langword="true"/>。</returns>
    /// <remarks>自身のテキストを渡されていない場合 (ヘッダ単体の解析など) は、すべてを自身のものとして扱う。読み飛ばさない側へ倒す。</remarks>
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

    /// <summary>波括弧の対応だけを取って、中の文を作らずに読み飛ばす。</summary>
    /// <returns>中身が空のブロック。波括弧は本物である。</returns>
    /// <remarks>ノードを作らないことが目的である。取り込んだヘッダの関数の中身は、どのルールも見ていない。作れば構文解析でも親の設定でも走査でも費用がかかる。</remarks>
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

    /// <summary>文を 1 つ解析する。</summary>
    /// <returns>解析した文。</returns>
    protected StatementSyntax ParseStatement()
    {
        ImmutableArray<AttributeSyntax> attributes = ParseAttributes();
        StatementSyntax statement = ParseStatement(attributes);

        if (!attributes.IsEmpty)
        {
            statement.LeadingAttributes = attributes;
        }

        return statement;
    }

    private StatementSyntax ParseStatement(ImmutableArray<AttributeSyntax> attributes)
    {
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

    /// <summary>現在位置が宣言の始まりに見えるかを判定する。</summary>
    /// <returns>宣言に見える場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <c>float4 x;</c> と <c>foo(x);</c> はどちらも識別子で始まるため、
    /// 先読みで区別する必要がある。判定の根拠は次のとおり。
    /// </para>
    /// <list type="bullet">
    ///   <item><description>修飾子・<c>struct</c> で始まる → 宣言</description></item>
    ///   <item><description>組み込み型名で始まる → 宣言</description></item>
    ///   <item><description><c>識別子 識別子</c> の並び → 宣言 (利用者定義の型)</description></item>
    ///   <item><description><c>識別子 &lt; ... &gt; 識別子</c> の並び → 宣言 (テンプレート型)</description></item>
    /// </list>
    /// <para>
    /// いずれにも当てはまらなければ式として扱う。
    /// 利用者定義型を使った宣言のうち <c>MyType x;</c> の形はここで拾えるが、
    /// より複雑な形は式と誤判定しうる。その場合も構文エラーとして報告されるだけで、
    /// 解析全体は継続する。
    /// </para>
    /// </remarks>
    private bool LooksLikeDeclaration()
    {
        if (IsGlobalTypeName(0))
        {
            _index++;
            bool isDeclaration = LooksLikeDeclaration();
            _index--;
            return isDeclaration;
        }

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

        if ((TakesParenthesizedTypeArguments(Current.Text) || TakesTypeOperand(Current.Text)) && Peek(1).Kind == ShaderSyntaxKind.OpenParenToken)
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
                    int next = offset + 1;

                    // int[4]* p
                    while (AcceptsPointerTypes && Peek(next).Kind == ShaderSyntaxKind.AsteriskToken)
                    {
                        next++;
                    }

                    return Peek(next).Kind == ShaderSyntaxKind.IdentifierToken;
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

            // 修飾したテンプレートの型 (dx::linalg::Matrix<…> m)。
            return Peek(offset).Kind == ShaderSyntaxKind.IdentifierToken || (AcceptsTemplates && Peek(offset).Kind == ShaderSyntaxKind.LessThanToken && IsTypeArgumentsBeforeName(offset));
        }

        // 識別子 < ... > 識別子 の形 (テンプレート型の宣言) を探す。
        // 型引数に修飾した名前を並べると長くなる (dx/linalg.h の Matrix<NewCT, __detail::DimMN<M, N, Transpose>::M, …> Result)。
        return Peek(1).Kind == ShaderSyntaxKind.LessThanToken && IsTypeArgumentsBeforeName(1);
    }

    /// <summary>山括弧の位置から型引数の並びが始まり、その後ろに宣言する名前が続くかを判定する。</summary>
    /// <param name="start">開き山括弧の、今の位置からの距離。</param>
    /// <returns>続けば <see langword="true"/>。</returns>
    private bool IsTypeArgumentsBeforeName(int start)
    {
        int depth = 0;

        for (int offset = start; offset < 128; offset++)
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
                    // 型引数を書いた型の中の型 (Traits<T>::type x)。
                    while (AcceptsTemplates && Peek(offset + 1).Kind == ShaderSyntaxKind.ColonColonToken && Peek(offset + 2).Kind == ShaderSyntaxKind.IdentifierToken)
                    {
                        offset += 2;
                    }

                    return Peek(offset + 1).Kind == ShaderSyntaxKind.IdentifierToken;
                }
            }
            else if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken
                or ShaderSyntaxKind.EndOfFileToken)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>今の位置の型の名前の後ろに、型の引数 (<c>&lt;…&gt;</c>) と配列 (<c>[…]</c>) を挟んで、開き括弧が続くかを判定する。</summary>
    /// <returns>続けば <see langword="true"/> (<c>vec4(x)</c>、<c>coopmat&lt;…&gt;(x)</c>、<c>ivec2[2](a, b)</c> の値の作成)。</returns>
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

    /// <summary><c>if</c> 文を解析する。</summary>
    /// <returns>解析した文。</returns>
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

    /// <summary><c>for</c> 文を解析する。</summary>
    /// <returns>解析した文。</returns>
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

    /// <summary><c>while</c> 文を解析する。</summary>
    /// <returns>解析した文。</returns>
    private WhileStatementSyntax ParseWhile(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");
        ExpressionSyntax condition = ParseCondition();
        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        StatementSyntax body = ParseStatement();

        return new WhileStatementSyntax(attributes, keyword, openParen, condition, closeParen, body);
    }

    /// <summary><c>do while</c> 文を解析する。</summary>
    /// <returns>解析した文。</returns>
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

    /// <summary><c>switch</c> 文を解析する。</summary>
    /// <returns>解析した文。</returns>
    private SwitchStatementSyntax ParseSwitch(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");
        ExpressionSyntax expression = TryParseLanguageCondition() ?? ParseCommaExpression();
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

    /// <summary><c>case</c> / <c>default</c> ラベルを解析する。</summary>
    /// <returns>解析した文。</returns>
    private SwitchLabelStatementSyntax ParseSwitchLabel()
    {
        ShaderSyntaxToken keyword = Advance();
        ExpressionSyntax? value = keyword.TextIs("case") ? ParseExpression() : null;
        ShaderSyntaxToken colon = Expect(ShaderSyntaxKind.ColonToken, "':'");
        return new SwitchLabelStatementSyntax(keyword, value, colon);
    }

    /// <summary><c>return</c> 文を解析する。</summary>
    /// <returns>解析した文。</returns>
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

    /// <summary>式を解析する。</summary>
    /// <returns>解析した式。</returns>
    protected ExpressionSyntax ParseExpression() => ParseAssignment();

    /// <summary><c>while</c> と <c>for</c> の条件を解析する。GLSL では変数の宣言も書ける (<c>while (bool b = x &lt; 45)</c>)。</summary>
    /// <returns>解析した式。宣言なら <see cref="ConditionDeclarationExpressionSyntax"/>。</returns>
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

        return ParseConditionDeclaration();
    }

    private ConditionDeclarationExpressionSyntax ParseConditionDeclaration()
    {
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

    /// <summary>カンマ演算子でつないだ式 (<c>a = 1, b = 2</c>) を解析する。文の式と、条件の式に使う。</summary>
    /// <returns>解析した式。カンマがあれば、カンマを演算子とする二項演算の式。</returns>
    /// <remarks>宣言の初期値・関数の実引数・仮引数の既定値では、カンマは区切りなので使わない。</remarks>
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

    /// <summary>代入式を解析する。</summary>
    /// <returns>解析した式。</returns>
    /// <remarks>代入は右結合であるため、右辺を再帰的に解析する。</remarks>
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

    /// <summary>三項条件式を解析する。</summary>
    /// <returns>解析した式。</returns>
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

    /// <summary>優先順位つきで二項演算式を解析する。</summary>
    /// <param name="minimumPrecedence">この優先順位以上の演算子だけを処理する。</param>
    /// <returns>解析した式。</returns>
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

    /// <summary>単項式を解析する。</summary>
    /// <returns>解析した式。</returns>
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

            if (ParseArrayRanks() is { IsEmpty: false } ranks)
            {
                type = type.WithArrayRanks(ranks);
            }

            ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
            return new CastExpressionSyntax(openParen, type, closeParen, ParseUnary());
        }

        return ParsePostfix(ParsePrimary());
    }

    /// <summary>開き括弧から始まる式が型変換かどうかを判定する。</summary>
    /// <returns>型変換に見える場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <c>(float4)x</c> は型変換、<c>(a)*b</c> は括弧つきの式と乗算である。
    /// 構文だけでは区別できず、型の情報が必要になる。
    /// </para>
    /// <para>
    /// 判定は 2 段構えにしている。
    /// 括弧の中が組み込み型なら型変換とみなす。
    /// 利用者定義の型名の場合は、閉じ括弧の次が
    /// 識別子・リテラル・開き括弧のいずれかのときだけ型変換とみなす。
    /// <c>-</c> や <c>+</c> を含めていないのは、<c>(a) - b</c> という減算のほうが
    /// <c>(MyType)-x</c> という型変換より圧倒的に多いためである。
    /// </para>
    /// </remarks>
    private bool LooksLikeCast()
    {
        bool isGlobal = IsGlobalTypeName(1);

        if (Peek(1).Kind != ShaderSyntaxKind.IdentifierToken && !isGlobal)
        {
            return false;
        }

        // 括弧の中を読み飛ばして閉じ括弧を探す。
        int offset = isGlobal ? 2 : 1;

        // (const int) や (unsigned int) の形では、型名の前に修飾子が並ぶ。
        // 組み込み型かどうかは、修飾子を越えた先の名前で判定する。
        while (IsTypePrefixModifier(Peek(offset).Text)
               && Peek(offset + 1).Kind == ShaderSyntaxKind.IdentifierToken)
        {
            offset++;
        }

        bool isKnownType = IsKnownTypeName(Peek(offset).Text);
        int angleDepth = 0;

        if (TakesTypeOperand(Peek(offset).Text) && Peek(offset + 1).Kind == ShaderSyntaxKind.OpenParenToken)
        {
            isKnownType = true;
            offset = OffsetAfterParentheses(offset + 1);

            if (Peek(offset).Kind != ShaderSyntaxKind.CloseParenToken)
            {
                return false;
            }
        }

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

    /// <summary>開き括弧の位置から、対応する閉じ括弧の後ろの位置。閉じていない場合は、ファイルの末尾の位置。</summary>
    private int OffsetAfterParentheses(int offset)
    {
        int depth = 0;

        do
        {
            depth += Peek(offset).Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };
            offset++;
        }
        while (depth > 0 && Peek(offset).Kind != ShaderSyntaxKind.EndOfFileToken);

        return offset;
    }

    /// <summary>今の位置の <c>[..]</c> (続く <c>[..]</c> も含む) の直後が <c>(</c> かを、読み進めずに判定する。</summary>
    /// <returns>配列のコンストラクタの形なら <see langword="true"/>。</returns>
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

    /// <summary>後置演算 (呼び出し・添字・メンバーアクセス・増減) を解析する。</summary>
    /// <returns>解析した式。</returns>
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
                    ExpressionSyntax index = AcceptsDottedTypeNames || AcceptsCommaInIndex ? ParseCommaExpression() : ParseExpression();
                    ShaderSyntaxToken closeBracket = Expect(ShaderSyntaxKind.CloseBracketToken, "']'");
                    expression = new ElementAccessExpressionSyntax(expression, openBracket, index, closeBracket);
                    break;
                }

                case ShaderSyntaxKind.DotToken:

                // 名前空間で修飾された関数呼び出し (UnifiedRT::TraceRay(...)) に対応する。
                // 構文の形はメンバーアクセスと同じなので同じノードで表す。
                case ShaderSyntaxKind.ColonColonToken:
                {
                    // パックの展開 (HLSL 202x の Sum(Second, Others...))。式はそのまま残す。
                    if (AcceptsTemplates && IsEllipsis(0))
                    {
                        CheckExpansion(expression.DescendantTokens());
                        _ = Advance();
                        _ = Advance();
                        _ = Advance();
                        break;
                    }

                    ShaderSyntaxToken separator = Advance();

                    // テンプレートの中の依存する名前の template 指定 (Buf.template Load<T>(i))。名前ではないので読み飛ばす。
                    if (AcceptsTemplates && CurrentTextIs("template") && Peek(1).Kind == ShaderSyntaxKind.IdentifierToken)
                    {
                        _ = Advance();
                    }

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
                // 名前空間で修飾した名前 (hlsl::is_same<T, U>::value) も同じく読む。
                case ShaderSyntaxKind.LessThanToken
                    when AcceptsTemplates
                         && NameBeforeTypeArguments(expression) is { } templateName
                         && (_templateNames.Contains(templateName.Text) || (AcceptsDottedTypeNames && IsKnownTypeName(templateName.Text)))
                         && (FindTypeArgumentsEnd(ShaderSyntaxKind.ColonColonToken, allowsValues: true)
                             ?? (AcceptsDottedTypeNames ? FindTypeArgumentsEnd(ShaderSyntaxKind.DotToken, allowsValues: true) : null)) is int qualifiedClose:
                {
                    ShaderSyntaxToken openAngle = Advance();
                    ImmutableArray<ShaderSyntaxToken>.Builder typeArguments = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

                    for (int i = 1; i < qualifiedClose; i++)
                    {
                        typeArguments.Add(Advance());
                    }

                    ImmutableArray<ShaderSyntaxToken> qualifiers = expression is MemberAccessExpressionSyntax qualified ? [.. qualified.Target.DescendantTokens(), qualified.DotToken] : [];
                    expression = new GenericNameExpressionSyntax(templateName, openAngle, typeArguments.ToImmutable(), Advance()) { QualifierTokens = qualifiers };
                    break;
                }

                // 型引数を書いた呼び出し (HLSL 2021 の Twice<float4>(x)、buffer.Load<float4>(i))。
                // 名前だけのときは、template として宣言した名前に限る (_templateNames)。メソッド (buffer.Load<float4>) は問わない。
                // 組み込みの型の値の作成 (vector<ScalarType, VectorSize>(x)) は、HLSL 2021 より前でも書ける。
                // 比較の連なりとして読むと、カンマで引数が割れる (Unreal の LaneVectorization.ush)。
                case ShaderSyntaxKind.LessThanToken
                    when ((AcceptsTemplates
                           && (expression is MemberAccessExpressionSyntax
                               || (expression is IdentifierExpressionSyntax { Name: var calledName } && (_templateNames.Contains(calledName)))))
                          || expression is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Name: var methodName } && AcceptsMethodTypeArguments(methodName)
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

    /// <summary>今の位置から <paramref name="offset"/> 個先が、3 つ並んだ <c>.</c> (<c>...</c>) かを判定する。</summary>
    /// <param name="offset">今の位置からの距離。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
    private bool IsEllipsis(int offset)
        => Peek(offset).Kind == ShaderSyntaxKind.DotToken
           && Peek(offset + 1).Kind == ShaderSyntaxKind.DotToken
           && Peek(offset + 2).Kind == ShaderSyntaxKind.DotToken;

    /// <summary>型引数の前に書ける名前 (<c>is_same</c>、名前空間で修飾した <c>hlsl::is_same</c> の <c>is_same</c>)。</summary>
    /// <returns>名前のトークン。当てはまらなければ <see langword="null"/>。</returns>
    private static ShaderSyntaxToken? NameBeforeTypeArguments(ExpressionSyntax expression) => expression switch
    {
        IdentifierExpressionSyntax identifier => identifier.Identifier,
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } member => member.NameToken,
        _ => null,
    };

    /// <summary>現在の <c>&lt;</c> から型引数の並びが始まり、閉じ山括弧の直後に開き括弧 (または <paramref name="following"/>) が続くかを調べる。</summary>
    /// <param name="following">閉じ山括弧の直後に続く記号。</param>
    /// <param name="allowsValues">
    /// 型でない引数の式 (単項・二項の演算と括弧) も許すか。template として宣言した名前の呼び出しにだけ許す。
    /// メソッド (<c>buffer.Load&lt;float4&gt;</c>) で許すと、比較の連なり (<c>a.b &lt; (c + d) &gt; (e)</c>) を取り違える。
    /// </param>
    /// <returns>閉じ山括弧の位置 (現在からの距離)。型引数の並びでなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <c>a &lt; b &gt; (c)</c> という比較の連なりと形が同じになる。
    /// 比較の結果をさらに比べる書き方はまず無いので、型の記述に現れるトークンだけで閉じていれば呼び出しとみなす。
    /// </remarks>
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
                        // 型引数は空でもよい (HLSL 202x の PackLength<>::Value、buffer.Load<>(0))。比較の式では <> と続かない。
                        return Peek(offset + 1).Kind == following ? offset : null;
                    }

                    break;

                // 入れ子の型引数を一度に閉じる >> (f<Box<T>>(x))。型引数を読める言語でだけ。
                case ShaderSyntaxKind.GreaterThanGreaterThanToken when (AcceptsDottedTypeNames || AcceptsTemplates) && depth == 2:
                    return Peek(offset + 1).Kind == following ? offset : null;

                case ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken
                    or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.ColonColonToken:
                    break;

                // メソッドの型引数に書いた配列の型 (buffer.Load<float[2]>(0))。
                case ShaderSyntaxKind.OpenBracketToken
                    when !allowsValues
                         && Peek(offset - 1).Kind == ShaderSyntaxKind.IdentifierToken
                         && Peek(offset + 1).Kind is ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.IdentifierToken
                         && Peek(offset + 2).Kind == ShaderSyntaxKind.CloseBracketToken:
                    offset += 2;
                    break;

                // パックの展開とパックの要素の数 (HLSL 202x の vector<T, 1 + sizeof...(Rest)>)。
                case ShaderSyntaxKind.DotToken when allowsValues && IsEllipsis(offset):
                    offset += 2;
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

    /// <summary>関数呼び出しを解析する。</summary>
    /// <param name="target">呼び出す対象。</param>
    /// <param name="openAngle">型引数の開き山括弧。書いていなければ <see langword="null"/>。</param>
    /// <param name="typeArguments">型引数のトークン。</param>
    /// <param name="closeAngle">型引数の閉じ山括弧。書いていなければ <see langword="null"/>。</param>
    /// <returns>解析した式。</returns>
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

    /// <summary>基本要素を解析する。</summary>
    /// <returns>解析した式。</returns>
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

            // 並べた文字列のリテラル ("my string " "with ") は 1 つの文字列になる。2 つ目からは構文木に残さない。
            case ShaderSyntaxKind.StringLiteralToken:
            {
                ShaderSyntaxToken first = Advance();

                while (Current.Kind == ShaderSyntaxKind.StringLiteralToken)
                {
                    _ = Advance();
                }

                return new LiteralExpressionSyntax(first);
            }

            case ShaderSyntaxKind.CharacterLiteralToken:
                return new LiteralExpressionSyntax(Advance());

            // 型を引数にした sizeof (sizeof(vector<float, 13>)) と、パックの要素の数 (HLSL 202x の sizeof...(Args))。
            // 型は式として読めないので、構文木にせずに解析を省略する。
            case ShaderSyntaxKind.IdentifierToken
                when CurrentTextIs("sizeof")
                     && ((Peek(1).Kind == ShaderSyntaxKind.OpenParenToken
                          && Peek(2).Kind == ShaderSyntaxKind.IdentifierToken
                          && (IsKnownTypeName(Peek(2).Text) || IsBuiltInTemplateTypeName(Peek(2).Text) || TakesTypeOperand(Peek(2).Text)))
                         || (IsEllipsis(1) && Peek(4).Kind == ShaderSyntaxKind.OpenParenToken)):
            {
                ImmutableArray<ShaderSyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
                tokens.Add(Advance());

                while (Current.Kind == ShaderSyntaxKind.DotToken)
                {
                    tokens.Add(Advance());
                }

                int depth = 0;

                do
                {
                    depth += Current.Kind switch
                    {
                        ShaderSyntaxKind.OpenParenToken => 1,
                        ShaderSyntaxKind.CloseParenToken => -1,
                        _ => 0,
                    };
                    tokens.Add(Advance());
                }
                while (!AtEnd && depth > 0);

                return new IncompleteExpressionSyntax(tokens.ToImmutable());
            }

            // __decltype(x)(1, 2) は、型の値を作成する式にならない。
            case ShaderSyntaxKind.IdentifierToken when TakesTypeOperand(Current.Text) && Peek(1).Kind == ShaderSyntaxKind.OpenParenToken:
                ReportError(DescribeExpected("式"));
                return new IncompleteExpressionSyntax([.. ParseType().DescendantTokens()]);

            // テンプレートの引数によって決まる型の値 (typename G<T>::type(x))。typename は構文木に残さない。
            case ShaderSyntaxKind.IdentifierToken when AcceptsTemplates && CurrentTextIs("typename") && Peek(1).Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.ColonColonToken:
                Advance();
                return ParsePrimary();

            case ShaderSyntaxKind.IdentifierToken:
                return new IdentifierExpressionSyntax(Advance());

            // 大域の名前 (::AddLobeWithMIS(...))。構造体のメソッドから、同じ名前の大域の関数を呼ぶのに使う (HLSL 2021)。
            case ShaderSyntaxKind.ColonColonToken when Peek(1).Kind == ShaderSyntaxKind.IdentifierToken:
                Advance();
                return new IdentifierExpressionSyntax(Advance()) { IsGloballyQualified = true };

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
                if (!AcceptsInitializerListExpression)
                {
                    ReportError(DescribeExpected("式"));
                }

                return ParseInitializerList();

            // 式の無い } と ; (return x + }) は読み進めない。} はブロックを、; は文を閉じる (読み進めると、後ろの宣言を本体に飲み込む)。
            // ブロックと関数の外の繰り返しは、進まなければ 1 トークン読み飛ばすので、止まらない。
            case ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.SemicolonToken:
                ReportError(DescribeExpected("式"));
                return new IncompleteExpressionSyntax([CreateMissingToken(ShaderSyntaxKind.IdentifierToken)]);

            // 畳み込みの式 (HLSL 202x の (args + ...)) の、パックを展開する位置。
            case ShaderSyntaxKind.DotToken when AcceptsTemplates && IsEllipsis(0) && (Peek(3).Kind is ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CommaToken || GetBinaryPrecedence(Peek(3).Kind) > 0):
                return new IncompleteExpressionSyntax([Advance(), Advance(), Advance()]);

            default:
                ReportError(DescribeExpected("式"));
                return new IncompleteExpressionSyntax([AdvanceIfPossible()]);
        }
    }

    /// <summary>代入演算子かどうかを判定する。</summary>
    /// <param name="kind">判定するトークン種別。</param>
    /// <returns>代入演算子の場合は <see langword="true"/>。</returns>
    private static bool IsAssignmentOperator(ShaderSyntaxKind kind) => ShaderSyntaxFacts.IsAssignmentOperator(kind);

    /// <summary>二項演算子の優先順位を返す。値が大きいほど強く結合する。</summary>
    /// <param name="kind">演算子の種別。</param>
    /// <returns>優先順位。二項演算子でない場合は負の値。</returns>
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

    /// <summary>宣言として解釈できない区間を、次の宣言が始まりそうな位置まで読み飛ばす。</summary>
    /// <param name="message">報告するエラーの内容。</param>
    /// <returns>解析を省略したトークンを保持するノード。</returns>
    /// <remarks>同期点はセミコロンと波括弧である。宣言はこのいずれかで終わるため、そこまで捨てれば次の宣言から解析を再開できる。</remarks>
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

    /// <summary>対応の取れた波括弧の組を読み飛ばす。</summary>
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

    /// <summary>現在のトークンを返して 1 つ進む。</summary>
    /// <returns>進む前のトークン。</returns>
    protected ShaderSyntaxToken Advance()
    {
        ShaderSyntaxToken current = Current;

        if (_index < _tokens.Length)
        {
            _index++;
        }

        return current;
    }

    /// <summary>終端でなければ 1 つ進む。</summary>
    /// <returns>進む前のトークン。</returns>
    private ShaderSyntaxToken AdvanceIfPossible() => AtEnd ? Current : Advance();

    /// <summary>指定した相対位置のトークンを取得する。</summary>
    /// <param name="offset">現在位置からの相対オフセット。</param>
    /// <returns>その位置のトークン。範囲外の場合は終端トークン。</returns>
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

    /// <summary>現在のトークンが指定した文字列かどうかを判定する。</summary>
    /// <param name="text">比較する文字列。</param>
    /// <returns>一致する場合は <see langword="true"/>。</returns>
    protected bool CurrentTextIs(string text)
        => Current.Kind == ShaderSyntaxKind.IdentifierToken && Current.TextIs(text);

    /// <summary>今の位置から <paramref name="offset"/> 個先のトークンが、指定した綴りの識別子かを判定する。</summary>
    /// <param name="offset">今の位置からの距離。</param>
    /// <param name="text">比較する文字列。</param>
    /// <returns>一致する場合は <see langword="true"/>。</returns>
    protected bool PeekTextIs(int offset, string text)
        => Peek(offset).Kind == ShaderSyntaxKind.IdentifierToken && Peek(offset).TextIs(text);

    /// <summary>期待する種別のトークンを消費する。無い場合は欠落トークンを合成する。</summary>
    /// <param name="kind">期待するトークン種別。</param>
    /// <param name="expectation">エラーメッセージに出す「何が必要だったか」。</param>
    /// <returns>消費したトークン、または合成した欠落トークン。</returns>
    /// <remarks>期待外れの場合にトークンを消費しない。消費してしまうと、本来そのトークンで始まるはずだった後続の構文まで巻き添えで壊れる。</remarks>
    protected ShaderSyntaxToken Expect(ShaderSyntaxKind kind, string expectation)
    {
        if (Current.Kind == kind)
        {
            return Advance();
        }

        ReportError(DescribeExpected(expectation));
        return CreateMissingToken(kind);
    }

    private void ReportErrorAt(ShaderSyntaxToken token, string message)
    {
        if (_reportedErrors < MaxReportedErrors)
        {
            _reportedErrors++;
            _diagnostics.Add(Diagnostic.Create(ShaderDescriptors.SyntaxError, token.GetLocation(), message));
        }
    }

    /// <summary>現在のトークンを説明する文字列を返す。</summary>
    /// <returns>エラーメッセージに埋め込む文字列。</returns>
    private string DescribeCurrent()
        => Current.Kind == ShaderSyntaxKind.EndOfFileToken ? "ファイルの終わり" : Current.Text;

    /// <summary>今の位置で何かが要ることを伝える文を作る。</summary>
    /// <param name="expectation">要るもの (<c>';'</c> / <c>式</c> など)。</param>
    /// <returns>文。ファイルの終わりなら「ファイルの末尾には … が必要です。」</returns>
    protected string DescribeExpected(string expectation)
        => Current.Kind == ShaderSyntaxKind.EndOfFileToken
            ? $"ファイルの末尾には {expectation}{Space(expectation)}が必要です。"
            : $"{expectation}{Space(expectation)}が必要ですが '{Current.Text}' がありました。";

    /// <summary>今の位置の <c>(</c> が、定義されていない関数形式のマクロの呼び出しに見えるなら、そう伝える文を作る。</summary>
    /// <returns>文。<c>名前(</c> の形でなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 宣言の位置 (ファイルの直下・構造体のメンバー・引数の並び) で <c>NAME(...)</c> が構文エラーになるのは、
    /// ほとんどが <c>NAME</c> がマクロとして展開されなかったときである
    /// (定義がこの位置より後にある、使われない #if の分岐にある、定義を含むヘッダを取り込めていない)。
    /// 「宣言する名前が必要ですが '(' がありました」では、マクロのことだと気付きにくい。
    /// </remarks>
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

    /// <summary>要るものの名前と「が」の間の空白。記号や英字 ('}' / HLSLPROGRAM) なら空け、日本語 (式 / 型名) なら詰める。</summary>
    /// <param name="expectation">要るもの。</param>
    /// <returns>空白か空。</returns>
    private static string Space(string expectation)
        => expectation.Length > 0 && char.IsAscii(expectation[^1]) ? " " : string.Empty;

    /// <summary>欠落トークンを合成する。</summary>
    /// <param name="kind">合成するトークンの種別。</param>
    /// <returns>合成したトークン。</returns>
    protected ShaderSyntaxToken CreateMissingToken(ShaderSyntaxKind kind)
        => new(kind, Current.Source, new TextSpan(Current.Span.Start, 0), string.Empty, isMissing: true);

    /// <summary>終端トークンを合成する。</summary>
    /// <param name="last">直前のトークン。位置の基準に使う。</param>
    /// <returns>合成したトークン。</returns>
    private ShaderSyntaxToken CreateEndOfFileToken(ShaderSyntaxToken? last)
        => last is not null
            ? new ShaderSyntaxToken(ShaderSyntaxKind.EndOfFileToken, last.Source,
                new TextSpan(ReportsEndOfFileAtTextEnd && last.Source.Length >= last.Span.End ? last.Source.Length : last.Span.End, 0), string.Empty)
            : new ShaderSyntaxToken(ShaderSyntaxKind.EndOfFileToken,
                SourceText.From(string.Empty, "<空>"), new TextSpan(0, 0), string.Empty);

    /// <summary>構文エラーを記録する。</summary>
    /// <param name="message">エラーの内容。</param>
    /// <remarks>報告数に上限を設けている。マクロが期待どおり展開されないと1 ファイルから数千件のエラーが出ることがあり、そのすべてを報告しても読み手の役に立たないためである。</remarks>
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
