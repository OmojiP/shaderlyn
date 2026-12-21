using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>ある条件の下での、マクロの定義 1 つ。</summary>
/// <param name="When">定義が有効な構成。</param>
/// <param name="Definition">定義。定義されていなければ <see langword="null"/>。</param>
internal readonly record struct MacroChoice(Presence When, MacroDefinition? Definition);

/// <summary>すべての構成のマクロの定義を、1 つの表で管理する。</summary>
/// <remarks>
/// 名前ごとに書き換えを古い順に並べ、その構成に当てはまる最後のものを有効な定義とする。
/// 古い定義の条件を書き換えのたびに狭めると、条件が長くなり続けるためである。
/// </remarks>
/// <param name="space">構成の範囲。</param>
internal sealed class MacroTable(ConfigurationSpace space)
{
    private static readonly ImmutableArray<MacroChoice> s_undefined = [new(Presence.Always, null)];

    private readonly ConfigurationSpace _space = space;
    private readonly Dictionary<string, ImmutableArray<MacroChoice>> _history = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<Presence, ImmutableArray<MacroChoice>>> _lookups = new(StringComparer.Ordinal);

    /// <summary>名前を読むたびに呼ぶ。取り込みの展開結果を使い回せるかの照合に使用する。</summary>
    public Action<string>? OnRead { get; set; }

    /// <summary>名前を書き換えるたびに、書き換える前に呼ぶ。</summary>
    public Action<string, Presence>? OnWrite { get; set; }

    /// <summary>1 度でも定義した名前。</summary>
    public IEnumerable<string> Names => _history.Keys;

    /// <summary>どれかの構成で定義しているか、定義していた名前かを調べる。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>記録があれば <see langword="true"/>。</returns>
    public bool IsTracked(string name)
    {
        OnRead?.Invoke(name);
        return _history.ContainsKey(name);
    }

    /// <summary>名前の書き換えの記録を返す。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>古い順の記録。1 度も定義していなければ既定値。</returns>
    public ImmutableArray<MacroChoice> HistoryOf(string name) => _history.GetValueOrDefault(name);

    /// <summary>記録をそのまま置き換える。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="history">記録。既定値なら忘れる。</param>
    public void Restore(string name, ImmutableArray<MacroChoice> history)
    {
        OnWrite?.Invoke(name, Presence.Always);
        _lookups.Remove(name);

        if (history.IsDefault)
        {
            _history.Remove(name);
        }
        else
        {
            _history[name] = history;
        }
    }

    /// <summary>マクロを定義・削除する。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="when">書き換えが有効な構成。</param>
    /// <param name="definition">新しい定義。削除なら <see langword="null"/>。</param>
    public void Set(string name, Presence when, MacroDefinition? definition)
    {
        OnWrite?.Invoke(name, when);
        _lookups.Remove(name);

        if (when.Kind == PresenceKind.Always || _space.Implies(Presence.Always, when))
        {
            if (definition is null)
            {
                _history.Remove(name);
            }
            else
            {
                _history[name] = [new(Presence.Always, definition)];
            }

            return;
        }

        ImmutableArray<MacroChoice> before = _history.TryGetValue(name, out ImmutableArray<MacroChoice> existing) ? existing : s_undefined;
        ImmutableArray<MacroChoice>.Builder history = ImmutableArray.CreateBuilder<MacroChoice>(before.Length + 1);

        foreach (MacroChoice choice in before)
        {
            if (!_space.Implies(choice.When, when))
            {
                history.Add(choice);
            }
        }

        if (history.Count > 0 && MacroDefinition.HasSameContent(history[^1].Definition, definition))
        {
            history[^1] = new(_space.Or(history[^1].When, when), history[^1].Definition);
        }
        else
        {
            history.Add(new(when, definition));
        }

        if (history is [{ Definition: null }])
        {
            _history.Remove(name);
        }
        else
        {
            _history[name] = history.ToImmutable();
        }
    }

    /// <summary>ある構成の範囲で有効な定義を、すべて求める。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="at">調べる構成の範囲。</param>
    /// <returns>互いに重ならず、合わせて範囲を覆う定義。1 つに決まる場合は 1 つだけで、条件は「常に」になる。</returns>
    public ImmutableArray<MacroChoice> Lookup(string name, Presence at)
    {
        OnRead?.Invoke(name);

        if (!_history.TryGetValue(name, out ImmutableArray<MacroChoice> history))
        {
            return s_undefined;
        }

        if (history.Length == 1 && history[0].When.Kind == PresenceKind.Always)
        {
            return history;
        }

        if (!_lookups.TryGetValue(name, out Dictionary<Presence, ImmutableArray<MacroChoice>>? known))
        {
            known = new(ReferenceEqualityComparer.Instance);
            _lookups[name] = known;
        }

        if (!known.TryGetValue(at, out ImmutableArray<MacroChoice> choices))
        {
            choices = Resolve(history, at);
            known[at] = choices;
        }

        return choices;
    }

    /// <summary>ある構成の範囲で、定義が 1 つに決まるかを調べる。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="at">調べる構成の範囲。</param>
    /// <param name="definition">決まった定義。</param>
    /// <returns>範囲のどの構成でも同じ本体で定義されていれば <see langword="true"/>。</returns>
    public bool TryGetOnly(string name, Presence at, [NotNullWhen(true)] out MacroDefinition? definition)
    {
        ImmutableArray<MacroChoice> choices = Lookup(name, at);
        definition = choices.Length == 1 ? choices[0].Definition : null;
        return definition is not null;
    }

    /// <summary>ある構成の範囲で、定義されている構成を求める。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="at">調べる構成の範囲。</param>
    /// <returns>範囲の中で、定義されている構成。</returns>
    public Presence WhenDefined(string name, Presence at)
    {
        ImmutableArray<MacroChoice> choices = Lookup(name, at);

        if (choices.Length == 1)
        {
            return choices[0].Definition is null ? Presence.Never : Presence.Always;
        }

        // 定義どうしの前後関係は、定義されているかには影響しない。後から削除した構成だけを除く。
        Presence defined = Presence.Never;
        Presence removed = Presence.Never;

        foreach (MacroChoice change in _history[name].Reverse())
        {
            if (change.Definition is null)
            {
                removed = _space.Or(removed, change.When);
            }
            else
            {
                defined = _space.Or(defined, _space.And(change.When, removed.Not()));
            }
        }

        return defined;
    }

    private ImmutableArray<MacroChoice> Resolve(ImmutableArray<MacroChoice> history, Presence at)
    {
        List<MacroChoice> choices = [];
        Presence remaining = Presence.Always;

        for (int i = history.Length - 1; i >= 0; i--)
        {
            Presence when = _space.And(history[i].When, remaining);

            if (_space.Overlaps(at, when))
            {
                int same = choices.FindIndex(c => MacroDefinition.HasSameContent(c.Definition, history[i].Definition));

                if (same >= 0)
                {
                    choices[same] = new(_space.Or(choices[same].When, when), choices[same].Definition);
                }
                else
                {
                    choices.Add(new(when, history[i].Definition));
                }
            }

            remaining = _space.And(remaining, history[i].When.Not());

            if (!_space.Overlaps(at, remaining))
            {
                break;
            }
        }

        // 書かれた順に並べる。
        choices.Reverse();
        return choices.Count == 1 ? [new(Presence.Always, choices[0].Definition)] : [.. choices];
    }
}
