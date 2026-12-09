using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shaderlyn.Core.IO;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Cli.Baseline;

// ベースラインに記録される指摘 1 種類分。
// 行番号は記録しない。無関係な行を 1 行足しただけでベースラインが総崩れになるようでは、既存プロジェクトへの導入という目的を果たせない。代わりに、指摘が出ている行の内容を正規化した指紋で照合する。
internal sealed class BaselineEntry
{
    // ルール ID。
    [JsonPropertyName("rule")]
    public string Rule { get; set; } = string.Empty;

    // ベースラインファイルからの相対パス。
    // 相対パスにするのは、ベースラインをバージョン管理へ入れるためである。絶対パスを記録すると、別のマシンやランナーで一切照合できない。
    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    // 指摘が出ている行の内容を正規化した指紋。
    [JsonPropertyName("snippet")]
    public string Snippet { get; set; } = string.Empty;

    // 同じ指紋で記録された件数。
    // 同じ内容の行が同じファイルに複数あると指紋が一致する。件数を持たないと、そのうち 1 件を直しても残りが抑制され続ける。
    [JsonPropertyName("count")]
    public int Count { get; set; } = 1;
}

// ベースラインファイルの内容。
internal sealed class BaselineDocument
{
    // ベースラインの書式のバージョン。
    [JsonPropertyName("version")]
    public int Version { get; set; } = DiagnosticBaseline.SupportedVersion;

    // 記録された指摘。
    [JsonPropertyName("entries")]
    public List<BaselineEntry> Entries { get; set; } = [];
}

// ベースラインの入出力に使う JSON の型情報。
// Native AOT ではリフレクションによる直列化が使えないため、ソース生成された型情報を使う。
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(BaselineDocument))]
internal sealed partial class BaselineJsonContext : JsonSerializerContext;

// 既存の指摘を凍結し、新規に混入したものだけを報告する仕組み。
// 既存プロジェクトへ静的解析を導入するには、これが無いと始まらない。数百件の指摘が出る状態で「すべて直してから導入する」のは現実的でなく、かといって指摘を放置したまま運用しても新規の混入に気づけない。
// ベースラインはバージョン管理へ入れることを前提としている。そのためパスは相対で記録し、内容の順序も決定的にする。実行のたびに差分が出るファイルはバージョン管理に置けない。
internal sealed class DiagnosticBaseline
{
    // このツールが理解するベースラインの書式のバージョン。
    public const int SupportedVersion = 1;

    // ベースラインファイルの既定の名前。
    public const string FileName = ".shaderlyn-baseline.json";

    private readonly Dictionary<string, int> _remaining;
    private readonly string _baseDirectory;

    private DiagnosticBaseline(Dictionary<string, int> remaining, string baseDirectory)
    {
        _remaining = remaining;
        _baseDirectory = baseDirectory;
    }

    // 記録されている指摘の総数。
    public int TotalCount { get; private init; }

    // ベースラインファイルを読み込む。
    // filePath はベースラインファイルのパス。
    // error は読み込みに失敗した場合の説明。
    // 読み込んだベースライン。失敗した場合は null。
    // 読み込みの失敗を握り潰してはならない。ベースラインが読めていないことに気づかないまま実行すると、抑制されるはずの指摘が大量に出るか、逆に「新規の指摘が無い」と誤解する状態になる。
    public static DiagnosticBaseline? Load(string filePath, out string? error)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        try
        {
            string json = System.IO.File.ReadAllText(filePath);
            BaselineDocument? document = JsonSerializer.Deserialize(json, BaselineJsonContext.Default.BaselineDocument);

            if (document is null)
            {
                error = "ベースラインファイルの内容が空です。";
                return null;
            }

            if (document.Version > SupportedVersion)
            {
                error = $"ベースラインのバージョン {document.Version} はこのツールより新しいものです "
                    + $"(対応しているバージョン: {SupportedVersion})。";
                return null;
            }

            Dictionary<string, int> remaining = new(StringComparer.Ordinal);
            int total = 0;

            foreach (BaselineEntry entry in document.Entries)
            {
                string key = CreateKey(entry.Rule, entry.File, entry.Snippet);
                int count = Math.Max(1, entry.Count);

                remaining[key] = remaining.GetValueOrDefault(key) + count;
                total += count;
            }

            error = null;
            return new DiagnosticBaseline(remaining, GetBaseDirectory(filePath)) { TotalCount = total };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = ex is JsonException ? "中身が壊れているか、ベースラインの形式ではありません。" : FileErrorDescriber.Describe(ex, filePath);
            return null;
        }
    }

    // ベースラインに記録されていない指摘だけを残す。
    // diagnostics は対象の診断。
    // 新規に混入した診断。
    // 同じ指紋が複数記録されている場合、その件数までを抑制する。件数を超えた分は新規として報告する。
    public ImmutableArray<Diagnostic> Filter(ImmutableArray<Diagnostic> diagnostics)
    {
        Dictionary<string, int> budget = new(_remaining, StringComparer.Ordinal);
        ImmutableArray<Diagnostic>.Builder kept = ImmutableArray.CreateBuilder<Diagnostic>();

        foreach (Diagnostic diagnostic in diagnostics)
        {
            string key = CreateKey(diagnostic, _baseDirectory);

            if (budget.TryGetValue(key, out int count) && count > 0)
            {
                budget[key] = count - 1;
                continue;
            }

            kept.Add(diagnostic);
        }

        return kept.ToImmutable();
    }

    // 診断からベースラインファイルの内容を組み立てる。
    // diagnostics は記録する診断。
    // filePath はベースラインファイルのパス。相対パスの基点になる。
    // 書き出す JSON。
    // 出力は決定的に並べる。実行のたびに差分が出るファイルはバージョン管理に置けない。
    public static string CreateContent(ImmutableArray<Diagnostic> diagnostics, string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        string baseDirectory = GetBaseDirectory(filePath);
        Dictionary<string, BaselineEntry> entries = new(StringComparer.Ordinal);

        foreach (Diagnostic diagnostic in diagnostics)
        {
            string relativePath = GetRelativePath(diagnostic.Location.FilePath, baseDirectory);
            string snippet = ComputeSnippet(diagnostic);
            string key = CreateKey(diagnostic.Id, relativePath, snippet);

            if (entries.TryGetValue(key, out BaselineEntry? existing))
            {
                existing.Count++;
                continue;
            }

            entries[key] = new BaselineEntry
            {
                Rule = diagnostic.Id,
                File = relativePath,
                Snippet = snippet,
                Count = 1,
            };
        }

        BaselineDocument document = new()
        {
            Version = SupportedVersion,
            Entries =
            [
                .. entries.Values
                    .OrderBy(e => e.File, StringComparer.Ordinal)
                    .ThenBy(e => e.Rule, StringComparer.Ordinal)
                    .ThenBy(e => e.Snippet, StringComparer.Ordinal)
            ],
        };

        return JsonSerializer.Serialize(document, BaselineJsonContext.Default.BaselineDocument);
    }

    // ベースラインファイルの置かれたフォルダーを求める。
    // filePath はベースラインファイルのパス。
    // 基点となるフォルダー。
    private static string GetBaseDirectory(string filePath)
        => Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? Directory.GetCurrentDirectory();

    private static string CreateKey(Diagnostic diagnostic, string baseDirectory)
        => CreateKey(
            diagnostic.Id,
            GetRelativePath(diagnostic.Location.FilePath, baseDirectory),
            ComputeSnippet(diagnostic));

    private static string CreateKey(string ruleId, string relativePath, string snippet)
        => $"{ruleId}\0{relativePath}\0{snippet}";

    // パスをベースラインファイルからの相対に直す。
    // baseDirectory は基点となるフォルダー。
    // 相対パス。区切りは / に統一する。
    // 区切り文字を統一するのは、Windows で作ったベースラインをLinux のランナーで照合できるようにするためである。
    private static string GetRelativePath(string path, string baseDirectory)
    {
        try
        {
            return Path.GetRelativePath(baseDirectory, path).Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return path.Replace('\\', '/');
        }
    }

    // 指摘が出ている行の内容から指紋を計算する。
    // 16 桁の 16 進数。
    // SARIF の partialFingerprints と同じ計算を使う。別々に計算すると、片方だけが一致しなくなるという分かりにくい挙動になる。
    private static string ComputeSnippet(Diagnostic diagnostic)
        => DiagnosticFingerprint.ComputeSnippetHash(diagnostic);
}
