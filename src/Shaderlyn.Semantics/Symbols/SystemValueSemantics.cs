using System.Collections.Frozen;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Semantics.Symbols;

// システム値のセマンティクスを検査するコンパイラ。
internal enum SystemValueCompiler
{
    // FXC (シェーダーモデル 5.0)。
    Fxc,

    // DXC (シェーダーモデル 6.8)。
    Dxc,

    // slangc。
    Slang,
}

// エントリポイントがシステム値を受け渡す形。
internal enum SystemValueShape
{
    // 入力の仮引数 (構造体の仮引数のフィールドを含む)。
    In,

    // 出力の仮引数と戻り値 (構造体のフィールドを含む)。
    Out,

    // ジオメトリシェーダーの頂点の配列 (point S input[1]) のフィールド。
    InArray,

    // ジオメトリシェーダーのストリーム (inout PointStream<S>) のフィールド。
    OutStream,

    // ハルシェーダーの InputPatch、ドメインシェーダーの OutputPatch のフィールド。
    InPatch,

    // ハルシェーダーの戻り値 (制御点) のフィールド。
    OutControlPoint,

    // ハルシェーダーのパッチ定数の関数の戻り値のフィールド。
    OutPatchConstant,

    // ドメインシェーダーのパッチ定数の構造体の仮引数のフィールド。
    InPatchConstant,

    // メッシュシェーダーの out vertices のフィールド。
    OutVertices,

    // メッシュシェーダーの out primitives のフィールド。
    OutPrimitives,

    // メッシュシェーダーの out indices のフィールド。表には無い。プリミティブごとの値 (out primitives にだけ使用できるもの) を置いた場合だけ、誤りとする (slangc の E30703)。
    OutIndices,
}

// システム値のセマンティクスを、どのステージのどの受け渡しの形で使用できるかの表(SystemValueSemantics.g.txt。
// tools/semantics/system-values.mjs が FXC・DXC・slangc に掛けて作る)。
// コンパイラが通したもの (使用できる) と、セマンティクスの誤りにしたもの (使用できない) だけが表にある。
// 骨組みの形の誤りなどで判断できなかった組み合わせと、表に無いセマンティクスは null (判断しない) を返す。
internal static class SystemValueSemantics
{
    private const string ResourceName = "Shaderlyn.Semantics.SystemValueSemantics.txt";

    private static readonly Lazy<Table> Shared = new(Load);

    // セマンティクスを使用できるかを返す。
    // compiler はコンパイラ。
    // stage はステージ。
    // shape は受け渡しの形。
    // semantic はセマンティクスの名前 (大文字・小文字と末尾の番号は問わない)。
    // 使用できれば true、使用できなければ false、表に無ければ null。
    public static bool? IsAllowed(SystemValueCompiler compiler, HlslShaderStage stage, SystemValueShape shape, string semantic)
    {
        string name = Normalize(semantic);
        return Shared.Value.Cells.TryGetValue((compiler, stage, shape), out Cell? cell)
            ? cell.Allowed.Contains(name) ? true : cell.Rejected.Contains(name) ? false : null
            : null;
    }

    // そのコンパイラが、どこかのステージでそのセマンティクスを使用できるかを返す。
    // compiler はコンパイラ。
    // semantic はセマンティクスの名前。
    // どこかで使用できれば true。
    // FXC は、シェーダーモデル 6 で加わったもの (SV_ViewID など) をどこでも使用できない。
    public static bool IsKnown(SystemValueCompiler compiler, string semantic)
    {
        string name = Normalize(semantic);
        return Shared.Value.Cells.Any(c => c.Key.Compiler == compiler && c.Value.Allowed.Contains(name));
    }

    // セマンティクスがその型を受け取れるかを返す (SystemValueTypes.g.txt)。
    // compiler はコンパイラ。
    // stage はステージ。
    // shape は受け渡しの形。
    // semantic はセマンティクスの名前。
    // type は型の名前 (uint2。配列は float[2])。
    // 受け取れれば true、型の誤りになれば false、表に無ければ null。
    // 型はステージと形で変わりうるので、表は調べたステージと形のものだけを持つ。ほかのステージと形では判断しない。
    public static bool? IsTypeAllowed(SystemValueCompiler compiler, HlslShaderStage stage, SystemValueShape shape, string semantic, string type)
    {
        string name = Normalize(semantic);
        return SharedTypes.Value.TryGetValue((compiler, stage, shape, name), out Cell? cell)
            ? cell.Allowed.Contains(type) ? true : cell.Rejected.Contains(type) ? false : null
            : null;
    }

    // セマンティクスが受け取れる型 (メッセージに出す)。
    // compiler はコンパイラ。
    // stage はステージ。
    // shape は受け渡しの形。
    // semantic はセマンティクスの名前。
    // 受け取れる型。表に無ければ空。
    public static IReadOnlyCollection<string> AllowedTypes(SystemValueCompiler compiler, HlslShaderStage stage, SystemValueShape shape, string semantic)
        => SharedTypes.Value.TryGetValue((compiler, stage, shape, Normalize(semantic)), out Cell? cell) ? cell.Allowed : [];

    private const string TypesResourceName = "Shaderlyn.Semantics.SystemValueTypes.txt";

    private static readonly Lazy<FrozenDictionary<(SystemValueCompiler, HlslShaderStage, SystemValueShape, string), Cell>> SharedTypes = new(LoadTypes);

    private static FrozenDictionary<(SystemValueCompiler, HlslShaderStage, SystemValueShape, string), Cell> LoadTypes()
    {
        Dictionary<(SystemValueCompiler, HlslShaderStage, SystemValueShape, string), Cell> cells = [];

        using Stream stream = typeof(SystemValueSemantics).Assembly.GetManifestResourceStream(TypesResourceName)
                              ?? throw new InvalidOperationException($"埋め込みのリソース {TypesResourceName} がありません。");
        using StreamReader reader = new(stream);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] columns = line.Split('\t');

            if (columns.Length != 6)
            {
                throw new InvalidOperationException($"{TypesResourceName} の行の列の数が 6 ではありません: {line}");
            }

            cells[(ParseCompiler(columns[0]), ParseStage(columns[1]), ParseShape(columns[2]), columns[3])] = new Cell(Split(columns[4]), Split(columns[5]));
        }

        return cells.ToFrozenDictionary();
    }

    // 大文字にし、末尾の番号 (SV_Target1 の 1) を除く。
    private static string Normalize(string semantic) => semantic.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').ToUpperInvariant();

    private static Table Load()
    {
        Dictionary<(SystemValueCompiler, HlslShaderStage, SystemValueShape), Cell> cells = [];

        using Stream stream = typeof(SystemValueSemantics).Assembly.GetManifestResourceStream(ResourceName)
                              ?? throw new InvalidOperationException($"埋め込みのリソース {ResourceName} がありません。");
        using StreamReader reader = new(stream);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] columns = line.Split('\t');

            if (columns.Length != 5)
            {
                throw new InvalidOperationException($"{ResourceName} の行の列の数が 5 ではありません: {line}");
            }

            cells[(ParseCompiler(columns[0]), ParseStage(columns[1]), ParseShape(columns[2]))] = new Cell(Split(columns[3]), Split(columns[4]));
        }

        return new Table(cells.ToFrozenDictionary());
    }

    private static FrozenSet<string> Split(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.Ordinal);

    private static SystemValueCompiler ParseCompiler(string text) => text switch
    {
        "fxc" => SystemValueCompiler.Fxc,
        "dxc" => SystemValueCompiler.Dxc,
        "slang" => SystemValueCompiler.Slang,
        _ => throw new InvalidOperationException($"{ResourceName} のコンパイラ '{text}' が不明です。"),
    };

    private static HlslShaderStage ParseStage(string text) => text switch
    {
        "vertex" => HlslShaderStage.Vertex,
        "pixel" => HlslShaderStage.Pixel,
        "compute" => HlslShaderStage.Compute,
        "amplification" => HlslShaderStage.Amplification,
        "geometry" => HlslShaderStage.Geometry,
        "hull" => HlslShaderStage.Hull,
        "domain" => HlslShaderStage.Domain,
        "mesh" => HlslShaderStage.Mesh,
        _ => throw new InvalidOperationException($"{ResourceName} のステージ '{text}' が不明です。"),
    };

    private static SystemValueShape ParseShape(string text) => text switch
    {
        "in" => SystemValueShape.In,
        "out" => SystemValueShape.Out,
        "in-array" => SystemValueShape.InArray,
        "out-stream" => SystemValueShape.OutStream,
        "in-patch" => SystemValueShape.InPatch,
        "out-control-point" => SystemValueShape.OutControlPoint,
        "out-patch-constant" => SystemValueShape.OutPatchConstant,
        "in-patch-constant" => SystemValueShape.InPatchConstant,
        "out-vertices" => SystemValueShape.OutVertices,
        "out-primitives" => SystemValueShape.OutPrimitives,
        _ => throw new InvalidOperationException($"{ResourceName} の受け渡しの形 '{text}' が不明です。"),
    };

    private sealed record Cell(FrozenSet<string> Allowed, FrozenSet<string> Rejected);

    private sealed record Table(FrozenDictionary<(SystemValueCompiler Compiler, HlslShaderStage Stage, SystemValueShape Shape), Cell> Cells);
}
