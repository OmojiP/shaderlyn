using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>汎用の HLSL 環境で、<c>main</c> をエントリポイントにしてコードを解析する。</summary>
internal static class HlslFileAnalysis
{
    /// <summary>コードを解析し、報告を返す。</summary>
    /// <param name="code">HLSL のコード。</param>
    /// <param name="stage">ターゲットのステージ (<c>cs</c> など) か、ターゲットそのもの (<c>cs_6_6</c>)。</param>
    /// <param name="fxc">FXC (シェーダーモデル 5.0) の場合は <see langword="true"/>、DXC (6.0。メッシュ・増幅シェーダーは 6.5、ライブラリは 6.9) の場合は <see langword="false"/>。</param>
    /// <param name="variants">構成の空間。省略した場合は、シンボルを宣言しない。</param>
    /// <param name="version">DXC の HLSL のバージョン。</param>
    /// <param name="externalLinkage">ライブラリの、修飾子のない関数を外部へ公開する場合は <see langword="true"/>。</param>
    public static ImmutableArray<Diagnostic> Analyze(string code, string stage, bool fxc, VariantSpace? variants = null, HlslLanguageVersion version = HlslLanguageVersion.Hlsl2021, bool externalLinkage = false)
    {
        Assert.True(HlslShaderTarget.TryParse(stage.Contains('_', StringComparison.Ordinal) ? stage : stage + (fxc ? "_5_0" : stage switch { "lib" => "_6_9", "ms" or "as" => "_6_5", _ => "_6_0" }), out HlslShaderTarget? target));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with
        {
            Target = target,
            EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry", Stage: target.Value.Stage)],
        };

        HlslEnvironmentOptions options = new() { Compiler = fxc ? HlslCompiler.Fxc : HlslCompiler.Dxc, LanguageVersion = version, ExternalLinkage = externalLinkage };

        if (variants is not null)
        {
            options = options with { Variants = variants };
        }

        ShaderCompilation compilation = ShaderCompilation.Create(text, [unit], text, new HlslEnvironment(options), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }

    /// <summary>指定した ID の報告の数。</summary>
    public static int Count(string code, string stage, bool fxc, string id) => Analyze(code, stage, fxc).Count(d => d.Id == id);
}
