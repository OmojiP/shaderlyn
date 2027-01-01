using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Cli.Environments;
using Shaderlyn.Configuration;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Unity;
using Shaderlyn.Unity.Profiles;
using Shaderlyn.Unreal;

namespace Shaderlyn.Cli;

/// <summary>コマンドライン引数から意味解析の設定を組み立てる。</summary>
/// <remarks> include の探索順序を決めるのがこの型の主な仕事である。順序を誤ると、プロジェクトが上書きしたはずのヘッダではなくUnity 同梱のヘッダが読まれ、解析結果が実際のビルドと食い違う。</remarks>
internal static class SemanticsSetup
{
    /// <summary>コマンドライン引数と設定ファイルから意味解析の設定を作る。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    /// <param name="syntaxTimings">構文木を作る段ごとの時間を受け取る先。<see langword="null"/> の場合は測らない。</param>
    /// <returns>意味解析の設定。</returns>
    public static SemanticsOptions Create(
        CommandLineOptions options,
        EffectiveSettings settings,
        ISyntaxTimingRecorder? syntaxTimings = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        string? editorData = ResolveEditorDataPath(options, settings);

        return new SemanticsOptions
        {
            IncludeResolver = CreateIncludeResolver(options, settings, editorData),
            IsUserInclude = CreateUserIncludePredicate(options, editorData, GeneratedFilesOf(settings)),
            DescribeUnresolvedInclude = CreateUnresolvedIncludeDescriber(options, settings),
            PredefinedMacros = BuildPredefinedMacros(settings.Environment, settings.Defines),

            // 指定が無ければ既定値のままにする。
            // ここで 0 を渡すと、既定値を持たせた意味が消える。
            MaxSymbolVariants = options.MaxSymbolVariants ?? SemanticsOptions.DefaultMaxSymbolVariants,

            // 複数ファイルを解析するので必ず共有する。
            // 同じ URP のヘッダ群を Pass ごと・ファイルごとに字句解析し直すと、
            // 解析時間の大半がそこに消える。
            TokenCache = new TokenCache(),

            // 同じヘッダを同じマクロの状態で取り込んだら使い回す。
            // ブロックごと・ファイルごとの展開の大半がこれに当たる。
            IncludeCache = new IncludeCache(),

            // 段ごとの内訳を測る先。--timings のときだけ渡される。
            SyntaxTimings = syntaxTimings,
        };
    }

    /// <summary>実行時設定から、Unity の環境の設定を作る。</summary>
    /// <param name="settings">設定ファイルとコマンドラインを合わせた設定。</param>
    /// <returns>Unity の環境の設定。</returns>
    /// <remarks>知らないプロファイルの名前は既定 (URP) にする。名前の検査は設定を読む側で済ませている。</remarks>
    public static UnityOptions CreateUnity(EffectiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        UnityCompilerSettings compiler = ResolveUnityCompilerSettings(settings);

        return new UnityOptions
        {
            Profile = RenderPipelineProfiles.TryGet(settings.Profile, out IRenderPipelineProfile? profile)
                ? profile
                : RenderPipelineProfiles.Default,
            EditorVersion = compiler.EditorVersion,
            GraphicsApis = compiler.GraphicsApis,
            Platforms = compiler.Platforms,
            PlatformGraphicsApis = compiler.PlatformGraphicsApis,
            GraphicsSettings = compiler.GraphicsSettings,
            DxcBackendApis = compiler.DxcBackendApis,
        };
    }

    /// <summary>Unity のシェーダーのコンパイラの選び方に関わる設定 (バージョン、API、Shader Compiler Backend) を決める。</summary>
    /// <param name="settings">設定ファイルとコマンドラインを合わせた設定。</param>
    /// <returns>決めた設定と、それぞれをどこから読んだか。</returns>
    /// <remarks>
    /// 設定ファイルの <c>unity:</c> の指定が勝つ。無ければ Unity プロジェクトの設定ファイルを読む。
    /// それも無ければ、バージョンは不明 (どのバージョンの結果も並べる)、API は DX11 と DX12、Backend は FXC。
    /// プラットフォームは設定ファイルの <c>platforms</c> (既定はすべて)。Windows 以外の API は、設定ファイル、プロジェクト、Unity の既定の順に決める。
    /// <c>--define</c> / <c>defines</c> で <c>SHADER_API_D3D11</c> 以外の API のマクロを定義していれば、その API だけを解析する。
    /// </remarks>
    public static UnityCompilerSettings ResolveUnityCompilerSettings(EffectiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        ShaderlynConfiguration configuration = settings.Configuration;
        UnityProjectSettings project = settings.UnityProjectPath is { } path && Directory.Exists(path)
            ? UnityProjectSettings.Read(path)
            : UnityProjectSettings.Empty;

        const string FromConfiguration = "設定ファイル";
        const string FromProject = "Unity プロジェクト";
        const string FromDefault = "既定";

        (string? version, string versionSource) = configuration.UnityVersion is { } configuredVersion
            ? (configuredVersion, FromConfiguration)
            : project.EditorVersion is { } projectVersion
                ? (projectVersion, FromProject)
                : ((string?)null, FromDefault);

        ImmutableArray<UnityGraphicsApi> configuredApis =
        [
            .. configuration.UnityGraphicsApis
                .Select(name => UnityGraphicsApis.TryParse(name, out UnityGraphicsApi api) ? (UnityGraphicsApi?)api : null)
                .OfType<UnityGraphicsApi>(),
        ];

        // SHADER_API_* を定義していれば、その API だけを解析するつもりである。
        ImmutableArray<UnityGraphicsApi> definedApis =
        [
            .. settings.Defines
                .Select(define => define.Split('=')[0])
                .Select(name => UnityGraphicsApis.FromMacro(name))
                .OfType<UnityGraphicsApi>()
                .Distinct(),
        ];

        ImmutableArray<UnityGraphicsApi> configuredWindows = configuration.UnityPlatformGraphicsApis.TryGetValue("windows", out ImmutableArray<string> windowsNames)
            ? ParseApis(windowsNames)
            : configuredApis;

        (ImmutableArray<UnityGraphicsApi> apis, string apisSource) = !definedApis.IsEmpty
            ? (definedApis, "定義済みマクロ")
            : !configuredWindows.IsEmpty
                ? (configuredWindows, FromConfiguration)
                : !project.GraphicsApis.IsEmpty
                    ? (project.GraphicsApis, FromProject)
                    : (UnityGraphicsApis.Default, FromDefault);

        ImmutableArray<UnityPlatform> platforms =
        [
            .. configuration.UnityPlatforms.Select(name => UnityPlatforms.TryParse(name, out UnityPlatform platform) ? (UnityPlatform?)platform : null).OfType<UnityPlatform>(),
        ];
        string platformsSource = platforms.IsEmpty ? FromDefault : FromConfiguration;
        platforms = platforms.IsEmpty ? UnityPlatforms.All : platforms;

        // Windows 以外の API は、設定ファイル、プロジェクト、Unity の既定の順に決める。
        ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>>.Builder platformApis = ImmutableDictionary.CreateBuilder<UnityPlatform, ImmutableArray<UnityGraphicsApi>>();
        Dictionary<UnityPlatform, string> platformApisSource = [];

        foreach (UnityPlatform platform in platforms.Where(p => p != UnityPlatform.Windows))
        {
            (ImmutableArray<UnityGraphicsApi> list, string source) = configuration.UnityPlatformGraphicsApis.TryGetValue(UnityPlatforms.GetName(platform), out ImmutableArray<string> names) && !ParseApis(names).IsEmpty
                ? (ParseApis(names), FromConfiguration)
                : project.PlatformGraphicsApis.TryGetValue(platform, out ImmutableArray<UnityGraphicsApi> fromProject) && !fromProject.IsEmpty
                    ? (fromProject, FromProject)
                    : (UnityPlatforms.DefaultApis(platform), FromDefault);

            // SHADER_API_* を定義した場合は、その API だけを解析する。
            if (!definedApis.IsEmpty)
            {
                list = [.. list.Where(definedApis.Contains)];
                source = "定義済みマクロ";
            }

            platformApis[platform] = list;
            platformApisSource[platform] = source;
        }

        if (!definedApis.IsEmpty)
        {
            platforms = [.. platforms.Where(p => p == UnityPlatform.Windows || !platformApis[p].IsEmpty)];
        }

        UnityOptions targets = new() { GraphicsApis = apis, Platforms = platforms, PlatformGraphicsApis = platformApis.ToImmutable() };

        (ImmutableArray<UnityGraphicsApi> dxc, string dxcSource) = configuration.UnityShaderCompilerBackend switch
        {
            "dxc" => ([.. targets.CompiledApis.Where(api => api != UnityGraphicsApi.Direct3D11)], FromConfiguration),
            "fxc" => ([], FromConfiguration),
            _ => !project.DxcBackendApis.IsEmpty ? (project.DxcBackendApis, FromProject) : ([], FromDefault),
        };

        return new UnityCompilerSettings(version, versionSource, apis, apisSource, dxc, dxcSource)
        {
            Platforms = platforms,
            PlatformsSource = platformsSource,
            PlatformGraphicsApis = platformApis.ToImmutable(),
            PlatformGraphicsApisSource = platformApisSource.ToImmutableDictionary(),
            GraphicsSettings = project.GraphicsSettings,
        };

        static ImmutableArray<UnityGraphicsApi> ParseApis(ImmutableArray<string> names)
            => [.. names.Select(name => UnityGraphicsApis.TryParse(name, out UnityGraphicsApi api) ? (UnityGraphicsApi?)api : null).OfType<UnityGraphicsApi>()];
    }

    /// <summary>実行時設定から、Unreal の環境の設定を作る。</summary>
    /// <param name="settings">設定ファイルとコマンドラインを合わせた設定。</param>
    /// <returns>Unreal の環境の設定。</returns>
    public static UnrealOptions CreateUnreal(EffectiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        ShaderlynConfiguration configuration = settings.Configuration;

        return new UnrealOptions
        {
            EngineDirectory = configuration.UnrealEngineDirectory,
            ProjectDirectory = configuration.UnrealProjectDirectory,
            GeneratedDirectory = configuration.UnrealGeneratedDirectory,
            VirtualPaths = configuration.UnrealVirtualPaths,
            ShaderPlatform = configuration.UnrealShaderPlatform ?? UnrealShaderLanguageVersions.DefaultShaderPlatform,
            Compiler = configuration.HlslCompiler == "fxc" && configuration.UnrealShaderPlatform != UnrealShaderLanguageVersions.VulkanShaderPlatform ? HlslCompiler.Fxc : HlslCompiler.Dxc,
            LanguageVersion = (HlslLanguageVersion)(configuration.HlslVersion ?? 2018),

            // バージョンを書いていなければ、エンジンの設定に合わせてシェーダーごとに決める (UE 5.5 の PC は、グローバルシェーダーが 2021)。
            FollowEngineLanguageVersion = configuration.HlslVersion is null,
            Enable16BitTypes = configuration.HlslEnable16BitTypes == true,
            PermutationAxes = configuration.UnrealPermutations == true,
        };
    }

    /// <summary>Unreal の生成物が、解析の設定と一致しない場合に伝える文を作る。</summary>
    /// <param name="settings">1 つのシェーダープラットフォームの設定 (<see cref="EffectiveSettings.ByUnrealShaderPlatform"/>)。</param>
    /// <returns>伝える文。一致する場合と、生成物を使用しない場合は <see langword="null"/>。</returns>
    public static string? DescribeUnrealGeneration(EffectiveSettings settings)
    {
        UnrealOptions unreal = CreateUnreal(settings);

        return unreal.GeneratedDirectory is not { } directory ? null
            : settings.IsOneOfUnrealShaderPlatforms && !Directory.Exists(directory)
                ? $"{unreal.ShaderPlatform} の生成物のフォルダーがありません ({directory})。--unreal-generate をやり直してください。"
                : UnrealGenerationStamp.Check(directory, unreal.ShaderPlatform)?.Describe() is { } message
                    ? settings.IsOneOfUnrealShaderPlatforms ? $"{unreal.ShaderPlatform}: {message}" : message
                    : null;
    }

    /// <summary>Unity Editor のデータフォルダーを決める。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <returns>データフォルダー。見つからない場合は <see langword="null"/>。</returns>
    /// <param name="settings">設定ファイルを反映した実行時の設定。Unity 以外の環境では探さない。</param>
    /// <remarks>
    /// <para>
    /// 明示的な指定を最優先し、無ければプロジェクトから推定する。
    /// プロジェクトの指定も無い場合は、インストール済みのもので代用する。
    /// ローカルでの実行を「引数なしでもそれなりに動く」状態にしておくためである。
    /// </para>
    /// <para>
    /// 公開しているのは、結果のキャッシュの鍵に混ぜるためである。
    /// 推定の結果が変われば読まれるヘッダが変わるので、
    /// 指定を変えていなくても解析し直さなければならない。
    /// </para>
    /// </remarks>
    public static string? ResolveEditorDataPath(CommandLineOptions options, EffectiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Environment != UnityAnalysisEnvironment.EnvironmentName)
        {
            return null;
        }

        return ResolveEditorData(options, settings).Path;
    }

    /// <summary>Unity Editor のデータフォルダーを決め、<c>--unity-generate</c> で書き出したものを使ったかも返す。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    /// <returns>データフォルダー (見つからなければ <see langword="null"/>) と、それが書き出したものか。</returns>
    /// <remarks>
    /// <c>--unity-editor</c> (か <c>unity: editor</c>) の指定と、プロジェクトと同じバージョンの Editor があれば、それを使う。
    /// どちらも無く、<c>unity: generated</c> の中に Editor のヘッダがあれば、それを使う。
    /// 書き出したものはプロジェクトと同じバージョンの Editor から写したものなので、違うバージョンのインストール済みの Editor より先に使う。
    /// </remarks>
    internal static (string? Path, bool Generated) ResolveEditorData(CommandLineOptions options, EffectiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Environment != UnityAnalysisEnvironment.EnvironmentName)
        {
            return (null, false);
        }

        EditorDataLookup lookup = UnityInstallation.Lookup(options.UnityEditorDataPath, options.UnityProjectPath);

        if (lookup.Source is EditorDataSource.Explicit or EditorDataSource.ProjectVersion)
        {
            return (lookup.DataPath, false);
        }

        if (GeneratedEditorData(options) is { } generated)
        {
            return (generated, true);
        }

        return (lookup.DataPath, false);
    }

    /// <summary><c>unity: generated</c> の中の Editor のデータフォルダー。Editor のヘッダが無ければ <see langword="null"/>。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <returns>データフォルダー。</returns>
    internal static string? GeneratedEditorData(CommandLineOptions options)
    {
        if (options.UnityGeneratedDirectory is not { } generated)
        {
            return null;
        }

        string data = Path.GetFullPath(Path.Combine(generated, UnityIncludeGeneration.EditorDataDirectory));
        return Directory.Exists(UnityInstallation.GetCgIncludesDirectory(data)) ? data : null;
    }

    /// <summary><c>#include</c> を探すフォルダーを、優先する順に返す。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    /// <param name="editorData">Unity Editor のデータフォルダー。</param>
    /// <returns>探すフォルダー。書いているファイルからの相対は含まない (解決器の既定の挙動)。</returns>
    /// <remarks>順序の理由は <see cref="CreateIncludeResolver"/> を見ること。</remarks>
    public static ImmutableArray<string> GetIncludeSearchPaths(
        CommandLineOptions options,
        EffectiveSettings settings,
        string? editorData)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        List<string> searchPaths = [.. settings.IncludePaths];

        if (options.UnityProjectPath is { } projectPath)
        {
            searchPaths.Add(projectPath);
            searchPaths.Add(Path.Combine(projectPath, "Assets"));
        }

        if (editorData is not null)
        {
            searchPaths.Add(UnityInstallation.GetCgIncludesDirectory(editorData));
            searchPaths.Add(Path.Combine(editorData, "Resources", "PackageManager", "BuiltInPackages"));
        }

        return [.. searchPaths];
    }

    /// <summary><c>Packages/&lt;パッケージ名&gt;/...</c> 形式の参照を解決する解決器を作る。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="editorData">Unity Editor のデータフォルダー。</param>
    /// <returns>作った解決器。どちらの指定も無ければ <see langword="null"/>。</returns>
    public static UnityPackageIncludeResolver? CreatePackageResolver(CommandLineOptions options, string? editorData)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.UnityProjectPath is { } project)
        {
            return UnityPackageIncludeResolver.ForProject(
                project,
                editorData,
                options.UnityGeneratedDirectory is { } generated ? Path.GetFullPath(generated) : null);
        }

        // プロジェクトの指定が無くても、Editor 同梱パッケージと、--unity-generate で書き出したパッケージは解決できる。
        // 順はプロジェクトがあるとき (ForProject) の、プロジェクトのフォルダーを除いたものと同じにする。
        List<string> roots = [];

        if (editorData is not null)
        {
            roots.Add(Path.Combine(editorData, "Resources", "PackageManager", "BuiltInPackages"));
        }

        if (options.UnityGeneratedDirectory is { } generatedDirectory)
        {
            roots.Add(Path.GetFullPath(Path.Combine(generatedDirectory, UnityIncludeGeneration.PackageCacheDirectory)));
        }

        return roots.Count > 0 ? new UnityPackageIncludeResolver(roots) : null;
    }

    /// <summary><c>#include</c> の解決器を組み立てる。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="editorData">Unity Editor のデータフォルダー。</param>
    /// <returns>組み立てた解決器。</returns>
    /// <remarks>
    /// <para>
    /// 探索順序は次のとおり。前にあるものが優先される。
    /// </para>
    /// <list type="number">
    ///   <item><description><c>#include</c> を書いているファイルからの相対 (解決器の既定の挙動)</description></item>
    ///   <item><description><c>--include-path</c> で指定されたパス</description></item>
    ///   <item><description>Unity プロジェクトのルートと <c>Assets</c></description></item>
    ///   <item><description>Unity Editor 同梱のヘッダ</description></item>
    ///   <item><description><c>Packages/&lt;パッケージ名&gt;/...</c> 形式の参照</description></item>
    /// </list>
    /// <para>
    /// プロジェクト側を Editor 同梱より先に置いているのは、
    /// 同名のヘッダをプロジェクトが用意している場合に、
    /// Unity 自身と同じくプロジェクト側が勝つようにするためである。
    /// </para>
    /// </remarks>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    public static IIncludeResolver CreateIncludeResolver(
        CommandLineOptions options,
        EffectiveSettings settings,
        string? editorData)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        ImmutableArray<string> searchPaths = GetIncludeSearchPaths(options, settings, editorData);

        // 読んでよい範囲を決める。シェーダーは信頼できる入力とは限らず、
        // 制限が無いと #include の 1 行で任意のファイルを読める。
        //
        // 根には探索パスに加えて、解析対象そのものを入れる。
        // Assets/Shaders/A.shader から "../Common.hlsl" と書くのは正当だからである。
        //
        // 解析対象が分からない場合は制限しない。
        // 「どこまでが対象か」を決められないまま境界を引くと、
        // 対象のすぐ隣にあるヘッダまで読めなくなる。
        // Unreal の仮想パスの割り当て先も、読んでよい範囲に入れる。探索パスには入れない
        // (Unreal は #include "Common.ush" をエンジンのフォルダーから探さない)。
        ImmutableDictionary<string, string> virtualPaths = settings.Environment == UnrealOptions.EnvironmentName
            ? CreateUnreal(settings).GetVirtualPathMappings()
            : ImmutableDictionary<string, string>.Empty;

        // Godot のシェーダーは、プロジェクト (project.godot のフォルダー) の中ならどこでも取り込める (res://... と、../ で上がる相対パス)。
        bool godot = settings.Environment == Semantics.Environments.GodotEnvironment.EnvironmentName;
        string[] godotRoots = godot
            ? [.. new[] { settings.Configuration.GodotProjectPath }
                .Concat(options.InputPaths.Select(p => Godot.GodotProject.FindRoot(InputRoot(p))))
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)]
            : [];

        IncludeBoundary boundary = options.InputPaths.IsEmpty
            ? IncludeBoundary.Unrestricted
            : new IncludeBoundary(
            [
                .. searchPaths,
                .. virtualPaths.Values,
                .. godotRoots,
                .. options.InputPaths.Select(InputRoot),

                // 設定ファイルを置いたフォルダーはプロジェクトの根である。解析対象から "../common/..." と上がっても、その中なら読む。
                .. settings.Configuration.FilePath is { } configurationPath && Path.GetDirectoryName(configurationPath) is { Length: > 0 } configurationDirectory
                    ? new[] { configurationDirectory }
                    : [],
            ]);

        List<IIncludeResolver> resolvers = [];

        // 仮想パス (/Engine/...) を先に引く。Windows では /Engine/... がドライブの直下と読まれうる。
        if (!virtualPaths.IsEmpty)
        {
            resolvers.Add(new UnrealVirtualPathResolver(virtualPaths, boundary));
        }

        // res://... は Godot のプロジェクトのフォルダーから引く。
        if (godot)
        {
            resolvers.Add(new Godot.GodotResourceIncludeResolver(settings.Configuration.GodotProjectPath, boundary));
        }

        resolvers.Add(new FileSystemIncludeResolver(searchPaths, boundary));

        // Packages/<パッケージ名>/... の形は実在するフォルダーではないため、
        // 通常のパス探索では解決できない。URP のシェーダーはこの形を多用する。
        if (CreatePackageResolver(options, editorData) is { } packages)
        {
            resolvers.Add(packages);
        }

        return new CompositeIncludeResolver([.. resolvers]);
    }

    /// <summary>解決できなかった <c>#include</c> の理由を述べる文を作る関数を作る。</summary>
    /// <param name="options">コマンドライン引数の解析結果。</param>
    /// <param name="settings">設定ファイルを反映した実行時の設定。</param>
    /// <returns>関数。</returns>
    /// <remarks>
    /// <para>
    /// Unity プロジェクトは推定しない。 解析は明示した設定で行う。
    /// 代わりに、指定していないために引けないものには、そのことと、解析対象の上で見つけたプロジェクトを添える。
    /// </para>
    /// <list type="bullet">
    ///   <item>読んでよい範囲の外にあった: その場所と、範囲を広げる指定</item>
    ///   <item><c>--unity-project</c> が無く、<c>Assets/...</c> / <c>Packages/...</c>: プロジェクトを指定すること</item>
    /// </list>
    /// <para>どれでもなければ <see langword="null"/> を返し、ルールの既定の文に任せる。</para>
    /// </remarks>
    private static Func<IncludeReference, string?> CreateUnresolvedIncludeDescriber(CommandLineOptions options, EffectiveSettings settings)
    {
        bool isUnity = settings.Environment == UnityAnalysisEnvironment.EnvironmentName;
        string? candidate = isUnity && options.UnityProjectPath is null ? UnityInstallation.FindProjectAbove(options.InputPaths) : null;
        Lazy<string?> editorData = new(() => ResolveEditorDataPath(options, settings));
        string projectHint = candidate is null
            ? "Unity プロジェクトとして解析する場合は --unity-project でプロジェクトのルートを指定してください。"
            : $"Unity プロジェクトとして解析する場合は --unity-project \"{candidate}\" を指定してください。";

        return include =>
        {
            string normalized = include.Path.Replace('\\', '/');

            if (include.OutsideBoundaryPath is { } outside)
            {
                bool inCandidate = candidate is not null
                    && Path.GetFullPath(outside).StartsWith(Path.GetFullPath(candidate) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

                return inCandidate ? projectHint : "読み込んでよい範囲の外にあるため読み込みません。読み込む場合は --include-path (設定ファイルは include-paths) に加えてください。";
            }

            if (isUnity
                && options.UnityProjectPath is null
                && (normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)))
            {
                return projectHint;
            }

            // Unity 同梱のヘッダ (UnityCG.cginc など) はフォルダーを付けずに .cginc で書く。
            // Editor が見つからなければ、ほかのヘッダを引けていても引けない (TOOL0004 にならず、CF0021 が並ぶ)。
            if (isUnity
                && !normalized.Contains('/', StringComparison.Ordinal)
                && normalized.EndsWith(".cginc", StringComparison.OrdinalIgnoreCase)
                && !HasEditorHeaders(editorData.Value))
            {
                return editorData.Value is null
                    ? $"{include.Path} は Unity Editor 同梱のヘッダですが、Unity Editor が見つかりません。--unity-editor で Editor のデータフォルダー (…/Editor/Data) を指定してください。"
                    : $"{include.Path} は Unity Editor 同梱のヘッダですが、Editor のデータフォルダー ({editorData.Value}) に同梱のヘッダがありません。--unity-editor で Editor のデータフォルダー (…/Editor/Data) を指定してください。";
            }

            return null;
        };

        static bool HasEditorHeaders(string? data)
            => data is not null && Directory.Exists(UnityInstallation.GetCgIncludesDirectory(data));
    }

    /// <summary>解析対象のパスから、読んでよい範囲の根にするフォルダーを決める。</summary>
    /// <param name="path">解析対象のパス。</param>
    /// <returns>フォルダーならそのもの、ファイルならそれを置いたフォルダー (絶対パス)。</returns>
    /// <remarks>フォルダーを付けずに渡したファイル (<c>shaderlyn Main.shader</c>) は作業フォルダーにある。絶対パスにせずにフォルダーを取ると空になり、根から外れる。</remarks>
    private static string InputRoot(string path)
    {
        string full;

        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }

        return Directory.Exists(full) ? full : Path.GetDirectoryName(full) ?? full;
    }

    /// <summary>
    /// Unreal Engine の環境で使う生成物のうち、利用者のファイルとしないもののパス。Unreal の環境でなければ空。
    /// 代わりの <c>Material.ush</c> と、頂点ファクトリの <c>VertexFactory.ush</c>・<c>ShaderlynVertexFactoryDefines.ush</c> である。
    /// </summary>
    /// <param name="settings">設定。</param>
    /// <returns>ファイルの絶対パス。</returns>
    private static ImmutableArray<string> GeneratedFilesOf(EffectiveSettings settings)
        => settings.Environment == UnrealOptions.EnvironmentName && CreateUnreal(settings).GeneratedDirectory is { } generated
            ?
            [
                .. new[] { Unreal.UnrealMaterialGenerator.FileName, Unreal.UnrealVertexFactories.FileName, Unreal.UnrealVertexFactories.DefinesFileName }
                    .Select(name => Path.GetFullPath(Path.Combine(generated, name))),
            ]
            : [];

    /// <summary>取り込んだファイルが、利用者に診断を報告できるファイルかを判定する関数を作成する。</summary>
    /// <remarks>
    /// 完全修飾パスを対象とし、Unity の Library・Editor データ・生成先と、
    /// <paramref name="generatedFiles"/> で指定された Unreal の生成物を除く。
    /// </remarks>
    public static Func<string, bool> CreateUserIncludePredicate(CommandLineOptions options, string? editorData, IReadOnlyCollection<string>? generatedFiles = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> external = [];

        if (options.UnityProjectPath is { } project)
        {
            external.Add(Path.Combine(project, "Library"));
        }

        if (editorData is not null)
        {
            external.Add(editorData);
        }

        // --unity-generate で書き出したものは、Library と Editor の写しである。
        if (options.UnityGeneratedDirectory is { } generated)
        {
            external.Add(Path.GetFullPath(generated));
        }


        IncludeBoundary externalRoots = new(external);

        return path => Path.IsPathFullyQualified(path)
                       && !(externalRoots.IsRestricted && externalRoots.Allows(path))
                       && generatedFiles?.Any(generated => string.Equals(path, generated, StringComparison.OrdinalIgnoreCase)) != true;
    }

    /// <summary><c>--define</c> の指定を環境の既定マクロへ適用する。</summary>
    /// <remarks>
    /// 値を省略した場合は DXC・FXC と同様に HLSL で <c>1</c>、glslang・slangc と同様に GLSL と Slang で空文字列を使用する。
    /// </remarks>
    public static ImmutableDictionary<string, string> BuildPredefinedMacros(string environment, ImmutableArray<string> defines)
        => ApplyDefines(
            environment == UnityAnalysisEnvironment.EnvironmentName
                ? UnityOptions.DefaultPredefinedMacros
                : ImmutableDictionary<string, string>.Empty,
            defines,
            DefaultDefineValue(environment));

    /// <summary>値を書かない <c>NAME</c> の値。GLSL と Slang は空、ほかは <c>1</c>。</summary>
    /// <param name="environment">環境の名前。</param>
    /// <returns>マクロの値。</returns>
    public static string DefaultDefineValue(string environment)
        => environment is Semantics.Environments.GlslEnvironment.EnvironmentName or Semantics.Environments.SlangEnvironment.EnvironmentName ? string.Empty : "1";

    /// <summary><c>NAME</c> / <c>NAME=VALUE</c> の指定をマクロの表へ重ねる。</summary>
    /// <param name="macros">元の表。</param>
    /// <param name="defines">指定。</param>
    /// <param name="defaultValue">値を書かない <c>NAME</c> の値 (<see cref="DefaultDefineValue"/>)。</param>
    /// <returns>重ねた表。</returns>
    public static ImmutableDictionary<string, string> ApplyDefines(ImmutableDictionary<string, string> macros, ImmutableArray<string> defines, string defaultValue = "1")
    {
        foreach (string define in defines)
        {
            int separator = define.IndexOf('=', StringComparison.Ordinal);

            (string name, string value) = separator < 0
                ? (define, defaultValue)
                : (define[..separator], define[(separator + 1)..]);

            if (name.Length > 0)
            {
                macros = macros.SetItem(name, value);
            }
        }

        return macros;
    }
}

/// <summary>Unity のシェーダーのコンパイラの選び方に関わる設定と、それぞれをどこから読んだか。</summary>
/// <param name="EditorVersion">Unity のバージョン。分からなければ <see langword="null"/>。</param>
/// <param name="EditorVersionSource">バージョンを読んだ場所。</param>
/// <param name="GraphicsApis">シェーダーをコンパイルする API。</param>
/// <param name="GraphicsApisSource">API を読んだ場所。</param>
/// <param name="DxcBackendApis">Shader Compiler Backend を DXC にした API。</param>
/// <param name="DxcBackendSource">Backend を読んだ場所。</param>
internal sealed record UnityCompilerSettings(
    string? EditorVersion,
    string EditorVersionSource,
    ImmutableArray<UnityGraphicsApi> GraphicsApis,
    string GraphicsApisSource,
    ImmutableArray<UnityGraphicsApi> DxcBackendApis,
    string DxcBackendSource)
{
    /// <summary>シェーダーをビルドするプラットフォーム。</summary>
    public ImmutableArray<UnityPlatform> Platforms { get; init; } = UnityPlatforms.All;

    /// <summary>プラットフォームを読んだ場所。</summary>
    public string PlatformsSource { get; init; } = "既定";

    /// <summary>Windows 以外のプラットフォームの API。</summary>
    public ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>> PlatformGraphicsApis { get; init; } =
        ImmutableDictionary<UnityPlatform, ImmutableArray<UnityGraphicsApi>>.Empty;

    /// <summary>Windows 以外のプラットフォームの API を読んだ場所。</summary>
    public ImmutableDictionary<UnityPlatform, string> PlatformGraphicsApisSource { get; init; } = ImmutableDictionary<UnityPlatform, string>.Empty;

    /// <summary>プロジェクトから読んだ、マクロを変える設定。</summary>
    public UnityGraphicsSettings GraphicsSettings { get; init; } = UnityGraphicsSettings.Default;
}
