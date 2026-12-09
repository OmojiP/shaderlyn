using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.Configuration;

namespace Shaderlyn.Cli.Environments;

// 解析設定。同じ設定ファイルと同じ環境で解析するファイルを、その設定と一緒に持つ。
// Options はこの解析設定のコマンドラインの指定 (設定ファイルと環境を決めた写し)。
// Settings はこの解析設定で使う設定 (設定ファイルとコマンドラインの指定を合わせたもの)。
// Environment はこの解析設定の環境。
// Files は解析するファイル。
internal sealed record AnalysisSetting(
    CommandLineOptions Options,
    EffectiveSettings Settings,
    IAnalysisEnvironment Environment,
    ImmutableArray<string> Files);

// 解析するファイルを、解析設定 (設定ファイルと環境の組。AnalysisSetting) ごとに分ける。
// ファイルごとに、一番近い設定ファイルを使う (言語サーバーと同じ決まり)。--config を指定すれば、すべてのファイルにその設定ファイルを使う。--no-config なら使わない。
// 環境は設定ファイル (かコマンドライン) の指定に従う。
//  ただし、その環境が集める拡張子でないファイルのうち、HLSL 以外の言語 (GLSL・Godot・Slang・WGSL) の拡張子のものは、その言語の環境で読む。
// Unity のプロジェクトにある .wgsl は WGSL として読み、.hlsl (Unity では取り込まれる側) は今までどおり単体では読まない。
// 環境を決めていなければ、Unreal Engine の .usf は Unreal Engine の環境で読む (EnvironmentForFile)。
internal static class AnalysisSettings
{
    // ほかの用途と重なる拡張子。拡張子だけでは言語を決めず、その言語の環境を指定したときだけ読む。
    // .mesh は GLSL のメッシュシェーダーの拡張子だが、Unity のメッシュのアセット (中身は YAML) と同じである。
    // Unity の組み込みのパッケージにもあり、GLSL として読むと構文エラーを並べてしまう。LanguageByExtension より前に置く (静的なフィールドは書いた順に作られる)。
    private static readonly FrozenSet<string> AmbiguousExtensions =
        new[] { ".mesh" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // 拡張子から、HLSL 以外の言語の環境の名前への対応。
    private static readonly FrozenDictionary<string, string> LanguageByExtension =
        WgslAnalysisEnvironment.Extensions.Select(x => (Extension: x, Name: Semantics.Environments.WgslEnvironment.EnvironmentName))
        .Concat(GlslAnalysisEnvironment.Extensions.Select(x => (Extension: x, Name: Semantics.Environments.GlslEnvironment.EnvironmentName)))
        .Concat(GodotAnalysisEnvironment.Extensions.Select(x => (Extension: x, Name: Semantics.Environments.GodotEnvironment.EnvironmentName)))
        .Concat(SlangAnalysisEnvironment.Extensions.Select(x => (Extension: x, Name: Semantics.Environments.SlangEnvironment.EnvironmentName)))
        .Where(p => !AmbiguousExtensions.Contains(p.Extension))
        .ToFrozenDictionary(p => p.Extension, p => p.Name, StringComparer.OrdinalIgnoreCase);

    // 拡張子から、その言語の環境の名前を引く (HLSL 以外の言語だけ)。
    // extension は拡張子 (.vert など)。
    // 環境の名前。HLSL の拡張子や、ほかの用途と重なる拡張子 (.mesh) なら null。
    // VS Code 拡張も、CLI と同じくこれで GLSL などのファイルの環境を決める。
    public static string? LanguageFor(string extension)
        => LanguageByExtension.TryGetValue(extension, out string? language) ? language : null;

    // 拡張子から、環境を決めていないときに使う HLSL の環境の名前への対応。
    // .usf・.ush は Unreal Engine だけが使う拡張子なので、設定ファイルが無くても Unreal Engine の環境で読む。
    // HLSL の言語の表 (LanguageByExtension) とは、使う条件が違う。GLSL などは HLSL の環境では読めないので、設定の環境 (Unity など) が何であってもその言語で読む。
    // .usf は HLSL なので、どの HLSL の環境でも読める。環境を決めていれば (environment: hlsl など) その環境を優先し、この表は環境を決めていないときにだけ使う。
    private static readonly FrozenDictionary<string, string> HlslEnvironmentByExtension =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".usf"] = Unreal.UnrealOptions.EnvironmentName,
            [".ush"] = Unreal.UnrealOptions.EnvironmentName,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // 取り込まれる側の拡張子。フォルダーから集めたときは単体で解析しない (environment: unreal が .usf だけを集めるのと同じ)。
    private static readonly FrozenSet<string> HeaderExtensions =
        new[] { ".ush" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // 環境を決めていないとき、拡張子から HLSL の環境の名前を引く (.usf・.ush → unreal)。
    // extension は拡張子。
    // 環境の名前。表に無い拡張子なら null。
    // 言語サーバーは、設定ファイルに environment が無いときにこれで .usf・.ush の環境を決める。ShaderRuleVerifier の拡張子の対応も、これと同じになるようテストで確かめる。
    public static string? HlslEnvironmentFor(string extension)
        => HlslEnvironmentByExtension.TryGetValue(extension, out string? environment) ? environment : null;

    // CLI で、1 つのファイルを解析する環境を決める。
    // extension は拡張子。
    // configured は設定ファイル (とコマンドライン) で決まる環境の名前。設定ファイルの環境を作れなかったら null。
    // configuredExtensions はその環境がフォルダーから集める拡張子。
    // environmentChosen は環境を決めているか (設定ファイルの environment か --environment がある)。
    // explicitFile はコマンドラインで直接指定したファイルか。false ならフォルダーから集めたもの。
    // 環境の名前。単体では解析しないなら null。
    // 順に次で決める。
    // 設定の環境が集める拡張子なら、設定の環境。
    // 直接指定したファイルで、環境を決めていれば、設定の環境 (拡張子に関わらず)。
    // GLSL・Godot・Slang・WGSL の拡張子なら、その言語の環境。
    // 環境を決めていなければ、HlslEnvironmentFor の環境 (フォルダーから集めた .ush は除く)。
    // 直接指定したファイルなら、設定の環境。それ以外は単体では解析しない (Unity のプロジェクトの .hlsl など)。
    public static string? EnvironmentForFile(
        string extension, string? configured, ImmutableArray<string> configuredExtensions, bool environmentChosen, bool explicitFile)
    {
        if (configured is not null && configuredExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return configured;
        }

        if (configured is not null && explicitFile && environmentChosen)
        {
            return configured;
        }

        if (LanguageFor(extension) is { } language)
        {
            return language;
        }

        // 設定ファイルの環境を作れなかったとき (知らない環境の名前) は、その下の HLSL のファイルを解析しない。
        if (configured is null)
        {
            return null;
        }

        if (!environmentChosen && HlslEnvironmentFor(extension) is { } hlsl && (explicitFile || !HeaderExtensions.Contains(extension)))
        {
            return hlsl;
        }

        return explicitFile ? configured : null;
    }

    // 言語サーバーで、開いたファイルを設定の環境とは別の環境で解析するかを決める。
    // extension は拡張子。
    // configuredExtensions は設定の環境が集める拡張子。
    // environmentChosen は環境を決めているか (設定ファイルの environment がある)。
    // 別に使う環境の名前。設定の環境で解析するなら null。
    // GLSL などの拡張子は、設定の環境が集めなければその言語で解析する (環境を決めていても)。.usf・.ush は、環境を決めていなければ Unreal Engine で解析する。
    // CLI でファイルを直接指定したときと同じである。
    public static string? EnvironmentForOpenedFile(string extension, ImmutableArray<string> configuredExtensions, bool environmentChosen)
    {
        if (configuredExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        return LanguageFor(extension) ?? (environmentChosen ? null : HlslEnvironmentFor(extension));
    }

    // フォルダーから集める拡張子。どの設定ファイルがどの環境を指していても取りこぼさないよう、すべての環境の拡張子を集める。
    // hosts は足した環境。
    // 拡張子。
    public static ImmutableArray<string> DiscoveryExtensions(ImmutableArray<HostEnvironment> hosts)
        =>
        [
            .. new[] { ".shader", ".compute", ".hlsl", ".usf" }
                .Concat(LanguageByExtension.Keys)
                .Concat(AmbiguousExtensions)
                .Concat(hosts.IsDefault ? [] : hosts.SelectMany(h => h.DefaultExtensions))
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];

    // ファイルを解析設定に分ける。
    // original は設定を作る前のコマンドラインの指定 (写しの元)。
    // primary は最初の解析対象から探した設定ファイルで作った解析設定 (今までの 1 つの設定と環境)。AnalysisSetting.Files は使わない。
    // hosts は足した環境。
    // files は集めたファイル。
    // explicitFiles はコマンドラインで直接指定したファイル。拡張子に関わらず、設定の環境で読む (環境を決めていなければ、ほかの言語の拡張子はその言語で読む)。
    // unusableConfigurations は環境を作れなかった設定ファイル (知らない環境の名前を書いたものなど) の問題。その設定ファイルの下の HLSL のファイルは解析しないので、理由を伝えるために返す。
    // 解析設定。最初の解析設定の環境のものが先頭に来る。
    public static ImmutableArray<AnalysisSetting> Build(
        CommandLineOptions original,
        AnalysisSetting primary,
        ImmutableArray<HostEnvironment> hosts,
        ImmutableArray<string> files,
        IReadOnlySet<string> explicitFiles,
        out ImmutableArray<Core.Diagnostics.Diagnostic> unusableConfigurations)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(primary);

        List<Core.Diagnostics.Diagnostic> problems = [];
        string primaryConfig = FullPathOrEmpty(primary.Settings.Configuration.FilePath);

        // 設定ファイルごとの、設定の指定する環境。最初の解析設定の設定ファイルは、作ったものをそのまま使う。
        Dictionary<string, AnalysisSetting?> byConfig = new(StringComparer.OrdinalIgnoreCase) { [primaryConfig] = primary };
        Dictionary<(string Config, string Environment), List<string>> assigned = [];
        Dictionary<string, string?> configurationByDirectory = new(StringComparer.OrdinalIgnoreCase);

        foreach (string file in files)
        {
            string config = FullPathOrEmpty(ConfigurationFor(original, primary, file, configurationByDirectory));

            if (!byConfig.TryGetValue(config, out AnalysisSetting? configured))
            {
                configured = byConfig[config] = Create(original.For(config.Length == 0 ? null : config, environment: null), hosts, problems);
            }

            bool environmentChosen = original.Environment is not null || configured?.Settings.Configuration.Environment is not null;
            string? environment = EnvironmentForFile(
                Path.GetExtension(file),
                configured?.Environment.Name,
                configured?.Environment.DefaultExtensions ?? [],
                environmentChosen,
                explicitFiles.Contains(file));

            // どの環境も読まない拡張子 (Unity のプロジェクトの .hlsl など)。今までどおり単体では解析しない。
            if (environment is null)
            {
                continue;
            }

            if (!assigned.TryGetValue((config, environment), out List<string>? list))
            {
                assigned[(config, environment)] = list = [];
            }

            list.Add(file);
        }

        ImmutableArray<AnalysisSetting>.Builder groups = ImmutableArray.CreateBuilder<AnalysisSetting>();

        foreach (((string config, string environment), List<string> list) in assigned
                     .OrderBy(p => p.Key.Config == primaryConfig && p.Key.Environment == primary.Environment.Name ? 0 : 1)
                     .ThenBy(p => p.Key.Config, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(p => p.Key.Environment, StringComparer.Ordinal))
        {
            AnalysisSetting? group = byConfig[config] is { } configured && configured.Environment.Name == environment
                ? configured
                : Create(original.For(config.Length == 0 ? null : config, environment), hosts, problems);

            if (group is not null)
            {
                groups.Add(group with { Files = [.. list] });
            }
        }

        unusableConfigurations = [.. problems];
        return groups.ToImmutable();
    }

    // 設定ファイルのパスを、比べられる形 (絶対パス) にする。
    // 絶対パス。無ければ空文字列。
    private static string FullPathOrEmpty(string? path) => path is null ? string.Empty : Path.GetFullPath(path);

    // そのファイルに使う設定ファイルを決める。
    // original はコマンドラインの指定。
    // primary は最初の解析設定。
    // file はファイル。
    // byDirectory はフォルダーごとに見つけた設定ファイル (覚えておく先)。同じフォルダーのファイルで上へ辿り直さない。
    // 設定ファイルのパス。使わないなら null。
    private static string? ConfigurationFor(CommandLineOptions original, AnalysisSetting primary, string file, Dictionary<string, string?> byDirectory)
    {
        if (original.NoConfig || original.ConfigPath is not null)
        {
            return primary.Settings.Configuration.FilePath;
        }

        if (Path.GetDirectoryName(file) is not { } directory)
        {
            return null;
        }

        if (!byDirectory.TryGetValue(directory, out string? found))
        {
            byDirectory[directory] = found = ConfigurationLoader.FindConfigurationFile(directory);
        }

        return found;
    }

    // 指定から設定と環境を作る。
    // options は設定ファイルと環境を決めた指定。
    // hosts は足した環境。
    // problems は環境を作れなかったとき、その設定ファイルの問題を足す先。
    // 解析設定 (ファイルは空)。環境を作れなければ null。
    // 環境を作れないのは、設定ファイルに知らない環境の名前を書いたときである。設定の問題 (EffectiveSettings.ConfigurationDiagnostics) に、書いた行への報告が入っている。
    // 黙って捨てると、その設定ファイルの下のファイルが理由も無く解析されなくなる。
    private static AnalysisSetting? Create(CommandLineOptions options, ImmutableArray<HostEnvironment> hosts, List<Core.Diagnostics.Diagnostic> problems)
    {
        EffectiveSettings settings = EffectiveSettings.Create(options, hosts);

        if (AnalysisEnvironments.TryCreate(settings, out IAnalysisEnvironment? environment))
        {
            return new AnalysisSetting(options, settings, environment, []);
        }

        problems.AddRange(settings.ConfigurationDiagnostics);
        return null;
    }
}
