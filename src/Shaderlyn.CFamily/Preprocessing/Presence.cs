namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>コードやマクロの定義が存在する構成の集合。</summary>
/// <remarks>
/// 組み立て方だけを保持する不変の値なので、別のファイルの解析へ渡せる。
/// 成り立つかの判定と、表示用の条件への変換は <see cref="ConfigurationSpace"/> が行う。
/// </remarks>
internal sealed class Presence
{
    private Presence(PresenceKind kind, string? symbol = null, Presence? left = null, Presence? right = null)
    {
        Kind = kind;
        Symbol = symbol;
        Left = left;
        Right = right;

        ulong hash = 14695981039346656037 ^ (ulong)kind;

        if (symbol is not null)
        {
            MacroDefinition.Fold(ref hash, symbol);
        }

        hash = ((hash * 1099511628211) ^ (left?.ContentHash ?? 0)) * 1099511628211;
        ContentHash = (hash ^ (right?.ContentHash ?? 0)) * 1099511628211;
    }

    /// <summary>すべての構成。</summary>
    public static Presence Always { get; } = new(PresenceKind.Always);

    /// <summary>どの構成でもない。</summary>
    public static Presence Never { get; } = new(PresenceKind.Never);

    /// <summary>組み立て方の種類。</summary>
    public PresenceKind Kind { get; }

    /// <summary><see cref="PresenceKind.Symbol"/> のシンボル。</summary>
    public string? Symbol { get; }

    /// <summary>左の集合。否定ではその対象。</summary>
    public Presence? Left { get; }

    /// <summary>右の集合。</summary>
    public Presence? Right { get; }

    /// <summary>組み立て方のハッシュ。同じ手順で組み立てた集合を、別の解析どうしで照合するために使用する。</summary>
    public ulong ContentHash { get; }

    /// <summary>シンボルが有効な構成を作る。</summary>
    /// <param name="symbol">シンボル。値を持つシンボルは <c>QUALITY==1</c> の形。</param>
    /// <returns>構成の集合。</returns>
    public static Presence Of(string symbol) => new(PresenceKind.Symbol, symbol);

    /// <summary>両方に含まれる構成を組み立てる。簡単にはしない (<see cref="ConfigurationSpace.And"/>)。</summary>
    /// <param name="left">左の集合。</param>
    /// <param name="right">右の集合。</param>
    /// <returns>構成の集合。</returns>
    public static Presence And(Presence left, Presence right) => new(PresenceKind.And, null, left, right);

    /// <summary>どちらかに含まれる構成を組み立てる。簡単にはしない (<see cref="ConfigurationSpace.Or"/>)。</summary>
    /// <param name="left">左の集合。</param>
    /// <param name="right">右の集合。</param>
    /// <returns>構成の集合。</returns>
    public static Presence Or(Presence left, Presence right) => new(PresenceKind.Or, null, left, right);

    /// <summary>含まれない構成を作る。</summary>
    /// <returns>構成の集合。</returns>
    public Presence Not() => Kind switch
    {
        PresenceKind.Always => Never,
        PresenceKind.Never => Always,
        PresenceKind.Not => Left!,
        _ => new(PresenceKind.Not, null, this),
    };
}

/// <summary><see cref="Presence"/> の組み立て方。</summary>
internal enum PresenceKind
{
    /// <summary>すべての構成。</summary>
    Always,

    /// <summary>どの構成でもない。</summary>
    Never,

    /// <summary>シンボルが有効な構成。</summary>
    Symbol,

    /// <summary>含まれない構成。</summary>
    Not,

    /// <summary>両方に含まれる構成。</summary>
    And,

    /// <summary>どちらかに含まれる構成。</summary>
    Or,
}
