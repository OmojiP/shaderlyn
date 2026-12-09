using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Semantics.Conditional;

// 構成によって結果が変わる #if の連なりから、ノードがどのキーワードで現れたり消えたりするかを答える。
// 互いに関係しないキーワードをまとめて有効にした構成のためにある。その木と既定の木との違いのそれぞれに、どれか 1 つのキーワードの条件を付ける。
// 違いのノードと重なる連なりが、まとめたキーワードのうち 1 つだけを見ていれば、そのキーワードの違いである。
// まとめるのは、分岐の中でマクロを定義・削除せずヘッダも取り込まないキーワードだけなので(PreprocessResult.MacroAffectingSymbols)、有効にして変わるのは、そのキーワードを見ている連なりの中だけである。
// 連なりはノードを囲んでいても (#ifdef _A の中の宣言)、ノードの中にあっても (文の途中で分かれる形) よい。
// 言えないときは言わない。重なる連なりが無い、2 つ以上のキーワードを見ている、どのキーワードで変わるのか分からないマクロを見ている、のどれかなら null を返す。
// 呼び出し側はその構成を使わず、キーワードを 1 つずつ展開し直す。
internal sealed class KeywordRegionIndex
{
    private readonly Dictionary<string, List<KeywordRegion>> _byFile = new(StringComparer.Ordinal);

    // 索引を作る。
    // regions は展開が記録した連なり。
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

    // ノードと重なる連なりから、そのノードを変えたキーワードを求める。
    // memberOf は連なりが見ているキーワードを、まとめたキーワードのどれに数えるかを答える処理。数えなければ null。
    // 有効にしたキーワードと同時には有効にならないキーワードも、そのキーワードに数える(_ADDITIONAL_LIGHTS を有効にすると、同じ行の _ADDITIONAL_LIGHTS_VERTEX の分岐は並べずに外れる)。
    // 1 つに決まればそのキーワード。決まらなければ null。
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

    // 連なりがノードと重なるか、空白だけを挟んで接しているかを判定する。
    // region は連なり。
    // source はノードのファイル。
    // 重なるか接していれば true。
    // 接している連なりも、ノードの境目を変えうる。HDRP の #if !defined(_DEPTHOFFSET_ON) は関数の前の [earlydepthstencil] だけを囲む。
    // 有効にすると関数は void から始まり、連なりとは重ならない。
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

    // その範囲が空白だけかを判定する。
    // source は対象のファイル。
    // start は範囲の始まり。
    // end は範囲の終わり (含まない)。
    // 空白だけなら true。
    private static bool IsBlank(SourceText source, int start, int end)
        => start <= end
           && end <= source.Content.Length
           && source.AsSpan(TextSpan.FromBounds(start, end)).IsWhiteSpace();
}
