using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules.Slang;

/// <summary>ファイルの Slang の言語のバージョン。</summary>
internal static partial class SlangLanguageVersion
{
    /// <summary>ノードのあるファイルの言語のバージョン。<c>#language</c>、設定ファイルの <c>slang: version</c> の順に優先する。</summary>
    /// <remarks>指令はプリプロセス後のトークンに含まれないため、テキストから取得する。</remarks>
    public static int Of(ShaderCompilation compilation, ShaderSyntaxNode node)
        => (node.FirstToken?.Source is { } source && Directive().Match(source.ToString()) is { Success: true } match ? SlangEnvironment.NumberOf(match.Groups[1].Value) : null)
           ?? (compilation.Environment as SlangEnvironment)?.LanguageVersion ?? 2025;

    [GeneratedRegex(@"^\s*#\s*lang(?:uage)?\s+(?:slang\s+)?(\w+)", RegexOptions.Multiline)]
    private static partial Regex Directive();
}
