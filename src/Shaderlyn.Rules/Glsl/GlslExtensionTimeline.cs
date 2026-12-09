using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Rules.Glsl;

// 拡張の振る舞い (#extension name : behavior)。
internal enum GlslExtensionBehavior
{
    // 書いていないか disable。
    Disable,

    // warn。使えるが、使うと警告する。
    Warn,

    // enable。
    Enable,

    // require。
    Require,
}

// ファイルの中の位置ごとの、拡張の振る舞い。glslang 16.6.0 の Versions.cpp の updateExtensionBehavior を移したもの。
// #extension は書いた位置より後ろのコードにだけ効く。プリプロセッサが覚えた指令の位置 (RecordedDirective.OutputIndex) と、構文木のトークンの、展開した出力の中の位置を比べる。
// 1 つの拡張を有効にすると、ほかの拡張も有効になることがある (GL_KHR_shader_subgroup_arithmetic は GL_KHR_shader_subgroup_basic も)。
// glslang と同じに広げる。all は、それまでに名前の出た拡張すべてに効く (enable と require は誤り)。
internal sealed class GlslExtensionTimeline
{
    // 有効にすると、一緒に同じ振る舞いになる拡張 (glslang の updateExtensionBehavior)。
    private static readonly FrozenDictionary<string, string[]> Implied = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["GL_ANDROID_extension_pack_es31a"] =
        [
            "GL_KHR_blend_equation_advanced", "GL_OES_sample_variables", "GL_OES_shader_image_atomic",
            "GL_OES_shader_multisample_interpolation", "GL_OES_texture_storage_multisample_2d_array", "GL_EXT_geometry_shader",
            "GL_EXT_gpu_shader5", "GL_EXT_primitive_bounding_box", "GL_EXT_shader_io_blocks", "GL_EXT_tessellation_shader",
            "GL_EXT_texture_buffer", "GL_EXT_texture_cube_map_array",
        ],
        ["GL_EXT_geometry_shader"] = ["GL_EXT_shader_io_blocks"],
        ["GL_OES_geometry_shader"] = ["GL_OES_shader_io_blocks"],
        ["GL_EXT_tessellation_shader"] = ["GL_EXT_shader_io_blocks"],
        ["GL_OES_tessellation_shader"] = ["GL_OES_shader_io_blocks"],
        ["GL_GOOGLE_include_directive"] = ["GL_GOOGLE_cpp_style_line_directive"],
        ["GL_ARB_shading_language_include"] = ["GL_GOOGLE_cpp_style_line_directive"],
        ["GL_KHR_shader_subgroup_vote"] = ["GL_KHR_shader_subgroup_basic"],
        ["GL_KHR_shader_subgroup_arithmetic"] = ["GL_KHR_shader_subgroup_basic"],
        ["GL_KHR_shader_subgroup_ballot"] = ["GL_KHR_shader_subgroup_basic"],
        ["GL_KHR_shader_subgroup_shuffle"] = ["GL_KHR_shader_subgroup_basic"],
        ["GL_KHR_shader_subgroup_shuffle_relative"] = ["GL_KHR_shader_subgroup_basic"],
        ["GL_KHR_shader_subgroup_clustered"] = ["GL_KHR_shader_subgroup_basic"],
        ["GL_KHR_shader_subgroup_quad"] = ["GL_KHR_shader_subgroup_basic"],
        ["GL_NV_shader_subgroup_partitioned"] = ["GL_KHR_shader_subgroup_basic"],
        ["GL_EXT_buffer_reference2"] = ["GL_EXT_buffer_reference"],
        ["GL_EXT_buffer_reference_uvec2"] = ["GL_EXT_buffer_reference"],
        ["GL_NV_integer_cooperative_matrix"] = ["GL_NV_cooperative_matrix"],
        ["GL_NV_cooperative_matrix2"] = ["GL_KHR_cooperative_matrix"],
        ["GL_EXT_shader_subgroup_extended_types_int8"] = ["GL_EXT_shader_explicit_arithmetic_types_int8"],
        ["GL_EXT_shader_subgroup_extended_types_int16"] = ["GL_EXT_shader_explicit_arithmetic_types_int16"],
        ["GL_EXT_shader_subgroup_extended_types_int64"] = ["GL_EXT_shader_explicit_arithmetic_types_int64"],
        ["GL_EXT_shader_subgroup_extended_types_float16"] = ["GL_EXT_shader_explicit_arithmetic_types_float16"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // #extension all : warn で決まる、名前の出ていない拡張の振る舞いを置く鍵。
    private const string AllExtensions = "*";

    // 展開した出力のトークンから、出力の中の位置。
    private readonly Dictionary<ShaderSyntaxToken, int> _tokenIndex;

    // 指令ごとの、その指令の後の振る舞い。出力の中の位置の順。
    private readonly ImmutableArray<(int OutputIndex, FrozenDictionary<string, GlslExtensionBehavior> State)> _states;

    // 指令ごとの、指令の名前のトークンとその指令の後の振る舞い。_states と同じ順。
    private readonly ImmutableArray<(ShaderSyntaxToken Directive, FrozenDictionary<string, GlslExtensionBehavior> State)> _directives;

    // 指令ごとの、PreprocessResult.RecordedDirectives の中の順番。_states と同じ順。
    private readonly ImmutableArray<int> _order;

    // 展開した木から作る。
    // tree はGLSL の木。
    public GlslExtensionTimeline(ShaderSyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);

        ImmutableArray<ShaderSyntaxToken> tokens = tree.PreprocessResult.Tokens;
        _tokenIndex = new Dictionary<ShaderSyntaxToken, int>(tokens.Length, ReferenceEqualityComparer.Instance);

        for (int i = 0; i < tokens.Length; i++)
        {
            _tokenIndex.TryAdd(tokens[i], i);
        }

        Dictionary<string, GlslExtensionBehavior> current = new(StringComparer.Ordinal);
        ImmutableArray<(int, FrozenDictionary<string, GlslExtensionBehavior>)>.Builder states = ImmutableArray.CreateBuilder<(int, FrozenDictionary<string, GlslExtensionBehavior>)>();
        ImmutableArray<(ShaderSyntaxToken, FrozenDictionary<string, GlslExtensionBehavior>)>.Builder directives =
            ImmutableArray.CreateBuilder<(ShaderSyntaxToken, FrozenDictionary<string, GlslExtensionBehavior>)>();

        ImmutableArray<int>.Builder order = ImmutableArray.CreateBuilder<int>();
        ImmutableArray<RecordedDirective> recorded = tree.PreprocessResult.RecordedDirectives;

        for (int i = 0; i < recorded.Length; i++)
        {
            RecordedDirective directive = recorded[i];

            if (directive.Directive.Text != "extension" || ReadExtension(directive) is not { } extension)
            {
                continue;
            }

            Apply(current, extension.Name, extension.Behavior);
            FrozenDictionary<string, GlslExtensionBehavior> after = current.ToFrozenDictionary(StringComparer.Ordinal);
            states.Add((directive.OutputIndex, after));
            directives.Add((directive.Directive, after));
            order.Add(i);
        }

        _states = states.ToImmutable();
        _directives = directives.ToImmutable();
        _order = order.ToImmutable();
    }

    // トークンの時点での、拡張の振る舞いを返す。
    // extension は拡張の名前。
    // at は位置のトークン。展開した出力に無いトークンのうち、書かれたとおりのトークン (指令の行のトークンなど) は、同じファイルの指令と書いた位置で比べる。
    // それ以外 (欠けたトークンなど) は、ファイルの終わりの時点とする。
    // 振る舞い。
    public GlslExtensionBehavior GetBehavior(string extension, ShaderSyntaxToken? at)
    {
        FrozenDictionary<string, GlslExtensionBehavior>? state = null;

        if (at is not null && !_tokenIndex.ContainsKey(at) && !at.IsMissing && _directives.Any(d => ReferenceEquals(d.Directive.Source, at.Source)))
        {
            foreach ((ShaderSyntaxToken directive, FrozenDictionary<string, GlslExtensionBehavior> after) in _directives)
            {
                if (ReferenceEquals(directive.Source, at.Source) && directive.Span.Start < at.Span.Start)
                {
                    state = after;
                }
            }

            return Lookup(state, extension);
        }

        int index = at is not null && _tokenIndex.TryGetValue(at, out int found) ? found : int.MaxValue;

        // 位置より前の、最後の指令の後の振る舞い。指令の数は少ないので、前から見る。
        foreach ((int outputIndex, FrozenDictionary<string, GlslExtensionBehavior> after) in _states)
        {
            if (outputIndex > index)
            {
                break;
            }

            state = after;
        }

        return Lookup(state, extension);
    }

    // 指令の後の振る舞いから、拡張 1 つの振る舞いを引く。
    private static GlslExtensionBehavior Lookup(FrozenDictionary<string, GlslExtensionBehavior>? state, string extension)
        => state is null ? GlslExtensionBehavior.Disable
            : state.TryGetValue(extension, out GlslExtensionBehavior behavior) ? behavior
            : state.GetValueOrDefault(AllExtensions, GlslExtensionBehavior.Disable);

    // トークンの時点で、拡張を有効にしているか (enable / require / warn。glslang の extensionTurnedOn)。
    // extension は拡張の名前。
    // at は位置のトークン。
    // 有効なら true。
    public bool IsOn(string extension, ShaderSyntaxToken? at) => GetBehavior(extension, at) != GlslExtensionBehavior.Disable;

    // 指令の時点で、拡張を有効にしているか (#include など)。プリプロセッサが指令を覚えた順で比較する。
    // extension は拡張の名前。
    // directiveIndex は指令の、PreprocessResult.RecordedDirectives の中の順番。
    // onByDefault は#extension で名前を出していない (all も書いていない) 間は、有効とするか。
    // glslc がファイルの最初で GL_GOOGLE_include_directive を有効にするのを表す。
    // 有効なら true。
    // 取り込んだファイルがトークンを出力しない (#define だけ) と、#include とその後ろの #extension の出力の位置が同じになる。そのため、出力の位置ではなく覚えた順で比較する。
    public bool IsOnBefore(string extension, int directiveIndex, bool onByDefault = false)
    {
        FrozenDictionary<string, GlslExtensionBehavior>? state = null;

        for (int i = 0; i < _order.Length && _order[i] < directiveIndex; i++)
        {
            state = _states[i].State;
        }

        if (onByDefault && (state is null || (!state.ContainsKey(extension) && !state.ContainsKey(AllExtensions))))
        {
            return true;
        }

        return Lookup(state, extension) != GlslExtensionBehavior.Disable;
    }

    // #extension の行から、名前と振る舞いを読む。
    // directive は指令。
    // 名前と振る舞い。形が違えば null。
    public static (string Name, GlslExtensionBehavior Behavior)? ReadExtension(RecordedDirective directive)
    {
        if (directive.Tokens is not [{ Kind: ShaderSyntaxKind.IdentifierToken } name, { Kind: ShaderSyntaxKind.ColonToken }, { } behavior])
        {
            return null;
        }

        GlslExtensionBehavior? parsed = behavior.Text switch
        {
            "require" => GlslExtensionBehavior.Require,
            "enable" => GlslExtensionBehavior.Enable,
            "warn" => GlslExtensionBehavior.Warn,
            "disable" => GlslExtensionBehavior.Disable,
            _ => null,
        };

        return parsed is { } value ? (name.Text, value) : null;
    }

    // 振る舞いを書き換える。一緒に変わる拡張も書き換える。
    private static void Apply(Dictionary<string, GlslExtensionBehavior> state, string name, GlslExtensionBehavior behavior)
    {
        if (name == "all")
        {
            // enable と require は誤り (GL0003 が伝える)。warn と disable は、glslang が知っている拡張すべてに効く。
            if (behavior is GlslExtensionBehavior.Warn or GlslExtensionBehavior.Disable)
            {
                foreach (string known in state.Keys.ToList())
                {
                    state[known] = behavior;
                }

                state[AllExtensions] = behavior;
            }

            return;
        }

        state[name] = behavior;

        if (Implied.TryGetValue(name, out string[]? implied))
        {
            foreach (string other in implied)
            {
                Apply(state, other, behavior);
            }
        }
    }
}
