using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Cli;

// このツールが報告しうるルールの一覧。
// アナライザが申告するルールだけでは足りない。構文エラー (SL0001 / CF0001) やプリプロセッサのエラー (CF0002) は解析基盤そのものが報告するもので、どのアナライザにも属さない。
// ツール自身の問題 (TOOL 系) も同様である。
// SARIF の rules にこれらが欠けていると、GitHub のアラート画面で「不明なルール」として表示され、説明にも詳細ドキュメントにも辿れなくなる。
// 一覧を 1 か所にまとめ、出力もドキュメントの検証も同じ定義を見るようにしている。
internal static class RuleCatalog
{
    // アナライザに属さない、解析基盤が報告するルール。
    private static ImmutableArray<DiagnosticDescriptor> FrameworkDescriptors { get; } =
    [
        ShaderLab.ShaderLabDescriptors.SyntaxError,
        CFamily.ShaderDescriptors.SyntaxError,
        CFamily.ShaderDescriptors.PreprocessorError,
        CFamily.ShaderDescriptors.UnsupportedDeclaration,
        CFamily.ShaderDescriptors.ExtraTokensAfterConditionName,
        CFamily.ShaderDescriptors.MacroRedefinition,
        CFamily.ShaderDescriptors.CircularInclude,
        CFamily.ShaderDescriptors.UnresolvedInclude,
    ];

    // ツール自身の問題を表すルール。
    // シェーダーコードの問題ではないため、--list-rules には出さない。SARIF には含める。出力に現れる ID が rules に無いのは不整合だからである。
    // ドキュメントは「読んだ人が直せるもの」にだけ用意する。TOOL0005 と TOOL0006 はアナライザの実装の誤りであり、読むのは自分でルールを書いた人である。直し方が書けるので用意する。
    private static ImmutableArray<DiagnosticDescriptor> ToolDescriptors { get; } =
    [
        WellKnownDescriptors.AnalyzerThrew,
        WellKnownDescriptors.FileReadFailed,
        WellKnownDescriptors.ConfigurationProblem,
        WellKnownDescriptors.UndeclaredRuleReported,
        WellKnownDescriptors.MessageArgumentMismatch,
    ];

    // シェーダーコードを対象とするルールをすべて返す。
    // analyzers は実行するアナライザ。
    // ルール ID 順に並べた定義。
    // --list-rules とルールのドキュメント検証が使う。ツール自身の問題を表すルールは含まない。
    public static ImmutableArray<DiagnosticDescriptor> GetShaderRules(
        ImmutableArray<DiagnosticAnalyzer> analyzers)
        =>
        [
            .. FrameworkDescriptors
                .Concat(analyzers.SelectMany(a => a.SupportedDiagnostics))
                .DistinctBy(d => d.Id, StringComparer.Ordinal)
                .OrderBy(d => d.Id, StringComparer.Ordinal)
        ];

    // 出力に現れうるすべてのルールを返す。
    // analyzers は実行するアナライザ。
    // ルール ID 順に並べた定義。
    // SARIF の rules セクションが使う。
    public static ImmutableArray<DiagnosticDescriptor> GetAllRules(
        ImmutableArray<DiagnosticAnalyzer> analyzers)
        =>
        [
            .. GetShaderRules(analyzers)
                .Concat(ToolDescriptors)
                .DistinctBy(d => d.Id, StringComparer.Ordinal)
                .OrderBy(d => d.Id, StringComparer.Ordinal)
        ];
}
