using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Unity;

/// <summary>環境のシンボルの決まりの種類。</summary>
internal enum EnvironmentAxisKind
{
    /// <summary>それぞれ有効にも無効にもなる。</summary>
    Optional,

    /// <summary>どれか 1 つが必ず有効になる。</summary>
    OneOf,

    /// <summary>2 つが同時には有効にならない。</summary>
    Exclusive,
}

/// <summary>構成を切り替えるシンボルにする、環境のシンボルの決まり。</summary>
/// <param name="Symbols">シンボル。</param>
/// <param name="Kind">決まりの種類。</param>
/// <param name="RasterOnly">頂点かフラグメントのステージがあるコードだけに加えるか (XR)。</param>
internal sealed record EnvironmentAxis(ImmutableArray<string> Symbols, EnvironmentAxisKind Kind, bool RasterOnly = false);

/// <summary>構成を切り替えるシンボルにする、環境のシンボル (<see cref="ShaderSymbols"/> が、エントリポイントの指定があるコードの構成の空間に順に加える)。</summary>
/// <param name="Rules">決まり。</param>
internal sealed record EnvironmentAxes(ImmutableArray<EnvironmentAxis> Rules)
{
    /// <summary>API の指定が存在しないときの、構成を切り替えるシンボル (Windows の DX11 と DX12 だけ。API は構成を切り替えるシンボルにしない)。</summary>
    public static EnvironmentAxes Default { get; } = new(
    [
        new([ShaderSymbols.ColorSpaceSymbol], EnvironmentAxisKind.Optional),
        new([ShaderSymbols.StereoInstancingSymbol], EnvironmentAxisKind.Optional, RasterOnly: true),
        new([ShaderSymbols.StereoInstancingSymbol, ShaderSymbols.StereoMultiviewSymbol], EnvironmentAxisKind.Exclusive, RasterOnly: true),
    ]);
}

/// <summary>単位の構成を切り替えるシンボルと、構成ごとに変わる環境のマクロ (API・プラットフォーム・設定・コンパイラで決まるもの)。</summary>
/// <remarks>
/// <para>
/// 構成は、プラットフォームと API の組 (<see cref="UnityGraphicsTarget"/>) と tier で決まる。
/// 組を見分けるシンボルを、構成を切り替えるシンボルにする: API のマクロ、6.6 の <c>SHADER_API_DX12</c>、同じ API が 2 つ以上のプラットフォームにある場合はプラットフォームのマクロ。
/// tier で変わるマクロ (<c>UNITY_PBS_USE_BRDF2</c> など) は、そのまま有効にも無効にもなるシンボルにする。
/// </para>
/// <para>
/// それ以外の環境のマクロは、構成を切り替えるシンボルを条件にして定義するコードを作り、Shaderlyn がシェーダーのコードの前に差し込む (<c>#if defined(UNITY_PLATFORM_ANDROID) &amp;&amp; defined(SHADER_API_VULKAN)</c>)。
/// どの組でも定義されるものは、定義済みのマクロにする。
/// </para>
/// </remarks>
internal sealed class UnitEnvironment
{
    /// <summary>DXC でコンパイルするときに Unity が定義するマクロ。</summary>
    internal const string DxcMacro = "UNITY_COMPILER_DXC";

    /// <summary>Standard シェーダーの品質で Unity が定義するマクロ。どの構成でも 1 つだけ定義される。</summary>
    private static readonly string[] BrdfMacros = ["UNITY_PBS_USE_BRDF1", "UNITY_PBS_USE_BRDF2", "UNITY_PBS_USE_BRDF3"];

    /// <summary>シングルパスインスタンシングに対応する API のマクロ。</summary>
    /// <remarks>SRP の <c>TextureXR.hlsl</c> は、これ以外の API の <c>STEREO_INSTANCING_ON</c> を <c>#error</c> にする。</remarks>
    private static readonly ImmutableHashSet<string> StereoInstancingApis = ["SHADER_API_D3D11", "SHADER_API_VULKAN", "SHADER_API_METAL"];

    /// <summary>マルチビューに対応する API のマクロ。</summary>
    /// <remarks><c>HLSLSupport.cginc</c> は、この API でだけ <c>STEREO_MULTIVIEW_ON</c> からマルチビューを有効にする。</remarks>
    private static readonly ImmutableHashSet<string> StereoMultiviewApis = ["SHADER_API_GLCORE", "SHADER_API_GLES3", "SHADER_API_VULKAN"];

    private readonly UnityGraphicsTarget[] _targets;
    private readonly bool _apiAxis;
    private readonly bool _platformAxis;
    private readonly bool _dx12Axis;
    private readonly bool _dx12Defined;

    private UnitEnvironment(UnityGraphicsTarget[] targets, bool apiAxis, bool platformAxis, bool dx12Axis, bool dx12Defined)
    {
        _targets = targets;
        _apiAxis = apiAxis;
        _platformAxis = platformAxis;
        _dx12Axis = dx12Axis;
        _dx12Defined = dx12Defined;
    }

    /// <summary>構成を切り替えるシンボルにする、環境のシンボル。</summary>
    public EnvironmentAxes Axes { get; private set; } = EnvironmentAxes.Default;

    /// <summary>どの構成でも定義する環境のマクロ。</summary>
    public ImmutableDictionary<string, string> BaseMacros { get; private set; } = ImmutableDictionary<string, string>.Empty;

    /// <summary>Shaderlyn がシェーダーのコードの前に差し込む、構成ごとに変わる環境のマクロを定義するコード。存在しなければ空。</summary>
    public string Prelude { get; private set; } = string.Empty;

    /// <summary>コンパイル先。API・<c>SHADER_API_DX12</c>・<c>UNITY_COMPILER_DXC</c> を切り替えるシンボルの条件を付けたもの。</summary>
    public ImmutableArray<HlslCompileTarget> CompileTargets { get; private set; } = [];

    /// <summary>単位の環境を作る。</summary>
    /// <param name="options">Unity の環境の設定。</param>
    /// <param name="targets">コンパイルするプラットフォームと API の組 (<c>only_renderers</c> で外したものを除いたもの)。</param>
    /// <param name="axes">構成を切り替えるシンボルを作るか (エントリポイントの指定があるコードだけ)。</param>
    /// <param name="compileTargets">コンパイル先。include ファイルを単体で解析する場合は空。</param>
    /// <param name="userMacros">利用者が定義したマクロ。同じ名前は定義しない。</param>
    /// <param name="required">どの構成でも要求する機能 (<see cref="UnityShaderFeatures"/>)。</param>
    /// <returns>環境。</returns>
    public static UnitEnvironment Create(
        UnityOptions options,
        IReadOnlyList<UnityGraphicsTarget> targets,
        bool axes,
        ImmutableArray<HlslCompileTarget> compileTargets,
        ImmutableDictionary<string, string> userMacros,
        IReadOnlyCollection<string> required)
    {
        // SHADER_API_D3D11 の組を先頭にし、DX11 を DX12 より先にする (既定の構成)。
        UnityGraphicsTarget[] ordered =
        [
            .. targets
                .Select((t, index) => (t, index))
                .OrderBy(p => UnityGraphicsApis.MacroOf(p.t.Api) == UnityGraphicsApis.D3D11Macro ? 0 : 1)
                .ThenBy(p => p.t.Api == UnityGraphicsApi.Direct3D11 ? 0 : 1)
                .ThenBy(p => p.index)
                .Select(p => p.t),
        ];

        if (!axes)
        {
            ordered = [ordered[0]];
        }

        string[] apiMacros = [.. ordered.Select(t => UnityGraphicsApis.MacroOf(t.Api)).Distinct(StringComparer.Ordinal)];
        UnityVersionBand? band = options.VersionBand;
        bool hasDx11 = ordered.Any(t => t.Api == UnityGraphicsApi.Direct3D11);
        bool hasDx12 = ordered.Any(t => t.Api == UnityGraphicsApi.Direct3D12);

        // 6.6 の DX12 は SHADER_API_DX12 も定義する。DX11 と同じ SHADER_API_D3D11 の構成を見分けるのに使用する。
        // バージョンが不明な場合は、DX12 の構成で定義されるかは決まらないので、どちらもありうる。
        bool dx12Axis = hasDx12 && (band is null || (band == UnityVersionBand.Unity6_6OrLater && hasDx11));
        bool platformAxis = apiMacros.Any(m => ordered.Where(t => UnityGraphicsApis.MacroOf(t.Api) == m).Select(t => t.Platform).Distinct().Count() > 1);

        UnitEnvironment environment = new(ordered, apiMacros.Length > 1, platformAxis, dx12Axis, band == UnityVersionBand.Unity6_6OrLater);
        environment.Build(options, apiMacros, compileTargets, userMacros, [.. required]);
        return environment;
    }

    /// <summary>その API のコンパイル先になる構成の条件 (構成を切り替えるシンボルだけで表したもの)。</summary>
    /// <param name="api">API。</param>
    /// <returns>条件。</returns>
    public SymbolCondition ApiCondition(UnityGraphicsApi api)
    {
        SymbolCondition condition = _apiAxis ? SymbolCondition.Symbol(UnityGraphicsApis.MacroOf(api)) : SymbolCondition.Always;

        return Dx12Part(api) is { } dx12 ? condition.And(SymbolCondition.Symbol(UnityGraphicsApis.Dx12Macro, dx12)) : condition;
    }

    /// <summary>API の構成の <c>SHADER_API_DX12</c> の条件。</summary>
    /// <returns>定義される構成の場合は <see langword="true"/>、定義されない構成の場合は <see langword="false"/>、どちらもありうる場合は <see langword="null"/>。</returns>
    private bool? Dx12Part(UnityGraphicsApi api)
        => !_dx12Axis ? null
            : api == UnityGraphicsApi.Direct3D11 ? false
            : api == UnityGraphicsApi.Direct3D12 && _dx12Defined ? true
            : null;

    private void Build(UnityOptions options, string[] apiMacros, ImmutableArray<HlslCompileTarget> compileTargets, ImmutableDictionary<string, string> userMacros, ImmutableHashSet<string> required)
    {
        string[] platformMacros = [.. _targets.Select(t => UnityPlatforms.MacroOf(t.Platform)).Distinct(StringComparer.Ordinal)];
        List<string> optional = [];
        List<(string, string)> pairs = [];

        if (_dx12Axis)
        {
            optional.Add(UnityGraphicsApis.Dx12Macro);
            Restrict(UnityGraphicsApis.Dx12Macro, _targets.Where(t => t.Api == UnityGraphicsApi.Direct3D12));
        }

        // 同じプラットフォームにない API の組は、同時には有効にならない。
        if (_platformAxis && _apiAxis)
        {
            foreach (string platform in platformMacros)
            {
                foreach (string api in apiMacros.Where(api => !_targets.Any(t => UnityPlatforms.MacroOf(t.Platform) == platform && UnityGraphicsApis.MacroOf(t.Api) == api)))
                {
                    pairs.Add((platform, api));
                }
            }
        }

        // tier で変わるマクロは、有効にも無効にもなるシンボルにする。どの tier でも同時に定義されないものは同時に有効にしない。
        Dictionary<UnityGraphicsTarget, ImmutableArray<ImmutableHashSet<string>>> tiers = _targets.ToDictionary(
            t => t,
            t => UnityPlatformMacros.Of(t, options.GraphicsSettings, options.EditorVersion));
        Dictionary<UnityGraphicsTarget, ImmutableHashSet<string>> core = tiers.ToDictionary(
            p => p.Key,
            p => p.Value.Skip(1).Aggregate(p.Value[0], (a, b) => a.Intersect(b)));
        string[] varying =
        [
            .. tiers.SelectMany(p => p.Value.SelectMany(set => set).Except(core[p.Key])).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
        ];
        List<ImmutableArray<string>> requiredGroups = [];

        if (_platformAxis)
        {
            requiredGroups.Add([.. platformMacros]);
        }

        // BRDF の品質は、どの構成でも 1 つだけ定義される。tier で変わる場合は、現れるものすべてを、どれか 1 つが必ず有効な組にする。
        string[] brdf = [];

        if (varying.Any(BrdfMacros.Contains))
        {
            brdf = [.. BrdfMacros.Where(name => tiers.Values.Any(sets => sets.Any(set => set.Contains(name))))];
            requiredGroups.Add([.. brdf]);
            varying = [.. varying.Where(name => !BrdfMacros.Contains(name))];

            foreach (string symbol in brdf)
            {
                Restrict(symbol, _targets.Where(t => tiers[t].Any(set => set.Contains(symbol))));
            }
        }

        foreach (string symbol in varying)
        {
            optional.Add(symbol);
            Restrict(symbol, _targets.Where(t => tiers[t].Any(set => set.Contains(symbol))));
        }

        for (int i = 0; i < varying.Length; i++)
        {
            for (int j = i + 1; j < varying.Length; j++)
            {
                if (!tiers.Values.Any(sets => sets.Any(set => set.Contains(varying[i]) && set.Contains(varying[j]))))
                {
                    pairs.Add((varying[i], varying[j]));
                }
            }
        }

        // 構成を切り替えるシンボルではない環境のマクロを、定義する組の条件で定義する。
        HashSet<string> axisSymbols = new([.. varying, .. brdf], StringComparer.Ordinal);

        if (_apiAxis)
        {
            axisSymbols.UnionWith(apiMacros);
        }

        if (_platformAxis)
        {
            axisSymbols.UnionWith(platformMacros);
        }

        if (_dx12Axis)
        {
            axisSymbols.Add(UnityGraphicsApis.Dx12Macro);
        }

        ImmutableDictionary<string, string>.Builder baseMacros = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        SortedDictionary<string, List<string>> conditional = new(StringComparer.Ordinal);

        foreach (string name in core.Values.SelectMany(set => set).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (axisSymbols.Contains(name) || userMacros.ContainsKey(name))
            {
                continue;
            }

            UnityGraphicsTarget[] defining = [.. _targets.Where(t => core[t].Contains(name))];

            if (defining.Length == _targets.Length)
            {
                baseMacros[name] = "1";
            }
            else
            {
                Add(conditional, Or(defining.Select(Identity)), name);
            }
        }

        // SHADER_AVAILABLE_* は、API が対応する機能と、要求している機能で決まる。キーワードの条件で要求する機能は、構成ごとに加える (PrepareVariant)。
        Dictionary<UnityGraphicsTarget, IReadOnlySet<string>> available = _targets.ToDictionary(
            t => t,
            t => (IReadOnlySet<string>)required.Union(UnityShaderFeatures.OfApi(t.Api, options.VersionBand)));

        foreach (string feature in available.Values.SelectMany(set => set).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            string name = UnityShaderFeatures.AvailableMacro(feature);
            UnityGraphicsTarget[] defining = [.. _targets.Where(t => available[t].Contains(feature))];

            if (userMacros.ContainsKey(name))
            {
                continue;
            }

            if (defining.Length == _targets.Length)
            {
                baseMacros[name] = "1";
            }
            else
            {
                Add(conditional, Or(defining.Select(Identity)), name);
            }
        }

        CompileTargets = [.. compileTargets.Select(t => UnityGraphicsApis.TryParse(t.Platform, out UnityGraphicsApi api) ? t with { EnvironmentCondition = ApiCondition(api) } : t)];

        if (!CompileTargets.IsEmpty && !userMacros.ContainsKey(DxcMacro))
        {
            BuildCompilerMacro(optional, pairs, conditional, baseMacros, apiMacros);
        }

        // XR は、Windows・macOS・Android の対応する API の構成でだけ有効になる (6.3 で XR を有効にしてビルドして測定。iOS の ARKit では作られない)。
        UnityGraphicsTarget[] stereoInstancing = [.. _targets.Where(t => SupportsXr(t) && StereoInstancingApis.Contains(UnityGraphicsApis.MacroOf(t.Api)))];
        UnityGraphicsTarget[] stereoMultiview = [.. _targets.Where(t => SupportsXr(t) && StereoMultiviewApis.Contains(UnityGraphicsApis.MacroOf(t.Api)))];
        Restrict(ShaderSymbols.StereoInstancingSymbol, stereoInstancing);
        Restrict(ShaderSymbols.StereoMultiviewSymbol, stereoMultiview);

        // 構成の空間に加える順は、宣言の順 (シンボルを調べる順) になる。
        List<EnvironmentAxis> rules = [new([ShaderSymbols.ColorSpaceSymbol], EnvironmentAxisKind.Optional)];

        if (_apiAxis)
        {
            rules.Add(new([.. apiMacros], EnvironmentAxisKind.OneOf));
        }

        if (stereoInstancing.Length > 0)
        {
            rules.Add(new([ShaderSymbols.StereoInstancingSymbol], EnvironmentAxisKind.Optional, RasterOnly: true));
        }

        if (stereoMultiview.Length > 0)
        {
            rules.Add(new([ShaderSymbols.StereoMultiviewSymbol], EnvironmentAxisKind.Optional, RasterOnly: true));
        }

        rules.Add(new([ShaderSymbols.StereoInstancingSymbol, ShaderSymbols.StereoMultiviewSymbol], EnvironmentAxisKind.Exclusive, RasterOnly: true));
        rules.AddRange(requiredGroups.Select(group => new EnvironmentAxis(group, EnvironmentAxisKind.OneOf)));
        rules.AddRange(optional.Select(symbol => new EnvironmentAxis([symbol], EnvironmentAxisKind.Optional)));
        rules.AddRange(pairs.Distinct().Select(pair => new EnvironmentAxis([pair.Item1, pair.Item2], EnvironmentAxisKind.Exclusive)));
        Axes = new EnvironmentAxes([.. rules]);
        BaseMacros = baseMacros.ToImmutable();

        StringBuilder prelude = new();

        foreach ((string condition, List<string> names) in conditional)
        {
            prelude.Append("#if ").Append(condition).Append('\n');

            foreach (string name in names)
            {
                prelude.Append("#define ").Append(name).Append(" 1\n");
            }

            prelude.Append("#endif\n");
        }

        // SHADER_TARGET_AVAILABLE は、API が対応する値と SHADER_TARGET の大きい方になる。
        IGrouping<int, UnityGraphicsTarget>[] levels = [.. _targets.GroupBy(t => UnityShaderFeatures.TargetOf(available[t]))];

        foreach (IGrouping<int, UnityGraphicsTarget> level in levels)
        {
            string value = level.Key.ToString(CultureInfo.InvariantCulture);
            prelude.Append("#if ").Append(levels.Length == 1 ? "1" : Or(level.Select(Identity)))
                .Append("\n#if SHADER_TARGET > ").Append(value).Append("\n#define ").Append(UnityShaderFeatures.TargetAvailableMacro).Append(" SHADER_TARGET\n#else\n#define ")
                .Append(UnityShaderFeatures.TargetAvailableMacro).Append(' ').Append(value).Append("\n#endif\n#endif\n");
        }

        Prelude = prelude.ToString();

        // シンボルが、指定した組の構成でだけ有効になるように、ほかの組だけにある API・プラットフォームと同時に有効にしない。
        void Restrict(string symbol, IEnumerable<UnityGraphicsTarget> allowed)
        {
            UnityGraphicsTarget[] list = [.. allowed];

            if (_apiAxis)
            {
                pairs.AddRange(apiMacros.Where(api => list.All(t => UnityGraphicsApis.MacroOf(t.Api) != api)).Select(api => (symbol, api)));
            }

            if (_platformAxis)
            {
                pairs.AddRange(platformMacros.Where(p => list.All(t => UnityPlatforms.MacroOf(t.Platform) != p)).Select(p => (symbol, p)));
            }
        }
    }

    /// <summary><c>UNITY_COMPILER_DXC</c> を、DXC のコンパイル先の構成で定義する。</summary>
    /// <remarks>同じ構成に DXC と FXC の両方のコンパイル先がある場合 (バージョンが不明な場合など) は、構成を切り替えるシンボルにする。</remarks>
    private void BuildCompilerMacro(
        List<string> optional,
        List<(string, string)> pairs,
        SortedDictionary<string, List<string>> conditional,
        ImmutableDictionary<string, string>.Builder baseMacros,
        string[] apiMacros)
    {
        HlslCompileTarget[] usable = [.. CompileTargets.Where(t => t.IsUsable)];
        HlslCompileTarget[] dxc = [.. usable.Where(IsDxc)];

        if (dxc.Length == 0)
        {
            return;
        }

        if (HasBothCompilers(usable))
        {
            optional.Add(DxcMacro);

            if (_apiAxis)
            {
                pairs.AddRange(apiMacros.Where(api => dxc.All(t => ApiMacroOf(t) != api)).Select(api => (DxcMacro, api)));
            }

            CompileTargets = [.. CompileTargets.Select(t => t with { EnvironmentCondition = t.EnvironmentCondition.And(SymbolCondition.Symbol(DxcMacro, IsDxc(t))) })];
            return;
        }

        string[] conditions = [.. dxc.Select(ConditionText).Distinct(StringComparer.Ordinal)];

        if (conditions.Contains(string.Empty))
        {
            baseMacros[DxcMacro] = "1";
        }
        else
        {
            Add(conditional, string.Join(" || ", conditions.Select(c => $"({c})")), DxcMacro);
        }
    }

    /// <summary>コンパイル先になる構成の条件を、前処理の式で書く。</summary>
    /// <returns>式。条件が存在しなければ空。</returns>
    private string ConditionText(HlslCompileTarget target)
    {
        List<string> parts = UnityGraphicsApis.TryParse(target.Platform, out UnityGraphicsApi api) ? ApiParts(api) : [];

        if (!target.WhenAnySymbol.IsDefaultOrEmpty)
        {
            parts.Add("(" + string.Join(" || ", target.WhenAnySymbol.Select(s => $"defined({s})")) + ")");
        }

        parts.AddRange(target.UnlessAnySymbol.Select(s => $"!defined({s})"));
        return string.Join(" && ", parts);
    }

    /// <summary>組を見分ける、構成を切り替えるシンボルの条件を前処理の式で書く。</summary>
    /// <returns>式。条件が無ければ <c>1</c>。</returns>
    private string Identity(UnityGraphicsTarget target)
    {
        List<string> parts = ApiParts(target.Api);

        if (_platformAxis)
        {
            parts.Add($"defined({UnityPlatforms.MacroOf(target.Platform)})");
        }

        return parts.Count == 0 ? "1" : string.Join(" && ", parts);
    }

    /// <summary>API を見分ける、構成を切り替えるシンボルの条件を前処理の式の項で書く (<see cref="ApiCondition"/> と同じ条件)。</summary>
    private List<string> ApiParts(UnityGraphicsApi api)
    {
        List<string> parts = [];

        if (_apiAxis)
        {
            parts.Add($"defined({UnityGraphicsApis.MacroOf(api)})");
        }

        if (Dx12Part(api) is { } dx12)
        {
            parts.Add(dx12 ? $"defined({UnityGraphicsApis.Dx12Macro})" : $"!defined({UnityGraphicsApis.Dx12Macro})");
        }

        return parts;
    }

    private static bool SupportsXr(UnityGraphicsTarget target) => target.Platform is not UnityPlatform.IOS;

    private static string Or(IEnumerable<string> conditions)
    {
        string[] distinct = [.. conditions.Distinct(StringComparer.Ordinal)];
        return distinct.Length == 1 ? distinct[0] : string.Join(" || ", distinct.Select(c => $"({c})"));
    }

    private static void Add(SortedDictionary<string, List<string>> conditional, string condition, string name)
    {
        if (!conditional.TryGetValue(condition, out List<string>? names))
        {
            names = [];
            conditional[condition] = names;
        }

        names.Add(name);
    }

    private static string? ApiMacroOf(HlslCompileTarget target)
        => UnityGraphicsApis.TryParse(target.Platform, out UnityGraphicsApi api) ? UnityGraphicsApis.MacroOf(api) : null;

    private static bool IsDxc(HlslCompileTarget target) => target.Dialect.Compiler == HlslCompiler.Dxc;

    /// <summary>同じ構成に、使用できる DXC と FXC のコンパイル先が両方あるかを判定する。</summary>
    /// <param name="usable">使用できるコンパイル先。</param>
    /// <returns>存在する場合は <see langword="true"/>。</returns>
    /// <remarks>API を切り替えるシンボルの条件 (<see cref="HlslCompileTarget.EnvironmentCondition"/>) が両立し、一方が有効にするキーワードをもう一方がすべて無効にしない場合は、同じ構成になりうる。</remarks>
    private static bool HasBothCompilers(HlslCompileTarget[] usable)
        => usable.Where(IsDxc).Any(dxc => usable.Any(fxc =>
            !IsDxc(fxc)
            && ApiMacroOf(fxc) == ApiMacroOf(dxc)
            && !dxc.EnvironmentCondition.And(fxc.EnvironmentCondition).IsNever
            && !Separates(dxc, fxc)
            && !Separates(fxc, dxc)));

    private static bool Separates(HlslCompileTarget a, HlslCompileTarget b)
        => !a.WhenAnySymbol.IsDefaultOrEmpty && a.WhenAnySymbol.All(b.UnlessAnySymbol.Contains);
}
