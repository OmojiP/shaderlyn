using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Rules;

/// <summary>コンパイラが受け付けない数値リテラルの書き方を報告する (HL0386)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、進数と接尾辞の組をコンパイルした結果に基づく。</remarks>
internal sealed partial class NumericLiteralAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidNumericLiteral;

    [GeneratedRegex(@"^(?<digits>0[xX][0-9a-fA-F]+|0[bB][01]+|[0-9]+)(?<suffix>[a-zA-Z]*)$")]
    private static partial Regex IntegerPattern();

    /// <summary>DXC が整数に受け付ける接尾辞。<c>ll</c> の大文字と小文字は揃える必要がある。</summary>
    [GeneratedRegex("^([uU]?(l|L|ll|LL)?|(l|L|ll|LL)[uU])$")]
    private static partial Regex DxcIntegerSuffix();

    [GeneratedRegex("^([uU]?[lL]?|[lL][uU])$")]
    private static partial Regex FxcIntegerSuffix();

    [GeneratedRegex(@"^([0-9]+\.?[0-9]*|\.[0-9]+)([eE][+-]?[0-9]+)?(?<suffix>[a-zA-Z]*)$")]
    private static partial Regex FloatingPattern();

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = node switch
        {
            LiteralExpressionSyntax { Token: { } token } => [token],
            VariableDeclaratorSyntax variable => variable.ArrayRankTokens,
            ParameterSyntax parameter => parameter.ArrayRankTokens,
            AttributeSyntax attribute => attribute.ArgumentTokens,
            _ => [],
        };

        foreach (ShaderSyntaxToken token in tokens)
        {
            // 1 桁の数と、接尾辞も先頭の 0 も付かない短い数に誤りはない。
            if (token.Kind == ShaderSyntaxKind.NumericLiteralToken && token.Text.Length > 1 && (ClassifyWidth(token.Text, scope) ?? Classify(token.Text)) is ({ } message, var rejecting))
            {
                scope.Report(node, token, rejecting, message);
            }
        }
    }

    [GeneratedRegex(@"^([0-9]+\.[0-9]*|\.[0-9]+|[0-9]+(?=[eE]))([eE][+-]?[0-9]+)?(?<suffix>[fF](16|32|64))$")]
    private static partial Regex WidthSuffixPattern();

    /// <summary>ビット数を表す接尾辞 (<c>1.0f16</c>) の誤り。該当しない場合は <see langword="null"/>。</summary>
    private static (string? Message, HlslCompilerSet Rejecting)? ClassifyWidth(string text, Scope scope)
    {
        if (WidthSuffixPattern().Match(text) is not { Success: true } match)
        {
            return null;
        }

        string suffix = match.Groups["suffix"].Value;
        bool disabled = suffix[1..] == "16"
            && scope.Program.Tree.Language is HlslLanguageOptions language
            && language.Dialects.Any(d => d.Compiler == HlslCompiler.Dxc && !d.Enable16BitTypes);
        return disabled
            ? ($"'{text}' の接尾辞 '{suffix}' を使用するには、16 ビットの型を有効にする (-enable-16bit-types) 必要があります", HlslCompilerSet.Both)
            : ($"'{text}' の接尾辞 '{suffix}' は使用できません", HlslCompilerSet.Fxc);
    }

    private static (string? Message, HlslCompilerSet Rejecting) Classify(string text)
    {
        if (IntegerPattern().Match(text) is { Success: true } integer)
        {
            return ClassifyInteger(text, integer.Groups["digits"].Value, integer.Groups["suffix"].Value);
        }

        if (text.IndexOf('#', StringComparison.Ordinal) is > 0 and var mark)
        {
            return ClassifySpecial(text, text[..mark], isInfinity: text.AsSpan(mark).StartsWith("#INF", StringComparison.Ordinal));
        }

        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ($"16 進数の浮動小数 '{text}' は使用できません", HlslCompilerSet.Fxc);
        }

        if (FloatingPattern().Match(text) is not { Success: true } floating)
        {
            return default;
        }

        string suffix = floating.Groups["suffix"].Value;
        HlslCompilerSet rejecting = suffix.ToLowerInvariant() switch
        {
            "" or "f" or "h" or "l" => HlslCompilerSet.None,
            "fh" or "hf" => HlslCompilerSet.Fxc,
            _ => HlslCompilerSet.Both,
        };
        return rejecting == HlslCompilerSet.None || IsReportedByParser(suffix) ? default : ($"'{text}' の接尾辞 '{suffix}' は、浮動小数には使用できません", rejecting);
    }

    /// <summary>無限大と非数の書き方の誤り。FXC は <c>1.</c> の後ろだけ、DXC は 0 で始まらない浮動小数の後ろの <c>#INF</c> だけを受け付ける。</summary>
    private static (string? Message, HlslCompilerSet Rejecting) ClassifySpecial(string text, string number, bool isInfinity)
    {
        HlslCompilerSet rejecting = (number == "1." ? HlslCompilerSet.None : HlslCompilerSet.Fxc)
            | (isInfinity && number.Contains('.', StringComparison.Ordinal) && number[0] != '0' ? HlslCompilerSet.None : HlslCompilerSet.Dxc);
        return rejecting == HlslCompilerSet.None ? default
            : (isInfinity ? $"'{text}' は使用できません。無限大は 1.#INF と書いてください" : $"'{text}' は使用できません。asfloat(0x7FC00000) などで作成してください", rejecting);
    }

    private static (string? Message, HlslCompilerSet Rejecting) ClassifyInteger(string text, string digits, string suffix)
    {
        if (IsReportedByParser(suffix))
        {
            return default;
        }

        HlslCompilerSet rejecting = (DxcIntegerSuffix().IsMatch(suffix) ? HlslCompilerSet.None : HlslCompilerSet.Dxc)
                                    | (FxcIntegerSuffix().IsMatch(suffix) ? HlslCompilerSet.None : HlslCompilerSet.Fxc);

        if (rejecting != HlslCompilerSet.None)
        {
            string fix = suffix.ToLowerInvariant() is "f" or "h" && digits.All(char.IsAsciiDigit) ? $"。{digits}.0{suffix} と書いてください" : string.Empty;
            return ($"'{text}' の接尾辞 '{suffix}' は、整数には使用できません{fix}", rejecting);
        }

        if (digits.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            return ($"2 進数のリテラル '{text}' は使用できません", HlslCompilerSet.Fxc);
        }

        bool hexadecimal = digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase);

        if (!hexadecimal && digits[0] == '0')
        {
            return digits.AsSpan().IndexOfAny('8', '9') >= 0
                ? ($"0 で始まる整数は 8 進数になります。'{text}' に 8 と 9 は使用できません", HlslCompilerSet.Both)
                : default;
        }

        BigInteger value = hexadecimal
            ? BigInteger.Parse("0" + digits[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : BigInteger.Parse(digits, CultureInfo.InvariantCulture);

        return value > ulong.MaxValue ? ($"整数 '{text}' が大きすぎます", HlslCompilerSet.Both)
            : value > uint.MaxValue && suffix.Length == 0 ? ($"整数 '{text}' が 32 ビットに収まりません", HlslCompilerSet.Fxc)
            : default;
    }

    /// <summary>構文解析が報告する、ほかの言語の接尾辞 (<c>3s</c>) か。</summary>
    private static bool IsReportedByParser(string suffix) => suffix.AsSpan().IndexOfAny("sSzZ") >= 0;
}
