using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Cli.Environments;
using Shaderlyn.Configuration;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Unity;

namespace Shaderlyn.Cli;

/// <summary>解析はせずに、解析が使う環境 (設定ファイル・Unity のインストール先・パッケージの解決先) を書き出す。</summary>
/// <remarks>
/// <para>
/// 環境の誤りは、指摘が「出ない」ことでしか現れない。
/// Editor やパッケージの場所を取り違えるとヘッダが読めず、ルールは誤検出を避けるために自ら検査を見送る
/// (<c>CF0101</c>)。設定ファイルを拾えていなければ、書いたはずの重要度が効かない。
/// どちらも解析結果だけを見ていては気づきにくいので、解析の前に確かめられるようにする。
/// </para>
/// <para>
/// 解析と同じ手順で決める。
/// ここで独自に探すと、表示と実際の解析が食い違う。Editor の決め方は <see cref="UnityInstallation.Lookup"/>、
/// 探索順は <see cref="SemanticsSetup.GetIncludeSearchPaths"/>、パッケージは解析と同じ解決器に尋ねる。
/// </para>
/// </remarks>
internal static partial class EnvironmentReport
{
    /// <summary>解決できなかった <c>#include</c> を並べる上限。</summary>
    private const int MaxListedUnresolved = 20;

    /// <summary>問題を示す印。</summary>
    private const string Warning = "⚠ ";

    /// <summary>環境を書き出した文字列を作る。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    /// <param name="environment">解析する環境。</param>
    /// <param name="files">見つかった解析対象のファイル。</param>
    /// <param name="missingPaths">存在しなかった解析対象のパス。</param>
    /// <param name="version">このツールのバージョン。</param>
    /// <param name="group">
    /// 解析設定 (設定ファイルと環境) が複数あるときの、この解析設定の番号 (1 から) と数。1 つなら <see langword="null"/>。
    /// 見出し (ツールのバージョン) は最初の解析設定にだけ書き、解析設定ごとに区切りを書く。
    /// </param>
    /// <returns>書き出した文字列。</returns>
    public static string Build(
        CommandLineOptions options,
        EffectiveSettings settings,
        IAnalysisEnvironment environment,
        ImmutableArray<string> files,
        ImmutableArray<string> missingPaths,
        string version,
        (int Index, int Count)? group = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(environment);

        StringBuilder builder = new();

        if (group is not { Index: > 1 })
        {
            Line(builder, $"Shaderlyn {version} の解析環境 (解析はしていません)");
        }

        if (group is { } current)
        {
            builder.AppendLine();
            Line(builder, $"━━ 解析設定 {current.Index}/{current.Count}: 環境 {environment.DisplayName}、設定ファイル {settings.Configuration.FilePath ?? "(なし)"} ━━");
        }

        WriteInputs(builder, options, environment, files, missingPaths);
        WriteConfiguration(builder, options, settings, environment);

        // Unity のプロジェクト・Editor・パッケージは、Unity の環境でだけ探す。
        bool isUnity = environment.Name == UnityAnalysisEnvironment.EnvironmentName;
        EditorDataLookup? editor = isUnity
            ? UnityInstallation.Lookup(options.UnityEditorDataPath, options.UnityProjectPath)
            : null;

        // 解析と同じ手順で、使う Editor のデータフォルダーを決める (--unity-generate で書き出したものを使うことがある)。
        (string? editorData, bool generatedEditor) = isUnity ? SemanticsSetup.ResolveEditorData(options, settings) : (null, false);

        if (editor is not null)
        {
            WriteProject(builder, options);
            WriteEditor(builder, editor, editorData, generatedEditor);
            WriteGenerated(builder, options);
            WriteUnityCompiler(builder, settings);
        }
        else if (environment.ShaderEnvironment is Semantics.Environments.GlslEnvironment)
        {
            WriteGlsl(builder, settings.Configuration);
        }
        else if (environment.ShaderEnvironment is Semantics.Environments.GodotEnvironment godot)
        {
            WriteGodot(builder, settings.Configuration, godot, files);
        }
        else if (environment.ShaderEnvironment is not null)
        {
            bool isUnreal = environment.Name == Unreal.UnrealOptions.EnvironmentName;
            WriteHlsl(builder, settings.Configuration, defaultVersion: isUnreal ? 2018 : 2021, versionFromEngine: isUnreal && settings.Configuration.HlslVersion is null);

            if (isUnreal)
            {
                WriteUnreal(builder, settings);
            }
        }

        UnityPackageIncludeResolver? packages = editor is null
            ? null
            : SemanticsSetup.CreatePackageResolver(options, editorData);

        WriteSearchOrder(builder, options, settings, editorData, packages, isUnity);

        IIncludeResolver resolver = SemanticsSetup.CreateIncludeResolver(options, settings, editorData);
        ImmutableArray<IncludeLine> includes = ReadDirectIncludes(files);

        if (editor is not null)
        {
            WritePackages(builder, options, packages, includes);
        }

        WriteIncludes(builder, resolver, includes);
        WriteMacros(builder, settings);

        return builder.ToString();
    }

    /// <summary>解析対象を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="environment">解析する環境。</param>
    /// <param name="files">見つかった解析対象のファイル。</param>
    /// <param name="missingPaths">存在しなかった解析対象のパス。</param>
    private static void WriteInputs(
        StringBuilder builder,
        CommandLineOptions options,
        IAnalysisEnvironment environment,
        ImmutableArray<string> files,
        ImmutableArray<string> missingPaths)
    {
        Section(builder, "解析対象");

        if (options.InputPaths.IsEmpty)
        {
            Line(builder, "  (指定なし)");
        }

        foreach (string path in options.InputPaths)
        {
            string kind = Directory.Exists(path) ? "フォルダー" : File.Exists(path) ? "ファイル" : "存在しない";
            Line(builder, $"  {(kind == "存在しない" ? Warning : string.Empty)}{FullPath(path)} ({kind})");
        }

        Line(builder, $"  見つかったシェーダー: {files.Length} 件 ({string.Join(" / ", environment.DefaultExtensions)})");

        if (!options.InputPaths.IsEmpty && files.IsEmpty && missingPaths.IsEmpty)
        {
            Line(builder, environment.Name == UnityAnalysisEnvironment.EnvironmentName
                ? $"  {Warning}解析するファイルがありません。.hlsl / .cginc はフォルダーからは探しません。"
                : $"  {Warning}解析するファイルがありません。.hlsli はフォルダーからは探しません。");
        }
    }

    /// <summary>設定ファイルと、それを反映した設定を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    /// <param name="environment">解析する環境。</param>
    private static void WriteConfiguration(
        StringBuilder builder,
        CommandLineOptions options,
        EffectiveSettings settings,
        IAnalysisEnvironment environment)
    {
        Section(builder, $"設定ファイル ({ShaderlynConfiguration.FileName})");

        ShaderlynConfiguration configuration = settings.Configuration;

        if (options.NoConfig)
        {
            Line(builder, "  --no-config のため読み込んでいません。");
        }
        else if (options.ConfigPath is { } explicitPath)
        {
            Line(builder, File.Exists(explicitPath)
                ? $"  --config で指定: {FullPath(explicitPath)}"
                : $"  {Warning}--config で指定したファイルがありません: {FullPath(explicitPath)}");
        }
        else
        {
            Line(builder, $"  探し始めた場所: {settings.ConfigurationSearchDirectory} (ここから上のフォルダーへ辿ります)");
            Line(builder, configuration.FilePath is { } found
                ? $"  見つかったファイル: {found}"
                : "  見つかりませんでした。既定の設定で解析します。");
        }

        foreach (ConfigurationProblem problem in configuration.Problems)
        {
            Line(builder, $"  {Warning}{problem.Line + 1} 行目: {problem.Message}");
        }

        string profileSource = options.Profile is not null
            ? "コマンドライン"
            : configuration.Profile is not null ? "設定ファイル"
            : settings.Profile != Shaderlyn.Unity.Profiles.RenderPipelineProfiles.Default.Name ? "プロジェクトの Packages/manifest.json"
            : "既定";

        string environmentSource = options.Environment is not null
            ? "コマンドライン"
            : configuration.Environment is not null ? "設定ファイル" : "既定";

        Line(builder, $"  環境: {environment.DisplayName} ({environmentSource})");

        // レンダーパイプラインのプロファイルは Unity の環境だけのもの。
        if (environment.Name == UnityAnalysisEnvironment.EnvironmentName)
        {
            Line(builder, $"  プロファイル: {settings.Profile} ({profileSource})");
        }

        foreach (string define in configuration.Defines)
        {
            Line(builder, $"  追加のマクロ: {define} (設定ファイル)");
        }

        foreach (string define in options.Defines)
        {
            Line(builder, $"  追加のマクロ: {define} (コマンドライン)");
        }

        DiagnosticSeverity minimum = settings.GetMinimumReportedSeverity(options.Format, options.MinSeverity);

        if (minimum > DiagnosticSeverity.Info)
        {
            string minimumSource = options.MinSeverity is not null ? "コマンドライン" : "設定ファイル";
            Line(builder, $"  出力する指摘 ({options.Format.ToString().ToLowerInvariant()}): {minimum.ToString().ToLowerInvariant()} 以上 ({minimumSource})");
        }

        if (!configuration.RuleSeverities.IsEmpty)
        {
            Line(builder, $"  重要度を変えたルール: {string.Join(", ", configuration.RuleSeverities.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value.ToString().ToLowerInvariant()}"))}");
        }

        if (!configuration.RuleSeverityPatterns.IsEmpty)
        {
            Line(builder, $"  正規表現で重要度を変えたルール: {string.Join(", ", configuration.RuleSeverityPatterns.Select(p => $"/{p.Pattern}/={p.Severity.ToString().ToLowerInvariant()}"))}");
        }

        if (!configuration.RuleOptions.IsEmpty)
        {
            Line(builder, $"  オプションを設定したルール: {string.Join(", ", configuration.RuleOptions.Keys.Order(StringComparer.Ordinal))}");
        }
    }

    /// <summary>Unity プロジェクトを書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    private static void WriteProject(StringBuilder builder, CommandLineOptions options)
    {
        Section(builder, "Unity プロジェクト");

        if (options.UnityProjectPath is not { } project)
        {
            Line(builder, "  --unity-project: 指定なし (Editor 同梱のパッケージだけを解決します)");

            // 指定を推定では補わない (解析は明示を求める)。候補と、指定しないと何が読めないかを伝える。
            if (UnityInstallation.FindProjectAbove(options.InputPaths) is { } candidate)
            {
                Line(builder, $"  {Warning}解析対象は Unity プロジェクトの中にあります: {candidate}");
                Line(builder, $"     --unity-project \"{candidate}\" を指定しないと、Assets/... と Packages/... の #include、");
                Line(builder, "     解析対象のフォルダーより上を指す相対パス (../...) の #include を解決できません。");
            }

            return;
        }

        Line(builder, $"  --unity-project: {FullPath(project)}");

        if (!Directory.Exists(project))
        {
            Line(builder, $"  {Warning}フォルダーがありません。");
            return;
        }

        foreach (string part in (string[])["Assets", "Packages", Path.Combine("Library", "PackageCache"), Path.Combine("ProjectSettings", "ProjectVersion.txt")])
        {
            string path = Path.Combine(project, part);
            bool exists = Directory.Exists(path) || File.Exists(path);
            Line(builder, $"  {(exists ? string.Empty : Warning)}{part}: {(exists ? "あり" : "なし")}");
        }

        if (!Directory.Exists(Path.Combine(project, "Library", "PackageCache")))
        {
            Line(builder, "     Library/PackageCache は Unity でプロジェクトを 1 度開くと作られます。無いとパッケージのヘッダを解決できません。");
        }
    }

    /// <summary>Unity がシェーダーをどのコンパイラでコンパイルするかの設定を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    /// <remarks>パスごとの判定 (<c>#pragma use_dxc</c> など) は解析するときに決まるので、ここでは規則だけを書く。</remarks>
    private static void WriteUnityCompiler(StringBuilder builder, EffectiveSettings settings)
    {
        Section(builder, "シェーダーのコンパイラ");

        UnityCompilerSettings compiler = SemanticsSetup.ResolveUnityCompilerSettings(settings);

        if (compiler.EditorVersion is { } version)
        {
            string band = UnityVersions.TryGetBand(version, out UnityVersionBand? found)
                ? UnityVersions.Describe(found.Value)
                : "知らないバージョン";
            Line(builder, $"  Unity のバージョン: {version} ({band} の規則、{compiler.EditorVersionSource})");
        }
        else
        {
            Line(builder, "  Unity のバージョン: 不明 (バージョンで変わる判定は、どのバージョンの結果も並べます。unity: の version で指定できます)");
        }

        Line(builder, $"  プラットフォーム: {string.Join(", ", compiler.Platforms.Select(UnityPlatforms.GetName))} ({compiler.PlatformsSource}。unity: の platforms で指定できます)");

        if (compiler.Platforms.Contains(UnityPlatform.Windows))
        {
            Line(builder, $"  グラフィックス API: {string.Join(", ", compiler.GraphicsApis.Select(UnityGraphicsApis.GetName))} ({compiler.GraphicsApisSource})");
        }

        foreach ((UnityPlatform platform, ImmutableArray<UnityGraphicsApi> apis) in compiler.PlatformGraphicsApis.OrderBy(p => p.Key))
        {
            Line(builder, $"  {UnityPlatforms.GetName(platform)} のグラフィックス API: {string.Join(", ", apis.Select(UnityGraphicsApis.GetName))} ({compiler.PlatformGraphicsApisSource.GetValueOrDefault(platform, "既定")})");
        }

        UnityGraphicsSettings graphics = compiler.GraphicsSettings;
        Line(builder, "  ライトマップの符号化: " + string.Join(", ", compiler.Platforms.Select(p => $"{UnityPlatforms.GetName(p)}={graphics.LightmapEncodingOf(p)}")));
        Line(builder, "  法線マップの符号化: " + string.Join(", ", compiler.Platforms.Select(p => $"{UnityPlatforms.GetName(p)}={(graphics.NormalMapEncodingOf(p) == UnityNormalMapEncoding.Xyz ? "XYZ" : "DXT5nm")}")));
        Line(builder, compiler.DxcBackendApis.IsEmpty
            ? $"  Shader Compiler Backend: FXC ({compiler.DxcBackendSource})"
            : $"  Shader Compiler Backend: DXC ({string.Join(", ", compiler.DxcBackendApis.Select(UnityGraphicsApis.GetName))}、{compiler.DxcBackendSource})");
        Line(builder, compiler.DxcBackendApis.IsEmpty
            ? "  既定は FXC です。#pragma use_dxc、DXC が必要な #pragma require、UNITY_DEVICE_SUPPORTS_NATIVE_16BIT などの構成で"
            : "  Backend を DXC にした API は、#pragma never_use_dxc が存在しないパスを DXC でコンパイルします。ほかの API は FXC で、#pragma use_dxc などの構成で");
        Line(builder, "  DXC (HLSL 2018) になります。DXC になるパスは DX11 では使用できません。");
    }

    /// <summary>Unreal の仮想パスの割り当てと、生成される取り込みを書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    private static void WriteUnreal(StringBuilder builder, EffectiveSettings settings)
    {
        Section(builder, "Unreal Engine");

        Unreal.UnrealOptions unreal = SemanticsSetup.CreateUnreal(settings);
        ImmutableDictionary<string, string> mappings = unreal.GetVirtualPathMappings();

        // 設定ファイルに書いていない場所は、解析するファイルから探す (UnrealLocator)。どう決めたかを出す。
        if (settings.UnrealLocations is { } found)
        {
            Line(builder, $"  エンジンとプロジェクトの自動検出: {found.Description}");
        }

        if (mappings.IsEmpty)
        {
            Line(builder, $"  {Warning}仮想パスの割り当てがありません。/Engine/... を解決するには unreal: の engine を書くか、エンジンの中のファイルか .uproject のあるプロジェクトの中のファイルを解析してください。");
        }

        foreach ((string virtualPath, string directory) in mappings.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            bool exists = Directory.Exists(directory);
            Line(builder, $"  {(exists ? string.Empty : Warning)}{virtualPath} → {directory}{(exists ? string.Empty : " (ありません)")}");
        }

        foreach (EffectiveSettings platform in settings.ByUnrealShaderPlatform)
        {
            WriteUnrealShaderPlatform(builder, platform);
        }
    }

    /// <summary>シェーダープラットフォームと、それによって決まる設定を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="settings">1 つのシェーダープラットフォームの設定。</param>
    private static void WriteUnrealShaderPlatform(StringBuilder builder, EffectiveSettings settings)
    {
        Unreal.UnrealOptions unreal = SemanticsSetup.CreateUnreal(settings);

        Line(builder, $"  シェーダープラットフォーム: {unreal.ShaderPlatform}{(settings.Configuration.UnrealShaderPlatform is null ? " (既定。unreal: の shader-platform で変更できます)" : string.Empty)}");
        Line(builder, $"  生成される取り込み (解決せず、CF0021 にしない): {string.Join(", ", Unreal.UnrealOptions.GeneratedIncludePrefixes)}");
        Line(builder, $"  定義するマクロ: {string.Join(", ", unreal.PredefinedMacros.Remove("COMPILER_SUPPORTS_HLSL2021").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"))}"
                      + " (HLSL 2021 で解析するシェーダーには COMPILER_SUPPORTS_HLSL2021=1 も)");

        if (unreal.FollowEngineLanguageVersion && unreal.Compiler == Hlsl.Parsing.HlslCompiler.Dxc)
        {
            string decided = unreal.EngineHlsl2021Default switch
            {
                null => $"エンジンの設定を読み込めないため {(int)unreal.LanguageVersion} (既定)",
                1 => "グローバルシェーダーは 2021、マテリアルのシェーダー (Material.ush を取り込むもの) は 2018",
                2 => "どのシェーダーも 2021",
                _ => "どのシェーダーも 2018",
            };

            Line(builder, $"  言語のバージョン: {decided} (エンジンの {unreal.ShaderPlatform} の EnablesHLSL2021ByDefault から決めた。hlsl: version で固定できます)");
        }
    }

    /// <summary>汎用の HLSL 環境の設定 (言語のバージョン・構成を切り替えるシンボル・コンパイル単位) を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="configuration">設定ファイルの内容。</param>
    /// <param name="defaultVersion">指定が無いときの言語のバージョン。</param>
    /// <param name="versionFromEngine">言語のバージョンを Unreal Engine の設定から決めるか (Unreal の節に書く)。</param>
    private static void WriteHlsl(StringBuilder builder, ShaderlynConfiguration configuration, int defaultVersion, bool versionFromEngine = false)
    {
        Section(builder, "HLSL");

        bool fxc = configuration.HlslCompiler == "fxc";
        Line(builder, $"  コンパイラ: {(fxc ? "FXC" : "DXC")}{(configuration.HlslCompiler is null ? " (既定)" : string.Empty)}");
        Line(builder, fxc
            ? "  言語のバージョン: (FXC には無い)"
            : versionFromEngine
                ? "  言語のバージョン: Unreal Engine の設定に従う (下記)"
                : $"  言語のバージョン: {(configuration.HlslVersion == 2029 ? "202x" : (configuration.HlslVersion ?? defaultVersion).ToString(System.Globalization.CultureInfo.InvariantCulture))}{(configuration.HlslVersion is null ? " (既定)" : string.Empty)}");
        Line(builder, $"  16 ビットの型 (enable-16bit-types): {(configuration.HlslEnable16BitTypes == true ? "使う (__HLSL_ENABLE_16_BIT=1)" : "使わない")}");
        Line(builder, $"  互換モード (backwards-compatibility): {(configuration.HlslBackwardsCompatibility == true ? "使用する" : "使用しない")}");
        Line(builder, $"  ライブラリの既定のリンケージ (default-linkage): {(configuration.HlslExternalLinkage == true ? "external" : "internal")}");
        WriteSymbols(builder, configuration);

        if (configuration.Units.IsEmpty)
        {
            Line(builder, "  コンパイル単位 (units): (なし。ファイル全体を 1 つの単位として解析します)");
            return;
        }

        Line(builder, "  コンパイル単位 (units):");

        foreach (ConfiguredUnit unit in configuration.Units)
        {
            Line(builder, $"    {unit.Files}: entry {unit.Entry ?? "(なし)"}, target {unit.Target ?? "(なし)"}"
                          + (unit.Symbols is { } used ? $", symbols [{string.Join(", ", used)}]" : string.Empty));
        }
    }

    /// <summary>GLSL の環境の設定を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="configuration">設定ファイルの内容。</param>
    private static void WriteGlsl(StringBuilder builder, ShaderlynConfiguration configuration)
    {
        Section(builder, "GLSL");
        Line(builder, "  ステージ: ファイルの拡張子で決める (.vert / .frag など。.glsl は取り込まれる断片)");
        Line(builder, "  言語のバージョン: ファイルの #version で決める (無ければ glslang と同じく ES の 100)");
        WriteSymbols(builder, configuration);
    }

    /// <summary>Godot の環境の設定 (プロジェクトのフォルダーとレンダラー) を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="configuration">設定ファイルの内容。</param>
    /// <param name="environment">Godot の環境。</param>
    /// <param name="files">解析対象のファイル。プロジェクトは最初のファイルから探す。</param>
    private static void WriteGodot(StringBuilder builder, ShaderlynConfiguration configuration, Semantics.Environments.GodotEnvironment environment, ImmutableArray<string> files)
    {
        Section(builder, "Godot");
        Line(builder, "  シェーダーの種類: ファイルの shader_type で決める (.gdshaderinc は取り込まれる断片)");

        string? first = files.IsDefaultOrEmpty ? null : files[0];
        string? root = configuration.GodotProjectPath ?? Godot.GodotProject.FindRoot(first);
        string rootSource = configuration.GodotProjectPath is not null ? "godot: project" : root is not null ? "ファイルから上へ辿って見つけた project.godot" : "project.godot が見つからない";
        Line(builder, $"  プロジェクト (res://): {root ?? "(なし)"} ({rootSource})");

        string rendererSource = configuration.GodotRenderer is not null
            ? "godot: renderer"
            : root is not null && Godot.GodotProject.ReadRenderer(root) is not null
                ? "project.godot の rendering/renderer/rendering_method"
                : "既定";
        Line(builder, $"  レンダラー: {Godot.GodotRenderers.DisplayName(environment.ResolveRenderer(first))} ({rendererSource})");
        WriteSymbols(builder, configuration);
    }

    /// <summary>構成を切り替えるシンボル (<c>symbols:</c>) を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="configuration">設定ファイルの内容。</param>
    private static void WriteSymbols(StringBuilder builder, ShaderlynConfiguration configuration)
    {
        string symbols = string.Join(
            ", ",
            configuration.Symbols.Select(s => s.Values.IsEmpty ? s.Name : $"{s.Name} ∈ {{{string.Join(", ", s.Values)}}}")
                .Concat(configuration.SymbolGroups.Select(g => $"{(g.RequiresOne ? "one-of" : "at-most-one")} [{string.Join(", ", g.Symbols)}]")));
        Line(builder, $"  構成を切り替えるシンボル (symbols): {(symbols.Length == 0 ? "(なし)" : symbols)}");
    }

    /// <summary>Unity Editor を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="editor">インストール済みの Editor を探した結果。</param>
    /// <param name="editorData">解析で使うデータフォルダー。</param>
    /// <param name="generated">使うのが <c>--unity-generate</c> で書き出したものか。</param>
    private static void WriteEditor(StringBuilder builder, EditorDataLookup editor, string? editorData, bool generated)
    {
        Section(builder, "Unity Editor");

        if (generated)
        {
            Line(builder, $"  データフォルダー: {editorData}");
            Line(builder, "  決め方: プロジェクトと同じバージョンの Editor が見つからないため、unity: generated の中の Editor のヘッダを使用する");
            Line(builder, $"  探したインストール先: {(editor.HubRoots.IsEmpty ? "(なし)" : string.Join(", ", editor.HubRoots))}");
            Line(builder, $"  インストール済み: {(editor.InstalledVersions.IsEmpty ? "(なし)" : string.Join(", ", editor.InstalledVersions))}");
            return;
        }

        string source = editor.Source switch
        {
            EditorDataSource.Explicit => "--unity-editor で指定",
            EditorDataSource.ProjectVersion => $"プロジェクトの ProjectVersion.txt と同じバージョン ({editor.ProjectVersion})",
            EditorDataSource.NewestInstalledInsteadOfProject => editor.ProjectVersion is { } wanted
                ? $"{Warning}プロジェクトのバージョン {wanted} が見つからないため、インストール済みの最新バージョンで代用"
                : $"{Warning}プロジェクトのバージョンを読み取れないため、インストール済みの最新バージョンで代用",
            EditorDataSource.NewestInstalled => "インストール済みの最新バージョン",
            _ => $"{Warning}見つかりませんでした",
        };

        Line(builder, $"  データフォルダー: {editor.DataPath ?? "(なし)"}");
        Line(builder, $"  決め方: {source}");

        if (editor.DataPath is { } data)
        {
            bool hasIncludes = Directory.Exists(UnityInstallation.GetCgIncludesDirectory(data));
            Line(builder, $"  {(hasIncludes ? string.Empty : Warning)}CGIncludes: {(hasIncludes ? "あり" : "なし (Editor のデータフォルダーではない可能性があります)")}");
        }

        Line(builder, $"  探したインストール先: {(editor.HubRoots.IsEmpty ? "(なし)" : string.Join(", ", editor.HubRoots))}");
        Line(builder, $"  インストール済み: {(editor.InstalledVersions.IsEmpty ? "(なし)" : string.Join(", ", editor.InstalledVersions))}");
    }

    /// <summary><c>--unity-generate</c> で書き出したフォルダー (<c>unity: generated</c>) を書き出す。指定が無ければ何も書かない。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    private static void WriteGenerated(StringBuilder builder, CommandLineOptions options)
    {
        if (options.UnityGeneratedDirectory is not { } generated)
        {
            return;
        }

        string full = Path.GetFullPath(generated);
        bool exists = File.Exists(Path.Combine(full, UnityIncludeGeneration.RecordFileName));

        Section(builder, "--unity-generate で書き出したファイル (unity: generated)");
        Line(builder, $"  {(exists ? string.Empty : Warning)}フォルダー: {full}{(exists ? string.Empty : " (書き出したファイルがありません。--unity-generate で書き出してください)")}");

        if (exists)
        {
            Line(builder, "  プロジェクトの Library/PackageCache と、プロジェクトと同じバージョンの Unity Editor が見つからないときに、代わりに読み込みます。");
        }
    }

    /// <summary><c>#include</c> を探す順序を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    /// <param name="editorData">Editor のデータフォルダー。</param>
    /// <param name="packages">パッケージの解決器。</param>
    /// <param name="isUnity">Unity の環境かどうか。Packages/ の行は Unity の環境でだけ出す。</param>
    private static void WriteSearchOrder(
        StringBuilder builder,
        CommandLineOptions options,
        EffectiveSettings settings,
        string? editorData,
        UnityPackageIncludeResolver? packages,
        bool isUnity)
    {
        Section(builder, "#include を探す順序");

        int index = 1;
        Line(builder, $"  {index++}. #include を書いているファイルからの相対");

        foreach (string path in SemanticsSetup.GetIncludeSearchPaths(options, settings, editorData))
        {
            bool exists = Directory.Exists(path);
            Line(builder, $"  {index++}. {(exists ? string.Empty : Warning)}{FullPath(path)}{(exists ? string.Empty : " (ありません)")}");
        }

        if (!isUnity)
        {
            return;
        }

        Line(builder, packages is null
            ? $"  {index++}. {Warning}Packages/<名前>/... は解決できません (--unity-project も Editor もありません)"
            : $"  {index++}. Packages/<名前>/... はパッケージの置き場所から: {string.Join(", ", packages.PackageRoots.Select(FullPath))}");

        // Unity は、ヘッダの中の取り込みをヘッダから引けなければ、シェーダーから引き直す。
        Line(builder, $"  {index}. ヘッダの中の #include は、ここまでで見つからなければ、解析しているシェーダーからの相対");
    }

    /// <summary>パッケージの解決先を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="packages">パッケージの解決器。</param>
    /// <param name="includes">解析対象に直接書かれた <c>#include</c>。</param>
    /// <remarks>プロジェクトの <c>Packages/manifest.json</c> の依存と、解析対象が <c>Packages/</c> で参照しているパッケージを並べる。</remarks>
    private static void WritePackages(
        StringBuilder builder,
        CommandLineOptions options,
        UnityPackageIncludeResolver? packages,
        ImmutableArray<IncludeLine> includes)
    {
        Section(builder, "パッケージの解決先");

        SortedSet<string> referenced = new(
            includes.Select(i => PackageNameOf(i.Path)).OfType<string>(),
            StringComparer.Ordinal);

        SortedSet<string> fromManifest = options.UnityProjectPath is { } project
            ? ReadManifestDependencies(Path.Combine(project, "Packages", "manifest.json"))
            : new SortedSet<string>(StringComparer.Ordinal);

        if (referenced.Count == 0 && fromManifest.Count == 0)
        {
            Line(builder, "  解析対象は Packages/ のヘッダを参照していません。");
            return;
        }

        foreach (string name in referenced.Union(fromManifest).Order(StringComparer.Ordinal))
        {
            string? found = packages?.FindPackage(name);
            string origin = referenced.Contains(name) ? "参照あり" : "manifest.json";

            // 参照しているのに見つからないものだけを問題として示す。manifest.json にはヘッダを持たないパッケージも並ぶ。
            string mark = found is null && referenced.Contains(name) ? Warning : string.Empty;

            Line(builder, found is null
                ? $"  {mark}{name} → 見つかりません ({origin})"
                : $"  {name} → {FullPath(found)} ({DescribePackageRoot(found)}、{origin})");
        }
    }

    /// <summary>パッケージがどの置き場所にあったかを表す。</summary>
    /// <param name="packageDirectory">パッケージのフォルダー。</param>
    /// <returns>置き場所の説明。</returns>
    private static string DescribePackageRoot(string packageDirectory)
    {
        string? root = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(packageDirectory)));

        return root switch
        {
            "PackageCache" => "Library/PackageCache",
            "Packages" => "Packages (埋め込み)",
            "BuiltInPackages" => "Editor 同梱",
            _ => root ?? "?",
        };
    }

    /// <summary>解析対象に直接書かれた <c>#include</c> の解決結果を書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="resolver">解析と同じ解決器。</param>
    /// <param name="includes">解析対象に直接書かれた <c>#include</c>。</param>
    private static void WriteIncludes(StringBuilder builder, IIncludeResolver resolver, ImmutableArray<IncludeLine> includes)
    {
        Section(builder, "解析対象に書かれた #include (直接書かれたものだけ。#if の条件は見ていません)");

        if (includes.IsEmpty)
        {
            Line(builder, "  ありません。");
            return;
        }

        List<IncludeLine> unresolved = [.. includes.Where(i => !resolver.TryResolve(i.Path, i.FilePath, out _))];

        Line(builder, $"  解決できた: {includes.Length - unresolved.Count} / {includes.Length}");

        foreach (IncludeLine include in unresolved.Take(MaxListedUnresolved))
        {
            Line(builder, $"  {Warning}{include.FilePath}({include.Line}): \"{include.Path}\"");
        }

        if (unresolved.Count > MaxListedUnresolved)
        {
            Line(builder, $"  ほか {unresolved.Count - MaxListedUnresolved} 件");
        }
    }

    /// <summary>展開に使う定義済みマクロを書き出す。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    private static void WriteMacros(StringBuilder builder, EffectiveSettings settings)
    {
        Section(builder, "定義済みマクロ (展開に使用する値)");

        ImmutableDictionary<string, string> macros = SemanticsSetup.BuildPredefinedMacros(settings.Environment, settings.Defines);

        foreach ((string name, string value) in macros.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Line(builder, $"  {name}={value}");
        }
    }

    /// <summary>解析対象に直接書かれた <c>#include</c> 1 行。</summary>
    /// <param name="FilePath">書かれたファイル。</param>
    /// <param name="Line">行番号 (1 始まり)。</param>
    /// <param name="Path">書かれたパス。</param>
    private readonly record struct IncludeLine(string FilePath, int Line, string Path);

    /// <summary>解析対象に直接書かれた <c>#include</c> を集める。</summary>
    /// <param name="files">解析対象のファイル。</param>
    /// <returns>集めた行。</returns>
    /// <remarks>展開はしない。環境が揃っているかを見るためのものなので、条件で外れる行も数える。</remarks>
    private static ImmutableArray<IncludeLine> ReadDirectIncludes(ImmutableArray<string> files)
    {
        ImmutableArray<IncludeLine>.Builder lines = ImmutableArray.CreateBuilder<IncludeLine>();

        foreach (string file in files)
        {
            string[] content;
            try
            {
                content = File.ReadAllLines(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            for (int i = 0; i < content.Length; i++)
            {
                if (IncludePattern().Match(content[i]) is { Success: true } match)
                {
                    lines.Add(new IncludeLine(Path.GetFullPath(file), i + 1, match.Groups["path"].Value));
                }
            }
        }

        return lines.ToImmutable();
    }

    /// <summary><c>Packages/&lt;名前&gt;/...</c> の形のパスからパッケージ名を取り出す。</summary>
    /// <param name="path">書かれたパス。</param>
    /// <returns>パッケージ名。その形でなければ <see langword="null"/>。</returns>
    private static string? PackageNameOf(string path)
    {
        string normalized = path.Replace('\\', '/');

        if (!normalized.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int end = normalized.IndexOf('/', "Packages/".Length);
        return end > "Packages/".Length ? normalized["Packages/".Length..end] : null;
    }

    /// <summary><c>Packages/manifest.json</c> の依存を読む。</summary>
    /// <param name="manifestPath">ファイルのパス。</param>
    /// <returns>パッケージ名。読めなければ空。</returns>
    private static SortedSet<string> ReadManifestDependencies(string manifestPath)
    {
        SortedSet<string> names = new(StringComparer.Ordinal);

        try
        {
            if (!File.Exists(manifestPath))
            {
                return names;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));

            if (document.RootElement.TryGetProperty("dependencies", out JsonElement dependencies)
                && dependencies.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty dependency in dependencies.EnumerateObject())
                {
                    names.Add(dependency.Name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 読めない manifest.json は、並べないだけにする。解決は解決器が行う。
        }

        return names;
    }

    /// <summary>絶対パスにする。できなければそのまま返す。</summary>
    /// <returns>絶対パス。</returns>
    private static string FullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return path;
        }
    }

    /// <summary>見出しを書く。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="title">見出し。</param>
    private static void Section(StringBuilder builder, string title)
    {
        builder.AppendLine();
        Line(builder, $"■ {title}");
    }

    /// <summary>1 行書く。</summary>
    /// <param name="builder">書き出し先。</param>
    /// <param name="text">内容。</param>
    private static void Line(StringBuilder builder, string text)
        => builder.Append(CultureInfo.InvariantCulture, $"{text}").AppendLine();

    /// <summary><c>#include</c> と <c>#include_with_pragmas</c> の行。</summary>
    /// <returns>正規表現。</returns>
    [GeneratedRegex("""^\s*#\s*include(?:_with_pragmas)?\s*[<"](?<path>[^">]+)[">]""")]
    private static partial Regex IncludePattern();
}
