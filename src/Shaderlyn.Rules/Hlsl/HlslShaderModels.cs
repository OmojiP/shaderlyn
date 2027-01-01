using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

/// <summary>木をコンパイルするシェーダーモデルを求める。</summary>
internal static class HlslShaderModels
{
    /// <summary>木をコンパイルするシェーダーモデル (5.1 → 51)。</summary>
    /// <param name="program">木。</param>
    /// <returns>シェーダーモデル。特定できない場合は <see langword="null"/>。</returns>
    /// <remarks>コンパイル単位のターゲットを優先し、Unity では <c>#pragma target</c> か、既定の 3.5 を使用する。</remarks>
    public static int? Of(AnalyzedProgram program)
        => program.Unit.Target is { } target
            ? (target.Major * 10) + target.Minor
            : !program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty
                ? ReadPragmaTarget(program) ?? 35
                : null;

    /// <summary>DXC に渡されるシェーダーモデル (6.0 → 60)。構成によって異なる場合は、最も低いもの。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">木。</param>
    /// <returns>シェーダーモデル。特定できない場合は <see langword="null"/>。</returns>
    /// <remarks>Unity が DXC に渡すシェーダーモデルは <c>#pragma target</c> の値と異なるため、環境から取得する。</remarks>
    public static int? OfDxc(ShaderCompilation compilation, AnalyzedProgram program)
        => program.Unit.Target is null && compilation.Environment is IHlslEnvironment environment && !program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty
            ? program.Tree.Hlsl().CompileTargets.Where(t => t.IsUsable && t.Dialect.Compiler == HlslCompiler.Dxc)
                .SelectMany(t => environment.GetShaderModels(program, t))
                .Select(m => (int?)m.Model).Min() ?? Of(program)
            : Of(program);

    /// <summary><c>#pragma target</c> のシェーダーモデルを読み取る (<c>4.5</c> → 45)。複数あれば最も高いもの。</summary>
    /// <param name="program">木。</param>
    /// <returns>シェーダーモデル。無ければ <see langword="null"/>。</returns>
    private static int? ReadPragmaTarget(AnalyzedProgram program)
    {
        int? best = null;

        foreach (CFamily.Preprocessing.PragmaDirective pragma in program.Tree.Pragmas)
        {
            if (pragma.Name == "target"
                && pragma.Arguments.FirstOrDefault()?.Text is { } text
                && text.Split('.') is [var major, var minor, ..]
                && int.TryParse(major, out int a)
                && int.TryParse(minor.AsSpan(0, Math.Min(1, minor.Length)), out int b))
            {
                best = Math.Max(best ?? 0, (a * 10) + b);
            }
        }

        return best;
    }
}
