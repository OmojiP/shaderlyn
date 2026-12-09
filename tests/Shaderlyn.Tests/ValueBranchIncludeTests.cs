using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Symbols;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

// 値を持つシンボルの分岐でヘッダを取り込み、そのヘッダのマクロを使用する形の検証。
// Unreal の頂点ファクトリの形である。
// 生成した VertexFactory.ush は #if SHADERLYN_VERTEX_FACTORY == i の分岐で頂点ファクトリの .ush を取り込み、生成した ShaderlynVertexFactoryDefines.ush は値ごとにマクロ (USE_INSTANCE_CULLING など) を定義する。
// どれも、値を並べ直さずに 1 つの木で解析できることを確かめる。
public sealed class ValueBranchIncludeTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    // 値ごとにマクロを定義する生成物 (利用者のファイルでない)。
    private const string Defines = "#if V == 1\n#define CULL 1\n#endif\n";

    // 利用者のファイルでないヘッダが無条件に定義した派生マクロを、本体の条件として読む。
    // Unreal の Material.ush (生成物) の HAS_INSTANCE_LOCAL_TO_WORLD_PS。
    // どの記録にも存在しない名前なので、以前はどの構成でも同じ定義と判定せず、その場の値で分岐を選んで V を並べ直していた。
    [Fact]
    public void 利用者のファイルでないヘッダの派生マクロを条件として読む()
    {
        ShaderCompilation compilation = Analyze(
            """
            #include "Defines.hlsl"
            #include "Material.hlsl"
            #if DERIVED
            float4 _Culled;
            #endif
            float4 main() : SV_Target { return 0; }
            """,
            packages: new()
            {
                ["Defines.hlsl"] = Defines,
                ["Material.hlsl"] = "#ifndef CULL\n#define CULL 0\n#endif\n#define DERIVED (CULL || OTHER)\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("V==1", ConditionOf(compilation, "_Culled"));
    }

    // 値の分岐の中で取り込んだ利用者のヘッダの派生マクロを、その分岐の条件の下で読む。
    // Unreal の LocalVertexFactoryCommon.ush の NEEDS_PER_INSTANCE_PARAMS。
    // 頂点ファクトリの分岐ごとに取り込まれ、本体が参照する USE_DITHERED_LOD_TRANSITION は SceneData.ush が #if USE_INSTANCE_CULLING の中でだけ定義する。
    // 以前は、記録の条件がすべての構成を覆わない・定義が条件付きの 1 つだけ・マクロ表の値が既定の構成のもの、のいずれかで読めず、V を並べ直していた。
    [Fact]
    public void 値の分岐の中で取り込んだヘッダの派生マクロをその分岐の条件で読む()
    {
        ShaderCompilation compilation = Analyze(
            """
            #include "Defines.hlsl"
            #include "Material.hlsl"
            #include "Scene.hlsl"
            #if V == 1
            #include "Local.hlsl"
            #elif V == 2
            #include "Local.hlsl"
            #endif
            float4 main() : SV_Target { return 0; }
            """,
            packages: new()
            {
                ["Defines.hlsl"] = Defines + "#if V == 1\n#define DITHER_ON 1\n#endif\n",
                ["Material.hlsl"] = "#ifndef CULL\n#define CULL 0\n#endif\n",
            },
            users: new()
            {
                ["Scene.hlsl"] = "#if CULL\n#define DITHER DITHER_ON\n#endif\n",
                ["Local.hlsl"] = "#define NEEDS (CULL && (SPEEDTREE || DITHER))\n#if NEEDS\nfloat4 _Params;\n#endif\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("V==1", ConditionOf(compilation, "_Params"));
    }

    // 値の分岐の中で、その値の下で決まる条件でマクロを書き分ける領域は、決まった分岐を読む。
    // Unreal の GeometryCollectionVertexFactory.ush。
    // 頂点ファクトリ 2 の分岐の中で取り込まれ、#if MANUAL_VERTEX_FETCH の両方の分岐で GCVF_GET_INPUT_VERTEX_ID を書き分ける。
    // MANUAL_VERTEX_FETCH は多くの頂点ファクトリが 1 に定義し、ほかは定義しない。条件はそれらの値の和になるが、頂点ファクトリ 2 の分岐の中では 1 に決まる。
    // 以前は構成で変わる条件として、マクロを定義する領域を並べず (RegionDefinesMacros)、V を値ごとの構成に展開し直していた。
    [Fact]
    public void 値の分岐の中でその値の下で決まる条件は決まった分岐を読む()
    {
        ShaderCompilation compilation = Analyze(
            """
            #include "Fetch.hlsl"
            #if V == 1
            #include "Collection.hlsl"
            #endif
            float4 main() : SV_Target { return 0; }
            """,
            packages: new() { ["Fetch.hlsl"] = "#if V == 1\n#define FETCH 1\n#elif V == 2\n#define FETCH 1\n#endif\n" },
            users: new()
            {
                ["Collection.hlsl"] = "#if FETCH\n#define GET_ID(s) (s.Id)\n#else\n#define GET_ID(s) 0\n#endif\nstruct In { uint Id; };\nuint Get(In i) { return GET_ID(i); }\nfloat4 _Collection;\n",
            });

        Assert.Empty(compilation.SymbolVariants);
        Assert.Equal("V==1", ConditionOf(compilation, "_Collection"));
    }

    // #pragma once のヘッダを値の分岐で初めて取り込み、別の値の分岐の取り込みを飛ばしても、定義はその値でも有効とする。
    // Unreal の SplineMeshShaderParams.h の SPLINE_MESH_PARAMS_FLOAT4_SIZE。
    // 以前は記録が 1 度目の値の定義だけで、2 度目の値の分岐の中では構成で変わる名前と判定し、それを使用する領域を並べずに V を並べ直していた。
    [Fact]
    public void 飛ばした2度目の取り込みの値でもヘッダの定義を有効とする()
    {
        ShaderCompilation compilation = Analyze(
            """
            #include "Defines.hlsl"
            #if V == 1
            #include "Local.hlsl"
            #elif V == 2
            #include "Local.hlsl"
            #endif
            float4 main() : SV_Target { return 0; }
            """,
            packages: new() { ["Defines.hlsl"] = Defines },
            users: new()
            {
                ["Shared.h"] = "#pragma once\n#define SIZE 7\n",
                ["Local.hlsl"] = "#include \"Shared.h\"\n#ifndef CULL\n#define CULL 0\n#endif\n#if CULL\nfloat4 _Data[SIZE];\n#else\nfloat4 _Other[SIZE];\n#endif\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Empty(compilation.SymbolVariants);
    }

    // 領域の中で先に定義した名前と、どの構成でも通らない分岐の中の名前は、構成で変わるマクロの呼び出しと数えない。
    // Unreal の GpuSkinVertexFactory.ush の NUM_INFLUENCES_PER_VERTEX。
    // 頂点ファクトリ 17〜20 の分岐でそれぞれ取り込まれ、#if GPUSKIN_APEX_CLOTH の中で定義して使用する。以前は 2 度目からの取り込みで 1 度目の定義を呼ぶと数え、V を並べ直していた。
    [Fact]
    public void 領域の中で先に定義した名前と通らない分岐の名前は呼び出しと数えない()
    {
        ShaderCompilation compilation = Analyze(
            """
            #include "Defines.hlsl"
            #if V == 1
            #include "Skin.hlsl"
            #elif V == 2
            #include "Skin.hlsl"
            #endif
            float4 main() : SV_Target { return 0; }
            """,
            packages: new() { ["Defines.hlsl"] = Defines },
            users: new()
            {
                ["Skin.hlsl"] = "#ifndef CULL\n#define CULL 0\n#endif\n#if CULL\n#define NUM 5\nfloat4 _Cloth[NUM];\n#endif\n#if CULL\nfloat4 _More[NUM];\n#endif\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Equal("V==1", ConditionOf(compilation, "_More"));
    }

    // 1 本の木に 2 度取り込んだヘッダの宣言には、それぞれの取り込みの条件だけを付ける。
    // HDRP の Lit.shader の DepthOnly パス。
    // #ifdef WRITE_NORMAL_BUFFER と #else の分岐で、どちらもインクルードガードの無い VaryingMesh.hlsl を取り込む。
    // 以前は範囲を位置で引き、2 つの取り込みの条件が両方の構造体のメンバーに掛かった。
    // 範囲の区切りが同じなら足し合わせて「常に」に、違えば掛け合わせて「決して成り立たない」になり、後者では参照を、メンバーが存在しない構成があると報告していた (CF0313)。
    [Fact]
    public void 同じヘッダを2度取り込んだ木の宣言にそれぞれの取り込みの条件を付ける()
    {
        ImmutableArray<Diagnostic> diagnostics = Analyze(
            """
            #if V == 1
            #include "Mesh.hlsl"
            #else
            #include "Mesh.hlsl"
            #endif
            float4 main(Attributes a) : SV_Target { return a.position; }
            """,
            out ShaderCompilation compilation,
            packages: [],
            users: new()
            {
                ["Mesh.hlsl"] = "struct Attributes\n{\n    float4 position : POSITION;\n#if V == 2\n    float4 color : COLOR;\n#endif\n};\n",
            });

        string[] positions =
        [
            .. compilation.Programs[0].Structs
                .SelectMany(structure => structure.Fields)
                .Where(field => field.Variables.Any(variable => variable.Name == "position"))
                .Select(field => compilation.GetConditionMap().Simplify(compilation.GetConditionMap().GetCondition(field)).ToString().Replace(" ", "", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal),
        ];

        Assert.Empty(compilation.SymbolVariants);
        Assert.Equal(["V!=1", "V==1"], positions);
        Assert.DoesNotContain(diagnostics, d => d.Id == "CF0313");
    }

    // 飛ばした 2 度目の取り込みの条件は、1 度目の範囲のうち、そのヘッダの部分にだけ足す。
    // HDRP の Lit.shader の GBuffer パス。#ifdef DEBUG_DISPLAY の範囲が、先頭のヘッダから DebugMipmapStreaming.hlsl の中身まで続く。
    // 以前は先頭のヘッダの 2 度目の取り込み (条件なし) の条件を範囲の全体に足し、取り込み直さないファイルの関数まで「常に」存在することにしていた。
    [Fact]
    public void 飛ばした2度目の取り込みの条件をそのヘッダの部分にだけ足す()
    {
        ShaderCompilation compilation = Analyze(
            """
            #if V == 1
            #include "Once.hlsl"
            #include "After.hlsl"
            #endif
            #include "Once.hlsl"
            float4 main() : SV_Target { return 0; }
            """,
            packages: new() { ["Once.hlsl"] = "#pragma once\nfloat4 _Once;\n", ["After.hlsl"] = "float4 _After;\n" });

        Assert.Equal("Always", ConditionOf(compilation, "_Once"));
        Assert.Equal("V==1", ConditionOf(compilation, "_After"));
    }

    // ヘッダの連なりの先頭に、どの構成でも偽の分岐が 2 つ続いても、その後ろの #elif から並べる。
    // Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush。
    // 頂点ファクトリ 0 と 1 がどちらも解析する値に無いと(RayTracingDynamicMesh.usf など)、#if … == 0 と #elif … == 1 が続けて偽になる。
    // 以前は 2 つ目で連なりを構成で変わるものと記録し、後ろの #elif を並べずに値ごとの構成に展開し直していた。
    [Fact]
    public void 先頭の偽の分岐が2つ続いても後ろのelifから並べる()
    {
        ShaderCompilation compilation = Analyze(
            """
            #include "Defines.hlsl"
            #if FLAG_B
            float4 _B;
            #endif
            float4 main() : SV_Target { return 0; }
            """,
            packages: new() { ["Defines.hlsl"] = "#if V == 3\n#define FLAG_A 1\n#elif V == 4\n#elif V == 1\n#define FLAG_B 1\n#elif V == 2\n#define FLAG_C 1\n#endif\n" });

        Assert.Empty(compilation.SymbolVariants);
        Assert.Equal("V==1", ConditionOf(compilation, "_B"));
    }

    // 宣言の、既定の木での条件を返す。
    // compilation は解析した結果。
    // name は宣言した変数の名前。
    // 条件。木に存在しなければ Never。
    private static string ConditionOf(ShaderCompilation compilation, string name)
    {
        AnalyzedProgram program = compilation.Programs[0];
        UniformSymbol? uniform = program.Uniforms.FirstOrDefault(u => u.Name == name);

        if (uniform is null)
        {
            return "Never";
        }

        SymbolCondition condition = compilation.GetConditionMap().Simplify(compilation.GetEffectiveCondition(uniform.Declaration, program));
        return condition.IsAlways ? "Always" : condition.IsNever ? "Never" : condition.ToString().Replace(" ", "", StringComparison.Ordinal);
    }

    // V が 0 / 1 / 2 をとる環境で 1 ファイルを解析する。
    private ShaderCompilation Analyze(string code, Dictionary<string, string> packages, Dictionary<string, string>? users = null)
    {
        _ = Analyze(code, out ShaderCompilation compilation, packages, users);
        return compilation;
    }

    // V が 0 / 1 / 2 をとる環境で 1 ファイルを解析する。
    // compilation は解析した結果。
    // packages は利用者のファイルでないヘッダ。
    // users は利用者のヘッダ。
    private ImmutableArray<Diagnostic> Analyze(
        string code,
        out ShaderCompilation compilation,
        Dictionary<string, string> packages,
        Dictionary<string, string>? users = null)
    {
        Dictionary<string, string> files = new(packages);

        foreach ((string path, string text) in users ?? [])
        {
            files[path] = text;
        }

        SourceText source = SourceText.From(code, "test.hlsl");

        compilation = ShaderCompilation.Create(
            source,
            [HlslEnvironment.WholeFile(source)],
            source,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = VariantSpace.ForValues("V", [0, 1, 2]) }),
            ShaderSourceInfo.None,
            new SemanticsOptions
            {
                IncludeResolver = new InMemoryIncludeResolver(files),
                IsUserInclude = path => users?.ContainsKey(path) == true,
            });

        ImmutableArray<Diagnostic> diagnostics =
            new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        _output.WriteLine($"conflicts: {string.Join(" ", compilation.Programs[0].MacroConflictSymbols)}");
        _output.WriteLine($"variants: {string.Join(" / ", compilation.SymbolVariants.Select(v => string.Join("+", v.EnabledSymbols)))}");
        return diagnostics;
    }
}
