using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>
/// Slang の標準ライブラリの関数 (<c>SlangFunctions.g.txt</c>。<c>tools/slang/signatures.mjs</c> が作る) と、
/// 組み込みの型のメンバー (<c>SlangMembers.g.txt</c>。<c>tools/slang/members.mjs</c> が作る) の、仮引数の形の表。
/// </summary>
/// <remarks>受け付けない引数だけを判定できる。形を特定できない仮引数は、どの値も受け付けるものとして扱う。</remarks>
internal static class SlangFunctionSignatures
{
    /// <summary>添字による参照を表す、メンバーの名前。</summary>
    public const string Subscript = "[]";

    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<ImmutableArray<Parameter>>>> Functions = new(() => Load("Shaderlyn.Semantics.SlangFunctions.txt"));

    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<ImmutableArray<Parameter>>>> Members = new(() => Load("Shaderlyn.Semantics.SlangMembers.txt"));

    private static readonly Lazy<FrozenSet<string>> MemberTypes = new(() => Members.Value.Keys.Select(k => k[..k.IndexOf('.', StringComparison.Ordinal)]).ToFrozenSet(StringComparer.Ordinal));

    /// <summary>仮引数の種類。</summary>
    internal enum ParameterKind
    {
        /// <summary>どの値も受け付けるものとして扱う。</summary>
        Any,

        /// <summary>組み込みのスカラーの型だけを受け付ける。</summary>
        Scalar,

        /// <summary>ベクトルか、ベクトルに複製できるスカラーを受け付ける。</summary>
        Vector,

        /// <summary>行列か、行列に複製できるスカラーを受け付ける。</summary>
        Matrix,

        /// <summary>特定の数値の型に変換できる値を受け付ける。</summary>
        Concrete,

        /// <summary>数値でない特定の型 (CoopVec・Texture2D など) を受け付ける。</summary>
        Opaque,
    }

    /// <summary>関数の多重定義。</summary>
    /// <param name="name">関数の名前。</param>
    /// <returns>多重定義ごとの仮引数。表に存在しない関数は既定値、形を特定できない多重定義を持つ関数は空。</returns>
    public static ImmutableArray<ImmutableArray<Parameter>> Find(string name) => Functions.Value.GetValueOrDefault(name);

    /// <summary>メンバーを表にした組み込みの型か。</summary>
    /// <param name="type">型の名前。</param>
    public static bool KnowsMembersOf(string type) => MemberTypes.Value.Contains(type);

    /// <summary>組み込みの型のメンバー。</summary>
    /// <param name="type">型の名前。</param>
    /// <param name="member">メンバーの名前か <see cref="Subscript"/>。</param>
    /// <returns>多重定義ごとの仮引数。存在しないメンバーは既定値、メソッドでないメンバーと、形を特定できないメソッドは空。</returns>
    public static ImmutableArray<ImmutableArray<Parameter>> FindMember(string type, string member) => Members.Value.GetValueOrDefault($"{type}.{member}");

    /// <summary>引数の数を受け付ける多重定義か。</summary>
    /// <param name="overload">多重定義の仮引数。</param>
    /// <param name="count">引数の数。</param>
    public static bool AcceptsCount(ImmutableArray<Parameter> overload, int count) => count <= overload.Length && count >= overload.Count(p => !p.HasDefault);

    /// <summary>多重定義が、引数の組み合わせを受け付けうるか。</summary>
    /// <param name="overload">多重定義の仮引数。</param>
    /// <param name="arguments">引数の形。特定できない値は <see langword="null"/>。</param>
    /// <param name="types">特定の型の仮引数の形を取得する型システム。</param>
    public static bool MayAccept(ImmutableArray<Parameter> overload, IReadOnlyList<Argument?> arguments, ShaderTypeSystem types)
    {
        if (!AcceptsCount(overload, arguments.Count))
        {
            return false;
        }

        Dictionary<string, int> lengths = new(StringComparer.Ordinal);

        for (int i = 0; i < arguments.Count; i++)
        {
            Parameter parameter = overload[i];

            if (parameter.Kind == ParameterKind.Any || arguments[i] is not { } argument)
            {
                continue;
            }

            if (argument.Shape is not { } shape)
            {
                if (parameter.Kind == ParameterKind.Opaque && (parameter.Type == argument.Type || !(IsSampler(parameter.Type) || IsSampler(argument.Type))))
                {
                    continue;
                }

                return false;
            }

            if (parameter.Kind == ParameterKind.Opaque)
            {
                return false;
            }

            // 1 成分のベクトルと行列は、スカラーとの間で変換できる。
            if (shape.Kind == ShaderNumericKind.Scalar || shape.Rows * shape.Columns == 1)
            {
                continue;
            }

            bool accepted = parameter.Kind switch
            {
                ParameterKind.Vector => shape.Kind == ShaderNumericKind.Vector && Binds(parameter.Lengths[0], shape.Columns),
                ParameterKind.Matrix => shape.Kind == ShaderNumericKind.Matrix && Binds(parameter.Lengths[0], shape.Rows) && Binds(parameter.Lengths[1], shape.Columns),
                ParameterKind.Concrete => !types.TryDescribeNumeric(parameter.Type, out ShaderNumericShape target) || types.IsConvertible(shape, target, exact: false),
                _ => false,
            };

            if (!accepted)
            {
                return false;
            }
        }

        return true;

        static bool IsSampler(string? type) => type is "SamplerState" or "SamplerComparisonState";

        bool Binds(string length, int value)
        {
            if (int.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out int fixedLength))
            {
                return fixedLength == value;
            }

            return lengths.TryAdd(length, value) || lengths[length] == value;
        }
    }

    private static FrozenDictionary<string, ImmutableArray<ImmutableArray<Parameter>>> Load(string resource)
    {
        Dictionary<string, List<ImmutableArray<Parameter>>> functions = new(StringComparer.Ordinal);
        HashSet<string> unknown = new(StringComparer.Ordinal);

        using Stream stream = typeof(SlangFunctionSignatures).Assembly.GetManifestResourceStream(resource)
                              ?? throw new InvalidOperationException($"埋め込みのリソース {resource} がありません。");
        using StreamReader reader = new(stream);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#' || line.Split('\t') is not [var name, var parameters])
            {
                continue;
            }

            if (parameters == "?")
            {
                unknown.Add(name);
                continue;
            }

            if (!functions.TryGetValue(name, out List<ImmutableArray<Parameter>>? overloads))
            {
                functions[name] = overloads = [];
            }

            overloads.Add([.. parameters.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(Parse)]);
        }

        foreach (string name in unknown)
        {
            functions[name] = [];
        }

        return functions.ToFrozenDictionary(f => f.Key, f => f.Value.ToImmutableArray(), StringComparer.Ordinal);
    }

    private static Parameter Parse(string text)
    {
        bool hasDefault = text.EndsWith('=');
        string form = text.TrimStart('&').TrimEnd('=');
        string inner = form.IndexOf('<', StringComparison.Ordinal) is > 0 and var open ? form[(open + 1)..^1] : string.Empty;

        return form[0] switch
        {
            'S' => new(ParameterKind.Scalar, [], null, hasDefault),
            'V' => new(ParameterKind.Vector, [inner], null, hasDefault),
            'M' => new(ParameterKind.Matrix, [.. inner.Split(',')], null, hasDefault),
            'C' => new(ParameterKind.Concrete, [], inner, hasDefault),
            'X' => new(ParameterKind.Opaque, [], inner, hasDefault),
            _ => new(ParameterKind.Any, [], null, hasDefault),
        };
    }

    /// <summary>仮引数。</summary>
    /// <param name="Kind">種類。</param>
    /// <param name="Lengths">ベクトルの成分の数か、行列の行と列の数。数か、型の仮引数の名前。</param>
    /// <param name="Type"><see cref="ParameterKind.Concrete"/> と <see cref="ParameterKind.Opaque"/> の型。</param>
    /// <param name="HasDefault">既定値を持つか。</param>
    internal readonly record struct Parameter(ParameterKind Kind, ImmutableArray<string> Lengths, string? Type, bool HasDefault);

    /// <summary>引数。</summary>
    /// <param name="Type">型の名前。</param>
    /// <param name="Shape">数値の形。構造体・テクスチャ・文字列など、数値でない値は <see langword="null"/>。</param>
    internal readonly record struct Argument(string Type, ShaderNumericShape? Shape);
}
