using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>リソースのメソッドの呼び出し (HL0375・CF0312) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class ResourceMethodCallTests
{
    private const string Head = """
        struct P { float4 a; }; struct Q { float b; }; Texture1D<float4> t1; Texture2D<float4> t2; Texture2DArray<float4> t2a; Texture2DMS<float4> ms;
        Texture2D<uint4> tu; Texture2D<double> td; Buffer<float4> b; ByteAddressBuffer raw; RWByteAddressBuffer rw; StructuredBuffer<P> sb;
        AppendStructuredBuffer<P> app; AppendStructuredBuffer<float2> app2; Texture2D<float4> many[2]; RWTexture2D<float4> rt;
        SamplerState S; SamplerComparisonState C; RWBuffer<float> o; uint limit; Buffer<uint2> readOnly;
        [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) {
        float2 uv = id.xy; uint u = id.x, h, n; float f = u, g; int i = 0; P p = (P)0; Q q = (Q)0; uint2 pair = 0; float3x3 m = 0; float4 r = 0; P ps[1]; ps[0] = p;

        """;

    private static ImmutableArray<Diagnostic> Analyze(string statement, bool fxc)
        => HlslFileAnalysis.Analyze(Head + statement + "\no[0] = r.x + uv.x + u + f + i + p.a.x + q.b + pair.x + m._11 + ps[0].a.x;\n}\n", "cs", fxc);

    private static void Check(string statement, bool dxc, bool fxc, string id = "HL0375")
    {
        Assert.Equal(dxc ? [id] : [], Analyze(statement, fxc: false).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id));
        Assert.Equal(fxc ? [id] : [], Analyze(statement, fxc: true).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id));
    }

    [Theory]
    [InlineData("r = t2.SampleLevel(S, uv);")]
    [InlineData("r = t2.SampleLevel(uv, S, 0);")]
    [InlineData("r = t2.SampleLevel(C, uv, 0);")]
    [InlineData("r = t2.SampleCmpLevelZero(S, uv, 0);")]
    [InlineData("r = t2a.SampleLevel(S, uv, 0);")]
    [InlineData("r = t2.SampleLevel(S, m, 0);")]
    [InlineData("r = t2.SampleLevel(S, uv, q);")]
    [InlineData("r = t2.Load(id.xy);")]
    [InlineData("r = t2.Load(ps);")]
    [InlineData("r = ms.Load(id.xy);")]
    [InlineData("r = many[0].Load(id.xy);")]
    [InlineData("r = raw.Load(id.xy);")]
    [InlineData("rw.Store2(0, id);\nrw.Store4(0, id);")]
    [InlineData("rw.InterlockedAdd(0);")]
    [InlineData("rw.InterlockedAdd(0, pair);")]
    [InlineData("t2.GetDimensions(pair, pair);")]
    [InlineData("sb.GetDimensions(n);")]
    [InlineData("sb.GetDimensions(f, g);")]
    [InlineData("raw.GetDimensions(i);")]
    [InlineData("r = t2.Load(id, 0, i);")]
    [InlineData("app.Append(f);")]
    [InlineData("app.Append(q);")]
    [InlineData("app.Append(ps);")]
    [InlineData("app.Append();")]
    [InlineData("app2.Append(m);")]
    [InlineData("t2.GetDimensions(0, 1, 1, 1);")]
    public void 受け付けない引数を報告する(string statement) => Check(statement, dxc: true, fxc: true);

    [Theory]
    [InlineData("r = t2.SampleLevel(S, uv, 0) + t2.SampleLevel(S, id, u) + t2.SampleLevel(S, 0.5, 0, 1) + many[1].SampleLevel(S, uv, 0);")]
    [InlineData("r = t2.SampleCmpLevelZero(C, uv, 0.5) + t2.GatherRed(S, uv, 0, 0, 0, 0);")]
    [InlineData("r = t2.Load(int3(id.xy, 0)) + t2.Load(uv.xyx) + t2.Load(0) + t2.Load(id, int2(1, 1), n) + b.Load(id.xy) + ms.Load(id.xy, 0);")]
    [InlineData("r = raw.Load4(f); rw.Store(0, f); rw.Store3(0, id); rw.InterlockedAdd(0, 1, i); rw.InterlockedMax(0, i);")]
    [InlineData("t2.GetDimensions(h, n); rt.GetDimensions(f, g); t2.GetDimensions(0, i, h, n); sb.GetDimensions(h, n); raw.GetDimensions(pair.x);")]
    [InlineData("app.Append(p); app.Append((P)0); app.Append(ps[0]); app2.Append(uv); app2.Append(id); app2.Append(1);")]
    public void 正しい呼び出しは報告しない(string statement) => Check(statement, dxc: false, fxc: false);

    [Theory]
    [InlineData("r = t2.SampleLevel(S, uv, uv);", true, false)]
    [InlineData("r = t2.SampleCmpLevelZero(C, uv, uv);", true, false)]
    [InlineData("r = tu.SampleLevel(S, uv, 0);", true, false)]
    [InlineData("r = td.SampleLevel(S, uv, 0);", false, true)]
    [InlineData("rw.Store(0, p);", false, true)]
    public void 片方のコンパイラだけが誤りにする呼び出し(string statement, bool dxc, bool fxc) => Check(statement, dxc, fxc);

    [Theory]
    [InlineData("r = t2.Smaple(S, uv);", true, true)]
    [InlineData("r = t2.sample(S, uv);", true, true)]
    [InlineData("r = t2.SampleLevel;", true, true)]
    [InlineData("r = t2.x;", true, true)]
    [InlineData("r = raw.Load<float4>(0);", false, true)]
    [InlineData("r = (float4)raw.Load<float4>(0);", false, true)]
    [InlineData("r = r + raw.Load<float4>(0);", false, true)]
    [InlineData("r = S.Sample(t2, uv);", true, true)]
    [InlineData("r = uv.Length();", true, true)]
    [InlineData("r = rt.SampleLevel(S, uv, 0);", true, true)]
    public void 存在しないメソッドを報告する(string statement, bool dxc, bool fxc) => Check(statement, dxc, fxc, "CF0312");

    [Fact]
    public void 追加された時期の新しいメソッドは_DXC_ではシェーダーモデルを報告する()
    {
        const string call = "r = t2.SampleCmpLevel(C, uv, 0, 0);";
        Assert.Equal(["HL0394"], Analyze(call, fxc: false).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id));
        Assert.Equal(["CF0312"], Analyze(call, fxc: true).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id));
    }

    [Theory]
    [InlineData("const uint x = 0; t2.GetDimensions(x, n);")]
    [InlineData("rw.InterlockedAdd(0, 1, limit);")]
    [InlineData("t2.GetDimensions(readOnly[0].x, n);")]
    public void 書き込めない変数に結果を書き込む呼び出し(string statement) => Check(statement, dxc: true, fxc: true, "HL0365");

    [Theory]
    [InlineData("raw.Load<SamplerState>(0);")]
    [InlineData("raw.Load<float, float>(0);")]
    [InlineData("raw.Load2<float>(0);")]
    [InlineData("t2.Load<float4>(int3(0, 0, 0));")]
    [InlineData("raw.Load<float>(pair);")]
    [InlineData("rw.Store<P>(0, q);")]
    public void 型引数の誤りを報告する(string statement)
        => Assert.Single(Analyze(statement, fxc: false), d => d.Id == "HL0375");

    [Theory]
    [InlineData("r = raw.Load<float4>(0); p = raw.Load<P>(0); rw.Store<P>(0, p); rw.Store(0, p); rw.Store(0, m);")]
    [InlineData("r.xy = (float2)raw.Load<float[2]>(0); r.x = raw.Load<float[2]>(0)[1]; r.x = r.y + raw.Load<float[2]>(0)[1];")]
    public void 正しい型引数は報告しない(string statement)
        => Assert.DoesNotContain(Analyze(statement, fxc: false), d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>DXC は、結果を書き込む引数に渡したリテラルを、エントリポイントから到達する関数の中でだけ誤りにする。</summary>
    [Fact]
    public void 到達しない関数の中の書き込めない引数()
    {
        const string Source = "Texture2D<float4> t; void Unused() { t.GetDimensions(0, 1, 1, 1); }\n[numthreads(1, 1, 1)] void main() { }\n";

        Assert.DoesNotContain(HlslFileAnalysis.Analyze(Source, "cs", fxc: false), d => d.Id == "HL0375");
        Assert.Single(HlslFileAnalysis.Analyze(Source, "cs", fxc: true), d => d.Id == "HL0375");
    }

    [Fact]
    public void 期待する型をメッセージに示す()
        => Assert.Equal(
            "Texture2D のメソッド 'Load' の第 1 引数に uint2 の値を渡すことはできません。3 成分のベクトルを渡してください。",
            Assert.Single(Analyze("r = t2.Load(id.xy);", fxc: false), d => d.Id == "HL0375").GetMessage());

    [Theory]
    [InlineData("Load<float>(0)", 0)]
    [InlineData("Load<>(0)", 0)]
    [InlineData("Load<string>(0)", 1)]
    [InlineData("Load<dx::HitObject>(0)", 1)]
    [InlineData("Load<float, float>(0)", 1)]
    [InlineData("Load2<float>(0)", 1)]
    public void 型引数を検査する(string call, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count($"ByteAddressBuffer b; [shader(\"raygeneration\")] void main() {{ b.{call}; }}", "lib", fxc: false, "HL0375"));
}
