using System.Collections.Immutable;

namespace Shaderlyn.Godot;

// Godot のレンダラー (プロジェクトの設定 rendering/renderer/rendering_method)。
// シェーダーのコンパイラ (Godot 4.7.2 の ShaderLanguage と ShaderPreprocessor) は、次のものをレンダラーで変える。
// プリプロセッサの CURRENT_RENDERER の値
// Compatibility (is_low_end) では high-end の組み込み関数 (textureGather など) を使えない
// hint_normal_roughness_texture は Forward+ でだけ使える
// varying の数の上限。Forward+ と Mobile は、組み込みの varying の分だけ利用者の varying の番号をずらす (GodotRenderers.BaseVaryingIndex)
internal enum GodotRenderer
{
    // Forward+ (forward_plus)。Godot の既定。
    ForwardPlus,

    // Mobile (mobile)。
    Mobile,

    // Compatibility (gl_compatibility)。OpenGL で描画する。
    Compatibility,
}

// GodotRenderer の値ごとの性質。
internal static class GodotRenderers
{
    // varying の数の上限 (get_maximum_shader_varyings)。
    // 本来は GPU で決まる。Vulkan と OpenGL は頂点の出力とフラグメントの入力の成分の数の小さい方を 4 で割ったもの、D3D12 は 32、Metal は 31。
    // デスクトップの GPU では Vulkan・D3D12・OpenGL のどれも 32 になる (Godot 4.7.2 で確かめた) ので、32 とする。
    // 上限の小さい GPU (Metal・携帯機器) では、Godot だけが誤りにすることがある。
    public const int MaxVaryings = 32;

    // 設定の名前 (forward_plus など) からレンダラーを読む。
    // name は設定の名前。
    // renderer は読んだレンダラー。
    // 知っている名前なら true。
    public static bool TryParse(string? name, out GodotRenderer renderer)
    {
        switch (name)
        {
            case "forward_plus":
                renderer = GodotRenderer.ForwardPlus;
                return true;

            case "mobile":
                renderer = GodotRenderer.Mobile;
                return true;

            case "gl_compatibility":
                renderer = GodotRenderer.Compatibility;
                return true;

            default:
                renderer = GodotRenderer.ForwardPlus;
                return false;
        }
    }

    // Godot のエディターでの名前。
    // renderer はレンダラー。
    // Forward+ / Mobile / Compatibility。
    public static string DisplayName(this GodotRenderer renderer) => renderer switch
    {
        GodotRenderer.Mobile => "Mobile",
        GodotRenderer.Compatibility => "Compatibility",
        _ => "Forward+",
    };

    // high-end の組み込み関数を使えないレンダラーか (RenderingServer::is_low_end)。
    // renderer はレンダラー。
    // Compatibility なら true。
    public static bool IsLowEnd(this GodotRenderer renderer) => renderer == GodotRenderer.Compatibility;

    // 利用者の varying の最初の番号 (base_varying_index)。組み込みの varying が前の番号を使う。
    // renderer はレンダラー。
    // shaderType はシェーダーの種類。
    // Forward+ と Mobile の spatial は 15、canvas_item は 9。そのほかは 0。
    public static int BaseVaryingIndex(this GodotRenderer renderer, string? shaderType) => (renderer, shaderType) switch
    {
        (GodotRenderer.ForwardPlus or GodotRenderer.Mobile, "spatial") => 15,
        (GodotRenderer.ForwardPlus or GodotRenderer.Mobile, "canvas_item") => 9,
        _ => 0,
    };

    // Godot のプリプロセッサが定義するマクロ (CURRENT_RENDERER と、それと比べる RENDERER_*)。
    // renderer はレンダラー。
    // マクロの名前と値。
    public static ImmutableDictionary<string, string> CreateBuiltinMacros(this GodotRenderer renderer)
        => ImmutableDictionary.CreateRange(StringComparer.Ordinal,
        [
            new KeyValuePair<string, string>("CURRENT_RENDERER", renderer switch
            {
                GodotRenderer.Compatibility => "0",
                GodotRenderer.Mobile => "1",
                _ => "2",
            }),
            new KeyValuePair<string, string>("RENDERER_COMPATIBILITY", "0"),
            new KeyValuePair<string, string>("RENDERER_MOBILE", "1"),
            new KeyValuePair<string, string>("RENDERER_FORWARD_PLUS", "2"),
        ]);
}
