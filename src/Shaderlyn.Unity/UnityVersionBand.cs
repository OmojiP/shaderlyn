using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Shaderlyn.Unity;

/// <summary>シェーダーコンパイラの選択規則が同じ Unity バージョンの区分。</summary>
/// <remarks>
/// 2022.3 は取り込み先の pragma も有効で、<c>require inlineraytracing</c> は未認識。
/// 2023.2〜6.3 では取り込み先の指定が無効で、<c>require inlineraytracing</c> の対象はコンパイルされない。
/// 6.4〜6.5 は同機能で DXC を選択。
/// 6.6 以降は DX11 と DX12 を分け、<c>require</c> が <c>never_use_dxc</c> に優先する。
/// </remarks>
public enum UnityVersionBand
{
    /// <summary>2022.3 (とそれより前)。</summary>
    Unity2022_3,

    /// <summary>2023.2〜6.3。</summary>
    Unity2023_2To6_3,

    /// <summary>6.4〜6.5。</summary>
    Unity6_4To6_5,

    /// <summary>6.6 以降。</summary>
    Unity6_6OrLater,
}

/// <summary>Unity のバージョンの読み取り。</summary>
public static class UnityVersions
{
    /// <summary>バージョンの範囲の一覧 (古い順)。</summary>
    public static IReadOnlyList<UnityVersionBand> AllBands { get; } =
        [UnityVersionBand.Unity2022_3, UnityVersionBand.Unity2023_2To6_3, UnityVersionBand.Unity6_4To6_5, UnityVersionBand.Unity6_6OrLater];

    /// <summary>バージョンの範囲の、画面に出す名前。</summary>
    /// <param name="band">バージョンの範囲。</param>
    /// <returns>名前 (<c>Unity 6.4〜6.5</c> など)。</returns>
    public static string Describe(UnityVersionBand band) => band switch
    {
        UnityVersionBand.Unity2022_3 => "Unity 2022.3",
        UnityVersionBand.Unity2023_2To6_3 => "Unity 2023.2〜6.3",
        UnityVersionBand.Unity6_4To6_5 => "Unity 6.4〜6.5",
        _ => "Unity 6.6 以降",
    };

    /// <summary>バージョンを読んで、バージョンの範囲を返す。</summary>
    /// <param name="version">
    /// バージョン。
    /// <c>ProjectVersion.txt</c> の書き方 (<c>6000.3.0f1</c> / <c>2022.3.62f2</c>) と、 短い書き方 (<c>6.3</c> / <c>2022.3</c>) を受け付ける。
    /// </param>
    /// <param name="band">バージョンの範囲。</param>
    /// <returns>読めたら <see langword="true"/>。</returns>
    public static bool TryGetBand(string? version, [NotNullWhen(true)] out UnityVersionBand? band)
    {
        band = null;

        if (!TryParse(version, out int major, out int minor))
        {
            return false;
        }

        band = major switch
        {
            // 2022.3 より前は確かめていないが、include の中の指定が効く古い側として扱う。
            >= 2017 and <= 2022 => UnityVersionBand.Unity2022_3,
            2023 => minor >= 2 ? UnityVersionBand.Unity2023_2To6_3 : UnityVersionBand.Unity2022_3,
            6 when minor <= 3 => UnityVersionBand.Unity2023_2To6_3,
            6 when minor <= 5 => UnityVersionBand.Unity6_4To6_5,
            6 => UnityVersionBand.Unity6_6OrLater,

            // 7 以降は、確かめた最も新しい 6.6 と同じとみなす。
            >= 7 and < 2017 => UnityVersionBand.Unity6_6OrLater,
            _ => null,
        };

        return band is not null;
    }

    /// <summary>Unity 6 より前のバージョン (2017〜2023) か。</summary>
    /// <param name="version">バージョン。</param>
    /// <returns>読み取れて Unity 6 より前の場合は <see langword="true"/>。不明な場合は <see langword="false"/>。</returns>
    internal static bool IsBeforeUnity6(string? version)
        => TryParse(version, out int major, out _) && major >= 2017;

    /// <summary>バージョンのメジャーとマイナーを読み取る。Unity 6 の 6000.x はメジャーを 6 にする。</summary>
    /// <returns>読み取れた場合は <see langword="true"/>。</returns>
    private static bool TryParse(string? version, out int major, out int minor)
    {
        major = 0;
        minor = 0;

        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        string[] parts = version.Trim().Split('.');

        if (parts.Length < 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out major)
            || !int.TryParse(LeadingDigits(parts[1]), NumberStyles.None, CultureInfo.InvariantCulture, out minor))
        {
            return false;
        }

        major = major == 6000 ? 6 : major;
        return true;
    }

    /// <summary>先頭の数字だけを取り出す (<c>0f1</c> → <c>0</c>)。</summary>
    /// <returns>数字の部分。</returns>
    private static string LeadingDigits(string text)
    {
        int length = 0;

        while (length < text.Length && char.IsAsciiDigit(text[length]))
        {
            length++;
        }

        return text[..length];
    }
}
