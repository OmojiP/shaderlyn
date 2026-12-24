using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Semantics.Environments;

/// <summary>シェーダーのステージ。値は DXC の <c>__SHADER_STAGE_*</c> と同じ。</summary>
public enum HlslShaderStage
{
    /// <summary>ピクセルシェーダー (<c>ps</c>)。</summary>
    Pixel = 0,

    /// <summary>頂点シェーダー (<c>vs</c>)。</summary>
    Vertex = 1,

    /// <summary>ジオメトリシェーダー (<c>gs</c>)。</summary>
    Geometry = 2,

    /// <summary>ハルシェーダー (<c>hs</c>)。</summary>
    Hull = 3,

    /// <summary>ドメインシェーダー (<c>ds</c>)。</summary>
    Domain = 4,

    /// <summary>コンピュートシェーダー (<c>cs</c>)。</summary>
    Compute = 5,

    /// <summary>ライブラリ (<c>lib</c>)。レイトレーシングのシェーダーなど。</summary>
    Library = 6,

    /// <summary>メッシュシェーダー (<c>ms</c>)。</summary>
    Mesh = 13,

    /// <summary>増幅シェーダー (<c>as</c>)。</summary>
    Amplification = 14,
}

/// <summary>コンパイルのターゲット (<c>ps_6_6</c> など)。</summary>
/// <param name="Stage">ステージ。</param>
/// <param name="Major">シェーダーモデルの主番号。</param>
/// <param name="Minor">シェーダーモデルの副番号。</param>
/// <remarks>DXC の <c>-T</c> に渡す書き方である。DXC が定義するマクロ (<see cref="CreateDxcMacros"/>) を決めるのに使う。</remarks>
public readonly record struct HlslShaderTarget(HlslShaderStage Stage, int Major, int Minor)
{
    /// <summary>リンクするまでシェーダーモデルを決めないライブラリ (<c>lib_6_x</c>) の、マイナーバージョンとして扱う値。</summary>
    private const int OfflineLibraryMinor = 15;

    /// <summary>リンクするまでシェーダーモデルを決めないライブラリ (<c>lib_6_x</c>) か。</summary>
    internal bool IsOfflineLibrary => Stage == HlslShaderStage.Library && Minor == OfflineLibraryMinor;

    /// <summary>ステージの接頭辞。</summary>
    private static readonly ImmutableArray<(string Prefix, HlslShaderStage Stage)> Prefixes =
    [
        ("ps", HlslShaderStage.Pixel),
        ("vs", HlslShaderStage.Vertex),
        ("gs", HlslShaderStage.Geometry),
        ("hs", HlslShaderStage.Hull),
        ("ds", HlslShaderStage.Domain),
        ("cs", HlslShaderStage.Compute),
        ("lib", HlslShaderStage.Library),
        ("ms", HlslShaderStage.Mesh),
        ("as", HlslShaderStage.Amplification),
    ];

    /// <summary><c>ps_6_6</c> の形を読む。<c>lib_6_x</c> も読む。</summary>
    /// <param name="text">読む文字列。</param>
    /// <param name="target">読んだターゲット。</param>
    /// <returns>読めたら <see langword="true"/>。</returns>
    public static bool TryParse(string? text, [NotNullWhen(true)] out HlslShaderTarget? target)
    {
        target = null;

        string[] parts = text?.Split('_') ?? [];

        if (parts.Length != 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int major))
        {
            return false;
        }

        // lib_6_x は、リンクするまでシェーダーモデルを決めないライブラリ。DXC は __SHADER_TARGET_MINOR を 15 にする (DXC 1.10 で確かめた)。
        int minor = OfflineLibraryMinor;

        if (!(parts[0] == "lib" && parts[2] == "x") && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out minor))
        {
            return false;
        }

        foreach ((string prefix, HlslShaderStage stage) in Prefixes)
        {
            if (string.Equals(parts[0], prefix, StringComparison.Ordinal))
            {
                target = new HlslShaderTarget(stage, major, minor);
                return true;
            }
        }

        return false;
    }

    /// <summary>DXC がこのターゲットのコンパイルで定義するマクロを作る。</summary>
    /// <param name="languageVersion">HLSL の言語のバージョン (<c>-HV</c>)。</param>
    /// <returns>マクロの名前と値。</returns>
    /// <remarks>
    /// DXC 1.6 の値に従い、シェーダーモデル 6.0 未満は 6.0 として扱う。
    /// DXC のバージョンに依存する定義は省き、<c>__HLSL_ENABLE_16_BIT</c> は設定で有効にした場合に定義する (<see cref="HlslEnvironmentOptions.Enable16BitTypes"/>)。
    /// </remarks>
    public ImmutableDictionary<string, string> CreateDxcMacros(HlslLanguageVersion languageVersion)
    {
        (int major, int minor) = Major < 6 ? (6, 0) : (Major, Minor);

        return CreateCommonDxcMacros(languageVersion).SetItems(
        [
            new("__SHADER_TARGET_STAGE", Number((int)Stage)),
            new("__SHADER_TARGET_MAJOR", Number(major)),
            new("__SHADER_TARGET_MINOR", Number(minor)),
        ]);
    }

    /// <summary>DXC がターゲットに依らず定義するマクロを作る。</summary>
    /// <param name="languageVersion">HLSL の言語のバージョン (<c>-HV</c>)。</param>
    /// <returns>マクロの名前と値。</returns>
    /// <remarks>ステージの番号 (<c>__SHADER_STAGE_PIXEL</c> など)、<c>__HLSL_VERSION</c>、<c>__hlsl_dx_compiler</c>。</remarks>
    public static ImmutableDictionary<string, string> CreateCommonDxcMacros(HlslLanguageVersion languageVersion)
    {
        ImmutableDictionary<string, string>.Builder macros = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

        foreach (HlslShaderStage stage in Enum.GetValues<HlslShaderStage>())
        {
            macros["__SHADER_STAGE_" + stage.ToString().ToUpperInvariant()] = Number((int)stage);
        }

        macros["__HLSL_VERSION"] = ((int)languageVersion).ToString(System.Globalization.CultureInfo.InvariantCulture);
        macros["__hlsl_dx_compiler"] = "1";

        // HLSL 202x は可変長テンプレートを使える (DXC 1.10 で確かめた)。
        if (languageVersion >= HlslLanguageVersion.Hlsl202x)
        {
            macros["__cpp_variadic_templates"] = "200704";
        }

        return macros.ToImmutable();
    }

    /// <summary>整数をマクロの値にする。</summary>
    /// <returns>10 進の文字列。</returns>
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public override string ToString()
    {
        HlslShaderStage stage = Stage;
        string prefix = Prefixes.First(p => p.Stage == stage).Prefix;
        return string.Create(CultureInfo.InvariantCulture, $"{prefix}_{Major}_{Minor}");
    }
}
