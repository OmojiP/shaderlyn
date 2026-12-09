using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Wgsl;

namespace Shaderlyn.Semantics.Environments;

// WGSL の環境。1 ファイルを 1 つの単位にする。
// 構文は WgslSyntaxTree で読む。型と組み込み関数は Symbols.WgslTypeSystem。WGSL にはプリプロセッサも取り込みも無いので、ファイルの中だけを見る。
// エントリポイントを決めない。 1 つのファイルに頂点・フラグメント・計算のエントリポイントを並べてよく、どれを使うかはパイプラインを作るときに選ぶ。
internal sealed class WgslEnvironment : IShaderEnvironment
{
    // 環境の名前。
    public const string EnvironmentName = "wgsl";

    public string Name => EnvironmentName;

    public Symbols.ShaderTypeSystem TypeSystem => Symbols.WgslTypeSystem.Instance;

    public ShaderSyntaxTree Parse(SourceText text, PreprocessorOptions options, ISyntaxTimingRecorder? timings)
        => WgslSyntaxTree.Parse(text, options);

    public PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(semantics);

        return options with
        {
            Language = WgslLanguageOptions.Default,
            NestedBlockComments = true,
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

    public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens) => VariantSpace.Empty;

    public VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result) => VariantSpace.Empty;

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
    public static ShaderCompilationUnit WholeFile(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ShaderCompilationUnit(text, new TextSpan(0, text.Length));
    }
}
