using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Tests;

/// <summary>プロジェクトのグラフィックス API を構成の軸にすることの検証。</summary>
public sealed class UnityGraphicsApiAxisTests
{
    /// <summary>API が 2 つ以上なら、API のマクロを、どれか 1 つが必ず有効な組にすることを検証する。</summary>
    [Fact]
    public void APIが2つ以上なら構成の軸にする()
    {
        VariantSpace space = ShaderSymbols.ReadVariantSpaceFromTokens(
            Lex("#pragma vertex vert\n#pragma fragment frag\n"),
            Axes("dx11,vulkan,gles3"));

        Assert.Contains(new VariantGroup(["SHADER_API_D3D11", "SHADER_API_VULKAN", "SHADER_API_GLES3"], RequiresOne: true), space.Groups);
        Assert.True(space.IsEnvironmentSymbol("SHADER_API_VULKAN"));

        // XR の方式は 1 つだけで、その方式に対応しない API では有効にならない。
        Assert.True(space.IsEnvironmentSymbol("STEREO_INSTANCING_ON"));
        Assert.True(space.IsEnvironmentSymbol("STEREO_MULTIVIEW_ON"));
        Assert.Contains(new VariantGroup(["STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON"], RequiresOne: false), space.Groups);
        Assert.Contains(new VariantGroup(["STEREO_INSTANCING_ON", "SHADER_API_GLES3"], RequiresOne: false), space.Groups);
        Assert.Contains(new VariantGroup(["STEREO_MULTIVIEW_ON", "SHADER_API_D3D11"], RequiresOne: false), space.Groups);
        Assert.DoesNotContain(new VariantGroup(["STEREO_MULTIVIEW_ON", "SHADER_API_VULKAN"], RequiresOne: false), space.Groups);
    }

    /// <summary>API が 1 つなら軸にせず、XR はその API が対応する方式だけにすることを検証する。</summary>
    [Fact]
    public void APIが1つならXRはその方式だけを軸にする()
    {
        VariantSpace space = ShaderSymbols.ReadVariantSpaceFromTokens(Lex("#pragma vertex vert\n#pragma fragment frag\n"), Axes("gles3"));

        Assert.False(space.IsDeclared("SHADER_API_GLES3"));
        Assert.False(space.IsDeclared("STEREO_INSTANCING_ON"));
        Assert.True(space.IsEnvironmentSymbol("STEREO_MULTIVIEW_ON"));
    }

    /// <summary>コンピュートシェーダーも API を軸にし、XR は軸にしないことを検証する。</summary>
    [Fact]
    public void コンピュートシェーダーもAPIを軸にする()
    {
        VariantSpace space = ShaderSymbols.ReadVariantSpaceFromTokens(Lex("#pragma kernel CSMain\n"), Axes("dx11,metal"));

        Assert.True(space.IsEnvironmentSymbol("SHADER_API_METAL"));
        Assert.False(space.IsDeclared("STEREO_INSTANCING_ON"));
        Assert.False(space.IsDeclared("STEREO_MULTIVIEW_ON"));
    }

    /// <summary>プロジェクトの API の構成だけのコードも検査することを検証する。</summary>
    [Theory]
    [InlineData("dx12", false)]
    [InlineData("dx12,vulkan", true)]
    [InlineData("vulkan", true)]
    public void プロジェクトのAPIの分岐を検査する(string apis, bool reported)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(apis, string.Empty, "#ifdef SHADER_API_VULKAN", "return v.w;");

        Assert.Equal(reported, diagnostics.Any(d => d.Id == "CF0312"));
    }

    /// <summary><c>exclude_renderers</c> で外した API は、構成の軸にしないことを検証する。</summary>
    [Fact]
    public void exclude_renderersで外したAPIは軸にしない()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("dx12,vulkan", "#pragma exclude_renderers vulkan", "#ifdef SHADER_API_VULKAN", "return v.w;");

        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0312");
    }

    /// <summary>取り込んだファイルの <c>exclude_renderers</c> で外した API も、解析する構成から外すことを検証する。</summary>
    /// <remarks>2023.2 以降は <c>#include_with_pragmas</c> で取り込んだファイルの指定だけが有効になる。</remarks>
    [Theory]
    [InlineData("#include_with_pragmas \"Renderers.hlsl\"", false)]
    [InlineData("#include \"Renderers.hlsl\"", true)]
    public void 取り込んだファイルのexclude_renderersで外したAPIは解析しない(string include, bool reported)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            "dx12,vulkan", include, "#ifdef SHADER_API_VULKAN", "return v.w;",
            new Dictionary<string, string> { ["Renderers.hlsl"] = "#pragma exclude_renderers vulkan\n" });

        Assert.Equal(reported, diagnostics.Any(d => d.Id == "CF0312"));
    }

    /// <summary>
    /// Unity 6.6 からは、DX12 で、コンパイラと <c>SHADER_TARGET</c> に関わらず <c>SHADER_AVAILABLE_RANDOMWRITE</c> を定義することを検証する。
    /// </summary>
    [Theory]
    [InlineData("6.6", "dx12", false, false)]
    [InlineData("6.6", "dx11", false, true)]
    [InlineData("6.6", "dx11", true, true)]
    [InlineData("6.6", "dx12", true, false)]
    [InlineData("6.5", "dx12", false, true)]
    public void 六点六のDX12はSHADER_AVAILABLEをいつも定義する(string version, string api, bool dx12Dxc, bool reported)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(api, "#pragma target 3.5", "#ifndef SHADER_AVAILABLE_RANDOMWRITE", "return v.w;", version: version, dx12Dxc: dx12Dxc);

        Assert.Equal(reported, diagnostics.Any(d => d.Id == "CF0312"));
    }

    /// <summary><c>SHADER_TARGET</c> を、<c>#pragma target</c>・<c>require</c>・ステージの指定が要求する機能から決めることを検証する。</summary>
    [Theory]
    [InlineData("#pragma target 2.0", 20)]
    [InlineData("", 25)]
    [InlineData("#pragma target 4.1", 25)]
    [InlineData("#pragma target 3.0", 30)]
    [InlineData("#pragma target 3.5", 35)]
    [InlineData("#pragma target 4.0", 35)]
    [InlineData("#pragma target 4.5", 45)]
    [InlineData("#pragma target 4.6", 45)]
    [InlineData("#pragma target 5.0", 45)]
    [InlineData("#pragma target 5.0\n#pragma target 2.0", 45)]
    [InlineData("#pragma require compute", 45)]
    [InlineData("#pragma require randomwrite", 25)]
    [InlineData("#pragma require geometry", 25)]
    [InlineData("#pragma require sparsetex", 50)]
    [InlineData("#pragma geometry geom", 40)]
    [InlineData("#pragma hull hull\n#pragma domain dom", 46)]
    [InlineData("#pragma target 5.0\n#pragma hull hull\n#pragma domain dom", 50)]
    public void SHADER_TARGETは要求する機能で決まる(string pragmas, int expected)
    {
        Assert.True(Reports($"#if SHADER_TARGET == {expected}"));
        Assert.False(Reports($"#if SHADER_TARGET != {expected}"));

        bool Reports(string condition) => Analyze("dx12", pragmas, condition, "return v.w;").Any(d => d.Id == "CF0312");
    }

    /// <summary>要求している機能と、API が対応する機能のマクロを定義することを検証する。</summary>
    [Theory]
    [InlineData("dx12", "#pragma target 3.5", "#if defined(SHADER_REQUIRE_MRT4) && !defined(SHADER_REQUIRE_GEOMETRY)")]
    [InlineData("dx12", "#pragma target 3.5", "#if defined(SHADER_AVAILABLE_GEOMETRY) && SHADER_TARGET_AVAILABLE == 40")]
    [InlineData("vulkan", "#pragma target 3.5", "#if !defined(SHADER_AVAILABLE_GEOMETRY) && SHADER_TARGET_AVAILABLE == 45")]
    [InlineData("glcore", "#pragma target 5.0", "#if defined(SHADER_AVAILABLE_COMPUTE) && SHADER_TARGET_AVAILABLE == 45")]
    [InlineData("glcore", "#pragma require INTEGERS", "#ifdef SHADER_REQUIRE_INTERPOLATORS15")]
    [InlineData("glcore", "#pragma multi_compile _ _A\n#pragma require wavebasic : _A", "#if defined(_A) && defined(SHADER_REQUIRE_WAVEBASIC) && defined(SHADER_AVAILABLE_WAVEBASIC)")]
    public void 機能のマクロを定義する(string api, string pragmas, string condition)
        => Assert.Contains(Analyze(api, pragmas, condition, "return v.w;"), d => d.Id == "CF0312");

    /// <summary>キーワードの条件で要求する機能のマクロは、そのキーワードが無効な構成で定義しないことを検証する。</summary>
    [Fact]
    public void 条件付きの機能はキーワードが無効な構成で定義しない()
        => Assert.DoesNotContain(
            Analyze("glcore", "#pragma multi_compile _ _A\n#pragma require wavebasic : _A", "#if !defined(_A) && defined(SHADER_REQUIRE_WAVEBASIC)", "return v.w;"),
            d => d.Id == "CF0312");

    /// <summary><c>#pragma once</c> のファイルを 2 度取り込んで関数が再定義になる場合だけ、エラーにすることを検証する。</summary>
    [Theory]
    [InlineData("#include \"Once.hlsl\"", DiagnosticSeverity.Warning)]
    [InlineData("#include \"Once.hlsl\"\n#include \"Once.hlsl\"", DiagnosticSeverity.Error)]
    [InlineData("#include \"Macro.hlsl\"\n#include \"Macro.hlsl\"", DiagnosticSeverity.Warning)]
    public void PragmaOnceのファイルを2度取り込むとエラーにする(string include, DiagnosticSeverity severity)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            "dx12", include, "#ifdef SHADER_API_VULKAN", "return v.x;",
            new Dictionary<string, string> { ["Once.hlsl"] = "#pragma once\nfloat Helper() { return 1; }\n", ["Macro.hlsl"] = "#pragma once\n#define HELPER 1\n" });

        Assert.Equal(severity, Assert.Single(diagnostics, d => d.Id == "UN0101").Severity);
    }

    /// <summary>ラスタライズのパスでは、<c>shader_feature_raytracing</c> のキーワードが定義されないことを検証する。</summary>
    [Theory]
    [InlineData("#pragma shader_feature_raytracing _RT", false)]
    [InlineData("#pragma shader_feature_fragment _RT", true)]
    [InlineData("#pragma shader_feature _RT", true)]
    [InlineData("#pragma shader_feature_fragment _RT\n#pragma shader_feature_raytracing _RT", true)]
    [InlineData("#pragma shader_feature_vertex _RT\n#pragma shader_feature_fragment _RT", true)]
    [InlineData("#pragma shader_feature_raytracing _RT\n#pragma shader_feature _RT", true)]
    public void 対象のステージが存在しないキーワードは定義されない(string pragma, bool reported)
        => Assert.Equal(reported, Analyze("dx11", pragma, "#ifdef _RT", "return v.w;").Any(d => d.Id == "CF0312"));

    /// <summary>レイトレーシングのパスは DX12 でだけコンパイルされるので、ほかの API の構成を検査しないことを検証する。</summary>
    [Theory]
    [InlineData("#ifdef SHADER_API_D3D11", true)]
    [InlineData("#ifndef SHADER_API_D3D11", false)]
    public void レイトレーシングのパスはDX12の構成だけを検査する(string condition, bool reported)
        => Assert.Equal(reported, Analyze("dx11,dx12,vulkan", "#pragma raytracing test", condition, "return v.w;").Any(d => d.Id == "CF0312"));

    /// <summary>Unity に付属する DXC が対応していない長いベクトルを報告することを検証する。</summary>
    [Fact]
    public void Unityでは要素が5つ以上のベクトルをDXCでも報告する()
        => Assert.Contains(Analyze("dx12", "#pragma use_dxc", "#if 1", "vector<float, 8> w; return v.x;"), d => d.Id == "HL0374");

    /// <summary>6.6 の DX11 の構成で <c>SHADER_API_DX11</c> を定義することを検証する。</summary>
    [Theory]
    [InlineData("6.6", "dx11", true)]
    [InlineData("6.6", "dx12", false)]
    [InlineData("6.3", "dx11", false)]
    public void SHADER_API_DX11は66のDX11で定義する(string version, string api, bool reported)
        => Assert.Equal(reported, Analyze(api, string.Empty, "#ifdef SHADER_API_DX11", "return v.w;", version: version).Any(d => d.Id == "CF0312"));

    /// <summary>API ごとのコンパイラで、その API の構成のコードを検査することを検証する。</summary>
    /// <remarks>6.3 の <c>use_dxc vulkan</c> は Vulkan だけを DXC にする。DX12 は FXC のままなので、<c>enum</c> を使用できない。</remarks>
    [Theory]
    [InlineData("SHADER_API_VULKAN", false)]
    [InlineData("SHADER_API_D3D11", true)]
    public void APIの構成のコードはそのAPIのコンパイラで検査する(string api, bool reported)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            "dx12,vulkan",
            "#pragma use_dxc vulkan",
            $"#ifdef {api}",
            "enum Mode { ModeA, ModeB }; Mode m = ModeA; return m == ModeB ? 1 : 0;");

        Assert.Equal(reported, diagnostics.Any(d => d.Id == "HL0003"));
    }

    /// <summary>
    /// <c>SHADER_AVAILABLE_RANDOMWRITE</c> は、<c>#pragma target</c> が 4.5 以上か、Vulkan・Metal で定義することを検証する。
    /// </summary>
    [Theory]
    [InlineData("glcore", "3.5", true)]
    [InlineData("glcore", "4.5", false)]
    [InlineData("vulkan", "3.5", false)]
    [InlineData("glcore,vulkan", "3.5", true)]
    public void SHADER_AVAILABLE_RANDOMWRITEはAPIとターゲットで決まる(string apis, string target, bool reported)
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(apis, $"#pragma target {target}", "#ifndef SHADER_AVAILABLE_RANDOMWRITE", "return v.w;");

        Assert.Equal(reported, diagnostics.Any(d => d.Id == "CF0312"));
    }

    /// <summary><c>--define</c> で API のマクロを定義すれば、解析する API をその API にすることを検証する。</summary>
    [Theory]
    [InlineData("SHADER_API_VULKAN", "vulkan")]
    [InlineData("SHADER_API_GLES3=1", "gles3")]
    [InlineData("SHADER_API_D3D11", "dx11,dx12")]
    public void 定義したAPIのマクロでAPIを決める(string define, string expected)
    {
        Assert.True(Cli.CommandLineOptions.TryParse(["--environment", "unity", "--no-config", "--define", define, "a.shader"], out Cli.CommandLineOptions? options, out _));
        Cli.EffectiveSettings settings = Cli.EffectiveSettings.Create(options);

        Assert.Equal(expected, string.Join(",", Cli.SemanticsSetup.ResolveUnityCompilerSettings(settings).GraphicsApis.Select(UnityGraphicsApis.GetName)));
    }

    /// <summary>API が 1 つなら、そのマクロだけを定義することを検証する。</summary>
    [Fact]
    public void APIが1つならそのマクロだけを定義する()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze("vulkan", string.Empty, "#ifdef SHADER_API_D3D11", "return v.w;");

        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0312");
    }

    private static ImmutableArray<Diagnostic> Analyze(
        string apis,
        string pragma,
        string condition,
        string statement,
        Dictionary<string, string>? includes = null,
        string version = "6.3",
        bool dx12Dxc = false)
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

        UnityOptions options = new()
        {
            EditorVersion = version,
            DxcBackendApis = dx12Dxc ? [UnityGraphicsApi.Direct3D12] : [],
            GraphicsApis = [.. apis.Split(',').Select(name => UnityGraphicsApis.TryParse(name, out UnityGraphicsApi api) ? api : throw new ArgumentException(name))],
        };

        SourceText text = SourceText.From(source, Path.Combine("Assets", "Test.shader"));
        SemanticsOptions semantics = includes is null ? new SemanticsOptions() : new SemanticsOptions { IncludeResolver = new Shaderlyn.CFamily.Preprocessing.InMemoryIncludeResolver(includes), IsUserInclude = _ => true };
        ShaderCompilation compilation = UnityCompilation.Create(text, ShaderLabSyntaxTree.Parse(text), semantics, options);

        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
    }

    private static EnvironmentAxes Axes(string apis)
    {
        UnityOptions options = new() { EditorVersion = "6.3", GraphicsApis = [.. apis.Split(',').Select(name => UnityGraphicsApis.TryParse(name, out UnityGraphicsApi api) ? api : throw new ArgumentException(name))] };
        return UnitEnvironment.Create(options, options.Targets, axes: true, [], ImmutableDictionary<string, string>.Empty, []).Axes;
    }

    private static ImmutableArray<ShaderSyntaxToken> Lex(string code)
        => new ShaderLexer(SourceText.From(code, "test.hlsl")).Lex(out _);
}
