namespace Shaderlyn.Tests;

/// <summary>関数の属性の引数と場所 (HL0403)、ノードのレコードと出力のメンバー (HL0404) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class FunctionAttributeTests
{
    private const string Main = " [numthreads(8, 8, 1)] void main() { }";
    private const string Vertex = "struct V { float4 p : SV_Position; }; ";
    private const string Geometry = " void main(point V i[1], inout PointStream<V> s) { s.Append(i[0]); }";
    private const string Record = "struct R { uint a; }; ";
    private const string SharedRecord = "struct [NodeTrackRWInputSharing] R { uint a; }; ";
    private const string Thread = "[Shader(\"node\")] [NodeLaunch(\"thread\")] ";
    private const string Broadcasting = "[Shader(\"node\")] [NodeLaunch(\"broadcasting\")] [NodeDispatchGrid(1, 1, 1)] [numthreads(1, 1, 1)] ";

    [Theory]
    [InlineData("cs", "[numthreads(\"8\", 8, 1)] void main() { }", true)]
    [InlineData("cs", "static const int N = 8; [numthreads(N, N, 1)] void main() { }", false)]
    [InlineData("cs", "static int N = 8; [numthreads(N, 8, 1)] void main() { }", true)]
    [InlineData("cs", "[numthreads(8, , 1)] void main() { }", true)]
    [InlineData("cs", "[domain(\"a\")] void f() { }" + Main, true)]
    [InlineData("cs", "[numthreads(8, 8, 1)] void main() { [numthreads(1, 1, 1)] int x = 1; }", true)]
    [InlineData("cs", "[numthreads(8, 8, 1)] struct S { int a; };" + Main, true)]
    [InlineData("cs", "[numthreads(8, 8, 1)] float x;" + Main, true)]
    [InlineData("cs", "[branch] enum E { A };" + Main, true)]
    [InlineData("cs", "[unroll(\"2\")] void f() { }" + Main, false)]
    [InlineData("gs", Vertex + "[maxvertexcount(3, 4)]" + Geometry, true)]
    [InlineData("gs", Vertex + "[maxvertexcount(1 + 2)]" + Geometry, false)]
    [InlineData("gs", Vertex + "[maxvertexcount(\"3\")]" + Geometry, true)]
    [InlineData("vs", "float4 P; [clipplanes(P)] float4 main() : SV_Position { return 0; }", false)]
    [InlineData("vs", "[clipplanes(1)] float4 main() : SV_Position { return 0; }", true)]
    [InlineData("ps", "[earlydepthstencil()] float4 main() : SV_Target { return 0; }", false)]
    public void DXCの属性の引数と場所(string stage, string code, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count(code, stage, fxc: false, "HL0403") > 0);

    [Theory]
    [InlineData("[earlydepthstencil()]", true)]
    [InlineData("[earlydepthstencil]", false)]
    public void FXCは空の括弧を受け付けない(string attribute, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count(attribute + " float4 main() : SV_Target { return 0; }", "ps", fxc: true, "HL0403") > 0);

    [Theory]
    [InlineData(Record + Thread + "void N(ThreadNodeInputRecord<R> r) { uint x = r.Get().a; }", false)]
    [InlineData(Record + Thread + "void N(ThreadNodeInputRecord<R> r) { uint x = r.a; }", true)]
    [InlineData(Record + Thread + "void N(ThreadNodeInputRecord<R> r) { uint x = r[0].a; }", true)]
    [InlineData(Record + Thread + "void N(ThreadNodeInputRecord<R> r) { uint x = r.Count(); }", true)]
    [InlineData(Record + Thread + "void N(ThreadNodeInputRecord<R> r) { uint x = r.Get(0).a; }", true)]
    [InlineData(Record + Thread + "void N([MaxRecords(1)] NodeOutput<R> o) { ThreadNodeOutputRecords<R> w = o.GetThreadNodeOutputRecords(1); w.Get().a = 1; w.OutputComplete(); }", false)]
    [InlineData(Record + Thread + "void N([MaxRecords(1)] NodeOutput<R> o) { ThreadNodeOutputRecords<R> w = o.GetThreadNodeOutputRecords(); }", true)]
    [InlineData(Record + Thread + "void N([MaxRecords(1)] [NodeArraySize(2)] NodeOutputArray<R> o) { bool b = o.IsValid(); }", true)]
    [InlineData(Record + Broadcasting + "void N(RWDispatchNodeInputRecord<R> r) { r.FinishedCrossGroupSharing(); }", true)]
    [InlineData(SharedRecord + Broadcasting + "void N(RWDispatchNodeInputRecord<R> r) { r.FinishedCrossGroupSharing(); }", false)]
    public void ノードのレコードと出力のメンバー(string code, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count(code, "lib", fxc: false, "HL0404") > 0);

    [Theory]
    [InlineData("ThreadNodeInputRecord", true)]
    [InlineData("RWThreadNodeInputRecord", false)]
    public void 読み取り専用のレコードへの書き込み(string type, bool rejected)
        => Assert.Equal(rejected, HlslFileAnalysis.Count(Record + Thread + $"void N({type}<R> r) {{ r.Get().a = 1; }}", "lib", fxc: false, "HL0365") > 0);

    [Fact]
    public void 共有を追跡するレコードはRWDispatchNodeInputRecordだけに使用できる()
        => Assert.True(HlslFileAnalysis.Count(SharedRecord + Thread + "void N(ThreadNodeInputRecord<R> r) { }", "lib", fxc: false, "HL0377") > 0);
}
