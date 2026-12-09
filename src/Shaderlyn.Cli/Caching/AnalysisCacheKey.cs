using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;

namespace Shaderlyn.Cli.Caching;

// キャッシュした結果を使ってよいかを決める鍵。
// ファイルの内容以外で結果を変えうるものは、すべてここに入れる。入れ忘れた項目の症状は「設定を変えたのに指摘が変わらない」であり、利用者からは原因が全く見えない。迷ったら入れる。
// 余分に入れて困るのは、無駄に解析し直すことだけである。
// 解析ツールそのものの同一性は、組み立てられたアセンブリの識別子で見る。バージョン番号は開発中に変わらないため、ルールを直しても古い結果が出続けることになる。
// Module.ModuleVersionId はビルドのたびに変わるので、「直したのに指摘が消えない」を構造的に防げる。
internal static class AnalysisCacheKey
{
    // 鍵を計算する。
    // options はコマンドライン引数の解析結果。
    // settings は設定ファイルを反映した実行時の設定。
    // analyzers は実行するアナライザ。
    // 16 進数の文字列。
    public static string Compute(
        CommandLineOptions options,
        EffectiveSettings settings,
        ImmutableArray<DiagnosticAnalyzer> analyzers)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        StringBuilder material = new();

        AppendAnalyzerIdentity(material, analyzers, settings.HostEnvironments);
        AppendConfiguration(material, settings);
        AppendOptions(material, options, settings);

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString())));
    }

    // 解析ツールの同一性を書き出す。
    // material は書き出し先。
    // analyzers は実行するアナライザ。
    // hostEnvironments は自前のホストが足した環境。環境を作る関数のアセンブリも混ぜる。
    // 自作のアナライザを渡して実行する経路 (Program.RunAsync(string[], System.Collections.Immutable.ImmutableArray{Core.Analysis.DiagnosticAnalyzer}, TextWriter, TextWriter, CancellationToken) の第 2 引数) があるため、組み込みのアセンブリに加えて、渡されたアナライザのアセンブリと報告しうるルール ID も混ぜる。
    private static void AppendAnalyzerIdentity(
        StringBuilder material,
        ImmutableArray<DiagnosticAnalyzer> analyzers,
        ImmutableArray<HostEnvironment> hostEnvironments)
    {
        SortedSet<string> modules = new(StringComparer.Ordinal);

        // 組み込みの構成要素。どれか 1 つでも組み直されれば結果は変わりうる。
        AddModule(modules, typeof(Program).Assembly);
        AddModule(modules, typeof(Diagnostic).Assembly);
        AddModule(modules, typeof(ShaderCompilation).Assembly);
        AddModule(modules, typeof(Unity.UnityHlslEnvironment).Assembly);
        AddModule(modules, typeof(Unreal.UnrealOptions).Assembly);

        foreach (HostEnvironment host in hostEnvironments)
        {
            AddModule(modules, host.CreateEnvironment.Method.Module.Assembly);
        }

        SortedSet<string> ruleIds = new(StringComparer.Ordinal);

        foreach (DiagnosticAnalyzer analyzer in analyzers)
        {
            AddModule(modules, analyzer.GetType().Assembly);

            foreach (DiagnosticDescriptor descriptor in analyzer.SupportedDiagnostics)
            {
                ruleIds.Add(descriptor.Id);
            }
        }

        material.AppendLine("analyzer");

        foreach (string module in modules)
        {
            material.AppendLine(module);
        }

        foreach (string ruleId in ruleIds)
        {
            material.AppendLine(ruleId);
        }
    }

    // アセンブリの識別子を加える。
    // modules は加える先。
    // assembly は対象のアセンブリ。
    // 識別子を取れない環境では、代わりに完全名を使う。鍵が緩くなるのは避けたいが、取れないことを理由にキャッシュ全体を使えなくするほどではない。
    private static void AddModule(SortedSet<string> modules, Assembly assembly)
    {
        try
        {
            modules.Add(assembly.ManifestModule.ModuleVersionId.ToString("N"));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            modules.Add(assembly.FullName ?? assembly.GetName().Name ?? "unknown");
        }
    }

    // 設定ファイルの内容を書き出す。
    // material は書き出し先。
    // settings は設定ファイルを反映した実行時の設定。
    // 設定ファイルは中身をそのまま混ぜる。重要度の上書き・ルールごとの設定・利用者定義のルールは、どれも指摘の内容を変える。項目ごとに拾うと、設定の書式が増えたときに拾い忘れる。
    private static void AppendConfiguration(StringBuilder material, EffectiveSettings settings)
    {
        material.AppendLine("configuration");

        if (settings.Configuration.FilePath is not { } filePath)
        {
            material.AppendLine("(none)");
            return;
        }

        material.AppendLine(filePath);

        try
        {
            material.AppendLine(File.ReadAllText(filePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 読めない設定ファイルは、読めないという事実を鍵に混ぜる。
            material.AppendLine($"(unreadable: {ex.GetType().Name})");
        }
    }

    // コマンドライン引数のうち、解析結果を変えるものを書き出す。
    // material は書き出し先。
    // options はコマンドライン引数の解析結果。
    // settings は設定ファイルを反映した実行時の設定。
    // 出力形式や終了コードの閾値は入れない。これらは解析そのものを変えないため、入れると --format text と --format json でキャッシュが別々になるだけで、得るものが無い。
    // Unity Editor のパスは、推定した結果を入れる。指定が無い場合はインストール済みのものから選ぶため、Editor を入れ替えると、指定を変えていなくても読まれるヘッダが変わる。
    private static void AppendOptions(
        StringBuilder material,
        CommandLineOptions options,
        EffectiveSettings settings)
    {
        material.AppendLine("options");
        material.AppendLine(settings.Environment);
        material.AppendLine(settings.Profile);
        material.AppendLine(options.UnityProjectPath ?? "(none)");
        material.AppendLine(SemanticsSetup.ResolveEditorDataPath(options, settings) ?? "(none)");

        // コンパイラの選び方は、Unity プロジェクトの設定 (バージョン、API、Backend) でも変わる。
        if (settings.Environment == Environments.UnityAnalysisEnvironment.EnvironmentName)
        {
            UnityCompilerSettings compiler = SemanticsSetup.ResolveUnityCompilerSettings(settings);
            material.AppendLine(compiler.EditorVersion ?? "(unknown)");
            material.AppendLine(string.Join(",", compiler.GraphicsApis));
            material.AppendLine(string.Join(",", compiler.DxcBackendApis));
        }

        material.AppendLine(
            (options.MaxSymbolVariants ?? SemanticsOptions.DefaultMaxSymbolVariants).ToString(
                System.Globalization.CultureInfo.InvariantCulture));

        material.AppendLine("include-paths");

        foreach (string includePath in settings.IncludePaths)
        {
            material.AppendLine(includePath);
        }

        material.AppendLine("defines");

        foreach (string define in settings.Defines)
        {
            material.AppendLine(define);
        }
    }
}
