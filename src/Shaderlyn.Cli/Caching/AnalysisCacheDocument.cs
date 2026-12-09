using System.Text.Json.Serialization;

namespace Shaderlyn.Cli.Caching;

// キャッシュに記録するルール定義。
// ルール定義もキャッシュへ書き出す。復元した診断を SARIF などへ出力するには、表題・分類・詳細ページの URL が要る。
// 実行時のルール一覧から引き直す手もあるが、設定ファイルで定義された利用者のルールは一覧に現れないため、「自作ルールの指摘だけが、気づかないままキャッシュから落ちる」ことになる。
internal sealed class CachedRule
{
    // ルール ID。
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    // ルールの表題。
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    // 分類。
    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    // 設定による上書きが無い場合の重要度。
    [JsonPropertyName("severity")]
    public string DefaultSeverity { get; set; } = string.Empty;

    // ルールの詳細説明。
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    // 詳細ドキュメントへの URL。
    [JsonPropertyName("help")]
    public string? HelpLinkUri { get; set; }
}

// キャッシュに記録する指摘 1 件。
// メッセージは組み立て終わった文字列で持つ。
// 書式と引数のまま持つと、引数の型 (数値・列挙・独自の型) をJSON へ往復させる必要があり、書式指定子の解釈がずれた瞬間に「キャッシュしたときだけ文面が違う」という最悪の症状になる。
internal sealed class CachedDiagnostic
{
    // AnalysisCacheDocument.Rules の添字。
    [JsonPropertyName("rule")]
    public int Rule { get; set; }

    // 指摘箇所があるファイルの、AnalysisCacheDocument.Sources の添字。解析したファイル自身なら -1。
    // 利用者が書いて取り込んだヘッダの指摘は、そのヘッダを指す。ヘッダは取り込むファイル一式 (CachedFile.Includes) に入っており、内容の一致はそちらで確かめる。
    [JsonPropertyName("file")]
    public int File { get; set; } = -1;

    // 指摘箇所の開始位置。
    [JsonPropertyName("start")]
    public int Start { get; set; }

    // 指摘箇所の長さ。
    [JsonPropertyName("length")]
    public int Length { get; set; }

    // 設定の上書きを適用したあとの実効重要度。
    [JsonPropertyName("severity")]
    public string Severity { get; set; } = string.Empty;

    // 報告元が重要度を明示しているかどうか。
    [JsonPropertyName("explicit")]
    public bool IsSeverityExplicit { get; set; }

    // 組み立て終わったメッセージ。
    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    // 指摘箇所をそのまま置き換えられる文字列。
    [JsonPropertyName("fix")]
    public string? SuggestedReplacement { get; set; }

    // ヘッダの中の指摘を、解析したファイルから取り込んだ経路。無ければ null。
    [JsonPropertyName("routes")]
    public List<CachedRoute>? Routes { get; set; }

    // 指摘の修正 (Core.Diagnostics.Diagnostic.Fixes)。無ければ null。
    [JsonPropertyName("fixes")]
    public List<CachedFix>? Fixes { get; set; }
}

// 指摘の修正 1 つ (Core.Diagnostics.DiagnosticFix)。
internal sealed class CachedFix
{
    // 操作の名前。
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    // 既定の候補として扱ってよいか。
    [JsonPropertyName("preferred")]
    public bool IsPreferred { get; set; }

    // 置き換えの並び。
    [JsonPropertyName("edits")]
    public List<CachedEdit> Edits { get; set; } = [];
}

// 置き換え 1 つ (Core.Diagnostics.TextReplacement)。
internal sealed class CachedEdit
{
    // 開始位置。
    [JsonPropertyName("start")]
    public int Start { get; set; }

    // 長さ。
    [JsonPropertyName("length")]
    public int Length { get; set; }

    // 置き換える文字列。
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

// ヘッダを取り込んだ経路 1 本 (Core.Diagnostics.IncludeRoute)。
internal sealed class CachedRoute
{
    // 解析したファイルの中のどこから取り込んだか (Pass "Forward" など)。
    [JsonPropertyName("origin")]
    public string? Origin { get; set; }

    // たどった #include の位置。
    [JsonPropertyName("steps")]
    public List<CachedRouteStep> Steps { get; set; } = [];
}

// 経路の #include 1 つの位置。
internal sealed class CachedRouteStep
{
    // 書いたファイルの、AnalysisCacheDocument.Sources の添字。解析したファイル自身なら -1。
    [JsonPropertyName("file")]
    public int File { get; set; } = -1;

    // 開始位置。
    [JsonPropertyName("start")]
    public int Start { get; set; }

    // 長さ。
    [JsonPropertyName("length")]
    public int Length { get; set; }
}

// 取り込んだファイル 1 つと、記録した時点でのその内容のハッシュ。
// パスは AnalysisCacheDocument.Sources の添字で持つ。
// 中規模プロジェクトでは同じヘッダ群を数百のシェーダーが取り込むため、パスをそのまま並べるとキャッシュファイルの大半が同じ文字列の繰り返しになる。
internal sealed class CachedInclude
{
    // AnalysisCacheDocument.Sources の添字。
    [JsonPropertyName("i")]
    public int Source { get; set; }

    // 記録した時点での内容のハッシュ。
    [JsonPropertyName("h")]
    public string Hash { get; set; } = string.Empty;
}

// 1 ファイル分の解析結果。
internal sealed class CachedFile
{
    // AnalysisCacheDocument.Sources の添字。
    [JsonPropertyName("i")]
    public int Source { get; set; }

    // 記録した時点でのこのファイルの内容のハッシュ。
    [JsonPropertyName("h")]
    public string Hash { get; set; } = string.Empty;

    // 解析中に解決した (あるいは解決できなかった) 取り込み先。
    // これがキャッシュの要点である。ヘッダを 1 つ修正したら、それを取り込むシェーダーはすべて解析し直さなければならない。解決できなかったパスも記録する。あとからファイルが増えれば結果が変わるためである。
    [JsonPropertyName("includes")]
    public List<CachedInclude> Includes { get; set; } = [];

    // そのファイルで報告された指摘。
    [JsonPropertyName("diagnostics")]
    public List<CachedDiagnostic> Diagnostics { get; set; } = [];
}

// キャッシュファイルの内容。
internal sealed class AnalysisCacheDocument
{
    // キャッシュの書式のバージョン。
    [JsonPropertyName("version")]
    public int Version { get; set; } = AnalysisCache.SupportedVersion;

    // 解析ツールと設定を表す鍵。
    // 一致しない場合、記録されている結果はすべて捨てる。設定やルールが変わったのに古い結果を出すのが、この仕組みの最悪の壊れ方である。
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    // ファイルパスの表。ほかの項目は添字で参照する。
    [JsonPropertyName("sources")]
    public List<string> Sources { get; set; } = [];

    // ルール定義の表。
    [JsonPropertyName("rules")]
    public List<CachedRule> Rules { get; set; } = [];

    // ファイルごとの結果。
    [JsonPropertyName("files")]
    public List<CachedFile> Files { get; set; } = [];
}

// キャッシュの入出力に使う JSON の型情報。
// Native AOT ではリフレクションによる直列化が使えないため、ソース生成された型情報を使う。
[JsonSerializable(typeof(AnalysisCacheDocument))]
internal sealed partial class AnalysisCacheJsonContext : JsonSerializerContext;
