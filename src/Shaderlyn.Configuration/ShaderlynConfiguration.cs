using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Configuration;

/// <summary>設定ファイルの読み込みで見つかった問題。</summary>
/// <param name="Line">問題のある 0 始まりの行番号。</param>
/// <param name="Message">問題の内容。</param>
internal readonly record struct ConfigurationProblem(int Line, string Message);

/// <summary><c>.shaderlyn.yaml</c> の内容。</summary>
/// <remarks>
/// <para>
/// この型は解析の実行時設定 (<c>AnalyzerOptions</c> や <c>SemanticsOptions</c>) とは別物である。
/// 設定ファイルの書式に対応する入れ物であり、
/// 実行時設定への詰め替えは呼び出し側 (CLI) が行う。
/// </para>
/// <para>
/// この分離により、Core と Semantics は設定ファイルの書式を知らずに済み、
/// テストからは設定ファイルを用意せずに任意の設定を注入できる。
/// </para>
/// </remarks>
internal sealed record ShaderlynConfiguration
{
    /// <summary>設定ファイルの既定の名前。</summary>
    public const string FileName = ".shaderlyn.yaml";

    /// <summary>このツールが理解する設定ファイルのバージョン。</summary>
    /// <remarks>書式を変更する際にこれを上げ、古いバージョンを読んだときに何が変わったかを示せるようにする。</remarks>
    public const int SupportedVersion = 1;

    /// <summary>何も設定されていない状態。</summary>
    public static ShaderlynConfiguration Empty { get; } = new();

    /// <summary>読み込み元のファイルパス。設定ファイルが無い場合は <see langword="null"/>。</summary>
    public string? FilePath { get; init; }

    /// <summary>解析する環境の名前 (<c>environment</c>)。指定が無い場合は <see langword="null"/>。</summary>
    public string? Environment { get; init; }

    /// <summary><c>environment</c> を書いた 0 始まりの行。書かれていなければ 0。</summary>
    /// <remarks>知らない環境の名前を、書いた行に報告するために使う。名前を知っているのは CLI である。</remarks>
    public int EnvironmentLine { get; init; }

    /// <summary>適用するレンダーパイプラインプロファイルの名前 (<c>unity: profile</c>)。指定が無い場合は <see langword="null"/>。</summary>
    /// <remarks>節の外の <c>profile</c> も読む (警告を出す)。両方あれば <c>unity:</c> の節が勝つ。</remarks>
    public string? Profile { get; init; }

    /// <summary>Unity プロジェクトのルート (<c>unity: project</c>)。設定ファイルからの相対で解決済み。</summary>
    public string? UnityProjectPath { get; init; }

    /// <summary>Unity Editor のデータフォルダー (<c>unity: editor</c>)。設定ファイルからの相対で解決済み。</summary>
    public string? UnityEditorPath { get; init; }

    /// <summary><c>--unity-generate</c> で書き出したフォルダー (<c>unity: generated</c>)。設定ファイルからの相対で解決済み。</summary>
    /// <remarks>
    /// プロジェクトの <c>Library/PackageCache</c> と、プロジェクトと同じバージョンの Unity Editor が見つからないとき、代わりにここから読む
    /// (GitHub のホストランナーなど)。見つかれば本物を読む。
    /// </remarks>
    public string? UnityGeneratedDirectory { get; init; }

    /// <summary>
    /// Unity のバージョン (<c>unity: version</c>、<c>6.3</c> / <c>6000.3.0f1</c> / <c>2022.3</c> など)。指定が無い場合は <see langword="null"/>。
    /// </summary>
    /// <remarks>指定が無ければ、プロジェクトの <c>ProjectSettings/ProjectVersion.txt</c> から読む。</remarks>
    public string? UnityVersion { get; init; }

    /// <summary>
    /// シェーダーをコンパイルするグラフィックス API (<c>unity: graphics-apis</c>、<c>dx11</c> / <c>dx12</c> / <c>vulkan</c> など、小文字)。
    /// 指定が無い場合は空。
    /// </summary>
    /// <remarks>指定が無ければ、プロジェクトの <c>ProjectSettings.asset</c> の Windows 向けの API を読む。それも無ければ DX11 と DX12。</remarks>
    public ImmutableArray<string> UnityGraphicsApis { get; init; } = [];

    /// <summary>
    /// プラットフォームごとのグラフィックス API (<c>unity: graphics-apis</c> を <c>android: [vulkan]</c> のように書いた場合)。
    /// キーはプラットフォームの名前 (<c>windows</c> / <c>macos</c> / <c>android</c> / <c>ios</c>)。指定が存在しない場合は空。
    /// </summary>
    /// <remarks>並びで書いた <c>graphics-apis</c> は Windows のもの (<see cref="UnityGraphicsApis"/>)。</remarks>
    public ImmutableDictionary<string, ImmutableArray<string>> UnityPlatformGraphicsApis { get; init; } =
        ImmutableDictionary<string, ImmutableArray<string>>.Empty;

    /// <summary>
    /// シェーダーをビルドするプラットフォーム (<c>unity: platforms</c>、<c>windows</c> / <c>macos</c> / <c>android</c> / <c>ios</c>)。指定が存在しない場合は空。
    /// </summary>
    /// <remarks>指定が存在しなければ、すべてのプラットフォーム。</remarks>
    public ImmutableArray<string> UnityPlatforms { get; init; } = [];

    /// <summary>
    /// Shader Compiler Backend (<c>unity: shader-compiler-backend</c>、Unity 6.6 から)。<c>fxc</c> か <c>dxc</c>。指定が無い場合は <see langword="null"/>。
    /// </summary>
    /// <remarks>指定が無ければ、プロジェクトのビルドプロファイルから読む。<c>dxc</c> は DX11 以外の API を DXC にする。</remarks>
    public string? UnityShaderCompilerBackend { get; init; }

    /// <summary>Unreal のエンジンのフォルダー (<c>unreal: engine</c>)。設定ファイルからの相対で解決済み。</summary>
    public string? UnrealEngineDirectory { get; init; }

    /// <summary>Unreal のプロジェクトのフォルダー (<c>unreal: project</c>)。設定ファイルからの相対で解決済み。</summary>
    public string? UnrealProjectDirectory { get; init; }

    /// <summary>
    /// C++ から作った取り込みのフォルダー (<c>unreal: generated</c>、<c>shaderlyn unreal generate</c> の書き出し先)。
    /// 設定ファイルからの相対で解決済み。
    /// </summary>
    public string? UnrealGeneratedDirectory { get; init; }

    /// <summary>
    /// パーミュテーションと、値の決まらないマクロを、構成を切り替えるシンボルにするか (<c>unreal: permutations</c>)。書いていなければ <see langword="null"/> (しない)。
    /// </summary>
    public bool? UnrealPermutations { get; init; }

    /// <summary>コンパイルするシェーダープラットフォーム (<c>unreal: shader-platform</c>)。<c>PCD3D_SM6</c> と <c>VULKAN_SM6</c> のうち指定したもの。指定が無い場合は空 (<c>PCD3D_SM6</c>)。</summary>
    public ImmutableArray<string> UnrealShaderPlatforms { get; init; } = [];

    /// <summary>最初に指定したシェーダープラットフォーム。指定が無い場合は <see langword="null"/>。</summary>
    public string? UnrealShaderPlatform => UnrealShaderPlatforms.IsEmpty ? null : UnrealShaderPlatforms[0];

    /// <summary>Unreal の仮想パスの割り当て (<c>unreal: virtual-paths</c>)。フォルダーは設定ファイルからの相対で解決済み。</summary>
    public ImmutableDictionary<string, string> UnrealVirtualPaths { get; init; } = ImmutableDictionary<string, string>.Empty;

    /// <summary>コンパイラ (<c>hlsl: compiler</c>)。<c>dxc</c> か <c>fxc</c>。指定が無い場合は <see langword="null"/> (DXC)。</summary>
    /// <remarks>汎用の HLSL 環境と Unreal の環境で使う。FXC のときは <see cref="HlslVersion"/> を使わない。</remarks>
    public string? HlslCompiler { get; init; }

    /// <summary>
    /// HLSL の言語のバージョン (<c>hlsl: version</c>、DXC の <c>-HV</c>)。<c>2016</c> / <c>2017</c> / <c>2018</c> / <c>2021</c>。
    /// 指定が無い場合は <see langword="null"/>。
    /// </summary>
    /// <remarks>汎用の HLSL 環境と Unreal の環境で使う。Unity の環境は Unity が決める (FXC か、DXC の 2018)。</remarks>
    public int? HlslVersion { get; init; }

    /// <summary>16 ビットの型を使うか (<c>hlsl: enable-16bit-types</c>、DXC の <c>-enable-16bit-types</c>)。指定が無い場合は <see langword="null"/>。</summary>
    public bool? HlslEnable16BitTypes { get; init; }

    /// <summary>ペイロードのアクセス修飾子を必須にするか (<c>hlsl: payload-qualifiers</c>)。指定が無い場合は <see langword="null"/>。</summary>
    internal bool? HlslPayloadQualifiers { get; init; }

    /// <summary>ライブラリの、修飾子のない関数を外部へ公開するか (<c>hlsl: default-linkage</c> が <c>external</c>)。指定が無い場合は <see langword="null"/>。</summary>
    internal bool? HlslExternalLinkage { get; init; }

    /// <summary>互換モードでコンパイルするか (<c>hlsl: backwards-compatibility</c>、DXC の <c>-Gec</c> と FXC の <c>/Gec</c>)。指定が無い場合は <see langword="null"/>。</summary>
    public bool? HlslBackwardsCompatibility { get; init; }

    /// <summary>DXC の場所 (<c>hlsl: dxc</c>)。フォルダー・dxc の実行ファイル・dxcompiler のどれか。設定ファイルからの相対で解決済み。</summary>
    /// <remarks><c>--dxc-generate</c> が組み込みのヘッダを取り出す元にする。指定が無ければ PATH の dxc を使う。</remarks>
    internal string? HlslDxcPath { get; init; }

    /// <summary>DXC の組み込みのヘッダを書き出したフォルダー (<c>hlsl: generated</c>、<c>--dxc-generate</c> の書き出し先)。</summary>
    /// <remarks>取り込みを探す場所の最後に加える (DXC は <c>-I</c> の場所で見つからない取り込みを、組み込みのヘッダで解決する)。</remarks>
    internal string? HlslGeneratedDirectory { get; init; }

    /// <summary>
    /// GLSL をコンパイルするコンパイラ (<c>glsl: compiler</c>)。<c>glslang</c> (glslangValidator) か <c>glslc</c> (shaderc)。
    /// 指定が無い場合は <see langword="null"/> で、glslc と同じく <c>GL_GOOGLE_include_directive</c> を最初から有効とする (拡張を書いていない <c>#include</c> を誤りにしない)。
    /// </summary>
    public string? GlslCompiler { get; init; }

    /// <summary>
    /// GLSL をどこ向けにコンパイルするか (<c>glsl: target</c>、glslang の <c>--target-env</c>)。
    /// <c>vulkan</c> (バージョンを決めない)、<c>vulkan1.0</c> ～ <c>vulkan1.4</c>、<c>opengl</c>。
    /// 指定が無い場合は <see langword="null"/> で、どちらにしかない書き方も誤りにしない。
    /// </summary>
    public string? GlslTarget { get; init; }

    /// <summary>
    /// 作る SPIR-V のバージョン (<c>glsl: spirv</c>。<c>1.0</c> ～ <c>1.6</c>)。指定が無い場合は <see langword="null"/> で、<see cref="GlslTarget"/> の Vulkan のバージョンから決める。
    /// <c>opengl</c> に付けると、OpenGL 向けの SPIR-V (glslang の <c>-G</c>) になる。
    /// </summary>
    public string? GlslSpirv { get; init; }

    /// <summary>
    /// 入力と出力の location を、コンパイラが決めるか (<c>glsl: auto-map-locations</c>。glslang の <c>--auto-map-locations</c>、glslc の <c>-fauto-map-locations</c>)。
    /// 決めるなら、SPIR-V を作るときに location を書かなくてよい。
    /// </summary>
    public bool GlslAutoMapLocations { get; init; }

    /// <summary>
    /// uniform と buffer の binding を、コンパイラが決めるか (<c>glsl: auto-map-bindings</c>。glslang の <c>--auto-map-bindings</c>、glslc の <c>-fauto-bind-uniforms</c>)。
    /// 決めるなら、SPIR-V を作るときに binding を書かなくてよい。
    /// </summary>
    public bool GlslAutoMapBindings { get; init; }

    /// <summary>
    /// Godot のプロジェクトのフォルダー (<c>godot: project</c>。<c>project.godot</c> のあるフォルダー)。設定ファイルからの相対で解決済み。
    /// 指定が無ければ、解析するファイルから上へ辿って最初に見つけた <c>project.godot</c> のフォルダーを使う。
    /// </summary>
    public string? GodotProjectPath { get; init; }

    /// <summary>
    /// Godot のレンダラー (<c>godot: renderer</c>。<c>forward_plus</c> / <c>mobile</c> / <c>gl_compatibility</c>)。
    /// 指定が無ければ、<c>project.godot</c> の <c>rendering/renderer/rendering_method</c> (それも無ければ <c>forward_plus</c>) を使う。
    /// </summary>
    public string? GodotRenderer { get; init; }

    /// <summary>
    /// Slang のコンパイル先 (<c>slang: target</c>。<c>spirv</c> / <c>glsl</c> / <c>hlsl</c> / <c>dxil</c> / <c>metal</c> / <c>wgsl</c> / <c>cuda</c> / <c>ptx</c> / <c>cpp</c>。slangc の <c>-target</c>)。
    /// 指定が無ければ、GPU のコンパイル先 (SPIR-V や HLSL) とみなす。
    /// </summary>
    public string? SlangTarget { get; init; }

    /// <summary>Slang の言語のバージョン (<c>slang: version</c>。slangc の <c>-std</c>)。<c>#language</c> を書いたファイルでは、その指定を優先する。</summary>
    public string? SlangVersion { get; init; }

    /// <summary>
    /// Slang の列挙子を、どの列挙型でも型の名前で修飾せずに書けるか (<c>slang: unscoped-enums</c>。slangc の <c>-unscoped-enum</c>)。
    /// 既定は <see langword="false"/> (<c>[UnscopedEnum]</c> を付けた列挙型だけ)。
    /// </summary>
    public bool SlangUnscopedEnums { get; init; }

    /// <summary>
    /// Slang のファイルで、GLSL の関数・型・変数の名前を、<c>import glsl;</c> と <c>#version</c> を書かずに使用できるか
    /// (<c>slang: allow-glsl</c>。slangc の <c>-allow-glsl</c>)。既定は <see langword="false"/>。
    /// </summary>
    public bool SlangAllowGlsl { get; init; }

    /// <summary>
    /// Slang の実験中のモジュール (<c>slang.neural</c>・<c>slang.numerics</c>・<c>slang.functional</c>・<c>experimental.workgraph</c>) を import できるか
    /// (<c>slang: experimental-features</c>。slangc の <c>-experimental-feature</c>)。既定は <see langword="false"/>。
    /// </summary>
    public bool SlangExperimentalFeatures { get; init; }

    /// <summary>
    /// Slang のジェネリックのエントリポイント (<c>void main&lt;T&gt;(…)</c>) を、API で特殊化するものとして通すか (<c>slang: generic-entry-points</c>)。
    /// 既定は <see langword="false"/> (slangc のコマンドラインと同じく、特殊化しないエントリポイントを誤りにする)。
    /// </summary>
    public bool SlangGenericEntryPoints { get; init; }

    /// <summary>Slang のコンパイル先に追加する能力の名前 (<c>slang: capabilities</c>。slangc の <c>-capability</c>)。</summary>
    public ImmutableArray<string> SlangCapabilities { get; init; } = [];

    /// <summary>構成を切り替えるシンボル (<c>symbols:</c> の <c>name</c>)。</summary>
    /// <remarks>Unity の環境では使わない (Unity は <c>#pragma multi_compile</c> から読む)。</remarks>
    public ImmutableArray<ConfiguredSymbol> Symbols { get; init; } = [];

    /// <summary>同時には有効にならないシンボルの組 (<c>symbols:</c> の <c>one-of</c> / <c>at-most-one</c>)。</summary>
    public ImmutableArray<ConfiguredSymbolGroup> SymbolGroups { get; init; } = [];

    /// <summary>コンパイル単位 (<c>units:</c>)。</summary>
    /// <remarks>Unity の環境では使わない (Unity は ShaderLab と <c>#pragma</c> から決める)。</remarks>
    public ImmutableArray<ConfiguredUnit> Units { get; init; } = [];

    /// <summary><c>#include</c> の追加探索パス。設定ファイルからの相対で解決済み。</summary>
    public ImmutableArray<string> IncludePaths { get; init; } = [];

    /// <summary>定義済みとするマクロ。<c>NAME</c> または <c>NAME=VALUE</c> の形。</summary>
    public ImmutableArray<string> Defines { get; init; } = [];

    /// <summary>ルール ID から重要度への上書き。</summary>
    public ImmutableDictionary<string, DiagnosticSeverity> RuleSeverities { get; init; } =
        ImmutableDictionary<string, DiagnosticSeverity>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ルール ID の正規表現と重要度 (<c>rules:</c> の <c>/SL.*/: error</c>)。書いた順。
    /// ID をそのまま書いた <see cref="RuleSeverities"/> が先に効き、複数が当たれば後のものが効く。
    /// </summary>
    public ImmutableArray<RuleSeverityPattern> RuleSeverityPatterns { get; init; } = [];

    /// <summary>ルール ID からオプション名・値への対応。</summary>
    public ImmutableDictionary<string, ImmutableDictionary<string, string>> RuleOptions { get; init; } =
        ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty
            .WithComparers(StringComparer.OrdinalIgnoreCase);

    /// <summary>出力に出す指摘の最低の重要度 (<c>report: min-severity</c>)。</summary>
    /// <remarks>
    /// キーは出力形式の名前 (<c>text</c> / <c>json</c> / <c>sarif</c> / <c>github</c>)。
    /// すべての形式に同じ値を書いたときは、空文字のキーに置く。
    /// </remarks>
    public ImmutableDictionary<string, DiagnosticSeverity> ReportMinSeverities { get; init; } =
        ImmutableDictionary<string, DiagnosticSeverity>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ヘッダの中の指摘に、どのシェーダーから取り込んだかの経路をどこまで出すか (<c>report: include-trace</c>)。
    /// <c>none</c> / <c>first</c> / <c>all</c>。書いていなければ <see langword="null"/>。
    /// </summary>
    public string? ReportIncludeTrace { get; init; }

    /// <summary>読み込みで見つかった問題。</summary>
    /// <remarks>
    /// 問題があっても読み込みは失敗させない。
    /// 設定ファイルの些細な誤記で解析全体が動かなくなるより、
    /// 読めた範囲で解析を続けたほうがよい。
    /// ただし問題自体は必ず報告する。何も伝えずに無視すると
    /// 「設定したつもりで効いていない」状態に気づけない。
    /// </remarks>
    public ImmutableArray<ConfigurationProblem> Problems { get; init; } = [];
}
