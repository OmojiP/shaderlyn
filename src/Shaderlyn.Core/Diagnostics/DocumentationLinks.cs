namespace Shaderlyn.Core.Diagnostics;

// ルールの説明ドキュメントへの URL を組み立てる。
// SARIF の helpUri として出力され、GitHub のアラート画面から辿れるようになる。「なぜ問題なのか」を読めるようにしておかないと、指摘は理解されないまま抑制される。
// 基底 URL をここ 1 か所に置いているのは、リポジトリの移動やドキュメント配置の変更に追従する箇所を 1 つに保つためである。
internal static class DocumentationLinks
{
    // ルールドキュメントが置かれている場所の基底 URL。
    private const string BaseUrl =
        "https://github.com/OmojiP/shaderlyn/blob/main/docs/rules/";

    // 指定したルール ID に対応するドキュメントの URL を返す。
    // ドキュメントの URL。
    public static string For(string ruleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        return $"{BaseUrl}{ruleId}.md";
    }
}
