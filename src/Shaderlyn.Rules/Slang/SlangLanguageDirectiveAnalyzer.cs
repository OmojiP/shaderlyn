using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の言語を選ぶ指令 (<c>#language</c>・<c>#lang</c>・GLSL の <c>#version</c>) を検査する (SG0366)。</summary>
/// <remarks>
/// slangc 2026.19 のバージョン指定と別名に基づく。202c の <c>import glsl;</c> も報告する。
/// <c>#include</c> を含む翻訳単位内で、Slang と GLSL の指令の混在や異なるバージョン指定を報告する。
/// <c>__include</c> で取り込むファイルは、<c>#version</c> の有無だけを検査する。
/// </remarks>
internal sealed partial class SlangLanguageDirectiveAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.LanguageDirective, ShaderDescriptors.RecoverableSyntaxError];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);
        HashSet<Location> reportedIncludes = [];

        // 行の継続の後ろに、次の行が存在しない (E10011) か、空白が続く (E10000)。
        string source = compilation.Text.ToString();

        foreach (Match match in source.Contains('\\') ? BrokenContinuation().Matches(source) : Enumerable.Empty<Match>())
        {
            if (match.Groups["mark"] is { Success: true } mark)
            {
                context.ReportDiagnostic(Diagnostic.Create(ShaderDescriptors.RecoverableSyntaxError, Location.Create(compilation.Text, new Core.Text.TextSpan(mark.Index, 1)),
                    match.Groups["space"].Success ? "行を続ける '\\' の後ろに、空白は書けません。" : "ファイルの最後の行に、行を続ける '\\' を書けません。"));
            }
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            RecordedDirective? firstLanguage = null;
            bool firstIsSlang = false;
            (RecordedDirective Directive, string Version)? firstVersion = null;

            foreach (RecordedDirective directive in program.Tree.PreprocessResult.RecordedDirectives)
            {
                string? version = null;
                bool isSlang;

                if (directive.Directive.Text == "version")
                {
                    isSlang = false;
                }
                else if (directive.Directive.Text is "language" or "lang")
                {
                    isSlang = true;

                    if (ParseVersion(directive.Tokens, out version) is { } error)
                    {
                        Report(directive.Directive, error);
                        continue;
                    }
                }
                else
                {
                    continue;
                }

                if (firstLanguage is { } first && firstIsSlang != isSlang)
                {
                    Report(directive.Directive,
                        $"1 つの翻訳単位に、Slang を選ぶ #language と GLSL を選ぶ #version を両方書けません ({Describe(first)} と食い違います)。"
                        + "Slang のファイルでは #version を消してください。");
                    continue;
                }

                if (firstLanguage is null)
                {
                    firstLanguage = directive;
                    firstIsSlang = isSlang;
                }

                if (version is null)
                {
                    continue;
                }

                if (firstVersion is { } previous && previous.Version != version)
                {
                    Report(directive.Directive,
                        $"1 つの翻訳単位に、違うバージョンの #language を書けません ({Describe(previous.Directive)} と食い違います)。");
                }
                else
                {
                    firstVersion ??= (directive, version);
                }
            }

            // __include で取り込むファイルは、取り込む側と同じ言語として解析される (E00121・E00123)。
            if (firstLanguage is null || firstIsSlang)
            {
                foreach (IncludeReference part in program.Tree.PreprocessResult.Includes.Where(r => r.ResolvedFilePath is not null
                    && program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "__include" && t.Span == r.Location.Span && ReferenceEquals(t.Source, r.Location.Source))))
                {
                    ShaderSyntaxToken? inside = program.Tree.PreprocessResult.Tokens.FirstOrDefault(t => t.Source.FilePath is { } path && string.Equals(Path.GetFullPath(path), Path.GetFullPath(part.ResolvedFilePath!), StringComparison.OrdinalIgnoreCase));

                    if (inside is not null && VersionDirective().IsMatch(inside.Source.ToString()) && reportedIncludes.Add(part.Location))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LanguageDirective, part.Location,
                            $"{Path.GetFileName(part.ResolvedFilePath)} は #version で GLSL を選んでいるため、Slang のファイルに取り込めません。#version を削除してください。"));
                    }
                }
            }

            // 202c では、組み込みのモジュール glsl を取り込めない (E00124)。
            if (firstVersion is { Version: "202c" })
            {
                ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

                for (int i = 0; i + 2 < tokens.Length; i++)
                {
                    if (tokens[i].Text == "import" && tokens[i + 1].Text == "glsl" && tokens[i + 2].Text == ";")
                    {
                        Report(tokens[i + 1], "Slang 202c 以降では、import glsl; は使用できません。GLSL のコードは、GLSL のファイルとしてコンパイルしてください。");
                    }
                }
            }
        }

        void Report(ShaderSyntaxToken token, string message)
        {
            if (compilation.IsReportable(token) && reported.Add(token) && token.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LanguageDirective, location, message));
            }
        }
    }

    /// <summary>コメントと文字列の外の、次の行へ続かない <c>\</c> (<c>mark</c>)。</summary>
    [GeneratedRegex(@"//(?:\\\r?\n|[^\n])*|/\*.*?\*/|""(?:\\.|[^""\\\n])*""|(?<mark>\\)(?:(?<space>[ \t]+)(?=\r?\n)|\r?\n\z)", RegexOptions.Singleline)]
    private static partial Regex BrokenContinuation();

    /// <summary>コメントより後ろの、最初の指令が <c>#version</c> か。</summary>
    [GeneratedRegex(@"\A(?:\s|//[^\n]*\n|/\*.*?\*/)*#[ \t]*version\b", RegexOptions.Singleline)]
    private static partial Regex VersionDirective();

    /// <summary>指令の位置の説明 (「3 行目の #language」)。</summary>
    private static string Describe(RecordedDirective directive)
        => directive.Directive.GetLocation() is { } location
            ? $"{(location.LineSpan.Start.Line + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)} 行目の #{directive.Directive.Text}"
            : $"前の #{directive.Directive.Text}";

    /// <summary><c>#language</c> の後ろを読み、バージョン (legacy・latest は数に直す) を返す。誤りならその説明を返す。</summary>
    private static string? ParseVersion(ImmutableArray<ShaderSyntaxToken> tokens, out string? version)
    {
        version = null;
        int index = 0;

        if (tokens.Length > 0 && tokens[0].Kind == ShaderSyntaxKind.IdentifierToken)
        {
            if (string.Equals(tokens[0].Text, "slang", StringComparison.OrdinalIgnoreCase))
            {
                index = 1;
            }
            else if (tokens[0].Text is not ("latest" or "legacy"))
            {
                return $"#language に書けるのは Slang のバージョンだけです ('{tokens[0].Text}' は知らない言語です)。#language 2026 のように書いてください。";
            }
        }

        if (index >= tokens.Length)
        {
            return "#language にバージョンを書いてください (#language 2026 など)。";
        }

        ShaderSyntaxToken value = tokens[index];

        // 202c のように数と名前が続けて書かれたものは、字句解析で 2 つに分かれるので、つなげて扱う。
        string text = value.Text;
        if (value.Kind == ShaderSyntaxKind.NumericLiteralToken
            && index + 1 < tokens.Length
            && tokens[index + 1].Kind == ShaderSyntaxKind.IdentifierToken
            && tokens[index + 1].Span.Start == value.Span.End)
        {
            text += tokens[index + 1].Text;
        }

        // slangc 2026.19 は 202a (2025)・202b (2026)・202c (2026 より新しいバージョン)・202e も受け付ける。
        // 202e はどのバージョンとも食い違いにならないので、バージョンを決めずに通す。
        version = text switch
        {
            "2018" or "legacy" => "2018",
            "2025" or "202a" => "2025",
            "2026" or "latest" or "202b" => "2026",
            "202c" => "202c",
            _ => null,
        };

        if (version is not null || text == "202e")
        {
            return null;
        }

        return value.Kind == ShaderSyntaxKind.IdentifierToken
               || (value.Kind == ShaderSyntaxKind.NumericLiteralToken && (value.Text.All(char.IsAsciiDigit) || value.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)))
            ? $"'{value.Text}' は Slang のバージョンではありません。2018・2025・2026・legacy・latest のどれかを書いてください。"
            : "#language のバージョンは整数で書いてください (#language 2026 など)。";
    }
}
