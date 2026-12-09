using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace Shaderlyn.Configuration;

// 設定ファイルの symbols: で宣言した、構成の軸になるシンボル。
// Name はシンボルの名前。
// Values はとりうる値。空なら「定義されているか・いないか」。先頭が既定の値。
// Line は書いた 0 始まりの行。
internal sealed record ConfiguredSymbol(string Name, ImmutableArray<int> Values, int Line);

// 設定ファイルの symbols: で宣言した、同時には有効にならないシンボルの組。
// Symbols は組のシンボル。
// RequiresOne はどれか 1 つが必ず有効か (one-of)。そうでなければ at-most-one。
// Line は書いた 0 始まりの行。
internal sealed record ConfiguredSymbolGroup(ImmutableArray<string> Symbols, bool RequiresOne, int Line);

// 設定ファイルの units: に書いた、コンパイル単位 1 つ。
// Files は対象のファイルの glob (Shaders/**/*.hlsl)。設定ファイルの場所からの相対。
// BaseDirectory はglob の基点 (設定ファイルのあるフォルダー)。
// Line は書いた 0 始まりの行。
// 1 つのファイルに複数の単位を当てられる。 頂点シェーダーとピクセルシェーダーを 1 つのファイルに書き、エントリポイントを変えて 2 回コンパイルする構成がそうである。
internal sealed record ConfiguredUnit(string Files, string BaseDirectory, int Line)
{
    private Regex? _pattern;

    // エントリポイントの関数名 (entry)。
    public string? Entry { get; init; }

    // コンパイルのターゲット (target、ps_6_6 の形)。
    public string? Target { get; init; }

    // Slang のエントリポイントのステージ (stage、slangc の -stage と同じ名前)。
    public string? Stage { get; init; }

    // この単位でだけ定義するマクロ (defines)。NAME または NAME=VALUE。
    public ImmutableArray<string> Defines { get; init; } = [];

    // この単位で使う構成の軸 (symbols)。null なら symbols: で宣言したものすべて。
    public ImmutableArray<string>? Symbols { get; init; }

    // ファイルがこの単位の対象かを判定する。
    // filePath はファイルのパス。
    // 対象なら true。
    public bool Matches(string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        string relative = Path.GetRelativePath(BaseDirectory, Path.GetFullPath(filePath)).Replace('\\', '/');
        return (_pattern ??= PathGlob.ToRegex(Files)).IsMatch(relative);
    }
}

// パスの glob (** / * / ?) を正規表現に直す。
// 区切りは /。**/ は 0 個以上のフォルダー、* と ? は区切りをまたがない。Windows では大文字と小文字を区別しない (ファイルシステムに合わせる)。
internal static class PathGlob
{
    // glob を正規表現に直す。
    // glob はglob。
    // パス全体に一致する正規表現。
    public static Regex ToRegex(string glob)
    {
        ArgumentNullException.ThrowIfNull(glob);

        string pattern = glob.Replace('\\', '/');

        if (pattern.StartsWith("./", StringComparison.Ordinal))
        {
            pattern = pattern[2..];
        }

        StringBuilder regex = new("^");

        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];

            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                bool slash = i + 2 < pattern.Length && pattern[i + 2] == '/';
                regex.Append(slash ? "(?:.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else if (c == '*')
            {
                regex.Append("[^/]*");
            }
            else if (c == '?')
            {
                regex.Append("[^/]");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        regex.Append('$');

        RegexOptions options = RegexOptions.CultureInvariant;

        if (OperatingSystem.IsWindows())
        {
            options |= RegexOptions.IgnoreCase;
        }

        return new Regex(regex.ToString(), options);
    }
}
