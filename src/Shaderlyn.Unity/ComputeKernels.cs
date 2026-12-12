using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Unity;

/// <summary> <c>#pragma kernel</c> が宣言する、コンピュートシェーダーの入口 1 つ分。</summary>
/// <param name="Name">カーネルの名前。</param>
/// <param name="Macros">そのカーネルをコンパイルするときにだけ定義されるマクロ。値を書かない指定は <c>1</c> とみなす。</param>
/// <param name="NameToken">カーネル名のトークン。診断の位置に使う。</param>
internal readonly record struct ComputeKernel(
    string Name,
    ImmutableDictionary<string, string> Macros,
    ShaderSyntaxToken NameToken);

/// <summary>前処理前のトークンから、<c>#pragma kernel</c> の名前とカーネル固有のマクロを読み取る。</summary>
/// <remarks>Unity はカーネルごとに別々にコンパイルするため、関数名や配列長に使用する定義を、そのカーネルの展開前に用意する。</remarks>
internal static class ComputeKernels
{
    /// <summary>トークン列から <c>#pragma kernel</c> を集める。</summary>
    /// <param name="tokens">展開前のトークン列。</param>
    /// <returns>現れた順のカーネル。1 つも無ければ空。</returns>
    /// <remarks>同じ名前のカーネルが 2 度書かれていても、書かれた分だけ返す。重複はそれ自体が誤りであり、ここで何も伝えずに 1 つにまとめると見えなくなる。</remarks>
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

    /// <summary>その位置から <c>#pragma kernel</c> が始まっているかを判定する。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="index">判定する位置。</param>
    /// <returns>始まっていれば <see langword="true"/>。</returns>
    private static bool IsKernelPragma(ImmutableArray<ShaderSyntaxToken> tokens, int index)
        => tokens[index].Kind == ShaderSyntaxKind.HashToken
           && tokens[index].IsAtLineStart
           && index + 2 < tokens.Length
           && tokens[index + 1].Kind == ShaderSyntaxKind.IdentifierToken
           && tokens[index + 1].Text == "pragma"
           && tokens[index + 2].Kind == ShaderSyntaxKind.IdentifierToken
           && tokens[index + 2].Text == "kernel";

    /// <summary>カーネル名の後ろに並んだマクロ定義を読む。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start">カーネル名の次の位置。</param>
    /// <returns>読み取ったマクロ。</returns>
    /// <remarks> <c>NAME=VALUE</c> と <c>NAME</c> の 2 つの形がある。値を書かない形は <c>1</c> とみなす。C コンパイラの <c>-D</c> と同じ規則である。</remarks>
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
