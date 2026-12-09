using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Glsl;

namespace Shaderlyn.Semantics.Environments;

// GLSL の環境の設定。
internal sealed record GlslEnvironmentOptions
{
    // 既定の設定。構成の軸なし。
    public static GlslEnvironmentOptions Default { get; } = new();

    // どの単位にも共通する構成の空間 (設定ファイルの symbols:)。単位ごとの指定 (ShaderCompilationUnit.Variants) があれば、そちらを使う。
    public VariantSpace Variants { get; init; } = VariantSpace.Empty;

    // Vulkan 向けか (設定ファイルの glsl: target)。OpenGL 向けなら false、指定が無ければ null。
    // 指定が無ければ、VULKAN (glslang の -V) か GL_SPIRV (-G) を定義していれば、それで決める。どれも無ければ分からないものとして、どちらにしかない書き方も誤りにしない。
    public bool? Vulkan { get; init; }

    // 作る SPIR-V のバージョン (GlslLanguageOptions.SpirvVersion の形)。SPIR-V を作らなければ 0、分からなければ null。
    public int? SpirvVersion { get; init; }

    // 入力と出力の location をコンパイラが決めるか (設定ファイルの glsl: auto-map-locations)。
    public bool AutoMapLocations { get; init; }

    // 拡張を有効にしていない #include を誤りにするか。設定ファイルの glsl: compiler が glslang のときだけ誤りにする。
    // glslang (glslangValidator) は誤りにする。glslc (shaderc) は GL_GOOGLE_include_directive を自分で有効にするので通す。
    public bool IncludeRequiresExtension { get; init; }

    // uniform と buffer の binding をコンパイラが決めるか (設定ファイルの glsl: auto-map-bindings)。
    public bool AutoMapBindings { get; init; }

    // 設定ファイルの glsl: target と glsl: spirv から作る。
    // target はvulkan / vulkan1.0 ～ vulkan1.4 / opengl。
    // spirv は1.0 ～ 1.6。
    // variants は構成の空間。
    // 設定。
    // SPIR-V のバージョンを書かなければ、Vulkan のバージョンが決める版 (glslang と同じ。1.0 は 1.0、1.1 は 1.3、1.2 は 1.5、1.3 と 1.4 は 1.6) にする。
    // vulkan だけなら分からないものとして、SPIR-V のバージョンで決まる検査をしない。opengl は SPIR-V を作らない (spirv を書けば -G)。
    public static GlslEnvironmentOptions FromConfiguration(string? target, string? spirv, VariantSpace variants)
    {
        int? spirvVersion = spirv is { Length: 3 } ? 100 + (spirv[2] - '0') : null;

        return new GlslEnvironmentOptions
        {
            Variants = variants,
            Vulkan = target switch
            {
                null => null,
                "opengl" => false,
                _ => true,
            },
            SpirvVersion = spirvVersion ?? target switch
            {
                "vulkan1.0" => 100,
                "vulkan1.1" => 103,
                "vulkan1.2" => 105,
                "vulkan1.3" or "vulkan1.4" => 106,
                "opengl" => 0,
                _ => null,
            },
        };
    }
}

// GLSL の環境。glslang でコンパイルするファイル (.vert / .frag など) を、1 ファイル 1 単位で読む。
// options は環境の設定。
// ステージはファイルの拡張子、言語のバージョンはファイルの #version で決まる (glslang と同じ)。ステージのファイルのエントリポイントは main である。
// ステージを表さない拡張子 (.glsl) は取り込まれる断片として読み、エントリポイントもバージョンも決めない。
// 定義済みマクロは、glslang が定義するもの (GlslLanguageOptions.CreateCompilerMacros) と、解析の設定で与えたもの (SemanticsOptions.PredefinedMacros) である。
// 同じ名前なら設定が勝つ。
// 型と組み込みは GLSL のもの (Symbols.GlslTypeSystem) を使う。
internal sealed class GlslEnvironment(GlslEnvironmentOptions? options = null) : IShaderEnvironment
{
    // 環境の名前。
    public const string EnvironmentName = "glsl";

    // エントリポイントの出どころとして、診断に出す語の始まり。
    private const string EntryOrigin = "GLSL";

    // 環境の設定。
    public GlslEnvironmentOptions Options { get; } = options ?? GlslEnvironmentOptions.Default;

    public string Name => EnvironmentName;

    public Symbols.ShaderTypeSystem TypeSystem => Symbols.GlslTypeSystem.Instance;

    public ShaderSyntaxTree Parse(SourceText text, PreprocessorOptions options, ISyntaxTimingRecorder? timings)
        => GlslSyntaxTree.Parse(text, options);

    public PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(semantics);

        return options with
        {
            Language = GlslLanguageOptions.Default,

            // 解決できない取り込みは、その行で伝える (0.3.0 の構文だけの環境と同じ)。
            // HLSL の環境は取り込みのルール (IncludePathAnalyzer) が伝える。そのルールは、1 つも解決できないときに環境の問題 (TOOL0004) として伝えるので、GLSL では働かせない。
            ReportUnresolvedIncludes = true,
        };
    }

    public PreprocessorOptions PrepareUnit(
        ShaderCompilationUnit unit,
        ImmutableArray<ShaderSyntaxToken> tokens,
        PreprocessorOptions options,
        string filePath)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(options);

        GlslShaderStage? stage = GlslLanguageOptions.StageFromFileName(filePath);
        GlslLanguageOptions language = (GlslLanguageOptions.TryReadVersion(tokens, out int version, out GlslProfile profile)
            ? new GlslLanguageOptions(version, profile, stage)
            : stage is null
                ? GlslLanguageOptions.Default
                : new GlslLanguageOptions(GlslLanguageOptions.VersionWithoutDirective, GlslProfile.Es, stage))
            with
            {
                Extensions = GlslLanguageOptions.ReadExtensions(tokens),

                // glslang は -V で VULKAN を、-G で GL_SPIRV を定義する。設定で定義していれば、どちら向けかが分かる。
                Vulkan = Options.Vulkan
                    ?? (options.PredefinedMacros.ContainsKey("VULKAN") ? true
                        : options.PredefinedMacros.ContainsKey("GL_SPIRV") ? false
                        : null),
                SpirvVersion = Options.SpirvVersion,
                AutoMapLocations = Options.AutoMapLocations,
                IncludeRequiresExtension = Options.IncludeRequiresExtension,
                AutoMapBindings = Options.AutoMapBindings,
            };

        // コンパイラが定義するマクロ (Vulkan 向けなら VULKAN も) は、設定で与えたマクロ (共通・単位ごと) に負ける。
        return options with
        {
            Language = language,
            PredefinedMacros = language.CreateCompilerMacros().SetItems(options.PredefinedMacros),
        };
    }

    public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens)
        => VariantsOf(unit);

    public VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result) => VariantsOf(unit);

    // ステージのファイルは main。取り込まれる断片 (.glsl) には無い。
    public ImmutableArray<ShaderEntryPoint> ReadEntryPoints(ShaderCompilationUnit unit, PreprocessResult result)
    {
        ArgumentNullException.ThrowIfNull(unit);

        if (!unit.EntryPoints.IsDefaultOrEmpty)
        {
            return unit.EntryPoints;
        }

        return GlslLanguageOptions.StageFromFileName(unit.Text.FilePath) is null
            ? []
            : [new ShaderEntryPoint("main", $"{EntryOrigin} ({Path.GetExtension(unit.Text.FilePath)})")];
    }

    // 構成の軸は設定で宣言するものなので、宣言に無い名前をシンボルとは見なさない。
    public bool LooksLikeVariantSymbol(string name) => false;

    public bool IsGeneratedInclude(string path) => false;

    // ファイル全体を 1 つの単位にする。
    // text はファイル。
    // 単位。取り込まれる断片 (.glsl) なら、宣言だけの関数の定義が取り込む側にありうる (ShaderCompilationUnit.AllowsExternalDefinitions)。
    public static ShaderCompilationUnit WholeFile(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ShaderCompilationUnit(text, new TextSpan(0, text.Length))
        {
            AllowsExternalDefinitions = GlslLanguageOptions.StageFromFileName(text.FilePath) is null,
        };
    }

    // 単位の構成の空間。単位の指定が無ければ共通のもの。
    // unit は単位。
    // 構成の空間。
    private VariantSpace VariantsOf(ShaderCompilationUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return unit.Variants ?? Options.Variants;
    }
}
