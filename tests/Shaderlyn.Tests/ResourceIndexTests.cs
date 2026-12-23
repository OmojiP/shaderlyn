using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>添字の値の形 (HL0372) の検証。</summary>
/// <remarks>期待する結果は、DXC 1.10.2611 と FXC 10.1 でコンパイルして確認したもの。</remarks>
public sealed class ResourceIndexTests
{
    private const string Head = """
        struct S { float a; }; Texture1D<float4> t1; Texture2D<float4> t2; Texture2DArray<float4> t2a; Texture3D<float4> t3; Texture2DMS<float4> ms;
        TextureCube<float4> cube; Buffer<float4> b; StructuredBuffer<float4> sb; ByteAddressBuffer raw; SamplerState samp; Texture2D<float4> many[3];
        AppendStructuredBuffer<float4> app; RWTexture2D<float4> rt; RWBuffer<float> o;
        [numthreads(1, 1, 1)] void main(uint3 id : SV_DispatchThreadID) {
        float4 r = 0; float4 v = id.x; float arr[3] = { 1, 2, 3 }; float4x4 m = 0; S s = (S)0; uint1 one = id.x;

        """;

    private static ImmutableArray<Diagnostic> Analyze(string statement, bool fxc)
        => HlslFileAnalysis.Analyze(Head + statement + "\no[0] = r.x + v.x + arr[0] + m._11 + s.a + one;\n}\n", "cs", fxc);

    [Theory]
    [InlineData("rt[id] = 1;")]
    [InlineData("rt[id.x] = 1;")]
    [InlineData("o[id.xy] = 1;")]
    [InlineData("r = t1[id.xy];")]
    [InlineData("r = t2[id];")]
    [InlineData("r = t2[0];")]
    [InlineData("r = t2[id.x, id.y];")]
    [InlineData("r = t2a[id.xy];")]
    [InlineData("r = t3[id.xy];")]
    [InlineData("r = ms[id];")]
    [InlineData("r = many[0][id.x];")]
    [InlineData("r = many[id.xy][id.xy];")]
    [InlineData("r = b[id.xy];")]
    [InlineData("r = sb[id];")]
    [InlineData("r = cube[id];")]
    [InlineData("r = raw[id.x];")]
    [InlineData("r = app[0];")]
    [InlineData("r = samp[0];")]
    [InlineData("r = rt.mips[0][id.xy];")]
    [InlineData("r = t2.sample[0][id.xy];")]
    [InlineData("r = t2.mips[id.xy][id.xy];")]
    [InlineData("r = t2.mips[0][id];")]
    [InlineData("r = v[id.xy];")]
    [InlineData("r = m[id.xy];")]
    [InlineData("r = arr[id.xy];")]
    [InlineData("r = v[s];")]
    [InlineData("r = v[arr];")]
    public void 添字の形の誤りを報告する(string statement)
    {
        Assert.Single(Analyze(statement, fxc: false), d => d.Id == "HL0372");
        Assert.Single(Analyze(statement, fxc: true), d => d.Id == "HL0372");
    }

    [Theory]
    [InlineData("rt[id.xy] = 1;")]
    [InlineData("r = t1[id.x] + t2[id.xy] + t2a[id] + t3[id] + ms[id.xy] + b[id.x] + sb[id.x];")]
    [InlineData("r = t2[v.xy] + t2[(uint2)0] + t2[id.xy + 1] + many[0][id.xy];")]
    [InlineData("r = t2.mips[0][id.xy] + t2a.mips[1][id] + ms.sample[0][id.xy];")]
    [InlineData("r = v[id.x] + m[id.x] + m[0][1] + arr[v.x] + v[true];")]
    [InlineData("r = b[id.x, id.y];")]
    public void 正しい添字は報告しない(string statement)
    {
        Assert.DoesNotContain(Analyze(statement, fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(Analyze(statement, fxc: true), d => d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>1 成分のベクトルは、配列の添字にはどちらも使用できず、ほかの添字には FXC だけが使用できない。</summary>
    [Fact]
    public void 一成分のベクトルの添字を対象によって報告する()
    {
        Assert.Single(Analyze("r = arr[one];", fxc: false), d => d.Id == "HL0372");
        Assert.DoesNotContain(Analyze("r = b[one];", fxc: false), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Single(Analyze("r = b[one];", fxc: true), d => d.Id == "HL0372");
    }

    [Theory]
    [InlineData("unsigned float2 q = 0;", 1)]
    [InlineData("signed int q = 0;", 1)]
    [InlineData("unsigned int4 q = 0;", 0)]
    [InlineData("unsigned q = 0;", 0)]
    public void 整数でない型のunsignedを報告する(string statement, int expected)
    {
        Assert.Equal(expected, Analyze(statement, fxc: false).Count(d => d.Id == "HL0358"));
        Assert.Equal(expected, Analyze(statement, fxc: true).Count(d => d.Id == "HL0358"));
    }
}
