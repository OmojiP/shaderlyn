using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Cli.Environments;

// Unity の環境。
// options はUnity の環境の設定。
// .shader は ShaderLab として読み、埋め込みの HLSL をコードブロックごとに解析する。
// .compute / .hlsl / .cginc / .hlslinc は HLSL だけのファイルとして読む。どの言語として読むかは拡張子だけで決める。
// .compute を ShaderLab として読むと、正しいファイルに SL0001 が出る。
// フォルダーを指定したときは .shader と .compute を探す。.hlsl と .cginc は単体では成立しない断片であることが多いので、名前を挙げたときだけ解析する。
internal sealed class UnityAnalysisEnvironment(UnityOptions options) : IAnalysisEnvironment
{
    public const string EnvironmentName = "unity";

    // Unity の環境の設定。
    public UnityOptions Options { get; } = options;

    public string Name => EnvironmentName;

    public string DisplayName => "Unity";

    public ImmutableArray<string> DefaultExtensions { get; } = [".shader", ".compute"];

    public Semantics.Environments.IShaderEnvironment ShaderEnvironment => _shaderEnvironment ??= new UnityHlslEnvironment(Options);

    private UnityHlslEnvironment? _shaderEnvironment;

    public PreparedFile Prepare(SourceText text, SemanticsOptions? semantics, AnalysisTimings? timings)
    {
        ArgumentNullException.ThrowIfNull(text);

        bool isHlsl = ShaderSourceKinds.FromPath(text.FilePath) == ShaderSourceKind.Hlsl;

        long start = AnalysisTimings.Now();
        ShaderLabSyntaxTree? tree = isHlsl ? null : ShaderLabSyntaxTree.Parse(text);
        timings?.Add(AnalysisStep.ShaderLab, start);

        // 意味解析を行う場合、解析単位の組み立てはセマンティックモデル側に任せる。
        // 埋め込み HLSL の構文エラーは、そこで初めて分かる解析基盤の診断であり、
        // ShaderLab の構文診断とあわせて渡さなければ出力に現れない。
        long expandStart = AnalysisTimings.Now();
        ShaderCompilation? compilation = semantics is null
            ? null
            : tree is null
                ? UnityCompilation.CreateForHlsl(text, semantics, Options)
                : UnityCompilation.Create(text, tree, semantics, Options);
        timings?.Add(AnalysisStep.Expand, expandStart);

        // 意味解析を省いた場合、HLSL 単体ファイルには見るものが無い。
        // ShaderLab 単体で完結するルールに、対応する構文が 1 つも無いためである。
        long unitStart = AnalysisTimings.Now();
        AnalysisTarget target = compilation is not null
            ? compilation.CreateAnalysisTarget()
            : tree is null
                ? new AnalysisTarget(text, null, [])
                : new AnalysisTarget(text, tree.Root, tree.Diagnostics);
        timings?.Add(AnalysisStep.Target, unitStart);

        return new PreparedFile(target, compilation?.AllIncludePaths ?? [], compilation);
    }
}
