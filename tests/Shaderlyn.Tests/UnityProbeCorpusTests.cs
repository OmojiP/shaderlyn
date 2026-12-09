using System.Collections.Immutable;
using System.Text;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

// Unity のコンパイラの判定 (UnityCompilerSelection) を、Unity で実測した結果と照らし合わせる。
// 実測の結果はリポジトリに入れない。
//  ShaderProbePack を入れた Unity プロジェクトを並べたフォルダー(p20223 / p63 / p66_dxc など) を、環境変数 SHADERLYN_UNITY_PROBE に渡したときだけ動く。
// 各プロジェクトの ShaderProbeCompileMatrix_<版>_<構成>.md は、パスと構成ごとに、Unity がどのコンパイラでコンパイルしたか (FXC / DXC / error) を記録している。
// 構成 dx11 の表の D3D の列を DX11 の判定と、dx12 の表の D3D の列と Vulkan の列を DX12 と Vulkan の判定と比べる。
// Metal の列は、6.5 以前の 16 ビットの型のエラー (SPIRV-Cross) が混じるので比べない。
// 表は enum のエラーの有無で FXC と DXC を見分けているので、enum を使うシェーダーだけを比べる。
// 違いの一覧は、フォルダーの隣に report-unity-probe.txt として書き出す。
public sealed class UnityProbeCorpusTests(ITestOutputHelper output)
{
    // 実測の結果の置き場所を渡す環境変数。
    private const string ProbeVariable = "SHADERLYN_UNITY_PROBE";

    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void Unityで実測したコンパイラと判定が一致する()
    {
        string? root = TestPaths.FromEnvironment(ProbeVariable);

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            _output.WriteLine($"{ProbeVariable} が存在しないため飛ばします。");
            return;
        }

        List<string> mismatches = [];
        int compared = 0;

        foreach (string project in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            UnityProjectSettings settings = UnityProjectSettings.Read(project);

            if (settings.EditorVersion is not { } version)
            {
                continue;
            }

            foreach (string config in (string[])["dx11", "dx12"])
            {
                string matrix = Path.Combine(project, $"ShaderProbeCompileMatrix_{version}_{config}.md");

                if (File.Exists(matrix))
                {
                    compared += Compare(project, version, config, matrix, settings, mismatches);
                }
            }
        }

        StringBuilder report = new();
        report.AppendLine($"比べた数: {compared}、違い: {mismatches.Count}");
        mismatches.ForEach(m => report.AppendLine(m));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(root).TrimEnd('\\', '/'))!, "report-unity-probe.txt"), report.ToString());
        _output.WriteLine(report.ToString());

        Assert.True(compared > 0, "比べる行がありませんでした。");
        Assert.Empty(mismatches);
    }

    // 1 つの表を比べる。
    // 比べた数。
    private static int Compare(
        string project,
        string version,
        string config,
        string matrixPath,
        UnityProjectSettings settings,
        List<string> mismatches)
    {
        string[] lines = File.ReadAllLines(matrixPath);
        string? header = lines.FirstOrDefault(l => l.StartsWith("| Shader |", StringComparison.Ordinal));

        if (header is null)
        {
            return 0;
        }

        string[] columns = Cells(header);
        int d3d = Array.FindIndex(columns, c => c == (config == "dx11" ? "D3D11" : "D3D12"));
        d3d = d3d >= 0 ? d3d : Array.IndexOf(columns, "D3D");
        int vulkan = Array.IndexOf(columns, "Vulkan");

        UnityOptions options = new()
        {
            EditorVersion = version,
            GraphicsApis = [UnityGraphicsApi.Direct3D11, UnityGraphicsApi.Direct3D12, UnityGraphicsApi.Vulkan],
            DxcBackendApis = settings.DxcBackendApis,
        };

        Dictionary<string, (ImmutableArray<ImmutableArray<HlslCompileTarget>> Passes, List<string> Labels)> shaders = new(StringComparer.Ordinal);
        int compared = 0;

        foreach (string line in lines.Where(l => l.StartsWith("| `", StringComparison.Ordinal)))
        {
            string[] cells = Cells(line);
            string shader = cells[0].Trim('`');
            string pass = cells[1];
            ImmutableHashSet<string> keywords = cells[2] == "(none)" ? [] : [.. cells[2].Split(' ', StringSplitOptions.RemoveEmptyEntries)];

            if (!shaders.TryGetValue(shader, out var entry))
            {
                string path = Path.Combine(project, "Assets", "ShaderProbePack", "ShaderProbePack", shader.Replace('/', Path.DirectorySeparatorChar));

                // 表は enum のエラーの有無で FXC と DXC を見分ける。enum を使わないシェーダーは、通れば DXC と記録される。
                if (!File.Exists(path) || !File.ReadAllText(path).Contains("enum ", StringComparison.Ordinal))
                {
                    continue;
                }

                entry = (Analyze(path, options), []);
                shaders[shader] = entry;
            }

            if (!entry.Labels.Contains(pass))
            {
                entry.Labels.Add(pass);
            }

            int index = entry.Labels.IndexOf(pass);

            if (index >= entry.Passes.Length)
            {
                continue;
            }

            ImmutableArray<HlslCompileTarget> targets = entry.Passes[index];
            string where = $"{Path.GetFileName(project)} {config} {shader} {pass} [{cells[2]}]";

            compared += Check(where, config == "dx11" ? "dx11" : "dx12", cells[d3d], targets, keywords, mismatches);

            if (config == "dx12" && vulkan >= 0)
            {
                compared += Check(where, "vulkan", cells[vulkan], targets, keywords, mismatches);
            }
        }

        return compared;
    }

    // 1 つの欄を比べる。
    // 比べたら 1。
    private static int Check(
        string where,
        string platform,
        string actual,
        ImmutableArray<HlslCompileTarget> targets,
        ImmutableHashSet<string> keywords,
        List<string> mismatches)
    {
        HlslCompileTarget[] applied = [.. targets.Where(t => t.Platform == platform && t.AppliesTo(keywords))];
        string expected = applied.Length != 1
            ? $"({applied.Length} 個)"
            : !applied[0].IsUsable
                ? "error"
                : applied[0].Dialect.Compiler == HlslCompiler.Dxc ? "DXC" : "FXC";

        string observed = actual.StartsWith("DXC", StringComparison.Ordinal) ? "DXC"
            : actual.StartsWith("FXC", StringComparison.Ordinal) ? "FXC"
            : "error";

        // 使えない API のコンパイル先は、コンパイルを省くか、作っても使わない (表では error か DXC)。
        if (expected != observed && !(expected == "error" && observed == "DXC"))
        {
            mismatches.Add($"{where} {platform}: 実測 {actual} / 判定 {expected} ({string.Join("; ", applied.Select(t => t.Describe()))})");
        }

        return 1;
    }

    // シェーダーをパスごとのコンパイル先にする。
    private static ImmutableArray<ImmutableArray<HlslCompileTarget>> Analyze(string path, UnityOptions options)
    {
        SourceText text = SourceText.Load(path);
        ShaderCompilation compilation = UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text),
            new SemanticsOptions { IncludeResolver = new CFamily.Preprocessing.FileSystemIncludeResolver([]) },
            options);

        return [.. compilation.Programs.Select(p => p.Tree.Hlsl().CompileTargets)];
    }

    // 表の 1 行を欄に分ける。
    private static string[] Cells(string line)
        => [.. line.Trim().Trim('|').Split('|').Select(c => c.Trim())];
}
