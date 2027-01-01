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

    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<ImmutableArray<Parameter>>>> Functions = new(() => Load("Shaderlyn.Semantics.SlangFunctions.txt", glsl: true));

    /// <summary>GLSL の書き方を有効にした場合だけ使用できる多重定義を除いた、関数の表。</summary>
    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<ImmutableArray<Parameter>>>> FunctionsWithoutGlsl = new(() => Load("Shaderlyn.Semantics.SlangFunctions.txt", glsl: false));

    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<ImmutableArray<Parameter>>>> Members = new(() => Load("Shaderlyn.Semantics.SlangMembers.txt", glsl: true));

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
    /// <param name="glsl">GLSL の書き方を有効にした場合だけ使用できる多重定義を含めるか。</param>
    /// <returns>多重定義ごとの仮引数。表に存在しない関数は既定値、形を特定できない多重定義を持つ関数は空。</returns>
    public static ImmutableArray<ImmutableArray<Parameter>> Find(string name, bool glsl = true)
        => (glsl ? Functions : FunctionsWithoutGlsl).Value.GetValueOrDefault(name);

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

        if (!SatisfiesConstraints(overload, arguments))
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
                // 列挙型の値は、基になる整数の型に変換できる。
                if (parameter.Kind == ParameterKind.Concrete && argument.Kind == ArgumentKind.Enumeration)
                {
                    continue;
                }

                if (parameter.Kind == ParameterKind.Opaque && argument.Kind == ArgumentKind.Other && (parameter.Type == argument.Type || !(IsSampler(parameter.Type) || IsSampler(argument.Type))))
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

    /// <summary>引数の型が、型の仮引数の制約を満たし、同じ型の仮引数を使用する引数どうしで 1 つの型に決まるか。</summary>
    /// <remarks>
    /// 整数の値は浮動小数の制約を満たすが、bool だけでは満たさない。浮動小数の値は整数の制約を満たさない (slangc 2026.19 で確認)。
    /// </remarks>
    private static bool IsResource(Argument argument)
        => argument is { Shape: null, Kind: ArgumentKind.Other }
           && (argument.Type is "SamplerState" or "SamplerComparisonState" or "ByteAddressBuffer" or "RWByteAddressBuffer"
               || argument.Type.StartsWith("Texture", StringComparison.Ordinal) || argument.Type.StartsWith("RWTexture", StringComparison.Ordinal)
               || argument.Type.StartsWith("StructuredBuffer", StringComparison.Ordinal) || argument.Type.StartsWith("RWStructuredBuffer", StringComparison.Ordinal));

    private static bool SatisfiesConstraints(ImmutableArray<Parameter> overload, IReadOnlyList<Argument?> arguments)
    {
        foreach (IGrouping<string, int> group in Enumerable.Range(0, arguments.Count).Where(i => overload[i].TypeParameter is not null).GroupBy(i => overload[i].TypeParameter!, StringComparer.Ordinal))
        {
            Argument[] known = [.. group.Select(i => arguments[i]).OfType<Argument>()];
            char constraint = overload[group.First()].Constraint;

            if (constraint == 'I' && known.Any(a => a.Shape is { } shape && IsFloatingPoint(shape))
                || (constraint == 'F' && known.Length == group.Count() && known.All(a => a.Shape is { BaseName: "bool" }))
                || (constraint == 'C' && known.Any(a => a.Kind == ArgumentKind.PlainStruct || IsResource(a))))
            {
                return false;
            }

            if (overload[group.First()].Kind != ParameterKind.Any)
            {
                continue;
            }

            // 型の仮引数そのものを型とする仮引数 (T x, T y)。
            if (known.Any(a => a.Kind == ArgumentKind.PlainStruct) && known.Select(a => a.Type).Distinct(StringComparer.Ordinal).Count() > 1 && known.All(a => a.Kind == ArgumentKind.PlainStruct || a.Shape is not null))
            {
                return false;
            }

            if (known.Where(a => a.Shape is { } shape && shape.Rows * shape.Columns > 1).Select(a => (a.Shape!.Value.Rows, a.Shape.Value.Columns)).Distinct().Count() > 1)
            {
                return false;
            }
        }

        return true;

        static bool IsFloatingPoint(ShaderNumericShape shape) => shape.BaseName.Contains("float", StringComparison.Ordinal) || shape.BaseName is "half" or "double";
    }

    private static FrozenDictionary<string, ImmutableArray<ImmutableArray<Parameter>>> Load(string resource, bool glsl)
    {
        Dictionary<string, List<ImmutableArray<Parameter>>> functions = new(StringComparer.Ordinal);
        HashSet<string> unknown = new(StringComparer.Ordinal);

        using Stream stream = typeof(SlangFunctionSignatures).Assembly.GetManifestResourceStream(resource)
                              ?? throw new InvalidOperationException($"埋め込みのリソース {resource} がありません。");
        using StreamReader reader = new(stream);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#' || line.Split('\t') is not [var name, var parameters, .. var only] || (only is ["glsl"] && !glsl))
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
        char constraint = 'N';
        string? typeParameter = null;

        if (form.Split(':') is [var shape, [var kind], var name])
        {
            (form, constraint, typeParameter) = (shape, kind, name);
        }

        string inner = form.IndexOf('<', StringComparison.Ordinal) is > 0 and var open ? form[(open + 1)..^1] : string.Empty;

        Parameter parameter = form[0] switch
        {
            'S' => new(ParameterKind.Scalar, [], null, hasDefault),
            'V' => new(ParameterKind.Vector, [inner], null, hasDefault),
            'M' => new(ParameterKind.Matrix, [.. inner.Split(',')], null, hasDefault),
            'C' => new(ParameterKind.Concrete, [], inner, hasDefault),
            'X' => new(ParameterKind.Opaque, [], inner, hasDefault),
            _ => new(ParameterKind.Any, [], null, hasDefault),
        };
        return parameter with { Constraint = constraint, TypeParameter = typeParameter, IsOut = text.StartsWith('&') };
    }

    /// <summary>仮引数。</summary>
    /// <param name="Kind">種類。</param>
    /// <param name="Lengths">ベクトルの成分の数か、行列の行と列の数。数か、型の仮引数の名前。</param>
    /// <param name="Type"><see cref="ParameterKind.Concrete"/> と <see cref="ParameterKind.Opaque"/> の型。</param>
    /// <param name="HasDefault">既定値を持つか。</param>
    internal readonly record struct Parameter(ParameterKind Kind, ImmutableArray<string> Lengths, string? Type, bool HasDefault)
    {
        /// <summary>値か成分の型の仮引数の名前。具体的な型の場合は <see langword="null"/>。</summary>
        public string? TypeParameter { get; init; }

        /// <summary>書き込む仮引数 (<c>out</c> と <c>inout</c>) か。</summary>
        public bool IsOut { get; init; }

        /// <summary>型の仮引数の制約の種類 (F 浮動小数、I 整数、A 組み込みの型、C インターフェイス、N 制約が存在しない)。</summary>
        public char Constraint { get; init; }
    }

    /// <summary>数値でない引数の種類。</summary>
    internal enum ArgumentKind
    {
        /// <summary>数値、テクスチャなどの組み込みの型、特定できない構造体。</summary>
        Other,

        /// <summary>列挙型。</summary>
        Enumeration,

        /// <summary>インターフェイスに適合しないことを宣言から特定できる構造体。</summary>
        PlainStruct,

        /// <summary>そのほかの、利用者の構造体。</summary>
        Struct,
    }

    /// <summary>引数。</summary>
    /// <param name="Type">型の名前。</param>
    /// <param name="Shape">数値の形。構造体・テクスチャ・文字列など、数値でない値は <see langword="null"/>。</param>
    /// <param name="Kind">数値でない引数の種類。</param>
    internal readonly record struct Argument(string Type, ShaderNumericShape? Shape, ArgumentKind Kind = ArgumentKind.Other);
}
