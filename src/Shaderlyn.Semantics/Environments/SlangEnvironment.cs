using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Slang;

namespace Shaderlyn.Semantics.Environments;

// Slang の環境。1 ファイルを 1 つの単位にする。
// 構文は SlangSyntaxTree で読む。import で取り込むモジュールの宣言は、取り込んだヘッダと同じく見えるようにする (SlangModules)。
// 型と組み込み関数は、HLSL 2021 の型システムに Slang の標準ライブラリの名前を足したもの (Symbols.SlangTypeSystem)。
// エントリポイントを決めない。 Slang のファイルはモジュールであることが多く、エントリポイントはコンパイルのときに選ぶ。
// 設定ファイルの symbols: を構成の軸にする (GLSL の環境と同じ)。
// variants は構成の軸。
// target はコンパイル先 (設定ファイルの slang: target)。指定が無ければ null (GPU のコンパイル先とみなす)。
// unscopedEnums はどの列挙型の列挙子も修飾せずに書けるか (設定ファイルの slang: unscoped-enums)。
// experimentalFeatures は実験中のモジュールを import できるか (設定ファイルの slang: experimental-features)。
// genericEntryPoints はジェネリックのエントリポイントを API で特殊化するものとして通すか (設定ファイルの slang: generic-entry-points)。
internal sealed class SlangEnvironment(VariantSpace? variants = null, string? target = null, bool unscopedEnums = false, bool experimentalFeatures = false, bool genericEntryPoints = false)
    : IShaderEnvironment
{
    // 実験中のモジュール (slang.neural など) を import できるか (slangc の -experimental-feature)。
    public bool ExperimentalFeatures { get; } = experimentalFeatures;

    // ジェネリックのエントリポイントを、API (specialize) で特殊化するものとして通すか。
    public bool GenericEntryPoints { get; } = genericEntryPoints;

    private readonly SlangLanguageOptions _language = unscopedEnums ? new SlangLanguageOptions { UnscopedEnums = true } : SlangLanguageOptions.Default;

    // コンパイル先 (spirv・cpp など)。指定が無ければ null。
    public string? Target { get; } = target;

    // CPU か CUDA のコンパイル先か。局所変数のアドレスを取れるなど、GPU のコンパイル先と決まりが違う。
    public bool TargetsHost => Target is "cpp" or "cuda" or "ptx";

    // 資源を StructuredBuffer の要素に入れられるコンパイル先か (CPU・CUDA と Metal。SPIR-V・HLSL・GLSL・WGSL は E38204 にする。
    // 2026-11-14 に slangc 2026.19 で確かめた)。
    public bool AllowsResourcesInBuffers => TargetsHost || Target == "metal";

    // 環境の名前。
    public const string EnvironmentName = "slang";

    private readonly VariantSpace _variants = variants ?? VariantSpace.Empty;

    public string Name => EnvironmentName;

    public Symbols.ShaderTypeSystem TypeSystem => Symbols.SlangTypeSystem.Instance;

    public ShaderSyntaxTree Parse(SourceText text, PreprocessorOptions options, ISyntaxTimingRecorder? timings)
        => SlangSyntaxTree.Parse(text, options.Language is SlangLanguageOptions ? options : options with { Language = _language }, Symbols.SlangTypeSystem.Instance.IsStandardModule);

    public PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(semantics);

        return options with
        {
            Language = _language,

            // 解決できない取り込みは、その行で伝える (GLSL と同じ)。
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
        return options;
    }

    public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens) => VariantsOf(unit);

    public VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result) => VariantsOf(unit);

    public ImmutableArray<ShaderEntryPoint> ReadEntryPoints(ShaderCompilationUnit unit, PreprocessResult result)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return unit.EntryPoints.IsDefault ? [] : unit.EntryPoints;
    }

    public bool LooksLikeVariantSymbol(string name) => false;

    public bool IsGeneratedInclude(string path) => false;

    // ファイル全体を 1 つの単位にする。
    // text はファイル。
    // 単位。
    // Slang のファイルはモジュールの一部 (implementing) や、取り込まれる側のモジュールであることが多い。取り込む側で宣言した名前を使ってよいとする (.gdshaderinc と同じ)。
    public static ShaderCompilationUnit WholeFile(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ShaderCompilationUnit(text, new TextSpan(0, text.Length));
    }

    private VariantSpace VariantsOf(ShaderCompilationUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return unit.Variants ?? _variants;
    }
}
