using System.Collections.Immutable;
using System.Text.Json;
using Shaderlyn.Cli;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>コンパイラの結果を実測したコードの検査。Unity の Vulkan 向けのコンパイルと、DXC 1.10・FXC 10.1 を対象にする。</summary>
public sealed class MeasuredCodeTests
{
    private static readonly string[] Versions = ["2022.3", "6.3", "6.6"];

    /// <summary>同じ条件でコンパイルするコードの組。</summary>
    /// <param name="Environment"><c>unity</c>・<c>dxc</c>・<c>fxc</c> のいずれか。</param>
    /// <param name="Target">Unity ではファイルの拡張子、それ以外ではシェーダーのターゲット。</param>
    /// <param name="Prefix">すべてのコードに共通の先頭。</param>
    /// <param name="Suffix">すべてのコードに共通の末尾。</param>
    /// <param name="Cases">コードと、エラーのルール ID。Unity では <see cref="Versions"/> の順に並べる。コンパイルできる場合は空。</param>
    private sealed record Group(string Environment, string Target, string Prefix, string Suffix, string[][] Cases);

    private static readonly Group[] Groups = JsonSerializer.Deserialize<Group[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "environments", "measured.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static TheoryData<int, string, string> Conditions
    {
        get
        {
            TheoryData<int, string, string> data = [];

            foreach ((int index, Group group) in Groups.Index())
            {
                foreach (string version in group.Environment == "unity" ? Versions : [string.Empty])
                {
                    data.Add(index, group.Target, version);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public void コンパイラが誤りにするコードだけを報告する(int index, string target, string version)
    {
        Group group = Groups[index];
        int column = Math.Max(Array.IndexOf(Versions, version), 0) + 1;
        string[] differences = new string[group.Cases.Length];

        Parallel.For(0, group.Cases.Length, i =>
        {
            string code = group.Prefix + group.Cases[i][0] + group.Suffix;
            ImmutableArray<Diagnostic> diagnostics = group.Environment == "unity" ? AnalyzeUnity(code, target, "vulkan", version) : AnalyzeHlsl(code, target, group.Environment == "fxc" ? HlslCompiler.Fxc : HlslCompiler.Dxc);
            string actual = string.Join(' ', diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct().Order(StringComparer.Ordinal));
            differences[i] = actual == group.Cases[i][column] ? string.Empty : $"{code}\n  期待 [{group.Cases[i][column]}] 結果 [{actual}]";
        });

        Assert.True(differences.All(d => d.Length == 0), string.Join('\n', differences.Where(d => d.Length > 0)));
    }

    /// <summary>1 つのグラフィックス API を対象にする Unity のプロジェクトとして解析する。</summary>
    internal static ImmutableArray<Diagnostic> AnalyzeUnity(string code, string extension, string api, string version)
    {
        UnityOptions options = new()
        {
            EditorVersion = version,
            GraphicsApis = [UnityGraphicsApis.TryParse(api, out UnityGraphicsApi parsed) ? parsed : throw new ArgumentException(api, nameof(api))],
        };
        SourceText text = SourceText.From(code, Path.Combine("Assets", "Test" + extension));
        ShaderCompilation compilation = extension == ".compute"
            ? UnityCompilation.CreateForHlsl(text, new SemanticsOptions(), options)
            : UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), new SemanticsOptions(), options);

        return new AnalyzerDriver(BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }

    private static ImmutableArray<Diagnostic> AnalyzeHlsl(string code, string profile, HlslCompiler compiler)
    {
        Assert.True(HlslShaderTarget.TryParse(profile, out HlslShaderTarget? target));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with { Target = target, EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry", Stage: target.Value.Stage)] };
        ShaderCompilation compilation = ShaderCompilation.Create(text, [unit], text, new HlslEnvironment(new() { Compiler = compiler }), ShaderSourceInfo.None);

        return new AnalyzerDriver(BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }
}
