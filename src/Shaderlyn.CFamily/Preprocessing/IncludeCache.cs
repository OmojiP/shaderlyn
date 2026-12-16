using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>取り込んだファイルの展開結果を保持し、複数のファイルの解析で使い回す。</summary>
/// <remarks>
/// 展開結果は、展開が参照したマクロの定義がすべて同じ場合だけ使い回す。
/// 複数のスレッドから使用できる。
/// </remarks>
public sealed class IncludeCache
{
    /// <summary>1 つのファイルについて保持する展開結果の数の上限。</summary>
    /// <remarks>照合は先頭から順に行うので、増やすと、当てはまるものがない場合の照合に時間がかかる。</remarks>
    private const int MaxExpansionsPerFile = 16;

    private readonly ConcurrentDictionary<(string FilePath, int OptionsHash), ImmutableArray<CachedInclude>> _includes = new();

    private int _hits;
    private int _misses;

    /// <summary>保持している展開結果の数。</summary>
    public int Count => _includes.Values.Sum(known => known.Length);

    /// <summary>使い回した回数。</summary>
    public int Hits => Volatile.Read(ref _hits);

    /// <summary>使い回せずに展開した回数。</summary>
    public int Misses => Volatile.Read(ref _misses);

    /// <summary>参照するマクロの定義が同じ展開結果を探す。</summary>
    /// <param name="filePath">取り込んだファイル。</param>
    /// <param name="optionsHash">設定の指紋 (<see cref="PreprocessorOptions.FingerprintForCache"/>)。</param>
    /// <param name="matches">参照したマクロの定義が、今の定義と同じかを判定する。</param>
    /// <returns>展開結果。なければ <see langword="null"/>。</returns>
    internal CachedInclude? Find(string filePath, int optionsHash, Func<ImmutableArray<KeyValuePair<string, ulong>>, bool> matches)
    {
        if (_includes.TryGetValue((filePath, optionsHash), out ImmutableArray<CachedInclude> known))
        {
            foreach (CachedInclude include in known)
            {
                if (matches(include.Reads))
                {
                    Interlocked.Increment(ref _hits);
                    return include;
                }
            }
        }

        Interlocked.Increment(ref _misses);
        return null;
    }

    /// <summary>展開結果を加える。1 つのファイルの上限を超えた分は加えない。</summary>
    /// <param name="filePath">取り込んだファイル。</param>
    /// <param name="optionsHash">設定の指紋。</param>
    /// <param name="include">展開結果。</param>
    internal void Add(string filePath, int optionsHash, CachedInclude include)
        => _includes.AddOrUpdate(
            (filePath, optionsHash),
            _ => [include],
            (_, known) => known.Length >= MaxExpansionsPerFile ? known : known.Add(include));
}

/// <summary>取り込んだファイルの展開結果。参照するマクロの定義が同じなら、別の解析でも使用できる。</summary>
/// <param name="Nodes">展開した中身。</param>
/// <param name="Macros">展開で変わったマクロの、終わったときの定義。</param>
/// <param name="Reads">参照したマクロと、展開を始めたときの定義の指紋。</param>
/// <param name="Records">トークンとマクロ以外の記録。</param>
internal sealed record CachedInclude(
    NodeSequence Nodes,
    ImmutableArray<KeyValuePair<string, ImmutableArray<MacroChoice>>> Macros,
    ImmutableArray<KeyValuePair<string, ulong>> Reads,
    PreprocessRecords Records);
