using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// 条件付きのマクロ表。並べた分岐の中で書き換えたマクロの、構成ごとの定義。
/// </summary>
/// <remarks>
/// <para>
/// <b>並べた分岐の <c>#define</c> と <c>#undef</c> は、マクロ表 (<see cref="_macros"/>) ではどの構成にも反映される。</b>
/// <c>#ifdef _A</c> の中の <c>#define X</c> は、<c>_A</c> が無効な構成でも、後ろの <c>#ifdef X</c> から定義されているように見える。
/// 今は、その名前を使用したら並べ直す (そのシンボルを並べずに展開し直す) ことで打ち消している (<see cref="NoteMergedMacroUse"/>)。
/// </para>
/// <para>
/// この表は、名前ごとに、書き換えの条件と新しい定義を、書き換えた順に持つ。ある構成での定義は、その構成で条件が成り立つ最後の書き換えの定義である。
/// 先頭は、並べた分岐で初めて書き換える前の定義 (条件は「常に」) である。<c>#undef</c> は定義 <see langword="null"/> の書き換えとして持つ。
/// 解析しているファイル、利用者のヘッダ、パッケージのヘッダを区別せず、マクロ表の書き換え (<see cref="SetMacro"/>) で記録する。
/// 今いる並べた分岐の条件の下で有効な定義だけを参照すれば、別の構成の定義が見えなくなる (今後の変更で、名前を参照する箇所から使用する)。
/// </para>
/// <para>
/// <b>前の定義の条件を縮めない</b> (「元の条件 ∧ ¬C」にしない)。条件は論理和の標準形で持つので、否定するたびに項が掛け合わさって膨らむ。
/// Unreal の頂点ファクトリを取り込むファイルでは、縮めた条件が 1 項目あたり平均 1,000 文字になり、確保量が 2 割増えた。
/// </para>
/// <para>
/// 並べた分岐の外で書き換えた名前は、どの構成でも同じ定義になるので、表から外す。表に残るのは、並べた分岐の中で書き換えた名前だけである。
/// </para>
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>条件付きのマクロ表。構成によって定義が変わる名前だけを持つ。</summary>
    private readonly Dictionary<string, ImmutableArray<ConditionalTableDefinition>> _conditionalTable = new(StringComparer.Ordinal);

    /// <summary>
    /// マクロの書き換えを、条件付きのマクロ表に記録する。
    /// </summary>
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
    /// <b>それまでの定義は、読み取りを知らせる形で読む</b> (<see cref="TrackedTable{TValue}.GetValueOrDefault"/>)。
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

    /// <summary>
    /// 取り込みの展開結果を使い回すときに、記録した条件付きのマクロ表の状態を当てる。
    /// </summary>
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
