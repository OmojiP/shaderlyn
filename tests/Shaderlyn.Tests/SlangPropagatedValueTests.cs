using Shaderlyn.Cli;

namespace Shaderlyn.Tests;

/// <summary>Slang の、ループの最初の値・ベクトルの成分・型引数・プロパティ・メソッドをたどって判定する検査の検証。</summary>
/// <remarks>報告する例と報告しない例は、slangc 2026.19 の結果で確認した。</remarks>
public sealed class SlangPropagatedValueTests : IDisposable
{
    private readonly string _workDirectory = Path.Combine(Path.GetTempPath(), $"shaderlyn-slang-propagated-{Guid.NewGuid():N}");

    public SlangPropagatedValueTests() => Directory.CreateDirectory(_workDirectory);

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

    [Theory]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int v;property int p{get{return v;}}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;a.v=int(id.x);oi[0]=a.p;\n}\n")]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nextension int{int f(){return this+1;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int z=id.x;oi[0]=z.f();\n}\n")]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nint p(int k){__target_switch{case hlsl:return 1;case spirv:return 2;default:return 0;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=p(int(id.x));\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstatic const int2 Z=int2(1,0);\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=7/Z.x;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n [ForceUnroll]for(int i=1;i<3;i++)oi[i]=7/i;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct S{int a;}\nstatic const S Z={0};\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=7/Z.a;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstatic const int3 Z=0;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=7/Z.y;\n}\n")]
    [InlineData("SG0373", true, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int f(){Optional<int> v=none;return v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;oi[0]=a.f();\n}\n")]
    [InlineData("SG0373", true, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nnamespace N{int f(){Optional<int> v=none;return v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=N::f();\n}\n")]
    [InlineData("SG0373", true, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nint f(){Optional<int> v=none;return v.value;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=f();\n}\n")]
    [InlineData("SG0373", true, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{static int f(){Optional<int> v=none;return v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=A.f();\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int f(){Optional<int> v=none;int k=v.value;return 1;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;oi[0]=a.f();\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int f(){Optional<int> v=3;return v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;oi[0]=a.f();\n}\n")]
    [InlineData("SG0373", true, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n Optional<int> v=none;for(int i=0;i<3;i++)oi[i]=v.value;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid g<T>(T v){static_assert(sizeof(T)>4,\"x\");}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n g(float2(1));oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid g<T>(){static_assert(sizeof(T)==8,\"x\");}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n g<int64_t>();oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid g<T:IArithmetic>(T v){static_assert(T is float,\"x\");}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n g(1.0);oi[0]=1;\n}\n")]
    [InlineData("CF0001", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n let x=2;let y=3.0;oi[0]=x;\n}\n")]
    [InlineData("CF0001", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nTuple<int,float> h(){return makeTuple(1,2.0);}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n let k=h();oi[0]=k._0;\n}\n")]
    [InlineData("CF0001", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nTuple<int,float> h(){return makeTuple(1,2.0);}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int k=h()._0;oi[0]=k;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=-1;i<3;i++)oi[i]=7/i;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++)if(i!=0)oi[i]=7/i;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++)oi[i]=i==0?1:7/i;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++)oi[i]=7/(i+1);\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=3;i>=0;i--)oi[i]=7/i;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<0;i++)oi[i]=7/i;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nint g(int k){return 7/k;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++)oi[i]=g(i);\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2 n=int2(1,0);n.y=2;oi[0]=7/n.y;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2 n=int2(1,0);n=int2(id.xy);oi[0]=7/n.y;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2 n=0;oi[0]=7/n.x;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2 n;n.x=0;n.y=1;oi[0]=7/n.x;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct S{int a;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n S s={0};oi[0]=7/s.a;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2 n=int2(1,0);if(id.x>0)n.y=1;oi[0]=7/n.y;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int k=0;k=1;oi[0]=7/k;\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int f(){Optional<int> v=none;return v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;int q=a.f();oi[0]=1;\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int f(){Optional<int> v=none;return v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=1;\n}\n")]
    [InlineData("SG0373", true, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{void f(){Optional<int> v=none;oi[0]=v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;a.f();\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nint f(){Optional<int> v=none;int q=v.value;return 1;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=f();\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int f(){Optional<int> v=none;if(v.hasValue)return v.value;return 0;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;oi[0]=a.f();\n}\n")]
    [InlineData("SG0373", true, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A<T>{int f(){Optional<int> v=none;return v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A<int> a;oi[0]=a.f();\n}\n")]
    [InlineData("CF0001", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n const int x=2,y=3;oi[0]=x+y;\n}\n")]
    [InlineData("CF0001", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n let t=makeTuple(1,2);oi[0]=t._0;\n}\n")]
    [InlineData("CF0001", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n let x=max(1,2);oi[0]=x;\n}\n")]
    [InlineData("SG0392", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nTuple<int,int> h(){return makeTuple(1,2);}\nstruct S{int a;__init(Tuple<int,int> t){a=t._0;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n S s=S(h());oi[0]=s.a;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int k=0;while(k<n){k+=2;oi[k]=9/k;}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int k=0;if(n>0)k=2;oi[0]=9/k;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int k=0;k=n;oi[0]=9/k;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int k=0;for(int i=0;i<3;i++){if(i==0)continue;oi[i]=9/i;}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++){if(i<1)continue;oi[i]=9/i;}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++)oi[i]=9/max(i,1);\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++)oi[i]=9/(i+1);\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid z(inout int k){k=3;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int k=0;z(k);oi[0]=9/k;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int k=0;do{k++;oi[k]=9/k;}while(k<n);\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++)oi[i]=int(9.0/i);\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=2;i>=0;i--)oi[i]=9/i;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2 k=int2(0,1);for(int i=0;i<3;i++){oi[i]=9/k.x;k.x=n;}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++){int k=i;k=k+1;oi[i]=9/k;}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++){int k=i;if(k==0)k=1;oi[i]=9/k;}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++){switch(i){case 0:break;default:oi[i]=9/i;break;}}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++){bool ok=i!=0;if(ok)oi[i]=9/i;}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<3;i++){int r=i==0?1:i;oi[i]=9/r;}\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n float2 v=float2(0,1);for(int i=0;i<3;i++)oi[i]=9/(i|1);\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<n&&i>0;i++)oi[i]=9/i;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0,j=1;i<n;i++,j++)oi[i]=9/j;\n}\n")]
    [InlineData("SG0387", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nuniform int n;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n for(int i=0;i<n;i++){oi[i]=(i>0&&9/i>2)?1:0;}\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstatic const float2 Z={1,2};\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n static_assert(Z.x/Z.y>0,\"x\");oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstatic const int2 Z={1,2};\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n static_assert(Z.x==1,\"x\");oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int a[3]={1,0,2};a[1]=2;oi[0]=9/a[1];\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2 Z=int2(1,0);Z=int2(2,3);oi[0]=9/Z.y;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid z(inout int2 k){k=3;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2 Z=int2(1,0);z(Z);oi[0]=9/Z.y;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2x2 Z={1,0,2,3};oi[0]=9/Z[1].x;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n int2x2 Z={1,0,2,3};oi[0]=9/Z[1][0];\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid g<T>(T v){static_assert(T is float,\"x\");}\nvoid h<U>(U v){g(v);}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n h(1.0);oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct B<T>{T v;void g(){static_assert(sizeof(T)==4,\"x\");}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n B<float> b;b.v=1;b.g();oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid g<T>(T v){static_assert(sizeof(T)==4,\"x\");}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n g(true);oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid g<T>(T v){static_assert(sizeof(T)==2,\"x\");}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n half h=1;g(h);oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid g<T>(T v){if(T is float){static_assert(T is float,\"x\");}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n g(1);oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\ntypealias F=float;\nvoid g<T>(T v){static_assert(T is F,\"x\");}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n g(1.0);oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nvoid g<T>(T v){static_assert(T is float,\"x\");}\nvoid g(int v){}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n g(1);oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct S{int3 a;float b;}\nvoid g<T>(T v){static_assert(sizeof(T)==16,\"x\");}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n S s={1,2};g(s);oi[0]=1;\n}\n")]
    [InlineData("SG0388", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct M<let N:int>{int z;__init(int k){static_assert(N>2,\"x\");z=k;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n M<3> m=M<3>(4);oi[0]=m.z;\n}\n")]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int v;property int p{get{return v;}set{v=newValue;}}\nproperty int q{get{return p;}set{p=newValue;}}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;a.v=1;a.q=int(id.x);oi[0]=a.q;\n}\n")]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int v;__subscript(int i)->int{get{return v+i;}}}\nstruct B{A a;__subscript(int i)->int{get{return a[i];}}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n B b;b.a.v=1;oi[0]=b[int(id.x)];\n}\n")]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int v;}\nA operator+(A a,A b){A r;r.v=a.v+b.v;return r;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;a.v=1;oi[0]=(a+a).v;\n}\n")]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int v;}\nstruct B{A a;}\nA operator+(A a,A b){A r;r.v=a.v+b.v;return r;}\nB operator+(B a,B b){B r;r.a=a.a+b.a;return r;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n B a;a.a.v=1;oi[0]=(a+a).a.v;\n}\n")]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int v;int f(){int v=0;if(v>0)return f();return 1;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;a.v=1;oi[0]=a.f();\n}\n")]
    [InlineData("SG0371", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nextension float3{float s(){return this.x+this.y;}\nfloat t(){return s()*2;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n float3 z=id;o[0]=z.t();\n}\n")]
    [InlineData("SG0392", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n Tuple<int,float> t={1,2.0};oi[0]=t._0;\n}\n")]
    [InlineData("SG0392", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nint z<T,U>(Tuple<T,U> t){return 1;}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=z(makeTuple(1,2));\n}\n")]
    [InlineData("SG0392", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n Tuple<uint,float> t=makeTuple(1u,2.0f);oi[0]=int(t._0);\n}\n")]
    [InlineData("SG0392", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\ntypealias P=Tuple<int,int>;\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n P p=makeTuple(1,2);oi[0]=p._1;\n}\n")]
    [InlineData("SG0392", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n let p=makeTuple(makeTuple(1,2),3);oi[0]=p._1;\n}\n")]
    [InlineData("SG0392", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\n\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n Tuple<Tuple<int,int>,int> p=makeTuple(makeTuple(1,2),3);oi[0]=p._1;\n}\n")]
    [InlineData("SG0392", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct S{int a;}\nTuple<S,int> h(){S s={1};return makeTuple(s,1);}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=h()._1;\n}\n")]
    [InlineData("SG0373", true, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int k(){Optional<int> v=none;return v.value;}int f(){return k();}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;oi[0]=a.f();\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int k(){Optional<int> v=none;return v.value;}int f(){int q=k();return 2;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;oi[0]=a.f();\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int k(){Optional<int> v=none;return v.value;}int f(){return k();}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n oi[0]=1;\n}\n")]
    [InlineData("SG0373", false, "RWStructuredBuffer<float> o;\nRWStructuredBuffer<int> oi;\nstruct A{int k(int z){Optional<int> v=none;if(z>1)v=z;return v.value;}}\n[shader(\"compute\")][numthreads(1,1,1)]\nvoid main(uint3 id:SV_DispatchThreadID)\n{\n A a;oi[0]=a.k(int(id.x));\n}\n")]
    public async Task slangcと同じ条件で報告する(string id, bool reported, string code)
    {
        string path = Path.Combine(_workDirectory, "a.slang");
        File.WriteAllText(path, code);
        StringWriter output = new();
        StringWriter error = new();
        await Program.RunAsync([path, "--no-config"], BuiltInAnalyzers.All, output, error);
        Assert.True(error.ToString().Length == 0, error.ToString());
        Assert.Equal(reported, output.ToString().Contains($"error {id}", StringComparison.Ordinal));
    }
}
