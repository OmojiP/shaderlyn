using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Godot;

namespace Shaderlyn.Semantics.Environments;

// Godot シェーダー言語の環境。1 ファイルを 1 つの単位にする。
// シェーダーの種類はファイルの shader_type で決まる (GodotLanguageOptions.ShaderType)。組み込みの変数は種類で変わる (Symbols.GodotTypeSystem)。
// エントリポイントを決めない。 Godot のステージ関数 (vertex() / fragment() など) は書かなくてもよい。main のような必ず要る関数は無いので、無いことを報告しない。
// 設定ファイルの symbols: を構成の軸にする (GLSL の環境と同じ)。
// レンダラーは、設定 (godot: renderer)、ファイルのプロジェクトの project.godot、Forward+ の順に決める (ResolveRenderer)。
// variants は構成の軸。
// renderer は設定で決めたレンダラー。null なら project.godot から読む。
// projectRoot は設定で決めたプロジェクトのフォルダー。null なら、ファイルから上へ辿って探す。
internal sealed class GodotEnvironment(VariantSpace? variants = null, GodotRenderer? renderer = null, string? projectRoot = null) : IShaderEnvironment
{
    // 環境の名前。
    public const string EnvironmentName = "godot";

    private readonly VariantSpace _variants = variants ?? VariantSpace.Empty;

    public string Name => EnvironmentName;

    public Symbols.ShaderTypeSystem TypeSystem => Symbols.GodotTypeSystem.Instance;

    public ShaderSyntaxTree Parse(SourceText text, PreprocessorOptions options, ISyntaxTimingRecorder? timings)
        => GodotSyntaxTree.Parse(text, options);

    public PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(semantics);

        return options with
        {
            Language = GodotLanguageOptions.Default,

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

        return options with
        {
            Language = new GodotLanguageOptions(GodotLanguageOptions.ReadShaderType(tokens)) { Renderer = ResolveRenderer(filePath) },
        };
    }

    // ファイルを描くレンダラーを決める。設定、プロジェクトの project.godot、Forward+ の順。
    // filePath はファイルのパス。
    // レンダラー。
    public GodotRenderer ResolveRenderer(string? filePath)
        => renderer
            ?? ((projectRoot ?? GodotProject.FindRoot(filePath)) is { } root ? GodotProject.ReadRenderer(root) : null)
            ?? GodotRenderer.ForwardPlus;

    public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens) => VariantsOf(unit);

    public VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result) => VariantsOf(unit);

    public ImmutableArray<ShaderEntryPoint> ReadEntryPoints(ShaderCompilationUnit unit, PreprocessResult result)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return unit.EntryPoints.IsDefault ? [] : unit.EntryPoints;
    }

    public bool LooksLikeVariantSymbol(string name) => false;

    public bool IsGeneratedInclude(string path) => false;

    // ファイル全体を 1 つの単位にする。取り込まれる断片 (.gdshaderinc) は、取り込む側で宣言した名前を使ってよい。
    // text はファイル。
    // 単位。
    public static ShaderCompilationUnit WholeFile(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ShaderCompilationUnit(text, new TextSpan(0, text.Length))
        {
            AllowsExternalDefinitions = string.Equals(Path.GetExtension(text.FilePath), ".gdshaderinc", StringComparison.OrdinalIgnoreCase),
        };
    }

    private VariantSpace VariantsOf(ShaderCompilationUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return unit.Variants ?? _variants;
    }
}
