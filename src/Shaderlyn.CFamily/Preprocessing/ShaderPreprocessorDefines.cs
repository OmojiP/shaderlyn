using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// #define と #undef。マクロ表の更新。
/// </summary>
internal sealed partial class ShaderPreprocessor
{
    // --------------------------------------------------------------------
    // #define / #undef
    // --------------------------------------------------------------------

    /// <summary>
    /// <c>#define</c> を処理する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 関数形式かオブジェクト形式かは
    /// <b>マクロ名の直後に空白を挟まず開き括弧が続くか</b>で決まる。
    /// <c>#define A(x) x</c> は関数形式、<c>#define A (x) x</c> はオブジェクト形式で
    /// 本体が <c>(x) x</c> になる。この区別を誤ると展開結果がまったく別のものになる。
    /// </para>
    /// </remarks>
    /// <param name="directiveToken">指令名のトークン。</param>
    private void ProcessDefine(ShaderSyntaxToken directiveToken)
    {
        ImmutableArray<ShaderSyntaxToken> line = ReadDirectiveLine();

        if (line.IsEmpty || line[0].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            Report(ShaderDescriptors.PreprocessorError, GetDirectiveLocation(line, directiveToken),
                "#define にはマクロ名が必要です。");
            return;
        }

        MacroDefinition definition = ParseMacroDefinition(line, report: true);
        ShaderSyntaxToken nameToken = line[0];
        bool inBranch = IsInConfigurationDependentBranch;
        definition.IsDefinedOutsideBranches = !inBranch;

        // 中身の違う再定義は、どちらが使われるかが読み手に分からない。
        // #undef してから定義し直すのが正しい書き方である。
        // 同じ中身の再定義は書き手の意図どおりなので何も言わない。
        //
        // 解析しているファイルの中で完結する場合だけ報告する。
        // Unity のヘッダは、取り込む順序で中身を差し替える書き方を多用している。
        // 実測では、絞らずに報告すると Unity 同梱の 109 件のうち 105 件が誤検出になった。
        // 並べた分岐の中では、どちらの定義も別の構成のものである。条件付きの検査が見る。
        if (!IsInKeptBranch
            && _macros.TryGetValue(nameToken.Text, out MacroDefinition? previous)
            && IsInRootSource(previous.NameToken)
            && IsInRootSource(nameToken)
            && !HasSameBody(previous, definition, _options.GlslRules)
            && !IsReportedConditionally(nameToken.Text))
        {
            Report(ShaderDescriptors.MacroRedefinition, nameToken.GetLocation(),
                $"マクロ '{nameToken.Text}' を中身を変えて再定義しています。"
                + "#undef してから定義してください。");
        }

        RecordConditionalDefinition(nameToken, line);
        RecordHeaderDefinition(nameToken, definition);
        RecordMergedDefinition(nameToken.Text);
        SetMacro(nameToken.Text, definition);

        // 構成によって変わる条件の中で定義された名前は、構成が変われば別のものになる。
        // 本体が構成によって変わる名前を参照していても同じである。
        // インクルードガードや SHADER_API_* の中の定義は、どの構成でも同じなので数えない。
        // 並べなかった領域の中だけの定義は、その領域の条件のシンボルとともに覚える (_unmergedDefinitionSymbols)。
        if (inBranch || BodyReferencesConfigurationDependentName(definition))
        {
            AddConditionallyDefined(
                nameToken.Text,
                inBranch && UnmergedDefinitionSymbolsHere() is { } symbols ? AddBodyUnmergedSymbols(line.Skip(1), symbols) : null);
        }
    }

    /// <summary>
    /// <c>#define</c> の行をマクロ定義として読む。
    /// </summary>
    /// <param name="line">指令の行のトークン。先頭はマクロ名。</param>
    /// <param name="report">書き方の誤りを報告するかどうか。</param>
    /// <returns>読み取った定義。</returns>
    /// <remarks>
    /// <para>
    /// 関数形式かオブジェクト形式かは
    /// <b>マクロ名の直後に空白を挟まず開き括弧が続くか</b>で決まる。
    /// <c>#define A(x) x</c> は関数形式、<c>#define A (x) x</c> はオブジェクト形式で
    /// 本体が <c>(x) x</c> になる。この区別を誤ると展開結果がまったく別のものになる。
    /// </para>
    /// <para>
    /// 読み飛ばす分岐の <c>#define</c> も、条件付きで覚えるために同じ読み方をする。
    /// そちらでは報告しない。その分岐はこの構成では処理していないので、
    /// 同じ誤りを構成ごとに何度も報告することになる。
    /// </para>
    /// </remarks>
    private MacroDefinition ParseMacroDefinition(ImmutableArray<ShaderSyntaxToken> line, bool report)
    {
        ShaderSyntaxToken nameToken = line[0];
        int index = 1;

        bool isFunctionLike = index < line.Length
            && line[index].Kind == ShaderSyntaxKind.OpenParenToken
            && IsAdjacent(nameToken, line[index]);

        ImmutableArray<string>.Builder parameters = ImmutableArray.CreateBuilder<string>();
        bool isVariadic = false;

        if (isFunctionLike)
        {
            index++;

            while (index < line.Length && line[index].Kind != ShaderSyntaxKind.CloseParenToken)
            {
                if (line[index].Kind == ShaderSyntaxKind.CommaToken)
                {
                    index++;
                    continue;
                }

                if (line[index].Kind == ShaderSyntaxKind.DotToken)
                {
                    // 可変長引数の "..." は 3 つのドットとして字句解析される。
                    while (index < line.Length && line[index].Kind == ShaderSyntaxKind.DotToken)
                    {
                        index++;
                    }

                    isVariadic = true;
                    continue;
                }

                if (line[index].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    // 同じ名前の仮引数が 2 つあると、どちらに置き換えるか決まらない。
                    if (report && parameters.Contains(line[index].Text, StringComparer.Ordinal))
                    {
                        Report(ShaderDescriptors.PreprocessorError, line[index].GetLocation(),
                            $"マクロ '{nameToken.Text}' の仮引数 '{line[index].Text}' が重複しています。");
                    }

                    parameters.Add(line[index].Text);
                    index++;
                    continue;
                }

                if (report)
                {
                    Report(ShaderDescriptors.PreprocessorError, line[index].GetLocation(),
                        $"マクロの仮引数として解釈できません: '{line[index].Text}'");
                }

                index++;
            }

            if (index < line.Length)
            {
                index++;
            }
            else if (report)
            {
                Report(ShaderDescriptors.PreprocessorError, nameToken.GetLocation(),
                    "マクロの仮引数の括弧が閉じられていません。");
            }
        }

        return new MacroDefinition(
            nameToken.Text,
            nameToken,
            isFunctionLike,
            parameters.ToImmutable(),
            isVariadic,
            [.. line.Skip(index)]);
    }

    /// <summary>
    /// 並べた分岐の中の定義を覚える。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <remarks>
    /// <para>
    /// <b>並べた分岐の <c>#define</c> は、どの構成でも効いてしまう。</b>
    /// マクロ表は 1 つしかなく、展開も 1 回しか行わない。
    /// 条件の中でしか使われない前提で並べているので (<c>CanMerge</c>)、
    /// コードとして展開されたら前提が崩れる。そのときに並べ直せるよう、条件のシンボルを覚えておく。
    /// </para>
    /// <para>
    /// <b>並べた分岐の外で、構成によらずに定義し直したら、覚えた条件を捨てる。</b>
    /// その後は、どの構成でもその定義になる。Unreal の LumenSceneDirectLightingStochastic.usf は
    /// <c>#if USE_RECT_LIGHT</c> の中で <c>USE_SOURCE_TEXTURE</c> を 1 と定義し、取り込む MegaLights.ush がどの構成でも定義し直す
    /// (中身を変えた再定義として報告する)。捨てないと、RectLight.ush の <c>#if USE_SOURCE_TEXTURE</c> で、
    /// 並べた分岐で定義したマクロを使用したとして USE_RECT_LIGHT を並べ直していた。
    /// </para>
    /// </remarks>
    private void RecordMergedDefinition(string name)
    {
        if (!IsInKeptBranch)
        {
            if (!IsInsideKeptBranch && !IsInConfigurationDependentBranch && !_hoisting && _mergedMacros.Remove(name))
            {
                _mergedMacroDefinitions.Remove(name);
                Record(recording => recording.MergedMacros[name] = []);
            }

            return;
        }

        ImmutableArray<string> symbols = [.. CurrentCondition.EnumerateSymbols()];

        if (!symbols.IsEmpty)
        {
            _mergedMacros[name] = symbols;
            Record(recording => recording.MergedMacros[name] = symbols);

            _mergedMacroDefinitions[name] = _mergedMacroDefinitions.TryGetValue(name, out (SymbolCondition Condition, int Count) previous)
                ? (previous.Condition.Or(CurrentCondition), previous.Count + 1)
                : (CurrentCondition, 1);
        }
    }

    /// <summary>取り込みの展開結果を使い回す鍵に入れる、マクロの状態のハッシュ。</summary>
    /// <remarks>
    /// 同じマクロ表でも、どのマクロが構成によって変わるか、ヘッダのマクロがどの条件で定義されたかが違えば、
    /// 並べる分岐も条件の読み方も変わる。
    /// </remarks>
    private ulong CacheStateHash => _macroTableHash ^ _conditionallyDefinedHash ^ _headerDefinitionsHash;

    /// <summary>
    /// 取り込んだヘッダのマクロ定義を、定義がある条件とともに覚える。
    /// </summary>
    /// <param name="nameToken">マクロ名のトークン。</param>
    /// <remarks>
    /// <para>
    /// 並べた分岐の中の定義は、その分岐の条件のもとで定義されたものとして覚える。
    /// 並べた分岐の外の定義は、すでに条件付きで覚えている名前だけを「常に」として覚え直す。
    /// すべての名前を覚えると、ヘッダの数千のマクロを抱えることになる。
    /// </para>
    /// <para>
    /// 条件は並べた分岐の条件 (<see cref="CurrentCondition"/>) を使う。
    /// ヘッダの条件は解析しているファイルのシンボルを経路の条件として読まない (<see cref="TryReadPathCondition"/>) ので、
    /// 経路の条件では足りない。
    /// </para>
    /// <para>
    /// <b>定義の本体も覚える。</b>
    /// 条件 C の下の定義は、それまでの定義の条件を「元の条件 ∧ ¬C」に縮めてから加える。
    /// 縮めた定義どうしは条件が重ならないので、使用する文を定義ごとに複製できる (条件の巻き上げ。<see cref="GetHoistableDefinitions"/>)。
    /// 以前は条件しか覚えておらず、ヘッダが並べた分岐で書き分けたマクロをコードで使用すると、
    /// そのシンボルを並べ直して構成ごとに展開していた (URP の <c>OUTPUT_DBUFFER</c>、HDRP の <c>DEBUG_DISPLAY</c> の分岐)。
    /// </para>
    /// </remarks>
    /// <param name="definition">読み取った定義。</param>
    /// <param name="skipped">読み飛ばした分岐の定義か。マクロ表には入らないので、記録の今の定義 (<see cref="ConditionalDefinitions.Current"/>) は変えない。</param>
    /// <remarks>
    /// <para>
    /// <b>巻き上げで補えるかもしれない領域 (<see cref="ConditionalState.RecordsDefinitions"/>) では、定義の条件 (<see cref="CurrentDefinitionCondition"/>) で記録する。</b>
    /// その領域は並べないので、並べた分岐の条件には領域の条件が入らない。読み飛ばした分岐の定義も記録する。
    /// まだ記録していない名前は、それまでの定義を「常に」の定義として縮める (定義が書かれない分岐では、それまでの定義が有効なまま)。
    /// 条件を読めなければ、領域を補えないものにする (<see cref="AbandonDefinitionRecording"/>)。
    /// </para>
    /// </remarks>
    private void RecordHeaderDefinition(ShaderSyntaxToken nameToken, MacroDefinition definition, bool skipped = false)
    {
        if (IsInRootFile(nameToken))
        {
            return;
        }

        bool recording = IsRecordingDefinitions;
        SymbolCondition condition = recording ? _options.SymbolConstraints.Apply(CurrentDefinitionCondition) : CurrentCondition;
        bool tracked = _headerDefinitions.TryGetValue(nameToken.Text, out ConditionalDefinitions? existing);

        if (recording && condition.IsUnknown)
        {
            AbandonDefinitionRecording();
            return;
        }

        if (condition.IsAlways && !tracked)
        {
            return;
        }

        ImmutableArray<ConditionalDefinition> before = existing?.Definitions
            ?? (recording && _macros.TryGetValue(nameToken.Text, out MacroDefinition? current) ? [new(SymbolCondition.Always, current)] : []);
        MacroDefinition? present = skipped ? (existing is not null ? existing.Current : _macros.GetValueOrDefault(nameToken.Text)) : definition;

        SetHeaderDefinition(
            nameToken.Text,
            new ConditionalDefinitions([.. NarrowDefinitions(before, condition), new(condition, definition)], present)
            {
                IncludesKeyword = existing?.IncludesKeyword ?? false,
            });
    }

    /// <summary>定義の条件を、その条件の外に縮める。どの構成でも有効でなくなった定義は除く。</summary>
    /// <param name="definitions">今までの定義。</param>
    /// <param name="written">新しく書いた (定義・削除した) 条件。</param>
    /// <returns>縮めた定義。</returns>
    /// <remarks>書いた条件が不明な場合は縮めない (以前と同じく、条件の和をとるだけになる)。</remarks>
    private IEnumerable<ConditionalDefinition> NarrowDefinitions(ImmutableArray<ConditionalDefinition> definitions, SymbolCondition written)
    {
        if (written.IsUnknown)
        {
            return definitions;
        }

        SymbolCondition kept = written.Negate();

        return definitions
            .Select(d => d with { Condition = d.Condition.And(kept) })
            .Where(d => !d.Condition.IsNever && (d.Condition.IsUnknown || _options.SymbolConstraints.IsPossible(d.Condition)));
    }

    /// <summary>ヘッダのマクロの、条件付きの定義を書き換える。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="definitions">条件付きの定義。<see langword="null"/> の場合は忘れる。</param>
    private void SetHeaderDefinition(string name, ConditionalDefinitions? definitions)
    {
        NoteHeaderDefinitionWrite(name);
        ForgetHoistLookups();

        if (_headerDefinitions.RawTryGetValue(name, out ConditionalDefinitions? previous))
        {
            _headerDefinitionsHash ^= HashHeaderDefinition(name, previous);
            _headerDefinitions.RawRemove(name);
        }

        if (definitions is not null)
        {
            ConditionalDefinitions present = definitions;

            foreach (ConditionalDefinition definition in present.Definitions)
            {
                NoteRecordedName(name, definition.Definition);
            }

            _headerDefinitions.RawSet(name, present);
            _headerDefinitionsHash ^= HashHeaderDefinition(name, present);
        }

        Record(recording => recording.HeaderDefinitionChanges.Add(new(name, definitions)));
    }

    /// <summary>定義を記録した名前を、定義を書いたファイルごとに覚える (<see cref="_recordedNamesByFile"/>)。</summary>
    /// <param name="name">名前。</param>
    /// <param name="definition">定義。マクロの展開から出た定義は、ファイルが決まらないので覚えない。</param>
    private void NoteRecordedName(string name, MacroDefinition? definition)
    {
        if (definition is null || definition.NameToken.IsFromMacroExpansion || definition.NameToken.Source.FilePath is not { } file)
        {
            return;
        }

        if (!_recordedNamesByFile.TryGetValue(file, out HashSet<string>? names))
        {
            names = new(StringComparer.Ordinal);
            _recordedNamesByFile[file] = names;
        }

        names.Add(name);
    }

    /// <summary>条件の中で定義された名前 1 つ分のハッシュ。</summary>
    /// <param name="name">名前。</param>
    /// <returns>ハッシュ。並べなかった領域の中だけで定義した名前は、その領域の条件のシンボルも数える。</returns>
    private ulong HashConditionallyDefined(string name)
        => ((ulong)StringComparer.Ordinal.GetHashCode(name) * 0x9E3779B97F4A7C15UL) ^ HashUnmergedDefinitionSymbols(name);

    /// <summary>
    /// 並べなかった領域に関わる、名前 1 つの記録のハッシュ (<see cref="_unmergedDefinitionSymbols"/> と <see cref="_unmergedChoiceSymbols"/>)。
    /// </summary>
    /// <param name="name">名前。</param>
    /// <returns>ハッシュ。どちらにも存在しなければ 0。</returns>
    private ulong HashUnmergedDefinitionSymbols(string name)
        => HashSymbolSet(_unmergedDefinitionSymbols.TryGetValue(name, out ImmutableHashSet<string>? definition) ? definition : null, 0x2545F4914F6CDD1DUL)
           ^ (_unmergedChoiceSymbols.TryGetValue(name, out ImmutableHashSet<string>? choice)
               ? (choice is null ? 0x6A09E667F3BCC909UL : HashSymbolSet(choice, 0x3C6EF372FE94F82BUL))
               : 0UL);

    /// <summary>シンボルの集合のハッシュ。</summary>
    /// <param name="symbols">シンボル。<see langword="null"/> なら 0。</param>
    /// <param name="seed">集合の種類ごとに変える初期値。</param>
    /// <returns>ハッシュ。</returns>
    /// <remarks>シンボルの順序によらない値にする。</remarks>
    private static ulong HashSymbolSet(ImmutableHashSet<string>? symbols, ulong seed)
    {
        if (symbols is null)
        {
            return 0UL;
        }

        ulong hash = seed;

        foreach (string symbol in symbols)
        {
            hash ^= Mix(NameHash(symbol));
        }

        return Mix(hash);
    }

    /// <summary>ヘッダのマクロ 1 つ分のハッシュ。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="definitions">条件付きの定義。</param>
    /// <returns>ハッシュ。</returns>
    /// <remarks>定義の本体と、マクロ表に入れた定義も数える。条件が同じでも本体が違えば、巻き上げで複製する文が変わる。</remarks>
    private static ulong HashHeaderDefinition(string name, ConditionalDefinitions definitions)
    {
        ulong hash = (ulong)(uint)StringComparer.Ordinal.GetHashCode(name);
        hash = (hash * 0x100000001B3UL) ^ (definitions.Current is { } current ? HashMacro(name, current) : 0UL);

        foreach (ConditionalDefinition definition in definitions.Definitions)
        {
            hash = (hash * 0x100000001B3UL) ^ (ulong)(uint)definition.Condition.GetHashCode();
            hash = (hash * 0x100000001B3UL) ^ HashMacro(name, definition.Definition);
        }

        return hash * 0xC2B2AE3D27D4EB4FUL;
    }




    /// <summary>並べ直すシンボルを覚える。定義ごとに複製している最中は保留する (<see cref="_pendingHoistConflicts"/>)。</summary>
    /// <param name="symbols">並べ直すシンボル。</param>
    private void AddMergedMacroConflicts(ImmutableArray<string> symbols)
    {
        if (_hoisting)
        {
            _pendingHoistConflicts.UnionWith(symbols);
            return;
        }

        _mergedMacroConflicts.UnionWith(symbols);
        Record(recording => recording.MergedMacroConflicts.UnionWith(symbols));
    }

    /// <summary>その条件の下で、マクロの定義が 1 つに決まり、それが今のマクロ表の定義かを判定する。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="within">条件。</param>
    /// <returns>決まれば <see langword="true"/>。</returns>
    private bool IsDeterminedWithin(string name, SymbolCondition within)
        => GetHoistableDefinitions(name, checkCallForm: false, within: within) is [var only]
           && IsSameDefinition(name, only.Definition, _macros.GetValueOrDefault(name));

    /// <summary>
    /// 並べた分岐で定義したマクロが、コードとして展開されたことを覚える。
    /// </summary>
    /// <param name="name">展開したマクロの名前。</param>
    /// <param name="atExpansion">
    /// 展開したその場で呼んでいるか。取り込みの結果を使い回したときは <see langword="false"/> で、使う位置の条件が分からない。
    /// </param>
    /// <remarks>
    /// その展開はどれか 1 つの構成のものでしかない。
    /// 呼び出し側は、このシンボルを並べずに展開し直す (<c>ShaderCompilation.Build</c>)。
    /// </remarks>
    private void NoteMergedMacroUse(string name, bool atExpansion = true)
    {
        // 値を持つシンボルをコードで展開したかを覚える (PreprocessResult.CodeValueSymbols)。
        // 取り込みの結果を使い回したときも分かるよう、展開した名前の記録に加える (使い回すと、ここが atExpansion: false で呼ばれる)。
        // 値の出どころを付けた本体 (DefinePredefinedMacros) は、出力に加えたときに記録する (ShaderPreprocessor の _valueConstantSymbols)。
        if (!_expandingCondition
            && _options.ValueSymbols.ContainsKey(name)
            && !(_macros.TryGetValue(name, out MacroDefinition? valueMacro) && valueMacro.Body is [{ ValueSymbol: not null }]))
        {
            _codeValueSymbols.Add(name);

            if (atExpansion)
            {
                Record(recording => recording.ExpandedRootMacros.Add(name));
            }
        }

        // 並べた条件の式の評価では、分岐をどちらも並べるので、展開した値は分岐を選ぶのに使用しない。
        // 読み飛ばす分岐の中の条件も同じである。
        if (_expandingCondition && _evaluatingKeptCondition)
        {
            return;
        }

        // 条件ごとの定数のマクロとして残す展開は、値を構成ごとに判定するので、どの構成の展開としても正しい (ConstantChoicesOf)。
        // 並べ直さず、使い回したときに当て直す記録 (ExpandedRootMacros) もしない (使い回す鍵はマクロ表と設定が同じことなので、同じ判断になる)。
        if (_constantExpansion == name)
        {
            return;
        }

        NoteUnhoistedExpansion(name, atExpansion);

        // 定義ごとに複製している最中の展開は、それぞれの定義の条件付きで並ぶ。どれか 1 つの構成のものではない。
        // 利用者が書いたヘッダで書き分けたマクロは、これで構成ごとの展開をしなくて済む。
        // 単位ごとに複製している最中も同じである。定義は、分岐の条件の下の定義に差し替えてある (TryHoistUnitWithDirectives)。
        if (atExpansion && ((_hoisting && _hoistingMacros.Contains(name)) || IsUnitHoisting(name)))
        {
            return;
        }

        // 複製の中で展開した別のマクロは、複製の条件の下で定義が 1 つに決まり、それがマクロ表の定義なら、その複製の構成の展開である。
        // 複製の条件を見ないと、URP の LIGHT_LOOP_BEGIN を _CLUSTER_LIGHT_LOOP の定義で複製したときに、本体の URP_FP_DIRECTIONAL_LIGHTS_COUNT
        // (_CLUSTER_LIGHT_LOOP のときだけ定義される) を「どれか 1 つの構成の展開」と数え、_CLUSTER_LIGHT_LOOP を並べ直していた。
        // ヘッダの定義の記録は並べた分岐の条件しか持たないので、並べなかった領域で選んだ定義がその条件のシンボルで変わるなら判断できない (DependsOnUnmergedChoice)。
        if (atExpansion
            && _hoisting
            && IsDeterminedWithin(name, CurrentCondition.And(_hoistingCondition))
            && !DependsOnUnmergedChoice(name, CurrentCondition.And(_hoistingCondition)))
        {
            return;
        }

        // 並べた分岐の中で、定義ごとに複製できるマクロを 1 通りで展開した (複製を諦めた、文の始まりが不明)。
        // その展開は、分岐の条件と同時に成り立つ定義が 1 つだけでなければ、どれか 1 つの構成のものでしかない。
        // 呼ぶ領域を並べたのは複製できる前提なので (CallsConfigurationDependentMacro)、定義の条件のシンボルを並べ直す。
        // 巻き上げで補えるかもしれない領域 (並べていない) のマクロは並べ直さない。補えなかった使用として数えたので (NoteUnhoistedExpansion)、
        // その領域は並べないまま、構成ごとに展開する。並べ直すと、同じシンボルのほかの領域まで並べなくなる
        // (HDRP の TerrainLit_Splatmap.hlsl の SampleResults を #ifdef _TERRAIN_8_LAYERS の中で使用すると、_MASKMAP の領域のすべてを並べなくなった)。
        if (atExpansion && IsInKeptBranch && !_hoistableMacros.Contains(name) && GetHoistableDefinitions(name, checkCallForm: false) is { } definitions)
        {
            SymbolCondition enclosing = CurrentCondition;
            List<(SymbolCondition Condition, MacroDefinition? Definition)> live =
            [
                .. definitions.Where(d =>
                {
                    SymbolCondition both = _options.SymbolConstraints.Apply(enclosing.And(d.Condition));
                    return !both.IsNever && (both.IsUnknown || _options.SymbolConstraints.IsPossible(both));
                }),
            ];

            // 本体が同じ定義は 1 つの分岐にまとめてある (GetHoistableDefinitions)。同じ定義かは本体で比較する。
            if (live.Count != 1 || !IsSameDefinition(name, live[0].Definition, _macros.GetValueOrDefault(name)))
            {
                AddMergedMacroConflicts([.. definitions.SelectMany(d => d.Condition.EnumerateSymbols()).Distinct(StringComparer.Ordinal)]);
            }
        }

        // 定義した分岐の中 (定義の条件を含む条件の下) で使うなら、どの構成でもその定義が効いている。
        if (atExpansion && IsUsedWhereDefined(name))
        {
            return;
        }

        // 今いる並べた分岐の条件の下で定義が 1 つに決まり、それがマクロ表の定義なら、その分岐のどの構成でもその定義で展開される。
        // 複製の中の展開 (上の _hoistingCondition) と同じ判定である。見ないと、URP の Lighting.hlsl の #ifdef _ADDITIONAL_LIGHTS_VERTEX の中の LIGHT_LOOP_BEGIN
        // (!_CLUSTER_LIGHT_LOOP の側で、for のループを開く定義だけが残る) を「どれか 1 つの構成の展開」と数え、
        // RealtimeLights.hlsl を最初に取り込んだ DEBUG_DISPLAY の分岐のシンボルまで並べ直していた。
        // DEBUG_DISPLAY を並べ直すと、既定の木にその分岐の中身が無くなり、DEBUG_DISPLAY の構成も中の領域を並べられない (MergeOnlyRegions)。
        // ただし、ヘッダの定義の記録は並べた分岐の条件しか持たない。並べなかった領域で選んだ定義が、その条件のシンボルで変わるなら判断できない (DependsOnUnmergedChoice)。
        if (atExpansion && IsInKeptBranch && IsDeterminedWithin(name, CurrentCondition) && !DependsOnUnmergedChoice(name, CurrentCondition))
        {
            return;
        }

        // どの構成でも同じ定義の場合は、展開は構成で変わらない (IsSameInEveryConfiguration)。
        if (_mergedMacros.TryGetValue(name, out ImmutableArray<string> symbols) && !IsSameInEveryConfiguration(name))
        {

            // 定義を記録する領域の条件を評価している間は、条件に書かれた名前と同じく、補えたかが決まるまで待つ (NoteMergedMacroConditionUse)。
            if (_expandingCondition && _choosingRecordedBranch && _conditionRegion is { } region)
            {
                NoteMergedMacroConditionUse([name], region.Pushed ? null : region.Directive);
            }
            else
            {
                AddMergedMacroConflicts(symbols);
            }
        }

        // 取り込みの結果は使い回される。そのときは展開をやり直さないので、記録から知るしかない。
        if (_conditionalMacros.ContainsKey(name))
        {
            Record(recording => recording.ExpandedRootMacros.Add(name));
        }
    }

    /// <summary>並べた分岐で定義したマクロを、定義した条件の下で使っているかを判定する。</summary>
    /// <param name="name">展開したマクロの名前。</param>
    /// <returns>定義が 1 つだけで、今の位置の条件がその定義の条件を含んでいれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <code>
    /// #ifdef _A
    /// #define USE_A_IN_CODE 1
    /// float G() { return USE_A_IN_CODE; }   // _A のときにしか無い。そのとき定義も効いている
    /// #endif
    /// </code>
    /// </remarks>
    private bool IsUsedWhereDefined(string name)
    {
        if (!_mergedMacroDefinitions.TryGetValue(name, out (SymbolCondition Condition, int Count) definition)
            || definition.Count != 1
            || definition.Condition.IsUnknown)
        {
            return false;
        }

        SymbolCondition use = CurrentCondition;

        return !use.IsUnknown && !_options.SymbolConstraints.IsPossible(use.And(definition.Condition.Negate()));
    }

    /// <summary>
    /// 並べた分岐で定義したマクロが、今の位置ではどの構成でも同じ定義になるかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>どの構成でも定義があり、どの定義も今のマクロ表の定義と同じ本体の場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>どの構成でも同じ定義の場合は、使用しても展開は構成で変わらない。並べ直す必要はない。</b>
    /// Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush は、<c>MANUAL_VERTEX_FETCH</c> を頂点ファクトリの値ごとに <c>1</c> と定義する。
    /// MeshDecals.usf が宣言した値はどれも定義する値なので、LocalVertexFactory.ush の <c>#ifndef</c> の側の <c>0</c> の定義は、どの構成にも存在しない。
    /// 以前は並べた分岐で定義したマクロとして、<c>#if MANUAL_VERTEX_FETCH</c> の使用で値の条件をすべて並べ直していた。
    /// </para>
    /// <para>
    /// どの構成でも定義があるかは、今いる並べた分岐の条件と宣言の制約の下で、定義がある条件が「常に」になるかで判定する (<see cref="GetDefinedCondition"/>)。
    /// </para>
    /// </remarks>
    private bool IsSameInEveryConfiguration(string name)
    {
        // 答えは定義と今いる並べた分岐の条件で決まる。定義が変われば捨てる (ForgetHoistLookups)。
        // マクロを使用するたびに求めると、Unreal の頂点ファクトリのヘッダを取り込むファイルで、確保量が 2 倍近くになった。
        (string, SymbolCondition) key = (name, CurrentCondition);

        if (!_everyConfigurationLookups.TryGetValue(key, out bool same))
        {
            same = ComputeIsSameInEveryConfiguration(name);
            _everyConfigurationLookups[key] = same;
        }

        return same;
    }

    /// <summary><see cref="IsSameInEveryConfiguration"/> の結果。名前と、今いる並べた分岐の条件ごと。</summary>
    private readonly Dictionary<(string Name, SymbolCondition Where), bool> _everyConfigurationLookups = [];

    /// <summary><see cref="IsSameInEveryConfiguration"/> を求める。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>どの構成でも同じ定義の場合は <see langword="true"/>。</returns>
    private bool ComputeIsSameInEveryConfiguration(string name)
    {
        // 並べなかった領域で選んだ定義は、ヘッダの記録では区別できない (_unmergedChoiceSymbols)。
        // その領域のシンボルが今いる並べた分岐の条件に現れれば、記録が同じでも構成で変わる。
        if (!_macros.TryGetValue(name, out MacroDefinition? current) || DependsOnUnmergedChoice(name, CurrentCondition))
        {
            return false;
        }

        // 本体の比較を先に行う。定義がある条件を求めるのは、宣言の制約で条件を調べるので重い (Unreal の頂点ファクトリの値は 20 を超える)。
        bool any = false;

        if (_conditionalMacros.TryGetValue(name, out List<ConditionalMacro>? root))
        {
            foreach (ConditionalMacro definition in root)
            {
                any = true;

                if (!IsSameDefinition(name, definition.Definition, current))
                {
                    return false;
                }
            }
        }

        if (_headerDefinitions.TryGetValue(name, out ConditionalDefinitions? header))
        {
            if (!IsCurrent(name, header))
            {
                return false;
            }

            foreach (ConditionalDefinition definition in header.Definitions)
            {
                any = true;

                if (!IsSameDefinition(name, definition.Definition, current))
                {
                    return false;
                }
            }
        }

        return any ? GetDefinedCondition(name) is { IsAlways: true } : IsUntrackedHoistableMacro(name);
    }

    /// <summary>
    /// 巻き上げで補えるかもしれない領域で定義したマクロのうち、どの構成の定義も記録に残っていないものかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>記録に残っていない場合は <see langword="true"/>。今のマクロ表の状態 (定義の有無と本体) が、どの構成でも同じである。</returns>
    /// <remarks>
    /// <para>
    /// その領域の定義は、分岐ごとに定義の条件で記録する (解析しているファイルは経路の条件、ヘッダは <see cref="CurrentDefinitionCondition"/>)。
    /// 記録しないのは、どの構成でも通らない分岐の定義と、その後に「常に」で書き換えた定義 (<c>#ifndef</c> の既定の値、<c>#undef</c>) だけである。
    /// </para>
    /// <para>
    /// Unreal の SSDSpatialAccumulation.usf は、<c>#elif CONFIG_SIGNAL_PROCESSING == SIGNAL_PROCESSING_DIFFUSE_SPHERICAL_HARMONIC &amp;&amp; 0</c> の分岐でだけ
    /// <c>CONFIG_SIGNAL_VGPR_COMPRESSION</c> を定義し、取り込む SSDSignalAccumulator.ush が <c>#ifndef</c> で既定の値を与える。
    /// 以前はその <c>#ifndef</c> とその後の展開を補えなかった使用と数え、信号の種類と段階を構成ごとに展開していた。
    /// </para>
    /// </remarks>
    private bool IsUntrackedHoistableMacro(string name)
        => _hoistableMacros.Contains(name) && !_headerDefinitions.ContainsKey(name) && !_conditionalMacros.ContainsKey(name);

    /// <summary>2 つの定義が、同じ本体の定義かを判定する。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="a">一方の定義。定義が存在しない場合は <see langword="null"/>。</param>
    /// <param name="b">もう一方の定義。</param>
    /// <returns>どちらも存在しないか、同じ本体の場合は <see langword="true"/>。</returns>
    private static bool IsSameDefinition(string name, MacroDefinition? a, MacroDefinition? b)
        => ReferenceEquals(a, b) || (a is not null && b is not null && HashMacro(name, a) == HashMacro(name, b));

    /// <summary>条件付きで覚えるマクロの定義 1 つ。</summary>
    /// <param name="Body">名前より後ろの記述。仮引数の括弧も含む。</param>
    /// <param name="Condition">その定義に通る条件。</param>
    /// <param name="Definition">読み取った定義。巻き上げに使う。</param>
    /// <param name="IsUncertain">
    /// 条件が実際より広いかもしれないか (経路に読めない条件がある。<see cref="ConditionalState.IsPathUnreadable"/>)。
    /// </param>
    private readonly record struct ConditionalMacro(
        string Body,
        SymbolCondition Condition,
        MacroDefinition Definition,
        bool IsUncertain = false);

    /// <summary>
    /// 解析しているファイルのマクロ定義を、条件付きで覚える。
    /// </summary>
    /// <param name="nameToken">マクロ名のトークン。</param>
    /// <param name="line">指令の行のトークン。先頭はマクロ名。</param>
    /// <remarks>
    /// <para>
    /// <b>読み飛ばした分岐の定義も覚える。</b>
    /// <c>#ifdef _A</c> と <c>#ifdef _B</c> の両方で同じ名前を違う中身で定義すると、
    /// 両方が有効な構成では「中身を変えた再定義」になる。
    /// 単一構成の展開ではどちらか一方しか通らないので、条件を持たなければ気づけない。
    /// </para>
    /// <para>
    /// Unity やパッケージのヘッダの定義は覚えない。取り込む順序で中身を差し替える書き方を多用しており、
    /// 条件も追えていない。利用者が直せる範囲でもない。
    /// </para>
    /// <para>
    /// <b>利用者が書いたヘッダの定義は、並べた分岐の条件 (<see cref="CurrentCondition"/>) 付きで覚える。</b>
    /// 使う文を定義ごとに複製できる (条件の巻き上げ)。覚えずにいると、ヘッダで書き分けたマクロを使うたびに
    /// そのシンボルを構成ごとに展開し直し、文の種類が構成で変わる箇所は CF0103 になっていた。
    /// ヘッダの条件は解析しているファイルのシンボルを経路の条件として読まない (<see cref="TryReadPathCondition"/>) ので、
    /// 経路の条件は使えない。読み飛ばした分岐の定義も、条件が分からないので覚えない (<paramref name="active"/>)。
    /// </para>
    /// <para>
    /// <b>巻き上げで補えるかもしれない領域 (<see cref="ConditionalState.RecordsDefinitions"/>) の中では、定義の条件 (<see cref="CurrentDefinitionCondition"/>) で覚える。</b>
    /// その領域は並べないので、並べた分岐の条件には領域の条件が入らない。並べた分岐の条件で覚えると、ある分岐の定義が「常に」の定義になり、
    /// ヘッダの記録 (<see cref="RecordHeaderDefinition"/>) にある、ほかの分岐の定義を使用できなかった。
    /// 条件を読めなければ覚えない (ヘッダの記録の側で、その領域を補えないものにしている)。
    /// </para>
    /// </remarks>
    /// <param name="active">読んでいる分岐の定義か。読み飛ばした分岐の定義なら <see langword="false"/>。</param>
    private void RecordConditionalDefinition(ShaderSyntaxToken nameToken, ImmutableArray<ShaderSyntaxToken> line, bool active = true)
    {
        bool root = IsInRootFile(nameToken);

        if (!root && !(active && IsUserHeaderDefinition(nameToken)))
        {
            return;
        }

        SymbolCondition condition = _options.SymbolConstraints.Apply(
            root ? CurrentPathCondition : IsRecordingDefinitions ? CurrentDefinitionCondition : CurrentCondition);

        if (condition.IsNever || (!root && condition.IsUnknown))
        {
            return;
        }

        string body = string.Join(" ", line.Skip(1).Select(token => token.Text));

        if (!_conditionalMacros.TryGetValue(nameToken.Text, out List<ConditionalMacro>? definitions))
        {
            definitions = [];
            _conditionalMacros[nameToken.Text] = definitions;
        }

        // #ifndef X の中の #define X (既定の値を与える書き方) は、定義されていないときにしか働かない。定義し直しにならない。
        // 条件として読めない #ifndef (ヘッダで、この構成の定義の有無で決めたもの) でも、そう言える。
        // 照合すると、FXAA_PRESET == 1 の分岐で FXAA_PC を定義するファイルが取り込むヘッダの #ifndef FXAA_PC の既定の値を、
        // FXAA_PRESET == 0 の構成で読んで「定義し直し」(CF0004) と報告していた (Unreal の Fxaa3_11.ush)。
        bool givesDefault = _conditionals.Count > 0 && _conditionals[^1].UndefinedName == nameToken.Text;

        // 経路に読めない条件があれば、条件は実際より広い (#if CONFIG_DOF_ALPHA / #elif DIM_RGB_COLOR_BUFFER の 2 つ目は
        // DIM_RGB_COLOR_BUFFER だけになる)。広い条件どうしが重なっても、同時に通るとは言えない
        // (Unreal の DOFReduce.usf で CF0004)。単一構成で通る定義し直しは、展開の側の検査が報告する。
        bool uncertain = root && _conditionals.Exists(state => state.IsPathUnreadable);

        foreach (ConditionalMacro previous in givesDefault ? [] : definitions)
        {
            // どちらも「常に」なら、展開の側の検査が報告している。
            if (uncertain
                || previous.IsUncertain
                || string.Equals(previous.Body, body, StringComparison.Ordinal)
                || (previous.Condition.IsAlways && condition.IsAlways)
                || !_options.SymbolConstraints.IsPossible(previous.Condition.And(condition)))
            {
                continue;
            }

            SymbolCondition both = _options.SymbolConstraints.Apply(previous.Condition.And(condition));

            Report(ShaderDescriptors.MacroRedefinition, nameToken.GetLocation(),
                $"マクロ '{nameToken.Text}' を中身を変えて再定義しています"
                + (both.IsAlways ? string.Empty : $" ({both} のとき)")
                + "。#undef してから定義してください。");
            break;
        }

        MacroDefinition definition = ParseMacroDefinition(line, report: false);

        definitions.Add(new ConditionalMacro(body, condition, definition, uncertain));
        NoteRecordedName(nameToken.Text, definition);
        ForgetHoistLookups();

        if (root)
        {
            _writtenDefinitions.Add((definition, condition));
        }
    }

    /// <summary>
    /// 中身を変えた再定義を、条件付きで覚えた定義どうしの照合 (<see cref="RecordConditionalDefinition"/>) が報告するかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>条件付きの照合が報告するなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>同じ誤りを 2 つの木が別々に報告していた。</b>
    /// 既定の木は読み飛ばした分岐の定義も条件付きで覚えて照合し、「(_A のとき)」を添えて報告する。
    /// <c>_A</c> の木は両方の定義を実際に通るので、ここで条件の無い文で報告していた。
    /// 条件の分かる側を残し、ここでは報告しない。
    /// </para>
    /// <para>
    /// 条件付きの照合は、どちらの定義の条件も分かっていて、両方が「常に」でないときに報告する。
    /// </para>
    /// </remarks>
    private bool IsReportedConditionally(string name)
    {
        if (!_conditionalMacros.TryGetValue(name, out List<ConditionalMacro>? recorded))
        {
            return false;
        }

        SymbolCondition current = _options.SymbolConstraints.Apply(CurrentPathCondition);

        if (current.IsUnknown || recorded.Exists(d => d.Condition.IsUnknown))
        {
            return false;
        }

        return !current.IsAlways || recorded.Exists(d => !d.Condition.IsAlways);
    }

    /// <summary>利用者が書いたヘッダの定義で、条件付きで覚えるものかを判定する。</summary>
    /// <param name="nameToken">マクロ名のトークン。</param>
    /// <returns>覚えるなら <see langword="true"/>。</returns>
    private bool IsUserHeaderDefinition(ShaderSyntaxToken nameToken)
        => IsHoistingEnabled
           && !nameToken.IsFromMacroExpansion
           && IsUserFile(nameToken.Source.FilePath);

    /// <summary>
    /// <c>#undef</c> を、条件付きで覚えた定義に反映する。
    /// </summary>
    /// <param name="nameToken">マクロ名のトークン。</param>
    /// <param name="active">読んでいる分岐の <c>#undef</c> か。読み飛ばした分岐のものなら <see langword="false"/>。</param>
    /// <remarks>
    /// <para>
    /// <b>条件 C の下の <c>#undef</c> は、それまでの定義の条件を「元の条件 ∧ ¬C」に縮める。</b>
    /// <code>
    /// #define BODY v = 3;      // 常に → !_A に縮む
    /// #ifdef _A
    /// #undef BODY
    /// #define BODY { v = 1; }  // _A
    /// #endif
    /// </code>
    /// 縮めた定義と、その後の定義は条件が重ならないので、使う文を定義ごとに複製できる (条件の巻き上げ)。
    /// 以前は <c>#undef</c> された名前を覚えるのをやめており、この形は構成ごとに展開して CF0103 になっていた。
    /// </para>
    /// <para>
    /// 条件が分からないか「常に」なら、それまでの記録をすべて捨てる。分からないものを根拠に再定義とは言わない。
    /// </para>
    /// <para>
    /// <b>解析しているファイルが並べた分岐の中でキーワードを <c>#undef</c> したら、キーワードそのもの (有効なら 1) も定義の 1 つとして縮める</b>
    /// (<see cref="_rootKeywordDefinitions"/>。ヘッダの <c>#undef</c> の <see cref="ConditionalDefinitions.IncludesKeyword"/> と同じ)。
    /// HDRP の Lit.shader のレイトレーシングのパスは、<c>#if !defined(_DOUBLESIDED_ON) &amp;&amp; (defined(_REFRACTION_PLANE) || defined(_REFRACTION_SPHERE))</c> の中で
    /// <c>#undef _REFRACTION_PLANE</c> / <c>#undef _REFRACTION_SPHERE</c> / <c>#define _REFRACTION_THIN</c> と書く。
    /// 以前は <c>#undef</c> を条件に反映せず、後ろの <c>#if defined(_REFRACTION_PLANE)</c> を <c>_DOUBLESIDED_ON</c> でない構成でも成り立つと読んでいた。
    /// </para>
    /// </remarks>
    private void ForgetConditionalDefinitions(ShaderSyntaxToken nameToken, bool active = true)
    {
        if (!_conditionalMacros.TryGetValue(nameToken.Text, out List<ConditionalMacro>? definitions))
        {
            if (!IsInRootFile(nameToken)
                || !_options.BothBranchSymbols.Contains(nameToken.Text)
                || _rootKeywordDefinitions.Contains(nameToken.Text)
                || CurrentPathCondition is not { IsAlways: false, IsUnknown: false, IsNever: false })
            {
                return;
            }

            definitions = [new ConditionalMacro("1", SymbolCondition.Symbol(nameToken.Text), KeywordDefinition(nameToken))];
            _conditionalMacros[nameToken.Text] = definitions;
            _rootKeywordDefinitions.Add(nameToken.Text);
        }

        ForgetHoistLookups();

        SymbolCondition? undefined = IsInRootFile(nameToken)
            ? _options.SymbolConstraints.Apply(CurrentPathCondition)
            : active && IsUserHeaderDefinition(nameToken)
                ? _options.SymbolConstraints.Apply(IsRecordingDefinitions ? CurrentDefinitionCondition : CurrentCondition)
                : null;

        if (undefined is not { IsAlways: false, IsUnknown: false } condition)
        {
            _conditionalMacros.Remove(nameToken.Text);
            return;
        }

        if (condition.IsNever)
        {
            return;
        }

        SymbolCondition kept = condition.Negate();
        List<ConditionalMacro> narrowed = [];

        foreach (ConditionalMacro definition in definitions)
        {
            SymbolCondition remaining = _options.SymbolConstraints.Apply(definition.Condition.And(kept));

            if (!remaining.IsNever && (remaining.IsUnknown || _options.SymbolConstraints.IsPossible(remaining)))
            {
                narrowed.Add(definition with { Condition = remaining });
            }
        }

        if (narrowed.Count == 0)
        {
            _conditionalMacros.Remove(nameToken.Text);
            return;
        }

        _conditionalMacros[nameToken.Text] = narrowed;
    }

    /// <summary>ヘッダの <c>#undef</c> を、条件付きの定義に反映する。</summary>
    /// <param name="nameToken">マクロ名のトークン。</param>
    /// <remarks>
    /// <para>
    /// 並べた分岐の外の <c>#undef</c> は、それまでの定義を消すだけである。
    /// </para>
    /// <para>
    /// <b>並べた分岐の中の <c>#undef</c> は、それまでの定義の条件を「元の条件 ∧ ¬C」に縮める。</b>
    /// まだ条件付きで覚えていない名前は、今の定義を「常に」の定義として縮める。
    /// <code>
    /// #if USE_CLUSTER_LIGHT_LOOP
    /// #undef _ADDITIONAL_LIGHTS_VERTEX     // _ADDITIONAL_LIGHTS_VERTEX の定義は、!USE_CLUSTER_LIGHT_LOOP の条件だけに残る
    /// #endif
    /// </code>
    /// マクロ表からは消えるので、使用する文は、定義が存在する構成と存在しない構成に複製する (<see cref="GetHoistableDefinitions"/>)。
    /// 複製できずに 1 通りで使用したら並べ直す (<see cref="TryExpandMacro"/>)。
    /// 以前は条件として書けないとして、その分岐のシンボルを並べ直していた (URP の <c>Core.hlsl</c>)。
    /// キーワードの名前は、キーワードそのもの (有効なら 1) も定義の 1 つとして縮める (<see cref="ConditionalDefinitions.IncludesKeyword"/>)。
    /// 記録が古い (解析しているファイルが書き換えた) 場合は、今までどおり並べ直す。
    /// </para>
    /// </remarks>
    /// <param name="skipped">読み飛ばした分岐の <c>#undef</c> か。マクロ表は変わらないので、記録の今の定義は変えない。</param>
    private void ForgetHeaderDefinition(ShaderSyntaxToken nameToken, bool skipped = false)
    {
        if (IsInRootFile(nameToken))
        {
            return;
        }

        string name = nameToken.Text;
        bool recording = IsRecordingDefinitions;
        SymbolCondition condition = recording ? _options.SymbolConstraints.Apply(CurrentDefinitionCondition) : CurrentCondition;
        bool tracked = _headerDefinitions.TryGetValue(name, out ConditionalDefinitions? existing);

        // 巻き上げで補えるかもしれない領域 (並べない) の #undef は、定義の条件で縮める。並べた分岐の #undef と違い、1 通りの使用で並べ直す記録 (_mergedMacros) は作らない。
        if (recording)
        {
            ForgetRecordedHeaderDefinition(nameToken, condition, existing, skipped);
            return;
        }

        if (condition.IsAlways)
        {
            if (tracked)
            {
                SetHeaderDefinition(name, null);
            }

            return;
        }

        ImmutableArray<string> symbols = [.. condition.EnumerateSymbols()];

        // キーワードの名前は「キーワードそのもの ∨ 定義した条件」として読む (SymbolOrDefinition)。
        // #undef を表せるよう、キーワードそのもの (有効なら 1) も定義の 1 つとして縮める。
        bool keyword = _options.BothBranchSymbols.Contains(name);

        if (condition.IsUnknown || (existing is not null && !IsCurrent(name, existing)))
        {
            _mergedMacroConflicts.UnionWith(symbols);
            Record(recording => recording.MergedMacroConflicts.UnionWith(symbols));
            return;
        }

        ImmutableArray<ConditionalDefinition> before = existing?.Definitions
            ?? (_macros.TryGetValue(name, out MacroDefinition? current) ? [new(SymbolCondition.Always, current)] : []);

        if (keyword && existing?.IncludesKeyword != true)
        {
            before = before.Add(new(SymbolCondition.Symbol(name), KeywordDefinition(nameToken)));
        }

        if (before.IsEmpty)
        {
            return;
        }

        SetHeaderDefinition(
            name,
            new ConditionalDefinitions([.. NarrowDefinitions(before, condition)], Current: null)
            {
                IncludesKeyword = keyword || existing?.IncludesKeyword == true,
            });

        // 定義が残る構成がある名前を 1 通りで使用したら、その展開は 1 つの構成のものでしかない (TryExpandMacro)。
        _mergedMacros[name] = symbols;
        Record(recording => recording.MergedMacros[name] = symbols);
        _mergedMacroDefinitions[name] = (condition, 2);
    }

    /// <summary>
    /// 巻き上げで補えるかもしれない領域の <c>#undef</c> を、ヘッダの記録に反映する。それまでの定義の条件を、定義の条件の外に縮める。
    /// </summary>
    /// <param name="nameToken">マクロ名のトークン。</param>
    /// <param name="condition">定義の条件 (<see cref="CurrentDefinitionCondition"/>)。</param>
    /// <param name="existing">今までの記録。</param>
    /// <param name="skipped">読み飛ばした分岐の <c>#undef</c> か。</param>
    private void ForgetRecordedHeaderDefinition(ShaderSyntaxToken nameToken, SymbolCondition condition, ConditionalDefinitions? existing, bool skipped)
    {
        string name = nameToken.Text;

        if (condition.IsUnknown || (existing is not null && !IsCurrent(name, existing)))
        {
            AbandonDefinitionRecording();
            return;
        }

        ImmutableArray<ConditionalDefinition> before = existing?.Definitions
            ?? (_macros.TryGetValue(name, out MacroDefinition? current) ? [new(SymbolCondition.Always, current)] : []);

        if (before.IsEmpty)
        {
            return;
        }

        SetHeaderDefinition(
            name,
            new ConditionalDefinitions([.. NarrowDefinitions(before, condition)], skipped ? _macros.GetValueOrDefault(name) : null)
            {
                IncludesKeyword = existing?.IncludesKeyword ?? false,
            });
    }

    /// <summary>その名前が、構成によって定義が変わるマクロかを判定する。</summary>
    /// <param name="name">名前。</param>
    /// <returns>条件の中で定義・削除されていて、構成によって定義の有無か中身が変わる場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>並べた分岐の中で定義してすぐ <c>#undef</c> した名前 (補助のマクロの <c>x</c> など) は、どの構成でも定義されていない。</b>
    /// 条件の中で定義した時点で構成で変わる名前として覚えるが (<see cref="AddConditionallyDefined"/>)、
    /// ヘッダの記録の定義がすべて縮んで消えていれば、構成で変わる名前ではない。
    /// 外さないと、その名前 (<c>.x</c> のような成分の名前にもなる) を書いた領域をすべて並べられない。
    /// </para>
    /// <para>
    /// <b>どの構成でも同じ中身で定義されている名前も、構成で変わる名前ではない。</b>
    /// 並べた分岐の中で初めて取り込んだヘッダは、インクルードガードの名前がその分岐の条件付きになり、
    /// 後で取り込むと残りの条件で中身がもう一度並ぶ (URP の <c>DebuggingCommon.hlsl</c> が <c>#if defined(DEBUG_DISPLAY)</c> の中で <c>Common.hlsl</c> を取り込む)。
    /// その中の <c>#define half min16float</c> などは、<c>DEBUG_DISPLAY</c> と <c>!DEBUG_DISPLAY</c> に同じ中身で定義される。
    /// </para>
    /// <para>
    /// ただし、記録の条件は並べた分岐の条件だけで書く。並べなかった領域で選んだ定義は、記録が同じ中身でも、その領域のシンボルで変わる
    /// (<see cref="_unmergedChoiceSymbols"/>。URP の GlobalIllumination.hlsl の <c>SAMPLE_GI</c>)。
    /// 呼ぶ領域を並べるかは、そのシンボルが呼ぶ領域の条件に現れるかで別に判断する (<see cref="ChoiceOverlaps"/>)。
    /// </para>
    /// </remarks>
    private bool IsConditionallyDefined(string name)
    {
        if (!_conditionallyDefinedMacros.Contains(name)
            || (_conditionalMacros.TryGetValue(name, out List<ConditionalMacro>? root) && !IsWholeInHeaderRecord(name, root))
            || !_headerDefinitions.TryGetValue(name, out ConditionalDefinitions? recorded)
            || !IsCurrent(name, recorded))
        {
            return _conditionallyDefinedMacros.Contains(name);
        }

        if (recorded.Definitions.IsEmpty)
        {
            return false;
        }

        // 今いる並べた分岐の条件の下で有効な定義だけを見る。その条件の下でどれも同じ中身で、すべての構成を覆えば、構成で変わらない。
        SymbolCondition enclosing = CurrentCondition;
        MacroDefinition? first = null;
        SymbolCondition covered = SymbolCondition.Never;

        foreach (ConditionalDefinition definition in recorded.Definitions)
        {
            if (definition.Condition.IsUnknown)
            {
                return true;
            }

            if (!_options.SymbolConstraints.IsPossible(FixUnmergedSymbols(enclosing.And(definition.Condition))))
            {
                continue;
            }

            first ??= definition.Definition;

            if (!HasSameBody(first, definition.Definition, spacing: false))
            {
                return true;
            }

            covered = covered.Or(definition.Condition);
        }

        return first is null || _options.SymbolConstraints.IsPossible(FixUnmergedSymbols(enclosing.And(covered.Negate())));
    }

    /// <summary>
    /// 解析しているファイルの記録した定義が、すべてヘッダの記録にもあるかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="recorded">解析しているファイルの記録 (<see cref="_conditionalMacros"/>) の定義。</param>
    /// <returns>どれも利用者のヘッダが並べた分岐の中で書いた定義で、ヘッダの記録が今のマクロ表と一致する場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 利用者のヘッダの定義は、どちらの記録にも入る。並べた分岐の中の定義は、ヘッダの記録にも分岐の条件付きで入る (<see cref="RecordHeaderDefinition"/>)。
    /// ヘッダの記録は、今いる並べた分岐の条件の下で判定でき (<see cref="IsConditionallyDefined"/>)、条件付きの 1 つだけの定義も複製に使用できる (<see cref="GetHoistableDefinitions"/>)。
    /// Unreal のエンジンのヘッダは利用者のファイルなので、頂点ファクトリの分岐の中で取り込んだ GpuSkinVertexFactory.ush の
    /// <c>#define FIXED_VERTEX_INDEX 0xFFFF</c> を、以前はその分岐の中でも構成で変わる名前とし、呼ぶ領域を並べずに頂点ファクトリを並べ直していた。
    /// </para>
    /// <para>
    /// 解析しているファイルの定義と、並べた分岐の外の定義 (条件が「常に」) は除く。並べた分岐の外の定義は、まだ記録していない名前ならヘッダの記録に入らない。
    /// </para>
    /// </remarks>
    private bool IsWholeInHeaderRecord(string name, List<ConditionalMacro> recorded)
        => recorded.TrueForAll(d => !d.Condition.IsAlways && !d.Condition.IsUnknown && !IsInRootFile(d.Definition.NameToken))
           && _headerDefinitions.TryGetValue(name, out ConditionalDefinitions? header)
           && IsCurrent(name, header);

    /// <summary>
    /// 解析しているファイルが並べた分岐の中で <c>#undef</c> したキーワード。
    /// <see cref="_conditionalMacros"/> の定義に、キーワードそのもの (有効なら 1) も含めてある (<see cref="ForgetConditionalDefinitions"/>)。
    /// </summary>
    private readonly HashSet<string> _rootKeywordDefinitions = new(StringComparer.Ordinal);

    /// <summary>キーワードが有効なときの定義 (値 1) を作る。</summary>
    /// <param name="nameToken">位置の基準とする名前のトークン。</param>
    /// <returns>定義。</returns>
    private static MacroDefinition KeywordDefinition(ShaderSyntaxToken nameToken)
        => new(nameToken.Text, nameToken, isFunctionLike: false, [], isVariadic: false, [CreateNumericToken(nameToken, 1)]);

    /// <summary>ヘッダの記録が、今のマクロ表と一致するかを判定する。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="definitions">記録。</param>
    /// <returns>最後に書いたときの定義がマクロ表に入ったままの場合は <see langword="true"/>。</returns>
    private bool IsCurrent(string name, ConditionalDefinitions definitions)
        => _macros.TryGetValue(name, out MacroDefinition? current)
            ? ReferenceEquals(current, definitions.Current)
            : definitions.Current is null;

    /// <summary>
    /// その名前が定義されている条件を返す。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>定義されている条件。条件付きで覚えていなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <c>#ifndef TINT</c> のような条件を読むのに使う。
    /// 覚えていなければ、その場の定義の有無で解く (<see cref="ReadDefinedAtom"/>)。
    /// </remarks>
    private SymbolCondition? GetDefinedCondition(string name)
    {
        bool fromHeader = _headerDefinitions.TryGetValue(name, out ConditionalDefinitions? headerDefinitions);
        _conditionalMacros.TryGetValue(name, out List<ConditionalMacro>? rootDefinitions);

        // 巻き上げで補えるかもしれない領域で定義したが、どの構成の定義も記録に残っていない名前は、どの構成でも定義されていない (IsUntrackedHoistableMacro)。
        if (!fromHeader && rootDefinitions is null && !_macros.ContainsKey(name) && IsUntrackedHoistableMacro(name))
        {
            return SymbolCondition.Never;
        }

        // 定義の記録と、今いる並べた分岐の条件が同じなら、前に求めた条件と同じである。
        // 論理和の否定 (Simplify) は重く、Unreal のエンジンのシェーダーでは前処理の時間の半分を超えていた。
        SymbolCondition enclosing = CurrentCondition;

        if (_definedConditions.TryGetValue(name, out DefinedConditionEntry cached)
            && ReferenceEquals(cached.Header, headerDefinitions)
            && ReferenceEquals(cached.Root, rootDefinitions)
            && cached.RootCount == (rootDefinitions?.Count ?? 0)
            && cached.Enclosing.Equals(enclosing))
        {
            return cached.Result;
        }

        SymbolCondition? result = ComputeDefinedCondition(fromHeader, headerDefinitions, rootDefinitions, enclosing);
        _definedConditions[name] = new DefinedConditionEntry(headerDefinitions, rootDefinitions, rootDefinitions?.Count ?? 0, enclosing, result);
        return result;
    }

    /// <summary>
    /// <see cref="GetDefinedCondition"/> が前に求めた条件と、そのときの定義の記録と並べた分岐の条件。
    /// </summary>
    /// <remarks>
    /// 定義の記録は、変わるたびに別のオブジェクトに置き換わる (ヘッダの記録は <see cref="SetHeaderDefinition"/>、解析しているファイルの記録は、縮めると別の並びにし、加えると数が増える)。
    /// 参照と数が同じなら、記録は同じである。
    /// </remarks>
    private readonly Dictionary<string, DefinedConditionEntry> _definedConditions = new(StringComparer.Ordinal);

    /// <summary><see cref="_definedConditions"/> の 1 項目。</summary>
    /// <param name="Header">ヘッダの定義の記録。</param>
    /// <param name="Root">解析しているファイルの定義の記録。</param>
    /// <param name="RootCount">解析しているファイルの定義の数。</param>
    /// <param name="Enclosing">求めたときの、並べた分岐の条件。</param>
    /// <param name="Result">求めた条件。</param>
    private readonly record struct DefinedConditionEntry(
        ConditionalDefinitions? Header,
        List<ConditionalMacro>? Root,
        int RootCount,
        SymbolCondition Enclosing,
        SymbolCondition? Result);

    /// <summary>その名前が定義されている条件を求める (<see cref="GetDefinedCondition"/>)。</summary>
    /// <param name="fromHeader">ヘッダの定義の記録があるか。</param>
    /// <param name="headerDefinitions">ヘッダの定義の記録。</param>
    /// <param name="definitions">解析しているファイルの定義の記録。</param>
    /// <param name="enclosing">今いる並べた分岐の条件。</param>
    /// <returns>定義されている条件。条件付きで覚えていなければ <see langword="null"/>。</returns>
    private SymbolCondition? ComputeDefinedCondition(
        bool fromHeader,
        ConditionalDefinitions? headerDefinitions,
        List<ConditionalMacro>? definitions,
        SymbolCondition enclosing)
    {
        SymbolCondition header = SymbolCondition.Never;

        foreach (ConditionalDefinition definition in headerDefinitions?.Definitions ?? [])
        {
            header = header.Or(definition.Condition);
        }

        if (definitions is null)
        {
            return fromHeader ? Simplify(header) : null;
        }

        SymbolCondition condition = fromHeader ? header : SymbolCondition.Never;

        foreach (ConditionalMacro definition in definitions)
        {
            condition = condition.Or(definition.Condition);
        }

        return Simplify(condition);

        // どの構成も覆う条件 (DEBUG_DISPLAY ∨ !DEBUG_DISPLAY) は「常に」にする。今いる並べた分岐の条件の下で覆う条件も同じである。
        // 並べた分岐の中で初めて取り込んだヘッダの定義は、取り込むたびに残りの条件で加わり、論理和のままでは「常に」と判定できない。
        // 今いる並べた分岐の条件の下で覆っていれば、その分岐の中では「常に」である。
        SymbolCondition Simplify(SymbolCondition written)
            => written.IsAlways || written.IsUnknown || written.IsNever
               || _options.SymbolConstraints.IsPossible(FixUnmergedSymbols(enclosing.And(written.Negate())))
                ? written
                : SymbolCondition.Always;
    }

    /// <summary>非活性領域に現れた識別子を覚える。</summary>
    /// <param name="token">識別子のトークン。</param>
    /// <remarks>
    /// <para>
    /// <b>解析しているファイル自身のものは、位置ごと覚える。</b>
    /// この構成で読み飛ばした場所を、別の構成が解析していることがある。
    /// そこにある宣言は別の構成の木に見えているので、名前だけを「宣言済み」として扱う必要は無い。
    /// どの構成でも読み飛ばされた場所かどうかは、位置が無いと見分けられない
    /// (<see cref="PreprocessResult.SkippedRootIdentifiers"/>)。
    /// </para>
    /// <para>
    /// <b>記録へは、全体の集合に新しいかどうかに関わらず足す。</b>
    /// 詳しくは <see cref="Record"/> を見ること。
    /// 取り込みの記録に入るのは取り込んだファイルのものだけなので、位置は要らない。
    /// </para>
    /// <para>
    /// <b>利用者が書いたヘッダのものも、位置ごと覚える。</b>
    /// 名前だけで覚えると、<c>#ifdef _A</c> の中で定義したマクロの本体にある誤った名前そのものが
    /// 「読み飛ばした場所にある名前」になり、<c>_A</c> の木でその誤りを見つけても報告されない。
    /// Unity やパッケージのヘッダは、取り込み結果の使い回しが多く、利用者も直せないので、名前のまま覚える。
    /// </para>
    /// </remarks>
    private void AddSkippedIdentifier(ShaderSyntaxToken token)
    {
        string name = token.Text;

        _skippedIdentifiers.Add(name);

        if (IsInRootSource(token))
        {
            _skippedRootIdentifiers.Add(token);
            return;
        }

        if (IsUserFile(token.Source.FilePath))
        {
            _skippedUserHeaderIdentifiers.Add(token);
            Record(recording => recording.SkippedUserIdentifiers.Add(token));
            return;
        }

        _skippedIncludedIdentifiers.Add(name);
        Record(recording => recording.SkippedIdentifiers.Add(name));
    }

    /// <summary>両方の分岐を残せなかったシンボルを覚える。</summary>
    /// <param name="name">シンボル。</param>
    /// <param name="reason">残せなかった理由。記録済みなら <see langword="null"/> (二重に数えない)。</param>
    /// <param name="at">その条件の指令のトークン。書かれたファイルを覚えるのに使う。</param>
    /// <param name="hoistableMacros">
    /// 巻き上げで補えるかもしれない領域なら、その領域が定義するマクロ (<see cref="FindHoistableDefinitions"/>)。
    /// </param>
    private void AddDeclinedSymbol(
        string name,
        BothBranchDeclineReason? reason,
        ShaderSyntaxToken at,
        ImmutableArray<string>? hoistableMacros = null)
    {
        if (hoistableMacros is { } macros)
        {
            NoteHoistableDecline(name, macros);
        }
        else
        {
            _firmDeclines.Add(name);
            _firmDeclineSites.Add((at.Source.FilePath, at.Span.Start, name));
            Record(recording => recording.FirmDeclines.Add(name));
        }

        _declinedBothBranchSymbols.Add(name);
        Record(recording => recording.DeclinedBothBranchSymbols.Add(name));

        if (reason is { } known)
        {
            BothBranchDecline decline = new(name, known, at.Source.FilePath) { DirectiveSpan = at.Span };

            _bothBranchDeclines.Add(decline);
            Record(recording => recording.BothBranchDeclines.Add(decline));
        }
    }

    /// <summary>両方の分岐を並べた条件のシンボルを覚える。</summary>
    /// <param name="condition">並べた分岐の条件。</param>
    /// <remarks>
    /// 中身が <c>#define</c> だけの分岐は、並べてもトークンを出さないので条件付きの範囲に現れない。
    /// 範囲だけから数えると、並べたのに並べなかったことになり、要らない構成を展開する。
    /// </remarks>
    private void AddMergedSymbols(SymbolCondition condition)
    {
        foreach (string symbol in condition.EnumerateSymbols())
        {
            if (_mergedSymbols.Add(symbol))
            {
                Record(recording => recording.MergedSymbols.Add(symbol));
            }
        }
    }

    /// <summary>1 つずつ有効にしただけでは通らないシンボルの組を覚える。</summary>
    /// <param name="combination">同時に定義されている必要があるシンボル。</param>
    /// <param name="directive">その組でしか通らない分岐を始めた指令の名前のトークン。</param>
    /// <remarks>
    /// 取り込んだヘッダに書かれた条件は覚えない。呼ぶ側が確かめる
    /// (<see cref="RecordRequiredCombinations"/>)。
    /// ヘッダの条件を満たす構成を作っても、解析しているファイルのコードは変わらない。
    /// </remarks>
    private void AddRequiredCombination(ImmutableArray<string> combination, ShaderSyntaxToken directive)
    {
        ImmutableArray<string> sorted = [.. combination.Order(StringComparer.Ordinal)];

        _requiredSymbolCombinations.TryAdd(
            string.Join('\u0000', sorted),
            new SymbolCombination(sorted, directive.GetLocation()));
    }

    /// <summary>条件の中で定義された名前を覚える。</summary>
    /// <param name="name">名前。</param>
    /// <param name="unmergedSymbols">
    /// 並べなかった領域の中だけで定義・削除した場合は、その領域の条件のシンボル (<see cref="UnmergedDefinitionSymbolsHere"/>)。
    /// それ以外は <see langword="null"/>。
    /// </param>
    private void AddConditionallyDefined(string name, ImmutableHashSet<string>? unmergedSymbols = null)
    {
        // 足したあとは、外の状態によらず「ある」し、集合は空でない。
        NoteConditionallyDefinedWrite(name);
        NoteConditionallyDefinedWrite(TrackedNameSet.CountName);

        bool present = _conditionallyDefinedMacros.RawContains(name);
        ulong before = present ? HashConditionallyDefined(name) : 0UL;

        if (!present)
        {
            _conditionallyDefinedMacros.RawAdd(name);

            if (unmergedSymbols is not null)
            {
                _unmergedDefinitionSymbols[name] = unmergedSymbols;
            }
        }
        else if (_unmergedDefinitionSymbols.TryGetValue(name, out ImmutableHashSet<string>? existing))
        {
            if (unmergedSymbols is null)
            {
                _unmergedDefinitionSymbols.Remove(name);
            }
            else
            {
                _unmergedDefinitionSymbols[name] = existing.Union(unmergedSymbols);
            }
        }

        _conditionallyDefinedHash ^= before ^ HashConditionallyDefined(name);

        Record(recording =>
        {
            recording.ConditionallyDefined.Add(name);

            if (!recording.UnmergedDefinitionSymbols.TryGetValue(name, out ImmutableHashSet<string>? recorded))
            {
                recording.UnmergedDefinitionSymbols[name] = unmergedSymbols;
            }
            else if (recorded is not null)
            {
                recording.UnmergedDefinitionSymbols[name] = unmergedSymbols is null ? null : recorded.Union(unmergedSymbols);
            }
        });
    }

    /// <summary>
    /// マクロを定義・削除する位置で、囲む並べなかった領域の条件のシンボルを覚える (<see cref="_unmergedChoiceSymbols"/>)。
    /// </summary>
    /// <param name="nameToken">マクロの名前のトークン。</param>
    /// <remarks>
    /// <para>通る分岐でも読み飛ばす分岐でも数える。どちらも、並べなかった領域が選んだ結果である。</para>
    /// <para>
    /// 巻き上げのために定義を記録する領域 (<see cref="ConditionalState.RecordsDefinitions"/>) は数えない。
    /// ヘッダの定義の記録に、その領域の条件も入る (URP の RealtimeLights.hlsl の <c>#if USE_CLUSTER_LIGHT_LOOP</c> の <c>LIGHT_LOOP_BEGIN</c>)。
    /// </para>
    /// <para>
    /// 解析しているファイルの定義も数えない。並べなかった領域の条件も含めた経路の条件で記録する (<see cref="RecordConditionalDefinition"/>)。
    /// 経路に読めない条件があれば、記録の条件は実際より広いので数える。
    /// 数えると、Unreal の DOFSetup.usf の <c>#if DIM_OUTPUT_RES_DIVISOR == 0</c> で書き分けた <c>GROUP_BORDER_SIZE</c> を、同じ条件の領域で複製せず、その領域を並べなかった。
    /// </para>
    /// </remarks>
    private void NoteUnmergedChoice(ShaderSyntaxToken nameToken)
    {
        string name = nameToken.Text;

        if (IsInRootFile(nameToken) && !_conditionals.Exists(state => state.IsPathUnreadable))
        {
            return;
        }

        // どの構成でも通らない分岐 (インクルードガードで 2 度目の取り込みを飛ばした中など) の定義は、どの構成でも選ばれない。
        if (IsInStaticSkippedBranch(_conditionals.Count))
        {
            return;
        }

        ImmutableHashSet<string>.Builder? symbols = null;
        bool unknown = false;

        // 今いる並べた分岐の条件で値が決まるシンボルは数えない。その分岐の中では変わらず、分岐の外の構成の定義はヘッダの記録が分岐の条件で区別する
        // (Unreal の SkyAtmosphere.usf は #if SECOND_ATMOSPHERE_LIGHT_ENABLED の中で VOLUME_SHADOW_SAMPLING_INPUT を 1 にして
        // VolumeLightingCommonSampling.ush を取り込み、ヘッダの #elif VOLUME_SHADOW_SAMPLING_INPUT==1 で VSSPREFIX を選ぶ)。
        HashSet<string>? fixedNames = null;

        // 条件を読めなければ、記録しない (RecordHeaderDefinition)。そのときは記録する領域も数える。
        bool recorded = IsRecordingDefinitions && !CurrentDefinitionCondition.IsUnknown;

        foreach (ConditionalState state in _conditionals)
        {
            // #ifndef NAME の中の #define NAME (既定の値を与える書き方) の選択は、NAME が定義されているかだけで決まる。それは NAME の定義の記録にある
            // (Unreal の HairStrandsVoxelPageTraversal.ush の #ifndef VOXEL_TRAVERSAL_DEBUG)。
            if (!state.IsConfigurationDependent
                || state.KeptCondition is not null
                || state.Folded
                || (recorded && state.RecordsDefinitions)
                || state.UndefinedName == name)
            {
                continue;
            }

            unknown |= state.RegionDependsOnMacros;
            symbols ??= ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
            fixedNames ??= FixedSymbolNames(CurrentCondition);

            foreach (string symbol in state.RegionSymbols)
            {
                if (!fixedNames.Contains(SymbolName(symbol)))
                {
                    symbols.Add(SymbolName(symbol));
                }
            }
        }

        if (symbols is not null && (unknown || symbols.Count > 0))
        {
            AddUnmergedChoiceSymbols(name, unknown ? null : symbols.ToImmutable());
        }
    }

    /// <summary>条件が成り立つなら値が 1 つに決まるシンボルの名前を集める。</summary>
    /// <param name="condition">条件。</param>
    /// <returns>名前。値の条件 (<c>QUALITY==1</c>) は名前 (<c>QUALITY</c>) にする。</returns>
    /// <remarks>
    /// 成り立たないとすると条件が成り立たなくなる項は、値が決まる。キーワードは偽と決まる場合も値が決まるが、
    /// 値の条件の否定 (<c>QUALITY != 1</c>) は、ほかの値が残るので決まらない。
    /// </remarks>
    private static HashSet<string> FixedSymbolNames(SymbolCondition condition)
    {
        HashSet<string> names = new(StringComparer.Ordinal);

        if (condition.IsAlways || condition.IsNever || condition.IsUnknown)
        {
            return names;
        }

        foreach (string atom in condition.EnumerateSymbols())
        {
            bool isValue = VariantValues.TryParseAtom(atom, out _, out _);

            if (condition.Assume(s => s == atom ? false : null).IsNever
                || (!isValue && condition.Assume(s => s == atom ? true : null).IsNever))
            {
                names.Add(SymbolName(atom));
            }
        }

        return names;
    }

    /// <summary>マクロを定義・削除した位置を囲む、並べなかった領域の条件のシンボルを加える。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="symbols">シンボル。どのキーワードで変わるのか分からない領域なら <see langword="null"/>。</param>
    private void AddUnmergedChoiceSymbols(string name, ImmutableHashSet<string>? symbols)
    {
        bool exists = _unmergedChoiceSymbols.TryGetValue(name, out ImmutableHashSet<string>? existing);

        if (exists && existing is null)
        {
            return;
        }

        ImmutableHashSet<string>? combined = symbols is null ? null : existing is null ? symbols : existing.Union(symbols);

        if (exists && combined is not null && combined.SetEquals(existing!))
        {
            return;
        }

        // 「条件の中で定義された名前」の状態に含めて数える (取り込みの展開結果を使い回す鍵と、読んだ名前の照合)。
        // どの構成でも同じ定義かの答え (IsSameInEveryConfiguration) も変わりうるので捨てる。
        NoteConditionallyDefinedWrite(name);
        ForgetHoistLookups();
        bool present = _conditionallyDefinedMacros.RawContains(name);
        ulong before = present ? HashConditionallyDefined(name) : 0UL;
        _unmergedChoiceSymbols[name] = combined;

        if (present)
        {
            _conditionallyDefinedHash ^= before ^ HashConditionallyDefined(name);
        }

        Record(recording =>
        {
            if (!recording.UnmergedChoiceSymbols.TryGetValue(name, out ImmutableHashSet<string>? recorded))
            {
                recording.UnmergedChoiceSymbols[name] = symbols;
            }
            else if (recorded is not null)
            {
                recording.UnmergedChoiceSymbols[name] = symbols is null ? null : recorded.Union(symbols);
            }
        });
    }

    /// <summary>
    /// マクロの定義が、その条件に現れるシンボルの、並べなかった領域での選択によって変わりうるかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="where">使用する位置の条件。</param>
    /// <returns>変わりうれば <see langword="true"/>。</returns>
    /// <remarks>
    /// URP の GlobalIllumination.hlsl は <c>#elif defined(DYNAMICLIGHTMAP_ON)</c> などで <c>SAMPLE_GI</c> を書き分ける。
    /// その領域を並べずに既定の分岐を選ぶと、ヘッダの定義の記録には既定の分岐の定義しか残らない。
    /// 並べた <c>#elif defined(DYNAMICLIGHTMAP_ON)</c> の中 (Debugging3D.hlsl) で使用しても、記録の上では定義が 1 つに決まって見える。
    /// </remarks>
    private bool DependsOnUnmergedChoice(string name, SymbolCondition where)
    {
        if (!_conditionallyDefinedMacros.Contains(name) || !_unmergedChoiceSymbols.TryGetValue(name, out ImmutableHashSet<string>? symbols))
        {
            return false;
        }

        if (symbols is null || where.IsUnknown)
        {
            return true;
        }

        foreach (string symbol in where.EnumerateSymbols())
        {
            if (symbols.Contains(SymbolName(symbol)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 今の位置が、構成で変わる条件のうち並べなかった領域の中だけにあれば、その領域の条件が見ているシンボルを返す。
    /// </summary>
    /// <returns>シンボル。並べた領域の中にある場合と、どのキーワードで変わるのか分からない領域の中にある場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 値の条件 (<c>QUALITY==1</c>) は名前 (<c>QUALITY</c>) にする。呼ぶ側の領域の条件と名前で照らす (<see cref="IsDecidedByUnmergedRegions"/>)。
    /// </remarks>
    private ImmutableHashSet<string>? UnmergedDefinitionSymbolsHere()
    {
        ImmutableHashSet<string>.Builder? symbols = null;

        foreach (ConditionalState state in _conditionals)
        {
            if (!state.IsConfigurationDependent)
            {
                continue;
            }

            if (state.KeptCondition is not null || state.Folded || state.RegionDependsOnMacros)
            {
                return null;
            }

            symbols ??= ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);

            foreach (string symbol in state.RegionSymbols)
            {
                symbols.Add(SymbolName(symbol));
            }
        }

        return symbols is { Count: > 0 } ? symbols.ToImmutable() : null;
    }

    /// <summary>
    /// <c>#define</c> の本体が参照する、構成で変わる名前が、どれも並べなかった領域の中だけで定義したマクロなら、そのシンボルを加える。
    /// </summary>
    /// <param name="body">本体。</param>
    /// <param name="symbols">今の位置の、並べなかった領域の条件のシンボル。</param>
    /// <returns>加えたシンボル。それ以外の構成で変わる名前を参照していれば <see langword="null"/>。</returns>
    /// <remarks>
    /// Unity の UnityInstancing.hlsl は、インスタンシングの領域の中で <c>#define unity_SHBr UNITY_ACCESS_INSTANCED_PROP(...)</c> と書く。
    /// 本体のマクロも同じ領域の中で定義しているので、どの木でも 1 通りに決まる。
    /// </remarks>
    private ImmutableHashSet<string>? AddBodyUnmergedSymbols(IEnumerable<ShaderSyntaxToken> body, ImmutableHashSet<string> symbols)
    {
        foreach (ShaderSyntaxToken token in body)
        {
            if (token.Kind != ShaderSyntaxKind.IdentifierToken || !IsConfigurationDependentName(token.Text))
            {
                continue;
            }

            if (!IsConditionallyDefined(token.Text)
                || GetDefinedCondition(token.Text) is { IsAlways: false }
                || !_unmergedDefinitionSymbols.TryGetValue(token.Text, out ImmutableHashSet<string>? referenced))
            {
                return null;
            }

            symbols = symbols.Union(referenced);
        }

        return symbols;
    }

    /// <summary>値の条件 (<c>QUALITY==1</c>) なら名前 (<c>QUALITY</c>) を、それ以外はそのまま返す。</summary>
    /// <param name="symbol">シンボル。</param>
    /// <returns>名前。</returns>
    private static string SymbolName(string symbol)
        => VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : symbol;

    /// <summary>解決できた取り込み先を覚える。</summary>
    /// <param name="path">パス。</param>
    private void AddResolvedInclude(string path)
    {
        _resolvedIncludes.Add(path);
        Record(recording => recording.ResolvedIncludes.Add(path));
    }

    /// <summary>解決できなかった取り込みを覚える。</summary>
    /// <param name="path">パス。</param>
    private void AddUnresolvedInclude(string path)
    {
        _unresolvedIncludes.Add(path);
        Record(recording => recording.UnresolvedIncludes.Add(path));
    }

    /// <summary>
    /// 記録中の取り込みすべてに、起きたことを書き足す。
    /// </summary>
    /// <param name="add">書き足す処理。</param>
    /// <remarks>
    /// <para>
    /// <b>集合を複製しない。</b>
    /// 記録の開始時に集合をまるごとコピーする形にすると、
    /// 取り込み 1 つにつき集合の大きさに比例した費用がかかる。
    /// 取り込みは 1 回の実行で 1,000 回近く起きるので、それだけで展開より高くつく。
    /// </para>
    /// <para>
    /// <b>呼ぶ側は「全体の集合に新しいときだけ」という条件を付けてはならない。</b>
    /// 記録は<b>そのヘッダが何を足したか</b>でなければならない。
    /// 新しいときだけ書き足すと、記録の中身が<b>そのヘッダより前に何を見たか</b>に
    /// 依存してしまう。取り込みの手前の状態は鍵 (<see cref="IncludeCacheKey"/>) に
    /// 入っていないので、同じ鍵で中身の違う記録ができあがる。
    /// </para>
    /// <para>
    /// 実際にそうなっていた。<c>RingBuffer.hlsl</c> を取り込み済みの経路で作られた記録は
    /// 非活性領域の名前を 14 個しか持たず、未取り込みの経路で作られた記録は 19 個持つ。
    /// 前者を後者の文脈で使い回すと <c>RingBuffer</c> が「どこにも宣言されていない」
    /// (CF0310) になる。並列に解析するとどちらが先に記録されるかが変わるため、
    /// <b>実行するたびに結果が変わっていた。</b>
    /// </para>
    /// </remarks>
    private void Record(Action<IncludeRecording> add)
    {
        foreach (IncludeRecording recording in _recordings)
        {
            add(recording);
        }
    }

    /// <summary>
    /// マクロ表を書き換える。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="definition">新しい定義。<see langword="null"/> なら削除。</param>
    /// <remarks>
    /// <b>書き換えはすべてここを通す。</b>
    /// マクロ表のハッシュ (<see cref="_macroTableHash"/>) が実際の表とずれると、
    /// 取り込みの展開結果を**別の状態のもので使い回してしまう**。
    /// ずれても症状は「違う展開結果が返る」ことだけで、エラーにも例外にもならない。
    /// <para>
    /// 条件付きのマクロ表 (<see cref="_conditionalTable"/>) にも、今いる並べた分岐の条件で記録する。
    /// その状態も、名前ごとのハッシュに含める。取り込みの展開結果は、読んだ名前のハッシュで照合するので、条件付きの定義の違いも照合に入る。
    /// </para>
    /// </remarks>
    /// <param name="recordCondition">
    /// 条件付きのマクロ表にも記録するか。巻き上げで定義ごとに一時的に書き換えるときと、取り込みの展開結果を当て直すときは <see langword="false"/>。
    /// </param>
    private void SetMacro(string name, MacroDefinition? definition, bool recordCondition = true)
    {
        if (recordCondition)
        {
            RecordConditionalTable(name, definition);
        }

        // 覚えている最中なら、この名前が最後にどうなったかを記録する。
        // 入れ子で覚えている場合、変化は外側の取り込みの分にも入る。
        foreach (IncludeRecording recording in _recordings)
        {
            recording.MacroChanges[name] = definition;
            recording.ConditionalTableChanges[name] = _conditionalTable.TryGetValue(name, out ImmutableArray<ConditionalTableDefinition> table) ? table : null;
        }

        NoteMacroWrite(name);
        ForgetHoistLookups();
        _macroShapes.Clear();
        _unrepeatableEvents++;

        if (_macroHashes.Remove(name, out ulong existing))
        {
            _macroTableHash ^= existing;
        }

        ulong hash = HashConditionalTable(name);

        if (definition is null)
        {
            _macros.RawRemove(name);
        }
        else
        {
            hash ^= HashMacro(name, definition);
            _macros.RawSet(name, definition);
        }

        if (hash != 0)
        {
            _macroHashes[name] = hash;
            _macroTableHash ^= hash;
        }
    }

    /// <summary>
    /// マクロ 1 つ分のハッシュを求める。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="definition">定義。</param>
    /// <returns>ハッシュ。</returns>
    /// <remarks>
    /// <para>
    /// 本体はトークンの文字列を連ねて数える。
    /// 同じ名前を同じ中身で定義し直した場合に鍵が変わらないようにするためである。
    /// </para>
    /// <para>
    /// <b>64 ビットで数える。</b>
    /// 排他的論理和で足し引きする表のハッシュなので、
    /// 幅が足りないと「別の表なのに同じ鍵」が現実的な確率で起きる。
    /// それは、誤りと分からないまま違う展開結果を使い回すことを意味する。
    /// </para>
    /// </remarks>
    private static ulong HashMacro(string name, MacroDefinition definition)
    {
        const ulong Offset = 14695981039346656037;

        ulong hash = Offset;

        Fold(ref hash, name);
        Fold(ref hash, definition.IsFunctionLike ? "()" : ".");
        Fold(ref hash, definition.IsVariadic ? "..." : ".");

        foreach (string parameter in definition.Parameters)
        {
            Fold(ref hash, parameter);
        }

        foreach (ShaderSyntaxToken token in definition.Body)
        {
            Fold(ref hash, token.Text);
        }

        // 排他的論理和で足し引きするので、0 は「表に無い」と区別が付かない。
        return hash | 1UL;
    }

    /// <summary>文字列を FNV-1a で畳み込む。</summary>
    /// <param name="hash">畳み込む先。</param>
    /// <param name="text">畳み込む文字列。</param>
    private static void Fold(ref ulong hash, string text)
    {
        const ulong Prime = 1099511628211;

        foreach (char c in text)
        {
            hash = (hash ^ c) * Prime;
        }

        // 区切りを入れる。"AB" + "C" と "A" + "BC" を同じにしない。
        hash = (hash ^ 0xFF) * Prime;
    }

    /// <summary>そのトークンが、解析しているファイルに書かれたものかを判定する。</summary>
    /// <param name="token">対象のトークン。</param>
    /// <returns>このファイルのものであれば <see langword="true"/>。</returns>
    private bool IsInRootSource(ShaderSyntaxToken token)
        => _rootSource is { } root
           && (ReferenceEquals(token.Source, root) || ReferenceEquals(token.Source, _options.LeadingText));

    /// <summary>
    /// 2 つのマクロ定義が同じ中身かを判定する。
    /// </summary>
    /// <param name="left">比べる定義。</param>
    /// <param name="right">比べる定義。</param>
    /// <param name="spacing">トークンの間の空白の有無も比べるか。</param>
    /// <returns>同じであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// トークンの文字列で比べる。空白や改行の量の違いは中身の違いではない。
    /// GLSL (glslang) は、トークンの間に空白があるかどうかの違いも誤りにする (<c>#define m (a)</c> と <c>#define m ( a)</c>)。
    /// </remarks>
    private static bool HasSameBody(MacroDefinition left, MacroDefinition right, bool spacing)
    {
        if (left.IsFunctionLike != right.IsFunctionLike
            || left.IsVariadic != right.IsVariadic
            || !left.Parameters.SequenceEqual(right.Parameters, StringComparer.Ordinal)
            || left.Body.Length != right.Body.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Body.Length; i++)
        {
            if (!string.Equals(left.Body[i].Text, right.Body[i].Text, StringComparison.Ordinal))
            {
                return false;
            }

            if (spacing && i > 0 && IsSpaced(left.Body, i) != IsSpaced(right.Body, i))
            {
                return false;
            }
        }

        return true;

        static bool IsSpaced(ImmutableArray<ShaderSyntaxToken> body, int i)
            => body[i].Span.Start > body[i - 1].Span.End;
    }

    /// <summary><c>#undef</c> を処理する。</summary>
    /// <param name="directiveToken">指令名のトークン。</param>
    private void ProcessUndef(ShaderSyntaxToken directiveToken)
    {
        ImmutableArray<ShaderSyntaxToken> line = ReadDirectiveLine();

        if (line.IsEmpty || line[0].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            Report(ShaderDescriptors.PreprocessorError, GetDirectiveLocation(line, directiveToken),
                "#undef にはマクロ名が必要です。");
            return;
        }

        ForgetConditionalDefinitions(line[0]);
        ForgetHeaderDefinition(line[0]);
        SetMacro(line[0].Text, null);

        // 構成によって変わる条件の中で消した名前も、構成によって定義が変わる。
        if (IsInConfigurationDependentBranch)
        {
            AddConditionallyDefined(line[0].Text, UnmergedDefinitionSymbolsHere());
        }
    }

    /// <summary>
    /// 値を持つシンボルを、コードで展開しても構文と型が値によらない (どの値も同じ種類の整数のリテラル 1 つになる) かを判定する。
    /// </summary>
    /// <param name="name">定義済みマクロの名前。</param>
    /// <param name="body">この構成の値の本体。</param>
    /// <returns>値を持つシンボルで、この構成の本体が整数のリテラル 1 つで、宣言したどの値も 0 以上で int に収まる場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// 負の値は <c>-</c> と数の 2 つのトークンになり、構文が変わる。int に収まらない値は、リテラルの型が変わる。
    /// どちらかがあれば値の出どころを付けず、今までどおりコードで展開した名前として記録する (<see cref="PreprocessResult.CodeValueSymbols"/>)。
    /// </remarks>
    private bool IsConstantValueSymbol(string name, ImmutableArray<ShaderSyntaxToken> body)
        => _options.ValueSymbols.TryGetValue(name, out ImmutableArray<int> values)
           && !values.IsDefaultOrEmpty
           && values.All(value => value >= 0)
           && body is [{ Kind: ShaderSyntaxKind.NumericLiteralToken } literal]
           && ShaderLiteral.GetDigits(literal).Length == literal.Text.Length
           && ShaderLiteral.TryGetInt64(literal, out long current)
           && current is >= 0 and <= int.MaxValue;

    /// <summary>設定で与えられた定義済みマクロを登録する。</summary>
    private void DefinePredefinedMacros()
    {
        foreach ((string name, string value) in _options.PredefinedMacros)
        {
            SourceText text = SourceText.From($"#define {name} {value}", "<定義済みマクロ>");
            ShaderLexer lexer = new(text);
            ImmutableArray<ShaderSyntaxToken> tokens = lexer.Lex(out _);

            // "#" "define" "NAME" 以降が本体になる。
            ImmutableArray<ShaderSyntaxToken> body =
                [.. tokens.Skip(3).Where(t => t.Kind != ShaderSyntaxKind.EndOfFileToken)];

            // 値を持つシンボルの本体には、値の出どころを付ける (ShaderSyntaxToken.ValueSymbol)。
            if (IsConstantValueSymbol(name, body))
            {
                body = [.. body.Select(t => t.WithValueSymbol(name))];
            }

            ShaderSyntaxToken nameToken = tokens.Length > 2
                ? tokens[2]
                : new ShaderSyntaxToken(ShaderSyntaxKind.IdentifierToken, text, new TextSpan(0, 0), name);

            SetMacro(name, new MacroDefinition(name, nameToken, isFunctionLike: false, [], isVariadic: false, body));
        }
    }
}
