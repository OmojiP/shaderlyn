using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.Glsl;

namespace Shaderlyn.Semantics.Symbols;

// GLSL の組み込み関数の多重定義 1 つ。
// ReturnType は戻り値の型。
// Parameters は仮引数の型。最後が ... なら、そこから後ろにいくつでも引数を書ける (debugPrintfEXT)。
// WritesBack は仮引数ごとの、書き戻す引数 (out / inout) か。
// Extensions は使うのに要る拡張 (どれか 1 つ)。要らなければ空。
internal sealed record GlslBuiltinFunction(
    string ReturnType,
    ImmutableArray<string> Parameters,
    ImmutableArray<bool> WritesBack,
    ImmutableArray<string> Extensions)
{
    // 後ろにいくつでも引数を書けるか (仮引数の最後が ...)。
    public bool IsVariadic => !Parameters.IsEmpty && Parameters[^1] == "...";

    // 型の決まった仮引数の数 (... を除く)。
    public int FixedParameterCount => IsVariadic ? Parameters.Length - 1 : Parameters.Length;

    // 拡張で足される型 (16 ビット・64 ビットの数値、f16sampler2D、協調行列など) を使う形か。
    // 説明と引数の案内で、よく使う形を先に並べるのに使う。
    public bool UsesExtensionTypes => Parameters.Append(ReturnType).Any(t =>
        t.Contains("16", StringComparison.Ordinal)
        || t.Contains("64", StringComparison.Ordinal)
        || t.Contains("8_t", StringComparison.Ordinal)
        || t.StartsWith("i8", StringComparison.Ordinal)
        || t.StartsWith("u8", StringComparison.Ordinal)
        || t.StartsWith("bfloat", StringComparison.Ordinal)
        || t.StartsWith("floate", StringComparison.Ordinal)
        || t.StartsWith("coop", StringComparison.Ordinal)
        || t.StartsWith("tensor", StringComparison.Ordinal));
}

// GLSL の組み込み変数 1 つ。
// Type は型。配列なら [] や [32] が付く。ブロックの配列 (gl_in) は block。
// Storage は記憶域 (in / out / uniform / const)。
// Extensions は使うのに要る拡張 (どれか 1 つ)。要らなければ空。
internal sealed record GlslBuiltinVariable(string Type, string Storage, ImmutableArray<string> Extensions);

// GLSL の組み込みの関数と変数の表 (GlslBuiltins.g.txt)。
// 表は tools/glsl/builtins.mjs が glslang の --dump-builtin-symbols から作る。
// 構成 (Vulkan か OpenGL、プロファイル、バージョン、ステージ) ごとに、使える関数と変数が違う。
// 分からないものは、ありうるすべての構成を合わせる。ステージの分からない断片 (.glsl) はすべてのステージの、バージョンの分からない木はすべてのバージョンの組み込みを使う。
// Vulkan 向けか OpenGL 向けか (glslang の -V) が分からなければ、両方の組み込みを合わせる。多く知っているほうが、正しいコードを「宣言されていない」と言わずに済む。
internal sealed class GlslBuiltins
{
    // 埋め込んだ表の名前。
    private const string ResourceName = "Shaderlyn.Semantics.GlslBuiltins.txt";

    private static readonly Lazy<GlslBuiltins> Table = new(Load);

    private readonly ConcurrentDictionary<(int? Version, GlslProfile Profile, GlslShaderStage? Stage, bool? Vulkan, bool OpenGlSpirv), GlslBuiltinView> _views = new();

    private GlslBuiltins(
        ImmutableArray<(string Target, string Profile, int Version, string Stage)> configurations,
        ImmutableArray<BitArray> sets,
        FrozenDictionary<string, ImmutableArray<(GlslBuiltinFunction Function, int Set)>> functions,
        FrozenDictionary<string, ImmutableArray<(GlslBuiltinVariable Variable, int Set)>> variables,
        FrozenDictionary<string, ImmutableArray<(GlslBuiltinVariable Member, int Set)>> members)
    {
        Configurations = configurations;
        Sets = sets;
        Functions = functions;
        Variables = variables;
        Members = members;
    }

    // 表の構成 (Vulkan か OpenGL・プロファイル・バージョン・ステージ)。番号は表の構成の番号。
    private ImmutableArray<(string Target, string Profile, int Version, string Stage)> Configurations { get; }

    // 構成の集まり。番号は表の集まりの番号。
    private ImmutableArray<BitArray> Sets { get; }

    // 関数の名前から、多重定義と、使える構成の集まり。
    internal FrozenDictionary<string, ImmutableArray<(GlslBuiltinFunction Function, int Set)>> Functions { get; }

    // 変数の名前から、型と、使える構成の集まり。
    internal FrozenDictionary<string, ImmutableArray<(GlslBuiltinVariable Variable, int Set)>> Variables { get; }

    // ブロックの変数とメンバーの名前 (gl_in.gl_ClipDistance) から、メンバーの型と、使える構成の集まり。記憶域 (GlslBuiltinVariable.Storage) は空。
    internal FrozenDictionary<string, ImmutableArray<(GlslBuiltinVariable Member, int Set)>> Members { get; }

    // ブロックの変数とメンバーの名前を、Members の鍵にする。
    // block はブロックの変数の名前 (gl_in)。
    // member はメンバーの名前。
    // 鍵。
    internal static string MemberKey(string block, string member) => $"{block}.{member}";

    // 表。初めて使うときに読む。
    public static GlslBuiltins Instance => Table.Value;

    // 言語のバージョン・プロファイル・ステージで使える組み込みを返す。
    // version はバージョン。分からなければ null (すべてのバージョンを合わせる)。
    // profile はプロファイル。
    // stage はステージ。分からなければ null (すべてのステージを合わせる)。
    // vulkan はVulkan 向けか。分からなければ null (Vulkan と OpenGL を合わせる)。
    // openGlSpirv はOpenGL 向けの SPIR-V を作るか (glslang の -G)。vulkan が false のときだけ見る。
    // 使える組み込み。
    public GlslBuiltinView For(int? version, GlslProfile profile, GlslShaderStage? stage, bool? vulkan = null, bool openGlSpirv = false)
        => _views.GetOrAdd(
            (version, profile, stage, vulkan, openGlSpirv),
            key => new GlslBuiltinView(this, Select(key.Version, key.Profile, key.Stage, key.Vulkan, key.OpenGlSpirv)));

    // 当てはまる構成を選ぶ。
    private BitArray Select(int? version, GlslProfile profile, GlslShaderStage? stage, bool? vulkan, bool openGlSpirv)
    {
        string? targetName = vulkan switch
        {
            true => "vulkan",
            false when openGlSpirv => "opengl-spirv",
            false => "opengl",
            null => null,
        };

        // OpenGL 向けの SPIR-V は、デスクトップの 3.30 以降と ES の 3.10 以降にしか無い。それより前は、SPIR-V を作らない OpenGL の表で引く。
        if (targetName == "opengl-spirv" && (profile == GlslProfile.Compatibility || version is { } old && old < (profile == GlslProfile.Es ? 310 : 330)))
        {
            targetName = "opengl";
        }

        // Vulkan の GLSL は、デスクトップの 1.40 以降と ES の 3.10 以降にしか無い。それより前のバージョンを Vulkan 向けに書いたものは、OpenGL の表で引く。
        // バージョンの合う構成が glslang の誤りになるかは、別の検査が伝える。
        if (targetName == "vulkan" && version is { } early && early < (profile == GlslProfile.Es ? 310 : 140))
        {
            targetName = null;
        }

        string? stageName = stage is { } s ? StageName(s) : null;
        string profileName = profile switch
        {
            GlslProfile.Es => "es",
            GlslProfile.Compatibility => "compatibility",
            _ => "core",
        };

        // 表に無いバージョン (#version 500 など) は、表にある、それより前でいちばん新しいバージョンとして読む。
        int? listed = version is { } v
            ? Configurations.Where(c => c.Profile == profileName && c.Version <= v && (targetName is null || c.Target == targetName)).Select(c => (int?)c.Version).Max()
            : null;

        BitArray selected = new(Configurations.Length);

        for (int i = 0; i < Configurations.Length; i++)
        {
            (string target, string p, int ver, string st) = Configurations[i];

            selected[i] = (stageName is null || st == stageName)
                          && (targetName is null || target == targetName)
                          && (version is null || listed is null || (p == profileName && ver == listed));
        }

        return selected;
    }

    // 表の中のステージの名前 (拡張子)。
    private static string StageName(GlslShaderStage stage) => stage switch
    {
        GlslShaderStage.Vertex => "vert",
        GlslShaderStage.TessellationControl => "tesc",
        GlslShaderStage.TessellationEvaluation => "tese",
        GlslShaderStage.Geometry => "geom",
        GlslShaderStage.Fragment => "frag",
        GlslShaderStage.Compute => "comp",
        GlslShaderStage.Task => "task",
        GlslShaderStage.Mesh => "mesh",
        GlslShaderStage.RayGeneration => "rgen",
        GlslShaderStage.Intersection => "rint",
        GlslShaderStage.AnyHit => "rahit",
        GlslShaderStage.ClosestHit => "rchit",
        GlslShaderStage.Miss => "rmiss",
        _ => "rcall",
    };

    // 構成の集まりが、選んだ構成のどれかを含むか。
    internal bool Intersects(int set, BitArray selected)
    {
        BitArray members = Sets[set];

        for (int i = 0; i < selected.Length; i++)
        {
            if (selected[i] && members[i])
            {
                return true;
            }
        }

        return false;
    }

    // 埋め込んだ表を読む。
    private static GlslBuiltins Load()
    {
        using Stream stream = typeof(GlslBuiltins).Assembly.GetManifestResourceStream(ResourceName)
                              ?? throw new InvalidOperationException($"埋め込んだ表 {ResourceName} がありません。");
        using StreamReader reader = new(stream);

        Dictionary<int, int> configurationIndex = [];
        List<(string Target, string Profile, int Version, string Stage)> configurations = [];
        List<string> setLines = [];
        Dictionary<string, List<(GlslBuiltinFunction, int)>> functions = new(StringComparer.Ordinal);
        Dictionary<string, List<(GlslBuiltinVariable, int)>> variables = new(StringComparer.Ordinal);
        Dictionary<string, List<(GlslBuiltinVariable, int)>> members = new(StringComparer.Ordinal);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] fields = line.Split('\t');

            switch (fields[0])
            {
                case "C":
                    configurationIndex[int.Parse(fields[1], CultureInfo.InvariantCulture)] = configurations.Count;
                    configurations.Add((fields[2], fields[3], int.Parse(fields[4], CultureInfo.InvariantCulture), fields[5]));
                    break;

                case "S":
                    setLines.Add(fields[2]);
                    break;

                case "F":
                    string[] parameters = fields[3].Length == 0 ? [] : fields[3].Split(';');
                    Add(functions, fields[1], (new GlslBuiltinFunction(
                        fields[2],
                        [.. parameters.Select(p => p[(p.IndexOf(' ', StringComparison.Ordinal) + 1)..])],
                        [.. parameters.Select(p => p.StartsWith("out ", StringComparison.Ordinal) || p.StartsWith("inout ", StringComparison.Ordinal))],
                        SplitExtensions(fields[4])), int.Parse(fields[5], CultureInfo.InvariantCulture)));
                    break;

                case "V":
                    Add(variables, fields[1], (new GlslBuiltinVariable(fields[2], fields[3], SplitExtensions(fields[4])),
                        int.Parse(fields[5], CultureInfo.InvariantCulture)));
                    break;

                case "M":
                    Add(members, MemberKey(fields[1], fields[2]), (new GlslBuiltinVariable(fields[3], string.Empty, SplitExtensions(fields[4])),
                        int.Parse(fields[5], CultureInfo.InvariantCulture)));
                    break;

                default:
                    break;
            }
        }

        // 集まりは、表の構成の番号の範囲で書かれている。読んだ構成の並びの番号に直す。
        ImmutableArray<BitArray> sets =
        [
            .. setLines.Select(ranges =>
            {
                BitArray set = new(configurations.Count);

                foreach (string range in ranges.Split(','))
                {
                    int dash = range.IndexOf('-', StringComparison.Ordinal);
                    int from = int.Parse(dash < 0 ? range : range[..dash], CultureInfo.InvariantCulture);
                    int to = dash < 0 ? from : int.Parse(range[(dash + 1)..], CultureInfo.InvariantCulture);

                    for (int i = from; i <= to; i++)
                    {
                        if (configurationIndex.TryGetValue(i, out int index))
                        {
                            set[index] = true;
                        }
                    }
                }

                return set;
            }),
        ];

        return new GlslBuiltins(
            [.. configurations],
            sets,
            functions.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutableArray(), StringComparer.Ordinal),
            variables.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutableArray(), StringComparer.Ordinal),
            members.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutableArray(), StringComparer.Ordinal));

        static void Add<T>(Dictionary<string, List<T>> map, string name, T item)
        {
            if (!map.TryGetValue(name, out List<T>? list))
            {
                map[name] = list = [];
            }

            list.Add(item);
        }

        static ImmutableArray<string> SplitExtensions(string text)
            => text.Length == 0 ? [] : [.. text.Split(',')];
    }
}

// ある構成 (バージョン・プロファイル・ステージ) で使える GLSL の組み込み。
internal sealed class GlslBuiltinView
{
    private readonly GlslBuiltins _table;
    private readonly BitArray _selected;
    private readonly ConcurrentDictionary<string, ImmutableArray<GlslBuiltinFunction>> _functions = new(StringComparer.Ordinal);

    // 表と、選んだ構成から作る。
    // table は表。
    // selected は選んだ構成。
    internal GlslBuiltinView(GlslBuiltins table, BitArray selected)
    {
        _table = table;
        _selected = selected;
        FunctionNames = [.. table.Functions.Where(p => p.Value.Any(f => table.Intersects(f.Set, selected))).Select(p => p.Key).Order(StringComparer.Ordinal)];
        VariableNames = [.. table.Variables.Where(p => p.Value.Any(v => table.Intersects(v.Set, selected))).Select(p => p.Key).Order(StringComparer.Ordinal)];
    }

    // 使える関数の名前。
    public ImmutableArray<string> FunctionNames { get; }

    // 使える組み込み変数の名前。
    public ImmutableArray<string> VariableNames { get; }

    // その名前の関数の多重定義のうち、使えるもの。
    // 多重定義。無ければ空。
    public ImmutableArray<GlslBuiltinFunction> GetFunctions(string name)
        => _functions.GetOrAdd(name, n => _table.Functions.TryGetValue(n, out ImmutableArray<(GlslBuiltinFunction Function, int Set)> all)
            ? [.. all.Where(f => _table.Intersects(f.Set, _selected)).Select(f => f.Function)]
            : []);

    // その名前の組み込み変数の、使える形をすべて引く (構成によって入力と出力が違うものがある)。
    // 変数。無ければ空。
    public ImmutableArray<GlslBuiltinVariable> GetVariables(string name)
        => _table.Variables.TryGetValue(name, out ImmutableArray<(GlslBuiltinVariable Variable, int Set)> all)
            ? [.. all.Where(v => _table.Intersects(v.Set, _selected)).Select(v => v.Variable)]
            : [];

    // その名前の組み込み変数を引く。
    // 変数。無ければ null。拡張の要らないものを先に返す。
    public GlslBuiltinVariable? GetVariable(string name)
        => _table.Variables.TryGetValue(name, out ImmutableArray<(GlslBuiltinVariable Variable, int Set)> all)
            ? all.Where(v => _table.Intersects(v.Set, _selected)).Select(v => v.Variable).OrderBy(v => v.Extensions.Length).FirstOrDefault()
            : null;

    // 組み込みのブロックの変数 (gl_in など) のメンバーを引く。
    // block はブロックの変数の名前。
    // member はメンバーの名前。
    // メンバー。この構成に無ければ null。
    public GlslBuiltinVariable? GetMember(string block, string member)
        => _table.Members.TryGetValue(GlslBuiltins.MemberKey(block, member), out ImmutableArray<(GlslBuiltinVariable Member, int Set)> all)
            ? all.Where(m => _table.Intersects(m.Set, _selected)).Select(m => m.Member).OrderBy(m => m.Extensions.Length).FirstOrDefault()
            : null;
}
