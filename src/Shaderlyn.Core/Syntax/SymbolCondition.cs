using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Shaderlyn.Core.Syntax;

// 条件式に現れるシンボル 1 つと、その真偽。
// Symbol はシンボルの名前。
// IsDefined は定義されている側を指すなら true。
// #ifdef _NORMALMAP は (_NORMALMAP, true)、その #else 側は (_NORMALMAP, false) にあたる。
internal readonly record struct SymbolTerm(string Symbol, bool IsDefined)
{
    // 否定した組を返す。
    // 真偽を反転した組。
    public SymbolTerm Negate() => this with { IsDefined = !IsDefined };

    // 条件式としての表記を返す。
    // 表示用の文字列。
    // 値の条件 (VariantValues.Atom) は、QUALITY == 2 / QUALITY != 2 の形で書く。
    public override string ToString()
        => VariantValues.TryParseAtom(Symbol, out string? name, out int value)
            ? $"{name} {(IsDefined ? "==" : "!=")} {value}"
            : IsDefined ? Symbol : $"!{Symbol}";
}

/// <summary>構文木の要素が「どのシンボルの組み合わせのもとで存在するか」。</summary>
/// <remarks>
/// <para>
/// 積和形 (論理積の論理和) で持つ。
/// <c>(A かつ B でない) または (C)</c> のような形である。
/// <c>#if</c> の入れ子が論理積を、<c>#else</c> と併合が論理和を作る。
/// </para>
/// <para>
/// 既定値が「常に存在する」になるようにしてある。
/// 構文木のほとんどのノードは無条件であり、
/// そこに何も持たせずに済むかどうかが、この型を使えるかどうかを分ける。
/// <c>default</c> は何も確保しない。
/// </para>
/// <para>
/// 表しきれない条件は <see cref="Unknown"/> にする。
/// 項が増えすぎた場合に近い条件で代用すると、
/// 「この構成では存在しない」という誤った判断を生む。
/// 表せないことは表せないと持つ。
/// </para>
/// </remarks>
public readonly struct SymbolCondition : IEquatable<SymbolCondition>
{
    /// <summary>保持する項の上限。</summary>
    /// <remarks>
    /// 否定は積和形を展開するため、項の数が掛け算で増えうる。利用者が書くコードの <c>#if</c> の入れ子は深さ 1 までで(Unity 同梱の 209 件で実測)、この上限に触れることはまず無い。
    /// 触れた場合は <see cref="Unknown"/> になり、条件を根拠にする判断が止まる。
    /// </remarks>
    public const int MaxTerms = 64;

    // 「表しきれない」ことを表す目印。
    // 中身ではなく配列の同一性で見分ける。ImmutableArray{T} の等値比較は下にある配列の参照を見るため、この目印は他のどの値とも一致しない。
    private static readonly ImmutableArray<ImmutableArray<SymbolTerm>> UnknownMarker =
        [[new SymbolTerm("<不明>", true)]];

    // 積和形の項。
    // 既定値 (IsDefault) は「常に存在する」
    // 空の並びは「決して存在しない」
    // UnknownMarker と同一なら「表しきれない」
    private readonly ImmutableArray<ImmutableArray<SymbolTerm>> _terms;

    private SymbolCondition(ImmutableArray<ImmutableArray<SymbolTerm>> terms) => _terms = terms;

    /// <summary>常に存在する。</summary>
    public static SymbolCondition Always => default;

    /// <summary>決して存在しない。</summary>
    public static SymbolCondition Never { get; } = new([]);

    /// <summary>条件を表しきれなかった。</summary>
    public static SymbolCondition Unknown { get; } = new(UnknownMarker);

    /// <summary>常に存在するかどうか。</summary>
    public bool IsAlways => _terms.IsDefault;

    /// <summary>決して存在しないかどうか。</summary>
    public bool IsNever => !_terms.IsDefault && _terms.IsEmpty;

    /// <summary>条件を表しきれなかったかどうか。</summary>
    public bool IsUnknown => _terms == UnknownMarker;

    /// <summary>シンボル 1 つを条件にする。</summary>
    /// <param name="symbol">シンボルの名前。</param>
    /// <param name="isDefined">定義されている側を指すなら <see langword="true"/>。</param>
    /// <returns>組み立てた条件。</returns>
    public static SymbolCondition Symbol(string symbol, bool isDefined = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(symbol);
        return new([[new SymbolTerm(symbol, isDefined)]]);
    }

    /// <summary>両方が成り立つ条件を返す。</summary>
    /// <param name="other">重ねる条件。</param>
    /// <returns>組み立てた条件。</returns>
    /// <remarks><c>#if</c> の入れ子がこの形になる。</remarks>
    public SymbolCondition And(SymbolCondition other)
    {
        if (IsUnknown || other.IsUnknown) { return Unknown; }
        if (IsAlways) { return other; }
        if (other.IsAlways) { return this; }
        if (IsNever || other.IsNever) { return Never; }

        // 同じ条件どうしの論理積は自分自身になる。展開すると項の組み合わせを作ってから正規化で吸収し直すことになり、
        // 入れ子の #if で同じ条件を重ねるたびに確保していた。
        if (Equals(other)) { return this; }

        List<ImmutableArray<SymbolTerm>> terms = [];

        foreach (ImmutableArray<SymbolTerm> left in _terms)
        {
            foreach (ImmutableArray<SymbolTerm> right in other._terms)
            {
                if (TryMergeTerm(left, right, out ImmutableArray<SymbolTerm> merged))
                {
                    terms.Add(merged);
                }
            }
        }

        return Normalize(terms);
    }

    /// <summary>どちらかが成り立つ条件を返す。</summary>
    /// <param name="other">重ねる条件。</param>
    /// <returns>組み立てた条件。</returns>
    /// <remarks>別々の構成で同じ形が見つかったときに、この形で 1 つにまとめる。</remarks>
    public SymbolCondition Or(SymbolCondition other)
    {
        if (IsUnknown || other.IsUnknown) { return Unknown; }
        if (IsAlways || other.IsAlways) { return Always; }
        if (IsNever) { return other; }
        if (other.IsNever) { return this; }

        // 併合で最も多く通る形を、何も確保せずに片付ける。
        // 「既定の構成にも、シンボルを有効にした構成にも同じ形がある」場合が
        // ちょうど K ∨ ¬K になる。ノードの数だけ通る道なので、ここを速くする価値がある。
        if (IsSingleLiteral(out SymbolTerm left)
            && other.IsSingleLiteral(out SymbolTerm right)
            && left.IsDefined != right.IsDefined
            && string.Equals(left.Symbol, right.Symbol, StringComparison.Ordinal))
        {
            return Always;
        }

        if (Equals(other)) { return this; }

        return Normalize([.. _terms, .. other._terms]);
    }

    // 決して成り立たない項を落とした条件を返す。
    // isImpossible は項が成り立たないかどうかを判定する処理。
    // 落とした条件。すべて落ちれば Never。
    // 条件の代数だけでは分からない事実 (同じ #pragma 行のシンボルは同時に有効にならない) を当てはめるためにある (SymbolConstraints)。ノードの条件を取得するたびに通る。
    // ほとんどの条件は項を落とさないので、落とす項が見つかるまでは何も確保しない。
    internal SymbolCondition WithoutTerms(Func<ImmutableArray<SymbolTerm>, bool> isImpossible)
    {
        if (IsAlways || IsNever || IsUnknown)
        {
            return this;
        }

        int first = 0;

        while (first < _terms.Length && !isImpossible(_terms[first]))
        {
            first++;
        }

        if (first == _terms.Length)
        {
            return this;
        }

        List<ImmutableArray<SymbolTerm>> kept = new(_terms.Length - 1);

        for (int i = 0; i < _terms.Length; i++)
        {
            if (i < first || (i > first && !isImpossible(_terms[i])))
            {
                kept.Add(_terms[i]);
            }
        }

        return Normalize(kept);
    }

    /// <summary>シンボルの値をすべて決めたときに、この条件が成り立つかを判定する。</summary>
    /// <param name="isDefined">シンボルが定義されているかを答える処理。</param>
    /// <returns>成り立てば <see langword="true"/>。表しきれない条件では <see langword="false"/>。</returns>
    public bool IsSatisfiedBy(Func<string, bool> isDefined)
    {
        ArgumentNullException.ThrowIfNull(isDefined);

        if (IsAlways) { return true; }
        if (IsNever || IsUnknown) { return false; }

        // 構成ごとにすべての条件を確認するときに通るので、クロージャを作らずに回す。
        foreach (ImmutableArray<SymbolTerm> term in _terms)
        {
            bool satisfied = true;

            foreach (SymbolTerm literal in term)
            {
                if (isDefined(literal.Symbol) != literal.IsDefined)
                {
                    satisfied = false;
                    break;
                }
            }

            if (satisfied) { return true; }
        }

        return false;
    }

    /// <summary>値が決まっているシンボルを、その値で置き換えた条件を返す。</summary>
    /// <param name="valueOf">シンボルの値。決まっていなければ <see langword="null"/>。</param>
    /// <returns>置き換えた条件。</returns>
    /// <remarks>1 つの構成の中では、並べずに展開したシンボルの値は決まっている。条件にそのシンボルが残っていると、その構成では通らない分岐まで並べることになる。</remarks>
    public SymbolCondition Assume(Func<string, bool?> valueOf)
    {
        ArgumentNullException.ThrowIfNull(valueOf);

        if (IsAlways || IsNever || IsUnknown)
        {
            return this;
        }

        List<ImmutableArray<SymbolTerm>> terms = [];
        bool changed = false;

        foreach (ImmutableArray<SymbolTerm> term in _terms)
        {
            ImmutableArray<SymbolTerm>.Builder kept = ImmutableArray.CreateBuilder<SymbolTerm>(term.Length);
            bool possible = true;

            foreach (SymbolTerm literal in term)
            {
                if (valueOf(literal.Symbol) is not { } value)
                {
                    kept.Add(literal);
                    continue;
                }

                changed = true;

                if (value != literal.IsDefined)
                {
                    possible = false;
                    break;
                }
            }

            if (possible)
            {
                terms.Add(kept.ToImmutable());
            }
        }

        return changed ? Normalize(terms) : this;
    }

    // 積和形の項を列挙する。
    // 項。常に・決して成り立たない・表しきれない条件では空。
    internal IEnumerable<ImmutableArray<SymbolTerm>> EnumerateTerms()
        => IsAlways || IsNever || IsUnknown ? [] : _terms;

    // 項ごとに書き換えて、整え直した条件を返す。
    // rewrite は項 1 つを書き換える処理。シンボルと真偽の対応を受け取り、その場で書き換える。
    // 書き換えた条件。
    // 書き換えで同じ形になった項や、相補になった項は、整え直すときにまとまる。
    internal SymbolCondition RewriteTerms(Action<Dictionary<string, bool>> rewrite)
    {
        if (IsAlways || IsNever || IsUnknown)
        {
            return this;
        }

        List<ImmutableArray<SymbolTerm>> terms = [];

        foreach (ImmutableArray<SymbolTerm> term in _terms)
        {
            Dictionary<string, bool> literals = term.ToDictionary(t => t.Symbol, t => t.IsDefined, StringComparer.Ordinal);
            rewrite(literals);
            terms.Add(SortTerm(literals));
        }

        return Normalize(terms);
    }

    // 項の並び全体を書き換える。項をまとめたり分けたりするのに使う。
    // rewrite は項 (シンボルと真偽の対応) の並びを受け取り、書き換えた並びを返す。
    // 書き換えて整えた条件。常に・決して・不明はそのまま返す。
    internal SymbolCondition RewriteTermList(Func<List<Dictionary<string, bool>>, List<Dictionary<string, bool>>> rewrite)
    {
        if (IsAlways || IsNever || IsUnknown)
        {
            return this;
        }

        List<Dictionary<string, bool>> terms =
            [.. _terms.Select(term => term.ToDictionary(t => t.Symbol, t => t.IsDefined, StringComparer.Ordinal))];

        return Normalize([.. rewrite(terms).Select(SortTerm)]);
    }

    // シンボル 1 つだけの条件かどうかを判定する。
    // literal はその 1 つ。
    // シンボル 1 つだけであれば true。
    private bool IsSingleLiteral(out SymbolTerm literal)
    {
        if (!IsAlways && !IsUnknown && _terms.Length == 1 && _terms[0].Length == 1)
        {
            literal = _terms[0][0];
            return true;
        }

        literal = default;
        return false;
    }

    /// <summary>成り立たない条件を返す。</summary>
    /// <returns>否定した条件。</returns>
    /// <remarks>
    /// <c>#else</c> がこの形になる。積和形の否定は和積形になるため、積和形へ戻すのに項を掛け合わせる。ここで項が増えすぎた場合は <see cref="Unknown"/> になる。
    /// </remarks>
    public SymbolCondition Negate()
    {
        if (IsUnknown) { return Unknown; }
        if (IsAlways) { return Never; }
        if (IsNever) { return Always; }

        // #else はほとんどがこの形になる。真偽を入れ替えるだけで済む。
        if (IsSingleLiteral(out SymbolTerm single))
        {
            return new([[single.Negate()]]);
        }

        // 同じ条件の否定は、覚えた結果を返す。
        if (NegationCache.TryGetValue(this, out SymbolCondition cached))
        {
            return cached;
        }

        // ¬(t1 ∨ t2) = ¬t1 ∧ ¬t2 であり、
        // ¬(a ∧ b) = ¬a ∨ ¬b なので、各項の否定を順に掛け合わせる。
        SymbolCondition result = Always;

        foreach (ImmutableArray<SymbolTerm> term in _terms)
        {
            List<ImmutableArray<SymbolTerm>> negatedTerm = [];

            foreach (SymbolTerm literal in term)
            {
                negatedTerm.Add([literal.Negate()]);
            }

            result = result.And(Normalize(negatedTerm));

            if (result.IsUnknown) { break; }
        }

        if (NegationCache.Count >= MaxNegationCacheEntries)
        {
            NegationCache.Clear();
        }

        NegationCache.TryAdd(this, result);
        return result;
    }

    // 覚える否定の数の上限。超えたら忘れる。
    private const int MaxNegationCacheEntries = 8192;

    // 否定した結果 (Negate)。
    // 論理和の否定は重く、同じ条件を何度も否定する。積和形の否定は項を掛け合わせて積和形へ戻すので、項の数に対して急に重くなる。ルールは、宣言や範囲の条件 (同じもの) を、参照のたびに否定して「無い構成」を求める。
    // Unreal の頂点ファクトリ (20 の値) を 1 本の木に並べると条件が大きな論理和になり、VelocityShader.usf ではルールの時間の 6 割を否定が占めていた。
    // 条件は不変の値なので、覚えた結果をどこで使ってもよい。並列に走るルールから呼ばれるので、同時に書き込める表にする。
    private static readonly ConcurrentDictionary<SymbolCondition, SymbolCondition> NegationCache = new();

    /// <summary>この条件に現れるシンボルの名前を列挙する。</summary>
    /// <returns>シンボルの名前。重複は除く。</returns>
    /// <remarks>「どのシンボルに依存しているか」を利用者へ示すのに使う。</remarks>
    public IEnumerable<string> EnumerateSymbols()
    {
        if (IsAlways || IsNever || IsUnknown)
        {
            yield break;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach (ImmutableArray<SymbolTerm> term in _terms)
        {
            foreach (SymbolTerm literal in term)
            {
                if (seen.Add(literal.Symbol))
                {
                    yield return literal.Symbol;
                }
            }
        }
    }

    /// <summary>この条件が成り立つために、同時に定義されている必要があるシンボルの組を列挙する。</summary>
    /// <returns>論理積ごとの、定義されている側のシンボルの名前。</returns>
    /// <remarks>
    /// <para>
    /// 「1 つずつ有効にする」では通らない条件を知るために要る。
    /// <c>#if defined(_A) &amp;&amp; defined(_B)</c> の中は、
    /// どちらか一方だけを有効にした構成では現れない。
    /// </para>
    /// <para>
    /// 否定の項 (<c>!_A</c>) は、定義しないことで満たせるので返さない。
    /// 論理和 (<c>||</c>) は論理積ごとに分かれて返るため、
    /// 呼び出し側はそのうちのどれか 1 つを作れば足りる。
    /// </para>
    /// </remarks>
    public IEnumerable<ImmutableArray<string>> EnumerateRequiredCombinations()
    {
        if (IsAlways || IsNever || IsUnknown)
        {
            yield break;
        }

        foreach (ImmutableArray<SymbolTerm> term in _terms)
        {
            ImmutableArray<string> required =
            [
                .. term.Where(t => t.IsDefined).Select(t => t.Symbol).Distinct(StringComparer.Ordinal)
            ];

            if (required.Length > 1)
            {
                yield return required;
            }
        }
    }

    /// <inheritdoc/>
    public bool Equals(SymbolCondition other)
    {
        if (IsUnknown || other.IsUnknown) { return IsUnknown && other.IsUnknown; }
        if (IsAlways || other.IsAlways) { return IsAlways && other.IsAlways; }
        if (_terms.Length != other._terms.Length) { return false; }

        // 正規化してあるので、順序も含めて一致する。
        for (int i = 0; i < _terms.Length; i++)
        {
            if (!_terms[i].SequenceEqual(other._terms[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public override bool Equals([NotNullWhen(true)] object? obj)
        => obj is SymbolCondition other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        if (IsAlways) { return 0; }
        if (IsUnknown) { return -1; }

        HashCode hash = new();

        foreach (ImmutableArray<SymbolTerm> term in _terms)
        {
            foreach (SymbolTerm literal in term)
            {
                hash.Add(literal);
            }

            hash.Add(0);
        }

        return hash.ToHashCode();
    }

    /// <summary>2 つの条件が等しいかを判定する。</summary>
    /// <param name="left">左辺。</param>
    /// <param name="right">右辺。</param>
    /// <returns>等しければ <see langword="true"/>。</returns>
    public static bool operator ==(SymbolCondition left, SymbolCondition right) => left.Equals(right);

    /// <summary>2 つの条件が等しくないかを判定する。</summary>
    /// <param name="left">左辺。</param>
    /// <param name="right">右辺。</param>
    /// <returns>等しくなければ <see langword="true"/>。</returns>
    public static bool operator !=(SymbolCondition left, SymbolCondition right) => !left.Equals(right);

    /// <summary>条件式としての表記を返す。</summary>
    /// <returns>表示用の文字列。</returns>
    public override string ToString()
    {
        if (IsAlways) { return "常に"; }
        if (IsNever) { return "決して成り立たない"; }
        if (IsUnknown) { return "不明"; }

        IEnumerable<string> terms = _terms.Select(
            t => t.Length == 1 ? t[0].ToString() : string.Join(" && ", t));

        return _terms.Length == 1 ? terms.First() : string.Join(" || ", terms.Select(t => $"({t})"));
    }

    // 2 つの項を論理積で 1 つにする。
    // left は左の項。
    // right は右の項。
    // merged は組み立てた項。
    // 成り立ちうる項になれば true。
    // 同じシンボルの真と偽が同居したら、その項は決して成り立たないので落とす。
    // 項は名前順に並んでいるので、先頭から突き合わせて合わせる。以前は項ごとに辞書を作って並べ直していた。論理積はルールが最も多く呼ぶ計算で、Unreal のシェーダーでは確保するメモリの 2 割がこの辞書だった。
    // 片方がもう片方に含まれるなら、新しい項を作らずにそのまま返す。
    private static bool TryMergeTerm(
        ImmutableArray<SymbolTerm> left,
        ImmutableArray<SymbolTerm> right,
        out ImmutableArray<SymbolTerm> merged)
    {
        if (IsSortedTerm(left) && IsSortedTerm(right))
        {
            return TryMergeSortedTerms(left, right, out merged);
        }

        Dictionary<string, bool> literals = new(StringComparer.Ordinal);

        foreach (SymbolTerm literal in left.Concat(right))
        {
            if (literals.TryGetValue(literal.Symbol, out bool existing))
            {
                if (existing != literal.IsDefined)
                {
                    merged = default;
                    return false;
                }

                continue;
            }

            literals[literal.Symbol] = literal.IsDefined;
        }

        merged = SortTerm(literals);
        return true;
    }

    // 項が、名前順に重なり無く並んでいるかを判定する。
    private static bool IsSortedTerm(ImmutableArray<SymbolTerm> term)
    {
        for (int i = 1; i < term.Length; i++)
        {
            if (string.CompareOrdinal(term[i - 1].Symbol, term[i].Symbol) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    // 名前順に並んだ 2 つの項を、先頭から突き合わせて論理積で 1 つにする (TryMergeTerm)。
    private static bool TryMergeSortedTerms(
        ImmutableArray<SymbolTerm> left,
        ImmutableArray<SymbolTerm> right,
        out ImmutableArray<SymbolTerm> merged)
    {
        // まず、片方がもう片方に含まれるか (矛盾も) を、確保せずに調べる。
        int i = 0;
        int j = 0;
        int onlyLeft = 0;
        int onlyRight = 0;

        while (i < left.Length && j < right.Length)
        {
            int order = string.CompareOrdinal(left[i].Symbol, right[j].Symbol);

            if (order < 0)
            {
                onlyLeft++;
                i++;
            }
            else if (order > 0)
            {
                onlyRight++;
                j++;
            }
            else
            {
                if (left[i].IsDefined != right[j].IsDefined)
                {
                    merged = default;
                    return false;
                }

                i++;
                j++;
            }
        }

        onlyLeft += left.Length - i;
        onlyRight += right.Length - j;

        if (onlyRight == 0)
        {
            merged = left;
            return true;
        }

        if (onlyLeft == 0)
        {
            merged = right;
            return true;
        }

        ImmutableArray<SymbolTerm>.Builder builder = ImmutableArray.CreateBuilder<SymbolTerm>(left.Length + onlyRight);
        i = 0;
        j = 0;

        while (i < left.Length && j < right.Length)
        {
            int order = string.CompareOrdinal(left[i].Symbol, right[j].Symbol);

            if (order < 0)
            {
                builder.Add(left[i++]);
            }
            else if (order > 0)
            {
                builder.Add(right[j++]);
            }
            else
            {
                builder.Add(left[i++]);
                j++;
            }
        }

        while (i < left.Length)
        {
            builder.Add(left[i++]);
        }

        while (j < right.Length)
        {
            builder.Add(right[j++]);
        }

        merged = builder.MoveToImmutable();
        return true;
    }

    // 項を一意な並びに整える。
    // literals はシンボルと真偽の対応。
    // 整えた項。
    // 名前順に並べる。並びが決まっていないと、同じ条件が別物として扱われ、併合が働かない。
    private static ImmutableArray<SymbolTerm> SortTerm(Dictionary<string, bool> literals)
        => [.. literals.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new SymbolTerm(p.Key, p.Value))];

    // 項の並びを正規化する。
    // terms は整える項。
    // 正規化した条件。
    // 重複を除き、名前順に並べる。これをしないと、同じ意味の条件が別の値になり、併合で一致しない。
    // 相補する項をまとめる。A ∨ ¬A は「常に」であり、(A ∧ B) ∨ (¬A ∧ B) は B である。これは飾りではない。
    // 併合で最も多いのは「既定の構成にも、シンボルを有効にした構成にも同じ形がある」場合で、その条件がまさに K ∨ ¬K の形になる。ここでまとめられないと、無条件のはずのノードに条件が付いたままになる。
    // 吸収も行う。A ∨ (A ∧ B) は A と同じである。入れ子の #if と #else を重ねると、この形が素直に出てくる。
    // terms は呼び出し側が新しく作ったリストで、並べ替えに使う (呼び出し側はこのあと使わない)。条件を組み立てるたびに通るので、項ごとのクロージャやデリゲートを作らない。
    private static SymbolCondition Normalize(List<ImmutableArray<SymbolTerm>> terms)
    {
        if (terms.Count == 0) { return Never; }

        // 空の項は「無条件」を意味する。1 つでもあれば全体が常に成り立つ。
        if (HasEmptyTerm(terms)) { return Always; }

        if (terms.Count == 1) { return new([terms[0]]); }

        List<ImmutableArray<SymbolTerm>> current = terms;

        // まとめるたびに新しい組み合わせが生まれうるので、変化が止まるまで繰り返す。
        // 項は上限で抑えてあるため、この繰り返しは必ず終わる。
        while (TryCombineComplementaryTerms(current, out List<ImmutableArray<SymbolTerm>>? combined))
        {
            if (HasEmptyTerm(combined)) { return Always; }

            current = combined;
        }

        current.Sort(CompareTerms);

        List<ImmutableArray<SymbolTerm>> kept = new(current.Count);

        foreach (ImmutableArray<SymbolTerm> term in current)
        {
            // 既にある、より短い項に含まれるなら、この項は何も足さない。
            if (IsAbsorbed(kept, term))
            {
                continue;
            }

            kept.Add(term);

            if (kept.Count > MaxTerms)
            {
                return Unknown;
            }
        }

        return new([.. kept]);

        static bool HasEmptyTerm(List<ImmutableArray<SymbolTerm>> list)
        {
            foreach (ImmutableArray<SymbolTerm> term in list)
            {
                if (term.IsEmpty) { return true; }
            }

            return false;
        }

        static bool IsAbsorbed(List<ImmutableArray<SymbolTerm>> kept, ImmutableArray<SymbolTerm> term)
        {
            foreach (ImmutableArray<SymbolTerm> shorter in kept)
            {
                if (IsSubsetOf(shorter, term)) { return true; }
            }

            return false;
        }
    }

    // 1 つのシンボルの真偽だけが違う項を見つけて、そのシンボルを落とした項にまとめる。
    // terms は対象の項。
    // combined はまとめた結果。まとめられなかった場合は null。
    // 1 組でもまとめられれば true。
    // (A ∧ B) ∨ (¬A ∧ B) では、A が真でも偽でも B なら成り立つ。つまり B である。同じ形が両方の構成で見つかったときに、この規則が条件を消す。
    private static bool TryCombineComplementaryTerms(
        List<ImmutableArray<SymbolTerm>> terms,
        [NotNullWhen(true)] out List<ImmutableArray<SymbolTerm>>? combined)
    {
        for (int i = 0; i < terms.Count; i++)
        {
            for (int j = i + 1; j < terms.Count; j++)
            {
                if (!TryDropOpposedLiteral(terms[i], terms[j], out ImmutableArray<SymbolTerm> reduced))
                {
                    continue;
                }

                combined = new(terms.Count - 1) { reduced };

                for (int k = 0; k < terms.Count; k++)
                {
                    if (k != i && k != j)
                    {
                        combined.Add(terms[k]);
                    }
                }

                return true;
            }
        }

        combined = null;
        return false;
    }

    // 2 つの項が 1 つのシンボルの真偽だけで違うなら、そのシンボルを落とした項を返す。
    // left は片方の項。
    // right はもう片方の項。
    // reduced は落とした結果の項。
    // まとめられれば true。
    private static bool TryDropOpposedLiteral(
        ImmutableArray<SymbolTerm> left,
        ImmutableArray<SymbolTerm> right,
        out ImmutableArray<SymbolTerm> reduced)
    {
        reduced = default;

        if (left.Length != right.Length)
        {
            return false;
        }

        // 名前順に並んでいるので、同じ位置に同じシンボルが来る。
        int opposed = -1;

        for (int i = 0; i < left.Length; i++)
        {
            if (!string.Equals(left[i].Symbol, right[i].Symbol, StringComparison.Ordinal))
            {
                return false;
            }

            if (left[i].IsDefined == right[i].IsDefined)
            {
                continue;
            }

            if (opposed >= 0)
            {
                // 食い違いが 2 つ以上あるなら、まとめられない。
                return false;
            }

            opposed = i;
        }

        if (opposed < 0)
        {
            return false;
        }

        reduced = [.. left.Where((_, i) => i != opposed)];
        return true;
    }

    // 項を一意な順序で比べる。
    // left は左の項。
    // right は右の項。
    // 比較結果。
    // 短い項を先に置く。吸収は短い項が長い項を飲み込む向きにしか働かないため、短いものから見ていくと 1 度の走査で済む。
    private static int CompareTerms(ImmutableArray<SymbolTerm> left, ImmutableArray<SymbolTerm> right)
    {
        if (left.Length != right.Length)
        {
            return left.Length.CompareTo(right.Length);
        }

        for (int i = 0; i < left.Length; i++)
        {
            int bySymbol = string.CompareOrdinal(left[i].Symbol, right[i].Symbol);

            if (bySymbol != 0)
            {
                return bySymbol;
            }

            if (left[i].IsDefined != right[i].IsDefined)
            {
                return left[i].IsDefined ? 1 : -1;
            }
        }

        return 0;
    }

    // 片方の項がもう片方に含まれるかを判定する。
    // smaller は含まれる側。
    // larger は含む側。
    // 含まれていれば true。
    private static bool IsSubsetOf(
        ImmutableArray<SymbolTerm> smaller,
        ImmutableArray<SymbolTerm> larger)
    {
        if (smaller.Length > larger.Length) { return false; }

        foreach (SymbolTerm literal in smaller)
        {
            if (!larger.Contains(literal)) { return false; }
        }

        return true;
    }
}
