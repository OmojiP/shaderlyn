using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>ノードシェーダーの属性と仮引数 (HL0377) と、レコードの型 (HL0367) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 の lib_6_8 でコンパイルして確認したもの。</remarks>
public sealed class NodeShaderTests
{
    private const string Head = """
        struct R { uint3 g : SV_DispatchGrid; float a; }; struct N { float a; }; struct Z { }; struct RD { R r; }; struct RB : R { float c; }; struct RA { R r[2]; };
        struct G2 { uint3 a : SV_DispatchGrid; uint3 b : SV_DispatchGrid; }; struct GR { R a; uint3 b : SV_DispatchGrid; }; struct GI { int3 g : SV_DispatchGrid; }; struct G4 { uint4 g : SV_DispatchGrid; };
        struct GM { min16uint3 g : SV_DispatchGrid; }; struct GA { uint g[3] : SV_DispatchGrid; }; struct GB { uint g[4] : SV_DispatchGrid; }; struct GL { uint3 g : sv_dispatchgrid; };
        struct RN { struct { uint3 g : SV_DispatchGrid; }; }; template <typename V> struct Base { V g : SV_DispatchGrid; }; struct RT : Base<uint3> { int4 x; }; template <typename V> struct Outer { Base<V> v; };
        static const int Zero = 0;

        """;

    private const string B = "[Shader(\"node\")] [NodeLaunch(\"broadcasting\")] [NumThreads(1, 1, 1)] ";
    private const string D = B + "[NodeDispatchGrid(1, 1, 1)] ";
    private const string M = B + "[NodeMaxDispatchGrid(2, 2, 2)] ";
    private const string C = "[Shader(\"node\")] [NodeLaunch(\"coalescing\")] [NumThreads(1, 1, 1)] ";
    private const string T = "[Shader(\"node\")] [NodeLaunch(\"thread\")] ";

    private static ImmutableArray<Diagnostic> Analyze(string function, bool fxc = false)
        => HlslFileAnalysis.Analyze(Head + function + "\n[numthreads(1, 1, 1)] void main() { }\n", "cs", fxc);

    [Theory]
    // [NodeLaunch] の値と属性
    [InlineData(B + "void f() { }")]
    [InlineData("[Shader(\"node\")] [NumThreads(1, 1, 1)] void f() { }")]
    [InlineData("[Shader(\"node\")] [NodeDispatchGrid(1, 1, 1)] void f() { }")]
    [InlineData(D + "[NodeMaxDispatchGrid(2, 2, 2)] void f(DispatchNodeInputRecord<R> i) { }")]
    [InlineData("[Shader(\"node\")] [NodeLaunch(\"coalescing\")] void f() { }")]
    [InlineData(C + "[NodeDispatchGrid(1, 1, 1)] void f() { }")]
    [InlineData(T + "[NumThreads(2, 1, 1)] void f() { }")]
    [InlineData("[Shader(\"node\")] [NodeLaunch(\"Broadcasting\")] [NumThreads(1, 1, 1)] void f() { }")]
    [InlineData("[Shader(\"compute\")] [NumThreads(1, 1, 1)] [NodeIsProgramEntry] void f() { }")]
    // 値の範囲
    [InlineData(B + "[NodeDispatchGrid(65536, 1, 1)] void f() { }")]
    [InlineData(B + "[NodeDispatchGrid(1, -1, 1)] void f() { }")]
    [InlineData(B + "[NodeDispatchGrid(1, 1, Zero)] void f() { }")]
    [InlineData(B + "[NodeDispatchGrid(1.5, 1, 1)] void f() { }")]
    [InlineData(B + "[NodeDispatchGrid(256, 256, 256)] void f() { }")]
    [InlineData("[NodeDispatchGrid(0, 1, 1)] void f() { }")]
    [InlineData(D + "[NodeMaxRecursionDepth(33)] void f() { }")]
    [InlineData("[Shader(\"node\")] [NodeDispatchGrid(1, 1, 1)] [NumThreads(2000, 1, 1)] void f() { }")]
    // 入力
    [InlineData(D + "void f(GroupNodeInputRecords<N> i) { }")]
    [InlineData(C + "void f(ThreadNodeInputRecord<N> i) { }")]
    [InlineData(T + "void f(EmptyNodeInput i) { }")]
    [InlineData(D + "void f(DispatchNodeInputRecord<N> i, RWDispatchNodeInputRecord<N> j) { }")]
    [InlineData(D + "void f(DispatchNodeInputRecord<N> i[2]) { }")]
    [InlineData(D + "void f(NodeOutput<N> o[2]) { }")]
    [InlineData(C + "void f(uint3 x : SV_DispatchThreadID) { }")]
    [InlineData(T + "void f(uint x : SV_GroupIndex) { }")]
    [InlineData(D + "void f(uint x : SV_VertexID) { }")]
    [InlineData(D + "void f(uint x) { }")]
    [InlineData(D + "uint f() { return 1; }")]
    // SV_DispatchGrid
    [InlineData(M + "void f() { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<N> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<RA> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<GL> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<G2> i) { }")]
    [InlineData(D + "void f([MaxRecords(1)] NodeOutput<GR> o) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<GI> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<G4> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<GM> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<GB> i) { }")]
    // 仮引数の属性
    [InlineData(D + "void f([MaxRecords(4)] DispatchNodeInputRecord<N> i) { }")]
    [InlineData(D + "void f([AllowSparseNodes] uint i : SV_GroupIndex) { }")]
    [InlineData(D + "void f([NodeArraySize(4)] NodeOutput<N> o) { }")]
    [InlineData(D + "void f([UnboundedSparseNodes] EmptyNodeOutput o) { }")]
    [InlineData(D + "void f([NodeArraySize(4)] [UnboundedSparseNodes] NodeOutputArray<N> o) { }")]
    [InlineData(D + "void f([MaxRecordsSharedWith(o)] NodeOutput<N> o) { }")]
    [InlineData(D + "void f([MaxRecordsSharedWith(q)] NodeOutput<N> o) { }")]
    [InlineData(D + "void f([MaxRecords(4)] [MaxRecordsSharedWith(p)] NodeOutput<N> o, [MaxRecords(4)] NodeOutput<N> p) { }")]
    [InlineData(D + "void f([MaxRecords(4)] NodeOutput<N> p, [MaxRecords(4)] NodeOutput<N> q, [MaxRecords(3)] [MaxRecords(6)] NodeOutput<N> o) { }")]
    [InlineData(D + "void f([MaxRecords(4)] NodeOutput<N> p, [MaxRecords(4)] NodeOutput<N> q, [MaxRecordsSharedWith(p)] [MaxRecordsSharedWith(q)] NodeOutput<N> o) { }")]
    public void ノードシェーダーの誤りを報告する(string function)
    {
        Assert.Single(Analyze(function), d => d.Id == "HL0377");
        Assert.DoesNotContain(Analyze(function, fxc: true), d => d.Id == "HL0377");
    }

    [Theory]
    [InlineData(D + "void f(uint3 a : SV_DispatchThreadID, uint3 b : SV_GroupID, uint3 c : sv_groupthreadid, uint d : SV_GroupIndex) { }")]
    [InlineData("[shader(\"node\")] [nodedispatchgrid(65535, 256, 1)] [numthreads(1, 1, 1)] void f(DispatchNodeInputRecord<N> i) { }")]
    [InlineData(D + "[NodeMaxRecursionDepth(32)] [NodeID(\"a\", 1)] [NodeShareInputOf(\"b\")] [NodeLocalRootArgumentsTableIndex(-1)] void f(RWDispatchNodeInputRecord<R> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<R> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<RD> i) { }")]
    [InlineData(M + "void f(RWDispatchNodeInputRecord<RB> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<GA> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<RN> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<RT> i) { }")]
    [InlineData(M + "void f(DispatchNodeInputRecord<Outer<uint2> > i) { }")]
    [InlineData(C + "void f([MaxRecords(4)] GroupNodeInputRecords<N> i, uint a : SV_GroupIndex) { }")]
    [InlineData(C + "void f([MaxRecords(4)] EmptyNodeInput i) { }")]
    [InlineData(T + "[NumThreads(1, 1, 1)] void f(RWThreadNodeInputRecord<N> i) { }")]
    [InlineData(D + "void f([MaxRecordsSharedWith(p)] NodeOutputArray<N> o, [MaxRecords(4)] [NodeID(\"x\")] EmptyNodeOutput p, [NodeArraySize(-1)] [UnboundedSparseNodes] EmptyNodeOutputArray q) { }")]
    [InlineData("[NodeDispatchGrid(1, 1, 1)] void f() { }")]
    [InlineData("void f([MaxRecords(1)] uint x, DispatchNodeInputRecord<N> y[2]) { }")]
    [InlineData(D + "void f([MaxRecords(4)] NodeOutput<N> p, [MaxRecords(4)] NodeOutput<N> q, [MaxRecords(3)] [maxrecords(3)] NodeOutput<N> o) { }")]
    [InlineData(D + "void f([MaxRecords(4)] NodeOutput<N> p, [MaxRecords(4)] NodeOutput<N> q, [MaxRecords(3)] [MaxRecords(1 + 2)] NodeOutput<N> o) { }")]
    [InlineData(D + "void f([MaxRecords(4)] NodeOutput<N> p, [MaxRecords(4)] NodeOutput<N> q, [MaxRecordsSharedWith(p)] [MaxRecordsSharedWith(p)] NodeOutput<N> o) { }")]
    public void 正しいノードシェーダーは報告しない(string function)
        => Assert.DoesNotContain(Analyze(function), d => d.Id is "HL0377" or "HL0367");

    [Theory]
    [InlineData("NodeOutput<int>")]
    [InlineData("DispatchNodeInputRecord<float2x2>")]
    [InlineData("DispatchNodeInputRecord<Z>")]
    [InlineData("NodeOutput<N[2]>")]
    [InlineData("NodeOutput<NodeOutput<N> >")]
    public void レコードに使用できない型を報告する(string type)
        => Assert.Single(Analyze($"{D}void f({type} i) {{ }}"), d => d.Id == "HL0367");
}
