using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>マクロの本体への実引数の埋め込みと、<c>#</c> と <c>##</c> の処理。</summary>
internal sealed partial class MacroExpander
{
    private readonly Dictionary<MacroDefinition, ImmutableArray<ShaderSyntaxToken>> _markedBodies = [];

    /// <summary>マクロの本体の仮引数を実引数で置き換え、<c>#</c> と <c>##</c> を処理する。</summary>
    /// <param name="macro">展開するマクロ。</param>
    /// <param name="arguments">実引数。</param>
    /// <param name="callSite">呼び出し位置のトークン。</param>
    /// <returns>呼び出し位置へ移したトークン。</returns>
    private ImmutableArray<ShaderSyntaxToken> Substitute(
        MacroDefinition macro,
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>> arguments,
        ShaderSyntaxToken callSite)
    {
        Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bindings = Bind(macro, arguments, callSite);
        Dictionary<string, ImmutableArray<ShaderSyntaxToken>> expandedArguments = new(StringComparer.Ordinal);
        ImmutableArray<ShaderSyntaxToken>.Builder result = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        // 実引数として埋め込んだトークンの番号と、利用者のファイルに書かれた位置。
        Dictionary<int, TextSpan?> argumentSpans = [];
        ImmutableArray<ShaderSyntaxToken> body = MarkMacroBody(macro);

        for (int i = 0; i < body.Length && _split.IsDefault; i++)
        {
            ShaderSyntaxToken token = body[i];

            if (token.Kind == ShaderSyntaxKind.HashToken
                && i + 1 < body.Length
                && body[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                && bindings.TryGetValue(body[i + 1].Text, out ImmutableArray<ShaderSyntaxToken> toStringize))
            {
                RequireSingleValue(toStringize);
                result.Add(CreateString(callSite, string.Join(' ', toStringize.Select(t => t.Text))));
                i++;
                continue;
            }

            if (i + 2 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.HashHashToken)
            {
                // 利用者のマクロの連結で作った名前は、どの定義にも書かれていないため、呼び出し位置を報告する。
                bool isOwn = token.MacroDefinitionSpan is not null && _isUserFile(callSite.Source.FilePath);

                foreach (ShaderSyntaxToken pasted in PasteChain(body, bindings, callSite, ref i))
                {
                    if (isOwn && pasted.IsFromMacroExpansion && pasted.Kind == ShaderSyntaxKind.IdentifierToken)
                    {
                        argumentSpans[result.Count] = callSite.Span;
                    }

                    result.Add(pasted);
                }

                continue;
            }

            if (token.Kind != ShaderSyntaxKind.IdentifierToken || !bindings.TryGetValue(token.Text, out ImmutableArray<ShaderSyntaxToken> argument))
            {
                result.Add(token);
                continue;
            }

            // 実引数は、このマクロを展開中にする前に展開する。展開を抑止するのは、自分自身を置き換えた結果の中だけである (C の規則)。
            if (!expandedArguments.TryGetValue(token.Text, out ImmutableArray<ShaderSyntaxToken> expanded))
            {
                expanded = ExpandList(argument, isOutermost: false);
                expandedArguments[token.Text] = expanded;
            }

            foreach (ShaderSyntaxToken written in expanded)
            {
                argumentSpans[result.Count] = written.MacroArgumentSpan ?? (IsWrittenInUserFile(written) ? written.Span : null);
                result.Add(written);
            }
        }

        return _split.IsDefault ? RelocateSubstituted(result.ToImmutable(), argumentSpans, callSite) : [];
    }

    private static Dictionary<string, ImmutableArray<ShaderSyntaxToken>> Bind(
        MacroDefinition macro,
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>> arguments,
        ShaderSyntaxToken callSite)
    {
        Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bindings = new(StringComparer.Ordinal);

        for (int i = 0; i < macro.Parameters.Length; i++)
        {
            bindings[macro.Parameters[i]] = i < arguments.Length ? arguments[i] : [];
        }

        if (macro.IsVariadic)
        {
            ImmutableArray<ShaderSyntaxToken>.Builder variadic = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

            for (int i = macro.Parameters.Length; i < arguments.Length; i++)
            {
                if (variadic.Count > 0)
                {
                    variadic.Add(new ShaderSyntaxToken(ShaderSyntaxKind.CommaToken, callSite.Source, callSite.Span, ",", isMissing: true));
                }

                variadic.AddRange(arguments[i]);
            }

            bindings[MacroDefinition.VariadicArgumentName] = variadic.ToImmutable();
        }

        return bindings;
    }

    /// <summary><c>a ## b ## c</c> のように連なる連結を、左から順につなぐ。</summary>
    /// <param name="body">マクロの本体。</param>
    /// <param name="bindings">仮引数の実引数。</param>
    /// <param name="callSite">呼び出し位置のトークン。</param>
    /// <param name="i">最初の被演算子の位置。処理した最後のトークンの位置に進める。</param>
    /// <returns>つないだトークン。</returns>
    private ImmutableArray<ShaderSyntaxToken> PasteChain(
        ImmutableArray<ShaderSyntaxToken> body,
        Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bindings,
        ShaderSyntaxToken callSite,
        ref int i)
    {
        ImmutableArray<ShaderSyntaxToken> pasted = ResolveOperand(body[i], bindings);

        while (i + 2 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.HashHashToken)
        {
            ImmutableArray<ShaderSyntaxToken> operand = ResolveOperand(body[i + 2], bindings);
            pasted = Paste(pasted, operand, callSite, PpNumberLength(operand));
            i += 2;

            // 数字に続けて書いた名前 (Name##1x の 1x) は、C のプリプロセッサでは 1 つのトークン (pp-number) である。
            // 字句解析は 1 と x に分けるので、続けて連結する。
            while (i + 1 < body.Length
                   && body[i].Kind == ShaderSyntaxKind.NumericLiteralToken
                   && body[i + 1].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken
                   && ReferenceEquals(body[i].Source, body[i + 1].Source)
                   && body[i].Span.End == body[i + 1].Span.Start
                   && !bindings.ContainsKey(body[i + 1].Text))
            {
                pasted = Paste(pasted, [body[i + 1]], callSite);
                i++;
            }
        }

        return pasted;
    }

    private static ImmutableArray<ShaderSyntaxToken> ResolveOperand(ShaderSyntaxToken token, Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bindings)
        => token.Kind == ShaderSyntaxKind.IdentifierToken && bindings.TryGetValue(token.Text, out ImmutableArray<ShaderSyntaxToken> replacement)
            ? replacement
            : [token];

    /// <summary>実引数の先頭が数字で始まる 1 つの字句 (C の pp-number。<c>1D</c> など) なら、その字句を成すトークンの数を返す。</summary>
    /// <remarks>字句解析は <c>1D</c> を <c>1</c> と <c>D</c> に分ける。空白を挟まずに続くものだけを同じ字句とみなす。</remarks>
    private static int PpNumberLength(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int length = 1;

        while (!tokens.IsEmpty
               && tokens[0].Kind == ShaderSyntaxKind.NumericLiteralToken
               && length < tokens.Length
               && tokens[length].FollowsWithoutSpace
               && tokens[length].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken)
        {
            length++;
        }

        return length;
    }

    /// <summary>2 つのトークン列をつなぐ。境目のトークンは 1 つの文字列にしてから字句解析し直す。</summary>
    /// <param name="left">左のトークン列。</param>
    /// <param name="right">右のトークン列。</param>
    /// <param name="callSite">呼び出し位置のトークン。</param>
    /// <param name="fuse">右の先頭から融合するトークンの数 (<see cref="PpNumberLength"/>)。</param>
    /// <returns>つないだトークン列。</returns>
    private ImmutableArray<ShaderSyntaxToken> Paste(
        ImmutableArray<ShaderSyntaxToken> left,
        ImmutableArray<ShaderSyntaxToken> right,
        ShaderSyntaxToken callSite,
        int fuse = 1)
    {
        if (left.IsEmpty || right.IsEmpty)
        {
            return left.IsEmpty ? right : left;
        }

        RequireSingleValue([left[^1], .. right.Take(fuse)]);

        ImmutableArray<ShaderSyntaxToken>.Builder result = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        result.AddRange(left.Take(left.Length - 1));

        string fused = left[^1].Text + string.Concat(right.Take(fuse).Select(t => t.Text));
        ImmutableArray<ShaderSyntaxToken> fusedTokens = [.. new ShaderLexer(SourceText.From(fused, "<トークン連結>")).Lex(out _).Where(t => t.Kind != ShaderSyntaxKind.EndOfFileToken)];

        if (_options.GlslRules && PasteError(left[^1], fused, fusedTokens.Length) is { } error)
        {
            Report(callSite, $"## の連結: {error}");
        }

        result.AddRange(fusedTokens.Select(t => t.RelocateToMacroCallSite(callSite.Source, callSite.Span)));
        result.AddRange(right.Skip(fuse));
        return result.ToImmutable();
    }

    /// <summary>GLSL の <c>##</c> の連結の誤り。名前と演算子の記号にだけ使用でき、演算子は 1 つの演算子にならなければならない (glslang の tokenPaste)。</summary>
    private static string? PasteError(ShaderSyntaxToken left, string fused, int fusedCount)
    {
        if (left.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            return fused.Length > 1024 ? "連結した字句が長すぎます (1024 文字まで)。" : null;
        }

        if (left.Text is not ("=" or "!" or "-" or "~" or "+" or "*" or "/" or "%" or "<" or ">" or "|" or "^" or "&" or ">>" or "<<" or "&&" or "||" or "^^"))
        {
            return $"'{left.Text}' には ## を使用できません。名前か演算子の記号にだけ使用できます。";
        }

        return fusedCount == 1 ? null : $"連結した '{fused}' は 1 つの演算子になりません。";
    }

    /// <summary>つなぐか文字列にするトークンの値が構成で変わるなら、値ごとに分ける。結果が別のトークンになるためである。</summary>
    private void RequireSingleValue(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        foreach (ShaderSyntaxToken token in tokens)
        {
            if (_split.IsDefault
                && (token.ConstantMacro ?? token.ValueSymbol) is { } name
                && _table.Lookup(name, _at) is { Length: > 1 } choices)
            {
                _split = choices;
            }
        }
    }

    /// <summary>実引数を展開した結果に、マクロの本体から出てきた閉じない関数形式マクロの呼び出しがあれば、そのマクロの名前を返す。</summary>
    /// <remarks>実引数にもとから書いてあるマクロの名前は見ない。後ろの括弧を展開で作るものは、glslang も呼び出しとみなさないためである。</remarks>
    private string? FindUnterminatedCall(ImmutableArray<ImmutableArray<ShaderSyntaxToken>> arguments)
    {
        foreach (ImmutableArray<ShaderSyntaxToken> argument in arguments)
        {
            HashSet<ShaderSyntaxToken> written = new(argument, ReferenceEqualityComparer.Instance);
            ImmutableArray<ShaderSyntaxToken> expanded = ExpandList(argument, isOutermost: false);

            // 本体に # を含むマクロは glslang が定義しないことがあるので、見ない。
            if (expanded.Any(t => t.Kind is ShaderSyntaxKind.HashToken or ShaderSyntaxKind.HashHashToken))
            {
                continue;
            }

            for (int i = 0; i + 1 < expanded.Length; i++)
            {
                if (expanded[i].Kind == ShaderSyntaxKind.IdentifierToken
                    && expanded[i + 1].Kind == ShaderSyntaxKind.OpenParenToken
                    && !written.Contains(expanded[i])
                    && _table.TryGetOnly(expanded[i].Text, _at, out MacroDefinition? callee)
                    && callee.IsFunctionLike
                    && !IsClosed(expanded, i + 1))
                {
                    return callee.Name;
                }
            }
        }

        return null;
    }

    private static bool IsClosed(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length; i++)
        {
            depth += DepthChange(tokens[i]);

            if (depth == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>マクロの本体が、0 以上で int に収まる接尾辞の無い整数のリテラル 1 つ (括弧で囲んでもよい) かを判定する。</summary>
    private static bool IsConstantLiteralBody(ImmutableArray<ShaderSyntaxToken> body, out long value)
    {
        value = 0;

        if (body is [{ Kind: ShaderSyntaxKind.OpenParenToken }, var inner, { Kind: ShaderSyntaxKind.CloseParenToken }])
        {
            body = [inner];
        }

        return body is [{ Kind: ShaderSyntaxKind.NumericLiteralToken } literal]
               && ShaderLiteral.GetDigits(literal).Length == literal.Text.Length
               && ShaderLiteral.TryGetInt64(literal, out value)
               && value is >= 0 and <= int.MaxValue;
    }

    /// <summary>置き換えた後のトークンを呼び出し位置へ移す。実引数のトークンには書かれた位置を残す。</summary>
    /// <remarks>構成ごとの木の比較は位置を鍵にするので、実引数も位置は呼び出し位置へ移し、書かれた位置を別に残す (<see cref="ShaderSyntaxToken.MacroArgumentSpan"/>)。</remarks>
    private ImmutableArray<ShaderSyntaxToken> RelocateSubstituted(
        ImmutableArray<ShaderSyntaxToken> tokens,
        Dictionary<int, TextSpan?> arguments,
        ShaderSyntaxToken callSite)
    {
        if (arguments.Count == 0 || !_isUserFile(callSite.Source.FilePath))
        {
            return RelocateTokens(tokens, callSite);
        }

        return
        [
            .. tokens.Select((token, i) => token.RelocateToMacroCallSite(
                callSite.Source, callSite.Span, keepDefinition: true, argumentSpan: arguments.GetValueOrDefault(i))),
        ];
    }

    /// <summary>トークンの位置を呼び出し位置へ移す。</summary>
    /// <remarks>利用者のファイルから呼び出した場合だけ、本体に書かれた位置も残す。ほかは報告に使用しない。</remarks>
    private ImmutableArray<ShaderSyntaxToken> RelocateTokens(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxToken callSite)
    {
        bool ownCallSite = _isUserFile(callSite.Source.FilePath);

        return [.. tokens.Select(t => t.RelocateToMacroCallSite(callSite.Source, callSite.Span, ownCallSite))];
    }

    /// <summary>設定で与えたマクロの本体を、呼び出し位置に書かれたトークンとして返す。</summary>
    private ImmutableArray<ShaderSyntaxToken> WriteAtCallSite(ImmutableArray<ShaderSyntaxToken> body, ShaderSyntaxToken callSite)
    {
        if (!_isUserFile(callSite.Source.FilePath))
        {
            return RelocateTokens(body, callSite);
        }

        TextSpan? written = callSite.MacroArgumentSpan ?? (callSite.IsFromMacroExpansion ? null : callSite.Span);

        return
        [
            .. body.Select(token => token.RelocateToMacroCallSite(callSite.Source, callSite.Span, argumentSpan: written))
                .Select(token => callSite is { MacroDefinitionSpan: { } span, MacroDefinitionSource: { } source } ? token.WithMacroDefinitionSpan(span, source) : token),
        ];
    }

    /// <summary>利用者のファイルに書かれたマクロの本体のトークンに、本体での位置を付けて返す。</summary>
    /// <remarks>定義は取り込みの展開結果として別のファイルの解析でも使用するので、定義には書き込まず、ここで保持する。</remarks>
    private ImmutableArray<ShaderSyntaxToken> MarkMacroBody(MacroDefinition macro)
    {
        if (!_markedBodies.TryGetValue(macro, out ImmutableArray<ShaderSyntaxToken> marked))
        {
            marked = macro.Body.Any(IsWrittenInUserFile)
                ? [.. macro.Body.Select(t => IsWrittenInUserFile(t) ? t.WithMacroDefinitionSpan(t.Span, t.Source) : t)]
                : macro.Body;

            _markedBodies[macro] = marked;
        }

        return marked;
    }

    private bool IsWrittenInUserFile(ShaderSyntaxToken token) => !token.IsFromMacroExpansion && _isUserFile(token.Source.FilePath);
}
