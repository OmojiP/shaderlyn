using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang のメソッド・<c>extension</c>・<c>property</c>・<c>__subscript</c> の本体を、関数の本体と同じように検査することの検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangMemberBodyTests
{
    private const string Globals = """
        struct N { int a; int m() { return a; } };
        struct O { int b; int k() { return b; } };
        interface IB { float g(int x); }
        uniform int i; uniform float3 f3; uniform float4 f4;

        """;

    public static TheoryData<string, string?> Bodies => new()
    {
        { "return b;", "CF0310" },
        { "return z2();", "CF0310" },
        { "return this.b;", "CF0312" },
        { "return f3;", "CF0411" },
        { "return f4.xyz.w;", "CF0312" },
        { "float3 q = f4; return 1;", "CF0410" },
        { "int r = 1; int r = 2; return r;", "CF0314" },
        { "return;", "CF0411" },
        { "return a[0];", "SG0301" },
        { "i = 1; return 1;", "SG0309" },
        { "Foo q; return 1;", "CF0310" },
        { "string q = 1; return 1;", "SG0392" },
        { "int q = a[0]; return 1;", "SG0301" },
        { "return this.a;", null },
        { "return a;", null },
        { "int a = 1; return a;", null },
        { "return O().b;", null },
        { "if (a > 0) return 1; return 2;", null },
    };

    [Theory]
    [MemberData(nameof(Bodies))]
    public void メンバーの本体を検査する(string body, string? expected)
    {
        string[] sources =
        [
            $"struct S {{ int a; int z() {{ {body} }} }}",
            $"struct S {{ int a; }}\nextension S {{ int z() {{ {body} }} }}",
            $"extension S {{ int z() {{ {body} }} }}\nstruct S {{ int a; }}",
            $"struct S {{ int a; property int p {{ get {{ {body} }} }} }}",
            $"struct S {{ int a; property p : int {{ get {{ {body} }} }} }}",
            $"struct S {{ int a; __subscript(int j) -> int {{ get {{ {body} }} }} }}",
        ];

        foreach (string source in sources)
        {
            Assert.Equal(expected is null ? [] : [expected], Errors(source));
        }
    }

    [Theory]
    [InlineData("struct S { int a; property int p { get { return a; } set { a = newValue; } } }", null)]
    [InlineData("struct S { int a; property int p { get { return a; } set(v) { a = v; } } }", null)]
    [InlineData("struct S { int a; property int p { get { return a; } set { a = v; } } }", "CF0310")]
    [InlineData("struct S { int a; property int p { get { a = 2; return a; } } }", "SG0309")]
    [InlineData("struct S { int a; property float3 p { get { return a; } set { a = newValue; } } }", "CF0410")]
    [InlineData("struct S { int a; __subscript(int j) -> int { get { return a + j; } set { a = newValue + j; } } }", null)]
    [InlineData("struct S { int a; property int p { get { return a; } } int z() { return p; } }", null)]
    [InlineData("extension N { int z() { return y(); } }\nextension N { int y() { return a; } }", null)]
    [InlineData("extension N { static const int K = 2; int z() { return K; } }", null)]
    [InlineData("extension N { typealias T = int; T z() { T r = 1; return r; } }", null)]
    [InlineData("extension N { int m() { return 2; } }", null)]
    [InlineData("extension N { int m(int q) { return q; } }", null)]
    [InlineData("extension N : IB { float g(int x) { return z(); } int z() { return a; } }", null)]
    [InlineData("extension N { void z() { a = 1; } }", "SG0309")]
    [InlineData("extension N { [mutating] void z() { a = 1; } }", null)]
    [InlineData("extension N { int z() { return a } }", "CF0001")]
    [InlineData("struct T { int c; }\nstruct G<T> { T v; float h() { T x = v; return 1; } T w() { return v; } }", null)]
    [InlineData("struct D : N { int z() { return a + m(); } }", null)]
    [InlineData("interface IC { property int w { get; } }\nstruct S : IC { int w; int z() { return w; } }", null)]
    [InlineData("struct S { int a; __init(int x) { a = x; return; } }", null)]
    [InlineData("struct S { int a; __init(int x) { a = x; } __init() { return S(1); } }", null)]
    [InlineData("struct S { int a; __init(int x) { a = x; return this; } }", null)]
    [InlineData("struct S { int a; __init() { a = 1; } }\nstruct D : S { __init() { a = 2; } }\nextension N { __init(int q) { a = q; } }", null)]
    [InlineData("struct S { int a; __init(int x) { a = x; return D(); } }\nstruct D : S { __init() { a = 2; } }", null)]
    [InlineData("struct S { int a; __init(int x) { a = x; return 1; } }", "CF0411")]
    [InlineData("struct S { int a; __init(int x) { a = x; return O(); } }", "CF0411")]
    public void 宣言の形ごとの本体を検査する(string source, string? expected)
        => Assert.Equal(expected is null ? [] : [expected], Errors(source));

    private static string[] Errors(string source)
    {
        SourceText text = SourceText.From($"{Globals}{source}\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) {{ }}\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
        return [.. diagnostics.Concat(compilation.Programs.SelectMany(p => p.Tree.Diagnostics)).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct()];
    }
}
