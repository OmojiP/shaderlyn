using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Wgsl;

// WGSL の設定 (PreprocessorOptions.Language)。WGSL にプリプロセッサは無いので、字句を読むためだけに使う。
internal sealed record WgslLanguageOptions : ShaderLanguageOptions
{
    public static WgslLanguageOptions Default { get; } = new();

    public override string DescribeUnavailable() => "WGSL";

    public override bool IsCompleteUnits(ImmutableArray<ShaderSyntaxToken> tokens) => true;
}
