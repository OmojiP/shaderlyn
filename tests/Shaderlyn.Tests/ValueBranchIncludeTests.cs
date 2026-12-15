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

/// <summary>
/// 値を持つシンボルの分岐でヘッダを取り込み、そのヘッダのマクロを使用する形の検証。
/// </summary>
/// <remarks>
/// Unreal の頂点ファクトリの形である。生成した VertexFactory.ush は <c>#if SHADERLYN_VERTEX_FACTORY == i</c> の分岐で頂点ファクトリの .ush を取り込み、
/// 生成した ShaderlynVertexFactoryDefines.ush は値ごとにマクロ (<c>USE_INSTANCE_CULLING</c> など) を定義する。
/// どれも、値を並べ直さずに 1 つの木で解析できることを確かめる。
/// </remarks>
public sealed class ValueBranchIncludeTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>値ごとにマクロを定義する生成物 (利用者のファイルでない)。</summary>
    private const string Defines = "#if V == 1\n#define CULL 1\n#endif\n";

    /// <summary>
    /// 利用者のファイルでないヘッダが無条件に定義した派生マクロを、本体の条件として読む。
    /// </summary>
    /// <remarks>
    /// Unreal の Material.ush (生成物) の <c>HAS_INSTANCE_LOCAL_TO_WORLD_PS</c>。どの記録にも存在しない名前なので、
    /// 以前はどの構成でも同じ定義と判定せず、その場の値で分岐を選んで <c>V</c> を並べ直していた。
    /// </remarks>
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

    /// <summary>
    /// 値の分岐の中で取り込んだ利用者のヘッダの派生マクロを、その分岐の条件の下で読む。
    /// </summary>
    /// <remarks>
    /// Unreal の LocalVertexFactoryCommon.ush の <c>NEEDS_PER_INSTANCE_PARAMS</c>。頂点ファクトリの分岐ごとに取り込まれ、
    /// 本体が参照する <c>USE_DITHERED_LOD_TRANSITION</c> は SceneData.ush が <c>#if USE_INSTANCE_CULLING</c> の中でだけ定義する。
    /// 以前は、記録の条件がすべての構成を覆わない・定義が条件付きの 1 つだけ・マクロ表の値が既定の構成のもの、のいずれかで読めず、
    /// <c>V</c> を並べ直していた。
    /// </remarks>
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

    /// <summary>
    /// 値の分岐の中で、その値の下で決まる条件でマクロを書き分ける領域は、決まった分岐を読む。
    /// </summary>
    /// <remarks>
    /// Unreal の GeometryCollectionVertexFactory.ush。頂点ファクトリ 2 の分岐の中で取り込まれ、
    /// <c>#if MANUAL_VERTEX_FETCH</c> の両方の分岐で <c>GCVF_GET_INPUT_VERTEX_ID</c> を書き分ける。<c>MANUAL_VERTEX_FETCH</c> は多くの頂点ファクトリが 1 に定義し、ほかは定義しない。条件はそれらの値の和になるが、頂点ファクトリ 2 の分岐の中では 1 に決まる。
    /// 以前は構成で変わる条件として、マクロを定義する領域を並べず (RegionDefinesMacros)、<c>V</c> を値ごとの構成に展開し直していた。
    /// </remarks>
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

    /// <summary>
    /// <c>#pragma once</c> のヘッダを値の分岐で初めて取り込み、別の値の分岐の取り込みを飛ばしても、定義はその値でも有効とする。
    /// </summary>
    /// <remarks>
    /// Unreal の SplineMeshShaderParams.h の <c>SPLINE_MESH_PARAMS_FLOAT4_SIZE</c>。以前は記録が 1 度目の値の定義だけで、
    /// 2 度目の値の分岐の中では構成で変わる名前と判定し、それを使用する領域を並べずに <c>V</c> を並べ直していた。
    /// </remarks>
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

    /// <summary>
    /// 領域の中で先に定義した名前と、どの構成でも通らない分岐の中の名前は、構成で変わるマクロの呼び出しと数えない。
    /// </summary>
    /// <remarks>
    /// Unreal の GpuSkinVertexFactory.ush の <c>NUM_INFLUENCES_PER_VERTEX</c>。頂点ファクトリ 17〜20 の分岐でそれぞれ取り込まれ、
    /// <c>#if GPUSKIN_APEX_CLOTH</c> の中で定義して使用する。以前は 2 度目からの取り込みで 1 度目の定義を呼ぶと数え、<c>V</c> を並べ直していた。
    /// </remarks>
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

    /// <summary>
    /// 1 本の木に 2 度取り込んだヘッダの宣言には、それぞれの取り込みの条件だけを付ける。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.shader の DepthOnly パス。<c>#ifdef WRITE_NORMAL_BUFFER</c> と <c>#else</c> の分岐で、どちらもインクルードガードの無い VaryingMesh.hlsl を取り込む。
    /// 以前は範囲を位置で引き、2 つの取り込みの条件が両方の構造体のメンバーに掛かった。
    /// 範囲の区切りが同じなら足し合わせて「常に」に、違えば掛け合わせて「決して成り立たない」になり、
    /// 後者では参照を、メンバーが存在しない構成があると報告していた (CF0313)。
    /// </remarks>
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

    /// <summary>
    /// 飛ばした 2 度目の取り込みの条件は、1 度目の範囲のうち、そのヘッダの部分にだけ足す。
    /// </summary>
    /// <remarks>
    /// HDRP の Lit.shader の GBuffer パス。<c>#ifdef DEBUG_DISPLAY</c> の範囲が、先頭のヘッダから DebugMipmapStreaming.hlsl の中身まで続く。
    /// 以前は先頭のヘッダの 2 度目の取り込み (条件なし) の条件を範囲の全体に足し、取り込み直さないファイルの関数まで「常に」存在することにしていた。
    /// </remarks>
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

    /// <summary>
    /// ヘッダの連なりの先頭に、どの構成でも偽の分岐が 2 つ続いても、その後ろの <c>#elif</c> から並べる。
    /// </summary>
    /// <remarks>
    /// Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush。頂点ファクトリ 0 と 1 がどちらも解析する値に無いと
    /// (RayTracingDynamicMesh.usf など)、<c>#if … == 0</c> と <c>#elif … == 1</c> が続けて偽になる。
    /// 以前は 2 つ目で連なりを構成で変わるものと記録し、後ろの <c>#elif</c> を並べずに値ごとの構成に展開し直していた。
    /// </remarks>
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

    /// <summary>
    /// 値ごとの <c>#define</c> だけの領域で、どの値でも同じ本体に定義したマクロを、その値の分岐の中で取り込んだヘッダの条件で読む。
    /// </summary>
    /// <remarks>
    /// Unreal の DiffuseIndirectComposite.usf の形。<c>#if DIM_APPLY_DIFFUSE_INDIRECT == …</c> の値ごとの領域で <c>SIGNAL_ARRAY_SIZE</c> をどの値でも 1 と定義し、
    /// <c>#if DIM_APPLY_DIFFUSE_INDIRECT</c> の中で取り込む SSDSignalBufferEncoding.ush が <c>#if COMPILE_SIGNAL_COLOR_ARRAY &gt;= 2 &amp;&amp; SIGNAL_ARRAY_SIZE &gt;= 2</c> /
    /// <c>else if (…)</c> と書く。以前は定義が 1 通りのマクロを条件では読まず、その領域を並べなかった。後ろの <c>#if COMPILE_SIGNAL_COLOR</c> / <c>else if (…)</c> は
    /// 並べなかった領域に続くので並べられず、その場の値で分岐を選び、<c>DIM_APPLY_DIFFUSE_INDIRECT</c> を並べ直していた (値ごとの木 8)。
    /// </remarks>
    [Fact]
    public void 値ごとの領域で同じ本体に定義したマクロをその値の分岐で取り込んだヘッダの条件で読む()
    {
        ShaderCompilation compilation = Analyze(
            """
            #if V == 1
            #define C2 1
            #define S 1
            #define W 3
            #elif V == 2
            #define CA 3
            #define S 1
            #define W 4
            #endif
            #if V
            #include "Encoding.hlsl"
            float G() { return W; }
            #endif
            float4 main() : SV_Target { return 0; }
            """,
            packages: new()
            {
                ["Encoding.hlsl"] = "#ifndef C2\n#define C2 0\n#endif\n#ifndef CA\n#define CA 0\n#endif\nfloat F(int k)\n{\n    float x = 0;\n    if (k == 0) { x = 1; }\n#if CA >= 2 && S >= 2\n    else if (k == 1) { x = 2; }\n#endif\n#if C2\n    else if (k == 2) { x = 3; }\n#endif\n    return x;\n}\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 値ごとに、本体が整数のマクロの名前 1 つに定義したマクロを、ヘッダの <c>#if</c> / <c>#elif</c> の比較で定義ごとに読む。
    /// </summary>
    /// <remarks>
    /// Unreal の DOFGatherCommon.ush の <c>#define GATHER_ACCUMULATOR_METHOD (GATHER_ACCUMULATOR_METHOD_JIMENEZ2014)</c> と、
    /// DOFGatherAccumulator.ush の <c>#if GATHER_ACCUMULATOR_METHOD == …_JIMENEZ2014</c> / <c>#elif GATHER_ACCUMULATOR_METHOD == …_RINGBINNING</c> の形。
    /// 以前は本体を真偽でしか評価せず、比較として読めなかった。<c>#elif</c> は前の分岐の条件の下で定義が 1 つに決まるとみなされ、マクロ表 (既定の構成の定義) の値で評価し、
    /// <c>V</c> を並べ直していた。
    /// </remarks>
    [Fact]
    public void 本体が整数のマクロの名前のマクロをヘッダの条件の比較で定義ごとに読む()
    {
        ShaderCompilation compilation = Analyze(
            """
            #include "Common.hlsl"
            #include "Accumulator.hlsl"
            float4 main() : SV_Target { return F(); }
            """,
            packages: new()
            {
                ["Common.hlsl"] = "#define M_SIMPLE 0\n#define M_JIM 1\n#define M_RING 2\n#if V == 0\n#define METHOD (M_JIM)\n#define FAST 1\n#elif V == 1\n#define METHOD (M_SIMPLE)\n#elif V == 2\n#define METHOD (M_RING)\n#define FAST 1\n#else\n#error Unknown\n#endif\n",
                ["Accumulator.hlsl"] = "float F()\n{\n    float x = 0;\n#if METHOD == M_JIM\n    x = 2;\n#elif METHOD == M_RING\n    x = 3;\n#endif\n    return x;\n}\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// どの構成でも通らない分岐でだけ定義したマクロは、既定の値を与えるヘッダの <c>#ifndef</c> でも、どの構成でも定義されていないとして読む。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSpatialAccumulation.usf の形。信号の種類ごとの <c>#define</c> だけの領域のうち、<c>#elif … &amp;&amp; 0</c> の分岐でだけ
    /// <c>CONFIG_SIGNAL_VGPR_COMPRESSION</c> を定義し、取り込む SSDSignalAccumulator.ush が <c>#ifndef</c> で既定の値を与える。
    /// 以前はその <c>#ifndef</c> と、その後の展開を補えなかった使用と数え、信号の種類を構成ごとに展開していた。
    /// </remarks>
    [Fact]
    public void どの構成でも通らない分岐でだけ定義したマクロに既定の値を与えるヘッダを読む()
    {
        ShaderCompilation compilation = Analyze(
            """
            #define CFG V
            #if CFG == 1
            #define W 3
            #elif CFG == 2 && 0
            #define W 4
            #define X 5
            #else
            #define W 6
            #endif
            #include "Accumulator.hlsl"
            float G() { return W + X; }
            float4 main() : SV_Target { return G(); }
            """,
            packages: new()
            {
                ["Accumulator.hlsl"] = "#ifndef X\n#define X 0\n#endif\nfloat F() { return X; }\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 値ごとの <c>#define</c> だけの領域で、どの分岐でも同じ本体に定義したマクロは、ヘッダの <c>#if</c> の比較で 1 通りに読む。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDSpatialAccumulation.usf の形。<c>CONFIG_SIGNAL_OUTPUT_TEXTURE_TYPE</c> を信号の種類の分岐でどれも <c>SIGNAL_TEXTURE_TYPE_FLOAT4</c> と定義し、
    /// 取り込む SSDSignalBufferEncoding.ush が <c>#ifndef</c> で同じ既定の値を与え、<c>#if … == SIGNAL_TEXTURE_TYPE_FLOAT4</c> で関数の本体を書き分ける。
    /// 以前は定義の条件の和 (どの構成も覆う) を「常に」と判定できず、条件を読めずに、本体の中の領域を外側を並べていないとして並べなかった。
    /// </remarks>
    [Fact]
    public void どの分岐でも同じ本体に定義したマクロで関数の本体を書き分けるヘッダを読む()
    {
        ShaderCompilation compilation = Analyze(
            """
            #define CFG V
            #if CFG == 1
            #define T 0
            #define S 1
            #elif CFG == 2
            #define T 0
            #define S 2
            #else
            #define T 0
            #define S 1
            #endif
            #include "Encoding.hlsl"
            float4 main() : SV_Target { float a; F(1, a); return a; }
            """,
            packages: new()
            {
                ["Encoding.hlsl"] = "#ifndef T\n#define T 0\n#endif\nvoid F(uint k, out float a)\n#if T == 0\n{\n    a = 0;\n    if (k == 0) { a = 1; }\n#if S >= 2\n    else if (k == 1) { a = 2; }\n#endif\n}\n#else\n{\n    a = 3;\n}\n#endif\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>
    /// 1 つの値の分岐でだけ定義したマクロに、ヘッダが <c>#ifndef</c> で同じ値を与えるなら、ヘッダの <c>#if</c> の比較で 1 通りに読む。
    /// </summary>
    /// <remarks>
    /// Unreal の SSDTemporalAccumulation.usf の形。<c>CONFIG_SIGNAL_OUTPUT_TEXTURE_TYPE</c> を信号の種類 0 の分岐でだけ定義する。
    /// 定義の記録をまとめると条件が「常に」の 1 つの定義になり、以前は条件を読むときに返さなかった。
    /// </remarks>
    [Fact]
    public void 一つの値の分岐で定義しヘッダが同じ既定の値を与えるマクロで関数の本体を書き分けるヘッダを読む()
    {
        ShaderCompilation compilation = Analyze(
            """
            #define CFG V
            #if CFG == 1
            #define T 0
            #define S 1
            #define W 3
            #elif CFG == 2
            #define S 2
            #define W 4
            #else
            #define S 1
            #define W 5
            #endif
            #include "Encoding.hlsl"
            float4 main() : SV_Target { float a; F(1, a); return a + W; }
            """,
            packages: [],
            users: new()
            {
                ["Encoding.hlsl"] = "#ifndef T\n#define T 0\n#endif\nvoid F(uint k, out float a)\n#if T == 0\n{\n    a = 0;\n    if (k == 0) { a = 1; }\n#if S >= 2\n    else if (k == 1) { a = 2; }\n#endif\n}\n#else\n{\n    a = 3;\n}\n#endif\n",
            });

        Assert.Empty(compilation.Programs[0].MacroConflictSymbols);
        Assert.Empty(compilation.SymbolVariants);
    }

    /// <summary>宣言の、既定の木での条件を返す。</summary>
    /// <param name="compilation">解析した結果。</param>
    /// <param name="name">宣言した変数の名前。</param>
    /// <returns>条件。木に存在しなければ <c>Never</c>。</returns>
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

    /// <summary><c>V</c> が 0 / 1 / 2 をとる環境で 1 ファイルを解析する。</summary>
    private ShaderCompilation Analyze(string code, Dictionary<string, string> packages, Dictionary<string, string>? users = null)
    {
        _ = Analyze(code, out ShaderCompilation compilation, packages, users);
        return compilation;
    }

    /// <summary><c>V</c> が 0 / 1 / 2 をとる環境で 1 ファイルを解析する。</summary>
    /// <param name="code">コード。</param>
    /// <param name="compilation">解析した結果。</param>
    /// <param name="packages">利用者のファイルでないヘッダ。</param>
    /// <param name="users">利用者のヘッダ。</param>
    /// <returns>診断。</returns>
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
