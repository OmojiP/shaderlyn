using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Rules;

/// <summary>コンパイラの組。木をコンパイルするコンパイラと、ある書き方を誤りにするコンパイラを表す。</summary>
[Flags]
internal enum HlslCompilerSet
{
    /// <summary>どれでもない。</summary>
    None = 0,

    /// <summary>DXC。</summary>
    Dxc = 1,

    /// <summary>FXC。</summary>
    Fxc = 2,

    /// <summary>DXC と FXC。</summary>
    Both = Dxc | Fxc,
}

/// <summary><see cref="HlslCompilerSet"/> の補助。</summary>
internal static class HlslCompilerSets
{
    /// <summary>木をコンパイルするコンパイラ。</summary>
    /// <param name="language">木の言語の設定。</param>
    /// <returns>コンパイラの組。方言の指定が存在しない場合は DXC。</returns>
    public static HlslCompilerSet Of(HlslLanguageOptions language)
        => language.Dialects.IsDefaultOrEmpty
            ? HlslCompilerSet.Dxc
            : language.Dialects.Aggregate(HlslCompilerSet.None, (all, d) => all | (d.Compiler == HlslCompiler.Fxc ? HlslCompilerSet.Fxc : HlslCompilerSet.Dxc));

    /// <summary>木をコンパイルするコンパイラのうち片方だけが誤りにする場合に、文の末尾に添えるコンパイラの名前。</summary>
    /// <param name="rejecting">誤りにするコンパイラ。</param>
    /// <param name="compilers">木をコンパイルするコンパイラ。</param>
    /// <returns><c> (DXC)</c> か <c> (FXC)</c>。どちらも誤りにするか、コンパイラが 1 つだけの場合は空。</returns>
    public static string Suffix(this HlslCompilerSet rejecting, HlslCompilerSet compilers)
        => (rejecting & compilers) == HlslCompilerSet.Both || compilers != HlslCompilerSet.Both
            ? string.Empty
            : rejecting.HasFlag(HlslCompilerSet.Dxc) ? " (DXC)" : " (FXC)";
}
