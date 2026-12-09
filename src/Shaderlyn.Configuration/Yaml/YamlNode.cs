using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Shaderlyn.Configuration.Yaml;

// 読み込んだ YAML の 1 要素。
// スカラー・写像 (マッピング)・並び (シーケンス) の 3 種類しか持たない。設定ファイルの表現に必要なのはこれだけである。
// どの要素も元の行番号を保持する。設定の誤りは、その設定が書かれた行を指して報告できなければ直せない。
internal abstract class YamlNode
{
    // 要素が書かれていた 0 始まりの行番号。
    public required int Line { get; init; }
}

// スカラー値。
internal sealed class YamlScalar : YamlNode
{
    // 値の文字列表現。
    public required string Value { get; init; }

    // 真偽値として解釈する。
    // value は解釈できた値。
    // 解釈できた場合は true。
    // YAML 1.1 で真偽値として扱われる綴りのうち、実際に使われるものを受け付ける。
    public bool TryGetBoolean(out bool value)
    {
        switch (Value.ToLowerInvariant())
        {
            case "true" or "yes" or "on":
                value = true;
                return true;

            case "false" or "no" or "off":
                value = false;
                return true;

            default:
                value = false;
                return false;
        }
    }

    // 整数として解釈する。
    // value は解釈できた値。
    // 解釈できた場合は true。
    public bool TryGetInt32(out int value)
        => int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    // 値をそのまま返す。
    // スカラーの文字列表現。
    public override string ToString() => Value;
}

// キーと値の対応。
internal sealed class YamlMapping : YamlNode
{
    // キーから値への対応。
    // キーの大文字小文字は区別する。設定ファイルのキーは仕様として決まっており、揺れを許すと「書いたつもりが効いていない」誤りを見逃す。
    public required ImmutableDictionary<string, YamlNode> Entries { get; init; }

    // キーが現れた順。
    // 診断を書かれた順に報告するために保持する。
    public required ImmutableArray<string> Keys { get; init; }

    // 指定したキーの値を取り出す。
    // key はキー。
    // node は見つかった値。
    // 見つかった場合は true。
    public bool TryGet(string key, [NotNullWhen(true)] out YamlNode? node)
        => Entries.TryGetValue(key, out node);

    // 指定したキーの値をスカラーとして取り出す。
    // key はキー。
    // scalar は見つかったスカラー。
    // 見つかり、かつスカラーであれば true。
    public bool TryGetScalar(string key, [NotNullWhen(true)] out YamlScalar? scalar)
    {
        scalar = Entries.TryGetValue(key, out YamlNode? node) ? node as YamlScalar : null;
        return scalar is not null;
    }
}

// 値の並び。
internal sealed class YamlSequence : YamlNode
{
    // 並びの要素。
    public required ImmutableArray<YamlNode> Items { get; init; }
}
