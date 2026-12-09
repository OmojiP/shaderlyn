using System.Text.Json;
using Shaderlyn.Cli;

namespace Shaderlyn.Tests;

// Unity のヘッダを取り込めない環境のための既定のマクロ (UnityShaderStubs) の検証。
// 既定のマクロは、展開するときに定義が存在しない名前にだけ使用する。実物のヘッダが #if !defined(...) で確かめてから定義する名前も、実物の定義になる。
public sealed class UnityFallbackMacroTests : IDisposable
{
    private readonly string _workDirectory =
        Path.Combine(Path.GetTempPath(), $"shaderlyn-fallback-{Guid.NewGuid():N}");

    public UnityFallbackMacroTests() => Directory.CreateDirectory(_workDirectory);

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

    private async Task<string> AnalyzeAsync(string fileName, string code, params (string Path, string Content)[] headers)
    {
        foreach ((string headerPath, string content) in headers)
        {
            File.WriteAllText(Path.Combine(_workDirectory, headerPath), content);
        }

        string path = Path.Combine(_workDirectory, fileName);
        File.WriteAllText(path, code);
        StringWriter output = new();
        StringWriter error = new();
        await Program.RunAsync([path, "--format", "json", "--no-config"], BuiltInAnalyzers.All, output, error);
        Assert.True(error.ToString().Length == 0, error.ToString());
        return output.ToString();
    }

    // その識別子の報告を取り出す。
    private static string[] Reports(string output, string id)
    {
        using JsonDocument document = JsonDocument.Parse(output);
        return
        [
            .. document.RootElement.GetProperty("diagnostics").EnumerateArray()
                .Where(d => d.GetProperty("id").GetString() == id)
                .Select(d => d.GetProperty("message").GetString() ?? string.Empty),
        ];
    }

    private const string Shader = """
        Shader "Test/Instancing"
        {
            SubShader
            {
                Pass
                {
                    HLSLPROGRAM
                    #pragma vertex Vert
                    #pragma fragment Frag
                    #pragma multi_compile _ INSTANCING_ON
                    #include "Instancing.hlsl"
                    struct Attributes { float4 positionOS : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
                    struct Varyings { float4 positionCS : SV_Position; UNITY_VERTEX_INPUT_INSTANCE_ID };
                    Varyings Vert(Attributes input)
                    {
                        Varyings output = (Varyings)0;
                        UNITY_TRANSFER_INSTANCE_ID(input, output);
                        output.positionCS = input.positionOS;
                        return output;
                    }
                    float4 Frag(Varyings input) : SV_Target { return input.positionCS; }
                    ENDHLSL
                }
            }
        }
        """;

    // 実物のヘッダが、定義されていないことを確かめてから定義するマクロも、実物の定義で展開することを検証する。
    // Unity の UnityInstancing.hlsl の形。
    // UNITY_VERTEX_INPUT_INSTANCE_ID は #if !defined(...) の中で定義し、UNITY_TRANSFER_INSTANCE_ID は無条件に定義する。
    // 既定のマクロを先に定義していたときは、構造体に instanceID が入らず、インスタンシングを有効にした構成で CF0312 と報告していた。
    [Fact]
    public async Task 実物のヘッダが確かめてから定義するマクロは実物の定義で展開する()
    {
        string output = await AnalyzeAsync("Test.shader", Shader, ("Instancing.hlsl", """
            #if defined(INSTANCING_ON)
                #define DEFAULT_UNITY_VERTEX_INPUT_INSTANCE_ID uint instanceID : SV_InstanceID;
                #define UNITY_TRANSFER_INSTANCE_ID(input, output) output.instanceID = input.instanceID
            #else
                #define DEFAULT_UNITY_VERTEX_INPUT_INSTANCE_ID
                #define UNITY_TRANSFER_INSTANCE_ID(input, output)
            #endif
            #if !defined(UNITY_VERTEX_INPUT_INSTANCE_ID)
                #define UNITY_VERTEX_INPUT_INSTANCE_ID DEFAULT_UNITY_VERTEX_INPUT_INSTANCE_ID
            #endif
            """));

        Assert.Empty(Reports(output, "CF0312"));
        Assert.Empty(Reports(output, "SL1003"));
    }

    // ヘッダを取り込めない場合は、既定のマクロで展開することを検証する。
    [Fact]
    public async Task ヘッダが無い場合は既定のマクロで展開する()
    {
        string output = await AnalyzeAsync("Test.shader", Shader.Replace("#include \"Instancing.hlsl\"", string.Empty, StringComparison.Ordinal));

        Assert.Empty(Reports(output, "CF0312"));
        Assert.Empty(Reports(output, "SL1003"));
        Assert.Empty(Reports(output, "CF0310"));
    }
}
