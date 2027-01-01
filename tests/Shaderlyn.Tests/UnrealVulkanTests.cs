using System.Collections.Immutable;
using System.Text.Json;
using Shaderlyn.CFamily.Parsing;
using Shaderlyn.Cli;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.LanguageServer;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Unreal;

namespace Shaderlyn.Tests;

/// <summary>Unreal Engine の Vulkan (SM6) の検査。期待値は、UE 5.5.4 の ShaderCompileWorker で両方のシェーダープラットフォーム向けにコンパイルした結果に基づく。</summary>
public sealed class UnrealVulkanTests : IDisposable
{
    private readonly string _workDirectory = Path.Combine(Path.GetTempPath(), "shaderlyn-unreal-vulkan-" + Guid.NewGuid().ToString("N"));

    public UnrealVulkanTests() => Write("Engine/Build/Build.version", """{ "MajorVersion": 5, "MinorVersion": 5, "PatchVersion": 4 }""");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_workDirectory, recursive: true);
        }
        catch (IOException)
        {
            // 後始末の失敗はテスト結果に影響させない。
        }
    }

    /// <summary>同じステージでコンパイルするコードの組。</summary>
    /// <param name="Stage"><c>main</c> のステージ。</param>
    /// <param name="Native16">16 ビットの型を有効にするか。</param>
    /// <param name="Cases">コード、Vulkan でのエラーのルール ID、Direct3D 12 でのエラーのルール ID (確認していない場合は <see langword="null"/>)。</param>
    private sealed record Group(string Stage, bool Native16, string?[][] Cases);

    private static readonly Group[] Groups = JsonSerializer.Deserialize<Group[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "environments", "unreal-vulkan.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static TheoryData<int, string> Conditions
    {
        get
        {
            TheoryData<int, string> data = [];

            foreach (int group in Enumerable.Range(0, Groups.Length))
            {
                data.Add(group, "VULKAN_SM6");
                data.Add(group, "PCD3D_SM6");
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public void シェーダープラットフォームごとに誤りになるコードだけを報告する(int index, string platform)
    {
        Group group = Groups[index];
        int column = platform == "VULKAN_SM6" ? 1 : 2;
        string[] differences = new string[group.Cases.Length];

        Parallel.For(0, group.Cases.Length, i =>
        {
            string actual = string.Join(' ', Analyze(group.Cases[i][0]!, group, platform).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct().Order(StringComparer.Ordinal));
            differences[i] = group.Cases[i][column] is not { } expected || actual == expected ? string.Empty : $"{group.Cases[i][0]}\n  期待 [{expected}] 結果 [{actual}]";
        });

        Assert.True(differences.All(d => d.Length == 0), string.Join('\n', differences.Where(d => d.Length > 0)));
    }

    /// <summary>エンジンは、使用しない変数と定数バッファーをコンパイルの前に取り除く。</summary>
    [Theory]
    [InlineData("Texture2D t : register(T0); float4 main() : SV_Target { return 1; }", false)]
    [InlineData("Texture2D t : register(T0); float4 other() { return t.Load(0); } float4 main() : SV_Target { return 1; }", false)]
    [InlineData("Texture2D t : register(T0); float4 other() { return t.Load(0); } float4 main() : SV_Target { return other(); }", true)]
    [InlineData("cbuffer C { float4 a : packoffset(c1); float4 b : packoffset(c0); } float4 main() : SV_Target { return 1; }", false)]
    [InlineData("cbuffer C { float4 a : packoffset(c1); float4 b : packoffset(c0); } float4 main() : SV_Target { return b; }", true)]
    public void 使用しない宣言はVulkanの制限を報告しない(string code, bool reported)
        => Assert.Equal(reported, Analyze(code, new Group("ps", false, []), "VULKAN_SM6").Any(d => d.Id == "UE0005"));

    /// <summary>エンジンの確認していないバージョンでは、どのバージョンの DXC でも誤りになるものだけを報告する。</summary>
    [Theory]
    [InlineData("float4 main() : SV_Target { return IsHelperLane(); }", false, false)]
    [InlineData("float4 main() : SV_Target { SamplerState s = SamplerDescriptorHeap[0]; Texture2D t = ResourceDescriptorHeap[0]; return t.Sample(s, 0); }", true, false)]
    [InlineData("float4 main() : SV_Target { return AddUint64(uint2(1, 2), uint2(3, 4)).xyxy; }", true, true)]
    public void 確認していないエンジンでは共通の制限だけを報告する(string code, bool measured, bool other)
    {
        Group group = new("ps", false, []);
        Assert.Equal(measured, Analyze(code, group, "VULKAN_SM6").Any(d => d.Id == "UE0005"));

        Write("Engine/Build/Build.version", """{ "MajorVersion": 5, "MinorVersion": 7, "PatchVersion": 0 }""");
        Assert.Equal(other, Analyze(code, group, "VULKAN_SM6").Any(d => d.Id == "UE0005"));
    }

    /// <summary>コンパイラのマクロは、設定したシェーダープラットフォームで決まる。</summary>
    [Fact]
    public async Task シェーダープラットフォームのマクロを定義する()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              shader-platform: VULKAN_SM6
            """);
        Write("Macros.usf", """
            #if !COMPILER_VULKAN || !VULKAN_PROFILE_SM6 || COMPILER_HLSL || SM6_PROFILE
            float4 Broken = undefined;
            #endif
            row_major float4 V;
            float4 MainPS() : SV_Target0 { return V; }
            """);
        string file = Path.Combine(_workDirectory, "Macros.usf");

        Assert.Contains("エラー 0 件", (await RunAsync(file)).Output, StringComparison.Ordinal);
        Assert.Contains("シェーダープラットフォーム: VULKAN_SM6", (await RunAsync("--env", file)).Output, StringComparison.Ordinal);
    }

    /// <summary>エンジンは、行頭の <c>COMPILER_DEFINE</c> を <c>#define</c> に置き換える。</summary>
    [Fact]
    public void COMPILER_DEFINEで定義したマクロを展開する()
        => Assert.Empty(Analyze(
            "COMPILER_DEFINE MARK(N)\n\tCOMPILER_DEFINE VALUE 2\n#define SIZE(N) MARK(N)\nSIZE(4)\nfloat4 main() : SV_Target { return VALUE; }",
            new Group("ps", false, []), "VULKAN_SM6"));

    /// <summary>生成したときと別のシェーダープラットフォームで解析する場合は、生成し直すように伝える。</summary>
    [Fact]
    public void 別のシェーダープラットフォームの生成物を使用しない()
    {
        string engine = Path.Combine(_workDirectory, "Engine");
        string generated = Path.Combine(_workDirectory, "Generated");
        Directory.CreateDirectory(Path.Combine(engine, "Source"));
        Directory.CreateDirectory(generated);
        UnrealGenerationStamp.Write(generated, engine, projectDirectory: null, [Path.Combine(engine, "Source")], "VULKAN_SM6");

        Assert.Equal("VULKAN_SM6", UnrealGenerationStamp.ReadShaderPlatform(generated));
        Assert.False(UnrealGenerationStamp.Check(generated, "VULKAN_SM6")!.IsStale);

        UnrealGenerationStaleness other = UnrealGenerationStamp.Check(generated, "PCD3D_SM6")!;
        Assert.True(other.IsStale);
        Assert.Contains("VULKAN_SM6", other.Describe(), StringComparison.Ordinal);
    }

    private const string BothPlatforms = """
        version: 1
        environment: unreal
        unreal:
          engine: Engine
          generated: Generated
          shader-platform: [PCD3D_SM6, VULKAN_SM6]
        """;

    /// <summary>条件付きの宣言は、プラットフォームのマクロで決まる。</summary>
    private const string PlatformErrors = """
        #if COMPILER_VULKAN
        float4 V = vulkanOnly;
        #else
        float4 D = direct3DOnly;
        #endif
        float4 B = both;
        #define MODE COMPILER_VULKAN
        float4 MainPS() : SV_Target0 { return 0; }
        """;

    /// <summary>複数のシェーダープラットフォームで解析し、共通の指摘は 1 件にまとめる。キャッシュの記録は分ける。</summary>
    [Fact]
    public async Task 複数のシェーダープラットフォームの指摘をまとめる()
    {
        Write(".shaderlyn.yaml", BothPlatforms);
        Write("Both.usf", PlatformErrors);
        string file = Path.Combine(_workDirectory, "Both.usf");
        string cache = Path.Combine(_workDirectory, "cache.json");
        string first = (await RunAsync("--cache", cache, file)).Output;

        Assert.Matches(@"'vulkanOnly'.*\s+\(VULKAN_SM6 の場合\)", first);
        Assert.Matches(@"'direct3DOnly'.*\s+\(PCD3D_SM6 の場合\)", first);
        Assert.DoesNotMatch(@"'both'.*\s+\(.*の場合\)", first);
        Assert.Contains("エラー 3 件", first, StringComparison.Ordinal);
        Assert.Contains("1 ファイル", first, StringComparison.Ordinal);
        Assert.Equal(first, (await RunAsync("--cache", cache, file)).Output);
        Assert.Equal(2, JsonDocument.Parse(File.ReadAllText(cache)).RootElement.GetProperty("files").GetArrayLength());

        string environment = (await RunAsync("--env", file)).Output;
        Assert.Contains("シェーダープラットフォーム: PCD3D_SM6", environment, StringComparison.Ordinal);
        Assert.Contains("シェーダープラットフォーム: VULKAN_SM6", environment, StringComparison.Ordinal);
    }

    /// <summary>どちらかのシェーダープラットフォームで成り立つ条件は、成り立たない条件として報告しない。</summary>
    [Fact]
    public async Task 一方で成り立つ条件を成り立たない条件として報告しない()
    {
        Write("Both.usf", """
            #if COMPILER_VULKAN && SM6_PROFILE
            #elif COMPILER_VULKAN
            #elif SM6_PROFILE
            #endif
            float4 MainPS() : SV_Target0 { return 0; }
            """);
        Write(".shaderlyn.yaml", BothPlatforms);

        Assert.DoesNotContain("の場合)", (await RunAsync(Path.Combine(_workDirectory, "Both.usf"))).Output, StringComparison.Ordinal);
    }

    /// <summary>生成物はシェーダープラットフォームごとのフォルダーに書き出し、ないものは伝える。</summary>
    [Fact]
    public async Task シェーダープラットフォームごとに生成する()
    {
        Write(".shaderlyn.yaml", BothPlatforms);
        Write("Both.usf", "float4 MainPS() : SV_Target0 { return 0; }");
        Directory.CreateDirectory(Path.Combine(_workDirectory, "Engine", "Source"));
        string config = Path.Combine(_workDirectory, ".shaderlyn.yaml");
        string generated = Path.Combine(_workDirectory, "Generated");

        Assert.Equal(ExitCode.Success, (await RunAsync("--config", config, "--unreal-generate", generated)).Code);
        Assert.Equal("PCD3D_SM6", UnrealGenerationStamp.ReadShaderPlatform(Path.Combine(generated, "PCD3D_SM6")));
        Assert.Equal("VULKAN_SM6", UnrealGenerationStamp.ReadShaderPlatform(Path.Combine(generated, "VULKAN_SM6")));

        string file = Path.Combine(_workDirectory, "Both.usf");
        StringWriter errors = new();
        await Program.RunAsync([file], BuiltInAnalyzers.All, TextWriter.Null, errors);
        Assert.Equal(string.Empty, errors.ToString());

        Directory.Delete(Path.Combine(generated, "VULKAN_SM6"), recursive: true);
        await Program.RunAsync([file], BuiltInAnalyzers.All, TextWriter.Null, errors);
        Assert.Contains("VULKAN_SM6 の生成物のフォルダーがありません", errors.ToString(), StringComparison.Ordinal);
    }

    /// <summary>言語サーバーも、指定したすべてのシェーダープラットフォームで解析する。</summary>
    [Fact]
    public void 言語サーバーで複数のシェーダープラットフォームを解析する()
    {
        Write(".shaderlyn.yaml", BothPlatforms);
        AnalysisSession session = new(_workDirectory);
        string[] messages = [.. session.Analyze(SourceText.From(PlatformErrors, Path.Combine(_workDirectory, "Both.usf")), AnalysisDepth.Full).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.GetMessage())];

        Assert.Equal(3, messages.Length);
        Assert.Single(messages, m => m.Contains("vulkanOnly", StringComparison.Ordinal) && m.EndsWith("(VULKAN_SM6 の場合)", StringComparison.Ordinal));
        Assert.Single(messages, m => m.EndsWith("(PCD3D_SM6 の場合)", StringComparison.Ordinal));
    }

    private ImmutableArray<Diagnostic> Analyze(string code, Group group, string platform)
    {
        Assert.True(HlslShaderTarget.TryParse(group.Stage + "_6_6", out HlslShaderTarget? target));
        UnrealOptions options = new()
        {
            EngineDirectory = Path.Combine(_workDirectory, "Engine"),
            ShaderPlatform = platform,
            LanguageVersion = HlslLanguageVersion.Hlsl2021,
            Enable16BitTypes = group.Native16,
        };
        SourceText text = SourceText.From(code, "Test.usf");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with { Target = target, EntryPoints = [new ShaderEntryPoint("main", "設定ファイルの entry", Stage: target.Value.Stage)] };

        return new AnalyzerDriver(BuiltInAnalyzers.All).Analyze(ShaderCompilation.Create(text, [unit], text, options.CreateEnvironment(), ShaderSourceInfo.None).CreateAnalysisTarget());
    }

    private void Write(string relativePath, string content)
    {
        string path = Path.Combine(_workDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static async Task<(ExitCode Code, string Output)> RunAsync(params string[] args)
    {
        StringWriter output = new();
        ExitCode code = await Program.RunAsync(args, BuiltInAnalyzers.All, output, TextWriter.Null);
        return (code, output.ToString());
    }
}
