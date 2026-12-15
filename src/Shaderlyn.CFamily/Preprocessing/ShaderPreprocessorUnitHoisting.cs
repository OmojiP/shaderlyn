using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// 条件で中身が変わるマクロを使用する単位が指令を含むなら、単位ごと定義の数だけ複製し、定義の条件で分かれる <c>#if</c> として並べる。
/// </summary>
/// <remarks>
/// <para>
/// 文の複製 (<see cref="TryHoistConditionalMacro"/>) は、間に指令が無い文しか扱わない。
/// 関数の頭でマクロを使用し、本体に <c>#if</c> がある関数は、どの切れ目でも複製できず、そのマクロの定義の条件のシンボルを並べ直していた。
/// </para>
/// <code>
/// // HDRP の PostProcessDefines.hlsl が ENABLE_ALPHA で書き分け、TemporalAntialiasing.hlsl が使用する
/// CTYPE Max3Color(CTYPE a, CTYPE b, CTYPE c)        #if (ENABLE_ALPHA のとき。差し替えた CTYPE は float4)
/// {                                                  CTYPE Max3Color(CTYPE a, CTYPE b, CTYPE c) { #ifdef ENABLE_ALPHA … #endif }
/// #ifdef ENABLE_ALPHA                         →      #elif (ENABLE_ALPHA でないとき。CTYPE は float3)
///     return Max3Float4(a, b, c);                    CTYPE Max3Color(CTYPE a, CTYPE b, CTYPE c) { #ifdef ENABLE_ALPHA … #endif }
/// #else                                              #endif
///     return Max3Float3(a, b, c);
/// #endif
/// }
/// </code>
/// <para>
/// <b>複製を、関数の頭の <c>#if</c> を巻き上げた単位 (<see cref="TryRewriteEnclosingUnit"/>) と同じ形で並べる。</b>
/// 作った <c>#if</c>・<c>#elif</c> は書かれた条件を持たず、分岐の条件は定義の条件である。
/// 分岐に入るときに、マクロ表のそのマクロの定義を、分岐の条件の下の定義に差し替える。<c>#endif</c> で元に戻す。
/// 本体の <c>#if</c> は、複製ごとに今までどおり処理する (分岐の条件と合わせて決して成り立たない側は並べない)。
/// </para>
/// <para>
/// <b>単位の終わりは、マクロを展開したときの形で括弧を数えて探す</b> (<see cref="FindHoistedUnitEnd"/>)。
/// URP の Lighting.hlsl の <c>LIGHT_LOOP_BEGIN(…)</c> は <c>{</c> を開き、<c>LIGHT_LOOP_END</c> が閉じる。
/// 書かれたトークンでは括弧が無いので、文の複製はループの途中で切って失敗していた。
/// </para>
/// <para>
/// 単位の中に、<c>#if</c> 系のほかの指令 (<c>#define</c>・<c>#include</c> など) があれば複製しない。複製の数だけ処理し直すことになる。
/// </para>
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>
    /// 単位ごと複製したときに作った <c>#if</c>・<c>#elif</c> の指令名のトークンと、その分岐。
    /// </summary>
    private readonly Dictionary<ShaderSyntaxToken, HoistedUnitBranch> _hoistedUnitBranches = new(ReferenceEqualityComparer.Instance);

    /// <summary>単位ごと複製している最中の、定義を差し替えたマクロの名前と、差し替えている単位の数。</summary>
    private readonly Dictionary<string, int> _unitHoistingMacros = new(StringComparer.Ordinal);

    /// <summary>単位ごと複製した分岐。</summary>
    /// <param name="Condition">分岐の条件 (定義の条件)。</param>
    /// <param name="Definitions">分岐で使用するマクロの定義。</param>
    /// <param name="Names">その単位で定義を差し替えるマクロの名前 (どの分岐でも同じ)。</param>
    private sealed record HoistedUnitBranch(
        SymbolCondition Condition,
        ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions,
        ImmutableArray<string> Names);

    /// <summary>その名前を、単位ごとの複製で定義を差し替えている最中かを判定する。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>差し替えていれば <see langword="true"/>。</returns>
    private bool IsUnitHoisting(string name)
        => _unitHoistingMacros.Count > 0 && _unitHoistingMacros.ContainsKey(name);

    /// <summary>
    /// 条件で中身が変わるマクロを使用する単位を、指令も含めて定義ごとに複製し、続きとして前処理する。
    /// </summary>
    /// <param name="anchor">文の始まりの目印。</param>
    /// <param name="hoisted">複製のきっかけになったマクロ。</param>
    /// <param name="branches">そのマクロの分岐 (使用する位置の条件で絞ったもの)。</param>
    /// <param name="enclosing">囲む並べた分岐の条件。</param>
    /// <param name="nameToken">きっかけの名前のトークン。作る指令の位置に使用する。</param>
    /// <returns>複製した場合は <see langword="true"/>。</returns>
    private bool TryHoistUnitWithDirectives(
        (TokenSource Source, int SourceIndex, int OutputIndex) anchor,
        string hoisted,
        List<(SymbolCondition Condition, MacroDefinition? Definition)> branches,
        SymbolCondition enclosing,
        ShaderSyntaxToken nameToken)
    {
        // else で始まる単位は、前の if 文の続きである。複製すると else が続く (HDRP の ShaderPassForward.hlsl の Frag の
        // if (…) { … } else if (_DebugFullScreenMode == FULLSCREENDEBUGMODE_TRANSPARENCY_OVERDRAW) { … } else { … })。
        if (!anchor.Source.IsFile
            || StartsWithElse(anchor.Source.Tokens, anchor.SourceIndex)
            || IsSkipping
            || _conditionals.Any(state => state.KeptCondition is null && state.IsConfigurationDependent)
            || (_options.MergeOnlyRegions is { } allowed
                && !allowed.Contains(new MergedRegion(nameToken.Source.FilePath, nameToken.Span.Start))))
        {
            return false;
        }

        ImmutableArray<ShaderSyntaxToken> tokens = anchor.Source.Tokens;

        if (FindHoistedUnitEnd(tokens, anchor.SourceIndex) is not { } unitEnd || unitEnd <= anchor.Source.Index)
        {
            return false;
        }

        ImmutableArray<ShaderSyntaxToken> unit = [.. tokens.Skip(anchor.SourceIndex).Take(unitEnd - anchor.SourceIndex)];
        List<(SymbolCondition Condition, ImmutableArray<(string Name, MacroDefinition? Definition)> Definitions)> combined =
            ExcludeUnchosen(WithinCondition(CombineWithOtherMacros(hoisted, branches, unit, enclosing), enclosing));

        // 複製が 1 つで、どの定義もマクロ表と同じなら、そのまま展開すればよい (並べた分岐の中で、その分岐の定義だけが成り立つ)。
        if (combined.Count == 0
            || combined.Count > MaxHoistedCombinations
            || !CoversCondition(combined.Select(c => c.Condition), enclosing)
            || (combined.Count == 1 && combined[0].Definitions.All(d => IsSameDefinition(d.Name, d.Definition, _macros.GetValueOrDefault(d.Name)))))
        {
            return false;
        }

        // 分岐の条件の下で定義が 1 つに決まるマクロも、その定義に差し替える。差し替えないと、そのマクロを使用する位置で並べ直しになる
        // (CTYPE と同じ条件で書き分けた CTYPE_SWIZZLE)。
        List<string> others = [.. CollectHoistableMacros(unit).Where(name => !combined[0].Definitions.Any(d => d.Name == name))];
        List<ImmutableArray<(string Name, MacroDefinition? Definition)>> definitions = [];

        foreach ((SymbolCondition condition, ImmutableArray<(string Name, MacroDefinition? Definition)> used) in combined)
        {
            ImmutableArray<(string Name, MacroDefinition? Definition)>.Builder builder = used.ToBuilder();

            foreach (string other in others)
            {
                if (GetHoistableDefinitions(other, checkCallForm: false, within: condition) is [var single])
                {
                    builder.Add((other, single.Definition));
                }
            }

            definitions.Add(builder.ToImmutable());
        }

        ImmutableArray<string> names = [.. definitions.SelectMany(d => d.Select(x => x.Name)).Distinct(StringComparer.Ordinal)];

        // 複製ごとに差し替えるマクロを単位の中で定義し直すなら複製しない。単位の終わりで差し替える前の定義に戻すので、定義し直した結果が消える。
        if (DefinesAnyOf(unit, names))
        {
            return false;
        }
        List<ShaderSyntaxToken> unitTokens = [.. unit];
        List<ShaderSyntaxToken> rewritten = [];
        List<ShaderSyntaxToken> directives = [];

        for (int i = 0; i < combined.Count; i++)
        {
            ShaderSyntaxToken directive = AppendHoistedDirective(rewritten, nameToken, i == 0 ? "if" : "elif");
            directives.Add(directive);
            _hoistedUnitBranches[directive] = new HoistedUnitBranch(combined[i].Condition, definitions[i], names);
            AppendUnit(unitTokens, rewritten);

            if (rewritten.Count > MaxRewrittenTokens)
            {
                foreach (ShaderSyntaxToken made in directives)
                {
                    _hoistedUnitBranches.Remove(made);
                }

                return false;
            }
        }

        AppendHoistedDirective(rewritten, nameToken, "endif");
        _rewrittenDirectives.Add(directives[0]);

        // 単位の始まりから出し直す。出した手前の部分と、数えた括弧の深さは捨てる (始まりでは深さ 0 である)。
        _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);
        _unitParenDepth = 0;
        _unitBracketDepth = 0;
        _unitInitializerDepth = 0;
        _conditionalRangeStart = Math.Min(_conditionalRangeStart, _output.Count);

        anchor.Source.Index = unitEnd;

        TokenSource source = new([.. rewritten], IsFile: true, MacroName: null, IncludePath: null) { IsRewrittenUnit = true };
        _sources.Add(source);
        _unitAnchor = (source, 0, _output.Count);
        PlaceRewriteAnchor(_unitAnchor);
        _hoistedUnits++;

        return true;
    }

    /// <summary>単位の中に、指定した名前のどれかを定義・削除する指令があるかを判定する。</summary>
    /// <param name="unit">単位のトークン。</param>
    /// <param name="names">名前。</param>
    /// <returns>あれば <see langword="true"/>。</returns>
    private static bool DefinesAnyOf(ImmutableArray<ShaderSyntaxToken> unit, ImmutableArray<string> names)
    {
        for (int i = 0; i + 2 < unit.Length; i++)
        {
            if (IsDirectiveLineAt(unit, i) && unit[i + 1].Text is "define" or "undef" && names.Contains(unit[i + 2].Text))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>複製の条件を合わせると、使用する位置の条件を覆うかを判定する。</summary>
    /// <param name="conditions">複製の条件。</param>
    /// <param name="enclosing">使用する位置の条件。</param>
    /// <returns>どの複製も通らない構成が無ければ <see langword="true"/>。</returns>
    /// <remarks>
    /// 覆わなければ、その構成では単位が消える。組み合わせを宣言の制約で絞ると、こうなることがある
    /// (URP の Debug.hlsl の <c>kFontData</c>。2 度取り込むヘッダが <c>#undef</c> する <c>PACK_BITS25</c>・<c>_</c>・<c>x</c> の組み合わせが 1 つだけ残り、
    /// <c>DEBUG_DISPLAY</c> の構成で後ろの関数が見つからないと報告した)。
    /// </remarks>
    private bool CoversCondition(IEnumerable<SymbolCondition> conditions, SymbolCondition enclosing)
    {
        SymbolCondition covered = conditions.Aggregate(SymbolCondition.Never, (all, c) => all.Or(c));

        if (covered.IsUnknown)
        {
            return false;
        }

        SymbolCondition rest = _options.SymbolConstraints.Apply(enclosing.And(covered.Negate()));
        return rest.IsNever || !_options.SymbolConstraints.IsPossible(rest);
    }

    /// <summary>作る指令の行を足す。</summary>
    /// <param name="output">足す先。</param>
    /// <param name="at">位置に使用するトークン。</param>
    /// <param name="name">指令名。</param>
    /// <returns>指令名のトークン。</returns>
    private static ShaderSyntaxToken AppendHoistedDirective(List<ShaderSyntaxToken> output, ShaderSyntaxToken at, string name)
    {
        ShaderSyntaxToken directive = new(ShaderSyntaxKind.IdentifierToken, at.Source, at.Span, name);
        output.Add(new ShaderSyntaxToken(ShaderSyntaxKind.HashToken, at.Source, at.Span, "#", isAtLineStart: true));
        output.Add(directive);
        return directive;
    }

    /// <summary>単位ごとの複製の <c>#if</c> を始める。</summary>
    /// <param name="directiveToken">作った <c>#if</c> の指令名のトークン。</param>
    /// <param name="branch">最初の分岐。</param>
    private void BeginHoistedUnit(ShaderSyntaxToken directiveToken, HoistedUnitBranch branch)
    {
        _hoistedUnitBranches.Remove(directiveToken);
        ReadDirectiveLine();
        BeginConditional(directiveToken, condition: true, branch.Condition);

        ConditionalState state = _conditionals[^1];
        state.HoistedUnitSaved = [.. branch.Names.Select(name => (name, _macros.GetValueOrDefault(name)))];

        foreach (string name in branch.Names)
        {
            _unitHoistingMacros[name] = _unitHoistingMacros.GetValueOrDefault(name) + 1;
        }

        EnterPathBranch(state, directiveToken, null);
        ApplyHoistedUnitBranch(state, branch);
    }

    /// <summary>単位ごとの複製の、次の分岐へ移る。</summary>
    /// <param name="state">作った <c>#if</c> の条件ブロック。</param>
    /// <param name="directiveToken">作った <c>#elif</c> の指令名のトークン。</param>
    /// <param name="branch">次の分岐。</param>
    private void EnterHoistedUnitBranch(ConditionalState state, ShaderSyntaxToken directiveToken, HoistedUnitBranch branch)
    {
        _hoistedUnitBranches.Remove(directiveToken);
        ReadDirectiveLine();
        EndInactiveBranch(state, directiveToken);
        EnterFoldedBranch(state, branch.Condition);
        StartInactiveBranch(state, directiveToken);
        EnterPathBranch(state, directiveToken, null);
        ApplyHoistedUnitBranch(state, branch);
    }

    /// <summary>分岐で使用するマクロの定義に差し替える。分岐が定義を持たない名前は元の定義に戻す。</summary>
    /// <param name="state">作った <c>#if</c> の条件ブロック。</param>
    /// <param name="branch">分岐。</param>
    private void ApplyHoistedUnitBranch(ConditionalState state, HoistedUnitBranch branch)
    {
        foreach ((string name, MacroDefinition? saved) in state.HoistedUnitSaved)
        {
            SetMacro(name, saved, recordCondition: false);
        }

        foreach ((string name, MacroDefinition? definition) in branch.Definitions)
        {
            SetMacro(name, definition, recordCondition: false);
        }
    }

    /// <summary>単位ごとの複製の <c>#if</c> を閉じる。差し替えた定義を元に戻す。</summary>
    /// <param name="state">作った <c>#if</c> の条件ブロック。</param>
    private void EndHoistedUnit(ConditionalState state)
    {
        foreach ((string name, MacroDefinition? saved) in state.HoistedUnitSaved)
        {
            SetMacro(name, saved, recordCondition: false);

            if (_unitHoistingMacros.TryGetValue(name, out int count) && count > 1)
            {
                _unitHoistingMacros[name] = count - 1;
            }
            else
            {
                _unitHoistingMacros.Remove(name);
            }
        }

        state.HoistedUnitSaved = [];
    }

    /// <summary>
    /// 単位ごと複製する単位の終わりを探す。マクロは展開したときの形 (<see cref="GetMacroShape"/>) で括弧を数える。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start">単位の始まり。</param>
    /// <returns>単位の次の位置。見つからない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <c>;</c> か、単位の中で開いた <c>{</c> を閉じた <c>}</c> で終わる。<c>}</c> の後ろの <c>;</c> と <c>else</c> の文は単位に含める。
    /// 初期化の波括弧 (<c>= { … }</c>) では終わらない。
    /// </para>
    /// <para>
    /// <c>#if</c> の連なりは、最初の分岐だけを数える (<see cref="FindRewriteUnitEnd"/> と同じ)。
    /// 単位が連なりの途中で終わる場合、外側の連なりの <c>#elif</c>・<c>#else</c>・<c>#endif</c> に先に着く場合、
    /// <c>#if</c> 系と <c>#error</c>・<c>#warning</c>・<c>#define</c> のほかの指令がある場合は見つからない。
    /// </para>
    /// <para>
    /// <b>関数の頭の後ろで本体を書き分ける連なりは、<c>#endif</c> まで単位に含める</b>
    /// (<see cref="ConditionalRegionScanner.IsBodyAlternativeRegion"/>)。
    /// Unreal の SSDSpatialKernel.ush の <c>AccumulateSquare3x3Kernel(…, FSSDTexture2D SignalBuffer0, …)</c> は、
    /// 本体を <c>#if CONFIG_ENABLE_WAVE_BROADCAST</c> / <c>{ … }</c> / <c>#else</c> / <c>{ }</c> / <c>#endif</c> と書き分ける。
    /// 最初の分岐の中で単位が終わるので見つからず、仮引数の型のマクロの定義の条件のシンボルを並べ直していた。
    /// </para>
    /// <para>
    /// <b>単位の中の <c>#error</c>・<c>#warning</c> は、複製ごとに今までどおり処理する</b> (分岐の条件で到達しない側は報告しない)。
    /// SSDSignalBufferEncoding.ush の <c>SampleCompressedMultiplexedSignals</c> は、本体の <c>#else</c> に <c>#error</c> を書く。
    /// 単位がファイルの最後のトークンで終わる場合 (SSDSpatialKernel.ush の <c>AccumulateKernel</c>) も、そこを終わりとする。
    /// </para>
    /// <para>
    /// <b>単位の中の <c>#define</c> も、複製ごとに処理する。</b>
    /// Unreal の PixelShaderOutputCommon.ush は、属性のマクロ <c>PIXELSHADER_EARLYDEPTHSTENCIL</c> を頭に書いた <c>MainPS</c> の仮引数の並びの途中で
    /// <c>#define SUBSTRATE_OUTPUT_GBUFFER …</c> と定義する。以前は複製できず、BasePassPixelShader.usf がそのマクロを書き分ける
    /// <c>SINGLE_LAYER_WATER_NO_DISCARD</c> を並べ直していた。どの複製も同じ本体を定義するので、後ろのコードから見た定義は 1 通りである
    /// (複製の条件で記録した定義は、合わせるとどの構成も覆う)。
    /// </para>
    /// </remarks>
    private int? FindHoistedUnitEnd(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        int paren = 0;
        int brace = 0;
        int bracket = 0;
        int initializer = 0;
        int? ended = null;

        // 連なりごとの、数えない分岐の中か。最初の分岐の後ろは、外側によらず数えない。
        Stack<bool> skipping = [];

        // 連なりごとの、最初の分岐の先頭。
        Stack<int> branchStarts = [];

        // 単位が最初の分岐の中で終わった連なりの、最初の分岐の先頭 (本体の書き分け。連なりの #endif まで単位に含める)。
        int? endsInRegion = null;

        for (int i = start; i < tokens.Length && i - start < MaxRewrittenTokens; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            if (IsDirectiveLineAt(tokens, i))
            {
                string directive = tokens[i + 1].Text;

                if (ended is { } beforeDirective && skipping.Count == 0)
                {
                    return beforeDirective;
                }

                switch (directive)
                {
                    case "if" or "ifdef" or "ifndef":
                        skipping.Push(skipping.Count > 0 && skipping.Peek());
                        branchStarts.Push(SkipToNextLine(tokens, i));
                        break;
                    case "elif" or "else" when skipping.Count > 0:
                        skipping.Pop();
                        skipping.Push(true);
                        break;
                    case "endif" when skipping.Count > 0:
                        skipping.Pop();
                        int regionStart = branchStarts.Pop();

                        if (endsInRegion is { } bodyStart && skipping.Count == 0)
                        {
                            int regionEnd = SkipToNextLine(tokens, i);
                            return bodyStart == regionStart && ConditionalRegionScanner.IsBodyAlternativeRegion(tokens, regionStart, regionEnd, GetMacroShape)
                                ? regionEnd
                                : null;
                        }

                        break;

                    // 状態を変えない指令は、複製ごとに今までどおり処理する (分岐の条件で到達しない #error は報告しない)。
                    // #define も複製ごとに処理する。どの複製も同じ本体を定義するので、後ろのコードから見た定義は 1 通りである (TryHoistUnitWithDirectives)。
                    case "error" or "warning" or "define":
                        break;
                    default:
                        return null;
                }

                i = SkipToNextLine(tokens, i) - 1;
                continue;
            }

            if (skipping.Count > 0 && skipping.Peek())
            {
                continue;
            }

            // 最初の分岐の中で単位が終わった後に、まだコードがある。本体の書き分けではない。
            if (endsInRegion is not null)
            {
                return null;
            }

            if (ended is { } end)
            {
                if (token.Kind == ShaderSyntaxKind.SemicolonToken)
                {
                    return i + 1;
                }

                if (token.Text != "else")
                {
                    return end;
                }

                ended = null;
                continue;
            }

            if (token.Kind == ShaderSyntaxKind.EndOfFileToken)
            {
                return null;
            }

            if (token.Kind == ShaderSyntaxKind.IdentifierToken && GetMacroShape(token.Text) is { } shape)
            {
                int next = i + 1;

                if (shape.IsFunctionLike)
                {
                    if (next >= tokens.Length || tokens[next].Kind != ShaderSyntaxKind.OpenParenToken)
                    {
                        continue;
                    }

                    if (SkipInvocationArguments(tokens, next) is not { } close)
                    {
                        return null;
                    }

                    next = close + 1;
                }

                paren += shape.Paren;
                bracket += shape.Bracket;
                brace += shape.Brace;
                i = next - 1;

                if (paren < 0 || bracket < 0 || brace < 0)
                {
                    return null;
                }

                if (paren == 0 && bracket == 0 && brace == 0
                    && (shape.Brace < 0 || shape.Last is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken))
                {
                    if (skipping.Count > 0)
                    {
                        return null;
                    }

                    ended = i + 1;
                }

                continue;
            }

            switch (token.Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    paren++;
                    break;
                case ShaderSyntaxKind.CloseParenToken:
                    paren--;
                    break;
                case ShaderSyntaxKind.OpenBracketToken:
                    bracket++;
                    break;
                case ShaderSyntaxKind.CloseBracketToken:
                    bracket--;
                    break;
                case ShaderSyntaxKind.OpenBraceToken
                    when initializer > 0 || (i > start && tokens[i - 1].Kind is ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.CommaToken):
                    initializer++;
                    break;
                case ShaderSyntaxKind.CloseBraceToken when initializer > 0:
                    initializer--;
                    break;
                case ShaderSyntaxKind.OpenBraceToken:
                    brace++;
                    break;
                case ShaderSyntaxKind.CloseBraceToken:
                    if (--brace < 0)
                    {
                        return null;
                    }

                    if (brace == 0 && paren == 0 && bracket == 0)
                    {
                        // 関数の頭の後ろで本体を書き分ける連なり (#if … { … } #else { … } #endif) の最初の分岐で終わった。
                        // 連なりの #endif まで単位に含める。ほかの分岐も本体であることは #endif で確かめる。
                        if (skipping.Count == 1)
                        {
                            endsInRegion = branchStarts.Peek();
                            continue;
                        }

                        if (skipping.Count > 0)
                        {
                            return null;
                        }

                        ended = i + 1;
                    }

                    break;
                case ShaderSyntaxKind.SemicolonToken when paren == 0 && bracket == 0 && brace == 0 && initializer == 0:
                    return skipping.Count > 0 ? null : i + 1;
                default:
                    break;
            }

            if (paren < 0 || bracket < 0)
            {
                return null;
            }
        }

        // ファイルが単位で終わる (後ろにトークンが存在しない)。
        return ended is { } last && skipping.Count == 0 ? last : null;
    }

    /// <summary>関数形式マクロの呼び出しの、閉じ括弧の位置を返す。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="open">開き括弧の位置。</param>
    /// <returns>閉じ括弧の位置。間に指令があるか、閉じない場合は <see langword="null"/>。</returns>
    private static int? SkipInvocationArguments(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length; i++)
        {
            if (IsDirectiveLineAt(tokens, i))
            {
                return null;
            }

            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    depth++;
                    break;
                case ShaderSyntaxKind.CloseParenToken when --depth == 0:
                    return i;
                default:
                    break;
            }
        }

        return null;
    }
}
