using System.Collections.Concurrent;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary><c>#include</c> の展開結果と、キャッシュから再適用する前処理の状態変更。</summary>
/// <param name="Tokens">出力に追加したトークン。</param>
/// <param name="MacroChanges">マクロの変更。<see langword="null"/> は削除。</param>
/// <param name="ConditionallyDefined">条件付きで定義された名前。</param>
/// <param name="Pragmas">展開中の <c>#pragma</c>。</param>
/// <param name="Diagnostics">展開中の診断。</param>
/// <param name="ConditionalRegions">展開の先頭からの相対位置で表した条件付き範囲。</param>
/// <param name="ConditionalIdentifiers">条件で参照した識別子。</param>
/// <param name="SkippedIdentifiers">非活性領域の識別子。</param>
/// <param name="ExpandedRootMacros">展開で使用した解析対象ファイルの条件付きマクロ。再適用時に分岐を並べられるか再判定する。</param>
/// <param name="DeclinedBothBranchSymbols">両分岐を残せなかった条件のシンボル。</param>
/// <param name="BothBranchDeclines">両分岐を残せなかった理由。</param>
/// <param name="MergedSymbols">両分岐を並べた条件のシンボル。</param>
/// <param name="MergedRegions">両分岐を並べた領域。</param>
/// <param name="KeywordRegions">構成によって結果が変わる <c>#if</c> から <c>#endif</c> までの領域。</param>
/// <param name="MacroAffectingSymbols">マクロ定義や取り込みを切り替えたキーワード。</param>
/// <param name="MacroKeywordChanges">マクロと、その定義・削除を切り替えたキーワードの組。</param>
/// <param name="UnknownMacroSources">定義・削除を切り替えたキーワードを特定できないマクロ。</param>
/// <param name="CodeIdentifiers">コードの識別子。再適用時のマクロの記録で数え直す。</param>
/// <param name="HeaderDefinitionChanges">順に再適用するヘッダの条件付き定義。<see langword="null"/> は削除。</param>
/// <param name="MergedMacros">並べた分岐で定義したマクロと、その分岐の条件のシンボル。</param>
/// <param name="MergedMacroConflicts">並べた分岐のマクロがコードで使用されたシンボル。</param>
/// <param name="Includes">展開中の <c>#include</c>。</param>
/// <param name="ResolvedIncludes">解決できた取り込み先のパス。</param>
/// <param name="UnresolvedIncludes">解決できなかった取り込みのパス。</param>
public sealed record IncludeExpansion(
    ImmutableArray<ShaderSyntaxToken> Tokens,
    ImmutableArray<KeyValuePair<string, MacroDefinition?>> MacroChanges,
    ImmutableArray<string> ConditionallyDefined,
    ImmutableArray<PragmaDirective> Pragmas,
    ImmutableArray<Diagnostic> Diagnostics,
    ImmutableArray<ConditionalTokenRange> ConditionalRegions,
    ImmutableArray<ShaderSyntaxToken> ConditionalIdentifiers,
    ImmutableArray<string> SkippedIdentifiers,
    ImmutableArray<string> ExpandedRootMacros,
    ImmutableArray<string> DeclinedBothBranchSymbols,
    ImmutableArray<BothBranchDecline> BothBranchDeclines,
    ImmutableArray<string> MergedSymbols,
    ImmutableArray<MergedRegion> MergedRegions,
    ImmutableArray<KeywordRegion> KeywordRegions,
    ImmutableArray<string> MacroAffectingSymbols,
    ImmutableArray<KeyValuePair<string, string>> MacroKeywordChanges,
    ImmutableArray<string> UnknownMacroSources,
    ImmutableArray<string> CodeIdentifiers,
    ImmutableArray<KeyValuePair<string, ConditionalDefinitions?>> HeaderDefinitionChanges,
    ImmutableArray<KeyValuePair<string, ImmutableArray<string>>> MergedMacros,
    ImmutableArray<string> MergedMacroConflicts,
    ImmutableArray<IncludeReference> Includes,
    ImmutableArray<string> ResolvedIncludes,
    ImmutableArray<string> UnresolvedIncludes)
{
    /// <summary>この展開が読んだ名前と、読んだときの状態。これが同じなら結果も同じである。</summary>
    public IncludeReadSet Reads { get; init; } = IncludeReadSet.Empty;

    /// <summary>
    /// 利用者が書いたヘッダの非活性領域に現れた識別子。位置を持つ (<see cref="PreprocessResult.SkippedUserHeaderIdentifiers"/>)。
    ///  <see cref="SkippedIdentifiers"/> には含まない。
    /// </summary>
    public ImmutableArray<ShaderSyntaxToken> SkippedUserIdentifiers { get; init; } = [];

    /// <summary>この展開の中で初めて取り込んだファイルと、取り込んだ側のファイルと、そのときの条件。</summary>
    public ImmutableArray<FirstInclusion> FirstInclusions { get; init; } = [];

    /// <summary>この展開の中で、<c>#pragma once</c> かインクルードガードのために 2 度目の取り込みを飛ばしたファイルと、そのときの条件。</summary>
    public ImmutableArray<KeyValuePair<string, SymbolCondition>> SkippedReincludes { get; init; } = [];

    /// <summary>この展開の中で到達した、読んでいる <c>#error</c> の位置。</summary>
    public ImmutableArray<Location> ReachedErrorDirectives { get; init; } = [];

    /// <summary>この展開の中で、並べた分岐の中で到達した <c>#error</c> の位置と、その分岐の条件。</summary>
    public ImmutableArray<KeyValuePair<Location, SymbolCondition>> ConditionalErrorDirectives { get; init; } = [];

    /// <summary>巻き上げでは補えない理由で並べなかったシンボル。</summary>
    /// <remarks>使い回したときに、ほかの並べなかったシンボルと区別して、補えたかの判断 (並べたものとして数え直すか) から外す。</remarks>
    internal ImmutableArray<string> FirmDeclines { get; init; } = [];

    /// <summary>巻き上げで補えるかもしれない理由で並べなかったシンボルと、その領域で定義したマクロ。</summary>
    internal ImmutableArray<KeyValuePair<string, ImmutableArray<string>>> HoistableDeclines { get; init; } = [];

    /// <summary>巻き上げ以外で展開したマクロの名前。使い回したときに、補える対象のマクロなら「補えなかった使用」として数える。</summary>
    internal ImmutableArray<string> UnhoistedExpansions { get; init; } = [];

    /// <summary>補えたかが決まるまで記録を待った、同時に有効にする組。</summary>
    internal ImmutableArray<DeferredCombination> DeferredCombinations { get; init; } = [];

    /// <summary>補えたかが決まるまで並べ直しを待った、並べた分岐のマクロの読み取り。</summary>
    internal ImmutableArray<DeferredConflict> DeferredConflicts { get; init; } = [];

    /// <summary>値の出どころが付いたリテラルとしてコードに出した、値を持つシンボル。</summary>
    internal ImmutableArray<string> ValueConstantSymbols { get; init; } = [];

    /// <summary>条件ごとの定数のマクロとしてリテラルに残したマクロ。</summary>
    internal ImmutableArray<string> ConstantMacros { get; init; } = [];

    /// <summary>条件ごとの定数のマクロを展開したリテラルを <c>##</c> でつないだか <c>#</c> で文字列にした、そのマクロ。</summary>
    internal ImmutableArray<string> PastedConstantMacros { get; init; } = [];

    /// <summary>値の出どころが付いたリテラルを <c>##</c> でつないだか <c>#</c> で文字列にした、値を持つシンボル。</summary>
    internal ImmutableArray<string> PastedValueSymbols { get; init; } = [];

    /// <summary>
    /// この展開が変えたマクロの、条件付きのマクロ表の最後の状態 (<see cref="MacroChanges"/> と同じ名前)。条件付きで覚えていない名前は入らない。
    /// </summary>
    internal ImmutableDictionary<string, ImmutableArray<ConditionalTableDefinition>> ConditionalTableChanges { get; init; } =
        ImmutableDictionary<string, ImmutableArray<ConditionalTableDefinition>>.Empty;

    /// <summary>
    /// <see cref="ConditionallyDefined"/> のうち、この展開の中では並べなかった領域の中だけで定義・削除した名前と、その領域の条件のシンボル。
    /// ここに無い名前は、並べなかった領域の外でも定義・削除した。
    /// </summary>
    internal ImmutableDictionary<string, ImmutableHashSet<string>> UnmergedDefinitionSymbols { get; init; } =
        ImmutableDictionary<string, ImmutableHashSet<string>>.Empty;

    /// <summary>この展開の中で、マクロを定義・削除した位置を囲む並べなかった領域の条件のシンボル。どのキーワードで変わるのか分からない領域があったマクロは <see langword="null"/>。</summary>
    internal ImmutableArray<KeyValuePair<string, ImmutableHashSet<string>?>> UnmergedChoiceSymbols { get; init; } = [];
}

/// <summary>条件付きのマクロ表の、1 つの名前の書き換え 1 つ。</summary>
/// <param name="Condition">書き換えた条件。後ろの書き換えの条件と重なる構成では、後ろの書き換えが優先する。</param>
/// <param name="Definition">定義。その構成で定義されていない場合は <see langword="null"/>。</param>
internal readonly record struct ConditionalTableDefinition(SymbolCondition Condition, MacroDefinition? Definition);

/// <summary>巻き上げで補えるかもしれない領域で求めた、同時に有効にする組。補えなかった場合にだけ記録する。</summary>
/// <param name="Symbols">その領域の条件のシンボル。どれも補えたら記録しない。</param>
/// <param name="Combination">同時に有効にする組。</param>
/// <param name="Directive">組を求めた指令名のトークン。</param>
internal readonly record struct DeferredCombination(ImmutableArray<string> Symbols, ImmutableArray<string> Combination, ShaderSyntaxToken Directive);

/// <summary>
/// 巻き上げで補えるかもしれない領域の条件が、並べた分岐で定義したマクロを読んだ。補えなかった場合にだけ並べ直す。
/// </summary>
/// <param name="RegionSymbols">その領域 (と囲む同じ種類の領域) の条件のシンボル。どれも補えたら並べ直さない。</param>
/// <param name="Conflicts">並べ直すシンボル (マクロを定義した並べた分岐の条件のシンボル)。</param>
internal readonly record struct DeferredConflict(ImmutableArray<string> RegionSymbols, ImmutableArray<string> Conflicts);

/// <summary>
/// ファイルを初めて取り込んだときの記録。
/// </summary>
/// <param name="FilePath">取り込んだファイル。</param>
/// <param name="IncludingFilePath">取り込みを書いたファイル。</param>
/// <param name="Condition">そのときの条件。</param>
public readonly record struct FirstInclusion(string FilePath, string IncludingFilePath, SymbolCondition Condition);

/// <summary>条件付きで覚えたマクロの定義 1 つ。</summary>
/// <param name="Condition">その定義が有効な条件。</param>
/// <param name="Definition">定義。</param>
public readonly record struct ConditionalDefinition(SymbolCondition Condition, MacroDefinition Definition);

/// <summary>1 つの名前の、条件付きで覚えたマクロの定義。</summary>
/// <param name="Definitions">定義と、それぞれが有効な条件。どの定義も有効でない構成では、その名前は定義されていない。</param>
/// <param name="Current">
/// 最後に書いたときにマクロ表に入れた定義。<c>#undef</c> した場合は <see langword="null"/>。
///  マクロ表がこれと違えば、記録の後に別の書き換え (解析しているファイルの再定義など) があったので、記録は古い。
/// </param>
public sealed record ConditionalDefinitions(ImmutableArray<ConditionalDefinition> Definitions, MacroDefinition? Current)
{
    /// <summary>定義に、キーワードそのもの (有効なら 1 と定義される) を含めているか。</summary>
    /// <remarks>
    /// キーワードの名前は、ふだんは「キーワードそのもの ∨ 定義した条件」として読む。
    /// 並べた分岐で <c>#undef</c> したキーワードは、その読み方では表せないので、キーワードそのものも定義の 1 つとして縮める。
    /// </remarks>
    public bool IncludesKeyword { get; init; }
}

/// <summary>1 つの取り込みの展開が、書く前に読んだ名前と、読んだときの状態。</summary>
/// <param name="Macros">読んだマクロの名前。</param>
/// <param name="ConditionallyDefined">読んだ「条件の中で定義された名前」。</param>
/// <param name="HeaderDefinitions">読んだヘッダの定義の名前。</param>
/// <param name="Digest">読んだときの各名前の状態をまとめた値。</param>
public sealed record IncludeReadSet(
    ImmutableArray<string> Macros,
    ImmutableArray<string> ConditionallyDefined,
    ImmutableArray<string> HeaderDefinitions,
    ulong Digest)
{
    /// <summary>何も読んでいない。</summary>
    public static IncludeReadSet Empty { get; } = new([], [], [], 0);
}

/// <summary><c>#include</c> の展開結果と状態差分を、互換性のある前処理状態で再利用する。</summary>
/// <remarks>
/// まずマクロ表全体のハッシュで検索し、外れた場合は展開が参照した名前だけを照合する (<see cref="TrackedTable{TValue}"/>)。
/// 後者は無関係なキーワードが変わるバリアントにも使える。Unity 同梱の 401 ファイルでは展開 CPU 時間が半減した。
/// 状態差分は展開前にどのファイルを参照していたかに依存しない形で記録する。
/// </remarks>
public sealed class IncludeCache
{
    private readonly ConcurrentDictionary<IncludeCacheKey, IncludeExpansion> _entries = new();

    /// <summary>覚えている展開の数。</summary>
    public int Count => _entries.Count;

    private int _hits;
    private int _misses;

    /// <summary>使い回せた回数。</summary>
    /// <remarks>
    /// このキャッシュはファイルをまたいで共有され、複数のスレッドから同時に引かれる。素の <c>++</c> では数え落とす。表示するだけの値だが、速さを測るための値が測るたびに変わるのは困る。
    /// </remarks>
    public int Hits => Volatile.Read(ref _hits);

    /// <summary>覚えていなかった回数。</summary>
    public int Misses => Volatile.Read(ref _misses);

    /// <summary>使い回せた回数のうち、読んだ名前の照合で当たった回数。</summary>
    public int ReadHits => Volatile.Read(ref _readHits);

    private int _readHits;

    /// <summary>展開結果を引く。</summary>
    /// <param name="key">鍵。</param>
    /// <param name="matches">覚えた展開が読んだ名前の状態が、今の状態と同じかを判定する。全体の鍵で当たらなかったときに、同じファイル・同じ設定の展開それぞれについて呼ぶ。</param>
    /// <param name="expansion">見つかった展開結果。</param>
    /// <returns>見つかった場合は <see langword="true"/>。</returns>
    public bool TryGet(IncludeCacheKey key, Func<IncludeReadSet, bool> matches, out IncludeExpansion? expansion)
    {
        ArgumentNullException.ThrowIfNull(matches);

        if (_entries.TryGetValue(key, out expansion))
        {
            Interlocked.Increment(ref _hits);
            return true;
        }

        if (_byFile.TryGetValue((key.FilePath, key.OptionsHash), out ImmutableArray<IncludeExpansion> candidates))
        {
            foreach (IncludeExpansion candidate in candidates)
            {
                if (matches(candidate.Reads))
                {
                    expansion = candidate;
                    Interlocked.Increment(ref _hits);
                    Interlocked.Increment(ref _readHits);
                    return true;
                }
            }
        }

        Interlocked.Increment(ref _misses);
        return false;
    }

    /// <summary>展開結果を覚える。</summary>
    /// <param name="key">鍵。</param>
    /// <param name="expansion">覚える展開結果。</param>
    public void Add(IncludeCacheKey key, IncludeExpansion expansion)
    {
        ArgumentNullException.ThrowIfNull(expansion);

        if (!_entries.TryAdd(key, expansion))
        {
            return;
        }

        _byFile.AddOrUpdate(
            (key.FilePath, key.OptionsHash),
            _ => [expansion],
            (_, existing) => existing.Length >= MaxExpansionsPerFile ? existing : existing.Add(expansion));
    }

    /// <summary>読んだ名前で照合する展開の、ファイルと設定ごとの上限。</summary>
    /// <remarks>照合は 1 件ごとに読んだ名前の数だけ表を引く。取り込むたびに全件を照合すると、当たらない取り込みの費用が件数に比例して膨らむ。</remarks>
    private const int MaxExpansionsPerFile = 16;

    private readonly ConcurrentDictionary<(string FilePath, int OptionsHash), ImmutableArray<IncludeExpansion>> _byFile = new();
}

/// <summary>展開結果を引くための鍵。</summary>
/// <param name="FilePath">取り込んだファイルのパス。</param>
/// <param name="MacroTableHash">取り込む直前のマクロ表のハッシュ。</param>
/// <param name="OptionsHash">展開の設定 (両方の分岐を残すシンボルなど) のハッシュ。</param>
/// <remarks>
/// 取り込みの入れ子の状態は鍵に入れていない。
/// 覚えるのは条件の外で取り込まれた場合だけであり (<c>ShaderPreprocessor</c>)、 そこでは同じパスが同時に 2 度現れることがないためである。
/// </remarks>
public readonly record struct IncludeCacheKey(string FilePath, ulong MacroTableHash, int OptionsHash);
