using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Tests;

/// <summary>ルート署名の文字列 (HL0413)、使用するリソースとの照合 (HL0414)、ピクセルシェーダーの出力と UAV の番号 (HL0359)、属性の重複 (HL0369) と引数 (HL0403) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 と FXC 10.1 の結果。</remarks>
public sealed class RootSignatureTests
{
    private const string Input = "float4 main(float4 p : SV_Position, nointerpolation uint n : N) : SV_Target";

    private static void Check(string code, string stage, string id, bool dxc, bool fxc)
    {
        foreach ((bool isFxc, bool expected) in new[] { (false, dxc), (true, fxc) })
        {
            Diagnostic[] errors = [.. HlslFileAnalysis.Analyze(code, stage, isFxc).Where(d => d.Severity == DiagnosticSeverity.Error)];
            Assert.Equal(expected ? [id] : [], errors.Select(d => d.Id).Distinct());
        }
    }

    [Theory]
    [InlineData("", false, false)]
    [InlineData("CBV(b0),", false, false)]
    [InlineData("cbv(b0, SPACE = 1), srv(t0, visibility = shader_visibility_all)", false, false)]
    [InlineData("CBV(b0) SRV(t0)", true, true)]
    [InlineData("CBV(b0),,SRV(t0)", true, true)]
    [InlineData("CBV(b0,)", true, true)]
    [InlineData("CBV(B0)", true, true)]
    [InlineData("CBV(t0)", true, true)]
    [InlineData("CBV(space = 1)", true, true)]
    [InlineData("CBV(b0, b1)", true, true)]
    [InlineData("CBV(b0, space = 1, space = 1)", true, true)]
    [InlineData("CBV(b0, space = 0x1)", true, true)]
    [InlineData("CBV(b0, space = 4294967280)", true, true)]
    [InlineData("CBV(b0, numDescriptors = 1)", true, true)]
    [InlineData("CBV(b0", true, true)]
    [InlineData("CBV(b0)\\nSRV(t0)", true, true)]
    [InlineData("XX", true, true)]
    [InlineData("RootConstants(num32BitConstants = 4, b0)", false, false)]
    [InlineData("RootConstants(b0)", true, true)]
    [InlineData("RootConstants(num32BitConstants = 0, b0)", false, true)]
    [InlineData("RootFlags(0)", false, false)]
    [InlineData("RootFlags(0 | ALLOW_STREAM_OUTPUT)", true, true)]
    [InlineData("RootFlags(0), RootFlags(0)", true, true)]
    [InlineData("RootFlags(CBV_SRV_UAV_HEAP_DIRECTLY_INDEXED)", false, true)]
    [InlineData("RootFlags(LOCAL_ROOT_SIGNATURE)", true, true)]
    [InlineData("CBV(b0, visibility = SHADER_VISIBILITY_MESH)", false, true)]
    [InlineData("CBV(b0, visibility = SHADER_VISIBILITY_COMPUTE)", true, true)]
    [InlineData("DescriptorTable()", true, true)]
    [InlineData("DescriptorTable(visibility = SHADER_VISIBILITY_ALL)", true, false)]
    [InlineData("DescriptorTable(SRV(t0), Sampler(s0))", true, true)]
    [InlineData("DescriptorTable(SRV(t0, numDescriptors = 0))", true, true)]
    [InlineData("DescriptorTable(SRV(t0, numDescriptors = unbounded), UAV(u0))", true, true)]
    [InlineData("DescriptorTable(SRV(t0, numDescriptors = unbounded), UAV(u0, offset = 0))", false, false)]
    [InlineData("DescriptorTable(CBV(b0, flags = DATA_STATIC | DATA_VOLATILE))", true, true)]
    [InlineData("DescriptorTable(CBV(b0, flags = DESCRIPTORS_VOLATILE | DATA_VOLATILE))", false, false)]
    [InlineData("DescriptorTable(Sampler(s0, flags = DATA_STATIC))", true, true)]
    [InlineData("StaticSampler(s0, filter = FILTER_ANISOTROPIC, addressU = TEXTURE_ADDRESS_CLAMP, mipLODBias = -1.5f, maxAnisotropy = 16)", false, false)]
    [InlineData("StaticSampler(s0, maxAnisotropy = 17)", true, true)]
    [InlineData("StaticSampler(s0, mipLODBias = 16)", true, true)]
    [InlineData("StaticSampler(s0, filter = LINEAR)", true, true)]
    [InlineData("CBV(b0), DescriptorTable(CBV(b0))", true, true)]
    [InlineData("SRV(t5), DescriptorTable(SRV(t0, numDescriptors = unbounded))", true, true)]
    [InlineData("CBV(b0, visibility = SHADER_VISIBILITY_PIXEL), CBV(b0, visibility = SHADER_VISIBILITY_VERTEX)", false, false)]
    [InlineData("CBV(b0), CBV(b0, space = 1)", false, false)]
    public void ルート署名の文字列を検査する(string signature, bool dxc, bool fxc)
        => Check($"[RootSignature(\"{signature}\")] [numthreads(1, 1, 1)] void main() {{ }}", "cs", "HL0413", dxc, fxc);

    [Fact]
    public void エントリポイントの属性だけを連結した文字列で検査する()
    {
        const string Main = "[numthreads(1, 1, 1)] void main() { }\n";
        Check("[RootSignature(\"XX\")] void g() { }\n" + Main, "cs", "HL0413", false, false);
        Check("#define RS \"CBV(b0),\" \\\n \"SRV(t0)\"\n[RootSignature(RS)] " + Main, "cs", "HL0413", false, false);
        Check("#define RS \"CBV(b0)\" \\\n \"SRV(t0)\"\n[RootSignature(RS)] " + Main, "cs", "HL0413", true, true);
    }

    [Theory]
    [InlineData("GlobalRootSignature g = { \"CBV(b0)\" };", 0)]
    [InlineData("GlobalRootSignature g = { \"CBV(t0)\" };", 1)]
    [InlineData("GlobalRootSignature g = { \"RootFlags(LOCAL_ROOT_SIGNATURE)\" };", 1)]
    [InlineData("LocalRootSignature g = { \"RootFlags(LOCAL_ROOT_SIGNATURE)\" };", 0)]
    [InlineData("LocalRootSignature g = { \"XX\" };", 1)]
    public void サブオブジェクトの文字列を検査する(string code, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(code, "lib", fxc: false, "HL0413"));

    [Theory]
    [InlineData("CBV(b0)", "cbuffer C : register(b0) { float4 c; };", "return c;", false, false)]
    [InlineData("CBV(b1)", "cbuffer C : register(b0) { float4 c; };", "return c;", true, true)]
    [InlineData("CBV(b1)", "cbuffer C : register(b0) { float4 c; };", "return c * 0;", false, false)]
    [InlineData("", "cbuffer C : register(b0) { float4 c; };", "float4 z = c; return 0;", false, false)]
    [InlineData("", "float4 c;", "return c;", true, true)]
    [InlineData("CBV(b1)", "float4 c;", "return c;", true, true)]
    [InlineData("CBV(b0, visibility = SHADER_VISIBILITY_VERTEX)", "cbuffer C : register(b0) { float4 c; };", "return c;", true, true)]
    [InlineData("CBV(b0), RootFlags(DENY_PIXEL_SHADER_ROOT_ACCESS)", "cbuffer C : register(b0) { float4 c; };", "return c;", true, true)]
    [InlineData("CBV(b0), RootFlags(DENY_VERTEX_SHADER_ROOT_ACCESS)", "cbuffer C : register(b0) { float4 c; };", "return c;", false, false)]
    [InlineData("SRV(t0)", "Texture2D t : register(t0);", "return t.Load(0);", true, true)]
    [InlineData("DescriptorTable(SRV(t0))", "Texture2D t : register(t0);", "return t.Load(0);", false, false)]
    [InlineData("SRV(t0)", "StructuredBuffer<float4> t : register(t0);", "return t[0];", false, false)]
    [InlineData("DescriptorTable(SRV(t0))", "Texture2D t : register(t0); SamplerState s : register(s0);", "return t.Sample(s, 0);", true, true)]
    [InlineData("DescriptorTable(SRV(t0)), StaticSampler(s0)", "Texture2D t : register(t0); SamplerState s : register(s0);", "return t.Sample(s, 0);", false, false)]
    [InlineData("DescriptorTable(SRV(t0))", "Texture2D t[3] : register(t0);", "return t[0].Load(0);", true, false)]
    [InlineData("", "Texture2D t : register(t0);", "float4 r = 1; r += t.Load(0); r *= 0; return r;", false, false)]
    [InlineData("", "cbuffer C : register(b0) { bool c; }; float4 f() { return 1; } float4 g() { return 1; }", "if (c) { return f(); } else { return g(); }", false, false)]
    [InlineData("", "cbuffer C : register(b0) { bool c; };", "if (c) { return 1; } return 1;", false, false)]
    [InlineData("", "cbuffer C : register(b0) { bool c; };", "if (c) { return 1; } return 0;", true, true)]
    [InlineData("UAV(u1)", "AppendStructuredBuffer<float4> a : register(u1);", "a.Append(1); return 0;", true, false)]
    [InlineData("UAV(u1)", "RWStructuredBuffer<float4> a : register(u1);", "a.IncrementCounter(); return 0;", true, true)]
    public void 使用するリソースとルート署名を照合する(string signature, string declarations, string body, bool dxc, bool fxc)
        => Check($"{declarations} [RootSignature(\"{signature}\")] float4 main() : SV_Target {{ {body} }}", "ps", "HL0414", dxc, fxc);

    [Theory]
    [InlineData("RWBuffer<float> a : register(u0); " + Input + " { a[0] = 1; return 0; }", true)]
    [InlineData("RWBuffer<float> a : register(u1); " + Input + " { a[0] = 1; return 0; }", false)]
    [InlineData("RWBuffer<float> a; " + Input + " { a[0] = 1; return 0; }", false)]
    [InlineData("RWBuffer<float> a : register(u0); " + Input + " { return a[0]; }", true)]
    [InlineData("RWBuffer<float> a : register(u0); " + Input + " { a[0] = a[0]; return 0; }", false)]
    [InlineData("RWBuffer<float> a : register(u0); " + Input + " { if (p.x > 0.5) a[0] = 1; return 0; }", true)]
    [InlineData("RWBuffer<float> a : register(u0); " + Input + " { if (n < 0) a[0] = 1; return 0; }", false)]
    [InlineData("RWBuffer<float> a : register(u0); " + Input + " { if (n > 4294967295) a[0] = 1; return 0; }", false)]
    [InlineData("RWBuffer<float> a : register(u0); " + Input + " { if (n == 1) { if (n == 2) a[0] = 1; } return 0; }", false)]
    [InlineData("RWBuffer<float> a : register(u0); void f() { a[0] = 1; } " + Input + " { f(); return 0; }", true)]
    [InlineData("RWBuffer<float> a : register(u0); void f() { a[0] = 1; } " + Input + " { if (n < 0) f(); return 0; }", false)]
    [InlineData("RWBuffer<int> a : register(u0); " + Input + " { InterlockedAdd(a[0], 1); return 0; }", true)]
    [InlineData("RWBuffer<float> a : register(u0); void main() { a[0] = 1; }", false)]
    [InlineData("RWBuffer<float> a : register(u0); float main() : SV_Depth { a[0] = 1; return 0; }", true)]
    [InlineData("RWBuffer<float> a : register(u1); struct O { float4 x : SV_Target0; float4 y : SV_Target1; }; O main() { a[0] = 1; return (O)0; }", true)]
    [InlineData("RWBuffer<float> a : register(u2); struct O { float4 x : SV_Target0; float4 y : SV_Target1; }; O main() { a[0] = 1; return (O)0; }", false)]
    public void 出力と同じ番号の書き込み可能なリソースを報告する(string code, bool fxc)
        => Check(code, "ps", "HL0359", dxc: false, fxc);

    [Theory]
    [InlineData("[RootSignature(\"\")] [RootSignature(\"\")] [numthreads(1, 1, 1)] void main() { }", false, true)]
    [InlineData("[numthreads(1, 1, 1)] void main() { } [numthreads(1, 1, 1)] [numthreads(1, 1, 1)] void g() { }", false, false)]
    [InlineData("[RootSignature] [numthreads(1, 1, 1)] void main() { }", true, false)]
    [InlineData("[RootSignature(1)] [numthreads(1, 1, 1)] void main() { }", true, false)]
    [InlineData("#if A\n[numthreads(1, 1, 1)]\n#else\n[numthreads(2, 1, 1)]\n#endif\nvoid main() { }", false, false)]
    public void 属性の重複とルート署名の引数を検査する(string code, bool dxc, bool fxc)
        => Check(code, "cs", dxc ? "HL0403" : "HL0369", dxc, fxc);
}
