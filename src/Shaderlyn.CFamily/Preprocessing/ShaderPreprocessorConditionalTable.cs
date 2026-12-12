using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>両分岐を並べた領域で変更したマクロを、定義の条件と変更順で記録する。</summary>
/// <remarks>
/// <see cref="_macros"/> に反映した定義は他の構成からも参照できるため、使用時に <see cref="NoteMergedMacroUse"/> で構成別の再展開を記録する。
/// 各構成では、条件が成立する最後の変更を採用する。先頭は初回変更前の定義で、<c>#undef</c> は <see langword="null"/> として記録する。
/// 旧定義の条件を否定で絞ると論理和標準形の項数が増えるため、条件は書き換えず履歴を保持する。
/// 両分岐を並べた領域の外で定義が変わると全構成で定義が一致するため、履歴を削除する。
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>条件付きのマクロ表。構成によって定義が変わる名前だけを持つ。</summary>
    private readonly Dictionary<string, ImmutableArray<ConditionalTableDefinition>> _conditionalTable = new(StringComparer.Ordinal);

    /// <summary>マクロの書き換えを、条件付きのマクロ表に記録する。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="definition">新しい定義。<c>#undef</c> なら <see langword="null"/>。</param>
    /// <remarks>
    /// <para>
    /// 条件 C (今いる並べた分岐の条件) の下の書き換えを、(C, 新しい定義) として末尾に加える。
    /// まだ記録していない名前は、先頭に、それまでの定義 (マクロ表の今の定義) を「常に」の書き換えとして置く。
    /// </para>
    /// <para>
    /// 記録が書き換えの数だけ伸びないよう、2 つの場合にまとめる。
    /// 同じ条件の前の書き換えは、どの構成でも新しい書き換えに上書きされるので除く。
    /// 末尾と同じ本体の定義なら、末尾の条件との論理和で 1 つにする (並べた分岐で 2 度取り込んだヘッダのインクルードガードは、残りの条件で同じ定義を加え直す)。
    /// </para>
    /// <para>
    /// それまでの定義は、読み取りを知らせる形で読む (<see cref="TrackedTable{TValue}.GetValueOrDefault"/>)。
    /// 記録の結果はそれまでの定義によって変わる。取り込みの展開結果を使い回す照合に、その名前を含める必要がある。
    /// </para>
    /// </remarks>
    private void RecordConditionalTable(string name, MacroDefinition? definition)
    {
        SymbolCondition written = CurrentCondition;
        bool tracked = _conditionalTable.TryGetValue(name, out ImmutableArray<ConditionalTableDefinition> existing);

        if (written.IsAlways)
        {
            if (tracked)
            {
                _conditionalTable.Remove(name);
            }

            return;
        }

        ImmutableArray<ConditionalTableDefinition> before = tracked
            ? existing
            : [new ConditionalTableDefinition(SymbolCondition.Always, _macros.GetValueOrDefault(name))];

        List<ConditionalTableDefinition> entries = [.. before.Where(e => !e.Condition.Equals(written))];

        if (entries.Count > 0 && IsSameDefinition(name, entries[^1].Definition, definition))
        {
            entries[^1] = entries[^1] with { Condition = entries[^1].Condition.Or(written) };
        }
        else
        {
            entries.Add(new ConditionalTableDefinition(written, definition));
        }

        // 1 つだけ残れば、どの構成でも同じ定義である。表から外す。
        if (entries.Count == 1)
        {
            _conditionalTable.Remove(name);
            return;
        }

        _conditionalTable[name] = [.. entries];
    }

    /// <summary>取り込みの展開結果を使い回すときに、記録した条件付きのマクロ表の状態を当てる。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="table">記録した状態。条件付きで覚えていない名前は <see langword="null"/>。</param>
    /// <remarks>ハッシュは、この後のマクロ表の書き換え (<see cref="SetMacro"/>) で数え直す。</remarks>
    private void ApplyConditionalTable(string name, ImmutableArray<ConditionalTableDefinition>? table)
    {
        if (table is { } definitions)
        {
            _conditionalTable[name] = definitions;
        }
        else
        {
            _conditionalTable.Remove(name);
        }
    }

    /// <summary>条件付きのマクロ表の、1 つの名前の状態のハッシュ。記録していない名前は 0。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>ハッシュ。</returns>
    private ulong HashConditionalTable(string name)
    {
        if (!_conditionalTable.TryGetValue(name, out ImmutableArray<ConditionalTableDefinition> definitions))
        {
            return 0;
        }

        ulong hash = 0x2545F4914F6CDD1DUL;

        foreach (ConditionalTableDefinition definition in definitions)
        {
            hash = (hash * 0x100000001B3UL) ^ (ulong)(uint)definition.Condition.GetHashCode();
            hash = (hash * 0x100000001B3UL) ^ (definition.Definition is { } macro ? HashMacro(name, macro) : 0UL);
        }

        return hash * 0xC2B2AE3D27D4EB4FUL;
    }
}
