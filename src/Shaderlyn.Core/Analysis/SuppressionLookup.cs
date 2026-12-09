using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Core.Analysis;

// ソースコード中の抑制コメントを集めて、どの指摘を抑制するかを判定する。
// 抑制コメントは 5 種類ある。いずれもコメントの中に書く。
// shaderlyn-disable-next-line [ID...]次の 1 行を抑制する
// shaderlyn-disable-line [ID...]その行を抑制する (行末コメントとして書く)
// shaderlyn-disable [ID...]その行以降を抑制する
// shaderlyn-enable [ID...]抑制を解除する
// shaderlyn-disable-file [ID...]ファイル全体を抑制する
// ルール ID を省略すると、そのコメントはすべてのルールに効く。
// テキストとして走査する。 構文木の trivia を辿らないのは、ShaderLab と HLSL の両方に、さらに include されたファイルにも同じ仕組みで対応するためである。
// 抑制の書き方が言語によって変わるのは利用者にとって理不尽であり、木の形に依存させると必ずそうなる。
internal sealed class SuppressionLookup
{
    // 抑制コメントの目印。
    private const string Marker = "shaderlyn-";

    // ソーステキストごとの索引を共有するための保管庫。
    // 同じヘッダが多数のファイルから取り込まれるため、索引を毎回作り直すと走査の費用が積み上がる。キーは参照であり、内容の比較ではない。
    // キーを弱参照で持つ。この保管庫は static であり、プロセスの寿命まで残る。編集のたびに新しいソーステキストができる常駐プロセスで強参照にすると、一度解析したテキストがすべて解放されなくなる。
    private static readonly ConditionalWeakTable<SourceText, SuppressionLookup> Cache = [];

    private readonly ImmutableArray<SuppressionRange> _ranges;

    private SuppressionLookup(ImmutableArray<SuppressionRange> ranges) => _ranges = ranges;

    // 抑制が 1 つも書かれていないかどうか。
    public bool IsEmpty => _ranges.IsEmpty;

    // 抑制が有効な範囲 1 つ。
    // StartLine は開始行 (この行を含む)。
    // EndLine は終了行 (この行を含む)。
    // RuleId は対象のルール ID。すべてのルールが対象の場合は null。
    private readonly record struct SuppressionRange(int StartLine, int EndLine, string? RuleId);

    // ソーステキストの索引を取得する。未作成であればここで走査する。
    // 抑制の索引。
    public static SuppressionLookup GetOrCreate(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Cache.GetValue(text, static source => Build(source));
    }

    // 指定した位置の指摘が抑制されているかを判定する。
    // line は0 始まりの行番号。
    // 抑制されている場合は true。
    public bool IsSuppressed(string ruleId, int line)
    {
        ArgumentNullException.ThrowIfNull(ruleId);

        foreach (SuppressionRange range in _ranges)
        {
            if (line >= range.StartLine
                && line <= range.EndLine
                && (range.RuleId is null || string.Equals(range.RuleId, ruleId, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    // ソーステキストを走査して抑制の範囲を組み立てる。
    // 組み立てた索引。
    private static SuppressionLookup Build(SourceText text)
    {
        ImmutableArray<SuppressionRange>.Builder ranges = ImmutableArray.CreateBuilder<SuppressionRange>();

        // 「ここから抑制」に対応する解除がまだ現れていないもの。
        // ルール ID ごとに開始行を覚えておく。null のキーはすべてのルールを表す。
        Dictionary<string, int> openRanges = new(StringComparer.OrdinalIgnoreCase);
        const string allRulesKey = "\0all";

        for (int line = 0; line < text.LineCount; line++)
        {
            string content = text.GetLineText(line);

            if (!TryReadDirective(content, out string kind, out ImmutableArray<string> ruleIds))
            {
                continue;
            }

            switch (kind)
            {
                case "disable-file":
                    AddRanges(ranges, 0, int.MaxValue, ruleIds);
                    break;

                case "disable-next-line":
                    AddRanges(ranges, line + 1, line + 1, ruleIds);
                    break;

                case "disable-line":
                    AddRanges(ranges, line, line, ruleIds);
                    break;

                case "disable":
                    foreach (string key in EnumerateKeys(ruleIds, allRulesKey))
                    {
                        openRanges.TryAdd(key, line);
                    }

                    break;

                case "enable":
                    foreach (string key in EnumerateKeys(ruleIds, allRulesKey))
                    {
                        if (openRanges.Remove(key, out int start))
                        {
                            ranges.Add(new SuppressionRange(
                                start, line, key == allRulesKey ? null : key));
                        }
                    }

                    break;
            }
        }

        // 解除されなかった「ここから抑制」はファイル末尾まで有効とする。
        foreach ((string key, int start) in openRanges)
        {
            ranges.Add(new SuppressionRange(start, int.MaxValue, key == allRulesKey ? null : key));
        }

        return new SuppressionLookup(ranges.ToImmutable());
    }

    // ルール ID の一覧を、索引のキーへ変換する。
    // ruleIds は書かれていたルール ID。空の場合はすべてのルールが対象。
    // allRulesKey はすべてのルールを表すキー。
    // キーの列。
    private static IEnumerable<string> EnumerateKeys(ImmutableArray<string> ruleIds, string allRulesKey)
        => ruleIds.IsEmpty ? [allRulesKey] : ruleIds;

    // 抑制の範囲を、対象のルールごとに追加する。
    // ranges は追加先。
    // startLine は開始行。
    // endLine は終了行。
    // ruleIds は対象のルール ID。空の場合はすべてのルール。
    private static void AddRanges(
        ImmutableArray<SuppressionRange>.Builder ranges,
        int startLine,
        int endLine,
        ImmutableArray<string> ruleIds)
    {
        if (ruleIds.IsEmpty)
        {
            ranges.Add(new SuppressionRange(startLine, endLine, null));
            return;
        }

        foreach (string ruleId in ruleIds)
        {
            ranges.Add(new SuppressionRange(startLine, endLine, ruleId));
        }
    }

    // 1 行から抑制コメントを読み取る。
    // content は行の内容。
    // kind は読み取った指示の種類。
    // ruleIds は読み取ったルール ID。
    // 抑制コメントであれば true。
    // コメントの中にあることを確かめる。目印を含む文字列リテラルを抑制コメントと誤認すると、意図せず指摘が消える。指摘が消えたことには誰も気づけない。
    private static bool TryReadDirective(string content, out string kind, out ImmutableArray<string> ruleIds)
    {
        kind = string.Empty;
        ruleIds = [];

        int markerIndex = content.IndexOf(Marker, StringComparison.Ordinal);
        if (markerIndex < 0 || !IsInsideComment(content, markerIndex))
        {
            return false;
        }

        ReadOnlySpan<char> rest = content.AsSpan(markerIndex + Marker.Length);

        int nameLength = 0;
        while (nameLength < rest.Length && (char.IsAsciiLetter(rest[nameLength]) || rest[nameLength] == '-'))
        {
            nameLength++;
        }

        kind = rest[..nameLength].ToString();

        if (kind is not ("disable" or "enable" or "disable-line" or "disable-next-line" or "disable-file"))
        {
            return false;
        }

        ImmutableArray<string>.Builder ids = ImmutableArray.CreateBuilder<string>();

        // ルール ID はカンマまたは空白で区切って並べられる。
        foreach (string token in rest[nameLength..].ToString()
            .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            // コメントの続きに説明を書けるようにする。
            // ルール ID の形をしていないものが現れたら、そこから先は説明とみなす。
            if (!LooksLikeRuleId(token))
            {
                break;
            }

            ids.Add(token);
        }

        ruleIds = ids.ToImmutable();
        return true;
    }

    // 目印がコメントの中にあるかを判定する。
    // content は行の内容。
    // markerIndex は目印の位置。
    // コメントの中であれば true。
    // 同じ行の目印より前に // か /* があることを確かめる。複数行コメントの途中の行までは追わない。抑制コメントを複数行コメントの中に書く必然性が無いためである。
    private static bool IsInsideComment(string content, int markerIndex)
    {
        for (int i = 0; i + 1 < markerIndex; i++)
        {
            if (content[i] == '/' && content[i + 1] is '/' or '*')
            {
                return true;
            }
        }

        return false;
    }

    // 文字列がルール ID の形をしているかを判定する。
    // token は判定する文字列。
    // ルール ID の形であれば true。
    // Diagnostics.DiagnosticDescriptor と同じ「英大文字の接頭辞 + 4 桁」の形で判定する。
    private static bool LooksLikeRuleId(string token)
    {
        if (token.Length < 5)
        {
            return false;
        }

        int digits = 0;
        while (digits < 4 && char.IsAsciiDigit(token[^(digits + 1)]))
        {
            digits++;
        }

        if (digits != 4)
        {
            return false;
        }

        foreach (char c in token.AsSpan(0, token.Length - 4))
        {
            if (!char.IsAsciiLetterUpper(c))
            {
                return false;
            }
        }

        return true;
    }
}
