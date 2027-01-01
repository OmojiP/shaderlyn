namespace Shaderlyn.Semantics.Symbols;

/// <summary>HLSL の暗黙の変換が成り立つかを判定する。</summary>
/// <remarks>
/// <para>
/// 1 か所に置く。
/// この判定は引数の受け渡し (CF0401)、代入と初期化 (CF0410)、
/// <c>return</c> (CF0411) の 3 か所で必要になる。
/// 書き写すと、片方だけが規則の追加に追従して食い違う。
/// </para>
/// <para>
/// 確実に誤りと言える向きだけを false にする。
/// HLSL は成分を減らす変換を警告付きで許し、スカラーからの複製も許す。
/// 許さないのは成分が増える向きと、成分の数が違う行列とベクトルの間の変換 (1 行か 1 列の行列を除く) である。
/// 規則は DXC 1.10 と FXC 10.1 で確認した。
/// </para>
/// </remarks>
public static class HlslConversion
{
    /// <summary>値の型を、受け取る側の型へ渡せるかを判定する。</summary>
    /// <param name="valueType">渡す値の型名。</param>
    /// <param name="targetType">受け取る側の型名。</param>
    /// <param name="exact">形が一致していなければならないかどうか。</param>
    /// <returns>渡せない場合だけ <see langword="false"/>。 どちらかの形が分からない場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 型が分からないことは「合っていない」ことの証拠にならない。
    /// 分からないものは通す側に倒す。
    /// </para>
    /// <para>
    /// <c>void</c> だけは別である。
    /// 「分からない」ではなく「値が無い」と分かっている。
    /// <c>clip</c> や <c>sincos</c> の結果を値として使っている箇所がこれに当たる。
    /// </para>
    /// </remarks>
    public static bool IsConvertible(string? valueType, string? targetType, bool exact = false)
        => !string.Equals(valueType, VoidTypeName, StringComparison.Ordinal)
           && (!HlslTypeClassifier.TryDescribeNumeric(valueType, out ShaderNumericShape value)
               || !HlslTypeClassifier.TryDescribeNumeric(targetType, out ShaderNumericShape target)
               || IsConvertible(value, target, exact));

    /// <summary>値を返さない型の名前。</summary>
    private const string VoidTypeName = "void";

    /// <summary>値の形を、受け取る側の形へ渡せるかを判定する。</summary>
    /// <param name="value">渡す値の形。</param>
    /// <param name="target">受け取る側の形。</param>
    /// <param name="exact">形が一致していなければならないかどうか。</param>
    /// <returns>渡せるなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 基底型の違い (<c>half</c> と <c>float</c>) は暗黙に変換されるので見ない。
    /// 見るのは形だけである。
    /// </para>
    /// <para>
    /// <c>out</c> / <c>inout</c> の引数では、値を渡す向きと書き戻す向きの両方が成り立たなければならない。その場合に <paramref name="exact"/> を立てる。
    /// DXC は、スカラーの変数を <c>out float2</c> に渡すことを警告付きで受け付ける (渡すときに複製し、書き戻すときに切り捨てる)。
    /// FXC はこれを誤りにするが、ここでは DXC に合わせて受け付ける。
    /// 逆に、ベクトルか行列の変数を <c>out float</c> に渡すことは、どちらのコンパイラも誤りにする。
    /// </para>
    /// <para>
    /// 行列とベクトルは、成分の数が同じなら互いに渡せる (<c>float2x2</c> と <c>float4</c>)。
    /// 1 行か 1 列の行列 (<c>float1x4</c>・<c>float4x1</c>) はベクトルと同じく、成分を減らす向きにも渡せる。
    /// </para>
    /// </remarks>
    public static bool IsConvertible(ShaderNumericShape value, ShaderNumericShape target, bool exact)
        => exact
            ? IsConvertible(value, target) && IsConvertible(target, value) && (target.Rows * target.Columns > 1 || value.Rows * value.Columns == 1)
            : IsConvertible(value, target);

    /// <summary>値の形を、受け取る側の形へ暗黙に変換できるかを判定する (成分を減らす向きを含む)。</summary>
    private static bool IsConvertible(ShaderNumericShape value, ShaderNumericShape target)
    {
        // スカラーは全成分へ複製される。行列にも渡せる。受け取る側がスカラーなら切り捨てられる。
        if (value.Kind == ShaderNumericKind.Scalar || target.Kind == ShaderNumericKind.Scalar)
        {
            return true;
        }

        int valueCount = value.Rows * value.Columns;
        int targetCount = target.Rows * target.Columns;

        // 成分が 1 つのベクトルと行列 (int1・int1x1) は、スカラーと同じく複製され、切り捨てた先にもなる。
        if (valueCount == 1 || targetCount == 1)
        {
            return true;
        }

        return (value.Kind, target.Kind) switch
        {
            (ShaderNumericKind.Vector, ShaderNumericKind.Vector) => value.Columns >= target.Columns,
            (ShaderNumericKind.Matrix, ShaderNumericKind.Matrix) => value.Rows >= target.Rows && value.Columns >= target.Columns,
            (ShaderNumericKind.Vector, _) => valueCount == targetCount || (IsLine(target) && valueCount >= targetCount),
            _ => valueCount == targetCount || (IsLine(value) && valueCount >= targetCount),
        };
    }

    /// <summary>1 行か 1 列の行列か。</summary>
    private static bool IsLine(ShaderNumericShape shape) => shape.Rows == 1 || shape.Columns == 1;

    /// <summary>二項演算子の両辺の形から、演算の形を求める。</summary>
    /// <param name="left">左辺の形。</param>
    /// <param name="right">右辺の形。</param>
    /// <returns>演算の形 (基底名は揃える前のもの)。両辺の形を揃えられない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 1 成分の値は相手の形に揃う。ベクトルどうしは短いほうに、行列どうしは行と列の両方が小さいほうに揃う (成分が落ちる側は警告 X3206)。
    /// 行列どうしで、どちらの行と列も相手以下にならない組 (<c>float1x2</c> と <c>float2x1</c>) は揃わない。
    /// </para>
    /// <para>
    /// ベクトルと行列は、成分の数が同じなら左辺の形に揃う。1 行か 1 列の行列とベクトルは、成分の少ないほうに揃う。それ以外の組は揃わない。
    /// 規則は DXC 1.10 の構文木の型で、成分が 1 から 4 のすべての形の組を確認した。FXC も同じ組を誤りにする。
    /// </para>
    /// </remarks>
    internal static ShaderNumericShape? CombineOperandShapes(ShaderNumericShape left, ShaderNumericShape right)
    {
        int leftCount = left.Rows * left.Columns;
        int rightCount = right.Rows * right.Columns;

        if (left.Kind == ShaderNumericKind.Scalar || leftCount == 1)
        {
            return right;
        }

        if (right.Kind == ShaderNumericKind.Scalar || rightCount == 1)
        {
            return left;
        }

        return (left.Kind, right.Kind) switch
        {
            (ShaderNumericKind.Vector, ShaderNumericKind.Vector) => left.Columns <= right.Columns ? left : right,
            (ShaderNumericKind.Matrix, ShaderNumericKind.Matrix) when Covers(left, right) => right,
            (ShaderNumericKind.Matrix, ShaderNumericKind.Matrix) when Covers(right, left) => left,
            (ShaderNumericKind.Matrix, ShaderNumericKind.Matrix) => null,
            _ when leftCount == rightCount => left,
            _ when IsLine(left.Kind == ShaderNumericKind.Matrix ? left : right) => leftCount <= rightCount ? left : right,
            _ => null,
        };
    }

    /// <summary>行列 <paramref name="outer"/> の行と列が、どちらも <paramref name="inner"/> 以上か。</summary>
    private static bool Covers(ShaderNumericShape outer, ShaderNumericShape inner) => outer.Rows >= inner.Rows && outer.Columns >= inner.Columns;

    /// <summary>渡せはするが、成分が落ちる変換かどうかを判定する。</summary>
    /// <param name="valueType">渡す値の型名。</param>
    /// <param name="targetType">受け取る側の型名。</param>
    /// <returns>成分が落ちる場合だけ <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// これはコンパイルを妨げない。
    /// HLSL は成分を減らす変換を警告 (fxc の X3206) 付きで通す。
    /// <see cref="IsConvertible(string?, string?, bool)"/> が <see langword="true"/> を返す範囲の中の、
    /// 黙って値が落ちる部分を切り出したものである。
    /// </para>
    /// <para>
    /// スカラーは落ちない。
    /// 全成分へ複製されるので、<c>float</c> を <c>float3</c> へ渡しても失われる値は無い。
    /// </para>
    /// <para>
    /// どちらかの形が分からなければ <see langword="false"/> を返す。
    /// 分からないものを根拠に「値が落ちている」と言ってはならない。
    /// </para>
    /// </remarks>
    public static bool IsTruncating(string? valueType, string? targetType)
        => HlslTypeClassifier.TryDescribeNumeric(valueType, out ShaderNumericShape value)
           && HlslTypeClassifier.TryDescribeNumeric(targetType, out ShaderNumericShape target)
           && value.Kind != ShaderNumericKind.Scalar
           && (value.Rows * value.Columns) > (target.Rows * target.Columns);
}
