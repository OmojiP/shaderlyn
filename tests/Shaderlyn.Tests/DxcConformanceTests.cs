using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Xunit.Abstractions;

namespace Shaderlyn.Tests;

/// <summary>DXC 1.10 の試験との比較で見つかった書き方を、汎用の HLSL 環境 (DXC、HLSL 2021) で検証する。</summary>
/// <remarks>受け付けるコードは、どれも DXC 1.10.2611 が誤りにしないことを確かめてある。誤りにするコードは、DXC も誤りにする。</remarks>
public sealed class DxcConformanceTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>名前の無い構造体の typedef と、名前のある構造体の typedef (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_名前の無い構造体の_typedef_と_名前のある構造体の_typedef()
    {
        const string code = """
            typedef struct { int4 a; } S;
            typedef struct Named { float x; } Alias;
            float4 main() : SV_Target { S s = (S)0; Alias a = (Alias)0; return s.a.x + a.x; }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>型の前の struct (struct B b;) (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_型の前の_struct_struct_B_b()
    {
        const string code = """
            struct B { float4 b; };
            struct B cb;
            struct M { struct B base; };
            float4 main() : SV_Target { struct B local = cb; return local.b; }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>構造体の外のメソッド・静的なメンバー・テンプレートのメソッドの定義 (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_構造体の外のメソッド_静的なメンバー_テンプレートのメソッドの定義()
    {
        const string code = """
            class C2 { float2 f; float2 get(); };
            class C3 { float3 f; float3 get(); };
            float2 C2::get() { return f; }
            float3 C3::get() { return f; }
            struct S { static float4 data; };
            float4 S::data = 0.25f;
            template <typename T> class TC { TC cast(); };
            template <class T> TC<T> TC<T>::cast() { TC result; return result; }
            float4 main() : SV_Target { C2 a; C3 b; return float4(a.get(), b.get().xy); }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>配列の長さだけが違う多重定義 (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_配列の長さだけが違う多重定義()
    {
        const string code = """
            void f(inout int2x3 e[1]) { e[0][0] = 1; }
            void f(inout int2x3 e[2]) { e[1][0] = 1; }
            float4 main() : SV_Target { int2x3 a[1]; int2x3 b[2]; f(a); f(b); return 0; }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>修飾子と同じ綴りの変数と center (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_修飾子と同じ綴りの変数と_center()
    {
        const string code = """
            float main(center float t : T) : SV_Target {
              float sample; sample = 1.0f;
              int globallycoherent = 1; globallycoherent += 10;
              return t + sample + globallycoherent;
            }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>名前の無いビットフィールド (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_名前の無いビットフィールド()
    {
        const string code = """
            struct foo { int x : 8; int : 8; int y : 16; };
            struct T2 { int subid : 32; int : 0; };
            struct T3 { T2 a; T2 b; };
            float4 main() : SV_Target { foo f = (foo)0; T3 t = { {0, 0}, {0, 0} }; return f.x + t.a.subid; }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>配列を返す関数 (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_配列を返す関数()
    {
        const string code = """
            export int getA() [2] { int a[2] = { 1, 2 }; return a; }
            """;

        AssertNoProblems(code, "lib_6_3", null);
    }

    /// <summary>technique・利用者の tex2D と abs・値を返さない auto の関数 (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_technique_利用者の_tex2D_と_abs_値を返さない_auto_の関数()
    {
        const string code = """
            technique T0 { pass {} }
            RaytracingAccelerationStructure RTAS;
            float4 tex2D(Texture2D t, float2 uv) { return 0; }
            Texture2D tx;
            struct Struct { int x; };
            int abs(Struct s) { return 42; }
            auto WriteOutput(uint i) { }
            float4 main(float2 uv : UV) : SV_Target {
              return tex2D(tx, uv) + abs(-1);
            }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>成分の数が同じ行列とベクトルの変換と、out へのスカラー (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_成分の数が同じ行列とベクトルの変換と_out_へのスカラー()
    {
        const string code = """
            cbuffer C { float2x2 m; float4 v; int2x2 im; int1 i1; float1x4 r; };
            void takeOut(out float2 o) { o = 0; }
            float4 g() { return m; }
            float4 main() : SV_Target {
              float4 a = m; float2x2 b = v; float4 c = r; float d = 0; takeOut(d);
              int1 e = im; int4 f = i1;
              return a + b[0].xyxy + c + d + e + f + g();
            }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>64 ビットの型へ渡す大きな整数のリテラル (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_64_ビットの型へ渡す大きな整数のリテラル()
    {
        const string code = """
            RWBuffer<uint64_t> b;
            [numthreads(1,1,1)] void main() {
              uint64_t x = 0x100000000ULL;
              uint64_t y = 4294967296;
              uint64_t2 z = uint64_t2(4294967296, 1);
              uint w = 0x100000000 >> 4;
              b[0] = x + y + z.x + w;
            }
            """;

        AssertNoProblems(code, "cs_6_0", "main");
    }

    /// <summary>空間だけを指定したレジスタ (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_空間だけを指定したレジスタ()
    {
        const string code = """
            Buffer<float> a : register(space1);
            Buffer<float> c : register(space1);
            float4 main() : SV_Target { return a[0] + c[0]; }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>組み込みの定数・AddUint64・RayQuery の値の作成 (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_組み込みの定数_AddUint64_RayQuery_の値の作成()
    {
        const string code = """
            StateObjectConfig soc = { STATE_OBJECT_FLAGS_ALLOW_LOCAL_DEPENDENCIES_ON_EXTERNAL_DEFINITONS | STATE_OBJECT_FLAG_ALLOW_STATE_OBJECT_ADDITIONS };
            RaytracingPipelineConfig1 rpc = { 32, RAYTRACING_PIPELINE_FLAG_ALLOW_OPACITY_MICROMAPS };
            RaytracingAccelerationStructure RTAS;
            RWBuffer<uint> buf;
            [shader("raygeneration")] void rg() {
              RayQuery<RAY_FLAG_FORCE_OPAQUE> q = RayQuery<RAY_FLAG_FORCE_OPAQUE>();
              RayDesc d = (RayDesc)0;
              q.TraceRayInline(RTAS, 0, 0xff, d);
              buf[0] = HIT_KIND_NONE + CLUSTER_ID_INVALID + AddUint64(uint2(1, 2), uint2(3, 4)).x + q.Proceed();
            }
            """;

        AssertNoProblems(code, "lib_6_10", null);
    }

    /// <summary>reordercoherent・長いベクトル・型の sizeof・REORDER_SCOPE (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_reordercoherent_長いベクトル_型の_sizeof_REORDER_SCOPE()
    {
        const string code = """
            reordercoherent RWBuffer<float> rcBuf;
            RWByteAddressBuffer out_buf;
            [shader("raygeneration")] void main() {
              vector<float, 13> v = 1;
              out_buf.Store(0, sizeof(vector<float, 13>) + (uint)v[12] + (uint)rcBuf[0]);
              Barrier(UAV_MEMORY, REORDER_SCOPE);
            }
            """;

        AssertNoProblems(code, "lib_6_9", null);
    }

    /// <summary>基底の構造体への型変換を inout に渡す (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_基底の構造体への型変換を_inout_に渡す()
    {
        const string code = """
            struct Base { float z; };
            struct Derived : Base { float u; };
            void UpdateBase(inout Base b) { b.z = 3; }
            float4 main() : SV_Target { Derived d = (Derived)0; UpdateBase((Base)d); return d.z; }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>成分の数が違う行列とベクトルの変換は、DXC と同じく誤りにする。</summary>
    [Fact]
    public void 成分の数が違う行列とベクトルの変換は誤りにする()
    {
        const string code = """
            cbuffer C { float2x2 m; };
            float4 main() : SV_Target { float3 v = m; return v.xyzz; }
            """;

        Assert.Contains(Analyze(code, "ps_6_0", "main"), d => d.Id == "CF0410");
    }

    /// <summary>out の仮引数へ、成分の少ないベクトルを渡すことは、DXC と同じく誤りにする。</summary>
    [Fact]
    public void out_の仮引数へ成分の少ないベクトルを渡すことは誤りにする()
    {
        const string code = """
            void f(out float3 o) { o = 0; }
            float4 main() : SV_Target { float2 v = 0; f(v); return v.xyxy; }
            """;

        Assert.Contains(Analyze(code, "ps_6_0", "main"), d => d.Id == "CF0401");
    }

    /// <summary>32 ビットの整数の変数へ渡す大きな整数のリテラルは、DXC と同じく報告する。</summary>
    [Fact]
    public void 三十二ビットの変数へ渡す大きな整数のリテラルは報告する()
    {
        const string code = """
            RWBuffer<uint> b;
            [numthreads(1,1,1)] void main() { uint x = 0x100000000; b[0] = x; }
            """;

        Assert.Contains(Analyze(code, "cs_6_0", "main"), d => d.Id == "CF0511");
    }

    /// <summary>同じ構造体のメソッドを 2 回定義すると、重複として報告する。</summary>
    [Fact]
    public void 同じ構造体のメソッドの重複は報告する()
    {
        const string code = """
            class C2 { float2 f; float2 get(); };
            float2 C2::get() { return f; }
            float2 C2::get() { return f; }
            float4 main() : SV_Target { C2 a; return a.get().xyxy; }
            """;

        Assert.Contains(Analyze(code, "ps_6_0", "main"), d => d.Id == "CF0314");
    }

    /// <summary>同じ番号のレジスタを 2 つの資源に指定すると報告する。</summary>
    [Fact]
    public void 同じ番号のレジスタは報告する()
    {
        const string code = """
            Buffer<float> a : register(t0);
            Buffer<float> c : register(t0);
            float4 main() : SV_Target { return a[0] + c[0]; }
            """;

        Assert.Contains(Analyze(code, "ps_6_0", "main"), d => d.Id == "HL0211");
    }

    /// <summary>リンクするまでシェーダーモデルを決めないライブラリ (lib_6_x) を読む。</summary>
    [Fact]
    public void lib_6_xを読む()
    {
        Assert.True(HlslShaderTarget.TryParse("lib_6_x", out HlslShaderTarget? target));
        Assert.Equal("15", target.Value.CreateDxcMacros(Hlsl.Parsing.HlslLanguageVersion.Hlsl2021)["__SHADER_TARGET_MINOR"]);
    }

    /// <summary>HLSL 202x の可変長テンプレート・const のメソッド・mutable・__has_feature (DXC 1.10 が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_HLSL_202xの書き方()
    {
        const string code = """
            #if !__has_feature(cxx_variadic_templates)
            #error variadic templates
            #endif
            template <typename T> T Sum(T First) { return First; }
            template <typename T, typename U, typename... Rest>
            T Sum(T First, U Second, Rest... Others) { return First + Sum(Second, Others...); }
            template <typename... Args> uint CountArgs(Args... args) { return sizeof...(Args); }
            template <typename T, typename... Rest>
            vector<T, 1 + sizeof...(Rest)> MakeVector(T First, Rest... Others) { return vector<T, 1 + sizeof...(Rest)>(First, Others...); }
            template <typename... Args> struct PackLength { static const uint Value = sizeof...(Args); };
            struct S {
              int x;
              mutable int cache;
              int get() { return 100; }
              int get() const { return 200; }
            };
            float4 main() : SV_Target {
              S s = (S)0;
              return Sum(1.0, 2.0, 3.0) + CountArgs(1, 2, 3) + MakeVector(1.0, 2.0).x + PackLength<>::Value + s.get();
            }
            """;

        Assert.DoesNotContain(
            Analyze(code, "ps_6_0", "main", Hlsl.Parsing.HlslLanguageVersion.Hlsl202x),
            d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning);
    }

    /// <summary>大きさを書いた浮動小数の接尾辞と、重ねて書いた const のメソッド (DXC 1.10 の HLSL 202x が受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_大きさを書いた浮動小数の接尾辞と重ねたconst()
    {
        const string code = """
            float f32() { return 1.0f32; }
            struct S { int x; int dup() const const { return x; } };
            float4 main() : SV_Target { S s = (S)0; return f32() + s.dup(); }
            """;

        Assert.DoesNotContain(
            Analyze(code, "ps_6_0", "main", Hlsl.Parsing.HlslLanguageVersion.Hlsl202x),
            d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning);
    }

    /// <summary>HLSL 2021 では、DXC と同じく可変長テンプレートを機能として報告しない (#error に到達しない)。</summary>
    [Fact]
    public void HLSL_2021では可変長テンプレートの機能が無い()
    {
        const string code = """
            #if __has_feature(cxx_variadic_templates)
            #error variadic templates
            #endif
            float4 main() : SV_Target { return 0; }
            """;

        Assert.DoesNotContain(Analyze(code, "ps_6_0", "main"), d => d.Id == "CF0104");
        Assert.Contains(Analyze(code, "ps_6_0", "main", Hlsl.Parsing.HlslLanguageVersion.Hlsl202x), d => d.Id == "CF0104");
    }

    /// <summary>HLSL 202x の __HLSL_VERSION は、DXC と同じく 2029 にする。</summary>
    [Fact]
    public void HLSL_202xの__HLSL_VERSIONは2029()
        => Assert.Equal("2029", HlslShaderTarget.CreateCommonDxcMacros(Hlsl.Parsing.HlslLanguageVersion.Hlsl202x)["__HLSL_VERSION"]);

    /// <summary>effect の構文の注釈と状態のブロック、並べた文字列のリテラル (DXC 1.10 が警告を出して受け付ける)。</summary>
    [Fact]
    public void DXCが受け付ける_effectの構文の注釈と並べた文字列()
    {
        const string code = """
            Texture2D tex : register(t1) < int foo = 1; > { Filter = MIN_MAG_MIP_LINEAR; }, texa[3] < string Name = "texa"; int ArraySize = 3; >;
            SamplerState samLinear : register(s7) < bool foo = 1 > 2; >;
            static const string s = "my string " "with ";
            float4 main(float2 uv : UV) : SV_Target { return tex.Sample(samLinear, uv) + texa[0].Sample(samLinear, uv); }
            """;

        AssertNoProblems(code, "ps_6_0", "main");
    }

    /// <summary>範囲外の添字は、DXC では届かない関数の中でも誤り、HLSL 2016 では警告、FXC ではエントリポイントから届く関数の中だけで誤りにする。</summary>
    [Fact]
    public void 範囲外の添字はコンパイラと言語のバージョンで扱いが変わる()
    {
        const string dead = """
            void dead() { int array[2]; array[2] = 0; }
            float4 main() : SV_Target { return 0; }
            """;
        const string live = """
            float4 main() : SV_Target { int a[2]; a[2] = 0; return a[1]; }
            """;

        Assert.Contains(Analyze(dead, "ps_6_0", "main"), d => d.Id == "CF0510" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(Analyze(dead, "ps_6_0", "main", Hlsl.Parsing.HlslLanguageVersion.Hlsl2016), d => d.Id == "CF0510" && d.Severity == DiagnosticSeverity.Warning);
        Assert.DoesNotContain(Analyze(dead, "ps_5_0", "main", fxc: true), d => d.Id == "CF0510");
        Assert.Contains(Analyze(live, "ps_5_0", "main", fxc: true), d => d.Id == "CF0510" && d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>値を返さない経路は、DXC ではどの関数でも、FXC ではエントリポイントから届く関数の中だけで報告する。</summary>
    [Fact]
    public void FXCではエントリポイントから届く関数の値を返さない経路だけを報告する()
    {
        const string dead = """
            float3 e(float x) { if (x > 0) return 1; }
            float4 main() : SV_Target { return 0; }
            """;
        const string live = """
            float3 e(float x) { if (x > 0) return 1; }
            float4 main(float x : X) : SV_Target { return float4(e(x), 1); }
            """;

        Assert.Contains(Analyze(dead, "ps_6_0", "main"), d => d.Id == "CF0501");
        Assert.DoesNotContain(Analyze(dead, "ps_5_0", "main", fxc: true), d => d.Id == "CF0501");
        Assert.Contains(Analyze(live, "ps_5_0", "main", fxc: true), d => d.Id == "CF0501" && d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>エラーと警告が無いことを確かめる。</summary>
    private void AssertNoProblems(string code, string target, string? entry)
        => Assert.DoesNotContain(Analyze(code, target, entry), d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning);

    /// <summary>汎用の HLSL 環境で、ファイル全体を 1 つの単位として解析する。</summary>
    private ImmutableArray<Diagnostic> Analyze(
        string code,
        string target,
        string? entry,
        Hlsl.Parsing.HlslLanguageVersion version = Hlsl.Parsing.HlslLanguageVersion.Hlsl2021,
        bool fxc = false)
    {
        Assert.True(HlslShaderTarget.TryParse(target, out HlslShaderTarget? parsed));
        SourceText text = SourceText.From(code, "shader.hlsl");
        ShaderCompilationUnit unit = HlslEnvironment.WholeFile(text) with
        {
            Target = parsed,
            EntryPoints = entry is null ? [] : [new ShaderEntryPoint(entry, "設定ファイルの entry")],
            AllowsExternalDefinitions = parsed.Value.Stage == HlslShaderStage.Library,
        };

        ShaderCompilation compilation = ShaderCompilation.Create(
            text, [unit], text, new HlslEnvironment(new HlslEnvironmentOptions { LanguageVersion = version, Compiler = fxc ? Hlsl.Parsing.HlslCompiler.Fxc : Hlsl.Parsing.HlslCompiler.Dxc }), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());

        foreach (Diagnostic diagnostic in diagnostics)
        {
            _output.WriteLine($"{diagnostic.Location.LineSpan.Start} {diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}");
        }

        return diagnostics;
    }
}
