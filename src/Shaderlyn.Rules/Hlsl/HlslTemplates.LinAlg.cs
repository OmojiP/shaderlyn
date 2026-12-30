using System.Collections.Frozen;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Rules;

/// <remarks>線形代数の行列の規則は、DXC 1.10 (シェーダーモデル 6.10) の実測に基づく。</remarks>
internal sealed partial class HlslTemplates
{
    private const string MatrixFunctionPrefix = "__builtin_LinAlg_";

    /// <summary>行列の要素の型の名前と大きさ。要素の型の番号の順に並ぶ。大きさが 0 の型の行列は、演算に使用できない。</summary>
    private static readonly (string Name, int Size)[] MatrixComponents =
    [
        ("Invalid", 0), ("I1", 0), ("I16", 2), ("U16", 2), ("I32", 4), ("U32", 4), ("I64", 8), ("U64", 8), ("F16", 2), ("F32", 4), ("F64", 8),
        ("SNormF16", 0), ("UNormF16", 0), ("SNormF32", 0), ("UNormF32", 0), ("SNormF64", 0), ("UNormF64", 0), ("PackedS8x32", 0), ("PackedU8x32", 0),
        ("I8", 1), ("U8", 1), ("F8_E4M3", 1), ("F8_E5M2", 1), ("BFloat16", 2),
    ];

    private static readonly string[] MatrixUses = ["A", "B", "Accumulator"];

    private static readonly string[] MatrixScopes = ["Thread", "Wave", "ThreadGroup"];

    /// <summary>組み込み関数の引数ごとの、使用できる行列の用途と範囲。</summary>
    private static readonly FrozenDictionary<string, (int Argument, int[] Uses, int[] Scopes)[]> MatrixRequirements = new Dictionary<string, (int, int[], int[])[]>(StringComparer.Ordinal)
    {
        ["FillMatrix"] = [(0, [0, 1, 2], [1, 2])],
        ["CopyConvertMatrix"] = [(0, [0, 1, 2], [1, 2])],
        ["MatrixLength"] = [(0, [0, 1, 2], [1, 2])],
        ["MatrixGetCoordinate"] = [(0, [0, 1, 2], [1, 2])],
        ["MatrixGetElement"] = [(1, [0, 1, 2], [1, 2])],
        ["MatrixSetElement"] = [(1, [0, 1, 2], [1, 2])],
        ["MatrixLoadFromMemory"] = [(0, [0, 1, 2], [1, 2])],
        ["MatrixStoreToMemory"] = [(0, [0, 1, 2], [1, 2])],
        ["MatrixStoreToDescriptor"] = [(0, [0, 1, 2], [1, 2])],
        ["MatrixAccumulateToMemory"] = [(0, [2], [1, 2])],
        ["MatrixAccumulateToDescriptor"] = [(0, [2], [0, 1, 2])],
        ["MatrixAccumulate"] = [(0, [2], [0, 1, 2]), (2, [0, 1], [1, 2])],
        ["MatrixMatrixMultiply"] = [(1, [0], [1, 2]), (2, [1], [0, 1, 2])],
        ["MatrixVectorMultiply"] = [(1, [0], [0])],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>行列の型の引数。</summary>
    private readonly record struct LinAlgMatrix(int Component, int Rows, int Columns, int Use, int Scope)
    {
        public static LinAlgMatrix? From(HlslTemplateType? type)
            => type is { Name: "__builtin_LinAlgMatrix", IsArray: false, Arguments: [{ Value: { } component }, { Value: { } rows }, { Value: { } columns }, { Value: { } use }, { Value: { } scope }] }
               && component.Number >= 0 && component.Number < MatrixComponents.Length
                ? new LinAlgMatrix((int)component.Number, (int)rows.Number, (int)columns.Number, (int)use.Number, (int)scope.Number)
                : null;
    }

    /// <summary>行列の組み込み関数の呼び出しの誤り。</summary>
    /// <returns>種類と説明。誤りがないか、特定できない場合は <see langword="null"/>。</returns>
    private (FindingKind Kind, string Message)? DescribeMatrixOperation(InvocationExpressionSyntax call, string function, HlslTemplateBindings bindings)
    {
        ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

        foreach (ExpressionSyntax argument in arguments)
        {
            if (LinAlgMatrix.From(TypeOf(argument, bindings)) is not { } matrix)
            {
                continue;
            }

            if (MatrixComponents[matrix.Component] is { Size: 0, Name: var component })
            {
                return (FindingKind.Argument, $"要素の型が {component} の行列は、演算に使用できません");
            }

            // 積をとる方向の長さ。用途が Accumulator の行列には、制限がない。
            (string side, int length) = matrix.Use switch { 0 => ("用途が A の行列の、列の数", matrix.Columns), 1 => ("用途が B の行列の、行の数", matrix.Rows), _ => (string.Empty, 0) };
            (int minimum, int maximum) = matrix.Scope == 2 ? (1, 1024) : (4, 128);

            if (side.Length > 0 && (length < minimum || length > maximum))
            {
                return (FindingKind.Argument, $"{side}に {length} は指定できません。{(matrix.Scope == 2 ? "範囲が ThreadGroup の場合は" : "範囲が Thread か Wave の場合は")}、{minimum} 以上 {maximum} 以下の値を指定してください");
            }
        }

        foreach ((int index, int[] uses, int[] scopes) in MatrixRequirements.TryGetValue(function[MatrixFunctionPrefix.Length..], out (int, int[], int[])[]? required) ? required : [])
        {
            if (index >= arguments.Length || LinAlgMatrix.From(TypeOf(arguments[index], bindings)) is not { Use: >= 0 and < 3, Scope: >= 0 and < 3 } matrix)
            {
                continue;
            }

            if (!uses.Contains(matrix.Use))
            {
                return (FindingKind.LoadType, $"{function} の第 {index + 1} 引数に、用途が {MatrixUses[matrix.Use]} の行列は指定できません。用途が {string.Join(" か ", uses.Select(u => MatrixUses[u]))} の行列を指定してください");
            }

            if (!scopes.Contains(matrix.Scope))
            {
                return (FindingKind.LoadType, $"{function} の第 {index + 1} 引数に、範囲が {MatrixScopes[matrix.Scope]} の行列は指定できません。範囲が {string.Join(" か ", scopes.Select(s => MatrixScopes[s]))} の行列を指定してください");
            }
        }

        return arguments is [var handle, var target, ..] && LinAlgMatrix.From(TypeOf(handle, bindings)) is { } first
            ? function[MatrixFunctionPrefix.Length..] switch
            {
                "MatrixLoadFromMemory" or "MatrixStoreToMemory" or "MatrixAccumulateToMemory" => DescribeMemory(first, TypeOf(target, bindings), function.EndsWith("AccumulateToMemory", StringComparison.Ordinal)),
                "MatrixLoadFromDescriptor" or "MatrixAccumulateToDescriptor" or "MatrixStoreToDescriptor" when arguments.Length == 6 => DescribeAlignment(first, arguments[5], call, bindings),
                _ => null,
            }
            : null;
    }

    /// <summary>行列を読み書きする <c>groupshared</c> の配列の、要素の型と大きさの誤り。</summary>
    private (FindingKind, string)? DescribeMemory(LinAlgMatrix matrix, HlslTemplateType? memory, bool accumulates)
    {
        if (memory is not { IsArray: true, Declaration: null } || memory.Name == "matrix" || Components(memory) is not { } count)
        {
            return null;
        }

        string element = memory.Name == "vector" ? memory.Arguments[0].Type!.Name : memory.Name;
        (string component, int size) = MatrixComponents[matrix.Component];
        (int Size, string? Component)? scalar = element switch
        {
            "int" or "uint" or "int8_t4_packed" or "uint8_t4_packed" => (4, null),
            "int16_t" or "uint16_t" => (2, null),
            "int64_t" or "uint64_t" => (8, null),
            "float" => (4, "F32"),
            "half" => IntrinsicArgumentTypeAnalyzer.SixteenBitTypes((HlslLanguageOptions)_program.Tree.Language) switch { true => (2, "F16"), false => (4, "F32"), null => null },
            "double" => (8, "F64"),
            _ => null,
        };

        if (scalar is not { } known)
        {
            return null;
        }

        // 整数の配列には、どの要素の型の行列も格納できる。加算する場合は、32 ビットか、行列の要素と同じ大きさの整数が必要である。
        if (known.Component is { } floating ? floating != component : accumulates && known.Size != 4 && !(component is "I16" or "U16" or "I64" or "U64" && known.Size == size))
        {
            return (FindingKind.LoadType, $"要素の型が {component} の行列{(accumulates ? "を加算する" : "の読み書きに使用する")} groupshared の配列に、{element} の配列は使用できません。行列の要素と同じ型か、{(accumulates ? "32 ビットの整数" : "整数")}の配列を指定してください");
        }

        long required = (long)matrix.Rows * matrix.Columns * size;
        long actual = (long)count * known.Size;

        return actual < required
            ? (FindingKind.LoadType, $"groupshared の配列の大きさが {actual} バイトですが、{matrix.Rows} 行 {matrix.Columns} 列の {component} の行列には {required} バイト必要です")
            : null;
    }

    /// <summary>行列を読み書きするバッファの、アラインメントの誤り。</summary>
    private (FindingKind, string)? DescribeAlignment(LinAlgMatrix matrix, ExpressionSyntax alignment, ShaderSyntaxNode node, HlslTemplateBindings bindings)
    {
        int unit = matrix.Scope == 0 ? 128 : 4;

        return Evaluate([.. alignment.DescendantTokens()], node, bindings) is { } value && (value.Number <= 0 || value.Number % unit != 0)
            ? (FindingKind.LoadType, $"アラインメントに {value} は指定できません。{unit} の倍数を指定してください")
            : null;
    }
}
