using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Unity;

/// <summary>Unity の環境。</summary>
/// <remarks>
/// <para>
/// 構成の空間は <c>#pragma multi_compile</c> / <c>shader_feature</c> / <c>dynamic_branch</c> から読む (<see cref="ShaderSymbols"/>)。
/// <c>#include_with_pragmas</c> を取り込みとし、Unity のプリプロセッサの規則で前処理する (<see cref="UnityPreprocessorDirectives"/>)。
/// </para>
/// <para>
/// 単位ごとに、<c>#pragma target</c>・<c>require</c>・ステージの指定から <c>SHADER_TARGET</c> と <c>SHADER_REQUIRE_*</c> を定義し (<see cref="UnityShaderFeatures"/>)、
/// <c>CGPROGRAM</c> には Unity が自動で取り込むヘッダを先頭に足す。
/// </para>
/// <para>
/// 定義済みマクロの指定が無ければ (<see cref="SemanticsOptions.PredefinedMacros"/> が <see langword="null"/>)、
/// <see cref="UnityOptions.DefaultPredefinedMacros"/> を使う。
/// </para>
/// </remarks>
/// <param name="options">Unity の環境の設定。</param>
public sealed class UnityHlslEnvironment(UnityOptions options) : IHlslEnvironment
{
    /// <summary><c>CGPROGRAM</c> に Unity が自動で取り込むヘッダ。</summary>
    private static readonly string[] CgAutoIncludes = ["HLSLSupport.cginc", "UnityShaderVariables.cginc"];

    /// <summary>サーフェスシェーダーに Unity が自動で取り込むヘッダ。</summary>
    private static readonly string[] SurfaceAutoIncludes = ["UnityCG.cginc", "Lighting.cginc"];

    /// <summary>Shaderlyn がシェーダーのコードの前に差し込む、自動で取り込むヘッダの #include。同じヘッダの組には同じテキストを返し、字句解析の結果を使い回す。</summary>
    private static readonly ConcurrentDictionary<string, SourceText> CgPreludes = new(StringComparer.Ordinal);

    /// <summary>関数名を第 1 引数に取る <c>#pragma</c>。</summary>
    private static readonly FrozenSet<string> EntryPointPragmas = new[]
    {
        "vertex", "fragment", "geometry", "hull", "domain", "surface", "kernel",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly UnityOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>include ファイルごとの、コンパイラの選び方に関わる <c>#pragma</c> と、取り込む名前。</summary>
    private readonly ConditionalWeakTable<SourceText, IncludedFile> _includedFiles = [];

    /// <summary>単位ごとの、コンパイルするプラットフォームと API の組 (<see cref="GraphicsTargetsOf"/>)。</summary>
    private readonly ConditionalWeakTable<ShaderCompilationUnit, GraphicsTargetList> _graphicsTargets = [];

    /// <summary>Shaderlyn がシェーダーのコードの前に差し込む、環境のマクロを定義するコード。同じコードには同じテキストを返す。</summary>
    private static readonly ConcurrentDictionary<string, SourceText> EnvironmentPreludes = new(StringComparer.Ordinal);

    /// <summary>単位ごとの、構成で変わる環境のマクロの決め方 (<see cref="PrepareUnit"/> で決める)。</summary>
    private readonly ConditionalWeakTable<ShaderCompilationUnit, UnitEnvironment> _unitEnvironments = [];

    /// <summary>Unity の環境の設定。</summary>
    internal UnityOptions Options => _options;

    /// <inheritdoc/>
    public string Name => "unity";

    /// <inheritdoc/>
    bool IShaderEnvironment.DeclaresDisabledSymbols => true;

    /// <inheritdoc/>
    /// <remarks>Unity がコードの外で定義するマクロは、次の接頭辞を持つものと <c>#pragma</c> で宣言したキーワードに限る。</remarks>
    bool IShaderEnvironment.IsNeverPredefined(string name)
        => _options.VersionBand is not null
           && !name.StartsWith("UNITY_", StringComparison.Ordinal)
           && !name.StartsWith("SHADER_", StringComparison.Ordinal)
           && !name.StartsWith("SHADERPASS", StringComparison.Ordinal)
           && !name.StartsWith("INSTANCING_", StringComparison.Ordinal)
           && !name.StartsWith("STEREO_", StringComparison.Ordinal)
           && !name.StartsWith("__", StringComparison.Ordinal);

    /// <inheritdoc/>
    /// <remarks>Unity に付属する DXC は、6.5 までは 1.7 以前。</remarks>
    bool IHlslEnvironment.SupportsNodeShaders => _options.VersionBand is null or UnityVersionBand.Unity6_6OrLater;

    /// <inheritdoc/>
    /// <remarks>2022.3・6.3・6.6 のどれでもエラーになる。</remarks>
    bool IHlslEnvironment.SupportsLongVectors => false;

    /// <inheritdoc/>
    /// <remarks>6.3 ではエラーになり、6.6 では使用できる。</remarks>
    bool IHlslEnvironment.SupportsBooleanResources => _options.VersionBand is not UnityVersionBand.Unity2023_2To6_3;

    /// <inheritdoc/>
    /// <remarks>6.6 に付属する DXC からエラーになる。</remarks>
    bool IHlslEnvironment.SupportsStructuresInTypedBuffers => _options.VersionBand is UnityVersionBand.Unity2022_3 or UnityVersionBand.Unity2023_2To6_3;

    /// <inheritdoc/>
    /// <remarks>6.4 と 6.5 では確認していないため、6.6 と同じ誤りだけを報告する。</remarks>
    int? IHlslEnvironment.GetDxilCompilerVersion(HlslCompileTarget? target)
        => target is null || !Rules.ShaderVariableAnalyzer.IsDirect3D(target)
            ? null
            : _options.VersionBand switch { UnityVersionBand.Unity2022_3 => 106, UnityVersionBand.Unity2023_2To6_3 => 107, null => 110, _ => 109 };

    /// <inheritdoc/>
    /// <remarks>Unity のバージョンが不明な場合は <c>UNITY_VERSION</c> の値が、取り込みを解決できない場合はヘッダのマクロが、実際と違う。</remarks>
    bool IHlslEnvironment.KnowsAllMacros(AnalyzedProgram program)
        => _options.VersionBand is not null
           && (!program.EntryPoints.IsDefaultOrEmpty || program.Tree.Pragmas.Any(p => p.Name == "raytracing"))
           && program.UnresolvedIncludes.IsDefaultOrEmpty;

    /// <inheritdoc/>
    /// <remarks>
    /// 2022.3・6.3・6.6 の実測による。シェーダーモデルで命令を制限するのは DX11 と DX12 だけで、Vulkan では制限しない。
    /// </remarks>
    IEnumerable<(int Model, SymbolCondition When)> IHlslEnvironment.GetShaderModels(AnalyzedProgram program, HlslCompileTarget target)
        => program.EntryPoints.IsDefaultOrEmpty || !Rules.ShaderVariableAnalyzer.IsDirect3D(target) || program.Tree.Pragmas.Any(p => p.Name == "raytracing")
            ? []
            : UnityShaderFeatures.ShaderModelsOf(program.Tree.Pragmas, target, _options.VersionBand);

    /// <inheritdoc/>
    /// <remarks>
    /// Unity のヘッダが引けない環境でも宣言を取り出せるよう、定義されていない名前にだけ使用する最小限のマクロを渡す(<see cref="UnityOptions.UseFallbackMacros"/>、<see cref="UnityShaderStubs"/>、<see cref="PreprocessorOptions.FallbackMacros"/>)。
    /// </remarks>
    public PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(semantics);

        PreprocessorOptions unity = UnityPreprocessorDirectives.Apply(options) with
        {
            PredefinedMacros = semantics.PredefinedMacros ?? UnityOptions.DefaultPredefinedMacros,

            // Unity は #pragma once を効かせない (UN0101)。実際と同じく 2 度取り込む。
            HonorPragmaOnce = false,

            // 2023.2 以降は、#include で取り込んだファイルの #pragma を使わない (キーワードもエントリポイントも効かない)。
            // 2022.3 はどの取り込みの #pragma も使う。バージョンが分からなければ、今までどおりすべて使う。
            PragmaIncludeDirectives = _options.VersionBand is { } band && band != UnityVersionBand.Unity2022_3
                ? UnityPreprocessorDirectives.IncludeDirectives
                : null,
            FallbackMacros = _options.UseFallbackMacros ? UnityShaderStubs.Prelude : options.FallbackMacros,
        };

        // 使えない構文の報告 (HL0003) は、Unity のコンパイルでエラーになることを伝える。
        return unity.WithHlsl(h => h with { DialectName = "Unity" });
    }

    /// <inheritdoc/>
    public PreprocessorOptions PrepareUnit(
        ShaderCompilationUnit unit,
        ImmutableArray<ShaderSyntaxToken> tokens,
        PreprocessorOptions options,
        string filePath)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(options);

        // ヘッダの中の取り込みは、そのヘッダから引けなければ、解析しているシェーダーから引き直す (Unity 6.6 で確かめた)。
        options = options with { FallbackIncludingFilePath = filePath };

        // 共通コード片 (HLSLINCLUDE) は、ファイルの中の同じ種類のものをすべてファイルの順につなぎ、コードブロックより先に読む。
        // その中の #pragma (target / multi_compile / use_dxc など) も、このコードブロックのものとして読む。
        if (unit.Data is UnityProgramBlock { IncludeText: { } includeText })
        {
            options = options with { LeadingText = includeText };
            tokens = WithIncludeTokens(unit, tokens);
        }

        // ステージが 1 つだけなら、そのステージの SHADER_STAGE_* はいつも定義される。2 つ以上なら構成を切り替えるシンボルにする (ShaderSymbols)。
        if (unit.Data is UnityProgramBlock && ShaderSymbols.ReadSingleStage(tokens) is { } stage)
        {
            options = options with { PredefinedMacros = options.PredefinedMacros.SetItem(stage, "1") };
        }

        // コンパイラはパス (コンピュートシェーダーはカーネル) と API ごとに決まる。
        // include ファイルを単体で読んだときは、どこから取り込まれるかで変わるので決めない。
        ImmutableArray<HlslCompileTarget> compileTargets = [];
        UnityCompilerPragmas? included = null;
        UnityCompilerPragmas? includedWithPragmas = null;

        if (IsCompiledShader(unit, filePath, out bool isCompute))
        {
            included = ReadIncludedPragmas(tokens, options, filePath, withPragmasOnly: false);
            includedWithPragmas = ReadIncludedPragmas(tokens, options, filePath, withPragmasOnly: true);
            compileTargets = UnityCompilerSelection.Select(UnityCompilerPragmas.Read(tokens), isCompute, _options, included, includedWithPragmas);
        }

        // 取り込んだファイルの only_renderers / exclude_renderers も含めて、コンパイルする組を決める。
        _graphicsTargets.AddOrUpdate(unit, new GraphicsTargetList(ReadGraphicsTargets(unit, included, includedWithPragmas)));

        // #pragma target が存在しない include ファイルを単体で解析する場合は、要求する機能が決まらないので、既定の SHADER_TARGET のまま解析する。
        ImmutableHashSet<string> features = [.. UnityShaderFeatures.OfTarget("4.5")];

        if (isCompute)
        {
            features = UnityShaderFeatures.OfCompute(UnityCompilerPragmas.Read(tokens).UnconditionalRequirements);

            // コンピュートシェーダーでは SHADER_TARGET は定義されない。利用者とカーネルの指定は残す。
            if (options.PredefinedMacros.GetValueOrDefault(UnityShaderFeatures.TargetMacro) == UnityOptions.DefaultPredefinedMacros[UnityShaderFeatures.TargetMacro])
            {
                options = options with { PredefinedMacros = options.PredefinedMacros.Remove(UnityShaderFeatures.TargetMacro) };
            }
        }
        else if (HasTarget(tokens) || (!compileTargets.IsEmpty && ShaderSymbols.HasEntryPoint(tokens)))
        {
            features = UnityShaderFeatures.Read(tokens, RequirementsOf(UnityCompilerPragmas.Read(tokens), included));
            string? specified = options.PredefinedMacros.GetValueOrDefault(UnityShaderFeatures.TargetMacro);
            options = options with { PredefinedMacros = UnityShaderFeatures.Define(options.PredefinedMacros, features) };

            // 利用者が値を指定していて #pragma target が存在しない場合は、指定を優先する。
            if (specified is not null && specified != UnityOptions.DefaultPredefinedMacros[UnityShaderFeatures.TargetMacro] && !HasTarget(tokens))
            {
                options = options with { PredefinedMacros = options.PredefinedMacros.SetItem(UnityShaderFeatures.TargetMacro, specified) };
            }
        }

        // API・プラットフォーム・設定・コンパイラで変わる環境のマクロは、構成を切り替えるシンボルを条件にして定義する (UnitEnvironment)。
        UnitEnvironment environment = CreateEnvironment(unit, ShaderSymbols.HasEntryPoint(tokens), compileTargets, options.PredefinedMacros, features, out ImmutableDictionary<string, string> userMacros);
        _unitEnvironments.AddOrUpdate(unit, environment);

        options = options with
        {
            PredefinedMacros = environment.BaseMacros.Aggregate(userMacros, (m, pair) => m.SetItem(pair.Key, pair.Value)),
            Prelude = environment.Prelude.Length == 0 ? options.Prelude : EnvironmentPrelude(environment.Prelude + (options.Prelude?.ToString() ?? string.Empty)),
        };

        if (unit.Data is UnityProgramBlock { Block.Delimiter.StartKeyword: "CGPROGRAM" })
        {
            options = WithCgAutoIncludes(options, filePath, ReadSurfaceLighting(tokens));
        }

        return environment.CompileTargets.IsEmpty ? options : options.WithHlsl(h => h with { CompileTargets = environment.CompileTargets });
    }

    /// <summary>単位の環境を作る。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="axes">構成を切り替えるシンボルを作るか (エントリポイントの指定があるか)。</param>
    /// <param name="compileTargets">コンパイル先。</param>
    /// <param name="macros">定義済みマクロ。</param>
    /// <param name="features">どの構成でも要求する機能。</param>
    /// <param name="userMacros">環境のマクロを外した、利用者の定義済みマクロ。</param>
    /// <returns>環境。</returns>
    /// <remarks>
    /// 利用者が既定 (<c>SHADER_API_D3D11</c>・<c>SHADER_API_DESKTOP</c>・<c>UNITY_PLATFORM_WINDOWS</c>) 以外の API やプラットフォームのマクロを定義した場合は、それに当てはまる組だけを解析する。
    /// API のマクロが 1 つも定義されていない場合は、利用者の定義のまま解析する (構成を切り替えるシンボルも作らない)。
    /// </remarks>
    private UnitEnvironment CreateEnvironment(
        ShaderCompilationUnit unit,
        bool axes,
        ImmutableArray<HlslCompileTarget> compileTargets,
        ImmutableDictionary<string, string> macros,
        ImmutableHashSet<string> features,
        out ImmutableDictionary<string, string> userMacros)
    {
        ImmutableArray<UnityGraphicsTarget> targets = GraphicsTargetsOf(unit);

        if (!UnityGraphicsApis.Macros.Any(macros.ContainsKey))
        {
            userMacros = macros;
            return UnitEnvironment.Create(_options, [targets[0]], false, compileTargets, macros, features);
        }

        // 既定の D3D11 と Windows は、ほかの指定が存在する場合は指定として扱わない。
        string[] apis = [.. UnityGraphicsApis.Macros.Where(macros.ContainsKey)];
        apis = apis.Length > 1 ? [.. apis.Where(m => m != UnityGraphicsApis.D3D11Macro)] : apis;
        string[] platforms = [.. UnityPlatforms.SelectorMacros.Where(macros.ContainsKey)];
        platforms = platforms.Any(m => m is not ("UNITY_PLATFORM_WINDOWS" or "SHADER_API_DESKTOP"))
            ? [.. platforms.Where(m => m is not ("UNITY_PLATFORM_WINDOWS" or "SHADER_API_DESKTOP"))]
            : [];
        bool narrowsApi = apis is not [UnityGraphicsApis.D3D11Macro];

        bool Selected(UnityGraphicsTarget t)
            => (!narrowsApi || apis.Contains(UnityGraphicsApis.MacroOf(t.Api))) && platforms.All(m => UnityPlatforms.Matches(m, t.Platform));

        if (narrowsApi || platforms.Length > 0)
        {
            UnityGraphicsTarget[] matching = [.. targets.Where(Selected)];

            // 設定にない組を指定した場合は、指定したプラットフォーム (なければ Windows) と API (なければそのプラットフォームの既定) の組を作る。
            UnityPlatform platform = Enum.GetValues<UnityPlatform>().FirstOrDefault(p => platforms.Length > 0 && platforms.All(m => UnityPlatforms.Matches(m, p)));
            targets = matching.Length > 0
                ? [.. matching]
                : narrowsApi
                    ? [.. apis.Select(UnityGraphicsApis.FromMacro).OfType<UnityGraphicsApi>().Select(api => UnityGraphicsTarget.Of(platform, api))]
                    : [.. UnityPlatforms.DefaultApis(platform).Select(api => UnityGraphicsTarget.Of(platform, api))];
        }

        userMacros = macros.RemoveRange([.. UnityGraphicsApis.Macros, .. UnityPlatforms.SelectorMacros]);
        return UnitEnvironment.Create(_options, targets, axes, compileTargets, userMacros, features);
    }

    /// <summary>Shaderlyn がシェーダーのコードの前に差し込む、環境のマクロを定義するコードを作る。同じコードには同じテキストを返し、字句解析の結果を使い回す。</summary>
    /// <param name="text">コード。</param>
    /// <returns>テキスト。</returns>
    private static SourceText EnvironmentPrelude(string text)
        => EnvironmentPreludes.GetOrAdd(text, static t => SourceText.From(t, "<shaderlyn Unity environment>"));

    /// <inheritdoc/>
    public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens)
        => ShaderSymbols.ReadVariantSpaceFromTokens(WithIncludeTokens(unit, tokens), AxesOf(unit, tokens));

    /// <summary>単位の構成を切り替えるシンボルにする、環境のシンボルを返す。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="tokens">単位のトークン。環境をまだ作っていない場合 (言語サーバーがシンボルだけを読み取る場合) に使用する。</param>
    /// <returns>構成を切り替えるシンボル。</returns>
    private EnvironmentAxes AxesOf(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken>? tokens)
    {
        if (_unitEnvironments.TryGetValue(unit, out UnitEnvironment? environment))
        {
            return environment.Axes;
        }

        bool axes = ShaderSymbols.HasEntryPoint(WithIncludeTokens(unit, tokens ?? new ShaderLexer(unit.Text).Lex(out _)));
        return UnitEnvironment.Create(_options, GraphicsTargetsOf(unit), axes, [], ImmutableDictionary<string, string>.Empty, []).Axes;
    }

    /// <summary>その単位のコードをコンパイルするプラットフォームと API の組を返す。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <returns>組。</returns>
    /// <remarks>
    /// 設定の組から、コードブロックと共通コード片の <c>only_renderers</c> / <c>exclude_renderers</c> で外した API のものを除く。
    /// すべて外していれば、設定の組のまま (どの API でも使用できないことは、コンパイル先で表す)。
    /// バージョンが不明なら、どのバージョンでも外している API だけを除く。
    /// </remarks>
    /// <remarks>
    /// 単位を準備したあと (<see cref="PrepareUnit"/>) は、取り込んだファイルの指定も含めた結果を返す。
    /// 準備する前 (言語サーバーがシンボルだけを読み取る場合) は、コードブロックと共通コード片の指定だけで決める。
    /// </remarks>
    private ImmutableArray<UnityGraphicsTarget> GraphicsTargetsOf(ShaderCompilationUnit unit)
        => _graphicsTargets.TryGetValue(unit, out GraphicsTargetList? list) ? list.Targets : ReadGraphicsTargets(unit, null, null);

    /// <summary>コンパイルする組を、コードブロック・共通コード片・取り込んだファイルの <c>only_renderers</c> / <c>exclude_renderers</c> から決める。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="included">取り込んだファイルの <c>#pragma</c> (2022.3 で有効)。読んでいなければ <see langword="null"/>。</param>
    /// <param name="includedWithPragmas"><c>#include_with_pragmas</c> で取り込んだファイルの <c>#pragma</c> (2023.2 以降で有効)。読んでいなければ <see langword="null"/>。</param>
    /// <returns>組。</returns>
    private ImmutableArray<UnityGraphicsTarget> ReadGraphicsTargets(ShaderCompilationUnit unit, UnityCompilerPragmas? included, UnityCompilerPragmas? includedWithPragmas)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = WithIncludeTokens(unit, new ShaderLexer(unit.Text).Lex(out _));
        UnityCompilerPragmas pragmas = UnityCompilerPragmas.Read(tokens);
        ImmutableArray<UnityGraphicsTarget> configured = _options.Targets;
        UnityGraphicsTarget[] compiled = [.. configured.Where(t => !Excluded(t.Api))];

        // レイトレーシングのパスは DX12 でだけコンパイルされる。
        if (compiled.Any(t => t.Api == UnityGraphicsApi.Direct3D12) && ShaderSymbols.EnumeratePragmaLines(tokens).Any(line => line.Name.Text == "raytracing"))
        {
            compiled = [.. compiled.Where(t => t.Api == UnityGraphicsApi.Direct3D12)];
        }

        return compiled.Length == 0 ? configured : [.. compiled];

        bool Excluded(UnityGraphicsApi api) => _options.VersionBand is { } band
            ? ExcludedIn(api, band)
            : UnityVersions.AllBands.All(b => ExcludedIn(api, b));

        bool ExcludedIn(UnityGraphicsApi api, UnityVersionBand band)
            => UnityCompilerSelection.Effective(pragmas, included, includedWithPragmas, band).ExcludesRenderer(api, band) is not null;
    }

    /// <summary>コードブロックより先に読む共通コード片のトークンを、コードブロックのトークンの前に並べる。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="tokens">コードブロックのトークン。</param>
    /// <returns>並べたトークン。共通コード片が無ければ <paramref name="tokens"/> のまま。</returns>
    private static ImmutableArray<ShaderSyntaxToken> WithIncludeTokens(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens)
    {
        if (unit.Data is not UnityProgramBlock { IncludeText: { } includeText })
        {
            return tokens;
        }

        ImmutableArray<ShaderSyntaxToken> included = new ShaderLexer(includeText).Lex(out _);
        return [.. included.Where(t => t.Kind != ShaderSyntaxKind.EndOfFileToken), .. tokens];
    }

    /// <inheritdoc/>
    public VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result)
        => ShaderSymbols.ReadVariantSpace(result.Pragmas, AxesOf(unit, null));

    /// <inheritdoc/>
    /// <remarks>先頭が下線で小文字を含まない名前を候補とし、プラットフォームマクロとの混同を避ける。</remarks>
    public bool LooksLikeVariantSymbol(string name)
        => name is { Length: > 1 }
           && name[0] == '_'
           && !name.Any(char.IsAsciiLetterLower);

    /// <inheritdoc/>
    /// <remarks>Unity には、コンパイルのときに作られて取り込まれるヘッダが無い。取り込むヘッダはどれもファイルとしてある。</remarks>
    public bool IsGeneratedInclude(string path) => false;

    /// <inheritdoc/>
    /// <remarks>エントリポイントは対象の <c>#pragma</c> の第 1 引数を参照する。カーネルごとに前処理するため、別のカーネルの <c>#pragma kernel</c> は対象外。</remarks>
    public ImmutableArray<ShaderEntryPoint> ReadEntryPoints(ShaderCompilationUnit unit, PreprocessResult result)
    {
        ArgumentNullException.ThrowIfNull(unit);

        ImmutableArray<ShaderEntryPoint>.Builder entryPoints = ImmutableArray.CreateBuilder<ShaderEntryPoint>();

        foreach (PragmaDirective pragma in result.Pragmas)
        {
            if (!EntryPointPragmas.Contains(pragma.Name)
                || pragma.Arguments.FirstOrDefault() is not { Kind: ShaderSyntaxKind.IdentifierToken } name)
            {
                continue;
            }

            if (unit.Name is { } kernel
                && string.Equals(pragma.Name, "kernel", StringComparison.Ordinal)
                && !string.Equals(name.Text, kernel, StringComparison.Ordinal))
            {
                continue;
            }

            entryPoints.Add(new ShaderEntryPoint(name.Text, "#pragma " + pragma.Name, name.GetLocation(), StageOf(pragma.Name)));
        }

        return entryPoints.ToImmutable();
    }

    /// <summary>エントリポイントを指定する <c>#pragma</c> の名前から、ステージを返す。</summary>
    /// <param name="pragma"><c>#pragma</c> の名前。</param>
    /// <returns>ステージ。<c>surface</c> (Unity がエントリポイントを作る) は <see langword="null"/>。</returns>
    private static HlslShaderStage? StageOf(string pragma) => pragma switch
    {
        "vertex" => HlslShaderStage.Vertex,
        "fragment" => HlslShaderStage.Pixel,
        "geometry" => HlslShaderStage.Geometry,
        "hull" => HlslShaderStage.Hull,
        "domain" => HlslShaderStage.Domain,
        "kernel" => HlslShaderStage.Compute,
        _ => null,
    };

    /// <summary>取り込む include ファイルの中の、コンパイル先に関わる <c>#pragma</c> を集める。</summary>
    /// <param name="tokens">コードブロックを字句解析しただけのトークン列。</param>
    /// <param name="options">この単位の設定。include の解決に使う。</param>
    /// <param name="filePath">解析しているファイルのパス。</param>
    /// <param name="withPragmasOnly"><c>#include_with_pragmas</c> だけをたどるか。</param>
    /// <returns>集めたもの。そのバージョンでありえないか、何も無ければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 2022.3 は、どの include ファイルの中の指定も使う。
    /// 2023.2 以降は <c>#include</c> の中の指定を無視して FXC に渡し、<c>#include_with_pragmas</c> の中の指定だけを使う (実測)。
    /// <paramref name="withPragmasOnly"/> が <see langword="false"/> なら 2022.3 の分を、<see langword="true"/> なら 2023.2 以降の分を集め、
    /// バージョンが分かっていて使わない分は読まない。
    /// </para>
    /// <para>
    /// <c>#if</c> は評価せず、書かれた <c>#include</c> を全部たどる。ファイルの中身は <see cref="SourceText"/> ごとに覚える。
    /// </para>
    /// </remarks>
    private UnityCompilerPragmas? ReadIncludedPragmas(
        ImmutableArray<ShaderSyntaxToken> tokens,
        PreprocessorOptions options,
        string filePath,
        bool withPragmasOnly)
    {
        if (options.IncludeResolver is not { } resolver
            || (_options.VersionBand is { } band && (band == UnityVersionBand.Unity2022_3) == withPragmasOnly))
        {
            return null;
        }

        UnityCompilerPragmas result = new();
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Stack<(string Name, string From)> pending = new(ReadIncludeNames(tokens, withPragmasOnly).Select(name => (name, filePath)).Reverse());

        while (pending.Count > 0 && visited.Count < 4096)
        {
            (string name, string from) = pending.Pop();

            if (!resolver.TryResolve(name, from, out SourceText? header)
                || !visited.Add(header.FilePath ?? name))
            {
                continue;
            }

            IncludedFile file = _includedFiles.GetValue(header, text =>
            {
                ImmutableArray<ShaderSyntaxToken> headerTokens = options.TokenCache is { } cache
                    ? cache.GetOrLex(text, out _)
                    : new ShaderLexer(text).Lex(out _);

                return new IncludedFile(UnityCompilerPragmas.Read(headerTokens), ReadIncludeNames(headerTokens, false), ReadIncludeNames(headerTokens, true));
            });

            // only_renderers は後の行が有効になるので、これまでに取り込んだ分を前に置く。
            if (!file.Pragmas.HasNoCompilerPragmas)
            {
                result = file.Pragmas.WithIncluded(result);
            }

            foreach (string next in (withPragmasOnly ? file.WithPragmasIncludes : file.Includes).Reverse())
            {
                pending.Push((next, header.FilePath ?? from));
            }
        }

        return result.HasNoCompilerPragmas ? null : result;
    }

    /// <summary>トークン列の <c>#include "..."</c> / <c>#include_with_pragmas "..."</c> の名前を集める。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <param name="withPragmasOnly"><c>#include_with_pragmas</c> だけを集めるか。</param>
    /// <returns>名前 (引用符を外したもの)。</returns>
    private static ImmutableArray<string> ReadIncludeNames(ImmutableArray<ShaderSyntaxToken> tokens, bool withPragmasOnly)
    {
        ImmutableArray<string>.Builder names = ImmutableArray.CreateBuilder<string>();

        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.HashToken
                && tokens[i].IsAtLineStart
                && (tokens[i + 1].Text == "include_with_pragmas" || (!withPragmasOnly && tokens[i + 1].Text == "include"))
                && tokens[i + 2].Kind == ShaderSyntaxKind.StringLiteralToken
                && !tokens[i + 2].IsAtLineStart
                && tokens[i + 2].Text.Length >= 2)
            {
                names.Add(tokens[i + 2].Text[1..^1]);
            }
        }

        return names.ToImmutable();
    }

    /// <summary>Unity がそのままコンパイルする単位 (<c>.shader</c> のパスか <c>.compute</c> のカーネル) かを判定する。</summary>
    /// <param name="unit">コンパイル単位。</param>
    /// <param name="filePath">解析しているファイルのパス。</param>
    /// <param name="isCompute">コンピュートシェーダーなら <see langword="true"/>。</param>
    /// <returns>コンパイルする単位なら <see langword="true"/>。</returns>
    private static bool IsCompiledShader(ShaderCompilationUnit unit, string filePath, out bool isCompute)
    {
        isCompute = unit.Data is UnityProgramBlock { Block: null }
                    && string.Equals(Path.GetExtension(filePath), ".compute", StringComparison.OrdinalIgnoreCase);

        return isCompute || unit.Data is UnityProgramBlock { Block: not null };
    }

    /// <summary><c>#pragma surface 関数 照明モデル</c> から照明モデルの名前を読む。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>照明モデルの名前。サーフェスシェーダーでなければ <see langword="null"/>。</returns>
    private static string? ReadSurfaceLighting(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i + 4 < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.HashToken
                && tokens[i].IsAtLineStart
                && tokens[i + 1].Text == "pragma"
                && tokens[i + 2].Text == "surface"
                && !tokens[i + 3].IsAtLineStart
                && !tokens[i + 4].IsAtLineStart)
            {
                return tokens[i + 4].Text;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// キーワードを添えた <c>#pragma target</c> は、そのキーワードを有効にした構成だけのシェーダーモデルである。
    /// URP の <c>DOTS.hlsl</c> は <c>#pragma target 4.5 DOTS_INSTANCING_ON</c> と書く。読まないと、DOTS の構成も
    /// 低いシェーダーモデルで読み、<c>UnityInstancing.hlsl</c> の「4.5 以上が要る」<c>#error</c> に到達していた。
    /// </para>
    /// <para>
    /// 添えたキーワードのどれかを有効にした構成で、要求する機能を加える (<see cref="UnityShaderFeatures"/>)。<c>#pragma require 値 : キーワード</c> も同じ。
    /// 取り込んだヘッダに書いたもの (<c>#include_with_pragmas</c>) も、既定の構成の展開の結果から読む。
    /// </para>
    /// </remarks>
    public ImmutableDictionary<string, string> PrepareVariant(
        ShaderCompilationUnit unit,
        PreprocessResult baseline,
        ImmutableArray<string> enabledSymbols,
        ImmutableDictionary<string, string> macros)
    {
        ArgumentNullException.ThrowIfNull(macros);

        HashSet<string> added = new(StringComparer.Ordinal);

        foreach (PragmaDirective pragma in baseline.Pragmas)
        {
            string[] arguments = [.. pragma.Arguments.Select(a => a.Text)];
            int colon = Array.IndexOf(arguments, ":");

            if (pragma.Name == "target" && arguments.Length > 1 && arguments.Skip(1).Any(enabledSymbols.Contains))
            {
                added.UnionWith(UnityShaderFeatures.OfTarget(arguments[0]));
            }
            else if (pragma.Name == "require" && colon > 0 && arguments.Skip(colon + 1).Any(enabledSymbols.Contains))
            {
                added.UnionWith(arguments.Take(colon).SelectMany(a => UnityShaderFeatures.OfRequirement(a.ToLowerInvariant())));
            }
        }

        string[] missing = [.. added.Where(f => !macros.ContainsKey(UnityShaderFeatures.RequireMacro(f)))];

        if (missing.Length == 0)
        {
            return macros;
        }

        macros = macros.SetItems(missing.Select(f => KeyValuePair.Create(UnityShaderFeatures.AvailableMacro(f), "1")));

        // コンピュートシェーダーでは、SHADER_TARGET と SHADER_REQUIRE_* は定義されない。
        return macros.ContainsKey(UnityShaderFeatures.TargetMacro)
            ? UnityShaderFeatures.Define(macros, UnityShaderFeatures.ReadDefined(macros).Union(missing))
            : macros;
    }

    /// <summary>キーワードの条件が存在しない <c>#pragma require</c> の値を返す。取り込んだファイルのものは 2022.3 でだけ有効になる。</summary>
    private IEnumerable<string> RequirementsOf(UnityCompilerPragmas pragmas, UnityCompilerPragmas? included)
        => _options.VersionBand == UnityVersionBand.Unity2022_3 && included is not null
            ? pragmas.UnconditionalRequirements.Concat(included.UnconditionalRequirements)
            : pragmas.UnconditionalRequirements;

    private static bool HasTarget(ImmutableArray<ShaderSyntaxToken> tokens)
        => ShaderSymbols.EnumeratePragmaLines(tokens).Any(line => line.Name.Text == "target");

    /// <summary><c>CGPROGRAM</c> に Unity が自動で取り込むヘッダを、展開前のソースに追加する。</summary>
    /// <returns>追加後の設定。必要なヘッダをすべて解決できなければ元の設定。</returns>
    /// <remarks>
    /// 通常のブロックには <c>HLSLSupport.cginc</c> と <c>UnityShaderVariables.cginc</c> を追加し、サーフェスシェーダーには照明モデルに応じたヘッダも追加する。
    /// 挿入先は実在するファイルではないため、ヘッダは絶対パスで指定する。
    /// </remarks>
    private static PreprocessorOptions WithCgAutoIncludes(
        PreprocessorOptions options,
        string filePath,
        string? surfaceLighting)
    {
        if (options.IncludeResolver is not { } resolver)
        {
            return options;
        }

        IEnumerable<string> names = CgAutoIncludes;

        if (surfaceLighting is not null)
        {
            names = names.Concat(SurfaceAutoIncludes);

            if (surfaceLighting.StartsWith("Standard", StringComparison.Ordinal))
            {
                names = names.Append("UnityPBSLighting.cginc");
            }
        }

        StringBuilder includes = new();

        foreach (string name in names)
        {
            if (!resolver.TryResolve(name, filePath, out SourceText? header) || string.IsNullOrEmpty(header.FilePath))
            {
                return options;
            }

            includes.Append("#include \"").Append(header.FilePath.Replace('\\', '/')).Append("\"\n");
        }

        string key = (options.Prelude?.ToString() ?? string.Empty) + "\n" + includes;
        SourceText prelude = CgPreludes.GetOrAdd(
            key,
            static (k, path) => SourceText.From(k, path),
            options.Prelude?.FilePath ?? "<shaderlyn CGPROGRAM>");

        return options with { Prelude = prelude };
    }
}

/// <summary>単位のコードをコンパイルするプラットフォームと API の組。</summary>
/// <param name="Targets">組。</param>
internal sealed record GraphicsTargetList(ImmutableArray<UnityGraphicsTarget> Targets);

/// <summary>include ファイル 1 つの、コンパイラの選び方に関わる <c>#pragma</c> と、取り込む名前。</summary>
/// <param name="Pragmas"><c>#pragma</c>。</param>
/// <param name="Includes">取り込む名前。</param>
/// <param name="WithPragmasIncludes"><c>#include_with_pragmas</c> で取り込む名前。</param>
internal sealed record IncludedFile(UnityCompilerPragmas Pragmas, ImmutableArray<string> Includes, ImmutableArray<string> WithPragmasIncludes);
