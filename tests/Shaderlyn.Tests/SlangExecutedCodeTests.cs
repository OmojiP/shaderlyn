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
    [InlineData("SG0371", "float t(int x) { if (x > 0) return t(x - 1); return 0; }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = t(3);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0371", "float a(int x);\nfloat b(int x) { if (x <= 0) return 0; return a(x - 1); }\nfloat a(int x) { return b(x - 1); }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = a(3);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0371", "int t<let x : int>() { return t<x>(); }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = t<1>();\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0372", "struct V { float4 p : SV_Position; };\n\n[shader(\"geometry\")]\nvoid main(triangle V i[3], inout TriangleStream<V> s) {}\n")]
    [InlineData("SG0372", "struct V { float4 p : SV_Position; };\n[maxvertexcount(3)]\n[shader(\"geometry\")]\nvoid main(triangle V i[3]) {}\n")]
    [InlineData("SG0373", "interface I { float get(); }\nstruct S : I { float get() { return 1.0; } }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I i;\n    o[1] = i.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0373", "\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    Optional<int> v = none;\n    o[1] = v.value;\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0304", "struct V { float4 p : SV_Position; };\nstruct C { float e[3] : SV_TessFactor; float i : SV_InsideTessFactor; };\nC pc() { C c = {}; return c; }\n[domain(\"tri\")]\n[partitioning(\"integer\")]\n[outputtopology(\"triangle\")]\n[outputcontrolpoints(3)]\n[patchconstantfunc(\"pc\")]\n[shader(\"hull\")]\nV main(InputPatch<V, 3> ip, uint i : SV_OutputControlPointID) { return ip[i]; }\n")]
    [InlineData("SG0304", "[raypayload] struct P { float a : read(caller) : write(caller); float b; };\n\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0304", "struct [raypayload] P { float a; };\n\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0407", "Texture2D<int> t;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nTexture2D<int> main() { return t; }\n")]
    [InlineData("SG0407", "[shader(\"fragment\")]\nArray<float4, 2> main() : SV_Target { return Array<float4, 2>(); }\n")]
    [InlineData("SG0407", "interface I { float g(); }\nstruct F { I f : TEXCOORD0; float4 p : SV_Position; }\n[shader(\"fragment\")]\nfloat4 main(F i) : SV_Target { return 1; }\n")]
    [InlineData("SG0359", "interface I { void f(int a); }\nstruct S : I { void f(out int a) { a = 1; } }\nvoid g<T : I>(T t) {}\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    S s = {};\n    g(s);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0359", "interface I { void f(out int a); }\nstruct S : I { void f(inout int a) {} }\nvoid g<T : I>(T t) {}\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    S s = {};\n    g(s);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0308", "uniform int u[];\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = u.getCount();\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0371", "RWStructuredBuffer<float> o;\nfloat t(int x) { if (x > 0) return t(x - 1); return 0; }\n[numthreads(1, 1, 1)]\nvoid main() { o[0] = t(3); }\n")]
    [InlineData("SG0374", "[require(glsl)] struct B {}\n[require(hlsl)] extension B {}\n")]
    [InlineData("SG0374", "[require(glsl)] struct B<T> { T x; }\n[require(hlsl_spirv)] extension<T> B<T> {}\n")]
    [InlineData("SG0374", "[require(fragment)] struct B {}\nextension B { [require(compute)] void f() {} }\n")]
    [InlineData("SG0374", "[require(glsl)] struct B {}\nextension B { __subscript(int i) -> int { get { return 0; } [require(hlsl)] set {} } }\n")]
    [InlineData("SG0374", "[require(glsl)] struct B {}\nextension B { [require(hlsl)] __init(int x) {} }\n")]
    [InlineData("SG0374", "[require(glsl)] struct B {}\nextension B { [require(hlsl)] property int p { get { return 0; } } }\n")]
    [InlineData("SG0374", "[require(glsl)] void f() {}\nvoid h() { f(); }\n[require(hlsl)] void g() { h(); }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0374", "[require(glsl)] void f() {}\n[require(hlsl)] void h() {}\nvoid g() { f(); h(); }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0374", "[require(glsl)] struct B { [require(hlsl)] void f() {} }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0375", "interface I { float get(); }\n\nexport struct X : I { Texture2D t; float get() { return 1.0; } }\nexport struct Y : I { float v; float get() { return v; } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I f = createDynamicObject<I>(k, 0); o[1] = f.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0375", "interface I { float get(); }\n\nexport struct X : I { Atomic<int> t; float get() { return 1.0; } }\nexport struct Y : I { float v; float get() { return v; } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I f = createDynamicObject<I>(k, 0); o[1] = f.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0375", "interface I { float get(); }\n\nexport struct X : I { float t[]; float get() { return 1.0; } }\nexport struct Y : I { float v; float get() { return v; } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I f = createDynamicObject<I>(k, 0); o[1] = f.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0375", "interface I { float get(); }\nclass C { int a; }\nstruct W { C c; }\nexport struct X : I { W t; float get() { return 1.0; } }\nexport struct Y : I { float v; float get() { return v; } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I f = createDynamicObject<I>(k, 0); o[1] = f.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0375", "interface I { float get(); }\nstruct A : I { float v; float get() { return v; } }\nI make(uint i) { return A(1.0); }\nfloat f(__ref I x) { return x.get(); }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I v = make(id.x); o[1] = f(v);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0375", "interface I { float get(); }\nstruct A : I { float v; float get() { return v; } }\nI make(uint i) { return A(1.0); }\nstruct W { Tuple<I, float> t; }\nfloat f(__constref W x) { return x.t._1; }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    W w; w.t = Tuple<I, float>(make(id.x), 1.0); o[1] = f(w);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0375", "interface I { float get(); }\nstruct A : I { float v; float get() { return v; } }\nI make(uint i) { return A(1.0); }\nstruct C { I s; property I v { get { return s; } ref { return s; } } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0375", "interface I { float get(); }\nstruct A : I { float v; float get() { return v; } }\nI make(uint i) { return A(1.0); }\nstruct C { I s[2]; __subscript(int i) -> I { get { return s[i]; } ref { return s[i]; } } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0376", "int add(int x) { return x + 1; }\nint sub(int x) { return x - 1; }\nint apply(functype(int) -> int f, int x) { return f(x); }\n\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    functype(int) -> int f = add; o[1] = f(1);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0376", "int add(int x) { return x + 1; }\nint sub(int x) { return x - 1; }\nint apply(functype(int) -> int f, int x) { return f(x); }\nstruct Q { functype(int) -> int f; }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    Q q = { add }; o[1] = q.f(1);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0376", "int add(int x) { return x + 1; }\nint sub(int x) { return x - 1; }\nint apply(functype(int) -> int f, int x) { return f(x); }\nstatic functype(int) -> int g = add;\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = apply(g, 1);\n    o[0] = 1.0;\n}\n")]
    [InlineData("SG0377", "#version 450\nuint n;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    atomicAdd(n, 1u);\n    ot.o = 1;\n}\n")]
    [InlineData("SG0377", "#version 450\nstruct S { uint a; }; S n;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    atomicCompSwap(n.a, 1u, 2u);\n    ot.o = 1;\n}\n")]
    [InlineData("SG0377", "RWStructuredBuffer<uint> o;\nstatic uint n;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID) {\n    InterlockedAdd(n, 1);\n    o[0] = 1;\n}\n")]
    [InlineData("SG0377", "RWStructuredBuffer<uint> o;\n\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID) {\n    uint n[2] = {}; InterlockedMax(n[1], 1);\n    o[0] = 1;\n}\n")]
    [InlineData("SG0378", "#version 450\nwriteonly buffer B { uint d; } q;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    uint a = q.d;\n    ot.o = 1;\n}\n")]
    [InlineData("SG0378", "#version 450\nbuffer B { writeonly uint d; };\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    ot.o = d;\n    ot.o = 1;\n}\n")]
    [InlineData("SG0378", "#version 450\nlayout(rgba8) writeonly uniform image2D im;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    vec4 a = imageLoad(im, ivec2(0));\n    ot.o = 1;\n}\n")]
    [InlineData("SG0309", "#version 450\nreadonly buffer B { uint d[]; } q;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    q.d[0] = 1;\n    ot.o = 1;\n}\n")]
    [InlineData("SG0309", "#version 450\nbuffer B { readonly uvec2 d; } q;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    q.d.x++;\n    ot.o = 1;\n}\n")]
    [InlineData("SG0309", "#version 450\nreadonly buffer B { uint d; } q;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    atomicAdd(q.d, 1u);\n    ot.o = 1;\n}\n")]
    [InlineData("SG0309", "#version 450\nlayout(rgba8) readonly uniform image2D im;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    imageStore(im, ivec2(0), vec4(0));\n    ot.o = 1;\n}\n")]
    [InlineData("SG0379", "Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\n\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    v += (b ? t0 : t1).Sample(s0, uv);\n    return v;\n}\n")]
    [InlineData("SG0379", "Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\n\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    Texture2D<float> t = t0; if (b) t = t1; v += t.Sample(s0, uv);\n    return v;\n}\n")]
    [InlineData("SG0379", "Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\nTexture2D<float> pick(bool c) { return c ? t0 : t1; }\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    v += pick(b).Sample(s0, uv);\n    return v;\n}\n")]
    [InlineData("SG0379", "Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\n\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    v += t0.Sample(b ? s0 : s1, uv);\n    return v;\n}\n")]
    [InlineData("SG0369", "RWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    abort(\"a %u\", \"x\");\n    o[0] = 1;\n}\n")]
    [InlineData("SG0369", "SamplerState s;\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    abort(\"a %u\", s);\n    o[0] = 1;\n}\n")]
    [InlineData("SG0374", "[require(glsl, hlsl)] void f() {}\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1;\n}\n")]
    [InlineData("SG0374", "[require(vertex, fragment)] void f() {}\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1;\n}\n")]
    [InlineData("SG0374", "[require(glsl)] interface I { void f(); }\n[require(hlsl)] struct S : I { void f() {} }\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1;\n}\n")]
    [InlineData("SG0379", "SubpassInput<float4> t0, t1;\n[shader(\"fragment\")]\nfloat main(bool b) : SV_Target {\n    return (b ? t0 : t1).SubpassLoad().x;\n}\n")]
    [InlineData("SG0379", "RaytracingAccelerationStructure t0, t1;\n[shader(\"fragment\")]\nfloat main(bool b) : SV_Target {\n    RayDesc r = { float3(0), 0, float3(1), 1 };\n    RayQuery<RAY_FLAG_NONE> q;\n    q.TraceRayInline(b ? t0 : t1, 0, 0xff, r);\n    q.Proceed();\n    return q.CommittedRayT();\n}\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I<T>\n{ int f(); }\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I\n{\nassociatedtype A;\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I\n{\n[mutating]\nvoid f();\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ninterface B{}\ndyn interface I : B\n{}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I\n{\n[Differentiable]\nfloat f(float x);\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I{ int f(); }\nstruct S<T> : I\n{ int f(){return 1;} }\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I{}\ninterface K{}\nextension<T:K> T : I {}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I\n{\nint f(int v)\n{return 1;}\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I{}\ninterface J{}\nstruct S{}\nextension S:J,I\n{}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I{}\nclass S : I\n{\nTexture2D v;\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2026\ndyn interface I{}\nstruct S : I\n{\nRayQuery<0> v;\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2025\ndyn interface I{}\nstruct S : I\n{ int v[]; }\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2025\ndyn interface I{}\nstruct S : I\n{\nTexture2D v;\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0381", "#language slang 2025\ndyn interface I{}\n[__NonCopyableType] struct N{ float v; }\nstruct S : I\n{\nN v;\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\nOpNop $n;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\nOpIAdd $$int %a $n %q;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%b : $$int = OpIAdd %a $n;\n%a : $$int = OpIAdd $n $n;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%foo = OpStore 1 2;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%foo =;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%foo : bar;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%bar : %wrong = OpTypeInt 32 0;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\nunknownOpCode;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nint r = spirv_asm {\nresult : $$int = OpIAdd $n $n;\nOpNop;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nint r = spirv_asm {\nOpNop;\n};\nob[0]=i; }\n")]
    [InlineData("SG0383", "RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\nOpIAdd $$int %a $n $n\n%b : $$int = OpIAdd %a %a;\n};\nob[0]=i; }\n")]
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
    [InlineData("float t(int x) { if (x > 0) return t(x - 1); return 0; }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("float t(int x) { if (false) return t(x - 1); return 0; }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = t(1);\n    o[0] = 1.0;\n}\n")]
    [InlineData("float t(int x) { return 1; t(x); }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = t(1);\n    o[0] = 1.0;\n}\n")]
    [InlineData("int t<let x : int>() { return x > 5 ? 0 : t<x + 1>(); }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = t<1>();\n    o[0] = 1.0;\n}\n")]
    [InlineData("float t(int x) { return x; }\nfloat t(float x) { return t(int(x)); }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = t(1.0);\n    o[0] = 1.0;\n}\n")]
    [InlineData("struct V { float4 p : SV_Position; };\n[maxvertexcount(3)]\n[shader(\"geometry\")]\nvoid main(triangle V i[3], inout TriangleStream<V> s) {}\n")]
    [InlineData("struct V { float4 p : SV_Position; };\ntypealias TS = TriangleStream<V>;\n[maxvertexcount(3)]\n[shader(\"geometry\")]\nvoid main(triangle V i[3], inout TS s) {}\n")]
    [InlineData("interface I { float get(); }\nstruct S : I { float get() { return 1.0; } }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I i;\n    i = S();\n    o[1] = i.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\nstruct S : I { float get() { return 1.0; } }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    if (false) { I i; o[1] = i.get(); }\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    Optional<int> v = none;\n    if (id.x > 1) v = 1;\n    o[1] = v.value;\n    o[0] = 1.0;\n}\n")]
    [InlineData("\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    Optional<int> v = none;\n    int unused = v.value;\n    o[0] = 1.0;\n}\n")]
    [InlineData("struct V { float4 p : SV_Position; };\nstruct C { float e[3] : SV_TessFactor; float i : SV_InsideTessFactor; };\nC pc() { C c = {}; return c; }\n[domain(\"tri\")]\n[partitioning(\"integer\")]\n[outputtopology(\"triangle_cw\")]\n[outputcontrolpoints(3)]\n[patchconstantfunc(\"pc\")]\n[shader(\"hull\")]\nV main(InputPatch<V, 3> ip, uint i : SV_OutputControlPointID) { return ip[i]; }\n")]
    [InlineData("[raypayload] struct P { float a : read(caller); };\n\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("Texture2D t;\nTexture2D f() { return t; }\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float g(); }\n[shader(\"fragment\")]\nfloat4 main(uniform I i) : SV_Target { return 1; }\n")]
    [InlineData("interface I { void f(inout int a); }\nstruct S : I { void f(out int a) { a = 1; } }\nvoid g<T : I>(T t) {}\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    S s = {};\n    g(s);\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { void f(int a); }\nstruct S : I { void f(out int a, int b) { a = 1; }\n    void f(in int a) {} }\nvoid g<T : I>(T t) {}\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    S s = {};\n    g(s);\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { void f(int a) {} }\nstruct S : I { void f(out int a) { a = 1; } }\nvoid g<T : I>(T t) {}\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    S s = {};\n    g(s);\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { void f(float3 a) {} }\nstruct S : I { void f(int a) {} }\nvoid g<T : I>(T t) {}\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    S s = {};\n    g(s);\n    o[0] = 1.0;\n}\n")]
    [InlineData("struct P { int a; };\ninterface I { void f(int a) {} }\nstruct S : I { void f(P a) {} }\nvoid g<T : I>(T t) {}\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    S s = {};\n    g(s);\n    o[0] = 1.0;\n}\n")]
    [InlineData("uniform int u[];\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    int unused = u.getCount();\n    o[0] = 1.0;\n}\n")]
    [InlineData("Texture2D u[4];\nRWStructuredBuffer<float> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = u.getCount();\n    o[0] = 1.0;\n}\n")]
    [InlineData("struct M { float2x2 v; };\nRWStructuredBuffer<float> o;\nfloat mul(M a, float2 v) { return mul(a.v, v).x; }\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main() { M m = {}; o[0] = mul(m, float2(1.0)); }\n")]
    [InlineData("[require(glsl)] struct B {}\n[require(glsl_spirv)] extension B {}\n")]
    [InlineData("[require(glsl)] [require(hlsl)] struct B {}\n[require(hlsl)] extension B {}\n")]
    [InlineData("[require(glsl)] struct B {}\nextension B { [require(hlsl)] static void f() {} }\n")]
    [InlineData("[require(glsl)] void f() {}\nvoid f(int x) {}\n[require(hlsl)] void g() { f(1); }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\n\nexport struct X : I { Texture2D.Handle t; float get() { return 1.0; } }\nexport struct Y : I { float v; float get() { return v; } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I f = createDynamicObject<I>(k, 0); o[1] = f.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\n\nexport struct X : I { static Texture2D t; float get() { return 1.0; } }\nexport struct Y : I { float v; float get() { return v; } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I f = createDynamicObject<I>(k, 0); o[1] = f.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\n\nstruct X : I { Texture2D t; float get() { return 1.0; } }\nexport struct Y : I { float v; float get() { return v; } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I f = createDynamicObject<I>(k, 0); o[1] = f.get();\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\nexport struct X : I { Texture2D t; float get() { return 1.0; } }\nexport struct Y : I { float get() { return 2.0; } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    if (false) { I f = createDynamicObject<I>(k, 0); o[1] = f.get(); }\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\nstruct A : I { float v; float get() { return v; } }\nI make(uint i) { return A(1.0); }\nfloat f(__ref I x) { return x.get(); }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\nstruct A : I { float v; float get() { return v; } }\nI make(uint i) { return A(1.0); }\nfloat f(inout I x) { return x.get(); }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    I v = make(id.x); o[1] = f(v);\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\nstruct A : I { float v; float get() { return v; } }\nI make(uint i) { return A(1.0); }\nfloat f<T : I>(__ref T x) { return x.get(); }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    A v = A(1.0); o[1] = f(v);\n    o[0] = 1.0;\n}\n")]
    [InlineData("interface I { float get(); }\nstruct A : I { float v; float get() { return v; } }\nI make(uint i) { return A(1.0); }\nstruct C { I s; property I v { get { return s; } set { s = newValue; } } }\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1.0;\n}\n")]
    [InlineData("int add(int x) { return x + 1; }\nint sub(int x) { return x - 1; }\nint apply(functype(int) -> int f, int x) { return f(x); }\nstatic const functype(int) -> int g = add;\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = apply(g, 1);\n    o[0] = 1.0;\n}\n")]
    [InlineData("int add(int x) { return x + 1; }\nint sub(int x) { return x - 1; }\nint apply(functype(int) -> int f, int x) { return f(x); }\n\nRWStructuredBuffer<float> o;\nuniform int k;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    functype(int) -> int f = add; o[1] = apply(f, 1);\n    o[0] = 1.0;\n}\n")]
    [InlineData("#version 450\nshared uint n[4];\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    atomicAdd(n[1], 1u); atomicAdd(ot.o, 1u);\n    ot.o = 1;\n}\n")]
    [InlineData("#version 450\nuint n;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    if (false) atomicAdd(n, 1u);\n    ot.o = 1;\n}\n")]
    [InlineData("RWStructuredBuffer<uint> o;\ngroupshared uint n;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID) {\n    InterlockedAdd(n, 1);\n    o[0] = 1;\n}\n")]
    [InlineData("RWStructuredBuffer<uint> o;\nvoid f(inout uint n) { InterlockedAdd(n, 1); }\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID) {\n    f(o[1]);\n    o[0] = 1;\n}\n")]
    [InlineData("#version 450\nwriteonly buffer B { uint d; uvec2 e; uint f[4]; } q;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    q.d = 1; q.d += 1; ot.o = q.d + 1u; uint a = q.e.x; ot.o = q.f[1];\n    ot.o = 1;\n}\n")]
    [InlineData("#version 450\nwriteonly buffer B { uint d; };\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    uint d = 1; ot.o = d;\n    ot.o = 1;\n}\n")]
    [InlineData("#version 450\nrestrict readonly buffer B { uint d; } q;\nbuffer Ot { uint o; float r; } ot;\nlayout(local_size_x = 1) in;\n[shader(\"compute\")] void main() {\n    ot.o = q.d;\n    ot.o = 1;\n}\n")]
    [InlineData("Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\n\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    v += (b ? b0 : b1)[0];\n    return v;\n}\n")]
    [InlineData("Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\n\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    v += (true ? t0 : t1).Sample(s0, uv);\n    return v;\n}\n")]
    [InlineData("Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\nTexture2D<float> pick(bool c) { return c ? t0 : t1; }\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    v += pick(true).Sample(s0, uv);\n    return v;\n}\n")]
    [InlineData("Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\n\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    v += b ? t0.Sample(s0, uv) : t1.Sample(s0, uv);\n    return v;\n}\n")]
    [InlineData("Texture2D<float> t0, t1;\nSamplerState s0, s1;\nStructuredBuffer<float> b0, b1;\n\n[shader(\"fragment\")]\nfloat main(bool b, float2 uv : TEXCOORD) : SV_Target {\n    float v = 0;\n    Texture2D<float> t = b ? t0 : t1; float unused = t.Sample(s0, uv);\n    return v;\n}\n")]
    [InlineData("[require(glsl)] [require(hlsl)] void f() {}\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1;\n}\n")]
    [InlineData("[require(glsl, fragment)] void f() {}\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1;\n}\n")]
    [InlineData("[require(glsl)] interface I { void f(); }\n[require(glsl)] struct S : I { void f() {} }\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1;\n}\n")]
    [InlineData("RaytracingAccelerationStructure t0, t1;\n[shader(\"fragment\")]\nfloat main(bool b) : SV_Target {\n    RayDesc r = { float3(0), 0, float3(1), 1 };\n    RayQuery<RAY_FLAG_NONE> q;\n    q.TraceRayInline(t0, 0, 0xff, r);\n    q.Proceed();\n    return q.CommittedRayT();\n}\n")]
    [InlineData("#language slang 2026\ndyn interface B{}\ndyn interface I : B\n{}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("#language slang 2026\ndyn interface I{ int f(); }\ninterface J : I\n{ }\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("#language slang 2026\ndyn interface I{}\nstruct S : I\n{\nTexture2D.Handle v;\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("#language slang 2025\ndyn interface I<T>\n{ int f(); }\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("#language slang 2025\ndyn interface I\n{\n[mutating]\nvoid f();\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("#language slang 2025\ndyn interface I{ int f(); }\nstruct S<T> : I\n{ int f(){return 1;} }\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("#language slang 2026\ndyn interface I{}\ninterface J:I{}\nstruct S:J\n{\nTexture2D v;\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("#language slang 2026\ndyn interface I{}\nstruct S : I\n{\nTuple<Texture2D,int> v;\n}\nRWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main() { ob[0]=0; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\nOpNop;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\nOpIAdd $$int %a $n $n;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%a : $$int = OpIAdd $n $n;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%a = OpIAdd $$int $n $n;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%a : $$int = OpIAdd %a $n;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%bar = OpTypeInt 32 0;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nint r = spirv_asm {\nresult : $$int = OpIAdd $n $n;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nint r = spirv_asm {\nOpIAdd $$int result $n $n;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nint r = spirv_asm {\n%a : $$int = OpIAdd $n $n;\nresult : $$int = OpCopyObject %a;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\nOpCapability Shader;\nOpExtension \"SPV_KHR_ray_query\";\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%s:$$float = OpExtInst glsl450 Sqrt $(1.0);\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%c = OpConstant $$int 2;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<float> buf; RWStructuredBuffer<int> ob;\n[shader(\"compute\")] [numthreads(1,1,1)] void main(uint3 d : SV_DispatchThreadID) { int i=d.x; int n=ob[i];\nspirv_asm {\n%a = OpUndef $$int;\n};\nob[0]=i; }\n")]
    [InlineData("RWStructuredBuffer<int> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main()\n{\n    float4 v = o[1];\n    spirv_asm\n    {\n        __truncate $$float2 %a $$float4 $v;\n        OpFAdd $$float2 %b %a %a;\n    };\n    o[0] = 1;\n}\n")]
    public async Task slangcが通す書き方に誤りを出さない(string code)
        => Assert.DoesNotContain(" error ", await AnalyzeAsync(code), StringComparison.Ordinal);

    [Theory]
    [InlineData("wgsl", true, "RWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = WaveActiveCountBits(true);\n    o[0] = 1;\n}\n")]
    [InlineData("spirv", false, "RWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = WaveActiveCountBits(true);\n    o[0] = 1;\n}\n")]
    [InlineData("metal", true, "[require(glsl)] void f() {}\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    f();\n    o[0] = 1;\n}\n")]
    [InlineData("hlsl", true, "RWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main()\n{\n    abort(\"a\");\n    o[0] = 1;\n}\n")]
    [InlineData("hlsl", false, "RWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main()\n{\n    abort();\n    o[0] = 1;\n}\n")]
    [InlineData("glsl", false, "[require(glsl)] void f() {}\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    f();\n    o[0] = 1;\n}\n")]
    [InlineData("spirv", true, "RWStructuredBuffer<uint> o;\nvoid f() { __target_switch { case hlsl: o[2] = 1; break; } }\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    f();\n    o[0] = 1;\n}\n")]
    [InlineData("hlsl", false, "RWStructuredBuffer<uint> o;\nvoid f() { __target_switch { case hlsl: o[2] = 1; break; } }\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    f();\n    o[0] = 1;\n}\n")]
    [InlineData("spirv", false, "RWStructuredBuffer<uint> o;\nvoid f() { __target_switch { case hlsl: o[2] = 1; break; default: o[2] = 2; break; } }\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    f();\n    o[0] = 1;\n}\n")]
    [InlineData("wgsl", false, "uint WaveActiveCountBits(bool b) { return 1; }\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    o[1] = WaveActiveCountBits(true);\n    o[0] = 1;\n}\n")]
    [InlineData("wgsl", true, "RWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    if (false) o[1] = WaveActiveCountBits(true);\n    o[0] = 1;\n}\n")]
    [InlineData("wgsl", false, "uint f() { return WaveActiveCountBits(true); }\nRWStructuredBuffer<uint> o;\n[shader(\"compute\")]\n[numthreads(1, 1, 1)]\nvoid main(uint3 id : SV_DispatchThreadID)\n{\n    \n    o[0] = 1;\n}\n")]
    public async Task コンパイル先で使用できない機能は設定ファイルのコンパイル先で判定する(string target, bool reported, string code)
    {
        File.WriteAllText(Path.Combine(_workDirectory, ".shaderlyn.yaml"), $"slang:\n  target: {target}\n");
        string path = Path.Combine(_workDirectory, "a.slang");
        File.WriteAllText(path, code);
        StringWriter output = new();
        await Program.RunAsync([path], BuiltInAnalyzers.All, output, new StringWriter());

        Assert.Equal(reported, output.ToString().Contains("error SG0380", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"invalid\")]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"thread\")]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[NodeMaxDispatchGrid(2,2,2)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"thread\")]\n[NodeDispatchGrid(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\",\"x\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(1)]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nDispatchNodeInputRecord<G> i,\n[MaxRecords(1)] [NodeID()] NodeOutput<R> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\n[AllowSparseNodes] NodeOutput<R> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n__generic<let N:int>\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\n[MaxRecords(N)] NodeOutput<R> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\nint K;\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\n[MaxRecords(K)] NodeOutput<R> o)\n{\n\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> v)\n{\nBarrier((BarrierMemoryTypeFlags)(0x01 | 0x80), BarrierSemanticFlags.GROUP_SYNC);\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> v)\n{\nBarrier((BarrierMemoryTypeFlags)0, BarrierSemanticFlags.GROUP_SYNC);\n}\n")]
    [InlineData(true, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> v)\n{\nBarrier((BarrierMemoryTypeFlags)v[0], BarrierSemanticFlags.GROUP_SYNC);\n}\n")]
    [InlineData(false, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(false, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"thread\")]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(false, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"Broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> o)\n{\n\n}\n")]
    [InlineData(false, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nDispatchNodeInputRecord<G> i,\n[MaxRecords(1)] [NodeArraySize(1)] [AllowSparseNodes] NodeOutputArray<R> o)\n{\n\n}\n")]
    [InlineData(false, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nDispatchNodeInputRecord<G> i,\n[MaxRecords(1)] [NodeID(\"X\",1)] NodeOutput<R> o)\n{\n\n}\n")]
    [InlineData(false, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\nstatic const int K=2;\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\n[MaxRecords(K)] NodeOutput<R> o)\n{\n\n}\n")]
    [InlineData(false, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> v)\n{\nBarrier(BarrierMemoryTypeFlags.UAV_MEMORY, BarrierSemanticFlags.GROUP_SYNC);\n}\n")]
    [InlineData(false, "import experimental.workgraph;\nstruct R{int v;}\nstruct G{uint3 g:SV_DispatchGrid;}\n[shader(\"node\")]\n[NodeLaunch(\"broadcasting\")]\n[NodeDispatchGrid(1,1,1)]\n[numthreads(1,1,1)]\nvoid main(\nRWBuffer<int> v)\n{\nBarrier((BarrierMemoryTypeFlags)1, (BarrierSemanticFlags)1);\n}\n")]
    public async Task ワークグラフの属性とBarrierの引数を検査する(bool reported, string code)
        => Assert.Equal(reported, (await AnalyzeWithConfigurationAsync("  experimental-features: true\n", code)).Contains("error SG0382", StringComparison.Ordinal));

    [Theory]
    [InlineData("2025", false, "")]
    [InlineData("2026", true, "")]
    [InlineData("202c", true, "")]
    [InlineData("latest", true, "")]
    [InlineData("2026", false, "#language slang 2025\n")]
    [InlineData("2025", true, "#language slang 2026\n")]
    public async Task 言語のバージョンはファイルの指令と設定ファイルの順に決める(string version, bool reported, string directive)
        => Assert.Equal(reported, (await AnalyzeWithConfigurationAsync($"  version: {version}\n", directive + "dyn interface I<T>\n{\n    int f();\n}\n")).Contains("error SG0381", StringComparison.Ordinal));

    private async Task<string> AnalyzeWithConfigurationAsync(string settings, string code)
    {
        File.WriteAllText(Path.Combine(_workDirectory, ".shaderlyn.yaml"), "slang:\n" + settings);
        string path = Path.Combine(_workDirectory, "a.slang");
        File.WriteAllText(path, code);
        StringWriter output = new();
        StringWriter error = new();
        await Program.RunAsync([path], BuiltInAnalyzers.All, output, error);
        Assert.True(error.ToString().Length == 0, error.ToString());
        return output.ToString();
    }
}
