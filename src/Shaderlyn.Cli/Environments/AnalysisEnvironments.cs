using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Cli.Environments;

// このツールが持つ環境の一覧。
// 環境は 1 つの CLI にまとめて持つ。 環境ごとの差はコードと表で、バイナリはほとんど大きくならない。分けると、配布物・VS Code 拡張・GitHub Action が環境の数だけ増える。
// 1 つのリポジトリで複数の環境を使うときも、設定ファイルの environment を切り替えるだけで済む。
// 自前のホストが足した環境 (HostEnvironment) は、組み込みの環境の後ろに並ぶ。
internal static class AnalysisEnvironments
{
    // 組み込みの環境の名前。
    public static ImmutableArray<string> BuiltInNames { get; } =
    [
        UnityAnalysisEnvironment.EnvironmentName,
        Semantics.Environments.HlslEnvironment.EnvironmentName,
        Unreal.UnrealOptions.EnvironmentName,
        GlslEnvironment.EnvironmentName,
        Semantics.Environments.GodotEnvironment.EnvironmentName,
        Semantics.Environments.SlangEnvironment.EnvironmentName,
        Semantics.Environments.WgslEnvironment.EnvironmentName,
    ];

    // 指定できる環境の名前。
    // hosts は自前のホストが足した環境。
    // 組み込みの名前と、足した環境の名前。
    public static ImmutableArray<string> Names(ImmutableArray<HostEnvironment> hosts)
        => [.. BuiltInNames, .. hosts.IsDefault ? [] : hosts.Select(h => h.Name)];

    // 自前のホストが足した環境を確かめる。
    // hosts は足した環境。
    // ArgumentException が発生する場合は 名前が組み込みの環境か、ほかの足した環境と重なっている。
    public static void Validate(ImmutableArray<HostEnvironment> hosts)
    {
        if (hosts.IsDefaultOrEmpty)
        {
            return;
        }

        HashSet<string> names = [.. BuiltInNames];

        foreach (HostEnvironment host in hosts)
        {
            ArgumentNullException.ThrowIfNull(host);

            if (string.IsNullOrWhiteSpace(host.Name) || !names.Add(host.Name))
            {
                throw new ArgumentException(
                    $"環境の名前 '{host.Name}' は使用できません。組み込みの環境 ({string.Join(", ", BuiltInNames)}) やほかの環境と重ならない名前にしてください。",
                    nameof(hosts));
            }
        }
    }

    // 設定から環境を作る。
    // settings は設定ファイルとコマンドラインを合わせた設定。足した環境も持つ。
    // environment は作った環境。
    // 知っている名前なら true。
    public static bool TryCreate(EffectiveSettings settings, [NotNullWhen(true)] out IAnalysisEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(settings);

        environment = settings.Environment switch
        {
            UnityAnalysisEnvironment.EnvironmentName => new UnityAnalysisEnvironment(SemanticsSetup.CreateUnity(settings)),
            Semantics.Environments.HlslEnvironment.EnvironmentName => new HlslAnalysisEnvironment(settings.Configuration),
            Unreal.UnrealOptions.EnvironmentName => CreateUnreal(settings),
            GlslEnvironment.EnvironmentName => new GlslAnalysisEnvironment(settings.Configuration),
            Semantics.Environments.GodotEnvironment.EnvironmentName => new GodotAnalysisEnvironment(settings.Configuration),
            Semantics.Environments.SlangEnvironment.EnvironmentName => new SlangAnalysisEnvironment(settings.Configuration),
            Semantics.Environments.WgslEnvironment.EnvironmentName => new WgslAnalysisEnvironment(),
            _ => settings.HostEnvironments.FirstOrDefault(h => h.Name == settings.Environment) is { } host
                ? host.CreateAnalysisEnvironment?.Invoke()
                  ?? new HlslAnalysisEnvironment(settings.Configuration, host.CreateEnvironment(), host.DisplayName, host.DefaultExtensions)
                : null,
        };

        return environment is not null;
    }

    // Unreal Engine の環境を作る。
    // settings は設定。
    // 環境。
    // 設定の units: に書いていない .usf は、C++ のシェーダーの登録 (--unreal-generate が書き出したもの) から単位を作る。
    private static HlslAnalysisEnvironment CreateUnreal(EffectiveSettings settings)
    {
        Unreal.UnrealOptions unreal = SemanticsSetup.CreateUnreal(settings);

        return new HlslAnalysisEnvironment(
            settings.Configuration,
            unreal.CreateEnvironment(HlslAnalysisEnvironment.BuildVariants(settings.Configuration, null)),
            "Unreal Engine",
            [".usf"],
            unreal.CreateRegisteredUnits(HlslAnalysisEnvironment.BuildVariants(settings.Configuration, null)));
    }

    // 知らない環境の名前を伝える文。
    // name は指定された名前。
    // hosts は自前のホストが足した環境。
    // 指定できる名前を添えた文。
    public static string DescribeUnknown(string name, ImmutableArray<HostEnvironment> hosts)
        => $"環境 '{name}' はありません。指定できる環境: {string.Join(", ", Names(hosts))}";
}
