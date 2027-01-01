using System.Collections.Immutable;
using System.Text.Json;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>Unity に付属する DXC がコンパイルに失敗するコードの検査。期待値は、Unity 2022.3・6.3・6.6 の DXC の実測に基づく。</summary>
public sealed class UnityDxcLimitTests
{
    private static readonly string[] Versions = ["2022.3", "6.3", "6.6"];

    /// <summary>同じ条件でコンパイルするコードの組。</summary>
    /// <param name="Api">グラフィックス API。</param>
    /// <param name="Stage"><c>main</c> のステージ。</param>
    /// <param name="Native16">16 ビットの型を有効にするか。</param>
    /// <param name="Require"><c>#pragma require</c> の値。</param>
    /// <param name="Cases">コードと、<see cref="Versions"/> の順に並べたエラーのルール ID。コンパイルできるバージョンでは空。</param>
    private sealed record Group(string Api, string Stage, bool Native16, string Require, string[][] Cases);

    private static readonly Group[] Groups = JsonSerializer.Deserialize<Group[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "environments", "unity-dxc.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static TheoryData<int, string> Conditions
    {
        get
        {
            TheoryData<int, string> data = [];

            foreach (int group in Enumerable.Range(0, Groups.Length))
            {
                foreach (string version in Versions)
                {
                    data.Add(group, version);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public void 付属するDXCが誤りにするコードだけを報告する(int index, string version)
    {
        Group group = Groups[index];
        int column = Array.IndexOf(Versions, version) + 1;
        string[] differences = new string[group.Cases.Length];

        Parallel.For(0, group.Cases.Length, i =>
        {
            string actual = string.Join(' ', Analyze(group, group.Cases[i][0], version).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct().Order(StringComparer.Ordinal));
            differences[i] = actual == group.Cases[i][column] ? string.Empty : $"{group.Cases[i][0]}\n  期待 [{group.Cases[i][column]}] 結果 [{actual}]";
        });

        Assert.True(differences.All(d => d.Length == 0), string.Join('\n', differences.Where(d => d.Length > 0)));
    }

    private static ImmutableArray<Diagnostic> Analyze(Group group, string code, string version)
    {
        string api = group.Api == "d3d12" ? "dx12" : group.Api;
        string require = group.Require + (group.Native16 ? " Native16Bit" : string.Empty);

        if (group.Stage == "cs")
        {
            return MeasuredCodeTests.AnalyzeUnity($"#pragma kernel main\n#pragma use_dxc vulkan d3d12\n#pragma require {require}\n{code}\n", ".compute", api, version);
        }

        string stages = group.Stage switch
        {
            "vs" => "#pragma vertex main\n#pragma fragment ff",
            "gs" => "#pragma vertex vv\n#pragma geometry main\n#pragma fragment ff",
            _ => "#pragma vertex vv\n#pragma fragment main",
        };
        string vertex = group.Stage == "vs" ? string.Empty : "float4 vv(float4 v:POSITION):SV_Position{return v;}";
        string fragment = group.Stage == "ps" ? string.Empty : "float4 ff():SV_Target{return 1;}";

        return MeasuredCodeTests.AnalyzeUnity(
            $"Shader \"Test\"{{SubShader{{Pass{{\nHLSLPROGRAM\n#pragma target 5.0\n#pragma use_dxc vulkan d3d12\n#pragma require {require}\n{stages}\n{code}\n{vertex}\n{fragment}\nENDHLSL\n}}}}}}\n",
            ".shader",
            api,
            version);
    }

    /// <summary>不定の値の検証は DXIL だけで行うため、DXC で SPIR-V だけを出力する構成では誤りにならない。</summary>
    [Theory]
    [InlineData("vulkan", "")]
    [InlineData("dx12", "CF0510 HL0607")]
    public void DXILの検証の誤りはDirect3Dだけで報告する(string api, string expected)
    {
        const string code = """
            #pragma kernel main
            #pragma use_dxc
            float a, b, c;
            RWStructuredBuffer<float> o;
            [numthreads(1, 1, 1)] void main()
            {
                float weights[3] = { a, b, c };
                float sum = 0;
                float x;
                [unroll]
                for (int i = 0; i < 4; i++)
                    sum += weights[i];
                o[0] = sum;
                o[1] = x * a;
            }
            """;

        string actual = string.Join(' ', MeasuredCodeTests.AnalyzeUnity(code, ".compute", api, "6.3")
            .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(expected, actual);
    }
}
