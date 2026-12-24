using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Tests;

/// <summary>エントリポイントのセマンティクスの付け忘れ (HL0368) と、属性・仮引数の誤り (HL0369) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class EntryPointInterfaceTests
{
    [Theory]
    [InlineData("HitObject::MakeNop();", 1)]
    [InlineData("MaybeReorderThread(1,1);", 1)]
    [InlineData("dx::HitObject h=dx::HitObject::MakeNop();dx::MaybeReorderThread(1,1);", 0)]
    [InlineData("using namespace dx;MaybeReorderThread(1,1);", 0)]
    public void dx_名前空間の名前には修飾が必要(string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"[shader(\"raygeneration\")]void main(){{{body}}}", "lib", fxc: false, "CF0310"));

    [Fact]
    public void 空の型引数を解析できる()
        => Assert.Equal(0, HlslFileAnalysis.Count("ByteAddressBuffer b;float4 main():SV_Target{return b.Load<>(0);}", "ps_6_6", fxc: false, "CF0001"));

    [Theory]
    [InlineData("cs_6_6", "[WaveSize(4)][numthreads(1,1,1)]void main(){}", 0)]
    [InlineData("cs_6_8", "[WaveSize(4,8,8)][numthreads(1,1,1)]void main(){}", 0)]
    [InlineData("cs_6_6", "static const uint K=4;[WaveSize(K)][numthreads(1,1,1)]void main(){}", 0)]
    [InlineData("cs_6_5", "[WaveSize(4)][numthreads(1,1,1)]void main(){}", 1)]
    [InlineData("cs_6_6", "[WaveSize(4,8)][numthreads(1,1,1)]void main(){}", 1)]
    [InlineData("cs_6_6", "[WaveSize(3)][numthreads(1,1,1)]void main(){}", 1)]
    [InlineData("cs_6_8", "[WaveSize(8,4)][numthreads(1,1,1)]void main(){}", 1)]
    [InlineData("cs_6_8", "[WaveSize(4,8,16)][numthreads(1,1,1)]void main(){}", 1)]
    [InlineData("cs_6_8", "[WaveSize][numthreads(1,1,1)]void main(){}", 1)]
    [InlineData("ps_6_6", "[WaveSize(4)]float h(){return 1;}float4 main():SV_Target{return h();}", 0)]
    [InlineData("lib_6_8", "[shader(\"compute\")][WaveSize(4)][numthreads(1,1,1)]void m(){}", 0)]
    [InlineData("lib_6_8", "[shader(\"pixel\")][WaveSize(4)]float4 m():SV_Target{return 0;}", 1)]
    [InlineData("ps_6_0", "[earlydepthstencil]float4 main():SV_Target{return 0;}", 0)]
    [InlineData("ps_6_0", "[earlydepthstencil(1)]float4 main():SV_Target{return 0;}", 1)]
    [InlineData("ps_6_0", "[numthreads(1,1,1)]float4 main():SV_Target{return 0;}", 1)]
    [InlineData("ps_6_0", "[partitioning(\"integer\")]float4 main():SV_Target{return 0;}", 0)]
    [InlineData("ps_5_0", "[numthreads(1,1,1)]float4 main():SV_Target{return 0;}", 0)]
    [InlineData("ps_5_0", "[earlydepthstencil][earlydepthstencil]float4 main():SV_Target{return 0;}", 1)]
    [InlineData("cs_6_0", "[NumThreads(1,1,1)]void main(){}", 0)]
    [InlineData("cs_5_0", "[NumThreads(1,1,1)]void main(){}", 1)]
    [InlineData("cs_5_0", "[NUMTHREADS(1,1,1)][numthreads(1,1,1)]void main(){}", 0)]
    [InlineData("cs_5_0", "[numthreads(1.0,1,1)]void main(){}", 1)]
    [InlineData("lib_6_8", "[shader(\"vertex\")][earlydepthstencil]float4 m():SV_Position{return 0;}", 1)]
    public void 属性の引数とステージを検査する(string target, string code, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(code, target, fxc: target.EndsWith("5_0", StringComparison.Ordinal), "HL0369"));

    private const string Declarations = """
        struct V{float4 p:SV_Position;float2 u:TEXCOORD0;}; struct N{float4 p:SV_Position;float2 u;}; struct NO{float4 p;float2 u;}; struct NN{ V v; float z; }; struct T{float e[3]:SV_TessFactor;float i:SV_InsideTessFactor;}; T pf(){T t=(T)0;return t;}
        T pfp(InputPatch<V,3> i){T t=(T)0;return t;}
        T pfn(float x){T t=(T)0;return t;}
        struct Tn{float e[3];float i;}; Tn pfs(){Tn t=(Tn)0;return t;}

        """;

    public static TheoryData<string, string, string, bool, bool> Errors => new()
    {
        { "HL0368", "ps", "float4 main(){return 1;}", true, true },
        { "HL0368", "ps", "void main(out float4 c){c=1;}", true, true },
        { "HL0368", "ps", "NO main(){return (NO)0;}", true, true },
        { "HL0368", "ps", "float4 main(float2 uv):SV_Target{return 1;}", true, true },
        { "HL0368", "ps", "float4 main(N n):SV_Target{return n.u.x;}", true, true },
        { "HL0368", "vs", "N main(){return (N)0;}", true, true },
        { "HL0368", "vs", "NN main(){return (NN)0;}", true, true },
        { "HL0368", "vs", "float4 main(float4 p):SV_Position{return p;}", true, true },
        { "HL0368", "cs", "[numthreads(1,1,1)]void main(uint3 i){}", true, true },
        { "HL0368", "gs", "[maxvertexcount(3)]void main(triangle V i[3],inout TriangleStream<N> s){}", true, false },
        { "HL0368", "gs", "[maxvertexcount(3)]void main(triangle N i[3],inout TriangleStream<V> s){}", true, true },
        { "HL0368", "gs", "[maxvertexcount(3)]void main(triangle V i[3],uint p,inout TriangleStream<V> s){}", true, true },
        { "HL0368", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pfs\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0368", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pfn\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0368", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<N,3> i,uint k:SV_OutputControlPointID){return (V)0;}", true, true },
        { "HL0368", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]N main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return (N)0;}", true, true },
        { "HL0368", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k){return (V)0;}", true, true },
        { "HL0368", "ds", "[domain(\"tri\")]V main(T t,float3 b:SV_DomainLocation,const OutputPatch<N,3> p){return (V)0;}", true, true },
        { "HL0368", "ds", "[domain(\"tri\")]V main(Tn t,float3 b:SV_DomainLocation,const OutputPatch<V,3> p){return p[0];}", true, true },
        { "HL0368", "vs", "void main(inout N n){}", true, true },
        { "HL0368", "ps", "float4 main(float2 u:TEXCOORD):SV_Target;\nfloat4 main(float2 u){return 1;}", true, true },
        { "HL0369", "cs", "void main(){}", true, true },
        { "HL0369", "cs", "[numthreads(1,1,1)]float main():X{return 1;}", true, true },
        { "HL0369", "cs", "[numthreads(1,1,1)]void main(out float a:X){a=1;}", true, true },
        { "HL0369", "cs", "[numthreads(1,1,1)]void main(out uint3 v:SV_DispatchThreadID){v=0;}", false, true },
        { "HL0369", "cs", "[numthreads(1,1,1)]V main(){return (V)0;}", false, true },
        { "HL0369", "cs", "[numthreads(1,1,1)]void main(uint v:X){}", true, true },
        { "HL0369", "cs", "[numthreads(0,1,1)]void main(){}", true, true },
        { "HL0369", "cs", "[numthreads(8,8)]void main(){}", true, true },
        { "HL0369", "cs", "[numthreads(64,64,1)]void main(){}", true, true },
        { "HL0369", "cs", "[numthreads(1,1,65)]void main(){}", true, true },
        { "HL0369", "cs", "[numthreads(-1,1,1)]void main(){}", true, true },
        { "HL0369", "gs", "void main(triangle V i[3],inout TriangleStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(V i[3],inout TriangleStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(inout TriangleStream<V> s){}", false, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(uint p:SV_PrimitiveID,inout PointStream<V> s){}", false, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(float4 i[1]:X,inout PointStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(triangle V i[3],TriangleStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(triangle V i[3],out TriangleStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(triangle V i[2],inout TriangleStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(point V i[2],inout PointStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(point V i,inout PointStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(triangleadj V i[3],inout TriangleStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(0)]void main(point V i[1],inout PointStream<V> s){}", false, true },
        { "HL0369", "gs", "[maxvertexcount(171)]void main(point V i[1],inout PointStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(line V i[2],lineadj V j[4],inout PointStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(line V i[2],V j[2],inout PointStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(point V i[1],uint q:X,inout PointStream<V> s){}", true, true },
        { "HL0369", "gs", "struct P{uint p:SV_PrimitiveID;}; [maxvertexcount(3)]void main(point V i[1],P p,inout PointStream<V> s){}", false, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(point V i[1],inout PointStream<V> s,inout LineStream<V> t){}", true, false },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(point V i[1]){}", true, false },
        { "HL0369", "gs", "[maxvertexcount(3)]float4 main(point V i[1],inout PointStream<V> s):SV_Position{return 0;}", true, true },
        { "HL0369", "vs", "void main():X{}", false, true },
        { "HL0369", "ps", "[shader(\"vertex\")]void main(){}", true, false },
        { "HL0369", "ps", "void f(LineStream<V> s){} void main(){}", true, false },
        { "HL0369", "ps", "float4 main(uint a:SV_Coverage,uint b:SV_InnerCoverage):SV_Target{return 0;}", true, true },
        { "HL0369", "ps", "void main():SV_Target{}", false, true },
        { "HL0369", "ps", "void main():X{}", true, true },
        { "HL0369", "ps", "void f():X{} void main(){}", false, true },
        { "HL0369", "gs", "[maxvertexcount(1025)]void main(point V i[1],inout PointStream<V> s){}", true, true },
        { "HL0369", "gs", "[maxvertexcount(3)]void main(point V i[1],inout PointStream<V> s,out float q:X){q=1;}", true, true },
        { "HL0369", "hs", "[partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"nope\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"foo\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][partitioning(\"foo\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"line\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(33)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}", true, true },
        { "HL0369", "ds", "V main(T t,float3 b:SV_DomainLocation,const OutputPatch<V,3> p){return p[0];}", true, true },
        { "HL0369", "ds", "[domain(\"TRI\")]V main(T t,float3 b:SV_DomainLocation,const OutputPatch<V,3> p){return p[0];}", true, true },
        { "HL0369", "ps", "float4 main(SamplerState t):SV_Target{return 0;}", true, false },
        { "HL0369", "ps", "float4 main(Texture2D t:register(t0)):SV_Target{return t.Load(0);}", true, false },
    };

    public static TheoryData<string, string> Valid => new()
    {
        { "ps", "void main(){}" },
        { "vs", "float4 main(float4 p:P):TEXCOORD0{return p;}" },
        { "vs", "NO main():TEXCOORD{return (NO)0;}" },
        { "ps", "struct Q{static const float z=1; float4 c:SV_Target;}; Q main(){return (Q)0;}" },
        { "ps", "struct Q{}; float4 main(Q q):SV_Target{return 0;}" },
        { "ps", "float4 main(float2 u[2]:TEXCOORD):SV_Target{return 0;}" },
        { "cs", "struct E{};[numthreads(1,1,1)]E main(){return (E)0;}" },
        { "gs", "[maxvertexcount(170)]void main(point V i[1],inout PointStream<V> s){}" },
        { "gs", "[maxvertexcount(3)]void main(line V i[2],line V j[2],uint p:SV_PrimitiveID,inout PointStream<V> s){}" },
        { "gs", "[maxvertexcount(3)]void main(point V i[1],inout PointStream<V> s,inout PointStream<V> t){}" },
        { "gs", "[maxvertexcount(3)]void main(InputPatch<V,2> i,inout PointStream<V> s){}" },
        { "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}" },
        { "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_ccw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}" },
        { "hs", "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pfp\")]V main(InputPatch<V,3> i,uint k:SV_OutputControlPointID){return i[k];}" },
        { "ds", "[domain(\"tri\")]V main(T t,float3 b:SV_DomainLocation,const OutputPatch<V,3> p){return p[0];}" },
        { "cs", "#ifdef Q\n[numthreads(8,8,1)]\n#else\n[numthreads(4,4,1)]\n#endif\nvoid main(){}" },
        { "cs", "static const int G=8;\n[numthreads(G,G*2,1)]void main(){}" },
        { "cs", "[numthreads(0x8,8u,1)]void main(){}" },
        { "cs", "[numthreads(8,8,1)]void main();\nvoid main(){}" },
    };

    /// <summary>コンパイラが誤りにするエントリポイントを、誤りにするコンパイラの場合だけ報告する。</summary>
    [Theory]
    [MemberData(nameof(Errors))]
    public void 誤ったエントリポイントを報告する(string id, string stage, string code, bool dxc, bool fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(Declarations + code, stage, fxc: false, id) > 0);
        Assert.Equal(fxc, HlslFileAnalysis.Count(Declarations + code, stage, fxc: true, id) > 0);
    }

    /// <summary>レイトレーシングのエントリポイントと、エクスポートする関数の仮引数を検査する (DXC)。</summary>
    [Theory]
    [InlineData("[shader(\"miss\")] void f() { }", true)]
    [InlineData("[shader(\"miss\")] void f(P p) { }", true)]
    [InlineData("[shader(\"miss\")] void f(inout float4 p) { }", true)]
    [InlineData("[shader(\"miss\")] float f(inout P p) { return 1; }", true)]
    [InlineData("[shader(\"anyhit\")] void f(inout P p) { }", true)]
    [InlineData("[shader(\"closesthit\")] void f(inout P p, inout A a) { }", true)]
    [InlineData("[shader(\"closesthit\")] void f(inout P p, float2 a) { }", true)]
    [InlineData("[shader(\"callable\")] void f(inout R p) { }", true)]
    [InlineData("[shader(\"raygeneration\")] void f(inout P p) { }", true)]
    [InlineData("[shader(\"miss\")] void f(inout P p) { }", false)]
    [InlineData("[shader(\"miss\")] void f(in out P p) { }", false)]
    [InlineData("[shader(\"closesthit\")] void f(inout P p, in A a) { }", false)]
    [InlineData("[shader(\"anyhit\")] void f(inout P p, BuiltInTriangleIntersectionAttributes a) { }", false)]
    [InlineData("[shader(\"raygeneration\")] void f() { }", false)]
    [InlineData("[shader(\"raygeneration\")] void f(void) { }", false)]
    [InlineData("export void f(Texture2D t) { }", true)]
    [InlineData("export float f(R r) { return 0; }", true)]
    [InlineData("export void f(Texture2D t);", false)]
    [InlineData("void f(Texture2D t) { }", false)]
    public void ライブラリの関数の仮引数を検査する(string code, bool expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count("struct P { float a; }; struct A { float2 b; }; struct R { Texture2D t; }; " + code, "lib", fxc: false, "HL0369") > 0);

    /// <summary>値を持つシンボルで書いた属性と配列の大きさを、値の構成ごとに検査する (既定の値は正しい)。</summary>
    [Theory]
    [InlineData("cs", "[numthreads(512, COUNT, 1)] void main() { }")]
    [InlineData("gs", "[maxvertexcount(3)] void main(line V i[COUNT], inout TriangleStream<V> s) { }")]
    public void 値の構成ごとに属性と配列の大きさを検査する(string stage, string code)
    {
        string source = "#ifndef COUNT\n#define COUNT 2\n#endif\n" + Declarations + code;

        Assert.Contains(
            HlslFileAnalysis.Analyze(source, stage, fxc: false, VariantSpace.ForValues("COUNT", [2, 4])),
            d => d.Id == "HL0369" && d.GetMessage().Contains("COUNT == 4", StringComparison.Ordinal));
        Assert.DoesNotContain(HlslFileAnalysis.Analyze(source, stage, fxc: false, VariantSpace.ForValues("COUNT", [1, 2])), d => d.Id == "HL0369" && stage == "cs");
    }

    [Theory]
    [MemberData(nameof(Valid))]
    public void 正しいエントリポイントは報告しない(string stage, string code)
    {
        foreach (bool fxc in new[] { false, true })
        {
            Assert.DoesNotContain(HlslFileAnalysis.Analyze(Declarations + code, stage, fxc), d => d.Id is "HL0368" or "HL0369");
        }
    }
}
