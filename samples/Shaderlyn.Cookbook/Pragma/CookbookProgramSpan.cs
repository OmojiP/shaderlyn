using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Unity;

namespace Shaderlyn.Cookbook;

// コードブロック単位で報告するときに使う共通の判断。
// コードブロックには「指すべき 1 行」が無い。「このブロックに #pragma が無い」はブロック全体に対する指摘である。
// .compute のような HLSL 単体ファイルには囲む HLSLPROGRAM が無いので、その場合はファイルの先頭を指す。
internal static class CookbookProgramSpan
{
    // コードブロックを指す範囲を返す。
    // program は対象のコードブロック。
    // 報告に使う範囲。
    public static TextSpan Of(AnalyzedProgram program)
        => program.GetUnityBlock()?.Block?.Span ?? new TextSpan(0, 0);

    // コードブロックを利用者に示す呼び名を返す。
    // program は対象のコードブロック。
    // Pass 名、カーネル名、いずれも無ければ既定の呼び名。
    public static string Describe(AnalyzedProgram program)
        => program.GetUnityBlock()?.PassName ?? program.KernelName ?? "このコードブロック";
}
