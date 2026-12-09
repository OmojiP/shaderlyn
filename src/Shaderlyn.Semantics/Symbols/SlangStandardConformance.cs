using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Shaderlyn.Semantics.Symbols;

// Slang の標準ライブラリの、型がどのインターフェイスに適合するかの表 (SlangConformance.g.txt。tools/slang/stdlib.mjs が作る)。
// 組み込みの数の型 (float など) は __BuiltinFloatingPointType などに適合し、そのインターフェイスが IFloat などを継承する。
// ベクトルと行列は、要素の型によって適合が決まる (__generic<T : __BuiltinFloatingPointType, let N : int> extension vector<T,N> : IFloat)。
// 標準のモジュール (slang/neural など) にだけある行は、そのモジュールを import したときだけ使う。
internal sealed class SlangStandardConformance
{
    private const string ResourceName = "Shaderlyn.Semantics.SlangConformance.txt";

    private static readonly Lazy<SlangStandardConformance> Shared = new(() => new SlangStandardConformance());

    private SlangStandardConformance()
    {
        Dictionary<string, List<Row>> types = new(StringComparer.Ordinal);
        Dictionary<string, List<(ImmutableArray<string> Bases, string Module)>> interfaces = new(StringComparer.Ordinal);
        List<(string Constraint, string Interface, string Module)> blankets = [];
        Dictionary<string, string> closed = new(StringComparer.Ordinal);
        HashSet<string> synthesized = new(StringComparer.Ordinal);
        Dictionary<string, List<(int Index, string Parameter, string Constraint, string Module)>> generics = new(StringComparer.Ordinal);

        using Stream stream = typeof(SlangStandardConformance).Assembly.GetManifestResourceStream(ResourceName)
                              ?? throw new InvalidOperationException($"埋め込みのリソース {ResourceName} がありません。");
        using StreamReader reader = new(stream);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            switch (line.Split('\t'))
            {
                case ["C", var type, var iface, var condition, var module]:
                    if (!types.TryGetValue(type, out List<Row>? rows))
                    {
                        types[type] = rows = [];
                    }

                    rows.Add(new Row(iface, condition.Length == 0 ? null : condition, module));
                    break;

                case ["I", var name, var bases, var module]:
                    if (!interfaces.TryGetValue(name, out List<(ImmutableArray<string>, string)>? list))
                    {
                        interfaces[name] = list = [];
                    }

                    list.Add(([.. bases.Split(',', StringSplitOptions.RemoveEmptyEntries)], module));
                    break;

                case ["X", var constraint, var iface, var module]:
                    blankets.Add((constraint, iface, module));
                    break;

                case ["K", var type, var module]:
                    closed[type] = module;
                    break;

                case ["U", var iface, _]:
                    synthesized.Add(iface);
                    break;

                case ["G", var type, var index, var parameter, var constraint, var module]:
                    if (!generics.TryGetValue(type, out var constraints))
                    {
                        generics[type] = constraints = [];
                    }

                    constraints.Add((int.Parse(index, System.Globalization.CultureInfo.InvariantCulture), parameter, constraint, module));
                    break;
            }
        }

        Types = types.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutableArray(), StringComparer.Ordinal);
        Interfaces = interfaces.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutableArray(), StringComparer.Ordinal);
        Blankets = [.. blankets];
        Closed = closed.ToFrozenDictionary(StringComparer.Ordinal);
        Synthesized = synthesized.ToFrozenSet(StringComparer.Ordinal);
        Generics = generics.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutableArray(), StringComparer.Ordinal);
    }

    // 表 (1 つだけ)。
    public static SlangStandardConformance Instance => Shared.Value;

    // 型ごとの適合 (インターフェイスと、要素の型の条件)。
    public FrozenDictionary<string, ImmutableArray<Row>> Types { get; }

    // インターフェイスごとの、継承したインターフェイス。
    public FrozenDictionary<string, ImmutableArray<(ImmutableArray<string> Bases, string Module)>> Interfaces { get; }

    // 制約に適合する型はどれもインターフェイスに適合する、という extension (extension<T : 制約> T : インターフェイス)。
    public ImmutableArray<(string Constraint, string Interface, string Module)> Blankets { get; }

    // 適合を全部 Types に書いた型と、そのモジュール (標準ライブラリなら空)。
    // 表の行 (条件を問わない)・インターフェイスの継承・Blankets で届かないインターフェイスには、適合しない (Synthesized を除く)。
    public FrozenDictionary<string, string> Closed { get; }

    // コンパイラが自分で適合を足すインターフェイス (IDifferentiable・IDefaultInitializable など)。表に無くても、適合しないとは言えない。
    public FrozenSet<string> Synthesized { get; }

    // ジェネリックの型の、型の仮引数 (位置) の制約 (struct DescriptorHandle<T : IOpaqueDescriptor> なら 0・T・IOpaqueDescriptor)。
    public FrozenDictionary<string, ImmutableArray<(int Index, string Parameter, string Constraint, string Module)>> Generics { get; }

    // 型の適合 1 つ。
    // Interface は適合するインターフェイス。
    // Condition は型の最初の型引数 (ベクトルの要素など) が適合しなければならないインターフェイス。無ければ null。
    // Module は標準のモジュールにだけある行なら、そのモジュール (slang/neural など)。標準ライブラリなら空。
    internal readonly record struct Row(string Interface, string? Condition, string Module);
}
