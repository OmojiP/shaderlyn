using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

// どの構成でも成り立たない #if / #elif の条件。
// Directive は指令名のトークン。
// Text は条件式の書かれたとおりの文字列。
internal readonly record struct NeverTrueCondition(ShaderSyntaxToken Directive, string Text);

// どの構成でも成り立たない条件を見つける (CF0203)。
// Unity は有効なシンボルを値 1 のマクロとして定義する。#if _A == 2 の分岐は、_A を有効にしても無効にしても通らない。
// 同じ #pragma 行のシンボルを両方求める条件 (defined(_X) && defined(_Y)) も、どれか 1 つが必ず有効な行のすべてを否定する条件も、実在する構成では成り立たない。
// 宣言されたシンボルと定数だけでできた条件に限る。SHADER_API_D3D11 のような環境のマクロは 1 通りの値を仮に選んでいるので、それを含む条件が偽でも、別のプラットフォームでは真になりうる。
// 別のマクロを通して書かれた条件も、マクロの中身が構成や環境で変わりうるので見ない。
internal sealed partial class ShaderPreprocessor
{
    // 試すシンボルの数の上限。組は 2 のこの数乗になる。
    private const int MaxNeverTrueSymbols = 10;

    // どの構成でも成り立たない条件。
    private readonly List<NeverTrueCondition> _neverTrueConditions = [];

    // 条件がどの構成でも成り立たないかを判定し、成り立たなければ覚える。
    // line は条件式の行。
    // directive は指令名のトークン。
    // depth は外側の条件の数。この指令自身の条件は含めない。
    // どの構成でも成り立たなければ true。
    // 条件に現れる宣言されたシンボルについて、有効・無効のすべての組を、宣言から分かる制約で成り立たないものを除いて試す。どの組でも偽なら成り立たない。
    // 構成によらない条件のために読み飛ばしている分岐の中は見ない。その分岐はどの構成でも読まれないので、中の条件を報告しても直す意味が無い。
    private bool NoteIfNeverTrue(ImmutableArray<ShaderSyntaxToken> line, ShaderSyntaxToken directive, int depth)
    {
        if (line.IsEmpty
            || _options.DeclaredSymbols.IsEmpty
            || directive.IsFromMacroExpansion
            || !IsInRootSource(directive)
            || IsInStaticSkippedBranch(depth)
            || ReadSymbolsOnly(line) is not { } symbols)
        {
            return false;
        }

        for (int mask = 0; mask < 1 << symbols.Length; mask++)
        {
            SymbolCondition configuration = SymbolCondition.Always;

            for (int i = 0; i < symbols.Length; i++)
            {
                configuration = configuration.And(SymbolCondition.Symbol(symbols[i], (mask & (1 << i)) != 0));
            }

            if (!_options.SymbolConstraints.IsPossible(configuration))
            {
                continue;
            }

            bool value = ConditionalExpressionEvaluator.Evaluate(
                SubstituteSymbols(line, symbols, mask),
                out string? error,
                undefinedIdentifiers: null,
                _options.GlslRules);

            // 評価できない式は判断しない。誤りは行全体の評価が報告している。
            if (error is not null || value)
            {
                return false;
            }
        }

        TextSpan written = TextSpan.FromBounds(line[0].Span.Start, line[^1].Span.End);
        _neverTrueConditions.Add(new NeverTrueCondition(directive, line[0].Source.ToString(written)));

        return true;
    }

    // 条件式が、宣言されたシンボルと定数だけでできているかを調べる。
    // line は条件式の行。
    // 現れるシンボル (名前順)。ほかの名前を含むか、シンボルが無いか多すぎれば null。
    private ImmutableArray<string>? ReadSymbolsOnly(ImmutableArray<ShaderSyntaxToken> line)
    {
        SortedSet<string> symbols = new(StringComparer.Ordinal);

        foreach (ShaderSyntaxToken token in line)
        {
            if (token.Kind != ShaderSyntaxKind.IdentifierToken || token.TextIs("defined"))
            {
                continue;
            }

            if (!_options.DeclaredSymbols.Contains(token.Text))
            {
                return null;
            }

            symbols.Add(token.Text);
        }

        return symbols.Count is > 0 and <= MaxNeverTrueSymbols ? [.. symbols] : null;
    }

    // 条件式のシンボルを、その組での値に置き換える。
    // line は条件式の行。
    // symbols は現れるシンボル。
    // mask は有効にするシンボルの印。symbols の順に 1 ビットずつ。
    // 置き換えた行。
    // defined(X) / defined X は定義されているかで 1 か 0 に、X だけなら値 (有効なら 1、無効なら 0) にする。どちらも同じ値になる。
    // Unity は有効なシンボルを値 1 で定義し、未定義の名前は 0 として解かれる。
    private static ImmutableArray<ShaderSyntaxToken> SubstituteSymbols(
        ImmutableArray<ShaderSyntaxToken> line,
        ImmutableArray<string> symbols,
        int mask)
    {
        ImmutableArray<ShaderSyntaxToken>.Builder result = ImmutableArray.CreateBuilder<ShaderSyntaxToken>(line.Length);

        for (int i = 0; i < line.Length; i++)
        {
            ShaderSyntaxToken token = line[i];

            if (token.TextIs("defined"))
            {
                bool parenthesized = i + 3 < line.Length
                                     && line[i + 1].Kind == ShaderSyntaxKind.OpenParenToken
                                     && line[i + 3].Kind == ShaderSyntaxKind.CloseParenToken;
                int operand = parenthesized ? i + 2 : i + 1;

                if (operand < line.Length && line[operand].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    result.Add(CreateNumericToken(token, ValueOf(line[operand].Text)));
                    i = parenthesized ? i + 3 : i + 1;
                    continue;
                }
            }

            result.Add(token.Kind == ShaderSyntaxKind.IdentifierToken
                ? CreateNumericToken(token, ValueOf(token.Text))
                : token);
        }

        return result.ToImmutable();

        int ValueOf(string name)
        {
            int index = symbols.IndexOf(name);
            return index >= 0 && (mask & (1 << index)) != 0 ? 1 : 0;
        }
    }
}
