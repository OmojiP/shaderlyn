namespace Shaderlyn.Tests;

/// <summary>パッチ定数関数の型、ペイロードの大きさ、関数を経由する入力の補間 (HL0369・HL0355) と、条件で変わるオフセット (HL0376) などの検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class EntryPointCallValueTests
{
    private const string Constant = "{ T t; t.e[0] = 1; t.e[1] = 1; t.e[2] = 1; t.i = 1; return t; } ";

    private static string Hull(string declarations)
        => "struct A { float4 p : P; float2 u : U; }; struct O { float4 p : P; float3 w[2] : W; }; struct T { float e[3] : SV_TessFactor; float i : SV_InsideTessFactor; }; "
            + declarations.Replace("BODY", Constant, StringComparison.Ordinal)
            + "[domain(\"tri\")] [partitioning(\"integer\")] [outputtopology(\"triangle_cw\")] [outputcontrolpoints(3)] [patchconstantfunc(\"pf\")] "
            + "O main(InputPatch<A, 3> i, uint id : SV_OutputControlPointID) { O o = (O)0; o.p = i[id].p; return o; }";

    [Theory]
    [InlineData("struct B { float4 p : P; float2 u : U; }; T pf(InputPatch<B, 3> i) BODY", 0, 1)]
    [InlineData("struct B { float4 z : Z; }; T pf(InputPatch<B, 3> i) BODY", 1, 1)]
    [InlineData("struct B { float4 z : Z; }; T pf(OutputPatch<B, 3> i) BODY", 1, 1)]
    [InlineData("typedef A B; T pf(InputPatch<B, 3> i) BODY", 0, 1)]
    [InlineData("typedef O B; T pf(OutputPatch<B, 3> i) BODY", 0, 0)]
    [InlineData("T pf(InputPatch<A, 3> i) BODY", 0, 0)]
    [InlineData("float4 pf() { return 1; } T pf(InputPatch<A, 12> i) BODY", 1, 1)]
    [InlineData("float4 pf() { return 1; } T pf(InputPatch<A, 3> i) BODY", 0, 0)]
    public void パッチ定数関数の仮引数の型を検査する(string declarations, int dxc, int fxc)
    {
        Assert.Equal(dxc, HlslFileAnalysis.Count(Hull(declarations), "hs", fxc: false, "HL0369"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(Hull(declarations), "hs", fxc: true, "HL0369"));
    }

    [Theory]
    [InlineData(3930, 256, 96, "", 0)]
    [InlineData(3932, 256, 96, "", 1)]
    [InlineData(4096, 8, 8, "", 0)]
    [InlineData(4096, 8, 8, "q[t].n = y.n;", 1)]
    [InlineData(4096, 8, 8, "P r = (P)0; r.n = y.n; q[t] = r;", 1)]
    [InlineData(4096, 8, 8, "P r = (P)0; r.n = y.n;", 0)]
    [InlineData(4096, 8, 8, "q[t].n = y.n * 0;", 0)]
    public void ペイロードの大きさを検査する(int payload, int vertices, int primitives, string body, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(
            "struct V { float4 p : SV_Position; float c[4] : C; }; struct P { float n : N; float4 m[14] : M; int l[6] : L; }; "
            + $"struct Y {{ float n; float m[{payload}]; int l[4]; }}; [numthreads(32,1,1)] [outputtopology(\"triangle\")] "
            + $"void main(out indices uint3 i[{primitives}], out vertices V v[{vertices}], out primitives P q[{primitives}], in payload Y y, uint t : SV_GroupIndex) "
            + $"{{ SetMeshOutputCounts({vertices}, {primitives}); V o = (V)0; v[t] = o; q[t] = (P)0; {body} i[t] = uint3(0,1,2); }}", "ms", fxc: false, "HL0369"));

    [Theory]
    [InlineData("8 * 1024", 0)]
    [InlineData("8 * 1024 + 1", 1)]
    [InlineData("N + 1", 1)]
    public void 大きさを式で指定したgroupsharedを数える(string size, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(
            $"static const int N = 8192; groupshared float g[{size}]; RWBuffer<float> U; [numthreads(8,1,1)] void main(uint t : SV_GroupIndex) {{ g[t] = t; U[t] = g[t + 2]; }}", "cs", fxc: false, "HL0369"));

    [Theory]
    [InlineData("float f(float3 v) { return CALL(v, 0).x; }", "a", 1, 0)]
    [InlineData("float f(float3 v) { return CALL(v, 0).x; }", "n", 0, 1)]
    [InlineData("float f(float3 v) { return CALL(v, 0).x; }", "l", 1, 1)]
    [InlineData("float f(float3 v) { return CALL(v, 0).x; }", "a * 2", 1, 1)]
    [InlineData("float f(float3 v) { return CALL(v, 0).x; }", "c", 1, 1)]
    [InlineData("float g(float3 v) { return CALL(v, 0).x; } float f(float3 v) { return g(v); }", "a", 1, 0)]
    [InlineData("float g(float3 v) { return CALL(v, 0).x; } float f(float3 v) { return g(v); }", "n", 0, 1)]
    [InlineData("float f(float3 v) { if (v.x > 0) return CALL(v, 0).x; return 0; }", "l", 0, 0)]
    [InlineData("float f(float3 v) { return 1; }", "a", 0, 0)]
    public void 関数に渡した入力の補間を検査する(string function, string argument, int atVertex, int evaluated)
    {
        string Code(string name) => $"float3 c; {function.Replace("CALL", name, StringComparison.Ordinal)} float4 main(float3 a : A, nointerpolation float3 n : N) : SV_Target {{ float3 l = 0; return f({argument}); }}";

        Assert.Equal(atVertex, HlslFileAnalysis.Count(Code("GetAttributeAtVertex"), "ps_6_2", fxc: false, "HL0355"));
        Assert.Equal(evaluated, HlslFileAnalysis.Count(Code("EvaluateAttributeAtSample"), "ps_6_2", fxc: false, "HL0355"));
        Assert.Equal(evaluated, HlslFileAnalysis.Count(Code("EvaluateAttributeAtSample"), "ps", fxc: true, "HL0355"));
    }

    [Theory]
    [InlineData("int2 lo = 1; if (i > 2) lo = 2;", 1)]
    [InlineData("int2 lo = 1; if (i > 2) lo = 2; else lo = 3;", 1)]
    [InlineData("int2 lo; lo = 1; if (i > 2) { lo = 2; }", 1)]
    [InlineData("int2 lo = 1; if (i > 2) lo = int2(1, 1);", 0)]
    [InlineData("int2 lo = 1; if (1) lo = 2;", 0)]
    [InlineData("int2 lo = 1; if (i > 2) lo = 2; lo = 3;", 0)]
    [InlineData("int2 lo = 1; if (i > 2) { lo = 2; return 1; }", 0)]
    [InlineData("int2 lo = 1; if (i > 2) lo = 1.0;", 0)]
    public void 条件で変わるオフセットを報告する(string body, int expected)
    {
        string code = $"Texture2D T; SamplerState S; float4 main(float4 v : V, nointerpolation int i : I) : SV_Target {{ {body} return T.Sample(S, v.xy, lo); }}";
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0376"));
        Assert.Equal(expected, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0376"));
        Assert.Equal(0, HlslFileAnalysis.Count(code, "ps_6_7", fxc: false, "HL0376"));
    }

    [Theory]
    [InlineData("float operator+(float x) { return a + x; }", "s", 1)]
    [InlineData("float operator+(float x) { return a + x; }", "q", 1)]
    [InlineData("float operator+(float x) { return a + x; }", "i", 0)]
    [InlineData("float operator+(S o) { return a + o.a; }", "s", 0)]
    [InlineData("float operator+(S o) { return a + o.a; }", "q", 1)]
    [InlineData("float operator+(S o) { return a + o.a; }", "1", 1)]
    [InlineData("float operator+(float x) { return a + x; } float operator+(S o) { return 1; }", "s", 0)]
    public void 演算子の右辺の型を検査する(string operators, string right, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(
            $"struct Q {{ float z; }}; struct S {{ float a; {operators} }}; float4 main(nointerpolation int i : I) : SV_Target {{ S s; s.a = 1; Q q; q.z = 1; return s + {right}; }}", "ps", fxc: false, "CF0406"));

    [Theory]
    [InlineData("lib_6_9", 0)]
    [InlineData("lib_6_10", 1)]
    public void 取り除かれたノードシェーダーを報告する(string target, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(
            "struct R { uint a; }; [Shader(\"node\")] [NodeLaunch(\"broadcasting\")] [NodeDispatchGrid(1,1,1)] [NumThreads(1,1,1)] void n(DispatchNodeInputRecord<R> o) { }", target, fxc: false, "HL0394"));

    /// <summary><c>lib_6_x</c> は、リンクするまで関数の仮引数と戻り値を検査しない。</summary>
    [Theory]
    [InlineData("lib_6_3", 1)]
    [InlineData("lib_6_9", 1)]
    [InlineData("lib_6_x", 0)]
    public void ライブラリの対象に合わせてexportの関数を検査する(string target, int expected)
    {
        Assert.Equal(expected, HlslFileAnalysis.Count("export float4 f(Buffer<float4> b) { return b[0]; }", target, fxc: false, "HL0379"));
        Assert.Equal(expected, HlslFileAnalysis.Count("struct S { Texture2D t; }; export float4 f(S s) { return s.t.Load(0); }", target, fxc: false, "HL0379"));
    }

    [Fact]
    public void ライブラリのexportの関数を検査する()
    {
        Assert.Equal(1, HlslFileAnalysis.Count("struct R { uint a; }; export void n(NodeOutput<R> o) { }", "lib_6_8", fxc: false, "HL0379"));
        Assert.Equal(0, HlslFileAnalysis.Count("struct R { uint a; }; export void n(NodeOutput<R> o) { }", "lib_6_x", fxc: false, "HL0379"));
        Assert.Equal(0, HlslFileAnalysis.Count("struct R { uint a; }; void n(NodeOutput<R> o) { }", "lib_6_8", fxc: false, "HL0379"));
        Assert.Equal(1, HlslFileAnalysis.Count("static export float f(float a) { return a; }", "lib_6_8", fxc: false, "HL0358"));
        Assert.Equal(1, HlslFileAnalysis.Count("[shader(\"raygeneration\")] void m() { dx::MaybeReorderThread(15u, 4u); }", "lib_6_8", fxc: false, "HL0394"));
    }
}
