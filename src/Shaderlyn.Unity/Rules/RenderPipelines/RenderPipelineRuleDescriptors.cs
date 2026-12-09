using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Unity.Profiles;
using Shaderlyn.Rules;

namespace Shaderlyn.Unity.Rules;

// レンダーパイプライン固有のルールの定義。
// ID の接頭辞は URP だが、規約自体は SRP (URP と HDRP) に共通のものが多い。どのパイプラインで有効にするかは IRenderPipelineProfile が決める。
// これらのルールは、プロファイルの指定だけでは有効にならない。対象のシェーダー自身が SRP のヘッダを取り込んでいることを確認してから適用する。
// Built-in 時代のシェーダーが混在しているプロジェクトで、それらに SRP の規約を当てはめるのは誤りだからである。
internal static class RenderPipelineRuleDescriptors
{
    private const string CorrectnessCategory = "Correctness";
    private const string PerformanceCategory = "Performance";
    private const string UsageCategory = "Usage";

    // プロパティがマテリアル定数バッファに含まれていない。
    // SRP Batcher は「マテリアルごとの値がすべて 1 つの定数バッファに収まっている」ことを前提に描画呼び出しをまとめる。1 つでも外れていると、そのシェーダーはバッチの対象から外れる。
    // エラーにはならず、ただ遅くなる。
    public static DiagnosticDescriptor SrpBatcherIncompatible { get; } = new(
        id: "URP0001",
        title: "プロパティがマテリアル定数バッファに含まれていません",
        messageFormat: "プロパティ '{0}' が '{1}' に含まれていません。SRP Batcher が無効になります。",
        category: PerformanceCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "SRP Batcher は、マテリアルごとの値がすべて所定の定数バッファへ"
            + "収められていることを前提に描画呼び出しをまとめます。"
            + "Properties に宣言された値が 1 つでもバッファの外にあると、"
            + "そのシェーダーはバッチの対象から外れます。"
            + "コンパイルは通り、描画結果も変わらないため、"
            + "プロファイラで描画呼び出し数を見るまで気づけません。",
        helpLinkUri: DocumentationLinks.For("URP0001"));

    // マテリアル定数バッファにテクスチャやサンプラが含まれている。
    // 既定は情報である。
    //  コンパイラはテクスチャとサンプラを定数バッファの外へ出し、SRP Batcher との互換も変わらない(Unity 2022.3〜6.6 の URP で、FXC と DXC、D3D11 / D3D12 / Vulkan / Metal / OpenGL で確かめた)。
    // Unity 2022.3 の DXC は、Metal 向けのコンパイルでエラーになる (SPIR-V に変換するところで落ちる)。
    // そのコンパイル先があるときだけエラーにする (Shaderlyn.Unity.Rules.SrpBatcherAnalyzer)。
    public static DiagnosticDescriptor TextureInConstantBuffer { get; } = new(
        id: "URP0002",
        title: "定数バッファにテクスチャまたはサンプラが含まれています",
        messageFormat: "'{1}' に含まれる '{0}' はテクスチャまたはサンプラです。{2}定数バッファの外で宣言してください。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Info,
        description: "定数バッファに書いたテクスチャとサンプラは、コンパイラが定数バッファの外へ出します。"
            + "ほとんどの場合は動作も SRP Batcher との互換も変わりませんが、"
            + "Unity 2022.3 の DXC は Metal 向けのコンパイルでエラーになります。"
            + "テクスチャの宣言は CBUFFER_START / CBUFFER_END の外に置き、"
            + "スケールとオフセット (_ST) だけをバッファへ入れてください。",
        helpLinkUri: DocumentationLinks.For("URP0002"));

    // そのパイプラインで使うべきでない API の使用。
    // マクロ展開前のコードに対して検査する。UNITY_MATRIX_MVP のようにマクロ自体を対象にしたい場合、展開後のトークン列にはその名前が残っていない。
    public static DiagnosticDescriptor ObsoleteApi { get; } = new(
        id: "URP0003",
        title: "このレンダーパイプラインで推奨されない API を使用しています",
        messageFormat: "'{0}' は {1} では推奨されません。代わりに {2} を使用してください。",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "Built-in レンダーパイプライン向けの API を SRP のシェーダーで使用しています。"
            + "多くは互換のために残されているだけで、SRP Batcher やインスタンシングと"
            + "組み合わせたときに正しく動かないことがあります。"
            + "このルールは、対象のシェーダーが実際に SRP のヘッダを取り込んでいる場合にのみ適用されます。",
        helpLinkUri: DocumentationLinks.For("URP0003"));
}
