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

// コマンドライン引数から意味解析の設定を組み立てる。
// include の探索順序を決めるのがこの型の主な仕事である。順序を誤ると、プロジェクトが上書きしたはずのヘッダではなくUnity 同梱のヘッダが読まれ、解析結果が実際のビルドと食い違う。
internal static class SemanticsSetup
{
    // コマンドライン引数と設定ファイルから意味解析の設定を作る。
    // options はコマンドライン引数の解析結果。
    // settings は設定ファイルを反映した実行時の設定。
    // syntaxTimings は構文木を作る段ごとの時間を受け取る先。null の場合は測らない。
    // 意味解析の設定。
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

    // 実行時設定から、Unity の環境の設定を作る。
    // settings は設定ファイルとコマンドラインを合わせた設定。
    // Unity の環境の設定。
    // 知らないプロファイルの名前は既定 (URP) にする。名前の検査は設定を読む側で済ませている。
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
            DxcBackendApis = compiler.DxcBackendApis,
        };
    }

    // Unity のシェーダーのコンパイラの選び方に関わる設定 (バージョン、API、Shader Compiler Backend) を決める。
    // settings は設定ファイルとコマンドラインを合わせた設定。
    // 決めた設定と、それぞれをどこから読んだか。
    // 設定ファイルの unity: の指定が勝つ。無ければ Unity プロジェクトの設定ファイルを読む。
    // それも無ければ、バージョンは不明 (どのバージョンの結果も並べる)、API は DX11 と DX12、Backend は FXC。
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

        (ImmutableArray<UnityGraphicsApi> apis, string apisSource) = !configuredApis.IsEmpty
            ? (configuredApis, FromConfiguration)
            : !project.GraphicsApis.IsEmpty
                ? (project.GraphicsApis, FromProject)
                : (UnityGraphicsApis.Default, FromDefault);

        (ImmutableArray<UnityGraphicsApi> dxc, string dxcSource) = configuration.UnityShaderCompilerBackend switch
        {
            "dxc" => ([.. apis.Where(api => api != UnityGraphicsApi.Direct3D11)], FromConfiguration),
            "fxc" => ([], FromConfiguration),
            _ => !project.DxcBackendApis.IsEmpty ? (project.DxcBackendApis, FromProject) : ([], FromDefault),
        };

        return new UnityCompilerSettings(version, versionSource, apis, apisSource, dxc, dxcSource);
    }

    // 実行時設定から、Unreal の環境の設定を作る。
    // settings は設定ファイルとコマンドラインを合わせた設定。
    // Unreal の環境の設定。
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
            Compiler = configuration.HlslCompiler == "fxc" ? HlslCompiler.Fxc : HlslCompiler.Dxc,
            LanguageVersion = (HlslLanguageVersion)(configuration.HlslVersion ?? 2018),

            // バージョンを書いていなければ、エンジンの設定に合わせてシェーダーごとに決める (UE 5.5 の PC は、グローバルシェーダーが 2021)。
            FollowEngineLanguageVersion = configuration.HlslVersion is null,
            Enable16BitTypes = configuration.HlslEnable16BitTypes == true,
            PermutationAxes = configuration.UnrealPermutations == true,
        };
    }

    // Unity Editor のデータフォルダーを決める。
    // options はコマンドライン引数の解析結果。
    // データフォルダー。見つからない場合は null。
    // settings は設定ファイルを反映した実行時の設定。Unity 以外の環境では探さない。
    // 明示的な指定を最優先し、無ければプロジェクトから推定する。プロジェクトの指定も無い場合は、インストール済みのもので代用する。ローカルでの実行を「引数なしでもそれなりに動く」状態にしておくためである。
    // 公開しているのは、結果のキャッシュの鍵に混ぜるためである。推定の結果が変われば読まれるヘッダが変わるので、指定を変えていなくても解析し直さなければならない。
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

    // Unity Editor のデータフォルダーを決め、--unity-generate で書き出したものを使ったかも返す。
    // options はコマンドライン引数の解析結果。
    // settings は設定ファイルを反映した実行時の設定。
    // データフォルダー (見つからなければ null) と、それが書き出したものか。
    // --unity-editor (か unity: editor) の指定と、プロジェクトと同じバージョンの Editor があれば、それを使う。
    // どちらも無く、unity: generated の中に Editor のヘッダがあれば、それを使う。
    // 書き出したものはプロジェクトと同じバージョンの Editor から写したものなので、違うバージョンのインストール済みの Editor より先に使う。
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

    // unity: generated の中の Editor のデータフォルダー。Editor のヘッダが無ければ null。
    // options はコマンドライン引数の解析結果。
    // データフォルダー。
    internal static string? GeneratedEditorData(CommandLineOptions options)
    {
        if (options.UnityGeneratedDirectory is not { } generated)
        {
            return null;
        }

        string data = Path.GetFullPath(Path.Combine(generated, UnityIncludeGeneration.EditorDataDirectory));
        return Directory.Exists(UnityInstallation.GetCgIncludesDirectory(data)) ? data : null;
    }

    // #include を探すフォルダーを、優先する順に返す。
    // options はコマンドライン引数の解析結果。
    // settings は設定ファイルを反映した実行時の設定。
    // editorData はUnity Editor のデータフォルダー。
    // 探すフォルダー。書いているファイルからの相対は含まない (解決器の既定の挙動)。
    // 順序の理由は CreateIncludeResolver を見ること。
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

    // Packages/<パッケージ名>/... 形式の参照を解決する解決器を作る。
    // options はコマンドライン引数の解析結果。
    // editorData はUnity Editor のデータフォルダー。
    // 作った解決器。どちらの指定も無ければ null。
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

    // #include の解決器を組み立てる。
    // options はコマンドライン引数の解析結果。
    // editorData はUnity Editor のデータフォルダー。
    // 組み立てた解決器。
    // 探索順序は次のとおり。前にあるものが優先される。
    // #include を書いているファイルからの相対 (解決器の既定の挙動)
    // --include-path で指定されたパス
    // Unity プロジェクトのルートと Assets
    // Unity Editor 同梱のヘッダ
    // Packages/<パッケージ名>/... 形式の参照
    // プロジェクト側を Editor 同梱より先に置いているのは、同名のヘッダをプロジェクトが用意している場合に、Unity 自身と同じくプロジェクト側が勝つようにするためである。
    // settings は設定ファイルを反映した実行時の設定。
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

    // 解決できなかった #include の理由を述べる文を作る関数を作る。
    // options はコマンドライン引数の解析結果。
    // settings は設定ファイルを反映した実行時の設定。
    // 関数。
    // Unity プロジェクトは推定しない。 解析は明示した設定で行う。代わりに、指定していないために引けないものには、そのことと、解析対象の上で見つけたプロジェクトを添える。
    // 読んでよい範囲の外にあった: その場所と、範囲を広げる指定
    // --unity-project が無く、Assets/... / Packages/...: プロジェクトを指定すること
    // どれでもなければ null を返し、ルールの既定の文に任せる。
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

    // 解析対象のパスから、読んでよい範囲の根にするフォルダーを決める。
    // path は解析対象のパス。
    // フォルダーならそのもの、ファイルならそれを置いたフォルダー (絶対パス)。
    // フォルダーを付けずに渡したファイル (shaderlyn Main.shader) は作業フォルダーにある。絶対パスにせずにフォルダーを取ると空になり、根から外れる。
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

    // Unreal Engine の環境で使う生成物のうち、利用者のファイルとしないもののパス。Unreal の環境でなければ空。
    // 代わりの Material.ush と、頂点ファクトリの VertexFactory.ush・ShaderlynVertexFactoryDefines.ush である。
    // settings は設定。
    // ファイルの絶対パス。
    private static ImmutableArray<string> GeneratedFilesOf(EffectiveSettings settings)
        => settings.Environment == UnrealOptions.EnvironmentName && CreateUnreal(settings).GeneratedDirectory is { } generated
            ?
            [
                .. new[] { Unreal.UnrealMaterialGenerator.FileName, Unreal.UnrealVertexFactories.FileName, Unreal.UnrealVertexFactories.DefinesFileName }
                    .Select(name => Path.GetFullPath(Path.Combine(generated, name))),
            ]
            : [];

    // 取り込んだファイルのうち、利用者が書いて直せるものを判定する関数を作る。
    // options はコマンドライン引数の解析結果。
    // editorData はUnity Editor のデータフォルダー。
    // generatedFiles はUnreal Engine の生成物のうち、利用者のファイルとしないもののパス。無ければ null。
    // パスを受け取り、利用者のファイルなら true を返す関数。
    // 直せないのは Unity と外部パッケージのヘッダだけである。
    // プロジェクトの Library (Package Manager が展開した PackageCache) と、Unity Editor に同梱のヘッダ (CGIncludes と同梱パッケージ) がそれに当たる。
    // それ以外は利用者のファイルとする。Assets の下の共通の .hlsl、Packages に埋め込んだパッケージ、file: で参照するローカルのパッケージ、--include-path の下のヘッダである。
    // 絶対パスでないもの (先に差し込むスタブなど) は利用者のファイルとしない。実在するファイルではない。
    // Unreal Engine の代わりの Material.ush (--unreal-generate がテンプレートの穴を既定値で埋めたもの) も利用者のファイルとしない。その中の報告は利用者には直せない。
    // uniform buffer の宣言などほかの生成物は、利用者のコードと重なる宣言 (CF0314) を報告するので、利用者のファイルのままにする。
    // 頂点ファクトリの生成物 (VertexFactory.ush・ShaderlynVertexFactoryDefines.ush) も同じく利用者のファイルとしない。
    // 利用者のファイルとすると、その定義は解析しているファイルの定義の記録にも入る。
    // 同じ名前を Material.ush などで #ifndef を使って既定の値で定義すると、そちらは読み飛ばした分岐の定義なので記録に入らない。
    // 定義が 1 つしか無いように見え、#if USE_INSTANCE_CULLING を定義ごとの値の条件として読めず、頂点ファクトリの値を並べ直していた。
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

    // --define の指定を、環境の既定のマクロへ重ねる。
    // environment は環境の名前。Unity なら Unity の既定のマクロに重ね、それ以外は何も無いところに重ねる。
    // defines はNAME または NAME=VALUE 形式の指定。
    // 定義済みマクロの表。
    // 値を省略した場合は、HLSL (Unity・Unreal を含む) では 1 とみなす。DXC・FXC の -D と同じ規則である。GLSL と Slang では空とみなす。
    // glslang と slangc の -D は、値を書かなければ空のマクロにする (2026-11-14 に確かめた。-DFOO の #if FOO == 1 は、どちらも前処理の式の誤りになる)。
    // 汎用の HLSL 環境の、DXC が定義するマクロは環境が足す。
    public static ImmutableDictionary<string, string> BuildPredefinedMacros(string environment, ImmutableArray<string> defines)
        => ApplyDefines(
            environment == UnityAnalysisEnvironment.EnvironmentName
                ? UnityOptions.DefaultPredefinedMacros
                : ImmutableDictionary<string, string>.Empty,
            defines,
            DefaultDefineValue(environment));

    // 値を書かない NAME の値。GLSL と Slang は空、ほかは 1。
    // environment は環境の名前。
    // マクロの値。
    public static string DefaultDefineValue(string environment)
        => environment is Semantics.Environments.GlslEnvironment.EnvironmentName or Semantics.Environments.SlangEnvironment.EnvironmentName ? string.Empty : "1";

    // NAME / NAME=VALUE の指定をマクロの表へ重ねる。
    // macros は元の表。
    // defines は指定。
    // defaultValue は値を書かない NAME の値 (DefaultDefineValue)。
    // 重ねた表。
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

// Unity のシェーダーのコンパイラの選び方に関わる設定と、それぞれをどこから読んだか。
// EditorVersion はUnity のバージョン。分からなければ null。
// EditorVersionSource はバージョンを読んだ場所。
// GraphicsApis はシェーダーをコンパイルする API。
// GraphicsApisSource はAPI を読んだ場所。
// DxcBackendApis はShader Compiler Backend を DXC にした API。
// DxcBackendSource はBackend を読んだ場所。
internal sealed record UnityCompilerSettings(
    string? EditorVersion,
    string EditorVersionSource,
    ImmutableArray<UnityGraphicsApi> GraphicsApis,
    string GraphicsApisSource,
    ImmutableArray<UnityGraphicsApi> DxcBackendApis,
    string DxcBackendSource);
