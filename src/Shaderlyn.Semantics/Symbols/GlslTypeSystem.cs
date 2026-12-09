using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Glsl;

namespace Shaderlyn.Semantics.Symbols;

// GLSL の型と組み込み関数 (ShaderTypeSystem)。
// 型の名前と形。
//  vecN / ivecN / uvecN / bvecN / dvecN、matN / matNxM / dmat… と、明示的な幅の算術型 (GL_EXT_shader_explicit_arithmetic_types の f16vec3 など) を読む。
// 行列は、GLSL の matCxR (C 列 R 行) を Rows = C、Columns = R として持つ(ShaderTypeSystem.MultipliesMatricesAlgebraically)。
// サンプラー・テクスチャ・イメージは、次元で分類する (sampler2D と texture2D と image2D は ShaderTypeClass.Texture2D)。
// 暗黙の変換は HLSL よりずっと狭い。 成分の数が違えば変換できない (切り捨ても、スカラーの複製も無い)。要素の型の変換は、言語のバージョンと、有効にした拡張で変わる (GlslConversions。
// glslang と同じ)。ES の 3.10 より前と、デスクトップの 1.10 には暗黙の変換が無い。
// バージョンが分からない木 (取り込まれる断片) は、4.60 ですべての拡張を有効にしたものとして読む (いちばん多くの変換を通す)。
// 組み込みの関数と変数は、glslang から作った表 (GlslBuiltins) を、木のバージョン・プロファイル・ステージで絞って引く。
internal sealed class GlslTypeSystem : ShaderTypeSystem
{
    // スカラーの型の名前。値は、同じ型の別の名前 (float32_t は float) を揃えた名前。
    private static readonly FrozenDictionary<string, string> Scalars = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["bool"] = "bool",
        ["int"] = "int",
        ["uint"] = "uint",
        ["float"] = "float",
        ["double"] = "double",
        ["int8_t"] = "int8_t",
        ["uint8_t"] = "uint8_t",
        ["int16_t"] = "int16_t",
        ["uint16_t"] = "uint16_t",
        ["int32_t"] = "int",
        ["uint32_t"] = "uint",
        ["int64_t"] = "int64_t",
        ["uint64_t"] = "uint64_t",
        ["float16_t"] = "float16_t",
        ["float32_t"] = "float",
        ["float64_t"] = "double",

        // bfloat16 (GL_EXT_bfloat16) と 8 ビットの浮動小数点数 (GL_EXT_float_e5m2 / GL_EXT_float_e4m3 など)
        ["bfloat16_t"] = "bfloat16_t",
        ["floate5m2_t"] = "floate5m2_t",
        ["floate4m3_t"] = "floate4m3_t",
        ["floate2m1_t"] = "floate2m1_t",
        ["floate3m2_t"] = "floate3m2_t",
        ["floate2m3_t"] = "floate2m3_t",
        ["floatue8m0_t"] = "floatue8m0_t",
        ["floatmxint8_t"] = "floatmxint8_t",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // ベクトルの名前の接頭辞 (ivec3 の i) から要素の型。
    private static readonly FrozenDictionary<string, string> VectorPrefixes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [""] = "float",
        ["b"] = "bool",
        ["i"] = "int",
        ["u"] = "uint",
        ["d"] = "double",
        ["i8"] = "int8_t",
        ["u8"] = "uint8_t",
        ["i16"] = "int16_t",
        ["u16"] = "uint16_t",
        ["i32"] = "int",
        ["u32"] = "uint",
        ["i64"] = "int64_t",
        ["u64"] = "uint64_t",
        ["f16"] = "float16_t",
        ["f32"] = "float",
        ["f64"] = "double",
        ["bf16"] = "bfloat16_t",
        ["fe5m2"] = "floate5m2_t",
        ["fe4m3"] = "floate4m3_t",
        ["fe2m1"] = "floate2m1_t",
        ["fe3m2"] = "floate3m2_t",
        ["fe2m3"] = "floate2m3_t",
        ["fue8m0"] = "floatue8m0_t",
        ["fmxint8"] = "floatmxint8_t",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // 行列の名前の接頭辞 (dmat3 の d) から要素の型。
    private static readonly FrozenDictionary<string, string> MatrixPrefixes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [""] = "float",
        ["d"] = "double",
        ["f16"] = "float16_t",
        ["f32"] = "float",
        ["f64"] = "double",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // 要素の型から、ベクトルの名前の接頭辞 (名前を作るときに使う)。
    private static readonly FrozenDictionary<string, string> VectorPrefixOf = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["float"] = "",
        ["bool"] = "b",
        ["int"] = "i",
        ["uint"] = "u",
        ["double"] = "d",
        ["int8_t"] = "i8",
        ["uint8_t"] = "u8",
        ["int16_t"] = "i16",
        ["uint16_t"] = "u16",
        ["int64_t"] = "i64",
        ["uint64_t"] = "u64",
        ["float16_t"] = "f16",
        ["bfloat16_t"] = "bf16",
        ["floate5m2_t"] = "fe5m2",
        ["floate4m3_t"] = "fe4m3",
        ["floate2m1_t"] = "fe2m1",
        ["floate3m2_t"] = "fe3m2",
        ["floate2m3_t"] = "fe2m3",
        ["floatue8m0_t"] = "fue8m0",
        ["floatmxint8_t"] = "fmxint8",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // 要素の型から、行列の名前の接頭辞。
    private static readonly FrozenDictionary<string, string> MatrixPrefixOf = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["float"] = "",
        ["double"] = "d",
        ["float16_t"] = "f16",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // サンプラー・テクスチャ・イメージの次元 (sampler2DArray の 2DArray) から分類。
    private static readonly FrozenDictionary<string, ShaderTypeClass> Dimensions = new Dictionary<string, ShaderTypeClass>(StringComparer.Ordinal)
    {
        ["2D"] = ShaderTypeClass.Texture2D,
        ["2DRect"] = ShaderTypeClass.Texture2D,
        ["2DMS"] = ShaderTypeClass.Texture2D,
        ["2DShadow"] = ShaderTypeClass.Texture2D,
        ["2DRectShadow"] = ShaderTypeClass.Texture2D,
        ["2DArray"] = ShaderTypeClass.Texture2DArray,
        ["2DMSArray"] = ShaderTypeClass.Texture2DArray,
        ["2DArrayShadow"] = ShaderTypeClass.Texture2DArray,
        ["3D"] = ShaderTypeClass.Texture3D,
        ["Cube"] = ShaderTypeClass.TextureCube,
        ["CubeShadow"] = ShaderTypeClass.TextureCube,
        ["CubeArray"] = ShaderTypeClass.TextureCubeArray,
        ["CubeArrayShadow"] = ShaderTypeClass.TextureCubeArray,
        ["Buffer"] = ShaderTypeClass.Buffer,
        ["ExternalOES"] = ShaderTypeClass.Texture2D,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // バージョン・プロファイル・ステージ・数値の機能ごとの型システム。
    private static readonly ConcurrentDictionary<(int? Version, GlslProfile Profile, GlslShaderStage? Stage, GlslNumericFeatures Features, bool? Vulkan, bool OpenGlSpirv), GlslTypeSystem> ByConfiguration = new();

    // 組み込みの表で、どの型にも合う仮引数と、実引数と同じ型の戻り値を表す名前 (nonuniformEXT)。
    private const string AnyType = "*";

    private readonly GlslNumericFeatures _features;
    private readonly int? _version;
    private readonly GlslProfile _profile;
    private readonly GlslShaderStage? _stage;
    private readonly bool? _vulkan;
    private readonly bool _openGlSpirv;
    private GlslBuiltinView? _builtins;

    private GlslTypeSystem(int? version, GlslProfile profile, GlslShaderStage? stage, GlslNumericFeatures features, bool? vulkan, bool openGlSpirv)
    {
        _version = version;
        _profile = profile;
        _stage = stage;
        _vulkan = vulkan;
        _openGlSpirv = openGlSpirv;
        _features = version is null ? GlslNumericFeatures.All : features;
    }

    // 言語のバージョンもステージも分からないときの型システム (4.00 以降の変換、すべての組み込み)。
    public static GlslTypeSystem Instance { get; } = For(null, GlslProfile.Core);

    // 言語のバージョン・プロファイル・ステージの型システムを返す。
    // version はバージョン。分からなければ null。
    // profile はプロファイル。
    // stage はステージ。分からなければ null。
    // features は有効にした拡張で決まる数値の機能。
    // vulkan はVulkan 向けか。分からなければ null (組み込みは Vulkan と OpenGL を合わせる)。
    // openGlSpirv はOpenGL 向けの SPIR-V を作るか (glslang の -G)。
    // 型システム。
    public static GlslTypeSystem For(
        int? version,
        GlslProfile profile,
        GlslShaderStage? stage = null,
        GlslNumericFeatures features = GlslNumericFeatures.None,
        bool? vulkan = null,
        bool openGlSpirv = false)
        => ByConfiguration.GetOrAdd(
            (version, profile, stage, features, vulkan, openGlSpirv),
            static key => new GlslTypeSystem(key.Version, key.Profile, key.Stage, key.Features, key.Vulkan, key.OpenGlSpirv));

    // この構成で使える組み込みの関数と変数。表は初めて使うときに読む。
    internal GlslBuiltinView Builtins => _builtins ??= GlslBuiltins.Instance.For(_version, _profile, _stage, _vulkan, _openGlSpirv);

    // 別のバージョン・プロファイル・ステージにはあるが、この構成には無い組み込み関数の名前か (1.20 の trunc、テッセレーションの評価シェーダーの barrier など)。
    // 表にこの構成が無い (どの組み込み関数も無い) ときは false。
    // この構成に無い組み込み関数なら true。
    internal bool IsUnavailableBuiltinFunction(string name)
        => GlslBuiltins.Instance.Functions.ContainsKey(name)
           && Builtins.GetFunctions(name).IsEmpty
           && !Builtins.FunctionNames.IsEmpty;

    // 別のバージョン・プロファイル・ステージにはあるが、この構成には無い組み込みのブロックのメンバーか (ES の gl_in[i].gl_ClipDistance など)。
    // block はブロックの変数の名前 (gl_in)。
    // member はメンバーの名前。
    // この構成に無いメンバーなら true。
    internal bool IsUnavailableBuiltinMember(string block, string member)
        => GlslBuiltins.Instance.Members.ContainsKey(GlslBuiltins.MemberKey(block, member))
           && Builtins.GetMember(block, member) is null
           && !Builtins.VariableNames.IsEmpty;

    // 別のバージョン・プロファイル・ステージにはあるが、この構成には無い組み込み変数の名前か (ES の gl_ClipDistance など)。
    // この構成に無い組み込み変数なら true。
    internal bool IsUnavailableBuiltinVariable(string name)
        => GlslBuiltins.Instance.Variables.ContainsKey(name)
           && Builtins.GetVariables(name).IsEmpty
           && !Builtins.VariableNames.IsEmpty;

    // 同じバージョンとプロファイルの、別のステージにある組み込み関数の名前か。
    // ステージは、そのバージョンで書けるもの (頂点とフラグメント、ジオメトリは 1.50・ES の 3.10、テッセレーションは 4.00・ES の 3.10、コンピュートは 4.30・ES の 3.10) だけを見る。
    // 表には、そのバージョンで書けないステージの構成 (1.20 のコンピュートなど) もある。
    // 別のステージにあるなら true。
    internal bool IsBuiltinFunctionOfOtherStage(string name) => IsOfOtherStage(view => !view.GetFunctions(name).IsEmpty);

    // 同じバージョンとプロファイルの、別のステージにある組み込み変数の名前か (IsBuiltinFunctionOfOtherStage と同じステージを見る)。
    // 別のステージにあるなら true。
    internal bool IsBuiltinVariableOfOtherStage(string name) => IsOfOtherStage(view => !view.GetVariables(name).IsEmpty);

    // そのバージョンで書ける、別のステージの組み込みに当てはまるものがあるか。
    private bool IsOfOtherStage(Func<GlslBuiltinView, bool> has)
    {
        if (_stage is null || _version is not { } version)
        {
            return false;
        }

        bool es = _profile == GlslProfile.Es;
        (GlslShaderStage Stage, int Desktop, int Es)[] stages =
        [
            (GlslShaderStage.Vertex, 0, 0),
            (GlslShaderStage.Fragment, 0, 0),
            (GlslShaderStage.Geometry, 150, 310),
            (GlslShaderStage.TessellationControl, 400, 310),
            (GlslShaderStage.TessellationEvaluation, 400, 310),
            (GlslShaderStage.Compute, 430, 310),
        ];

        return stages.Any(s => s.Stage != _stage
                               && version >= (es ? s.Es : s.Desktop)
                               && has(GlslBuiltins.Instance.For(_version, _profile, s.Stage, _vulkan, _openGlSpirv)));
    }

    internal override ShaderTypeSystem ForTree(ShaderSyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return tree.Language is GlslLanguageOptions language
            ? For(language.Version, language.Profile, language.Stage, language.NumericFeatures, language.Vulkan, language.IsOpenGlSpirv)
            : this;
    }

    internal override bool MultipliesMatricesAlgebraically => true;

    internal override bool HasLengthMethod => true;

    internal override bool ComparesWholeValues => true;

    internal override bool ConstructorsDropExtraComponents => true;

    public override ImmutableArray<string> ComponentNameSets { get; } = ["xyzw", "rgba", "stpq"];

    public override IReadOnlyCollection<string> FunctionNames => Builtins.FunctionNames;

    // --------------------------------------------------------------------
    // 型の名前と形
    // --------------------------------------------------------------------

    public override ShaderTypeClass Classify(string? typeName)
    {
        if (TryDescribeNumeric(typeName, out ShaderNumericShape shape))
        {
            return shape.Kind switch
            {
                ShaderNumericKind.Scalar => ShaderTypeClass.Scalar,
                ShaderNumericKind.Vector => ShaderTypeClass.Vector,
                _ => ShaderTypeClass.Matrix,
            };
        }

        if (typeName is "sampler" or "samplerShadow")
        {
            return ShaderTypeClass.Sampler;
        }

        // [i|u|f16](sampler|texture|image)<次元>
        string name = typeName ?? string.Empty;

        foreach (string kind in (ReadOnlySpan<string>)["sampler", "texture", "image"])
        {
            int start = name.StartsWith(kind, StringComparison.Ordinal) ? 0
                : name.Length > 1 && name[0] is 'i' or 'u' && name.AsSpan(1).StartsWith(kind, StringComparison.Ordinal) ? 1
                : name.StartsWith("f16", StringComparison.Ordinal) && name.AsSpan(3).StartsWith(kind, StringComparison.Ordinal) ? 3
                : -1;

            if (start >= 0 && Dimensions.TryGetValue(name[(start + kind.Length)..], out ShaderTypeClass dimension))
            {
                return dimension;
            }
        }

        return ShaderTypeClass.Unknown;
    }

    // 構文解析の型の表 (glslang 16.6.0 の文法の型) と同じ。
    public override bool IsBuiltInTypeName(string? name) => name is not null && Glsl.Parsing.GlslKeywords.IsBuiltInType(name);

    public override bool TryDescribeNumeric(string? typeName, out ShaderNumericShape shape)
    {
        shape = default;

        if (string.IsNullOrEmpty(typeName))
        {
            return false;
        }

        if (Scalars.TryGetValue(typeName, out string? scalar))
        {
            shape = new ShaderNumericShape(ShaderNumericKind.Scalar, scalar, 1, 1);
            return true;
        }

        // ivec3 → 接頭辞 i、3 成分。
        int vec = typeName.IndexOf("vec", StringComparison.Ordinal);

        if (vec >= 0
            && typeName.Length == vec + 4
            && typeName[^1] is >= '2' and <= '4'
            && VectorPrefixes.TryGetValue(typeName[..vec], out string? element))
        {
            shape = new ShaderNumericShape(ShaderNumericKind.Vector, element, 1, typeName[^1] - '0');
            return true;
        }

        // mat3 / mat2x4 / dmat3 → C 列 R 行を Rows = C、Columns = R として持つ。
        int mat = typeName.IndexOf("mat", StringComparison.Ordinal);

        if (mat < 0 || !MatrixPrefixes.TryGetValue(typeName[..mat], out string? matrixElement))
        {
            return false;
        }

        ReadOnlySpan<char> size = typeName.AsSpan(mat + 3);

        if (size.Length == 1 && size[0] is >= '2' and <= '4')
        {
            shape = new ShaderNumericShape(ShaderNumericKind.Matrix, matrixElement, size[0] - '0', size[0] - '0');
            return true;
        }

        if (size.Length == 3 && size[0] is >= '2' and <= '4' && size[1] == 'x' && size[2] is >= '2' and <= '4')
        {
            shape = new ShaderNumericShape(ShaderNumericKind.Matrix, matrixElement, size[0] - '0', size[2] - '0');
            return true;
        }

        return false;
    }

    public override string? Compose(ShaderNumericShape shape) => shape.Kind switch
    {
        ShaderNumericKind.Scalar => Scalars.ContainsKey(shape.BaseName) ? shape.BaseName : null,
        ShaderNumericKind.Vector => ComposeNumeric(shape.BaseName, shape.Columns),
        ShaderNumericKind.Matrix when shape.Rows == 1 && shape.Columns == 1 => ComposeNumeric(shape.BaseName, 1),
        ShaderNumericKind.Matrix when MatrixPrefixOf.TryGetValue(shape.BaseName, out string? prefix)
                                      && shape.Rows is >= 2 and <= 4 && shape.Columns is >= 2 and <= 4
            => shape.Rows == shape.Columns ? $"{prefix}mat{shape.Rows}" : $"{prefix}mat{shape.Rows}x{shape.Columns}",
        _ => null,
    };

    public override string? ComposeNumeric(string baseName, int components) => components switch
    {
        1 when Scalars.ContainsKey(baseName) => baseName,
        2 or 3 or 4 when VectorPrefixOf.TryGetValue(baseName, out string? prefix) => $"{prefix}vec{components}",
        _ => null,
    };

    public override bool TryDecomposeNumeric(string? typeName, out string baseName, out int components)
    {
        if (TryDescribeNumeric(typeName, out ShaderNumericShape shape) && shape.Kind != ShaderNumericKind.Matrix)
        {
            baseName = shape.BaseName;
            components = shape.Columns;
            return true;
        }

        baseName = string.Empty;
        components = 0;
        return false;
    }

    // 片方からもう片方へ暗黙に変換できるときだけ答える。できなければ演算は誤りなので、型を主張しない。
    public override string? GetWiderBaseName(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return left;
        }

        return IsBaseConvertible(left, right) ? right
            : IsBaseConvertible(right, left) ? left
            : null;
    }

    // --------------------------------------------------------------------
    // 変換
    // --------------------------------------------------------------------

    public override bool IsConvertible(string? valueType, string? targetType, bool exact = false)
        => valueType != "void"
           && (!TryDescribeNumeric(valueType, out ShaderNumericShape value)
               || !TryDescribeNumeric(targetType, out ShaderNumericShape target)
               || IsConvertible(value, target, exact));

    // 形 (成分の数) が同じで、要素の型が暗黙に変換できるときだけ通す。exact (out / inout) では、書き戻す向きの変換も要るので、どちらかの向きに変換できれば通す。
    public override bool IsConvertible(ShaderNumericShape value, ShaderNumericShape target, bool exact)
    {
        if (value.Kind != target.Kind || value.Rows != target.Rows || value.Columns != target.Columns)
        {
            return false;
        }

        // 行列の暗黙の変換は float から double だけである (int の行列は無い)。
        return IsBaseConvertible(value.BaseName, target.BaseName)
               || (exact && IsBaseConvertible(target.BaseName, value.BaseName));
    }

    // GLSL は成分を減らす変換を誤りにする (IsConvertible(string?, string?, bool) が通さない)。
    public override bool IsTruncating(string? valueType, string? targetType) => false;

    // ES で、その暗黙の変換が GL_EXT_shader_implicit_conversions に頼っているか。
    // 拡張を有効にした位置と無効にした位置で、変換できるかが変わる(型の体系はファイルのどこかで有効にした拡張で決めるので、無効にした後ろの位置は使う側が確かめる)。
    // valueType は値の型。
    // targetType は変換先の型。
    // 拡張が無ければ変換できないなら true。
    internal bool NeedsImplicitConversionsExtension(string? valueType, string? targetType)
        => _profile == GlslProfile.Es && _features.HasFlag(GlslNumericFeatures.ImplicitConversions)
           && TryDescribeNumeric(valueType, out ShaderNumericShape value) && TryDescribeNumeric(targetType, out ShaderNumericShape target)
           && value.Kind == target.Kind && value.Rows == target.Rows && value.Columns == target.Columns
           && !string.Equals(value.BaseName, target.BaseName, StringComparison.Ordinal)
           && !GlslConversions.CanImplicitlyPromote(value.BaseName, target.BaseName, _version ?? 460, es: true, _features & ~GlslNumericFeatures.ImplicitConversions);

    // 要素の型を、別の要素の型へ暗黙に変換できるかを判定する。
    // from は値の要素の型。
    // to は変換先の要素の型。
    // 変換できれば true。
    internal bool IsBaseConvertible(string from, string to)
        => GlslConversions.CanImplicitlyPromote(from, to, _version ?? 460, _version is not null && _profile == GlslProfile.Es, _features);

    // 利用者の関数の呼び出しを、多重定義からどう選ぶか (glslang 16.6.0 の ParseHelper.cpp の findFunction)。
    // バージョンが分からなければ GlslFunctionMatching.Exact (選び方を決めない)。
    internal GlslFunctionMatching FunctionMatching
        => _version switch
        {
            null => GlslFunctionMatching.Exact,
            int v when _profile == GlslProfile.Es
                => v >= 310 && _features.HasFlag(GlslNumericFeatures.ExplicitArithmeticTypes) ? GlslFunctionMatching.ExplicitTypes
                    : v >= 310 && _features.HasFlag(GlslNumericFeatures.ImplicitConversions) ? GlslFunctionMatching.Promotion
                    : GlslFunctionMatching.Exact,
            < 120 => GlslFunctionMatching.Exact,
            < 400 => (_features & (GlslNumericFeatures.GpuShaderFp64 | GlslNumericFeatures.ArbGpuShader5 | GlslNumericFeatures.NvGpuShader5Types)) != 0
                ? GlslFunctionMatching.Best
                : GlslFunctionMatching.Promotion,
            _ => _features.HasFlag(GlslNumericFeatures.ExplicitArithmeticTypes) ? GlslFunctionMatching.ExplicitTypes : GlslFunctionMatching.Best,
        };

    // 実引数の要素の型 from から、to2 への変換が to1 への変換より良いか(glslang の findFunction400 の better)。どちらも変換できるものとして比べる。同じ良さなら false。
    // from は実引数の要素の型。
    // to1 は1 つ目の仮引数の要素の型。
    // to2 は2 つ目の仮引数の要素の型。
    // 良ければ true。
    // 同じ型 (変換しない) がいちばん良い。明示的な幅の算術型の拡張では、次に昇格、次に変換が良い (findFunctionExplicitTypes)。
    // それ以外では、GL_NV_gpu_shader5 の整数を広げる変換の順位、float から double、double より float への変換の順に良い。
    internal bool IsBetterConversion(string from, string to1, string to2)
    {
        if (to2 == from)
        {
            return to1 != from;
        }

        if (to1 == from)
        {
            return false;
        }

        // 明示的な幅の算術型の拡張では、昇格 (int8_t → int、float → double など)、変換の順に良い (glslang の findFunctionExplicitTypes)。
        if (FunctionMatching == GlslFunctionMatching.ExplicitTypes)
        {
            bool promotion1 = IsPromotion(from, to1);
            bool promotion2 = IsPromotion(from, to2);

            if (promotion2)
            {
                return !promotion1;
            }

            return !promotion1 && IsArithmeticConversion(from, to2) && !IsArithmeticConversion(from, to1);
        }

        if (_features.HasFlag(GlslNumericFeatures.NvGpuShader5Types) && NvGpuShader5Conversions.TryGetValue(from, out string[]? destinations))
        {
            foreach (string destination in destinations)
            {
                if (to2 == destination && to1 != destination)
                {
                    return true;
                }

                if (to1 == destination && to2 != destination)
                {
                    return false;
                }
            }
        }

        if (from == "float" && to2 == "double" && to1 != "double")
        {
            return true;
        }

        return to2 == "float" && to1 == "double";
    }

    // 8 ビット・16 ビットより細かい浮動小数点数の型と float16_t (glslang の isFPPromotion / isFPConversion の元)。
    private static readonly FrozenSet<string> SmallFloats = new[]
    {
        "float16_t", "bfloat16_t", "floate5m2_t", "floate4m3_t", "floate2m1_t", "floate3m2_t", "floate2m3_t", "floatmxint8_t",
    }.ToFrozenSet(StringComparer.Ordinal);

    // 昇格か (glslang の isIntegralPromotion / isFPPromotion)。
    private static bool IsPromotion(string from, string to)
        => (to == "int" && from is "int8_t" or "int16_t" or "uint8_t" or "uint16_t")
           || (to == "double" && (from == "float" || SmallFloats.Contains(from)));

    // 昇格でない変換か (glslang の isIntegralConversion / isFPConversion / isFPIntegralConversion)。
    private bool IsArithmeticConversion(string from, string to)
        => (from, to) switch
        {
            ("int", "uint") => _version >= 400,
            ("int" or "uint", "int64_t" or "uint64_t") => true,
            ("int8_t", "uint8_t" or "int16_t" or "uint16_t" or "uint" or "int64_t" or "uint64_t") => true,
            ("uint8_t", "int16_t" or "uint16_t" or "uint" or "int64_t" or "uint64_t") => true,
            ("int16_t", "uint16_t" or "uint" or "int64_t" or "uint64_t") => true,
            ("uint16_t", "uint" or "int64_t" or "uint64_t") => true,
            ("int64_t", "uint64_t") => true,
            (_, "float") when SmallFloats.Contains(from) => true,
            ("int" or "uint", "float" or "double") => true,
            ("int8_t" or "uint8_t" or "int16_t" or "uint16_t", "float16_t" or "float" or "double") => true,
            ("int64_t" or "uint64_t", "double") => true,
            _ => false,
        };

    // GL_NV_gpu_shader5 の、整数を広げる変換の順位 (良い順)。
    private static readonly FrozenDictionary<string, string[]> NvGpuShader5Conversions = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["int8_t"] = ["int", "int64_t"],
        ["int16_t"] = ["int", "int64_t"],
        ["int"] = ["int64_t"],
        ["uint8_t"] = ["uint", "uint64_t"],
        ["uint16_t"] = ["uint", "uint64_t"],
        ["uint"] = ["uint64_t"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // 二項の演算子で、両辺の要素の型をそろえる先を求める (glslang の getConversionDestinationType)。
    // left は左の要素の型。
    // right は右の要素の型。
    // そろえる先の要素の型。そろえられなければ null。
    internal string? GetConversionDestination(string left, string right)
        => GlslConversions.GetConversionDestination(left, right, _version ?? 460, _version is not null && _profile == GlslProfile.Es, _features);

    // 接尾辞は GLSL の書き方で読む (glslang 16.6.0 の字句解析)。u は uint、f は float、lf は double。
    // 明示的な幅の算術型の接尾辞 (hf、l、ul、s、us) と、8 ビットの浮動小数点数の接尾辞 (fe2m1 など) も読む。l と s を両方持つもの (uls) は、glslang と同じく 64 ビットとする。
    internal override string? GetLiteralTypeName(ShaderSyntaxToken token)
    {
        ArgumentNullException.ThrowIfNull(token);

        if (token.Kind != ShaderSyntaxKind.NumericLiteralToken || ShaderLiteral.GetDigits(token).Length == 0)
        {
            return null;
        }

        bool floating = ShaderLiteral.GetKind(token) == ShaderLiteralKind.Floating;
        string suffix = ShaderLiteral.GetSuffix(token);

        return suffix switch
        {
            "fe2m1" => "floate2m1_t",
            "fe3m2" => "floate3m2_t",
            "fe2m3" => "floate2m3_t",
            "fue8m0" => "floatue8m0_t",
            "fmxint8" => "floatmxint8_t",
            _ => suffix.ToLowerInvariant() switch
            {
                "lf" => "double",
                "hf" => "float16_t",
                "f" => "float",
                "ul" or "uls" => "uint64_t",
                "l" => floating ? "double" : "int64_t",
                "us" => "uint16_t",
                "s" => "int16_t",
                "u" => "uint",
                "" => floating ? "float" : "int",
                _ => null,
            },
        };
    }

    // --------------------------------------------------------------------
    // 組み込み
    // --------------------------------------------------------------------

    // 組み込み変数 (gl_FragCoord、gl_MaxDrawBuffers など) を含む。この型システムのステージとバージョンで使えるものだけ。
    public override bool IsKnownConstant(string? name) => name is not null && Builtins.GetVariable(name) is not null;

    public override bool IsKnownFunction(string? name, ShaderSyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return name is not null && !((GlslTypeSystem)ForTree(tree)).Builtins.GetFunctions(name).IsEmpty;
    }

    internal override bool TryGetIntrinsicArity(string name, out IntrinsicArity arity)
    {
        ImmutableArray<GlslBuiltinFunction> overloads = Builtins.GetFunctions(name);
        int[] variadic = [.. overloads.Where(f => f.IsVariadic).Select(f => f.FixedParameterCount)];
        arity = new IntrinsicArity(
            [.. overloads.Where(f => !f.IsVariadic).Select(f => f.Parameters.Length).Distinct().Order()],
            variadic.Length == 0 ? -1 : variadic.Min());
        return !overloads.IsEmpty;
    }

    internal override bool ResolvesIntrinsicsByOverloads => true;

    internal override ResolvedTypeName? GetBuiltinVariable(string name)
    {
        if (Builtins.GetVariable(name) is not { } variable)
        {
            return null;
        }

        // vec4[] / float[32] / block[32]
        int bracket = variable.Type.IndexOf('[', StringComparison.Ordinal);
        return bracket < 0
            ? new ResolvedTypeName(variable.Type, IsArray: false)
            : new ResolvedTypeName(variable.Type[..bracket], IsArray: true, ArrayDimensions: variable.Type.Count(c => c == '['));
    }

    // 引数の数が合う多重定義のうち、実引数の型と同じ仮引数を持つもの、無ければ暗黙に変換できるものを選ぶ (GLSL 4.60 の 6.1 節)。型の分からない実引数はどの仮引数にも合うものとする。
    // 選んだ多重定義の戻り値の型が 1 つに決まるときだけ答える。
    internal override bool TryResolveIntrinsic(string name, ImmutableArray<string?> argumentTypes, out string? resultType)
    {
        resultType = null;
        ImmutableArray<GlslBuiltinFunction> overloads = Builtins.GetFunctions(name);

        if (overloads.IsEmpty)
        {
            return false;
        }

        // 型の引数を取る型 (vector<float16_t, 5>、coopmat<…>) の値を渡すと、戻り値の型は型の引数で決まる。
        // 表には型の引数の無い形 (float length(vector)) しか無いので、型を決めない。
        if (argumentTypes.Any(t => t is not null && Glsl.Parsing.GlslKeywords.ParameterizedTypes.Contains(t)))
        {
            return true;
        }

        GlslBuiltinFunction[] fitting =
            [.. overloads.Where(f => f.IsVariadic ? argumentTypes.Length >= f.FixedParameterCount : f.Parameters.Length == argumentTypes.Length)];
        GlslBuiltinFunction[] exact = [.. fitting.Where(f => Matches(f, exact: true))];
        GlslBuiltinFunction[] chosen = exact.Length > 0 ? exact : [.. fitting.Where(f => Matches(f, exact: false))];
        string?[] results = [.. chosen.Select(ReturnTypeOf).Distinct(StringComparer.Ordinal)];

        resultType = results.Length == 1 ? results[0] : null;
        return true;

        // * (nonuniformEXT) は実引数と同じ型を返す。
        string? ReturnTypeOf(GlslBuiltinFunction function)
            => function.ReturnType == AnyType
                ? function.Parameters.IndexOf(AnyType) is >= 0 and int index ? argumentTypes[index] : null
                : function.ReturnType;

        bool Matches(GlslBuiltinFunction function, bool exact)
        {
            for (int i = 0; i < Math.Min(argumentTypes.Length, function.FixedParameterCount); i++)
            {
                if (argumentTypes[i] is not { } argument)
                {
                    continue;
                }

                string parameter = function.Parameters[i];

                if (parameter == AnyType)
                {
                    continue;
                }

                // 型の引数を取る型 (長いベクトルの vector など) の仮引数は、数の型の実引数には合わない (IsConvertible は数の型でない型を通してしまう)。
                if (Glsl.Parsing.GlslKeywords.ParameterizedTypes.Contains(parameter) && TryDescribeNumeric(argument, out _))
                {
                    return false;
                }

                if (exact ? !SameType(argument, parameter) : !IsConvertible(argument, parameter, function.WritesBack[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    // 2 つの型の名前が同じ型を指すか (mat3 と mat3x3、vec3 と f32vec3)。
    // left は一方の型の名前。
    // right はもう一方の型の名前。
    // 同じ型なら true。
    private bool SameType(string left, string right)
        => string.Equals(left, right, StringComparison.Ordinal)
           || (TryDescribeNumeric(left, out ShaderNumericShape a) && TryDescribeNumeric(right, out ShaderNumericShape b) && a == b);

    public override TextureMethodReturnType GetTextureMethodReturnType(string? name) => TextureMethodReturnType.Unknown;

    // テクスチャを読む組み込み関数 (texture、textureLod、texelFetch など)。
    public override bool IsTextureSamplingFunction(string? name)
        => name is not null
           && (name.StartsWith("texture", StringComparison.Ordinal) || name.StartsWith("texel", StringComparison.Ordinal))
           && !Builtins.GetFunctions(name).IsEmpty;

    public override IntrinsicResultRule GetResultShape(string? name) => IntrinsicResultRule.Unknown;

    public override string? GetFixedBaseType(string? name) => null;

    public override string? GetFixedType(string? name) => null;
}

// 利用者の関数の呼び出しを、多重定義からどう選ぶか (glslang の findFunction の分かれ方)。
internal enum GlslFunctionMatching
{
    // 型がすべて同じ宣言だけを選ぶ (ES、1.20 より前)。
    Exact,

    // 暗黙の変換で合う宣言を選ぶ。2 つ以上合えば誤り (glslang の findFunction120)。
    Promotion,

    // 暗黙の変換で合う宣言から、いちばん良いものを選ぶ (glslang の findFunction400)。
    Best,

    // 明示的な幅の算術型の拡張の規則で選ぶ (glslang の findFunctionExplicitTypes)。
    ExplicitTypes,
}
