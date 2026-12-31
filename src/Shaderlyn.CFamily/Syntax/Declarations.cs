using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Shaderlyn.CFamily.Syntax;

/// <summary>型の記述。</summary>
/// <param name="modifierTokens">型名の前に置かれた修飾子。</param>
/// <param name="nameToken">型名。</param>
/// <param name="qualifierTokens">名前空間の修飾を表すトークン。</param>
/// <param name="openAngle">テンプレート引数の開き山括弧。無い場合は <see langword="null"/>。</param>
/// <param name="templateArguments">テンプレート引数のトークン。カンマを含む。</param>
/// <param name="closeAngle">テンプレート引数の閉じ山括弧。無い場合は <see langword="null"/>。</param>
/// <param name="aliasOf">typedef の別名で書かれていれば、元の型の名前。</param>
/// <param name="canonicalName">シェーダー言語が決めた、同じ型の短い名前 (<see cref="CanonicalName"/>)。</param>
/// <remarks>
/// <c>Texture2D&lt;float4&gt;</c> や <c>StructuredBuffer&lt;MyStruct&gt;</c> のテンプレート引数はトークン列として保持する。
/// 入れ子のテンプレートや行列型の記述まで構文木にしても、現時点でそれを必要とするルールが無いためである。
/// </remarks>
public sealed class TypeSyntax(
    ImmutableArray<ShaderSyntaxToken> modifierTokens,
    ShaderSyntaxToken nameToken,
    ImmutableArray<ShaderSyntaxToken> qualifierTokens,
    ShaderSyntaxToken? openAngle,
    ImmutableArray<ShaderSyntaxToken> templateArguments,
    ShaderSyntaxToken? closeAngle,
    string? aliasOf = null,
    string? canonicalName = null) : ShaderSyntaxNode
{
    /// <summary>typedef の別名で書かれていれば、元の型の名前。そうでなければ <see langword="null"/>。</summary>
    public string? AliasOf { get; } = aliasOf;

    /// <summary>型名の前に置かれた修飾子。</summary>
    /// <remarks>
    /// <c>(const int) x</c> や <c>(unsigned int) x</c> のように、型変換の括弧の中にも現れる。読み飛ばすのではなく木に載せる。
    /// 捨てると、その範囲を指す位置が作れなくなる。
    /// HLSL で型名の後ろに書いた修飾子 (<c>float const x</c>) は、末尾の <see cref="TrailingModifierCount"/> 個に入る。
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> ModifierTokens { get; } = modifierTokens;

    /// <summary><see cref="ModifierTokens"/> の末尾のうち、型名の後ろに書いた修飾子の数。</summary>
    internal int TrailingModifierCount { get; init; }

    /// <summary>型名のトークン。修飾がある場合は最後の要素。</summary>
    public ShaderSyntaxToken NameToken { get; } = nameToken;

    /// <summary>修飾を除いた型名。</summary>
    /// <remarks>
    /// 同じ型の別の書き方は、シェーダー言語が決めた短い名前 (<see cref="CanonicalName"/>) にして返す。型名で比べるすべての判定が、書き方の違いを知らずに済む。
    /// typedef の別名 (<c>typedef float3 V3;</c> の <c>V3</c>) は元の型の名前 (<c>float3</c>) を返す。
    /// 書かれたとおりの名前は <see cref="NameToken"/> にある。
    /// ポインターの型 (Slang の <c>float4*</c>) と、型引数を書いた型の中の型 (<c>RWStructuredBuffer&lt;float&gt;.Handle</c>) は、 指す先の型や外側の型とは別の型なので、名前に <c>*</c> と <c>.Handle</c> を付ける。
    /// ルールが型を比較するたびに参照するので、付けるものが存在しない場合は文字列を作らずに返す。
    /// </remarks>
    public string Name => NestedTypeTokens.IsEmpty && PointerTokens.IsEmpty
        ? AliasOf ?? CanonicalName ?? NameToken.Text
        : (AliasOf ?? CanonicalName ?? NameToken.Text)
          + string.Concat(NestedTypeTokens.Select(t => t.Text))
          + string.Concat(PointerTokens.Select(t => t.Text));

    /// <summary>シェーダー言語が決めた、同じ型の短い名前。当てはまらなければ <see langword="null"/>。</summary>
    /// <remarks>
    /// HLSL の <c>vector&lt;float, 3&gt;</c> と <c>matrix&lt;half, 4, 4&gt;</c> は <c>float3</c> / <c>half4x4</c>、 引数の無い <c>vector</c> / <c>matrix</c> は <c>float4</c> / <c>float4x4</c> である。
    /// </remarks>
    public string? CanonicalName { get; internal set; } = canonicalName;

    /// <summary>名前空間の修飾を表すトークン。<c>UnifiedRT</c> と <c>::</c> が交互に並ぶ。</summary>
    /// <remarks>
    /// HLSL 2021 の名前空間に対応するために必要である。Unity のレイトレーシング関連のコードが<c>UnifiedRT::InstanceData</c> のような修飾名を使っている。
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> QualifierTokens { get; } = qualifierTokens;

    /// <summary>修飾を含む完全な型名。</summary>
    public string QualifiedName => QualifierTokens.IsEmpty
        ? Name
        : string.Concat(QualifierTokens.Select(t => t.Text)) + Name;

    /// <summary>多重定義を見分けるための型の形。短い名前 (<see cref="Name"/>) に、それで消える型引数を添える。</summary>
    /// <remarks>
    /// <c>vector</c> / <c>matrix</c> は短い名前に型引数が入っている。
    /// それ以外の template の型 (<c>TLaneVector2D&lt;half, 3, 2, 2&gt;</c>) は、型引数が違えば別の型である。
    /// </remarks>
    public string OverloadShape
        => TemplateArguments.IsDefaultOrEmpty || Name != NameToken.Text
            ? Name
            : Name + "<" + string.Concat(TemplateArguments.Select(t => t.Text)) + ">";

    /// <summary>テンプレート引数の開き山括弧。</summary>
    public ShaderSyntaxToken? OpenAngle { get; } = openAngle;

    /// <summary>テンプレート引数のトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> TemplateArguments { get; } = templateArguments;

    /// <summary>テンプレート引数の閉じ山括弧。</summary>
    public ShaderSyntaxToken? CloseAngle { get; } = closeAngle;

    /// <summary>型の側に書いた配列の指定 (GLSL の <c>vec4[3] positions</c> の <c>[3]</c>)。角括弧と大きさの式を含む。無ければ空。</summary>
    /// <remarks>
    /// HLSL では、配列に付けた typedef の別名 (<c>typedef int A[2];</c> の <c>A</c>) と、配列を返す関数の戻り値の次元が入る。
    /// 名前 (<see cref="Name"/>) には含めない。
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> ArrayRanks { get; init; } = [];

    /// <summary><see cref="ArrayRanks"/> の末尾のうち、typedef の宣言から写したトークンの数。この型の構文には含まれない。</summary>
    internal int AliasedRankCount { get; init; }

    /// <summary>型の後ろに書いた二重角括弧の属性 (DXC の <c>__builtin_LinAlgMatrix [[__LinAlgMatrix_Attributes(…)]]</c>)。無ければ空。子のトークンには含めない。</summary>
    internal ImmutableArray<ShaderSyntaxToken> AnnotationTokens { get; init; } = [];

    /// <summary>型を決める式 (DXC の <c>__decltype(式)</c>)。それ以外の型では <see langword="null"/>。</summary>
    /// <remarks>子のノードには、<see cref="TemplateArguments"/> のトークンの代わりにこの式が入る。</remarks>
    internal ExpressionSyntax? Operand { get; init; }

    /// <summary>型の後ろに書いたポインターの <c>*</c> (Slang の <c>float4* p</c>)。無ければ空。</summary>
    /// <remarks>HLSL・GLSL では書けないので、それらの木では常に空である。名前 (<see cref="Name"/>) には含めない。</remarks>
    public ImmutableArray<ShaderSyntaxToken> PointerTokens { get; init; } = [];

    /// <summary>ポインターの指す配列の次元 (Slang の <c>int[4]* p</c> の <c>[4]</c>)。角括弧と大きさの式を含む。無ければ空。</summary>
    internal ImmutableArray<ShaderSyntaxToken> PointeeRanks { get; init; } = [];

    /// <summary>
    /// 型引数を書いた型の後ろの、中の型の名前 (Slang の <c>RWStructuredBuffer&lt;float&gt;.Handle</c> の <c>.Handle</c>)。無ければ空。
    /// </summary>
    /// <remarks>名前 (<see cref="Name"/>) には含めない。中の型は、今は分からない型として扱う。</remarks>
    public ImmutableArray<ShaderSyntaxToken> NestedTypeTokens { get; init; } = [];

    /// <summary>ポインターの型か。</summary>
    public bool IsPointer => !PointerTokens.IsEmpty;

    /// <summary>配列の次元を加えた型を作る (HLSL の配列を返す関数 <c>int getA() [2]</c>)。</summary>
    /// <param name="ranks">加える配列の次元 (角括弧を含む)。</param>
    /// <returns>新しい型。</returns>
    internal TypeSyntax WithArrayRanks(ImmutableArray<ShaderSyntaxToken> ranks)
        => new(ModifierTokens, NameToken, QualifierTokens, OpenAngle, TemplateArguments, CloseAngle, AliasOf, CanonicalName)
        {
            ArrayRanks = [.. ranks, .. ArrayRanks],
            AliasedRankCount = AliasedRankCount,
            TrailingModifierCount = TrailingModifierCount,
            PointerTokens = PointerTokens,
            PointeeRanks = PointeeRanks,
            NestedTypeTokens = NestedTypeTokens,
            Operand = Operand,
        };

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        int leading = ModifierTokens.Length - TrailingModifierCount;

        foreach (ShaderSyntaxToken modifier in ModifierTokens.Take(leading))
        {
            yield return modifier;
        }

        foreach (ShaderSyntaxToken qualifier in QualifierTokens)
        {
            yield return qualifier;
        }

        yield return NameToken;

        if (OpenAngle is not null)
        {
            yield return OpenAngle;
        }

        if (Operand is not null)
        {
            yield return Operand;
        }
        else
        {
            foreach (ShaderSyntaxToken token in TemplateArguments)
            {
                yield return token;
            }
        }

        if (CloseAngle is not null)
        {
            yield return CloseAngle;
        }

        foreach (ShaderSyntaxToken token in NestedTypeTokens)
        {
            yield return token;
        }

        foreach (ShaderSyntaxToken token in PointeeRanks)
        {
            yield return token;
        }

        foreach (ShaderSyntaxToken token in PointerTokens)
        {
            yield return token;
        }

        foreach (ShaderSyntaxToken modifier in ModifierTokens.Skip(leading))
        {
            yield return modifier;
        }

        foreach (ShaderSyntaxToken token in ArrayRanks.Take(ArrayRanks.Length - AliasedRankCount))
        {
            yield return token;
        }
    }
}

/// <summary><c>: SV_POSITION</c> や <c>: register(t0)</c> のような修飾。</summary>
/// <param name="colonToken"><c>:</c>。</param>
/// <param name="nameToken">修飾の名前。</param>
/// <param name="openParen">開き括弧。引数が無い場合は <see langword="null"/>。</param>
/// <param name="argumentTokens">引数のトークン。</param>
/// <param name="closeParen">閉じ括弧。引数が無い場合は <see langword="null"/>。</param>
/// <remarks>
/// セマンティクス (<c>SV_Target</c>、<c>TEXCOORD0</c>) と レジスタ指定 (<c>register(t0)</c>)、パックオフセット (<c>packoffset(c0)</c>) を 同じ形で表す。
/// 構文が同一であり、区別は名前を見れば足りるためである。
/// </remarks>
public sealed class SemanticSyntax(
    ShaderSyntaxToken colonToken,
    ShaderSyntaxToken nameToken,
    ShaderSyntaxToken? openParen,
    ImmutableArray<ShaderSyntaxToken> argumentTokens,
    ShaderSyntaxToken? closeParen) : ShaderSyntaxNode
{
    /// <summary><c>:</c> のトークン。</summary>
    public ShaderSyntaxToken ColonToken { get; } = colonToken;

    /// <summary>修飾の名前のトークン。</summary>
    public ShaderSyntaxToken NameToken { get; } = nameToken;

    /// <summary>修飾の名前。</summary>
    public string Name => NameToken.Text;

    /// <summary>レジスタ指定などの引数を伴うかどうか。</summary>
    public bool HasArguments => OpenParen is not null;

    /// <summary>開き括弧。</summary>
    public ShaderSyntaxToken? OpenParen { get; } = openParen;

    /// <summary>引数のトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> ArgumentTokens { get; } = argumentTokens;

    /// <summary>閉じ括弧。</summary>
    public ShaderSyntaxToken? CloseParen { get; } = closeParen;

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        yield return ColonToken;
        yield return NameToken;

        if (OpenParen is not null)
        {
            yield return OpenParen;
        }

        foreach (ShaderSyntaxToken token in ArgumentTokens)
        {
            yield return token;
        }

        if (CloseParen is not null)
        {
            yield return CloseParen;
        }
    }
}

/// <summary><c>[unroll]</c> や <c>[numthreads(8, 8, 1)]</c> のような属性。</summary>
/// <param name="openBracket">開き角括弧。</param>
/// <param name="nameToken">属性名。</param>
/// <param name="openParen">開き括弧。引数が無い場合は <see langword="null"/>。</param>
/// <param name="argumentTokens">引数のトークン。</param>
/// <param name="closeParen">閉じ括弧。引数が無い場合は <see langword="null"/>。</param>
/// <param name="closeBracket">閉じ角括弧。</param>
public sealed class AttributeSyntax(
    ShaderSyntaxToken openBracket,
    ShaderSyntaxToken nameToken,
    ShaderSyntaxToken? openParen,
    ImmutableArray<ShaderSyntaxToken> argumentTokens,
    ShaderSyntaxToken? closeParen,
    ShaderSyntaxToken closeBracket) : ShaderSyntaxNode
{
    /// <summary>開き角括弧。</summary>
    public ShaderSyntaxToken OpenBracket { get; } = openBracket;

    /// <summary>属性名のトークン。</summary>
    public ShaderSyntaxToken NameToken { get; } = nameToken;

    /// <summary>属性名。</summary>
    public string Name => NameToken.Text;

    /// <summary>開き括弧。</summary>
    public ShaderSyntaxToken? OpenParen { get; } = openParen;

    /// <summary>引数のトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> ArgumentTokens { get; } = argumentTokens;

    /// <summary>閉じ括弧。</summary>
    public ShaderSyntaxToken? CloseParen { get; } = closeParen;

    /// <summary>閉じ角括弧。</summary>
    public ShaderSyntaxToken CloseBracket { get; } = closeBracket;

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        yield return OpenBracket;
        yield return NameToken;

        if (OpenParen is not null)
        {
            yield return OpenParen;
        }

        foreach (ShaderSyntaxToken token in ArgumentTokens)
        {
            yield return token;
        }

        if (CloseParen is not null)
        {
            yield return CloseParen;
        }

        yield return CloseBracket;
    }
}

/// <summary>宣言の基底クラス。</summary>
public abstract class DeclarationSyntax : ShaderSyntaxNode
{
    /// <summary>関数以外の宣言の前に書いた属性。子のノードには含めない。関数の属性は <see cref="FunctionDeclarationSyntax.Attributes"/> にある。</summary>
    internal ImmutableArray<AttributeSyntax> LeadingAttributes { get; set; } = [];
}

/// <summary>ファイル全体を表す根ノード。</summary>
/// <param name="declarations">トップレベルの宣言。</param>
/// <param name="endOfFileToken">終端トークン。</param>
public sealed class CompilationUnitSyntax(
    ImmutableArray<DeclarationSyntax> declarations,
    ShaderSyntaxToken endOfFileToken) : ShaderSyntaxNode
{
    /// <summary>トップレベルの宣言。</summary>
    public ImmutableArray<DeclarationSyntax> Declarations { get; } = declarations;

    /// <summary>終端トークン。</summary>
    public ShaderSyntaxToken EndOfFileToken { get; } = endOfFileToken;

    /// <summary>typedef の別名から、元の型の名前への対応。</summary>
    /// <remarks>
    /// 型の記述 (<see cref="TypeSyntax.Name"/>) は構文解析の時点で元の型の名前に置き換えてある。
    /// これは <c>V3(1, 2, 3)</c> のように、別名を関数のように呼んで値を作る式のためにある。
    /// </remarks>
    public System.Collections.Frozen.FrozenDictionary<string, string> TypeAliases { get; init; } =
        System.Collections.Frozen.FrozenDictionary<string, string>.Empty;

    /// <summary>式で決まる型 (<see cref="TypeSyntax.Operand"/>)。宣言の順に並ぶ。</summary>
    internal ImmutableArray<TypeSyntax> OperandTypes { get; init; } = [];

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        foreach (DeclarationSyntax declaration in Declarations)
        {
            yield return declaration;
        }

        yield return EndOfFileToken;
    }
}

/// <summary>変数宣言 1 件の宣言子。</summary>
/// <param name="nameToken">変数名。</param>
/// <param name="arrayRankTokens">配列の次元を表すトークン。角括弧と大きさの式を含む。</param>
/// <param name="semantics">セマンティクスやレジスタ指定。</param>
/// <param name="equalsToken">初期化子との間の等号。無い場合は <see langword="null"/>。</param>
/// <param name="initializer">初期化子。無い場合は <see langword="null"/>。</param>
/// <remarks>
/// 配列の大きさをトークン列として保持しているのは、<c>float a[MAX_LIGHTS]</c> のようにマクロ由来の定数式が入りうるためである。
/// 式として解析することもできるが、現時点でそれを必要とするルールが無い。
/// </remarks>
public sealed class VariableDeclaratorSyntax(
    ShaderSyntaxToken nameToken,
    ImmutableArray<ShaderSyntaxToken> arrayRankTokens,
    ImmutableArray<SemanticSyntax> semantics,
    ShaderSyntaxToken? equalsToken,
    ExpressionSyntax? initializer) : ShaderSyntaxNode
{
    /// <summary>変数名のトークン。</summary>
    public ShaderSyntaxToken NameToken { get; } = nameToken;

    /// <summary>変数名。</summary>
    public string Name => NameToken.Text;

    /// <summary>配列の次元を表すトークン (変数名の後ろに書いたもの)。</summary>
    /// <remarks>型の側に書いた配列 (GLSL の <c>float[3] a</c>) は含まない。配列かどうかは <see cref="IsArray"/> で調べる。</remarks>
    public ImmutableArray<ShaderSyntaxToken> ArrayRankTokens { get; } = arrayRankTokens;

    /// <summary>配列かどうか。型の側に書いた配列 (GLSL の <c>float[3] a</c>) も含む。</summary>
    public bool IsArray => !AllArrayRanks.IsEmpty;

    /// <summary>配列の次元の数。配列でなければ 0。</summary>
    public int ArrayDimensions => ShaderSyntaxFacts.CountArrayDimensions(AllArrayRanks);

    /// <summary>配列の要素の総数を求める。</summary>
    /// <param name="length">要素の総数。</param>
    /// <returns>数として書かれていた場合は <see langword="true"/>。</returns>
    /// <remarks>多次元は次元の積になる。長さが式で書かれている場合は求まらない。</remarks>
    public bool TryGetArrayLength(out int length)
        => ShaderSyntaxFacts.TryGetArrayLength(AllArrayRanks, out length);

    /// <summary>変数名の後ろと、宣言の型の側 (GLSL) に書いた配列の次元。</summary>
    internal ImmutableArray<ShaderSyntaxToken> AllArrayRanks
        => Parent is VariableDeclarationSyntax { Type.ArrayRanks: { IsEmpty: false } typeRanks }
            ? [.. ArrayRankTokens, .. typeRanks]
            : ArrayRankTokens;

    /// <summary>宣言子の末尾の <c>{ … }</c> の <c>{</c> (<c>float v{1};</c>・<c>S s = (S){1};</c>)。状態の指定 (<c>SamplerState s { Filter = …; };</c>) では <see langword="null"/>。中身は構文木に残らない。</summary>
    internal ShaderSyntaxToken? BraceInitializerToken { get; init; }

    /// <summary>ビットフィールド (<c>uint a : 4;</c>) か。</summary>
    internal bool IsBitfield => BitfieldWidth is not null;

    /// <summary>ビットフィールドのビット数。ビットフィールドでない場合は <see langword="null"/>。構文木の子には含まれない。</summary>
    internal ShaderSyntaxToken? BitfieldWidth { get; init; }

    /// <summary>セマンティクスやレジスタ指定。</summary>
    public ImmutableArray<SemanticSyntax> Semantics { get; } = semantics;

    /// <summary>初期化子との間の等号。</summary>
    public ShaderSyntaxToken? EqualsToken { get; } = equalsToken;

    /// <summary>初期化子。</summary>
    public ExpressionSyntax? Initializer { get; } = initializer;

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        yield return NameToken;

        foreach (ShaderSyntaxToken token in ArrayRankTokens)
        {
            yield return token;
        }

        foreach (SemanticSyntax semantic in Semantics)
        {
            yield return semantic;
        }

        if (EqualsToken is not null)
        {
            yield return EqualsToken;
        }

        if (Initializer is not null)
        {
            yield return Initializer;
        }
    }
}

/// <summary>変数宣言。<c>static const float4 a = 0, b;</c> のように複数の宣言子を持てる。</summary>
/// <param name="modifierTokens"><c>static</c> や <c>const</c> などの修飾子。</param>
/// <param name="type">型。</param>
/// <param name="declarators">宣言子。</param>
/// <param name="semicolonToken">終端のセミコロン。</param>
public sealed class VariableDeclarationSyntax(
    ImmutableArray<ShaderSyntaxToken> modifierTokens,
    TypeSyntax type,
    ImmutableArray<ShaderNodeOrTokenEntry> declarators,
    ShaderSyntaxToken semicolonToken) : DeclarationSyntax
{
    /// <summary>修飾子のトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> ModifierTokens { get; } = modifierTokens;

    /// <summary>型。</summary>
    public TypeSyntax Type { get; } = type;

    /// <summary>宣言子。区切りのカンマを含む。</summary>
    public ImmutableArray<ShaderNodeOrTokenEntry> Declarators { get; } = declarators;

    /// <summary>終端のセミコロン。</summary>
    public ShaderSyntaxToken SemicolonToken { get; } = semicolonToken;

    /// <summary>区切りのカンマを除いた宣言子。</summary>
    public IEnumerable<VariableDeclaratorSyntax> Variables
        => Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>();

    /// <summary>指定した修飾子が付いているかどうかを判定する。</summary>
    /// <param name="modifier">調べる修飾子。</param>
    /// <returns>付いている場合は <see langword="true"/>。</returns>
    /// <remarks>型名の後ろに書いた修飾子 (<c>float const x</c>) も含める。</remarks>
    public bool HasModifier(string modifier)
        => ModifierTokens.Any(t => t.TextIs(modifier))
           || (Type.TrailingModifierCount > 0 && Type.ModifierTokens.Any(t => t.TextIs(modifier)));

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        foreach (ShaderSyntaxToken modifier in ModifierTokens)
        {
            yield return modifier;
        }

        yield return Type;

        foreach (ShaderNodeOrTokenEntry declarator in Declarators)
        {
            yield return declarator.ToNodeOrToken();
        }

        yield return SemicolonToken;
    }
}

/// <summary>関数の仮引数。</summary>
/// <param name="modifierTokens"><c>in</c> / <c>out</c> / <c>inout</c> / <c>uniform</c> などの修飾子。</param>
/// <param name="type">型。</param>
/// <param name="nameToken">仮引数名。</param>
/// <param name="arrayRankTokens">配列の次元を表すトークン。</param>
/// <param name="semantics">セマンティクス。</param>
/// <param name="equalsToken">既定値との間の等号。無い場合は <see langword="null"/>。</param>
/// <param name="defaultValue">既定値。無い場合は <see langword="null"/>。</param>
public sealed class ParameterSyntax(
    ImmutableArray<ShaderSyntaxToken> modifierTokens,
    TypeSyntax type,
    ShaderSyntaxToken nameToken,
    ImmutableArray<ShaderSyntaxToken> arrayRankTokens,
    ImmutableArray<SemanticSyntax> semantics,
    ShaderSyntaxToken? equalsToken,
    ExpressionSyntax? defaultValue) : ShaderSyntaxNode
{
    /// <summary>修飾子のトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> ModifierTokens { get; } = modifierTokens;

    /// <summary>型。</summary>
    public TypeSyntax Type { get; } = type;

    /// <summary>仮引数名のトークン。</summary>
    public ShaderSyntaxToken NameToken { get; } = nameToken;

    /// <summary>仮引数名。</summary>
    public string Name => NameToken.Text;

    /// <summary>配列の次元を表すトークン (仮引数名の後ろに書いたもの)。</summary>
    /// <remarks>型の側に書いた配列 (GLSL の <c>float[3] p</c>) は含まない。配列かどうかは <see cref="IsArray"/> で調べる。</remarks>
    public ImmutableArray<ShaderSyntaxToken> ArrayRankTokens { get; } = arrayRankTokens;

    /// <summary>配列の仮引数かどうか。型の側に書いた配列 (GLSL の <c>float[3] p</c>) も含む。</summary>
    public bool IsArray => !AllArrayRanks.IsEmpty;

    /// <summary>配列の次元の数。配列でなければ 0。</summary>
    public int ArrayDimensions => ShaderSyntaxFacts.CountArrayDimensions(AllArrayRanks);

    /// <summary>可変長テンプレートの仮引数のパック (HLSL 202x の <c>Rest... Others</c>) か。0 個以上の実引数を受け取る。</summary>
    internal bool IsPack { get; init; }

    /// <summary>名前も配列の次元もない <c>void</c> か。</summary>
    internal bool IsAbsenceMarker => Type.Name == "void" && (NameToken.IsMissing || NameToken.Text.Length == 0) && !Type.IsPointer && AllArrayRanks.IsEmpty;

    /// <summary>仮引数の属性 (ワークグラフの <c>[MaxRecords(2)]</c>)。</summary>
    internal ImmutableArray<AttributeSyntax> Attributes { get; init; } = [];

    /// <summary>配列の要素の総数を求める。</summary>
    /// <param name="length">要素の総数。</param>
    /// <returns>数として書かれていた場合は <see langword="true"/>。</returns>
    /// <remarks>多次元は次元の積になる。長さが式で書かれている場合は求まらない。</remarks>
    public bool TryGetArrayLength(out int length)
        => ShaderSyntaxFacts.TryGetArrayLength(AllArrayRanks, out length);

    /// <summary>仮引数名の後ろと、型の側 (GLSL) に書いた配列の次元。</summary>
    internal ImmutableArray<ShaderSyntaxToken> AllArrayRanks
        => Type.ArrayRanks.IsEmpty ? ArrayRankTokens : [.. ArrayRankTokens, .. Type.ArrayRanks];

    /// <summary>セマンティクス。</summary>
    public ImmutableArray<SemanticSyntax> Semantics { get; } = semantics;

    /// <summary>既定値との間の等号。</summary>
    public ShaderSyntaxToken? EqualsToken { get; } = equalsToken;

    /// <summary>既定値。</summary>
    public ExpressionSyntax? DefaultValue { get; } = defaultValue;

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        foreach (AttributeSyntax attribute in Attributes)
        {
            yield return attribute;
        }

        foreach (ShaderSyntaxToken modifier in ModifierTokens)
        {
            yield return modifier;
        }

        yield return Type;
        yield return NameToken;

        foreach (ShaderSyntaxToken token in ArrayRankTokens)
        {
            yield return token;
        }

        foreach (SemanticSyntax semantic in Semantics)
        {
            yield return semantic;
        }

        if (EqualsToken is not null)
        {
            yield return EqualsToken;
        }

        if (DefaultValue is not null)
        {
            yield return DefaultValue;
        }
    }
}

/// <summary>関数の宣言または定義。</summary>
/// <param name="attributes">属性。</param>
/// <param name="modifierTokens">修飾子。</param>
/// <param name="returnType">戻り値の型。</param>
/// <param name="nameToken">関数名。</param>
/// <param name="openParen">開き括弧。</param>
/// <param name="parameters">仮引数。区切りのカンマを含む。</param>
/// <param name="closeParen">閉じ括弧。</param>
/// <param name="semantics">戻り値のセマンティクス。</param>
/// <param name="body">本体。プロトタイプ宣言の場合は <see langword="null"/>。</param>
/// <param name="semicolonToken">プロトタイプ宣言の終端のセミコロン。</param>
/// <param name="qualifierTokens">
/// 構造体の外で書いたメソッドの定義 (<c>uint Wave::GetIndex() { ... }</c>) の、関数名の前の修飾。<c>Wave</c> と <c>::</c> が交互に並ぶ。
/// ふつうの関数では空。
/// </param>
/// <param name="operatorTokens">
/// 演算子の多重定義 (HLSL 2021 の <c>Complex operator+(Complex other)</c>) の、<c>operator</c> に続く記号。
/// <paramref name="nameToken"/> は <c>operator</c> になる。ふつうの関数では空。
/// </param>
/// <param name="specializationTokens">
/// 明示的な特殊化 (HLSL 2021 の <c>template&lt;&gt; float Twice&lt;float&gt;(float x)</c>) の、関数名に付く型引数。山括弧を含む。
/// ふつうの関数では空。
/// </param>
public sealed class FunctionDeclarationSyntax(
    ImmutableArray<AttributeSyntax> attributes,
    ImmutableArray<ShaderSyntaxToken> modifierTokens,
    TypeSyntax returnType,
    ShaderSyntaxToken nameToken,
    ShaderSyntaxToken openParen,
    ImmutableArray<ShaderNodeOrTokenEntry> parameters,
    ShaderSyntaxToken closeParen,
    ImmutableArray<SemanticSyntax> semantics,
    BlockStatementSyntax? body,
    ShaderSyntaxToken? semicolonToken,
    ImmutableArray<ShaderSyntaxToken> qualifierTokens = default,
    ImmutableArray<ShaderSyntaxToken> operatorTokens = default,
    ImmutableArray<ShaderSyntaxToken> specializationTokens = default) : DeclarationSyntax
{
    /// <summary>
    /// 名前の後ろに書いたジェネリックの仮引数の並び (Slang の <c>&lt;T : IFoo, let N : int&gt;</c>、<c>__generic&lt;…&gt;</c>)。
    /// 山括弧を含む。無ければ空。
    /// </summary>
    /// <remarks>構文木にはせず、トークンのまま持つ (子のトークンには入れない)。HLSL・GLSL の木では常に空である。</remarks>
    public ImmutableArray<ShaderSyntaxToken> GenericParameterTokens { get; init; } = [];

    /// <summary>仮引数の後ろに const を書いたメソッド (HLSL 202x の <c>int get() const</c>) か。const の有無だけが違うメソッドは別の多重定義である。</summary>
    internal bool IsConstMethod { get; init; }

    /// <summary>ジェネリックの仮引数の並びのうち、可変長の型の名前 (<c>each T</c> の <c>T</c>)。</summary>
    public IEnumerable<string> GenericPackNames
        => GenericParameterTokens.IsEmpty
            ? []
            : GenericParameterTokens.Select((t, i) => (t, i))
                .Where(p => p.t.Text == "each" && p.i + 1 < GenericParameterTokens.Length && GenericParameterTokens[p.i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
                .Select(p => GenericParameterTokens[p.i + 1].Text);
    /// <summary>明示的な特殊化の、関数名に付く型引数 (山括弧を含む)。ふつうの関数では空。</summary>
    public ImmutableArray<ShaderSyntaxToken> SpecializationTokens { get; } = specializationTokens.IsDefault ? [] : specializationTokens;

    /// <summary>関数名の前の修飾 (<c>Wave</c> と <c>::</c>)。ふつうの関数では空。</summary>
    /// <remarks>
    /// 修飾があるのは、構造体の中で宣言したメソッドを外で定義したものである。
    /// SRP の <c>ThreadingEmuImpl.hlsl</c> が <c>uint Wave::GetIndex() { return indexW; }</c> と書いていて、D3D11 でもコンパイルされる。
    /// グローバルな関数ではないので、関数の表には載せない。
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> QualifierTokens { get; } = qualifierTokens.IsDefault ? [] : qualifierTokens;

    /// <summary>構造体のメソッドを外で定義したものかどうか。</summary>
    public bool IsMethodDefinition => !QualifierTokens.IsEmpty;

    /// <summary>メソッドを持つ構造体の名前。メソッドの定義でなければ <see langword="null"/>。</summary>
    public string? OwnerName => QualifierTokens.Length >= 2 ? QualifierTokens[^2].Text : null;

    /// <summary>属性。</summary>
    public ImmutableArray<AttributeSyntax> Attributes { get; } = attributes;

    /// <summary>修飾子のトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> ModifierTokens { get; } = modifierTokens;

    /// <summary>戻り値の型。</summary>
    public TypeSyntax ReturnType { get; } = returnType;

    /// <summary>関数名のトークン。演算子の多重定義では <c>operator</c>。</summary>
    public ShaderSyntaxToken NameToken { get; } = nameToken;

    /// <summary>演算子の多重定義の、<c>operator</c> に続く記号 (<c>+</c>、<c>[</c> と <c>]</c> など)。ふつうの関数では空。</summary>
    public ImmutableArray<ShaderSyntaxToken> OperatorTokens { get; } = operatorTokens.IsDefault ? [] : operatorTokens;

    /// <summary>演算子の多重定義かどうか。</summary>
    public bool IsOperator => !OperatorTokens.IsEmpty;

    /// <summary>関数名。演算子の多重定義では <c>operator+</c> のように記号を続けた名前。</summary>
    public string Name => IsOperator
        ? NameToken.Text + string.Concat(OperatorTokens.Select(t => t.Text))
        : NameToken.Text;

    /// <summary>開き括弧。</summary>
    public ShaderSyntaxToken OpenParen { get; } = openParen;

    /// <summary>仮引数。区切りのカンマを含む。</summary>
    public ImmutableArray<ShaderNodeOrTokenEntry> Parameters { get; } = parameters;

    /// <summary>閉じ括弧。</summary>
    public ShaderSyntaxToken CloseParen { get; } = closeParen;

    /// <summary>戻り値のセマンティクス。</summary>
    public ImmutableArray<SemanticSyntax> Semantics { get; } = semantics;

    /// <summary>本体。プロトタイプ宣言の場合は <see langword="null"/>。</summary>
    public BlockStatementSyntax? Body { get; } = body;

    /// <summary>プロトタイプ宣言の終端のセミコロン。</summary>
    public ShaderSyntaxToken? SemicolonToken { get; } = semicolonToken;

    /// <summary>本体を持つ定義かどうか。</summary>
    /// <remarks>
    /// GLSL の GL_EXT_spirv_intrinsics の <c>spirv_instruction(...)</c> を付けた宣言も定義である。
    /// 本体は無く、SPIR-V の命令がそのまま関数の中身になる。
    /// </remarks>
    public bool IsDefinition => Body is not null || ModifierTokens.Any(m => m.Text == "spirv_instruction");

    /// <summary>区切りのカンマを除いた仮引数。仮引数が存在しないことを表す <c>(void)</c> の場合は空。</summary>
    public IEnumerable<ParameterSyntax> ParameterList
        => _parameterList ??= FindParameters();

    /// <summary><see cref="ParameterList"/> を、複製せずに配列として返す。</summary>
    internal ImmutableArray<ParameterSyntax> ParameterArray => ImmutableCollectionsMarshal.AsImmutableArray(_parameterList ??= FindParameters());

    private ParameterSyntax[]? _parameterList;

    private ParameterSyntax[] FindParameters()
        => Parameters is [{ Node: ParameterSyntax { IsAbsenceMarker: true } }] ? [] : Parameters.Select(p => p.Node).OfType<ParameterSyntax>().ToArray();

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        foreach (AttributeSyntax attribute in Attributes)
        {
            yield return attribute;
        }

        foreach (ShaderSyntaxToken modifier in ModifierTokens)
        {
            yield return modifier;
        }

        yield return ReturnType;

        foreach (ShaderSyntaxToken qualifier in QualifierTokens)
        {
            yield return qualifier;
        }

        yield return NameToken;

        foreach (ShaderSyntaxToken symbol in OperatorTokens)
        {
            yield return symbol;
        }

        foreach (ShaderSyntaxToken token in SpecializationTokens)
        {
            yield return token;
        }

        yield return OpenParen;

        foreach (ShaderNodeOrTokenEntry parameter in Parameters)
        {
            yield return parameter.ToNodeOrToken();
        }

        yield return CloseParen;

        foreach (SemanticSyntax semantic in Semantics)
        {
            yield return semantic;
        }

        if (Body is not null)
        {
            yield return Body;
        }

        if (SemicolonToken is not null)
        {
            yield return SemicolonToken;
        }
    }
}

/// <summary>構造体の宣言。</summary>
/// <param name="keyword"><c>struct</c> キーワード。</param>
/// <param name="nameToken">構造体名。無名の場合は <see langword="null"/>。</param>
/// <param name="openBrace">開き波括弧。</param>
/// <param name="members">メンバー。</param>
/// <param name="closeBrace">閉じ波括弧。</param>
/// <param name="declarators">構造体宣言に続く変数宣言子。</param>
/// <param name="semicolonToken">終端のセミコロン。</param>
/// <param name="colonToken">
/// 継承 (HLSL 2021 の <c>struct D : B</c>) の <c>:</c>。継承していなければ <see langword="null"/>。
/// </param>
/// <param name="baseType">継承する構造体の型 (<c>B</c> / <c>Box&lt;T&gt;</c>)。継承していなければ <see langword="null"/>。</param>
/// <param name="specializationTokens">
/// 明示的な特殊化 (<c>template&lt;&gt; struct Box&lt;float&gt;</c>) の、構造体名に付く型引数。山括弧を含む。ふつうの構造体では空。
/// </param>
/// <remarks>HLSL 2021 の <c>class</c> と <c>interface</c> も同じ形で表す。<see cref="Keyword"/> がそのキーワードになる。</remarks>
public sealed class StructDeclarationSyntax(
    ShaderSyntaxToken keyword,
    ShaderSyntaxToken? nameToken,
    ShaderSyntaxToken openBrace,
    ImmutableArray<DeclarationSyntax> members,
    ShaderSyntaxToken closeBrace,
    ImmutableArray<ShaderNodeOrTokenEntry> declarators,
    ShaderSyntaxToken semicolonToken,
    ShaderSyntaxToken? colonToken = null,
    TypeSyntax? baseType = null,
    ImmutableArray<ShaderSyntaxToken> specializationTokens = default) : DeclarationSyntax
{
    /// <summary>
    /// 名前の後ろに書いたジェネリックの仮引数の並び (Slang の <c>&lt;T : IFoo, let N : int&gt;</c>、<c>__generic&lt;…&gt;</c>)。
    /// 山括弧を含む。無ければ空。
    /// </summary>
    /// <remarks>構文木にはせず、トークンのまま持つ (子のトークンには入れない)。HLSL・GLSL の木では常に空である。</remarks>
    public ImmutableArray<ShaderSyntaxToken> GenericParameterTokens { get; init; } = [];

    /// <summary>ジェネリックの仮引数の並びのうち、可変長の型の名前 (<c>each T</c> の <c>T</c>)。</summary>
    public IEnumerable<string> GenericPackNames
        => GenericParameterTokens.Select((t, i) => (t, i))
            .Where(p => p.t.Text == "each" && p.i + 1 < GenericParameterTokens.Length && GenericParameterTokens[p.i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            .Select(p => GenericParameterTokens[p.i + 1].Text);
    /// <summary>明示的な特殊化の、構造体名に付く型引数 (山括弧を含む)。ふつうの構造体では空。</summary>
    public ImmutableArray<ShaderSyntaxToken> SpecializationTokens { get; } = specializationTokens.IsDefault ? [] : specializationTokens;

    /// <summary>継承の <c>:</c>。継承していなければ <see langword="null"/>。</summary>
    public ShaderSyntaxToken? ColonToken { get; } = colonToken;

    /// <summary>継承する構造体の型。継承していなければ <see langword="null"/>。</summary>
    public TypeSyntax? BaseType { get; } = baseType;

    /// <summary>継承する構造体の名前 (型引数を除く)。継承していなければ <see langword="null"/>。</summary>
    /// <remarks>基底のフィールドとメソッドは、この構造体のメンバーとしても使える。</remarks>
    public string? BaseTypeName => BaseType?.NameToken.Text;

    /// <summary>宣言に書いた順の、すべての継承元 (<c>struct A : Base, IFoo</c>)。<see cref="BaseType"/> を含む。</summary>
    internal ImmutableArray<TypeSyntax> BaseTypes { get; init; } = baseType is null ? [] : [baseType];

    /// <summary>キーワードの後ろの属性 (<c>struct [raypayload] P</c>)。子のノードには含めない。</summary>
    internal ImmutableArray<AttributeSyntax> Attributes { get; init; } = [];

    /// <summary>キーワードの前の修飾子。</summary>
    /// <remarks>
    /// <para>
    /// 構造体の前の修飾子は、続けて宣言した変数に付く (GLSL の <c>const struct S { float f; } s = S(1.0);</c>)。
    /// </para>
    /// <para>
    /// GLSL のインスタンスの名前を持つインターフェースブロック (<c>layout(std140) uniform UBO { mat4 m; } ubo;</c>) は、
    /// 構造体と、それに続けて宣言した変数 (<c>struct UBO { mat4 m; } ubo;</c>) と同じ形で表す。
    /// そのとき、最後の修飾子 (<c>uniform</c>) を <see cref="Keyword"/> に、それより前 (<c>layout(std140)</c>) をここに置く。
    /// </para>
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> Modifiers { get; init; } = [];

    /// <summary>構造体の typedef (<c>typedef struct { … } S, T[2];</c>) の別名。子のトークンには含めない。</summary>
    internal ImmutableArray<ShaderSyntaxToken> AliasTokens { get; init; } = [];

    /// <summary><c>struct</c> キーワード。GLSL のインターフェースブロックでは、ブロックを作る修飾子 (<c>uniform</c> など)。</summary>
    public ShaderSyntaxToken Keyword { get; } = keyword;

    /// <summary>構造体名のトークン。</summary>
    public ShaderSyntaxToken? NameToken { get; } = nameToken;

    /// <summary>構造体名。無名の場合は空文字列。</summary>
    /// <remarks><see cref="NameOverride"/> があればそれを返す。</remarks>
    public string Name => NameOverride ?? NameToken?.Text ?? string.Empty;

    /// <summary>型の名前を、名前のトークンとは別にするときの名前。</summary>
    /// <remarks>
    /// GLSL のインスタンスの名前を持つインターフェースブロックのブロックの名前は、型の名前ではない。
    /// 入力と出力に同じ名前のブロックを置ける (ジオメトリシェーダーの <c>in block { … } In[]; out block { … } Out;</c>)。
    ///  修飾子と合わせた名前 (<c>in block</c>) を型の名前にして、入力と出力を分ける。
    /// </remarks>
    public string? NameOverride { get; init; }

    /// <summary>開き波括弧。</summary>
    public ShaderSyntaxToken OpenBrace { get; } = openBrace;

    /// <summary>メンバー。</summary>
    public ImmutableArray<DeclarationSyntax> Members { get; } = members;

    /// <summary>閉じ波括弧。</summary>
    public ShaderSyntaxToken CloseBrace { get; } = closeBrace;

    /// <summary>構造体宣言に続く変数宣言子。</summary>
    public ImmutableArray<ShaderNodeOrTokenEntry> Declarators { get; } = declarators;

    /// <summary>終端のセミコロン。</summary>
    public ShaderSyntaxToken SemicolonToken { get; } = semicolonToken;

    /// <summary>メンバーだけを変更した宣言を作る。</summary>
    internal StructDeclarationSyntax WithMembers(ImmutableArray<DeclarationSyntax> replaced)
        => new(Keyword, NameToken, OpenBrace, replaced, CloseBrace, Declarators, SemicolonToken, ColonToken, BaseType, SpecializationTokens)
        {
            GenericParameterTokens = GenericParameterTokens,
            BaseTypes = BaseTypes,
            Attributes = Attributes,
            Modifiers = Modifiers,
            NameOverride = NameOverride,
            AliasTokens = AliasTokens,
            LeadingAttributes = LeadingAttributes,
        };

    /// <summary>メンバーのうち変数宣言であるもの。</summary>
    public IEnumerable<VariableDeclarationSyntax> Fields => Members.OfType<VariableDeclarationSyntax>();

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        foreach (ShaderSyntaxToken modifier in Modifiers)
        {
            yield return modifier;
        }

        yield return Keyword;

        if (NameToken is not null)
        {
            yield return NameToken;
        }

        foreach (ShaderSyntaxToken token in SpecializationTokens)
        {
            yield return token;
        }

        if (ColonToken is not null)
        {
            yield return ColonToken;
        }

        foreach (TypeSyntax parent in BaseTypes)
        {
            yield return parent;
        }

        yield return OpenBrace;

        foreach (DeclarationSyntax member in Members)
        {
            yield return member;
        }

        yield return CloseBrace;

        foreach (ShaderNodeOrTokenEntry declarator in Declarators)
        {
            yield return declarator.ToNodeOrToken();
        }

        yield return SemicolonToken;
    }
}

/// <summary><c>typedef</c> の宣言。</summary>
/// <param name="keyword"><c>typedef</c> キーワード。</param>
/// <param name="tokens">型と別名を表すトークン。</param>
/// <param name="semicolonToken">終端のセミコロン。</param>
/// <remarks>内容をトークン列として保持するにとどめる。typedef は解析対象のシェーダーでは稀にしか現れず、構文木にしても現時点で使う先が無い。</remarks>
public sealed class TypedefDeclarationSyntax(
    ShaderSyntaxToken keyword,
    ImmutableArray<ShaderSyntaxToken> tokens,
    ShaderSyntaxToken semicolonToken) : DeclarationSyntax
{
    /// <summary><c>typedef</c> キーワード。</summary>
    public ShaderSyntaxToken Keyword { get; } = keyword;

    /// <summary>型と別名を表すトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> Tokens { get; } = tokens;

    /// <summary>終端のセミコロン。</summary>
    public ShaderSyntaxToken SemicolonToken { get; } = semicolonToken;

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        yield return Keyword;

        foreach (ShaderSyntaxToken token in Tokens)
        {
            yield return token;
        }

        yield return SemicolonToken;
    }
}

/// <summary><c>enum</c> の宣言 (HLSL 2021)。</summary>
/// <param name="keyword"><c>enum</c> キーワード。</param>
/// <param name="scopeKeyword">
/// <c>enum class</c> / <c>enum struct</c> の <c>class</c> / <c>struct</c>。無ければ <see langword="null"/>。
/// </param>
/// <param name="nameToken">型の名前。無名の場合は <see langword="null"/>。</param>
/// <param name="baseTypeTokens">基になる型の指定 (<c>: uint</c>) のトークン。無ければ空。</param>
/// <param name="openBrace">開き波括弧。</param>
/// <param name="members">列挙子。</param>
/// <param name="closeBrace">閉じ波括弧。</param>
/// <param name="semicolonToken">セミコロン。</param>
/// <remarks>
/// <para>
/// スコープの無い列挙子 (<c>enum Mode { A }</c>) は、外側の名前として見える。
/// <c>A</c> とも <c>Mode::A</c> とも書ける。<c>enum class</c> の列挙子は <c>Mode::A</c> とだけ書ける。
/// </para>
/// <para>
/// HLSL 2018 (Unity) では使えない。パーサーは HLSL 2021 のときだけこのノードを作り、2018 では HL0003 を報告して読み飛ばす。
/// </para>
/// </remarks>
public sealed class EnumDeclarationSyntax(
    ShaderSyntaxToken keyword,
    ShaderSyntaxToken? scopeKeyword,
    ShaderSyntaxToken? nameToken,
    ImmutableArray<ShaderSyntaxToken> baseTypeTokens,
    ShaderSyntaxToken openBrace,
    ImmutableArray<EnumMemberSyntax> members,
    ShaderSyntaxToken closeBrace,
    ShaderSyntaxToken semicolonToken) : DeclarationSyntax
{
    /// <summary><c>enum</c> キーワード。</summary>
    public ShaderSyntaxToken Keyword { get; } = keyword;

    /// <summary><c>enum class</c> / <c>enum struct</c> の後ろのキーワード。無ければ <see langword="null"/>。</summary>
    public ShaderSyntaxToken? ScopeKeyword { get; } = scopeKeyword;

    /// <summary>列挙子が型の名前で修飾しないと見えない (<c>enum class</c>) か。</summary>
    public bool IsScoped => ScopeKeyword is not null;

    /// <summary>
    /// 列挙子を型の名前で修飾しないと書けないか。
    /// <c>enum class</c> のほか、Slang の <c>[UnscopedEnum]</c> の無い <c>enum</c> もそうである(名前の見え方だけ。
    /// 値の変換の決まりは <see cref="IsScoped"/> で決める)。
    /// </summary>
    public bool MembersNeedQualification => IsScoped || QualifiedByDefault;

    /// <summary><c>enum class</c> と書かなくても、列挙子に修飾が要るか (Slang の既定)。</summary>
    public bool QualifiedByDefault { get; init; }

    /// <summary>型の名前のトークン。無名の場合は <see langword="null"/>。</summary>
    public ShaderSyntaxToken? NameToken { get; } = nameToken;

    /// <summary>型の名前。無名の場合は空文字列。</summary>
    public string Name => NameOverride ?? NameToken?.Text ?? string.Empty;

    /// <summary>配列の別名だけを付けた名前のない列挙型 (<c>typedef enum { … } E[2];</c>) に使用する名前。</summary>
    internal string? NameOverride { get; init; }

    /// <summary>列挙型の typedef (<c>typedef enum { … } E, F;</c>) の別名。子のトークンには含めない。</summary>
    internal ImmutableArray<ShaderSyntaxToken> AliasTokens { get; init; } = [];

    /// <summary>基になる型の指定 (<c>: uint</c>) のトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> BaseTypeTokens { get; } = baseTypeTokens;

    /// <summary>開き波括弧。</summary>
    public ShaderSyntaxToken OpenBrace { get; } = openBrace;

    /// <summary>列挙子。</summary>
    public ImmutableArray<EnumMemberSyntax> Members { get; } = members;

    /// <summary>閉じ波括弧。</summary>
    public ShaderSyntaxToken CloseBrace { get; } = closeBrace;

    /// <summary>宣言に続けて宣言した変数 (<c>enum Mode { … } g_mode;</c>) と区切りのカンマ。</summary>
    internal ImmutableArray<ShaderNodeOrTokenEntry> Declarators { get; init; } = [];

    /// <summary>宣言に続けて宣言した変数。</summary>
    internal IEnumerable<VariableDeclaratorSyntax> Variables => Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>();

    /// <summary>セミコロン。</summary>
    public ShaderSyntaxToken SemicolonToken { get; } = semicolonToken;

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        yield return Keyword;

        if (ScopeKeyword is not null)
        {
            yield return ScopeKeyword;
        }

        if (NameToken is not null)
        {
            yield return NameToken;
        }

        foreach (ShaderSyntaxToken token in BaseTypeTokens)
        {
            yield return token;
        }

        yield return OpenBrace;

        foreach (EnumMemberSyntax member in Members)
        {
            yield return member;
        }

        yield return CloseBrace;

        foreach (ShaderNodeOrTokenEntry entry in Declarators)
        {
            yield return entry.ToNodeOrToken();
        }

        yield return SemicolonToken;
    }
}

/// <summary>列挙子 1 つ。</summary>
/// <param name="nameToken">名前。</param>
/// <param name="equalsToken">値を与える <c>=</c>。無ければ <see langword="null"/>。</param>
/// <param name="value">値の式。無ければ <see langword="null"/>。</param>
/// <param name="commaToken">後ろのカンマ。最後の列挙子では無いことがある。</param>
public sealed class EnumMemberSyntax(
    ShaderSyntaxToken nameToken,
    ShaderSyntaxToken? equalsToken,
    ExpressionSyntax? value,
    ShaderSyntaxToken? commaToken) : ShaderSyntaxNode
{
    /// <summary>名前のトークン。</summary>
    public ShaderSyntaxToken NameToken { get; } = nameToken;

    /// <summary>名前。</summary>
    public string Name => NameToken.Text;

    /// <summary>値を与える <c>=</c>。</summary>
    public ShaderSyntaxToken? EqualsToken { get; } = equalsToken;

    /// <summary>値の式。</summary>
    public ExpressionSyntax? Value { get; } = value;

    /// <summary>後ろのカンマ。</summary>
    public ShaderSyntaxToken? CommaToken { get; } = commaToken;

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        yield return NameToken;

        if (EqualsToken is not null)
        {
            yield return EqualsToken;
        }

        if (Value is not null)
        {
            yield return Value;
        }

        if (CommaToken is not null)
        {
            yield return CommaToken;
        }
    }
}

/// <summary>解釈できなかった宣言。</summary>
/// <param name="tokens">解析を省略したトークン。</param>
public sealed class IncompleteDeclarationSyntax(ImmutableArray<ShaderSyntaxToken> tokens) : DeclarationSyntax
{
    /// <summary>解析を省略したトークン。</summary>
    public ImmutableArray<ShaderSyntaxToken> Tokens { get; } = tokens;

    /// <summary>本体の中を宣言として読んだもの (Slang の <c>extension</c> の本体のメンバー)。読んでいなければ空。</summary>
    /// <remarks>
    /// 子のノードには含めない。拡張する構造体を特定できる場合は、本体の関数をその構造体のメンバーに追加するため、通常の検査の対象になる。
    /// 特定できない場合に子に含めると、本体の中の名前を「宣言されていない」と誤って報告する。
    /// </remarks>
    public ImmutableArray<DeclarationSyntax> BodyMembers { get; init; } = [];

    /// <summary>表明の中の <c>__decltype(式)</c> の式。</summary>
    /// <remarks>子のノードには、式のトークンの代わりにこの式が入る。</remarks>
    internal ImmutableArray<(int Start, int Length, ExpressionSyntax Expression)> TypeOperands { get; init; } = [];

    /// <summary>Slang の <c>property</c> と <c>__subscript</c> の、本体のある accessor を、同じ仮引数と戻り値の関数にしたもの。</summary>
    /// <remarks>子のノードには含めない。構文解析が、同じ型のメンバーとして宣言の後ろに追加する。</remarks>
    internal ImmutableArray<FunctionDeclarationSyntax> AccessorFunctions { get; init; } = [];

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        int next = 0;

        foreach ((int start, int length, ExpressionSyntax expression) in TypeOperands)
        {
            for (; next < start; next++)
            {
                yield return Tokens[next];
            }

            yield return expression;
            next = start + length;
        }

        for (; next < Tokens.Length; next++)
        {
            yield return Tokens[next];
        }
    }
}

/// <summary><c>template</c> の宣言 (HLSL 2021)。<c>template&lt;typename T&gt;</c> に続く関数か構造体を持つ。</summary>
/// <param name="keyword"><c>template</c> キーワード。</param>
/// <param name="openAngle">型引数の並びの開き山括弧。</param>
/// <param name="parameterTokens">型引数の並び (<c>typename T, uint N = 4</c>) のトークン。カンマを含む。</param>
/// <param name="closeAngle">型引数の並びの閉じ山括弧。</param>
/// <param name="declaration">型引数を使う宣言 (関数か構造体)。</param>
/// <remarks>型引数 (<c>T</c>) を含む型は、使う側で何に置き換わるかが決まるまで分からない。検査はそうした型を「分からない型」として扱う。</remarks>
public sealed class TemplateDeclarationSyntax(
    ShaderSyntaxToken keyword,
    ShaderSyntaxToken openAngle,
    ImmutableArray<ShaderSyntaxToken> parameterTokens,
    ShaderSyntaxToken closeAngle,
    DeclarationSyntax declaration) : DeclarationSyntax
{
    /// <summary><c>template</c> キーワード。</summary>
    public ShaderSyntaxToken Keyword { get; } = keyword;

    /// <summary>型引数の並びの開き山括弧。</summary>
    public ShaderSyntaxToken OpenAngle { get; } = openAngle;

    /// <summary>型引数の並びのトークン。カンマを含む。</summary>
    public ImmutableArray<ShaderSyntaxToken> ParameterTokens { get; } = parameterTokens;

    /// <summary>型引数の並びの閉じ山括弧。</summary>
    public ShaderSyntaxToken CloseAngle { get; } = closeAngle;

    /// <summary>型引数を使う宣言 (関数か構造体)。</summary>
    public DeclarationSyntax Declaration { get; } = declaration;

    /// <summary>型引数の名前 (<c>typename T, uint N</c> の <c>T</c> と <c>N</c>)。</summary>
    /// <remarks>カンマで区切った 1 つずつの、既定値 (<c>=</c> の後ろ) より前にある最後の名前である。</remarks>
    public ImmutableArray<string> ParameterNames { get; } = ReadParameterNames(parameterTokens);

    /// <inheritdoc/>
    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        yield return Keyword;
        yield return OpenAngle;

        foreach (ShaderSyntaxToken token in ParameterTokens)
        {
            yield return token;
        }

        yield return CloseAngle;
        yield return Declaration;
    }

    /// <summary>型引数の並びから、型引数の名前を読む。</summary>
    /// <param name="tokens">型引数の並びのトークン。</param>
    /// <returns>型引数の名前。</returns>
    private static ImmutableArray<string> ReadParameterNames(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        ImmutableArray<string>.Builder names = ImmutableArray.CreateBuilder<string>();
        string? last = null;
        bool inDefault = false;
        int depth = 0;

        foreach (ShaderSyntaxToken token in tokens)
        {
            switch (token.Kind)
            {
                case ShaderSyntaxKind.LessThanToken:
                    depth++;
                    break;

                case ShaderSyntaxKind.GreaterThanToken:
                    depth--;
                    break;

                case ShaderSyntaxKind.CommaToken when depth == 0:
                    if (last is not null)
                    {
                        names.Add(last);
                    }

                    last = null;
                    inDefault = false;
                    break;

                case ShaderSyntaxKind.EqualsToken when depth == 0:
                    inDefault = true;
                    break;

                case ShaderSyntaxKind.IdentifierToken when depth == 0 && !inDefault:
                    last = token.Text;
                    break;

                default:
                    break;
            }
        }

        if (last is not null)
        {
            names.Add(last);
        }

        return names.ToImmutable();
    }
}
