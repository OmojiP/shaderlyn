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

    [Fact]
    public void 取り出したヘッダが現在の_DXC_と一致しない場合だけ伝える()
    {
        string root = Directory.CreateTempSubdirectory("shaderlyn-dxc-test-").FullName;

        try
        {
            string dxc = Path.Combine(root, "dxc");
            string generated = Path.Combine(root, "generated");
            string library = OperatingSystem.IsWindows() ? "dxcompiler.dll" : OperatingSystem.IsMacOS() ? "libdxcompiler.dylib" : "libdxcompiler.so";
            Directory.CreateDirectory(dxc);
            File.WriteAllText(Path.Combine(dxc, OperatingSystem.IsWindows() ? "dxc.exe" : "dxc"), string.Empty);

            void Install(string extra) => File.Move(
                WriteBinary("garbage", Content("A", "#include <enable_if>"), Content("B", extra), Content("C"), Content("D"), "dx/linalg.h", "type_traits", "vector_utils", "'defined'"),
                Path.Combine(dxc, library),
                overwrite: true);

            Install("one");
            DxcHeaderGenerator.Write(DxcHeaderGenerator.Extract(Path.Combine(dxc, library), out _)!, generated);
            Assert.Null(DxcHeaderGenerator.DescribeMismatch(generated, dxc));

            // 改行だけの違いは無視する。
            string header = Path.Combine(generated, "enable_if");
            File.WriteAllText(header, File.ReadAllText(header).Replace("\n", "\r\n", StringComparison.Ordinal));
            Assert.Null(DxcHeaderGenerator.DescribeMismatch(generated, dxc));

            Install("two");
            Assert.Contains("1 個", DxcHeaderGenerator.DescribeMismatch(generated, dxc), StringComparison.Ordinal);
            Assert.Contains("4 個", DxcHeaderGenerator.DescribeMismatch(Path.Combine(root, "missing"), dxc), StringComparison.Ordinal);

            // DXC が存在しない環境では確認しない。
            Assert.Null(DxcHeaderGenerator.DescribeMismatch(generated, Path.Combine(root, "missing")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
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
