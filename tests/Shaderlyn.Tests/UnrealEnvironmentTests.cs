using System.Collections.Immutable;
using Shaderlyn.Cli;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Unreal;

namespace Shaderlyn.Tests;

/// <summary>Unreal Engine の環境の検証。エンジン本体は使わず、同じ形のフォルダーを作って確かめる。</summary>
public sealed class UnrealEnvironmentTests : IDisposable
{
    private readonly string _workDirectory =
        Path.Combine(Path.GetTempPath(), "shaderlyn-unreal-" + Guid.NewGuid().ToString("N"));

    public UnrealEnvironmentTests() => Directory.CreateDirectory(_workDirectory);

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

    [Fact]
    public void 仮想パスを割り当てたフォルダーから引く()
    {
        Write("Engine/Shaders/Private/Common.ush", "// engine");
        Write("Plugins/A/Shaders/Private/A.ush", "// plugin A");
        Write("Plugins/A/Sub/Shaders/B.ush", "// plugin A sub");

        UnrealVirtualPathResolver resolver = new(new Dictionary<string, string>
        {
            ["/Engine"] = Path.Combine(_workDirectory, "Engine", "Shaders"),
            ["/Plugin/A"] = Path.Combine(_workDirectory, "Plugins", "A", "Shaders"),
            ["/Plugin/A/Sub/"] = Path.Combine(_workDirectory, "Plugins", "A", "Sub", "Shaders"),
        });

        Assert.True(resolver.TryResolve("/Engine/Private/Common.ush", "x.usf", out SourceText? common));
        Assert.Equal("// engine", common.ToString());

        Assert.True(resolver.TryResolve("/Plugin/A/Private/A.ush", "x.usf", out SourceText? a));
        Assert.Equal("// plugin A", a.ToString());

        // 長い割り当てが勝つ。
        Assert.True(resolver.TryResolve("/Plugin/A/Sub/B.ush", "x.usf", out SourceText? b));
        Assert.Equal("// plugin A sub", b.ToString());

        // 仮想パスでないものと、割り当ての無いものは引かない。
        Assert.False(resolver.TryResolve("Private/Common.ush", "x.usf", out _));
        Assert.False(resolver.TryResolve("/Engine/Generated/GeneratedUniformBuffers.ush", "x.usf", out _));
        Assert.False(resolver.TryResolve("/Plugin/Other/X.ush", "x.usf", out _));
    }

    [Fact]
    public async Task パーミュテーションごとにUnrealのシェーダーを解析する()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
            symbols:
              - name: PERMUTATION_HIGH_QUALITY   # SHADER_PERMUTATION_BOOL は 0 か 1 で定義される
                values: [0, 1]
            units:
              - files: Shaders/**/*.usf
                entry: MainPS
                target: ps_6_6
            """);

        // エンジンの共通ヘッダは、ビルドのときに生成される uniform buffer の宣言を取り込む。
        Write("Engine/Shaders/Private/Common.ush", """
            #pragma once
            #include "/Engine/Generated/GeneratedUniformBuffers.ush"
            #if COMPILER_HLSL && SM6_PROFILE
            float Square(float x) { return x * x; }
            #endif
            """);
        Write("Shaders/Private/MyCommon.ush", """
            #pragma once
            float3 Tint(float3 c) { return c * 0.5; }
            """);
        Write("Shaders/Private/MyPass.usf", """
            #include "/Engine/Private/Common.ush"
            #include "/Project/Private/MyCommon.ush"

            float4 MainPS(float4 SvPosition : SV_Position) : SV_Target0
            {
            #if PERMUTATION_HIGH_QUALITY
                float3 color = Tint(Square(SvPosition.x));
            #else
                float4 color = Square(SvPosition.x);
            #endif
                return color.a;
            }
            """);

        (ExitCode code, string output, string error) = await RunAsync(_workDirectory);

        Assert.True(error.Length == 0, error);
        Assert.Equal(ExitCode.DiagnosticsFound, code);

        // パーミュテーションの値ごとに読み分け、値を添えて報告する。
        Assert.Contains("CF0312", output, StringComparison.Ordinal);
        Assert.Contains("PERMUTATION_HIGH_QUALITY == 1", output, StringComparison.Ordinal);

        // 生成される取り込みは誤りとして報告しない。中身を知らないことは CF0101 で伝える。
        Assert.DoesNotContain("CF0021", output, StringComparison.Ordinal);
        Assert.DoesNotContain("TOOL0004", output, StringComparison.Ordinal);
        Assert.Contains("エンジンが生成するファイル", output, StringComparison.Ordinal);
        Assert.Contains("1 ファイルを解析", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// 宣言する関数が決まっている生成される取り込み (uniform buffer の宣言、GeneratedInstancedStereo.ush) だけが欠けているなら、
    /// ほかの名前の呼び出しは多重定義と照らす (CF0402)。以前はエンジンのシェーダーのほとんどで検査を止めていた。
    /// </summary>
    [Fact]
    public async Task 宣言する関数が決まっている生成ファイルだけが欠けていれば呼び出しを検査する()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
            """);
        Write("Engine/Shaders/Private/Common.ush", """
            #pragma once
            #include "/Engine/Generated/GeneratedUniformBuffers.ush"
            #include "/Engine/Generated/UniformBuffers/View.ush"
            #include "/Engine/Generated/GeneratedInstancedStereo.ush"
            float Square(float x) { return x * x; }
            """);
        Write("Shaders/Private/MyPass.usf", """
            #include "/Engine/Private/Common.ush"

            float4 MainPS(float4 SvPosition : SV_Position) : SV_Target0
            {
                ViewState V = GetPrimaryView(1);
                return Square(SvPosition.x, 2);
            }
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.Contains("関数 'Square' に引数を 2 個", output, StringComparison.Ordinal);

        // GeneratedInstancedStereo.ush が宣言する関数は、見えない多重定義があるかもしれないので照らさない。
        Assert.DoesNotContain("'GetPrimaryView'", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>hlsl: version</c> を書かなければ、エンジンの設定 (<c>EnablesHLSL2021ByDefault=1</c>) に合わせて、
    /// グローバルシェーダーは HLSL 2021、マテリアルのシェーダー (ヘッダを経由して Material.ush を取り込むもの) は 2018 で読む。
    /// </summary>
    /// <remarks>
    /// どちらで読んだかは <c>COMPILER_SUPPORTS_HLSL2021</c> の分岐で見分ける (分岐の中にわざと構文エラーを置く)。
    /// マテリアルのシェーダーでも template は誤りにしない。シェーダーの C++ が個別に 2021 にすることがある (Nanite など)。
    /// </remarks>
    [Fact]
    public async Task エンジンの設定に合わせてシェーダーごとに言語のバージョンを決める()
    {
        WriteEngineDefault(1);
        Write("Engine/Shaders/Private/MaterialCommon.ush", """
            #pragma once
            #include "/Engine/Generated/Material.ush"
            """);
        Write("Shaders/Private/GlobalPass.usf", """
            template<typename T> T Twice(T v) { return v + v; }
            #if COMPILER_SUPPORTS_HLSL2021
            float Marker2021 = ;
            #else
            float Marker2018 = ;
            #endif
            float4 MainPS() : SV_Target0 { return Twice(1.0); }
            """);
        Write("Shaders/Private/MaterialPass.usf", """
            #include "/Engine/Private/MaterialCommon.ush"
            template<typename T> T Twice(T v) { return v + v; }
            #if COMPILER_SUPPORTS_HLSL2021
            float Marker2021 = ;
            #else
            float Marker2018 = ;
            #endif
            float4 MainPS() : SV_Target0 { return Twice(1.0); }
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.Contains("GlobalPass.usf(3:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("GlobalPass.usf(5:", output, StringComparison.Ordinal);
        Assert.Contains("MaterialPass.usf(6:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialPass.usf(4:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("HL0003", output, StringComparison.Ordinal);
    }

    /// <summary><c>hlsl: version</c> を書けば、エンジンの設定によらず、すべてのシェーダーをそのバージョンで厳しく読む。</summary>
    [Fact]
    public async Task 言語のバージョンを書けばエンジンの設定より優先する()
    {
        WriteEngineDefault(1, hlslVersion: 2018);
        Write("Shaders/Private/GlobalPass.usf", """
            template<typename T> T Twice(T v) { return v + v; }
            float4 MainPS() : SV_Target0 { return Twice(1.0); }
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.Contains("HL0003", output, StringComparison.Ordinal);
    }

    /// <summary>エンジンの設定が無ければ、今までどおり HLSL 2018 で読む。</summary>
    [Fact]
    public async Task エンジンの設定が無ければHLSL2018で読む()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
            """);
        Write("Engine/Shaders/Private/Common.ush", "#pragma once\n");
        Write("Shaders/Private/GlobalPass.usf", """
            template<typename T> T Twice(T v) { return v + v; }
            float4 MainPS() : SV_Target0 { return Twice(1.0); }
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.Contains("HL0003", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// プラットフォームの設定から作るマクロで、節に書いていないキーはエンジンの既定値にする。
    /// <c>bSupportsVertexShaderSRVs</c> と <c>bSupportsClipDistance</c> は既定が true なので 1、ほかは 0。
    /// </summary>
    [Fact]
    public void プラットフォームの設定に無いキーはエンジンの既定値にする()
    {
        ImmutableDictionary<string, string> macros = UnrealOptions.CreateDataDrivenMacros(
            ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
                .Add("bSupportsMeshShadersTier1", "true")
                .Add("bSupportsClipDistance", "false"));

        Assert.Equal("1", macros["PLATFORM_SUPPORTS_VERTEX_SHADER_SRVS"]);
        Assert.Equal("0", macros["PLATFORM_SUPPORTS_CLIP_DISTANCE"]);
        Assert.Equal("1", macros["PLATFORM_SUPPORTS_MESH_SHADERS_TIER1"]);
        Assert.Equal("0", macros["PLATFORM_SUPPORTS_MESH_SHADERS_TIER0"]);
    }

    /// <summary>エンジンのプラットフォームの設定と、設定ファイルを書く。</summary>
    /// <param name="enablesHlsl2021ByDefault"><c>PCD3D_SM6</c> の <c>EnablesHLSL2021ByDefault</c>。</param>
    /// <param name="hlslVersion">設定ファイルの <c>hlsl: version</c>。書かなければ <see langword="null"/>。</param>
    private void WriteEngineDefault(int enablesHlsl2021ByDefault, int? hlslVersion = null)
    {
        Write(".shaderlyn.yaml", $"""
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
            {(hlslVersion is { } version ? $"hlsl:\n  version: {version}\n" : string.Empty)}
            """);
        Write("Engine/Config/Windows/DataDrivenPlatformInfo.ini", $"""
            [ShaderPlatform PCD3D_SM5]
            Language=HLSL

            [ShaderPlatform PCD3D_SM6]
            Language=HLSL
            EnablesHLSL2021ByDefault={enablesHlsl2021ByDefault}
            """);
    }

    /// <summary>関数を含みうる生成される取り込み (Material.ush) が欠けていれば、呼び出しは照らさない。</summary>
    [Fact]
    public async Task 関数を含みうる生成ファイルが欠けていれば呼び出しを検査しない()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
            """);
        Write("Engine/Shaders/Private/Common.ush", """
            #pragma once
            #include "/Engine/Generated/Material.ush"
            float Square(float x) { return x * x; }
            """);
        Write("Shaders/Private/MyPass.usf", """
            #include "/Engine/Private/Common.ush"
            float4 MainPS(float4 SvPosition : SV_Position) : SV_Target0 { return Square(SvPosition.x, 2); }
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.DoesNotContain("CF0402", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task エンジンの場所が無ければUnrealの直し方を案内する()
    {
        Write(".shaderlyn.yaml", "environment: unreal\n");
        Write("Shaders/MyPass.usf", """
            #include "/Engine/Private/Common.ush"
            float4 MainPS() : SV_Target0 { return 1; }
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.Contains("TOOL0004", output, StringComparison.Ordinal);
        Assert.Contains("Unreal の仮想パス", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 環境の表示に仮想パスを出す()
    {
        Write(".shaderlyn.yaml", """
            environment: unreal
            unreal:
              engine: Engine
              virtual-paths:
                /Plugin/MyPlugin: Plugins/MyPlugin/Shaders
            """);
        Directory.CreateDirectory(Path.Combine(_workDirectory, "Engine", "Shaders"));

        (ExitCode code, string output, _) = await RunAsync(_workDirectory, "--env");

        Assert.Equal(ExitCode.Success, code);
        Assert.Contains("環境: Unreal Engine", output, StringComparison.Ordinal);
        Assert.Contains("/Engine → ", output, StringComparison.Ordinal);
        Assert.Contains("/Plugin/MyPlugin → ", output, StringComparison.Ordinal);
        Assert.Contains("(ありません)", output, StringComparison.Ordinal);
        Assert.Contains("言語のバージョン: エンジンの設定を読み込めないため 2018 (既定)", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>--unreal-generate</c> で C++ から uniform buffer の宣言とエンジンが定義するマクロの名前を書き出し、
    /// <c>unreal: generated</c> に書けば、宣言が揃ったものとして宣言の検査 (CF0310) を行う。
    /// </summary>
    /// <summary>
    /// エンジンと同じく、単位が名前で参照する uniform buffer だけを取り込む。
    /// すべてを取り込むと、シェーダーが自分で宣言した同じ名前 (uniform buffer のリソースを平らにした名前) と重なり、
    /// 二重の宣言 (CF0314) と報告していた (Unreal の HairStrandsTangent.usf の HairStrandsVF_CullingIndexBuffer)。
    /// </summary>
    [Fact]
    public async Task 名前で参照するuniform_bufferだけを取り込む()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
              generated: Generated
            """);
        Write("Engine/Source/Runtime/Renderer/Private/Params.h", """
            #pragma once
            BEGIN_GLOBAL_SHADER_PARAMETER_STRUCT(FMyViewParameters, RENDERER_API)
                SHADER_PARAMETER(FVector4f, ScreenSize)
            END_GLOBAL_SHADER_PARAMETER_STRUCT()
            BEGIN_GLOBAL_SHADER_PARAMETER_STRUCT(FHairParameters, RENDERER_API)
                SHADER_PARAMETER_SRV(Buffer<uint>, CullingIndexBuffer)
            END_GLOBAL_SHADER_PARAMETER_STRUCT()
            """);
        Write("Engine/Source/Runtime/Renderer/Private/Params.cpp", """
            #include "Params.h"
            IMPLEMENT_GLOBAL_SHADER_PARAMETER_STRUCT(FMyViewParameters, "MyView");
            IMPLEMENT_GLOBAL_SHADER_PARAMETER_STRUCT(FHairParameters, "HairVF");
            """);
        Write("Engine/Shaders/Private/Common.ush", """
            #pragma once
            #include "/Engine/Generated/GeneratedUniformBuffers.ush"
            float2 ScreenScale() { return MyView.ScreenSize.zw; }
            """);

        // HairVF を名前で参照しないので、HairVF は取り込まれない。自分で宣言した同じ名前は二重の宣言ではない。
        Write("Shaders/Private/Own.usf", """
            #include "/Engine/Private/Common.ush"
            Buffer<uint> HairVF_CullingIndexBuffer;
            [numthreads(64, 1, 1)]
            void MainCS(uint3 Id : SV_DispatchThreadID)
            {
                float x = HairVF_CullingIndexBuffer[Id.x] * ScreenScale().x;
            }
            """);

        // HairVF を名前で参照するので取り込まれる。同じ名前を宣言すれば二重の宣言である。
        Write("Shaders/Private/Both.usf", """
            #include "/Engine/Private/Common.ush"
            Buffer<uint> HairVF_CullingIndexBuffer;
            [numthreads(64, 1, 1)]
            void MainCS(uint3 Id : SV_DispatchThreadID)
            {
                float x = HairVF.CullingIndexBuffer[Id.x] * ScreenScale().x;
            }
            """);

        string config = Path.Combine(_workDirectory, ".shaderlyn.yaml");
        (ExitCode generateCode, _, string generateError) =
            await RunAsync("--config", config, "--unreal-generate", Path.Combine(_workDirectory, "Generated"));

        Assert.True(generateError.Length == 0, generateError);
        Assert.Equal(ExitCode.Success, generateCode);

        (_, string output, string error) = await RunAsync(Path.Combine(_workDirectory, "Shaders"));

        Assert.True(error.Length == 0, error);
        Assert.DoesNotContain("CF0310", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Own.usf(2:", output, StringComparison.Ordinal);
        Assert.Single(output.Split('\n'), line => line.Contains("Both.usf(2:", StringComparison.Ordinal) && line.Contains("CF0314", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CPlusPlusから作った宣言で宣言の検査を行う()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
              generated: Generated
            """);
        Write("Engine/Source/Runtime/Renderer/Private/MyView.h", """
            #pragma once
            BEGIN_GLOBAL_SHADER_PARAMETER_STRUCT(FMyViewParameters, RENDERER_API)
                SHADER_PARAMETER(FVector4f, ScreenSize)
                SHADER_PARAMETER_TEXTURE(Texture2D, MyTexture)
                SHADER_PARAMETER_SAMPLER(SamplerState, MySampler)
            END_GLOBAL_SHADER_PARAMETER_STRUCT()
            """);
        Write("Engine/Source/Runtime/Renderer/Private/MyView.cpp", """
            #include "MyView.h"
            IMPLEMENT_GLOBAL_SHADER_PARAMETER_STRUCT(FMyViewParameters, "MyView");

            BEGIN_SHADER_PARAMETER_STRUCT(FGPUSceneResourceParameters, )
                SHADER_PARAMETER(uint32, FrameNumber)
            END_SHADER_PARAMETER_STRUCT()
            IMPLEMENT_SCENE_UB_STRUCT(FGPUSceneResourceParameters, GPUScene, ConstructDefault);

            class FMyCS : public FGlobalShader
            {
                class FFastDim : SHADER_PERMUTATION_BOOL("DIM_FAST");
                static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                {
                    OutEnvironment.SetDefine(TEXT("THREADGROUP_SIZE"), 64);
                    SET_SHADER_DEFINE(OutEnvironment, MY_SCALE, 2.0f);
                }
            };
            """);
        Write("Engine/Shaders/Private/Common.ush", """
            #pragma once
            #include "/Engine/Generated/GeneratedUniformBuffers.ush"
            """);
        Write("Shaders/Private/MyPass.usf", """
            #include "/Engine/Private/Common.ush"

            [numthreads(THREADGROUP_SIZE, 1, 1)]
            void MainCS(uint3 Id : SV_DispatchThreadID)
            {
                float2 uv = Id.xy * MyView.ScreenSize.zw * MY_SCALE;
                float4 c = MyView.MyTexture.SampleLevel(MyView.MySampler, uv, 0);
                uint frame = Scene.GPUScene.FrameNumber + DIM_FAST;
                float x = c.x + frame + Undeclared;
            }
            """);

        string config = Path.Combine(_workDirectory, ".shaderlyn.yaml");
        (ExitCode generateCode, string generateOutput, string generateError) =
            await RunAsync("--config", config, "--unreal-generate", Path.Combine(_workDirectory, "Generated"));

        Assert.True(generateError.Length == 0, generateError);
        Assert.Equal(ExitCode.Success, generateCode);
        Assert.Contains("uniform buffer 2 個", generateOutput, StringComparison.Ordinal);
        Assert.Contains("マクロ 3 個", generateOutput, StringComparison.Ordinal);

        (_, string output, string error) = await RunAsync(Path.Combine(_workDirectory, "Shaders"));

        Assert.True(error.Length == 0, error);
        Assert.DoesNotContain("CF0101", output, StringComparison.Ordinal);
        Assert.Contains("'Undeclared'", output, StringComparison.Ordinal);
        Assert.Single(output.Split('\n'), line => line.Contains("CF0310", StringComparison.Ordinal));
    }

    /// <summary>
    /// 欠けているのが生成されるファイルだけなら、CF0101 ではなく Unreal のルールで伝える。
    /// C++ から作れるものが欠けていれば UE0001、マテリアルごとに作られるものだけなら UE0002。
    /// </summary>
    [Fact]
    public async Task 生成されるファイルが欠けていればUnrealのルールで伝える()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
            """);
        Write("Engine/Shaders/Private/Common.ush", """
            #pragma once
            #include "/Engine/Generated/GeneratedUniformBuffers.ush"
            """);
        Write("Shaders/Private/GlobalPass.usf", """
            #include "/Engine/Private/Common.ush"
            #include "/Engine/Generated/Material.ush"
            float4 MainPS() : SV_Target0 { return 1; }
            """);
        Write("Shaders/Private/MaterialPass.usf", """
            #include "/Engine/Generated/Material.ush"
            #include "/Engine/Generated/VertexFactory.ush"
            float4 MainPS() : SV_Target0 { return 1; }
            """);
        Write("Shaders/Private/BrokenPass.usf", """
            #include "/Engine/Private/Missing.ush"
            #include "/Engine/Generated/Material.ush"
            float4 MainPS() : SV_Target0 { return 1; }
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.Contains("GlobalPass.usf(1:1): info UE0001", output, StringComparison.Ordinal);
        Assert.Contains("--unreal-generate", output, StringComparison.Ordinal);
        Assert.Contains("MaterialPass.usf(1:1): info UE0002", output, StringComparison.Ordinal);

        // 生成されないファイルも欠けていれば、設定の誤りの見込みが高いので CF0101 で伝える。
        Assert.Contains("BrokenPass.usf(1:1): info CF0101", output, StringComparison.Ordinal);
        Assert.DoesNotContain("BrokenPass.usf(1:1): info UE", output, StringComparison.Ordinal);
        Assert.Single(output.Split('\n'), line => line.Contains(": info CF0101", StringComparison.Ordinal));
    }

    [Fact]
    public void CPlusPlusの構造体からuniform_bufferの宣言を作る()
    {
        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGeneration generation = UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("Params.h", """
                #define MAX_ITEMS 4
                BEGIN_SHADER_PARAMETER_STRUCT(FInner, )
                    SHADER_PARAMETER(FIntPoint, Size)
                END_SHADER_PARAMETER_STRUCT()
                BEGIN_SHADER_PARAMETER_STRUCT(FShared, )
                    SHADER_PARAMETER(float, Shared)
                END_SHADER_PARAMETER_STRUCT()
                BEGIN_GLOBAL_SHADER_PARAMETER_STRUCT(FOuter, )
                    SHADER_PARAMETER_ARRAY(FMatrix44f, Matrices, [MAX_ITEMS * 2])
                    SHADER_PARAMETER_SCALAR_ARRAY(uint32, Flags, [6])
                    SHADER_PARAMETER_STRUCT(FInner, Inner)
                    SHADER_PARAMETER_STRUCT_INCLUDE(FShared, SharedParameters)
                    SHADER_PARAMETER_RDG_BUFFER_SRV(StructuredBuffer<float4>, Items)
                    RDG_BUFFER_ACCESS(Indirect, ERHIAccess::IndirectArgs)
                END_GLOBAL_SHADER_PARAMETER_STRUCT()
                """),
            ("Params.cpp", """
                // IMPLEMENT_GLOBAL_SHADER_PARAMETER_STRUCT(FOuter, "Commented");
                IMPLEMENT_GLOBAL_SHADER_PARAMETER_STRUCT(FOuter, "Outer");
                IMPLEMENT_SCENE_UB_STRUCT(FInner, Zeta, ConstructDefault);
                IMPLEMENT_SCENE_UB_STRUCT(FShared, Alpha, ConstructDefault);
                """),
        ],
        output);

        Assert.Equal(2, generation.UniformBufferCount);
        Assert.Empty(generation.Incomplete);
        Assert.Empty(generation.UnknownTypes);

        string outer = File.ReadAllText(Path.Combine(output, "UniformBuffers", "Outer.ush"));
        Assert.Contains("float4x4 Outer_Matrices[8];", outer, StringComparison.Ordinal);
        Assert.Contains("uint4 Outer_Flags[2];", outer, StringComparison.Ordinal);
        Assert.Contains("int2 Outer_Inner_Size;", outer, StringComparison.Ordinal);
        Assert.Contains("float Outer_Shared;", outer, StringComparison.Ordinal);
        Assert.Contains("StructuredBuffer<float4> Outer_Items;", outer, StringComparison.Ordinal);
        Assert.Contains("FShaderlynUniformBuffer_Outer_Inner Inner;", outer, StringComparison.Ordinal);
        Assert.Contains("static const FShaderlynUniformBuffer_Outer Outer;", outer, StringComparison.Ordinal);
        Assert.DoesNotContain("Indirect", outer, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(output, "UniformBuffers", "Commented.ush")));

        // Scene はメンバーの名前の順に並べる。
        string scene = File.ReadAllText(Path.Combine(output, "UniformBuffers", "Scene.ush"));
        Assert.True(
            scene.IndexOf("Scene_Alpha_Shared", StringComparison.Ordinal) < scene.IndexOf("Scene_Zeta_Size", StringComparison.Ordinal),
            scene);

        Assert.Contains("#include \"/Engine/Generated/UniformBuffers/Outer.ush\"", File.ReadAllText(Path.Combine(output, "GeneratedUniformBuffers.ush")), StringComparison.Ordinal);
    }

    /// <summary>
    /// マテリアルのシェーダーには、エンジンと同じく <c>IS_MATERIAL_SHADER=1</c> を定義する。
    /// ブレンドモードは既定のマテリアルと同じ不透明 (<c>MATERIALBLENDING_SOLID=1</c>) にする。
    /// 仮想テクスチャのサンプル数 (<c>NUM_VIRTUALTEXTURE_SAMPLES</c>) も、既定のマテリアルと同じ 0 を定義する。
    /// </summary>
    [Fact]
    public async Task マテリアルのシェーダーにはマテリアルの印を定義する()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              project: .
            """);
        Write("Engine/Shaders/Private/MaterialCommon.ush", """
            #pragma once
            #include "/Engine/Generated/Material.ush"
            """);
        Write("Shaders/Private/MaterialPass.usf", """
            #include "/Engine/Private/MaterialCommon.ush"
            #if IS_MATERIAL_SHADER
            float MarkerMaterial = ;
            #else
            float MarkerGlobal = ;
            #endif
            #if MATERIALBLENDING_SOLID
            float MarkerSolid = ;
            #elif MATERIALBLENDING_TRANSLUCENT
            float MarkerTranslucent = ;
            #endif
            #ifndef NUM_VIRTUALTEXTURE_SAMPLES
            float MarkerNoVirtualTexture = ;
            #elif NUM_VIRTUALTEXTURE_SAMPLES == 0 && NUM_VIRTUALTEXTURE_FEEDBACK_REQUESTS == 0
            float MarkerNoSamples = ;
            #endif
            #if WSVECTOR_IS_TILEOFFSET && !WSVECTOR_IS_DOUBLEFLOAT && MATERIAL_LWC_ENABLED
            float MarkerTileOffset = ;
            #endif
            """);
        Write("Shaders/Private/GlobalPass.usf", """
            #if IS_MATERIAL_SHADER
            float MarkerMaterial = ;
            #else
            float MarkerGlobal = ;
            #endif
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.Contains("MaterialPass.usf(3:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialPass.usf(5:", output, StringComparison.Ordinal);
        Assert.Contains("MaterialPass.usf(8:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialPass.usf(10:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialPass.usf(13:", output, StringComparison.Ordinal);
        Assert.Contains("MaterialPass.usf(15:", output, StringComparison.Ordinal);
        Assert.Contains("MaterialPass.usf(18:", output, StringComparison.Ordinal);
        Assert.Contains("GlobalPass.usf(4:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("GlobalPass.usf(2:", output, StringComparison.Ordinal);
    }

    /// <summary>設定でほかのブレンドモードを選んだ場合は、不透明の既定値を定義しない。</summary>
    [Theory]
    [InlineData("defines: [MATERIALBLENDING_TRANSLUCENT=1]", false, true)]
    [InlineData("defines: [MATERIALBLENDING_TRANSLUCENT=0]", true, false)]
    [InlineData("symbols:\n  - one-of: [MATERIALBLENDING_SOLID, MATERIALBLENDING_TRANSLUCENT]", true, true)]
    public async Task ブレンドモードは設定で切り替えられる(string setting, bool solid, bool translucent)
    {
        Write(".shaderlyn.yaml", $"version: 1\nenvironment: unreal\nunreal:\n  engine: Engine\n  project: .\n{setting}\n");
        Write("Shaders/Private/MaterialPass.usf", """
            #include "/Engine/Generated/Material.ush"
            #if MATERIALBLENDING_SOLID
            float MarkerSolid = ;
            #endif
            #if MATERIALBLENDING_TRANSLUCENT
            float MarkerTranslucent = ;
            #endif
            #if MATERIALBLENDING_SOLID && MATERIALBLENDING_TRANSLUCENT
            float MarkerBoth = ;
            #endif
            """);

        (_, string output, _) = await RunAsync(_workDirectory);

        Assert.Equal(solid, output.Contains("MaterialPass.usf(3:", StringComparison.Ordinal));
        Assert.Equal(translucent, output.Contains("MaterialPass.usf(6:", StringComparison.Ordinal));
        Assert.DoesNotContain("MaterialPass.usf(9:", output, StringComparison.Ordinal);
    }

    [Fact]
    public void エディタが書き出したGBufferの取り込みと生成した取り込みを割り当てる()
    {
        string autogen = Path.Combine(_workDirectory, "Intermediate", "ShaderAutogen", "PCD3D_SM6");
        Directory.CreateDirectory(autogen);

        UnrealOptions options = new()
        {
            ProjectDirectory = _workDirectory,
            GeneratedDirectory = Path.Combine(_workDirectory, "Generated"),
        };

        IReadOnlyDictionary<string, string> mappings = options.GetVirtualPathMappings();
        Assert.Equal(autogen, mappings["/Engine/Generated/ShaderAutogen"]);
        Assert.Equal(Path.Combine(_workDirectory, "Generated"), mappings["/Engine/Generated"]);
    }

    /// <summary>
    /// C++ のシェーダーの登録 (3 つの形とヒットグループ) を読み、読めなかった独自のマクロを数える。
    /// コメントとマクロの定義の中は読まない。シェーダーのパイプラインは登録ではないので数えない。
    /// 登録を包んだ独自のマクロは、定義が見つかれば呼び出しを展開して読む (マクロを呼ぶマクロも、<c>#</c> と <c>##</c> も)。
    /// 展開した中の <c>typedef</c> の名前で登録したクラスは、テンプレートの引数を書いたクラスにする。
    /// ファイルに直接書いた <c>using</c> の別名で登録したクラスも同じ。
    /// </summary>
    [Fact]
    public void CPlusPlusのシェーダーの登録を読む()
    {
        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGeneration generation = UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("Macros.h", """
                #define IMPLEMENT_MY_SHADER(Name) IMPLEMENT_GLOBAL_SHADER(Name, "/Engine/Private/Y.usf", "Main", SF_Pixel)
                #define IMPLEMENT_RESOLVE_SHADER(Width, MSAA) \
                	typedef TResolvePS<Width, MSAA> FResolve##Width##_##MSAA##PS; \
                	IMPLEMENT_SHADER_TYPE(template<>, FResolve##Width##_##MSAA##PS, TEXT("/Engine/Private/Resolve.usf"), TEXT("ResolvePS"), SF_Pixel)
                #define IMPLEMENT_RESOLVE_SHADERS(Width) \
                	IMPLEMENT_RESOLVE_SHADER(Width, 0) \
                	IMPLEMENT_RESOLVE_SHADER(Width, 1)
                """),
            ("Pass.cpp", """
                // IMPLEMENT_GLOBAL_SHADER(FCommented, "/Engine/Private/X.usf", "MainPS", SF_Pixel);
                IMPLEMENT_GLOBAL_SHADER(FPassPS, "/Engine/Private/Pass.usf", "MainPS", SF_Pixel);
                IMPLEMENT_SHADER_TYPE(template<>, TPassCS<1>, TEXT( "/Engine/Private/Pass.usf" ), TEXT("MainCS"), SF_Compute);
                IMPLEMENT_MATERIAL_SHADER_TYPE(, FMaterialVS, TEXT("/Engine/Private/Material.usf"), TEXT("MainVS"), SF_Vertex);
                IMPLEMENT_GLOBAL_SHADER(FHitGroup, "/Engine/Private/RayTracing.usf", "closesthit=MainCHS anyhit=MainAHS", SF_RayHitGroup);
                IMPLEMENT_MY_SHADER(FFirst);
                IMPLEMENT_MY_SHADER(FSecond);
                IMPLEMENT_RESOLVE_SHADERS(2);
                IMPLEMENT_UNKNOWN_SHADER(FThird);
                IMPLEMENT_SHADERPIPELINE_TYPE_VSPS(FPipeline, FMaterialVS, FPassPS, true);
                using FHitIS = THit<false, true>;
                IMPLEMENT_MATERIAL_SHADER_TYPE(template <>, FHitIS, TEXT("/Engine/Private/Hit.usf"), TEXT("closesthit=MainCHS intersection=MainIS"), SF_RayHitGroup);
                """),
        ],
        output);

        Assert.Equal(9, generation.ShaderRegistrationCount);
        Assert.Equal(1, Assert.Single(generation.UnreadShaderRegistrations).Value);
        Assert.Contains("IMPLEMENT_UNKNOWN_SHADER", generation.UnreadShaderRegistrations.Keys);

        ImmutableArray<UnrealShaderRegistration> read = UnrealShaderRegistrations.Read(output);
        Assert.Contains(read, r => r is { VirtualPath: "/Engine/Private/Pass.usf", EntryPoint: "MainCS", Frequency: "Compute", Macro: "IMPLEMENT_SHADER_TYPE" });
        Assert.Contains(read, r => r is { VirtualPath: "/Engine/Private/Material.usf", EntryPoint: "MainVS", Macro: "IMPLEMENT_MATERIAL_SHADER_TYPE" });
        Assert.Equal(["MainCHS", "MainAHS"], UnrealShaderRegistrations.EntryFunctions(Assert.Single(read, r => r is { Frequency: "RayHitGroup", VirtualPath: "/Engine/Private/RayTracing.usf" }).EntryPoint).ToArray());
        Assert.Contains(read, r => r is { VirtualPath: "/Engine/Private/Y.usf", ShaderClass: "FSecond", Macro: "IMPLEMENT_MY_SHADER" });
        Assert.Equal(
            ["TResolvePS<2,0>", "TResolvePS<2,1>"],
            read.Where(r => r.VirtualPath == "/Engine/Private/Resolve.usf").Select(r => r.ShaderClass).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("THit<false,true>", Assert.Single(read, r => r.VirtualPath == "/Engine/Private/Hit.usf").ShaderClass);
    }

    /// <summary>
    /// C++ のシェーダーのクラスから、定義するマクロとパーミュテーションを読む。
    /// 継承をたどり、ほかのクラスの <c>ModifyCompilationEnvironment</c> には引数を渡して追う。
    /// 引数と定数で決まる <c>if</c> は評価し、決まらないものの中の定義は値を決めない。
    /// クラスを作るマクロは、ほかのファイルで定義されていても、マクロを呼ぶマクロを通しても展開する。
    /// </summary>
    [Fact]
    public void CPlusPlusのシェーダーのクラスを読む()
    {
        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("Common.h", """
                enum class EDispatch : uint8 { Inline, Pipeline, MAX };
                enum class EQuality { Low, Medium, High };

                class FTracingBase : public FGlobalShader
                {
                public:
                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, EDispatch Dispatch, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        OutEnvironment.SetDefine(TEXT("TRACING"), 1);
                        const bool bInline = Dispatch == EDispatch::Inline;
                        if (bInline)
                        {
                            OutEnvironment.SetDefine(TEXT("INLINE_TRACING"), 1);
                            OutEnvironment.CompilerFlags.Add(CFLAG_InlineRayTracing);
                        }
                        if (CVarSomething.GetValueOnAnyThread() > 0)
                        {
                            OutEnvironment.SetDefine(TEXT("FROM_CVAR"), 1);
                        }
                    }
                };

                #define IMPLEMENT_INLINE_SHADER(ShaderClass) \
                    class ShaderClass##CS : public ShaderClass \
                    { \
                        static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment) \
                        { \
                            ShaderClass::ModifyCompilationEnvironment(Parameters, EDispatch::Inline, OutEnvironment); \
                        } \
                    };
                #define IMPLEMENT_PIPELINE_SHADER(ShaderClass) \
                    class ShaderClass##RGS : public ShaderClass \
                    { \
                        static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment) \
                        { \
                            ShaderClass::ModifyCompilationEnvironment(Parameters, EDispatch::Pipeline, OutEnvironment); \
                        } \
                    };
                #define IMPLEMENT_BOTH_SHADERS(ShaderClass) IMPLEMENT_INLINE_SHADER(ShaderClass) IMPLEMENT_PIPELINE_SHADER(ShaderClass)
                """),
            ("Pass.cpp", """
                static constexpr int32 MaxSamples = 3;

                class FReflection : public FTracingBase
                {
                    class FQuality : SHADER_PERMUTATION_ENUM_CLASS("DIM_QUALITY", EQuality);
                    class FSamples : SHADER_PERMUTATION_INT("DIM_SAMPLES", MaxSamples);
                    class FSparse : SHADER_PERMUTATION_SPARSE_INT("DIM_SPARSE", 1, 4, 8);
                    class FFlag : SHADER_PERMUTATION_BOOL("DIM_FLAG");
                    using FCommon = TShaderPermutationDomain<FQuality, FSamples>;
                public:
                    using FPermutationDomain = TShaderPermutationDomain<FCommon, FSparse, FFlag>;
                };

                IMPLEMENT_BOTH_SHADERS(FReflection)
                IMPLEMENT_GLOBAL_SHADER(FReflectionCS, "/Engine/Private/Reflection.usf", "ReflectionCS", SF_Compute);
                IMPLEMENT_GLOBAL_SHADER(FReflectionRGS, "/Engine/Private/Reflection.usf", "ReflectionRGS", SF_RayGen);

                class FPlainPS : public FGlobalShader
                {
                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        FGlobalShader::ModifyCompilationEnvironment(Parameters, OutEnvironment);
                        OutEnvironment.SetDefine(TEXT("THREADGROUP_SIZE"), 64);
                        OutEnvironment.SetDefine(TEXT("USE_TEXT"), TEXT("2"));
                        OutEnvironment.SetDefine(TEXT("ENABLED"), true);
                        OutEnvironment.SetDefine(TEXT("FROM_FUNCTION"), GetSize());
                        if (true) { OutEnvironment.SetDefine(TEXT("ALWAYS"), 1); } else { OutEnvironment.SetDefine(TEXT("NEVER"), 1); }
                        OutEnvironment.SetDefine(TEXT("BIN_PASS"), BIN_RESERVE);
                    }
                };

                IMPLEMENT_GLOBAL_SHADER(FPlainPS, "/Engine/Private/Plain.usf", "MainPS", SF_Pixel);
                """),

            // C++ とシェーダーが共有するヘッダ (Shaders/Shared) の整数のマクロも、値として読む。
            ("Shared/Definitions.h", """
                #define BIN_INIT 0
                #define BIN_RESERVE (2) // reserve
                """),
        ],
        output);

        ImmutableDictionary<string, UnrealShaderClass> classes = UnrealShaderClasses.Read(output);

        UnrealShaderClass compute = classes["FReflectionCS"];
        Assert.Equal("1", compute.Defines["TRACING"]);
        Assert.Equal("1", compute.Defines["INLINE_TRACING"]);
        Assert.Equal("1", compute.CompilerFlags["CFLAG_InlineRayTracing"]);
        Assert.Null(compute.Defines["FROM_CVAR"]);
        Assert.Equal([0, 1, 2], compute.Permutations["DIM_QUALITY"]!.Value.ToArray());
        Assert.Equal([0, 1, 2], compute.Permutations["DIM_SAMPLES"]!.Value.ToArray());
        Assert.Equal([1, 4, 8], compute.Permutations["DIM_SPARSE"]!.Value.ToArray());
        Assert.Equal([0, 1], compute.Permutations["DIM_FLAG"]!.Value.ToArray());

        UnrealShaderClass rayGen = classes["FReflectionRGS"];
        Assert.Equal("1", rayGen.Defines["TRACING"]);
        Assert.False(rayGen.Defines.ContainsKey("INLINE_TRACING"));
        Assert.False(rayGen.CompilerFlags.ContainsKey("CFLAG_InlineRayTracing"));

        UnrealShaderClass plain = classes["FPlainPS"];
        Assert.Equal("64", plain.Defines["THREADGROUP_SIZE"]);
        Assert.Equal("2", plain.Defines["USE_TEXT"]);
        Assert.Equal("1", plain.Defines["ENABLED"]);
        // 必ず通る文で、値の決まらない式を定義したもの。定義するかが決まらないもの (null) とは分ける。
        Assert.Equal(UnrealShaderClasses.DefinedWithUnknownValue, plain.Defines["FROM_FUNCTION"]);
        Assert.Equal("1", plain.Defines["ALWAYS"]);
        Assert.False(plain.Defines.ContainsKey("NEVER"));
        Assert.Equal("2", plain.Defines["BIN_PASS"]);
        Assert.Empty(plain.Permutations);
    }

    /// <summary>
    /// パーミュテーションの値の組ごとに、エンジンと同じく <c>ShouldCompilePermutation</c> と <c>ModifyCompilationEnvironment</c> を実行する。
    /// コンパイルされない組の値は除き、組で値の変わる定義は軸にして、同時には現れない値の組を書き出す。
    /// テンプレートのクラスは、登録に書かれた引数ごとに読む。
    /// </summary>
    [Fact]
    public void CPlusPlusのクラスをパーミュテーションの組ごとに読む()
    {
        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("Pass.cpp", """
                enum class ELightSourceMode
                {
                    // シェーダーと合わせる
                    Punctual = 0,
                    FromReceiver = 2,
                };

                enum class EShadowType : uint8 { Directional, Point, Receiver, MAX };

                enum ECollisionMode { PCM_None, PCM_DepthBuffer };

                class FShadowCS : public FGlobalShader
                {
                    static constexpr int32 MaxBatch = 2;
                    class FShadowType : SHADER_PERMUTATION_ENUM_CLASS("SHADOW_TYPE", EShadowType);
                    class FInline : SHADER_PERMUTATION_BOOL("DIM_INLINE");
                    class FBatch : SHADER_PERMUTATION_RANGE_INT("BATCH_SIZE", 1, FShadowCS::MaxBatch);
                    using FPermutationDomain = TShaderPermutationDomain<FShadowType, FInline, FBatch>;

                    static FPermutationDomain RemapPermutation(FPermutationDomain PermutationVector)
                    {
                        if (PermutationVector.Get<FShadowType>() == EShadowType::Directional)
                        {
                            PermutationVector.Set<FBatch>(1);
                        }
                        return PermutationVector;
                    }

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        if (RemapPermutation(PermutationVector) != PermutationVector)
                        {
                            return false;
                        }
                        if (PermutationVector.Get<FInline>() && PermutationVector.Get<FShadowType>() == EShadowType::Receiver)
                        {
                            return false;
                        }
                        return !IsMobilePlatform(Parameters.Platform);
                    }

                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        EShadowType ShadowType = PermutationVector.Get<FShadowType>();
                        ELightSourceMode Mode = (ELightSourceMode)0;
                        if (ShadowType == EShadowType::Receiver)
                        {
                            Mode = ELightSourceMode::FromReceiver;
                        }
                        OutEnvironment.SetDefine(TEXT("LIGHT_SOURCE_MODE"), (uint32)Mode);
                        OutEnvironment.SetDefine(TEXT("TILE_VERTEX_SHADER"), 1.0f);
                        if (PermutationVector.Get<FInline>())
                        {
                            OutEnvironment.CompilerFlags.Add(CFLAG_AllowRealTypes);
                        }
                    }
                };

                template <ECollisionMode CollisionMode>
                class TSimulationPS : public FGlobalShader
                {
                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        OutEnvironment.SetDefine(TEXT("DEPTH_BUFFER_COLLISION"), CollisionMode == PCM_DepthBuffer);
                    }
                };

                class FRasterizeVS : public FGlobalShader
                {
                    class FPrimShaderDim : SHADER_PERMUTATION_BOOL("NANITE_PRIM_SHADER");
                    class FMeshShaderDim : SHADER_PERMUTATION_BOOL("NANITE_MESH_SHADER");
                    using FPermutationDomain = TShaderPermutationDomain<FPrimShaderDim, FMeshShaderDim>;

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        if (PermutationVector.Get<FPrimShaderDim>() && !FDataDrivenShaderPlatformInfo::GetSupportsPrimitiveShaders(Parameters.Platform))
                        {
                            return false;
                        }
                        return !PermutationVector.Get<FMeshShaderDim>() || FDataDrivenShaderPlatformInfo::GetSupportsMeshShadersTier1(Parameters.Platform);
                    }
                };

                class FBlendPS : public FGlobalShader
                {
                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        EBlendMode Mode = EBlendMode::Default;
                        if (UsesBlending(Parameters.MaterialParameters))
                        {
                            Mode = DefaultBlendMode(Parameters.Platform);
                        }
                        OutEnvironment.SetDefine(TEXT("BLEND_DUAL"), Mode == EBlendMode::Dual ? 1u : 0u);
                        OutEnvironment.SetDefine(TEXT("BLEND_PROGRAMMABLE"), Mode == EBlendMode::Programmable ? 1u : 0u);
                    }
                };

                IMPLEMENT_GLOBAL_SHADER(FShadowCS, "/Engine/Private/Shadow.usf", "MainCS", SF_Compute);
                IMPLEMENT_GLOBAL_SHADER(FBlendPS, "/Engine/Private/Blend.usf", "MainPS", SF_Pixel);
                IMPLEMENT_GLOBAL_SHADER(FRasterizeVS, "/Engine/Private/Rasterize.usf", "MainVS", SF_Vertex);
                IMPLEMENT_SHADER_TYPE(template<>, TSimulationPS<PCM_DepthBuffer>, TEXT("/Engine/Private/Simulation.usf"), TEXT("MainPS"), SF_Pixel);
                IMPLEMENT_SHADER_TYPE(template<>, TSimulationPS<PCM_None>, TEXT("/Engine/Private/Simulation.usf"), TEXT("MainPS"), SF_Pixel);
                """),
            ("HitShaders.cpp", """
                static bool IsSupportedFactory(int32 Factory)
                {
                    return false;
                }

                static bool ShouldCompileForProject(EShaderPlatform Platform)
                {
                    return false;
                }

                static bool ShouldCompileForProject(const FGlobalShaderPermutationParameters& Parameters)
                {
                    return true;
                }

                class FTraceCS : public FGlobalShader
                {
                    class FTraceDim : SHADER_PERMUTATION_BOOL("DIM_TRACE");
                    using FPermutationDomain = TShaderPermutationDomain<FTraceDim>;

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        return !PermutationVector.Get<FTraceDim>() || ShouldCompileForProject(Parameters);
                    }
                };
                IMPLEMENT_GLOBAL_SHADER(FTraceCS, "/Engine/Private/Trace.usf", "MainCS", SF_Compute);

                static bool NeedsHitShader(EBlendMode BlendMode)
                {
                    switch (BlendMode)
                    {
                        case BLEND_Opaque: return false;
                        case BLEND_Masked: return true;
                        default: return false;
                    }
                }

                static bool UsesEtcProfile(EShaderPlatform ShaderPlatform)
                {
                    switch (ShaderPlatform)
                    {
                    case SP_METAL:
                    case SP_VULKAN_ES3_1_ANDROID:
                        return true;
                    default:
                        break;
                    }
                    return false;
                }

                class FHitCS : public FGlobalShader
                {
                    class FHitDim : SHADER_PERMUTATION_BOOL("DIM_HIT");
                    using FPermutationDomain = TShaderPermutationDomain<FHitDim>;

                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        OutEnvironment.SetDefine(TEXT("ETC_LIKE"), UsesEtcProfile(Parameters.Platform) ? 1 : 0);
                    }

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        return !PermutationVector.Get<FHitDim>() || NeedsHitShader(Parameters.MaterialParameters.BlendMode);
                    }
                };
                IMPLEMENT_GLOBAL_SHADER(FHitCS, "/Engine/Private/Hit.usf", "MainCS", SF_Compute);
                """),
            ("Voxelization.cpp", """
                bool IsSupportedFactory(int32 Factory)
                {
                    return true;
                }
                """),
            ("Voxelization.h", """
                class FVoxelizeCS : public FGlobalShader
                {
                    class FFactoryDim : SHADER_PERMUTATION_BOOL("DIM_FACTORY");
                    using FPermutationDomain = TShaderPermutationDomain<FFactoryDim>;

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        return !PermutationVector.Get<FFactoryDim>() || IsSupportedFactory(0);
                    }
                };
                IMPLEMENT_GLOBAL_SHADER(FVoxelizeCS, "/Engine/Private/Voxelize.usf", "MainCS", SF_Compute);
                """),
        ],
        output,
        ImmutableDictionary<string, string>.Empty.Add("bSupportsMeshShadersTier1", "true"));

        ImmutableDictionary<string, UnrealShaderClass> classes = UnrealShaderClasses.Read(output);

        UnrealShaderClass shadow = classes["FShadowCS"];
        Assert.Equal([0, 1, 2], shadow.Permutations["SHADOW_TYPE"]!.Value.ToArray());
        Assert.Equal([1, 2], shadow.Permutations["BATCH_SIZE"]!.Value.ToArray());
        Assert.Equal([0, 2], shadow.Varying["LIGHT_SOURCE_MODE"].ToArray());
        Assert.Equal([0, 1], shadow.Varying["CFLAG_AllowRealTypes"].ToArray());
        Assert.Equal("1.000000", shadow.Defines["TILE_VERTEX_SHADER"]);

        // ShouldCompilePermutation が除く組 (Inline の Receiver) と、RemapPermutation が書き換える組 (Directional の BATCH_SIZE 2)。
        Assert.Contains(new KeyValuePair<string, string>("DIM_INLINE==1", "SHADOW_TYPE==2"), shadow.Exclusions);
        Assert.Contains(new KeyValuePair<string, string>("BATCH_SIZE==2", "SHADOW_TYPE==0"), shadow.Exclusions);

        // 組から決まる定義どうし、組と定義の組み合わせ。
        Assert.Contains(new KeyValuePair<string, string>("LIGHT_SOURCE_MODE==0", "SHADOW_TYPE==2"), shadow.Exclusions);
        Assert.Contains(new KeyValuePair<string, string>("CFLAG_AllowRealTypes==0", "DIM_INLINE==1"), shadow.Exclusions);

        Assert.Equal("1", classes["TSimulationPS<PCM_DepthBuffer>"].Defines["DEPTH_BUFFER_COLLISION"]);
        Assert.Equal("0", classes["TSimulationPS<PCM_None>"].Defines["DEPTH_BUFFER_COLLISION"]);

        // シェーダープラットフォームを問う関数には、プラットフォームの設定で答える。節に無い設定は既定値 (false) である。
        Assert.Equal([0], classes["FRasterizeVS"].Permutations["NANITE_PRIM_SHADER"]!.Value.ToArray());
        Assert.Equal([0, 1], classes["FRasterizeVS"].Permutations["NANITE_MESH_SHADER"]!.Value.ToArray());

        // ほかのファイルの static の関数は呼べない。同じ名前の、ほかのファイルの static でない関数を呼ぶ
        // (RayTracingMaterialHitShaders.cpp と GPULightmass の IsSupportedVertexFactoryType)。
        Assert.Equal([0, 1], classes["FVoxelizeCS"].Permutations["DIM_FACTORY"]!.Value.ToArray());

        // 仮引数の数が同じ多重定義は、実引数の名前と同じ名前の仮引数を持つものを呼ぶ (PathTracing.cpp の ShouldCompileGPULightmassShadersForProject)。
        Assert.Equal([0, 1], classes["FTraceCS"].Permutations["DIM_TRACE"]!.Value.ToArray());

        // 決まらない値の switch は、どの case の return も戻り値の候補にする。最初の case の false と決めない
        // (PathTracing.cpp の NeedsAnyHitShader(EBlendMode))。
        Assert.Equal([0, 1], classes["FHitCS"].Permutations["DIM_HIT"]!.Value.ToArray());

        // シェーダープラットフォームで分ける switch は、解析するプラットフォーム (SP_PCD3D_SM6) の case が無ければ default を通る
        // (RuntimeVirtualTextureRender.cpp の UseEtcProfile)。
        Assert.Equal("0", classes["FHitCS"].Defines["ETC_LIKE"]);

        // 解析では、同時には現れない値の組を、同時には有効にならない組にする。フラグはエンジンが定義するマクロにする。
        (_, VariantSpace variants) = UnrealOptions.MergeClasses([shadow]);
        Assert.True(variants.Constraints.AreExclusive("DIM_INLINE==1", "SHADOW_TYPE==2"));
        Assert.True(variants.Constraints.AreExclusive("DIM_INLINE==1", "PLATFORM_SUPPORTS_REAL_TYPES==0"));
        Assert.Equal([0, 2], variants.ValueSymbols["LIGHT_SOURCE_MODE"].ToArray());

        // 値の決まらない 1 つの変数を別々の定数と比べて決める定義は、どれも値が決まらないが、同時には有効にならない
        // (MobileBasePassRendering.h の MOBILE_TRANSLUCENT_COLOR_TRANSMITTANCE_DUAL_SRC_BLENDING と …_PROGRAMMABLE_BLENDING)。
        UnrealShaderClass blend = classes["FBlendPS"];
        Assert.Equal(UnrealShaderClasses.DefinedWithUnknownValue, blend.Defines["BLEND_DUAL"]);
        Assert.Contains(new KeyValuePair<string, string>("BLEND_DUAL", "BLEND_PROGRAMMABLE"), blend.Exclusions);
        (_, VariantSpace blendVariants) = UnrealOptions.MergeClasses([blend]);
        Assert.True(blendVariants.Constraints.AreExclusive("BLEND_DUAL", "BLEND_PROGRAMMABLE"));

        // 1 つを除いて「無い」とした値は、残りの値である。DIM_INLINE == 1 と SHADOW_TYPE が 0 でも 1 でもないことは、同時には成り立たない。
        SymbolCondition receiverInline = SymbolCondition.Symbol("DIM_INLINE==1")
            .And(SymbolCondition.Symbol("SHADOW_TYPE==0", isDefined: false))
            .And(SymbolCondition.Symbol("SHADOW_TYPE==1", isDefined: false));
        Assert.False(variants.Constraints.IsPossible(receiverInline));
    }

    /// <summary>
    /// 名前の無い列挙のメンバーで範囲を書いた次元も値を決め、組ごとに <c>ShouldCompilePermutation</c> を実行することを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の NaniteShading.cpp の <c>FShadingBinBuildCS</c>。<c>SHADER_PERMUTATION_RANGE_INT("NUM_EXPORTS", 1, MaxSimultaneousRenderTargets)</c> の
    /// <c>MaxSimultaneousRenderTargets</c> は RHIDefinitions.h の名前の無い列挙のメンバーで、以前は読めずに組ごとの実行をしなかった。
    /// PC ではコンパイルされない <c>OPTIMIZE_WRITE_MASK</c> の組まで解析し、コンソールのヘッダにある関数を宣言されていないと報告していた。
    /// </remarks>
    [Fact]
    public void 名前の無い列挙のメンバーで範囲を書いた次元も組ごとに読む()
    {
        string output = Path.Combine(_workDirectory, "GeneratedAnonymousEnum");
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("RHIDefinitions.h", """
                enum
                {
                    MaxSimultaneousRenderTargets = 8,
                    MaxSimultaneousRenderTargets_NumBits = 3,
                };
                """),
            ("NaniteShading.cpp", """
                class FShadingBinBuildCS : public FGlobalShader
                {
                    class FOptimizeWriteMaskDim : SHADER_PERMUTATION_BOOL("OPTIMIZE_WRITE_MASK");
                    class FNumExports : SHADER_PERMUTATION_RANGE_INT("NUM_EXPORTS", 1, MaxSimultaneousRenderTargets);
                    using FPermutationDomain = TShaderPermutationDomain<FOptimizeWriteMaskDim, FNumExports>;

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        if (PermutationVector.Get<FOptimizeWriteMaskDim>() && !FDataDrivenShaderPlatformInfo::GetSupportsRenderTargetWriteMask(Parameters.Platform))
                        {
                            return false;
                        }
                        if (!PermutationVector.Get<FOptimizeWriteMaskDim>() && PermutationVector.Get<FNumExports>() > 1)
                        {
                            return false;
                        }
                        return true;
                    }
                };
                IMPLEMENT_GLOBAL_SHADER(FShadingBinBuildCS, "/Engine/Private/Nanite/NaniteShadeBinning.usf", "ShadingBinBuildCS", SF_Compute);
                """),
        ],
        output,
        ImmutableDictionary<string, string>.Empty);

        UnrealShaderClass binning = UnrealShaderClasses.Read(output)["FShadingBinBuildCS"];

        // 書き込みマスクに対応しないプラットフォーム (PC) では、OPTIMIZE_WRITE_MASK が 1 の組も、NUM_EXPORTS が 2 以上の組もコンパイルされない。
        Assert.Equal([0], binning.Permutations["OPTIMIZE_WRITE_MASK"]!.Value.ToArray());
        Assert.Equal([1], binning.Permutations["NUM_EXPORTS"]!.Value.ToArray());
    }

    /// <summary>
    /// <c>ShouldCompilePermutation</c> が呼ぶ整数を返す関数と、クラスで修飾した定数を読み、除かれる組を決めることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の ScreenSpaceDenoise.cpp の <c>FSSDSpatialAccumulationCS</c>。<c>SignalMaxBatchSize(SignalProcessing)</c> は信号の種類ごとに
    /// まとめて処理できる数 (影は <c>IScreenSpaceDenoiser::kMaxBatchSize</c>、ほかは 1) を返し、それを超えるバッチの大きさの組を除く。
    /// 以前は <c>bool</c> を返す関数しか実行せず、修飾した定数も読まなかったので、影以外の信号でバッチの大きさが 2 以上の組も解析し、
    /// SSDSpatialAccumulation.usf の <c>#error</c> に到達すると報告していた。
    /// </remarks>
    [Fact]
    public void 整数を返す関数とクラスで修飾した定数で除かれる組を読む()
    {
        string output = Path.Combine(_workDirectory, "GeneratedIntegerFunction");
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("ScreenSpaceDenoise.h", """
                class IScreenSpaceDenoiser
                {
                public:
                    static const int32 kMaxBatchSize = 4;
                };
                """),
            ("ScreenSpaceDenoise.cpp", """
                enum class ESignalProcessing
                {
                    ShadowVisibilityMask,
                    Reflections,
                    MAX,
                };

                static int32 SignalMaxBatchSize(ESignalProcessing SignalProcessing)
                {
                    if (SignalProcessing == ESignalProcessing::ShadowVisibilityMask)
                    {
                        return IScreenSpaceDenoiser::kMaxBatchSize;
                    }
                    else if (SignalProcessing == ESignalProcessing::Reflections)
                    {
                        return 1;
                    }
                    check(0);
                    return 1;
                }

                class FSignalProcessingDim : SHADER_PERMUTATION_ENUM_CLASS("DIM_SIGNAL_PROCESSING", ESignalProcessing);
                class FSignalBatchSizeDim : SHADER_PERMUTATION_RANGE_INT("DIM_SIGNAL_BATCH_SIZE", 1, IScreenSpaceDenoiser::kMaxBatchSize);

                class FSSDSpatialAccumulationCS : public FGlobalShader
                {
                    using FPermutationDomain = TShaderPermutationDomain<FSignalProcessingDim, FSignalBatchSizeDim>;

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        ESignalProcessing SignalProcessing = PermutationVector.Get<FSignalProcessingDim>();
                        if (PermutationVector.Get<FSignalBatchSizeDim>() > SignalMaxBatchSize(SignalProcessing))
                        {
                            return false;
                        }
                        return true;
                    }
                };
                IMPLEMENT_GLOBAL_SHADER(FSSDSpatialAccumulationCS, "/Engine/Private/ScreenSpaceDenoise/SSDSpatialAccumulation.usf", "MainCS", SF_Compute);
                """),
        ],
        output,
        ImmutableDictionary<string, string>.Empty);

        UnrealShaderClass spatial = UnrealShaderClasses.Read(output)["FSSDSpatialAccumulationCS"];

        Assert.Equal([1, 2, 3, 4], spatial.Permutations["DIM_SIGNAL_BATCH_SIZE"]!.Value.ToArray());

        // 反射 (1) はバッチの大きさ 1 の組だけがコンパイルされる。影 (0) は 4 まで。
        Assert.Contains(new KeyValuePair<string, string>("DIM_SIGNAL_BATCH_SIZE==2", "DIM_SIGNAL_PROCESSING==1"), spatial.Exclusions);
        Assert.Contains(new KeyValuePair<string, string>("DIM_SIGNAL_BATCH_SIZE==4", "DIM_SIGNAL_PROCESSING==1"), spatial.Exclusions);
        Assert.DoesNotContain(spatial.Exclusions, e => e.Value == "DIM_SIGNAL_PROCESSING==0" || e.Key == "DIM_SIGNAL_PROCESSING==0");
    }

    /// <summary>基底クラスの組を渡した呼び出しで、組ごとの除外とコンパイルフラグが反映されることを検証する。</summary>
    /// <remarks>TSRRejectShading の基底クラス呼び出しを再現する。</remarks>
    [Fact]
    public void 基底クラスの組を渡して呼ぶ関数も組ごとに実行する()
    {
        string output = Path.Combine(_workDirectory, "GeneratedSubDomain");
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("TemporalSuperResolution.cpp", """
                class FNetworkShader : public FGlobalShader
                {
                public:
                    class FWaveSizeOps : SHADER_PERMUTATION_SPARSE_INT("DIM_WAVE_SIZE", 0, 16);
                    class F16BitVALUDim : SHADER_PERMUTATION_BOOL("DIM_16BIT_VALU");
                    class FAlphaChannelDim : SHADER_PERMUTATION_BOOL("DIM_ALPHA_CHANNEL");
                    using FPermutationDomain = TShaderPermutationDomain<FWaveSizeOps, F16BitVALUDim, FAlphaChannelDim>;

                    static FPermutationDomain RemapPermutation(FPermutationDomain PermutationVector)
                    {
                        if (PermutationVector.Get<FAlphaChannelDim>())
                        {
                            PermutationVector.Set<F16BitVALUDim>(false);
                        }
                        return PermutationVector;
                    }

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters, FPermutationDomain PermutationVector)
                    {
                        if (PermutationVector.Get<FWaveSizeOps>() == 0 && PermutationVector.Get<F16BitVALUDim>())
                        {
                            return false;
                        }
                        return true;
                    }

                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, const FPermutationDomain& PermutationVector, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        if (PermutationVector.Get<F16BitVALUDim>())
                        {
                            OutEnvironment.CompilerFlags.Add(CFLAG_AllowRealTypes);
                        }
                    }
                };

                class FRejectShadingCS : public FNetworkShader
                {
                    class FResurrectionDim : SHADER_PERMUTATION_BOOL("DIM_RESURRECTION");
                    using FPermutationDomain = TShaderPermutationDomain<FNetworkShader::FPermutationDomain, FResurrectionDim>;

                    static FPermutationDomain RemapPermutation(FPermutationDomain PermutationVector)
                    {
                        PermutationVector.Set<FNetworkShader::FPermutationDomain>(
                            FNetworkShader::RemapPermutation(PermutationVector.Get<FNetworkShader::FPermutationDomain>()));
                        return PermutationVector;
                    }

                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        if (PermutationVector != RemapPermutation(PermutationVector))
                        {
                            return false;
                        }
                        if (!FNetworkShader::ShouldCompilePermutation(Parameters, PermutationVector.Get<FNetworkShader::FPermutationDomain>()))
                        {
                            return false;
                        }
                        return true;
                    }

                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        FPermutationDomain PermutationVector(Parameters.PermutationId);
                        FNetworkShader::ModifyCompilationEnvironment(Parameters, PermutationVector.Get<FNetworkShader::FPermutationDomain>(), OutEnvironment);
                    }
                };
                IMPLEMENT_GLOBAL_SHADER(FRejectShadingCS, "/Engine/Private/TemporalSuperResolution/TSRRejectShading.usf", "MainCS", SF_Compute);
                """),
        ],
        output,
        ImmutableDictionary<string, string>.Empty);

        UnrealShaderClass reject = UnrealShaderClasses.Read(output)["FRejectShadingCS"];

        // RemapPermutation (アルファ) と ShouldCompilePermutation (ウェーブの大きさ 0) で除かれる組。
        Assert.Contains(new KeyValuePair<string, string>("DIM_16BIT_VALU==1", "DIM_ALPHA_CHANNEL==1"), reject.Exclusions);
        Assert.Contains(new KeyValuePair<string, string>("DIM_16BIT_VALU==1", "DIM_WAVE_SIZE==0"), reject.Exclusions);

        // ModifyCompilationEnvironment が、16 ビット演算の組だけにフラグを足す。
        Assert.Contains(new KeyValuePair<string, string>("CFLAG_AllowRealTypes==0", "DIM_16BIT_VALU==1"), reject.Exclusions);
        Assert.Contains(new KeyValuePair<string, string>("CFLAG_AllowRealTypes==1", "DIM_16BIT_VALU==0"), reject.Exclusions);
    }

    /// <summary>
    /// 値の数をキャストした列挙のメンバーで書いた次元も、値を決めることを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の MegaLights.cpp の <c>SHADER_PERMUTATION_INT("TILE_TYPE", (int32)MegaLights::ETileType::SHADING_MAX)</c>。
    /// 以前はキャストも列挙のメンバーも読まず、値が決まらなかった。MegaLightsSampling.usf の <c>#ifndef TILE_TYPE</c> の既定の値と合わせて、
    /// <c>TILE_TYPE</c> を並べ直していた。
    /// </remarks>
    [Fact]
    public void 値の数をキャストした列挙のメンバーで書いた次元も値を決める()
    {
        string output = Path.Combine(_workDirectory, "GeneratedCastEnumCount");
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("MegaLights.cpp", """
                namespace MegaLights
                {
                    enum class ETileType : uint8
                    {
                        SimpleShading = 0,
                        ComplexShading = 1,
                        SHADING_MAX = 2,

                        Empty = 2,
                        MAX = 3
                    };
                }

                class FShadeLightSamplesCS : public FGlobalShader
                {
                    class FTileType : SHADER_PERMUTATION_INT("TILE_TYPE", (int32)MegaLights::ETileType::SHADING_MAX);
                    using FPermutationDomain = TShaderPermutationDomain<FTileType>;
                };
                IMPLEMENT_GLOBAL_SHADER(FShadeLightSamplesCS, "/Engine/Private/MegaLights/MegaLightsShading.usf", "ShadeLightSamplesCS", SF_Compute);
                """),
        ],
        output,
        ImmutableDictionary<string, string>.Empty);

        UnrealShaderClass shading = UnrealShaderClasses.Read(output)["FShadeLightSamplesCS"];

        Assert.Equal([0, 1], shading.Permutations["TILE_TYPE"]!.Value.ToArray());
    }

    /// <summary>
    /// 同じ単位を登録したクラスの定義を合わせる。どのクラスでも同じ値なら定義し、違えば構成の軸にする。
    /// </summary>
    [Fact]
    public void 同じ単位のクラスの定義を合わせる()
    {
        UnrealShaderClass first = new(
            "FFirst",
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, [new KeyValuePair<string, string?>("SAME", "1"), new("DIFFERENT", "1"), new("UNKNOWN", null)]),
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, [new KeyValuePair<string, ImmutableArray<int>?>("DIM", [0, 1])]),
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, [new KeyValuePair<string, string?>("CFLAG_InlineRayTracing", "1")]));
        UnrealShaderClass second = new(
            "FSecond",
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, [new KeyValuePair<string, string?>("SAME", "1"), new("DIFFERENT", "2")]),
            ImmutableSortedDictionary<string, ImmutableArray<int>?>.Empty.WithComparers(StringComparer.Ordinal),
            ImmutableSortedDictionary<string, string?>.Empty.WithComparers(StringComparer.Ordinal));

        (ImmutableDictionary<string, string> macros, VariantSpace variants) = UnrealOptions.MergeClasses([first, second]);

        Assert.Equal("1", macros["SAME"]);
        Assert.Equal("0", macros["PLATFORM_SUPPORTS_REAL_TYPES"]);
        Assert.False(macros.ContainsKey("DIFFERENT"));
        Assert.Equal([1, 2], variants.ValueSymbols["DIFFERENT"].ToArray());
        Assert.Equal([0, 1], variants.ValueSymbols["DIM"].ToArray());
        Assert.Equal([0, 1], variants.ValueSymbols["PLATFORM_SUPPORTS_INLINE_RAY_TRACING"].ToArray());
        Assert.Contains("UNKNOWN", variants.Symbols);

        UnrealShaderClass mesh = new(
            "FMeshVS",
            ImmutableSortedDictionary<string, string?>.Empty.WithComparers(StringComparer.Ordinal),
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, [new KeyValuePair<string, ImmutableArray<int>?>(UnrealVertexFactories.Macro, [0, 1])]),
            ImmutableSortedDictionary<string, string?>.Empty.WithComparers(StringComparer.Ordinal));
        (_, VariantSpace meshVariants) = UnrealOptions.MergeClasses([mesh]);
        Assert.Equal([0, 1], meshVariants.ValueSymbols[UnrealVertexFactories.Macro].ToArray());

        // 頂点ファクトリの軸は、クラスが軸にしない解析で使う頂点ファクトリ (FLocalVertexFactory など) を先頭 (既定の構成) にする。
        UnrealShaderClass localMesh = new(
            "FLocalMeshVS",
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, [new KeyValuePair<string, string?>(UnrealVertexFactories.DefaultMacro, "2")]),
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, [new KeyValuePair<string, ImmutableArray<int>?>(UnrealVertexFactories.Macro, [0, 1, 2, 3])]),
            ImmutableSortedDictionary<string, string?>.Empty.WithComparers(StringComparer.Ordinal));
        (_, VariantSpace localVariants) = UnrealOptions.MergeClasses([localMesh]);
        Assert.Equal(
            [.. new[] { 2, 0, 1, 3 }.Select(v => VariantValues.Atom(UnrealVertexFactories.Macro, v))],
            localVariants.Groups.Single(g => g.Symbols.Contains(VariantValues.Atom(UnrealVertexFactories.Macro, 0))).Symbols.ToArray());

        // 値の分からないマクロも、シェーダーが整数と比べていれば、その整数を値にする。
        SourceText shader = SourceText.From(
            """
            #if UNKNOWN == 0
            #elif UNKNOWN == 3 || UNKNOWN != 5
            #endif
            #if UNKNOWNER == 9
            #endif
            int x = UNKNOWN == 7;
            """,
            "Pass.usf");
        Assert.Equal([0, 3, 5], UnrealOptions.ComparedValues(shader, "UNKNOWN").ToArray());

        // 比べた値のどれでもないときの分岐 (#else) も読めるよう、0 も値にする。
        Assert.Equal([0, 9], UnrealOptions.ComparedValues(shader, "UNKNOWNER").ToArray());
        Assert.Empty(UnrealOptions.ComparedValues(shader, "NOT_COMPARED"));

        // 比べた値のほかを #error で止めていれば、0 は入れない。
        SourceText guarded = SourceText.From(
            """
            #if MAX_FIELDS != 4 && MAX_FIELDS != 1

            #error This must match MAX_FIELDS in C++ land
            #endif
            #if MAX_FIELDS > 1
            #endif
            """,
            "Particles.usf");
        Assert.Equal([1, 4], UnrealOptions.ComparedValues(guarded, "MAX_FIELDS").ToArray());

        // 比べる相手は、ファイルで整数に定義したマクロでもよく、左右を入れ替えて書いてもよい。
        SourceText named = SourceText.From(
            """
            #define SIZE_UINT1 (0)
            #define SIZE_UINT4 2 // comment
            #if SIZE_UINT1 == ELEMENT_SIZE
            #elif ELEMENT_SIZE == SIZE_UINT4
            #endif
            """,
            "ByteBuffer.usf");
        Assert.Equal([0, 2], UnrealOptions.ComparedValues(named, "ELEMENT_SIZE").ToArray());

        (_, VariantSpace compared) = UnrealOptions.MergeClasses([first, second], name => UnrealOptions.ComparedValues(shader, name));
        Assert.Equal([0, 3, 5], compared.ValueSymbols["UNKNOWN"].ToArray());

        // クラスが見つからなければ、値の決まったマクロも構成の軸にする。
        (ImmutableDictionary<string, string> withMissing, VariantSpace missingVariants) = UnrealOptions.MergeClasses([first, null]);
        Assert.False(withMissing.ContainsKey("SAME"));
        Assert.Contains("SAME", missingVariants.Symbols);
    }

    /// <summary>どのクラスも必ず定義するが値が決まらないマクロで、シェーダーが既定の値を書いているものは、構成の軸にしないことを検証する。</summary>
    /// <remarks>
    /// Unreal の HeterogeneousVolumesVoxelGridPipeline.usf は <c>#ifndef THREADGROUP_SIZE_3D</c> / <c>#define THREADGROUP_SIZE_3D 1</c> と書き、
    /// C++ は <c>SetDefine</c> で必ず値を与える。定義されている・いないの軸にすると、既定の値の定義を使用するたびに並べ直していた。
    /// 既定の値を書いていない名前 (GPUFastFourierTransformCore.ush の <c>RADIX</c>) に値 1 を与えると、値で長さを決める配列を誤りと報告した。
    /// </remarks>
    [Fact]
    public void 必ず定義するが値が決まらないマクロは既定の値の側を読む()
    {
        static UnrealShaderClass Class(string name, string? value)
            => new(
                name,
                ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, [new KeyValuePair<string, string?>("THREADGROUP_SIZE", value)]),
                ImmutableSortedDictionary<string, ImmutableArray<int>?>.Empty.WithComparers(StringComparer.Ordinal),
                ImmutableSortedDictionary<string, string?>.Empty.WithComparers(StringComparer.Ordinal));

        ImmutableArray<UnrealShaderClass?> always = [Class("FFirst", UnrealShaderClasses.DefinedWithUnknownValue), Class("FSecond", UnrealShaderClasses.DefinedWithUnknownValue)];
        SourceText withFallback = SourceText.From("#ifndef THREADGROUP_SIZE\n#define THREADGROUP_SIZE 64\n#endif\n", "Pass.usf");
        SourceText withoutFallback = SourceText.From("[numthreads(THREADGROUP_SIZE, 1, 1)]\n", "Pass.usf");

        Assert.True(UnrealOptions.HasFallbackDefinition(withFallback, "THREADGROUP_SIZE"));
        Assert.True(UnrealOptions.HasFallbackDefinition(SourceText.From("#if !defined(THREADGROUP_SIZE)\n#define THREADGROUP_SIZE 8\n#endif\n#if defined(THREADGROUP_SIZE)\n#endif\n", "Pass.usf"), "THREADGROUP_SIZE"));
        Assert.False(UnrealOptions.HasFallbackDefinition(withoutFallback, "THREADGROUP_SIZE"));

        // #ifndef の中が #error のもの (HairStrandsVisibilityPS.usf の HAIR_RENDER_MODE) と、値を条件で見るものは、既定の値の側だけを読まない。
        Assert.False(UnrealOptions.HasFallbackDefinition(SourceText.From("#ifndef THREADGROUP_SIZE\n#error Undefined\n#endif\n", "Pass.usf"), "THREADGROUP_SIZE"));
        Assert.False(UnrealOptions.HasFallbackDefinition(SourceText.From("#ifndef THREADGROUP_SIZE\n#define THREADGROUP_SIZE 0\n#endif\n#if THREADGROUP_SIZE\n#endif\n", "Pass.usf"), "THREADGROUP_SIZE"));
        Assert.False(UnrealOptions.HasFallbackDefinition(SourceText.From("#ifndef THREADGROUP_SIZE_X\n#endif\n", "Pass.usf"), "THREADGROUP_SIZE"));

        // 既定の値を書いていれば、定義も構成の軸もしない (既定の値の側を読む)。
        (ImmutableDictionary<string, string> fallback, VariantSpace fallbackVariants) = UnrealOptions.MergeClasses(
            always, hasFallback: name => UnrealOptions.HasFallbackDefinition(withFallback, name));
        Assert.False(fallback.ContainsKey("THREADGROUP_SIZE"));
        Assert.DoesNotContain("THREADGROUP_SIZE", fallbackVariants.Symbols);

        // 既定の値を書いていなければ、今までどおり定義されている・いないの軸にする。
        (_, VariantSpace noFallback) = UnrealOptions.MergeClasses(
            always, hasFallback: name => UnrealOptions.HasFallbackDefinition(withoutFallback, name));
        Assert.Contains("THREADGROUP_SIZE", noFallback.Symbols);

        // シェーダーが値を比べていれば、比べている値を軸にする。
        (_, VariantSpace compared) = UnrealOptions.MergeClasses(always, name => name == "THREADGROUP_SIZE" ? [0, 64] : [], _ => true);
        Assert.Equal([0, 64], compared.ValueSymbols["THREADGROUP_SIZE"].ToArray());

        // 定義するかが決まらないクラスがあれば、既定の値を書いていても、定義されている・いないの軸にする。
        (_, VariantSpace maybe) = UnrealOptions.MergeClasses(
            [Class("FFirst", UnrealShaderClasses.DefinedWithUnknownValue), Class("FSecond", null)], hasFallback: _ => true);
        Assert.Contains("THREADGROUP_SIZE", maybe.Symbols);
    }

    /// <summary>
    /// 既定の値を取り込むヘッダに書いた場合も、必ず定義するが値が決まらないマクロを構成の軸にしないことを検証する。
    /// </summary>
    /// <remarks>
    /// Unreal の DistanceFieldObjectCulling.usf は、DistanceFieldLightingShared.ush の <c>#ifndef UPDATEOBJECTS_THREADGROUP_SIZE</c> の既定の値を使用する。
    /// ファイルだけを調べていたときは軸にし、既定の値を使用する文ごとに並べ直していた。
    /// 取り込むヘッダは、仮想パスでも、取り込むファイルのフォルダーからの相対パスでも探す。
    /// 値を条件で見ているかは、今までどおりファイルだけで調べる。軸の値は、ファイルの条件で比較している整数から作るからである
    /// (GPUFastFourierTransform.usf の <c>RADIX</c> は、ファイルに既定の値を書き、ヘッダが値を比較する。軸にすると #error に到達すると報告した)。
    /// </remarks>
    [Fact]
    public void 取り込むヘッダに書いた既定の値も読む()
    {
        Write("Engine/Shaders/Private/Shared/Fallback.ush", "#ifndef GROUP_SIZE\n#define GROUP_SIZE 64\n#endif\n");
        Write("Engine/Shaders/Private/Shared/Common.ush", "#include \"Fallback.ush\"\n");
        Write("Engine/Shaders/Private/Compared.ush", "#ifndef COMPARED_SIZE\n#define COMPARED_SIZE 1\n#endif\n#ifndef HEADER_COMPARED_SIZE\n#define HEADER_COMPARED_SIZE 1\n#endif\n#if HEADER_COMPARED_SIZE > 32\n#endif\n");
        Write("Engine/Shaders/Private/Pass.usf", """
            #include "/Engine/Private/Shared/Common.ush"
            #include "Compared.ush"
            #if COMPARED_SIZE > 32
            #endif
            groupshared uint Values[GROUP_SIZE];
            [numthreads(GROUP_SIZE, 1, 1)]
            void MainCS() {}
            """);

        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("Pass.cpp", """
                class FPassCS : public FGlobalShader
                {
                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        OutEnvironment.SetDefine(TEXT("GROUP_SIZE"), GetGroupSize());
                        OutEnvironment.SetDefine(TEXT("COMPARED_SIZE"), GetGroupSize());
                        OutEnvironment.SetDefine(TEXT("HEADER_COMPARED_SIZE"), GetGroupSize());
                        OutEnvironment.SetDefine(TEXT("MISSING_SIZE"), GetGroupSize());
                    }
                };

                IMPLEMENT_GLOBAL_SHADER(FPassCS, "/Engine/Private/Pass.usf", "MainCS", SF_Compute);
                """),
        ],
        Path.Combine(_workDirectory, "Generated"));

        UnrealOptions options = new()
        {
            EngineDirectory = Path.Combine(_workDirectory, "Engine"),
            GeneratedDirectory = Path.Combine(_workDirectory, "Generated"),
            PermutationAxes = true,
        };

        string path = Path.Combine(_workDirectory, "Engine", "Shaders", "Private", "Pass.usf");
        SourceText text = SourceText.From(File.ReadAllText(path), path);
        ShaderCompilationUnit unit = Assert.Single(options.CreateRegisteredUnits()!(new ShaderCompilationUnit(text, new TextSpan(0, text.Length))));

        // ヘッダが既定の値を書いた名前は、ヘッダだけが値を条件で見ていても軸にしない。
        // ファイルが値を条件で見ている名前と、既定の値が存在しない名前は、今までどおり軸にする。
        Assert.DoesNotContain("GROUP_SIZE", unit.Variants!.Symbols);
        Assert.DoesNotContain("HEADER_COMPARED_SIZE", unit.Variants.Symbols);
        Assert.Equal([0, 32], unit.Variants.ValueSymbols["COMPARED_SIZE"].ToArray());
        Assert.Contains("MISSING_SIZE", unit.Variants.Symbols);
    }

    /// <summary>
    /// 設定の <c>units:</c> に書かなくても、C++ の登録からエントリポイントとステージの単位を作って解析する。
    /// 単位ごとに、ステージのマクロ (<c>PIXELSHADER=1</c> など、ほかは 0) を定義する。
    /// </summary>
    [Fact]
    public async Task CPlusPlusの登録から単位を作って解析する()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              generated: Generated
            """);

        // どちらの単位でもコンパイルされない分岐 (PIXELSHADER も COMPUTESHADER も 0) は読まない。
        // ステージのマクロを定義しなければ、値が分からないので両方の分岐を読み、宣言されていない名前を報告してしまう。
        Write("Engine/Shaders/Private/Pass.usf", """
            #if PIXELSHADER
            float4 MainPS() : SV_Target0 { return 1; }
            #endif

            #if COMPUTESHADER
            [numthreads(8, 8, 1)]
            void MainCS() {}
            #endif

            #if !PIXELSHADER && !COMPUTESHADER
            float Unused() { return undeclaredInOtherStages; }
            #endif
            """);
        Write("Engine/Shaders/Private/Missing.usf", "float Helper() { return 1; }\n");
        Write("Generated/" + UnrealShaderRegistrations.FileName, """
            # 仮想パス	エントリポイント	ステージ	クラス	マクロ	C++ のファイル
            /Engine/Private/Pass.usf	MainPS	Pixel	FPassPS	IMPLEMENT_GLOBAL_SHADER	Pass.cpp
            /Engine/Private/Pass.usf	MainCS	Compute	FPassCS	IMPLEMENT_GLOBAL_SHADER	Pass.cpp
            /Engine/Private/Missing.usf	MainPS	Pixel	FMissingPS	IMPLEMENT_GLOBAL_SHADER	Missing.cpp
            """);

        WriteGenerationStamp();
        (_, string output, string error) = await RunAsync(Path.Combine(_workDirectory, "Engine", "Shaders"));

        Assert.True(error.Length == 0, error);
        Assert.Contains("2 ファイルを解析", output, StringComparison.Ordinal);

        Assert.DoesNotContain("undeclaredInOtherStages", output, StringComparison.Ordinal);

        // 単位ごとに、そのステージのエントリポイントがある (MainPS は PIXELSHADER が 1 の単位、MainCS は COMPUTESHADER が 1 の単位)。
        Assert.DoesNotContain("Pass.usf(", output, StringComparison.Ordinal);

        // 登録したエントリポイントが無ければ、どの C++ の登録からかを添えて報告する。
        Assert.Contains("Missing.usf", output, StringComparison.Ordinal);
        Assert.Contains("CF0301", output, StringComparison.Ordinal);
        Assert.Contains("IMPLEMENT_GLOBAL_SHADER", output, StringComparison.Ordinal);
    }

    /// <summary>エンジンは、ワークグラフのシェーダーだけをシェーダーモデル 6.8 でコンパイルする。</summary>
    [Theory]
    [InlineData("WorkGraphRoot", false)]
    [InlineData("WorkGraphComputeNode", false)]
    [InlineData("RayGen", true)]
    public async Task ワークグラフのシェーダーモデルを区別する(string frequency, bool reported)
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              generated: Generated
            """);
        Write("Engine/Shaders/Private/Graph.usf", """
            struct FRecord { uint GridSize : SV_DispatchGrid; };
            [Shader("node")]
            [NodeLaunch("broadcasting")]
            [NodeMaxDispatchGrid(8, 1, 1)]
            [numthreads(8, 1, 1)]
            void MainNode(DispatchNodeInputRecord<FRecord> Input) {}
            """);
        Write("Generated/" + UnrealShaderRegistrations.FileName, $"""
            # 仮想パス	エントリポイント	ステージ	クラス	マクロ	C++ のファイル
            /Engine/Private/Graph.usf	MainNode	{frequency}	FGraph	IMPLEMENT_GLOBAL_SHADER	Graph.cpp
            """);

        WriteGenerationStamp();
        (_, string output, _) = await RunAsync(Path.Combine(_workDirectory, "Engine", "Shaders"));

        Assert.Equal(reported, output.Contains("HL0703", StringComparison.Ordinal));
        Assert.Contains("1 ファイルを解析", output, StringComparison.Ordinal);
    }

    /// <summary>エンジンは、エントリポイントの名前を同じ名前のマクロとして定義する。<c>#ifdef</c> で分けたコードは、その単位だけで解析する。</summary>
    [Fact]
    public async Task エントリポイントの名前をマクロとして定義する()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              generated: Generated
            """);
        Write("Engine/Shaders/Private/Grid.usf", """
            #ifdef BuildGridCS
            [numthreads(8, 8, 1)]
            void BuildGridCS() { float x = undeclaredInBuild; }
            #endif

            #ifdef DebugGridPS
            float4 DebugGridPS() : SV_Target0 { return 1; }
            #endif
            """);
        Write("Generated/" + UnrealShaderRegistrations.FileName, """
            # 仮想パス	エントリポイント	ステージ	クラス	マクロ	C++ のファイル
            /Engine/Private/Grid.usf	BuildGridCS	Compute	FBuildGridCS	IMPLEMENT_GLOBAL_SHADER	Grid.cpp
            /Engine/Private/Grid.usf	DebugGridPS	Pixel	FDebugGridPS	IMPLEMENT_GLOBAL_SHADER	Grid.cpp
            """);

        WriteGenerationStamp();
        (_, string output, _) = await RunAsync(Path.Combine(_workDirectory, "Engine", "Shaders"));

        Assert.Contains("undeclaredInBuild", output, StringComparison.Ordinal);

        // エントリポイントは、どちらの単位にもある。
        Assert.DoesNotContain("CF0301", output, StringComparison.Ordinal);
    }

    /// <summary>同じエントリポイントとステージでも、定義するものの違うクラスの登録は別の単位にする。まとめると、片方のクラスのマクロともう片方のパーミュテーションの、実在しない組み合わせを読んでしまう。</summary>
    [Fact]
    public async Task 定義するものの違うクラスは別の単位にする()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              generated: Generated
              permutations: true
            """);

        // FWide は MODE=2 だけを定義し、DIM_X を持たない。DIM_X を持つのは MODE=1 の FNarrow だけである。
        Write("Engine/Shaders/Private/Shared.usf", """
            #if MODE == 2 && DIM_X
            float Cross() { return onlyAcrossClasses; }
            #endif

            float4 MainPS() : SV_Target0 { return MODE; }
            """);

        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("Shared.cpp", """
                class FNarrowPS : public FGlobalShader
                {
                    class FX : SHADER_PERMUTATION_BOOL("DIM_X");
                public:
                    using FPermutationDomain = TShaderPermutationDomain<FX>;
                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        OutEnvironment.SetDefine(TEXT("MODE"), 1);
                    }
                };

                class FWidePS : public FGlobalShader
                {
                    static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                    {
                        OutEnvironment.SetDefine(TEXT("MODE"), 2);
                    }
                };

                IMPLEMENT_GLOBAL_SHADER(FNarrowPS, "/Engine/Private/Shared.usf", "MainPS", SF_Pixel);
                IMPLEMENT_GLOBAL_SHADER(FWidePS, "/Engine/Private/Shared.usf", "MainPS", SF_Pixel);
                """),
        ],
        Path.Combine(_workDirectory, "Generated"));

        WriteGenerationStamp();
        (_, string output, string error) = await RunAsync(Path.Combine(_workDirectory, "Engine", "Shaders"));

        Assert.True(error.Length == 0, error);
        Assert.Contains("1 ファイルを解析", output, StringComparison.Ordinal);
        Assert.DoesNotContain("onlyAcrossClasses", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// 登録したクラスがどれも PC ではコンパイルされないファイルは解析せず、そのことを伝える (UE0003)。
    /// プラットフォームを問う小さな関数 (RHI のヘッダの <c>RHISupportsRenderTargetWriteMask</c>) は、
    /// 本体の式を読んでプラットフォームの設定で答える。PC でもコンパイルされるクラスがあれば、そのクラスで解析する。
    /// </summary>
    [Fact]
    public async Task PCでコンパイルされないシェーダーは解析しない()
    {
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("RHI.h", """
                inline bool RHISupportsRenderTargetWriteMask(const FStaticShaderPlatform Platform)
                {
                	// コメントがあってもよい
                	return FDataDrivenShaderPlatformInfo::GetSupportsRenderTargetWriteMask(Platform);
                }
                """),
            ("Pass.cpp", """
                class FDecodeCS : public FGlobalShader
                {
                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        return RHISupportsRenderTargetWriteMask(Parameters.Platform);
                    }
                };

                class FMobilePS : public FGlobalShader
                {
                    static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                    {
                        return IsMobilePlatform(Parameters.Platform);
                    }
                };

                class FDesktopPS : public FGlobalShader
                {
                };

                IMPLEMENT_GLOBAL_SHADER(FDecodeCS, "/Engine/Private/Decode.usf", "DecodeCS", SF_Compute);
                IMPLEMENT_GLOBAL_SHADER(FMobilePS, "/Engine/Private/Feedback.usf", "MainPS", SF_Pixel);
                IMPLEMENT_GLOBAL_SHADER(FMobilePS, "/Engine/Private/Both.usf", "MobilePS", SF_Pixel);
                IMPLEMENT_GLOBAL_SHADER(FDesktopPS, "/Engine/Private/Both.usf", "DesktopPS", SF_Pixel);
                """),
        ],
        Path.Combine(_workDirectory, "Generated"),
        ImmutableDictionary<string, string>.Empty.Add("bIsPC", "true"));

        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              generated: Generated
            """);

        // エントリポイントはコンソールのヘッダにある。PC で読むと CF0301 になっていた。
        Write("Engine/Shaders/Private/Decode.usf", "float Helper() { return 1; }\n");

        // モバイルでない構成では宣言されない名前を使う。
        Write("Engine/Shaders/Private/Feedback.usf", """
            #if SHADING_PATH_MOBILE
            float4 Buffer;
            #endif
            float4 MainPS() : SV_Target0 { return Buffer; }
            """);

        // PC でもコンパイルされるクラスがあれば、そのクラスの登録だけで解析する (MobilePS は無くてよい)。
        Write("Engine/Shaders/Private/Both.usf", "float4 DesktopPS() : SV_Target0 { return undeclaredOnDesktop; }\n");

        WriteGenerationStamp();
        (_, string output, string error) = await RunAsync(Path.Combine(_workDirectory, "Engine", "Shaders"));

        Assert.True(error.Length == 0, error);
        Assert.Contains("Decode.usf(1:1): info UE0003", output, StringComparison.Ordinal);
        Assert.Contains("FDecodeCS", output, StringComparison.Ordinal);
        Assert.Contains("Feedback.usf(1:1): info UE0003", output, StringComparison.Ordinal);
        Assert.DoesNotContain("CF0301", output, StringComparison.Ordinal);
        Assert.DoesNotContain("'Buffer'", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Both.usf(1:1): info UE0003", output, StringComparison.Ordinal);
        Assert.Contains("'undeclaredOnDesktop'", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// コンソール変数の値 (C++ の既定値と、ini の値) で、<c>GlobalBeginCompileShader</c> がどのシェーダーにも定義するマクロを求め、
    /// <c>ShouldCompilePermutation</c> にも答える。引数の無い 1 段の関数 (<c>Substrate::IsSubstrateEnabled()</c>) と、
    /// クラスの <c>bool</c> を返す関数 (<c>IsSupported</c>) も実行する。答えられない呼び出しがあっても、式の残りは読む。
    /// </summary>
    [Fact]
    public void コンソール変数の値でエンジンが定義するマクロとコンパイルされる組を求める()
    {
        (string Path, string Text)[] sources =
        [
            ("RenderUtils.cpp", """
                static TAutoConsoleVariable<int32> CVarSubstrate(
                	TEXT("r.Substrate"),
                	0,
                	TEXT("Enable Substrate materials (Beta)."),
                	ECVF_ReadOnly);
                static int32 GHairStrips = 1;
                static FAutoConsoleVariableRef CVarHairStrips(TEXT("r.HairStrands.Strips"), GHairStrips, TEXT(""));

                namespace Substrate
                {
                	bool IsSubstrateEnabled()
                	{
                		return CVarSubstrate.GetValueOnAnyThread() > 0;
                	}
                }
                """),
            ("ShaderCompiler.cpp", """
                void GlobalBeginCompileShader(const FString& DebugGroupName, FShaderTarget Target, FShaderCompilerInput& Input)
                {
                	const bool bSubstrate = Substrate::IsSubstrateEnabled() && IsSubstrateSupportForShaderPipeline(Input);
                	{
                		SET_SHADER_DEFINE(Input.Environment, SUBSTRATE_ENABLED, bSubstrate ? 1 : 0);
                	}
                	{
                		static const auto CVar = IConsoleManager::Get().FindTConsoleVariableDataInt(TEXT("r.HairStrands.Strips"));
                		SET_SHADER_DEFINE(Input.Environment, USE_HAIR_STRIPS, CVar ? (CVar->GetValueOnAnyThread() != 0) : 0);
                	}
                	SET_SHADER_DEFINE(Input.Environment, PIXELSHADER, Target.Frequency == SF_Pixel);
                	if (FSceneInterface::GetShadingPath(GetMaxSupportedFeatureLevel(ShaderPlatform)) == EShadingPath::Deferred)
                	{
                		SET_SHADER_DEFINE(Input.Environment, SHADING_PATH_DEFERRED, 1);
                	}
                }
                """),
            ("Pass.cpp", """
                static bool IsVisualizeSupported(EShaderPlatform InPlatform)
                {
                	return Substrate::IsSubstrateEnabled() && GetMaxSupportedFeatureLevel(InPlatform) >= ERHIFeatureLevel::SM5;
                }

                class FVisualizeCS : public FGlobalShader
                {
                	static bool IsSupported(EShaderPlatform InPlatform)
                	{
                		return IsVisualizeSupported(InPlatform);
                	}

                	static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                	{
                		return IsSupported(Parameters.Platform);
                	}
                };

                IMPLEMENT_GLOBAL_SHADER(FVisualizeCS, "/Engine/Private/Visualize.usf", "MainCS", SF_Compute);
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        ImmutableDictionary<string, string> defines = UnrealShaderClasses.ReadGlobalDefines(output);
        Assert.Equal("0", defines["SUBSTRATE_ENABLED"]);
        Assert.Equal("1", defines["USE_HAIR_STRIPS"]);

        // PC の SM6 は遅延シェーディングである。
        Assert.Equal("1", defines["SHADING_PATH_DEFERRED"]);

        // ステージで変わるものは、値が決まらないので書かない。
        Assert.False(defines.ContainsKey("PIXELSHADER"));
        Assert.True(UnrealShaderClasses.Read(output)["FVisualizeCS"].NeverCompiled);

        // ini の値が C++ の既定値より優先する。Substrate を有効にすると、SUBSTRATE_ENABLED は決まらない
        // (IsSubstrateSupportForShaderPipeline に答えられない)。クラスはコンパイルされうる。
        string enabled = Path.Combine(_workDirectory, "Enabled");
        UnrealUniformBufferGenerator.GenerateFromTexts(
            sources,
            enabled,
            consoleVariableOverrides: ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add("r.Substrate", "True"));

        Assert.False(UnrealShaderClasses.ReadGlobalDefines(enabled).ContainsKey("SUBSTRATE_ENABLED"));
        Assert.False(UnrealShaderClasses.Read(enabled)["FVisualizeCS"].NeverCompiled);
    }

    /// <summary>
    /// <c>GlobalBeginCompileShader</c> の後半のマクロも求める (UE 5.5 で <c>SHADING_PATH_DEFERRED</c> と
    /// <c>FORWARD_SHADING_FORCES_SKYLIGHT_CUBEMAPS_BLENDING</c> が抜けていた)。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item><description>
    ///     エンジンの C++ に <c>enum EShadingPath</c> があると、<c>EShadingPath::Deferred</c> は数になる。
    ///     <c>GetShadingPath</c> の答えも数にしないと、比べられずに決まらなかった
    ///   </description></item>
    ///   <item><description>
    ///     プラットフォームを問う関数が、シェーダーの登録の無いファイル (<c>RenderUtils.cpp</c>) にあると、読んでいなかった
    ///   </description></item>
    ///   <item><description>
    ///     プラットフォームごとの ini の値 (<c>static FShaderPlatformCachedIniValue&lt;int32&gt; CVar(TEXT("r.X"));</c>) を、コンソール変数として読む
    ///   </description></item>
    /// </list>
    /// </remarks>
    [Fact]
    public void GlobalBeginCompileShaderの後半のマクロも求める()
    {
        (string Path, string Text)[] sources =
        [
            ("SceneInterface.h", """
                enum class EShadingPath
                {
                	Mobile,
                	Deferred,
                	Num,
                };
                namespace ERHIFeatureLevel
                {
                	enum Type : int
                	{
                		/** OpenGL ES 3.1 */
                		ES3_1,
                		SM5,
                		SM6,
                		Num
                	};
                };
                """),
            ("RenderUtils.cpp", """
                static TAutoConsoleVariable<int32> CVarForwardShadingForceSkyBoxBlending(
                	TEXT("r.ForwardShading.ForceSkyLightCubemapBlending"),
                	0,
                	TEXT(""),
                	ECVF_ReadOnly);

                bool ForwardShadingForcesSkyLightCubemapBlending(const FStaticShaderPlatform Platform)
                {
                	static FShaderPlatformCachedIniValue<int32> CVar(TEXT("r.ForwardShading.ForceSkyLightCubemapBlending"));
                	return CVar.Get(Platform) > 0;
                }
                """),
            ("ShaderCompiler.cpp", """
                void GlobalBeginCompileShader(const FString& DebugGroupName, FShaderTarget Target, FShaderCompilerInput& Input)
                {
                	if (GDumpShaderDebugInfoBindless)
                	{
                		// ラムダの中の return は、この関数から戻らない。
                		auto GetBindlessString = [](ERHIBindlessConfiguration InConfig)
                			{
                				switch (InConfig)
                				{
                				default:
                				case ERHIBindlessConfiguration::Disabled: return TEXT("Off");
                				}
                			};
                	}
                	SET_SHADER_DEFINE(Input.Environment, SM5_OR_LATER, GetMaxSupportedFeatureLevel(ShaderPlatform) >= ERHIFeatureLevel::SM5);
                	SET_SHADER_DEFINE(Input.Environment, FORWARD_SHADING_FORCES_SKYLIGHT_CUBEMAPS_BLENDING, ForwardShadingForcesSkyLightCubemapBlending(ShaderPlatform) ? 1 : 0);
                	if (FSceneInterface::GetShadingPath(GetMaxSupportedFeatureLevel(ShaderPlatform)) == EShadingPath::Deferred)
                	{
                		SET_SHADER_DEFINE(Input.Environment, SHADING_PATH_DEFERRED, 1);
                	}
                }
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        ImmutableDictionary<string, string> defines = UnrealShaderClasses.ReadGlobalDefines(output);
        Assert.Equal("1", defines["SHADING_PATH_DEFERRED"]);
        Assert.Equal("0", defines["FORWARD_SHADING_FORCES_SKYLIGHT_CUBEMAPS_BLENDING"]);

        // 名前空間で包んだ列挙 (ERHIFeatureLevel::SM5) を、名前空間の名前で引く。PC の Direct3D 12 は SM6。
        Assert.Equal("1", defines["SM5_OR_LATER"]);

        // ini の値 (DefaultEngine.ini の [/Script/Engine.RendererSettings]) が C++ の既定値より優先する。
        string forced = Path.Combine(_workDirectory, "Forced");
        UnrealUniformBufferGenerator.GenerateFromTexts(
            sources,
            forced,
            consoleVariableOverrides: ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
                .Add("r.ForwardShading.ForceSkyLightCubemapBlending", "1"));

        Assert.Equal("1", UnrealShaderClasses.ReadGlobalDefines(forced)["FORWARD_SHADING_FORCES_SKYLIGHT_CUBEMAPS_BLENDING"]);
    }

    /// <summary>ターゲットプラットフォームの設定、変数を参照するコンソール変数、作業用の色空間から、エンジンのマクロを求める。</summary>
    [Fact]
    public void エンジンの設定を返す関数からマクロを求める()
    {
        (string Path, string Text)[] sources =
        [
            ("TargetPlatformSettingsBase.cpp", """
                bool FTargetPlatformSettingsBase::UsesDBuffer() const
                {
                	static IConsoleVariable* CVar = IConsoleManager::Get().FindConsoleVariable(TEXT("r.DBuffer"));
                	return CVar ? (CVar->GetInt() != 0) : false;
                }
                bool FTargetPlatformSettingsBase::VelocityEncodeDepth() const
                {
                	return true;
                }
                """),
            ("ConsoleManager.cpp", """
                static TAutoConsoleVariable<int32> CVarDBuffer(TEXT("r.DBuffer"), 1, TEXT(""), ECVF_ReadOnly);
                static TAutoConsoleVariable<int32> CVarStaticLighting(TEXT("r.AllowStaticLighting"), 1, TEXT(""), ECVF_ReadOnly);
                """),

            // IConsoleManager::Get() と同じ名前の、ほかのクラスと、クラスの外の関数。
            ("Other.h", """
                class FOther : public FGlobalShader
                {
                	static bool Get() { return false; }
                };
                int32 Get() { return 3; }
                """),
            ("ShaderCompiler.cpp", """
                static int32 GSShaderCheckLevel = 1;
                static FAutoConsoleVariableRef CVarShaderCheckLevel(TEXT("r.Shaders.CheckLevel"), GSShaderCheckLevel, TEXT(""));
                void GlobalBeginCompileShader(FShaderTarget Target, bool bAllowDevelopmentShaderCompile, FShaderCompilerInput& Input)
                {
                	SET_SHADER_DEFINE(Input.Environment, USE_DBUFFER, IsUsingDBuffers((EShaderPlatform)Target.Platform) ? 1 : 0);
                	SET_SHADER_DEFINE(Input.Environment, ALLOW_STATIC_LIGHTING, FReadOnlyCVARCache::AllowStaticLighting() ? 1 : 0);
                	SET_SHADER_DEFINE(Input.Environment, DO_CHECK, GSShaderCheckLevel > 0 ? 1 : 0);
                	SET_SHADER_DEFINE(Input.Environment, DO_GUARD_SLOW, GSShaderCheckLevel > 1 ? 1 : 0);
                	SET_SHADER_DEFINE(Input.Environment, WORKING_COLOR_SPACE_IS_SRGB, FColorSpace::GetWorking().IsSRGB() ? 1 : 0);
                	SET_SHADER_DEFINE_AND_COMPILE_ARGUMENT(Input.Environment, PLATFORM_MAX_SAMPLERS, 32);
                	if (VelocityEncodeDepth((EShaderPlatform)Target.Platform))
                	{
                		SET_SHADER_DEFINE(Input.Environment, VELOCITY_ENCODE_DEPTH, 1);
                	}
                	if (bAllowDevelopmentShaderCompile)
                	{
                		SET_SHADER_DEFINE(Input.Environment, COMPILE_SHADERS_FOR_DEVELOPMENT, 1);
                	}
                }
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        ImmutableDictionary<string, string> defines = UnrealShaderClasses.ReadGlobalDefines(output);
        Assert.Equal(
            "ALLOW_STATIC_LIGHTING=1 COMPILE_SHADERS_FOR_DEVELOPMENT=1 DO_CHECK=1 DO_GUARD_SLOW=0 PLATFORM_MAX_SAMPLERS=32 USE_DBUFFER=1 VELOCITY_ENCODE_DEPTH=1 WORKING_COLOR_SPACE_IS_SRGB=1",
            string.Join(" ", defines.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)));

        string changed = Path.Combine(_workDirectory, "Changed");
        UnrealUniformBufferGenerator.GenerateFromTexts(
            sources,
            changed,
            consoleVariableOverrides: ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
                .Add("r.DBuffer", "0")
                .Add("WorkingColorSpaceChoice", "Rec2020"));

        ImmutableDictionary<string, string> overridden = UnrealShaderClasses.ReadGlobalDefines(changed);
        Assert.Equal("0", overridden["USE_DBUFFER"]);
        Assert.Equal("0", overridden["WORKING_COLOR_SPACE_IS_SRGB"]);
    }

    /// <summary>クラスの定義の値が、引数のない関数・クラスの中の定数・整数の演算・<c>FMath</c> の式でも値を求める。</summary>
    [Fact]
    public void クラスの定義の値を式から求める()
    {
        (string Path, string Text)[] sources =
        [
            ("Base.h", """
                struct FSortBuffer
                {
                	static const uint32 SliceCount = 5;
                };
                class FBaseCS : public FGlobalShader
                {
                public:
                	static const uint32 GroupSize = 8;
                	static int32 GetGroupSize() { return 8; }
                	static int32 GetGroupSize1D() { return GetGroupSize() * GetGroupSize(); }
                };
                """),
            ("Pass.cpp", """
                static constexpr int32 GTileSize = 1u << 3;
                class FPassCS : public FBaseCS
                {
                	static constexpr uint32 Squared = GroupSize * GroupSize;
                	static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                	{
                		OutEnvironment.SetDefine(TEXT("BY_FUNCTION"), GetGroupSize());
                		OutEnvironment.SetDefine(TEXT("BY_PRODUCT"), GetGroupSize1D());
                		OutEnvironment.SetDefine(TEXT("BY_CONSTANT"), Squared);
                		OutEnvironment.SetDefine(TEXT("BY_FILE"), GTileSize);
                		OutEnvironment.SetDefine(TEXT("BY_OTHER_CLASS"), FSortBuffer::SliceCount);
                		OutEnvironment.SetDefine(TEXT("BY_PRECEDENCE"), 1 + 2 * 3 - 8 / 4);
                		OutEnvironment.SetDefine(TEXT("BY_MASK"), (7 & 6) | 8);
                		OutEnvironment.SetDefine(TEXT("BY_MATH"), FMath::DivideAndRoundUp(GTileSize, 3));
                		OutEnvironment.SetDefine(TEXT("BY_CAST"), static_cast<int32>(GTileSize));
                		OutEnvironment.SetDefine(TEXT("BY_UNKNOWN_CLASS"), FElsewhere::GetGroupSize());
                	}
                };
                IMPLEMENT_GLOBAL_SHADER(FPassCS, "/Engine/Private/Pass.usf", "MainCS", SF_Compute);
                """),
            ("Free.cpp", """
                int32 GetGroupSize() { return 64; }
                bool IsFeatureOn(const FStaticShaderPlatform Platform) { return true; }
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        UnrealShaderClass pass = UnrealShaderClasses.Read(output)["FPassCS"];
        Assert.Equal("8", pass.Defines["BY_FUNCTION"]);
        Assert.Equal("64", pass.Defines["BY_PRODUCT"]);
        Assert.Equal("64", pass.Defines["BY_CONSTANT"]);
        Assert.Equal("8", pass.Defines["BY_FILE"]);
        Assert.Equal("5", pass.Defines["BY_OTHER_CLASS"]);
        Assert.Equal("5", pass.Defines["BY_PRECEDENCE"]);
        Assert.Equal("14", pass.Defines["BY_MASK"]);
        Assert.Equal("3", pass.Defines["BY_MATH"]);
        Assert.Equal("8", pass.Defines["BY_CAST"]);

        // 宣言が見つからないクラスの関数を、同じ名前のほかの関数の値にしない。
        Assert.Equal("#?", pass.Defines["BY_UNKNOWN_CLASS"]);
    }

    /// <summary>条件の決まらない分岐の中の <c>return</c> も、関数の戻り値に入れる。</summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item><description>
    ///     <c>if (決まらない) { return true; } return false;</c> は決まらない。後ろの <c>return false;</c> だけを見ると、
    ///     コンパイルされるクラスを、されないと読む (PostProcessMaterial.cpp の FPostProcessMaterialPS)
    ///   </description></item>
    ///   <item><description>
    ///     <c>if (決まらない) { return false; } return false;</c> は false である (Substrate.cpp の FSubstrateClosureTilePassCS)
    ///   </description></item>
    ///   <item><description>
    ///     決まらない分岐が戻るだけなら、そのあとのローカル変数の値は使える。交差シェーダーを使うクラスは、
    ///     プロシージャルなプリミティブを扱える頂点ファクトリとだけコンパイルされる (PathTracing.cpp の TPathTracingMaterial)
    ///   </description></item>
    /// </list>
    /// </remarks>
    [Fact]
    public void 決まらない分岐の中のreturnも戻り値に入れる()
    {
        (string Path, string Text)[] sources =
        [
            ("VertexFactories.cpp", """
                IMPLEMENT_VERTEX_FACTORY_TYPE(FLocalVertexFactory, "/Engine/Private/LocalVertexFactory.ush",
                	EVertexFactoryFlags::UsedWithMaterials | EVertexFactoryFlags::SupportsRayTracing);
                IMPLEMENT_VERTEX_FACTORY_TYPE(FHairStrandsVertexFactory, "/Engine/Private/HairStrands/HairStrandsVertexFactory.ush",
                	EVertexFactoryFlags::UsedWithMaterials | EVertexFactoryFlags::SupportsRayTracing | EVertexFactoryFlags::SupportsRayTracingProceduralPrimitive);
                """),
            ("Passes.cpp", """
                class FPostProcessPS : public FMaterialShader
                {
                	static bool ShouldCompilePermutation(const FMaterialShaderPermutationParameters& Parameters)
                	{
                		if (Parameters.MaterialParameters.MaterialDomain == MD_PostProcess)
                		{
                			return !IsMobilePlatform(Parameters.Platform);
                		}
                		return false;
                	}
                };
                IMPLEMENT_MATERIAL_SHADER_TYPE(, FPostProcessPS, TEXT("/Engine/Private/PostProcess.usf"), TEXT("MainPS"), SF_Pixel);

                class FDisabledCS : public FGlobalShader
                {
                	static bool ShouldCompilePermutation(const FGlobalShaderPermutationParameters& Parameters)
                	{
                		if (UnknownCondition(Parameters.Platform))
                		{
                			return false;
                		}
                		return IsMobilePlatform(Parameters.Platform);
                	}
                };
                IMPLEMENT_GLOBAL_SHADER(FDisabledCS, "/Engine/Private/Disabled.usf", "MainCS", SF_Compute);

                template<bool UseIntersectionShader>
                class TPathTracingMaterial : public FMeshMaterialShader
                {
                	static bool ShouldCompilePermutation(const FMeshMaterialShaderPermutationParameters& Parameters)
                	{
                		if (Parameters.MaterialParameters.MaterialDomain != MD_Surface)
                		{
                			return false;
                		}
                		const bool bUseProceduralPrimitive = Parameters.VertexFactoryType->SupportsRayTracingProceduralPrimitive();
                		if (UseIntersectionShader != bUseProceduralPrimitive)
                		{
                			return false;
                		}
                		return true;
                	}
                };
                using FPathTracingIS = TPathTracingMaterial<true>;
                IMPLEMENT_MATERIAL_SHADER_TYPE(template <>, FPathTracingIS, TEXT("/Engine/Private/Hit.usf"), TEXT("closesthit=MainCHS intersection=MainIS"), SF_RayHitGroup);
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        ImmutableDictionary<string, UnrealShaderClass> classes = UnrealShaderClasses.Read(output);
        Assert.False(classes["FPostProcessPS"].NeverCompiled);
        Assert.True(classes["FDisabledCS"].NeverCompiled);

        // 名前の順: 0 FHairStrandsVertexFactory、1 FLocalVertexFactory。
        string[] lines = File.ReadAllLines(Path.Combine(output, UnrealShaderClasses.FileName));
        Assert.Contains("TPathTracingMaterial<true>\tpermutation\tSHADERLYN_VERTEX_FACTORY\t0", lines);
    }

    /// <summary>
    /// 名前空間に書いた <c>ModifyCompilationEnvironment</c> を、名前空間の名前を付けた呼び出しから追う
    /// (UE 5.5 の <c>DecalRendering::ModifyCompilationEnvironment</c>。デカールのクラスが呼び、<c>IS_DECAL</c> を定義する)。
    /// </summary>
    [Fact]
    public void 名前空間のModifyCompilationEnvironmentの呼び出しを追う()
    {
        (string Path, string Text)[] sources =
        [
            ("DecalRenderingCommon.cpp", """
                namespace DecalRendering
                {
                	void ModifyCompilationEnvironment(EShaderPlatform Platform, FShaderCompilerEnvironment& OutEnvironment)
                	{
                		OutEnvironment.SetDefine(TEXT("IS_DECAL"), 1);
                	}
                }
                """),
            ("Decals.cpp", """
                class FDecalPS : public FMaterialShader
                {
                	static void ModifyCompilationEnvironment(const FMaterialShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                	{
                		DecalRendering::ModifyCompilationEnvironment(Parameters.Platform, OutEnvironment);
                	}
                };
                IMPLEMENT_MATERIAL_SHADER_TYPE(, FDecalPS, TEXT("/Engine/Private/Decal.usf"), TEXT("MainPS"), SF_Pixel);
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        Assert.Equal("1", UnrealShaderClasses.Read(output)["FDecalPS"].Defines["IS_DECAL"]);
    }

    /// <summary>
    /// メッシュに描くマテリアルのシェーダーは、頂点ファクトリを構成の軸にする。
    /// シェーダーのクラスの <c>ShouldCompilePermutation</c> と、頂点ファクトリの側の <c>ShouldCompilePermutation</c> (ステージで答える) で、
    /// 組み合わせる頂点ファクトリを絞る。
    /// </summary>
    [Fact]
    public void 頂点ファクトリを軸にしてクラスごとに絞る()
    {
        (string Path, string Text)[] sources =
        [
            ("VertexFactories.cpp", """
                bool FNaniteVertexFactory::ShouldCompilePermutation(const FVertexFactoryShaderPermutationParameters& Parameters)
                {
                	return Parameters.ShaderType->GetFrequency() == SF_Compute && Parameters.MaterialParameters.bIsUsedWithNanite;
                }
                IMPLEMENT_VERTEX_FACTORY_TYPE(FLocalVertexFactory, "/Engine/Private/LocalVertexFactory.ush",
                	EVertexFactoryFlags::UsedWithMaterials | EVertexFactoryFlags::SupportsLumenMeshCards);
                IMPLEMENT_VERTEX_FACTORY_TYPE(FHairStrandsVertexFactory, "/Engine/Private/HairStrands/HairStrandsVertexFactory.ush",
                	EVertexFactoryFlags::UsedWithMaterials | EVertexFactoryFlags::SupportsRayTracingProceduralPrimitive);
                IMPLEMENT_VERTEX_FACTORY_TYPE(FNaniteVertexFactory, "/Engine/Private/Nanite/NaniteVertexFactory.ush",
                	EVertexFactoryFlags::UsedWithMaterials | EVertexFactoryFlags::SupportsLumenMeshCards);
                """),
            ("Passes.cpp", """
                class FHairVS : public FMeshMaterialShader
                {
                	static bool ShouldCompilePermutation(const FMeshMaterialShaderPermutationParameters& Parameters)
                	{
                		return Parameters.VertexFactoryType->GetFName() == FName(TEXT("FHairStrandsVertexFactory"));
                	}
                };
                class FCardVS : public FMeshMaterialShader
                {
                	static bool ShouldCompilePermutation(const FMeshMaterialShaderPermutationParameters& Parameters)
                	{
                		return Parameters.MaterialParameters.MaterialDomain == MD_Surface && Parameters.VertexFactoryType->SupportsLumenMeshCards();
                	}
                };
                class FAnyVS : public FMeshMaterialShader
                {
                	static bool ShouldCompilePermutation(const FMeshMaterialShaderPermutationParameters& Parameters)
                	{
                		return true;
                	}
                };
                IMPLEMENT_MATERIAL_SHADER_TYPE(, FHairVS, TEXT("/Engine/Private/Hair.usf"), TEXT("Main"), SF_Vertex);
                IMPLEMENT_MATERIAL_SHADER_TYPE(, FCardVS, TEXT("/Engine/Private/Card.usf"), TEXT("Main"), SF_Vertex);
                IMPLEMENT_MATERIAL_SHADER_TYPE(, FAnyVS, TEXT("/Engine/Private/Any.usf"), TEXT("Main"), SF_Vertex);
                template<bool UseAnyHitShader, bool UseIntersectionShader>
                class THitCHS : public FMeshMaterialShader
                {
                	static bool ShouldCompilePermutation(const FMeshMaterialShaderPermutationParameters& Parameters)
                	{
                		static FShaderPlatformCachedIniValue<int32> CVarCompileMaterialAHS(TEXT("r.RayTracing.CompileMaterialAHS"));
                		const bool bWantAnyHitShader = ((CVarCompileMaterialAHS.Get(Parameters.Platform) != 0) && Parameters.MaterialParameters.bIsMasked);
                		const bool bSupportProceduralPrimitive = Parameters.VertexFactoryType->SupportsRayTracingProceduralPrimitive() && FDataDrivenShaderPlatformInfo::GetSupportsRayTracingProceduralPrimitive(Parameters.Platform);
                		return (bWantAnyHitShader == UseAnyHitShader)
                			&& (UseIntersectionShader == bSupportProceduralPrimitive);
                	}
                };
                using FHitCHS_IS = THitCHS<false, true>;
                IMPLEMENT_MATERIAL_SHADER_TYPE(template <>, FHitCHS_IS, TEXT("/Engine/Private/Hit.usf"), TEXT("closesthit=MainCHS intersection=MainIS"), SF_RayHitGroup);
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        // 名前の順: 0 FHairStrandsVertexFactory、1 FLocalVertexFactory、2 FNaniteVertexFactory。
        string[] classes = File.ReadAllLines(Path.Combine(output, UnrealShaderClasses.FileName));
        Assert.Contains("FHairVS\tpermutation\tSHADERLYN_VERTEX_FACTORY\t0", classes);
        Assert.Contains("FHairVS\tdefine\tSHADERLYN_DEFAULT_VERTEX_FACTORY\t0", classes);

        // MaterialDomain は分からないが、頂点ファクトリの答えで決まる。Nanite は頂点シェーダーとはコンパイルされない。
        Assert.Contains("FCardVS\tpermutation\tSHADERLYN_VERTEX_FACTORY\t1", classes);
        Assert.Contains("FAnyVS\tpermutation\tSHADERLYN_VERTEX_FACTORY\t0 1", classes);
        Assert.Contains("FAnyVS\tdefine\tSHADERLYN_DEFAULT_VERTEX_FACTORY\t1", classes);

        // 交差シェーダーを使うクラスは、プロシージャルなプリミティブを扱える頂点ファクトリとだけコンパイルされる。
        Assert.Contains("THitCHS<false,true>\tpermutation\tSHADERLYN_VERTEX_FACTORY\t0", classes);

        string vertexFactory = File.ReadAllText(Path.Combine(output, UnrealVertexFactories.FileName));
        Assert.Contains("#include \"/Engine/Private/HairStrands/HairStrandsVertexFactory.ush\"", vertexFactory, StringComparison.Ordinal);
        Assert.Contains("#include \"/Engine/Generated/ShaderlynVertexFactoryDefines.ush\"", vertexFactory, StringComparison.Ordinal);
        string vertexFactoryDefines = File.ReadAllText(Path.Combine(output, UnrealVertexFactories.DefinesFileName));
        Assert.Contains("#define SHADERLYN_VERTEX_FACTORY SHADERLYN_DEFAULT_VERTEX_FACTORY", vertexFactoryDefines, StringComparison.Ordinal);
    }

    /// <summary>
    /// 頂点ファクトリの <c>ModifyCompilationEnvironment</c> は、<c>Parameters.VertexFactoryType</c> をその頂点ファクトリとして実行する。
    /// <c>UseGPUScene</c> は、解析するプラットフォーム (PC の Direct3D 12、SM6) の答え (使用する) にする。
    /// 決まらないと、<c>VF_SUPPORTS_PRIMITIVE_SCENE_DATA</c> を生成物に書かず、シェーダーが 0 として読んでいた
    /// (UE 5.5 の <c>LocalVertexFactory.cpp</c>。レイトレーシングのヒットシェーダーで <c>#error</c> に到達した)。
    /// スキンメッシュの頂点ファクトリのテンプレートの実引数 (骨の影響数) は、登録の型の名前 (<c>…Default</c> / <c>…Unlimited</c>) で決める。
    /// ほかの頂点ファクトリの関数を呼び出しても (<c>FSplineMeshVertexFactory</c> から <c>FLocalVertexFactory::ModifyCompilationEnvironment</c>)、
    /// <c>Parameters.VertexFactoryType</c> は呼び出した頂点ファクトリである。
    /// </summary>
    [Fact]
    public void 頂点ファクトリのマクロをその頂点ファクトリの答えで決める()
    {
        (string Path, string Text)[] sources =
        [
            ("VertexFactories.cpp", """
                void FLocalVertexFactory::ModifyCompilationEnvironment(const FVertexFactoryShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                {
                	const bool bVFSupportsPrimtiveSceneData = Parameters.VertexFactoryType->SupportsPrimitiveIdStream() && UseGPUScene(Parameters.Platform, GetMaxSupportedFeatureLevel(Parameters.Platform));
                	OutEnvironment.SetDefine(TEXT("VF_SUPPORTS_PRIMITIVE_SCENE_DATA"), bVFSupportsPrimtiveSceneData);
                }
                void FOtherVertexFactory::ModifyCompilationEnvironment(const FVertexFactoryShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                {
                	OutEnvironment.SetDefine(TEXT("VF_SUPPORTS_PRIMITIVE_SCENE_DATA"), Parameters.VertexFactoryType->SupportsPrimitiveIdStream() && UseGPUScene(Parameters.Platform));
                }
                IMPLEMENT_VERTEX_FACTORY_TYPE(FLocalVertexFactory, "/Engine/Private/LocalVertexFactory.ush",
                	EVertexFactoryFlags::UsedWithMaterials | EVertexFactoryFlags::SupportsPrimitiveIdStream);
                IMPLEMENT_VERTEX_FACTORY_TYPE(FOtherVertexFactory, "/Engine/Private/OtherVertexFactory.ush",
                	EVertexFactoryFlags::UsedWithMaterials);
                void FSplineMeshVertexFactory::ModifyCompilationEnvironment(const FVertexFactoryShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                {
                	OutEnvironment.SetDefine(TEXT("USE_SPLINEDEFORM"), TEXT("1"));
                	FLocalVertexFactory::ModifyCompilationEnvironment(Parameters, OutEnvironment);
                }
                IMPLEMENT_VERTEX_FACTORY_TYPE(FSplineMeshVertexFactory, "/Engine/Private/LocalVertexFactory.ush",
                	EVertexFactoryFlags::UsedWithMaterials | EVertexFactoryFlags::SupportsPrimitiveIdStream);
                enum GPUSkinBoneInfluenceType
                {
                	DefaultBoneInfluence,
                	UnlimitedBoneInfluence
                };
                template <GPUSkinBoneInfluenceType BoneInfluenceType>
                class TGPUSkinVertexFactory : public FGPUBaseSkinVertexFactory
                {
                };
                template <GPUSkinBoneInfluenceType BoneInfluenceType>
                void TGPUSkinVertexFactory<BoneInfluenceType>::ModifyCompilationEnvironment(const FVertexFactoryShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                {
                	OutEnvironment.SetDefine(TEXT("GPU_SKINNED_MESH_FACTORY"), 1);
                	OutEnvironment.SetDefine(TEXT("GPUSKIN_UNLIMITED_BONE_INFLUENCE"), BoneInfluenceType == UnlimitedBoneInfluence ? 1 : 0);
                }
                IMPLEMENT_GPUSKINNING_VERTEX_FACTORY_TYPE(TGPUSkinVertexFactory, "/Engine/Private/GpuSkinVertexFactory.ush", EVertexFactoryFlags::UsedWithMaterials);
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        // 名前の順: 0 FLocalVertexFactory、1 FOtherVertexFactory、2 FSplineMeshVertexFactory、3 TGPUSkinVertexFactoryDefault、4 TGPUSkinVertexFactoryUnlimited。
        string defines = File.ReadAllText(Path.Combine(output, UnrealVertexFactories.DefinesFileName)).ReplaceLineEndings("\n");
        string local = Between("#if SHADERLYN_VERTEX_FACTORY == 0", "#elif SHADERLYN_VERTEX_FACTORY == 1");
        string other = Between("#elif SHADERLYN_VERTEX_FACTORY == 1", "#elif SHADERLYN_VERTEX_FACTORY == 2");
        string spline = Between("#elif SHADERLYN_VERTEX_FACTORY == 2", "#elif SHADERLYN_VERTEX_FACTORY == 3");
        string skin = Between("#elif SHADERLYN_VERTEX_FACTORY == 3", "#elif SHADERLYN_VERTEX_FACTORY == 4");
        string unlimited = defines[defines.IndexOf("#elif SHADERLYN_VERTEX_FACTORY == 4", StringComparison.Ordinal)..];
        Assert.Contains("#define VF_SUPPORTS_PRIMITIVE_SCENE_DATA 1\n", local, StringComparison.Ordinal);
        Assert.Contains("#define VF_SUPPORTS_PRIMITIVE_SCENE_DATA 0\n", other, StringComparison.Ordinal);

        // 呼び出したほかの頂点ファクトリの関数でも、Parameters.VertexFactoryType は呼び出した頂点ファクトリである。
        Assert.Contains("#define USE_SPLINEDEFORM 1\n", spline, StringComparison.Ordinal);
        Assert.Contains("#define VF_SUPPORTS_PRIMITIVE_SCENE_DATA 1\n", spline, StringComparison.Ordinal);

        // テンプレートのクラスの関数 (TGPUSkinVertexFactory<BoneInfluenceType>::ModifyCompilationEnvironment) も実行する。
        Assert.Contains("#define GPU_SKINNED_MESH_FACTORY 1\n", skin, StringComparison.Ordinal);

        // 骨の影響数は、登録の型の名前 (…Default / …Unlimited) が表すテンプレートの実引数で決める。
        Assert.Contains("#define GPUSKIN_UNLIMITED_BONE_INFLUENCE 0\n", skin, StringComparison.Ordinal);
        Assert.Contains("#define GPUSKIN_UNLIMITED_BONE_INFLUENCE 1\n", unlimited, StringComparison.Ordinal);

        string Between(string start, string end)
            => defines[defines.IndexOf(start, StringComparison.Ordinal)..defines.IndexOf(end, StringComparison.Ordinal)];
    }

    /// <summary>
    /// 列挙のメンバーを 1 つずつマクロにするループ (<c>SetDefine(XToString(static_cast&lt;EX&gt;(i)), i)</c>) のメンバーを、
    /// エンジンが定義するマクロの名前に足す (UE 5.5 の <c>DebugViewModeRendering.cpp</c> の <c>DVSM_*</c>)。
    /// </summary>
    [Fact]
    public void 列挙のメンバーを1つずつマクロにするループを読む()
    {
        (string Path, string Text)[] sources =
        [
            ("DebugViewModeHelpers.h", """
                enum EDebugViewShaderMode
                {
                	DVSM_None,		// No debug view, with a comma.
                	DVSM_QuadComplexity,
                	DVSM_MAX
                };
                """),
            ("DebugViewModeRendering.cpp", """
                void FDebugViewModePS::ModifyCompilationEnvironment(const FMaterialShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                {
                	for (int i = 0; i < DVSM_MAX; ++i)
                	{
                		OutEnvironment.SetDefine(DebugViewShaderModeToString(static_cast<EDebugViewShaderMode>(i)), i);
                	}
                }
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        string[] defines = File.ReadAllLines(Path.Combine(output, UnrealUniformBufferGenerator.EngineDefinesFileName));
        Assert.Contains("DVSM_None", defines);
        Assert.Contains("DVSM_QuadComplexity", defines);
        Assert.DoesNotContain("DVSM_MAX", defines);
    }

    /// <summary>
    /// 頂点ファクトリの <c>ModifyCompilationEnvironment</c> が定義するマクロを、エンジンのコマンドラインと同じく、どのファイルよりも先に定義する。
    /// 定義されているかで分けるコード (<c>#ifdef HAIR_CARD_MESH_FACTORY</c>) も、その頂点ファクトリでだけ通る。
    /// パーミュテーションを軸にしてもしなくても同じ。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 頂点ファクトリのマクロを単位の先頭で定義する(bool permutations)
    {
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("VertexFactories.cpp", """
                void FHairCardsVertexFactory::ModifyCompilationEnvironment(const FVertexFactoryShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                {
                	OutEnvironment.SetDefine(TEXT("HAIR_CARD_MESH_FACTORY"), TEXT("1"));
                	OutEnvironment.SetDefineIfUnset(TEXT("MANUAL_VERTEX_FETCH"), TEXT("1"));
                	OutEnvironment.SetDefineIfUnset(TEXT("HAIR_CARD_MESH_FACTORY"), TEXT("2"));
                }
                IMPLEMENT_VERTEX_FACTORY_TYPE(FLocalVertexFactory, "/Engine/Private/LocalVertexFactory.ush", EVertexFactoryFlags::UsedWithMaterials);
                IMPLEMENT_VERTEX_FACTORY_TYPE(FHairCardsVertexFactory, "/Engine/Private/HairCardsVertexFactory.ush", EVertexFactoryFlags::UsedWithMaterials);
                """),
            ("Passes.cpp", """
                class FHairPS : public FMeshMaterialShader
                {
                	static bool ShouldCompilePermutation(const FMeshMaterialShaderPermutationParameters& Parameters)
                	{
                		return Parameters.VertexFactoryType->GetFName() == FName(TEXT("FHairCardsVertexFactory"));
                	}
                };
                class FAnyPS : public FMeshMaterialShader
                {
                };
                IMPLEMENT_MATERIAL_SHADER_TYPE(, FHairPS, TEXT("/Engine/Private/Hair.usf"), TEXT("MainPS"), SF_Pixel);
                IMPLEMENT_MATERIAL_SHADER_TYPE(, FAnyPS, TEXT("/Engine/Private/Any.usf"), TEXT("MainPS"), SF_Pixel);
                """),
        ],
        Path.Combine(_workDirectory, "Generated"));

        Write(".shaderlyn.yaml", $"""
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              generated: Generated
              permutations: {(permutations ? "true" : "false")}
            """);

        // 定義されていなければ、C++ が定義する名前なので値の分からないマクロとして読み、#error に到達する構成があると伝える (CF0104)。
        Write("Engine/Shaders/Private/Hair.usf", """
            #if HAIR_CARD_MESH_FACTORY != 1
            #error Hair cards only.
            #endif
            float4 MainPS() : SV_Target0 { return HAIR_CARD_MESH_FACTORY; }
            """);

        // 静的メッシュの頂点ファクトリでは定義されない。
        Write("Engine/Shaders/Private/Any.usf", """
            #ifdef HAIR_CARD_MESH_FACTORY
            float4 MainPS() : SV_Target0 { return 1; }
            #else
            float4 MainPS() : SV_Target0 { return 0; }
            #endif
            """);

        WriteGenerationStamp();
        (_, string output, string error) = await RunAsync(Path.Combine(_workDirectory, "Engine", "Shaders"));

        Assert.True(error.Length == 0, error);
        Assert.DoesNotContain("CF0104", output, StringComparison.Ordinal);
        Assert.DoesNotContain("CF0314", output, StringComparison.Ordinal);
        Assert.Contains("エラー 0 件", output, StringComparison.Ordinal);

        // まだ定義していなければ定義する (SetDefineIfUnset)。定義してあれば、そのまま。
        string defines = File.ReadAllText(Path.Combine(_workDirectory, "Generated", UnrealVertexFactories.DefinesFileName));
        Assert.Contains("#define MANUAL_VERTEX_FETCH 1", defines, StringComparison.Ordinal);
        Assert.DoesNotContain("#define HAIR_CARD_MESH_FACTORY 2", defines, StringComparison.Ordinal);
    }

    /// <summary>
    /// 最初のエントリ関数とステージが同じで登録の文字列が違う単位 (<c>closesthit=A</c> と <c>closesthit=A anyhit=B</c>) は、クラスの名前で見分ける。
    /// 見分けないと単位の名前 (コードブロックの鍵) が重なり、ほかの単位の分岐の宣言と重なると報告していた (CF0314)。
    /// </summary>
    [Fact]
    public async Task 最初のエントリ関数が同じ単位をクラスの名前で見分ける()
    {
        UnrealUniformBufferGenerator.GenerateFromTexts(
        [
            ("Passes.cpp", """
                class FOpaqueCHS : public FGlobalShader
                {
                	static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                	{
                		OutEnvironment.SetDefine(TEXT("USE_ANY_HIT"), 0);
                	}
                };
                class FMaskedCHS : public FGlobalShader
                {
                	static void ModifyCompilationEnvironment(const FGlobalShaderPermutationParameters& Parameters, FShaderCompilerEnvironment& OutEnvironment)
                	{
                		OutEnvironment.SetDefine(TEXT("USE_ANY_HIT"), 1);
                	}
                };
                IMPLEMENT_GLOBAL_SHADER(FOpaqueCHS, "/Engine/Private/Hit.usf", "closesthit=MainCHS", SF_RayHitGroup);
                IMPLEMENT_GLOBAL_SHADER(FMaskedCHS, "/Engine/Private/Hit.usf", "closesthit=MainCHS anyhit=MainAHS", SF_RayHitGroup);
                """),
        ],
        Path.Combine(_workDirectory, "Generated"));

        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              generated: Generated
            """);

        Write("Engine/Shaders/Private/Hit.usf", """
            #if USE_ANY_HIT
            struct FPayload { float Opacity; };
            void MainAHS() {}
            #else
            struct FPayload { float Depth; };
            #endif
            void MainCHS() {}
            """);

        WriteGenerationStamp();
        (_, string output, string error) = await RunAsync(Path.Combine(_workDirectory, "Engine", "Shaders"));

        Assert.True(error.Length == 0, error);
        Assert.DoesNotContain("CF0314", output, StringComparison.Ordinal);
        Assert.Contains("エラー 0 件", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// マテリアルのシェーダーの代わりの <c>Material.ush</c> は、テンプレートの穴を既定値で埋め、
    /// <c>FPixelMaterialInputs</c> のメンバーをエンジンと同じく C++ の属性から作る。
    /// </summary>
    [Fact]
    public void マテリアルのテンプレートの穴を埋める()
    {
        string members = UnrealMaterialGenerator.PixelMaterialInputs(
            """
            Add(FGuid(0x1, 0x2, 0x3, 0x4), TEXT("BaseColor"), MP_BaseColor, MCT_Float3, FVector4(0,0,0,0), SF_Pixel);
            Add(FGuid(0x1, 0x2, 0x3, 0x5), TEXT("SubsurfaceColor"), MP_SubsurfaceColor, MCT_Float3, FVector4(1,1,1,0), SF_Pixel);
            Add(FGuid(0x1, 0x2, 0x3, 0x6), TEXT("ShadingModel"), MP_ShadingModel, MCT_ShadingModel, FVector4(0,0,0,0), SF_Pixel);
            Add(FGuid(0x1, 0x2, 0x3, 0x7), TEXT("WorldPositionOffset"), MP_WorldPositionOffset, MCT_Float3, FVector4(0,0,0,0), SF_Vertex);
            """,
            """
            SharedPixelProperties[MP_BaseColor] = true;
            SharedPixelProperties[MP_SubsurfaceColor] = true;
            SharedPixelProperties[MP_ShadingModel] = true;
            """);

        Assert.Contains("MaterialFloat3 BaseColor;", members, StringComparison.Ordinal);
        Assert.Contains("MaterialFloat4 Subsurface;", members, StringComparison.Ordinal);
        Assert.Contains("uint ShadingModel;", members, StringComparison.Ordinal);
        Assert.DoesNotContain("WorldPositionOffset", members, StringComparison.Ordinal);

        string filled = UnrealMaterialGenerator.Fill(
            "#line %{line_number}\n#define NUM_MATERIAL_TEXCOORDS %{num_material_texcoords}\nstruct FPixelMaterialInputs\n{\n%{pixel_material_inputs}\n};\nfloat GetMaterialCustomData0() { %{get_material_custom_data0}; }\n%{material_declarations}\n",
            members);

        Assert.DoesNotContain("%{", filled, StringComparison.Ordinal);
        Assert.DoesNotContain("#line", filled, StringComparison.Ordinal);
        Assert.Contains("#define NUM_MATERIAL_TEXCOORDS 0", filled, StringComparison.Ordinal);
        Assert.Contains("{ return 0; }", filled, StringComparison.Ordinal);
        Assert.Contains("MaterialFloat3 BaseColor;", filled, StringComparison.Ordinal);
    }

    /// <summary>
    /// ブロックごとに同じ名前で宣言したポインタの局所変数 (<c>static IConsoleVariable* CVar = …;</c>) を、それぞれの宣言の値で読む。
    /// 読まずにいると、前のブロックの <c>static const auto CVar</c> (別のコンソール変数) の値を使っていた
    /// (UE 5.5 の <c>GlobalBeginCompileShader</c> の <c>PROJECT_SUPPORTS_LUMEN</c> が 0 になった)。
    /// </summary>
    [Fact]
    public void ポインタで宣言した局所変数をブロックごとに読む()
    {
        (string Path, string Text)[] sources =
        [
            ("Cvars.cpp", """
                static TAutoConsoleVariable<int32> CVarOIT(TEXT("r.OIT.SortedPixels"), 0, TEXT(""), ECVF_ReadOnly);
                int32 GLumenSupported = 1;
                FAutoConsoleVariableRef CVarLumenSupported(TEXT("r.Lumen.Supported"), GLumenSupported, TEXT(""), ECVF_ReadOnly);
                """),
            ("ShaderCompiler.cpp", """
                void GlobalBeginCompileShader(const FString& DebugGroupName, FShaderTarget Target, FShaderCompilerInput& Input)
                {
                	{
                		static const auto CVar = IConsoleManager::Get().FindTConsoleVariableDataInt(TEXT("r.OIT.SortedPixels"));
                		SET_SHADER_DEFINE(Input.Environment, PROJECT_OIT, CVar ? (CVar->GetValueOnAnyThread() != 0) : 0);
                	}
                	{
                		static IConsoleVariable* CVar = IConsoleManager::Get().FindConsoleVariable(TEXT("r.Lumen.Supported"));
                		const bool bLumenSupported = CVar->GetInt() != 0;
                		SET_SHADER_DEFINE(Input.Environment, PROJECT_SUPPORTS_LUMEN, bLumenSupported ? 1 : 0);
                	}
                }
                """),
        ];

        string output = Path.Combine(_workDirectory, "Generated");
        UnrealUniformBufferGenerator.GenerateFromTexts(sources, output);

        ImmutableDictionary<string, string> defines = UnrealShaderClasses.ReadGlobalDefines(output);
        Assert.Equal("0", defines["PROJECT_OIT"]);
        Assert.Equal("1", defines["PROJECT_SUPPORTS_LUMEN"]);
    }

    /// <summary>ini のコンソール変数を、エンジンの ini、プロジェクトの ini の順に読み、後のものを優先する。コンソール変数の節だけを読み、名前に点の無い設定の項目と配列の書き方は読まない。</summary>
    [Fact]
    public void iniのコンソール変数を読む()
    {
        Write("Engine/Config/BaseEngine.ini", """
            [/Script/Engine.RendererSettings]
            r.Substrate=False
            r.Lumen.Enabled=1
            MaxSkinBones=(Default=65536)
            +r.Array=1

            [/Script/Engine.OtherSettings]
            r.Other=1
            """);
        Write("Project/Config/DefaultEngine.ini", """
            [/Script/Engine.RendererSettings]
            r.Substrate=True
            [SystemSettings]
            r.HairStrands.Strips="0"
            """);

        ImmutableDictionary<string, string> values = UnrealConsoleVariables.ReadOverrides(
            Path.Combine(_workDirectory, "Engine"), Path.Combine(_workDirectory, "Project"));

        Assert.Equal("True", values["r.substrate"]);
        Assert.Equal("1", values["r.Lumen.Enabled"]);
        Assert.Equal("0", values["r.HairStrands.Strips"]);
        Assert.False(values.ContainsKey("MaxSkinBones"));
        Assert.False(values.ContainsKey("r.Array"));
        Assert.False(values.ContainsKey("r.Other"));
    }

    /// <summary>
    /// 生成した、エンジンがどのシェーダーにも定義するマクロ (SUBSTRATE_ENABLED など) を、登録から作る単位に定義する。
    /// 定義しないと、Substrate.ush の <c>#ifndef SUBSTRATE_ENABLED</c> の見張りで 1 にされ、<c>#error</c> に到達したまま読んでいた。
    /// </summary>
    [Fact]
    public async Task エンジンがどのシェーダーにも定義するマクロを単位に定義する()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
              generated: Generated
            """);
        Write("Engine/Shaders/Private/Pass.usf", """
            #ifndef SUBSTRATE_ENABLED
            	#define SUBSTRATE_ENABLED 1
            	#error SUBSTRATE_ENABLED needs to be defined
            #endif
            #if SUBSTRATE_ENABLED
            float4 Value() { return undeclaredWithSubstrate; }
            #endif
            [numthreads(8, 8, 1)]
            void MainCS() {}
            """);
        Write("Generated/" + UnrealShaderRegistrations.FileName, """
            # 仮想パス	エントリポイント	ステージ	クラス	マクロ	C++ のファイル
            /Engine/Private/Pass.usf	MainCS	Compute	FPassCS	IMPLEMENT_GLOBAL_SHADER	Pass.cpp
            """);
        Write("Generated/" + UnrealShaderClasses.FileName, "*\tglobal\tSUBSTRATE_ENABLED\t0\nFPassCS\tclass\t\t\n");

        WriteGenerationStamp();
        (_, string output, string error) = await RunAsync(Path.Combine(_workDirectory, "Engine", "Shaders"));

        Assert.True(error.Length == 0, error);
        Assert.DoesNotContain("undeclaredWithSubstrate", output, StringComparison.Ordinal);
    }

    [Fact]
    public void 生成した後にiniとCppが変わったことを伝える()
    {
        Write("Engine/Config/BaseEngine.ini", "[/Script/Engine.RendererSettings]\nr.Substrate=False\n");
        Write("Engine/Source/Runtime/A.h", "// a");
        Write("Engine/Source/Runtime/B.cpp", "// b");
        Write("Engine/Source/Runtime/Readme.txt", "C++ ではないので数えない");
        string engine = Path.Combine(_workDirectory, "Engine");
        string generated = Path.Combine(_workDirectory, "Generated");
        Directory.CreateDirectory(generated);

        UnrealGenerationStamp.Write(generated, engine, projectDirectory: null, [Path.Combine(engine, "Source")]);

        UnrealGenerationStaleness fresh = UnrealGenerationStamp.Check(generated)!;
        Assert.False(fresh.IsStale);
        Assert.Null(fresh.Describe());

        Write("Engine/Config/BaseEngine.ini", "[/Script/Engine.RendererSettings]\nr.Substrate=True\n");
        Write("Engine/Source/Runtime/C.h", "// c");
        File.Delete(Path.Combine(engine, "Source", "Runtime", "B.cpp"));
        File.SetLastWriteTimeUtc(Path.Combine(engine, "Source", "Runtime", "A.h"), DateTime.UtcNow.AddMinutes(1));
        Write("Engine/Source/Runtime/Readme.txt", "変えても数えない");

        UnrealGenerationStaleness stale = UnrealGenerationStamp.Check(generated)!;
        Assert.True(stale.IsStale);
        Assert.Equal("BaseEngine.ini", Path.GetFileName(Assert.Single(stale.ChangedIniFiles)));
        Assert.Equal(1, stale.ChangedSourceFiles);
        Assert.Equal(1, stale.AddedSourceFiles);
        Assert.Equal(1, stale.RemovedSourceFiles);
        Assert.Equal(
            string.Join(Environment.NewLine, "前回の --unreal-generate から変更が検出されました。", "ini が変更されました (BaseEngine.ini)。", "C++ ファイルが変更されました (変更 1 件、追加 1 件、削除 1 件)。", "変更を解析に反映する場合は --unreal-generate をやり直してください。"),
            stale.Describe());
    }

    [Fact]
    public void 記録の無い生成物は記録が無いことを伝える()
    {
        string generated = Path.Combine(_workDirectory, "Generated");
        Directory.CreateDirectory(generated);

        UnrealGenerationStaleness result = UnrealGenerationStamp.Check(generated)!;

        Assert.False(result.HasRecord);
        Assert.Contains("記録がありません", result.Describe(), StringComparison.Ordinal);
        Assert.Null(UnrealGenerationStamp.Check(Path.Combine(_workDirectory, "Missing")));
    }

    /// <summary>付属する DXC に存在しない名前を、確認した 5.5 だけで報告する。<c>vk::</c> はバージョンを問わない。使用しない関数はエンジンが取り除くため、その中は報告しない。</summary>
    [Theory]
    [InlineData(5, "3: UE0004, 4: UE0004, 5: UE0004, 6: UE0004, 7: HL0404")]
    [InlineData(6, "4: UE0004, 7: HL0404")]
    public async Task 付属するコンパイラに存在しない名前を報告する(int minor, string expected)
    {
        Write("Engine/Build/Build.version", $"{{ \"MajorVersion\": 5, \"MinorVersion\": {minor}, \"PatchVersion\": 0 }}");
        Write("Engine/Shaders/Public/Platform.ush", "");
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            unreal:
              engine: Engine
            hlsl:
              version: 2021
            units:
              - files: "Engine/Shaders/*.usf"
                entry: MainPS
                target: ps_6_6
            """);
        Write("Engine/Shaders/New.usf", """
            float Unused(float x) { return isnormal(x) ? 1 : 0; }
            float4 MainPS(float2 uv : TEXCOORD0) : SV_Target0 {
                float a = isnormal(uv.x) ? 1 : 0;
                a += vk::RawBufferLoad<float>(0);
                auto b = uv.x;
                RayQuery<RAY_FLAG_NONE, RAYQUERY_FLAG_NONE> query;
                vector<float, 5> c = 1;
                return a + b;
            }
            """);

        (_, string output, _) = await RunAsync("--format", "json", Path.Combine(_workDirectory, "Engine", "Shaders", "New.usf"));
        using System.Text.Json.JsonDocument json = System.Text.Json.JsonDocument.Parse(output);

        Assert.Equal(expected, string.Join(", ", json.RootElement.GetProperty("diagnostics").EnumerateArray()
            .Where(d => d.GetProperty("severity").GetString() == "error")
            .Select(d => $"{d.GetProperty("line").GetInt32()}: {d.GetProperty("id").GetString()}")));
    }

    /// <summary>付属する DXC は、構造体の外で定義した演算子と、<c>Buffer</c> の要素の 16 バイト以下の構造体・行列を受け付ける。</summary>
    [Fact]
    public async Task 付属するコンパイラだけが受け付ける書き方を報告しない()
    {
        Write(".shaderlyn.yaml", """
            version: 1
            environment: unreal
            hlsl:
              version: 2021
            units:
              - files: "*.usf"
                entry: MainPS
                target: ps_6_6
            """);
        Write("Accepted.usf", """
            struct Pair { float a; float b; };
            Pair operator+(Pair x, Pair y) { x.a += y.a; return x; }
            float operator-(Pair x) { return x.a; }
            Pair operator++(Pair x) { return x; }
            Buffer<Pair> Pairs;
            Buffer<float2x2> Matrices;
            float4 MainPS(float2 uv : TEXCOORD0) : SV_Target0 {
                Pair p = Pairs.Load(0);
                p++;
                return -p + (p + p).a + Matrices.Load(0)[0].x;
            }
            """);

        (_, string output, _) = await RunAsync(Path.Combine(_workDirectory, "Accepted.usf"));
        Assert.Contains("エラー 0 件", output, StringComparison.Ordinal);
    }

    private void Write(string relativePath, string content)
    {
        string path = Path.Combine(_workDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>手で作った生成物のフォルダーに、--unreal-generate が書く記録を足す (無いと、記録が無いことを標準エラーに出す)。</summary>
    private void WriteGenerationStamp()
        => UnrealGenerationStamp.Write(
            Path.Combine(_workDirectory, "Generated"),
            Path.Combine(_workDirectory, "Engine"),
            projectDirectory: null,
            [Path.Combine(_workDirectory, "Engine", "Source")]);

    private static async Task<(ExitCode Code, string Output, string Error)> RunAsync(params string[] args)
    {
        StringWriter output = new();
        StringWriter error = new();
        ExitCode code = await Program.RunAsync(args, BuiltInAnalyzers.All, output, error);
        return (code, output.ToString(), error.ToString());
    }
}
