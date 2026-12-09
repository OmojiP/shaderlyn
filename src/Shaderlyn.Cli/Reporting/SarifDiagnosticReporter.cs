using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Shaderlyn.Cli.Fixing;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Cli.Reporting;

// 診断を SARIF 2.1.0 として出力する。
// GitHub の Code Scanning へアップロードするための形式である。アップロードすると PR の差分にインライン注釈が出て、セキュリティタブに一覧が蓄積される。
// 直列化は手で書いている。SARIF の構造は入れ子が深く、必要なのはそのごく一部である。対応する型を並べるより、書き出す内容をそのまま読めるほうが保守しやすい。
// Native AOT でリフレクションによる直列化が使えないという事情もある。
internal sealed class SarifDiagnosticReporter
{
    // SARIF のバージョン。GitHub が受け付けるのは 2.1.0 である。
    private const string SarifVersion = "2.1.0";

    // スキーマの URI。
    private const string SchemaUri =
        "https://raw.githubusercontent.com/oasis-tcs/sarif-spec/master/Schemata/sarif-schema-2.1.0.json";

    private readonly ImmutableArray<DiagnosticDescriptor> _rules;
    private readonly string _basePath;
    private readonly string _toolVersion;
    private readonly IncludeTraceMode _includeTrace;

    // SARIF レポータを生成する。
    // rules は出力に含めるルール定義。
    // basePath はファイルパスを相対化する基点。
    // toolVersion はツールのバージョン。
    // includeTrace はヘッダの中の指摘に、取り込んだ経路を relatedLocations として出すか。IncludeTraceMode.None でなければすべて出す。
    public SarifDiagnosticReporter(
        ImmutableArray<DiagnosticDescriptor> rules,
        string basePath,
        string toolVersion,
        IncludeTraceMode includeTrace = IncludeTraceMode.First)
    {
        ArgumentNullException.ThrowIfNull(basePath);
        ArgumentNullException.ThrowIfNull(toolVersion);

        _rules = rules;
        _basePath = basePath;
        _toolVersion = toolVersion;
        _includeTrace = includeTrace;
    }

    // 診断の一覧を SARIF として整形する。
    // diagnostics は出力する診断。
    // SARIF の JSON。
    public string Format(ImmutableArray<Diagnostic> diagnostics)
    {
        ArrayBufferWriter<byte> buffer = new();

        // 非 ASCII 文字をそのまま出す。詳細は JsonDiagnosticReporter.WriterOptions を参照。
        using (Utf8JsonWriter writer = new(buffer, JsonDiagnosticReporter.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("$schema", SchemaUri);
            writer.WriteString("version", SarifVersion);

            writer.WriteStartArray("runs");
            WriteRun(writer, diagnostics);
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void WriteRun(Utf8JsonWriter writer, ImmutableArray<Diagnostic> diagnostics)
    {
        writer.WriteStartObject();

        writer.WriteStartObject("tool");
        writer.WriteStartObject("driver");
        writer.WriteString("name", "shaderlyn");
        writer.WriteString("semanticVersion", _toolVersion);
        writer.WriteString("informationUri", "https://github.com/OmojiP/shaderlyn");

        writer.WriteStartArray("rules");

        foreach (DiagnosticDescriptor rule in _rules)
        {
            WriteRule(writer, rule);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WriteStartArray("results");

        foreach (Diagnostic diagnostic in diagnostics)
        {
            WriteResult(writer, diagnostic);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    // ルール定義 1 件を書き出す。
    // rule は対象のルール。
    // defaultConfiguration.level は既定の重要度であり、実際の指摘の重要度 (設定で上書きされうる) とは別に書く。GitHub は結果側の level を優先する。
    private static void WriteRule(Utf8JsonWriter writer, DiagnosticDescriptor rule)
    {
        writer.WriteStartObject();
        writer.WriteString("id", rule.Id);
        writer.WriteString("name", rule.Id);

        writer.WriteStartObject("shortDescription");
        writer.WriteString("text", rule.Title);
        writer.WriteEndObject();

        if (rule.Description is { Length: > 0 } description)
        {
            writer.WriteStartObject("fullDescription");
            writer.WriteString("text", description);
            writer.WriteEndObject();

            // GitHub のアラート画面はここを本文として表示する。
            writer.WriteStartObject("help");
            writer.WriteString("text", description);
            writer.WriteEndObject();
        }

        if (rule.HelpLinkUri is { Length: > 0 } helpLink)
        {
            writer.WriteString("helpUri", helpLink);
        }

        writer.WriteStartObject("defaultConfiguration");
        writer.WriteString("level", ToSarifLevel(rule.DefaultSeverity));
        writer.WriteEndObject();

        writer.WriteStartObject("properties");
        writer.WriteStartArray("tags");
        writer.WriteStringValue(rule.Category);
        writer.WriteEndArray();
        writer.WriteEndObject();

        writer.WriteEndObject();
    }

    // 指摘 1 件を書き出す。
    // partialFingerprints を必ず付ける。これが無いと、GitHub は行番号を含めた位置で同一性を判断する。
    // 無関係な行を足しただけで同じ問題が新しいアラートとして立ち上がり、解決済みのアラートが積み上がっていく。
    private void WriteResult(Utf8JsonWriter writer, Diagnostic diagnostic)
    {
        LinePositionSpan lineSpan = diagnostic.Location.LineSpan;

        writer.WriteStartObject();
        writer.WriteString("ruleId", diagnostic.Id);
        writer.WriteString("level", ToSarifLevel(diagnostic.Severity));

        writer.WriteStartObject("message");
        writer.WriteString("text", diagnostic.GetMessage());
        writer.WriteEndObject();

        writer.WriteStartArray("locations");
        writer.WriteStartObject();
        writer.WriteStartObject("physicalLocation");

        writer.WriteStartObject("artifactLocation");
        writer.WriteString("uri", ToRelativeUri(diagnostic.Location.FilePath));
        writer.WriteEndObject();

        // SARIF の行・桁はいずれも 1 始まりである。内部表現は 0 始まりなので変換する。
        writer.WriteStartObject("region");
        writer.WriteNumber("startLine", lineSpan.Start.Line + 1);
        writer.WriteNumber("startColumn", lineSpan.Start.Character + 1);
        writer.WriteNumber("endLine", lineSpan.End.Line + 1);
        writer.WriteNumber("endColumn", lineSpan.End.Character + 1);
        writer.WriteEndObject();

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndArray();

        WriteIncludeRoutes(writer, diagnostic);

        WriteFixes(writer, diagnostic);

        writer.WriteStartObject("partialFingerprints");
        writer.WriteString("shaderlyn/v1", DiagnosticFingerprint.ComputeSnippetHash(diagnostic));
        writer.WriteEndObject();

        writer.WriteEndObject();
    }

    // 指摘の修正を、SARIF の fixes として書き出す。修正が無ければ何も書かない。
    // diagnostic は対象の指摘。
    // 置き換えは deletedRegion と insertedContent の組で書く。差し込みは、始まりと終わりが同じ範囲になる。
    // SARIF の fix には既定の候補を表す項目が無いので、properties に preferred として書く。
    private void WriteFixes(Utf8JsonWriter writer, Diagnostic diagnostic)
    {
        SourceText source = diagnostic.Location.Source;
        ImmutableArray<DiagnosticFix> fixes = DiagnosticFixes.Collect(diagnostic, source.Length);

        if (fixes.IsEmpty)
        {
            return;
        }

        writer.WriteStartArray("fixes");

        foreach (DiagnosticFix fix in fixes)
        {
            writer.WriteStartObject();
            writer.WriteStartObject("description");
            writer.WriteString("text", fix.Title);
            writer.WriteEndObject();

            writer.WriteStartArray("artifactChanges");
            writer.WriteStartObject();
            writer.WriteStartObject("artifactLocation");
            writer.WriteString("uri", ToRelativeUri(diagnostic.Location.FilePath));
            writer.WriteEndObject();
            writer.WriteStartArray("replacements");

            foreach (TextReplacement replacement in fix.Replacements)
            {
                LinePositionSpan span = source.GetLinePositionSpan(replacement.Span);
                writer.WriteStartObject();
                writer.WriteStartObject("deletedRegion");
                writer.WriteNumber("startLine", span.Start.Line + 1);
                writer.WriteNumber("startColumn", span.Start.Character + 1);
                writer.WriteNumber("endLine", span.End.Line + 1);
                writer.WriteNumber("endColumn", span.End.Character + 1);
                writer.WriteEndObject();
                writer.WriteStartObject("insertedContent");
                writer.WriteString("text", replacement.NewText);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartObject("properties");
            writer.WriteBoolean("preferred", fix.IsPreferred);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    // ヘッダの中の指摘に、取り込んだ経路の #include を relatedLocations として添える。
    // GitHub のコードスキャンは、関連する場所としてリンクを出す。
    private void WriteIncludeRoutes(Utf8JsonWriter writer, Diagnostic diagnostic)
    {
        if (_includeTrace == IncludeTraceMode.None || diagnostic.IncludeRoutes.IsEmpty)
        {
            return;
        }

        writer.WriteStartArray("relatedLocations");
        int id = 1;

        for (int r = 0; r < diagnostic.IncludeRoutes.Length; r++)
        {
            IncludeRoute route = diagnostic.IncludeRoutes[r];

            for (int s = 0; s < route.Includes.Length; s++)
            {
                Location step = route.Includes[s];
                LinePositionSpan span = step.LineSpan;

                writer.WriteStartObject();
                writer.WriteNumber("id", id++);

                writer.WriteStartObject("physicalLocation");
                writer.WriteStartObject("artifactLocation");
                writer.WriteString("uri", ToRelativeUri(step.FilePath));
                writer.WriteEndObject();
                writer.WriteStartObject("region");
                writer.WriteNumber("startLine", span.Start.Line + 1);
                writer.WriteNumber("startColumn", span.Start.Character + 1);
                writer.WriteNumber("endLine", span.End.Line + 1);
                writer.WriteNumber("endColumn", span.End.Character + 1);
                writer.WriteEndObject();
                writer.WriteEndObject();

                string origin = s == 0 && route.Origin is { } o ? $" ({o})" : string.Empty;
                writer.WriteStartObject("message");
                writer.WriteString("text", $"取り込み元 (経路 {r + 1} の {s + 1} 段目){origin}");
                writer.WriteEndObject();

                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }

    // ファイルパスを、リポジトリのルートからの相対 URI に直す。
    // 相対 URI。
    // 絶対パスのままでは GitHub がリポジトリ内のファイルへ対応づけられない。対応づかない結果はアラートとして表示されず、「アップロードは成功したのに何も出ない」という分かりにくい失敗になる。区切りは / に統一する。
    // SARIF の URI はそう定められている。
    private string ToRelativeUri(string path)
    {
        try
        {
            string relative = Path.GetRelativePath(_basePath, path).Replace('\\', '/');

            // 基点の外にあるファイルは相対化しても意味が無いので、そのまま渡す。
            return relative.StartsWith("..", StringComparison.Ordinal) ? path.Replace('\\', '/') : relative;
        }
        catch (ArgumentException)
        {
            return path.Replace('\\', '/');
        }
    }

    // 重要度を SARIF の水準へ変換する。
    // severity は対象の重要度。
    // SARIF の level。
    private static string ToSarifLevel(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => "error",
        DiagnosticSeverity.Warning => "warning",
        _ => "note",
    };
}
