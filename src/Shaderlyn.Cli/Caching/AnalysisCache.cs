using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.IO;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Cli.Caching;

// --cache を指定した実行間で解析結果を再利用する。ヘッダの変更でも無効になるよう、取り込み先をキーに含める。
// 絶対パスを記録するため、別マシンに移してもキーが一致しない。
internal sealed class AnalysisCache
{
    // このツールが理解するキャッシュの書式のバージョン。
    public const int SupportedVersion = 3;

    // ファイルが存在しない (あるいは読めない) ことを表すハッシュ。
    // 実際のハッシュと衝突しない値にしてある。「無かった」ことを記録しないと、あとからヘッダが増えても使い回してしまう。
    private const string MissingHash = "-";

    // パスの比較に使う比較子。
    // Windows では大文字小文字が区別されない。セマンティックモデルが取り込み先を集める際も同じ比較をしている。
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private readonly ConcurrentDictionary<string, Entry> _loaded;
    private readonly ConcurrentDictionary<string, Entry> _fresh = new(PathComparer);
    private readonly ConcurrentDictionary<string, string> _fileHashes = new(PathComparer);

    // 復元のために読んだ、取り込んだファイルのテキスト。
    private readonly ConcurrentDictionary<string, SourceText?> _includedTexts = new(PathComparer);
    private readonly string _key;
    private int _hits;
    private int _misses;

    private AnalysisCache(string key, ConcurrentDictionary<string, Entry> loaded)
    {
        _key = key;
        _loaded = loaded;
    }

    // 前回の結果を使い回せた件数。
    public int Hits => _hits;

    // 使い回せず解析した件数。
    public int Misses => _misses;

    // 読み込めた記録の件数。
    public int LoadedCount => _loaded.Count;

    // キャッシュファイルを読み込む。
    // filePath はキャッシュファイルのパス。存在しなくてよい。
    // key は解析ツールと設定を表す鍵。一致しない記録は捨てる。
    // warning は読み込めなかった場合の説明。捨てて続行してよい。
    // 読み込んだキャッシュ。読めなかった場合は空のキャッシュ。
    // 読み込みの失敗は解析の失敗ではない。キャッシュはあくまで速さのための仕組みであり、壊れていたら捨てて全件を解析し直せば正しい結果になる。
    // ベースライン (Baseline.DiagnosticBaseline) が読み込み失敗をツールエラーにするのとは、ここが決定的に違う。
    public static AnalysisCache Load(string filePath, string key, out string? warning)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(key);

        warning = null;
        ConcurrentDictionary<string, Entry> loaded = new(PathComparer);

        if (!File.Exists(filePath))
        {
            return new AnalysisCache(key, loaded);
        }

        AnalysisCacheDocument? document;
        try
        {
            document = JsonSerializer.Deserialize(
                File.ReadAllText(filePath), AnalysisCacheJsonContext.Default.AnalysisCacheDocument);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            warning = ex is JsonException ? "中身が壊れているか、キャッシュの形式ではありません。" : FileErrorDescriber.Describe(ex, filePath);
            return new AnalysisCache(key, loaded);
        }

        // バージョンが違う・鍵が違うのは異常ではない。
        // 解析ツールを更新したか、設定を変えたかのどちらかであり、断りなく全件を解析し直す。
        if (document is null
            || document.Version != SupportedVersion
            || !string.Equals(document.Key, key, StringComparison.Ordinal))
        {
            return new AnalysisCache(key, loaded);
        }

        foreach (CachedFile file in document.Files)
        {
            if (TryRestoreEntry(document, file) is { } entry)
            {
                loaded[document.Sources[file.Source]] = entry;
            }
        }

        return new AnalysisCache(key, loaded);
    }

    // 前回の結果を使い回せるかを調べる。
    // text は解析対象のソーステキスト。
    // diagnostics は使い回せた場合の診断。
    // 使い回せた場合は true。
    // ファイル自身の内容と、取り込むファイル一式にあるすべてのファイルの内容を突き合わせる。1 つでも違えば使い回さない。
    public bool TryGetDiagnostics(SourceText text, out ImmutableArray<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(text);

        diagnostics = [];

        if (!_loaded.TryGetValue(Normalize(text.FilePath), out Entry? entry)
            || !string.Equals(entry.Hash, HashContent(text.Content), StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _misses);
            return false;
        }

        foreach (IncludeStamp include in entry.Includes)
        {
            if (!string.Equals(HashFile(include.Path), include.Hash, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _misses);
                return false;
            }
        }

        ImmutableArray<Diagnostic>.Builder restored =
            ImmutableArray.CreateBuilder<Diagnostic>(entry.Diagnostics.Length);

        foreach (EntryDiagnostic diagnostic in entry.Diagnostics)
        {
            // 取り込んだヘッダを指す指摘は、そのヘッダを読み直して位置を作る。
            // 内容が記録したときと同じことは、上で取り込むファイル一式のハッシュを照合して確かめてある。
            SourceText? target = diagnostic.FilePath is { } other ? LoadIncludedText(other) : text;

            if (target is null || diagnostic.Start + diagnostic.Length > target.Length)
            {
                Interlocked.Increment(ref _misses);
                return false;
            }

            restored.Add(diagnostic.Restore(target, file => file is null ? text : LoadIncludedText(file)));
        }

        // 次回の書き出しでも残るように、使い回した記録をそのまま持ち越す。
        _fresh[Normalize(text.FilePath)] = entry;
        Interlocked.Increment(ref _hits);
        diagnostics = restored.MoveToImmutable();
        return true;
    }

    // 解析結果を記録する。
    // text は解析したソーステキスト。
    // includePaths は解析中に解決した取り込み先。解決できなかったパスも含む。
    // diagnostics はそのファイルで報告された指摘。
    // 取り込むファイル一式の外を指す指摘があれば、そのファイルは記録しない。復元にはその指摘が指すファイルの内容が要る。利用者が書いて取り込んだヘッダの指摘は記録する。ヘッダの内容は取り込むファイル一式の照合で確かめられる。
    // 同じパスであれば、別のソーステキストを指していてもよい。埋め込み HLSL は元のファイルをマスクした複製の上で解析される。
    // 複製は元のファイルと同じパス・同じ長さを持ち、埋め込みコードの範囲では中身も一致するため、位置を元のファイルの上に作り直しても同じ行を指す。
    public void Store(SourceText text, ImmutableArray<string> includePaths, ImmutableArray<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(text);

        ImmutableArray<EntryDiagnostic>.Builder entries =
            ImmutableArray.CreateBuilder<EntryDiagnostic>(diagnostics.Length);

        HashSet<string> included = new(includePaths.Select(Normalize), PathComparer);

        foreach (Diagnostic diagnostic in diagnostics)
        {
            string path = diagnostic.Location.FilePath;
            bool own = string.Equals(path, text.FilePath, StringComparison.Ordinal);

            if ((own && diagnostic.Location.Span.End > text.Length)
                || (!own && !included.Contains(Normalize(path)))
                || EntryDiagnostic.TryCreate(diagnostic, own ? null : path, text.FilePath) is not { } entry)
            {
                return;
            }

            entries.Add(entry);
        }

        ImmutableArray<IncludeStamp>.Builder includes =
            ImmutableArray.CreateBuilder<IncludeStamp>(includePaths.Length);

        foreach (string include in includePaths)
        {
            string normalized = Normalize(include);
            includes.Add(new IncludeStamp(normalized, HashFile(normalized)));
        }

        _fresh[Normalize(text.FilePath)] = new Entry(
            HashContent(text.Content), includes.MoveToImmutable(), entries.MoveToImmutable());
    }

    // キャッシュファイルを書き出す。
    // filePath は書き出す先のパス。
    // error は書き出せなかった場合の説明。
    // 書き出せた場合は true。
    // 今回解析しなかったファイルの記録も残す。1 ファイルだけを指定して実行するたびに他のファイルの記録が消えるようでは、pre-commit で使ったあとの CI が全件解析になる。
    // 一時ファイルへ書いてから置き換える。書き出しの途中で中断されたキャッシュファイルが残ると、次回は読み込みに失敗して全件解析になる。
    public bool TrySave(string filePath, out string? error)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        Dictionary<string, Entry> merged = new(_loaded, PathComparer);

        foreach (KeyValuePair<string, Entry> entry in _fresh)
        {
            merged[entry.Key] = entry.Value;
        }

        AnalysisCacheDocument document = new() { Version = SupportedVersion, Key = _key };
        Dictionary<string, int> sources = new(PathComparer);
        Dictionary<string, int> rules = new(StringComparer.Ordinal);

        // 出力は決定的に並べる。差分を見て中身を確かめられるようにするためである。
        foreach (KeyValuePair<string, Entry> pair in merged.OrderBy(p => p.Key, PathComparer))
        {
            // 消えたファイルの記録は捨てる。放っておくとキャッシュが際限なく育つ。
            if (!File.Exists(pair.Key))
            {
                continue;
            }

            document.Files.Add(pair.Value.ToDocument(
                Index(sources, pair.Key, document.Sources), sources, rules, document));
        }

        return TryWrite(
            filePath,
            JsonSerializer.Serialize(document, AnalysisCacheJsonContext.Default.AnalysisCacheDocument),
            out error);
    }

    // キャッシュを書き出せるかを、解析の前に確かめる。
    // filePath は書き出す先のパス。
    // error は書き出せない理由。
    // 書き出せるなら true。
    // 書き出すのは解析の後なので、確かめずにいると、全件の解析が終わってから書けないことが分かる。同じ手順 (フォルダーを作り、一時ファイルに書いて置き換える) で、一時ファイルだけを書いて消す。
    public static bool CanWrite(string filePath, out string? error)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        // 置き換え先がフォルダーなら、置き換え (File.Move) で失敗する。
        if (Directory.Exists(filePath))
        {
            error = "そのパスはフォルダーです。ファイルのパスを指定してください。";
            return false;
        }

        string temporary = filePath + ".tmp";

        if (!TryPrepare(filePath, out error))
        {
            return false;
        }

        try
        {
            File.WriteAllText(temporary, string.Empty);
            File.Delete(temporary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = FileErrorDescriber.Describe(ex, temporary);
            return false;
        }

        return true;
    }

    // 一時ファイルに書いてから置き換える。失敗したら一時ファイルを消す。
    private static bool TryWrite(string filePath, string content, out string? error)
    {
        if (!TryPrepare(filePath, out error))
        {
            return false;
        }

        string temporary = filePath + ".tmp";

        try
        {
            File.WriteAllText(temporary, content);
            File.Move(temporary, filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 置き換えに失敗したとき (置き換え先がフォルダーなど)、一時ファイルが残る。
            TryDelete(temporary);
            error = FileErrorDescriber.Describe(ex, filePath);
            return false;
        }

        error = null;
        return true;
    }

    // 書き出す先のフォルダーを作る。デバイス名 (NUL など) は書き出せないものとする。
    private static bool TryPrepare(string filePath, out string? error)
    {
        // NUL へ書くと書き込みは成功し、何も残らない。黙って毎回全件を解析することになる。
        if (FileErrorDescriber.IsDeviceName(filePath))
        {
            error = $"'{Path.GetFileName(filePath)}' は Windows のデバイス名で、ファイルとして残りません。別の名前にしてください。";
            return false;
        }

        try
        {
            if (Path.GetDirectoryName(Path.GetFullPath(filePath)) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = FileErrorDescriber.Describe(ex, filePath);
            return false;
        }

        error = null;
        return true;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 消せなくても、書き出せなかったことはすでに伝える。
        }
    }

    // 取り込んだファイルを読む。同じ実行の中では 1 度しか読まない。
    // path は指摘に記録されたパス。
    // 読んだテキスト。読めない場合は null。
    // 取り込みの解決と同じ形で読む。位置と周辺の行を同じに作るためである。
    private SourceText? LoadIncludedText(string path)
        => _includedTexts.GetOrAdd(path, static p =>
        {
            try
            {
                return File.Exists(p) ? SourceText.Load(p) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        });

    // パスを比較できる形に揃える。
    // 絶対パス。求められない場合は元のパス。
    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return path;
        }
    }

    // 文字列の内容からハッシュを求める。
    // content は対象の内容。
    // 16 桁の 16 進数。
    // string.GetHashCode() は使えない。.NET の文字列ハッシュはプロセスごとに変わるため、実行をまたいで比較する用途には使えない。
    private static string HashContent(string content)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)).AsSpan(0, 8));

    // 表に無ければ加えて、添字を返す。
    // index はこれまでに割り当てた添字。
    // table は値を並べる表。
    // 割り当てられた添字。
    private static int Index(Dictionary<string, int> index, string value, List<string> table)
    {
        if (index.TryGetValue(value, out int existing))
        {
            return existing;
        }

        index[value] = table.Count;
        table.Add(value);
        return table.Count - 1;
    }

    // 記録されたファイル 1 つ分を復元する。
    // document はキャッシュファイルの内容。
    // file は復元する記録。
    // 復元した記録。復元できない場合は null。
    // 添字が範囲外であるような壊れた内容は、その記録だけを捨てる。キャッシュ全体を捨てるほどのことではない。
    private static Entry? TryRestoreEntry(AnalysisCacheDocument document, CachedFile file)
    {
        if (file.Source < 0 || file.Source >= document.Sources.Count)
        {
            return null;
        }

        ImmutableArray<IncludeStamp>.Builder includes =
            ImmutableArray.CreateBuilder<IncludeStamp>(file.Includes.Count);

        foreach (CachedInclude include in file.Includes)
        {
            if (include.Source < 0 || include.Source >= document.Sources.Count)
            {
                return null;
            }

            includes.Add(new IncludeStamp(document.Sources[include.Source], include.Hash));
        }

        foreach (CachedDiagnostic diagnostic in file.Diagnostics)
        {
            if (diagnostic.File >= document.Sources.Count)
            {
                return null;
            }
        }

        ImmutableArray<EntryDiagnostic>.Builder diagnostics =
            ImmutableArray.CreateBuilder<EntryDiagnostic>(file.Diagnostics.Count);

        foreach (CachedDiagnostic diagnostic in file.Diagnostics)
        {
            if (diagnostic.Rule < 0 || diagnostic.Rule >= document.Rules.Count
                || EntryDiagnostic.TryRestore(
                    document.Rules[diagnostic.Rule],
                    diagnostic,
                    diagnostic.File >= 0 ? document.Sources[diagnostic.File] : null,
                    document.Sources) is not { } restored)
            {
                return null;
            }

            diagnostics.Add(restored);
        }

        return new Entry(file.Hash, includes.MoveToImmutable(), diagnostics.MoveToImmutable());
    }

    // ファイルの内容からハッシュを求める。同じ実行の中では 1 度しか読まない。
    // 16 桁の 16 進数。読めない場合は MissingHash。
    // 中規模プロジェクトでは同じヘッダを数百のシェーダーが取り込む。覚えずに毎回読むと、キャッシュの照合そのものが解析より重くなる。
    private string HashFile(string path)
        => _fileHashes.GetOrAdd(path, static p =>
        {
            try
            {
                using FileStream stream = File.OpenRead(p);
                return Convert.ToHexStringLower(SHA256.HashData(stream).AsSpan(0, 8));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return MissingHash;
            }
        });

    // 取り込んだファイル 1 つと、記録した時点での内容のハッシュ。
    // Path は取り込んだファイルの絶対パス。
    // Hash は記録した時点での内容のハッシュ。
    private readonly record struct IncludeStamp(string Path, string Hash);

    // 1 ファイル分の記録。
    // Hash は記録した時点でのそのファイルの内容のハッシュ。
    // Includes は取り込むファイル一式。
    // Diagnostics は報告された指摘。
    private sealed record Entry(
        string Hash,
        ImmutableArray<IncludeStamp> Includes,
        ImmutableArray<EntryDiagnostic> Diagnostics)
    {
        // キャッシュファイルへ書き出す形へ直す。
        // sourceIndex はこのファイルのパスの添字。
        // sources はパスに割り当てた添字。
        // rules はルール ID に割り当てた添字。
        // document は書き出し先。
        // 書き出す内容。
        public CachedFile ToDocument(
            int sourceIndex,
            Dictionary<string, int> sources,
            Dictionary<string, int> rules,
            AnalysisCacheDocument document)
        {
            CachedFile file = new() { Source = sourceIndex, Hash = Hash };

            foreach (IncludeStamp include in Includes)
            {
                file.Includes.Add(new CachedInclude
                {
                    Source = Index(sources, include.Path, document.Sources),
                    Hash = include.Hash,
                });
            }

            foreach (EntryDiagnostic diagnostic in Diagnostics)
            {
                file.Diagnostics.Add(diagnostic.ToDocument(rules, sources, document));
            }

            return file;
        }
    }

    // 記録した経路 1 本。
    // Origin は解析したファイルの中のどこから取り込んだか。
    // Steps はたどった #include の位置。
    private sealed record EntryRoute(string? Origin, ImmutableArray<EntryRouteStep> Steps);

    // 記録した経路の #include 1 つの位置。
    // FilePath は書いたファイル。解析したファイル自身なら null。
    // Start は開始位置。
    // Length は長さ。
    private sealed record EntryRouteStep(string? FilePath, int Start, int Length);

    // 記録された指摘 1 件。
    // Descriptor は報告元のルール定義。DiagnosticDescriptor.MessageFormat には組み立て終わったメッセージが入っている。
    // Start は指摘箇所の開始位置。
    // Length は指摘箇所の長さ。
    // Severity は実効重要度。
    // IsSeverityExplicit は報告元が重要度を明示しているかどうか。
    // SuggestedReplacement は指摘箇所を置き換える文字列。
    // FilePath は指摘箇所がある取り込んだファイル。解析したファイル自身なら null。
    // Routes はヘッダの中の指摘を取り込んだ経路。
    // Fixes は指摘の修正。
    private sealed record EntryDiagnostic(
        DiagnosticDescriptor Descriptor,
        int Start,
        int Length,
        DiagnosticSeverity Severity,
        bool IsSeverityExplicit,
        string? SuggestedReplacement,
        string? FilePath,
        ImmutableArray<EntryRoute> Routes = default,
        ImmutableArray<DiagnosticFix> Fixes = default)
    {
        // 診断から記録を作る。
        // filePath は指摘箇所がある取り込んだファイル。解析したファイル自身なら null。
        // rootPath は解析したファイル。
        // 作った記録。作れない場合は null。
        public static EntryDiagnostic? TryCreate(Diagnostic diagnostic, string? filePath, string rootPath)
        {
            string message = diagnostic.GetMessage();

            if (string.IsNullOrWhiteSpace(message))
            {
                return null;
            }

            return new EntryDiagnostic(
                Rebuild(diagnostic.Descriptor, message),
                diagnostic.Location.Span.Start,
                diagnostic.Location.Span.Length,
                diagnostic.Severity,
                diagnostic.IsSeverityExplicit,
                diagnostic.SuggestedReplacement,
                filePath,
                [.. diagnostic.IncludeRoutes.Select(route => new EntryRoute(
                    route.Origin,
                    [.. route.Includes.Select(step => new EntryRouteStep(
                        string.Equals(step.FilePath, rootPath, StringComparison.Ordinal) ? null : step.FilePath,
                        step.Span.Start,
                        step.Span.Length))]))],
                diagnostic.Fixes);
        }

        // キャッシュファイルの内容から記録を復元する。
        // rule はルール定義。
        // diagnostic は記録された指摘。
        // filePath は指摘箇所がある取り込んだファイル。解析したファイル自身なら null。
        // sources はファイルのパスの一覧 (AnalysisCacheDocument.Sources)。
        // 復元した記録。復元できない場合は null。
        public static EntryDiagnostic? TryRestore(CachedRule rule, CachedDiagnostic diagnostic, string? filePath, IReadOnlyList<string> sources)
        {
            if (!Enum.TryParse(rule.DefaultSeverity, out DiagnosticSeverity defaultSeverity)
                || !Enum.TryParse(diagnostic.Severity, out DiagnosticSeverity severity)
                || string.IsNullOrWhiteSpace(diagnostic.Message)
                || diagnostic.Start < 0
                || diagnostic.Length < 0)
            {
                return null;
            }

            DiagnosticDescriptor descriptor;
            try
            {
                descriptor = new DiagnosticDescriptor(
                    rule.Id,
                    rule.Title,
                    diagnostic.Message,
                    rule.Category,
                    defaultSeverity,
                    rule.Description,
                    rule.HelpLinkUri);
            }
            catch (ArgumentException)
            {
                return null;
            }

            return new EntryDiagnostic(
                descriptor,
                diagnostic.Start,
                diagnostic.Length,
                severity,
                diagnostic.IsSeverityExplicit,
                diagnostic.SuggestedReplacement,
                filePath,
                RestoreRoutes(diagnostic.Routes, sources),
                RestoreFixes(diagnostic.Fixes));
        }

        // 記録した修正を復元する。位置が負のものがあれば、修正は捨てる (指摘は残す)。
        private static ImmutableArray<DiagnosticFix> RestoreFixes(List<CachedFix>? fixes)
        {
            if (fixes is null || fixes.Any(f => f.Edits.Any(e => e.Start < 0 || e.Length < 0)))
            {
                return [];
            }

            return
            [
                .. fixes.Select(f => new DiagnosticFix(
                    f.Title,
                    [.. f.Edits.Select(e => new TextReplacement(new TextSpan(e.Start, e.Length), e.Text))],
                    f.IsPreferred)),
            ];
        }

        // 記録した経路を復元する。添字が範囲外なら経路は捨てる (指摘は残す)。
        private static ImmutableArray<EntryRoute> RestoreRoutes(List<CachedRoute>? routes, IReadOnlyList<string> sources)
        {
            if (routes is null
                || routes.Any(r => r.Steps.Any(s => s.File >= sources.Count || s.Start < 0 || s.Length < 0)))
            {
                return [];
            }

            return
            [
                .. routes.Select(r => new EntryRoute(
                    r.Origin,
                    [.. r.Steps.Select(s => new EntryRouteStep(s.File >= 0 ? sources[s.File] : null, s.Start, s.Length))])),
            ];
        }

        // 記録から診断を組み立て直す。
        // text は解析対象のソーステキスト。
        // loadText は経路のファイルを読む手続き。null は解析対象。
        // 組み立て直した診断。
        // 位置は今回読み込んだソーステキストの上に作り直す。内容が一致していることは呼び出し側が確かめている。
        public Diagnostic Restore(SourceText text, Func<string?, SourceText?> loadText)
        {
            Location location = Location.Create(text, new TextSpan(Start, Length));

            Diagnostic diagnostic = IsSeverityExplicit
                ? Diagnostic.Create(Descriptor, location, Severity)
                : Diagnostic.Create(Descriptor, location).WithSeverity(Severity);

            if (SuggestedReplacement is { } replacement)
            {
                diagnostic = diagnostic.WithSuggestedReplacement(replacement);
            }

            if (!Fixes.IsDefault)
            {
                foreach (DiagnosticFix fix in Fixes.Where(f => f.Replacements.All(r => r.Span.End <= text.Length)))
                {
                    diagnostic = diagnostic.WithFix(fix);
                }
            }

            return Routes.IsDefaultOrEmpty ? diagnostic : diagnostic.WithIncludeRoutes(RestoreRoutes(text.FilePath, loadText));
        }

        // 経路を、今回読み込んだテキストの上に作り直す。読めないファイルがあれば、その経路は捨てる。
        private ImmutableArray<IncludeRoute> RestoreRoutes(string rootPath, Func<string?, SourceText?> loadText)
        {
            ImmutableArray<IncludeRoute>.Builder routes = ImmutableArray.CreateBuilder<IncludeRoute>();

            foreach (EntryRoute route in Routes)
            {
                ImmutableArray<Location>.Builder steps = ImmutableArray.CreateBuilder<Location>(route.Steps.Length);

                foreach (EntryRouteStep step in route.Steps)
                {
                    if (loadText(step.FilePath) is not { } stepText || step.Start + step.Length > stepText.Length)
                    {
                        break;
                    }

                    steps.Add(Location.Create(stepText, new TextSpan(step.Start, step.Length)));
                }

                if (steps.Count == route.Steps.Length)
                {
                    routes.Add(new IncludeRoute(rootPath, route.Origin, steps.MoveToImmutable()));
                }
            }

            return routes.ToImmutable();
        }

        // キャッシュファイルへ書き出す形へ直す。
        // rules はルール ID に割り当てた添字。
        // sources はパスに割り当てた添字。
        // document は書き出し先。
        // 書き出す内容。
        public CachedDiagnostic ToDocument(
            Dictionary<string, int> rules,
            Dictionary<string, int> sources,
            AnalysisCacheDocument document)
        {
            if (!rules.TryGetValue(Descriptor.Id, out int index))
            {
                index = rules[Descriptor.Id] = document.Rules.Count;
                document.Rules.Add(new CachedRule
                {
                    Id = Descriptor.Id,
                    Title = Descriptor.Title,
                    Category = Descriptor.Category,
                    DefaultSeverity = Descriptor.DefaultSeverity.ToString(),
                    Description = Descriptor.Description,
                    HelpLinkUri = Descriptor.HelpLinkUri,
                });
            }

            return new CachedDiagnostic
            {
                Rule = index,
                File = FilePath is { } path ? Index(sources, path, document.Sources) : -1,
                Start = Start,
                Length = Length,
                Severity = Severity.ToString(),
                IsSeverityExplicit = IsSeverityExplicit,
                Message = Descriptor.MessageFormat,
                SuggestedReplacement = SuggestedReplacement,
                Fixes = Fixes.IsDefaultOrEmpty
                    ? null
                    : [
                        .. Fixes.Select(f => new CachedFix
                        {
                            Title = f.Title,
                            IsPreferred = f.IsPreferred,
                            Edits = [.. f.Replacements.Select(r => new CachedEdit { Start = r.Span.Start, Length = r.Span.Length, Text = r.NewText })],
                        }),
                    ],
                Routes = Routes.IsDefaultOrEmpty
                    ? null
                    : [
                        .. Routes.Select(r => new CachedRoute
                        {
                            Origin = r.Origin,
                            Steps = [.. r.Steps.Select(s => new CachedRouteStep { File = s.FilePath is { } p ? Index(sources, p, document.Sources) : -1, Start = s.Start, Length = s.Length })],
                        }),
                    ],
            };
        }

        // メッセージを差し替えたルール定義を作る。
        // descriptor は元のルール定義。
        // message は組み立て終わったメッセージ。
        // 差し替えたルール定義。
        // Diagnostic.GetMessage は引数が無ければ書式をそのまま返すため、書式の位置へ完成したメッセージを入れておけば、波括弧を含むメッセージでも書式として解釈されずに復元できる。
        private static DiagnosticDescriptor Rebuild(DiagnosticDescriptor descriptor, string message)
            => new(
                descriptor.Id,
                descriptor.Title,
                message,
                descriptor.Category,
                descriptor.DefaultSeverity,
                descriptor.Description,
                descriptor.HelpLinkUri);
    }
}
