using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Semantics.Environments;

/// <summary>汎用の HLSL 環境の設定。</summary>
public sealed record HlslEnvironmentOptions
{
    /// <summary>既定の設定。HLSL 2021、構成を切り替えるシンボルなし。</summary>
    public static HlslEnvironmentOptions Default { get; } = new();

    /// <summary>環境の名前。既定は <c>hlsl</c>。同じ作りで設定だけが違う環境 (<c>unreal</c>) は名前を変える。</summary>
    public string Name { get; init; } = HlslEnvironment.EnvironmentName;

    /// <summary>コンパイラ。既定は <see cref="HlslCompiler.Dxc"/>。</summary>
    /// <remarks>FXC のときは言語のバージョンを使わず、DXC が定義するマクロ (<c>__HLSL_VERSION</c> など) も定義しない。</remarks>
    public HlslCompiler Compiler { get; init; } = HlslCompiler.Dxc;

    /// <summary>
    /// HLSL の言語のバージョン (DXC の <c>-HV</c>)。既定は <see cref="HlslLanguageVersion.Hlsl2021"/> (DXC 1.7 以降の既定)。
    /// </summary>
    public HlslLanguageVersion LanguageVersion { get; init; } = HlslLanguageVersion.Hlsl2021;

    /// <summary>このコードをコンパイルするコンパイラと HLSL のバージョン。</summary>
    public HlslDialect Dialect => DialectFor(LanguageVersion);

    /// <summary>指定した HLSL のバージョンでコンパイルするときの、コンパイラと HLSL のバージョンの組。</summary>
    /// <param name="languageVersion">言語のバージョン。FXC のときは使わない。</param>
    /// <returns>コンパイラと HLSL のバージョンの組。</returns>
    public HlslDialect DialectFor(HlslLanguageVersion languageVersion) => Compiler == HlslCompiler.Fxc
        ? HlslDialect.Fxc
        : HlslDialect.Dxc(languageVersion) with
        {
            Enable16BitTypes = Enable16BitTypes,
            PayloadQualifiers = PayloadQualifiers,
            ExternalLinkage = ExternalLinkage,
            AcceptsHlsl2021Declarations = AcceptHlsl2021DeclarationsIn2018 && languageVersion < HlslLanguageVersion.Hlsl2021,
        };

    /// <summary>
    /// HLSL 2018 で読む単位でも、HLSL 2021 の宣言 (template など) を誤りにしないか (<see cref="HlslDialect.AcceptsHlsl2021Declarations"/>)。
    /// </summary>
    /// <remarks>Unreal Engine がエンジンの設定に従ってバージョンを決めるときに立てる。C++ が個別に 2021 にするシェーダーがある。</remarks>
    public bool AcceptHlsl2021DeclarationsIn2018 { get; init; }

    /// <summary>単位ごとに言語のバージョンを決める手続き。<see langword="null"/> なら、どの単位も <see cref="LanguageVersion"/> で読む。</summary>
    /// <remarks>
    /// <para>
    /// 引数は単位のファイルのパスと、取り込みを解決する手続き (無ければ <see langword="null"/>)。DXC のときだけ使う。
    /// </para>
    /// <para>
    /// Unreal Engine 5.5 の PC (<c>PCD3D_SM6</c>) は、グローバルシェーダーを HLSL 2021、マテリアルのシェーダーを 2018 でコンパイルする
    /// (<c>DataDrivenPlatformInfo.ini</c> の <c>EnablesHLSL2021ByDefault=1</c>)。どちらかは取り込むファイルで決まる。
    /// </para>
    /// </remarks>
    public Func<string, IIncludeResolver?, HlslLanguageVersion>? SelectUnitLanguageVersion { get; init; }

    /// <summary>単位ごとに足すマクロを決める手続き。引数は <see cref="SelectUnitLanguageVersion"/> と同じ。</summary>
    /// <remarks>設定で同じ名前を定義していれば、そちらを使う。Unreal Engine は、マテリアルのシェーダーに <c>IS_MATERIAL_SHADER=1</c> を定義する。</remarks>
    public Func<string, IIncludeResolver?, ImmutableDictionary<string, string>>? SelectUnitMacros { get; init; }

    /// <summary><see cref="SelectUnitMacros"/> のマクロのうち、どれか 1 つだけを定義する組の接頭辞。</summary>
    /// <remarks>設定の <c>defines</c> か <c>symbols</c> が組のほかの名前を選んでいる場合は、既定の名前を定義しない。</remarks>
    internal string? ExclusiveUnitMacroPrefix { get; init; }

    /// <summary>単位ごとに取り込みの解決を差し替える手続き。引数は単位のファイルのパスと、取り込みを解決する手続き。</summary>
    /// <remarks>
    /// Unreal Engine は、uniform buffer の宣言を取り込む生成ファイル (<c>GeneratedUniformBuffers.ush</c>) の中身を、単位が名前で参照する uniform buffer だけにする。
    /// </remarks>
    public Func<string, IIncludeResolver, IIncludeResolver>? SelectUnitIncludeResolver { get; init; }

    /// <summary>
    /// 単位ごとに、どのファイルよりも先に読むコード (<see cref="PreprocessorOptions.Prelude"/>) を決める手続き。
    /// 無ければ <see langword="null"/> を返す。
    /// </summary>
    /// <remarks>
    /// Unreal Engine は、メッシュに描くマテリアルのシェーダーに、頂点ファクトリの定義するマクロをコマンドラインで定義する。
    /// どれを定義するかは頂点ファクトリ (構成を切り替えるシンボル) で変わるので、マクロの表 (<see cref="ShaderCompilationUnit.ExtraMacros"/>) では書けない。
    /// </remarks>
    public Func<ShaderCompilationUnit, string?>? SelectUnitPrelude { get; init; }

    /// <summary>HLSL 2021 で読む単位にだけ定義するマクロ (Unreal Engine の <c>COMPILER_SUPPORTS_HLSL2021</c>)。DXC のときだけ使う。</summary>
    public ImmutableDictionary<string, string> Hlsl2021Macros { get; init; } = ImmutableDictionary<string, string>.Empty;

    /// <summary>16 ビットの型を使うか (DXC の <c>-enable-16bit-types</c>)。立っていれば <c>__HLSL_ENABLE_16_BIT</c> を 1 で定義する。</summary>
    /// <remarks>DXC の版によって、このオプションでマクロを定義するかが違う (1.6 は定義しない)。設定で明示したときだけ定義する。</remarks>
    public bool Enable16BitTypes { get; init; }

    /// <summary>ペイロードのアクセス修飾子を必須にするか (<see cref="HlslDialect.PayloadQualifiers"/>)。</summary>
    internal bool? PayloadQualifiers { get; init; }

    /// <summary>ライブラリの、修飾子のない関数を外部へ公開するか (<see cref="HlslDialect.ExternalLinkage"/>)。</summary>
    internal bool ExternalLinkage { get; init; }

    /// <summary>互換モードでコンパイルするか (DXC の <c>-Gec</c>、FXC の <c>/Gec</c>)。立っていれば、定数バッファの変数への書き込みを受け付けるものとして扱う。</summary>
    public bool BackwardsCompatibility { get; init; }

    /// <summary>どの単位にも共通する構成の空間。単位ごとの指定 (<see cref="ShaderCompilationUnit.Variants"/>) があれば、そちらを使う。</summary>
    public VariantSpace Variants { get; init; } = VariantSpace.Empty;

    /// <summary>ビルドのときに生成される <c>#include</c> のパスの接頭辞 (<c>/Engine/Generated/</c>)。</summary>
    /// <remarks><see cref="IShaderEnvironment.IsGeneratedInclude"/> を見ること。</remarks>
    public ImmutableArray<string> GeneratedIncludePrefixes { get; init; } = [];

    /// <summary>生成される取り込みのうち、宣言する関数が分かっているもの。キーはパスで、<c>/</c> で終わるものはその下のすべてを指す。値は宣言しうる関数の名前 (関数を宣言しないなら空)。</summary>
    /// <remarks><see cref="IShaderEnvironment.GetFunctionsDeclaredIn"/> を見ること。</remarks>
    public ImmutableDictionary<string, ImmutableArray<string>> GeneratedIncludeFunctions { get; init; } =
        ImmutableDictionary<string, ImmutableArray<string>>.Empty;

    /// <summary>どの単位にも共通する定義済みマクロ。DXC が定義するものの後、解析の設定で与えたものの前に重ねる。</summary>
    /// <remarks>エンジンのシェーダーコンパイラが定義するもの (Unreal の <c>COMPILER_HLSL</c> など) を与える。</remarks>
    public ImmutableDictionary<string, string> PredefinedMacros { get; init; } = ImmutableDictionary<string, string>.Empty;

    /// <summary>エンジンがシェーダーごとに定義するマクロの名前 (値は分からない)。</summary>
    /// <remarks><see cref="IShaderEnvironment.IsDefinedByEngine"/> を見ること。</remarks>
    public ImmutableHashSet<string> EngineDefinedMacros { get; init; } = ImmutableHashSet<string>.Empty;

    /// <summary>エンジンのシェーダーコンパイラが、どのシェーダーにも定義を足す関数の名前。</summary>
    /// <remarks><see cref="IShaderEnvironment.IsFunctionDefinedByEngine"/> を見ること。</remarks>
    public ImmutableHashSet<string> EngineDefinedFunctions { get; init; } = ImmutableHashSet<string>.Empty;

    /// <inheritdoc cref="IHlslEnvironment.SupportsLongVectors"/>
    internal bool SupportsLongVectors { get; init; } = true;

    /// <inheritdoc cref="IHlslEnvironment.SupportsBooleanResources"/>
    internal bool SupportsBooleanResources { get; init; } = true;

    /// <inheritdoc cref="IHlslEnvironment.SupportsSizeOfEnumerations"/>
    internal bool SupportsSizeOfEnumerations { get; init; } = true;

    /// <inheritdoc cref="IHlslEnvironment.SupportsStructuresInTypedBuffers"/>
    internal bool SupportsStructuresInTypedBuffers { get; init; }

    /// <inheritdoc cref="IHlslEnvironment.GetDxilCompilerVersion"/>
    internal int? DxilCompilerVersion { get; init; } = 110;

    /// <summary><c>TextureBuffer</c> の配列を使用するシェーダーを、環境のコンパイラが処理できるか。</summary>
    internal bool SupportsTextureBufferArrays { get; init; } = true;

    /// <summary>DXC に渡すシェーダーモデル (6.6 → 66)。不明な場合は <see langword="null"/>。</summary>
    internal int? DxcShaderModel { get; init; }

    /// <summary>環境の前処理が、行頭で <c>#define</c> に置き換えるマクロの名前。存在しない場合は <see langword="null"/>。</summary>
    internal string? DefineAlias { get; init; }

    /// <summary>DXC で、DXIL ではなく SPIR-V を出力するか。</summary>
    internal bool EmitsSpirv { get; init; }

    /// <summary>SPIR-V に変換できない書き方を、環境の DXC で確認しているか。</summary>
    internal bool HasMeasuredSpirvLimits { get; init; }

    /// <summary>公開されている DXC に存在し、環境の DXC に存在しない関数・定数・名前空間の名前。</summary>
    internal ImmutableHashSet<string> MissingBuiltIns { get; init; } = ImmutableHashSet<string>.Empty;
}

/// <summary>汎用の HLSL 環境。DXC で直接コンパイルする構成 (DirectX 12 のエンジン、独自エンジン) に使う。</summary>
/// <param name="options">環境の設定。</param>
/// <remarks>
/// <para>
/// 構成の空間・エントリポイント・ターゲットは、ソースの中からは読まない。
/// どれも設定ファイルで単位ごとに与える (<see cref="ShaderCompilationUnit.Variants"/> /
/// <see cref="ShaderCompilationUnit.EntryPoints"/> / <see cref="ShaderCompilationUnit.Target"/>)。
/// <c>#pragma</c> は DXC と同じく読み流す。
/// </para>
/// <para>
/// 定義済みマクロは、DXC が定義するもの (<see cref="HlslShaderTarget.CreateDxcMacros"/>) と、
/// 解析の設定で与えたもの (<see cref="SemanticsOptions.PredefinedMacros"/>) である。同じ名前なら設定が勝つ。
/// </para>
/// </remarks>
public sealed class HlslEnvironment(HlslEnvironmentOptions? options = null) : IHlslEnvironment
{
    /// <summary>環境の名前。</summary>
    public const string EnvironmentName = "hlsl";

    /// <summary>環境の設定。</summary>
    public HlslEnvironmentOptions Options { get; } = options ?? HlslEnvironmentOptions.Default;

    /// <inheritdoc/>
    public string Name => Options.Name;

    /// <inheritdoc/>
    public PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(semantics);

        // FXC は DXC のマクロ (__HLSL_VERSION / __SHADER_STAGE_* など) を定義しない。
        ImmutableDictionary<string, string> compilerMacros = Options.Compiler == HlslCompiler.Fxc
            ? ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal)
            : HlslShaderTarget.CreateCommonDxcMacros(Options.LanguageVersion)
                .SetItems(Options.Enable16BitTypes ? [new("__HLSL_ENABLE_16_BIT", "1")] : [])
                .SetItems(Options.LanguageVersion >= HlslLanguageVersion.Hlsl2021 ? Options.Hlsl2021Macros : []);

        return options with
        {
            Language = options.Hlsl() with { Dialects = [Options.Dialect] },
            PredefinedMacros = compilerMacros
                .SetItems(Options.PredefinedMacros)
                .SetItems(semantics.PredefinedMacros ?? ImmutableDictionary<string, string>.Empty),
            CallSiteMacros = [.. semantics.PredefinedMacros?.Keys ?? []],
            DefineAlias = Options.DefineAlias,
        };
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

        if (Name == EnvironmentName && unit.ExtraMacros is { } unitDefines)
        {
            options = options with { CallSiteMacros = options.CallSiteMacros.Union(unitDefines.Keys) };
        }

        if (Options.SelectUnitIncludeResolver is { } selectResolver && options.IncludeResolver is { } resolver)
        {
            options = options with { IncludeResolver = selectResolver(filePath, resolver) };
        }

        if (Options.SelectUnitPrelude?.Invoke(unit) is { Length: > 0 } prelude)
        {
            options = options with
            {
                Prelude = SourceText.From(options.Prelude is { } existing ? existing + "\n" + prelude : prelude, "<単位の前置き>"),
            };
        }

        if (Options.SelectUnitMacros?.Invoke(filePath, options.IncludeResolver) is { Count: > 0 } unitMacros)
        {
            ImmutableDictionary<string, string> macros = options.PredefinedMacros;

            bool selected = Options.ExclusiveUnitMacroPrefix is { } prefix
                && (macros.Any(m => m.Key.StartsWith(prefix, StringComparison.Ordinal) && m.Value != "0")
                    || VariantsOf(unit).Declarations.Any(d => d.Name.StartsWith(prefix, StringComparison.Ordinal)));

            foreach ((string name, string value) in unitMacros)
            {
                if (!macros.ContainsKey(name) && !(selected && name.StartsWith(Options.ExclusiveUnitMacroPrefix!, StringComparison.Ordinal)))
                {
                    macros = macros.Add(name, value);
                }
            }

            options = options with { PredefinedMacros = macros };
        }

        if (Options.Compiler != HlslCompiler.Dxc)
        {
            return options;
        }

        // 単位ごとに言語のバージョンか 16 ビットの型の設定が違えば、コンパイラと HLSL のバージョンの組と、それで決まるマクロを差し替える。
        HlslLanguageVersion version = Options.SelectUnitLanguageVersion?.Invoke(filePath, options.IncludeResolver)
                                      ?? Options.LanguageVersion;
        bool sixteenBit = unit.Enable16BitTypes ?? Options.Enable16BitTypes;

        if (version != Options.LanguageVersion || sixteenBit != Options.Enable16BitTypes)
        {
            ImmutableDictionary<string, string> macros = options.PredefinedMacros
                .SetItem("__HLSL_VERSION", ((int)version).ToString(System.Globalization.CultureInfo.InvariantCulture));

            foreach ((string name, string value) in Options.Hlsl2021Macros)
            {
                macros = version >= HlslLanguageVersion.Hlsl2021 ? macros.SetItem(name, value) : macros.Remove(name);
            }

            macros = sixteenBit ? macros.SetItem("__HLSL_ENABLE_16_BIT", "1") : macros.Remove("__HLSL_ENABLE_16_BIT");
            HlslDialect dialect = Options.DialectFor(version) with { Enable16BitTypes = sixteenBit };
            options = options.WithHlsl(h => h with { Dialects = [dialect] }) with { PredefinedMacros = macros };
        }

        // ターゲットで決まるマクロは、設定で与えたマクロ (共通・単位ごと) に負ける。
        return unit.Target is { } target
            ? options with { PredefinedMacros = target.CreateDxcMacros(version).SetItems(options.PredefinedMacros) }
            : options;
    }

    /// <inheritdoc/>
    public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens)
        => VariantsOf(unit);

    /// <inheritdoc/>
    public VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result) => VariantsOf(unit);

    /// <inheritdoc/>
    public ImmutableArray<ShaderEntryPoint> ReadEntryPoints(ShaderCompilationUnit unit, PreprocessResult result)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return unit.EntryPoints;
    }

    /// <inheritdoc/>
    /// <remarks>構成を切り替えるシンボルは設定で宣言するものなので、宣言に無い名前をシンボルとは見なさない。</remarks>
    public bool LooksLikeVariantSymbol(string name) => false;

    /// <inheritdoc/>
    public bool IsGeneratedInclude(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        string normalized = path.Replace('\\', '/');
        return Options.GeneratedIncludePrefixes.Any(prefix => normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc/>
    public bool IsDefinedByEngine(string name) => Options.EngineDefinedMacros.Contains(name);

    /// <inheritdoc/>
    public bool IsFunctionDefinedByEngine(string name) => Options.EngineDefinedFunctions.Contains(name);

    /// <inheritdoc/>
    bool IHlslEnvironment.SupportsLongVectors => Options.SupportsLongVectors;

    /// <inheritdoc/>
    bool IHlslEnvironment.SupportsBooleanResources => Options.SupportsBooleanResources;

    /// <inheritdoc/>
    bool IHlslEnvironment.SupportsSizeOfEnumerations => Options.SupportsSizeOfEnumerations;

    /// <inheritdoc/>
    bool IHlslEnvironment.SupportsStructuresInTypedBuffers => Options.SupportsStructuresInTypedBuffers;

    /// <inheritdoc/>
    /// <inheritdoc/>
    int? IHlslEnvironment.GetDxilCompilerVersion(HlslCompileTarget? target) => Options.DxilCompilerVersion;

    /// <inheritdoc/>
    /// <remarks>ワークグラフのシェーダーは、環境の設定に関係なく 6.8 でコンパイルされるため、対象にしない。</remarks>
    IEnumerable<(int Model, SymbolCondition When)> IHlslEnvironment.GetShaderModels(AnalyzedProgram program, HlslCompileTarget target)
        => Options.DxcShaderModel is { } model && target.Dialect.Compiler == HlslCompiler.Dxc && !program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "\"node\"")
            ? [(model, SymbolCondition.Always)]
            : [];

    /// <inheritdoc/>
    bool IHlslEnvironment.LacksBuiltIn(string name) => Options.MissingBuiltIns.Contains(name);

    /// <inheritdoc/>
    public ImmutableArray<string>? GetFunctionsDeclaredIn(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        string normalized = path.Replace('\\', '/');

        foreach ((string entry, ImmutableArray<string> functions) in Options.GeneratedIncludeFunctions)
        {
            if (entry.EndsWith('/')
                    ? normalized.StartsWith(entry, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(normalized, entry, StringComparison.OrdinalIgnoreCase))
            {
                return functions;
            }
        }

        return null;
    }

    /// <summary>ファイル全体を 1 つの単位にする。</summary>
    /// <param name="text">ファイル。</param>
    /// <returns>単位。構成の空間・エントリポイント・ターゲットは持たない。</returns>
    public static ShaderCompilationUnit WholeFile(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ShaderCompilationUnit(text, new TextSpan(0, text.Length));
    }

    /// <summary>単位の構成の空間。単位の指定が無ければ共通のもの。</summary>
    /// <param name="unit">単位。</param>
    /// <returns>構成の空間。</returns>
    private VariantSpace VariantsOf(ShaderCompilationUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return unit.Variants ?? Options.Variants;
    }
}
