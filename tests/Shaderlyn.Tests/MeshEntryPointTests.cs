namespace Shaderlyn.Tests;

/// <summary>メッシュ・増幅・ハルシェーダーの属性、仮引数、呼び出しの誤り (HL0369) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class MeshEntryPointTests
{
    private const string Triangle = "[numthreads(1,1,1)][outputtopology(\"triangle\")]";
    private const string Outputs = "uint i:SV_GroupIndex,out vertices V v[3],out indices uint3 t[1]";
    private const string Hull = "[domain(\"tri\")][partitioning(\"integer\")][outputtopology(\"triangle_cw\")][outputcontrolpoints(3)][patchconstantfunc(\"pf\")]";

    private const string Declarations = """
        struct V{float4 p:SV_Position;}; struct A{float4 d;}; struct B{float4 d[1025];}; struct P{float q:Q;}; struct L{linear float q:Q;};
        struct W{float4 p:SV_Position;float4 a[8]:A;}; struct T{float e[3]:SV_TessFactor;float i:SV_InsideTessFactor;};
        groupshared float4 g[1793]; groupshared float4 h[256]; groupshared uint c[8193];

        """;

    [Theory]
    [InlineData("[outputtopology(\"triangle\")]void main(" + Outputs + "){SetMeshOutputCounts(3,1);v[0]=(V)0;}", 1)]
    [InlineData("[numthreads(129,1,1)][outputtopology(\"triangle\")]void main(" + Outputs + "){SetMeshOutputCounts(3,1);v[0]=(V)0;}", 1)]
    [InlineData("[numthreads(128,1,1)][outputtopology(\"triangle\")]void main(" + Outputs + "){SetMeshOutputCounts(3,1);v[0]=(V)0;}", 0)]
    [InlineData("[numthreads(1,1,1)][outputtopology(\"line\")]void main(" + Outputs + "){SetMeshOutputCounts(3,1);v[0]=(V)0;}", 1)]
    [InlineData("[numthreads(1,1,1)][outputtopology(\"point\")]void main(out vertices V v[3],out indices uint t[1]){SetMeshOutputCounts(3,1);v[0]=(V)0;}", 1)]
    [InlineData(Triangle + "void main(out vertices V v[257],out indices uint3 t[1]){SetMeshOutputCounts(3,1);v[0]=(V)0;}", 1)]
    [InlineData(Triangle + "void main(out vertices W v[224],out indices uint3 t[1]){SetMeshOutputCounts(3,1);v[0]=(W)0;}", 0)]
    [InlineData(Triangle + "void main(out vertices W v[225],out indices uint3 t[1]){SetMeshOutputCounts(3,1);v[0]=(W)0;}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + ",out primitives P r[2]){SetMeshOutputCounts(3,1);v[0]=(V)0;r[0]=(P)0;}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + ",out primitives P r[1]){SetMeshOutputCounts(3,1);v[0]=(V)0;r[0]=(P)0;}", 0)]
    [InlineData(Triangle + "void main(" + Outputs + ",out primitives L r[1]){SetMeshOutputCounts(3,1);v[0]=(V)0;r[0]=(L)0;}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + ",in payload B b){SetMeshOutputCounts(3,1);v[0].p=b.d[0];}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + ",in payload B b){SetMeshOutputCounts(3,1);v[0]=(V)0;}", 0)]
    [InlineData(Triangle + "void main(" + Outputs + "){v[0]=(V)0;}", 1)]
    [InlineData("RWBuffer<float> o;" + Triangle + "void main(){o[0]=1;}", 0)]
    [InlineData(Triangle + "void main(" + Outputs + "){if(i>0)SetMeshOutputCounts(3,1);else SetMeshOutputCounts(0,0);v[0]=(V)0;}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + "){if(i>0)SetMeshOutputCounts(3,1);v[0]=(V)0;}", 1)]
    [InlineData("void f(){SetMeshOutputCounts(3,1);}" + Triangle + "void main(" + Outputs + "){f();v[0]=(V)0;}", 0)]
    [InlineData(Triangle + "void main(" + Outputs + "){if(i==0)return;SetMeshOutputCounts(3,1);v[0]=(V)0;}", 0)]
    [InlineData(Triangle + "void main(" + Outputs + "){if(i==0)v[0].p=1;SetMeshOutputCounts(3,1);}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + "){v[0].p=1;SetMeshOutputCounts(3,1);}", 0)]
    [InlineData(Triangle + "void main(" + Outputs + "){SetMeshOutputCounts(3,1);}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + "){SetMeshOutputCounts(3,1);v[0]=(V)0;v[1]=v[0];}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + "){SetMeshOutputCounts(3,1);v[0]=(V)0;t[0].x=1;}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + "){SetMeshOutputCounts(3,1);v[0]=(V)0;g[i]=1;}", 1)]
    [InlineData(Triangle + "void main(" + Outputs + "){SetMeshOutputCounts(3,1);v[0]=(V)0;h[i]=1;}", 0)]
    public void メッシュシェーダー(string code, int expected) => AssertReports(code, "ms", fxc: false, expected);

    [Theory]
    [InlineData("[numthreads(1,1,1)]void main(){A a=(A)0;DispatchMesh(1,1,1,a);}", 0)]
    [InlineData("[numthreads(1,1,1)]void main(){}", 1)]
    [InlineData("[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){A a=(A)0;if(i>0)return;DispatchMesh(1,1,1,a);}", 1)]
    [InlineData("[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){A a=(A)0;if(i>0)DispatchMesh(1,1,1,a);}", 1)]
    [InlineData("groupshared B b;[numthreads(1,1,1)]void main(){DispatchMesh(1,1,1,b);}", 1)]
    [InlineData("[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){A a=(A)0;g[i]=1;DispatchMesh(1,1,1,a);}", 0)]
    public void 増幅シェーダー(string code, int expected) => AssertReports(code, "as", fxc: false, expected);

    [Theory]
    [InlineData("[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){g[i]=1;}", 0)]
    [InlineData("[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){g[i]=1;h[i]=1;}", 1)]
    [InlineData("void f(uint i){h[i].x=1;}[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){g[i]=1;f(i);}", 1)]
    [InlineData("[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){g[i]=1;float4 q=h[i];}", 0)]
    [InlineData("[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){InterlockedAdd(c[i],1);}", 1)]
    [InlineData("[numthreads(1,1,1)]void main(uint i:SV_GroupIndex){if(false)c[i]=1;}", 0)]
    public void groupshared_の大きさの合計(string code, int expected)
    {
        AssertReports(code, "cs", fxc: false, expected);
        AssertReports(code, "cs", fxc: true, 0);
    }

    [Theory]
    [InlineData("InputPatch<V,3> p", "InputPatch<V,3> p", 0, 0)]
    [InlineData("InputPatch<V,4> p", "InputPatch<V,3> p", 1, 1)]
    [InlineData("OutputPatch<V,4> p", "InputPatch<V,3> p", 1, 1)]
    [InlineData("OutputPatch<V,3> p", "InputPatch<V,3> p", 0, 0)]
    [InlineData("", "InputPatch<V,33> p", 1, 1)]
    [InlineData("", "InputPatch<V,3> p,InputPatch<V,3> q", 1, 1)]
    [InlineData("", "inout InputPatch<V,3> p", 1, 1)]
    public void ハルシェーダーのパッチ(string patch, string parameters, int dxc, int fxc)
    {
        string code = $"T pf({patch}){{return (T)0;}}{Hull}V main({parameters},uint k:SV_OutputControlPointID){{return (V)0;}}";
        AssertReports(code, "hs", fxc: false, dxc);
        AssertReports(code, "hs", fxc: true, fxc);
    }

    [Fact]
    public void パッチ定数関数の呼び出しは_DXC_だけが誤りにする()
    {
        string code = $"T pf(){{return (T)0;}}{Hull}V main(InputPatch<V,3> p,uint k:SV_OutputControlPointID){{T t=pf();V v=p[k];v.p.x+=t.i;return v;}}";
        AssertReports(code, "hs", fxc: false, 1);
        AssertReports(code, "hs", fxc: true, 0);
    }

    [Theory]
    [InlineData("float a:A;float b:A;", "float a:A;", 1)]
    [InlineData("float a:A;", "float a:A;", 0)]
    [InlineData("float a:A;", "float a:B;float b:B;", 1)]
    public void 頂点とプリミティブの出力のセマンティクスの重複は_別々に検査する(string vertex, string primitive, int expected)
    {
        string code = $"struct X{{float4 p:SV_Position;{vertex}}};struct Y{{{primitive}}};{Triangle}"
                      + "void main(out vertices X v[3],out indices uint3 t[1],out primitives Y r[1]){SetMeshOutputCounts(3,1);v[0]=(X)0;r[0]=(Y)0;}";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ms", fxc: false, "HL0210"));
    }

    private static void AssertReports(string code, string stage, bool fxc, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(Declarations + code, stage, fxc, "HL0369"));
}
