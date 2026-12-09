using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Unity;

// #pragma kernel が宣言する、コンピュートシェーダーの入口 1 つ分。
// Name はカーネルの名前。
// Macros はそのカーネルをコンパイルするときにだけ定義されるマクロ。値を書かない指定は 1 とみなす。
// NameToken はカーネル名のトークン。診断の位置に使う。
internal readonly record struct ComputeKernel(
    string Name,
    ImmutableDictionary<string, string> Macros,
    ShaderSyntaxToken NameToken);

/// <summary><c>#pragma kernel</c> を、展開が始まる前に読み取る。</summary>
/// <remarks>
/// <para>
/// Unity はカーネルごとに別々にコンパイルする。
/// <c>#pragma kernel</c> はカーネル名の後ろにマクロ定義を並べられ、
/// そのカーネルのコンパイル中だけ定義される。
/// </para>
/// <code>
/// #pragma kernel Deferred_Direct_Fptl  SHADE_OPAQUE_ENTRY=Deferred_Direct_Fptl
/// #pragma kernel KSampleCopy4_1_x_8    KERNEL_NAME41=KSampleCopy4_1_x_8  KERNEL_SIZE=8
/// </code>
/// <para>
/// これを読まないと、関数名や配列長がマクロのままになる。
/// 実測では、Unity 同梱の <c>.compute</c> 192 件を
/// マクロ抜きで解析すると 123 件の「エントリポイントが見つかりません」と
/// 77 件の構文エラーが出た。どれも誤検出である。
/// </para>
/// <para>
/// 展開する前に決まっていなければならないので、
/// 字句解析したトークン列から読む。<c>#pragma multi_compile</c> の
/// シンボルを先に拾うのと同じ理由である (<see cref="ShaderSymbols"/>)。
/// </para>
/// </remarks>
internal static class ComputeKernels
{
    // トークン列から #pragma kernel を集める。
    // tokens は展開前のトークン列。
    // 現れた順のカーネル。1 つも無ければ空。
    // 同じ名前のカーネルが 2 度書かれていても、書かれた分だけ返す。重複はそれ自体が誤りであり、ここで何も伝えずに 1 つにまとめると見えなくなる。
    public static ImmutableArray<ComputeKernel> Collect(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        ImmutableArray<ComputeKernel>.Builder kernels = ImmutableArray.CreateBuilder<ComputeKernel>();

        for (int i = 0; i < tokens.Length; i++)
        {
            if (!IsKernelPragma(tokens, i) || i + 3 >= tokens.Length)
            {
                continue;
            }

            ShaderSyntaxToken nameToken = tokens[i + 3];

            if (nameToken.Kind != ShaderSyntaxKind.IdentifierToken || nameToken.IsAtLineStart)
            {
                continue;
            }

            kernels.Add(new ComputeKernel(
                nameToken.Text,
                ReadMacros(tokens, i + 4),
                nameToken));
        }

        return kernels.ToImmutable();
    }

    // その位置から #pragma kernel が始まっているかを判定する。
    // index は判定する位置。
    // 始まっていれば true。
    private static bool IsKernelPragma(ImmutableArray<ShaderSyntaxToken> tokens, int index)
        => tokens[index].Kind == ShaderSyntaxKind.HashToken
           && tokens[index].IsAtLineStart
           && index + 2 < tokens.Length
           && tokens[index + 1].Kind == ShaderSyntaxKind.IdentifierToken
           && tokens[index + 1].Text == "pragma"
           && tokens[index + 2].Kind == ShaderSyntaxKind.IdentifierToken
           && tokens[index + 2].Text == "kernel";

    // カーネル名の後ろに並んだマクロ定義を読む。
    // start はカーネル名の次の位置。
    // 読み取ったマクロ。
    // NAME=VALUE と NAME の 2 つの形がある。値を書かない形は 1 とみなす。C コンパイラの -D と同じ規則である。
    private static ImmutableDictionary<string, string> ReadMacros(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start)
    {
        ImmutableDictionary<string, string>.Builder macros =
            ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

        // 行の終わりまでが引数である。
        for (int i = start; i < tokens.Length && !tokens[i].IsAtLineStart; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            string name = tokens[i].Text;

            if (i + 2 < tokens.Length
                && !tokens[i + 1].IsAtLineStart
                && tokens[i + 1].Kind == ShaderSyntaxKind.EqualsToken
                && !tokens[i + 2].IsAtLineStart)
            {
                macros[name] = tokens[i + 2].Text;
                i += 2;
                continue;
            }

            macros[name] = "1";
        }

        return macros.ToImmutable();
    }
}
