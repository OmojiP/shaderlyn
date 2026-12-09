using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Configuration;

// 設定ファイルの読み込みで見つかった問題。
// Line は問題のある 0 始まりの行番号。
// Message は問題の内容。
internal readonly record struct ConfigurationProblem(int Line, string Message);

// .shaderlyn.yaml の内容。
// この型は解析の実行時設定 (AnalyzerOptions や SemanticsOptions) とは別物である。設定ファイルの書式に対応する入れ物であり、実行時設定への詰め替えは呼び出し側 (CLI) が行う。
// この分離により、Core と Semantics は設定ファイルの書式を知らずに済み、テストからは設定ファイルを用意せずに任意の設定を注入できる。
internal sealed record ShaderlynConfiguration
{
    // 設定ファイルの既定の名前。
    public const string FileName = ".shaderlyn.yaml";

    // このツールが理解する設定ファイルのバージョン。
    // 書式を変更する際にこれを上げ、古いバージョンを読んだときに何が変わったかを示せるようにする。
    public const int SupportedVersion = 1;

    // 何も設定されていない状態。
    public static ShaderlynConfiguration Empty { get; } = new();

    // 読み込み元のファイルパス。設定ファイルが無い場合は null。
    public string? FilePath { get; init; }

    // 解析する環境の名前 (environment)。指定が無い場合は null。
    public string? Environment { get; init; }

    // environment を書いた 0 始まりの行。書かれていなければ 0。
    // 知らない環境の名前を、書いた行に報告するために使う。名前を知っているのは CLI である。
    public int EnvironmentLine { get; init; }

    // 適用するレンダーパイプラインプロファイルの名前 (unity: profile)。指定が無い場合は null。
    // 節の外の profile も読む (警告を出す)。両方あれば unity: の節が勝つ。
    public string? Profile { get; init; }

    // Unity プロジェクトのルート (unity: project)。設定ファイルからの相対で解決済み。
    public string? UnityProjectPath { get; init; }

    // Unity Editor のデータフォルダー (unity: editor)。設定ファイルからの相対で解決済み。
    public string? UnityEditorPath { get; init; }

    // --unity-generate で書き出したフォルダー (unity: generated)。設定ファイルからの相対で解決済み。
    // プロジェクトの Library/PackageCache と、プロジェクトと同じバージョンの Unity Editor が見つからないとき、代わりにここから読む(GitHub のホストランナーなど)。
    // 見つかれば本物を読む。
    public string? UnityGeneratedDirectory { get; init; }

    // Unity のバージョン (unity: version、6.3 / 6000.3.0f1 / 2022.3 など)。指定が無い場合は null。
    // 指定が無ければ、プロジェクトの ProjectSettings/ProjectVersion.txt から読む。
    public string? UnityVersion { get; init; }

    // シェーダーをコンパイルするグラフィックス API (unity: graphics-apis、dx11 / dx12 / vulkan など、小文字)。指定が無い場合は空。
    // 指定が無ければ、プロジェクトの ProjectSettings.asset の Windows 向けの API を読む。それも無ければ DX11 と DX12。
    public ImmutableArray<string> UnityGraphicsApis { get; init; } = [];

    // Shader Compiler Backend (unity: shader-compiler-backend、Unity 6.6 から)。fxc か dxc。指定が無い場合は null。
    // 指定が無ければ、プロジェクトのビルドプロファイルから読む。dxc は DX11 以外の API を DXC にする。
    public string? UnityShaderCompilerBackend { get; init; }

    // Unreal のエンジンのフォルダー (unreal: engine)。設定ファイルからの相対で解決済み。
    public string? UnrealEngineDirectory { get; init; }

    // Unreal のプロジェクトのフォルダー (unreal: project)。設定ファイルからの相対で解決済み。
    public string? UnrealProjectDirectory { get; init; }

    // C++ から作った取り込みのフォルダー (unreal: generated、shaderlyn unreal generate の書き出し先)。設定ファイルからの相対で解決済み。
    public string? UnrealGeneratedDirectory { get; init; }

    // パーミュテーションと、値の決まらないマクロを構成の軸にするか (unreal: permutations)。書いていなければ null (しない)。
    public bool? UnrealPermutations { get; init; }

    // Unreal の仮想パスの割り当て (unreal: virtual-paths)。フォルダーは設定ファイルからの相対で解決済み。
    public ImmutableDictionary<string, string> UnrealVirtualPaths { get; init; } = ImmutableDictionary<string, string>.Empty;

    // コンパイラ (hlsl: compiler)。dxc か fxc。指定が無い場合は null (DXC)。
    // 汎用の HLSL 環境と Unreal の環境で使う。FXC のときは HlslVersion を使わない。
    public string? HlslCompiler { get; init; }

    // HLSL の言語のバージョン (hlsl: version、DXC の -HV)。2016 / 2017 / 2018 / 2021。指定が無い場合は null。
    // 汎用の HLSL 環境と Unreal の環境で使う。Unity の環境は Unity が決める (FXC か、DXC の 2018)。
    public int? HlslVersion { get; init; }

    // 16 ビットの型を使うか (hlsl: enable-16bit-types、DXC の -enable-16bit-types)。指定が無い場合は null。
    public bool? HlslEnable16BitTypes { get; init; }

    // GLSL をコンパイルするコンパイラ (glsl: compiler)。glslang (glslangValidator) か glslc (shaderc)。
    // 指定が無い場合は null で、glslc と同じく GL_GOOGLE_include_directive を最初から有効とする (拡張を書いていない #include を誤りにしない)。
    public string? GlslCompiler { get; init; }

    // GLSL をどこ向けにコンパイルするか (glsl: target、glslang の --target-env)。vulkan (バージョンを決めない)、vulkan1.0 ～ vulkan1.4、opengl。
    // 指定が無い場合は null で、どちらにしかない書き方も誤りにしない。
    public string? GlslTarget { get; init; }

    // 作る SPIR-V のバージョン (glsl: spirv。1.0 ～ 1.6)。指定が無い場合は null で、GlslTarget の Vulkan のバージョンから決める。
    // opengl に付けると、OpenGL 向けの SPIR-V (glslang の -G) になる。
    public string? GlslSpirv { get; init; }

    // 入力と出力の location を、コンパイラが決めるか (glsl: auto-map-locations。
    // glslang の --auto-map-locations、glslc の -fauto-map-locations)。決めるなら、SPIR-V を作るときに location を書かなくてよい。
    public bool GlslAutoMapLocations { get; init; }

    // uniform と buffer の binding を、コンパイラが決めるか (glsl: auto-map-bindings。
    // glslang の --auto-map-bindings、glslc の -fauto-bind-uniforms)。決めるなら、SPIR-V を作るときに binding を書かなくてよい。
    public bool GlslAutoMapBindings { get; init; }

    // Godot のプロジェクトのフォルダー (godot: project。project.godot のあるフォルダー)。設定ファイルからの相対で解決済み。
    // 指定が無ければ、解析するファイルから上へ辿って最初に見つけた project.godot のフォルダーを使う。
    public string? GodotProjectPath { get; init; }

    // Godot のレンダラー (godot: renderer。forward_plus / mobile / gl_compatibility)。
    // 指定が無ければ、project.godot の rendering/renderer/rendering_method (それも無ければ forward_plus) を使う。
    public string? GodotRenderer { get; init; }

    // Slang のコンパイル先 (slang: target。spirv / glsl / hlsl / dxil / metal / wgsl / cuda / ptx / cpp。slangc の -target)。
    // 指定が無ければ、GPU のコンパイル先 (SPIR-V や HLSL) とみなす。
    public string? SlangTarget { get; init; }

    // Slang の列挙子を、どの列挙型でも型の名前で修飾せずに書けるか (slang: unscoped-enums。slangc の -unscoped-enum)。
    // 既定は false ([UnscopedEnum] を付けた列挙型だけ)。
    public bool SlangUnscopedEnums { get; init; }

    // Slang の実験中のモジュール (slang.neural・slang.numerics・slang.functional・experimental.workgraph) を import できるか(slang: experimental-features。
    // slangc の -experimental-feature)。既定は false。
    public bool SlangExperimentalFeatures { get; init; }

    // Slang のジェネリックのエントリポイント (void main<T>(…)) を、API で特殊化するものとして通すか (slang: generic-entry-points)。
    // 既定は false (slangc のコマンドラインと同じく、特殊化しないエントリポイントを誤りにする)。
    public bool SlangGenericEntryPoints { get; init; }

    // 構成の軸になるシンボル (symbols: の name)。
    // Unity の環境では使わない (Unity は #pragma multi_compile から読む)。
    public ImmutableArray<ConfiguredSymbol> Symbols { get; init; } = [];

    // 同時には有効にならないシンボルの組 (symbols: の one-of / at-most-one)。
    public ImmutableArray<ConfiguredSymbolGroup> SymbolGroups { get; init; } = [];

    // コンパイル単位 (units:)。
    // Unity の環境では使わない (Unity は ShaderLab と #pragma から決める)。
    public ImmutableArray<ConfiguredUnit> Units { get; init; } = [];

    // #include の追加探索パス。設定ファイルからの相対で解決済み。
    public ImmutableArray<string> IncludePaths { get; init; } = [];

    // 定義済みとするマクロ。NAME または NAME=VALUE の形。
    public ImmutableArray<string> Defines { get; init; } = [];

    // ルール ID から重要度への上書き。
    public ImmutableDictionary<string, DiagnosticSeverity> RuleSeverities { get; init; } =
        ImmutableDictionary<string, DiagnosticSeverity>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    // ルール ID の正規表現と重要度 (rules: の /SL.*/: error)。書いた順。ID をそのまま書いた RuleSeverities が先に効き、複数が当たれば後のものが効く。
    public ImmutableArray<RuleSeverityPattern> RuleSeverityPatterns { get; init; } = [];

    // ルール ID からオプション名・値への対応。
    public ImmutableDictionary<string, ImmutableDictionary<string, string>> RuleOptions { get; init; } =
        ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty
            .WithComparers(StringComparer.OrdinalIgnoreCase);

    // 出力に出す指摘の最低の重要度 (report: min-severity)。
    // キーは出力形式の名前 (text / json / sarif / github)。すべての形式に同じ値を書いたときは、空文字のキーに置く。
    public ImmutableDictionary<string, DiagnosticSeverity> ReportMinSeverities { get; init; } =
        ImmutableDictionary<string, DiagnosticSeverity>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    // ヘッダの中の指摘に、どのシェーダーから取り込んだかの経路をどこまで出すか (report: include-trace)。none / first / all。書いていなければ null。
    public string? ReportIncludeTrace { get; init; }

    // 読み込みで見つかった問題。
    // 問題があっても読み込みは失敗させない。設定ファイルの些細な誤記で解析全体が動かなくなるより、読めた範囲で解析を続けたほうがよい。ただし問題自体は必ず報告する。
    // 何も伝えずに無視すると「設定したつもりで効いていない」状態に気づけない。
    public ImmutableArray<ConfigurationProblem> Problems { get; init; } = [];
}
