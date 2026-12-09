using System.Collections.Frozen;

namespace Shaderlyn.Hlsl.Parsing;

// HLSL / Cg のキーワードと組み込み型の一覧。
// 構文解析で「宣言か式か」を判断するために使う。float4 x; と foo(x); はどちらも識別子で始まるため、先頭が型名かどうかを知らないと区別できない。
// ここに無い型名を誤りとして扱ってはならない。利用者が struct や typedef で定義した型も宣言の先頭に来る。この表は「確実に型である」ことを判定するためのものであり、型でないことの判定には使えない。
internal static class HlslKeywords
{
    // スカラー型の基底名。
    private static readonly string[] ScalarBaseTypes =
    [
        "bool", "int", "uint", "dword", "half", "float", "double", "fixed",
        "min16float", "min10float", "min16int", "min12int", "min16uint",

        // 明示のビット幅の型 (DXC)。使えるかはコンパイラと HLSL のバージョンで決まり、HL0003 が見る。名前としては型である。
        "int16_t", "uint16_t", "float16_t", "int32_t", "uint32_t", "float32_t", "int64_t", "uint64_t", "float64_t",
    ];

    // 組み込み型の名前。
    // スカラー型から、ベクトル型 (float4) と行列型 (float4x4) を機械的に生成する。手で列挙すると 13 × 21 = 273 個になり、書き漏らしが必ず起きる。
    public static FrozenSet<string> BuiltInTypes { get; } = BuildBuiltInTypes();

    // テクスチャやバッファなど、テンプレート引数を取りうるオブジェクト型。
    public static FrozenSet<string> ObjectTypes { get; } = new[]
    {
        "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray",
        "Texture2DMS", "Texture2DMSArray", "Texture3D", "TextureCube", "TextureCubeArray",
        "RWTexture1D", "RWTexture1DArray", "RWTexture2D", "RWTexture2DArray", "RWTexture3D",
        "Buffer", "RWBuffer", "ByteAddressBuffer", "RWByteAddressBuffer",
        "StructuredBuffer", "RWStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer",
        "ConstantBuffer", "SamplerState", "SamplerComparisonState",
        "sampler", "sampler1D", "sampler2D", "sampler3D", "samplerCUBE", "sampler2D_float",
        "sampler2D_half", "samplerCUBE_half", "sampler2D_shadow", "samplerCUBE_shadow",
        "PointStream", "LineStream", "TriangleStream",
        "InputPatch", "OutputPatch",
        "RaytracingAccelerationStructure", "RayDesc", "BuiltInTriangleIntersectionAttributes",
        "RayQuery", "FeedbackTexture2D", "FeedbackTexture2DArray",
        "RasterizerOrderedTexture1D", "RasterizerOrderedTexture1DArray", "RasterizerOrderedTexture2D",
        "RasterizerOrderedTexture2DArray", "RasterizerOrderedTexture3D",
        "RasterizerOrderedBuffer", "RasterizerOrderedByteAddressBuffer", "RasterizerOrderedStructuredBuffer",

        // ワークグラフ (シェーダーモデル 6.8) の入出力のレコード。
        "DispatchNodeInputRecord", "RWDispatchNodeInputRecord",
        "GroupNodeInputRecords", "RWGroupNodeInputRecords",
        "ThreadNodeInputRecord", "RWThreadNodeInputRecord", "EmptyNodeInput",
        "NodeOutput", "NodeOutputArray", "EmptyNodeOutput", "EmptyNodeOutputArray",
        "ThreadNodeOutputRecords", "GroupNodeOutputRecords",
    }.ToFrozenSet(StringComparer.Ordinal);

    // 型名の直前に置ける修飾子。
    // (const int) x や (unsigned int) x のように、型変換の括弧の中にも現れる。HDRP の計算ユーティリティがこの書き方を使っている。
    // DeclarationModifiers をそのまま使ってはならない。あちらには point や line が入っている。
    // これらは変数名としても普通に使われるので、(point) - b という減算を型変換と読み違える。型の一部と言い切れるものだけをここに置く。
    public static FrozenSet<string> TypePrefixModifiers { get; } = new[]
    {
        "const", "unsigned", "signed", "volatile", "precise",
        "row_major", "column_major", "snorm", "unorm",

        // UAV の型に付く。型変換にも書ける ((globallycoherent RWByteAddressBuffer)x。DXC 1.8 で確かめた。Unreal の WorkDistribution.ush)
        "globallycoherent",
    }.ToFrozenSet(StringComparer.Ordinal);

    // 宣言に付けられる修飾子。
    public static FrozenSet<string> DeclarationModifiers { get; } = new[]
    {
        "static", "const", "uniform", "extern", "shared", "groupshared", "volatile",
        "precise", "inline", "row_major", "column_major", "globallycoherent",
        "nointerpolation", "linear", "centroid", "noperspective", "sample",
        "in", "out", "inout", "unsigned", "snorm", "unorm",

        // ライブラリ (lib_6_x) からほかのライブラリへ見せる関数 (export void F())。
        "export",

        // ジオメトリシェーダーの入力プリミティブ種別。
        // 引数の型の前に置かれるため、修飾子として扱わないと
        // triangle VertexToGeometry input[3] のような宣言が解析できない。
        "point", "line", "triangle", "lineadj", "triangleadj",
    }.ToFrozenSet(StringComparer.Ordinal);

    // メッシュシェーダーと増幅シェーダーの引数に付く修飾子 (シェーダーモデル 6.5)。
    // DeclarationModifiers には入れない。vertices や indices は変数名としてもよく使うので、どこでも修飾子として読むと indices[i] = 0; を宣言と読み違える。
    // 引数の中でだけ読む。
    public static FrozenSet<string> MeshParameterModifiers { get; } =
        new[] { "vertices", "indices", "primitives", "payload" }.ToFrozenSet(StringComparer.Ordinal);

    // 指定した名前が確実に型かどうかを判定する。
    // 組み込み型またはオブジェクト型の場合は true。
    public static bool IsKnownTypeName(string name)
        => BuiltInTypes.Contains(name) || ObjectTypes.Contains(name);

    // スカラー・ベクトル・行列の組み込み型名を生成する。
    // 組み込み型名の集合。
    private static FrozenSet<string> BuildBuiltInTypes()
    {
        HashSet<string> types = new(StringComparer.Ordinal) { "void", "string" };

        foreach (string baseType in ScalarBaseTypes)
        {
            types.Add(baseType);

            for (int columns = 1; columns <= 4; columns++)
            {
                types.Add($"{baseType}{columns}");

                for (int rows = 1; rows <= 4; rows++)
                {
                    types.Add($"{baseType}{columns}x{rows}");
                }
            }
        }

        return types.ToFrozenSet(StringComparer.Ordinal);
    }
}
