using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// 条件付きコンパイル。#if / #ifdef / #elif / #else / #endif の状態と、条件式の評価。
/// </summary>
internal sealed partial class ShaderPreprocessor
{
    // --------------------------------------------------------------------
    // 条件付きコンパイル
    // --------------------------------------------------------------------

    /// <summary>
    /// 1 つの <c>#if</c> ブロックの状態。
    /// </summary>
    /// <param name="Directive">この状態を作った指令のトークン。診断の位置に使う。</param>
    private sealed record ConditionalState(ShaderSyntaxToken Directive)
    {
        /// <summary>現在の分岐が有効かどうか。</summary>
        public bool IsBranchActive { get; set; }

        /// <summary>これまでにいずれかの分岐が採用されたかどうか。</summary>
        public bool HasTakenBranch { get; set; }

        /// <summary>
        /// 採用した分岐の指令名のトークン (<c>if</c>・<c>elif</c>・<c>else</c>)。まだ採用していなければ <see langword="null"/>。
        /// 単位を書き換えるときに、目印から後ろで処理した並べない領域の、通った分岐を残すために使用する (<see cref="TryRewriteEnclosingUnit"/>)。
        /// </summary>
        public ShaderSyntaxToken? TakenBranch { get; set; }

        /// <summary>
        /// このブロックの中の、ヘッダの <c>#define</c> と <c>#undef</c> を、定義の条件 (<see cref="DefinitionBranch"/>) で記録するか。
        /// 巻き上げで補えるかもしれない領域 (<see cref="FindHoistableDefinitions"/>) のブロックと、その中で開いたブロックだけが立てる。
        /// </summary>
        public bool RecordsDefinitions { get; set; }

        /// <summary>定義を記録するための、今の分岐の条件。並べたかによらず、分岐に書かれた条件で表す。</summary>
        public SymbolCondition DefinitionBranch { get; set; } = SymbolCondition.Always;

        /// <summary>定義を記録するための、まだ通っていない分岐の条件 (それまでの分岐がすべて偽)。</summary>
        public SymbolCondition DefinitionRemaining { get; set; } = SymbolCondition.Always;

        /// <summary>親が非活性であるために、このブロック全体が非活性かどうか。</summary>
        public bool IsParentSkipping { get; init; }

        /// <summary><c>#else</c> を通過済みかどうか。</summary>
        public bool SeenElse { get; set; }

        /// <summary>
        /// 今の分岐が、外側の並べた分岐と合わせてどの構成でも通らない分岐かどうか (<see cref="IsPossibleBranch"/>)。
        /// </summary>
        /// <remarks>
        /// 構成によらない条件で読み飛ばす分岐と同じく、中の <c>#if</c> を並べられなかったとは数えない (<see cref="IsInStaticSkippedBranch"/>)。
        /// 仮引数の <c>#if</c> を関数の外へ巻き上げると、本体の同じ条件の <c>#if</c> の分岐がこの形になる (<see cref="TryRewriteEnclosingUnit"/>)。
        /// </remarks>
        public bool IsImpossibleBranch { get; set; }

        /// <summary>
        /// この連なりの条件が、構成によって結果が変わるものを参照しているかどうか。
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>参照していない条件は、単一構成で決めた分岐がどの構成でも通る分岐である。</b>
        /// インクルードガードや <c>#if SHADER_TARGET &gt;= 30</c> がこれにあたる。
        /// その中にあるシンボルの条件は、外側を気にせず並べてよく、
        /// その中の <c>#define</c> は構成によって定義が変わるマクロではない。
        /// </para>
        /// <para>
        /// <c>#elif</c> のどれか 1 つでも参照していれば、連なり全体を参照しているものとする。
        /// </para>
        /// </remarks>
        public bool IsConfigurationDependent { get; set; }

        /// <summary>
        /// 今の分岐に付ける条件。付けない (この分岐を残さない) 場合は <see langword="null"/>。
        /// </summary>
        /// <remarks>
        /// <c>#ifdef _NORMALMAP</c> の側では <c>_NORMALMAP</c>、
        /// その <c>#else</c> の側では <c>!_NORMALMAP</c> になる。
        /// </remarks>
        public SymbolCondition? KeptCondition { get; set; }

        /// <summary>この領域の分岐をすべて残すかどうか。</summary>
        /// <remarks>
        /// <see cref="KeptCondition"/> と分けているのは、
        /// どの構成でも通らない分岐 (<c>#elif</c> の条件が偽で確定した側) では
        /// 条件を付けずに読み飛ばすためである。
        /// そこでも領域そのものは残す扱いのままにしておかないと、
        /// その次の <c>#else</c> に条件を付けられなくなる。
        /// <para>
        /// 前の分岐がどれも構成によらず外れた <c>#elif</c> から、残し始めることがある (<c>StartFoldingAtElif</c>)。
        /// </para>
        /// </remarks>
        public bool Folded { get; set; }

        /// <summary>
        /// まだどの分岐にも当たっていない条件。
        /// </summary>
        /// <remarks>
        /// <c>#elif</c> と <c>#else</c> は「それまでの分岐がすべて外れたとき」に通る。
        /// <c>#ifdef A</c> の後は <c>!A</c>、
        /// その <c>#elif defined(B)</c> の後は <c>!A &amp;&amp; !B</c> になる。
        /// </remarks>
        public SymbolCondition Remaining { get; set; }

        /// <summary>
        /// 今の分岐が非活性として始まった位置。記録しない分岐では <see langword="null"/>。
        /// </summary>
        public int? InactiveFrom { get; set; }

        /// <summary>今の並べた分岐が始まった出力の位置。並べていない分岐では <see langword="null"/>。</summary>
        public int? BranchStart { get; set; }

        /// <summary>今の並べた分岐に付く条件 (外側の条件を含む)。</summary>
        public SymbolCondition BranchCondition { get; set; }

        /// <summary>今の並べた分岐の範囲を、入れ子の <c>#if</c> が区切ったかどうか。</summary>
        public bool BranchSplit { get; set; }

        /// <summary>この連なりの <c>#if</c> / <c>#elif</c> の条件に書かれた名前。</summary>
        public List<string> ConditionSymbols { get; } = [];

        /// <summary>この連なりの条件が見ているキーワード (<see cref="KeywordRegion.Symbols"/>)。</summary>
        public HashSet<string> RegionSymbols { get; } = new(StringComparer.Ordinal);

        /// <summary>この連なりの条件が、どのキーワードで変わるのか分からないマクロを見ているかどうか。</summary>
        public bool RegionDependsOnMacros { get; set; }

        /// <summary>
        /// 今の分岐を通る条件。宣言されたシンボルで表す (<see cref="PreprocessorOptions.DeclaredSymbols"/>)。
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>並べたかどうかに関わらず持つ。</b>
        /// <see cref="KeptCondition"/> は並べた分岐にしか付かないが、
        /// 組を記録するには、読み飛ばした外側の条件も要る
        /// (<see cref="RecordRequiredCombinations"/>)。
        /// </para>
        /// <para>
        /// 読めない条件は制約にしない (<see cref="SymbolCondition.Always"/>)。
        /// 単一構成で値の決まる条件なので、どの構成でも同じように評価される。
        /// </para>
        /// </remarks>
        public SymbolCondition PathBranch { get; set; }

        /// <summary>まだどの分岐にも当たっていない条件。<see cref="PathBranch"/> と同じ読み方をする。</summary>
        public SymbolCondition PathRemaining { get; set; }

        /// <summary>
        /// この連なりの今までの <c>#if</c> / <c>#elif</c> に、宣言されたシンボルを読めない形で書いた条件があったか。
        /// </summary>
        /// <remarks>
        /// 読めなかった条件は <see cref="PathBranch"/> の制約にしないので、その後ろの分岐の条件は実際より広い。
        /// 広い条件どうしを照らして、定義し直しと言わないために使う (<see cref="RecordConditionalDefinition"/>)。
        /// </remarks>
        public bool IsPathUnreadable { get; set; }

        /// <summary>
        /// 今の分岐が、その名前が定義されていないときだけ通る分岐 (<c>#ifndef X</c> / <c>#if !defined(X)</c> の側) なら、その名前。
        /// </summary>
        /// <remarks>
        /// この分岐の中のその名前の <c>#define</c> は、定義されていないときにしか働かないので、定義し直しにならない
        /// (<see cref="RecordConditionalDefinition"/>)。<c>#else</c> と <c>#elif</c> で外す。
        /// </remarks>
        public string? UndefinedName { get; set; }

        /// <summary>
        /// 単位ごとの複製で作った <c>#if</c> なら、分岐で定義を差し替えるマクロの、差し替える前の定義 (<see cref="BeginHoistedUnit"/>)。
        /// ほかの <c>#if</c> では空。
        /// </summary>
        public ImmutableArray<(string Name, MacroDefinition? Definition)> HoistedUnitSaved { get; set; } = [];
    }

    /// <summary>
    /// 現在のトークンが非活性領域にあるかどうか。
    /// </summary>
    /// <remarks>
    /// <b>両方の分岐を残す条件では、どちらの分岐も非活性にならない。</b>
    /// どちらの経路もいつか通るコードなので、捨てずに並べて条件を付ける。
    /// </remarks>
    private bool IsSkipping
        => _conditionals.Count > 0
           && !_conditionals[^1].IsBranchActive
           && !IsInKeptBranch;

    /// <summary>両方の分岐を残す条件の中にいるかどうか。</summary>
    /// <remarks>
    /// <b>見るのは一番内側だけで足りる。</b>
    /// 両方を残す条件は、外側から途切れずに続く範囲でしか選ばない
    /// (<see cref="ChooseKeptCondition(SymbolCondition?, ShaderSyntaxToken, int?)"/>)。
    /// 片方だけを残す条件が 1 つでも挟まれば、その内側はもう選ばれない。
    /// </remarks>
    private bool IsInKeptBranch
        => _conditionals.Count > 0 && _conditionals[^1].KeptCondition is not null;

    /// <summary>外側も含めて、両方の分岐を残す条件の中にいるかどうか。</summary>
    /// <remarks>
    /// <para>
    /// 並べた分岐の中で取り込んだヘッダの中では、一番内側はインクルードガード (並べない <c>#ifndef</c>) なので <see cref="IsInKeptBranch"/> は成り立たないが、
    /// 位置の条件 (<see cref="CurrentCondition"/>) は外側の並べた分岐の条件である。範囲を区切る処理 (文の複製) はこちらで判断する。
    /// </para>
    /// </remarks>
    private bool IsInsideKeptBranch
        => _conditionals.Exists(state => state.KeptCondition is not null);

    /// <summary>
    /// 今の位置に付ける条件。両方を残す条件の中でなければ「常に」。
    /// </summary>
    /// <remarks>
    /// <b>入れ子は掛け合わせる。</b>
    /// <c>#ifdef A</c> の中の <c>#ifdef B</c> にあるコードが現れるのは
    /// A と B の両方が定義されているときだけである。
    /// </remarks>
    private SymbolCondition CurrentCondition
    {
        get
        {
            SymbolCondition current = SymbolCondition.Always;

            foreach (ConditionalState state in _conditionals)
            {
                if (state.KeptCondition is { } kept)
                {
                    current = current.And(kept);
                }
            }

            return current;
        }
    }

    /// <summary>
    /// ヘッダの定義を、定義の条件で記録する位置か (<see cref="ConditionalState.RecordsDefinitions"/>)。
    /// </summary>
    private bool IsRecordingDefinitions => _conditionals.Count > 0 && _conditionals[^1].RecordsDefinitions;

    /// <summary>
    /// ヘッダの定義を記録するときの条件。巻き上げで補えるかもしれない領域では、並べていない分岐の条件も掛け合わせる。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>巻き上げで補えるかもしれない領域は、並べない。</b>
    /// 並べた分岐の条件 (<see cref="CurrentCondition"/>) には、その領域の条件が入らない。
    /// 使用する文を定義ごとに複製するには、定義がどの条件の下で有効かが必要である (<see cref="GetHoistableDefinitions"/>)。
    /// </para>
    /// <para>
    /// 経路の条件 (<see cref="CurrentPathCondition"/>) は使わない。ヘッダでは、そのヘッダが宣言したシンボルしか読まない
    /// (<see cref="PreprocessorOptions.IncludedDeclaredSymbols"/>)。読むシンボルを広げると、構成の候補の組も増える。
    /// </para>
    /// </remarks>
    private SymbolCondition CurrentDefinitionCondition
    {
        get
        {
            SymbolCondition current = SymbolCondition.Always;

            foreach (ConditionalState state in _conditionals)
            {
                if (state.RecordsDefinitions)
                {
                    current = current.And(state.DefinitionBranch);
                }
                else if (state.KeptCondition is { } kept)
                {
                    current = current.And(kept);
                }
            }

            return current;
        }
    }

    /// <summary>
    /// ブロックの分岐に入ったので、定義を記録するための条件を進める。
    /// </summary>
    /// <param name="state">分岐に入ったブロック。</param>
    /// <param name="written">分岐に書かれた条件。読めなかった場合は <see langword="null"/> か「不明」。<c>#else</c> は「常に」。</param>
    /// <param name="starts">ブロックを始める <c>#if</c> か。</param>
    /// <remarks>
    /// <para>
    /// <b>巻き上げで補えるかもしれない領域 (<see cref="FindHoistableDefinitions"/>) のブロックと、その中で開いたブロックだけを扱う。</b>
    /// ほかのブロックの定義は、今までどおり並べた分岐の条件で記録する。条件を読む費用も増やさない。
    /// </para>
    /// <para>
    /// 解析しているファイルの領域は、経路の条件で定義を記録している (<see cref="RecordConditionalDefinition"/>) ので扱わない。
    /// 利用者が書いたヘッダは、定義を別の表にも並べた分岐の条件で記録しているので、この段階では扱わない (<see cref="FindHoistableDefinitions"/>)。
    /// </para>
    /// </remarks>
    private void EnterDefinitionBranch(ConditionalState state, SymbolCondition? written, bool starts)
    {
        if (starts)
        {
            state.RecordsDefinitions = (_conditionals.Count >= 2 && _conditionals[^2].RecordsDefinitions)
                                       || (_hoistableRegionMacros.ContainsKey(state.Directive) && !IsInRootFile(state.Directive));
        }

        if (!state.RecordsDefinitions)
        {
            return;
        }

        if (written is not { IsUnknown: false } condition)
        {
            state.DefinitionBranch = SymbolCondition.Unknown;
            state.DefinitionRemaining = SymbolCondition.Unknown;
            return;
        }

        state.DefinitionBranch = state.DefinitionRemaining.And(condition);
        state.DefinitionRemaining = state.DefinitionRemaining.And(condition.Negate());
    }

    /// <summary>
    /// 定義の条件を読めなかったので、囲む巻き上げで補えるかもしれない領域を、補えないものにする。
    /// </summary>
    /// <param name="region">補えないものにする領域のブロック。<see langword="null"/> なら、定義を記録している囲むブロックのすべて。</param>
    /// <remarks>記録が欠けた定義で複製すると、どれかの構成の定義を取りこぼした文になる。今までどおり構成ごとに展開する。</remarks>
    private void AbandonDefinitionRecording(ConditionalState? region = null)
    {
        foreach (ConditionalState state in region is null ? _conditionals : [region])
        {
            if ((region is not null || state.RecordsDefinitions) && _hoistableRegions.TryGetValue(state.Directive, out ImmutableArray<string> symbols))
            {
                _firmDeclines.UnionWith(symbols);
                Record(recording => recording.FirmDeclines.UnionWith(symbols));
            }
        }
    }

    /// <summary>
    /// 今の位置に、位置で引く範囲として付ける条件。<see cref="CurrentCondition"/> から、単位の外へ巻き上げた <c>#if</c> の条件を除く。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 巻き上げた <c>#if</c> の条件は、分岐全体をトークンで引く範囲として記録してある (<see cref="CloseBranchRange"/>)。
    /// 複製はどれも同じ位置から作るので、位置で引く範囲にその条件を含めると、別の複製の条件が同じ位置に重なる。
    /// </para>
    /// <para>
    /// 仮引数を <c>#if PERMUTATION_MSAA_SAMPLE_COUNT &gt; 1</c> で足した関数の本体の、<c>#if PERMUTATION_RENDER_UNDERWATER_BUFFER</c> の <c>#else</c> の中の宣言は、
    /// 一方の複製で <c>MSAA &gt; 1</c>、もう一方で <c>!(MSAA &gt; 1)</c> を掛けた範囲が重なり、「決して成り立たない」になった。
    /// 「その構成で宣言が存在しない」(CF0310) と誤って報告していた (Unreal の VolumetricRenderTarget.usf)。
    /// </para>
    /// </remarks>
    private SymbolCondition LocatedCondition
    {
        get
        {
            if (_rewrittenDirectives.Count == 0)
            {
                return CurrentCondition;
            }

            SymbolCondition current = SymbolCondition.Always;

            foreach (ConditionalState state in _conditionals)
            {
                if (state.KeptCondition is { } kept && !_rewrittenDirectives.Contains(state.Directive))
                {
                    current = current.And(kept);
                }
            }

            return current;
        }
    }

    /// <summary>
    /// そのシンボルの条件で、両方の分岐を残すかどうかを決める。
    /// </summary>
    /// <param name="symbol">条件に書かれたシンボル。読み取れなかった場合は <see langword="null"/>。</param>
    /// <param name="expectDefined">定義されている側が最初の分岐なら <see langword="true"/>。</param>
    /// <param name="directive">指令名のトークン。既定の構成と同じ領域だけを並べるのに使う。</param>
    /// <returns>残す場合は最初の分岐の条件。残さない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 残すのは、そのシンボルが <c>BothBranchSymbols</c> にあり、
    /// かつ領域が並べてよい形をしている場合だけである。
    /// 判定できないものは残さない側へ倒す (<see cref="ConditionalRegionScanner"/>)。
    /// </para>
    /// <para>
    /// <b>入れ子は、外側も両方を残している場合にだけ残す。</b>
    /// 外側が片方だけを残していると、その外側で捨てられた分岐の中に
    /// この条件があったのかどうかが、付けた条件から読み取れなくなる。
    /// 外側も残していれば、条件を掛け合わせるだけで済む
    /// (<see cref="CurrentCondition"/>)。
    /// </para>
    /// </remarks>
    private SymbolCondition? ChooseKeptCondition(string? symbol, bool expectDefined, ShaderSyntaxToken directive)
    {
        if (symbol is null)
        {
            return null;
        }

        if (_options.BothBranchSymbols.Contains(symbol))
        {
            SymbolCondition present = SymbolOrDefinition(symbol);
            return ChooseKeptCondition(expectDefined ? present : present.Negate(), directive);
        }

        // 条件付きで覚えたマクロなら、その定義がある条件として読む。
        // #ifdef _A の中で定義した USE_A を #ifdef USE_A で見る書き方は、_A の条件と同じである。
        return GetDefinedCondition(symbol) is { } defined
            ? ChooseKeptCondition(expectDefined ? defined : defined.Negate(), directive)
            : null;
    }

    /// <summary>
    /// その条件で、すべての分岐を残すかどうかを決める。
    /// </summary>
    /// <param name="candidate">変換した条件。変換できなかった場合は <see langword="null"/>。</param>
    /// <param name="directive">指令名のトークン。既定の構成と同じ領域だけを並べるのに使う。</param>
    /// <param name="enclosing">
    /// 外側の条件の数。省略すると今の条件の数。<c>#elif</c> から残し始めるときは、その連なり自身を数えない。
    /// </param>
    /// <returns>残す場合は最初の分岐の条件。残さない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// シンボルを 1 つも含まない条件は残さない。
    /// 単一構成での値が決まっているので、並べる意味が無い。
    /// </remarks>
    private SymbolCondition? ChooseKeptCondition(SymbolCondition? candidate, ShaderSyntaxToken directive, int? enclosing = null)
    {
        if (candidate is not { } written || _options.BothBranchSymbols.IsEmpty)
        {
            return null;
        }

        // 並べずに展開しているキーワードは、この構成では値が決まっている。
        // 条件付きで覚えたマクロの条件には、そうしたキーワードも現れる
        // (#ifdef _HEIGHTMAP の中で定義した _CONSERVATIVE_DEPTH_OFFSET を、ヘッダが #ifdef で見る)。
        // 残したまま並べると、そのキーワードのときだけの分岐も展開され、その #define がこの構成に漏れる。
        SymbolCondition condition = FixUnmergedSymbols(written);

        // 既定の構成が並べた領域だけを並べる。
        // 判断は展開しながら決めるので、マクロの状態が違えば構成ごとに変わりうる。
        // 変わると、既定の木とバリアントの違いが「そのシンボルで変わる部分」だけではなくなり、
        // 突き合わせが無関係な条件を付ける。
        if (_options.MergeOnlyRegions is { } allowed
            && !allowed.Contains(new MergedRegion(directive.Source.FilePath, directive.Span.Start)))
        {
            foreach (string declined in condition.EnumerateSymbols())
            {
                AddDeclinedSymbol(declined, BothBranchDeclineReason.OutsideDefaultMergedRegions, directive);
            }

            return null;
        }

        ImmutableArray<string> symbols = [.. condition.EnumerateSymbols()];

        if (symbols.IsEmpty)
        {
            return null;
        }

        // 構成によらない条件のために読み飛ばしている分岐は、どの構成でも読まれない。
        // 並べる意味も、並べられなかったと数える意味も無い。
        // そのキーワードを有効にして展開し直しても読めるものは増えないので、扱い済みとして数える
        // (別のカーネルの指定で読み飛ばしている分岐など)。
        if (IsInStaticSkippedBranch(enclosing ?? _conditionals.Count))
        {
            AddMergedSymbols(condition);
            return null;
        }

        // ここから先は「残すつもりだったが残せなかった」場合を記録する。
        // 1 か所でも残せなかったシンボルは、まだ構成ごとの展開が要る。
        // 1 つずつ有効にしただけでは通らない組は、分岐ごとに別に記録する (RecordRequiredCombinations)。
        ConditionalRegionLayout layout =
            ConditionalRegionScanner.Scan(CurrentSource.Tokens, CurrentSource.Index, out int end, GetMacroShape);

        if (FindDeclineReason(layout, end, directive, condition) is { } reason)
        {
            // #define しか無い領域なら、使う文を定義ごとに複製して補えることがある。
            // 補えたかは展開を終えてから決める (RestoreHoistedDeclines)。
            ImmutableArray<string>? hoistable = reason switch
            {
                BothBranchDeclineReason.RegionDefinesMacros => FindHoistableDefinitions(CurrentSource.Index, end),
                BothBranchDeclineReason.OuterNotMerged => FindEnclosingHoistableMacros(),
                _ => null,
            };

            if (hoistable is { } macros)
            {
                _hoistableRegions[directive] = symbols;
                _hoistableRegionMacros[directive] = macros;
            }

            foreach (string symbol in symbols)
            {
                AddDeclinedSymbol(symbol, reason, directive, hoistable);
            }

            return null;
        }

        return condition;
    }

    /// <summary>
    /// 囲んでいる並べなかった領域が、どれも巻き上げで補えるかもしれない領域なら、そのマクロを返す。
    /// </summary>
    /// <returns>いちばん外側の領域が定義するマクロ。そうでない領域があれば <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>入れ子の <c>#if</c> で書き分けた定義も、使う文を定義ごとに複製して補える。</b>
    /// <code>
    /// #ifdef _A
    /// #define BODY { v = 1; }
    /// #else
    ///   #ifdef _B               // 外側を並べていないので、ここも並べない
    ///   #define BODY v = 2;
    ///   #else
    ///   #define BODY v = 3;
    ///   #endif
    /// #endif
    /// </code>
    /// 定義の条件は、外側と掛け合わせた経路の条件で覚えている (<see cref="RecordConditionalDefinition"/>)。
    /// 内側の <c>#ifdef _B</c> のシンボルも、外側と同じく、使う文がすべて複製できたかで決める。
    /// 外側の領域を調べたとき (<see cref="FindHoistableDefinitions"/>) に、入れ子の中まで <c>#define</c> だけだと確かめてある。
    /// </para>
    /// </remarks>
    private ImmutableArray<string>? FindEnclosingHoistableMacros()
    {
        ImmutableArray<string>? outermost = null;

        foreach (ConditionalState state in _conditionals)
        {
            if (state.KeptCondition is not null || !state.IsConfigurationDependent)
            {
                continue;
            }

            if (!_hoistableRegionMacros.TryGetValue(state.Directive, out ImmutableArray<string> macros))
            {
                return null;
            }

            outermost ??= macros;
        }

        return outermost;
    }

    /// <summary>
    /// 並べなかった条件で、定義されているかを定義の条件で決める (<see cref="ChooseByDefinitionCondition"/>) マクロかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>並べた分岐か、巻き上げで補う領域 (<see cref="_hoistableMacros"/>) で定義し、構成によって定義が変わるなら <see langword="true"/>。</returns>
    /// <remarks>
    /// 巻き上げで補う領域は既定の構成の分岐しか処理しないので、マクロ表は既定の構成の定義である。マクロ表で分岐を選ぶと、ほかの構成の分岐がどの木にも載らない。
    /// Unreal の TSRResolveHistory.usf は <c>#if DIM_NYQUIST_WAVE_SIZE != 0</c> の中で <c>WAVE_COUNT_X</c> などを定義し (<c>#define</c> だけの領域)、
    /// 同じ条件の分岐で取り込む TSRConvolutionNetwork.ush が <c>#ifndef WAVE_COUNT_X</c> / <c>#error</c> で確かめる。
    /// マクロ表 (既定の構成では存在しない) で選び、<c>DIM_NYQUIST_WAVE_SIZE == 32</c> の構成で <c>#error</c> に到達すると誤って報告した (CF0104)。
    /// </remarks>
    private bool IsChosenByDefinitionCondition(string name)
        => (_mergedMacros.ContainsKey(name) || _hoistableMacros.Contains(name)) && !IsSameInEveryConfiguration(name);

    /// <summary>
    /// 並べなかった条件が、巻き上げで補う領域で定義したマクロの有無を、定義の条件で決めずにマクロ表で読んだことを覚える。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="at">読んだ条件の指令名のトークン。</param>
    /// <remarks>
    /// <para>
    /// マクロ表は既定の構成の定義なので、その読み取りは既定の構成のものでしかない。展開と同じく、複製できなかった使用と数える (<see cref="NoteUnhoistedExpansion"/>)。
    /// 数えないと、ほかの使用をすべて複製できたときに、その領域を並べたものと数え直し、既定の構成の分岐で選んだ領域を、どの構成でも同じとみなす。
    /// </para>
    /// <para>
    /// 読んだ領域 (と囲む領域) が巻き上げで補う領域なら数えない。その領域の定義は、選んだ分岐によらず経路の条件で覚えるので、どの構成の定義も残る。
    /// HDRP の SubpixelMorphologicalAntialiasing.hlsl は、品質のキーワードで <c>SMAA_MAX_SEARCH_STEPS_DIAG</c> を書き分けたあと (HIGH のときだけ定義する)、
    /// <c>#ifndef SMAA_MAX_SEARCH_STEPS_DIAG</c> / <c>#define SMAA_MAX_SEARCH_STEPS_DIAG 8</c> で既定の値を与える。数えると、品質のキーワードを構成ごとに展開していた。
    /// </para>
    /// </remarks>
    private void NoteUnhoistedConditionRead(string name, ShaderSyntaxToken at)
    {
        if (_hoistableMacros.Contains(name)
            && !_hoistableRegionMacros.ContainsKey(at)
            && !_conditionals.Exists(state => _hoistableRegionMacros.ContainsKey(state.Directive)))
        {
            NoteUnhoistedExpansion(name);
        }
    }

    /// <summary>
    /// 並べなかった領域の条件が見る、並べた分岐で定義したマクロを、この木で定義されているとして扱うかを、定義の条件から決める。
    /// </summary>
    /// <param name="defined">そのマクロが定義されている条件 (<see cref="GetDefinedCondition"/>)。</param>
    /// <returns>定義されているとして扱うなら <see langword="true"/>。決められなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>並べた分岐の <c>#define</c> は、マクロ表ではどの構成にも反映される。</b>
    /// 並べなかった領域がマクロ表で分岐を選ぶと、定義が存在しない構成でも定義がある側を通る。
    /// そのため、定義の条件のシンボルを並べ直していた (<see cref="NoteMergedMacroConditionUse"/>)。並べ直すと、そのシンボルのほかの領域もすべて並べなくなる。
    /// HDRP の LitData.hlsl は <c>#ifdef _DETAIL_MAP</c> の中で <c>_DETAIL_MAP_IDX</c> を定義し、LitDataIndividualLayer.hlsl が関数の本体の <c>#ifdef _DETAIL_MAP_IDX</c> で使用する。
    /// 最初の展開では、その領域が DOTS インスタンシングのときだけマクロになるマテリアルのプロパティを使用するので並べられず、<c>_DETAIL_MAP</c> を並べ直していた。
    /// DOTS インスタンシングを並べ直した次の展開では並べられる領域なのに、<c>_DETAIL_MAP</c> の領域はすべて並ばなかった。
    /// </para>
    /// <para>
    /// <b>定義の条件のシンボルを、この領域で、巻き上げで補えない理由で並べなかったと記録した (<see cref="_firmDeclineSites"/>) 場合だけ、既定の構成の側を選ぶ。</b>
    /// そのシンボルを有効にした構成は、別に展開する。この木は、キーワードを直接書いた <c>#ifdef</c> と同じく、既定の構成の値で分岐を選べばよい。
    /// 記録していないシンボルを既定の値に決めると、そのシンボルを有効にした構成で、選ばなかった側がどの木にも載らない。
    /// ほかの領域で並べなかった記録は根拠にしない。HDRP の ShaderPassForward.hlsl の <c>#if defined(_WRITE_TRANSPARENT_MOTION_VECTOR)</c> を、別の領域で <c>_SURFACE_TYPE_TRANSPARENT</c> を並べなかった記録をもとに選ぶと、
    /// <c>_SURFACE_TYPE_TRANSPARENT</c> を並べたまま残し、既定の構成で VertMesh.hlsl の構造体のメンバーが存在しない (CF0313) と誤って報告した。
    /// 今いる並べた分岐の条件から値が決まるシンボルは、その値で読む。
    /// </para>
    /// </remarks>
    /// <param name="at">領域の指令名のトークン。</param>
    private bool? ChooseByDefinitionCondition(SymbolCondition defined, ShaderSyntaxToken at)
    {
        SymbolCondition current = CurrentCondition;

        if (defined.IsUnknown || current.IsUnknown)
        {
            return null;
        }

        SymbolCondition enclosing = FixUnmergedSymbols(current);
        SymbolCondition decided = FixUnmergedSymbols(defined).Assume(symbol =>
        {
            SymbolCondition atom = SymbolCondition.Symbol(symbol);

            if (!_options.SymbolConstraints.IsPossible(enclosing.And(atom.Negate())))
            {
                return true;
            }

            if (!_options.SymbolConstraints.IsPossible(enclosing.And(atom)))
            {
                return false;
            }

            return _firmDeclineSites.Contains((at.Source.FilePath, at.Span.Start, symbol)) ? IsPredefined(symbol) : null;
        });

        return decided.IsAlways ? true : decided.IsNever ? false : null;
    }

    /// <summary>
    /// 並べなかった <c>#if</c>・<c>#elif</c> の条件式を評価する間か。立っている間、並べた分岐で定義したマクロの <c>defined</c> は、定義の条件で決める (<see cref="ResolveDefinedOperators"/>)。
    /// </summary>
    private bool _choosingByDefinition;

    /// <summary><see cref="_choosingByDefinition"/> が立っている間の、条件式の指令名のトークン。</summary>
    private ShaderSyntaxToken? _choosingAt;

    /// <summary>並べなかった条件式の <c>defined</c> のうち、定義の条件で決めた名前。決められなかった名前は入らない。</summary>
    private readonly HashSet<string> _chosenByDefinition = new(StringComparer.Ordinal);

    /// <summary>
    /// 条件式を評価する。並べなかった条件式なら、並べた分岐で定義したマクロの <c>defined</c> を、定義の条件で決める。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="choosing">並べなかった条件式で、この木の分岐を選ぶか。</param>
    /// <returns>評価の結果。</returns>
    /// <remarks>
    /// <c>#ifdef</c> と同じ規則で決める (<see cref="ChooseByDefinitionCondition"/>)。<c>#ifdef M</c> と <c>#if defined(M)</c> で選ぶ分岐が食い違うと、
    /// 宣言と使用の片方だけが残る (HDRP の TerrainLitData.hlsl の <c>#if defined(VARYINGS_NEED_TEXCOORD0)</c> と、VaryingMesh.hlsl の <c>#ifdef ATTRIBUTES_NEED_TEXCOORD0</c> のメンバー)。
    /// </remarks>
    /// <param name="at">指令名のトークン。</param>
    private bool EvaluateUnmergedCondition(ImmutableArray<ShaderSyntaxToken> line, bool choosing, ShaderSyntaxToken at)
    {
        _choosingAt = at;
        _chosenByDefinition.Clear();
        _choosingByDefinition = choosing;

        try
        {
            return EvaluateCondition(line);
        }
        finally
        {
            _choosingByDefinition = false;
        }
    }

    /// <summary>
    /// 並べなかった条件式の名前のうち、並べ直しの判断 (<see cref="NoteMergedMacroConditionUse"/>) に渡すもの。
    /// 出現がすべて <c>defined</c> の被演算子で、定義の条件で決めた名前は除く。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <returns>名前。</returns>
    private IEnumerable<string> NamesNotChosenByDefinition(ImmutableArray<ShaderSyntaxToken> line)
    {
        HashSet<string> bare = new(StringComparer.Ordinal);

        for (int i = 0; i < line.Length; i++)
        {
            if (line[i].Kind == ShaderSyntaxKind.IdentifierToken && !IsDefinedOperand(line, i))
            {
                bare.Add(line[i].Text);
            }
        }

        return line
            .Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && (bare.Contains(t.Text) || !_chosenByDefinition.Contains(t.Text)))
            .Select(t => t.Text);
    }

    /// <summary>並べずに展開しているキーワードを、この構成での値で置き換える。</summary>
    /// <param name="condition">対象の条件。</param>
    /// <returns>置き換えた条件。</returns>
    /// <remarks>
    /// 並べるキーワード (<see cref="PreprocessorOptions.BothBranchSymbols"/>) 以外は、この構成では定義されているかが決まっている。
    /// バリアントで有効にしたキーワードや、並べ直しのために外したキーワードがこれにあたる。
    /// </remarks>
    private SymbolCondition FixUnmergedSymbols(SymbolCondition condition)
        => condition.Assume(symbol => _options.BothBranchSymbols.Contains(symbol) ? null : IsPredefined(symbol));

    /// <summary>
    /// 囲む領域のうち、並べずに分岐を選んだ領域の条件のシンボルを、既定の値に決める。
    /// </summary>
    /// <param name="condition">条件。</param>
    /// <returns>決めた条件。そうした領域の中でなければ、そのまま返す。</returns>
    /// <remarks>
    /// <para>
    /// 並べなかった領域の分岐は、マクロ表 (既定の構成) の値で選んでいる。その中の位置では、条件のシンボルは既定の値である。
    /// 決めないと、その位置で使用する、書き分けたマクロの定義を絞れず、通らない定義の複製を残す。
    /// </para>
    /// <para>
    /// Unreal の TSRUpdateHistory.usf は <c>#if CONFIG_SCENE_COLOR_ALPHA</c> (<c>DIM_ALPHA_CHANNEL</c> を見る) の <c>#else</c> で <c>const tsr_halfC ColorNull = ….xxx;</c> と書く。
    /// バリアントの木はこの領域を並べず (外側を並べていない)、<c>#else</c> を選ぶ。文を <c>tsr_halfC</c> の定義ごとに複製すると、
    /// <c>DIM_ALPHA_CHANNEL == 1</c> の <c>float4</c> の複製が残り、<c>float3</c> を代入できないと報告した (CF0410)。
    /// </para>
    /// <para>
    /// <b>今の条件 (並べた分岐や、複製の条件) に現れるシンボルは決めない。</b>
    /// 複製の中では、並べなかった領域の分岐も、複製の条件の下の定義 (差し替えた定義) で選んでいる。既定の値ではない。
    /// HDRP の ShaderPassForward.hlsl の Frag は、仮引数の MOTION_VECTOR_TARGET (_SURFACE_TYPE_TRANSPARENT などで書き分け) のために単位ごとに複製され、
    /// 本体の #ifdef _WRITE_TRANSPARENT_MOTION_VECTOR (並べない) の中で unity_MotionVectorsParams (DOTS で書き分け) を使用する。
    /// _SURFACE_TYPE_TRANSPARENT を既定の値 (無効) に決めると、複製の条件と合わせてどの定義の複製も成り立たなくなり、
    /// 文を複製せずに 1 通りで展開して DOTS_INSTANCING_ON を並べ直していた。
    /// </para>
    /// </remarks>
    private SymbolCondition FixChosenSymbols(SymbolCondition condition)
    {
        HashSet<string>? chosen = null;

        foreach (ConditionalState state in _conditionals)
        {
            if (state.KeptCondition is null && !state.Folded && !state.IsParentSkipping && state.IsConfigurationDependent && state.RegionSymbols.Count > 0)
            {
                (chosen ??= new HashSet<string>(StringComparer.Ordinal)).UnionWith(state.RegionSymbols);
            }
        }

        if (chosen is not null)
        {
            foreach (string symbol in CurrentCondition.EnumerateSymbols())
            {
                chosen.Remove(VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : symbol);
            }
        }

        return chosen is null || chosen.Count == 0
            ? condition
            : condition.Assume(symbol => chosen.Contains(VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : symbol)
                ? IsPredefined(symbol)
                : null);
    }

    /// <summary>並べずに展開しているシンボルが、この構成で成り立つかを判定する。</summary>
    /// <param name="symbol">シンボル。値の条件 (<c>QUALITY==1</c>) のこともある。</param>
    /// <returns>成り立つか。値が整数として読めなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <b>値の条件は、その名前のマクロの値と比較する。</b>
    /// <c>QUALITY==1</c> という名前のマクロは無いので、定義されているかで判定するとどの値の条件も成り立たない。
    /// <c>QUALITY == 1</c> の木で、その値の分岐の定義を消して、定義の無い名前を残した複製を作り、
    /// 「宣言されていない」(CF0310) と報告していた (Unreal の <c>TemporalAA.usf</c>)。
    /// 定義されていない名前は、条件式と同じく 0 と読む。
    /// </remarks>
    private bool? IsPredefined(string symbol)
    {
        if (!VariantValues.TryParseAtom(symbol, out string? name, out int value))
        {
            return _options.PredefinedMacros.ContainsKey(symbol);
        }

        if (!_options.PredefinedMacros.TryGetValue(name, out string? text))
        {
            return value == 0;
        }

        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int defined)
            ? defined == value
            : null;
    }

    /// <summary>キーワードが定義されている条件を求める。</summary>
    /// <param name="symbol">宣言されたキーワード。</param>
    /// <returns>キーワードそのものが有効な条件と、その名前を <c>#define</c> した条件の和。</returns>
    /// <remarks>
    /// <para>
    /// <b>キーワードの名前は、別のキーワードの条件の下で <c>#define</c> されることがある。</b>
    /// HDRP の Lit は、廃止した <c>_ENABLESPECULAROCCLUSION</c> が有効なら
    /// <c>_SPECULAR_OCCLUSION_FROM_BENT_NORMAL_MAP</c> を定義して、新しいコードを通す。
    /// <c>#ifdef _SPECULAR_OCCLUSION_FROM_BENT_NORMAL_MAP</c> の中は、どちらのキーワードでも存在する。
    /// </para>
    /// <para>
    /// キーワードそのものの条件だけを付けると、古いキーワードだけを有効にした構成でその中身が無いことになる。
    /// その構成を別に展開して補っていたが、条件を正しく付ければ要らない。
    /// </para>
    /// </remarks>
    private SymbolCondition SymbolOrDefinition(string symbol)
    {
        SymbolCondition keyword = SymbolCondition.Symbol(symbol);

        // 並べた分岐で #undef したキーワードは、キーワードそのものも定義の 1 つとして縮めてある。
        // 解析しているファイルが並べた分岐で #undef したキーワードも同じである (ForgetConditionalDefinitions)。
        if ((_headerDefinitions.TryGetValue(symbol, out ConditionalDefinitions? recorded) && recorded.IncludesKeyword && IsCurrent(symbol, recorded))
            || _rootKeywordDefinitions.Contains(symbol))
        {
            return GetDefinedCondition(symbol) ?? SymbolCondition.Never;
        }

        return GetDefinedCondition(symbol) is { } defined ? keyword.Or(defined) : keyword;
    }

    /// <summary>キーワードを値として読む (<c>#if X</c>) ときに、0 でない条件を求める。</summary>
    /// <param name="symbol">宣言されたキーワード。</param>
    /// <returns>
    /// <c>#define</c> した構成では、その定義の値が 0 でない条件。<c>#define</c> していない構成では、キーワードそのものが有効な条件。
    /// 定義の値が整数に評価できなければ、<see cref="SymbolOrDefinition"/> (定義されているか) と同じ。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>値として読むときは、<c>#define</c> した値を見る。</b>
    /// Unreal の MobileBasePassPixelShader.usf は、エンジンが定義する <c>MOBILE_TRANSLUCENT_COLOR_TRANSMITTANCE_DUAL_SRC_BLENDING</c> などを、
    /// 色を透過しないマテリアルの分岐 (<c>#else</c>) で 0 に定義し直す。以前は定義されているかで読み、その分岐でも <c>#if</c> が成り立つことにした。
    /// 定義し直した 3 つのマクロの分岐がどれも成り立ち、<c>OutColor</c> を仮引数と局所変数の両方に宣言したと報告していた (CF0314)。
    /// </para>
    /// <para><c>defined(X)</c> と <c>#ifdef X</c> は、これまでどおり定義されているかで読む。</para>
    /// </remarks>
    private SymbolCondition SymbolValueOrDefinition(string symbol)
    {
        if ((_headerDefinitions.TryGetValue(symbol, out ConditionalDefinitions? recorded) && recorded.IncludesKeyword && IsCurrent(symbol, recorded))
            || GetDefinedCondition(symbol) is not { IsUnknown: false, IsNever: false } defined)
        {
            return SymbolOrDefinition(symbol);
        }

        SymbolCondition value = SymbolCondition.Never;
        IEnumerable<(SymbolCondition Condition, MacroDefinition Definition)> written =
            (recorded?.Definitions ?? []).Select(d => (d.Condition, d.Definition))
                .Concat(_conditionalMacros.TryGetValue(symbol, out List<ConditionalMacro>? root) ? root.Select(d => (d.Condition, d.Definition)) : []);

        foreach ((SymbolCondition condition, MacroDefinition definition) in written)
        {
            if (definition.IsFunctionLike || !TryEvaluateInteger(definition.Body, out int number, out _))
            {
                return SymbolOrDefinition(symbol);
            }

            if (number != 0)
            {
                value = value.Or(condition);
            }
        }

        // 解析しているファイルが並べた分岐で #undef したキーワードは、キーワードそのもの (値 1) も定義に含めてある (ForgetConditionalDefinitions)。
        return defined.IsAlways || _rootKeywordDefinitions.Contains(symbol) ? value : SymbolCondition.Symbol(symbol).And(defined.Negate()).Or(value);
    }

    /// <summary>その名前が、構成によって定義が変わるものかを判定する。</summary>
    /// <param name="name">条件やマクロの本体に現れた名前。</param>
    /// <returns>変わるなら <see langword="true"/>。</returns>
    /// <remarks>
    /// 宣言されたシンボル (<see cref="PreprocessorOptions.ConfigurationSymbols"/> ほか) と、
    /// 構成によって定義が変わるマクロ (構成で変わる分岐の中で定義されたもの、
    /// そうした分岐の中でだけ定義されたと覚えているもの) が該当する。
    /// <para>
    /// <b>並べた分岐で定義して <c>#undef</c> し、今はどの構成でも定義されていない名前は該当しない。</b>
    /// Unity の Debug.hlsl は、並べた分岐 (<c>DEBUG_DISPLAY</c>) の中で取り込まれ、<c>#define x 1</c> / … / <c>#undef x</c> と書く。
    /// 以前はこの <c>x</c> を構成で変わる名前と数え、URP の ParticlesUnlitInput.hlsl の <c>#define CAMERA_NEAR_FADE _CameraFadeParams.x</c> も構成で変わるマクロにした。
    /// それを使用する <c>#if defined(_FADING_ON)</c> などの領域を並べず (CallsConfigurationDependentMacro)、構成ごとに展開していた。
    /// </para>
    /// </remarks>
    private bool IsConfigurationDependentName(string name)
        => _options.ConfigurationSymbols.Contains(name)
           || _options.DeclaredSymbols.Contains(name)
           || _options.BothBranchSymbols.Contains(name)
           || _options.IncludedDeclaredSymbols.Contains(name)
           || IsConditionallyDefined(name)
           || (GetDefinedCondition(name) is { IsAlways: false } defined && !(defined.IsNever && !_macros.ContainsKey(name)));

    /// <summary>その名前が、どの構成でも定義されているマクロかを判定する。値は構成で変わってもよい。</summary>
    /// <param name="name">名前。</param>
    /// <returns>どの構成でも定義されていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 本体が構成で変わる名前を参照するマクロ (<c>#define GBUFFERMATERIAL_COUNT (4 + GBUFFERMATERIAL_SHADOWMASK)</c>) は、構成で変わるマクロに数える
    /// (<see cref="AddConditionallyDefined"/>)。値は変わるが、定義されているかは変わらない。
    /// </para>
    /// <para>
    /// 今の定義が構成で変わる条件の外にあり (<see cref="MacroDefinition.IsDefinedOutsideBranches"/>)、
    /// 並べた分岐での定義・削除の記録 (<see cref="GetDefinedCondition"/>) と、並べなかった領域での定義・削除の記録 (<see cref="_unmergedChoiceSymbols"/>) が存在しないものに限る。
    /// キーワード (宣言されたシンボル) は対象にしない。
    /// </para>
    /// </remarks>
    private bool IsDefinedInEveryConfiguration(string name)
        => !_options.ConfigurationSymbols.Contains(name)
           && !_options.DeclaredSymbols.Contains(name)
           && !_options.BothBranchSymbols.Contains(name)
           && !_options.IncludedDeclaredSymbols.Contains(name)
           && _macros.TryGetValue(name, out MacroDefinition? macro)
           && macro.IsDefinedOutsideBranches
           && !_unmergedChoiceSymbols.ContainsKey(name)
           && !_unmergedDefinitionSymbols.ContainsKey(name)
           && GetDefinedCondition(name) is null or { IsAlways: true };

    /// <summary>その行が、構成によって定義が変わる名前を参照しているかを判定する。</summary>
    /// <param name="line">条件式の行か、マクロの本体。</param>
    /// <returns>参照していれば <see langword="true"/>。</returns>
    private bool ReferencesConfigurationDependentName(IEnumerable<ShaderSyntaxToken> line)
        => line.Any(token => token.Kind == ShaderSyntaxKind.IdentifierToken && IsConfigurationDependentName(token.Text));

    /// <summary>マクロの本体が、構成によって定義が変わる名前を参照しているかを判定する。仮引数の名前は数えない。</summary>
    /// <param name="definition">マクロの定義。</param>
    /// <returns>参照していれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 仮引数は、呼び出したときの実引数に置き換わる。別の場所で条件付きで定義した同じ名前のマクロとは関係が無い。
    /// 以前は #define の行の全体 (仮引数の並びを含む) で調べ、URP の GBufferCommon.hlsl の <c>#define GBUFFER_IDX_AFTER(x) GBUFFER_IDX_AFTER_ ## x</c> を、
    /// どこかで条件付きで定義した <c>x</c> を参照すると数えていた。それを使用する GBufferOutput.hlsl の <c>DECL_OPT_GBUFFER_TARGET</c> も構成で変わるマクロになり、
    /// 構造体のメンバーの <c>#if defined(GBUFFER_FEATURE_SHADOWMASK)</c> などを並べず、構成ごとに展開していた。
    /// </remarks>
    private bool BodyReferencesConfigurationDependentName(MacroDefinition definition)
        => definition.Body.Any(token => token.Kind == ShaderSyntaxKind.IdentifierToken
                                        && !definition.Parameters.Contains(token.Text)
                                        && IsConfigurationDependentName(token.Text));

    /// <summary>その行が、構成によって定義が変わるマクロ (宣言されたシンボルを除く) を参照しているかを判定する。</summary>
    /// <param name="line">条件式の行。</param>
    /// <returns>参照していれば <see langword="true"/>。</returns>
    private bool ReferencesConfigurationDependentMacro(IEnumerable<ShaderSyntaxToken> line)
        => line.Any(token => token.Kind == ShaderSyntaxKind.IdentifierToken
                             && (IsConditionallyDefined(token.Text)
                                 || GetDefinedCondition(token.Text) is { IsAlways: false }));

    /// <summary>
    /// 今の領域の条件が、並べた分岐で定義した、構成によって定義が変わるマクロを見るか。並べるかを決める間だけ立てる (<see cref="CanMerge"/>)。
    /// </summary>
    private bool _conditionReadsMergedMacro;

    /// <summary>
    /// 条件式の行が、並べた分岐で定義した、構成によって定義が変わるマクロを見るかを判定する。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <returns>見ていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 並べなかった領域がこうしたマクロで分岐を選ぶと、定義の条件のシンボルを並べ直す (<see cref="NoteMergedMacroConditionUse"/>)。
    /// </remarks>
    private bool ReadsConfigurationDependentMergedMacro(IEnumerable<ShaderSyntaxToken> line)
        => _mergedMacros.Count > 0
           && line.Any(token => token.Kind == ShaderSyntaxKind.IdentifierToken && IsConfigurationDependentMergedMacro(token.Text));

    /// <summary>並べた分岐で定義した、構成によって定義が変わるマクロかを判定する。</summary>
    /// <param name="name">名前。</param>
    /// <returns>そうしたマクロなら <see langword="true"/>。</returns>
    private bool IsConfigurationDependentMergedMacro(string name)
        => _mergedMacros.ContainsKey(name) && !IsSameInEveryConfiguration(name);

    /// <summary>
    /// 条件式の行が、この構成での値でしか読めないマクロを参照しているかを判定する。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <returns>参照していれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>どの構成でも同じ本体で定義したマクロは、本体を条件として読む</b> (<see cref="ReadMacroBodyCondition"/>)。
    /// 本体がキーワードを参照していても、読んだ条件がどの構成についても成り立つので、この構成の値にすぎないものではない。
    /// </para>
    /// <para>
    /// 構成によらない条件か (<c>isStatic</c>) を決めるのに使う。以前は <see cref="ReferencesConfigurationDependentMacro"/> で決め、
    /// <c>#define INTRINSICS (PIXEL_PROGRAMMABLE &amp;&amp; MESH_SHADER)</c> (<c>MESH_SHADER</c> は 0) の <c>#if INTRINSICS</c> を、本体を読んで「決して成り立たない」と分かっても
    /// 構成によって変わる連なりとした。続く <c>#elif EXPORT</c> を最初の分岐として並べられず、行に書かれた名前 (<c>EXPORT</c>) に
    /// キーワードが無いので構成も作らず、その分岐はどの木にも載らなかった (Unreal の NaniteRasterizer.usf の <c>VSOut</c>)。
    /// </para>
    /// <para>
    /// <b><c>defined</c> の被演算子は、定義の条件がシンボルの条件として読めれば数えない。</b>条件は、その名前が定義される条件として読んでいる (<see cref="GetDefinedCondition"/>)。
    /// 構成で定義が変わるのに定義の条件が「常に」「決して」になるマクロは数える。並べなかった領域の中で定義していて、記録の条件はこの構成のものでしかない
    /// (Unreal の TemporalAA.usf の <c>#if !AA_UPSAMPLE</c> / <c>#define AA_PRECACHE_SCENE_DEPTH 2</c>。<c>AA_UPSAMPLE</c> はパスの種類で変わる)。
    /// HDRP の BuiltinUtilities.hlsl の <c>#if (SHADERPASS == SHADERPASS_MOTION_VECTORS) || defined(_WRITE_TRANSPARENT_MOTION_VECTOR)</c> は、
    /// モーションベクトルのパスでは「常に成り立つ」と読める。数えると構成によらない条件とせず、その場のマクロ表で分岐を選んだとして
    /// <c>_WRITE_TRANSPARENT_MOTION_VECTOR</c> の定義の条件のシンボル (_SURFACE_TYPE_TRANSPARENT など) を並べ直していた。
    /// </para>
    /// </remarks>
    private bool ReferencesValueOnlyMacro(ImmutableArray<ShaderSyntaxToken> line)
    {
        for (int i = 0; i < line.Length; i++)
        {
            ShaderSyntaxToken token = line[i];

            if (token.Kind == ShaderSyntaxKind.IdentifierToken
                && (IsConditionallyDefined(token.Text) || GetDefinedCondition(token.Text) is { IsAlways: false })
                && !IsReadThroughBody(token.Text, depth: 0)
                && !(IsDefinedOperand(line, i) && GetDefinedCondition(token.Text) is { IsUnknown: false, IsAlways: false, IsNever: false }))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 名前が、条件の中でどの構成についても読める形かを判定する。キーワード・値を持つシンボル・構成によらないマクロと、
    /// それだけを参照する本体を、どの構成でも同じに定義したマクロか、定義ごとに書き分けたマクロである。
    /// </summary>
    /// <param name="name">名前。</param>
    /// <param name="depth">本体をたどった深さ。</param>
    /// <returns>読める形であれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <b>定義ごとに値を読むマクロ (<see cref="ReadMacroValueAtom"/>) も、どの定義の本体も読める形なら読める。</b>
    /// Unreal の頂点ファクトリの分岐の中の <c>#if NEEDS_PER_INSTANCE_PARAMS</c> は、本体が参照する <c>USE_INSTANCE_CULLING</c> (生成物で頂点ファクトリごとに書き分けた) を
    /// 定義ごとの値で読み、「決して成り立たない」と分かる。以前はこの構成の値でしか読めないとして構成によらない条件とせず、
    /// その場の値で式を評価して、頂点ファクトリを並べ直していた。
    /// </remarks>
    private bool IsReadThroughBody(string name, int depth)
    {
        if (_options.BothBranchSymbols.Contains(name)
            || _options.ValueSymbols.ContainsKey(name)
            || name == "defined"
            || !(IsConditionallyDefined(name) || GetDefinedCondition(name) is { IsAlways: false }))
        {
            return true;
        }

        if (depth >= MaxConditionMacroDepth)
        {
            return false;
        }

        if (_macros.TryGetValue(name, out MacroDefinition? macro)
            && !macro.IsFunctionLike
            && !HasDefinedWithoutOperand(macro.Body)
            && IsDefinedSameInEveryConfiguration(name, macro)
            && IsBodyReadThrough(macro))
        {
            return true;
        }

        // 条件付きで書き分けたマクロは、定義ごとに値を読む (ReadMacroValueAtom)。どの定義の本体も読める形なら、どの構成についても読める。
        return GetHoistableDefinitions(name, checkCallForm: false, anyCount: true, inCondition: true) is { } definitions
               && definitions.TrueForAll(d => d.Definition is null
                                              || (!d.Definition.IsFunctionLike && !HasDefinedWithoutOperand(d.Definition.Body) && IsBodyReadThrough(d.Definition)));

        bool IsBodyReadThrough(MacroDefinition definition)
            => definition.Body.All(token => token.Kind != ShaderSyntaxKind.IdentifierToken || IsReadThroughBody(token.Text, depth + 1));
    }

    /// <summary>今の位置が、構成によって結果が変わる条件の中にあるかどうか。</summary>
    private bool IsInConfigurationDependentBranch
        => _conditionals.Any(state => state.IsConfigurationDependent);

    /// <summary>
    /// 今の位置が、構成によらない条件のために読み飛ばしている分岐の中にあるかどうか。
    /// </summary>
    /// <param name="depth">見る外側の条件の数。</param>
    /// <returns>読み飛ばしていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// そこにあるコードは、どの構成でも読まれない (別のプラットフォーム向けのコードなど)。
    /// その中のシンボルの条件を「並べられなかった」と数えても、構成ごとに展開し直して読めるものは無い。
    /// </remarks>
    private bool IsInStaticSkippedBranch(int depth)
    {
        for (int i = 0; i < depth && i < _conditionals.Count; i++)
        {
            ConditionalState state = _conditionals[i];

            if (state.IsImpossibleBranch
                || (state.KeptCondition is null && !state.IsConfigurationDependent && !state.IsBranchActive))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>今の領域を並べられない理由を求める。</summary>
    /// <param name="layout">領域の形。</param>
    /// <param name="end">領域の終了位置 (この位置は含まない)。</param>
    /// <param name="directive">指令名のトークン。</param>
    /// <param name="condition">最初の分岐の条件。</param>
    /// <returns>並べられない理由。並べてよければ <see langword="null"/>。</returns>
    private BothBranchDeclineReason? FindDeclineReason(
        ConditionalRegionLayout layout,
        int end,
        ShaderSyntaxToken directive,
        SymbolCondition condition)
    {
        if (!CurrentSource.IsFile)
        {
            return BothBranchDeclineReason.NotInFile;
        }

        // 構成によらない外側の条件は、どの構成でも同じ分岐を通る。並べる妨げにならない。
        if (_conditionals.Any(state => state.KeptCondition is null && state.IsConfigurationDependent))
        {
            return BothBranchDeclineReason.OuterNotMerged;
        }

        if (!CanMerge(layout, CurrentSource.Index, end) && !IsReincludedGuardRegion(directive, CurrentSource.Index, end))
        {
            return layout switch
            {
                ConditionalRegionLayout.DefinesMacros => BothBranchDeclineReason.RegionDefinesMacros,
                ConditionalRegionLayout.SwitchesIncludes => BothBranchDeclineReason.RegionSwitchesIncludes,
                ConditionalRegionLayout.Unterminated => BothBranchDeclineReason.RegionUnterminated,
                _ when _rewriteDecline is { } rewrite && ReferenceEquals(rewrite.Directive, directive) => rewrite.Reason,
                _ => BothBranchDeclineReason.RegionNotSelfContained,
            };
        }

        if (FollowsUnmergedIfStatement(CurrentSource.Tokens, CurrentSource.Index))
        {
            return BothBranchDeclineReason.RegionNotSelfContained;
        }

        return CallsConfigurationDependentMacro(
                CurrentSource.Index,
                end,
                CurrentCondition.And(condition),
                _unmergedDefinitionSymbols.Count == 0 && _unmergedChoiceSymbols.Count == 0 ? null : CollectMergingSymbols(directive, condition, CurrentSource.Index, end))
            ? BothBranchDeclineReason.CallsConfigurationDependentMacro
            : null;
    }

    /// <summary>並べなかった、構成で分岐が変わる領域の <c>#endif</c> の指令名のトークン (<see cref="FollowsUnmergedIfStatement"/>)。</summary>
    private readonly HashSet<ShaderSyntaxToken> _unmergedRegionEnds = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// <c>else</c> で始まる分岐を持つ領域が、並べなかった領域を含む <c>if</c> 文の続きかを判定する。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start"><c>#if</c> の行の次のトークンの位置。</param>
    /// <returns>並べなかった領域を含む <c>if</c> 文の続きであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b><c>else</c> で始まる分岐は、前の <c>if</c> 文の終わりの形によって、文として成り立つかが変わる。</b>
    /// Unreal の MotionBlurApply.usf は、<c>if (bSkip) { … }</c> の後ろを次のように書き分ける。
    /// </para>
    /// <code>
    /// #if DIM_TILE_CLASSIFICATION == FILTER_TILE_CLASSIFY_GATHER_HALF_RES || …
    /// else
    /// #else
    /// else if (bFastPath)
    /// #endif
    /// { … }
    /// #if DIM_TILE_CLASSIFICATION == FILTER_TILE_CLASSIFY_SCATTER_AS_GATHER_1_VELOCITY_HALF_RES || …
    /// else
    /// { … }
    /// #endif
    /// </code>
    /// <para>
    /// 最初の領域は並べず、既定の構成の分岐 (<c>else</c>) だけを残す。
    /// 後ろの領域を並べると <c>else { … } else { … }</c> が続き、構文として成り立たない。
    /// 以前は後ろの領域が構成で定義の変わるマクロを呼ぶため並べておらず、表に出ていなかった。
    /// </para>
    /// <para>
    /// 領域の手前から、括弧の釣り合う範囲を <c>if</c> 文の始まりまで戻り、並べなかった領域の <c>#endif</c> を探す。
    /// 前の文の終わり (<c>;</c>)、囲むブロックの始まり、<c>else</c> の付かない <c>if</c> のどれかで探すのをやめる。
    /// </para>
    /// </remarks>
    private bool FollowsUnmergedIfStatement(ImmutableArray<ShaderSyntaxToken> tokens, int start)
    {
        if (_unmergedRegionEnds.Count == 0 || !ConditionalRegionScanner.StartsWithElse(tokens, start))
        {
            return false;
        }

        int depth = 0;

        for (int i = start - 1; i >= 0 && start - i <= MaxIfStatementLookBack; i--)
        {
            ShaderSyntaxToken token = tokens[i];
            bool inDirective = i > 0 && tokens[i - 1].Kind == ShaderSyntaxKind.HashToken && tokens[i - 1].IsAtLineStart;

            if (inDirective)
            {
                if (depth == 0 && _unmergedRegionEnds.Contains(token))
                {
                    return true;
                }

                continue;
            }

            switch (token.Kind)
            {
                case ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken:
                    depth++;
                    break;

                case ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken:
                    if (--depth < 0)
                    {
                        return false;
                    }

                    break;

                case ShaderSyntaxKind.SemicolonToken when depth == 0:
                    return false;

                case ShaderSyntaxKind.IdentifierToken when depth == 0 && token.TextIs("if") && !IsPrecededByElse(tokens, i):
                    return false;

                default:
                    break;
            }
        }

        return false;

        static bool IsPrecededByElse(ImmutableArray<ShaderSyntaxToken> tokens, int index)
            => index > 0 && tokens[index - 1].Kind == ShaderSyntaxKind.IdentifierToken && tokens[index - 1].TextIs("else");
    }

    /// <summary><see cref="FollowsUnmergedIfStatement"/> が <c>if</c> 文の始まりを探して戻るトークンの数の上限。</summary>
    private const int MaxIfStatementLookBack = 8192;

    /// <summary>
    /// 今の位置に至る条件。宣言されたシンボルで表す。
    /// </summary>
    /// <remarks>
    /// 読み飛ばしている分岐の中でも求まる。<c>#define</c> を条件付きで覚えるのに使う
    /// (<see cref="RecordConditionalDefinition"/>)。
    /// </remarks>
    private SymbolCondition CurrentPathCondition
    {
        get
        {
            SymbolCondition path = SymbolCondition.Always;

            foreach (ConditionalState state in _conditionals)
            {
                path = path.And(state.PathBranch);
            }

            return path;
        }
    }

    /// <summary>
    /// その形の領域を並べてよいかを判定する。
    /// </summary>
    /// <param name="layout">領域の形。</param>
    /// <param name="start">領域の開始位置。</param>
    /// <param name="end">領域の終了位置 (この位置は含まない)。</param>
    /// <returns>並べてよければ <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>分岐の中で定義したマクロは、並べるとどの構成でも定義されたことになる。</b>
    /// マクロ表は 1 つしかなく、展開も 1 回しか行わないためである。
    /// 条件の中でしか使わないマクロなら、その定義がある条件として読めるので害が無い
    /// (<see cref="GetDefinedCondition"/>)。
    /// </para>
    /// <para>
    /// コードの中で使われていれば、その展開はどれか 1 つの構成のものになる。
    /// 取り込むヘッダが使っているかどうかは、この時点では分からない。
    /// 実際に展開されたら、そのときに後戻りする (<see cref="NoteMergedMacroUse"/>)。
    /// </para>
    /// <para>
    /// <b>領域の条件が、並べた分岐で定義した、構成によって定義が変わるマクロを見るなら、コードで使用するマクロを書き分けていても並べる</b> (<see cref="_conditionReadsMergedMacro"/>)。
    /// 並べなければ、条件を読んだ時点で定義の条件のシンボルを並べ直す (<see cref="NoteMergedMacroConditionUse"/>) ので、並べても悪くならない。
    /// 並べると、中の定義は並べた分岐の条件付きで記録され、使用する文を定義ごとに複製できる。
    /// URP の GBufferCommon.hlsl の <c>#if defined(GBUFFER_FEATURE_DEPTH)</c> (<c>_RENDER_PASS_ENABLED</c> から派生) は、
    /// 2 度定義する <c>GBUFFER_IDX_R_RENDERING_LAYERS</c> を同じ領域の <c>#define</c> の本体で使用するので並べず、<c>_RENDER_PASS_ENABLED</c> を並べ直していた。
    /// </para>
    /// </remarks>
    private bool CanMerge(ConditionalRegionLayout layout, int start, int end)
        => layout switch
        {
            ConditionalRegionLayout.Mergeable => true,
            ConditionalRegionLayout.DefinesMacros => DefinesOnlyConditionMacros(start, end) || CanMergeWithHoisting(start, end) || _conditionReadsMergedMacro,

            // 取り込みの中身は、並べるかを決める時点では読んでいない。
            // ヘッダが定義したマクロがコードとして使われたら、そのときに並べ直す。
            ConditionalRegionLayout.SwitchesIncludes =>
                _options.MergeSwitchedIncludes && (DefinesOnlyConditionMacros(start, end) || CanMergeWithHoisting(start, end, allowIncludes: true)),
            _ => false,
        };

    /// <summary>
    /// その領域が、並べた分岐の中で最初に取り込んだヘッダを、もう一度取り込んだときのインクルードガードかを判定する。
    /// </summary>
    /// <param name="directive">指令名のトークン。</param>
    /// <param name="start">領域の開始位置 (最初の分岐の先頭)。</param>
    /// <param name="end">領域の終了位置 (<c>#endif</c> の行の次)。</param>
    /// <returns>インクルードガードの場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>インクルードガードの領域は、取り込みを切り替えていても、コードで使用するマクロを書き分けていても並べる。</b>
    /// 最初の取り込みが並べた分岐 (<c>#if defined(DEBUG_DISPLAY)</c>) の中にあると、2 度目の取り込みのガードの条件は
    /// 「最初の取り込みが無かった構成」(<c>!DEBUG_DISPLAY</c>) になる。中身は最初の取り込みと同じ記述なので、
    /// 中で定義するマクロも同じ本体になり、2 つの取り込みの定義を合わせると、どの構成でも同じ定義になる (<see cref="IsSameInEveryConfiguration"/>)。
    /// 以前は、取り込みを切り替える領域 (<c>RegionSwitchesIncludes</c>) として並べず、ヘッダの中のほかの領域もすべて並べなかった
    /// (URP の DebuggingCommon.hlsl が <c>DEBUG_DISPLAY</c> の中で取り込む Debug.hlsl、GlobalIllumination.hlsl、RealtimeLights.hlsl)。
    /// </para>
    /// <para>
    /// 次の形に限る: ファイルの最初の指令が <c>#ifndef NAME</c>、その次の行が <c>#define NAME</c>、対応する <c>#endif</c> の後ろにトークンが存在しない、
    /// <c>NAME</c> の定義はどれもこのファイルのもの。解析しているファイルは対象にしない (取り込まれるヘッダではない)。
    /// </para>
    /// </remarks>
    private bool IsReincludedGuardRegion(ShaderSyntaxToken directive, int start, int end)
    {
        TokenSource source = CurrentSource;
        ImmutableArray<ShaderSyntaxToken> tokens = source.Tokens;

        if (!source.IsFile
            || directive.Text != "ifndef"
            || IsInRootFile(directive)
            || directive.Source.FilePath is not { } file
            || tokens.Length < 3
            || !ReferenceEquals(tokens[1], directive)
            || tokens[2].Kind != ShaderSyntaxKind.IdentifierToken
            || start + 2 >= tokens.Length
            || !IsDirectiveAt(tokens, start)
            || tokens[start + 1].Text != "define"
            || tokens[start + 2].Text != tokens[2].Text)
        {
            return false;
        }

        for (int i = end; i < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.EndOfFileToken)
            {
                return false;
            }
        }

        string name = tokens[2].Text;
        bool any = false;

        if (_headerDefinitions.TryGetValue(name, out ConditionalDefinitions? header))
        {
            foreach (ConditionalDefinition definition in header.Definitions)
            {
                any = true;

                if (!string.Equals(definition.Definition.NameToken.Source.FilePath, file, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        if (_conditionalMacros.TryGetValue(name, out List<ConditionalMacro>? root))
        {
            foreach (ConditionalMacro definition in root)
            {
                any = true;

                if (!string.Equals(definition.Definition.NameToken.Source.FilePath, file, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return any;
    }

    /// <summary>
    /// その領域が定義するマクロが、条件の中でしか使われていないかを判定する。
    /// </summary>
    /// <param name="start">領域の開始位置。</param>
    /// <param name="end">領域の終了位置 (この位置は含まない)。</param>
    /// <returns>条件の中でしか使われていなければ <see langword="true"/>。</returns>
    private bool DefinesOnlyConditionMacros(int start, int end)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = CurrentSource.Tokens;
        HashSet<string> usedInCode = GetNamesUsedInCode(tokens);
        Dictionary<string, int> defineCounts = GetDefineCounts(tokens);

        for (int i = start; i < end && i < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.HashToken
                || !tokens[i].IsAtLineStart
                || i + 2 >= tokens.Length
                || tokens[i + 1].Kind != ShaderSyntaxKind.IdentifierToken
                || tokens[i + 1].Text is not ("define" or "undef")
                || tokens[i + 2].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            // コードで使うマクロでも、このファイルで 1 度しか定義していなければ並べてみる。
            // 定義した分岐の中でしか使わないなら、並べても展開は変わらない。
            // そうでない使い方が見つかれば、展開のときに並べ直す (NoteMergedMacroUse)。
            if (usedInCode.Contains(tokens[i + 2].Text)
                && (tokens[i + 1].Text == "undef" || defineCounts.GetValueOrDefault(tokens[i + 2].Text) != 1))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// コードと、コードで使うマクロの書き分けが同じ分岐にある領域を、並べてよいかを判定する。
    /// </summary>
    /// <param name="start">領域の開始位置。</param>
    /// <param name="end">領域の終了位置 (この位置は含まない)。</param>
    /// <param name="allowIncludes">
    /// <c>#include</c> を含む領域も対象にするか。取り込みを切り替える領域 (<see cref="ConditionalRegionLayout.SwitchesIncludes"/>) で使用する。
    /// 取り込んだヘッダが定義したマクロをコードで使用すれば、展開のときに並べ直す (<see cref="NoteMergedMacroUse"/>)。
    /// </param>
    /// <returns>並べてよければ <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <code>
    /// #ifdef _ALPHATEST_ON
    /// #define CLIP_BODY { clip(v - _Cutoff); }
    /// float _Cutoff;                 // #define 以外のコード
    /// #else
    /// #define CLIP_BODY ;
    /// #endif
    /// </code>
    /// <b>並べても、マクロを使う文は定義ごとに複製するので、どれか 1 つの構成の展開にはならない。</b>
    /// 定義はどの分岐のものも条件付きで覚えてある (<see cref="RecordConditionalDefinition"/>)。
    /// 複製できない使い方 (別のマクロの本体の中、並べた分岐の中、複製を諦めた文) が見つかれば、
    /// 展開のときにそのシンボルを並べ直す (<see cref="NoteMergedMacroUse"/>)。以前と同じ構成ごとの展開に戻るだけである。
    /// </para>
    /// <para>
    /// 以前はこの領域を並べず、構成ごとに展開していた。文の種類が構成で変わる箇所は CF0103 になっていた。
    /// <c>#define</c> しか無い領域は、並べずに巻き上げで補えたかを後で決める (<see cref="FindHoistableDefinitions"/>) ので、ここでは扱わない。
    /// <c>#undef</c> がある領域は扱わない。並べた分岐の <c>#undef</c> は、後ろの分岐のマクロ表を変えてしまう。
    /// ただし取り込みを切り替える領域では、消した名前を領域の後ろのコードで使用しなければ扱う (<see cref="IsUsedInCodeAfter"/>)。
    /// </para>
    /// <para>
    /// 取り込んだヘッダの領域も並べる。ヘッダの定義も、並べた分岐の条件と本体を付けて覚える (<see cref="RecordHeaderDefinition"/>)。
    /// </para>
    /// <para>
    /// 入れ子の <c>#if</c> がある領域も並べる。並べた分岐を入れ子の <c>#if</c> が区切っても、
    /// 分岐全体の範囲を記録するので、分岐をまたぐノードにも条件が付く (CloseBranchRange)。
    /// </para>
    /// </remarks>
    private bool CanMergeWithHoisting(int start, int end, bool allowIncludes = false)
    {
        TokenSource source = CurrentSource;
        ImmutableArray<ShaderSyntaxToken> tokens = source.Tokens;

        if (!IsHoistingEnabled || start >= tokens.Length)
        {
            return false;
        }

        bool hasCode = false;

        for (int i = start; i < end && i < tokens.Length; i = SkipToNextLine(tokens, i))
        {
            if (tokens[i].Kind == ShaderSyntaxKind.EndOfFileToken)
            {
                break;
            }

            if (tokens[i].Kind != ShaderSyntaxKind.HashToken || !tokens[i].IsAtLineStart)
            {
                hasCode = true;
                continue;
            }

            if (i + 1 < tokens.Length
                && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                && tokens[i + 1].Text is "undef" or "include")
            {
                // #undef は、取り込みを切り替える領域で、消した名前を領域の後ろのコードで使用しない場合だけ認める (IsUsedInCodeAfter)。
                if (!allowIncludes
                    || (tokens[i + 1].Text == "undef"
                        && (i + 2 >= tokens.Length || IsUsedInCodeAfter(tokens, SkipToNextLine(tokens, i), end, tokens[i + 2].Text))))
                {
                    return false;
                }

                hasCode |= tokens[i + 1].Text == "include";
            }
        }

        return hasCode;
    }

    /// <summary>領域の残りのコード (指令の行の外) で、その名前を使用するかを判定する。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start">調べ始める位置。</param>
    /// <param name="end">領域の終了位置 (この位置は含まない)。</param>
    /// <param name="name">名前。</param>
    /// <returns>使用すれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>並べた分岐の <c>#undef</c> は、同じ領域の後ろの分岐を処理するときのマクロ表も変える。</b>
    /// 後ろの分岐が、定義し直す前にその名前をコードで使用すると、消えた名前のまま展開する。
    /// 定義は条件付きで覚えるので (ForgetHeaderDefinition は定義の条件を縮める)、領域の外の使用は定義ごとに複製するか並べ直す。
    /// </para>
    /// <para>
    /// UnityInstancing.hlsl の <c>#if defined(UNITY_DOTS_INSTANCING_ENABLED)</c> / <c>#undef UNITY_MATRIX_M</c> / <c>#define UNITY_MATRIX_M …</c> /
    /// <c>#else</c> / <c>#undef UNITY_MATRIX_M</c> / <c>#define UNITY_MATRIX_M …</c> / <c>#endif</c> は、どちらの分岐も定義し直すだけで、コードでは使用しない。
    /// 指令の行 (<c>#define</c> の本体を含む) に現れる名前は数えない。本体は使用する位置で展開する。
    /// </para>
    /// </remarks>
    private static bool IsUsedInCodeAfter(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end, string name)
    {
        for (int i = start; i < end && i < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.HashToken && tokens[i].IsAtLineStart)
            {
                i = SkipToNextLine(tokens, i) - 1;
                continue;
            }

            if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i].Text == name)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>そのトークン列の中で、名前ごとに <c>#define</c> した回数を数える。</summary>
    /// <param name="tokens">対象のトークン列。</param>
    /// <returns>名前と回数。</returns>
    private Dictionary<string, int> GetDefineCounts(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        if (_defineCounts.TryGetValue(tokens, out Dictionary<string, int>? counts))
        {
            return counts;
        }

        counts = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.HashToken
                && tokens[i].IsAtLineStart
                && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                && tokens[i + 1].Text == "define"
                && tokens[i + 2].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                counts[tokens[i + 2].Text] = counts.GetValueOrDefault(tokens[i + 2].Text) + 1;
            }
        }

        _defineCounts[tokens] = counts;
        return counts;
    }

    /// <summary>
    /// そのトークン列の中で、条件以外の場所に現れる名前を集める。
    /// </summary>
    /// <param name="tokens">対象のトークン列。</param>
    /// <returns>コードやマクロの本体に現れる名前。</returns>
    /// <remarks>
    /// <para>
    /// <c>#if</c> 系の行に現れる名前は、条件としての使用である。
    /// <c>#define</c> / <c>#undef</c> の直後の名前は、定義する名前そのものである。
    /// それ以外はすべてコードとして数える。マクロの本体は展開されてコードになるためである。
    /// </para>
    /// <para>1 つのトークン列につき 1 回だけ数える。領域ごとに数え直すと走査が二乗になる。</para>
    /// </remarks>
    private HashSet<string> GetNamesUsedInCode(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        if (_namesUsedInCode.TryGetValue(tokens, out HashSet<string>? names))
        {
            return names;
        }

        names = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.HashToken
                && tokens[i].IsAtLineStart
                && i + 1 < tokens.Length
                && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                string directive = tokens[i + 1].Text;

                if (directive is "if" or "ifdef" or "ifndef" or "elif" or "else" or "endif" or "undef" or "pragma")
                {
                    // 行の終わりまで、コードとしての使用ではない。
                    i = SkipToNextLine(tokens, i) - 1;
                    continue;
                }

                if (directive == "define")
                {
                    // 定義する名前そのものは使用ではない。本体はコードとして数える。
                    i += 2;
                    continue;
                }
            }

            if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                names.Add(tokens[i].Text);
            }
        }

        _namesUsedInCode[tokens] = names;
        return names;
    }

    /// <summary>次の行の先頭の位置を返す。</summary>
    /// <param name="tokens">対象のトークン列。</param>
    /// <param name="index">今の位置。</param>
    /// <returns>次の行の先頭の位置。</returns>
    private static int SkipToNextLine(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        for (int i = index + 1; i < tokens.Length; i++)
        {
            if (tokens[i].IsAtLineStart)
            {
                return i;
            }
        }

        return tokens.Length;
    }

    /// <summary>
    /// 並べる分岐が、外側の並べた分岐と合わせて成り立つ構成を持つかを判定する。
    /// </summary>
    /// <param name="branch">その分岐に付ける条件。</param>
    /// <param name="enclosingCount">外側として数える条件ブロックの数 (<c>_conditionals</c> の先頭から)。</param>
    /// <returns>持つなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <c>#pragma multi_compile _ _X _Y</c> の <c>#ifdef _X</c> の中の <c>#ifdef _Y</c> は、
    /// 条件の代数では <c>_X ∧ _Y</c> として成り立つが、Unity はその構成を作らない
    /// (<see cref="PreprocessorOptions.SymbolConstraints"/>)。
    /// </remarks>
    private bool IsPossibleBranch(SymbolCondition branch, int enclosingCount)
    {
        SymbolCondition path = branch;

        for (int i = 0; i < enclosingCount; i++)
        {
            if (_conditionals[i].KeptCondition is { } kept)
            {
                path = path.And(kept);
            }
        }

        // 宣言の制約が無くても、外側と矛盾する分岐 (外側が !_A && !_B の中の #if defined(_A) || defined(_B)) は通らない。
        // 仮引数の #if を関数の外へ巻き上げると、本体の同じ条件の #if がこの形になる (TryRewriteEnclosingUnit)。
        return _options.SymbolConstraints.IsEmpty
            ? !path.IsNever
            : _options.SymbolConstraints.IsPossible(path);
    }

    /// <summary>
    /// 分岐に入ったので、その分岐を通る条件を求め、要る組を記録する。
    /// </summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="directive">分岐を始めた指令の名前のトークン。</param>
    /// <param name="condition">
    /// 指令に書かれた条件。<c>#else</c> では <see cref="SymbolCondition.Always"/>。
    /// 読まない場合は <see langword="null"/>、読めなかった場合は <see cref="SymbolCondition.Unknown"/>。
    /// </param>
    /// <remarks>
    /// <c>#elif</c> と <c>#else</c> は「それまでの分岐がすべて外れたとき」に通る。
    /// 読めなかった条件は、この分岐の制約にも、残りの分岐の制約にもしない。
    /// </remarks>
    private void EnterPathBranch(ConditionalState state, ShaderSyntaxToken directive, SymbolCondition? condition)
    {
        if (condition is { IsUnknown: true })
        {
            state.IsPathUnreadable = true;
            condition = null;
        }

        state.PathBranch = state.PathRemaining.And(condition ?? SymbolCondition.Always);

        if (condition is { } written)
        {
            state.PathRemaining = state.PathRemaining.And(written.Negate());
        }

        RecordRequiredCombinations(state, directive);
    }

    /// <summary>
    /// 今の分岐を通すために、同時に定義されている必要があるシンボルの組を記録する。
    /// </summary>
    /// <param name="state">今の分岐の条件ブロック。</param>
    /// <param name="directive">分岐を始めた指令の名前のトークン。</param>
    /// <remarks>
    /// <para>
    /// <b>入れ子は、外側の分岐の条件をすべて掛け合わせる。</b>
    /// <c>#ifdef _A</c> の中の <c>#ifdef _B</c> は、<c>_A</c> だけ・<c>_B</c> だけの構成では通らない。
    /// 外側を並べられず読み飛ばした場合、覚えないとこの分岐の中はどの構成にも現れず、
    /// 上限に達したわけでもないので <c>CF0102</c> も出ない。
    /// </para>
    /// <para>
    /// 並べた分岐は記録しない。外側もすべて並べているので、
    /// 既定の構成の木に条件付きで載っている。
    /// </para>
    /// <para>
    /// <b>取り込んだヘッダに書かれた条件も記録する。</b>
    /// ヘッダの分岐が切り替えるのは、解析しているファイルから見える宣言である。
    /// その分岐を一度も読まなければ、そこでしか宣言されていない関数の呼び出しは
    /// 「どこにも無い」ことにされ、誤りを見逃す。
    /// 並び順で後ろに置くので、上限に達したときに落ちるのはヘッダ側からになる
    /// (<c>ShaderCompilationBuilder.SelectVariantCombinations</c>)。
    /// </para>
    /// </remarks>
    private void RecordRequiredCombinations(ConditionalState state, ShaderSyntaxToken directive)
    {
        if (state.KeptCondition is not null || _options.DeclaredSymbols.IsEmpty || directive.IsFromMacroExpansion)
        {
            return;
        }

        SymbolCondition path = SymbolCondition.Always;

        foreach (ConditionalState enclosing in _conditionals)
        {
            path = path.And(enclosing.PathBranch);
        }

        // 条件を記号として読めなかった分岐は、どの構成でも同じように通る。組にするものが無い。
        // ヘッダの条件はほとんどがこれになるので、ここで早く抜けることが効く。
        if (path.IsAlways)
        {
            return;
        }

        // 実在しない構成を求める項は、どの構成でも通らないので組にしない。
        // どれか 1 つが必ず有効な行の先頭が無いことを求める項には、同じ行の別のシンボルを足す。
        // 巻き上げで補えるかもしれない領域の組は、補えたかが決まるまで記録しない (RestoreHoistedDeclines)。
        _hoistableRegions.TryGetValue(state.Directive, out ImmutableArray<string> hoistable);

        foreach (ImmutableArray<string> combination in _options.SymbolConstraints.EnumerateRequiredCombinations(path))
        {
            if (!hoistable.IsDefault)
            {
                DeferredCombination deferred = new(hoistable, combination, directive);
                _deferredCombinations.Add(deferred);
                Record(recording => recording.DeferredCombinations.Add(deferred));
                continue;
            }

            AddRequiredCombination(combination, directive);
        }
    }

    /// <summary>
    /// <c>#ifdef</c> / <c>#ifndef</c> の名前を、宣言されたシンボルの条件として読む。
    /// </summary>
    /// <param name="symbol">条件に書かれた名前。読み取れなかった場合は <see langword="null"/>。</param>
    /// <param name="expectDefined"><c>#ifdef</c> であれば <see langword="true"/>。</param>
    /// <param name="directive">指令名のトークン。</param>
    /// <returns>読んだ条件。読まない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// シンボルでない名前は、<c>defined()</c> と同じくその場で値を解いて定数にする
    /// (<see cref="TryReadPathCondition"/>)。
    /// </para>
    /// <para>
    /// 取り込んだファイルの <c>#ifdef</c> は、そのヘッダ自身が宣言したシンボルだけ読む
    /// (<see cref="PreprocessorOptions.IncludedDeclaredSymbols"/>)。
    /// </para>
    /// </remarks>
    private SymbolCondition? ReadPathSymbol(string? symbol, bool expectDefined, ShaderSyntaxToken directive)
    {
        if (symbol is null || _options.DeclaredSymbols.IsEmpty || directive.IsFromMacroExpansion)
        {
            return null;
        }

        if (!IsInRootFile(directive))
        {
            return _options.IncludedDeclaredSymbols.Contains(symbol)
                ? SymbolCondition.Symbol(symbol, expectDefined)
                : null;
        }

        if (_options.DeclaredSymbols.Contains(symbol))
        {
            SymbolCondition present = SymbolOrDefinition(symbol);
            return expectDefined ? present : present.Negate();
        }

        // 条件付きで覚えたマクロなら、その定義がある条件として読む。
        if (GetDefinedCondition(symbol) is { } defined)
        {
            return expectDefined ? defined : defined.Negate();
        }

        return _macros.ContainsKey(symbol) == expectDefined ? SymbolCondition.Always : SymbolCondition.Never;
    }

    // --------------------------------------------------------------------
    // 条件式の評価
    // --------------------------------------------------------------------

    /// <summary>
    /// <c>#if</c> / <c>#elif</c> の条件式を評価する。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <returns>評価結果。</returns>
    /// <remarks>
    /// <para>
    /// 行は呼び出し側が読む。<c>#elif</c> では評価の前に
    /// 「記号として扱える形か」を見る必要があるためである。
    /// </para>
    /// <para>
    /// 手順の順序が重要である。
    /// <b><c>defined X</c> をマクロ展開より先に処理しなければならない。</b>
    /// 先に展開すると <c>X</c> が値へ置き換わり、
    /// <c>defined</c> が「定義されているか」を判定できなくなる。
    /// </para>
    /// <para>
    /// <b>展開の後にもう一度処理する必要がある。</b>
    /// マクロの本体が <c>defined</c> を含む場合があるためである。Unity の
    /// <c>#define UNITY_SHOULD_SAMPLE_SH (defined(LIGHTPROBE_SH) &amp;&amp; ...)</c> がその例で、
    /// 展開後の処理を省くと <c>defined</c> が識別子として評価され、
    /// 条件式の構造が壊れる。C 標準では未定義の動作だが、
    /// 主要なコンパイラはいずれもこれを受け付けており、Unity はそれに依存している。
    /// </para>
    /// </remarks>
    private bool EvaluateCondition(ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line.IsEmpty)
        {
            return false;
        }

        ImmutableArray<ShaderSyntaxToken> withoutDefined = ResolveDefinedOperators(line);
        ImmutableArray<ShaderSyntaxToken> expanded;
        _expandingCondition = true;

        try
        {
            expanded = ExpandTokenList(withoutDefined, depth: 0);
        }
        finally
        {
            _expandingCondition = false;
        }

        ImmutableArray<ShaderSyntaxToken> resolved = ResolveDefinedOperators(expanded);

        List<ShaderSyntaxToken>? undefined = _options.RecordUndefinedConditionIdentifiers ? [] : null;
        bool result = ConditionalExpressionEvaluator.Evaluate(resolved, out string? error, undefined, _options.GlslRules);

        if (error is not null)
        {
            Report(ShaderDescriptors.PreprocessorError, line[0].GetLocation(), error);
            result = _options.GlslRules;
        }

        // 指令の名前は行の前にある。行の先頭のトークンの 1 つ前を探さずに、行の先頭のトークンで位置を表す。
        // 引数を閉じずに展開できなかった関数形式のマクロ (#if foobar(1) は定義されているので除く。
        foreach (ShaderSyntaxToken identifier in undefined ?? [])
        {
            if (_macros.ContainsKey(identifier.Text))
            {
                continue;
            }

            _undefinedConditionIdentifiers.Add(new UndefinedConditionIdentifier(line[0], identifier.Text));
        }

        return result;
    }

    /// <summary>条件式の一部を、診断を出さずに評価する。</summary>
    /// <param name="tokens">評価する式。</param>
    /// <param name="value">評価結果。</param>
    /// <returns>評価できれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 行全体は別に評価し、誤りはそちらで報告する。一部を評価して同じ誤りを重ねて出さない。
    /// </remarks>
    private bool TryEvaluateSilently(ImmutableArray<ShaderSyntaxToken> tokens, out bool value)
    {
        ImmutableArray<ShaderSyntaxToken> withoutDefined = ResolveDefinedOperators(tokens);
        ImmutableArray<ShaderSyntaxToken> expanded = ExpandTokenList(withoutDefined, depth: 0);
        ImmutableArray<ShaderSyntaxToken> resolved = ResolveDefinedOperators(expanded);

        value = ConditionalExpressionEvaluator.Evaluate(resolved, out string? error, undefinedIdentifiers: null, _options.GlslRules);
        return error is null;
    }

    /// <summary>
    /// <c>#ifdef</c> / <c>#ifndef</c> を評価する。
    /// </summary>
    /// <param name="directiveToken">指令名のトークン。</param>
    /// <param name="expectDefined">定義されていることを期待する場合は <see langword="true"/>。</param>
    /// <param name="symbol">条件に書かれたシンボル。読み取れなかった場合は <see langword="null"/>。</param>
    /// <returns>評価結果。</returns>
    /// <remarks>
    /// シンボルの名前も返すのは、両方の分岐を残すかどうかの判定に要るためである。
    /// </remarks>
    private bool EvaluateDefinedLine(ShaderSyntaxToken directiveToken, bool expectDefined, out string? symbol)
    {
        ImmutableArray<ShaderSyntaxToken> line = ReadDirectiveLine();
        symbol = null;

        if (line.IsEmpty || line[0].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            Report(ShaderDescriptors.PreprocessorError, GetDirectiveLocation(line, directiveToken),
                "#ifdef / #ifndef にはマクロ名が必要です。");
            return false;
        }

        RecordConditionalIdentifier(line[0]);
        symbol = line[0].Text;

        // 後ろの記述は評価に使わない。コンパイラと同じく、名前 1 つだけで決める。
        if (line.Length > 1)
        {
            ReportExtraTokensAfterConditionName(directiveToken, line, expectDefined);
        }

        bool defined = _macros.ContainsKey(line[0].Text);
        return defined == expectDefined;
    }

    /// <summary>
    /// <c>#ifdef</c> / <c>#ifndef</c> の名前の後ろに続く記述を報告する。
    /// </summary>
    /// <param name="directiveToken">指令名のトークン。</param>
    /// <param name="line">指令の行のトークン。先頭が条件の名前で、2 つ以上ある。</param>
    /// <param name="expectDefined"><c>#ifdef</c> であれば <see langword="true"/>。</param>
    /// <remarks>
    /// <para>
    /// <b>書き手はたいてい <c>#if</c> の式を書いたつもりでいる。</b>
    /// だから <c>#if defined(...)</c> への書き直し方をメッセージで示す。
    /// </para>
    /// <para>
    /// <b>直しを添えるのは、<c>#ifdef</c> の名前を <c>||</c> / <c>&amp;&amp;</c> だけでつないだ形に限る。</b>
    /// この形なら、それぞれの名前を <c>defined()</c> で囲むのが書き手の意図だと一意に読める。
    /// <c>#ifndef A || B</c> は「どちらも無い」のか「どちらかが無い」のかが読み取れないので、
    /// 例を示すだけにする (<see cref="Diagnostic.WithSuggestedReplacement"/>)。
    /// </para>
    /// </remarks>
    private void ReportExtraTokensAfterConditionName(
        ShaderSyntaxToken directiveToken,
        ImmutableArray<ShaderSyntaxToken> line,
        bool expectDefined)
    {
        // 指令名から行の終わりまでを指す。直しはこの範囲をそのまま置き換える。
        Location location = Location.Create(
            directiveToken.Source,
            TextSpan.FromBounds(directiveToken.Span.Start, line[^1].Span.End));

        string ignored = string.Join(" ", line[1..].Select(token => token.Text));
        string? expression = expectDefined ? TryJoinAsDefinedExpression(line) : null;

        string guidance = expression is not null
            ? $"複数シンボル条件を書く場合は次のように書いてください：'#if {expression}'"
            : expectDefined
                ? "複数シンボル条件を書く場合は次のように書いてください：'#if defined(A) || defined(B)'"
                : "複数シンボル条件を書く場合は次のように書いてください：'#if !defined(A) && !defined(B)'";

        Diagnostic diagnostic = Diagnostic.Create(
            ShaderDescriptors.ExtraTokensAfterConditionName, location, directiveToken.Text, ignored, guidance);

        _diagnostics.Add(expression is not null ? diagnostic.WithSuggestedReplacement($"if {expression}") : diagnostic);
    }

    /// <summary>
    /// 名前を <c>||</c> / <c>&amp;&amp;</c> でつないだ行を、<c>defined()</c> の式に書き直す。
    /// </summary>
    /// <param name="line">指令の行のトークン。</param>
    /// <returns>書き直した式。その形でなければ <see langword="null"/>。</returns>
    private static string? TryJoinAsDefinedExpression(ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line.Length < 3 || line.Length % 2 == 0)
        {
            return null;
        }

        System.Text.StringBuilder expression = new();

        for (int i = 0; i < line.Length; i++)
        {
            ShaderSyntaxToken token = line[i];

            if (i % 2 == 0)
            {
                if (token.Kind != ShaderSyntaxKind.IdentifierToken)
                {
                    return null;
                }

                expression.Append("defined(").Append(token.Text).Append(')');
            }
            else
            {
                if (token.Kind is not (ShaderSyntaxKind.BarBarToken or ShaderSyntaxKind.AmpersandAmpersandToken))
                {
                    return null;
                }

                expression.Append(' ').Append(token.Text).Append(' ');
            }
        }

        return expression.ToString();
    }

    /// <summary>
    /// 条件で参照された名前を記録する。
    /// </summary>
    /// <param name="token">参照された名前のトークン。</param>
    /// <remarks>
    /// <para>
    /// <b>これはシンボルの検査に要る。</b>
    /// <c>#pragma shader_feature</c> で宣言されていないシンボルを
    /// <c>#ifdef</c> で見ている場合、その分岐は決して有効にならない。
    /// 綴りを 1 文字誤っただけで、その機能が丸ごと入らないまま出荷されうる。
    /// </para>
    /// <para>
    /// 位置ごと覚えておく。名前だけでは、どこを直せばよいかを示せない。
    /// </para>
    /// </remarks>
    private void RecordConditionalIdentifier(ShaderSyntaxToken token)
    {
        if (token.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            _conditionalIdentifiers.Add(token);
        }
    }

    /// <summary>
    /// <c>defined X</c> と <c>defined(X)</c> を 1 か 0 のリテラルへ置き換える。
    /// </summary>
    /// <param name="tokens">条件式のトークン列。</param>
    /// <returns>置き換え後のトークン列。</returns>
    private ImmutableArray<ShaderSyntaxToken> ResolveDefinedOperators(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        ImmutableArray<ShaderSyntaxToken>.Builder result = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        for (int i = 0; i < tokens.Length; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            if (token.Kind != ShaderSyntaxKind.IdentifierToken || !token.TextIs("defined"))
            {
                result.Add(token);
                continue;
            }

            int index = i + 1;
            bool parenthesized = index < tokens.Length && tokens[index].Kind == ShaderSyntaxKind.OpenParenToken;
            if (parenthesized)
            {
                index++;
            }

            if (index >= tokens.Length || tokens[index].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                Report(ShaderDescriptors.PreprocessorError, token.GetLocation(),
                    "defined の後にはマクロ名が必要です。");
                result.Add(CreateNumericToken(token, 0));
                i = tokens.Length;
                continue;
            }

            RecordConditionalIdentifier(tokens[index]);

            string name = tokens[index].Text;
            bool defined = _macros.ContainsKey(name);

            // 並べなかった条件式では、並べた分岐で定義したマクロを、マクロ表ではなく定義の条件で決める (EvaluateUnmergedCondition)。
            // 巻き上げで補う領域で定義したマクロも同じである。決められなければ、複製できなかった使用と数える (NoteUnhoistedConditionRead)。
            if (_choosingByDefinition && IsChosenByDefinitionCondition(name))
            {
                if ((_options.BothBranchSymbols.Contains(name) ? SymbolOrDefinition(name) : GetDefinedCondition(name)) is { } condition
                    && _choosingAt is { } choosingAt
                    && ChooseByDefinitionCondition(condition, choosingAt) is { } chosen)
                {
                    defined = chosen;
                    _chosenByDefinition.Add(name);
                }
                else if (_choosingAt is { } readAt)
                {
                    NoteUnhoistedConditionRead(name, readAt);
                }
            }

            index++;

            if (parenthesized)
            {
                if (index < tokens.Length && tokens[index].Kind == ShaderSyntaxKind.CloseParenToken)
                {
                    index++;
                }
                else
                {
                    Report(ShaderDescriptors.PreprocessorError, token.GetLocation(),
                        "defined の括弧が閉じられていません。");
                }
            }

            result.Add(CreateNumericToken(token, defined ? 1 : 0));
            i = index - 1;
        }

        return result.ToImmutable();
    }
}
