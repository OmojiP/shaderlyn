using System.Collections.Immutable;
using System.Text.Json;
using Shaderlyn.Cli;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>slangc 2026.19 の結果を実測したコードの検査。型の変換、演算子、ジェネリックの型の制約を対象にする。</summary>
public sealed class SlangMeasuredCodeTests
{
    /// <summary>同じコンパイル先を指定するコードの組。</summary>
    /// <param name="Target">コンパイル先の名前。</param>
    /// <param name="Prefix">すべてのコードに共通の先頭。</param>
    /// <param name="Suffix">すべてのコードに共通の末尾。</param>
    /// <param name="Cases">コードと、エラーのルール ID。コンパイルできる場合は空。</param>
    private sealed record Group(string Target, string Prefix, string Suffix, string[][] Cases);

    private static readonly Group[] Groups = JsonSerializer.Deserialize<Group[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "environments", "slang-measured.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static TheoryData<int> Indices => [.. Enumerable.Range(0, Groups.Length)];

    [Theory]
    [MemberData(nameof(Indices))]
    public void コンパイラが誤りにするコードだけを報告する(int index)
    {
        Group group = Groups[index];
        string[] differences = new string[group.Cases.Length];

        Parallel.For(0, group.Cases.Length, i =>
        {
            string code = group.Prefix + group.Cases[i][0] + group.Suffix;
            SourceText text = SourceText.From(code, "shader.slang");
            ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(target: group.Target), ShaderSourceInfo.None);
            ImmutableArray<Diagnostic> diagnostics = new AnalyzerDriver(BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget());
            string actual = string.Join(' ', diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct().Order(StringComparer.Ordinal));
            differences[i] = actual == group.Cases[i][1] ? string.Empty : $"{group.Cases[i][0]}\n  期待 [{group.Cases[i][1]}] 結果 [{actual}]";
        });

        Assert.True(differences.All(d => d.Length == 0), string.Join('\n', differences.Where(d => d.Length > 0)));
    }
}
