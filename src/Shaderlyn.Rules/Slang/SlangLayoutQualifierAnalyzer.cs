using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang で GLSL の書き方の <c>layout(…)</c> に使用できない名前と、<c>atomic_uint</c> の宣言を検査する (SG0385)。</summary>
/// <remarks>slangc が受け付ける名前は GLSL より少ない (<c>row_major</c> や <c>shared</c> も誤りになる)。</remarks>
internal sealed partial class SlangLayoutQualifierAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>値が必要な名前。</summary>
    private static readonly HashSet<string> WithValue = new(StringComparer.Ordinal) { "binding", "set", "location", "offset", "constant_id", "index", "input_attachment_index" };

    /// <summary>値を指定できない名前。画像の形式は <see cref="ImageFormat"/> で判定する。</summary>
    private static readonly HashSet<string> WithoutValue = new(StringComparer.Ordinal)
    {
        "std140", "std430", "scalar", "push_constant", "shaderRecordEXT", "shaderRecordNV", "early_fragment_tests", "derivative_group_quadsNV", "derivative_group_linearNV",
    };

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.LayoutQualifier];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ShaderSyntaxToken[] tokens = [.. program.Tree.PreprocessResult.Tokens.Where(t => !t.IsMissing)];

            for (int i = 0; i + 2 < tokens.Length; i++)
            {
                if (tokens[i].Text == "layout" && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken
                    && (i == 0 || tokens[i - 1].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseParenToken))
                {
                    CheckLayout(tokens, i, Report);
                }
                else if (tokens[i].Text == "atomic_uint" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    CheckCounter(tokens, i, Report);
                }
            }
        }

        void Report(ShaderSyntaxToken token, string message)
        {
            if (compilation.IsReportable(token) && token.GetLocation() is { } location && reported.Add(token))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.LayoutQualifier, location, message));
            }
        }
    }

    private static void CheckLayout(ShaderSyntaxToken[] tokens, int layout, Action<ShaderSyntaxToken, string> report)
    {
        int end = FindClose(tokens, layout + 1);
        HashSet<string> names = new(StringComparer.Ordinal);
        ShaderSyntaxToken? offset = null;

        for (int i = layout + 2; i < end;)
        {
            int next = i;

            for (int depth = 0; next < end && (depth > 0 || tokens[next].Kind != ShaderSyntaxKind.CommaToken); next++)
            {
                depth += tokens[next].Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };
            }

            if (next == i)
            {
                i++;
                continue;
            }

            ShaderSyntaxToken name = tokens[i];
            bool hasValue = i + 1 < next && tokens[i + 1].Kind == ShaderSyntaxKind.EqualsToken;
            bool isFlag = WithoutValue.Contains(name.Text) || ImageFormat().IsMatch(name.Text);
            bool isSize = name.Text.StartsWith("local_size_", StringComparison.Ordinal);
            names.Add(name.Text);

            if (name.Text == "offset")
            {
                offset = name;
            }

            if (hasValue && i + 2 == next)
            {
                report(name, $"layout の {name.Text} に値が必要です。");
            }
            else if (hasValue && isFlag)
            {
                report(name, $"layout の {name.Text} に値は指定できません。");
            }
            else if (!hasValue && WithValue.Contains(name.Text))
            {
                report(name, $"layout の {name.Text} に値が必要です。{name.Text} = 0 のように書いてください。");
            }
            else if (name.Kind == ShaderSyntaxKind.IdentifierToken && !isFlag && !isSize && !WithValue.Contains(name.Text))
            {
                report(name, $"layout の {name.Text} は、slangc では使用できません。");
            }

            i = next + 1;
        }

        // set だけを指定した場合、slangc は binding を 0 とみなす。
        if (offset is not null && !names.Contains("binding") && !names.Contains("set"))
        {
            report(offset, "layout の offset を指定する場合は、binding も必要です。");
        }
    }

    /// <summary>グローバルな <c>atomic_uint</c> の、<c>binding</c> の不足 (E00127) と配列 (E00128)。</summary>
    private static void CheckCounter(ShaderSyntaxToken[] tokens, int type, Action<ShaderSyntaxToken, string> report)
    {
        int start = type - 1;

        while (start >= 0 && tokens[start].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken))
        {
            start--;
        }

        ShaderSyntaxToken[] before = tokens[(start + 1)..type];

        // 仮引数と、関数の中の宣言は対象にしない。
        if ((before.Length > 0 && before[^1].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CommaToken) || before.Any(t => t.Text is "in" or "inout")
            || tokens.Take(type).Sum(t => t.Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 }) != 0
            || type + 2 >= tokens.Length || tokens[type + 2].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBracketToken))
        {
            return;
        }

        if (tokens[type + 2].Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            report(tokens[type + 1], $"atomic_uint の配列 '{tokens[type + 1].Text}' は使用できません。1 つずつ宣言してください。");
        }
        else if (!before.Any(t => t.Text is "binding" or "set" or "offset"))
        {
            report(tokens[type + 1], $"atomic_uint の変数 '{tokens[type + 1].Text}' に、layout(binding = …) が必要です。");
        }
    }

    private static int FindClose(ShaderSyntaxToken[] tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length; i++)
        {
            depth += tokens[i].Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };

            if (depth == 0)
            {
                return i;
            }
        }

        return tokens.Length;
    }

    /// <summary>画像の形式の名前 (<c>rgba32f</c>・<c>r8_snorm</c>・<c>rg16ui</c> など)。</summary>
    [GeneratedRegex(@"^(r|rg|rgba)(8|16|32|64)(f|i|ui|_snorm)?$|^r11f_g11f_b10f$|^rgb10_a2(ui)?$")]
    private static partial Regex ImageFormat();
}
