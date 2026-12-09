using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Shaderlyn.CFamily.Preprocessing;

// 名前で参照するたびに、引いた名前を知らせる表。
// TValue は値の型。
// 取り込みの展開結果を使い回す鍵を、そのヘッダが実際に読んだ名前に絞るためにある (IncludeCache)。展開の結果は、表の中身のうち読んだ名前の状態だけで決まる。
// 読む箇所に 1 つずつ記録を足すと、足し忘れた箇所で違う状態の結果を使い回してしまう。読む操作をこの型に限れば、読んだことは必ず知らされる。
// 書き換えと、書き換えのための読み (ハッシュの差し引き) は Raw の付いたメンバーで行い、知らせない。
internal sealed class TrackedTable<TValue>
{
    private readonly Dictionary<string, TValue> _inner = new(StringComparer.Ordinal);

    // 名前を引いたときに呼ばれる。
    public Action<string>? OnRead { get; set; }

    // 値を引く。引いた名前を知らせる。
    // あれば true。
    public bool TryGetValue(string name, [MaybeNullWhen(false)] out TValue value)
    {
        OnRead?.Invoke(name);
        return _inner.TryGetValue(name, out value);
    }

    // 名前があるかを判定する。引いた名前を知らせる。
    // あれば true。
    public bool ContainsKey(string name)
    {
        OnRead?.Invoke(name);
        return _inner.ContainsKey(name);
    }

    // 値を引く。無ければ既定値。引いた名前を知らせる。
    // 値。
    public TValue? GetValueOrDefault(string name)
    {
        OnRead?.Invoke(name);
        return _inner.GetValueOrDefault(name);
    }

    // 値を引く。知らせない。書き換えのためにだけ使う。
    // あれば true。
    public bool RawTryGetValue(string name, [MaybeNullWhen(false)] out TValue value) => _inner.TryGetValue(name, out value);

    // 値を書く。
    public void RawSet(string name, TValue value) => _inner[name] = value;

    // 名前を消す。
    // 消したなら true。
    public bool RawRemove(string name) => _inner.Remove(name);

    // 名前の数。知らせない。
    public int RawCount => _inner.Count;

    // 今の中身を、変わらない表にして返す。展開を終えたあとで使う。
    // 中身の複製。
    public ImmutableDictionary<string, TValue> ToImmutableDictionary()
        => _inner.ToImmutableDictionary(StringComparer.Ordinal);
}

// 名前で参照するたびに、引いた名前を知らせる名前の集合。
// TrackedTable{TValue} と同じ目的で置く。空かどうかを見る読み (Count) は、特別な名前 CountName を読んだものとして知らせる。
internal sealed class TrackedNameSet
{
    // 集合の要素数を見たことを表す名前。識別子にはならない文字を含む。
    public const string CountName = "\u0001count";

    private readonly HashSet<string> _inner = new(StringComparer.Ordinal);

    // 名前を引いたときに呼ばれる。
    public Action<string>? OnRead { get; set; }

    // 要素数。見たことを CountName として知らせる。
    public int Count
    {
        get
        {
            OnRead?.Invoke(CountName);
            return _inner.Count;
        }
    }

    // 要素数。知らせない。
    public int RawCount => _inner.Count;

    // 名前があるかを判定する。引いた名前を知らせる。
    // あれば true。
    public bool Contains(string name)
    {
        OnRead?.Invoke(name);
        return _inner.Contains(name);
    }

    // 名前があるかを判定する。知らせない。
    // あれば true。
    public bool RawContains(string name) => _inner.Contains(name);

    // 名前を足す。
    // 足したなら true。
    public bool RawAdd(string name) => _inner.Add(name);
}
