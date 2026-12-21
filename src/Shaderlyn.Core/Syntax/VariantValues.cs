using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Shaderlyn.Core.Syntax;

/// <summary>値を持つシンボル (<c>QUALITY ∈ {0, 1, 2}</c>) を、値ごとの論理値のシンボル (値の条件) として表す。</summary>
/// <remarks>
/// <c>QUALITY</c> が 0・1・2 を取る場合は <c>QUALITY==0</c> などを作り、<see cref="VariantGroup"/> の <c>RequiresOne</c> でちょうど一つを選ぶ。
/// この表現により、<see cref="SymbolCondition"/> と <see cref="SymbolConstraints"/> で整数の構成も扱える。
/// </remarks>
public static class VariantValues
{
    /// <summary>値の条件の名前の中で、名前と値を区切る文字列。</summary>
    private const string Separator = "==";

    /// <summary>「シンボルがその値である」ことを表す、値の条件の名前を作る。</summary>
    /// <param name="name">シンボルの名前。</param>
    /// <param name="value">値。</param>
    /// <returns>値の条件の名前 (<c>QUALITY==2</c>)。</returns>
    public static string Atom(string name, int value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return string.Create(CultureInfo.InvariantCulture, $"{name}{Separator}{value}");
    }

    /// <summary>値の条件から、値を持つシンボルと値の範囲を集める。</summary>
    /// <param name="symbols">シンボルの名前。値を持たないシンボルは無視する。</param>
    /// <returns>名前から、とりうる値 (小さい順) への対応。</returns>
    public static ImmutableDictionary<string, ImmutableArray<int>> Collect(IEnumerable<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols);

        Dictionary<string, SortedSet<int>> values = new(StringComparer.Ordinal);

        foreach (string symbol in symbols)
        {
            if (TryParseAtom(symbol, out string? name, out int value))
            {
                if (!values.TryGetValue(name, out SortedSet<int>? set))
                {
                    set = values[name] = [];
                }

                set.Add(value);
            }
        }

        return values.ToImmutableDictionary(p => p.Key, p => p.Value.ToImmutableArray(), StringComparer.Ordinal);
    }

    /// <summary>値の条件の名前を、シンボルの名前と値に分ける。</summary>
    /// <param name="atom">値の条件の名前。</param>
    /// <param name="name">シンボルの名前。</param>
    /// <param name="value">値。</param>
    /// <returns>値の条件なら <see langword="true"/>。</returns>
    public static bool TryParseAtom(string atom, [NotNullWhen(true)] out string? name, out int value)
    {
        ArgumentNullException.ThrowIfNull(atom);

        int separator = atom.IndexOf(Separator, StringComparison.Ordinal);

        if (separator > 0
            && int.TryParse(atom.AsSpan(separator + Separator.Length), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
        {
            name = atom[..separator];
            return true;
        }

        name = null;
        value = 0;
        return false;
    }
}
