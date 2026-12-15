using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// マクロ展開。
/// </summary>
internal sealed partial class ShaderPreprocessor
{
    // --------------------------------------------------------------------
    // マクロ展開
    // --------------------------------------------------------------------

    /// <summary>
    /// 現在位置の識別子が、コンパイラが定義する <c>__LINE__</c> / <c>__FILE__</c> なら展開する。
    /// </summary>
    /// <param name="nameToken">識別子のトークン。</param>
    /// <returns>展開した場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// FXC も DXC も C のプリプロセッサと同じく定義する。展開しないと、宣言されていない名前 (CF0310) になる
    /// (Unreal の D3DCommon.ush の <c>UE_DEBUG_BREAK</c>)。
    /// </remarks>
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

    /// <summary>
    /// 識別子が、コンパイラが定義する <c>__LINE__</c> / <c>__FILE__</c> なら、展開した結果のトークンを作る。
    /// </summary>
    /// <param name="nameToken">識別子のトークン。</param>
    /// <returns>展開した結果。そうでなければ <see langword="null"/>。</returns>
    private ShaderSyntaxToken? CreatePredefinedMacroToken(ShaderSyntaxToken nameToken) => nameToken.Text switch
    {
        "__LINE__" => CreateNumericToken(nameToken, (nameToken.GetLocation()?.LineSpan.Start.Line ?? 0) + 1),
        "__FILE__" => CreateStringToken(nameToken.Source.FilePath ?? string.Empty, nameToken),
        _ => null,
    };

    /// <summary>代替のマクロの定義 (<see cref="PreprocessorOptions.FallbackMacros"/>)。初めて使用するときに読む。</summary>
    private Dictionary<string, MacroDefinition>? _fallbackMacros;

    /// <summary>代替のマクロの定義を、名前ごとに返す。</summary>
    /// <remarks><c>#define</c> の行だけを読む。ほかの行は無視する。</remarks>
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

    /// <summary>
    /// 現在位置の識別子がマクロなら展開する。
    /// </summary>
    /// <returns>展開した場合は <see langword="true"/>。</returns>
    private bool TryExpandMacro()
    {
        ShaderSyntaxToken nameToken = PeekToken()!;

        // 複製の中では、複製の条件の下で定義が 1 つに決まる書き分けたマクロを、その定義で展開する (DefinitionInCopy)。
        bool inCopy = DefinitionInCopy(nameToken.Text, out MacroDefinition? copied);
        MacroDefinition? macro;

        if (inCopy)
        {
            // 複製の条件の下では定義されていない。名前のまま残す。
            if (copied is null)
            {
                return false;
            }

            macro = copied;
        }
        else if (!_macros.TryGetValue(nameToken.Text, out macro))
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

        ImmutableArray<(SymbolCondition Condition, long Value)> constant = ConstantChoicesOf(macro);

        // 複製の条件で決まる定義で展開するなら、どの構成の展開としても正しい。並べ直しも、補えなかった使用の記録も要らない。
        if (!inCopy)
        {
            _constantExpansion = constant.IsDefault ? null : macro.Name;
            NoteMergedMacroUse(macro.Name);
            _constantExpansion = null;
        }

        if (!macro.IsFunctionLike)
        {
            TakeToken();

            // オブジェクト形式のマクロの本体の ## も連結する (C の規則。#define T image1D dest ## 1)。
            ImmutableArray<ShaderSyntaxToken> body = macro.Body.Any(t => t.Kind == ShaderSyntaxKind.HashHashToken)
                ? SubstituteMacroBody(macro, [], nameToken)
                : RelocateTokens(MarkMacroBody(macro), nameToken);
            PushExpansionSource(constant.IsDefault ? body : MarkConstant(body, macro.Name, constant), macro.Name);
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

    /// <summary>
    /// 複製の中か並べた分岐の中で展開する名前が、その条件の下で定義が 1 つに決まる書き分けたマクロで、その定義が今のマクロ表の定義と違うかを判定する。
    /// </summary>
    /// <param name="name">展開する名前。</param>
    /// <param name="definition">複製の条件の下の定義。定義されていなければ <see langword="null"/>。</param>
    /// <returns>違えば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 複製する単位に書かれたマクロは、複製ごとにその定義に差し替えてある (<c>CollectHoistableMacros</c>)。
    /// <c>##</c> でつないで作る名前は単位に書かれていないので、差し替えられず、マクロ表の定義 (既定の構成のもの) で展開していた。
    /// Unreal の Platform.ush は <c>#if PLATFORM_SUPPORTS_REAL_TYPES</c> の中で <c>DEFINE_SELECT(half)</c> と書き、本体が <c>TYPE##2</c> で <c>half2</c> を作る。
    /// その分岐の中では <c>half2</c> は定義されていない (16 ビットの型そのもの) が、<c>float2</c> に展開し、補えなかった使用として数えて
    /// PLATFORM_SUPPORTS_REAL_TYPES の値ごとの木を作っていた。
    /// </para>
    /// <para>複製の条件は、文の複製では <see cref="_hoistingCondition"/>、単位ごとの複製では作った <c>#if</c> の条件 (位置の条件に入る) である。</para>
    /// <para>
    /// <b>並べた分岐の中でも同じく展開する。</b> 文の複製を諦めた文 (TSRUpdateHistory.usf の、<c>DIM_16BIT_VALU</c> で書き換えた関数の中の
    /// <c>if (all(or(… &lt;= tsr_half(0.0).xx, …))) { … } else</c> / <c>#endif</c>) は、マクロ表の定義で展開していた。関数形式マクロの実引数の展開も同じである。
    /// 巻き上げで補うマクロのほか、並べた分岐で定義したマクロ (TSRRejectShading.usf では <c>half2</c> がこちらになる) も対象にする。
    /// </para>
    /// </remarks>
    private bool DefinitionInCopy(string name, out MacroDefinition? definition)
    {
        definition = null;

        if (_expandingCondition
            || !(_hoisting || _unitHoistingMacros.Count > 0 || IsInsideKeptBranch)
            || (_hoisting && _hoistingMacros.Contains(name))
            || IsUnitHoisting(name)
            || !(_hoistableMacros.Contains(name) || _mergedMacros.ContainsKey(name))
            || GetHoistableDefinitions(name, checkCallForm: false, within: _hoisting ? CurrentCondition.And(_hoistingCondition) : CurrentCondition) is not [var single]
            || IsSameDefinition(name, single.Definition, _macros.GetValueOrDefault(name)))
        {
            return false;
        }

        definition = single.Definition;
        return true;
    }

    /// <summary>
    /// 実引数を展開した結果に、マクロの本体から出てきた閉じない関数形式マクロの呼び出し (<c>b (</c> で終わるもの) があれば、そのマクロの名前を返す。
    /// 実引数にもとから書いてあるマクロの名前は見ない (後ろの括弧を展開で作るものは、glslang も呼び出しとみなさないため)。
    /// </summary>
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

    /// <summary>次に読めるトークンが開き括弧かどうかを判定する。</summary>
    /// <returns>開き括弧の場合は <see langword="true"/>。</returns>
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

    /// <summary>
    /// 関数形式マクロの実引数を読み取る。
    /// </summary>
    /// <param name="nameToken">マクロ名のトークン。診断の位置に使う。</param>
    /// <returns>引数ごとのトークン列。括弧が閉じられていない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 括弧の深さを数えながらカンマで区切る。
    /// 入れ子の括弧の中にあるカンマは区切りではない
    /// (<c>FOO(float2(1, 2))</c> の引数は 1 つである)。
    /// </remarks>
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

    /// <summary>
    /// FXC の規則なら、実引数の中のマクロを展開し、展開で出てきたカンマでも区切り直す (<see cref="ShaderLanguageOptions.ExpandsMacroArgumentsBeforeSplitting"/>)。
    /// </summary>
    /// <param name="arguments">展開する前のトークンで区切った実引数。</param>
    /// <returns>区切り直した実引数。C の規則なら、受け取ったまま返す。</returns>
    /// <remarks>
    /// <para>
    /// 括弧の中のカンマは、展開の前も後も区切りではない。展開する前に区切った実引数をそれぞれ展開し、その中の括弧の外のカンマで分ければ、
    /// 全体を展開してから区切るのと同じになる。
    /// </para>
    /// <para>
    /// 展開した実引数は、置き換えでもう 1 度展開する (<see cref="SubstituteMacroBody"/>)。展開済みのトークンにマクロの名前は残らないので、結果は変わらない。
    /// <c>#</c> と <c>##</c> の被演算子にも展開した実引数を使うことになり、FXC と同じになる (<c>STR(N)</c> は <c>"1"</c>)。
    /// </para>
    /// </remarks>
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

    /// <summary>
    /// マクロ本体の仮引数を実引数で置き換える。
    /// </summary>
    /// <param name="macro">展開するマクロ。</param>
    /// <param name="arguments">実引数。</param>
    /// <param name="callSite">呼び出し位置のトークン。</param>
    /// <returns>置換後のトークン列。</returns>
    /// <remarks>
    /// <c>#</c> (文字列化) と <c>##</c> (連結) に対応する。
    /// これらの演算子の対象となる引数は、マクロ展開せずにそのまま使う必要がある。
    /// </remarks>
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
                NotePastedValueSymbols(toStringize);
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

    /// <summary>
    /// 実引数のトークンが、利用者のファイルで書かれた位置を返す。
    /// </summary>
    /// <param name="token">実引数のトークン。</param>
    /// <returns>書かれた位置。書かれたとおりのトークンでなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 入れ子のマクロの実引数として渡ってきたものは、最初に書かれた位置を引き継ぐ。
    /// 実引数の中にあったマクロが作ったトークンは、書かれたとおりではないので付けない。
    /// </remarks>
    private TextSpan? WrittenArgumentSpan(ShaderSyntaxToken token)
        => token.MacroArgumentSpan
           ?? (IsWrittenInUserFile(token) ? token.Span : null);

    /// <summary>
    /// 置換後のトークン列を呼び出し位置へ移す。実引数のトークンには書かれた位置を残す。
    /// </summary>
    /// <param name="tokens">置換後のトークン列。</param>
    /// <param name="arguments">実引数として埋め込んだトークンの位置と、書かれた位置。</param>
    /// <param name="callSite">呼び出し位置のトークン。</param>
    /// <returns>位置を移したトークン列。</returns>
    /// <remarks>
    /// <para>
    /// <b>実引数は、利用者が呼び出し位置に書いたコードである</b> (<see cref="ShaderSyntaxToken.MacroArgumentSpan"/>)。
    /// 位置 (<see cref="ShaderSyntaxToken.Span"/>) は本体と同じく呼び出し位置へ移し、書かれた位置を別に残す。
    /// 構成ごとの木の突き合わせは位置を鍵にしているので、実引数だけを元の位置に残すと対応が崩れる。
    /// </para>
    /// <para>
    /// 書かれた位置は、呼び出しも利用者のファイルにある場合にだけ残す。
    /// <c>#</c> や <c>##</c> で作ったトークンは本体の側に数える。書かれたとおりのトークンではない。
    /// </para>
    /// </remarks>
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

    /// <summary>連結演算子の対象を、仮引数なら実引数に置き換えて返す。</summary>
    /// <param name="token">対象のトークン。</param>
    /// <param name="bindings">仮引数から実引数への対応。</param>
    /// <returns>置き換え後のトークン列。</returns>
    private static ImmutableArray<ShaderSyntaxToken> ResolveOperand(
        ShaderSyntaxToken token,
        Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bindings)
        => token.Kind == ShaderSyntaxKind.IdentifierToken
            && bindings.TryGetValue(token.Text, out ImmutableArray<ShaderSyntaxToken> replacement)
            ? replacement
            : [token];

    /// <summary>
    /// 実引数の先頭が数字で始まる 1 つの字句 (C の pp-number。<c>1D</c> など) なら、その字句を成すトークンの数を返す。
    /// </summary>
    /// <param name="tokens">実引数のトークン列。</param>
    /// <returns>先頭の字句のトークンの数。数字で始まらなければ 1。</returns>
    /// <remarks>
    /// 字句解析は <c>1D</c> を <c>1</c> と <c>D</c> に分ける。空白を挟まずに続く名前と数字は、同じ字句の続きである
    /// (<see cref="ShaderSyntaxToken.FollowsWithoutSpace"/>)。<c>image ## 1D</c> を <c>image1 D</c> にしないために使う。
    /// 空白を挟んだもの (<c>e1 D</c>) は別の字句なので、連結しない。
    /// </remarks>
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

    /// <summary>
    /// 2 つのトークン列を連結する。境界の 2 トークンは 1 つのトークンへ融合する。
    /// </summary>
    /// <param name="left">左側のトークン列。</param>
    /// <param name="right">右側のトークン列。</param>
    /// <param name="callSite">呼び出し位置のトークン。</param>
    /// <param name="fuse">右側の先頭から融合するトークンの数 (<see cref="PpNumberLength"/>)。</param>
    /// <returns>連結後のトークン列。</returns>
    /// <remarks>
    /// 融合結果を字句解析し直して種別を決める。
    /// <c>a ## b</c> が識別子 <c>ab</c> になるのはこの再解析による。
    /// </remarks>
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

        NotePastedValueSymbols([left[^1], .. right.Take(fuse)]);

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

    /// <summary>GLSL の ## の連結の誤り (glslang の tokenPaste)。</summary>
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

    /// <summary>
    /// <c>##</c> でつなぐか <c>#</c> で文字列にするトークンに、値の出どころ (<see cref="ShaderSyntaxToken.ValueSymbol"/>) が付いていれば、
    /// そのシンボルをコードで展開した名前として記録する (<see cref="PreprocessResult.CodeValueSymbols"/>)。
    /// </summary>
    /// <param name="tokens">つなぐか文字列にするトークン。</param>
    /// <remarks>
    /// 結果のトークン (<c>Foo0</c> と <c>Foo1</c>、<c>"0"</c> と <c>"1"</c>) は値によって変わるので、条件ごとの定数にはならない。値ごとの木を作る。
    /// </remarks>
    private void NotePastedValueSymbols(IEnumerable<ShaderSyntaxToken> tokens)
    {
        foreach (ShaderSyntaxToken token in tokens)
        {
            if (token.ValueSymbol is { } symbol)
            {
                _codeValueSymbols.Add(symbol);
                Record(recording => recording.PastedValueSymbols.Add(symbol));
            }

            // 条件ごとの定数のマクロも、つないだ結果は値によって別のトークンになる。そのマクロは条件ごとの定数として残さない (PreprocessResult.PastedConstantMacros)。
            if (token.ConstantMacro is { } macro)
            {
                _pastedConstantMacros.Add(macro);
                Record(recording => recording.PastedConstantMacros.Add(macro));
            }
        }
    }

    /// <summary>
    /// 条件ごとの定数のマクロなら、使用する位置の条件の下で成り立つ定義の条件と値の組を返す。
    /// </summary>
    /// <param name="macro">展開するマクロ。</param>
    /// <returns>定義の条件と値の組。条件ごとの定数のマクロとして残さない場合は既定値 (<c>default</c>)。</returns>
    /// <remarks>
    /// <para>
    /// <b>巻き上げで補えるかもしれない領域 (<c>#define</c> だけの領域) で定義した、どの定義も整数のリテラル 1 つのマクロを、使用する文を複製せずに残す。</b>
    /// Unreal の TemporalAA.usf は <c>TAA_PASS_CONFIG</c> などの値ごとの領域で <c>AA_SAMPLES</c> を 5・6・9 と定義し、
    /// 本体に <c>#if</c> を含む <c>for</c> 文の上限 (<c>i &lt; AA_SAMPLES</c>) で使用する。文ごとの複製ができず、補えなかった使用と数えて、
    /// パスの種類や品質の値ごとの木を作っていた。どの値も整数のリテラル 1 つなので、構文と型は値によらない。値を見る判定は意味解析が構成ごとに行う
    /// (値を持つシンボルの条件ごとの定数と同じ。<see cref="ShaderSyntaxToken.ValueSymbol"/>)。
    /// </para>
    /// <para>
    /// 並べた分岐で定義したマクロも同じく残す。Unreal の TSRCommon.ush は並べた分岐で <c>CONFIG_CHANNEL_COUNT</c> を 4・3 と定義する。
    /// 文を複製できない位置で使用すると、定義の条件のシンボルを並べ直し、値ごとの木を作っていた (NoteMergedMacroUse)。
    /// </para>
    /// <para>
    /// 定義の条件は、使用する位置の条件 (並べた分岐の条件と、複製の最中なら複製の条件) で絞る。どの定義も無い構成があれば残さない (名前のまま残る構成がある)。
    /// 値は 0 以上で int に収まり、接尾辞の無いものに限る (どの値も同じ種類のリテラルになる)。
    /// </para>
    /// </remarks>
    private ImmutableArray<(SymbolCondition Condition, long Value)> ConstantChoicesOf(MacroDefinition macro)
    {
        if (!_options.ConstantMacros
            || _expandingCondition
            || macro.IsFunctionLike
            || !(_hoistableMacros.Contains(macro.Name) || _mergedMacros.ContainsKey(macro.Name))
            || _options.ExcludedConstantMacros.Contains(macro.Name)
            || !IsConstantLiteralBody(macro.Body, out _))
        {
            return default;
        }

        SymbolCondition where = _hoisting ? CurrentCondition.And(_hoistingCondition) : CurrentCondition;

        if (GetHoistableDefinitions(macro.Name, checkCallForm: false, within: where, anyCount: true) is not { Count: >= 2 } definitions)
        {
            return default;
        }

        List<(SymbolCondition Condition, long Value)> choices = [];

        foreach ((SymbolCondition condition, MacroDefinition? definition) in definitions)
        {
            if (definition is null || definition.IsFunctionLike || !IsConstantLiteralBody(definition.Body, out long value))
            {
                return default;
            }

            choices.Add((condition, value));
        }

        return [.. choices];
    }

    /// <summary>マクロの本体が、0 以上で int に収まる接尾辞の無い整数のリテラル 1 つ (括弧で囲んでもよい) かを判定する。</summary>
    /// <param name="body">本体。</param>
    /// <param name="value">値。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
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

    /// <summary>展開したトークンのうち、整数のリテラルに条件ごとの定数のマクロの出どころを付ける。</summary>
    /// <param name="tokens">展開したトークン。</param>
    /// <param name="macro">マクロの名前。</param>
    /// <param name="choices">定義の条件と値の組。</param>
    /// <returns>付けたトークン。</returns>
    private static ImmutableArray<ShaderSyntaxToken> MarkConstant(
        ImmutableArray<ShaderSyntaxToken> tokens,
        string macro,
        ImmutableArray<(SymbolCondition Condition, long Value)> choices)
    {
        return [.. tokens.Select(t => t.Kind == ShaderSyntaxKind.NumericLiteralToken ? t.WithConstantChoices(macro, choices) : t)];
    }

    /// <summary>トークン列を文字列リテラルの中身へ変換する。</summary>
    /// <param name="tokens">変換するトークン列。</param>
    /// <returns>文字列化した結果。</returns>
    private static string Stringize(ImmutableArray<ShaderSyntaxToken> tokens)
        => string.Join(" ", tokens.Select(t => t.Text));

    /// <summary>#if / #elif の条件式を展開しているか。</summary>
    private bool _expandingCondition;

    /// <summary>
    /// 並べた (両方の分岐を残す) <c>#if</c> か、どの構成でも読み飛ばす分岐の中の条件の式を評価しているか。
    /// どちらも、展開した値を 1 つの構成の分岐を選ぶのに使用しない。
    /// </summary>
    private bool _evaluatingKeptCondition;

    /// <summary>
    /// トークン列をマクロ展開する。
    /// </summary>
    /// <param name="tokens">展開するトークン列。</param>
    /// <param name="depth">現在の再帰の深さ。</param>
    /// <returns>展開後のトークン列。</returns>
    /// <remarks>
    /// 条件式の評価とマクロ引数の展開に使う。主ループとは別経路であり、
    /// スタックへ積まずにその場で完結させる必要があるため独立した実装になっている。
    /// </remarks>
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

            // 複製の中と並べた分岐の中の実引数も、その条件の下で 1 つに決まる定義で展開する (DefinitionInCopy)。
            MacroDefinition? copied = null;
            bool inCopy = token.Kind == ShaderSyntaxKind.IdentifierToken && DefinitionInCopy(token.Text, out copied);
            MacroDefinition? macro = copied;

            if (token.Kind != ShaderSyntaxKind.IdentifierToken
                || (inCopy ? macro is null : !_macros.TryGetValue(token.Text, out macro))
                || IsMacroBeingExpanded(macro.Name))
            {
                result.Add(token);
                continue;
            }

            ImmutableArray<(SymbolCondition Condition, long Value)> constant = ConstantChoicesOf(macro);

            if (!inCopy)
            {
                _constantExpansion = constant.IsDefault ? null : macro.Name;
                NoteMergedMacroUse(macro.Name);
                _constantExpansion = null;
            }

            if (!macro.IsFunctionLike)
            {
                _sources.Add(new TokenSource([], IsFile: false, MacroName: macro.Name, IncludePath: null));
                result.AddRange(ExpandTokenList(constant.IsDefault ? macro.Body : MarkConstant(macro.Body, macro.Name, constant), depth + 1));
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

    /// <summary>
    /// <c>defined</c> とその被演算子を、展開せずにそのまま複写する。
    /// </summary>
    /// <param name="tokens">対象のトークン列。</param>
    /// <param name="index"><c>defined</c> の位置。</param>
    /// <param name="result">複写先。</param>
    /// <returns>複写し終えた最後のトークンの位置。</returns>
    /// <remarks>
    /// <c>defined X</c> と <c>defined ( X )</c> の 2 つの形に対応する。
    /// 形が崩れている場合は <c>defined</c> だけを複写して呼び出し元へ戻す。
    /// 誤った入力に対して読み進めすぎないためである。
    /// </remarks>
    private static int CopyDefinedOperand(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int index,
        ImmutableArray<ShaderSyntaxToken>.Builder result)
    {
        result.Add(tokens[index]);
        return CopyOperandAfter(tokens, index, result);
    }

    /// <summary>
    /// マクロの展開が <c>defined</c> で終わったなら、その後ろの被演算子を展開せずに複写する。
    /// </summary>
    /// <param name="tokens">対象のトークン列。</param>
    /// <param name="index">展開したマクロの呼び出しの最後のトークンの位置。</param>
    /// <param name="result">複写先。展開の結果を足した後のもの。</param>
    /// <returns>複写し終えた最後のトークンの位置。</returns>
    /// <remarks>
    /// <c>#define DEF defined</c> と <c>#if DEF MAC</c> の <c>MAC</c> は、展開すると <c>defined</c> の被演算子が消える。
    /// C では未定義の振る舞いだが、clang と glslang はどちらも <c>defined</c> の演算子として読む (glslang は誤りとしても伝える)。
    /// </remarks>
    private static int CopyOperandOfExpandedDefined(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int index,
        ImmutableArray<ShaderSyntaxToken>.Builder result)
        => result.Count > 0 && result[^1].Kind == ShaderSyntaxKind.IdentifierToken && result[^1].TextIs("defined")
            ? CopyOperandAfter(tokens, index, result)
            : index;

    /// <summary><c>defined</c> の被演算子 (<c>X</c> か <c>( X )</c>) を複写する。</summary>
    /// <param name="tokens">対象のトークン列。</param>
    /// <param name="index">被演算子の直前のトークンの位置。</param>
    /// <param name="result">複写先。</param>
    /// <returns>複写し終えた最後のトークンの位置。</returns>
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

    /// <summary>トークン列から関数形式マクロの実引数を読み取る。</summary>
    /// <param name="tokens">対象のトークン列。</param>
    /// <param name="index">開き括弧の次の位置。読み終えた位置を返す。</param>
    /// <returns>引数ごとのトークン列。括弧が閉じられていない場合は <see langword="null"/>。</returns>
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

    /// <summary>
    /// トークン列の位置情報を呼び出し位置へ移す。
    /// </summary>
    /// <param name="tokens">対象のトークン列。</param>
    /// <param name="callSite">呼び出し位置のトークン。</param>
    /// <returns>位置を移したトークン列。</returns>
    /// <remarks>
    /// <para>
    /// <b>診断は利用者がコードを書いた場所に出さなければならない。</b>
    /// マクロ定義の中を指しても、利用者はそこを直せないし直すべきでもない。
    /// そのため展開結果のトークンには、マクロを呼び出した位置を与える。
    /// </para>
    /// <para>
    /// ただし<b>利用者のファイルが書いたマクロ</b>なら、本体も利用者が直せる。
    /// 本体での位置を残しておき、報告に使えるようにする
    /// (<see cref="ShaderSyntaxToken.MacroDefinitionSpan"/>)。
    /// </para>
    /// </remarks>
    private ImmutableArray<ShaderSyntaxToken> RelocateTokens(
        ImmutableArray<ShaderSyntaxToken> tokens,
        ShaderSyntaxToken callSite)
    {
        // 呼び出しが利用者のファイルにある場合にだけ、本体の位置を残す。
        // Unity のヘッダの中で展開されたコードは、そもそも報告しない場所である。
        bool ownCallSite = IsUserFile(callSite.Source.FilePath);

        return [.. tokens.Select(t => t.RelocateToMacroCallSite(callSite.Source, callSite.Span, ownCallSite))];
    }

    /// <summary>
    /// マクロの本体のトークンに、本体での位置を付けたものを返す。
    /// </summary>
    /// <param name="macro">対象のマクロ。</param>
    /// <returns>位置を付けたトークン列。付ける必要が無ければ本体そのもの。</returns>
    /// <remarks>
    /// <para>
    /// 利用者のファイルが書いたマクロだけを対象にする。
    /// Unity や外部パッケージのヘッダの本体は利用者に直しようがない。
    /// </para>
    /// <para>
    /// <b>展開のたびに作り直さない。</b>
    /// 本体は変わらないので、1 度作れば足りる。
    /// Unity のヘッダはマクロを大量に展開するため、
    /// ここで毎回トークンを作り直すと展開の費用がそのまま増える。
    /// </para>
    /// <para>
    /// 覚えるのはこの展開器の中だけである。
    /// マクロ定義は取り込みの記録として使い回されるので、そこへ書き込むと
    /// 別のファイルを解析したときに、このファイルを指す位置が残る。
    /// </para>
    /// </remarks>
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
