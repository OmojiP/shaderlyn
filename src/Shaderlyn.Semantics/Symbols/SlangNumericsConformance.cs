using System.Collections.Frozen;

namespace Shaderlyn.Semantics.Symbols;

/// <summary><c>slang.numerics</c> のインターフェイスに、組み込みの数の型が適合するかを判定する。</summary>
/// <remarks>
/// モジュールはマクロと、要素型の制約が 2 つある extension で適合を追加するため、ソースから作成する <see cref="SlangStandardConformance"/> では判定できない。
/// 分類は slangc 2026.19 の計測に基づく。
/// </remarks>
internal static class SlangNumericsConformance
{
    [Flags]
    private enum Element
    {
        Bool = 1,
        Signed = 2,
        Unsigned = 4,
        Floating = 8,
        Integer = Signed | Unsigned,
        SignedArithmetic = Signed | Floating,
        Arithmetic = Integer | Floating,
    }

    /// <summary>適合する形。行列は、整数の要素では適合しない。</summary>
    private enum Shape
    {
        Scalar,
        Vector,
        Matrix,
    }

    private static readonly FrozenDictionary<string, (Element Elements, Shape Largest)> Table = Build(
        (Element.Bool | Element.Arithmetic, Shape.Scalar, "IBuiltinScalarTypeDispatchMarker"),
        (Element.Arithmetic, Shape.Scalar, "IBuiltinScalarShapedType IBuiltinScalarAdditive IBuiltinScalarNumeric IScalarShapedType IEquatable IPartiallyOrdered IScalarAdditive IScalarNumeric"),
        (Element.SignedArithmetic, Shape.Scalar, "IBuiltinScalarSignedNumeric IScalarSignedNumeric"),
        (Element.Integer, Shape.Scalar, "IBuiltinScalarIntegerType ITotallyOrdered IScalarIntegerType"),
        (Element.Unsigned, Shape.Scalar, "IBuiltinScalarUnsignedIntegerType IScalarUnsignedIntegerType"),
        (Element.Signed, Shape.Scalar, "IBuiltinScalarSignedIntegerType IScalarSignedIntegerType"),
        (Element.Floating, Shape.Scalar, "IBuiltinScalarFractional IBuiltinScalarFloatingPointType IBuiltinScalarElementaryFunctions IBuiltinScalarReal"
                                         + " IScalarFractional IScalarFloatingPoint IScalarElementaryFunctions IScalarReal"
                                         + " IScalarDifferentiableFractional IScalarDifferentiableFloatingPoint IScalarDifferentiableElementaryFunctions IScalarDifferentiableReal"),
        (Element.Bool, Shape.Matrix, "IBooleanMask"),
        (Element.Arithmetic, Shape.Matrix, "INumericShapedType IComponentwiseEquatable IComponentwiseOrdered IConstructibleFromBuiltinInteger IAdditive INumeric"),
        (Element.Arithmetic, Shape.Vector, "IDotProduct"),
        (Element.SignedArithmetic, Shape.Matrix, "ISignedNumeric"),
        (Element.Integer, Shape.Vector, "IBitShiftOperations IIntegerType"),
        (Element.Unsigned, Shape.Vector, "IUnsignedIntegerType"),
        (Element.Signed, Shape.Vector, "ISignedIntegerType"),
        (Element.Floating, Shape.Vector, "IDifferentiableDotProduct"),
        (Element.Floating, Shape.Matrix, "IConstructibleFromBuiltinFloatingPoint IFractional IFloatingPoint IExponentialFunctions ITrigonometricFunctions IInverseTrigonometricFunctions"
                                         + " IHyperbolicFunctions IRootFunctions IElementaryFunctions IRealOrderingFunctions IReal"
                                         + " IDifferentiableNumericShapedType IDifferentiableFractional IDifferentiableFloatingPoint IDifferentiableExponentialFunctions"
                                         + " IDifferentiableTrigonometricFunctions IDifferentiableInverseTrigonometricFunctions IDifferentiableHyperbolicFunctions"
                                         + " IDifferentiableRootFunctions IDifferentiableElementaryFunctions IDifferentiableRealOrderingFunctions IDifferentiableReal"));

    /// <summary>複数のインターフェイスの組の別名。利用者の型の適合は、別名の名前だけでは判定できない。</summary>
    private static readonly FrozenSet<string> Composites = new[]
    {
        "IElementaryFunctions", "IScalarElementaryFunctions", "IReal", "IScalarReal",
        "IDifferentiableElementaryFunctions", "IScalarDifferentiableElementaryFunctions", "IDifferentiableReal", "IScalarDifferentiableReal",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary><c>slang.numerics</c> のインターフェイスか。</summary>
    public static bool Contains(string name) => Table.ContainsKey(name);

    /// <summary>複数のインターフェイスの組の別名か。</summary>
    public static bool IsComposite(string name) => Composites.Contains(name);

    /// <summary>組み込みのスカラーの型だけが適合するインターフェイスか。</summary>
    public static bool IsBuiltinOnly(string name) => Table.ContainsKey(name) && name.StartsWith("IBuiltinScalar", StringComparison.Ordinal);

    /// <summary>組み込みの数の型が、インターフェイスに適合するか。</summary>
    /// <param name="element">要素の型 (別名を元の名前にしたもの)。</param>
    /// <param name="vector">ベクトルか。</param>
    /// <param name="matrix">行列か。</param>
    /// <param name="requirement">インターフェイスの名前。<see cref="Contains"/> が true のもの。</param>
    public static bool Conforms(string element, bool vector, bool matrix, string requirement)
    {
        (Element elements, Shape largest) = Table[requirement];
        Element own = element switch
        {
            "bool" => Element.Bool,
            "half" or "float" or "double" => Element.Floating,
            _ => element.StartsWith('u') ? Element.Unsigned : Element.Signed,
        };

        return (elements & own) != 0
               && (matrix ? largest == Shape.Matrix && (own & Element.Integer) == 0 : !vector || largest != Shape.Scalar);
    }

    private static FrozenDictionary<string, (Element, Shape)> Build(params (Element Elements, Shape Largest, string Names)[] rows)
        => rows.SelectMany(r => r.Names.Split(' ').Select(n => KeyValuePair.Create(n, (r.Elements, r.Largest)))).ToFrozenDictionary(StringComparer.Ordinal);
}
