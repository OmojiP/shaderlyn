using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;

namespace Shaderlyn.Semantics.Symbols;

// Godot の組み込みの変数 1 つ。
// Name は名前 (ALBEDO)。
// Type は型 (vec3)。
// Function は使える関数 (fragment)。global はどの関数でも、constants は関数の外でも使える。
// IsConstant は書き込めないか。
internal sealed record GodotBuiltinVariable(string Name, string Type, string Function, bool IsConstant);

// Godot の描画のモードかステンシルのモード 1 つ (shader_types.cpp の ModeInfo)。
// Name は名前 (blend、unshaded)。
// Options は選択肢 (mix、add など)。あれば「名前_選択肢」(blend_mix) と書く。空なら名前だけを書く。
internal sealed record GodotMode(string Name, ImmutableArray<string> Options);

// Godot の組み込み関数の多重定義 1 つ (値の作成 vec2(…) を含む)。
// ReturnType は戻り値の型。
// Parameters は仮引数の型。
// HighEnd はhigh-end の描画 (Forward+ と Mobile) でだけ使えるか。
internal sealed record GodotBuiltinFunction(string Name, string ReturnType, ImmutableArray<string> Parameters, bool HighEnd);

// Godot のステージ関数の中でだけ使える組み込み関数 (canvas_item の texture_sdf など)。
// ShaderType はシェーダーの種類。
// StageFunction は使えるステージ関数 (fragment など)。
// Function は関数の形。
internal sealed record GodotStageFunction(string ShaderType, string StageFunction, GodotBuiltinFunction Function);

// Godot の組み込み関数の、定数でなければならない実引数。
// Index は実引数の位置 (0 から)。
// Minimum は値の最小。
// Maximum は値の最大。
internal sealed record GodotConstantArgument(int Index, int Minimum, int Maximum);

// Godot シェーダー言語の組み込みの変数・描画のモード・ステンシルのモードの表 (GodotBuiltins.g.txt)。
// 表は tools/godot/builtins.mjs が Godot のソース (servers/rendering/shader_types.cpp) から作り、アセンブリに埋め込む。
// 組み込み関数も Godot の表 (shader_language.cpp の builtin_func_defs など) から作る。
internal sealed class GodotBuiltins
{
    // 埋め込んだ表の名前。
    private const string ResourceName = "Shaderlyn.Semantics.GodotBuiltins.txt";

    private static readonly Lazy<GodotBuiltins> Table = new(Load);

    private readonly FrozenDictionary<string, ImmutableArray<GodotBuiltinVariable>> _variables;
    private readonly FrozenDictionary<string, ImmutableArray<GodotMode>> _renderModes;
    private readonly FrozenDictionary<string, ImmutableArray<GodotMode>> _stencilModes;

    private GodotBuiltins(
        FrozenDictionary<string, ImmutableArray<GodotBuiltinVariable>> variables,
        FrozenDictionary<string, ImmutableArray<GodotMode>> renderModes,
        FrozenDictionary<string, ImmutableArray<GodotMode>> stencilModes,
        FrozenDictionary<string, ImmutableArray<GodotBuiltinFunction>> functions,
        FrozenDictionary<string, ImmutableArray<int>> outArguments,
        FrozenDictionary<string, ImmutableArray<GodotConstantArgument>> constantArguments,
        FrozenSet<string> fragmentOnlyFunctions,
        ImmutableArray<GodotStageFunction> stageFunctions)
    {
        StageFunctions = stageFunctions;
        _variables = variables;
        _renderModes = renderModes;
        _stencilModes = stencilModes;
        Functions = functions;
        OutArguments = outArguments;
        ConstantArguments = constantArguments;
        FragmentOnlyFunctions = fragmentOnlyFunctions;
    }

    // 組み込み関数の多重定義を、名前ごとに並べたもの (値の作成 vec2 なども含む)。
    public FrozenDictionary<string, ImmutableArray<GodotBuiltinFunction>> Functions { get; }

    // 組み込み関数の out の仮引数の位置 (modf の 1 など)。
    public FrozenDictionary<string, ImmutableArray<int>> OutArguments { get; }

    // 組み込み関数の、定数でなければならない実引数 (textureGather の 2 番目は 0 から 3)。
    public FrozenDictionary<string, ImmutableArray<GodotConstantArgument>> ConstantArguments { get; }

    // ステージ関数の中でだけ使える組み込み関数 (texture_sdf、emit_subparticle など)。
    public ImmutableArray<GodotStageFunction> StageFunctions { get; }

    // フラグメントと light の関数でだけ使える組み込み関数 (dFdx など)。
    public FrozenSet<string> FragmentOnlyFunctions { get; }

    // 表。初めて使うときに読む。
    public static GodotBuiltins Instance => Table.Value;

    // 表にあるシェーダーの種類 (spatial など)。
    public IEnumerable<string> ShaderTypes => _variables.Keys;

    // そのシェーダーの種類の組み込みの変数。同じ名前が関数ごとに別の型で並ぶこともある。
    // shaderType はシェーダーの種類。
    // 組み込みの変数。知らない種類なら空。
    public ImmutableArray<GodotBuiltinVariable> GetVariables(string shaderType)
        => _variables.TryGetValue(shaderType, out ImmutableArray<GodotBuiltinVariable> variables) ? variables : [];

    // そのシェーダーの種類の描画のモード (render_mode に書くもの)。Godot が調べる順に並ぶ。
    // shaderType はシェーダーの種類。
    // 描画のモード。知らない種類なら空。
    public ImmutableArray<GodotMode> GetRenderModes(string shaderType)
        => _renderModes.TryGetValue(shaderType, out ImmutableArray<GodotMode> modes) ? modes : [];

    // そのシェーダーの種類のステンシルのモード (stencil_mode に書くもの)。Godot が調べる順に並ぶ。
    // shaderType はシェーダーの種類。
    // ステンシルのモード。知らない種類なら空。
    public ImmutableArray<GodotMode> GetStencilModes(string shaderType)
        => _stencilModes.TryGetValue(shaderType, out ImmutableArray<GodotMode> modes) ? modes : [];

    // 埋め込んだ表を読む。
    // 表。
    private static GodotBuiltins Load()
    {
        using Stream stream = typeof(GodotBuiltins).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"埋め込んだ表 {ResourceName} がありません。");
        using StreamReader reader = new(stream);

        Dictionary<string, ImmutableArray<GodotBuiltinVariable>.Builder> variables = new(StringComparer.Ordinal);
        Dictionary<string, ImmutableArray<GodotMode>.Builder> renderModes = new(StringComparer.Ordinal);
        Dictionary<string, ImmutableArray<GodotMode>.Builder> stencilModes = new(StringComparer.Ordinal);
        Dictionary<string, ImmutableArray<GodotBuiltinFunction>.Builder> functions = new(StringComparer.Ordinal);
        Dictionary<string, ImmutableArray<int>.Builder> outArguments = new(StringComparer.Ordinal);
        Dictionary<string, ImmutableArray<GodotConstantArgument>.Builder> constantArguments = new(StringComparer.Ordinal);
        HashSet<string> fragmentOnly = new(StringComparer.Ordinal);
        ImmutableArray<GodotStageFunction>.Builder stageFunctions = ImmutableArray.CreateBuilder<GodotStageFunction>();

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] fields = line.Split('\t');

            switch (fields[0])
            {
                case "V":
                    if (!variables.TryGetValue(fields[1], out ImmutableArray<GodotBuiltinVariable>.Builder? list))
                    {
                        variables[fields[1]] = list = ImmutableArray.CreateBuilder<GodotBuiltinVariable>();
                    }

                    list.Add(new GodotBuiltinVariable(fields[3], fields[4], fields[2], fields[5] == "const"));
                    break;

                case "R" or "S":
                    BuilderOf(fields[0] == "R" ? renderModes : stencilModes, fields[1])
                        .Add(new GodotMode(fields[2], fields[3].Length == 0 ? [] : [.. fields[3].Split(',')]));
                    break;

                case "B":
                    BuilderOf(functions, fields[1]).Add(new GodotBuiltinFunction(
                        fields[1],
                        fields[2],
                        fields[3].Length == 0 ? [] : [.. fields[3].Split(',')],
                        fields[4] == "high_end"));
                    break;

                case "O":
                    BuilderOf(outArguments, fields[1]).Add(int.Parse(fields[2], CultureInfo.InvariantCulture));
                    break;

                case "K":
                    BuilderOf(constantArguments, fields[1]).Add(new GodotConstantArgument(
                        int.Parse(fields[2], CultureInfo.InvariantCulture),
                        int.Parse(fields[3], CultureInfo.InvariantCulture),
                        int.Parse(fields[4], CultureInfo.InvariantCulture)));
                    break;

                case "G":
                    fragmentOnly.Add(fields[1]);
                    break;

                case "P":
                    stageFunctions.Add(new GodotStageFunction(fields[1], fields[2], new GodotBuiltinFunction(
                        fields[3],
                        fields[4],
                        fields[5].Length == 0 ? [] : [.. fields[5].Split(',')],
                        HighEnd: false)));
                    break;
            }
        }

        return new GodotBuiltins(
            variables.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutable(), StringComparer.Ordinal),
            renderModes.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutable(), StringComparer.Ordinal),
            stencilModes.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutable(), StringComparer.Ordinal),
            functions.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutable(), StringComparer.Ordinal),
            outArguments.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutable(), StringComparer.Ordinal),
            constantArguments.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutable(), StringComparer.Ordinal),
            fragmentOnly.ToFrozenSet(StringComparer.Ordinal),
            stageFunctions.ToImmutable());

        static ImmutableArray<T>.Builder BuilderOf<T>(Dictionary<string, ImmutableArray<T>.Builder> table, string name)
        {
            if (!table.TryGetValue(name, out ImmutableArray<T>.Builder? builder))
            {
                table[name] = builder = ImmutableArray.CreateBuilder<T>();
            }

            return builder;
        }
    }
}
