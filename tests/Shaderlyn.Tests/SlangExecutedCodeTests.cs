using Shaderlyn.Cli;

namespace Shaderlyn.Tests;

/// <summary>Slang の、生成するコードに含まれる場合だけ誤りになる書き方と、制約の使い方の検証。</summary>
/// <remarks>報告する例と報告しない例は、slangc 2026.19 の結果で確認した。</remarks>
public sealed class SlangExecutedCodeTests : IDisposable
{
    private readonly string _workDirectory = Path.Combine(Path.GetTempPath(), $"shaderlyn-slang-executed-{Guid.NewGuid():N}");

    public SlangExecutedCodeTests() => Directory.CreateDirectory(_workDirectory);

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

    private async Task<string> AnalyzeAsync(string code)
    {
        string path = Path.Combine(_workDirectory, "a.slang");
        File.WriteAllText(path, code);
        StringWriter output = new();
        StringWriter error = new();
        await Program.RunAsync([path, "--no-config"], BuiltInAnalyzers.All, output, error);
        Assert.True(error.ToString().Length == 0, error.ToString());
        return output.ToString();
    }

    [Theory]
    [InlineData("SG0367", "\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    raw.Store<float4>(id.x, float4(1.0), 3);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0367", "\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    if (id.x > 1) o[1] = raw.LoadAligned<float4>(id.x, 12).x;\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0367", "\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\nvoid f() { raw.Store<float4>(0, float4(1.0), 6); }\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    f();\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0368", "struct V { float4 pos : SV_Position; };\n\n[shader(\"mesh\")]\n[outputtopology(\"triangle\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    verts[i].pos.x += 1.0;\n}\n")]
    [InlineData("SG0368", "struct V { float4 pos : SV_Position; };\n\n[shader(\"mesh\")]\n[outputtopology(\"triangle\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    tris[0].x++;\n}\n")]
    [InlineData("SG0368", "struct V { float4 pos : SV_Position; };\n\n[shader(\"mesh\")]\n[outputtopology(\"triangle\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    verts[0].pos = verts[1].pos;\n}\n")]
    [InlineData("SG0368", "struct V { float4 pos : SV_Position; };\nvoid f(V v) {}\n[shader(\"mesh\")]\n[outputtopology(\"triangle\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    f(verts[0]);\n}\n")]
    [InlineData("SG0369", "\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    P p = { 1.0, 2 };\n    if (id.x > 1) abort(\"p=%u\", p);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0369", "\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    float2x2 m = float2x2(1.0);\n    abort(\"m\", m);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0369", "\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    int a[2] = { 1, 2 };\n    abort(\"a\", a);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0370", "interface I { void t(); }\nvoid f<T>(T t) where optional T : I { t.t(); }\n")]
    [InlineData("SG0370", "interface I { void t(); }\nvoid f<T>(T t) where optional T : I { if (!(T is I)) return; t.t(); }\n")]
    [InlineData("SG0370", "interface A {}\ninterface F { __constraint This : A; }\n")]
    [InlineData("SG0304", "[shader(\"compute_fragment\")]\nvoid main() {}\n")]
    [InlineData("SG0304", "struct V { float4 pos : SV_Position; };\n\n[shader(\"mesh\")]\n[outputtopology(\"triangles\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    \n}\n")]
    [InlineData("SG0407", "\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<vector<int, 2>, 2> v;\n    v.x[0] = 1;\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0407", "\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<float2, 2> v = { { 1, 2 }, { 3, 4 } };\n    o[1] = v[id.x].x;\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0407", "float f(vector<float2, 2> a) { return a.x.x; }\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<float2, 2> v = {};\n    o[1] = f(v);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0407", "cbuffer C { vector<float2, 2> v; }\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = v.x.x;\n    o[0] = 1.0;\n}\n")]
    public async Task slangcが誤りにする書き方を報告する(string id, string code)
        => Assert.Contains(id, await AnalyzeAsync(code), StringComparison.Ordinal);

    [Theory]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    raw.Store<float4>(id.x, float4(1.0), 16);\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    raw.Store<float4>(id.x, float4(1.0), 0);\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    if (false) raw.Store<float4>(id.x, float4(1.0), 3);\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    return;\n    raw.Store<float4>(id.x, float4(1.0), 3);\n    o[0] = 1.0;\n}\n")]
    [InlineData("RWByteAddressBuffer raw;\nvoid f() { raw.Store<float4>(0, float4(1.0), 3); }\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main() {}\n")]
    [InlineData("struct V { float4 pos : SV_Position; };\n\n[shader(\"mesh\")]\n[outputtopology(\"triangle\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    verts[i].pos = 1.0; tris[0] = uint3(0, 1, 2);\n}\n")]
    [InlineData("struct V { float4 pos : SV_Position; };\n\n[shader(\"mesh\")]\n[outputtopology(\"triangle\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    V v = verts[2];\n}\n")]
    [InlineData("struct V { float4 pos : SV_Position; };\nvoid f(out V v) { v = {}; }\n[shader(\"mesh\")]\n[outputtopology(\"triangle\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    f(verts[0]);\n}\n")]
    [InlineData("struct V { float4 pos : SV_Position; };\n\n[shader(\"mesh\")]\n[outputtopology(\"triangle\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    if (false) verts[i].pos.x += 1.0;\n}\n")]
    [InlineData("struct V { float4 pos : SV_Position; };\n\n[shader(\"mesh\")]\n[outputtopology(\"Line\")]\n[numthreads(3, 1, 1)]\nvoid main(uint i : SV_GroupIndex, OutputVertices<V, 3> verts, OutputIndices<uint3, 1> tris)\n{\n    SetMeshOutputCounts(3, 1);\n    \n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    P p = { 1.0, 2 };\n    abort(\"p=%f\", p.x);\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    int a[2] = { 1, 2 };\n    abort(\"a\", a[1]);\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    P p = { 1.0, 2 };\n    if (false) abort(\"p=%u\", p);\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { void t(); }\nvoid f<T>(T t) where optional T : I { if (T is I) t.t(); }\n")]
    [InlineData("interface I { void t(); }\nvoid f<T>(T t) where optional T : I { if (t is I) { int a = 1; { t.t(); } } }\n")]
    [InlineData("interface A {}\ninterface F { associatedtype T; __constraint T : A; }\n")]
    [InlineData("interface I { void t(); }\nvoid f<T : I>(T t) where optional T : I { t.t(); }\n")]
    [InlineData("[shader(\"_raygen\")]\nvoid main() {}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<float2, 2> v = { { 1, 2 }, { 3, 4 } };\n    o[1] = v.x.x;\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<float2, 2> v = {};\n    o[1] = v[id.x].x;\n    o[0] = 1.0;\n}\n")]
    [InlineData("RWStructuredBuffer<vector<float2, 2>> unused;\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<vector<float, 1>, 2> v;\n    v.x = 1.0;\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<float2, 1> v;\n    v.x = float2(1.0);\n    o[0] = 1.0;\n}\n")]
    [InlineData("static const int N = 1;\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<float2, N> v;\n    v[0] = float2(1.0);\n    o[0] = 1.0;\n}\n")]
    [InlineData("enum E { A }\nRWStructuredBuffer<float> o;\nRWByteAddressBuffer raw;\nstruct P { float x; uint y; };\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    vector<E, 2> v;\n    v.x = E.A;\n    o[0] = 1.0;\n}\n")]
    public async Task slangcが通す書き方に誤りを出さない(string code)
        => Assert.DoesNotContain(" error ", await AnalyzeAsync(code), StringComparison.Ordinal);
}
