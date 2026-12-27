using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>Slang のインターフェイスの値の具体的な型と、リソースの <c>Optional</c> の検証。</summary>
/// <remarks>期待値は、slangc 2026.19 の結果。</remarks>
public sealed class SlangErasedTypeTests
{
    private const string Interface = """
        interface I { associatedtype E; This clone(); bool same(This o); E get(); float put(E e); }
        struct A : I { typealias E = float; float v; This clone() { return A(v); } bool same(A o) { return v == o.v; } float get() { return v; } float put(float e) { return e; } }
        struct B : I { typealias E = int; float v; This clone() { return B(v); } bool same(B o) { return v == o.v; } int get() { return 1; } float put(int e) { return e; } }
        I mk(int i) { if (i == 0) return A(1); return B(2); }
        """;

    private static int Count(string code, string id, string? target = null)
    {
        SourceText text = SourceText.From(code + "\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(target: target), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Count(d => d.Id == id);
    }

    [Theory]
    [InlineData("I o = A(1); I c = o.clone(); b[0] = o.same(c);", 1)]
    [InlineData("I o = A(1); let c = o.clone(); b[0] = o.same(c);", 0)]
    [InlineData("I o = A(1); b[0] = o.same(o);", 0)]
    [InlineData("I o = A(1); b[0] = o.same(o.clone());", 0)]
    [InlineData("let o = mk(0); let c = o.clone(); let d = c.clone(); b[0] = o.same(d);", 0)]
    [InlineData("I o = A(1); b[0] = o.same(A(1));", 1)]
    [InlineData("A o = A(1); b[0] = o.same(A(1));", 0)]
    [InlineData("let o = mk(0); let p = mk(0); b[0] = o.same(p.clone());", 1)]
    [InlineData("I o = A(1); o = B(1); b[0] = o.same(o);", 1)]
    [InlineData("let o = mk(0); b[0] = o.put(o.get());", 0)]
    [InlineData("let o = mk(0); o.E x = o.get(); b[0] = o.put(x);", 0)]
    [InlineData("let o = mk(0); let p = o; b[0] = p.put(o.get());", 1)]
    [InlineData("let o = mk(0); b[0] = o.put(1.0);", 1)]
    [InlineData("let o = mk(0); o.E x = o.get(); b[0] = float(x);", 1)]
    [InlineData("let o = mk(0); let x = o.get(); b[0] = float(x);", 1)]
    [InlineData("let o = mk(0); float x = o.get(); b[0] = x;", 1)]
    public void インターフェイスの値の型の不一致を報告する(string body, int expected)
        => Assert.Equal(expected, Count($"RWStructuredBuffer<float> b;\n{Interface}\n[shader(\"compute\")][numthreads(1, 1, 1)]\nvoid main() {{ {body} }}", "SG0375"));

    [Theory]
    [InlineData("float q(I o) { return o.same(o) ? 1 : 0; }", 1)]
    [InlineData("float q<T : I>(T o) { T c = o.clone(); return o.same(c) ? 1 : 0; }", 0)]
    [InlineData("float q<T : I>(T o, T p) { return p.put(o.get()); }", 0)]
    public void 仮引数のインターフェイスの値の型を検査する(string function, int expected)
        => Assert.Equal(expected, Count(Interface + "\n" + function, "SG0375"));

    [Theory]
    [InlineData("Optional<Texture2D> q() { return none; }", 1)]
    [InlineData("Optional<Texture2D> q() { return t; }", 0)]
    [InlineData("Optional<Texture2D> q();", 0)]
    [InlineData("float q(Optional<Texture2D> o) { return 1; }", 1)]
    public void リソースのOptionalの戻り値はnoneだけを報告する(string function, int expected)
        => Assert.Equal(expected, Count("Texture2D t;\n" + function, "SG0404"));

    [Theory]
    [InlineData("Texture2D", "w.m().value.Load(int3(0))", "spirv", 1)]
    [InlineData("Texture2D", "w[0].value.Load(int3(0))", "spirv", 1)]
    [InlineData("Texture2D", "w[].value.Load(int3(0))", "spirv", 1)]
    [InlineData("Texture2D", "w.k().value.Load(int3(0))", "spirv", 0)]
    [InlineData("Texture2D", "w.m().value.Load(int3(0))", "hlsl", 0)]
    [InlineData("Texture2D", "float4(1)", "spirv", 0)]
    [InlineData("float4", "w.m().value", "spirv", 0)]
    public void ジェネリックな構造体がnoneを返すリソースを報告する(string type, string value, string target, int expected)
        => Assert.Equal(expected, Count("struct W<T> { T v; Optional<T> m() { return none; } Optional<T> k() { return v; } __subscript(" + (value.Contains("[]", StringComparison.Ordinal) ? "" : "int i") + ") -> Optional<T> { get { return none; } } }\n"
            + $"W<{type}> w;\n[shader(\"fragment\")] float4 main() : SV_Target {{ return {value}; }}", "SG0379", target));
}
