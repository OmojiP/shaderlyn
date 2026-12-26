using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の明示的な型変換 (<c>(T)x</c>) と、引数が 1 つの型の作成 (<c>T(x)</c>) で変換できる、数値の型の形。</summary>
/// <remarks>slangc 2026.19 で、17 個の型のすべての組を確認した。HLSL と異なり、ベクトルの成分を減らす変換は受け付けない。</remarks>
internal static class SlangShapeConversion
{
    /// <summary>値を変換できるか。</summary>
    /// <returns>確認していない組の場合は <see langword="null"/>。</returns>
    public static bool? IsConvertible(ShaderNumericShape source, ShaderNumericShape target)
    {
        if (source.Kind == ShaderNumericKind.Scalar || (source.Kind == target.Kind && source.Rows == target.Rows && source.Columns == target.Columns))
        {
            return true;
        }

        if (source.Kind == ShaderNumericKind.Vector && target.Kind != ShaderNumericKind.Matrix)
        {
            // 1 成分のベクトルは、スカラーと相互に変換できる。
            return Length(source) == 1 || Length(target) == Length(source);
        }

        bool isTargetFull = target is { Rows: >= 2, Columns: >= 2 };

        return (source.Kind, target.Kind) switch
        {
            // float2x2(float4) は、コンパイル先によって結果が異なる。
            (ShaderNumericKind.Vector, ShaderNumericKind.Matrix) when Length(source) == 4 && target is { Rows: 2, Columns: 2 } => null,
            (ShaderNumericKind.Vector, ShaderNumericKind.Matrix) => isTargetFull && Length(source) == target.Columns,
            (ShaderNumericKind.Matrix, ShaderNumericKind.Matrix) => isTargetFull && source.Rows >= target.Rows && source.Columns >= target.Columns,
            (ShaderNumericKind.Matrix, ShaderNumericKind.Vector) => Length(target) == 4 && source is { Rows: >= 2, Columns: >= 2 } && target.BaseName == source.BaseName,
            _ => false,
        };
    }

    private static int Length(ShaderNumericShape shape) => shape.Rows * shape.Columns;
}
