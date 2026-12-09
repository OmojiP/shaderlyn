using System.Globalization;

namespace Shaderlyn.Rules.Godot;

// Godot シェーダー言語のリテラルを読む。
internal static class GodotLiterals
{
    // 整数のリテラル (10 進と 16 進、u の接尾辞) を読む。
    // text はリテラルの文字列。
    // value は読んだ値。
    // 整数のリテラルなら true。
    public static bool TryParseInteger(string text, out long value)
    {
        string digits = text.TrimEnd('u', 'U');

        return digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(digits.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
