using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Unreal.Rules;

/// <summary>Unreal Engine の環境だけのルールの定義。</summary>
/// <remarks>
/// UE0001〜UE0003 は「検査していない」ことを伝えるルールである (<c>CF0101</c> と同じ考え方)。
/// 原因と直し方が Unreal に固有なので、<c>CF0101</c> から分けて別の ID にしている。
/// 分けておくと、直せないもの (<see cref="MaterialGeneratedFilesUnknown"/>) だけを設定で止められる。
/// </remarks>
internal static class UnrealRuleDescriptors
{
    private const string UsageCategory = "Usage";

    /// <summary>C++ から作れる生成ファイルが無いので、宣言の検査を行っていない。</summary>
    public static DiagnosticDescriptor GeneratedFilesMissing { get; } = new(
        id: "UE0001",
        title: "エンジンが生成するファイルが存在しないため、一部の検査を行っていません",
        messageFormat: "宣言が存在しないことを根拠にする検査 (CF0301 / CF0310 など) を行っていません。"
            + "ビルドのときにエンジンが生成するファイル ({0}) の中身が不明なため、宣言の一覧が不完全です。"
            + "--unreal-generate で C++ から作り、設定ファイルの unreal: generated に書くと検査できます。",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Info,
        description: "エンジンは、C++ に書いた uniform buffer の構造体から、シェーダーをコンパイルする直前に "
            + "/Engine/Generated/ の宣言をメモリ上で作ります。ディスクには無いので、そのままでは宣言の一覧が揃わず、"
            + "「宣言が存在しない」ことを根拠にする検査 (CF0301 / CF0310 など) を見送ります。"
            + "--unreal-generate で同じ宣言をエンジンとプロジェクトの C++ から作り、unreal: generated に書くと検査できます。",
        helpLinkUri: DocumentationLinks.For("UE0001"));

    /// <summary>マテリアルのシェーダーが取り込む生成ファイルが無いので、宣言の検査を行っていない。</summary>
    public static DiagnosticDescriptor MaterialGeneratedFilesUnknown { get; } = new(
        id: "UE0002",
        title: "マテリアルのシェーダーが取り込む生成ファイルが存在しないため、一部の検査を行っていません",
        messageFormat: "宣言が存在しないことを根拠にする検査 (CF0301 / CF0310 など) を行っていません。"
            + "マテリアルのシェーダーが取り込む生成ファイル ({0}) が存在しないため、宣言の一覧が不完全です。",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Info,
        description: "Material.ush と VertexFactory.ush は、エンジンがマテリアルと頂点ファクトリごとに作ります。"
            + "ディスクには無いので、これらを取り込むシェーダー (マテリアルのシェーダー) では、"
            + "「宣言が存在しない」ことを根拠にする検査 (CF0301 / CF0310 など) を見送ります。"
            + "--unreal-generate で代わりを作り、unreal: generated に書くと検査できます。",
        helpLinkUri: DocumentationLinks.For("UE0002"));

    /// <summary>登録したシェーダーがどれも、解析するプラットフォームではコンパイルされないので、解析していない。</summary>
    public static DiagnosticDescriptor NotCompiledOnPlatform { get; } = new(
        id: "UE0003",
        title: "このプラットフォームではコンパイルされないシェーダーのため、解析していません",
        messageFormat: "このファイルを解析していません。登録した C++ のクラス ({0}) は、どのパーミュテーションも "
            + "ShouldCompilePermutation が PC の {1} では除きます。",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Info,
        description: "--unreal-generate は、C++ の ShouldCompilePermutation を、設定したシェーダープラットフォーム (既定は PC の Direct3D 12) として解析します。"
            + "ファイルを登録したクラスがどれも、どのパーミュテーションでもコンパイルされないと分かったファイル "
            + "(モバイルだけ、コンソールだけのシェーダーなど) は、エンジンも PC ではコンパイルしません。"
            + "既定の構成で解析すると、実在しない構成の誤りを報告することになるので、解析しません。",
        helpLinkUri: DocumentationLinks.For("UE0003"));

    /// <summary>エンジンに付属する DXC に存在しない関数・定数・名前空間。</summary>
    public static DiagnosticDescriptor MissingBuiltIn { get; } = new(
        id: "UE0004",
        title: "Unreal Engine に付属するコンパイラに存在しない名前です",
        messageFormat: "{0}",
        category: "Correctness",
        defaultSeverity: DiagnosticSeverity.Error,
        description: "Unreal Engine に付属する DXC は、公開されている最新の DXC より古いため、新しい組み込み関数と定数が存在しません。"
            + "vk:: で始まる名前は、Vulkan 向けにコンパイルする場合だけ使用できます。",
        helpLinkUri: DocumentationLinks.For("UE0004"));

    /// <summary>Vulkan 向けのコンパイルで、SPIR-V に変換できない書き方。</summary>
    public static DiagnosticDescriptor UnsupportedInVulkan { get; } = new(
        id: "UE0005",
        title: "Vulkan 向けにコンパイルできない書き方です",
        messageFormat: "{0}",
        category: "Correctness",
        defaultSeverity: DiagnosticSeverity.Error,
        description: "Unreal Engine は、Vulkan 向けのシェーダーを DXC で SPIR-V に変換します。"
            + "Direct3D 12 向けにはコンパイルできても、SPIR-V に変換できない関数と宣言があります。",
        helpLinkUri: DocumentationLinks.For("UE0005"));

    /// <summary>Direct3D 12 の SM6 向けのコンパイルで、エンジンか DXC が異常終了する書き方。</summary>
    public static DiagnosticDescriptor UnsupportedInDirect3D { get; } = new(
        id: "UE0006",
        title: "Direct3D 12 (SM6) 向けにコンパイルできない書き方です",
        messageFormat: "{0}",
        category: "Correctness",
        defaultSeverity: DiagnosticSeverity.Error,
        description: "Unreal Engine は、コンパイルしたシェーダーからリソースの一覧を取得し、1 つの宣言が 1 つのレジスタだけを使用することを確認します。"
            + "リソースの配列を使用すると、この確認に失敗し、シェーダーのコンパイルが異常終了します。"
            + "エンジンに付属する DXC が異常終了する書き方も報告します。",
        helpLinkUri: DocumentationLinks.For("UE0006"));
}
