using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の行列を、2 つ以上の値から作成できるか (<c>float3x3(a, b, c)</c> と <c>{ a, b, c }</c>)。</summary>
/// <remarks>
/// slangc 2026.19 で確認した。2 つの値は「1 行少ない行列と最後の行」、行数と同じ数の値は「行」として扱い、スカラーはその全成分に複製する。
/// そのため <c>float3x3(1, 2)</c> は受け付け、<c>float3x3(a, b)</c> (a と b は float3) は誤りになる。
/// </remarks>
internal static class SlangMatrixConstruction
{
    /// <summary>コンストラクターが受け付けるか。</summary>
    /// <param name="target">作成する行列の形。</param>
    /// <param name="arguments">2 つ以上の引数の形。</param>
    /// <returns>確認していない組の場合は <see langword="null"/>。</returns>
    public static bool? Accepts(ShaderNumericShape target, IReadOnlyList<ShaderNumericShape> arguments)
    {
        if (target.Rows < 2 || target.Columns < 2 || arguments.Any(a => a.Kind != ShaderNumericKind.Scalar && a.Rows * a.Columns == 1))
        {
            return null;
        }

        bool areScalars = arguments.All(a => a.Kind == ShaderNumericKind.Scalar);

        if (arguments.Count == target.Rows)
        {
            return arguments.All(a => IsRow(a, target.Columns));
        }

        if (arguments.Count == 2)
        {
            return IsRow(arguments[1], target.Columns)
                   && (arguments[0].Kind == ShaderNumericKind.Scalar
                       || (arguments[0].Kind == ShaderNumericKind.Matrix && arguments[0].Rows == target.Rows - 1 && arguments[0].Columns == target.Columns));
        }

        // 4 行の行列に渡す 3 つのスカラーは確認していない。
        return areScalars && arguments.Count == 3 && target.Rows == 4 ? null : areScalars && arguments.Count == target.Rows * target.Columns;
    }

    private static bool IsRow(ShaderNumericShape value, int columns)
        => value.Kind == ShaderNumericKind.Scalar || (value.Kind == ShaderNumericKind.Vector && value.Rows * value.Columns == columns);
}
