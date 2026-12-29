using System.Text;
using Shaderlyn.Cli;

namespace Shaderlyn.Tests;

/// <summary>DXC に組み込まれたヘッダを取り出す処理 (<c>--dxc-generate</c>) の検証。</summary>
/// <remarks>dxcompiler の中と同じ並び (ヘッダの中身が続き、その直後に名前がアルファベット順に並ぶ) のファイルを作って確かめる。</remarks>
public sealed class DxcHeaderGeneratorTests
{
    /// <summary>ヘッダの中身。100 バイト以上の複数行で、<c>#</c> を含む。</summary>
    private static string Content(string guard, string extra = "")
        => $"//===----------------------------------------------------------------------===//\n#ifndef {guard}\n#define {guard}\n{extra}\n#endif // {guard}\n";

    [Fact]
    public void 中身の並び順と名前の並びを対応させ_並びに無い名前は取り込みから補う()
    {
        string linalg = Content("_HLSL_DX_LINALG_H_", "#include <enable_if>");
        string enableIf = Content("__HLSL_ENABLE_IF");
        string typeTraits = Content("__HLSL_TYPE_TRAITS");
        string vectorUtils = Content("__HLSL_VECTOR_UTILS");

        // enable_if はほかの文字列と共有されて、名前の並びに現れない (DXC 1.10 の dxcompiler と同じ)。
        string path = WriteBinary(
            "garbage", "<scratch space>", linalg, enableIf, typeTraits, vectorUtils,
            "dx/linalg.h", "type_traits", "vector_utils", "'defined'");

        try
        {
            IReadOnlyList<DxcHeaderGenerator.Header>? headers = DxcHeaderGenerator.Extract(path, out string? error);

            Assert.Null(error);
            Assert.NotNull(headers);
            Assert.Equal(["dx/linalg.h", "enable_if", "type_traits", "vector_utils"], headers.Select(h => h.Name));
            Assert.Equal([linalg, enableIf, typeTraits, vectorUtils], headers.Select(h => h.Content));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 組み込みのヘッダが無ければ取り出さない()
    {
        string path = WriteBinary("garbage", "float", "int", "uint", "<scratch space>");

        try
        {
            Assert.Null(DxcHeaderGenerator.Extract(path, out string? error));
            Assert.NotNull(error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>文字列を NUL で区切り、アラインメントの NUL を挟んで書いたファイルを作る。</summary>
    private static string WriteBinary(params string[] strings)
    {
        string path = Path.GetTempFileName();
        using FileStream stream = File.Create(path);

        stream.Write([0x4d, 0x5a, 0x90, 0x00]);

        foreach (string text in strings)
        {
            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.Write(new byte[4 - (text.Length % 4) + 4]);
        }

        return path;
    }
}
