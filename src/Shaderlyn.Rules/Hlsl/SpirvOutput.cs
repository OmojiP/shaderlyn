using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

/// <summary>DXC の出力の形式の判定。</summary>
internal static class SpirvOutput
{
    /// <summary>DXC で SPIR-V だけを出力する環境か。DXIL の検証でだけ誤りになる書き方は、誤りにならない。</summary>
    public static bool EmitsSpirv(this ShaderCompilation compilation)
        => compilation.Environment is HlslEnvironment { Options.EmitsSpirv: true };
}
