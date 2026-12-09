using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

// マクロ展開。
internal sealed partial class ShaderPreprocessor
{
    // --------------------------------------------------------------------
    // マクロ展開
    // --------------------------------------------------------------------

    // 現在位置の識別子が、コンパイラが定義する __LINE__ / __FILE__ なら展開する。
    // nameToken は識別子のトークン。
    // 展開した場合は true。
    // FXC も DXC も C のプリプロセッサと同じく定義する。展開しないと、宣言されていない名前 (CF0310) になる(Unreal の D3DCommon.ush の UE_DEBUG_BREAK)。
    private bool TryExpandPredefinedMacro(ShaderSyntaxToken nameToken)
    {
        if (CreatePredefinedMacroToken(nameToken) is not { } replacement)
        {
            return false;
        }

        TakeToken();
        PushExpansionSource([replacement], nameToken.Text);
        return true;
    }

    // 識別子が、コンパイラが定義する __LINE__ / __FILE__ なら、展開した結果のトークンを作る。
    // nameToken は識別子のトークン。
    // 展開した結果。そうでなければ null。
    private ShaderSyntaxToken? CreatePredefinedMacroToken(ShaderSyntaxToken nameToken) => nameToken.Text switch
    {
        "__LINE__" => CreateNumericToken(nameToken, (nameToken.GetLocation()?.LineSpan.Start.Line ?? 0) + 1),
        "__FILE__" => CreateStringToken(nameToken.Source.FilePath ?? string.Empty, nameToken),
        _ => null,
    };

    // 代替のマクロの定義 (PreprocessorOptions.FallbackMacros)。初めて使用するときに読む。
    private Dictionary<string, MacroDefinition>? _fallbackMacros;

    // 代替のマクロの定義を、名前ごとに返す。
    // #define の行だけを読む。ほかの行は無視する。
    private Dictionary<string, MacroDefinition> FallbackMacros
    {
        get
        {
            if (_fallbackMacros is not null)
            {
                return _fallbackMacros;
            }

            _fallbackMacros = new Dictionary<string, MacroDefinition>(StringComparer.Ordinal);

            if (_options.FallbackMacros is not { } text)
            {
                return _fallbackMacros;
            }

            ImmutableArray<ShaderSyntaxToken> tokens = new ShaderLexer(text).Lex(out _);

            for (int i = 0; i + 2 < tokens.Length; i++)
            {
                if (tokens[i].Kind != ShaderSyntaxKind.HashToken
                    || !tokens[i].IsAtLineStart
                    || tokens[i + 1].Text != "define"
                    || tokens[i + 2].Kind != ShaderSyntaxKind.IdentifierToken)
                {
                    continue;
                }

                int end = i + 3;

                while (end < tokens.Length && !tokens[end].IsAtLineStart && tokens[end].Kind != ShaderSyntaxKind.EndOfFileToken)
                {
                    end++;
                }

                MacroDefinition definition = ParseMacroDefinition([.. tokens[(i + 2)..end]], report: false);
                _fallbackMacros[definition.Name] = definition;
                i = end - 1;
            }

            return _fallbackMacros;
        }
    }

    // 現在位置の識別子がマクロなら展開する。
    // 展開した場合は true。
    private bool TryExpandMacro()
    {
        ShaderSyntaxToken nameToken = PeekToken()!;

        if (!_macros.TryGetValue(nameToken.Text, out MacroDefinition? macro))
        {
            // ヘッダが並べた分岐で #undef した名前は、ほかの構成では定義されている。複製せずに名前のまま残す場合は並べ直す。
            if (_headerDefinitions.TryGetValue(nameToken.Text, out ConditionalDefinitions? undefined) && !undefined.Definitions.IsEmpty)
            {
                NoteMergedMacroUse(nameToken.Text);
            }

            // ヘッダを取り込めない環境のための代替の定義は、定義されていない名前にだけ使用する (PreprocessorOptions.FallbackMacros)。
            if (FallbackMacros.TryGetValue(nameToken.Text, out MacroDefinition? fallback))
            {
                macro = fallback;
            }
            else
            {
                return TryExpandPredefinedMacro(nameToken);
            }
        }

        if (IsMacroBeingExpanded(macro.Name))
        {
            return false;
        }

        NoteMergedMacroUse(macro.Name);

        if (!macro.IsFunctionLike)
        {
            TakeToken();

            // オブジェクト形式のマクロの本体の ## も連結する (C の規則。#define T image1D dest ## 1)。
            PushExpansionSource(
                macro.Body.Any(t => t.Kind == ShaderSyntaxKind.HashHashToken)
                    ? SubstituteMacroBody(macro, [], nameToken)
                    : RelocateTokens(MarkMacroBody(macro), nameToken),
                macro.Name);
            return true;
        }

        // 関数形式マクロは、直後に開き括弧が無ければ展開しない (C の規則)。
        // マクロ名を関数ポインタのように参照するコードを壊さないために必要である。
        if (!NextNonExhaustedTokenIsOpenParen())
        {
            return false;
        }

        TakeToken();
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>>? arguments = ReadMacroArguments(nameToken);

        if (arguments is null)
        {
            return true;
        }

        arguments = SplitExpandedArguments(arguments.Value);

        if (!macro.AcceptsArgumentCount(arguments.Value.Length))
        {
            Report(ShaderDescriptors.PreprocessorError, nameToken.GetLocation(),
                $"マクロ '{macro.Name}' の引数の個数が一致しません (期待 {macro.Parameters.Length} 個、実際 {arguments.Value.Length} 個)。");
            return true;
        }

        // GLSL (glslang) は、使わない仮引数の分も含めて実引数を先に展開し、その中で閉じない関数形式マクロの呼び出しを誤りにする
        // (「End of input in macro」)。
        if (_options.GlslRules && FindUnterminatedCall(arguments.Value) is { } unterminated)
        {
            Report(ShaderDescriptors.PreprocessorError, nameToken.GetLocation(),
                $"マクロ '{macro.Name}' の実引数を展開したマクロ '{unterminated}' の呼び出しの括弧が、実引数の中で閉じられていません。");
            return true;
        }

        ImmutableArray<ShaderSyntaxToken> substituted = SubstituteMacroBody(macro, arguments.Value, nameToken);
        PushExpansionSource(substituted, macro.Name);
        return true;
    }

    // 実引数を展開した結果に、マクロの本体から出てきた閉じない関数形式マクロの呼び出し (b ( で終わるもの) があれば、そのマクロの名前を返す。
    // 実引数にもとから書いてあるマクロの名前は見ない (後ろの括弧を展開で作るものは、glslang も呼び出しとみなさないため)。
    private string? FindUnterminatedCall(ImmutableArray<ImmutableArray<ShaderSyntaxToken>> arguments)
    {
        foreach (ImmutableArray<ShaderSyntaxToken> argument in arguments)
        {
            if (!argument.Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken && _macros.ContainsKey(t.Text)))
            {
                continue;
            }

            HashSet<ShaderSyntaxToken> written = new(argument, ReferenceEqualityComparer.Instance);
            ImmutableArray<ShaderSyntaxToken> expanded = ExpandTokenList(argument, depth: 0);

            // 本体に # を含むマクロは glslang が定義しないことがあるので、見ない。
            if (expanded.Any(t => t.Kind is ShaderSyntaxKind.HashToken or ShaderSyntaxKind.HashHashToken))
            {
                continue;
            }

            for (int i = 0; i + 1 < expanded.Length; i++)
            {
                if (expanded[i].Kind != ShaderSyntaxKind.IdentifierToken || written.Contains(expanded[i])
                    || !_macros.TryGetValue(expanded[i].Text, out MacroDefinition? callee) || !callee.IsFunctionLike
                    || expanded[i + 1].Kind != ShaderSyntaxKind.OpenParenToken)
                {
                    continue;
                }

                int depth = 0;
                bool closed = false;

                for (int j = i + 1; j < expanded.Length && !closed; j++)
                {
                    depth += expanded[j].Kind switch
                    {
                        ShaderSyntaxKind.OpenParenToken => 1,
                        ShaderSyntaxKind.CloseParenToken => -1,
                        _ => 0,
                    };
                    closed = depth == 0;
                }

                if (!closed)
                {
                    return callee.Name;
                }
            }
        }

        return null;
    }

    // 次に読めるトークンが開き括弧かどうかを判定する。
    // 開き括弧の場合は true。
    private bool NextNonExhaustedTokenIsOpenParen()
    {
        // 現在のトークン (マクロ名) の 1 つ先を、ソース境界をまたいで探す。
        for (int sourceIndex = _sources.Count - 1; sourceIndex >= 0; sourceIndex--)
        {
            TokenSource source = _sources[sourceIndex];
            int start = sourceIndex == _sources.Count - 1 ? source.Index + 1 : source.Index;

            if (start < source.Tokens.Length)
            {
                return source.Tokens[start].Kind == ShaderSyntaxKind.OpenParenToken;
            }
        }

        return false;
    }

    // 関数形式マクロの実引数を読み取る。
    // nameToken はマクロ名のトークン。診断の位置に使う。
    // 引数ごとのトークン列。括弧が閉じられていない場合は null。
    // 括弧の深さを数えながらカンマで区切る。入れ子の括弧の中にあるカンマは区切りではない(FOO(float2(1, 2)) の引数は 1 つである)。
    private ImmutableArray<ImmutableArray<ShaderSyntaxToken>>? ReadMacroArguments(ShaderSyntaxToken nameToken)
    {
        // 開き括弧を消費する。
        TakeToken();

        ImmutableArray<ImmutableArray<ShaderSyntaxToken>>.Builder arguments =
            ImmutableArray.CreateBuilder<ImmutableArray<ShaderSyntaxToken>>();
        ImmutableArray<ShaderSyntaxToken>.Builder current = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        int depth = 0;

        while (true)
        {
            ShaderSyntaxToken? token = PeekToken();

            if (token is null)
            {
                Report(ShaderDescriptors.PreprocessorError, nameToken.GetLocation(),
                    $"マクロ '{nameToken.Text}' の引数の括弧が閉じられていません。");
                return null;
            }

            if (token.Kind == ShaderSyntaxKind.CloseParenToken && depth == 0)
            {
                TakeToken();

                if (current.Count > 0 || arguments.Count > 0)
                {
                    arguments.Add(current.ToImmutable());
                }

                return arguments.ToImmutable();
            }

            if (token.Kind == ShaderSyntaxKind.CommaToken && depth == 0)
            {
                TakeToken();
                arguments.Add(current.ToImmutable());
                current.Clear();
                continue;
            }

            if (token.Kind is ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (token.Kind is ShaderSyntaxKind.CloseParenToken)
            {
                depth--;
            }

            current.Add(TakeToken());
        }
    }

    // FXC の規則なら、実引数の中のマクロを展開し、展開で出てきたカンマでも区切り直す (ShaderLanguageOptions.ExpandsMacroArgumentsBeforeSplitting)。
    // arguments は展開する前のトークンで区切った実引数。
    // 区切り直した実引数。C の規則なら、受け取ったまま返す。
    // 括弧の中のカンマは、展開の前も後も区切りではない。展開する前に区切った実引数をそれぞれ展開し、その中の括弧の外のカンマで分ければ、全体を展開してから区切るのと同じになる。
    // 展開した実引数は、置き換えでもう 1 度展開する (SubstituteMacroBody)。展開済みのトークンにマクロの名前は残らないので、結果は変わらない。
    // # と ## の被演算子にも展開した実引数を使うことになり、FXC と同じになる (STR(N) は "1")。
    private ImmutableArray<ImmutableArray<ShaderSyntaxToken>> SplitExpandedArguments(ImmutableArray<ImmutableArray<ShaderSyntaxToken>> arguments)
    {
        if (_options.Language?.ExpandsMacroArgumentsBeforeSplitting != true
            || !arguments.Any(argument => argument.Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken && (_macros.ContainsKey(t.Text) || FallbackMacros.ContainsKey(t.Text)))))
        {
            return arguments;
        }

        ImmutableArray<ImmutableArray<ShaderSyntaxToken>>.Builder split = ImmutableArray.CreateBuilder<ImmutableArray<ShaderSyntaxToken>>();

        foreach (ImmutableArray<ShaderSyntaxToken> argument in arguments)
        {
            ImmutableArray<ShaderSyntaxToken> expanded = ExpandTokenList(argument, depth: 0);
            ImmutableArray<ShaderSyntaxToken>.Builder current = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
            int depth = 0;

            foreach (ShaderSyntaxToken token in expanded)
            {
                if (token.Kind == ShaderSyntaxKind.CommaToken && depth == 0)
                {
                    split.Add(current.ToImmutable());
                    current.Clear();
                    continue;
                }

                depth += token.Kind switch
                {
                    ShaderSyntaxKind.OpenParenToken => 1,
                    ShaderSyntaxKind.CloseParenToken => -1,
                    _ => 0,
                };

                current.Add(token);
            }

            split.Add(current.ToImmutable());
        }

        return split.ToImmutable();
    }

    // マクロ本体の仮引数を実引数で置き換える。
    // macro は展開するマクロ。
    // callSite は呼び出し位置のトークン。
    // 置換後のトークン列。
    // # (文字列化) と ## (連結) に対応する。これらの演算子の対象となる引数は、マクロ展開せずにそのまま使う必要がある。
    private ImmutableArray<ShaderSyntaxToken> SubstituteMacroBody(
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
                    variadic.Add(CreateSyntheticToken(ShaderSyntaxKind.CommaToken, ",", callSite));
                }

                variadic.AddRange(arguments[i]);
            }

            bindings[MacroDefinition.VariadicArgumentName] = variadic.ToImmutable();
        }

        ImmutableArray<ShaderSyntaxToken>.Builder result = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        // 実引数として埋め込んだトークンの位置と、解析しているファイルで書かれた位置 (RelocateSubstituted)。
        Dictionary<int, TextSpan?> argumentSpans = [];

        // 本体での位置を付けた形を使う。実引数として埋め込むトークンには付かない。
        ImmutableArray<ShaderSyntaxToken> body = MarkMacroBody(macro);

        for (int i = 0; i < body.Length; i++)
        {
            ShaderSyntaxToken token = body[i];

            // # による文字列化
            if (token.Kind == ShaderSyntaxKind.HashToken
                && i + 1 < body.Length
                && body[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                && bindings.TryGetValue(body[i + 1].Text, out ImmutableArray<ShaderSyntaxToken> toStringize))
            {
                result.Add(CreateStringToken(Stringize(toStringize), callSite));
                i++;
                continue;
            }

            // ## による連結。
            //
            // a ## b ## c のように連結が連なる場合は、左から順に畳み込む。
            // 1 回分だけ処理して抜けると、2 つ目の ## が演算子のまま出力へ漏れ、
            // 展開結果が構文として成立しなくなる。
            // Unity の Common.hlsl には
            // #define FRAMEBUFFER_INPUT_FLOAT(idx) ... float4 _UnityFBInput##idx##_TexelSize
            // のように連鎖する定義が実在する。
            if (i + 2 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.HashHashToken)
            {
                ImmutableArray<ShaderSyntaxToken> pasted = ResolveOperand(token, bindings);

                while (i + 2 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.HashHashToken)
                {
                    ImmutableArray<ShaderSyntaxToken> operand = ResolveOperand(body[i + 2], bindings);
                    pasted = Paste(pasted, operand, callSite, PpNumberLength(operand));
                    i += 2;

                    // 数字に続けて書いた名前 (Name##1x の 1x) は、C のプリプロセッサでは 1 つのトークン (pp-number) である。
                    // 字句解析は 1 と x に分けるので、続けて連結する。分けたままだと DstBuffer1 x になる (Unreal の ByteBuffer.usf)。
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

                result.AddRange(pasted);
                continue;
            }

            if (token.Kind == ShaderSyntaxKind.IdentifierToken
                && bindings.TryGetValue(token.Text, out ImmutableArray<ShaderSyntaxToken> replacement))
            {
                // 引数は展開してから埋め込む (C の規則)。
                foreach (ShaderSyntaxToken argument in ExpandTokenList(replacement, depth: 0))
                {
                    argumentSpans[result.Count] = WrittenArgumentSpan(argument);
                    result.Add(argument);
                }

                continue;
            }

            result.Add(token);
        }

        return RelocateSubstituted(result.ToImmutable(), argumentSpans, callSite);
    }

    // 実引数のトークンが、利用者のファイルで書かれた位置を返す。
    // token は実引数のトークン。
    // 書かれた位置。書かれたとおりのトークンでなければ null。
    // 入れ子のマクロの実引数として渡ってきたものは、最初に書かれた位置を引き継ぐ。実引数の中にあったマクロが作ったトークンは、書かれたとおりではないので付けない。
    private TextSpan? WrittenArgumentSpan(ShaderSyntaxToken token)
        => token.MacroArgumentSpan
           ?? (IsWrittenInUserFile(token) ? token.Span : null);

    // 置換後のトークン列を呼び出し位置へ移す。実引数のトークンには書かれた位置を残す。
    // tokens は置換後のトークン列。
    // arguments は実引数として埋め込んだトークンの位置と、書かれた位置。
    // callSite は呼び出し位置のトークン。
    // 位置を移したトークン列。
    // 実引数は、利用者が呼び出し位置に書いたコードである (ShaderSyntaxToken.MacroArgumentSpan)。
    // 位置 (ShaderSyntaxToken.Span) は本体と同じく呼び出し位置へ移し、書かれた位置を別に残す。構成ごとの木の突き合わせは位置を鍵にしているので、実引数だけを元の位置に残すと対応が崩れる。
    // 書かれた位置は、呼び出しも利用者のファイルにある場合にだけ残す。# や ## で作ったトークンは本体の側に数える。書かれたとおりのトークンではない。
    private ImmutableArray<ShaderSyntaxToken> RelocateSubstituted(
        ImmutableArray<ShaderSyntaxToken> tokens,
        Dictionary<int, TextSpan?> arguments,
        ShaderSyntaxToken callSite)
    {
        bool ownCallSite = IsUserFile(callSite.Source.FilePath);

        if (arguments.Count == 0 || !ownCallSite)
        {
            return RelocateTokens(tokens, callSite);
        }

        ImmutableArray<ShaderSyntaxToken>.Builder relocated = ImmutableArray.CreateBuilder<ShaderSyntaxToken>(tokens.Length);

        for (int i = 0; i < tokens.Length; i++)
        {
            relocated.Add(tokens[i].RelocateToMacroCallSite(
                callSite.Source,
                callSite.Span,
                keepDefinition: true,
                argumentSpan: arguments.TryGetValue(i, out TextSpan? written) ? written : null));
        }

        return relocated.MoveToImmutable();
    }

    // 連結演算子の対象を、仮引数なら実引数に置き換えて返す。
    // bindings は仮引数から実引数への対応。
    // 置き換え後のトークン列。
    private static ImmutableArray<ShaderSyntaxToken> ResolveOperand(
        ShaderSyntaxToken token,
        Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bindings)
        => token.Kind == ShaderSyntaxKind.IdentifierToken
            && bindings.TryGetValue(token.Text, out ImmutableArray<ShaderSyntaxToken> replacement)
            ? replacement
            : [token];

    // 実引数の先頭が数字で始まる 1 つの字句 (C の pp-number。1D など) なら、その字句を成すトークンの数を返す。
    // tokens は実引数のトークン列。
    // 先頭の字句のトークンの数。数字で始まらなければ 1。
    // 字句解析は 1D を 1 と D に分ける。空白を挟まずに続く名前と数字は、同じ字句の続きである(ShaderSyntaxToken.FollowsWithoutSpace)。
    // image ## 1D を image1 D にしないために使う。空白を挟んだもの (e1 D) は別の字句なので、連結しない。
    private static int PpNumberLength(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        if (tokens.IsEmpty || tokens[0].Kind != ShaderSyntaxKind.NumericLiteralToken)
        {
            return 1;
        }

        int length = 1;

        while (length < tokens.Length
               && tokens[length].FollowsWithoutSpace
               && tokens[length].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken)
        {
            length++;
        }

        return length;
    }

    // 2 つのトークン列を連結する。境界の 2 トークンは 1 つのトークンへ融合する。
    // left は左側のトークン列。
    // right は右側のトークン列。
    // callSite は呼び出し位置のトークン。
    // fuse は右側の先頭から融合するトークンの数 (PpNumberLength)。
    // 連結後のトークン列。
    // 融合結果を字句解析し直して種別を決める。a ## b が識別子 ab になるのはこの再解析による。
    private ImmutableArray<ShaderSyntaxToken> Paste(
        ImmutableArray<ShaderSyntaxToken> left,
        ImmutableArray<ShaderSyntaxToken> right,
        ShaderSyntaxToken callSite,
        int fuse = 1)
    {
        if (left.IsEmpty)
        {
            return right;
        }

        if (right.IsEmpty)
        {
            return left;
        }

        ImmutableArray<ShaderSyntaxToken>.Builder result = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        result.AddRange(left.Take(left.Length - 1));

        string fused = left[^1].Text + string.Concat(right.Take(fuse).Select(t => t.Text));
        SourceText fusedText = SourceText.From(fused, "<トークン連結>");
        ShaderLexer lexer = new(fusedText);
        ImmutableArray<ShaderSyntaxToken> fusedTokens = lexer.Lex(out _);

        // GLSL (glslang) は、名前と演算子の記号にしか ## を使えず、演算子は 1 つの演算子にならなければならない。長さは 1024 文字まで。
        if (_options.GlslRules && PasteError(left[^1], fused, fusedTokens.Count(t => t.Kind != ShaderSyntaxKind.EndOfFileToken)) is { } error)
        {
            Report(ShaderDescriptors.PreprocessorError, callSite.GetLocation(), $"## の連結: {error}");
        }

        foreach (ShaderSyntaxToken token in fusedTokens)
        {
            if (token.Kind != ShaderSyntaxKind.EndOfFileToken)
            {
                result.Add(token.RelocateToMacroCallSite(callSite.Source, callSite.Span));

            }
        }

        result.AddRange(right.Skip(fuse));
        return result.ToImmutable();
    }

    // GLSL の ## の連結の誤り (glslang の tokenPaste)。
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

    // トークン列を文字列リテラルの中身へ変換する。
    // tokens は変換するトークン列。
    // 文字列化した結果。
    private static string Stringize(ImmutableArray<ShaderSyntaxToken> tokens)
        => string.Join(" ", tokens.Select(t => t.Text));

    // #if / #elif の条件式を展開しているか。
    private bool _expandingCondition;

    // 並べた (両方の分岐を残す) #if か、どの構成でも読み飛ばす分岐の中の条件の式を評価しているか。どちらも、展開した値を 1 つの構成の分岐を選ぶのに使用しない。
    private bool _evaluatingKeptCondition;

    // トークン列をマクロ展開する。
    // tokens は展開するトークン列。
    // depth は現在の再帰の深さ。
    // 展開後のトークン列。
    // 条件式の評価とマクロ引数の展開に使う。主ループとは別経路であり、スタックへ積まずにその場で完結させる必要があるため独立した実装になっている。
    private ImmutableArray<ShaderSyntaxToken> ExpandTokenList(ImmutableArray<ShaderSyntaxToken> tokens, int depth)
    {
        if (depth >= _options.MaxExpansionDepth)
        {
            return tokens;
        }

        ImmutableArray<ShaderSyntaxToken>.Builder result = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        for (int i = 0; i < tokens.Length; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            // defined の被演算子は展開してはならない。
            // 展開してしまうと defined(SHADER_API_D3D11) が defined(1) になり、
            // 「定義されているか」という判定そのものが成り立たなくなる。
            // マクロの本体に defined を含む書き方は Unity が実際に使っている
            // (#define FORCE_SHADOW_SCALAR_READ !defined(...) && ... など)。
            if (token.Kind == ShaderSyntaxKind.IdentifierToken && token.TextIs("defined"))
            {
                i = CopyDefinedOperand(tokens, i, result);
                continue;
            }

            // Slang の #if __has_feature(hlsl_vk_buffer_pointer)。機能があれば 1、無ければ 0。
            if (token.Kind == ShaderSyntaxKind.IdentifierToken
                && token.TextIs("__has_feature")
                && i + 3 < tokens.Length
                && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken
                && tokens[i + 2].Kind == ShaderSyntaxKind.IdentifierToken
                && tokens[i + 3].Kind == ShaderSyntaxKind.CloseParenToken
                && _options.Language?.HasFeature(tokens[i + 2].Text) is bool present)
            {
                result.Add(CreateNumericToken(token, present ? 1 : 0));
                i += 3;
                continue;
            }

            // #if __LINE__ のように、条件式にもコンパイラが定義するマクロを書ける。
            if (token.Kind == ShaderSyntaxKind.IdentifierToken
                && !_macros.ContainsKey(token.Text)
                && CreatePredefinedMacroToken(token) is { } predefined)
            {
                result.Add(predefined);
                continue;
            }

            if (token.Kind != ShaderSyntaxKind.IdentifierToken
                || !_macros.TryGetValue(token.Text, out MacroDefinition? macro)
                || IsMacroBeingExpanded(macro.Name))
            {
                result.Add(token);
                continue;
            }

            NoteMergedMacroUse(macro.Name);

            if (!macro.IsFunctionLike)
            {
                _sources.Add(new TokenSource([], IsFile: false, MacroName: macro.Name, IncludePath: null));
                result.AddRange(ExpandTokenList(macro.Body, depth + 1));
                _sources.RemoveAt(_sources.Count - 1);

                // GLSL (glslang) は、マクロの展開で出てきた defined を条件式の誤りにする (値は求める)。
                if (_options.GlslRules && _expandingCondition && result.Count > 0 && result[^1].Kind == ShaderSyntaxKind.IdentifierToken && result[^1].TextIs("defined"))
                {
                    Report(ShaderDescriptors.PreprocessorError, token.GetLocation(), $"マクロ '{macro.Name}' の展開で出てきた defined は、条件式に使用できません。");
                }

                i = CopyOperandOfExpandedDefined(tokens, i, result);
                continue;
            }

            if (i + 1 >= tokens.Length || tokens[i + 1].Kind != ShaderSyntaxKind.OpenParenToken)
            {
                // GLSL (glslang) は、条件式の実引数の無い関数形式マクロを求められない式にする。
                if (_options.GlslRules && _expandingCondition && depth == 0)
                {
                    Report(ShaderDescriptors.PreprocessorError, token.GetLocation(), $"条件式の関数形式マクロ '{macro.Name}' に実引数の括弧がありません。");
                }

                result.Add(token);
                continue;
            }

            int index = i + 2;
            ImmutableArray<ImmutableArray<ShaderSyntaxToken>>? arguments =
                ReadArgumentsFromList(tokens, ref index);

            if (arguments is not null)
            {
                arguments = SplitExpandedArguments(arguments.Value);
            }

            if (arguments is null || !macro.AcceptsArgumentCount(arguments.Value.Length))
            {
                result.Add(token);
                continue;
            }

            // 実引数の展開は、このマクロを「展開中」として記録する前に行う。
            //
            // 記録してから実引数を展開すると、実引数の中に同じマクロの呼び出しがある場合に
            // それが再帰とみなされて展開されなくなる。
            // C の規則では、マクロ名が展開を抑止されるのは自分自身の置換結果の中だけで、
            // 実引数の中は対象外である。実引数は置換より前に展開されるため、
            // その時点で外側のマクロの展開はまだ始まっていない。
            //
            // Unity の HDRP には
            // CALL_MERGE_NAME(CALL_MERGE_NAME(sampler, name), 0)
            // という入れ子の呼び出しが実在し、これを扱えないと
            // 連結が成立せず該当のヘッダ以降が丸ごと解析できなくなる。
            ImmutableArray<ShaderSyntaxToken> substituted = SubstituteMacroBody(macro, arguments.Value, token);

            _sources.Add(new TokenSource([], IsFile: false, MacroName: macro.Name, IncludePath: null));
            result.AddRange(ExpandTokenList(substituted, depth + 1));
            _sources.RemoveAt(_sources.Count - 1);

            i = CopyOperandOfExpandedDefined(tokens, index - 1, result);
        }

        return result.ToImmutable();
    }

    // defined とその被演算子を、展開せずにそのまま複写する。
    // index はdefined の位置。
    // result は複写先。
    // 複写し終えた最後のトークンの位置。
    // defined X と defined ( X ) の 2 つの形に対応する。形が崩れている場合は defined だけを複写して呼び出し元へ戻す。誤った入力に対して読み進めすぎないためである。
    private static int CopyDefinedOperand(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int index,
        ImmutableArray<ShaderSyntaxToken>.Builder result)
    {
        result.Add(tokens[index]);
        return CopyOperandAfter(tokens, index, result);
    }

    // マクロの展開が defined で終わったなら、その後ろの被演算子を展開せずに複写する。
    // index は展開したマクロの呼び出しの最後のトークンの位置。
    // result は複写先。展開の結果を足した後のもの。
    // 複写し終えた最後のトークンの位置。
    // #define DEF defined と #if DEF MAC の MAC は、展開すると defined の被演算子が消える。
    // C では未定義の振る舞いだが、clang と glslang はどちらも defined の演算子として読む (glslang は誤りとしても伝える)。
    private static int CopyOperandOfExpandedDefined(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int index,
        ImmutableArray<ShaderSyntaxToken>.Builder result)
        => result.Count > 0 && result[^1].Kind == ShaderSyntaxKind.IdentifierToken && result[^1].TextIs("defined")
            ? CopyOperandAfter(tokens, index, result)
            : index;

    // defined の被演算子 (X か ( X )) を複写する。
    // index は被演算子の直前のトークンの位置。
    // result は複写先。
    // 複写し終えた最後のトークンの位置。
    private static int CopyOperandAfter(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int index,
        ImmutableArray<ShaderSyntaxToken>.Builder result)
    {
        int next = index + 1;

        if (next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.OpenParenToken)
        {
            result.Add(tokens[next]);
            next++;

            if (next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                result.Add(tokens[next]);
                next++;

                if (next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.CloseParenToken)
                {
                    result.Add(tokens[next]);
                    return next;
                }
            }

            return next - 1;
        }

        if (next < tokens.Length && tokens[next].Kind == ShaderSyntaxKind.IdentifierToken)
        {
            result.Add(tokens[next]);
            return next;
        }

        return index;
    }

    // トークン列から関数形式マクロの実引数を読み取る。
    // index は開き括弧の次の位置。読み終えた位置を返す。
    // 引数ごとのトークン列。括弧が閉じられていない場合は null。
    private static ImmutableArray<ImmutableArray<ShaderSyntaxToken>>? ReadArgumentsFromList(
        ImmutableArray<ShaderSyntaxToken> tokens,
        ref int index)
    {
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>>.Builder arguments =
            ImmutableArray.CreateBuilder<ImmutableArray<ShaderSyntaxToken>>();
        ImmutableArray<ShaderSyntaxToken>.Builder current = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        int depth = 0;

        while (index < tokens.Length)
        {
            ShaderSyntaxToken token = tokens[index];

            if (token.Kind == ShaderSyntaxKind.CloseParenToken && depth == 0)
            {
                index++;

                if (current.Count > 0 || arguments.Count > 0)
                {
                    arguments.Add(current.ToImmutable());
                }

                return arguments.ToImmutable();
            }

            if (token.Kind == ShaderSyntaxKind.CommaToken && depth == 0)
            {
                arguments.Add(current.ToImmutable());
                current.Clear();
                index++;
                continue;
            }

            if (token.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (token.Kind == ShaderSyntaxKind.CloseParenToken)
            {
                depth--;
            }

            current.Add(token);
            index++;
        }

        return null;
    }

    // トークン列の位置情報を呼び出し位置へ移す。
    // callSite は呼び出し位置のトークン。
    // 位置を移したトークン列。
    // 診断は利用者がコードを書いた場所に出さなければならない。マクロ定義の中を指しても、利用者はそこを直せないし直すべきでもない。そのため展開結果のトークンには、マクロを呼び出した位置を与える。
    // ただし利用者のファイルが書いたマクロなら、本体も利用者が直せる。本体での位置を残しておき、報告に使えるようにする(ShaderSyntaxToken.MacroDefinitionSpan)。
    private ImmutableArray<ShaderSyntaxToken> RelocateTokens(
        ImmutableArray<ShaderSyntaxToken> tokens,
        ShaderSyntaxToken callSite)
    {
        // 呼び出しが利用者のファイルにある場合にだけ、本体の位置を残す。
        // Unity のヘッダの中で展開されたコードは、そもそも報告しない場所である。
        bool ownCallSite = IsUserFile(callSite.Source.FilePath);

        return [.. tokens.Select(t => t.RelocateToMacroCallSite(callSite.Source, callSite.Span, ownCallSite))];
    }

    // マクロの本体のトークンに、本体での位置を付けたものを返す。
    // macro は対象のマクロ。
    // 位置を付けたトークン列。付ける必要が無ければ本体そのもの。
    // 利用者のファイルが書いたマクロだけを対象にする。Unity や外部パッケージのヘッダの本体は利用者に直しようがない。
    // 展開のたびに作り直さない。本体は変わらないので、1 度作れば足りる。Unity のヘッダはマクロを大量に展開するため、ここで毎回トークンを作り直すと展開の費用がそのまま増える。
    // 覚えるのはこの展開器の中だけである。マクロ定義は取り込みの記録として使い回されるので、そこへ書き込むと別のファイルを解析したときに、このファイルを指す位置が残る。
    private ImmutableArray<ShaderSyntaxToken> MarkMacroBody(MacroDefinition macro)
    {
        if (_markedBodies.TryGetValue(macro, out ImmutableArray<ShaderSyntaxToken> marked))
        {
            return marked;
        }

        marked = macro.Body.Any(IsWrittenInUserFile)
            ? [.. macro.Body.Select(t => IsWrittenInUserFile(t) ? t.WithMacroDefinitionSpan(t.Span, t.Source) : t)]
            : macro.Body;

        _markedBodies[macro] = marked;
        return marked;
    }
}
