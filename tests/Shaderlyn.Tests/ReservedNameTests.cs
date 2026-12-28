namespace Shaderlyn.Tests;

/// <summary>予約語と組み込みの型の名前を使用した宣言 (HL0387) と、修飾子の重複 (HL0358) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 (シェーダーモデル 6.0、HLSL 2021) と FXC 10.1 (5.0) の結果。</remarks>
public sealed class ReservedNameTests
{
    /// <summary>局所変数・グローバル変数・仮引数・関数・構造体・フィールドの順に、誤りになる場所を <c>x</c> で表す。</summary>
    [Theory]
    [InlineData("point", "xxxxxx", "xxxxxx")]
    [InlineData("technique", "xxxxxx", "xxxxxx")]
    [InlineData("char", "xxxxxx", "------")]
    [InlineData("pass", "------", "xxxxxx")]
    [InlineData("PASS", "------", "xxxxxx")]
    [InlineData("Decl", "------", "xxxxxx")]
    [InlineData("String", "------", "xxxxxx")]
    [InlineData("STRING", "------", "------")]
    [InlineData("RasterizerOrderedTexture3D", "-x-xx-", "xxxxxx")]
    [InlineData("texture", "------", "xxxxxx")]
    [InlineData("half", "-x-xx-", "-x-xx-")]
    [InlineData("float4", "-x-xx-", "-x-xx-")]
    [InlineData("uint64_t", "-x-xx-", "------")]
    [InlineData("uint32_t", "-x-xx-", "------")]
    [InlineData("sampler", "-x-xx-", "xxxxxx")]
    [InlineData("Texture2D", "-x-xx-", "xxxxxx")]
    [InlineData("SamplerState", "----x-", "xxxxxx")]
    [InlineData("sample", "----x-", "------")]
    [InlineData("position", "------", "------")]
    public void 場所ごとに使用できない名前を報告する(string name, string dxc, string fxc)
    {
        string[] codes =
        [
            $"float4 main() : SV_Target {{ float {name} = 1; return 0; }}",
            $"static float {name} = 1; float4 main() : SV_Target {{ return 0; }}",
            $"float f(float {name}) {{ return 1; }} float4 main() : SV_Target {{ return f(1); }}",
            $"float {name}(float a) {{ return 1; }} float4 main() : SV_Target {{ return 0; }}",
            $"struct {name} {{ float a; }}; float4 main() : SV_Target {{ return 0; }}",
            $"struct S {{ float {name}; }}; float4 main() : SV_Target {{ return 0; }}",
        ];

        Assert.Equal(dxc, string.Concat(codes.Select(c => HlslFileAnalysis.Count(c, "ps", fxc: false, "HL0387") == 1 ? 'x' : '-')));
        Assert.Equal(fxc, string.Concat(codes.Select(c => HlslFileAnalysis.Count(c, "ps", fxc: true, "HL0387") == 1 ? 'x' : '-')));
    }

    /// <summary>ディスクリプタヒープの名前は、シェーダーモデル 6.6 以降の DXC で、関数・構造体・名前空間の外の変数と関数に使用できない。</summary>
    [Theory]
    [InlineData("Texture2D ResourceDescriptorHeap[];", "ps_6_6", 1)]
    [InlineData("SamplerState SamplerDescriptorHeap;", "ps_6_9", 1)]
    [InlineData("float ResourceDescriptorHeap() { return 1; }", "ps_6_6", 1)]
    [InlineData("cbuffer C { float ResourceDescriptorHeap; }", "ps_6_6", 1)]
    [InlineData("Texture2D ResourceDescriptorHeap[];", "ps_6_5", 0)]
    [InlineData("struct ResourceDescriptorHeap { float a; };", "ps_6_6", 0)]
    [InlineData("float f(float ResourceDescriptorHeap) { return 1; }", "ps_6_6", 0)]
    public void ディスクリプタヒープの名前の宣言を報告する(string declaration, string target, int expected)
        => Assert.Equal(expected, HlslFileAnalysis.Count(declaration + " float4 main() : SV_Target { return 0; }", target, fxc: false, "HL0387"));

    /// <summary>同じ修飾子の重複は、FXC ではすべて、DXC では仮引数の <c>in</c>・<c>out</c>・<c>inout</c> だけが誤りになる。</summary>
    [Theory]
    [InlineData("static const const float a = 1;", 0, 1)]
    [InlineData("static static float a;", 0, 1)]
    [InlineData("void f(in in float a) { }", 1, 1)]
    [InlineData("void f(inout inout float a) { }", 1, 1)]
    [InlineData("static const float a = 1;", 0, 0)]
    public void 修飾子の重複を報告する(string declaration, int dxc, int fxc)
    {
        string code = declaration + " float4 main() : SV_Target { return 0; }";
        Assert.Equal(dxc, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0358"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0358"));
    }

    /// <summary>FXC では、<c>snorm</c>・<c>unorm</c>・<c>unsigned</c> を型の直前に書く必要がある。</summary>
    [Theory]
    [InlineData("snorm row_major float2x2 a;", 1)]
    [InlineData("unsigned const int a;", 1)]
    [InlineData("row_major snorm float2x2 a;", 0)]
    [InlineData("const unsigned int a;", 0)]
    public void 型の直前に書いていない修飾子はFXCでだけ報告する(string declaration, int fxc)
    {
        string code = declaration + " float4 main() : SV_Target { return 0; }";
        Assert.Equal(0, HlslFileAnalysis.Count(code, "ps", fxc: false, "HL0358"));
        Assert.Equal(fxc, HlslFileAnalysis.Count(code, "ps", fxc: true, "HL0358"));
    }
}
