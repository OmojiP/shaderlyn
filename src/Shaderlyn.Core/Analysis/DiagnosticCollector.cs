using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Core.Analysis;

// 診断を蓄積し、設定による重要度の上書きを一か所で適用する。
internal sealed class DiagnosticCollector
{
    private readonly ImmutableArray<Diagnostic>.Builder _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
    private readonly AnalyzerOptions _options;

    private readonly HashSet<(string Analyzer, string Rule, string Kind)> _reportedMistakes = [];

    public DiagnosticCollector(AnalyzerOptions options) => _options = options;

    // アナライザの実装ミスは別の診断として報告し、元の診断も通常どおり処理する。
    public void ReportFrom(DiagnosticAnalyzer owner, Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(diagnostic);

        VerifyDeclared(owner, diagnostic);
        VerifyMessageArguments(owner, diagnostic);

        Report(diagnostic);
    }

    public void Report(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        // 報告元が指定した重要度を尊重する。設定でルールが無効の場合は診断を除外する。
        DiagnosticSeverity severity = _options.GetConfiguredSeverity(diagnostic.Id)
            ?? (diagnostic.IsSeverityExplicit ? diagnostic.Descriptor.DefaultSeverity : diagnostic.Severity);
        if (severity == DiagnosticSeverity.None)
        {
            return;
        }

        _diagnostics.Add(diagnostic.IsSeverityExplicit ? diagnostic : diagnostic.WithSeverity(severity));
    }

    private void VerifyDeclared(DiagnosticAnalyzer owner, Diagnostic diagnostic)
    {
        foreach (DiagnosticDescriptor declared in owner.SupportedDiagnostics)
        {
            if (string.Equals(declared.Id, diagnostic.Id, StringComparison.Ordinal))
            {
                return;
            }
        }

        ReportMistake(
            owner,
            diagnostic,
            kind: "undeclared",
            WellKnownDescriptors.UndeclaredRuleReported,
            owner.GetType().Name,
            diagnostic.Id);
    }

    // 余分な引数があっても書式は埋まるため、不足だけを報告する。
    private void VerifyMessageArguments(DiagnosticAnalyzer owner, Diagnostic diagnostic)
    {
        int required = diagnostic.Descriptor.RequiredMessageArgumentCount;

        if (diagnostic.MessageArgumentCount >= required)
        {
            return;
        }

        ReportMistake(
            owner,
            diagnostic,
            kind: "arguments",
            WellKnownDescriptors.MessageArgumentMismatch,
            diagnostic.Id,
            required,
            diagnostic.MessageArgumentCount);
    }

    // 同じ実装ミスを繰り返し報告すると元の診断が埋もれるため、ファイルごとに重複を除く。
    private void ReportMistake(
        DiagnosticAnalyzer owner,
        Diagnostic diagnostic,
        string kind,
        DiagnosticDescriptor descriptor,
        params object?[] messageArguments)
    {
        if (!_reportedMistakes.Add((owner.GetType().Name, diagnostic.Id, kind)))
        {
            return;
        }

        Report(Diagnostic.Create(descriptor, diagnostic.Location, messageArguments));
    }

    // 出力順を固定し、ゴールデンテストと SARIF の不要な差分を防ぐ。
    public ImmutableArray<Diagnostic> ToSortedArray()
    {
        _diagnostics.Sort(Diagnostic.DocumentOrderComparer);
        return _diagnostics.ToImmutable();
    }
}
