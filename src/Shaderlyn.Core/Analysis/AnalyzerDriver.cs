using System.Collections.Concurrent;
using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Core.Analysis;

// アナライザ群を構文木に適用し、診断を収集する実行エンジン。
// 設計の中心は「ルールが何個増えても構文木の走査は 1 回のまま」という点である。各アナライザは関心のあるノード型を申告し、ドライバは「ノードの具象型 → 発火すべきアクション列」の対応表を作る。
// 走査中は各ノードにつき辞書を 1 回引くだけで、アナライザの数に比例した処理は発生しない。
// 対応表は具象型を初めて見た時点で構築して _dispatchCache に載せる。
// 基底型での登録 (例: すべての式ノードに反応する) を許すため、登録型が具象型に代入可能かを Type.IsAssignableFrom(Type) で判定する必要があるが、この判定は型ごとに 1 回だけで済む。
// ドライバは生成後は不変であり、複数ファイルを並列に解析する用途でも共有できる。そのためキャッシュには ConcurrentDictionary{TKey,TValue} を使っている。
internal sealed class AnalyzerDriver
{
    private readonly AnalyzerOptions _options;
    private readonly IAnalyzerTimingRecorder? _timings;
    private readonly ImmutableArray<NodeActionRegistration> _nodeActions;
    private readonly ImmutableArray<(DiagnosticAnalyzer Owner, Action<SyntaxTreeAnalysisContext> Action)> _syntaxTreeActions;
    private readonly ImmutableArray<(DiagnosticAnalyzer Owner, Action<AnalysisStartContext> Action)> _unitStartActions;

    // ノードの具象型から、発火すべきアクション列への対応表。
    private readonly ConcurrentDictionary<Type, ImmutableArray<NodeActionRegistration>> _dispatchCache = new();

    // アナライザ群を登録してドライバを生成する。
    // analyzers は実行するアナライザ。
    // options は実行時設定。省略時は既定値を使う。
    // 設定によって全ルールが無効化されているアナライザは、ここで丸ごと除外する。診断を作ってから捨てるのではなく、そもそも実行しないことで、ルール総数が増えても実行コストが「有効なルール数」にのみ比例するようにしている。
    // DiagnosticAnalyzer.Initialize(AnalysisContext) はここで一度だけ呼ばれる。ファイルごとには呼ばれない。
    // timings は実行時間を受け取る先。null なら測らない。
    public AnalyzerDriver(
        IEnumerable<DiagnosticAnalyzer> analyzers,
        AnalyzerOptions? options = null,
        IAnalyzerTimingRecorder? timings = null)
    {
        ArgumentNullException.ThrowIfNull(analyzers);

        _options = options ?? AnalyzerOptions.Default;
        _timings = timings;

        List<NodeActionRegistration> nodeActions = [];
        List<(DiagnosticAnalyzer, Action<SyntaxTreeAnalysisContext>)> treeActions = [];
        List<(DiagnosticAnalyzer, Action<AnalysisStartContext>)> unitStartActions = [];
        ImmutableArray<DiagnosticAnalyzer>.Builder enabled = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();

        foreach (DiagnosticAnalyzer analyzer in analyzers)
        {
            if (!analyzer.SupportedDiagnostics.Any(_options.IsEnabled))
            {
                continue;
            }

            enabled.Add(analyzer);
            analyzer.Initialize(new AnalysisContext(analyzer, nodeActions, treeActions, unitStartActions));
        }

        Analyzers = enabled.ToImmutable();
        _nodeActions = [.. nodeActions];
        _syntaxTreeActions = [.. treeActions];
        _unitStartActions = [.. unitStartActions];
    }

    // 設定によって有効と判定され、実際に実行されるアナライザ。
    public ImmutableArray<DiagnosticAnalyzer> Analyzers { get; }

    // 1 ファイルを解析し、診断を返す。
    // unit は解析対象のファイルと構文木。
    // ソースコード上の出現順に整列した診断。字句・構文解析段階の診断も含む。
    // 実行順序は「ファイル全体アクション → 構文木の走査 → 走査完了アクション」である。結果は最後に位置で整列されるため、この順序が出力順に影響することはない。
    public ImmutableArray<Diagnostic> Analyze(AnalysisTarget unit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(unit);

        DiagnosticCollector sink = new(_options);

        foreach (Diagnostic syntaxDiagnostic in unit.SyntaxDiagnostics)
        {
            sink.Report(syntaxDiagnostic);
        }

        // ファイル単位の状態を作るアナライザから、このファイルにのみ有効な登録を集める。
        List<NodeActionRegistration> perUnitNodeActions = [];
        List<(DiagnosticAnalyzer Owner, Action<AnalysisEndContext> Action)> unitEndActions = [];

        foreach ((DiagnosticAnalyzer owner, Action<AnalysisStartContext> action) in _unitStartActions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunGuarded(owner, sink, unit, () => action(new AnalysisStartContext(
                owner, unit, _options, perUnitNodeActions, unitEndActions, cancellationToken)));
        }

        foreach ((DiagnosticAnalyzer owner, Action<SyntaxTreeAnalysisContext> action) in _syntaxTreeActions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunGuarded(owner, sink, unit, () => action(new SyntaxTreeAnalysisContext(
                owner, unit, _options, sink, cancellationToken)));
        }

        if (unit.Root is not null && (_nodeActions.Length > 0 || perUnitNodeActions.Count > 0))
        {
            WalkTree(unit, perUnitNodeActions, sink, cancellationToken);
        }

        foreach ((DiagnosticAnalyzer owner, Action<AnalysisEndContext> action) in unitEndActions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunGuarded(owner, sink, unit, () => action(new AnalysisEndContext(
                owner, unit, _options, sink, cancellationToken)));
        }

        return ApplySuppressions(sink.ToSortedArray());
    }

    // 抑制コメントで抑制するよう指示された診断を取り除く。
    // diagnostics は取り除く前の診断。
    // 抑制されなかった診断。
    // 判定は診断が指しているファイルに対して行う。診断の位置情報はソーステキストそのものを保持しているため、include されたファイルの中の指摘も、そのファイルに書かれた抑制コメントで抑制できる。
    // アナライザではなくドライバで適用しているのは、ルールごとに抑制の実装を書かせないためである。抑制に対応し忘れたルールが混ざると、「抑制したはずの指摘が消えない」という形で利用者を混乱させる。
    private static ImmutableArray<Diagnostic> ApplySuppressions(ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsEmpty)
        {
            return diagnostics;
        }

        ImmutableArray<Diagnostic>.Builder kept = ImmutableArray.CreateBuilder<Diagnostic>(diagnostics.Length);

        foreach (Diagnostic diagnostic in diagnostics)
        {
            SuppressionLookup index = SuppressionLookup.GetOrCreate(diagnostic.Location.Source);

            if (index.IsEmpty || !index.IsSuppressed(diagnostic.Id, diagnostic.Location.LineSpan.Start.Line))
            {
                kept.Add(diagnostic);
            }
        }

        return kept.Count == diagnostics.Length ? diagnostics : kept.ToImmutable();
    }

    // 構文木を 1 回だけ走査し、各ノードに対応するアクションを発火させる。
    // unit は解析対象。
    // perUnitNodeActions はこのファイルにのみ有効なノードアクション。
    // sink は診断の受け皿。
    private void WalkTree(
        AnalysisTarget unit,
        List<NodeActionRegistration> perUnitNodeActions,
        DiagnosticCollector sink,
        CancellationToken cancellationToken)
    {
        // ファイル単位の登録はキャッシュできない (ファイルごとに中身が変わる) ため、
        // グローバル分だけをキャッシュ経由で引き、ファイル単位分はその場で線形に絞り込む。
        // ファイル単位の登録は通常 1 ファイルあたり数個なので、この線形走査は問題にならない。
        foreach (SyntaxNode node in unit.Root!.DescendantNodesAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();

            Type nodeType = node.GetType();

            foreach (NodeActionRegistration registration in GetGlobalActionsFor(nodeType))
            {
                RunGuarded(registration.Owner, sink, unit,
                    () => registration.Invoke(node, unit, _options, sink, cancellationToken));
            }

            foreach (NodeActionRegistration registration in perUnitNodeActions)
            {
                if (registration.NodeType.IsAssignableFrom(nodeType))
                {
                    RunGuarded(registration.Owner, sink, unit,
                        () => registration.Invoke(node, unit, _options, sink, cancellationToken));
                }
            }
        }
    }

    // 指定した具象ノード型で発火すべきグローバル登録の一覧を、キャッシュ経由で取得する。
    // nodeType はノードの具象型。
    // 発火すべき登録の配列。該当が無ければ空配列。
    private ImmutableArray<NodeActionRegistration> GetGlobalActionsFor(Type nodeType)
        => _dispatchCache.GetOrAdd(
            nodeType,
            static (type, actions) => [.. actions.Where(a => a.NodeType.IsAssignableFrom(type))],
            _nodeActions);

    // アナライザのコードを例外から保護しつつ実行する。
    // owner は実行するアナライザ。例外時の原因表示に使う。
    // sink は診断の受け皿。
    // unit は解析対象。例外を報告する位置の算出に使う。
    // action は実行する処理。
    // 1 つのアナライザが投げた例外で解析全体を止めないための防壁である。リンタは壊れた入力・想定外の構文を日常的に食わされる立場にあり、個別ルールの不具合で CI が丸ごと落ちると、他の正しい指摘まで届かなくなる。
    // OperationCanceledException だけは再スローする。これは不具合ではなく正常なキャンセル要求であり、握り潰すとタイムアウトやユーザーの中断が効かなくなるためである。
    private void RunGuarded(DiagnosticAnalyzer owner, DiagnosticCollector sink, AnalysisTarget unit, Action action)
    {
        long start = _timings is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();

        try
        {
            action();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sink.Report(Diagnostic.Create(
                WellKnownDescriptors.AnalyzerThrew,
                Location.Create(unit.Text, new TextSpan(0, 0)),
                owner.GetType().Name,
                ex.Message));
        }
        finally
        {
            _timings?.Record(
                owner.GetType().Name, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }
    }
}
