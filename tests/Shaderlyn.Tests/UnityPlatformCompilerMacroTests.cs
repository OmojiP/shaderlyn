using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>構成の API とコンパイラに合わせて <c>UNITY_PLATFORM_*</c> と <c>UNITY_COMPILER_*</c> を定義することの検証。</summary>
/// <remarks>分岐の中に存在しないメンバーの参照 (CF0312) を書き、その分岐を解析する構成があるかを見る。</remarks>
public sealed class UnityPlatformCompilerMacroTests
{
    /// <summary>Metal の構成は macOS、それ以外の構成は Windows のマクロを定義することを検証する。</summary>
    [Theory]
    [InlineData("dx11,dx12", "#ifdef UNITY_PLATFORM_OSX", false)]
    [InlineData("metal", "#ifdef UNITY_PLATFORM_OSX", true)]
    [InlineData("metal", "#ifdef UNITY_PLATFORM_WINDOWS", false)]
    [InlineData("dx12,metal", "#ifdef UNITY_PLATFORM_OSX", true)]
    [InlineData("dx12,metal", "#if defined(UNITY_PLATFORM_OSX) && defined(SHADER_API_D3D11)", false)]
    [InlineData("dx12,metal", "#if defined(UNITY_PLATFORM_WINDOWS) && defined(SHADER_API_METAL)", false)]
    [InlineData("vulkan,glcore", "#ifdef UNITY_PLATFORM_WINDOWS", true)]
    public void プラットフォームのマクロはAPIで決まる(string apis, string condition, bool reported)
    {
        Assert.Equal(reported, Reports(new UnityOptions { EditorVersion = "6.3", GraphicsApis = Apis(apis) }, string.Empty, condition));
    }

    /// <summary>HLSLPROGRAM では <c>UNITY_COMPILER_HLSL</c> を定義しないことを検証する。</summary>
    [Fact]
    public void HLSLPROGRAMではUNITY_COMPILER_HLSLを定義しない()
    {
        Assert.False(Reports(new UnityOptions { EditorVersion = "6.3" }, string.Empty, "#ifdef UNITY_COMPILER_HLSL"));
    }

    /// <summary>構成のコンパイル先がすべて DXC の場合に <c>UNITY_COMPILER_DXC</c> を定義することを検証する。</summary>
    [Theory]
    [InlineData("dx11,dx12", "", "#ifdef UNITY_COMPILER_DXC", false)]
    [InlineData("dx11,dx12", "#pragma use_dxc", "#ifndef UNITY_COMPILER_DXC", false)]
    [InlineData("dx11,dx12", "#pragma never_use_dxc", "#ifdef UNITY_COMPILER_DXC", false)]
    [InlineData("dx12,vulkan", "#pragma use_dxc vulkan", "#if defined(UNITY_COMPILER_DXC) && defined(SHADER_API_VULKAN)", true)]
    [InlineData("dx12,vulkan", "#pragma use_dxc vulkan", "#if defined(UNITY_COMPILER_DXC) && defined(SHADER_API_D3D11)", false)]
    [InlineData("dx12,vulkan", "#pragma use_dxc vulkan", "#if !defined(UNITY_COMPILER_DXC) && defined(SHADER_API_VULKAN)", false)]
    [InlineData("dx12", "#pragma multi_compile _ UNITY_DEVICE_SUPPORTS_NATIVE_16BIT", "#if defined(UNITY_COMPILER_DXC) && defined(UNITY_DEVICE_SUPPORTS_NATIVE_16BIT)", true)]
    [InlineData("dx12", "#pragma multi_compile _ UNITY_DEVICE_SUPPORTS_NATIVE_16BIT", "#if defined(UNITY_COMPILER_DXC) && !defined(UNITY_DEVICE_SUPPORTS_NATIVE_16BIT)", false)]
    public void UNITY_COMPILER_DXCはコンパイル先で決まる(string apis, string pragma, string condition, bool reported)
    {
        Assert.Equal(reported, Reports(new UnityOptions { EditorVersion = "6.3", GraphicsApis = Apis(apis) }, pragma, condition));
    }

    /// <summary>DX11 と DX12 でコンパイラが違う場合は、<c>UNITY_COMPILER_DXC</c> の両方の分岐を検査することを検証する。</summary>
    /// <remarks>6.6 で Shader Compiler Backend を DXC にしたプロジェクトは、DX12 だけを DXC でコンパイルする。DX11 は FXC のまま。DX12 の構成は <c>SHADER_API_DX12</c> で見分ける。</remarks>
    [Theory]
    [InlineData("#ifdef UNITY_COMPILER_DXC", true)]
    [InlineData("#ifndef UNITY_COMPILER_DXC", true)]
    [InlineData("#if defined(UNITY_COMPILER_DXC) && defined(SHADER_API_VULKAN)", false)]
    public void DX11とDX12でコンパイラが違えば両方の分岐を検査する(string condition, bool reported)
    {
        Assert.Equal(reported, Reports(Unity66DxcProject, string.Empty, condition));
    }

    /// <summary><c>UNITY_COMPILER_DXC</c> の分岐は、DXC のコンパイル先だけで検査することを検証する。</summary>
    [Theory]
    [InlineData("#ifdef UNITY_COMPILER_DXC", false)]
    [InlineData("#ifndef UNITY_COMPILER_DXC", true)]
    public void UNITY_COMPILER_DXCの分岐はDXCのコンパイル先で検査する(string condition, bool reported)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            Unity66DxcProject,
            string.Empty,
            condition,
            "enum Mode { ModeA, ModeB }; Mode m = ModeA; return m == ModeB ? 1 : 0;");

        Assert.Equal(reported, diagnostics.Any(d => d.Id == "HL0003"));
    }

    private static UnityOptions Unity66DxcProject { get; } = new()
    {
        EditorVersion = "6.6",
        GraphicsApis = Apis("dx11,dx12,vulkan"),
        DxcBackendApis = [UnityGraphicsApi.Direct3D12],
    };

    private static ImmutableArray<UnityGraphicsApi> Apis(string names)
        => [.. names.Split(',').Select(name => UnityGraphicsApis.TryParse(name, out UnityGraphicsApi api) ? api : throw new ArgumentException(name))];

    private static bool Reports(UnityOptions options, string pragma, string condition)
        => Analyze(options, pragma, condition, "return v.w;").Any(d => d.Id == "CF0312");

    private static ImmutableArray<Diagnostic> Analyze(UnityOptions options, string pragma, string condition, string statement)
    {
        string source = $$"""
            Shader "Test"
            {
                SubShader
                {
                    Pass
                    {
                        HLSLPROGRAM
                        #pragma vertex vert
                        #pragma fragment frag
                        {{pragma}}
                        float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                        float4 frag() : SV_Target
                        {
                            float3 v = 1;
                        {{condition}}
                            {{statement}}
                        #else
                            return 0;
                        #endif
                        }
                        ENDHLSL
                    }
                }
            }
            """;

        SourceText text = SourceText.From(source, Path.Combine("Assets", "Test.shader"));
        ShaderCompilation compilation = UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), new SemanticsOptions(), options);

        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }
}
