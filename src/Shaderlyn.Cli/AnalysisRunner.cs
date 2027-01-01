using System.Collections.Frozen;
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

/// <summary>解析 1 回分の結果。</summary>
/// <param name="Diagnostics">収集した診断。ソースコード上の出現順に整列済み。</param>
/// <param name="AnalyzedFileCount">実際に解析できたファイル数。</param>
internal sealed record AnalysisResult(ImmutableArray<Diagnostic> Diagnostics, int AnalyzedFileCount)
{
    /// <summary>指定した重要度以上の診断が含まれるかを判定する。</summary>
    /// <remarks><see cref="ExitCode.DiagnosticsFound"/> を返すかどうかの判定に使用する。</remarks>
    public bool HasDiagnosticsAtOrAbove(DiagnosticSeverity threshold)
        => Diagnostics.Any(d => d.Severity >= threshold);

    /// <summary>出力に使用する診断を重要度で絞り込む。</summary>
    /// <remarks><paramref name="alwaysKept"/> の診断は重要度にかかわらず残す。終了コードは絞り込み前の結果で判定する。</remarks>
    public AnalysisResult OnlyAtOrAbove(DiagnosticSeverity threshold, ImmutableArray<Diagnostic> alwaysKept)
    {
        if (Diagnostics.All(d => d.Severity >= threshold))
        {
            return this;
        }

        HashSet<Diagnostic> kept = new(alwaysKept.IsDefault ? [] : alwaysKept, ReferenceEqualityComparer.Instance);
        return this with { Diagnostics = [.. Diagnostics.Where(d => d.Severity >= threshold || kept.Contains(d))] };
    }

    /// <summary>ファイルごと (または解析設定ごと) の指摘を 1 つの結果にまとめる。</summary>
    /// <param name="parts">まとめる指摘の並び。</param>
    /// <param name="analyzedFileCount">解析したファイルの数。</param>
    /// <returns>まとめた結果。整列済み。</returns>
    /// <remarks>
    /// <para>
    /// 利用者が書いた共通のヘッダの指摘は、それを取り込むシェーダーの数だけ出る。
    /// 同じ位置の同じ指摘は 1 件にまとめる。取り込む側によって中身が違うものは、別の指摘として残す。
    /// まとめるときは、取り込みの経路を足し合わせる。どのシェーダーから取り込んだときの指摘かが分かるようにする。
    /// </para>
    /// <para>
    /// 解析設定 (設定ファイルと環境の組。<c>AnalysisSetting</c>) をまたいでも同じにまとめる。
    /// 同じヘッダを 2 つの解析設定が取り込めば、指摘は 1 件で、経路が 2 本になる。
    /// </para>
    /// </remarks>
    public static AnalysisResult Merge(IEnumerable<ImmutableArray<Diagnostic>> parts, int analyzedFileCount)
    {
        ArgumentNullException.ThrowIfNull(parts);

        ImmutableArray<Diagnostic>.Builder all = ImmutableArray.CreateBuilder<Diagnostic>();
        Dictionary<(string Id, string FilePath, TextSpan Span, string Message), int> seen = [];

        foreach (ImmutableArray<Diagnostic> diagnostics in parts)
        {
            foreach (Diagnostic diagnostic in diagnostics.IsDefault ? [] : diagnostics)
            {
                (string, string, TextSpan, string) key = KeyOf(diagnostic);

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

    /// <summary>同じファイルをシェーダープラットフォームごとに解析した結果をまとめる。</summary>
    /// <param name="results">シェーダープラットフォームの名前と、その解析結果。</param>
    /// <returns>まとめた診断。整列済み。</returns>
    /// <remarks>
    /// すべてのシェーダープラットフォームに共通の指摘は 1 件にし、一部だけの指摘にはシェーダープラットフォームの名前を加える。
    /// 「使用されない」「成り立たない」ことを報告するルールの指摘は、一部だけの場合は除く。ほかのシェーダープラットフォームでは使用されるか、成り立つためである。
    /// </remarks>
    public static AnalysisResult MergeShaderPlatforms(IReadOnlyList<(string Platform, AnalysisResult Result)> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        ILookup<(string, string, TextSpan, string), string> platforms = results
            .SelectMany(r => r.Result.Diagnostics.Select(d => (Key: KeyOf(d), r.Platform)))
            .ToLookup(p => p.Key, p => p.Platform);

        return Merge(results.Select(r => r.Result.Diagnostics.SelectMany(d => Qualify(d)).ToImmutableArray()), results.Max(r => r.Result.AnalyzedFileCount));

        IEnumerable<Diagnostic> Qualify(Diagnostic diagnostic)
        {
            string[] reported = [.. platforms[KeyOf(diagnostic)].Distinct()];

            return reported.Length == results.Count || diagnostic.Id == PlatformNamingRule ? [diagnostic]
                : AbsenceRules.Contains(diagnostic.Id) ? []
                : [diagnostic.WithCondition($"{string.Join("・", reported)} の場合")];
        }
    }

    /// <summary>どの構成でも使用されない、または成り立たないことを報告するルール。</summary>
    private static readonly FrozenSet<string> AbsenceRules = FrozenSet.Create("CF0202", "CF0203");

    /// <summary>メッセージの本文にシェーダープラットフォームの名前を含むルール。</summary>
    private const string PlatformNamingRule = "UE0003";

    private static (string Id, string FilePath, TextSpan Span, string Message) KeyOf(Diagnostic diagnostic)
        => (diagnostic.Id, diagnostic.Location.FilePath, diagnostic.Location.Span, diagnostic.GetMessage());

    /// <summary>解析以外の経路で得られた診断を加える。</summary>
    /// <param name="additional">加える診断。</param>
    /// <returns>診断を加えた結果。整列済み。</returns>
    /// <remarks>設定ファイルの問題のように、ファイルの解析からは出てこない診断を混ぜるために使う。出力の順序を保つため、加えたあとで並べ直す。</remarks>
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

/// <summary>ファイルの読み込みから解析、診断の収集までを取りまとめる。</summary>
/// <remarks>
/// 出力形式や終了コードの決定は含まない。それらは <see cref="Program"/> の責務であり、
/// この型はテストから「どう出力するか」を気にせず解析結果だけを検証できるようにしてある。
/// </remarks>
internal sealed class AnalysisRunner
{
    private readonly AnalyzerDriver _driver;
    private readonly SemanticsOptions? _semanticsOptions;
    private readonly IAnalysisEnvironment _environment;
    private readonly AnalysisTimings? _timings;
    private readonly AnalysisCache? _cache;
    private readonly string _cacheScope;

    /// <summary>実行器を生成する。</summary>
    /// <param name="analyzers">実行するアナライザ。</param>
    /// <param name="options">実行時設定。</param>
    /// <param name="semanticsOptions">意味解析の設定。<see langword="null"/> の場合、意味解析を行わない。</param>
    /// <remarks>
    /// 意味解析を省略できるようにしているのは、
    /// ShaderLab 単体で完結するルールだけを高速に回したい場合があるためである。
    /// 省略すると、セマンティックモデルを必要とするルールは何も報告しなくなる。
    /// 検査していないことは <c>CF0101</c> でも報告されないので、
    /// 意図して省略する場合以外は指定すること。
    /// </remarks>
    /// <param name="timings">解析の内訳を測る先。<see langword="null"/> の場合は測らない。</param>
    /// <param name="cache">実行のあいだで結果を持ち越すキャッシュ。<see langword="null"/> の場合は持ち越さない。</param>
    /// <param name="environment">解析する環境。<see langword="null"/> の場合は Unity (既定の設定)。</param>
    /// <param name="cacheScope">同じファイルを複数の設定で解析する場合に、キャッシュの記録を分ける名前。</param>
    public AnalysisRunner(
        IEnumerable<DiagnosticAnalyzer> analyzers,
        AnalyzerOptions? options = null,
        SemanticsOptions? semanticsOptions = null,
        AnalysisTimings? timings = null,
        AnalysisCache? cache = null,
        IAnalysisEnvironment? environment = null,
        string cacheScope = "")
    {
        _cacheScope = cacheScope;
        _driver = new AnalyzerDriver(analyzers, options, timings);
        _semanticsOptions = semanticsOptions;
        _environment = environment ?? new UnityAnalysisEnvironment(UnityOptions.Default);
        _timings = timings;
        _cache = cache;
    }

    /// <summary>ファイルを並行に解析し、診断をパスと位置の順に返す。</summary>
    /// <remarks>読み込みの失敗は <see cref="WellKnownDescriptors.FileReadFailed"/> として報告し、残りのファイルの解析を続ける。</remarks>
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

    /// <summary>1 ファイルを解析する。</summary>
    /// <param name="filePath">解析対象のファイルパス。</param>
    /// <param name="cancellationToken">キャンセルトークン。</param>
    /// <returns>検出した診断と、実際に解析できたかどうか。読み込みに失敗した場合は解析できなかったものとして数え、読み込み失敗を表す診断 1 件を返す。</returns>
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
        if (_cache is { } cache && cache.TryGetDiagnostics(text, _cacheScope, out ImmutableArray<Diagnostic> reused))
        {
            return (reused, true);
        }

        ImmutableArray<Diagnostic> diagnostics =
            Analyze(text, out ImmutableArray<string> includePaths, cancellationToken);

        _cache?.Store(text, _cacheScope, includePaths, diagnostics);
        return (diagnostics, true);
    }

    /// <summary>エディタの未保存テキストを、ディスクから読み込み直さずに解析する。意味解析の有無は生成時の設定に従う。</summary>
    public ImmutableArray<Diagnostic> Analyze(SourceText text, CancellationToken cancellationToken = default)
        => Analyze(text, out _, cancellationToken);

    /// <summary>環境が組み立てた解析単位とセマンティックモデル (<see cref="IAnalysisEnvironment.Prepare"/>) に、ルールを当てる (言語サーバー)。</summary>
    /// <param name="prepared">この実行器と同じ設定で組み立てたもの。</param>
    /// <param name="cancellationToken">キャンセルトークン。</param>
    /// <returns>検出した診断。</returns>
    /// <remarks>言語サーバーは、指摘・効いていない範囲・ホバーなどで同じモデルを使う。モデルの組み立てが時間の大半を占めるので、文書のバージョンごとに 1 度だけ組み立てる。</remarks>
    internal ImmutableArray<Diagnostic> AnalyzePrepared(PreparedFile prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        return DeepStack.Run(() => RunRules(prepared, cancellationToken));
    }

    /// <summary>読み込み済みのソーステキストを解析し、取り込むファイル一式も返す。</summary>
    /// <param name="text">解析対象のソーステキスト。</param>
    /// <param name="includePaths">解析中に解決した <c>#include</c> のパス。解決できなかったパスも含む。意味解析を行わない場合は空になる。</param>
    /// <param name="cancellationToken">キャンセルトークン。</param>
    /// <returns>検出した診断。ソースコード上の出現順に整列済み。</returns>
    /// <remarks>取り込むファイル一式は結果のキャッシュのためだけに要る。このファイル自身が変わっていなくても、取り込んでいるヘッダが変われば結果は変わる。</remarks>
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

    /// <summary>解析の本体。大きなスタックを持つスレッドから呼ばれる。</summary>
    /// <param name="text">解析対象のソーステキスト。</param>
    /// <param name="includePaths">解析中に解決した <c>#include</c> のパス。</param>
    /// <param name="cancellationToken">キャンセルトークン。</param>
    /// <returns>検出した診断。</returns>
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

    /// <summary>組み立てた解析単位にルールを当てる。大きなスタックを持つスレッドから呼ばれる。</summary>
    /// <param name="prepared">環境が組み立てたもの。</param>
    /// <param name="cancellationToken">キャンセルトークン。</param>
    /// <returns>検出した診断。</returns>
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
