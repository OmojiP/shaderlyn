using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>HLSL の多重定義を選ぶときの、実引数を仮引数へ渡す変換の費用。</summary>
/// <remarks>
/// <para>
/// 候補ごとに引数の費用を足し、最も小さい候補が選ばれる。最も小さい候補が複数あれば、あいまいな呼び出しになる。
/// 費用は変換の種類ごとの個数を並べたもので、上位の種類から順に比較する。C++ のような、引数ごとの優劣の比較はしない。
/// </para>
/// <para>規則は、スカラー・ベクトル・行列・リテラルの組を、FXC 10.1 と DXC 1.10 (HLSL 2018・2021・202x、16 ビットの型の有無) で測定したものである。</para>
/// </remarks>
internal static class HlslOverloadCost
{
    /// <summary>種類ごとの個数に使用するビット数。引数が 255 個以下なら、下位の種類から桁が上がらない。</summary>
    private const int CountBits = 8;

    /// <summary>成分の少ない値を複製する。</summary>
    private const ulong Splat = 1;

    /// <summary>値の範囲が広がる変換 (<c>half</c> → <c>float</c> など)。</summary>
    private const ulong Promotion = 1UL << CountBits;

    /// <summary>符号なしから符号付きへの変換。</summary>
    private const ulong ToSigned = 1UL << (CountBits * 2);

    /// <summary>符号付きから符号なしへの変換。</summary>
    private const ulong ToUnsigned = 1UL << (CountBits * 3);

    /// <summary>値の範囲が狭くなる変換 (<c>float</c> → <c>int</c> など)。</summary>
    private const ulong Narrowing = 1UL << (CountBits * 4);

    /// <summary>整数から浮動小数など、種類の変わる変換。</summary>
    private const ulong KindChange = 1UL << (CountBits * 5);

    /// <summary>成分を切り捨てる。</summary>
    private const ulong Truncation = 1UL << (CountBits * 6);

    /// <summary>実引数を仮引数へ渡す費用を求める。</summary>
    /// <param name="value">実引数の型。</param>
    /// <param name="isLiteral">実引数が、接尾辞のない数値だけの式か。</param>
    /// <param name="target">仮引数の型。</param>
    /// <param name="dialect">コンパイラと HLSL のバージョン。</param>
    /// <returns>費用。測定していない型なら <see langword="null"/>。</returns>
    public static ulong? Of(ShaderNumericShape value, bool isLiteral, ShaderNumericShape target, HlslDialect dialect)
    {
        // HLSL 202x では、接尾辞のない数値も int か float の値として扱われる。
        value = value with { BaseName = Canonical(value.BaseName) };
        target = target with { BaseName = Canonical(target.BaseName) };
        bool untyped = isLiteral && value.BaseName != "bool" && !(dialect.LanguageVersion >= HlslLanguageVersion.Hlsl202x);

        if ((untyped ? OfLiteral(value.BaseName, target.BaseName) : OfScalar(value.BaseName, target.BaseName, dialect)) is not { } cost)
        {
            return null;
        }

        int from = value.Rows * value.Columns;
        int to = target.Rows * target.Columns;
        return cost + (from < to ? Splat : from > to ? Truncation : 0);
    }

    private static string Canonical(string name) => name == "dword" ? "uint" : name;

    private static ulong? OfLiteral(string source, string target) => (source, target) switch
    {
        (_, not ("bool" or "int" or "uint" or "int64_t" or "uint64_t" or "int16_t" or "uint16_t" or "half" or "float" or "double"
            or "float16_t" or "min16float" or "min10float" or "min16int" or "min16uint" or "min12int")) => null,
        ("int", "bool") => Narrowing,
        ("int", "int" or "uint" or "int64_t" or "uint64_t" or "int16_t" or "uint16_t") => 0,
        ("int", _) => KindChange,
        ("float", "half" or "float" or "double" or "float16_t") => 0,
        ("float", "min16float" or "min10float") => KindChange,
        ("float", _) => Narrowing,
        _ => null,
    };

    private static ulong? OfScalar(string source, string target, HlslDialect dialect)
    {
        bool fxc = dialect.Compiler == HlslCompiler.Fxc;

        // 16 ビットの型を有効にすると、half は float16_t と同じ型になる。
        if (dialect.Enable16BitTypes)
        {
            source = source == "half" ? "float16_t" : source;
            target = target == "half" ? "float16_t" : target;
        }

        if (source == target)
        {
            return Describe(source) is null ? null : 0;
        }

        if (Describe(source) is not { } from || Describe(target) is not { } to)
        {
            return null;
        }

        // 16 ビットの型を有効にしない場合の half は、整数からの変換も、整数への変換も、float より費用が大きい。
        if (target == "half")
        {
            return (from.Kind, source) switch
            {
                (ScalarKind.Bool, _) => fxc ? KindChange + Narrowing : KindChange,
                (ScalarKind.Floating, "min16float" or "min10float") => Narrowing + Promotion,
                (ScalarKind.Floating, _) => Narrowing,
                _ => KindChange + Narrowing,
            };
        }

        if (to.Kind == ScalarKind.Bool)
        {
            return source == "half" && fxc ? Narrowing + Promotion : Narrowing;
        }

        if (from.Kind == ScalarKind.Bool)
        {
            return KindChange;
        }

        if (to.Kind == ScalarKind.Floating)
        {
            return from.Kind != ScalarKind.Floating ? KindChange
                : target is "min16float" or "min10float" && source == "half" ? Narrowing + Promotion
                : to.Size > from.Size ? Promotion
                : Narrowing;
        }

        if (from.Kind == ScalarKind.Floating)
        {
            return source == "half" ? Narrowing + Promotion : Narrowing;
        }

        return OfInteger(source, from, target, to);
    }

    private static ulong OfInteger(string source, ScalarDescription from, string target, ScalarDescription to)
    {
        bool toSigned = from.Kind == ScalarKind.Unsigned && to.Kind == ScalarKind.Signed;
        bool toUnsigned = from.Kind == ScalarKind.Signed && to.Kind == ScalarKind.Unsigned;

        // 最小精度の整数は、符号付きから符号なしへの変換と、16 ビットの整数への変換を、種類の変わる変換として数える。
        if (source is "min16int" or "min16uint" or "min12int")
        {
            return target is "int16_t" or "uint16_t" ? KindChange + (toSigned ? ToSigned : 0)
                : toUnsigned ? KindChange
                : to.Size > from.Size ? Promotion + (toSigned ? ToSigned : 0)
                : Narrowing;
        }

        if (to.Size < from.Size || target is "min16int" or "min16uint")
        {
            return Narrowing + (toUnsigned ? ToUnsigned : 0);
        }

        return to.Size == from.Size
            ? toSigned ? ToSigned : ToUnsigned

            // 符号付きから、より大きい符号なしへの変換は、値の範囲が広がる変換だけを数える。
            : Promotion + (toSigned ? ToSigned : 0);
    }

    private static ScalarDescription? Describe(string name) => name switch
    {
        "bool" => new(ScalarKind.Bool, 1),
        "int" => new(ScalarKind.Signed, 4),
        "uint" => new(ScalarKind.Unsigned, 4),
        "int64_t" => new(ScalarKind.Signed, 8),
        "uint64_t" => new(ScalarKind.Unsigned, 8),
        "int16_t" => new(ScalarKind.Signed, 2),
        "uint16_t" => new(ScalarKind.Unsigned, 2),
        "min16int" => new(ScalarKind.Signed, 2),
        "min16uint" => new(ScalarKind.Unsigned, 2),
        "min12int" => new(ScalarKind.Signed, 1),
        "min10float" => new(ScalarKind.Floating, 0),
        "min16float" => new(ScalarKind.Floating, 1),
        "half" or "float16_t" => new(ScalarKind.Floating, 2),
        "float" => new(ScalarKind.Floating, 4),
        "double" => new(ScalarKind.Floating, 8),
        _ => null,
    };

    private enum ScalarKind
    {
        Bool,
        Signed,
        Unsigned,
        Floating,
    }

    /// <summary>成分の型の種類と、範囲の広さの順を表す大きさ。</summary>
    private readonly record struct ScalarDescription(ScalarKind Kind, int Size);
}
