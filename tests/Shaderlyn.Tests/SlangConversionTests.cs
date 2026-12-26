using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang の型変換の形 (HL0363・CF0404)、配列・Optional などの変換 (SG0392)、var の初期値 (SG0393)、型の作成 (SG0394)、列挙型の変換 (HL0347) の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangConversionTests
{
    private const string Globals = """
        struct V { float3 pos; int n; };
        struct X { int a; int b = 2; static int s; };
        struct Y { int a; __init(int x) { a = x; } };
        struct Z { float a[2]; };
        enum EC { CA, CB };
        enum EU : uint { X0 };
        uniform V v; uniform Z z; uniform EC e; uniform EU eu; uniform float f; uniform int i; uniform uint u;
        uniform float2 f2; uniform float3 f3; uniform float4 f4; uniform float4x4 m4; uniform float2x3 m23; uniform float4x1 m41; uniform float fa[3];
        Texture2D tex; SamplerState smp;
        float fz(float a[2]) { return a[0]; }
        float[2] rz() { return { 1, 2 }; }
        float s1(float x) { return x; }

        """;

    [Theory]
    [InlineData("float3", "f4", 1)]
    [InlineData("float", "f4", 1)]
    [InlineData("float3", "f2", 1)]
    [InlineData("float3", "f3", 0)]
    [InlineData("int3", "f3", 0)]
    [InlineData("float3", "f", 0)]
    [InlineData("float3", "f4.xyz", 0)]
    [InlineData("float3", "mul(m4, f4)", 1)]
    [InlineData("float3x3", "m4", 0)]
    [InlineData("float4x4", "m23", 1)]
    [InlineData("float4x4", "f4", 0)]
    [InlineData("float3x3", "f3", 0)]
    [InlineData("float3x3", "f4", 1)]
    [InlineData("float4", "m4", 0)]
    [InlineData("half4", "m4", 1)]
    [InlineData("float4", "m41", 1)]
    [InlineData("float2x2", "f4", 0)]
    public void 型変換と_1_つの値からの作成は同じ規則にする(string type, string value, int expected)
    {
        Assert.Equal(expected, Count($"{type} q = ({type}){value};", "HL0363"));
        Assert.Equal(expected, Count($"{type} q = {type}({value});", "CF0404"));
    }

    [Theory]
    [InlineData("float q = fa;", 1)]
    [InlineData("float3 q = fa;", 1)]
    [InlineData("float q[3] = fa;", 0)]
    [InlineData("float q[2] = fa;", 1)]
    [InlineData("int q[3] = fa;", 1)]
    [InlineData("float q[2] = 1;", 1)]
    [InlineData("float q[2] = { 1 };", 0)]
    [InlineData("float q[2]; q = f;", 1)]
    [InlineData("float q[2]; q[0] = f;", 0)]
    [InlineData("float q[2] = rz();", 0)]
    [InlineData("float q = rz()[0];", 0)]
    [InlineData("float2 q = rz();", 1)]
    [InlineData("float q = fz(z.a);", 0)]
    [InlineData("float q = fz(f);", 1)]
    [InlineData("float q = s1(fa);", 1)]
    [InlineData("float3 q = (float3)fa;", 1)]
    [InlineData("float q[2] = (float[2])0;", 0)]
    [InlineData("if (fa) { }", 1)]
    public void 配列の変換を検査する(string body, int expected) => Assert.Equal(expected, Count(body, "SG0392"));

    [Theory]
    [InlineData("Optional<int> q = 1;", 0)]
    [InlineData("Optional<int> q = 1.5;", 1)]
    [InlineData("Optional<uint> q = 1;", 1)]
    [InlineData("Optional<float3> q = f;", 1)]
    [InlineData("Optional<V> q = v;", 0)]
    [InlineData("Optional<V> q = 1;", 1)]
    [InlineData("Optional<EC> q = e;", 0)]
    [InlineData("Optional<int> q = none;", 0)]
    [InlineData("Optional<int> q = {};", 0)]
    [InlineData("Optional<int> q; int r = q;", 1)]
    [InlineData("Optional<int> q; int r = q.value;", 0)]
    [InlineData("Optional<int> q; if (q) { }", 1)]
    [InlineData("Optional<int> q; if (q.hasValue) { }", 0)]
    [InlineData("int q = none;", 1)]
    [InlineData("V q = nullptr;", 1)]
    [InlineData("int* q = nullptr;", 0)]
    [InlineData("int* q = 0;", 1)]
    [InlineData("String q = 1;", 1)]
    [InlineData("String q = \"a\";", 0)]
    public void Optional_とポインターと文字列の変換を検査する(string body, int expected) => Assert.Equal(expected, Count(body, "SG0392"));

    [Theory]
    [InlineData("var q;", 1)]
    [InlineData("let q;", 1)]
    [InlineData("var q : int;", 0)]
    [InlineData("var q = 1;", 0)]
    [InlineData("for (var q;;) { break; }", 1)]
    public void 初期値が存在しない_var_を検査する(string body, int expected) => Assert.Equal(expected, Count(body, "SG0393"));

    [Theory]
    [InlineData("float3 q = float3();", 1)]
    [InlineData("V q = V();", 0)]
    [InlineData("V q = V(1);", 0)]
    [InlineData("V q = V(f3, 1);", 0)]
    [InlineData("V q = V(1, 2, 3);", 1)]
    [InlineData("X q = X(1, 2);", 0)]
    [InlineData("X q = X(1, 2, 3);", 1)]
    [InlineData("Y q = Y(1);", 0)]
    public void 型の作成の引数の数を検査する(string body, int expected) => Assert.Equal(expected, Count(body, "SG0394"));

    [Theory]
    [InlineData("bool q = e;", 0)]
    [InlineData("bool2 q = e;", 0)]
    [InlineData("int3 q = e;", 0)]
    [InlineData("uint q = eu;", 0)]
    [InlineData("uint q = e;", 1)]
    [InlineData("float q = e;", 1)]
    [InlineData("int4x4 q = e;", 1)]
    [InlineData("EC q = e + 1;", 1)]
    [InlineData("EC q = e | e;", 0)]
    [InlineData("EC q = e | 1;", 1)]
    [InlineData("EC q = -e;", 1)]
    [InlineData("EC q = ~e;", 0)]
    [InlineData("EC q = (EC)(e + 1);", 0)]
    [InlineData("int q = e + 1;", 0)]
    public void 列挙型の変換を検査する(string body, int expected) => Assert.Equal(expected, Count(body, "HL0347"));

    [Fact]
    public void 型の仮引数と同じ名前の構造体は報告しない()
        => Assert.Equal(0, Count(string.Empty, "SG0392", "T g<T>(T x) { T r = x; return r; } struct G<V> { V a; V h() { return none; } }"));

    private static int Count(string body, string id, string declarations = "")
    {
        SourceText text = SourceText.From($"{Globals}{declarations}\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID)\n{{\n{body}\n}}\n", "a.slang");
        SlangEnvironment environment = new();
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, environment, ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        return diagnostics.Count(d => d.Id == id);
    }
}
