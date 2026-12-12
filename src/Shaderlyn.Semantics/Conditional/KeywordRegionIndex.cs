using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Semantics.Conditional;

/// <summary>既定の木とキーワードをまとめた木との差分を、個々のキーワードに対応付ける。</summary>
/// <remarks>
/// 差分ノードと重なる <c>#if</c> 領域の参照から、一つに特定できる場合だけ条件を返す。
/// 複数の候補や由来不明のマクロがあれば <see langword="null"/> を返し、呼び出し側がキーワード別に再展開する。
/// マクロや取り込みを変更するキーワードはグループ化の対象外。
/// </remarks>
internal sealed class KeywordRegionIndex
{
    private readonly Dictionary<string, List<KeywordRegion>> _byFile = new(StringComparer.Ordinal);

    /// <summary>索引を作る。</summary>
    /// <param name="regions">展開が記録した連なり。</param>
    public KeywordRegionIndex(ImmutableArray<KeywordRegion> regions)
    {
        if (regions.IsDefaultOrEmpty)
        {
            return;
        }

        foreach (KeywordRegion region in regions)
        {
            if (!_byFile.TryGetValue(region.FilePath, out List<KeywordRegion>? list))
            {
                list = [];
                _byFile[region.FilePath] = list;
            }

            list.Add(region);
        }
    }

    /// <summary>ノードと重なる連なりから、そのノードを変えたキーワードを求める。</summary>
    /// <param name="node">対象のノード。</param>
    /// <param name="memberOf">
    /// 連なりが見ているキーワードを、まとめたキーワードのどれに数えるかを答える処理。数えなければ <see langword="null"/>。
    /// 有効にしたキーワードと同時には有効にならないキーワードも、そのキーワードに数える
    /// (<c>_ADDITIONAL_LIGHTS</c> を有効にすると、同じ行の <c>_ADDITIONAL_LIGHTS_VERTEX</c> の分岐は並べずに外れる)。
    /// </param>
    /// <returns>1 つに決まればそのキーワード。決まらなければ <see langword="null"/>。</returns>
    public string? Attribute(ShaderSyntaxNode node, Func<string, string?> memberOf)
    {
        if (node.Source is not { } source || !_byFile.TryGetValue(source.FilePath, out List<KeywordRegion>? regions))
        {
            return null;
        }

        string? found = null;

        foreach (KeywordRegion region in regions)
        {
            if (!Touches(region, node, source))
            {
                continue;
            }

            if (region.DependsOnMacros)
            {
                return null;
            }

            foreach (string symbol in region.Symbols)
            {
                if (memberOf(symbol) is not { } member)
                {
                    continue;
                }

                if (found is not null && !string.Equals(found, member, StringComparison.Ordinal))
                {
                    return null;
                }

                found = member;
            }
        }

        return found;
    }

    /// <summary>連なりがノードと重なるか、空白だけを挟んで接しているかを判定する。</summary>
    /// <param name="region">連なり。</param>
    /// <param name="node">ノード。</param>
    /// <param name="source">ノードのファイル。</param>
    /// <returns>重なるか接していれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 接している連なりも、ノードの境目を変えうる。HDRP の <c>#if !defined(_DEPTHOFFSET_ON)</c> は
    /// 関数の前の <c>[earlydepthstencil]</c> だけを囲む。有効にすると関数は <c>void</c> から始まり、連なりとは重ならない。
    /// </remarks>
    private static bool Touches(KeywordRegion region, ShaderSyntaxNode node, SourceText source)
    {
        if (region.End > node.Span.Start && node.Span.End > region.Start)
        {
            return true;
        }

        return region.End <= node.Span.Start
            ? IsBlank(source, region.End, node.Span.Start)
            : IsBlank(source, node.Span.End, region.Start);
    }

    /// <summary>その範囲が空白だけかを判定する。</summary>
    /// <param name="source">対象のファイル。</param>
    /// <param name="start">範囲の始まり。</param>
    /// <param name="end">範囲の終わり (含まない)。</param>
    /// <returns>空白だけなら <see langword="true"/>。</returns>
    private static bool IsBlank(SourceText source, int start, int end)
        => start <= end
           && end <= source.Content.Length
           && source.AsSpan(TextSpan.FromBounds(start, end)).IsWhiteSpace();
}
