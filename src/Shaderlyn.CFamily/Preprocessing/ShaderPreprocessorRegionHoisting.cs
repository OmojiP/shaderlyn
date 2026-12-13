using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// 文の途中で分かれる <c>#if</c> を、分岐ごとに文を複製して並べる (条件の巻き上げ)。
/// </summary>
/// <remarks>
/// <para>
/// <b>両方の分岐をそのまま並べると文にならない領域がある。</b>
/// <c>float m</c> / <c>#ifdef _A</c> / <c>= 1</c> / <c>#else</c> / <c>= 2</c> / <c>#endif</c> / <c>;</c> を並べると
/// <c>float m = 1 = 2 ;</c> になる。これまでは構成ごとに展開し直していた (方法 B)。
/// </para>
/// <para>
/// 条件で中身が変わるマクロの複製 (<see cref="TryHoistConditionalMacro"/>) と同じく、
/// 条件をその文の外へ巻き上げ、分岐ごとに文を複製する。
/// <c>float m = 1 ;</c> (<c>_A</c>) と <c>float m = 2 ;</c> (<c>!_A</c>) が並び、方法 A と同じ形になる。
/// 構成ごとの展開は要らず、別々の <c>#if</c> の組み合わせも、型を求めるときに構成を仮定して調べられる。
/// </para>
/// <para>
/// <b><c>{ }</c> のブロックを含む単位は複製しない。</b>
/// 関数の本体や <c>if</c> の本体まで複製すると、どの構成にもあるコードまで条件付きになり、
/// 同じ誤りが構成ごとに報告される。仮引数を条件で足す形や <c>if</c> の頭だけを分ける形がこれにあたる。
/// 初期化の波括弧 (<c>= {</c>) は単位の中で閉じるので複製する。
/// </para>
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    /// <summary>
    /// 文の途中で分かれる領域なら、分岐ごとに文を複製する。
    /// </summary>
    /// <param name="directive">領域を始めた指令名のトークン (<c>if</c> / <c>ifdef</c> / <c>ifndef</c>)。</param>
    /// <param name="first">最初の分岐に通る条件。シンボルの条件として読めなければ <see langword="null"/>。</param>
    /// <returns>複製した場合は <see langword="true"/>。領域は <c>#endif</c> の後ろの文の終わりまで読み終えている。</returns>
    /// <remarks>
    /// <para>
    /// 複製できない場合は何も変えずに <see langword="false"/> を返す。
    /// 呼び出し側は今までどおり、並べるか、並べられなかったと記録する。
    /// </para>
    /// <para>
    /// <b>並べた分岐の直下の領域も複製する。</b>
    /// 呼び出す関数の名前だけを書き分ける内側の領域は、外側の分岐から見て閉じているので外側を並べる (<c>ConditionalRegionScanner</c>)。
    /// 以前は並べた分岐の直下では複製せず、内側の条件がキーワードの場合は外側を並べても内側で構成ごとに展開していた。
    /// 並べた分岐の中で取り込んだヘッダの中と同じく、複製の条件に外側の分岐の条件を掛ける。
    /// </para>
    /// </remarks>
    private bool TryHoistRegion(ShaderSyntaxToken directive, SymbolCondition? first)
    {
        if (!IsHoistingEnabled
            || _hoisting
            || IsSkipping
            || first is not { } written
            || !CurrentSource.IsFile
            || _unitAnchor is not { } anchor
            || !ReferenceEquals(anchor.Source, CurrentSource)
            || _conditionals.Any(state => state.KeptCondition is null && state.IsConfigurationDependent)
            || (_options.MergeOnlyRegions is { } allowed
                && !allowed.Contains(new MergedRegion(directive.Source.FilePath, directive.Span.Start))))
        {
            return false;
        }

        TokenSource source = CurrentSource;
        ImmutableArray<ShaderSyntaxToken> tokens = source.Tokens;
        int regionStart = source.Index;

        if (ConditionalRegionScanner.Scan(tokens, regionStart, out int regionEnd, GetMacroShape) != ConditionalRegionLayout.NotSelfContained
            || CallsConfigurationDependentMacro(regionStart, regionEnd)
            || ReadRegionBranches(tokens, regionStart, regionEnd, FixUnmergedSymbols(written)) is not { } branches
            || FindDirectiveHash(tokens, directive, anchor.SourceIndex) is not { } hash)
        {
            return false;
        }

        ImmutableArray<ShaderSyntaxToken> prefix = [.. tokens.Skip(anchor.SourceIndex).Take(hash - anchor.SourceIndex)];
        List<FollowingRegion> following = [];
        List<(int End, int Regions)> candidates = FindRegionUnitEnds(tokens, prefix, branches[0].Tokens, regionEnd, following);

        int savedParen = _unitParenDepth;
        int savedBracket = _unitBracketDepth;
        int savedInitializer = _unitInitializerDepth;

        // 並べた分岐の直下と、並べた分岐の中で取り込んだヘッダの中 (一番内側はインクルードガード) では、文の手前までを分岐の条件の範囲として閉じ、
        // 複製の条件に分岐の条件を掛ける (文の複製の TryHoistUnit と同じ)。閉じないと、複製の後ろへ範囲の始まりだけが進む。
        bool nested = IsInsideKeptBranch;

        if (nested)
        {
            SymbolCondition enclosing = LocatedCondition;
            CloseConditionalRangeAt(anchor.OutputIndex);
            branches = [.. branches.Select(b => (_options.SymbolConstraints.Apply(b.Condition.And(enclosing)), b.Tokens))];
        }

        int regionCount = _conditionalRegions.Count;
        int diagnosticCount = _diagnostics.Count;
        bool attempted = false;

        foreach ((int unitEnd, int regions) in candidates)
        {
            // 単位の中に続く領域があれば、分岐の組み合わせごとにつなぐ。
            if (CombineFollowingRegions(tokens, branches, regionEnd, following, regions) is not { } combined)
            {
                break;
            }

            int tail = regions == 0 ? regionEnd : following[regions - 1].End;
            ImmutableArray<ShaderSyntaxToken> suffix = [.. tokens.Skip(tail).Take(unitEnd - tail)];

            // 後ろの候補ほど単位が長くなる。ブロックが入ったら、それより先の候補にも入っている。
            if (combined.Any(b => !HasOnlyInitializerBraces([.. prefix, .. b.Tokens, .. suffix])))
            {
                break;
            }

            attempted = true;
            _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);

            if (TryExpandRegionBranches(prefix, combined, suffix))
            {
                source.Index = unitEnd;
                _hoistedUnits++;
                MoveUnitAnchorPastUnit(source);
                _conditionalRangeStart = _output.Count;

                if (nested)
                {
                    SplitEnclosingBranchRanges();
                }

                // 並べたのと同じに数える。バリアントもこの領域を複製する (MergeOnlyRegions)。
                foreach (ShaderSyntaxToken regionDirective in following.Take(regions).Select(r => r.Directive).Prepend(directive))
                {
                    MergedRegion region = new(regionDirective.Source.FilePath, regionDirective.Span.Start);
                    _mergedRegions.Add(region);
                    Record(recording => recording.MergedRegions.Add(region));
                }

                foreach ((SymbolCondition condition, _) in combined)
                {
                    AddMergedSymbols(condition);
                }

                return true;
            }

            _hoistRetries++;
            _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);
            _conditionalRegions.RemoveRange(regionCount, _conditionalRegions.Count - regionCount);
            _diagnostics.RemoveRange(diagnosticCount, _diagnostics.Count - diagnosticCount);
        }

        if (!attempted)
        {
            return false;
        }

        // どの切れ目でも文にならなかった。出し直した手前の部分を戻し、今までどおり並べるかを決めさせる。
        _hoistGiveUps++;
        _output.RemoveRange(anchor.OutputIndex, _output.Count - anchor.OutputIndex);
        ExpandTokensAsUnit(prefix);
        source.Index = regionStart;
        _unitParenDepth = savedParen;
        _unitBracketDepth = savedBracket;
        _unitInitializerDepth = savedInitializer;
        _unitAnchor = anchor;

        return false;
    }

    /// <summary>
    /// 分岐ごとに、手前の部分・分岐の中身・後ろの部分をつないで展開する。
    /// </summary>
    /// <param name="prefix">文の始まりから <c>#if</c> の手前まで。</param>
    /// <param name="branches">分岐ごとの条件と中身。</param>
    /// <param name="suffix"><c>#endif</c> の次から文の終わりまで。</param>
    /// <returns>どの分岐も文になった場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 複製ごとに別のトークンを使う (<see cref="ShaderSyntaxToken.Duplicate()"/>)。
    /// 中で条件で中身が変わるマクロを使っていても、ここでは複製しない (1 つの単位で複製するのは 1 回まで)。
    /// </para>
    /// <para>
    /// <b>ただし、分岐の条件の下で定義が 1 つに決まるマクロは、その定義に差し替えて展開する</b> (単位ごとの複製の <c>others</c> と同じ)。
    /// HDRP の Lit.hlsl は <c>#if HAS_REFRACTION</c> の中で <c>REFRACTION_THIN_DISTANCE</c> を <c>_REFRACTION_THIN</c> のときだけ定義し、
    /// <c>FillMaterialTransparencyData(…,</c> / <c>#ifdef _REFRACTION_THIN</c> / <c>REFRACTION_THIN_DISTANCE, …</c> / <c>#else</c> / … / <c>#endif</c> / <c>…);</c> と使用する。
    /// 差し替えないと、マクロ表の定義 (既定の構成のもの) で展開し、定義した領域を補えなかったと数えていた
    /// (_REFRACTION_PLANE・_REFRACTION_SPHERE・_REFRACTION_THIN を並べず、Lit のどのパスにも屈折の値ごとの木ができた)。
    /// </para>
    /// </remarks>
    private bool TryExpandRegionBranches(
        ImmutableArray<ShaderSyntaxToken> prefix,
        List<(SymbolCondition Condition, ImmutableArray<ShaderSyntaxToken> Tokens)> branches,
        ImmutableArray<ShaderSyntaxToken> suffix)
    {
        bool complete = true;
        SymbolCondition enclosing = CurrentCondition;

        _hoisting = true;
        _hoistingMacros.Clear();

        foreach ((SymbolCondition condition, ImmutableArray<ShaderSyntaxToken> body) in branches)
        {
            ImmutableArray<ShaderSyntaxToken> unit = [.. prefix, .. body, .. suffix];
            List<(string Name, MacroDefinition? Definition)> saved = [];

            foreach (string name in CollectHoistableMacros(unit))
            {
                if (GetHoistableDefinitions(name, checkCallForm: false, within: enclosing.And(condition)) is [var single])
                {
                    saved.Add((name, _macros.GetValueOrDefault(name)));
                    SetMacro(name, single.Definition, recordCondition: false);
                    _hoistingMacros.Add(name);
                }
            }

            _hoistingCondition = condition;

            int start = _output.Count;
            ExpandTokensAsUnit([.. unit.Select(t => t.Duplicate())]);

            if (_output.Count > start)
            {
                _conditionalRegions.Add(
                    new ConditionalTokenRange(start, _output.Count - start, condition) { IsHoisted = true });
            }

            complete &= IsSelfContained(start, _output.Count);

            foreach ((string name, MacroDefinition? definition) in saved)
            {
                SetMacro(name, definition, recordCondition: false);
            }

            _hoistingMacros.Clear();
        }

        _hoisting = false;
        _hoistingCondition = SymbolCondition.Always;

        return complete;
    }

    /// <summary>
    /// 領域を分岐に分け、それぞれに通る条件を求める。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="start">最初の分岐の先頭。</param>
    /// <param name="end">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="first">最初の分岐の条件。</param>
    /// <returns>分岐ごとの条件と中身。複製できない形なら <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <c>#elif</c> は「それまでの分岐がすべて外れ、自分の条件が成り立つとき」に通る。
    /// <c>#else</c> が無ければ、どの分岐も通らない構成のために中身の無い分岐を作る。
    /// 実在しない構成でしか通らない分岐は作らない。
    /// </para>
    /// <para>
    /// 分岐の中に <c>#elif</c> / <c>#else</c> / <c>#endif</c> 以外の指令があれば複製しない。
    /// 複製すると指令を何度も処理することになる。
    /// </para>
    /// </remarks>
    private List<(SymbolCondition Condition, ImmutableArray<ShaderSyntaxToken> Tokens)>? ReadRegionBranches(
        ImmutableArray<ShaderSyntaxToken> tokens,
        int start,
        int end,
        SymbolCondition first)
    {
        List<(SymbolCondition, ImmutableArray<ShaderSyntaxToken>)> branches = [];
        SymbolCondition remaining = first.Negate();
        SymbolCondition current = first;
        int branchStart = start;

        for (int i = start; i < end; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.HashToken || !tokens[i].IsAtLineStart)
            {
                continue;
            }

            if (i + 1 >= tokens.Length || tokens[i + 1].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                return null;
            }

            string name = tokens[i + 1].Text;
            int lineEnd = SkipToNextLine(tokens, i);

            if (name is not ("elif" or "else" or "endif"))
            {
                return null;
            }

            Add(current, tokens, branchStart, i);

            if (name == "endif")
            {
                if (!remaining.IsNever)
                {
                    Add(remaining, tokens, lineEnd, lineEnd);
                }

                break;
            }

            if (name == "else")
            {
                current = remaining;
                remaining = SymbolCondition.Never;
            }
            else
            {
                ImmutableArray<ShaderSyntaxToken> line = [.. tokens.Skip(i + 2).Take(lineEnd - i - 2)];
                int recordedBefore = _conditionalIdentifiers.Count;

                if (TryReadDefinedCondition(line) is not { IsUnknown: false } read)
                {
                    return null;
                }

                RecordBareKeywords(line, recordedBefore);

                SymbolCondition condition = FixUnmergedSymbols(read);
                current = remaining.And(condition);
                remaining = remaining.And(condition.Negate());
            }

            branchStart = lineEnd;
            i = lineEnd - 1;
        }

        return branches.Count is >= 2 and <= MaxHoistedBranches ? branches : null;

        void Add(SymbolCondition condition, ImmutableArray<ShaderSyntaxToken> source, int from, int to)
        {
            if (!condition.IsUnknown && _options.SymbolConstraints.IsPossible(condition))
            {
                branches.Add((condition, [.. source.Skip(from).Take(to - from)]));
            }
        }
    }

    /// <summary>指令名のトークンの手前にある <c>#</c> の位置を探す。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="directive">指令名のトークン。</param>
    /// <param name="from">探し始める位置 (文の始まり)。</param>
    /// <returns><c>#</c> の位置。見つからなければ <see langword="null"/>。</returns>
    private static int? FindDirectiveHash(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxToken directive, int from)
    {
        for (int i = Math.Max(from, 1); i < tokens.Length; i++)
        {
            if (ReferenceEquals(tokens[i], directive))
            {
                return tokens[i - 1].Kind == ShaderSyntaxKind.HashToken && i - 1 >= from ? i - 1 : null;
            }
        }

        return null;
    }

    /// <summary>単位の中で、最初の領域に続く <c>#if</c> の領域。</summary>
    /// <param name="Directive">領域を始めた指令名のトークン。</param>
    /// <param name="Start">領域の <c>#</c> の位置。</param>
    /// <param name="End">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="Branches">分岐ごとの条件と中身。</param>
    private sealed record FollowingRegion(
        ShaderSyntaxToken Directive,
        int Start,
        int End,
        List<(SymbolCondition Condition, ImmutableArray<ShaderSyntaxToken> Tokens)> Branches);

    /// <summary>
    /// 複製する単位の終わりになりうる位置を、近いものから並べる。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="prefix">文の始まりから <c>#if</c> の手前まで。</param>
    /// <param name="firstBranch">最初の分岐の中身。括弧の深さを数えるのに使う。</param>
    /// <param name="from">領域の終わり (<c>#endif</c> の行の次)。</param>
    /// <param name="following">単位の中に続く領域。読んだ順に加える。</param>
    /// <returns>単位の次の位置と、その手前にある続く領域の数。</returns>
    /// <remarks>
    /// <para>
    /// 手前の部分と最初の分岐で開いた括弧が閉じ、<c>;</c> か <c>}</c> が来たところが切れ目の候補になる。
    /// 本当に文になるかは、展開してから構文解析に決めさせる (<see cref="IsSelfContained"/>)。
    /// </para>
    /// <para>
    /// <b>単位の中に続く <c>#if</c> の領域も読む</b> (<see cref="TryReadFollowingRegion"/>)。
    /// HDRP の LayeredLitData.hlsl は、<c>return</c> の式の途中で <c>#if _LAYER_COUNT &gt;= 3</c> と <c>#if _LAYER_COUNT &gt;= 4</c> で項を加える。
    /// 以前は 2 つ目の <c>#if</c> で打ち切り、文を複製できずに 2 つのキーワードを並べなかった。
    /// 読めない指令や領域があれば、そこで打ち切る。
    /// </para>
    /// </remarks>
    private List<(int End, int Regions)> FindRegionUnitEnds(
        ImmutableArray<ShaderSyntaxToken> tokens,
        ImmutableArray<ShaderSyntaxToken> prefix,
        ImmutableArray<ShaderSyntaxToken> firstBranch,
        int from,
        List<FollowingRegion> following)
    {
        List<(int End, int Regions)> ends = [];
        int depth = prefix.Concat(firstBranch).Sum(DepthChange);

        for (int i = from; i < tokens.Length && i - from < MaxHoistedUnitTokens; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            if (token.Kind == ShaderSyntaxKind.HashToken && token.IsAtLineStart)
            {
                // 分岐ごとに括弧の深さが変わる領域は、切れ目を数えられない。
                if (TryReadFollowingRegion(tokens, i) is not { } region
                    || region.Branches.Select(b => b.Tokens.Sum(DepthChange)).Distinct().Count() != 1)
                {
                    break;
                }

                depth += region.Branches[0].Tokens.Sum(DepthChange);
                following.Add(region);
                i = region.End - 1;
                continue;
            }

            depth += DepthChange(token);

            if (depth == 0 && token.Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken)
            {
                ends.Add((i + 1, following.Count));

                if (ends.Count >= MaxUnitEndCandidates)
                {
                    break;
                }
            }

            if (depth < 0)
            {
                break;
            }
        }

        return ends;

        static int DepthChange(ShaderSyntaxToken token) => token.Kind switch
        {
            ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.OpenBraceToken => 1,
            ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken or ShaderSyntaxKind.CloseBraceToken => -1,
            _ => 0,
        };
    }

    /// <summary>
    /// 単位の中に続く <c>#if</c>・<c>#ifdef</c>・<c>#ifndef</c> の領域を読む。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="hash">領域の <c>#</c> の位置。</param>
    /// <returns>読んだ領域。複製できない形なら <see langword="null"/>。</returns>
    /// <remarks>
    /// 最初の領域と同じく、条件をシンボルの条件として読めて、分岐の中に <c>#elif</c>・<c>#else</c>・<c>#endif</c> 以外の指令が無く、
    /// 構成で定義の変わるマクロを呼ばない領域だけを読む (<see cref="ReadRegionBranches"/>・<see cref="CallsConfigurationDependentMacro"/>)。
    /// バリアントでは、既定の木で並べた領域だけを読む (<see cref="PreprocessorOptions.MergeOnlyRegions"/>)。
    /// </remarks>
    private FollowingRegion? TryReadFollowingRegion(ImmutableArray<ShaderSyntaxToken> tokens, int hash)
    {
        if (hash + 1 >= tokens.Length || tokens[hash + 1].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return null;
        }

        ShaderSyntaxToken directive = tokens[hash + 1];
        string name = directive.Text;

        if (name is not ("if" or "ifdef" or "ifndef")
            || (_options.MergeOnlyRegions is { } allowed && !allowed.Contains(new MergedRegion(directive.Source.FilePath, directive.Span.Start))))
        {
            return null;
        }

        int lineEnd = SkipToNextLine(tokens, hash);
        ImmutableArray<ShaderSyntaxToken> line = [.. tokens.Skip(hash + 2).Take(lineEnd - hash - 2)];
        SymbolCondition? first;

        if (name == "if")
        {
            int recordedBefore = _conditionalIdentifiers.Count;
            first = TryReadDefinedCondition(line);
            RecordBareKeywords(line, recordedBefore);
        }
        else
        {
            if (line.Length != 1 || line[0].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                return null;
            }

            string symbol = line[0].Text;
            RecordConditionalIdentifier(line[0]);
            SymbolCondition? defined = _options.BothBranchSymbols.Contains(symbol) ? SymbolOrDefinition(symbol) : GetDefinedCondition(symbol);
            first = name == "ifdef" ? defined : defined?.Negate();
        }

        if (first is not { IsUnknown: false } written || !written.EnumerateSymbols().Any())
        {
            return null;
        }

        for (int i = lineEnd; i < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.HashToken || !tokens[i].IsAtLineStart || i + 1 >= tokens.Length)
            {
                continue;
            }

            if (tokens[i + 1].Text != "endif")
            {
                continue;
            }

            int end = SkipToNextLine(tokens, i);

            return !CallsConfigurationDependentMacro(lineEnd, end)
                   && ReadRegionBranches(tokens, lineEnd, end, FixUnmergedSymbols(written)) is { } branches
                ? new FollowingRegion(directive, hash, end, branches)
                : null;
        }

        return null;
    }

    /// <summary>
    /// 最初の領域の分岐に、単位の中に続く領域の分岐を組み合わせてつなぐ。
    /// </summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="branches">最初の領域の分岐。</param>
    /// <param name="regionEnd">最初の領域の終わり。</param>
    /// <param name="following">続く領域。</param>
    /// <param name="count">組み合わせる続く領域の数。</param>
    /// <returns>組み合わせごとの条件と中身 (続く領域の間のトークンも含む)。組み合わせが上限を超えれば <see langword="null"/>。</returns>
    /// <remarks>同時に成り立たない組み合わせは作らない (<c>_LAYER_COUNT &gt;= 4</c> なら <c>_LAYER_COUNT &gt;= 3</c> も成り立つ)。</remarks>
    private List<(SymbolCondition Condition, ImmutableArray<ShaderSyntaxToken> Tokens)>? CombineFollowingRegions(
        ImmutableArray<ShaderSyntaxToken> tokens,
        List<(SymbolCondition Condition, ImmutableArray<ShaderSyntaxToken> Tokens)> branches,
        int regionEnd,
        List<FollowingRegion> following,
        int count)
    {
        List<(SymbolCondition Condition, ImmutableArray<ShaderSyntaxToken> Tokens)> combined = branches;
        int cursor = regionEnd;

        foreach (FollowingRegion region in following.Take(count))
        {
            ImmutableArray<ShaderSyntaxToken> between = [.. tokens.Skip(cursor).Take(region.Start - cursor)];
            List<(SymbolCondition Condition, ImmutableArray<ShaderSyntaxToken> Tokens)> next = [];

            foreach ((SymbolCondition condition, ImmutableArray<ShaderSyntaxToken> body) in combined)
            {
                foreach ((SymbolCondition branchCondition, ImmutableArray<ShaderSyntaxToken> branchBody) in region.Branches)
                {
                    SymbolCondition both = _options.SymbolConstraints.Apply(condition.And(branchCondition));

                    if (!both.IsNever && !both.IsUnknown && _options.SymbolConstraints.IsPossible(both))
                    {
                        next.Add((both, [.. body, .. between, .. branchBody]));
                    }
                }
            }

            if (next.Count > MaxHoistedBranches)
            {
                return null;
            }

            combined = next;
            cursor = region.End;
        }

        return combined;
    }

    /// <summary>
    /// 波括弧が初期化のものだけかを判定する。
    /// </summary>
    /// <param name="tokens">調べるトークン。</param>
    /// <returns>ブロックを開く波括弧が無ければ <see langword="true"/>。</returns>
    /// <remarks>
    /// 初期化の波括弧は <c>=</c> / <c>,</c> / <c>{</c> の直後に来る (<c>float4 c = { 1, 2 };</c>)。
    /// それ以外は関数や <c>if</c> の本体、構造体などのブロックであり、複製しない。
    /// </remarks>
    private static bool HasOnlyInitializerBraces(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.OpenBraceToken
                && (i == 0 || tokens[i - 1].Kind is not (ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.OpenBraceToken)))
            {
                return false;
            }
        }

        return true;
    }
}
