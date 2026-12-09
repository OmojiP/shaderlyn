using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>言語の型システム (型と組み込み関数。計画の D3)。意味解析・ルール・言語サーバーは、型の名前や組み込み関数をここから尋ねる。</summary>
/// <remarks>
/// <para>
/// 言語に依らないのは、型の分類 (<see cref="ShaderTypeClass"/>) と数値の形 (<see cref="ShaderNumericShape"/>) である。
/// HLSL の <c>float3</c> も GLSL の <c>vec3</c> も、要素が <c>float</c> で 3 成分のベクトルである。
/// 言語が答えるのは、名前と形の対応、暗黙の変換、組み込み関数と定数、成分の名前である。
/// </para>
/// <para>
/// 解析の対象の言語の型システムは、環境 (<c>IShaderEnvironment.TypeSystem</c>) が与え、<c>compilation.TypeSystem</c> で引ける。
/// </para>
/// </remarks>
public abstract class ShaderTypeSystem
{
    // --------------------------------------------------------------------
    // 型の名前と形
    // --------------------------------------------------------------------

    /// <summary>型の名前を分類する。</summary>
    /// <returns>分類。知らない名前は <see cref="ShaderTypeClass.Unknown"/>。</returns>
    public abstract ShaderTypeClass Classify(string? typeName);

    /// <summary>
    /// 言語の組み込みの型の名前かを判定する。
    /// <see cref="Classify"/> が分類しない型 (GLSL の <c>accelerationStructureEXT</c>、<c>coopmat</c> など) も含む。
    /// </summary>
    /// <returns>組み込みの型なら <see langword="true"/>。既定は <see cref="Classify"/> が分類するものだけ。</returns>
    public virtual bool IsBuiltInTypeName(string? name) => Classify(name) != ShaderTypeClass.Unknown;

    /// <summary>数値の型の名前を、形 (要素の型・行・列) に分ける。</summary>
    /// <param name="typeName">型の名前。</param>
    /// <param name="shape">形。</param>
    /// <returns>数値の型なら <see langword="true"/>。</returns>
    public abstract bool TryDescribeNumeric(string? typeName, out ShaderNumericShape shape);

    /// <summary>形から、その言語での型の名前を作る。</summary>
    /// <param name="shape">形。</param>
    /// <returns>型の名前。その言語に無い形なら <see langword="null"/>。</returns>
    public abstract string? Compose(ShaderNumericShape shape);

    /// <summary>要素の型と成分の数から、スカラーかベクトルの型の名前を作る。</summary>
    /// <param name="baseName">要素の型 (<c>float</c> など)。</param>
    /// <param name="components">成分の数。1 ならスカラー。</param>
    /// <returns>型の名前。その言語に無い組み合わせなら <see langword="null"/>。</returns>
    public abstract string? ComposeNumeric(string baseName, int components);

    /// <summary>スカラーかベクトルの型の名前を、要素の型と成分の数に分ける。</summary>
    /// <param name="typeName">型の名前。</param>
    /// <param name="baseName">要素の型。</param>
    /// <param name="components">成分の数。</param>
    /// <returns>スカラーかベクトルなら <see langword="true"/>。</returns>
    public abstract bool TryDecomposeNumeric(string? typeName, out string baseName, out int components);

    /// <summary>2 つの要素の型を混ぜた演算で、結果になる要素の型を返す。</summary>
    /// <param name="left">左の要素の型。</param>
    /// <param name="right">右の要素の型。</param>
    /// <returns>結果の要素の型。決められなければ <see langword="null"/>。</returns>
    public abstract string? GetWiderBaseName(string left, string right);

    /// <summary>ベクトルの成分の名前の組 (HLSL なら <c>xyzw</c> と <c>rgba</c>)。1 つの参照では 1 つの組の文字だけを使える。</summary>
    public abstract ImmutableArray<string> ComponentNameSets { get; }

    // その木の言語のバージョンで使う型システムを返す。既定は自分自身。
    // tree は木。
    // 型システム。
    // GLSL は暗黙の変換が #version とプロファイルで変わる (ES には無い)。式の型を求める束縛器は、木ごとにこれで引き直す。
    internal virtual ShaderTypeSystem ForTree(ShaderSyntaxTree tree) => this;

    // 数値のリテラルの型の名前を求める。
    // token はリテラルのトークン。
    // 型の名前。分からなければ null。
    // 接尾辞の意味が言語で違う (GLSL の lf は double、HLSL の h は half)。
    internal virtual string? GetLiteralTypeName(ShaderSyntaxToken token) => ShaderLiteral.GetTypeName(token);

    // 行列を含む * が行列の積か。false なら成分ごとの積 (HLSL。行列の積は mul)。
    // GLSL は行列の積である。
    // 行列の形 (ShaderNumericShape) は、GLSL の matCxR (C 列 R 行) をRows = C、Columns = R として持つ (HLSL の floatCxR と同じ並び)。
    // この持ち方では、GLSL の a * b は HLSL の mul(b, a) と同じ形の結果になり、m[i] (列) は Columns 成分のベクトルになる。
    internal virtual bool MultipliesMatricesAlgebraically => false;

    // 比較と論理の演算の結果が、いつも 1 つの bool か (GLSL)。false なら成分ごとの bool (HLSL)。
    // GLSL の == はベクトルどうしでも bool を返す。成分ごとの比較は equal などの組み込み関数で書く。
    internal virtual bool ComparesWholeValues => false;

    // == と != の結果が、いつも 1 つの bool か。既定は ComparesWholeValues と同じ。
    // Slang で import glsl; を書くと、== と != だけが GLSL の決まりになる (ベクトルどうしでも bool)。
    internal virtual bool EqualityComparesWholeValues => ComparesWholeValues;

    // 組み込み変数 (GLSL の gl_FragCoord など) の型を引く。
    // 型。組み込み変数でなければ null (既定)。
    // 式の型を求めるとき、宣言の見つからない名前について尋ねる。
    internal virtual ResolvedTypeName? GetBuiltinVariable(string name) => null;

    // 組み込み関数の呼び出しの型を、多重定義の表 (TryResolveIntrinsic) で求めるか (GLSL)。既定は false。
    internal virtual bool ResolvesIntrinsicsByOverloads => false;

    // 組み込み関数の呼び出しの型を、多重定義の表から求める。
    // name は関数の名前。
    // argumentTypes は実引数の型。分からないものは null。
    // resultType は戻り値の型。決まらなければ null。
    // 表で答えたなら true。false なら、決め方の規則 (GetResultShape) で求める (既定)。
    internal virtual bool TryResolveIntrinsic(string name, ImmutableArray<string?> argumentTypes, out string? resultType)
    {
        resultType = null;
        return false;
    }

    // 関数の呼び出しの実引数に書いたリテラルを、暗黙に変換できない型の仮引数へも変換して渡すか (Godot の f(0) を float の仮引数へ)。既定は渡さない。
    // argument は実引数の式。
    // parameterType は仮引数の型。
    // 変換して渡すなら true。
    internal virtual bool ConvertsLiteralArgument(CFamily.Syntax.ExpressionSyntax argument, string? parameterType) => false;

    // 数値の型のコンストラクタが、最後の引数の余った成分を捨て、行列 1 つから大きさの違う行列を作れるか (GLSL)。false なら、2 つ以上の引数の成分の数がちょうど合わなければならない (HLSL)。
    internal virtual bool ConstructorsDropExtraComponents => false;

    // 配列とベクトルが .length() (結果は int) を持つか (GLSL)。
    internal virtual bool HasLengthMethod => false;

    // --------------------------------------------------------------------
    // 変換
    // --------------------------------------------------------------------

    /// <summary>値の型を、別の型へ暗黙に変換できるかを判定する。</summary>
    /// <param name="valueType">値の型。</param>
    /// <param name="targetType">変換先の型。</param>
    /// <param name="exact">型が同じであることを求めるなら <see langword="true"/>。</param>
    /// <returns>変換できる、またはどちらかの型が分からなければ <see langword="true"/>。</returns>
    public abstract bool IsConvertible(string? valueType, string? targetType, bool exact = false);

    /// <summary>値の形を、別の形へ暗黙に変換できるかを判定する。</summary>
    /// <param name="value">値の形。</param>
    /// <param name="target">変換先の形。</param>
    /// <param name="exact">形が同じであることを求めるなら <see langword="true"/>。</param>
    /// <returns>変換できれば <see langword="true"/>。</returns>
    public abstract bool IsConvertible(ShaderNumericShape value, ShaderNumericShape target, bool exact);

    /// <summary>変換で成分が切り捨てられるかを判定する。</summary>
    /// <param name="valueType">値の型。</param>
    /// <param name="targetType">変換先の型。</param>
    /// <returns>切り捨てられると分かれば <see langword="true"/>。</returns>
    public abstract bool IsTruncating(string? valueType, string? targetType);

    // --------------------------------------------------------------------
    // 組み込み
    // --------------------------------------------------------------------

    /// <summary>その名前が、あらかじめ定義されている定数かを判定する。</summary>
    /// <returns>定義済みの定数なら <see langword="true"/>。</returns>
    public abstract bool IsKnownConstant(string? name);

    /// <summary>その名前が、その木の言語のバージョンで使える組み込み関数かを判定する。</summary>
    /// <param name="name">名前。</param>
    /// <param name="tree">名前を使っている木。言語のバージョン (HLSL ならコンパイラと HLSL のバージョン) はここから読む。</param>
    /// <returns>組み込み関数なら <see langword="true"/>。</returns>
    public abstract bool IsKnownFunction(string? name, ShaderSyntaxTree tree);

    /// <summary>組み込み関数の名前。補完の候補に出すために使う。</summary>
    public abstract IReadOnlyCollection<string> FunctionNames { get; }

    // 組み込み関数が受け付ける引数の数を引く。
    // name は関数の名前。
    // arity は受け付ける引数の数。
    // 表にあれば true。
    // 表を持たない言語は、引数の数を確かめない (既定)。
    internal virtual bool TryGetIntrinsicArity(string name, out IntrinsicArity arity)
    {
        arity = default;
        return false;
    }

    /// <summary>テクスチャのメソッドが何を返すかを求める。</summary>
    /// <param name="name">メソッドの名前。</param>
    /// <returns>返すもの。表に無ければ <see cref="TextureMethodReturnType.Unknown"/>。</returns>
    public abstract TextureMethodReturnType GetTextureMethodReturnType(string? name);

    /// <summary>テクスチャを読む関数またはメソッドかを判定する。</summary>
    /// <param name="name">関数またはメソッドの名前。</param>
    /// <returns>テクスチャを読むものなら <see langword="true"/>。</returns>
    public abstract bool IsTextureSamplingFunction(string? name);

    /// <summary>組み込み関数の結果の型の決め方を返す。</summary>
    /// <param name="name">関数の名前。</param>
    /// <returns>決め方。表に無ければ <see cref="IntrinsicResultRule.Unknown"/>。</returns>
    public abstract IntrinsicResultRule GetResultShape(string? name);

    /// <summary>引数と同じ形で返す組み込み関数の、結果の要素の型を返す。</summary>
    /// <param name="name">関数の名前。</param>
    /// <returns>要素の型。表に無ければ <see langword="null"/>。</returns>
    public abstract string? GetFixedBaseType(string? name);

    /// <summary>引数によらず決まっている組み込み関数の結果の型を返す。</summary>
    /// <param name="name">関数の名前。</param>
    /// <returns>型。表に無ければ <see langword="null"/>。</returns>
    public abstract string? GetFixedType(string? name);
}
