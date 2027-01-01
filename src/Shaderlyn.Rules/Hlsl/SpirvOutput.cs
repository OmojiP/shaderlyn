using Shaderlyn.Hlsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>DXC の出力の形式の判定。</summary>
internal static class SpirvOutput
{
    /// <summary>DXC で SPIR-V だけを出力する環境か。DXIL の検証でだけ誤りになる書き方は、誤りにならない。</summary>
    public static bool EmitsSpirv(this ShaderCompilation compilation)
        => compilation.Environment is HlslEnvironment { Options.EmitsSpirv: true };

    /// <summary>DXC で SPIR-V だけを出力するコードか。Unity では、コンパイル先のグラフィックス API で決まる。</summary>
    public static bool EmitsSpirv(this ShaderCompilation compilation, AnalyzedProgram program)
        => compilation.EmitsSpirv()
           || (compilation.Environment is IHlslEnvironment environment and not HlslEnvironment
               && program.Tree.Language is HlslLanguageOptions { CompileTargets: { IsDefaultOrEmpty: false } targets }
               && targets.Where(t => t.Dialect.Compiler == HlslCompiler.Dxc).ToArray() is { Length: > 0 } dxc
               && dxc.All(t => environment.GetDxilCompilerVersion(t) is null));
}
