using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Unity;

/// <summary>シェーダーの機能 (<c>#pragma require</c> の値) と、それで決まるマクロ。</summary>
/// <remarks>
/// 機能の組とマクロの値は、2022.3・6.3・6.6 で、ターゲット・<c>require</c>・ステージ・API の組をコンパイルした結果に基づく。
/// </remarks>
internal static class UnityShaderFeatures
{
    /// <summary><c>#pragma target</c> から決まるシェーダーモデルのマクロ。</summary>
    internal const string TargetMacro = "SHADER_TARGET";

    /// <summary>API が対応するシェーダーモデルのマクロ。</summary>
    internal const string TargetAvailableMacro = "SHADER_TARGET_AVAILABLE";

    private static readonly FrozenSet<string> Target20 = FrozenSet<string>.Empty;
    private static readonly FrozenSet<string> Target25 = Set("derivatives");
    private static readonly FrozenSet<string> Target30 = Set("derivatives interpolators10 samplelod fragcoord");
    private static readonly FrozenSet<string> Target35 = Set("derivatives interpolators10 samplelod fragcoord interpolators15 integers mrt4 2darray instancing");
    private static readonly FrozenSet<string> Target45 = Set("derivatives interpolators10 samplelod fragcoord interpolators15 integers mrt4 2darray instancing compute randomwrite msaatex");
    private static readonly FrozenSet<string> Target46 = Set("derivatives interpolators10 samplelod fragcoord interpolators15 integers mrt4 2darray instancing msaatex");

    /// <summary>コンピュートシェーダーが常に要求する機能。</summary>
    private static readonly FrozenSet<string> Compute = Set("compute randomwrite");

    /// <summary>どの API でも対応するとみなされる機能。</summary>
    private static readonly FrozenSet<string> Common = Target35;

    private static readonly FrozenSet<string> Direct3D = Set([.. Common, "interpolators32", "mrt8", "geometry"]);
    private static readonly FrozenSet<string> Direct3D12 = Set([.. Direct3D, "cubearray", "compute", "randomwrite", "tesshw", "tessellation", "msaatex"]);
    private static readonly FrozenSet<string> Modern = Set([.. Common, "compute", "randomwrite", "msaatex"]);

    /// <summary><c>#pragma require</c> で指定できる機能。<c>geometry</c> と <c>tessellation</c> は、ステージの指定だけで決まり、<c>require</c> に書いても変わらない。</summary>
    private static readonly FrozenSet<string> Requirable = Set([.. Direct3D12.Except(["geometry", "tessellation"]), .. Set(
        "sparsetex setrtarrayindexfromanyshader wavebasic wavevote waveballot wavemath wavemultiprefix quadshuffle int64 native16bit barycentrics "
        + "int64bufferatomics int64groupsharedatomics waveshuffle inlineraytracing")]);

    /// <summary>ステージの指定が要求する機能。</summary>
    private static readonly FrozenDictionary<string, string[]> Stages = new Dictionary<string, string[]>
    {
        ["geometry"] = ["geometry"],
        ["hull"] = ["tesshw", "tessellation"],
        ["domain"] = ["tesshw", "tessellation"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary><c>#pragma target</c> の値が要求する機能を返す。</summary>
    /// <param name="target">値 (<c>4.5</c> など)。Unity が認識しない値と、指定がない場合 (<see langword="null"/>) は 2.5 として扱う。</param>
    /// <returns>機能。</returns>
    public static FrozenSet<string> OfTarget(string? target) => target switch
    {
        "2.0" => Target20,
        "3.0" => Target30,
        "3.5" or "4.0" => Target35,
        "4.5" or "5.0" => Target45,
        "4.6" => Target46,
        _ => Target25,
    };

    /// <summary>コードブロックが、どの構成でも要求する機能を返す。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <param name="requirements">キーワードの条件が存在しない <c>#pragma require</c> の値。</param>
    /// <returns>機能。複数の <c>#pragma target</c> は、すべての機能を要求する。</returns>
    public static ImmutableHashSet<string> Read(ImmutableArray<ShaderSyntaxToken> tokens, IEnumerable<string> requirements)
    {
        ImmutableHashSet<string>.Builder features = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        bool hasTarget = false;

        foreach ((ShaderSyntaxToken name, IEnumerable<ShaderSyntaxToken> arguments) in ShaderSymbols.EnumeratePragmaLines(tokens))
        {
            ShaderSyntaxToken[] values = [.. arguments];

            // キーワードを添えた指定 (#pragma target 4.5 DOTS_INSTANCING_ON) は、そのキーワードの構成だけのもの。
            if (name.Text == "target" && values.Length > 0 && !(values.Length > 1 && values[1].Kind == ShaderSyntaxKind.IdentifierToken))
            {
                hasTarget = true;
                features.UnionWith(OfTarget(values[0].Text));
            }
            else if (Stages.TryGetValue(name.Text, out string[]? stage))
            {
                features.UnionWith(stage);
            }
            else if (name.Text == "surface" && values.Any(v => v.Text == "tessellate"))
            {
                features.UnionWith(Stages["hull"]);
            }
        }

        if (!hasTarget)
        {
            features.UnionWith(OfTarget(null));
        }

        features.UnionWith(requirements.SelectMany(OfRequirement));
        return features.ToImmutable();
    }

    /// <summary>コンピュートシェーダーのカーネルが要求する機能を返す。<c>#pragma target</c> は無視される。</summary>
    /// <param name="requirements"><c>#pragma require</c> の値。</param>
    /// <returns>機能。</returns>
    public static ImmutableHashSet<string> OfCompute(IEnumerable<string> requirements)
        => [.. Compute, .. requirements.SelectMany(OfRequirement)];

    /// <summary><c>#pragma require</c> の値が要求する機能を返す。</summary>
    /// <param name="requirement">小文字の値。</param>
    /// <returns>機能。認識しない値では空。</returns>
    public static IEnumerable<string> OfRequirement(string requirement) => requirement switch
    {
        "integers" or "interpolators15" => ["integers", "interpolators15"],
        "uav" => ["randomwrite"],
        _ => Requirable.Contains(requirement) ? [requirement] : [],
    };

    /// <summary>API が対応する機能を返す。</summary>
    /// <param name="api">API。</param>
    /// <param name="band">Unity のバージョンの範囲。</param>
    /// <returns>機能。</returns>
    public static FrozenSet<string> OfApi(UnityGraphicsApi api, UnityVersionBand? band) => api switch
    {
        UnityGraphicsApi.Direct3D12 when band == UnityVersionBand.Unity6_6OrLater => Direct3D12,
        UnityGraphicsApi.Direct3D11 or UnityGraphicsApi.Direct3D12 => Direct3D,
        UnityGraphicsApi.Vulkan or UnityGraphicsApi.Metal => Modern,
        _ => Common,
    };

    /// <summary>機能の組から、Unity が <c>SHADER_TARGET</c> に定義する値を求める。</summary>
    /// <param name="features">機能。</param>
    /// <returns>値。</returns>
    public static int TargetOf(IReadOnlySet<string> features)
        => features.Contains("sparsetex") || (features.Contains("tessellation") && features.Contains("compute")) ? 50
            : features.Contains("tessellation") ? 46
            : features.Contains("compute") || features.Contains("msaatex") ? 45
            : features.Contains("geometry") ? 40
            : features.Contains("2darray") || features.Contains("instancing") ? 35
            : features.Contains("mrt4") || Target30.All(features.Contains) ? 30
            : features.Contains("derivatives") ? 25
            : 20;

    /// <summary>DX11 と DX12 のコンパイラに渡されるシェーダーモデルを求める。</summary>
    /// <param name="pragmas">コードの <c>#pragma</c>。</param>
    /// <param name="target">コンパイル先。</param>
    /// <param name="band">Unity のバージョンの範囲。</param>
    /// <returns>シェーダーモデル (5.0 → 50) と、そのモデルになる構成の条件。</returns>
    /// <remarks>キーワードを添えた <c>#pragma target</c> と <c>#pragma require</c> は、書いたキーワードのどれかが有効な構成で有効になる。</remarks>
    public static IEnumerable<(int Model, SymbolCondition When)> ShaderModelsOf(ImmutableArray<PragmaDirective> pragmas, HlslCompileTarget target, UnityVersionBand? band)
    {
        int highest = ShaderModelOf(pragmas, target, band);
        int lowest = ShaderModelOf([.. pragmas.Where(p => KeywordsOf(p).IsEmpty)], target, band);

        if (highest == lowest)
        {
            return [(highest, SymbolCondition.Always)];
        }

        string[] keywords = [.. pragmas.SelectMany(p => KeywordsOf(p)).Distinct()];
        return
        [
            (lowest, keywords.Aggregate(SymbolCondition.Always, (c, k) => c.And(SymbolCondition.Symbol(k, isDefined: false)))),
            (highest, keywords.Aggregate(SymbolCondition.Never, (c, k) => c.Or(SymbolCondition.Symbol(k)))),
        ];
    }

    /// <summary><c>#pragma target</c> か <c>#pragma require</c> に添えたキーワード。否定 (<c>!A</c>) を含む場合は、常に有効なものとして扱い、空を返す。</summary>
    private static ImmutableArray<string> KeywordsOf(PragmaDirective pragma)
    {
        ShaderSyntaxToken[] arguments = [.. pragma.Arguments];
        IEnumerable<ShaderSyntaxToken> keywords = pragma.Name switch
        {
            "target" => arguments.Skip(1).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken),
            "require" => arguments.SkipWhile(t => t.Text != ":").Skip(1).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken),
            _ => [],
        };

        return arguments.Any(t => t.Text == "!") ? [] : [.. keywords.Select(t => t.Text)];
    }

    /// <summary><c>#pragma</c> がすべて有効な構成のシェーダーモデル。</summary>
    /// <remarks>DXC では <c>#pragma target</c> を参照せず、<c>require</c> の値だけで決まる。</remarks>
    private static int ShaderModelOf(ImmutableArray<PragmaDirective> pragmas, HlslCompileTarget target, UnityVersionBand? band)
    {
        HashSet<string> required = [.. pragmas.Where(p => p.Name == "require").SelectMany(p => p.Arguments).Select(t => t.Text.ToLowerInvariant())];

        if (target.Dialect.Compiler == HlslCompiler.Dxc)
        {
            // 2022.3 は require inlineraytracing を認識しない。
            return required.Overlaps(["int64bufferatomics", "int64groupsharedatomics"]) ? 66
                : required.Contains("wavemultiprefix")
                  || (band != UnityVersionBand.Unity2022_3 && (required.Contains(UnityCompilerSelection.InlineRayTracingRequirement) || target.WhenAnySymbol.Contains(UnityCompilerSelection.InlineRayTracingKeyword))) ? 65
                : target.Dialect.Enable16BitTypes ? 62
                : required.Contains("barycentrics") ? 61
                : 60;
        }

        return pragmas.Any(p => p.Name is "kernel" or "hull" or "domain" || (p.Name == "surface" && p.Arguments.Any(a => a.Text == "tessellate")) || (p.Name == "target" && !IsBefore45(p)))
               || required.Overlaps(Model50Requirements) ? 50 : 40;

        static bool IsBefore45(PragmaDirective pragma)
            => pragma.Arguments.FirstOrDefault()?.Text is { } value && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && number < 4.5;
    }

    /// <summary>FXC のシェーダーモデルを 5.0 にする <c>#pragma require</c> の値。</summary>
    private static readonly FrozenSet<string> Model50Requirements =
        Set("compute randomwrite uav cubearray msaatex tesshw sparsetex setrtarrayindexfromanyshader framebufferfetch");

    /// <summary>機能を要求している構成で定義されるマクロの名前。コンピュートシェーダーでは定義されない。</summary>
    /// <param name="feature">機能。</param>
    /// <returns>名前。</returns>
    public static string RequireMacro(string feature) => "SHADER_REQUIRE_" + feature.ToUpperInvariant();

    /// <summary>API が対応するか、機能を要求している構成で定義されるマクロの名前。</summary>
    /// <param name="feature">機能。</param>
    /// <returns>名前。</returns>
    public static string AvailableMacro(string feature) => "SHADER_AVAILABLE_" + feature.ToUpperInvariant();

    /// <summary>要求している機能のマクロ (<c>SHADER_TARGET</c> と <c>SHADER_REQUIRE_*</c>) を定義する。</summary>
    /// <param name="macros">定義済みのマクロ。</param>
    /// <param name="features">要求している機能。</param>
    /// <returns>定義したマクロ。</returns>
    public static ImmutableDictionary<string, string> Define(ImmutableDictionary<string, string> macros, IReadOnlySet<string> features)
        => macros.SetItems(features.Select(f => KeyValuePair.Create(RequireMacro(f), "1"))
            .Append(KeyValuePair.Create(TargetMacro, TargetOf(features).ToString(CultureInfo.InvariantCulture))));

    /// <summary>定義済みのマクロから、要求している機能を読み取る。</summary>
    /// <param name="macros">定義済みのマクロ。</param>
    /// <returns>機能。</returns>
    public static ImmutableHashSet<string> ReadDefined(ImmutableDictionary<string, string> macros)
        => [.. Requirable.Append("geometry").Append("tessellation").Where(f => macros.ContainsKey(RequireMacro(f)))];

    private static FrozenSet<string> Set(string text) => text.Split(' ').ToFrozenSet(StringComparer.Ordinal);

    private static FrozenSet<string> Set(IEnumerable<string> names) => names.ToFrozenSet(StringComparer.Ordinal);
}
