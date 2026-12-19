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
/// <c>#include_with_pragmas</c> を取り込みとし、<c>#line</c> を使えない指令とする (<see cref="UnityPreprocessorDirectives"/>)。
/// </para>
/// <para>
/// 単位ごとに、<c>#pragma target</c> から <c>SHADER_TARGET</c> を定義し、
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

    /// <summary>作った先頭のコード。同じヘッダの組には同じテキストを返し、字句解析の結果を使い回す。</summary>
    private static readonly ConcurrentDictionary<string, SourceText> CgPreludes = new(StringComparer.Ordinal);

    /// <summary>関数名を第 1 引数に取る <c>#pragma</c>。</summary>
    private static readonly FrozenSet<string> EntryPointPragmas = new[]
    {
        "vertex", "fragment", "geometry", "hull", "domain", "surface", "kernel",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly UnityOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>include ファイルごとの、コンパイラの選び方に関わる <c>#pragma</c> と、取り込む名前。</summary>
    private readonly ConditionalWeakTable<SourceText, IncludedFile> _includedFiles = [];

    /// <summary>単位ごとの、コンパイルする API のマクロ (<see cref="ApiMacrosOf"/>)。</summary>
    private readonly ConditionalWeakTable<ShaderCompilationUnit, ApiMacroList> _apiMacros = [];

    /// <summary>単位ごとの、構成で変わる環境のマクロの決め方 (<see cref="PrepareUnit"/> で決める)。</summary>
    private readonly ConditionalWeakTable<ShaderCompilationUnit, UnitEnvironment> _unitEnvironments = [];

    /// <summary>Unity が API と <c>SHADER_TARGET</c> で定義する、機能のマクロ。</summary>
    /// <remarks><c>SHADER_TARGET</c> が 45 以上ならどの API でも定義され、45 未満では Vulkan と Metal でだけ定義される (2022.3・6.3・6.6 で測定)。</remarks>
    private static readonly string[] AvailableMacros = ["SHADER_AVAILABLE_COMPUTE", "SHADER_AVAILABLE_RANDOMWRITE", "SHADER_AVAILABLE_MSAATEX"];

    /// <summary><c>SHADER_TARGET</c> によらず <see cref="AvailableMacros"/> を定義する API のマクロ。</summary>
    private static readonly string[] AlwaysAvailableApis = ["SHADER_API_VULKAN", "SHADER_API_METAL"];

    /// <summary>Unity の環境の設定。</summary>
    internal UnityOptions Options => _options;

    /// <inheritdoc/>
    public string Name => "unity";

    /// <inheritdoc/>
    bool IShaderEnvironment.DeclaresDisabledSymbols => true;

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

        // カーネルの指定のほうが具体的なので、同じ名前ならそちらが勝つ。
        if (ReadShaderTarget(tokens) is { } shaderTarget
            && unit.ExtraMacros?.ContainsKey("SHADER_TARGET") != true)
        {
            options = options with { PredefinedMacros = options.PredefinedMacros.SetItem("SHADER_TARGET", shaderTarget) };
        }

        // ステージが 1 つだけなら、そのステージの SHADER_STAGE_* はいつも定義される。2 つ以上なら構成の軸にする (ShaderSymbols)。
        if (unit.Data is UnityProgramBlock && ShaderSymbols.ReadSingleStage(tokens) is { } stage)
        {
            options = options with { PredefinedMacros = options.PredefinedMacros.SetItem(stage, "1") };
        }

        // API が 1 つなら、そのマクロをいつも定義する。2 つ以上なら構成の軸にする (ShaderSymbols)。
        ImmutableArray<string> apis = ApiMacrosOf(unit);
        bool apiAxis = apis.Length > 1 && ShaderSymbols.HasEntryPoint(tokens);
        bool managesPlatform = IsDefaultPlatform(options.PredefinedMacros);
        bool managesCompiler = !options.PredefinedMacros.ContainsKey(UnitEnvironment.DxcMacro);
        options = options with { PredefinedMacros = WithApiMacros(options.PredefinedMacros, apis, apiAxis) };
        ImmutableArray<HlslCompileTarget> targets = [];

        if (unit.Data is UnityProgramBlock { Block.Delimiter.StartKeyword: "CGPROGRAM" })
        {
            options = WithCgAutoIncludes(options, filePath, ReadSurfaceLighting(tokens));
        }

        // コンパイラはパス (コンピュートシェーダーはカーネル) と API ごとに決まる。
        // include ファイルを単体で読んだときは、どこから取り込まれるかで変わるので決めない。
        if (IsCompiledShader(unit, filePath, out bool isCompute))
        {
            targets = UnityCompilerSelection.Select(
                UnityCompilerPragmas.Read(tokens),
                isCompute,
                _options,
                ReadIncludedPragmas(tokens, options, filePath, withPragmasOnly: false),
                ReadIncludedPragmas(tokens, options, filePath, withPragmasOnly: true));

            // API を構成の軸にしたら、その API のコンパイル先は、その API の構成だけのものになる。
            if (apiAxis)
            {
                targets = [.. targets.Select(t => UnitEnvironment.ApiMacroOf(t) is { } macro && apis.Contains(macro)
                    ? t with { EnvironmentCondition = SymbolCondition.Symbol(macro) }
                    : t)];
            }
        }

        UnitEnvironment environment = new(apiAxis ? apis : [], targets, managesPlatform, managesCompiler && !targets.IsEmpty);

        // 同じ構成が DXC と FXC の両方でコンパイルされる場合は、UNITY_COMPILER_DXC を構成の軸にする (ShaderSymbols)。
        if (environment.IsDxcAxis)
        {
            targets = [.. targets.Select(t => t with
            {
                EnvironmentCondition = t.EnvironmentCondition.And(SymbolCondition.Symbol(UnitEnvironment.DxcMacro, t.Dialect.Compiler == HlslCompiler.Dxc)),
            })];
        }

        _unitEnvironments.AddOrUpdate(unit, environment);
        options = options with { PredefinedMacros = environment.Apply([], options.PredefinedMacros) };

        return targets.IsEmpty ? options : options.WithHlsl(h => h with { CompileTargets = targets });
    }

    /// <summary>定義済みマクロの <c>UNITY_PLATFORM_*</c> が既定のもの (利用者が別のプラットフォームを指定していない) かを判定する。</summary>
    /// <param name="macros">定義済みマクロ。</param>
    /// <returns>既定の場合は <see langword="true"/>。API に合わせて書き換える。</returns>
    private static bool IsDefaultPlatform(ImmutableDictionary<string, string> macros)
        => macros.ContainsKey(UnityGraphicsApis.WindowsPlatformMacro)
           && !macros.Keys.Any(name => name.StartsWith("UNITY_PLATFORM_", StringComparison.Ordinal)
                                       && name != UnityGraphicsApis.WindowsPlatformMacro
                                       && !name.StartsWith("UNITY_PLATFORM_SUPPORTS_", StringComparison.Ordinal));

    /// <inheritdoc/>
    public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens)
        => ShaderSymbols.ReadVariantSpaceFromTokens(WithIncludeTokens(unit, tokens), ApiMacrosOf(unit), DxcAxisExclusions(unit));

    /// <summary><c>UNITY_COMPILER_DXC</c> を構成の軸にする単位の、DXC でコンパイルされない API のマクロを返す。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <returns>API のマクロ。軸にしない場合は <see langword="null"/>。</returns>
    private ImmutableArray<string>? DxcAxisExclusions(ShaderCompilationUnit unit)
        => _unitEnvironments.TryGetValue(unit, out UnitEnvironment? environment) && environment.IsDxcAxis ? environment.FxcOnlyApis : null;

    /// <summary>その単位のコードをコンパイルする API の <c>SHADER_API_*</c> を返す。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <returns>マクロの名前。<c>SHADER_API_D3D11</c> があれば先頭に置く (既定の構成にする)。</returns>
    /// <remarks>
    /// 設定の API から、コードブロックと共通コード片の <c>only_renderers</c> / <c>exclude_renderers</c> で外したものを除く。
    /// すべて外していれば、設定の API のまま (どの API でも使用できないことは、コンパイル先で表す)。
    /// バージョンが不明なら、どのバージョンでも外している API だけを除く。
    /// </remarks>
    private ImmutableArray<string> ApiMacrosOf(ShaderCompilationUnit unit)
        => _apiMacros.GetValue(unit, u =>
        {
            UnityCompilerPragmas pragmas = UnityCompilerPragmas.Read(WithIncludeTokens(u, new ShaderLexer(u.Text).Lex(out _)));
            ImmutableArray<UnityGraphicsApi> configured = _options.GraphicsApis.IsDefaultOrEmpty ? UnityGraphicsApis.Default : _options.GraphicsApis;
            UnityGraphicsApi[] compiled = [.. configured.Where(api => !Excluded(api))];

            return new ApiMacroList([
                .. (compiled.Length == 0 ? configured.AsEnumerable() : compiled)
                    .Select(UnityGraphicsApis.MacroOf)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(macro => macro == UnityGraphicsApis.D3D11Macro ? 0 : 1),
            ]);

            bool Excluded(UnityGraphicsApi api) => _options.VersionBand is { } band
                ? pragmas.ExcludesRenderer(api, band) is not null
                : UnityVersions.AllBands.All(b => pragmas.ExcludesRenderer(api, b) is not null);
        }).Macros;

    /// <summary>定義済みマクロの <c>SHADER_API_*</c> を、コンパイルする API のものにする。</summary>
    /// <param name="macros">定義済みマクロ。</param>
    /// <param name="apis">コンパイルする API のマクロ。</param>
    /// <param name="axis">API を構成の軸にするか。</param>
    /// <returns>書き換えたマクロ。</returns>
    /// <remarks>
    /// 利用者が <c>--define</c> で別の API のマクロを定義していれば、既定の <c>SHADER_API_D3D11</c> を外して、その API に固定する。
    /// 既定の <c>SHADER_API_D3D11</c> も無ければ、利用者の指定のまま。
    /// </remarks>
    private static ImmutableDictionary<string, string> WithApiMacros(ImmutableDictionary<string, string> macros, ImmutableArray<string> apis, bool axis)
    {
        if (UnityGraphicsApis.Macros.Any(m => m != UnityGraphicsApis.D3D11Macro && macros.ContainsKey(m)))
        {
            macros = macros.Remove(UnityGraphicsApis.D3D11Macro);
        }
        else if (macros.ContainsKey(UnityGraphicsApis.D3D11Macro))
        {
            macros = axis ? macros.Remove(UnityGraphicsApis.D3D11Macro) : macros.Remove(UnityGraphicsApis.D3D11Macro).SetItem(apis[0], "1");
        }
        else
        {
            return macros;
        }

        // SHADER_TARGET が 45 未満で API が分かれていれば、Vulkan と Metal の構成でだけ定義する (PrepareVariant)。
        return ReadTarget(macros) >= 45 || AlwaysAvailableApis.Any(macros.ContainsKey) ? WithAvailableMacros(macros) : macros;
    }

    /// <summary><see cref="AvailableMacros"/> を定義する。</summary>
    /// <param name="macros">定義済みマクロ。</param>
    /// <returns>定義したマクロ。</returns>
    private static ImmutableDictionary<string, string> WithAvailableMacros(ImmutableDictionary<string, string> macros)
        => AvailableMacros.Aggregate(macros, (m, name) => m.ContainsKey(name) ? m : m.SetItem(name, "1"));

    /// <summary>定義済みマクロの <c>SHADER_TARGET</c> の値を読む。</summary>
    /// <param name="macros">定義済みマクロ。</param>
    /// <returns>値。読めなければ -1。</returns>
    private static int ReadTarget(ImmutableDictionary<string, string> macros)
        => macros.TryGetValue("SHADER_TARGET", out string? text) && int.TryParse(text, CultureInfo.InvariantCulture, out int value) ? value : -1;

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
        => ShaderSymbols.ReadVariantSpace(result.Pragmas, ApiMacrosOf(unit), DxcAxisExclusions(unit));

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
    /// 添えたキーワードのどれかを有効にした構成で、<c>SHADER_TARGET</c> を引き上げる (下げはしない)。
    /// 取り込んだヘッダに書いたもの (<c>#include_with_pragmas</c>) も、既定の構成の展開の結果から読む。
    /// </para>
    /// <para>
    /// <c>SHADER_TARGET</c> が 45 以上になった構成と、Vulkan・Metal の構成では、<see cref="AvailableMacros"/> も定義する。
    /// </para>
    /// </remarks>
    public ImmutableDictionary<string, string> PrepareVariant(
        ShaderCompilationUnit unit,
        PreprocessResult baseline,
        ImmutableArray<string> enabledSymbols,
        ImmutableDictionary<string, string> macros)
    {
        ArgumentNullException.ThrowIfNull(macros);

        int current = ReadTarget(macros);
        int best = current;

        foreach (PragmaDirective pragma in baseline.Pragmas)
        {
            ShaderSyntaxToken[] arguments = [.. pragma.Arguments];

            if (pragma.Name != "target"
                || arguments.Length < 2
                || ParseShaderModel(arguments[0].Text) is not { } model
                || !arguments.Skip(1).Any(keyword => enabledSymbols.Contains(keyword.Text)))
            {
                continue;
            }

            best = Math.Max(best, model);
        }

        if (best > current)
        {
            macros = macros.SetItem("SHADER_TARGET", best.ToString(CultureInfo.InvariantCulture));
        }

        if (_unitEnvironments.TryGetValue(unit, out UnitEnvironment? environment))
        {
            macros = environment.Apply(enabledSymbols, macros);
        }

        return best >= 45 || enabledSymbols.Any(AlwaysAvailableApis.Contains) ? WithAvailableMacros(macros) : macros;
    }

    /// <summary>シェーダーモデルの書き方 (<c>4.5</c>) を、<c>SHADER_TARGET</c> の値 (<c>45</c>) にする。</summary>
    /// <param name="text">数値トークンの文字列。</param>
    /// <returns>値。読めなければ <see langword="null"/>。</returns>
    private static int? ParseShaderModel(string text)
    {
        int dot = text.IndexOf('.', StringComparison.Ordinal);

        return dot > 0 && dot + 1 < text.Length && int.TryParse(text.AsSpan(0, dot), out int major) && char.IsAsciiDigit(text[dot + 1])
            ? (major * 10) + (text[dot + 1] - '0')
            : null;
    }

    /// <summary><c>#pragma target</c> から、Unity が定義する <c>SHADER_TARGET</c> の値を読む。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>
    /// <c>SHADER_TARGET</c> の値 (<c>#pragma target 3.5</c> なら <c>35</c>)。
    /// 指定が無ければ <see langword="null"/>。
    /// </returns>
    /// <remarks>
    /// 複数の指定があれば最大値を採用する。
    /// 未指定時の既定値や、ほかの <c>#pragma</c> による値の引き上げはここでは推定しない。
    /// </remarks>
    private static string? ReadShaderTarget(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int best = -1;

        for (int i = 0; i + 3 < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.HashToken
                || !tokens[i].IsAtLineStart
                || tokens[i + 1].Text != "pragma"
                || tokens[i + 2].Text != "target"
                || tokens[i + 3].IsAtLineStart)
            {
                continue;
            }

            // キーワードを添えた指定 (#pragma target 4.5 DOTS_INSTANCING_ON) は、そのキーワードの構成だけのもの (PrepareVariant)。
            if (i + 4 < tokens.Length && !tokens[i + 4].IsAtLineStart && tokens[i + 4].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            // "4.5" は 1 つの数値トークンになる。"4.5" 以外の書き方 ("4.5 compute" の後半など) は無視する。
            string text = tokens[i + 3].Text;
            int dot = text.IndexOf('.');

            if (dot > 0
                && dot + 1 < text.Length
                && int.TryParse(text.AsSpan(0, dot), out int major)
                && char.IsAsciiDigit(text[dot + 1]))
            {
                best = Math.Max(best, (major * 10) + (text[dot + 1] - '0'));
            }
        }

        return best < 0 ? null : best.ToString(CultureInfo.InvariantCulture);
    }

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

/// <summary>単位のコードをコンパイルする API のマクロ。</summary>
/// <param name="Macros">マクロの名前。</param>
internal sealed record ApiMacroList(ImmutableArray<string> Macros);

/// <summary>単位の構成ごとに、API とコンパイラで変わる環境のマクロ (<c>UNITY_PLATFORM_*</c>・<c>UNITY_COMPILER_DXC</c>) の決め方。</summary>
/// <param name="AxisApis">構成の軸にした API のマクロ。軸にしない場合は空。</param>
/// <param name="Targets">コンパイル先。include ファイルを単体で解析する場合は空。</param>
/// <param name="ManagesPlatform"><c>UNITY_PLATFORM_*</c> を API に合わせるか。利用者が別のプラットフォームを指定した場合は合わせない。</param>
/// <param name="ManagesCompiler"><c>UNITY_COMPILER_DXC</c> をコンパイル先に合わせるか。利用者が定義した場合は合わせない。</param>
/// <remarks>
/// <c>UNITY_COMPILER_DXC</c> は、構成の API とキーワードで決まるコンパイル先がすべて DXC の場合に定義する。
/// 同じ構成に DXC と FXC の両方のコンパイル先がある場合 (6.6 の DX11 と DX12 など) は、構成の軸にする (<see cref="IsDxcAxis"/>)。
/// </remarks>
internal sealed record UnitEnvironment(ImmutableArray<string> AxisApis, ImmutableArray<HlslCompileTarget> Targets, bool ManagesPlatform, bool ManagesCompiler)
{
    /// <summary>DXC でコンパイルするときに Unity が定義するマクロ。</summary>
    internal const string DxcMacro = "UNITY_COMPILER_DXC";

    /// <summary><c>UNITY_COMPILER_DXC</c> を構成の軸にするか。</summary>
    public bool IsDxcAxis { get; } = ManagesCompiler && HasBothCompilers(Targets);

    /// <summary>軸にした API のうち、DXC でコンパイルされないもの。<c>UNITY_COMPILER_DXC</c> と同時には有効にならない。</summary>
    public ImmutableArray<string> FxcOnlyApis => [.. AxisApis.Where(api => !Targets.Any(t => t.IsUsable && IsDxc(t) && ApiMacroOf(t) == api))];

    /// <summary>構成のマクロに、その構成の API とコンパイラのマクロを反映する。</summary>
    /// <param name="enabledSymbols">構成で有効にしたシンボル。</param>
    /// <param name="macros">構成のマクロ。</param>
    /// <returns>反映したマクロ。</returns>
    /// <remarks>
    /// <para>
    /// 構成の API は、有効にしたシンボルか定義済みのマクロから読む。どちらにも存在しなければ既定の構成の API (軸の先頭)。
    /// </para>
    /// <para>
    /// 有効にしたシンボルに API が 2 つ以上ある場合 (1 つの木にまとめられるかの確認) は、
    /// 定義済みのマクロはどの API でも定義される場合だけ残し、定義されていないマクロはどれかの API で定義されれば定義する。
    /// API を 1 つずつ有効にした結果を、ShaderCompilationBuilder の EnvironmentPrelude がこの規則で 1 つの木にまとめる。
    /// </para>
    /// </remarks>
    public ImmutableDictionary<string, string> Apply(ImmutableArray<string> enabledSymbols, ImmutableDictionary<string, string> macros)
    {
        string[] apis = [.. enabledSymbols.Where(UnityGraphicsApis.Macros.Contains).Distinct(StringComparer.Ordinal)];

        if (apis.Length == 0)
        {
            string? api = UnityGraphicsApis.Macros.FirstOrDefault(macros.ContainsKey) ?? (AxisApis.IsEmpty ? null : AxisApis[0]);

            if (api is null)
            {
                return macros;
            }

            apis = [api];
        }

        if (ManagesPlatform)
        {
            macros = Set(macros, UnityGraphicsApis.WindowsPlatformMacro, [.. apis.Select(a => UnityGraphicsApis.PlatformMacroOf(a) == UnityGraphicsApis.WindowsPlatformMacro)]);
            macros = Set(macros, UnityGraphicsApis.OsxPlatformMacro, [.. apis.Select(a => UnityGraphicsApis.PlatformMacroOf(a) == UnityGraphicsApis.OsxPlatformMacro)]);
        }

        if (ManagesCompiler && !IsDxcAxis)
        {
            HashSet<string> enabled = [.. enabledSymbols, .. macros.Keys];
            macros = Set(macros, DxcMacro, [.. apis.Select(a => CompilesWithDxc(a, enabled))]);
        }

        return macros;

        static ImmutableDictionary<string, string> Set(ImmutableDictionary<string, string> macros, string name, bool[] definedByApi)
            => macros.ContainsKey(name)
                ? definedByApi.All(d => d) ? macros : macros.Remove(name)
                : definedByApi.Any(d => d) ? macros.SetItem(name, "1") : macros;
    }

    /// <summary>その API とシンボルの構成で使用できるコンパイル先が、すべて DXC かを判定する。</summary>
    /// <param name="api">API のマクロ。</param>
    /// <param name="enabled">有効なシンボルと定義済みのマクロ。</param>
    /// <returns>すべて DXC なら <see langword="true"/>。使用できるコンパイル先が存在しなければ <see langword="false"/>。</returns>
    private bool CompilesWithDxc(string api, HashSet<string> enabled)
    {
        HlslCompileTarget[] applying = [.. Targets.Where(t => t.IsUsable && ApiMacroOf(t) == api && t.AppliesTo(enabled))];
        return applying.Length > 0 && applying.All(IsDxc);
    }

    /// <summary>コンパイル先の API のマクロを返す。</summary>
    /// <param name="target">コンパイル先。</param>
    /// <returns>マクロの名前。API の名前を読み取れなければ <see langword="null"/>。</returns>
    internal static string? ApiMacroOf(HlslCompileTarget target)
        => UnityGraphicsApis.TryParse(target.Platform, out UnityGraphicsApi api) ? UnityGraphicsApis.MacroOf(api) : null;

    private static bool IsDxc(HlslCompileTarget target) => target.Dialect.Compiler == HlslCompiler.Dxc;

    /// <summary>同じ API のマクロとキーワードの構成に、使用できる DXC と FXC のコンパイル先が両方あるかを判定する。</summary>
    /// <param name="targets">コンパイル先。</param>
    /// <returns>存在する場合は <see langword="true"/>。</returns>
    /// <remarks>一方が有効にするキーワードを、もう一方がすべて無効にする場合は、同じ構成にならない。</remarks>
    private static bool HasBothCompilers(ImmutableArray<HlslCompileTarget> targets)
        => targets.Where(t => t.IsUsable && IsDxc(t)).Any(dxc => targets.Any(fxc =>
            fxc.IsUsable
            && !IsDxc(fxc)
            && ApiMacroOf(fxc) == ApiMacroOf(dxc)
            && !Separates(dxc, fxc)
            && !Separates(fxc, dxc)));

    private static bool Separates(HlslCompileTarget a, HlslCompileTarget b)
        => !a.WhenAnySymbol.IsDefaultOrEmpty && a.WhenAnySymbol.All(b.UnlessAnySymbol.Contains);
}

/// <summary>include ファイル 1 つの、コンパイラの選び方に関わる <c>#pragma</c> と、取り込む名前。</summary>
/// <param name="Pragmas"><c>#pragma</c>。</param>
/// <param name="Includes">取り込む名前。</param>
/// <param name="WithPragmasIncludes"><c>#include_with_pragmas</c> で取り込む名前。</param>
internal sealed record IncludedFile(UnityCompilerPragmas Pragmas, ImmutableArray<string> Includes, ImmutableArray<string> WithPragmasIncludes);
