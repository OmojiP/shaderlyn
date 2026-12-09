using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Core.Analysis;

// 解析基盤そのものが報告するルール定義。
// TOOL 接頭辞はツール自身の問題を表し、シェーダーコードの問題を表すSL / HL / URP / USER とは区別する。
internal static class WellKnownDescriptors
{
    // アナライザの実行中に予期しない例外が発生したことを表す。
    // アナライザが投げた例外は捕捉してこの診断に変換し、他のアナライザの実行は継続する。1 つのルールの不具合で解析全体が停止すると、CI が丸ごと落ちて他の正しい指摘まで届かなくなるためである。
    // 既定の重要度を警告にしているのは、この診断がシェーダーコードの問題ではなくツール側の問題であり、利用者のビルドを止める筋合いが無いためである。ただし何も伝えずに握り潰すと不具合が発見されないので、必ず表には出す。
    public static DiagnosticDescriptor AnalyzerThrew { get; } = new(
        id: "TOOL0001",
        title: "アナライザの実行中に例外が発生しました",
        messageFormat: "アナライザ '{0}' の実行中に例外が発生しました: {1}",
        category: "Tool",
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "解析ツール自身の不具合です。シェーダーコードの問題ではありません。"
            + "このメッセージが出た場合は、対象ファイルとあわせて不具合として報告してください。");

    // ファイルの読み込みに失敗したことを表す。
    public static DiagnosticDescriptor FileReadFailed { get; } = new(
        id: "TOOL0002",
        title: "ファイルを読み込めませんでした",
        messageFormat: "ファイル '{0}' を読み込めませんでした: {1}",
        category: "Tool",
        defaultSeverity: DiagnosticSeverity.Error,
        description: "対象ファイルが存在しないか、アクセス権限が存在しないか、他プロセスが排他ロックしています。");

    // 設定ファイルの内容に問題があることを表す。
    // 設定ファイルの誤りを、何も伝えずに無視してはならない。キーの綴りを間違えただけで、設定したつもりのルールが効かないまま運用される。
    // 「指摘が出ない」ことを「問題が無い」と受け取られる状態は、静的解析の導入で最も避けたい失敗である。
    // 設定ファイル自身の位置を指して報告するので、他の指摘と同じように行番号つきで表示される。
    public static DiagnosticDescriptor ConfigurationProblem { get; } = new(
        id: "TOOL0003",
        title: "設定ファイルの内容に問題があります",
        messageFormat: "{0}",
        category: "Tool",
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "設定ファイルに解釈できない記述があります。"
            + "その部分の設定は適用されていません。");

    // 取り込むヘッダが 1 つも解決できないことを表す。
    // Unity のヘッダは、あるものとして扱う。
    // Packages/com.unity.render-pipelines.universal/... を引けない状態は、「シェーダーの誤り」ではなく「解析の前提が揃っていない」状態である。
    // その状態で出した指摘は、ヘッダの中身を知らないまま出した指摘であり、出ないことも当てにならない。だから続けずにエラーにする。
    // 1 行ずつ報告しない。環境が揃っていなければパッケージ配下のヘッダは軒並み引けず、CF0021 を 1 行ずつ並べると出力が埋まって直し方が読めなくなる。
    // 原因は 1 つなので、ファイルごとに 1 件、直し方とともに報告する。
    public static DiagnosticDescriptor IncludesUnavailable { get; } = new(
        id: "TOOL0004",
        title: "取り込むヘッダを 1 つも解決できません",
        messageFormat: "取り込むヘッダを 1 つも解決できません ({0})。{1}",
        category: "Tool",
        defaultSeverity: DiagnosticSeverity.Error,
        description: "そのファイルが書いた #include を 1 つも解決できませんでした。"
            + "Unity のパッケージ (Packages/...) の場合は Unity プロジェクトのルートを指定し、"
            + "CI では Library/PackageCache がキャッシュされているかを確認してください。"
            + "自前のヘッダの場合は、パスの書き方と探索パスを確認してください。"
            + "ヘッダを取得できないまま行った検査は、根拠を欠いたものになります。",
        helpLinkUri: DocumentationLinks.For("TOOL0004"));

    // アナライザが、申告していないルールを報告したことを表す。
    // 何も伝えずに通してはならない。DiagnosticAnalyzer.SupportedDiagnostics の一覧は「設定でこのルールを無効にできるか」「--list-rules に出るか」を決めている。
    // 申告漏れのルールは設定ファイルから無効にできず、一覧にも出ない。利用者から見ると「消し方の分からない指摘」になる。
    // 報告そのものは通す。指摘の中身は正しいかもしれないので、捨てると本当の問題を隠すことになる。指摘は出したうえで、申告漏れも別に報告する。
    public static DiagnosticDescriptor UndeclaredRuleReported { get; } = new(
        id: "TOOL0005",
        title: "申告していないルールが報告されました",
        messageFormat:
            "アナライザ '{0}' がルール '{1}' を報告しましたが、SupportedDiagnostics に含まれていません。",
        category: "Tool",
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "アナライザの実装の誤りです。"
            + "SupportedDiagnostics へ加えてください。"
            + "申告されていないルールは設定ファイルから無効にできず、--list-rules にも出ません。",
        helpLinkUri: DocumentationLinks.For("TOOL0005"));

    // メッセージの書式と、渡された引数の数が一致しないことを表す。
    // 書式のまま出力されるのを、何も伝えずに見過ごさない。引数が足りないと string.Format は失敗し、利用者の画面には '{0}' は宣言されていません のような穴の空いたままのメッセージが出る。
    // 出力としては成立してしまうので、テストが無ければ気づかれない。
    // 実装の誤りなので、シェーダーの問題を表す重要度は与えない。
    public static DiagnosticDescriptor MessageArgumentMismatch { get; } = new(
        id: "TOOL0006",
        title: "メッセージの引数の数が合っていません",
        messageFormat:
            "ルール '{0}' のメッセージは引数を {1} 個必要としますが、{2} 個渡されました。",
        category: "Tool",
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "アナライザの実装の誤りです。"
            + "書式の穴の数と、Diagnostic.Create へ渡す引数の数を合わせてください。"
            + "合っていないと、書式指定子が埋まらないまま利用者へ表示されます。",
        helpLinkUri: DocumentationLinks.For("TOOL0006"));
}
