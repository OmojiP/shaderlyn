using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;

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
