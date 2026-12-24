namespace Shaderlyn.Tests;

/// <summary>配列の大きさ・初期化・継承・文の属性・数値リテラルの書き方 (HL0382〜HL0386) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class DeclarationFormTests
{
    private const string Declarations = """
        struct S{float a;float b;}; struct H{static const uint N=2;uint q;}; uint gu; const uint gc=3; static uint gs=3;
        static const uint K=3; static const uint K2=K+1; static const float FK=3; static const uint3 V=uint3(1,2,3);

        """;

    [Theory]
    [InlineData("float a[K2];", false, false)]
    [InlineData("float a[H::N];", false, false)]
    [InlineData("const uint L=K*2;float a[L];", false, false)]
    [InlineData("float a[(uint)2];", false, false)]
    [InlineData("float a[]={1,2};", false, false)]
    [InlineData("float a[i];", true, true)]
    [InlineData("float a[2][i];", true, true)]
    [InlineData("float a[gu];", true, true)]
    [InlineData("float a[gc];", true, true)]
    [InlineData("float a[gs];", true, true)]
    [InlineData("const uint L=i;float a[L];", true, true)]
    [InlineData("const uint L=2;{uint L=3;float a[L];}", true, true)]
    [InlineData("H h;float a[h.q];", true, true)]
    [InlineData("float a[K-4];", true, true)]
    [InlineData("float a[];", true, true)]
    [InlineData("float a[2][];", true, true)]
    [InlineData("float a[FK];", true, false)]
    [InlineData("float a[V.x];", true, false)]
    [InlineData("float a[abs(2)];", true, false)]
    [InlineData("float a[K==3?2:1];", false, true)]
    [InlineData("float a[K,2];", true, true)]
    [InlineData("float a[min(2,3)];", false, false)]
    [InlineData("float a[0];", false, true)]
    [InlineData("float a[65537];", false, true)]
    [InlineData("float a[256][257];", false, true)]
    public void 配列の大きさを検査する(string body, bool dxc, bool fxc) => Check("HL0382", Declarations, body, dxc, fxc);

    [Theory]
    [InlineData("struct A{float b[];};", true, true)]
    [InlineData("struct A{static const uint n=2;float a[n];};", false, false)]
    [InlineData("struct A{uint n;void f(){float a[n];}};", true, true)]
    [InlineData("void ff(uint n){float a[n];}", true, true)]
    [InlineData("void ff(float a[]){}", false, true)]
    [InlineData("typedef float T[];", false, true)]
    [InlineData("Texture2D t[];", false, true)]
    [InlineData("static const S s[]={{1,2},{3,4}};", false, false)]
    public void 宣言の場所ごとに省略を検査する(string declaration, bool dxc, bool fxc) => Check("HL0382", Declarations + declaration, "", dxc, fxc);

    [Fact]
    public void テンプレートの引数を使用した大きさは報告しない()
        => Assert.Equal(0, HlslFileAnalysis.Count("template<uint N> struct T{float a[N];};float4 main():SV_Target{T<2> t=(T<2>)0;return t.a[0];}", "ps", fxc: false, "HL0382"));

    [Theory]
    [InlineData("S s={i,2};", false, false)]
    [InlineData("S s={{1,2}};", false, false)]
    [InlineData("S s=(S)0;", false, false)]
    [InlineData("float v=float(1);", false, false)]
    [InlineData("S s=S(i,2);", true, true)]
    [InlineData("S s;s={1,2};", true, true)]
    [InlineData("S s=(S){1,2};", true, true)]
    [InlineData("float2 v=float2();", true, true)]
    [InlineData("float v[2]=float[2](1,2);", true, true)]
    [InlineData("float2 v(1,2);", true, true)]
    [InlineData("float v(i);", true, true)]
    [InlineData("float v(float x);", false, true)]
    [InlineData("float v{1};", false, true)]
    public void 初期化の書き方を検査する(string body, bool dxc, bool fxc) => Check("HL0383", Declarations, body, dxc, fxc);

    [Theory]
    [InlineData("S S1(float a){S s={a,a};return s;}S ff(){return S1(1);}", false, false)]
    [InlineData("float f0(float x);", false, false)]
    [InlineData("int state{blah=foo;};", false, false)]
    [InlineData("SamplerState sm{Filter=MIN_MAG_MIP_LINEAR;};", false, false)]
    [InlineData("static const float2 v(1,2);", true, true)]
    [InlineData("S ff(){return {1,2};}", true, true)]
    [InlineData("struct A{float a=1;};", true, true)]
    [InlineData("void ff(float2 a={1,2}){}", true, false)]
    public void 関数の外の初期化を検査する(string declaration, bool dxc, bool fxc) => Check("HL0383", Declarations + declaration, "", dxc, fxc);

    [Theory]
    [InlineData("struct A:S{};", false, false)]
    [InlineData("interface II{float f();};struct A:II{float f(){return 1;}};", false, false)]
    [InlineData("struct A:float3{};", true, true)]
    [InlineData("struct A:SamplerState{};", true, true)]
    [InlineData("struct A:void{};", true, true)]
    [InlineData("struct A:A{};", true, true)]
    [InlineData("interface II{float f();};struct A:II,S{float f(){return a;}};", false, false)]
    [InlineData("struct T{float c;};struct A:S,T{};", true, true)]
    [InlineData("interface II{float f();};interface IJ:II{};", true, true)]
    [InlineData("typedef S TS;struct A:TS{};", false, true)]
    public void 継承元の型を検査する(string declaration, bool dxc, bool fxc) => Check("HL0384", Declarations + declaration, "", dxc, fxc);

    [Theory]
    [InlineData("[unroll(2)]for(uint k=0;k<2;k++){}", false, false)]
    [InlineData("[loop][fastopt]for(uint k=0;k<2;k++){}", false, false)]
    [InlineData("[loop][unroll]for(uint k=0;k<2;k++){}", true, true)]
    [InlineData("[unroll][fastopt]while(i<2){i++;}", true, true)]
    [InlineData("[LOOP][Unroll]for(uint k=0;k<2;k++){}", true, false)]
    [InlineData("[loop][loop]for(uint k=0;k<2;k++){}", false, true)]
    [InlineData("[unroll(-1)]for(uint k=0;k<2;k++){}", true, true)]
    [InlineData("[unroll()]for(uint k=0;k<2;k++){}", false, true)]
    [InlineData("[unroll(i)]for(uint k=0;k<2;k++){}", false, true)]
    [InlineData("[unroll(2*2)]for(uint k=0;k<2;k++){}", false, false)]
    [InlineData("static const uint K=3;[unroll(K)]for(uint k=0;k<2;k++){}", false, false)]
    [InlineData("static const uint K=3;[unroll(K*2)]for(uint k=0;k<2;k++){}", true, false)]
    [InlineData("static const uint K=3;[unroll((K*2))]for(uint k=0;k<2;k++){}", false, false)]
    [InlineData("[branch][flatten]if(i>1){}", true, true)]
    [InlineData("[branch][call]if(i>1){}", false, false)]
    [InlineData("[branch][call]switch(i){case 1:break;}", false, true)]
    public void 文の属性を検査する(string body, bool dxc, bool fxc) => Check("HL0385", "", body, dxc, fxc);

    [Theory]
    [InlineData("\n#ifdef A\n[loop]\n#else\n[unroll]\n#endif\nfor(uint k=0;k<2;k++){}")]
    [InlineData("[unroll(DEFINED_BY_ENGINE*4)]for(uint k=0;k<2;k++){}")]
    public void 誤りか決められない属性は報告しない(string body) => Check("HL0385", "", body, false, false);

    [Theory]
    [InlineData("1.0f", false, false)]
    [InlineData("1.f", false, false)]
    [InlineData("1e+5h", false, false)]
    [InlineData("1ul", false, false)]
    [InlineData("0xFFu", false, false)]
    [InlineData("08.5", false, false)]
    [InlineData("4294967296u", false, false)]
    [InlineData("1f", true, true)]
    [InlineData("1.0lf", true, true)]
    [InlineData("1.0u", true, true)]
    [InlineData("1lL", true, true)]
    [InlineData("0xFFh", true, true)]
    [InlineData("09", true, true)]
    [InlineData("18446744073709551616", true, true)]
    [InlineData("4294967296", false, true)]
    [InlineData("1ull", false, true)]
    [InlineData("0b11", false, true)]
    [InlineData("0x1p3", false, true)]
    [InlineData("1.#INF", false, false)]
    [InlineData("1.#IND", true, false)]
    public void 数値リテラルを検査する(string literal, bool dxc, bool fxc) => Check("HL0386", "", $"float x={literal};", dxc, fxc);

    [Theory]
    [InlineData("II,S")]
    [InlineData("S,II")]
    public void インターフェイスと並べて継承した構造体のフィールドを参照できる(string parents)
    {
        string code = $"struct S{{float a;}};interface II{{float f();}};struct A:{parents}{{float f(){{return a;}}}};float4 main():SV_Target{{A q;q.a=1;return q.f();}}";

        foreach (string id in (string[])["CF0001", "CF0310", "HL0384"])
        {
            Assert.Equal(0, HlslFileAnalysis.Count(code, "ps", fxc: false, id));
        }
    }

    private static void Check(string id, string declarations, string body, bool dxc, bool fxc)
    {
        string code = $"{declarations}\nfloat4 main(uint i:I):SV_Target{{{body} return 0;}}";

        Assert.Equal(dxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: false, id));
        Assert.Equal(fxc ? 1 : 0, HlslFileAnalysis.Count(code, "ps", fxc: true, id));
    }
}
