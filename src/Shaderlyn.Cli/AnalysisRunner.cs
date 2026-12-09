using System.Collections.Immutable;
using Shaderlyn.Core.IO;
using Shaderlyn.Cli.Caching;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Cli.Environments;
using Shaderlyn.ShaderLab;
using Shaderlyn.Unity;

namespace Shaderlyn.Cli;

// 解析 1 回分の結果。
// Diagnostics は収集した診断。ソースコード上の出現順に整列済み。
// AnalyzedFileCount は実際に解析できたファイル数。
internal sealed record AnalysisResult(ImmutableArray<Diagnostic> Diagnostics, int AnalyzedFileCount)
{
    // 指定した重要度以上の診断が含まれるかを判定する。
    // threshold は閾値となる重要度。
    // 閾値以上の診断があれば true。
    // 終了コードを ExitCode.DiagnosticsFound にするかの判定に使う。
    public bool HasDiagnosticsAtOrAbove(DiagnosticSeverity threshold)
        => Diagnostics.Any(d => d.Severity >= threshold);

    // 指定した重要度以上の診断だけを残す。
    // threshold は残す最低の重要度。
    // alwaysKept は重要度によらず残す診断 (設定ファイルの問題)。
    // 残した結果。出力を絞るためのもので、終了コードの判定には元の結果を使う。
    // 設定ファイルの問題は絞らない。min-severity の綴りの誤りまで隠すと、設定が効いていないことに気付けない。
    public AnalysisResult OnlyAtOrAbove(DiagnosticSeverity threshold, ImmutableArray<Diagnostic> alwaysKept)
    {
        if (Diagnostics.All(d => d.Severity >= threshold))
        {
            return this;
        }

        HashSet<Diagnostic> kept = new(alwaysKept.IsDefault ? [] : alwaysKept, ReferenceEqualityComparer.Instance);
        return this with { Diagnostics = [.. Diagnostics.Where(d => d.Severity >= threshold || kept.Contains(d))] };
    }

    // ファイルごと (または解析設定ごと) の指摘を 1 つの結果にまとめる。
    // parts はまとめる指摘の並び。
    // analyzedFileCount は解析したファイルの数。
    // まとめた結果。整列済み。
    // 利用者が書いた共通のヘッダの指摘は、それを取り込むシェーダーの数だけ出る。同じ位置の同じ指摘は 1 件にまとめる。取り込む側によって中身が違うものは、別の指摘として残す。まとめるときは、取り込みの経路を足し合わせる。
    // どのシェーダーから取り込んだときの指摘かが分かるようにする。
    // 解析設定 (設定ファイルと環境の組。AnalysisSetting) をまたいでも同じにまとめる。同じヘッダを 2 つの解析設定が取り込めば、指摘は 1 件で、経路が 2 本になる。
    public static AnalysisResult Merge(IEnumerable<ImmutableArray<Diagnostic>> parts, int analyzedFileCount)
    {
        ArgumentNullException.ThrowIfNull(parts);

        ImmutableArray<Diagnostic>.Builder all = ImmutableArray.CreateBuilder<Diagnostic>();
        Dictionary<(string Id, string FilePath, TextSpan Span, string Message), int> seen = [];

        foreach (ImmutableArray<Diagnostic> diagnostics in parts)
        {
            foreach (Diagnostic diagnostic in diagnostics.IsDefault ? [] : diagnostics)
            {
                (string, string, TextSpan, string) key = (diagnostic.Id, diagnostic.Location.FilePath, diagnostic.Location.Span, diagnostic.GetMessage());

                if (!seen.TryGetValue(key, out int index))
                {
                    seen[key] = all.Count;
                    all.Add(diagnostic);
                    continue;
                }

                if (!diagnostic.IncludeRoutes.IsEmpty)
                {
                    Diagnostic first = all[index];
                    all[index] = first.WithIncludeRoutes(
                        [.. first.IncludeRoutes.Concat(diagnostic.IncludeRoutes).DistinctBy(r => r.Key)]);
                }
            }
        }

        all.Sort(Diagnostic.DocumentOrderComparer);
        return new AnalysisResult(all.ToImmutable(), analyzedFileCount);
    }

    // 解析以外の経路で得られた診断を加える。
    // additional は加える診断。
    // 診断を加えた結果。整列済み。
    // 設定ファイルの問題のように、ファイルの解析からは出てこない診断を混ぜるために使う。出力の順序を保つため、加えたあとで並べ直す。
    public AnalysisResult WithAdditionalDiagnostics(ImmutableArray<Diagnostic> additional)
    {
        if (additional.IsDefaultOrEmpty)
        {
            return this;
        }

        ImmutableArray<Diagnostic>.Builder merged = ImmutableArray.CreateBuilder<Diagnostic>();
        merged.AddRange(Diagnostics);
        merged.AddRange(additional);
        merged.Sort(Diagnostic.DocumentOrderComparer);

        return this with { Diagnostics = merged.ToImmutable() };
    }
}

// ファイルの読み込みから解析、診断の収集までを取りまとめる。
// 出力形式や終了コードの決定は含まない。それらは Program の責務であり、この型はテストから「どう出力するか」を気にせず解析結果だけを検証できるようにしてある。
internal sealed class AnalysisRunner
{
    private readonly AnalyzerDriver _driver;
    private readonly SemanticsOptions? _semanticsOptions;
    private readonly IAnalysisEnvironment _environment;
    private readonly AnalysisTimings? _timings;
    private readonly AnalysisCache? _cache;

    // 実行器を生成する。
    // analyzers は実行するアナライザ。
    // semanticsOptions は意味解析の設定。null の場合、意味解析を行わない。
    // 意味解析を省略できるようにしているのは、ShaderLab 単体で完結するルールだけを高速に回したい場合があるためである。省略すると、セマンティックモデルを必要とするルールは何も報告しなくなる。
    // 検査していないことは CF0101 でも報告されないので、意図して省略する場合以外は指定すること。
    // timings は解析の内訳を測る先。null の場合は測らない。
    // cache は実行のあいだで結果を持ち越すキャッシュ。null の場合は持ち越さない。
    // environment は解析する環境。null の場合は Unity (既定の設定)。
    public AnalysisRunner(
        IEnumerable<DiagnosticAnalyzer> analyzers,
        AnalyzerOptions? options = null,
        SemanticsOptions? semanticsOptions = null,
        AnalysisTimings? timings = null,
        AnalysisCache? cache = null,
        IAnalysisEnvironment? environment = null)
    {
        _driver = new AnalyzerDriver(analyzers, options, timings);
        _semanticsOptions = semanticsOptions;
        _environment = environment ?? new UnityAnalysisEnvironment(UnityOptions.Default);
        _timings = timings;
        _cache = cache;
    }

    // ファイルを並行に解析し、診断をパスと位置で整列する。読み込みの失敗は FileReadFailed として報告し、残りの解析を続ける。
    public async Task<AnalysisResult> RunAsync(
        ImmutableArray<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        // ファイルごとの結果を添字で受け取る。
        // 共有のコレクションへ書き込むより単純で、ロックも要らない。
        ImmutableArray<Diagnostic>[] perFile = new ImmutableArray<Diagnostic>[filePaths.Length];
        int analyzedCount = 0;

        ParallelOptions parallelOptions = new()
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Environment.ProcessorCount,
        };

        await Parallel.ForAsync(0, filePaths.Length, parallelOptions, async (index, token) =>
        {
            (ImmutableArray<Diagnostic> diagnostics, bool analyzed) =
                await AnalyzeFileAsync(filePaths[index], token).ConfigureAwait(false);

            perFile[index] = diagnostics;

            if (analyzed)
            {
                Interlocked.Increment(ref analyzedCount);
            }
        }).ConfigureAwait(false);

        return AnalysisResult.Merge(perFile, analyzedCount);
    }

    // 1 ファイルを解析する。
    // filePath は解析対象のファイルパス。
    // 検出した診断と、実際に解析できたかどうか。読み込みに失敗した場合は解析できなかったものとして数え、読み込み失敗を表す診断 1 件を返す。
    private async Task<(ImmutableArray<Diagnostic> Diagnostics, bool Analyzed)> AnalyzeFileAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        SourceText text;
        try
        {
            text = await SourceText.LoadAsync(filePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 読み込めなかったファイル自身を位置として指すため、空のテキストを作って位置を作る。
            SourceText placeholder = SourceText.From(string.Empty, filePath);
            return
            ([
                Diagnostic.Create(
                    WellKnownDescriptors.FileReadFailed,
                    Location.Create(placeholder, new TextSpan(0, 0)),
                    filePath,
                    FileErrorDescriber.Describe(ex, filePath)),
            ], false);
        }

        // 前回と内容が変わっていなければ、前回の指摘をそのまま返す。
        // 取り込むファイル一式まで含めて突き合わせるのはキャッシュ側の責務である。
        if (_cache is { } cache && cache.TryGetDiagnostics(text, out ImmutableArray<Diagnostic> reused))
        {
            return (reused, true);
        }

        ImmutableArray<Diagnostic> diagnostics =
            Analyze(text, out ImmutableArray<string> includePaths, cancellationToken);

        _cache?.Store(text, includePaths, diagnostics);
        return (diagnostics, true);
    }

    // エディタの未保存テキストを、ディスクから読み込み直さずに解析する。意味解析の有無は生成時の設定に従う。
    public ImmutableArray<Diagnostic> Analyze(SourceText text, CancellationToken cancellationToken = default)
        => Analyze(text, out _, cancellationToken);

    // 環境が組み立てた解析単位とセマンティックモデル (IAnalysisEnvironment.Prepare) に、ルールを当てる (言語サーバー)。
    // prepared はこの実行器と同じ設定で組み立てたもの。
    // 検出した診断。
    // 言語サーバーは、指摘・効いていない範囲・ホバーなどで同じモデルを使う。モデルの組み立てが時間の大半を占めるので、文書のバージョンごとに 1 度だけ組み立てる。
    internal ImmutableArray<Diagnostic> AnalyzePrepared(PreparedFile prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        return DeepStack.Run(() => RunRules(prepared, cancellationToken));
    }

    // 読み込み済みのソーステキストを解析し、取り込むファイル一式も返す。
    // text は解析対象のソーステキスト。
    // includePaths は解析中に解決した #include のパス。解決できなかったパスも含む。意味解析を行わない場合は空になる。
    // 検出した診断。ソースコード上の出現順に整列済み。
    // 取り込むファイル一式は結果のキャッシュのためだけに要る。このファイル自身が変わっていなくても、取り込んでいるヘッダが変われば結果は変わる。
    private ImmutableArray<Diagnostic> Analyze(
        SourceText text,
        out ImmutableArray<string> includePaths,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);

        // 構文木を歩く処理は木の深さだけ再帰する。長い式では既定のスタックが尽き、
        // 捕まえる手立てが無いままプロセスが終了する (Shaderlyn.Core.Analysis.DeepStack)。
        ImmutableArray<string> resolved = [];
        ImmutableArray<Diagnostic> diagnostics = DeepStack.Run(
            () => AnalyzeCore(text, out resolved, cancellationToken));

        includePaths = resolved;
        return diagnostics;
    }

    // 解析の本体。大きなスタックを持つスレッドから呼ばれる。
    // text は解析対象のソーステキスト。
    // includePaths は解析中に解決した #include のパス。
    // 検出した診断。
    private ImmutableArray<Diagnostic> AnalyzeCore(
        SourceText text,
        out ImmutableArray<string> includePaths,
        CancellationToken cancellationToken)
    {
        // どの言語として読み、どう単位に切り出すかは環境が決める。
        PreparedFile prepared = _environment.Prepare(text, _semanticsOptions, _timings);
        includePaths = prepared.IncludePaths;
        return RunRules(prepared, cancellationToken);
    }

    // 組み立てた解析単位にルールを当てる。大きなスタックを持つスレッドから呼ばれる。
    // prepared は環境が組み立てたもの。
    // 検出した診断。
    private ImmutableArray<Diagnostic> RunRules(PreparedFile prepared, CancellationToken cancellationToken)
    {
        ShaderCompilation? compilation = prepared.Compilation;
        AnalysisTarget unit = prepared.Target;

        if (_timings is not null && compilation is not null)
        {
            _timings.AddScale(
                compilation.Programs.Length,
                compilation.SymbolVariants.Length,
                compilation.Programs.Sum(p => p.Tree.PreprocessResult.Tokens.Length)
                + compilation.SymbolVariants.Sum(p => p.Tree.PreprocessResult.Tokens.Length));
        }

        long ruleStart = AnalysisTimings.Now();
        ImmutableArray<Diagnostic> diagnostics = _driver.Analyze(unit, cancellationToken);
        _timings?.Add(AnalysisStep.Rules, ruleStart);

        // ヘッダの中の指摘には、このファイルのどこから取り込んだかを添える。
        return compilation is null ? diagnostics : IncludeRouteFinder.Attach(compilation, diagnostics);
    }
}
