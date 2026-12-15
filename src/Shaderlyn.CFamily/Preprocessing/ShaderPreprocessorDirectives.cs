using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// 指令の処理。行頭の # を読み分け、それぞれの指令へ振り分ける。
/// </summary>
internal sealed partial class ShaderPreprocessor
{
    // --------------------------------------------------------------------
    // 指令の処理
    // --------------------------------------------------------------------

    /// <summary>
    /// プリプロセッサ指令を 1 つ処理する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 条件分岐に関わる指令 (<c>#if</c> 系) は非活性領域でも処理しなければならない。
    /// 入れ子の対応を追えなくなり、<c>#endif</c> の位置を見失うためである。
    /// それ以外の指令は非活性領域では読み飛ばす。
    /// </para>
    /// </remarks>
    private void ProcessDirective()
    {
        TakeToken();

        ShaderSyntaxToken? next = PeekInCurrentSource();
        if (next is null || next.IsAtLineStart)
        {
            // 内容のない # だけの行。C では空指令として許される。
            return;
        }

        string directive = next.Kind == ShaderSyntaxKind.IdentifierToken ? next.Text : string.Empty;

        switch (directive)
        {
            case "if":
            case "ifdef":
            case "ifndef":
            case "elif":
            case "else":
            case "endif":
                ProcessConditionalDirective(TakeToken(), directive);
                return;

            // 通る分岐でも読み飛ばす分岐でも数える。どちらも、その連なりのキーワードでマクロ表や取り込みが変わる。
            case "define":
            case "undef":
            {
                ShaderSyntaxToken? name = NameAfterDirective();
                NoteMacroKeywords(name);

                if (name is not null)
                {
                    NoteUnmergedChoice(name);
                }

                break;
            }

            case "include":
                NoteMacroAffectingSymbols();
                break;

            case var _ when _options.AdditionalIncludeDirectives.Contains(directive):
                NoteMacroAffectingSymbols();
                break;

            case "error" when IsSkipping:
                NoteSkippedHoistableError(next);
                break;
        }

        if (IsSkipping)
        {
            // 読み飛ばす分岐の #define も、名前と中身と条件だけは覚える。
            // 別の分岐の定義と中身が食い違えば、両方が有効な構成では再定義になる。
            SkipDirectiveLine(directive == "define");
            return;
        }

        ShaderSyntaxToken directiveToken = TakeToken();

        // 環境が受け付けない指令 (Unity の #line など)。
        if (_options.UnsupportedDirectives.Contains(directive))
        {
            Report(ShaderDescriptors.UnsupportedDeclaration, directiveToken.GetLocation(), $"#{directive} 指令", _options.DescribeUnavailable());
            SkipDirectiveLine();
            return;
        }

        // 環境が足した取り込みの指令 (Unity の #include_with_pragmas など)。
        if (_options.AdditionalIncludeDirectives.Contains(directive))
        {
            ProcessInclude(directiveToken, directive);
            return;
        }

        // GLSL の予約された名前 (GL_ で始まる名前など) の検査のために、#define と #undef の名前を覚える。
        if (_options.GlslRules && directive is "define" or "undef" && PeekInCurrentSource() is { IsAtLineStart: false } defined)
        {
            _recordedDirectives.Add(new RecordedDirective(directiveToken, [defined], _output.Count));
        }

        switch (directive)
        {
            case "define":
                ProcessDefine(directiveToken);
                break;

            case "undef":
                ProcessUndef(directiveToken);
                break;

            case "include":
                // GLSL の #include は、拡張を有効にした位置より後ろでだけ書ける (glslang)。取り込む前の出力の位置と一緒に覚える。
                if (_options.GlslRules)
                {
                    _recordedDirectives.Add(new RecordedDirective(directiveToken, [], _output.Count));
                }

                ProcessInclude(directiveToken);
                break;

            case "pragma":
                ProcessPragma();
                break;

            // #error / #warning は解析には影響しないため読み飛ばす。
            // #error を診断として報告しないのは、それが非活性領域に置かれる
            // 「この構成では使えない」という印であることが多く、
            // 単一構成での展開では偽の指摘になりやすいためである。
            // #line は報告の位置を付け替えるだけで、展開には影響しない。形だけを検査する (CheckLineDirective)。
            // 受け付けない環境は UnsupportedDirectives で報告する。
            // どの構成でも到達する #error は、行と一緒に RecordedDirectives にも覚える (GLSL では誤りとして伝える)。
            case "error":
                bool reached = NoteErrorDirective(directiveToken);
                ImmutableArray<ShaderSyntaxToken> message = SkipDirectiveLine();

                if (reached)
                {
                    _recordedDirectives.Add(new RecordedDirective(directiveToken, message, _output.Count));
                }

                break;

            // GLSL の #version と #extension は、展開の順番とともに覚える (書いた位置より後ろにだけ効く)。
            case "version":
            case "extension":
                _recordedDirectives.Add(new RecordedDirective(directiveToken, ReadDirectiveLine(), _output.Count));
                break;

            case "warning":
                SkipDirectiveLine();
                break;

            case "line":
                CheckLineDirective(directiveToken, ReadDirectiveLine());
                break;

            // 言語に固有の指令 (Slang の #language slang 2026)。展開には影響しないので、行ごと覚える。
            case var name when _options.Language?.IsLanguageDirective(name) == true:
                _recordedDirectives.Add(new RecordedDirective(directiveToken, ReadDirectiveLine(), _output.Count));
                break;

            default:
                Report(
                    ShaderDescriptors.PreprocessorError,
                    directiveToken.GetLocation(),
                    $"不明なプリプロセッサ指令です: '#{directiveToken.Text}'");
                SkipDirectiveLine();
                break;
        }
    }

    /// <summary>読んでいる <c>#error</c> に到達したことを覚える。</summary>
    /// <param name="directive">指令名のトークン。</param>
    /// <remarks>
    /// <para>
    /// <b>その構成はコンパイルできないかもしれない。</b>
    /// エンジンは C++ の側でその構成をコンパイルしないように絞っていて
    /// (Unreal の <c>ShouldCompilePermutation</c>)、シェーダーは <c>#else</c> / <c>#error</c> で念を押していることが多い。
    /// 構成ごとの木が、既定の木の到達しない <c>#error</c> に到達したなら、その木は使わない (<see cref="PreprocessResult.ReachedErrorDirectives"/>)。
    /// 既定の木も到達する <c>#error</c> は、解析のマクロの状態が実際と違うためのことが多いので数えない。
    /// </para>
    /// <para>
    /// 並べた分岐の中のものは、木の構成全体がコンパイルできないわけではないので、その分岐の条件と一緒に別に覚える
    /// (<see cref="PreprocessResult.ConditionalErrorDirectives"/>)。条件が制約で起こりえないなら覚えない。
    /// </para>
    /// </remarks>
    /// <returns>並べた分岐の中でなく、到達したものとして覚えたなら <see langword="true"/>。</returns>
    private bool NoteErrorDirective(ShaderSyntaxToken directive)
    {
        if (IsSkipping || directive.GetLocation() is not { } location)
        {
            return false;
        }

        if (_conditionals.Exists(state => state.KeptCondition is not null))
        {
            SymbolCondition condition = _options.SymbolConstraints.Apply(CurrentCondition);

            if (!condition.IsNever && !condition.IsUnknown)
            {
                KeyValuePair<Location, SymbolCondition> entry = new(location, condition);
                _conditionalErrorDirectives.Add(entry);
                Record(recording => recording.ConditionalErrorDirectives.Add(entry));
            }

            return false;
        }

        _reachedErrorDirectives.Add(location);
        Record(recording => recording.ReachedErrorDirectives.Add(location));
        return true;
    }

    /// <summary>
    /// 巻き上げで補えるかもしれない領域の、解析を省略する分岐の <c>#error</c> を、その分岐に至る条件と一緒に覚える。
    /// </summary>
    /// <param name="directive">指令名のトークン。</param>
    /// <remarks>
    /// <para>
    /// <b>定義だけを書き分ける領域は、残りの <c>#else</c> に <c>#error</c> を書いても巻き上げで補う</b> (<see cref="FindHoistableDefinitions"/>)。
    /// 補えると、その分岐の構成の木を作らないので、木が <c>#error</c> に到達することもない。
    /// 並べた分岐の中の <c>#error</c> と同じく、分岐の条件の構成として覚える (<see cref="PreprocessResult.ConditionalErrorDirectives"/>)。
    /// </para>
    /// <para>
    /// 補えずに構成ごとの木を作った場合は、その木も同じ <c>#error</c> に到達する。
    /// 同じ <c>#error</c> と同じ条件の報告は 1 件にまとまる (<c>ErrorConfigurationAnalyzer</c>)。
    /// </para>
    /// </remarks>
    private void NoteSkippedHoistableError(ShaderSyntaxToken directive)
    {
        if (directive.GetLocation() is not { } location
            || IsInStaticSkippedBranch(_conditionals.Count)
            || !_conditionals.Exists(state => state is { KeptCondition: null, IsConfigurationDependent: true }
                                              && _hoistableRegions.ContainsKey(state.Directive)))
        {
            return;
        }

        SymbolCondition condition = _options.SymbolConstraints.Apply(CurrentPathCondition);

        // 手前の分岐の条件をシンボルの条件として読めないと、分岐に至る条件は「常に」になる。
        // この木はこの分岐を解析を省略しているので、どの構成でも到達するわけではない。条件を特定できないので覚えない。
        // Unreal の SSDCommon.ush の #if CONFIG_SIGNAL_PROCESSING == … の連なりの #else の #error を「常に到達する」と覚え、
        // SSDSpatialAccumulation.usf の既定の構成 (DIM_SIGNAL_PROCESSING == 0) が到達すると報告していた (CF0104)。
        if (condition.IsNever || condition.IsUnknown || condition.IsAlways || !_options.SymbolConstraints.IsPossible(condition))
        {
            return;
        }

        KeyValuePair<Location, SymbolCondition> entry = new(location, condition);
        _conditionalErrorDirectives.Add(entry);
        Record(recording => recording.ConditionalErrorDirectives.Add(entry));
    }

    /// <summary>条件分岐に関わる指令を処理する。</summary>
    /// <param name="directiveToken">指令名のトークン。</param>
    /// <param name="directive">指令名。</param>
    private void ProcessConditionalDirective(ShaderSyntaxToken directiveToken, string directive)
    {
        switch (directive)
        {
            case "if" when _hoistedUnitBranches.TryGetValue(directiveToken, out HoistedUnitBranch? hoistedBranch):
                // 単位ごとの複製で作った #if は、書かれた条件を持たない。分岐の条件は定義の条件である (TryHoistUnitWithDirectives)。
                BeginHoistedUnit(directiveToken, hoistedBranch);
                break;

            case "if":
            {
                // #if defined(X) は #ifdef X と同じ形である。
                // 式であることそのものは、並べられない理由にならない。
                ImmutableArray<ShaderSyntaxToken> line = ReadDirectiveLine();
                int recordedBefore = _conditionalIdentifiers.Count;
                SymbolCondition? read = TryReadDefinedCondition(line);
                RecordBareKeywords(line, recordedBefore);
                // どの構成でも成り立たない条件 (#if _A == 2 など) の分岐は、どの構成でも通らない。
                // 構成によらない条件と同じく、並べる必要も、そのシンボルを有効にした構成を作る必要も無い。
                bool neverTrue = NoteIfNeverTrue(line, directiveToken, _conditionals.Count);

                // 並べた分岐の中で、外側の条件の下では値が決まる条件 (DecideUnderEnclosing)。構成によらない条件と同じく扱う。
                bool? enclosed = neverTrue ? null : DecideUnderEnclosing(read);

                // 文の途中で分かれる領域は、分岐ごとに文を複製して並べる。複製したら領域は読み終えている。
                if (!neverTrue
                    && enclosed is null
                    && read is { IsUnknown: false } readable
                    && readable.EnumerateSymbols().Any()
                    && (TryHoistRegion(directiveToken, readable) || TryRewriteEnclosingUnit(directiveToken, CurrentSource.Index, readable)))
                {
                    break;
                }

                _conditionReadsMergedMacro = ReadsConfigurationDependentMergedMacro(line);
                SymbolCondition? kept = neverTrue || enclosed is not null ? null : ChooseKeptCondition(read, directiveToken);
                _conditionReadsMergedMacro = false;

                // キーワード以外を値に解いたらキーワードが残らなかった条件 (defined(_A) && SHADER_TARGET >= 45 で
                // SHADER_TARGET が 35 のときなど) は、どの構成でも同じ分岐を通る。並べられなかったとは数えない。
                // 構成によって定義が変わるマクロを値に解いていれば、その値はこの構成でのものにすぎない。
                bool isStatic = neverTrue
                                || enclosed is not null
                                || (read is { IsUnknown: false } resolved
                                    && !resolved.EnumerateSymbols().Any()
                                    && !ReferencesValueOnlyMacro(line));

                // どの構成でも同じ分岐を通るので、その行のキーワードは構成ごとに展開し直さなくてよい。
                // 未定義の名前は 0 として解く (C の規則。fxc と DXC も同じ)。
                if (isStatic)
                {
                    AddStaticLineSymbols(line);
                }

                // 読み飛ばす分岐の中 (2 度目の取り込みでインクルードガードが外れた中身など) の条件は、この木の分岐を選ばない。
                // 並べた分岐のマクロを使用したとは数えない。並べられなかったかは、今までどおり記録する (構成ごとの展開に必要)。
                bool skipped = IsSkipping;

                if (kept is null && !isStatic)
                {
                    // #define しか無い領域として記録済みなら、巻き上げで補えたかの判断をここで確定させない。
                    // #if !defined(_A) && !defined(_B) のように、別々の #ifdef で書き分けた定義の残りを受け持つ形である。
                    ImmutableArray<string>? hoistable = _hoistableRegionMacros.TryGetValue(directiveToken, out ImmutableArray<string> macros)
                        ? macros
                        : null;

                    DeclineBothBranchSymbolsIn(
                        line,
                        directiveToken,
                        read is null || read.Value.IsUnknown ? BothBranchDeclineReason.UnreadableCondition : null,
                        _conditionals.Count,
                        hoistable);
                }

                // 並べた条件の式を評価するときの展開は、どれか 1 つの構成の値のためではない (分岐はどちらも並ぶ)。
                // 読み飛ばす分岐の中の式も、分岐を選ぶのに使用しない。どちらも、並べた分岐で定義したマクロを使用したとは数えない (#if USE_CLUSTER_LIGHT_LOOP)。
                // 構成によらない値に読めた条件 (決して成り立たない・常に成り立つ) も、展開した値ではなく読んだ条件で分岐を選ぶ。
                // 並べた分岐の中のマクロ表は既定の構成の定義を持つので、展開した値はその分岐の構成のものとは限らない。
                // Unreal の頂点ファクトリの分岐の中の #if NEEDS_PER_INSTANCE_PARAMS は、本体が参照する USE_DITHERED_LOD_TRANSITION を、別の頂点ファクトリの定義で展開していた。
                bool? readValue = enclosed
                    ?? (isStatic && !neverTrue && read is { IsUnknown: false } constant
                        ? constant.IsAlways ? true : constant.IsNever ? false : null
                        : null);

                bool choosing = kept is null && !isStatic && !skipped;
                _evaluatingKeptCondition = kept is not null || skipped || readValue is not null;
                _choosingRecordedBranch = kept is null && (WillRecordDefinitions(directiveToken) || RecordsDefinitionsByPath(line, directiveToken, directiveToken));
                _conditionRegion = (directiveToken, false);
                bool taken = EvaluateUnmergedCondition(line, choosing, directiveToken);
                _conditionRegion = null;
                _evaluatingKeptCondition = false;
                _choosingRecordedBranch = false;

                if (readValue is { } value && !skipped)
                {
                    taken = value;
                }

                if (choosing)
                {
                    NoteMergedMacroConditionUse(NamesNotChosenByDefinition(line), directiveToken);
                }

                BeginConditional(directiveToken, taken, kept);
                EnterDefinitionBranch(_conditionals[^1], neverTrue ? SymbolCondition.Never : read, starts: true);
                _conditionals[^1].UndefinedName = ReadNotDefinedName(line);
                _conditionals[^1].IsConfigurationDependent = !isStatic && ReferencesConfigurationDependentName(line);
                AddConditionSymbols(_conditionals[^1], line);
                NoteRegionDependencies(_conditionals[^1], line.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text), readsValues: true);
                EnterPathBranch(_conditionals[^1], directiveToken, TryReadPathCondition(line, directiveToken));
                break;
            }

            case "ifdef":
            case "ifndef":
            {
                bool expectDefined = directive == "ifdef";
                bool value = EvaluateDefinedLine(directiveToken, expectDefined, out string? symbol);

                // 文の途中で分かれる領域は、分岐ごとに文を複製して並べる。条件の読み方は ChooseKeptCondition と同じ。
                SymbolCondition? defined = symbol is null
                    ? null
                    : _options.BothBranchSymbols.Contains(symbol)
                        ? SymbolOrDefinition(symbol)
                        : GetDefinedCondition(symbol);

                // 並べた分岐の中で、外側の条件の下では値が決まる条件 (DecideUnderEnclosing)。#if と同じく、構成によらない条件として扱う。
                // 扱わないと、複製した単位の中の #ifdef OUTPUT_SPLIT_LIGHTING (複製の条件で決まる) が構成で変わる領域のまま残り、
                // その中の領域を外側を並べていない (OuterNotMerged) として並べなかった (HDRP の ShaderPassForward.hlsl の Frag)。
                // 並べた分岐で定義したマクロの定義の条件が、囲む条件の下で「常に」「決して」なら、それで決まっている (複製の中の #ifdef OUTPUT_SPLIT_LIGHTING)。
                // 並べなかった領域で定義したマクロの「常に」は、この構成の記録でしかないので使用しない (ReferencesValueOnlyMacro)。
                // キーワードも、ファイルが無条件に #define するなら「常に」である (HDRP の LayeredLit.shader の #ifndef SHADER_STAGE_FRAGMENT / #define USE_FPTL_LIGHTLIST)。
                // 決めないと、LightLoopDef.hlsl の #ifdef USE_FPTL_LIGHTLIST を構成で変わる連なりとし、続く #elif defined(USE_CLUSTERED_LIGHTLIST) を並べなかった (FollowsUnmergedBranch)。
                bool? enclosed = defined is { } decidable
                    ? decidable is { IsAlways: true } or { IsNever: true }
                      && (_mergedMacros.ContainsKey(symbol!) || (_options.BothBranchSymbols.Contains(symbol!) && !IsConditionallyDefined(symbol!)))
                      && !IsSkipping
                        ? decidable.IsAlways == expectDefined
                        : DecideUnderEnclosing(expectDefined ? decidable : decidable.Negate())
                    : null;

                if (enclosed is null
                    && defined is { } present
                    && (TryHoistRegion(directiveToken, expectDefined ? present : present.Negate())
                        || TryRewriteEnclosingUnit(directiveToken, CurrentSource.Index, expectDefined ? present : present.Negate())))
                {
                    break;
                }

                _conditionReadsMergedMacro = enclosed is null && symbol is not null && IsConfigurationDependentMergedMacro(symbol);
                SymbolCondition? kept = enclosed is not null ? null : ChooseKeptCondition(symbol, expectDefined, directiveToken);
                _conditionReadsMergedMacro = false;

                // どの構成でも同じ分岐を通るので、定義の条件のシンボルは構成ごとに展開し直さなくてよい (#if の AddStaticLineSymbols と同じ)。
                if (enclosed is { } decided)
                {
                    if (!IsSkipping)
                    {
                        value = decided;
                    }

                    foreach (string decidedSymbol in defined!.Value.EnumerateSymbols())
                    {
                        AddMergedSymbols(SymbolCondition.Symbol(decidedSymbol));
                    }
                }

                // 並べなかった #ifdef が並べた分岐で定義したマクロを見るなら、分岐はマクロ表ではなく、定義の条件で選ぶ (ChooseByDefinitionCondition)。
                // 選べたら、そのシンボルを並べ直さなくてよい。巻き上げで補う領域で定義したマクロも同じである (IsChosenByDefinitionCondition)。
                bool chosenByDefinition = false;

                if (kept is null
                    && enclosed is null
                    && symbol is not null
                    && defined is { } definedCondition
                    && !IsSkipping
                    && IsChosenByDefinitionCondition(symbol)
                    && ChooseByDefinitionCondition(definedCondition, directiveToken) is { } isDefined)
                {
                    value = isDefined == expectDefined;
                    chosenByDefinition = true;
                }

                BeginConditional(directiveToken, value, kept);

                // 条件付きで覚えていない名前は、定義の条件でも、今のマクロ表に定義があるかで決まる (経路の条件の ReadPathSymbol と同じ)。
                // 読めないとすると、Unreal の TSRConvolutionNetworkPass.ush のウェーブの大きさの領域が、中の
                // #ifdef PLATFORM_SPECIFIC_TENSOR_REGISTER_LAYOUT (どの構成でも定義されない) のために補えないものになり、DIM_WAVE_SIZE の値ごとの木を作っていた。
                SymbolCondition? definedForRecord = defined
                    ?? (symbol is not null && !_options.BothBranchSymbols.Contains(symbol)
                        ? _macros.ContainsKey(symbol) ? SymbolCondition.Always : SymbolCondition.Never
                        : null);

                EnterDefinitionBranch(_conditionals[^1], expectDefined ? definedForRecord : definedForRecord?.Negate(), starts: true);
                _conditionals[^1].UndefinedName = expectDefined ? null : symbol;

                // インクルードガード: ヘッダが自分で定義した名前のために、2 度目の取り込みの中身を飛ばした。
                // #pragma once と同じく、飛ばした取り込みの条件をヘッダの範囲に足す (NoteSkippedReinclude)。
                if (!expectDefined
                    && !value
                    && symbol is not null
                    && _conditionals[^1].KeptCondition is null
                    && !IsInRootFile(directiveToken)
                    && directiveToken.Source.FilePath is { } guardedFile
                    && _macros.TryGetValue(symbol, out MacroDefinition? guard)
                    && string.Equals(guard.NameToken.Source.FilePath, guardedFile, StringComparison.OrdinalIgnoreCase))
                {
                    NoteSkippedReinclude(guardedFile);
                }

                // 名前が読めなかった行は、構成によって変わるものとして扱う (並べない側へ倒す)。
                // 値を持つシンボル (QUALITY) は、どの構成でも定義されている。定義されているかだけを見る条件は構成で変わらない
                // (Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush の #ifndef SHADERLYN_VERTEX_FACTORY)。
                // 値だけが構成で変わるマクロ (どの構成でも定義されている) も同じである (HDRP の MaterialGBufferMacros.hlsl の #ifdef GBUFFERMATERIAL_COUNT)。
                _conditionals[^1].IsConfigurationDependent = symbol is null
                                                             || (enclosed is null
                                                                 && IsConfigurationDependentName(symbol)
                                                                 && !_options.ValueSymbols.ContainsKey(symbol)
                                                                 && !IsDefinedInEveryConfiguration(symbol));

                if (symbol is not null)
                {
                    _conditionals[^1].ConditionSymbols.Add(symbol);
                    NoteRegionDependencies(_conditionals[^1], [symbol], readsValues: false);

                    // 外側と合わせて決して成り立たない分岐 (並べた分岐の条件が空になる) は、並べなかったのではない。どの構成でも通らないので、並べ直す必要も無い。
                    // 数えると、HDRP の VaryingMesh.hlsl を !WRITE_NORMAL_BUFFER の分岐で読むときの #ifdef VARYINGS_NEED_TEXCOORD1 (WRITE_NORMAL_BUFFER のときだけ定義される) のために、
                    // WRITE_NORMAL_BUFFER 全体を並べ直していた。
                    if (_conditionals[^1].KeptCondition is null && !_conditionals[^1].IsParentSkipping && !_conditionals[^1].IsImpossibleBranch && !chosenByDefinition && enclosed is null)
                    {
                        NoteMergedMacroConditionUse([symbol]);
                        NoteUnhoistedConditionRead(symbol, directiveToken);
                    }
                }
                else
                {
                    _conditionals[^1].RegionDependsOnMacros = true;
                }

                EnterPathBranch(_conditionals[^1], directiveToken, ReadPathSymbol(symbol, expectDefined, directiveToken));
                break;
            }

            case "elif":
                ProcessElif(directiveToken);
                break;

            case "else":
                ProcessElse(directiveToken);
                break;

            case "endif":
                ProcessEndif(directiveToken);
                return;
        }

        // 採用した分岐を覚える。巻き上げや書き換えで領域を読み終えた #if では、外側の状態が最後にあり、すでに覚えている。
        if (_conditionals.Count > 0 && _conditionals[^1] is { IsBranchActive: true, TakenBranch: null } state)
        {
            state.TakenBranch = directiveToken;
        }
    }

    /// <summary>新しい条件ブロックを開始する。</summary>
    /// <param name="directive">指令のトークン。</param>
    /// <param name="condition">条件の評価結果。</param>
    /// <param name="kept">
    /// 両方の分岐を残す場合の、最初の分岐の条件。残さない場合は <see langword="null"/>。
    /// </param>
    private void BeginConditional(ShaderSyntaxToken directive, bool condition, SymbolCondition? kept)
    {
        bool parentSkipping = IsSkipping;
        bool active = condition && !parentSkipping;

        // 外側と合わせて決して成り立たない分岐は並べない。領域としては残し、次の分岐に条件を付ける。
        bool impossible = kept is { } first && !IsPossibleBranch(first, _conditionals.Count);

        // 入れ子に入る前に、外側の条件が付く範囲をここで区切る。
        // 区切らないと、入れ子より手前に書かれたコードが条件を失う。
        // 間に構成によらない条件が挟まっていても、外側の並べた分岐の範囲は開いている。
        if (kept is not null && _conditionals.Any(state => state.KeptCondition is not null))
        {
            CloseConditionalRange();

            foreach (ConditionalState outer in _conditionals)
            {
                outer.BranchSplit |= outer.BranchStart is not null;
            }
        }

        // GLSL (glslang) は #if の入れ子を 65 段までにし、それを越えるとコンパイルを止める (maxIfNesting)。
        if (_options.GlslRules && _conditionals.Count >= 65 && _nestingExceeded is null)
        {
            _nestingExceeded = directive;
            Report(ShaderDescriptors.PreprocessorError, directive.GetLocation(), "#if の入れ子が深すぎます (65 段まで)。");
        }

        _conditionals.Add(new ConditionalState(directive)
        {
            IsBranchActive = active && !impossible,
            HasTakenBranch = active && !impossible,
            IsImpossibleBranch = impossible,
            IsParentSkipping = parentSkipping,
            KeptCondition = impossible ? null : kept,
            Folded = kept is not null,

            // 最初の分岐が外れたときに通るのは、その条件の裏返しである。
            Remaining = kept?.Negate() ?? SymbolCondition.Always,
        });

        // 両方を残す条件に入った。ここから先のトークンには条件が付く。
        if (kept is not null)
        {
            OpenConditionalRange();
            StartBranchRange(_conditionals[^1]);

            MergedRegion region = new(directive.Source.FilePath, directive.Span.Start);

            _mergedRegions.Add(region);
            Record(recording => recording.MergedRegions.Add(region));

            AddMergedSymbols(kept.Value);
        }

        StartInactiveBranch(_conditionals[^1], directive);
    }

    /// <summary><c>#elif</c> を処理する。</summary>
    /// <param name="directiveToken">指令名のトークン。</param>
    private void ProcessElif(ShaderSyntaxToken directiveToken)
    {
        if (_conditionals.Count == 0)
        {
            Report(ShaderDescriptors.PreprocessorError, directiveToken.GetLocation(),
                "対応する #if がない #elif です。");
            SkipDirectiveLine();
            return;
        }

        ConditionalState state = _conditionals[^1];
        state.UndefinedName = null;

        if (_hoistedUnitBranches.TryGetValue(directiveToken, out HoistedUnitBranch? hoistedBranch) && !state.HoistedUnitSaved.IsEmpty)
        {
            EnterHoistedUnitBranch(state, directiveToken, hoistedBranch);
            return;
        }

        if (state.SeenElse)
        {
            Report(ShaderDescriptors.PreprocessorError, directiveToken.GetLocation(),
                "#else より後に #elif は書けません。");
        }

        // 既にいずれかの分岐が採用されている場合、条件式を評価する必要はないが、
        // 行は読み飛ばさなければならない。
        ImmutableArray<ShaderSyntaxToken> line = ReadDirectiveLine();
        int recordedBefore = _conditionalIdentifiers.Count;

        // どの構成でも成り立たない分岐のために、構成ごとの展開は要らない。
        // どの構成でも前の分岐を通った連なりの #elif も、どの構成でも通らない。その行のキーワードは構成ごとに展開し直さなくてよい。
        bool unreachable = FollowsStaticallyTakenBranch(state);
        bool neverTrue = unreachable || NoteIfNeverTrue(line, directiveToken, _conditionals.Count - 1);

        if (unreachable)
        {
            AddStaticLineSymbols(line);
        }

        EndInactiveBranch(state, directiveToken);
        AddConditionSymbols(state, line);
        NoteRegionDependencies(state, line.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text), readsValues: true);

        // 前の分岐がどれも構成によらず外れていれば、この #elif が実際の最初の分岐である。#if と同じく並べるかを決める。
        // 連なりが構成によって変わるかは、この行を数える前の値で見る (数えると、外側を並べていないと判断される)。
        bool dependentLine = !neverTrue && ReferencesConfigurationDependentName(line);
        bool startsFolding = !state.Folded && !neverTrue && CanStartFoldingAtElif(state);
        bool staticStart = false;

        if (!startsFolding)
        {
            state.IsConfigurationDependent |= dependentLine;
        }

        if (state.Folded)
        {
            EnterFoldedBranch(state, neverTrue ? NeverBranch(state) : ReadElifCondition(state, line, directiveToken));
        }
        else if (startsFolding && TryReadDefinedCondition(line) is { IsUnknown: false } readable)
        {
            staticStart = StartFoldingAtElif(state, line, directiveToken, readable);
            BeginDefinitionRecordingAtElif(state, directiveToken);
        }
        else
        {
            if (!neverTrue)
            {
                // #define しか無い領域の #elif は、#if と同じく、使う文を定義ごとに複製して補えることがある。
                ImmutableArray<string>? hoistable = _hoistableRegionMacros.TryGetValue(state.Directive, out ImmutableArray<string> macros)
                    ? macros
                    : null;

                // 最初の分岐として並べられたのに条件を読めなかった #elif は、前の分岐ではなく条件のために並べられない。
                DeclineBothBranchSymbolsIn(
                    line,
                    directiveToken,
                    startsFolding ? BothBranchDeclineReason.UnreadableCondition : BothBranchDeclineReason.FollowsUnmergedBranch,
                    _conditionals.Count - 1,
                    hoistable);
            }

            // 到達しない #elif (前の分岐が囲む条件から成り立つと決まった) と、どの構成でも成り立たない #elif の条件は、分岐を選ぶのに使用しない。
            // 並べた分岐で定義したマクロを使用したと数えると、Unreal の SSDSignalBufferEncoding.ush の
            // #if CONFIG_SIGNAL_INPUT_TEXTURE_TYPE == SIGNAL_TEXTURE_TYPE_UINT1 / #elif … UINT2 / #elif … UINT3 の後ろの #elif で、その定義の条件のシンボルを並べ直した。
            _evaluatingKeptCondition = state.IsParentSkipping || neverTrue;
            _choosingRecordedBranch = neverTrue || state.RecordsDefinitions || RecordsDefinitionsByPath(line, directiveToken, state.Directive);
            _conditionRegion = (directiveToken, true);
            bool condition = EvaluateUnmergedCondition(line, !state.IsParentSkipping && !neverTrue, directiveToken);
            _conditionRegion = null;
            _evaluatingKeptCondition = false;
            _choosingRecordedBranch = false;

            if (!state.IsParentSkipping && !neverTrue)
            {
                NoteMergedMacroConditionUse(NamesNotChosenByDefinition(line));
            }

            state.IsBranchActive = condition && !state.HasTakenBranch && !state.IsParentSkipping;
            state.HasTakenBranch = state.HasTakenBranch || state.IsBranchActive;
        }

        // 構成によらない条件の #elif は、並べ始めていない (次の #elif が実際の最初の分岐になりうる)。
        if (startsFolding && !staticStart)
        {
            state.IsConfigurationDependent |= dependentLine;
        }

        RecordBareKeywords(line, recordedBefore);
        StartInactiveBranch(state, directiveToken);
        EnterPathBranch(state, directiveToken, TryReadPathCondition(line, directiveToken));

        if (state.RecordsDefinitions)
        {
            EnterDefinitionBranch(
                state,
                neverTrue ? SymbolCondition.Never : TryReadCondition(line, new ConditionReading(_options.BothBranchSymbols, Record: false, UseMacroConditions: true)),
                starts: false);
        }
        else if (_hoistableRegionMacros.ContainsKey(state.Directive) && !IsInRootFile(state.Directive))
        {
            // #elif から補えるかもしれない領域になったヘッダの連なりは、前の分岐の定義を記録していない。補えないものにする。
            AbandonDefinitionRecording(state);
        }
    }

    /// <summary>
    /// 並べた分岐の中の <c>#if</c> の条件が、その分岐の条件の下で必ず成り立つか、決して成り立たないかを判定する。
    /// </summary>
    /// <param name="read">読んだ条件。</param>
    /// <returns>必ず成り立つなら <see langword="true"/>、決して成り立たないなら <see langword="false"/>。どちらでもなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>外側の並べた分岐の条件の下で値が決まる条件は、構成で変わる条件として扱わない。</b>
    /// Unreal の GeometryCollectionVertexFactory.ush は、頂点ファクトリ 2 の分岐の中で取り込まれ、
    /// <c>#if MANUAL_VERTEX_FETCH</c> の両方の分岐でマクロを書き分ける。<c>MANUAL_VERTEX_FETCH</c> は頂点ファクトリごとに定義が違うので、
    /// 条件にはほかの頂点ファクトリの値も現れるが、この分岐の中では 1 に決まっている。
    /// 以前は構成で変わる領域としてマクロの定義を理由に並べず (RegionDefinesMacros)、頂点ファクトリを値ごとの構成に展開し直していた。
    /// </para>
    /// <para>決まった分岐だけを読む (構成によらない条件と同じ)。</para>
    /// </remarks>
    private bool? DecideUnderEnclosing(SymbolCondition? read)
    {
        if (read is not { IsUnknown: false, IsAlways: false, IsNever: false } condition
            || !condition.EnumerateSymbols().Any()
            || !IsInsideKeptBranch
            || CurrentCondition is not { IsUnknown: false, IsAlways: false } enclosing)
        {
            return null;
        }

        if (!_options.SymbolConstraints.IsPossible(FixUnmergedSymbols(enclosing.And(condition.Negate()))))
        {
            return true;
        }

        return !_options.SymbolConstraints.IsPossible(FixUnmergedSymbols(enclosing.And(condition))) ? false : null;
    }

    /// <summary>
    /// 構成によらない条件の行のキーワードを、扱い済みとして数える。マクロの本体を通して参照するキーワードも含める。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <remarks>
    /// どの構成でも同じ分岐を通るので、それらのキーワードは構成ごとに展開し直さなくてよい。
    /// 本体を通して参照するキーワードを数えないと、<c>#define INTRINSICS (PIXEL_PROGRAMMABLE &amp;&amp; 0)</c> の <c>#if INTRINSICS</c> のために、
    /// <c>PIXEL_PROGRAMMABLE</c> を有効にした構成を作っていた。
    /// 値を持つシンボルは、名前を値の条件 (<c>QUALITY==1</c> など) に直して数える。名前のままでは並べる対象と一致せず、
    /// <c>#if USE_ROUGH_REFRACTION &amp;&amp; SUBSTRATE_ENABLED</c> (SUBSTRATE_ENABLED は 0) のために、値ごとの構成を作っていた (Unreal の DistortApplyScreenPS.usf)。
    /// </remarks>
    private void AddStaticLineSymbols(ImmutableArray<ShaderSyntaxToken> line)
    {
        foreach (ShaderSyntaxToken token in line)
        {
            if (token.Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            foreach (string symbol in BothBranchSymbolsOf(token.Text))
            {
                AddMergedSymbols(SymbolCondition.Symbol(symbol));
            }
        }

        foreach (string symbol in CollectSymbolsThroughMacros(line))
        {
            AddMergedSymbols(SymbolCondition.Symbol(symbol));
        }
    }

    /// <summary>
    /// その連なりの前の分岐が、どれも構成によらず外れたかを判定する。
    /// </summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <returns>外れていれば <see langword="true"/>。次の <c>#elif</c> が、実際の最初の分岐になる。</returns>
    /// <remarks>
    /// <para>
    /// <b>前の分岐がどの構成でも外れるなら、その <c>#elif</c> は <c>#if</c> と同じである。</b>
    /// 以前は、並べなかった <c>#if</c> に続く <c>#elif</c> として、条件のシンボルをすべて構成ごとに展開していた。
    /// </para>
    /// <code>
    /// #if SHADERLYN_VERTEX_FACTORY == 0      // 宣言した値 (4 と 10) に無い。どの構成でも偽
    /// …
    /// #elif SHADERLYN_VERTEX_FACTORY == 4    // ここから並べる
    /// </code>
    /// <para>
    /// Shaderlyn が Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush がこの形で、
    /// Unreal のコーパスの「並べなかった <c>#if</c> に続く <c>#elif</c>」の大半を占めていた。
    /// </para>
    /// </remarks>
    private static bool CanStartFoldingAtElif(ConditionalState state)
        => !state.HasTakenBranch && !state.IsParentSkipping && !state.SeenElse && !state.IsConfigurationDependent;

    /// <summary>連なりの前の分岐を、どの構成でも通ったかを判定する。</summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <returns>どの構成でも前の分岐を通っていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>前の分岐を構成によらず通った連なりの <c>#elif</c> は、どの構成でも通らない。</b>
    /// 並べなかった <c>#if</c> に続く <c>#elif</c> として条件のシンボルを並べず、構成ごとの木を作っていた。
    /// </para>
    /// <para>
    /// 型のマクロで複製した関数の本体がこの形になる。複製の条件が <c>_A</c> のとき、本体の <c>#if defined(_A)</c> は
    /// その複製の中では必ず成り立つ (<see cref="DecideUnderEnclosing"/>) ので、後ろの <c>#elif defined(_B)</c> には到達しない。
    /// </para>
    /// </remarks>
    private static bool FollowsStaticallyTakenBranch(ConditionalState state)
        => state is { HasTakenBranch: true, Folded: false, KeptCondition: null, IsConfigurationDependent: false, IsParentSkipping: false };

    /// <summary>
    /// 並べるかを決めた指令の連なりが、ヘッダの定義を定義の条件で記録する領域になるかを判定する (<see cref="EnterDefinitionBranch"/> と同じ判定)。
    /// </summary>
    /// <param name="directive">並べるかを決めた指令名のトークン。</param>
    /// <returns>記録する領域になるなら <see langword="true"/>。</returns>
    private bool WillRecordDefinitions(ShaderSyntaxToken directive)
        => (_conditionals.Count > 0 && _conditionals[^1].RecordsDefinitions && !ReferenceEquals(_conditionals[^1].Directive, directive))
           || (_hoistableRegionMacros.ContainsKey(directive) && !IsInRootFile(directive));

    /// <summary>
    /// 解析しているファイルの、巻き上げで補えるかもしれない領域 (<c>#define</c> しか無い領域) で、定義を経路の条件で記録できるかを判定する。
    /// </summary>
    /// <param name="line">分岐の条件式の行。</param>
    /// <param name="directive">分岐の指令名のトークン。</param>
    /// <param name="region">領域を始めた指令名のトークン (<see cref="_hoistableRegionMacros"/> の鍵)。</param>
    /// <returns>
    /// その領域か囲む領域が巻き上げで補えるかもしれない領域で、この分岐と囲む分岐の経路の条件を読めて、定義をその条件で記録するなら <see langword="true"/>。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>解析しているファイルの定義は、選んだ分岐によらず経路の条件で記録する</b> (<see cref="RecordConditionalDefinition"/>)。
    /// 経路の条件を読めれば、どの分岐の定義も正しい条件で残る。分岐を選ぶために条件でマクロの値を読んでも、その読み取りは構成ごとの展開ではない
    /// (ヘッダの領域で、定義の条件で記録する場合 (<see cref="WillRecordDefinitions"/>) と同じ)。
    /// </para>
    /// <para>
    /// Unreal の SSRTDiffuseIndirect.usf は <c>#if QUALITY == 1</c> / <c>#define CONFIG_RAY_COUNT 4</c> / … のあとに
    /// <c>#if CONFIG_RAY_COUNT == 4</c> / <c>#define TILE_PIXEL_SIZE_X 8</c> / … と書く。以前は後ろの条件で <c>CONFIG_RAY_COUNT</c> を読んだことを
    /// 補えなかった使用と数え、<c>QUALITY</c> の値ごとの木を作っていた。
    /// </para>
    /// <para>
    /// 補えるかもしれない領域の中の、入れ子の条件も同じである (SSDSpatialAccumulation.usf の <c>#if DIM_SIGNAL_PROCESSING == …</c> の中の
    /// <c>#if defined(CONFIG_OUTPUT_MODE) &amp;&amp; CONFIG_OUTPUT_MODE == OUTPUT_MODE_DRB</c>)。
    /// </para>
    /// </remarks>
    private bool RecordsDefinitionsByPath(ImmutableArray<ShaderSyntaxToken> line, ShaderSyntaxToken directive, ShaderSyntaxToken region)
        => IsInRootFile(region)
           && (_hoistableRegionMacros.ContainsKey(region) || _conditionals.Exists(state => _hoistableRegionMacros.ContainsKey(state.Directive) && IsInRootFile(state.Directive)))
           && !_conditionals.Exists(state => state.IsPathUnreadable)
           && TryReadPathCondition(line, directive) is { IsUnknown: false };

    /// <summary>
    /// <c>#elif</c> から並べるかを決めた連なりが巻き上げで補えるかもしれない領域なら、その分岐からヘッダの定義を記録し始める。
    /// </summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="directive">並べるかを決めた <c>#elif</c> の指令名のトークン。</param>
    /// <remarks>
    /// <para>
    /// <b>補えるかもしれない領域は、並べるかを決めた指令のトークンで覚える</b> (<see cref="ChooseKeptCondition(SymbolCondition?, ShaderSyntaxToken, int?)"/>)。
    /// 定義を記録するかは連なりの <c>#if</c> のトークンで決める (<see cref="EnterDefinitionBranch"/>) ので、<c>#elif</c> から決めた連なりは記録せず、
    /// 使用する文を複製できなかった。
    /// HDRP の Lit.hlsl は <c>#if defined(RENDERING_LAYERS) &amp;&amp; defined(SHADOWS_SHADOWMASK)</c> / <c>#elif defined(RENDERING_LAYERS)</c> /
    /// <c>#elif defined(SHADOWS_SHADOWMASK)</c> で <c>OUT_GBUFFER_SHADOWMASK</c> を書き分ける。<c>RENDERING_LAYERS</c> を宣言しないパスでは 3 つ目の分岐から決まり、
    /// <c>#ifdef SHADOWS_SHADOWMASK</c> の中の使用 (CallsConfigurationDependentMacro) で <c>SHADOWS_SHADOWMASK</c> を並べなかった。
    /// </para>
    /// <para>
    /// 前の分岐はどれも構成によらず外れている (<see cref="CanStartFoldingAtElif"/>) ので、その中の定義はどの構成でも有効にならない。この分岐から記録すれば足りる。
    /// 連なりの <c>#if</c> のトークンでも覚え、後ろの <c>#elif</c> と、定義の条件を読めなかったときの扱い (<see cref="AbandonDefinitionRecording"/>) を <c>#if</c> から決めた連なりと同じにする。
    /// </para>
    /// </remarks>
    private void BeginDefinitionRecordingAtElif(ConditionalState state, ShaderSyntaxToken directive)
    {
        if (state.RecordsDefinitions
            || IsInRootFile(directive)
            || !_hoistableRegionMacros.TryGetValue(directive, out ImmutableArray<string> macros)
            || !_hoistableRegions.TryGetValue(directive, out ImmutableArray<string> symbols))
        {
            return;
        }

        _hoistableRegionMacros[state.Directive] = macros;
        _hoistableRegions[state.Directive] = symbols;
        state.RecordsDefinitions = true;
        state.DefinitionRemaining = SymbolCondition.Always;
    }

    /// <summary>
    /// 前の分岐がどれも構成によらず外れた <c>#elif</c> から、<c>#if</c> と同じく分岐を並べるかを決めて始める。
    /// </summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="line">条件式の行。</param>
    /// <param name="directive">指令名のトークン。</param>
    /// <param name="read">記号として読んだ条件。</param>
    /// <remarks>
    /// 並べるかの判断・並べなかったときの記録・並べたときの範囲の始め方は、<c>#if</c> (<see cref="ProcessConditionalDirective"/> と
    /// <see cref="BeginConditional"/>) と同じにする。外側の条件の数には、この連なり自身を数えない。
    /// </remarks>
    /// <returns>
    /// 条件が構成によらない (シンボルを含まない) なら <see langword="true"/>。その <c>#elif</c> では並べ始めていないので、
    /// 成り立たなければ、次の <c>#elif</c> が実際の最初の分岐になりうる。
    /// Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush は、頂点ファクトリ 0 と 1 がどちらも解析する値に無いと、
    /// <c>#if … == 0</c> と <c>#elif … == 1</c> が続けて偽になる。以前は 2 つ目で連なりを構成で変わるものと記録し、
    /// その後ろの <c>#elif</c> を並べずに (FollowsUnmergedBranch)、頂点ファクトリを値ごとの構成に展開し直していた。
    /// </returns>
    private bool StartFoldingAtElif(
        ConditionalState state,
        ImmutableArray<ShaderSyntaxToken> line,
        ShaderSyntaxToken directive,
        SymbolCondition read)
    {
        int enclosing = _conditionals.Count - 1;

        // 並べた分岐の中で、外側の条件の下では値が決まる条件は、#if と同じく構成によらない条件として扱う (DecideUnderEnclosing)。
        // 扱わないと、#if SP == 0 (囲む条件の下では成り立たない) に続く #elif SP == 6 を構成で変わる最初の分岐として並べようとし、
        // 関数の本体を書き分ける形なので並べられず、SP を定義する条件のシンボルの値ごとの木を作った。
        bool? enclosed = DecideUnderEnclosing(read);
        bool isStatic = enclosed is not null || (!read.EnumerateSymbols().Any() && !ReferencesValueOnlyMacro(line));
        _conditionReadsMergedMacro = ReadsConfigurationDependentMergedMacro(line);
        SymbolCondition? kept = isStatic ? null : ChooseKeptCondition(read, directive, enclosing);
        _conditionReadsMergedMacro = false;

        if (isStatic)
        {
            // どの構成でも同じ分岐を通るので、その行のキーワードは構成ごとに展開し直さなくてよい。
            AddStaticLineSymbols(line);
        }
        else if (kept is null)
        {
            ImmutableArray<string>? hoistable = _hoistableRegionMacros.TryGetValue(directive, out ImmutableArray<string> macros)
                ? macros
                : null;

            DeclineBothBranchSymbolsIn(line, directive, null, enclosing, hoistable);
            NoteMergedMacroConditionUse(line.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text), directive);
        }

        // 囲む条件から値が決まった条件の展開は、その場の値で分岐を選ぶためのものではない (#if と同じ)。
        // 構成によらない値 (決して成り立たない・常に成り立つ) に読めた条件も、#if と同じく読んだ値で分岐を選び、展開した値を使用しない。
        // Unreal の TSRUpdateHistory.usf は CONFIG_SAMPLES を品質ごとに名前 1 つ (CONFIG_SAMPLES_PLUS など) で定義し、
        // #if CONFIG_SAMPLES == CONFIG_SAMPLES_1X1 / #elif CONFIG_SAMPLES == CONFIG_SAMPLES_3X3 / … と読む。どの分岐も決して成り立たないが、
        // #elif の展開で並べた分岐で定義したマクロを使用したと数え、DIM_UPDATE_QUALITY の値ごとの木を作っていた。
        bool? readValue = enclosed
            ?? (isStatic && !read.IsUnknown
                ? read.IsAlways ? true : read.IsNever ? false : null
                : null);

        _evaluatingKeptCondition = kept is not null || readValue is not null;
        _choosingRecordedBranch = kept is null && (isStatic || state.RecordsDefinitions || WillRecordDefinitions(directive) || RecordsDefinitionsByPath(line, directive, directive));
        bool taken = EvaluateCondition(line);
        _evaluatingKeptCondition = false;
        _choosingRecordedBranch = false;

        if (readValue is { } decided)
        {
            taken = decided;
        }

        if (kept is not { } first)
        {
            state.IsBranchActive = taken;
            state.HasTakenBranch = taken;
            state.IsImpossibleBranch = false;
            return isStatic;
        }

        bool impossible = !IsPossibleBranch(first, enclosing);
        state.IsImpossibleBranch = impossible;

        // 入れ子に入るときと同じく、外側の並べた分岐の範囲をここで区切る。
        if (_conditionals.Any(outer => outer.KeptCondition is not null))
        {
            CloseConditionalRange();

            foreach (ConditionalState outer in _conditionals)
            {
                outer.BranchSplit |= outer.BranchStart is not null;
            }
        }

        state.Folded = true;
        state.IsBranchActive = taken && !impossible;
        state.HasTakenBranch = state.IsBranchActive;
        state.KeptCondition = impossible ? null : first;
        state.Remaining = first.Negate();

        OpenConditionalRange();
        StartBranchRange(state);

        MergedRegion region = new(directive.Source.FilePath, directive.Span.Start);

        _mergedRegions.Add(region);
        Record(recording => recording.MergedRegions.Add(region));

        AddMergedSymbols(first);
        return false;
    }

    /// <summary>
    /// 条件式の行に <c>defined</c> を付けずに書かれた、宣言されたキーワードを、条件で参照された名前として記録する。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="recordedBefore">この行を読む前の、記録した名前の数。この行で記録済みのものは重ねない。</param>
    /// <remarks>
    /// <para>
    /// 条件を記号として読む経路 (<see cref="TryReadDefinedCondition"/>) は、並べる対象のキーワードしか記録しない。
    /// 並べ直しのために外したキーワード (<c>MergedMacroConflicts</c>) を <c>#if _BLOOM_HQ</c> の形で見ていると、どこにも記録されず、
    /// 「条件のどこにも現れない」(CF0202) と報告され、そのキーワードを有効にした構成も作られなかった。
    /// </para>
    /// <para>
    /// <c>defined(X)</c> の形は、値を解くときに記録している (<see cref="ResolveDefinedOperators"/>)。
    /// </para>
    /// </remarks>
    private void RecordBareKeywords(ImmutableArray<ShaderSyntaxToken> line, int recordedBefore)
    {
        HashSet<ShaderSyntaxToken>? recorded = null;

        for (int i = 0; i < line.Length; i++)
        {
            ShaderSyntaxToken token = line[i];

            if (token.Kind != ShaderSyntaxKind.IdentifierToken
                || !(_options.ConfigurationSymbols.Contains(token.Text)
                     || _options.DeclaredSymbols.Contains(token.Text)
                     || _options.IncludedDeclaredSymbols.Contains(token.Text))
                || IsDefinedOperand(line, i))
            {
                continue;
            }

            recorded ??= [.. _conditionalIdentifiers.Skip(recordedBefore)];

            if (recorded.Add(token))
            {
                RecordConditionalIdentifier(token);
            }
        }
    }

    /// <summary>その位置の名前が <c>defined</c> の被演算子かを判定する。</summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">名前の位置。</param>
    /// <returns><c>defined X</c> / <c>defined(X)</c> の <c>X</c> なら <see langword="true"/>。</returns>
    private static bool IsDefinedOperand(ImmutableArray<ShaderSyntaxToken> line, int index)
        => (index >= 1 && line[index - 1].TextIs("defined"))
           || (index >= 2 && line[index - 1].Kind == ShaderSyntaxKind.OpenParenToken && line[index - 2].TextIs("defined"));

    /// <summary>
    /// 両方の分岐を残す領域で、どの構成でも成り立たない <c>#elif</c> の分岐に付ける条件を返す。
    /// </summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <returns>決して成り立たない条件。残りの分岐の条件は変えない。</returns>
    private static SymbolCondition NeverBranch(ConditionalState state)
        => state.Remaining.And(SymbolCondition.Never);

    /// <summary>
    /// 両方の分岐を残す領域で、<c>#elif</c> の分岐に付ける条件を求める。
    /// </summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="line">条件式の行。</param>
    /// <param name="directive">指令名のトークン。</param>
    /// <returns>この分岐に付ける条件。</returns>
    /// <remarks>
    /// <para>
    /// <b><c>#elif</c> は「それまでの分岐がすべて外れたとき」に通る。</b>
    /// だから条件は、それまでの否定とこの分岐の条件を掛け合わせた形になる。
    /// </para>
    /// <para>
    /// <b>記号として扱えない条件は、値を解いて定数にする。</b>
    /// <c>#elif UNITY_VERSION &gt;= 202200</c> のような条件は、
    /// 単一構成での展開では真偽が決まっている。
    /// 真なら「それまでの否定」がそのまま条件になり、
    /// 偽ならこの分岐はどの構成でも通らない。
    /// </para>
    /// </remarks>
    private SymbolCondition ReadElifCondition(
        ConditionalState state,
        ImmutableArray<ShaderSyntaxToken> line,
        ShaderSyntaxToken directive)
    {
        SymbolCondition condition;

        if (TryReadDefinedCondition(line) is { } written && !written.IsUnknown)
        {
            condition = written;
        }
        else
        {
            // 記号として扱えなかった。この式の中のシンボルは、
            // ここでは 1 つの構成に絞っている。
            DeclineBothBranchSymbolsIn(line, directive, BothBranchDeclineReason.UnreadableCondition, _conditionals.Count - 1);

            condition = EvaluateCondition(line) ? SymbolCondition.Always : SymbolCondition.Never;
        }

        SymbolCondition branch = state.Remaining.And(condition);

        state.Remaining = state.Remaining.And(condition.Negate());

        return branch;
    }

    /// <summary>
    /// 両方の分岐を残す領域で、次の分岐へ移る。
    /// </summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="branch">その分岐に付ける条件。</param>
    /// <remarks>
    /// どの構成でも通らない分岐は、条件を付けずに読み飛ばす。
    /// 同時には定義されないシンボルを外側と合わせて求める分岐も、どの構成でも通らない。
    /// 通らないと分かっているコードを並べても、指せる構成が無い。
    /// </remarks>
    private void EnterFoldedBranch(ConditionalState state, SymbolCondition branch)
    {
        CloseConditionalRange();
        CloseBranchRange(state);

        if (branch.IsNever || !IsPossibleBranch(branch, _conditionals.Count - 1))
        {
            state.KeptCondition = null;
            state.IsBranchActive = false;
            state.IsImpossibleBranch = true;
        }
        else
        {
            state.KeptCondition = branch;
            state.IsImpossibleBranch = false;
            AddMergedSymbols(branch);
        }

        OpenConditionalRange();
        StartBranchRange(state);
    }

    /// <summary>並べた分岐の始まりと、その分岐に付く条件を覚える。</summary>
    /// <param name="state">分岐を始めた連なり。</param>
    private void StartBranchRange(ConditionalState state)
    {
        state.BranchStart = state.KeptCondition is not null ? _output.Count : null;

        // 巻き上げた #if の分岐はトークンで引くので、囲む条件をすべて含める。ほかの分岐は位置で引く (LocatedCondition)。
        state.BranchCondition = _options.SymbolConstraints.Apply(
            _rewrittenDirectives.Contains(state.Directive) ? CurrentCondition : LocatedCondition);
        state.BranchSplit = false;
    }

    /// <summary>
    /// 入れ子の <c>#if</c> が区切った並べた分岐について、分岐全体の範囲も記録する。
    /// </summary>
    /// <param name="state">分岐を終える連なり。</param>
    /// <remarks>
    /// <para>
    /// <b>条件の付く範囲は、入れ子の <c>#if</c> の前・中・後に分かれて記録される。</b>
    /// ノードに条件を付けるのは、そのノードがどれか 1 つの範囲の内側にあるときである。
    /// 関数の本体に <c>#if</c> を書くと、関数そのものはどの範囲の内側にも収まらず、条件が付かなかった (「常に」)。
    /// <c>#if A … #elif B</c> の分岐ごとに同じ名前の関数を書くと、それらを同時に存在すると判断し、
    /// 重複した宣言 (CF0314) と報告していた (HDRP の MotionBlurMotionVecPrep.compute)。
    /// 分岐全体の範囲を分岐の条件で足せば、分岐をまたぐノードにも条件が付く。
    /// 入れ子の中の範囲には、外側の条件を含む条件が付いているので、重ねて掛けても変わらない。
    /// </para>
    /// </remarks>
    private void CloseBranchRange(ConditionalState state)
    {
        // 単位の外へ巻き上げた #if の分岐は、どれも同じ位置から作った単位の複製である。位置ではなくトークンで条件を引く (TryRewriteEnclosingUnit)。
        // 本体の #if で区切られても、分岐全体の範囲を 1 つの複製として記録する。区切った範囲ごとに複製を分けると、関数の先頭と末尾が別の複製になる。
        if (state.BranchStart is { } rewrittenStart && _rewrittenDirectives.Contains(state.Directive) && _output.Count > rewrittenStart)
        {
            _conditionalRegions.Add(
                new ConditionalTokenRange(rewrittenStart, _output.Count - rewrittenStart, state.BranchCondition) { IsHoisted = true });
        }
        else if (state.BranchStart is { } start && state.BranchSplit && _output.Count > start)
        {
            _conditionalRegions.Add(new ConditionalTokenRange(start, _output.Count - start, state.BranchCondition));
        }

        state.BranchStart = null;
        state.BranchSplit = false;
    }

    /// <summary>
    /// その領域が、構成によって定義が変わるマクロを呼んでいるかを調べる。
    /// </summary>
    /// <param name="start">領域の開始位置。</param>
    /// <param name="end">領域の終了位置 (この位置は含まない)。</param>
    /// <param name="first">最初の分岐の中で成り立つ条件 (囲む並べた分岐の条件も含む)。不明な場合は <see langword="null"/>。</param>
    /// <returns>呼んでいれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>並べてよいのは、並べたあとも同じように展開できる場合だけである。</b>
    /// 定義を切り替えている領域を並べない (<c>SwitchesMacros</c>) のと同じ理由が、
    /// その名前を<b>使う</b>側にもある。
    /// </para>
    /// <code>
    /// // 定義は構成ごとに 1 つだけ有効になる (引数の数まで違う)
    /// #define SAMPLE_GI(staticLm, sh, normalWS) ...
    ///
    /// // 呼ぶ側を並べると、有効でない側の呼び出しも残る
    /// #if defined(_SCREEN_SPACE_IRRADIANCE)
    ///     SAMPLE_GI(_ScreenSpaceIrradiance, positionCS.xy)   // 引数 2 個
    /// #else
    ///     SAMPLE_GI(staticLightmapUV, vertexSH, normalWS)    // 引数 3 個
    /// #endif
    /// </code>
    /// <para>
    /// 並べると、有効な定義に対して引数の数が合わない呼び出しが現れ、
    /// そこから先の展開が丸ごと崩れる。実物の URP がこの形をしている。
    /// </para>
    /// <para>
    /// <b>定義をすべて条件付きで覚えているマクロは、呼んでいても並べる</b> (<see cref="IsCoveredByHoisting"/>)。
    /// 並べた分岐の中で使用する文を、分岐の条件と同時に成り立つ定義ごとに複製するので、
    /// 上の例の <c>#if</c> の側は 2 個の引数の定義だけで展開される。
    /// 複製できずに 1 通りで展開したら、そのシンボルを並べ直す (<see cref="NoteMergedMacroUse"/>)。
    /// </para>
    /// <para>
    /// <b>最初の分岐の中の使用は、その分岐の条件で定義を絞ってから、複製の上限と比較する</b> (<paramref name="first"/>)。
    /// 複製するときも同じ条件で絞るので、上限を超えるマクロでも複製できる
    /// (HDRP の LitDataIndividualLayer.hlsl の <c>#ifdef _THICKNESSMAP_IDX</c> の中の <c>SAMPLER_THICKNESSMAP_IDX</c>)。
    /// <c>#elif</c>・<c>#else</c> の側は条件で絞らない。
    /// </para>
    /// <para>
    /// <b>並べなかった領域の中だけで定義したマクロは、その領域の条件のシンボルが、この領域と囲む並べた領域の条件に現れなければ、呼んでいても並べる</b>
    /// (<see cref="IsDecidedByUnmergedRegions"/>)。
    /// </para>
    /// <para>
    /// <b>どの構成でも同じ定義になり、本体が参照するマクロもどの構成でも同じ展開になるマクロは、呼んでいても並べる</b> (<see cref="HasSameExpansionInEveryConfiguration(string)"/>)。
    /// Unreal の TemporalAA.usf は、<c>AA_MANUALLY_CLAMP_HISTORY_UV</c> を <c>TAA_PASS_CONFIG</c> のどの値の分岐でも <c>1</c> と定義する (残りの <c>#else</c> は <c>#error</c>)。
    /// 以前は構成で定義が変わるマクロと数え、それを呼ぶ <c>#if AA_BICUBIC</c> などの領域を並べず、条件が見る <c>AA_BICUBIC</c> の定義を書き分けたシンボルを並べ直していた。
    /// </para>
    /// </remarks>
    /// <param name="regionSymbols">
    /// この領域と囲む並べた領域の条件が見ているシンボル (<see cref="CollectMergingSymbols"/>)。求められなければ <see langword="null"/>。
    /// </param>
    private bool CallsConfigurationDependentMacro(int start, int end, SymbolCondition? first = null, HashSet<string>? regionSymbols = null)
    {
        if (_conditionallyDefinedMacros.Count == 0)
        {
            return false;
        }

        ImmutableArray<ShaderSyntaxToken> tokens = CurrentSource.Tokens;
        SymbolCondition? within = first;
        int depth = 0;

        // 領域の分岐の中で (入れ子の条件の外で) 先に #define した名前。その後の使用は、その定義で展開される。
        // Unreal の GpuSkinVertexFactory.ush は、頂点ファクトリ 17〜20 の分岐でそれぞれ取り込まれ、#if GPUSKIN_APEX_CLOTH の中で
        // NUM_INFLUENCES_PER_VERTEX を定義して使用する。2 度目からは 1 度目の定義 (頂点ファクトリ 17 の条件付き) を呼ぶと数え、
        // その領域を並べずに頂点ファクトリを並べ直していた。
        HashSet<string>? definedHere = null;

        // 最初の分岐が、囲む並べた分岐の条件の下でどの構成でも通らないなら、その中の名前は呼び出しではない。
        // 頂点ファクトリ 19 の分岐の中の #if GPUSKIN_APEX_CLOTH (その頂点ファクトリでは 0) の中の NUM_INFLUENCES_PER_VERTEX (布の頂点ファクトリでだけ定義される) を、以前は呼んでいると数えていた。
        bool unreachable = first is { } branch && (branch.IsNever || (!branch.IsUnknown && !_options.SymbolConstraints.IsPossible(branch)));

        for (int i = start; i < end && i < tokens.Length; i++)
        {
            // 指令の行の名前は呼び出しではない。
            // - 入れ子の条件 (#ifndef USE_APV_PROBE_OCCLUSION) は、外側を並べれば、定義がある条件として読める
            // - #define の本体 (LOAD_APV_RES_L1) は、そのマクロを展開したときに、並べ直しが必要かを判断する (NoteMergedMacroUse)
            // 数えると、条件付きで定義したマクロを条件や本体で見るだけの領域も並べず、その条件を並べ直しの原因にしていた (HDRP の ProbeVolume.hlsl)。
            if (IsDirectiveAt(tokens, i))
            {
                switch (i + 1 < tokens.Length ? tokens[i + 1].Text : null)
                {
                    case "if" or "ifdef" or "ifndef": depth++; break;
                    case "endif": depth--; break;
                    case "elif" or "else" when depth == 0: within = null; definedHere = null; unreachable = false; break;
                    case "define" when depth == 0 && i + 2 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.IdentifierToken && !tokens[i + 2].IsAtLineStart:
                        (definedHere ??= new(StringComparer.Ordinal)).Add(tokens[i + 2].Text);
                        break;
                    case "undef" when depth == 0 && i + 2 < tokens.Length && !tokens[i + 2].IsAtLineStart:
                        definedHere?.Remove(tokens[i + 2].Text);
                        break;
                    default: break;
                }

                for (i++; i + 1 < tokens.Length && !tokens[i + 1].IsAtLineStart; i++)
                {
                }

                continue;
            }

            // 単位ごとの複製で定義を差し替えているマクロは、複製の中では 1 通りに決まっている (TryHoistUnitWithDirectives)。
            // 記録の上で構成で変わらないマクロでも、並べなかった領域で選んだ定義がこの領域のシンボルで変わるなら呼んでいる (ChoiceOverlaps)。
            if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken
                && !unreachable && definedHere?.Contains(tokens[i].Text) != true
                && !IsUnitHoisting(tokens[i].Text)
                && !ExpandsSameWithinRegion(tokens[i].Text, regionSymbols, within, MaxSameExpansionDepth))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 並べようとしている領域の中で、マクロの展開が木ごとに 1 通りに決まるかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="regionSymbols">並べようとしている領域と、囲む並べた領域の条件が見ているシンボル。求められなければ <see langword="null"/>。</param>
    /// <param name="within">使用する位置で成り立つ条件 (<see cref="IsCoveredByHoisting"/>)。不明な場合は <see langword="null"/>。</param>
    /// <param name="depth">本体の参照をたどる残りの深さ。0 になった場合は、本体をたどらない。</param>
    /// <returns>1 通りに決まるか、使用する文を定義ごとに複製して補える場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 構成で定義が変わらないマクロは、並べなかった領域で選んだ定義がこの領域のシンボルで変わらない限り 1 通りである (<see cref="ChoiceOverlaps"/>)。
    /// 構成で定義が変わるマクロは、次のどれかの場合に 1 通りに決まるか、複製で補える。
    /// 並べなかった領域の中だけで定義した場合 (<see cref="IsDecidedByUnmergedRegions"/>)、
    /// どの構成でも同じ展開になる場合 (<see cref="HasSameExpansionInEveryConfiguration(string)"/>)、
    /// 定義をすべて条件付きで覚えている場合 (<see cref="IsCoveredByHoisting"/>)。
    /// </para>
    /// <para>
    /// <b>定義が 1 つのマクロは、本体が参照するマクロがどれも 1 通りに決まれば、1 通りに決まる。</b>
    /// Unreal の TSRConvolutionNetworkPass.ush は、<c>tsr_tensor_half</c> を <c>TLaneVector2D&lt;tsr_half, 1, LANE_STRIDE_X, LANE_STRIDE_Y&gt;</c> と 1 つだけ定義する。
    /// <c>LANE_STRIDE_X</c> などは、ウェーブの大きさ (<c>DIM_WAVE_SIZE</c>) の並べなかった領域の中だけで定義する。
    /// 以前は構成で定義が変わるマクロを呼ぶと数え、TSRRejectShading.usf の <c>#if CONFIG_HISTORY_RESURRECTION</c> などで型を使用する領域を並べず、
    /// <c>DIM_HISTORY_RESURRECTION</c> などを構成ごとに展開していた。
    /// </para>
    /// </remarks>
    private bool ExpandsSameWithinRegion(string name, HashSet<string>? regionSymbols, SymbolCondition? within, int depth)
    {
        if (!IsConditionallyDefined(name))
        {
            return !ChoiceOverlaps(name, regionSymbols);
        }

        if (IsDecidedByUnmergedRegions(name, regionSymbols)
            || HasSameExpansionInEveryConfiguration(name)
            || (IsCoveredByHoisting(name, within) && !ChoiceOverlaps(name, regionSymbols)))
        {
            return true;
        }

        return depth > 0
               && IsSameInEveryConfiguration(name)
               && _macros.TryGetValue(name, out MacroDefinition? definition)
               && definition.Body.All(token => token.Kind != ShaderSyntaxKind.IdentifierToken
                                               || token.Text == name
                                               || definition.Parameters.Contains(token.Text)
                                               || ExpandsSameWithinRegion(token.Text, regionSymbols, null, depth - 1));
    }

    /// <summary>
    /// マクロの展開が、どの構成でも同じになるかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <returns>どの構成でも同じ定義で (<see cref="IsSameInEveryConfiguration"/>)、本体が参照する構成で定義の変わるマクロも同じ展開になる場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// 定義が 1 つでも、本体が参照するマクロが構成で変わる場合は、展開の結果も構成で変わる
    /// (<c>#define SAMPLE_GI(x) GI_SOURCE(x)</c> と、構成ごとに書き分けた <c>GI_SOURCE</c>)。
    /// 本体が参照するマクロも、同じ規則で調べる。
    /// </remarks>
    private bool HasSameExpansionInEveryConfiguration(string name)
        => HasSameExpansionInEveryConfiguration(name, MaxSameExpansionDepth);

    /// <summary><see cref="HasSameExpansionInEveryConfiguration(string)"/> が本体の参照をたどる深さの上限。</summary>
    private const int MaxSameExpansionDepth = 8;

    /// <summary><see cref="HasSameExpansionInEveryConfiguration(string)"/> を、本体の参照をたどる深さを限って求める。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="depth">残りの深さ。0 になった場合は、同じ展開とは見なさない。</param>
    /// <returns>どの構成でも同じ展開になる場合は <see langword="true"/>。</returns>
    private bool HasSameExpansionInEveryConfiguration(string name, int depth)
        => depth > 0
           && IsSameInEveryConfiguration(name)
           && _macros.TryGetValue(name, out MacroDefinition? definition)
           && definition.Body.All(token => token.Kind != ShaderSyntaxKind.IdentifierToken
                                           || token.Text == name
                                           || definition.Parameters.Contains(token.Text)
                                           || !IsConditionallyDefined(token.Text)
                                           || HasSameExpansionInEveryConfiguration(token.Text, depth - 1));

    /// <summary>
    /// そのマクロの定義を選んだ並べなかった領域のシンボルが、並べようとしている領域の条件に現れるかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="regionSymbols">並べようとしている領域と、囲む並べた領域の条件が見ているシンボル。求められなければ <see langword="null"/>。</param>
    /// <returns>現れるか、判断できなければ <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>複製は、ヘッダの定義の記録から定義を選ぶ。記録の条件は並べた分岐の条件だけで書くので、並べなかった領域で選んだ定義は区別できない</b> (<see cref="_unmergedChoiceSymbols"/>)。
    /// </para>
    /// <para>
    /// URP の GlobalIllumination.hlsl は、<c>#if defined(DEBUG_DISPLAY)</c> の中で取り込まれ、<c>#elif defined(DYNAMICLIGHTMAP_ON)</c> などで <c>SAMPLE_GI</c> の引数の数を変える。
    /// その領域を並べないと、記録には既定の分岐の 3 個の引数の定義しか残らない。それでも複製で補えるとして、Debugging3D.hlsl の
    /// <c>#elif defined(DYNAMICLIGHTMAP_ON)</c> で 4 個の引数で呼ぶ領域を並べ、引数の個数が一致しないと報告していた (CF0002)。
    /// 以前は、別のマクロの使用で <c>DEBUG_DISPLAY</c> を並べ直していたので表に出なかった。
    /// </para>
    /// </remarks>
    private bool ChoiceOverlaps(string name, HashSet<string>? regionSymbols)
    {
        if (!_conditionallyDefinedMacros.Contains(name) || !_unmergedChoiceSymbols.TryGetValue(name, out ImmutableHashSet<string>? symbols))
        {
            return false;
        }

        return symbols is null || regionSymbols is null || symbols.Overlaps(regionSymbols);
    }

    /// <summary>
    /// そのマクロが、並べなかった領域の中だけで定義され、その領域の条件のシンボルが、並べようとしている領域の条件に現れないかを判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="regionSymbols">並べようとしている領域と、囲む並べた領域の条件が見ているシンボル。</param>
    /// <returns>現れなければ <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 並べなかった領域は、木ごとにどれか 1 つの分岐を選ぶ。その中だけで定義したマクロは、木の中では 1 通りに決まっている。
    /// 並べようとしている領域の条件にそのシンボルが現れなければ、どちらの分岐の展開も、その木の構成の定義で正しい。
    /// </para>
    /// <code>
    /// #ifdef _SPECULAR_SETUP          // 並べない (ほかの理由で)
    /// #define SAMPLE_METALLICSPECULAR(uv) SAMPLE_TEXTURE2D(_SpecGlossMap, ...)
    /// #else
    /// #define SAMPLE_METALLICSPECULAR(uv) SAMPLE_TEXTURE2D(_MetallicGlossMap, ...)
    /// #endif
    ///
    /// #ifdef _METALLICSPECGLOSSMAP    // _SPECULAR_SETUP を見ないので並べる
    ///     specGloss = SAMPLE_METALLICSPECULAR(uv);
    /// #endif
    /// </code>
    /// <para>
    /// 現れれば並べない。<c>#ifdef _SPECULAR_SETUP</c> で呼び分ける領域を並べると、選ばなかった側の呼び出しも、その木の定義で展開される。
    /// 以前は、並べなかった領域で定義したマクロを呼ぶ領域をすべて並べず、URP の LitInput.hlsl や、
    /// インスタンシングの領域で定義する <c>unity_SHBr</c> を呼ぶ領域のシンボルを、構成ごとに展開していた。
    /// </para>
    /// </remarks>
    private bool IsDecidedByUnmergedRegions(string name, HashSet<string>? regionSymbols)
        => regionSymbols is not null
           && _unmergedDefinitionSymbols.TryGetValue(name, out ImmutableHashSet<string>? symbols)
           && !symbols.Overlaps(regionSymbols);

    /// <summary>
    /// 並べようとしている領域と、囲む並べた領域の条件が見ているシンボルを集める。
    /// </summary>
    /// <param name="directive">領域の指令名のトークン。</param>
    /// <param name="condition">最初の分岐の条件。</param>
    /// <param name="start">領域の開始位置 (最初の分岐の先頭)。</param>
    /// <param name="end">領域の終了位置 (この位置は含まない)。</param>
    /// <returns>シンボルの名前。どのキーワードで変わるのか分からない条件があれば <see langword="null"/>。</returns>
    /// <remarks>
    /// 最初の分岐の条件のほかに、この領域の <c>#elif</c> の条件も読む (読む前に並べるかを決めるため)。
    /// 入れ子の <c>#if</c> は、その領域を並べるかを決めるときに読む。そのときは、この領域が囲む並べた領域になる。
    /// </remarks>
    private HashSet<string>? CollectMergingSymbols(ShaderSyntaxToken directive, SymbolCondition condition, int start, int end)
    {
        HashSet<string> symbols = new(StringComparer.Ordinal);

        foreach (string symbol in condition.EnumerateSymbols())
        {
            symbols.Add(SymbolName(symbol));
        }

        foreach (ConditionalState state in _conditionals)
        {
            if (state.RegionDependsOnMacros)
            {
                return null;
            }

            foreach (string symbol in state.RegionSymbols)
            {
                symbols.Add(SymbolName(symbol));
            }
        }

        ImmutableArray<ShaderSyntaxToken> tokens = CurrentSource.Tokens;
        ConditionalState scratch = new(directive);
        int depth = 0;

        for (int i = start; i < end && i < tokens.Length; i++)
        {
            if (!IsDirectiveAt(tokens, i) || i + 1 >= tokens.Length)
            {
                continue;
            }

            switch (tokens[i + 1].Text)
            {
                case "if" or "ifdef" or "ifndef":
                    depth++;
                    break;
                case "endif":
                    depth--;
                    break;
                case "elif" when depth == 0:
                    List<string> names = [];

                    for (int j = i + 2; j < tokens.Length && !tokens[j].IsAtLineStart; j++)
                    {
                        if (tokens[j].Kind == ShaderSyntaxKind.IdentifierToken)
                        {
                            names.Add(tokens[j].Text);
                        }
                    }

                    NoteRegionDependencies(scratch, names, readsValues: true);
                    break;
                default:
                    break;
            }
        }

        if (scratch.RegionDependsOnMacros)
        {
            return null;
        }

        foreach (string symbol in scratch.RegionSymbols)
        {
            symbols.Add(SymbolName(symbol));
        }

        return symbols;
    }

    /// <summary>その位置が、指令の行の始まり (行頭の <c>#</c>) かを判定する。</summary>
    /// <param name="tokens">トークン列。</param>
    /// <param name="index">位置。</param>
    /// <returns>指令の <c>#</c> なら <see langword="true"/>。</returns>
    private static bool IsDirectiveAt(ImmutableArray<ShaderSyntaxToken> tokens, int index)
        => tokens[index].Kind == ShaderSyntaxKind.HashToken && tokens[index].IsAtLineStart;

    /// <summary>
    /// その条件式に出てくるシンボルを「残せなかった」と記録する。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="directive">指令名のトークン。</param>
    /// <param name="reason">
    /// 残せなかった理由。並べる判断のほうで理由を記録済みなら <see langword="null"/> (二重に数えない)。
    /// </param>
    /// <param name="outer">
    /// 外側の条件の数。<c>#elif</c> では、その連なり自身を数えない。
    /// </param>
    /// <param name="hoistableMacros">
    /// <c>#define</c> しか無い領域の <c>#elif</c> で、その領域が定義するマクロ。
    /// 使う文がすべて巻き上げで補えたら、シンボルを並べ直す。
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>まとめなかった条件のシンボルは、まだ構成ごとの展開が要る。</b>
    /// <c>#if</c> の式や、記号として扱えなかった <c>#elif</c> の式は、
    /// 1 つの構成に絞っている。その式が守っている <c>#include</c> の中身は、
    /// 既定の構成では丸ごと見えていない。
    /// </para>
    /// <para>
    /// ここを落とすと、別の場所で同じシンボルをまとめられていた場合に
    /// 「もうバリアントは要らない」と判断され、見えていない宣言を
    /// 「どこにも宣言されていない」と報告することになる。
    /// 実物では <c>#if defined(HDR_COLORSPACE_CONVERSION)</c> で守られた取り込みが
    /// ちょうどこの形をしていた。
    /// </para>
    /// </remarks>
    private void DeclineBothBranchSymbolsIn(
        ImmutableArray<ShaderSyntaxToken> line,
        ShaderSyntaxToken directive,
        BothBranchDeclineReason? reason,
        int outer,
        ImmutableArray<string>? hoistableMacros = null)
    {
        // 構成によらない条件のために読み飛ばしている分岐は、どの構成でも読まれない。
        if (_options.BothBranchSymbols.IsEmpty || IsInStaticSkippedBranch(outer))
        {
            return;
        }

        foreach (ShaderSyntaxToken token in line)
        {
            if (token.Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            foreach (string symbol in BothBranchSymbolsOf(token.Text))
            {
                AddDeclinedSymbol(symbol, reason, directive, hoistableMacros);
            }
        }

        // 行にキーワードが書かれていなくても、マクロの本体を通してキーワードを見ていることがある。
        // #define VELOCITY_REJECTION defined(ENABLE_MV_REJECTION) を #if VELOCITY_REJECTION で見る形である。
        // 並べられなかったのなら、理由によらず、そのキーワードも並べられなかったと数える。読めなかった場合に限ると、
        // 並べなかった #if に続く #elif BARYCENTRIC_MODE_EXPORT (本体が NANITE_PIXEL_PROGRAMMABLE を参照する) のキーワードの構成を作らず、
        // その分岐はどの木にも載らなかった (Unreal の NaniteRasterizer.usf)。
        // #define しか無い領域なら、行に書かれたキーワードと同じく、使う文がすべて複製できたかで決める。
        // 補えない理由として記録すると、#if HAS_REFRACTION (本体が _REFRACTION_PLANE などを参照する) の中で REFRACTION_MODEL を書き分ける形
        // (HDRP の Lit.hlsl と同じ形) が、解析しているファイルに書いた場合も、使う文をすべて複製できても、キーワードごとに展開し直しになっていた。
        foreach (string symbol in CollectSymbolsThroughMacros(line))
        {
            AddDeclinedSymbol(symbol, reason, directive, hoistableMacros);
        }
    }

    /// <summary>行のマクロの本体を辿って、そこに現れるキーワードを集める。</summary>
    /// <param name="line">条件式の行。</param>
    /// <returns>本体に現れたキーワード。行に直接書かれたものは含まない。</returns>
    /// <remarks>辿るのは構成によって定義が変わるマクロだけで、深さは 8 段までとする。</remarks>
    private HashSet<string> CollectSymbolsThroughMacros(ImmutableArray<ShaderSyntaxToken> line)
    {
        HashSet<string> found = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        Stack<(string Name, int Depth)> pending = new();

        foreach (ShaderSyntaxToken token in line)
        {
            if (token.Kind == ShaderSyntaxKind.IdentifierToken && IsConditionallyDefined(token.Text))
            {
                pending.Push((token.Text, 0));
            }
        }

        while (pending.Count > 0)
        {
            (string name, int depth) = pending.Pop();

            if (depth > 8 || !visited.Add(name) || !_macros.TryGetValue(name, out MacroDefinition? macro))
            {
                continue;
            }

            foreach (ShaderSyntaxToken token in macro.Body)
            {
                if (token.Kind != ShaderSyntaxKind.IdentifierToken)
                {
                    continue;
                }

                if (BothBranchSymbolsOf(token.Text) is { Count: > 0 } symbols)
                {
                    found.UnionWith(symbols);
                }
                else if (IsConditionallyDefined(token.Text))
                {
                    pending.Push((token.Text, depth + 1));
                }
            }
        }

        return found;
    }

    /// <summary>条件に書かれた名前が表す、並べる対象のシンボルを求める。</summary>
    /// <param name="name">条件に書かれた名前。</param>
    /// <returns>
    /// 並べる対象のキーワードならその名前。値を持つシンボルの名前なら、並べる対象の値の条件 (<c>OFFSET==0</c> など)。どちらでもなければ空。
    /// </returns>
    /// <remarks>
    /// <b>値を持つシンボルは、条件には名前で書かれ、並べる対象は値の条件である。</b>
    /// 名前で照らすと、読めない条件 (<c>#if (OFFSET == 0) * 1</c>) で並べられなかったことが記録に残らず、
    /// ほかの値の構成も作られなかった。その連なりのほかの値の側はどの木にも載らず、
    /// そこにある宣言を使う文を「宣言されていない」(CF0310) と報告していた。
    /// </remarks>
    private List<string> BothBranchSymbolsOf(string name)
    {
        if (_options.BothBranchSymbols.Contains(name))
        {
            return [name];
        }

        return _options.ValueSymbols.TryGetValue(name, out ImmutableArray<int> values)
            ? [.. values.Select(value => VariantValues.Atom(name, value)).Where(_options.BothBranchSymbols.Contains)]
            : [];
    }

    /// <summary>
    /// 条件式を出現条件へ変換する。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <returns>変換した条件。変換できない形であれば <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b><c>defined()</c> だけでできた式は、そのまま条件として書ける。</b>
    /// <c>defined(A) || defined(B)</c> は <c>A ∨ B</c> であり、
    /// 出現条件は積和形なので、この形は素直に載る (<see cref="SymbolCondition"/>)。
    /// <c>#if defined(X)</c> が <c>#ifdef X</c> と同じ形であることも、この道で扱える。
    /// </para>
    /// <para>
    /// <b>シンボルでない名前は、その場で値を解いて定数にする。</b>
    /// 単一構成での展開では、それが定義されているかは決まっている。
    /// <c>defined(SHADER_API_D3D11) &amp;&amp; defined(_NORMALMAP)</c> は、
    /// 前半を解いたうえで <c>_NORMALMAP</c> だけを記号として残せる。
    /// </para>
    /// <para>
    /// 比較や算術が混ざる式は変換しない。値を解く側へ倒す。
    /// </para>
    /// </remarks>
    private SymbolCondition? TryReadDefinedCondition(ImmutableArray<ShaderSyntaxToken> line)
        => TryReadCondition(
            line,
            new ConditionReading(_options.BothBranchSymbols, Record: true, UseMacroConditions: true));

    /// <summary>
    /// 条件式を、宣言されたシンボルの条件として読む。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="directive">指令名のトークン。</param>
    /// <returns>
    /// 読んだ条件。読まない場合は <see langword="null"/>。読もうとして読めない形なら <see cref="SymbolCondition.Unknown"/>。
    /// </returns>
    /// <remarks>
    /// <para>
    /// 並べるかどうかの判断 (<see cref="TryReadDefinedCondition"/>) とは読むシンボルが違う。
    /// こちらは組の記録に使う (<see cref="PreprocessorOptions.DeclaredSymbols"/>)。
    /// </para>
    /// <para>
    /// 名前は記録しない。同じ行を並べる判断のほうでも読んでいるので、二重に数えることになる。
    /// </para>
    /// <para>
    /// <b>取り込んだファイルの条件も読む。</b>
    /// ヘッダの分岐が切り替えるのは、解析しているファイルから見える宣言である。
    /// 並べられなかった分岐を構成として作れるよう、条件を記号のまま持っておく。
    /// ただし読むのは、そのヘッダ自身が宣言したシンボルだけである
    /// (<see cref="PreprocessorOptions.IncludedDeclaredSymbols"/>)。
    /// マクロの中から来た指令は読まない。位置がどの分岐のものか決まらない。
    /// </para>
    /// </remarks>
    private SymbolCondition? TryReadPathCondition(ImmutableArray<ShaderSyntaxToken> line, ShaderSyntaxToken directive)
    {
        if (_options.DeclaredSymbols.IsEmpty || directive.IsFromMacroExpansion)
        {
            return null;
        }

        ImmutableHashSet<string> symbols = IsInRootFile(directive)
            ? _options.DeclaredSymbols
            : _options.IncludedDeclaredSymbols;

        return symbols.IsEmpty
            ? null
            : TryReadCondition(line, new ConditionReading(symbols, Record: false, UseMacroConditions: true)) ?? SymbolCondition.Unknown;
    }

    /// <summary>条件式を読む。</summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>読んだ条件。読めない形であれば <see langword="null"/>。</returns>
    private SymbolCondition? TryReadCondition(ImmutableArray<ShaderSyntaxToken> line, ConditionReading reading)
    {
        int index = 0;

        SymbolCondition? condition = ReadOrExpression(line, ref index, reading);

        return condition is not null && index == line.Length ? condition : ReadByEnumeratingDefinitions(line, reading);
    }

    /// <summary>条件式の読み方。</summary>
    /// <param name="Symbols">記号として残す名前。ほかの名前は、その場で値を解いて定数にする。</param>
    /// <param name="Record">読んだ名前を、条件で参照された名前として記録するかどうか。</param>
    /// <param name="UseMacroConditions">
    /// シンボルでない名前を、条件付きで覚えたマクロの定義の条件として読むかどうか。
    /// </param>
    private readonly record struct ConditionReading(
        ImmutableHashSet<string> Symbols,
        bool Record,
        bool UseMacroConditions = false);

    /// <summary><c>||</c> で連なる条件を読む。</summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>読み取った条件。読めない形であれば <see langword="null"/>。</returns>
    private SymbolCondition? ReadOrExpression(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (ReadAndExpression(line, ref index, reading) is not { } left)
        {
            return null;
        }

        while (index < line.Length && line[index].Kind == ShaderSyntaxKind.BarBarToken)
        {
            index++;

            if (ReadAndExpression(line, ref index, reading) is not { } right)
            {
                return null;
            }

            left = left.Or(right);
        }

        return left;
    }

    /// <summary><c>&amp;&amp;</c> で連なる条件を読む。</summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>読み取った条件。読めない形であれば <see langword="null"/>。</returns>
    private SymbolCondition? ReadAndExpression(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (ReadBitwiseOrExpression(line, ref index, reading) is not { } left)
        {
            return null;
        }

        while (index < line.Length && line[index].Kind == ShaderSyntaxKind.AmpersandAmpersandToken)
        {
            index++;

            if (ReadBitwiseOrExpression(line, ref index, reading) is not { } right)
            {
                return null;
            }

            left = left.And(right);
        }

        return left;
    }

    /// <summary><c>|</c> で連なる条件を読む。</summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>読み取った条件。読めない形であれば <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b><c>#if (_A | _B)</c> は <c>#if _A || _B</c> と同じ意味になる。</b>
    /// ビットごとの論理和が 0 でないのは、どちらかの項が 0 でないときだけである。
    /// 項の値が 0 と 1 に限らなくても成り立つ。
    /// </para>
    /// <para>
    /// <c>&amp;</c> は読まない。<c>2 &amp; 1</c> は 0 なので、「どちらも 0 でない」とは一致しない。
    /// </para>
    /// </remarks>
    private SymbolCondition? ReadBitwiseOrExpression(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (ReadUnaryExpression(line, ref index, reading) is not { } left)
        {
            return null;
        }

        while (index < line.Length && line[index].Kind == ShaderSyntaxKind.BarToken)
        {
            index++;

            if (ReadUnaryExpression(line, ref index, reading) is not { } right)
            {
                return null;
            }

            left = left.Or(right);
        }

        return left;
    }

    /// <summary>否定・括弧・<c>defined()</c>・シンボル名そのものを読む。</summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>読み取った条件。読めない形であれば <see langword="null"/>。</returns>
    private SymbolCondition? ReadUnaryExpression(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (index >= line.Length)
        {
            return null;
        }

        if (line[index].Kind == ShaderSyntaxKind.ExclamationToken)
        {
            index++;
            return ReadUnaryExpression(line, ref index, reading)?.Negate();
        }

        if (line[index].Kind == ShaderSyntaxKind.OpenParenToken)
        {
            index++;

            if (ReadOrExpression(line, ref index, reading) is not { } inner
                || index >= line.Length
                || line[index].Kind != ShaderSyntaxKind.CloseParenToken)
            {
                return null;
            }

            index++;
            return inner;
        }

        return ReadDefinedAtom(line, ref index, reading)
               ?? ReadValueAtom(line, ref index, reading)
               ?? ReadSymbolAtom(line, ref index, reading)
               ?? ReadMacroValueAtom(line, ref index, reading)
               ?? ReadMacroBodyCondition(line, ref index, reading)
               ?? ReadConstantOperand(line, ref index);
    }

    /// <summary>
    /// マクロが、どの構成でも同じ本体で定義されているかを、記録した定義の条件そのもので判定する。
    /// </summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="current">今のマクロ表の定義。</param>
    /// <returns>
    /// 今いる並べた分岐の条件の下で、記録した定義の条件を合わせると「常に」になり、どの定義も同じ本体の場合は <see langword="true"/>。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>今いる並べた分岐の条件 (<see cref="CurrentCondition"/>) と同時に成り立たない定義は見ない。</b>
    /// Unreal の頂点ファクトリの分岐 (<c>#if SHADERLYN_VERTEX_FACTORY == 2</c>) の中で取り込んだ LocalVertexFactoryCommon.ush は、
    /// <c>NEEDS_PER_INSTANCE_PARAMS</c> をその分岐の条件の下で定義し、同じ分岐の中の <c>#if NEEDS_PER_INSTANCE_PARAMS</c> で使用する。
    /// 以前はすべての構成を覆うかで判定したので本体を条件として解析せず、その場の値で分岐を選び、頂点ファクトリを並べ直していた。
    /// </para>
    /// <para>
    /// <b>並べずに展開しているキーワードを、この構成の値に置き換えずに判定する</b> (<see cref="FixUnmergedSymbols"/> を通さない)。
    /// 置き換えると、キーワードごとに書き分けたマクロ (<c>#ifdef LOW</c> の中と外の <c>REJECTION</c>) も、この構成では 1 つの定義になる。
    /// その本体で条件を解析すると、既定の構成の木ではその領域を並べず、ほかの構成の木もその領域を並べない (既定の木が並べた領域だけを並べる) ので、
    /// 本体が別の構成の分岐はどの木にも載らなかった。
    /// </para>
    /// <para>
    /// <b>どの記録にも存在しない名前は、今の定義を書いた位置で判定する</b> (<see cref="MacroDefinition.IsDefinedOutsideBranches"/>)。
    /// 利用者のファイルでないヘッダが並べた分岐の外で定義した名前は、記録しない (ヘッダの数千のマクロを抱えないため)。
    /// Unreal の Material.ush (生成物) は <c>HAS_INSTANCE_LOCAL_TO_WORLD_PS</c> を、頂点ファクトリで値の変わる <c>USE_INSTANCE_CULLING</c> などを参照する本体で無条件に定義し、
    /// <c>#if HAS_INSTANCE_LOCAL_TO_WORLD_PS</c> と使用する。以前は記録が存在しないので本体を条件として解析せず、その場の値で分岐を選び、
    /// 頂点ファクトリを並べ直していた。
    /// 並べなかった領域で選んだ定義 (<see cref="_unmergedChoiceSymbols"/>) は、別の構成では本体が変わるので除く。
    /// </para>
    /// </remarks>
    private bool IsDefinedSameInEveryConfiguration(string name, MacroDefinition current)
    {
        SymbolCondition enclosing = CurrentCondition;
        SymbolCondition covered = SymbolCondition.Never;
        bool any = false;

        if (_conditionalMacros.TryGetValue(name, out List<ConditionalMacro>? root))
        {
            foreach (ConditionalMacro definition in root)
            {
                any = true;

                if (IsOutside(definition.Condition))
                {
                    continue;
                }

                if (definition.Condition.IsUnknown || !IsSameDefinition(name, definition.Definition, current))
                {
                    return false;
                }

                covered = covered.Or(definition.Condition);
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

                if (IsOutside(definition.Condition))
                {
                    continue;
                }

                if (definition.Condition.IsUnknown || !IsSameDefinition(name, definition.Definition, current))
                {
                    return false;
                }

                covered = covered.Or(definition.Condition);
            }
        }

        // 記録が存在しないのは、利用者のファイルでないヘッダが、並べた分岐の外で定義した名前である。
        // 構成によって結果が変わる条件の外の #define で定義し、並べなかった領域で選んだ定義でもなければ、どの構成でも同じ本体である。
        if (!any)
        {
            return current.IsDefinedOutsideBranches
                   && !(_conditionallyDefinedMacros.Contains(name) && _unmergedChoiceSymbols.ContainsKey(name));
        }

        return covered.IsAlways || !_options.SymbolConstraints.IsPossible(_options.SymbolConstraints.Apply(enclosing.And(covered.Negate())));

        // 今いる並べた分岐の条件と同時に成り立たない定義は、ここでは有効でない。
        bool IsOutside(SymbolCondition condition)
            => !enclosing.IsAlways && !condition.IsUnknown && !_options.SymbolConstraints.IsPossible(enclosing.And(condition));
    }

    /// <summary>本体に、名前が続かない <c>defined</c> があるかを判定する。</summary>
    /// <param name="body">マクロの本体。</param>
    /// <returns>ある場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <c>#define DEF defined</c> のような本体は、条件の行の続き (<c>#if DEF MAC</c> の <c>MAC</c>) と合わせて初めて意味を持つ。
    /// 本体だけを条件として解析すると、<c>defined</c> の後に名前が存在しないとして CF0002 を報告してしまう。
    /// </remarks>
    private static bool HasDefinedWithoutOperand(ImmutableArray<ShaderSyntaxToken> body)
    {
        for (int i = 0; i < body.Length; i++)
        {
            if (body[i].Kind == ShaderSyntaxKind.IdentifierToken
                && body[i].Text == "defined"
                && (i + 1 >= body.Length
                    || body[i + 1].Kind is not (ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.IdentifierToken)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>条件の中で本体を条件として解析しているマクロの深さの上限。</summary>
    private const int MaxConditionMacroDepth = 8;

    /// <summary>条件の中で本体を条件として解析しているマクロの深さ。</summary>
    private int _conditionMacroDepth;

    /// <summary>
    /// 本体に条件を書いたマクロ (<c>#define ENABLED (defined(_A) || defined(_B))</c>) を、本体の条件として解析する。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>本体の条件。この形でなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>条件の中のマクロは展開してから評価する。展開から出てきた <c>defined</c> も評価する</b> (fxc・DXC と同じ)。
    /// HDRP の LayeredLitData.hlsl は <c>LAYERS_HEIGHTMAP_ENABLE</c> の本体に、層のキーワードの <c>defined</c> と <c>_LAYER_COUNT &gt; 2</c> を書き、
    /// <c>#if LAYERS_HEIGHTMAP_ENABLE</c> と使用する。以前は条件を解析できないとして並べなかった。
    /// </para>
    /// <para>
    /// 対象は、どの構成でも同じ本体で定義されているオブジェクト形式のマクロに限る。本体がキーワードを参照していてもよい (それを条件として解析する)。
    /// 条件付きで書き分けたマクロは、定義ごとに値を読み取る (<see cref="ReadMacroValueAtom"/>)。
    /// 比較の左辺 (<c>LEVEL &gt; 2</c>) は値として解析するので、ここでは扱わない。
    /// </para>
    /// </remarks>
    private SymbolCondition? ReadMacroBodyCondition(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (index >= line.Length
            || line[index].Kind != ShaderSyntaxKind.IdentifierToken
            || _conditionMacroDepth >= MaxConditionMacroDepth
            || reading.Symbols.Contains(line[index].Text)
            || _options.ValueSymbols.ContainsKey(line[index].Text)
            || !_macros.TryGetValue(line[index].Text, out MacroDefinition? macro)
            || macro.IsFunctionLike
            || !macro.Body.Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken)
            || HasDefinedWithoutOperand(macro.Body)
            || (index + 1 < line.Length && ComparisonOf(line[index + 1].Kind) is not null)

            // 定義の条件を調べるのは重い (宣言の制約で条件を調べる)。安い判定を先に行う。
            || !IsDefinedSameInEveryConfiguration(line[index].Text, macro))
        {
            return null;
        }

        SymbolCondition? condition;
        _conditionMacroDepth++;

        try
        {
            condition = TryReadCondition(macro.Body, reading);
        }
        finally
        {
            _conditionMacroDepth--;
        }

        if (condition is null)
        {
            return null;
        }

        index++;
        return condition;
    }

    /// <summary>
    /// 条件付きで書き分けたマクロの値 (<c>USE_CLUSTER_LIGHT_LOOP</c>) か、その比較 (<c>QUALITY_LEVEL == 2</c>) を読む。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>値が 0 でない (比較が成り立つ) 定義の条件の和。この形でなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <code>
    /// #if defined(_CLUSTER_LIGHT_LOOP)
    /// #define USE_CLUSTER_LIGHT_LOOP 1
    /// #else
    /// #define USE_CLUSTER_LIGHT_LOOP 0
    /// #endif
    /// #if USE_CLUSTER_LIGHT_LOOP      // _CLUSTER_LIGHT_LOOP のとき
    /// </code>
    /// <b>定義ごとに値を評価し、成り立つ定義の条件の和にする。</b> 定義が存在しない構成では値は 0 である (定義されていない名前と同じ)。
    /// 以前は「定義されているか」でしか読めず、両方の分岐で定義したこの形はどの構成でも「定義されている」になった。
    /// その場の値で分岐を選び、並べた分岐で定義したマクロを条件で使用したとして、そのシンボルを並べ直していた (URP の <c>RealtimeLights.hlsl</c>)。
    /// </para>
    /// <para>
    /// 定義ごとに複製できるマクロ (<see cref="GetHoistableDefinitions"/>) で、どの定義もオブジェクト形式に限る。
    /// 本体が構成によって変わる名前を含む定義は、本体を条件として解析する (<see cref="ReadDefinitionBodyCondition"/>。比較の左辺では解析しない)。
    /// 条件として解析できない定義か、整数に評価できない定義があれば読まない。
    /// </para>
    /// </remarks>
    private SymbolCondition? ReadMacroValueAtom(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (!reading.UseMacroConditions
            || index >= line.Length
            || line[index].Kind != ShaderSyntaxKind.IdentifierToken
            || GetHoistableDefinitions(line[index].Text, checkCallForm: false, anyCount: true, inCondition: true) is not { } definitions
            || definitions.Any(d => d.Definition is { IsFunctionLike: true }))
        {
            return null;
        }

        int position = index + 1;
        Func<int, bool> holds = value => value != 0;
        bool compares = false;

        if (position + 1 < line.Length
            && ComparisonOf(line[position].Kind) is { } compare
            && TryReadIntegerOperand(line[position + 1], out int operand))
        {
            holds = value => compare(value, operand);
            compares = true;
            position += 2;
        }

        SymbolCondition condition = SymbolCondition.Never;

        // どの定義でも成り立つなら「常に」にする。定義の条件の和はどの構成も覆う (GetHoistableDefinitions) が、論理和の形のままでは「常に」と判定できない。
        bool everyHolds = true;

        foreach ((SymbolCondition when, MacroDefinition? definition) in definitions)
        {
            int value = 0;

            // 本体が名前を参照する定義は、まず本体を条件として解析する。名前の値をマクロ表の定義で展開すると、
            // 並べた分岐の中では既定の構成の定義で展開することになる (その分岐の構成の定義とは限らない)。
            // Unreal の頂点ファクトリ 5 の分岐の中の NEEDS_PER_INSTANCE_PARAMS の本体は USE_INSTANCE_CULLING を参照する。
            // その分岐の中では値が 1 に決まるので構成で変わる名前とは判定しないが、マクロ表には既定の構成の 0 が入っている。
            if (definition is not null
                && !compares
                && definition.Body.Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken)
                && ReadDefinitionBodyCondition(definition, reading) is { } read)
            {
                everyHolds = false;
                condition = condition.Or(when.And(read));
                continue;
            }

            // 本体がキーワードを参照する定義は、本体を条件として解析する。
            if (definition is not null && BodyReferencesConfigurationDependentName(definition))
            {
                if (compares || ReadDefinitionBodyCondition(definition, reading) is not { } body)
                {
                    return null;
                }

                everyHolds = false;
                condition = condition.Or(when.And(body));
                continue;
            }

            if (definition is not null
                && (!TryEvaluateInteger(definition.Body, out value, out bool exact)
                    || (compares && !exact)))
            {
                return null;
            }

            if (holds(value))
            {
                condition = condition.Or(when);
            }
            else
            {
                everyHolds = false;
            }
        }

        if (reading.Record)
        {
            RecordConditionalIdentifier(line[index]);
        }

        index = position;
        return everyHolds ? SymbolCondition.Always : condition;
    }

    /// <summary>書き分けたマクロの 1 つの定義の本体を、条件として解析する。</summary>
    /// <param name="definition">定義。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>本体の条件。条件として解析できなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// HDRP の TemporalAntiAliasing.shader は、品質のキーワードごとに
    /// <c>#define VELOCITY_REJECTION (defined(ENABLE_MV_REJECTION) &amp;&amp; 0)</c> と <c>#define VELOCITY_REJECTION defined(ENABLE_MV_REJECTION)</c> を書き分け、
    /// <c>#if VELOCITY_REJECTION</c> で使用する。定義の条件と本体の条件の積を合わせると、分岐が通る構成 (高品質かつ <c>ENABLE_MV_REJECTION</c>) が決まる。
    /// 以前は条件を解析できないとして並べず、品質と <c>ENABLE_MV_REJECTION</c> を別々の構成で展開したので、両方が有効な分岐はどの木にも載らなかった。
    /// </remarks>
    private SymbolCondition? ReadDefinitionBodyCondition(MacroDefinition definition, ConditionReading reading)
    {
        if (definition.IsFunctionLike || _conditionMacroDepth >= MaxConditionMacroDepth || HasDefinedWithoutOperand(definition.Body))
        {
            return null;
        }

        _conditionMacroDepth++;

        try
        {
            return TryReadCondition(definition.Body, reading) is { IsUnknown: false } condition ? condition : null;
        }
        finally
        {
            _conditionMacroDepth--;
        }
    }

    /// <summary>条件を列挙して読むときの、評価する組み合わせの数の上限。</summary>
    private const int MaxEnumeratedCombinations = 256;

    /// <summary>
    /// 式の形では読めない条件を、書き分けたマクロの定義の選び方と、関わるキーワードと値を持つシンボルの値を列挙して読む。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>条件。この方法で読めなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>式の形では読めない条件も、関わる定義と値を決めれば評価できる。</b>
    /// HDRP の MaterialGBufferMacros.hlsl は、<c>RENDERING_LAYERS</c> と <c>SHADOWS_SHADOWMASK</c> で値 (0 か 1) を書き分けたマクロの和で
    /// <c>GBUFFERMATERIAL_COUNT</c> を定義し、<c>#if GBUFFERMATERIAL_COUNT == 4</c> で <c>OUTPUT_GBUFFER</c> などの定義を選ぶ。
    /// Lit.hlsl は <c>#if GBUFFERMATERIAL_COUNT &gt; 4</c> で関数の仮引数を加える。以前は条件を読めず、既定の構成の値で分岐を選び、
    /// 書き分けたマクロをどれか 1 つの構成の値で展開したとして、2 つのキーワードを構成ごとに展開していた。
    /// </para>
    /// <para>
    /// <b>値を持つシンボルも、宣言された値を 1 つずつ選んで列挙する。</b>
    /// Unreal の SSDSpatialAccumulation.usf は <c>#define CONFIG_SIGNAL_PROCESSING DIM_SIGNAL_PROCESSING</c> と書き、取り込む SSDCommon.ush などは
    /// <c>#if CONFIG_SIGNAL_PROCESSING == SIGNAL_PROCESSING_REFLECTIONS</c> と比べる。<c>SIGNAL_ARRAY_SIZE</c> は信号の種類と段階ごとに
    /// <c>CONFIG_SIGNAL_BATCH_SIZE</c> などで書き分け、<c>#if SIGNAL_ARRAY_SIZE &gt;= 2</c> と比べる。以前は条件を読めず、構成ごとに展開していた。
    /// </para>
    /// <para>
    /// 行から (マクロの本体を通して) 参照する名前を集める。書き分けたマクロは、記録した定義 (<see cref="GetHoistableDefinitions"/>) の選び方で場合を分ける。
    /// 同時に成り立たない定義の組は除く。行や本体が直接参照するキーワードと値を持つシンボルは、値を列挙する。
    /// 場合と値ごとに、それらをマクロ表に一時的に入れて行を評価し、「定義の条件 ∧ 値の条件」のうち成り立つものの和にする。
    /// 定義の条件にだけ現れるキーワードは列挙しない (定義の選び方で決まる)。
    /// </para>
    /// <para>
    /// キーワードも値を持つシンボルも書き分けたマクロも参照しない行は、この方法で読まない。記録が無い構成で変わる名前、一部の値だけを並べる値を持つシンボル、
    /// 関数形式の書き分けたマクロ、組み合わせが多すぎる行も読まない。
    /// マクロの本体を条件として解析している途中 (<see cref="_conditionMacroDepth"/>) では列挙しない。
    /// </para>
    /// </remarks>
    private SymbolCondition? ReadByEnumeratingDefinitions(ImmutableArray<ShaderSyntaxToken> line, ConditionReading reading)
    {
        if (!reading.UseMacroConditions || _conditionMacroDepth > 0 || line.IsEmpty)
        {
            return null;
        }

        Dictionary<string, List<(SymbolCondition Condition, MacroDefinition? Definition)>> written = new(StringComparer.Ordinal);
        Dictionary<string, EnumeratedAxis> axes = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);

        if (!Collect(line, depth: 0) || (axes.Count == 0 && written.Count == 0))
        {
            return null;
        }

        // 書き分けたマクロの定義の選び方。同時に成り立たない組は作らない。
        string[] names = [.. written.Keys];
        List<(SymbolCondition Condition, MacroDefinition?[] Chosen)> cases = [(SymbolCondition.Always, [])];

        foreach (string name in names)
        {
            List<(SymbolCondition Condition, MacroDefinition?[] Chosen)> next = [];

            foreach ((SymbolCondition condition, MacroDefinition?[] chosen) in cases)
            {
                foreach ((SymbolCondition when, MacroDefinition? definition) in written[name])
                {
                    SymbolCondition both = _options.SymbolConstraints.Apply(condition.And(when));

                    if (!both.IsNever && _options.SymbolConstraints.IsPossible(both))
                    {
                        next.Add((both, [.. chosen, definition]));
                    }
                }
            }

            if (next.Count > MaxEnumeratedCombinations)
            {
                return null;
            }

            cases = next;
        }

        EnumeratedAxis[] ordered = [.. axes.Values.OrderBy(a => a.Name, StringComparer.Ordinal)];
        int[] strides = new int[ordered.Length];
        long total = 1;

        for (int i = ordered.Length - 1; i >= 0; i--)
        {
            strides[i] = (int)total;
            total *= ordered[i].Count;

            if (total * cases.Count > MaxEnumeratedCombinations)
            {
                return null;
            }
        }

        Dictionary<string, MacroDefinition?> saved = new(StringComparer.Ordinal);

        foreach (string name in names.Concat(ordered.Select(a => a.Name)))
        {
            saved[name] = _macros.RawTryGetValue(name, out MacroDefinition? present) ? present : null;
        }

        bool expanding = _expandingCondition;
        bool evaluatingKept = _evaluatingKeptCondition;
        SymbolCondition result = SymbolCondition.Never;

        // 列挙のための評価は、どれか 1 つの構成の値で分岐を選ぶものではない。並べた分岐のマクロを使用したとは数えない (NoteMergedMacroUse)。
        _expandingCondition = true;
        _evaluatingKeptCondition = true;

        try
        {
            foreach ((SymbolCondition condition, MacroDefinition?[] chosen) in cases)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    SetRaw(names[i], chosen[i]);
                }

                bool?[] truths = new bool?[total];

                for (int combination = 0; combination < truths.Length; combination++)
                {
                    SymbolCondition assignment = condition;

                    for (int i = 0; i < ordered.Length; i++)
                    {
                        int digit = combination / strides[i] % ordered[i].Count;
                        EnumeratedAxis axis = ordered[i];
                        assignment = assignment.And(axis.ConditionOf(digit));
                        SetRaw(axis.Name, axis.Values is { } values ? ValueDefinition(axis.Name, values[digit], line[0]) : digit == 1 ? ValueDefinition(axis.Name, 1, line[0]) : null);
                    }

                    if (assignment.IsNever || !_options.SymbolConstraints.IsPossible(_options.SymbolConstraints.Apply(assignment)))
                    {
                        continue;
                    }

                    if (!TryEvaluateSilently(line, out bool truth))
                    {
                        return null;
                    }

                    truths[combination] = truth;
                }

                if (Build(truths, 0, 0) is { } within)
                {
                    result = result.Or(condition.And(within));
                }
            }
        }
        finally
        {
            foreach ((string name, MacroDefinition? definition) in saved)
            {
                SetRaw(name, definition);
            }

            _expandingCondition = expanding;
            _evaluatingKeptCondition = evaluatingKept;
        }

        if (reading.Record)
        {
            foreach (ShaderSyntaxToken token in line)
            {
                if (token.Kind == ShaderSyntaxKind.IdentifierToken && (written.ContainsKey(token.Text) || axes.ContainsKey(token.Text)))
                {
                    RecordConditionalIdentifier(token);
                }
            }
        }

        return _options.SymbolConstraints.Apply(result);

        // 軸を 1 つずつ値で分けて条件を組み立てる。同じ結果になる値はまとめ、成り立たない組み合わせだけの値は数えない。
        SymbolCondition? Build(bool?[] truths, int position, int offset)
        {
            if (position == ordered.Length)
            {
                return truths[offset] is { } truth ? (truth ? SymbolCondition.Always : SymbolCondition.Never) : null;
            }

            EnumeratedAxis axis = ordered[position];
            SymbolCondition?[] parts = new SymbolCondition?[axis.Count];
            List<SymbolCondition> distinct = [];

            for (int digit = 0; digit < axis.Count; digit++)
            {
                parts[digit] = Build(truths, position + 1, offset + (digit * strides[position]));

                if (parts[digit] is { } part && !distinct.Contains(part))
                {
                    distinct.Add(part);
                }
            }

            if (distinct.Count <= 1)
            {
                return distinct.Count == 0 ? null : distinct[0];
            }

            SymbolCondition built = SymbolCondition.Never;

            foreach (SymbolCondition part in distinct)
            {
                SymbolCondition when = SymbolCondition.Never;

                for (int digit = 0; digit < axis.Count; digit++)
                {
                    if (parts[digit] is { } same && same.Equals(part))
                    {
                        when = when.Or(axis.ConditionOf(digit));
                    }
                }

                built = built.Or(when.And(part));
            }

            return built;
        }

        void SetRaw(string name, MacroDefinition? definition)
        {
            if (definition is null)
            {
                _macros.RawRemove(name);
            }
            else
            {
                _macros.RawSet(name, definition);
            }
        }

        bool Collect(IEnumerable<ShaderSyntaxToken> tokens, int depth)
        {
            if (depth > MaxConditionMacroDepth)
            {
                return false;
            }

            foreach (ShaderSyntaxToken token in tokens)
            {
                if (token.Kind != ShaderSyntaxKind.IdentifierToken || token.Text == "defined" || !visited.Add(token.Text))
                {
                    continue;
                }

                string name = token.Text;

                // 値を持つシンボルは、宣言されたすべての値を並べる場合だけ列挙する。どの値も並べない場合は、この構成で値が決まっている (マクロ表の値を使用する)。
                if (_options.ValueSymbols.TryGetValue(name, out ImmutableArray<int> values))
                {
                    int read = values.Count(value => reading.Symbols.Contains(VariantValues.Atom(name, value)));

                    if (read == values.Length)
                    {
                        axes[name] = new EnumeratedAxis(name, values);
                        continue;
                    }

                    if (read != 0)
                    {
                        return false;
                    }
                }
                else if (reading.Symbols.Contains(name))
                {
                    axes[name] = new EnumeratedAxis(name, null);
                    continue;
                }

                if (GetHoistableDefinitions(name, checkCallForm: false, anyCount: true, inCondition: true) is { } definitions)
                {
                    foreach ((SymbolCondition condition, MacroDefinition? definition) in definitions)
                    {
                        if (condition.IsUnknown || definition is { IsFunctionLike: true })
                        {
                            return false;
                        }

                        if (definition is not null && !Collect(definition.Body, depth + 1))
                        {
                            return false;
                        }
                    }

                    written[name] = definitions;
                    continue;
                }

                if (!_macros.TryGetValue(name, out MacroDefinition? macro))
                {
                    // 定義されていない名前は 0 になる。構成で変わる名前 (記録の無いもの) なら、値を決められない。
                    if (IsConfigurationDependentName(name))
                    {
                        return false;
                    }

                    continue;
                }

                // 値が決まっている値を持つシンボル (このバリアントで有効にしたもの) は、そのまま値として使用する。
                if (!_options.ValueSymbols.ContainsKey(name)
                    && IsConfigurationDependentName(name)
                    && !IsDefinedSameInEveryConfiguration(name, macro))
                {
                    return false;
                }

                if (!Collect(macro.Body, depth + 1))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>条件を列挙して読むときの 1 つの軸。キーワードか、値を持つシンボル。</summary>
    /// <param name="Name">名前。</param>
    /// <param name="Values">値を持つシンボルなら宣言された値。キーワードなら <see langword="null"/> (未定義と定義の 2 通り)。</param>
    private sealed record EnumeratedAxis(string Name, ImmutableArray<int>? Values)
    {
        /// <summary>軸が取る値の数。</summary>
        public int Count => Values is { } values ? values.Length : 2;

        /// <summary>その値を選んだときの条件。</summary>
        /// <param name="digit">値の番号。キーワードは 0 が未定義、1 が定義。</param>
        /// <returns>条件。</returns>
        public SymbolCondition ConditionOf(int digit)
            => Values is { } values
                ? SymbolCondition.Symbol(VariantValues.Atom(Name, values[digit]))
                : SymbolCondition.Symbol(Name, isDefined: digit == 1);
    }

    /// <summary>キーワードか値を持つシンボルを、その値のマクロとして定義したもの (<c>#define NAME value</c>) を作る。</summary>
    /// <param name="name">名前。</param>
    /// <param name="value">値。</param>
    /// <param name="position">位置の基準とするトークン。</param>
    /// <returns>定義。</returns>
    private static MacroDefinition ValueDefinition(string name, int value, ShaderSyntaxToken position)
        => new(name, position, isFunctionLike: false, [], isVariadic: false, [CreateNumericToken(position, value)]);

    /// <summary>マクロの本体を、整数の値として評価する。</summary>
    /// <param name="body">本体。</param>
    /// <param name="value">値。式の場合は、真のとき 1、偽のとき 0。</param>
    /// <param name="exact">値そのものか。式を真偽で評価したものの場合は <see langword="false"/> (比較には使用できない)。</param>
    /// <returns>整数のリテラル (括弧で囲んだものも含む) か、真偽を評価できる式の場合は <see langword="true"/>。</returns>
    private bool TryEvaluateInteger(ImmutableArray<ShaderSyntaxToken> body, out int value, out bool exact)
    {
        value = 0;
        exact = false;

        while (body.Length >= 3
               && body[0].Kind == ShaderSyntaxKind.OpenParenToken
               && body[^1].Kind == ShaderSyntaxKind.CloseParenToken)
        {
            body = body[1..^1];
        }

        if (body.IsEmpty)
        {
            return false;
        }

        if (body is [{ Kind: ShaderSyntaxKind.NumericLiteralToken } literal])
        {
            exact = int.TryParse(literal.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            return exact;
        }

        // どの構成でも同じ定義の、整数のマクロの名前 1 つ (Unreal の DOFGatherCommon.ush の #define GATHER_ACCUMULATOR_METHOD (GATHER_ACCUMULATOR_METHOD_SIMPLE))。
        // 値そのものとして読む。真偽で評価すると比較 (#if GATHER_ACCUMULATOR_METHOD == GATHER_ACCUMULATOR_METHOD_RINGBINNING) に使用できず、
        // 条件を読めないまま、マクロ表の値で分岐を選んでいた。
        if (body is [{ Kind: ShaderSyntaxKind.IdentifierToken } name] && TryReadIntegerOperand(name, out value))
        {
            exact = true;
            return true;
        }

        if (!TryEvaluateSilently(body, out bool truth))
        {
            return false;
        }

        value = truth ? 1 : 0;
        return true;
    }

    /// <summary>
    /// 値を持つシンボルの比較 (<c>QUALITY == 2</c>、<c>QUALITY &gt;= 1</c>) か、名前そのもの (<c>QUALITY</c>) を読む。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>
    /// 比較が成り立つ値の条件の論理和。値を持つシンボルでないか、記号として読めない値があれば <see langword="null"/>。
    /// </returns>
    /// <remarks>
    /// <para>
    /// 名前だけなら 0 でない値の論理和 (<c>#if QUALITY</c> は <c>QUALITY != 0</c>)。
    /// 比べる相手は、整数のリテラルか、整数のリテラルに展開するマクロ (<see cref="TryReadIntegerOperand"/>) に限る。
    /// 左右を入れ替えた形 (<c>2 == QUALITY</c>、<c>QUALITY_LOW == QUALITY</c>) も読む。
    /// </para>
    /// <para>
    /// <b>成り立つ値のどれかが記号として残す名前に入っていなければ、記号としては読まない。</b>
    /// そのシンボルの構成は別に展開するので、値を解く側へ倒す。
    /// </para>
    /// </remarks>
    private SymbolCondition? ReadValueAtom(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (_options.ValueSymbols.IsEmpty || index >= line.Length)
        {
            return null;
        }

        ShaderSyntaxToken name;
        ImmutableArray<int> values;
        int position;
        Func<int, bool> holds;

        // 左右を入れ替えた形 (#if STRUCTURED_ELEMENT_SIZE_UINT1 == STRUCTURED_ELEMENT_SIZE。Unreal の ByteBuffer.usf)。
        if (index + 2 < line.Length
            && TryReadIntegerOperand(line[index], out int left)
            && ComparisonOf(line[index + 1].Kind) is { } reversed
            && line[index + 2].Kind == ShaderSyntaxKind.IdentifierToken
            && _options.ValueSymbols.TryGetValue(line[index + 2].Text, out values))
        {
            name = line[index + 2];
            position = index + 3;
            holds = value => reversed(left, value);
        }
        else if (line[index].Kind == ShaderSyntaxKind.IdentifierToken
                 && _options.ValueSymbols.TryGetValue(line[index].Text, out values))
        {
            name = line[index];
            position = index + 1;
            holds = value => value != 0;

            if (position + 1 < line.Length
                && ComparisonOf(line[position].Kind) is { } compare
                && TryReadIntegerOperand(line[position + 1], out int operand))
            {
                holds = value => compare(value, operand);
                position += 2;
            }
        }
        else
        {
            return null;
        }

        if (reading.Record)
        {
            RecordConditionalIdentifier(name);
        }

        SymbolCondition condition = SymbolCondition.Never;

        foreach (int value in values.Where(holds))
        {
            string atom = VariantValues.Atom(name.Text, value);

            if (!reading.Symbols.Contains(atom))
            {
                return null;
            }

            condition = condition.Or(SymbolCondition.Symbol(atom));
        }

        index = position;
        return condition;
    }

    /// <summary>値を持つシンボルと比べる相手を、整数として読む。</summary>
    /// <param name="token">比べる相手のトークン。</param>
    /// <param name="value">読んだ値。</param>
    /// <returns>読めれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <b>整数のリテラルに展開するマクロ (<c>#define TAA_QUALITY_LOW 0</c>) も読む。</b>
    /// Unreal のシェーダーは、パーミュテーションの値に名前を付けて <c>#if TAA_QUALITY == TAA_QUALITY_LOW</c> と比べる。
    /// 読めないと、条件を記号として扱えず、<c>#elif</c> の連なりのすべての分岐を同じ条件で読んで、
    /// 分岐ごとのマクロの定義を「定義し直し」(CF0004) と報告していた。
    /// 構成によって定義の変わるマクロと、構成によって変わる名前 (値を持つシンボルそのものなど) は、値が 1 つに決まらないので読まない。
    /// </remarks>
    private bool TryReadIntegerOperand(ShaderSyntaxToken token, out int value)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            if (token.Kind == ShaderSyntaxKind.NumericLiteralToken)
            {
                return int.TryParse(token.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            }

            if (token.Kind != ShaderSyntaxKind.IdentifierToken
                || IsConfigurationDependentName(token.Text)
                || IsConditionallyDefined(token.Text)
                || !_macros.TryGetValue(token.Text, out MacroDefinition? macro)
                || macro.IsFunctionLike)
            {
                break;
            }

            // 括弧で囲んだもの (#define LOW (0)) も読む。
            ImmutableArray<ShaderSyntaxToken> body = macro.Body;

            if (body.Length == 3
                && body[0].Kind == ShaderSyntaxKind.OpenParenToken
                && body[2].Kind == ShaderSyntaxKind.CloseParenToken)
            {
                body = [body[1]];
            }

            if (body.Length != 1)
            {
                break;
            }

            token = body[0];
        }

        value = 0;
        return false;
    }

    /// <summary><c>!defined(X)</c> と <c>!defined X</c> だけの条件から、名前を読む。</summary>
    /// <param name="line">条件式の行。</param>
    /// <returns>名前。この形でなければ <see langword="null"/>。</returns>
    private static string? ReadNotDefinedName(ImmutableArray<ShaderSyntaxToken> line)
        => line switch
        {
            [{ Kind: ShaderSyntaxKind.ExclamationToken }, { Text: "defined" }, { Kind: ShaderSyntaxKind.IdentifierToken } name] => name.Text,
            [{ Kind: ShaderSyntaxKind.ExclamationToken }, { Text: "defined" }, { Kind: ShaderSyntaxKind.OpenParenToken }, { Kind: ShaderSyntaxKind.IdentifierToken } name, { Kind: ShaderSyntaxKind.CloseParenToken }] => name.Text,
            _ => null,
        };

    /// <summary>比較の演算子を、値どうしの比較に直す。</summary>
    /// <param name="kind">演算子のトークンの種類。</param>
    /// <returns>比較。比較の演算子でなければ <see langword="null"/>。</returns>
    private static Func<int, int, bool>? ComparisonOf(ShaderSyntaxKind kind) => kind switch
    {
        ShaderSyntaxKind.EqualsEqualsToken => (a, b) => a == b,
        ShaderSyntaxKind.ExclamationEqualsToken => (a, b) => a != b,
        ShaderSyntaxKind.LessThanToken => (a, b) => a < b,
        ShaderSyntaxKind.LessThanEqualsToken => (a, b) => a <= b,
        ShaderSyntaxKind.GreaterThanToken => (a, b) => a > b,
        ShaderSyntaxKind.GreaterThanEqualsToken => (a, b) => a >= b,
        _ => null,
    };

    /// <summary>
    /// 構成によって変わる名前を含まない項を、この構成での値に解いて読む。
    /// </summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <returns>
    /// 真なら「常に」、偽なら「決して」。
    /// 構成によって変わる名前を含むか、値を解けなければ <see langword="null"/>。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b><c>defined(_A) &amp;&amp; (SHADER_TARGET &gt;= 45)</c> の右側は、単一構成での値がどの構成でも同じである。</b>
    /// 比較や算術を含む項を丸ごと読めない扱いにすると、左のキーワードの分岐まで並べられなくなる。
    /// 項の範囲は、括弧の深さが 0 のまま次の <c>&amp;&amp;</c> / <c>||</c> / <c>|</c> か閉じ括弧が来るまでとする。
    /// </para>
    /// <para>
    /// 構成によって定義が変わるマクロを含む項は解かない。その値はこの構成でのものにすぎない。
    /// </para>
    /// </remarks>
    private SymbolCondition? ReadConstantOperand(ImmutableArray<ShaderSyntaxToken> line, ref int index)
    {
        int end = index;
        int depth = 0;

        for (; end < line.Length; end++)
        {
            ShaderSyntaxKind kind = line[end].Kind;

            if (kind == ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (kind == ShaderSyntaxKind.CloseParenToken)
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
            }
            else if (depth == 0 && kind is ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken or ShaderSyntaxKind.BarToken)
            {
                break;
            }
        }

        if (end == index || depth != 0)
        {
            return null;
        }

        ImmutableArray<ShaderSyntaxToken> operand = line[index..end];

        if (ReferencesConfigurationDependentName(operand)
            || !TryEvaluateSilently(operand, out bool value))
        {
            return null;
        }

        index = end;
        return value ? SymbolCondition.Always : SymbolCondition.Never;
    }

    /// <summary>シンボル名そのものを読む。</summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>読み取った条件。シンボルでなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b><c>#if _A</c> は <c>#ifdef _A</c> と同じ意味で書かれている。</b>
    /// Unity は有効なシンボルを値 1 のマクロとして定義するため、
    /// URP 自身も <c>#if _ALPHATEST_ON</c> の形を使っている。
    /// 記号として扱わないと、この書き方をした分岐が、何も伝えられないまま落ちる。
    /// </para>
    /// <para>
    /// <b>宣言されたシンボルに限る。</b>
    /// <c>#if SHADER_API_D3D11</c> や <c>#if UNITY_VERSION &gt;= 600</c> は
    /// 値としての判定であり、単一構成で解けば済む。
    /// 名前そのものは記録しておく。スペルミスは <c>CF0201</c> が拾う。
    /// </para>
    /// </remarks>
    private SymbolCondition? ReadSymbolAtom(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (index >= line.Length || line[index].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return null;
        }

        ShaderSyntaxToken name = line[index];

        if (reading.Record)
        {
            RecordConditionalIdentifier(name);
        }

        if (!reading.Symbols.Contains(name.Text))
        {
            return null;
        }

        index++;
        return reading.UseMacroConditions ? SymbolValueOrDefinition(name.Text) : SymbolCondition.Symbol(name.Text);
    }

    /// <summary><c>defined(X)</c> を読む。</summary>
    /// <param name="line">条件式の行。</param>
    /// <param name="index">読み取り位置。</param>
    /// <param name="reading">読み方。</param>
    /// <returns>読み取った条件。この形でなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 括弧は省略できる (<c>defined X</c>)。プリプロセッサの文法として認められている。
    /// </remarks>
    private SymbolCondition? ReadDefinedAtom(ImmutableArray<ShaderSyntaxToken> line, ref int index, ConditionReading reading)
    {
        if (index >= line.Length
            || line[index].Kind != ShaderSyntaxKind.IdentifierToken
            || line[index].Text != "defined")
        {
            return null;
        }

        int position = index + 1;
        bool parenthesized = position < line.Length
                             && line[position].Kind == ShaderSyntaxKind.OpenParenToken;

        if (parenthesized)
        {
            position++;
        }

        if (position >= line.Length || line[position].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return null;
        }

        ShaderSyntaxToken name = line[position];
        position++;

        if (parenthesized)
        {
            if (position >= line.Length || line[position].Kind != ShaderSyntaxKind.CloseParenToken)
            {
                return null;
            }

            position++;
        }

        index = position;

        if (reading.Record)
        {
            RecordConditionalIdentifier(name);
        }

        if (reading.Symbols.Contains(name.Text))
        {
            return reading.UseMacroConditions ? SymbolOrDefinition(name.Text) : SymbolCondition.Symbol(name.Text);
        }

        // 条件付きで覚えたマクロなら、その定義がある条件として読む。
        // #ifndef TINT のような書き方は、それまでの #define の条件の裏返しである。
        if (reading.UseMacroConditions && GetDefinedCondition(name.Text) is { } defined)
        {
            return defined;
        }

        // ほかは、その場で定義の有無を解いて定数にする。
        return _macros.ContainsKey(name.Text) ? SymbolCondition.Always : SymbolCondition.Never;
    }

    /// <summary><c>#else</c> を処理する。</summary>
    /// <param name="directiveToken">指令名のトークン。</param>
    private void ProcessElse(ShaderSyntaxToken directiveToken)
    {
        if (_conditionals.Count == 0)
        {
            Report(ShaderDescriptors.PreprocessorError, directiveToken.GetLocation(),
                "対応する #if がない #else です。");
            SkipDirectiveLine();
            return;
        }

        ConditionalState state = _conditionals[^1];
        state.UndefinedName = null;

        if (state.SeenElse)
        {
            Report(ShaderDescriptors.PreprocessorError, directiveToken.GetLocation(),
                "1 つの #if に #else は 1 つしか書けません。");
        }

        EndInactiveBranch(state, directiveToken);
        EnterDefinitionBranch(state, SymbolCondition.Always, starts: false);

        state.SeenElse = true;
        state.IsBranchActive = !state.HasTakenBranch && !state.IsParentSkipping;
        state.HasTakenBranch = state.HasTakenBranch || state.IsBranchActive;

        // 両方を残す領域では、ここに来るのは「それまでの分岐がすべて外れたとき」である。
        if (state.Folded)
        {
            EnterFoldedBranch(state, state.Remaining);
            state.Remaining = SymbolCondition.Never;
        }

        StartInactiveBranch(state, directiveToken);
        EnterPathBranch(state, directiveToken, SymbolCondition.Always);

        SkipBareDirectiveLine("else");
    }

    /// <summary><c>#endif</c> を処理する。</summary>
    /// <param name="directiveToken">指令名のトークン。</param>
    private void ProcessEndif(ShaderSyntaxToken directiveToken)
    {
        if (_conditionals.Count == 0)
        {
            Report(ShaderDescriptors.PreprocessorError, directiveToken.GetLocation(),
                "対応する #if がない #endif です。");
        }
        else
        {
            EndInactiveBranch(_conditionals[^1], directiveToken);

            if (_conditionals[^1].Folded)
            {
                CloseConditionalRange();
                CloseBranchRange(_conditionals[^1]);
            }

            RecordKeywordRegion(_conditionals[^1], directiveToken);
            NoteClosedFixedRegion(_conditionals[^1]);

            if (!_conditionals[^1].HoistedUnitSaved.IsEmpty)
            {
                EndHoistedUnit(_conditionals[^1]);
            }

            // 後ろの else で始まる領域を並べるかの判断に使用する (FollowsUnmergedIfStatement)。
            if (_conditionals[^1] is { KeptCondition: null, IsConfigurationDependent: true, IsParentSkipping: false })
            {
                _unmergedRegionEnds.Add(directiveToken);
            }

            _conditionals.RemoveAt(_conditionals.Count - 1);
        }

        SkipBareDirectiveLine("endif");
    }

    /// <summary>条件付きの範囲を開く。</summary>
    /// <remarks>出力のどこから条件が付くかを覚えておく。</remarks>
    private void OpenConditionalRange()
    {
        _conditionalRangeStart = _output.Count;
        _unrepeatableEvents++;
    }

    /// <summary>
    /// 条件付きの範囲を閉じ、記録する。
    /// </summary>
    /// <remarks>
    /// 1 つもトークンが出ていない分岐は記録しない。
    /// 空の分岐に条件を付けても、指せる場所が無い。
    /// </remarks>
    private void CloseConditionalRange()
    {
        int length = _output.Count - _conditionalRangeStart;
        _unrepeatableEvents++;

        // 単位の外へ巻き上げた #if の分岐の範囲は、位置では記録しない。複製はどれも同じ位置から作るので、
        // 位置で引くと別の複製の範囲 (if 付きの複製の _FLIP と、if なしの複製の !_FLIP) が同じ本体に重なり、掛け合わせて「決して成り立たない」になる。
        // 分岐全体をトークンで引く範囲として記録する (CloseBranchRange)。
        if (length > 0 && _conditionals.LastOrDefault(state => state.KeptCondition is not null) is { } innermost
            && _rewrittenDirectives.Contains(innermost.Directive))
        {
            _conditionalRangeStart = _output.Count;
            return;
        }

        if (length > 0)
        {
            _conditionalRegions.Add(
                new ConditionalTokenRange(
                    _conditionalRangeStart,
                    length,
                    _options.SymbolConstraints.Apply(LocatedCondition)));
        }

        _conditionalRangeStart = _output.Count;
    }

    /// <summary>
    /// 今の分岐が非活性なら、その始まりを覚える。
    /// </summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="directive">分岐を始めた指令の名前のトークン。</param>
    /// <remarks>
    /// <para>
    /// <b>外側が非活性な分岐は覚えない。</b>外側の範囲が丸ごと含んでいる。
    /// </para>
    /// <para>
    /// 両方を残す分岐は非活性ではない。どちらの経路もいつか通るコードである。
    /// </para>
    /// </remarks>
    private void StartInactiveBranch(ConditionalState state, ShaderSyntaxToken directive)
        => state.InactiveFrom = !state.IsParentSkipping
                                && !state.IsBranchActive
                                && state.KeptCondition is null
                                && IsInRootFile(directive)
            ? directive.Span.End
            : null;

    /// <summary>非活性の分岐が終わったので、その範囲を記録する。</summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="directive">分岐を閉じた指令の名前のトークン。</param>
    /// <remarks>
    /// ファイル終端まで閉じられなかった分岐は記録しない。
    /// どこまでが非活性なのか、書いた人の意図が分からない。
    /// </remarks>
    private void EndInactiveBranch(ConditionalState state, ShaderSyntaxToken directive)
    {
        if (state.InactiveFrom is { } from
            && IsInRootFile(directive)
            && directive.Span.Start > from)
        {
            _inactiveRegions.Add(new InactiveRegion(
                Location.Create(directive.Source, TextSpan.FromBounds(from, directive.Span.Start)),
                [.. state.ConditionSymbols]));
        }

        state.InactiveFrom = null;
    }

    /// <summary>トークンが、解析しているファイルそのものに書かれたものかを判定する。</summary>
    /// <param name="token">判定するトークン。</param>
    /// <returns>このファイルに書かれたものであれば <see langword="true"/>。</returns>
    private bool IsInRootFile(ShaderSyntaxToken token)
        => _rootSource is not null
           && !token.IsFromMacroExpansion
           && string.Equals(token.Source.FilePath, _rootSource.FilePath, StringComparison.Ordinal);

    /// <summary>条件に書かれた名前から、その連なりが見ているキーワードを覚えさせる。</summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="names">条件に書かれた名前。</param>
    /// <param name="readsValues">
    /// マクロの中身の値も見る条件 (<c>#if</c> / <c>#elif</c>) かどうか。<c>#ifdef</c> は定義の有無しか見ない。
    /// </param>
    /// <remarks>
    /// <para>
    /// 条件付きで覚えたマクロ (<c>#ifdef _A</c> の中の <c>#define USE_A</c>) は、定義がある条件のキーワードを見ていることにする。
    /// <c>#if</c> なら、中身に書かれたキーワードも見ている (HDRP の <c>#if REQUIRE_NORMAL</c>)。
    /// </para>
    /// <para>
    /// <b>どのキーワードで変わるのか分からないマクロを見ていれば、それを印として残す。</b>
    /// 構成で変わる分岐の中で定義されたマクロでも、定義がある条件を覚えていないことがある (並べなかった分岐のヘッダの定義)。
    /// そうした連なりの中の違いは、どのキーワードが起こしたのか言えない。
    /// </para>
    /// </remarks>
    private void NoteRegionDependencies(ConditionalState state, IEnumerable<string> names, bool readsValues)
    {
        foreach (string name in names)
        {
            if (name == "defined")
            {
                continue;
            }

            if (_options.ConfigurationSymbols.Contains(name)
                || _options.DeclaredSymbols.Contains(name)
                || _options.IncludedDeclaredSymbols.Contains(name)
                || _options.BothBranchSymbols.Contains(name))
            {
                state.RegionSymbols.Add(name);

                // キーワードの名前が、別のキーワードの条件の下で #define されていることもある。
                if (GetDefinedCondition(name) is { } alsoDefined)
                {
                    AddRegionCondition(state, alsoDefined);
                }

                continue;
            }

            if (GetDefinedCondition(name) is { IsAlways: false } defined)
            {
                AddRegionCondition(state, defined);

                // #ifdef なら定義の有無だけを見ている。#if は中身の値も見ている。
                if (!readsValues)
                {
                    continue;
                }
            }

            if (IsConditionallyDefined(name) || _macroKeywords.ContainsKey(name))
            {
                // 定義を変えたキーワードと、本体に書かれたキーワードを見ている
                // (HDRP の #define REQUIRE_NORMAL ... defined(_VERTEX_DISPLACEMENT) を #if REQUIRE_NORMAL で見る)。
                // どこかにどのキーワードで変わるのか分からない出どころがあれば、それを印として残す。
                state.RegionSymbols.UnionWith(CollectKeywordsThroughMacro(name, out bool unknown));
                state.RegionDependsOnMacros |= unknown;
            }
        }
    }

    /// <summary>マクロの定義を変えたキーワードと、本体に書かれたキーワードを集める。</summary>
    /// <param name="name">マクロの名前。</param>
    /// <param name="unknown">どのキーワードで変わるのか分からない出どころがあったかどうか。</param>
    /// <returns>集めたキーワード。辿るのは構成で変わるマクロだけで、深さは 8 段までとする。</returns>
    /// <remarks>
    /// 構成で変わるマクロなのに、定義を変えたキーワードも本体のキーワードも見つからないものは、分からない出どころとする
    /// (取り込んだヘッダの記録を使い回して、定義を変えた連なりを見ていないなど)。
    /// </remarks>
    private HashSet<string> CollectKeywordsThroughMacro(string name, out bool unknown)
    {
        HashSet<string> found = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        Stack<(string Name, int Depth)> pending = new();

        unknown = false;
        pending.Push((name, 0));

        while (pending.Count > 0)
        {
            (string current, int depth) = pending.Pop();

            if (depth > 8)
            {
                unknown = true;
                continue;
            }

            if (!visited.Add(current))
            {
                continue;
            }

            int before = found.Count;

            if (_unknownMacroSources.Contains(current))
            {
                unknown = true;
            }

            if (_macroKeywords.TryGetValue(current, out HashSet<string>? changers))
            {
                found.UnionWith(changers);
            }

            if (!_macros.TryGetValue(current, out MacroDefinition? macro))
            {
                // この構成では定義されていない。定義を変えたキーワードが分かっていれば足りる。
                unknown |= changers is null;
                continue;
            }

            bool bodyDepends = false;

            foreach (ShaderSyntaxToken token in macro.Body)
            {
                if (token.Kind != ShaderSyntaxKind.IdentifierToken)
                {
                    continue;
                }

                if (_options.ConfigurationSymbols.Contains(token.Text)
                    || _options.DeclaredSymbols.Contains(token.Text)
                    || _options.IncludedDeclaredSymbols.Contains(token.Text)
                    || _options.BothBranchSymbols.Contains(token.Text))
                {
                    found.Add(token.Text);
                    bodyDepends = true;
                }
                else if (IsConditionallyDefined(token.Text) || _macroKeywords.ContainsKey(token.Text))
                {
                    pending.Push((token.Text, depth + 1));
                    bodyDepends = true;
                }
            }

            // 構成で変わるマクロなのに、何で変わるのかを 1 つも見つけられなかった。
            if (IsConditionallyDefined(current) && changers is null && !bodyDepends && found.Count == before)
            {
                unknown = true;
            }
        }

        return found;
    }

    /// <summary>条件に現れるキーワードを、連なりが見ているものとして足す。</summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="condition">足す条件。</param>
    private static void AddRegionCondition(ConditionalState state, SymbolCondition condition)
    {
        if (condition.IsUnknown)
        {
            state.RegionDependsOnMacros = true;
            return;
        }

        state.RegionSymbols.UnionWith(condition.EnumerateSymbols());
    }

    /// <summary>
    /// 並べなかった条件が、並べた分岐で定義したマクロを見ていたら、その分岐のシンボルを並べ直しの対象にする。
    /// </summary>
    /// <param name="names">条件に書かれた名前。</param>
    /// <remarks>
    /// <para>
    /// <b>並べた分岐の <c>#define</c> は、マクロ表ではどの構成でも効く。</b>
    /// 条件で見るだけなら、その条件を並べて定義がある条件として読めば害が無い。
    /// 並べなかった条件はその場の定義の有無で分岐を選ぶので、定義が無い構成でも定義がある側を通ってしまう
    /// (<c>#ifdef _A</c> の中の <c>#define USE_A</c> を、文の途中で分かれる <c>#ifdef USE_A</c> で見ると、既定の構成が <c>_A</c> の側を読む)。
    /// </para>
    /// <para>
    /// コードでの使用 (<see cref="NoteMergedMacroUse"/>) と同じく、そのシンボルは並べずに展開し直す。
    /// </para>
    /// <para>
    /// <b>巻き上げで補えるかもしれない領域 (<c>#define</c> しか無い領域) の中と、その領域の条件では、補えたかが決まるまで待つ</b> (<see cref="RestoreHoistedDeclines"/>)。
    /// 補えたなら、その領域の定義はどれも定義の条件で記録してあり、使用する文はどれも定義ごとに複製してある。マクロ表で選んだ分岐は、どの木にも影響しない。
    /// HDRP の Lit.shader のレイトレーシングのパスは、並べた分岐で <c>#define _REFRACTION_THIN</c> と書き、
    /// Lit.hlsl の <c>#if HAS_REFRACTION</c> の中の <c>#elif defined(_REFRACTION_THIN)</c> で <c>REFRACTION_MODEL</c> を書き分ける。
    /// 以前はこの条件のために <c>_DOUBLESIDED_ON</c>・<c>_REFRACTION_PLANE</c>・<c>_REFRACTION_SPHERE</c> を並べ直し、パスのどの宣言にも屈折の値ごとの木ができた。
    /// </para>
    /// </remarks>
    /// <param name="region">条件を読んだ連なりの開始の指令名のトークン。連なりの中の状態をまだ積んでいなければ渡す。</param>
    private void NoteMergedMacroConditionUse(IEnumerable<string> names, ShaderSyntaxToken? region = null)
    {
        ImmutableArray<string>? hoistable = null;

        foreach (string name in names)
        {
            // どの構成でも同じ定義の場合は、条件の値は構成で変わらない (IsSameInEveryConfiguration)。
            // 単位ごとの複製で定義を差し替えている最中のマクロは、分岐の条件の下の値で読んでいる。
            if (_mergedMacros.TryGetValue(name, out ImmutableArray<string> symbols) && !IsSameInEveryConfiguration(name) && !IsUnitHoisting(name))
            {
                hoistable ??= EnclosingHoistableRegionSymbols(region);

                if (!hoistable.Value.IsEmpty)
                {
                    DeferredConflict deferred = new(hoistable.Value, symbols);
                    _deferredConflicts.Add(deferred);
                    Record(recording => recording.DeferredConflicts.Add(deferred));
                    continue;
                }

                _mergedMacroConflicts.UnionWith(symbols);
                Record(recording => recording.MergedMacroConflicts.UnionWith(symbols));
            }
        }
    }


    /// <summary>今の位置を囲む、巻き上げで補えるかもしれない領域の条件のシンボルを集める。</summary>
    /// <param name="region">まだ積んでいない連なりの開始の指令名のトークン。</param>
    /// <returns>シンボル。そうした領域の中でなければ空。</returns>
    private ImmutableArray<string> EnclosingHoistableRegionSymbols(ShaderSyntaxToken? region)
    {
        HashSet<string> symbols = new(StringComparer.Ordinal);

        if (region is not null && _hoistableRegions.TryGetValue(region, out ImmutableArray<string> own))
        {
            symbols.UnionWith(own);
        }

        foreach (ConditionalState state in _conditionals)
        {
            if (state.KeptCondition is null && _hoistableRegions.TryGetValue(state.Directive, out ImmutableArray<string> enclosing))
            {
                symbols.UnionWith(enclosing);
            }
        }

        return [.. symbols];
    }

    /// <summary><c>#define</c> / <c>#undef</c> の指令名の次にある、マクロの名前を返す。</summary>
    /// <returns>名前のトークン。読めなければ <see langword="null"/>。</returns>
    private ShaderSyntaxToken? NameAfterDirective()
    {
        TokenSource source = CurrentSource;
        int index = source.Index + 1;

        return index < source.Tokens.Length
               && !source.Tokens[index].IsAtLineStart
               && source.Tokens[index].Kind == ShaderSyntaxKind.IdentifierToken
            ? source.Tokens[index]
            : null;
    }

    /// <summary>
    /// 今の位置を囲む連なりが見ているキーワードを、そのマクロの定義を変えるものとして覚える。
    /// </summary>
    /// <param name="name">定義・削除するマクロの名前のトークン。読めなければ <see langword="null"/>。</param>
    /// <remarks>
    /// <para>
    /// <b>マクロを変えるだけでは、連なりの外は変わらない。</b>
    /// 変わるのは、そのマクロがコードで使われるときである。条件でしか使わなければ、
    /// その条件の連なりがそのキーワードを見ていることにすれば、違いのキーワードを決められる
    /// (<see cref="NoteRegionDependencies"/>)。
    /// 使われた時点で、そのキーワードをまとめられないものとして数える (<see cref="NoteMacroUseInCode"/>)。
    /// </para>
    /// <para>
    /// どのキーワードで変わるのか分からない連なりの中の定義は、その印を残す。
    /// そのマクロを見る条件の連なりは、どのキーワードのものか言えない。
    /// </para>
    /// </remarks>
    private void NoteMacroKeywords(ShaderSyntaxToken? name)
    {
        if (name is null)
        {
            NoteMacroAffectingSymbols();
            return;
        }

        foreach (ConditionalState state in _conditionals)
        {
            if (state.RegionDependsOnMacros && _unknownMacroSources.Add(name.Text))
            {
                string unknown = name.Text;
                Record(recording => recording.UnknownMacroSources.Add(unknown));
            }

            foreach (string symbol in state.RegionSymbols)
            {
                AddMacroKeyword(name.Text, symbol);
            }
        }
    }

    /// <summary>マクロの定義を変えるキーワードを 1 つ覚える。</summary>
    /// <param name="macro">マクロの名前。</param>
    /// <param name="symbol">キーワード。</param>
    private void AddMacroKeyword(string macro, string symbol)
    {
        if (!_macroKeywords.TryGetValue(macro, out HashSet<string>? symbols))
        {
            symbols = new HashSet<string>(StringComparer.Ordinal);
            _macroKeywords[macro] = symbols;
        }

        symbols.Add(symbol);

        // 記録へは、全体に新しいかどうかに関わらず足す (取り込みの記録は使い回される)。
        Record(recording => recording.MacroKeywordChanges.Add(new KeyValuePair<string, string>(macro, symbol)));
    }

    /// <summary>
    /// コードに現れた名前が、キーワードで定義の変わるマクロなら、そのキーワードをまとめられないものとして数える。
    /// </summary>
    /// <param name="name">コードに現れた識別子。</param>
    /// <remarks>
    /// 読み飛ばした分岐でだけ定義されたマクロの名前は、この構成ではただの識別子として現れる。それも数える。
    /// </remarks>
    private void NoteMacroUseInCode(string name)
    {
        if (!_macroKeywords.TryGetValue(name, out HashSet<string>? symbols))
        {
            return;
        }

        foreach (string symbol in symbols)
        {
            _macroAffectingSymbols.Add(symbol);
            Record(recording => recording.MacroAffectingSymbols.Add(symbol));
        }
    }

    /// <summary>今の位置を囲む連なりが見ているキーワードを、マクロ表か取り込みを変えるものとして覚える。</summary>
    /// <remarks>
    /// そうしたキーワードは、有効にするとその連なりの外の展開まで変わりうる。
    /// 違いがどのキーワードの領域の中にあるかで条件を付ける、まとめた構成には入れない。
    /// </remarks>
    private void NoteMacroAffectingSymbols()
    {
        foreach (ConditionalState state in _conditionals)
        {
            foreach (string symbol in state.RegionSymbols)
            {
                // 記録へは、全体の集合に新しいかどうかに関わらず足す (取り込みの記録は使い回される)。
                _macroAffectingSymbols.Add(symbol);
                Record(recording => recording.MacroAffectingSymbols.Add(symbol));
            }
        }
    }

    /// <summary>閉じた連なりが構成によって結果の変わるものなら、その範囲を記録する。</summary>
    /// <param name="state">閉じた条件ブロック。</param>
    /// <param name="endif"><c>#endif</c> の指令名のトークン。</param>
    /// <remarks>
    /// 外側が読み飛ばされた連なりは記録しない。出力に何も残らない。
    /// 始まりと終わりが別のファイルにある連なりも記録しない (ヘッダが開いた <c>#if</c> を別のファイルで閉じる形)。
    /// </remarks>
    private void RecordKeywordRegion(ConditionalState state, ShaderSyntaxToken endif)
    {
        if (state.IsParentSkipping
            || (state.RegionSymbols.Count == 0 && !state.RegionDependsOnMacros)
            || state.Directive.IsFromMacroExpansion
            || !ReferenceEquals(state.Directive.Source, endif.Source))
        {
            return;
        }

        KeywordRegion region = new(
            state.Directive.Source.FilePath,
            state.Directive.Span.Start,
            endif.Span.End,
            [.. state.RegionSymbols.Order(StringComparer.Ordinal)],
            state.RegionDependsOnMacros);

        _keywordRegions.Add(region);
        Record(recording => recording.KeywordRegions.Add(region));
    }

    /// <summary>条件式の行に書かれた名前を、条件ブロックに覚えさせる。</summary>
    /// <param name="state">対象の条件ブロック。</param>
    /// <param name="line">条件式の行。</param>
    private static void AddConditionSymbols(ConditionalState state, ImmutableArray<ShaderSyntaxToken> line)
    {
        foreach (ShaderSyntaxToken token in line)
        {
            if (token.Kind == ShaderSyntaxKind.IdentifierToken && token.Text != "defined")
            {
                state.ConditionSymbols.Add(token.Text);
            }
        }
    }

    /// <summary>GLSL で、#if の入れ子が深すぎた最初の指令。</summary>
    private ShaderSyntaxToken? _nestingExceeded;

    /// <summary>ファイル終端まで閉じられなかった条件分岐を報告する。</summary>
    /// <remarks>
    /// 閉じ忘れは、以降のコードが丸ごと無効化されるか丸ごと有効化されるという形で
    /// 大きな影響を及ぼすため、必ず報告する。
    /// </remarks>
    private void ReportUnterminatedConditionals()
    {
        // GLSL (glslang) はファイルの終わりで 1 度だけ報告する。閉じていない #if の行は文に書く。
        if (_options.GlslRules && _conditionals.Count > 0)
        {
            ConditionalState outer = _conditionals.Last();
            SourceText source = outer.Directive.Source;
            int line = outer.Directive.GetLocation().LineSpan.Start.Line + 1;

            // 入れ子が深すぎてコンパイルを止めたなら、そこで報告する。
            Report(ShaderDescriptors.PreprocessorError, _nestingExceeded?.GetLocation() ?? Location.Create(source, new TextSpan(source.Length, 0)),
                $"#if ({line.ToString(System.Globalization.CultureInfo.InvariantCulture)} 行目) に対応する #endif が存在しません。");
            return;
        }

        foreach (ConditionalState state in _conditionals)
        {
            Report(ShaderDescriptors.PreprocessorError, state.Directive.GetLocation(),
                "#if に対応する #endif が存在しません。");
        }
    }

    // --------------------------------------------------------------------
    // #pragma
    // --------------------------------------------------------------------

    /// <summary>
    /// <c>#pragma</c> を記録する。
    /// </summary>
    /// <remarks>
    /// 内容は解釈せずそのまま保持する。
    /// <c>#pragma vertex</c> や <c>#pragma multi_compile</c> はルールが必要とするため、
    /// 読み飛ばしてはならない。
    /// </remarks>
    private void ProcessPragma()
    {
        ImmutableArray<ShaderSyntaxToken> line = ReadDirectiveLine();

        if (!line.IsEmpty)
        {
            _pragmas.Add(new PragmaDirective(line, line[0]));
        }

        if (line.Length == 1 && line[0].Text == "once" && !line[0].IsFromMacroExpansion && _options.HonorPragmaOnce)
        {
            MarkIncludedOnce(line[0]);
        }
    }

    /// <summary><c>#pragma once</c> を書いたファイルの印の名前に付ける前置き。識別子には書けない形にする。</summary>
    private const string OnceMarkerPrefix = "#pragma once:";

    /// <summary>
    /// <c>#pragma once</c> を書いたファイルを、2 度目からは取り込まないものとして覚える。
    /// </summary>
    /// <param name="onceToken"><c>once</c> のトークン。</param>
    /// <remarks>
    /// <para>
    /// <b>Unreal Engine のヘッダは、インクルードガードではなく <c>#pragma once</c> で 2 度目の取り込みを防ぐ。</b>
    /// 扱わずにいると、同じヘッダを何度も展開し (同じ宣言の重複 CF0314、同じマクロの再定義)、
    /// ヘッダどうしが互いを取り込むだけで循環 (CF0020) と報告し、展開の量も膨れ上がっていた。
    /// DXC と FXC は、2 度目の取り込みを丸ごと飛ばす。
    /// </para>
    /// <para>
    /// <b>印はマクロ表に、識別子には書けない名前で置く。</b>
    /// 取り込み結果の使い回し (<see cref="IncludeCache"/>) は、マクロ表の状態と、展開が読んだ名前で照合している。
    /// 印をマクロ表に置けば、どのファイルを取り込み済みかもその照合に入る。
    /// 結果のマクロ表 (<see cref="PreprocessResult.Macros"/>) からは外す。
    /// </para>
    /// </remarks>
    private void MarkIncludedOnce(ShaderSyntaxToken onceToken)
    {
        string name = OnceMarkerPrefix + onceToken.Source.FilePath;
        SetMacro(name, new MacroDefinition(name, onceToken, isFunctionLike: false, [], isVariadic: false, []));
    }

    /// <summary>そのファイルが <c>#pragma once</c> を書いていて、すでに取り込まれているかを判定する。</summary>
    /// <param name="filePath">取り込むファイルのパス。</param>
    /// <returns>取り込み済みなら <see langword="true"/>。</returns>
    private bool IsIncludedOnce(string filePath) => _macros.ContainsKey(OnceMarkerPrefix + filePath);

    /// <summary>
    /// <c>#line</c> の形を検査する。行番号は付け替えない。
    /// </summary>
    /// <param name="directiveToken">指令名のトークン。</param>
    /// <param name="line">指令の行のトークン。</param>
    /// <remarks>
    /// <para>
    /// 形は <c>#line 行</c> の後ろに、ファイル名の文字列 (C と HLSL、GLSL の GL_GOOGLE_cpp_style_line_directive) か
    /// 文字列の番号の式 (GLSL) を 1 つ書けるものとする。どれもマクロを展開してから読む。
    /// glslang の Pp.cpp の <c>CPPline</c> と同じく、行番号と文字列の番号は式として読み (<c>#line L1 + L2</c>)、
    /// その後ろに残った記述を「unexpected tokens following directive」にする (<c>#line 1234 F1 + F2 extra</c>)。
    /// </para>
    /// </remarks>
    private void CheckLineDirective(ShaderSyntaxToken directiveToken, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line.IsEmpty)
        {
            // Slang は行番号を書かない #line を許す (付け替えを元に戻す)。
            if (_options.Language?.AllowsBareLineDirective == true)
            {
                return;
            }

            Report(ShaderDescriptors.PreprocessorError, directiveToken.GetLocation(), "#line の後には行番号が必要です。");
            return;
        }

        ImmutableArray<ShaderSyntaxToken> expanded = ExpandTokenList(line, depth: 0);
        int index = 0;

        for (int operand = 0; operand < 2 && index < expanded.Length; operand++)
        {
            if (operand == 1 && expanded[index].Kind == ShaderSyntaxKind.StringLiteralToken)
            {
                index++;
                break;
            }

            ConditionalExpressionEvaluator.EvaluatePrefix(expanded[index..], out int consumed, out string? error);

            if (error is not null)
            {
                Report(ShaderDescriptors.PreprocessorError, line[0].GetLocation(), $"#line の式を解析できません: {error}");
                return;
            }

            index += consumed;
        }

        if (index < expanded.Length)
        {
            Report(ShaderDescriptors.PreprocessorError, line[0].GetLocation(), $"#line の後に余分な記述があります: '{expanded[index].Text}'");
        }
    }

    // --------------------------------------------------------------------
    // 指令の行の読み取り
    // --------------------------------------------------------------------

    /// <summary>
    /// 指令の残りの行を読み取る。
    /// </summary>
    /// <returns>行のトークン列。</returns>
    /// <remarks>
    /// 行の終わりは「次のトークンが行頭にある」ことで判定する。
    /// 行継続 (<c>\</c> + 改行) は字句解析の段階で行の切れ目として扱われないため、
    /// 複数行に分けて書かれたマクロ定義もここで 1 つの行として読み取れる。
    /// </remarks>
    private ImmutableArray<ShaderSyntaxToken> ReadDirectiveLine()
    {
        ImmutableArray<ShaderSyntaxToken>.Builder line = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (true)
        {
            ShaderSyntaxToken? token = PeekInCurrentSource();

            if (token is null || token.IsAtLineStart)
            {
                break;
            }

            line.Add(TakeToken());
        }

        return line.ToImmutable();
    }

    /// <summary>
    /// 非活性領域にある指令の残りの行を読み飛ばす。
    /// </summary>
    /// <param name="isDefine"><c>#define</c> の行かどうか。条件付きで覚えるために名前と中身を読む。</param>
    /// <returns>読み飛ばした行のトークン列。</returns>
    /// <remarks>
    /// <para>
    /// <b>読み飛ばす行に現れた識別子は記録する。</b>
    /// 非活性領域の <c>#define</c> は、そのままでは「どこにも現れない名前」として扱われてしまう。
    /// </para>
    /// <para>
    /// URP の <c>LitInput.hlsl</c> はまさにこの形をしている。
    /// <code>
    /// #ifdef _METALLICSPECGLOSSMAP
    /// #define SAMPLE_METALLICSPECULAR(uv) SAMPLE_TEXTURE2D(_MetallicGlossMap, ...)
    /// #endif
    /// </code>
    /// <c>_MetallicGlossMap</c> はこの定義の中でしか読まれない。
    /// 記録しないと、正しく使われているテクスチャを
    /// 「宣言だけで使われていない」と誤って報告することになる。
    /// </para>
    /// </remarks>
    private ImmutableArray<ShaderSyntaxToken> SkipDirectiveLine(bool isDefine = false)
    {
        ImmutableArray<ShaderSyntaxToken> line = ReadDirectiveLine();

        // 行の先頭は指令の名前である (読み飛ばす経路では消費していない)。その次がマクロの名前になる。
        if (isDefine && line.Length >= 2 && line[1].Kind == ShaderSyntaxKind.IdentifierToken)
        {
            RecordConditionalDefinition(line[1], [.. line.Skip(1)], active: false);

            // 巻き上げで補えるかもしれないヘッダの領域では、読み飛ばした分岐の定義も、定義の条件で記録する。
            if (IsRecordingDefinitions)
            {
                RecordHeaderDefinition(line[1], ParseMacroDefinition([.. line.Skip(1)], report: false), skipped: true);
            }
        }

        // 読み飛ばす分岐の #undef も、別の構成では効いている。
        // 覚えたままにすると、#undef してから定義し直した中身を「#undef せずに定義し直した」と報告する。
        // 実行される #undef と同じく、それまでの定義の条件を縮める (ForgetConditionalDefinitions)。
        if (line.Length >= 2 && line[0].Text == "undef" && line[1].Kind == ShaderSyntaxKind.IdentifierToken)
        {
            ForgetConditionalDefinitions(line[1], active: false);

            if (IsRecordingDefinitions)
            {
                ForgetHeaderDefinition(line[1], skipped: true);
            }
        }

        // 構成によって変わる条件のために読み飛ばした定義は、別の構成では効いている。
        // この構成で定義されていなくても、構成によって定義が変わるマクロである。
        // 数えないと、そのマクロを見る条件を構成によらないものと取り違える
        // (ヘッダの #if defined(UNITY_DOTS_INSTANCING_ENABLED) は DOTS_INSTANCING_ON で切り替わる)。
        // 並べた分岐は読み飛ばしの原因に数えない。並べた分岐の中で、構成によらない条件のために読み飛ばした定義は、どの構成でも有効にならない
        // (#if defined(DEBUG_DISPLAY) の中で取り込んだ Common.hlsl の #if REAL_IS_HALF の中の #define half)。
        // 外側に構成によらず偽の条件があれば、内側の条件が構成で変わっても、この木のどの構成でも定義されないので数えない
        // (UnityInstancing.hlsl の #if defined(UNITY_INSTANCED_SH) && !defined(LIGHTMAP_ON) の中の #if defined(SHADOWS_SHADOWMASK) の
        // UNITY_USE_PROBESOCCLUSION_ARRAY。数えると、それを見て定義する unity_ProbesOcclusion を使用する RealtimeLights.hlsl の領域を並べなかった)。
        if (line.Length >= 2
            && line[0].Text is "define" or "undef"
            && line[1].Kind == ShaderSyntaxKind.IdentifierToken
            && _conditionals.Any(state => state.IsConfigurationDependent && state.KeptCondition is null && !state.Folded)
            && !IsInStaticSkippedBranch(_conditionals.Count))
        {
            // 別の木でこの分岐を通るときと同じく、並べなかった領域の中だけの定義なら、その領域の条件のシンボルとともに覚える。
            ImmutableHashSet<string>? symbols = UnmergedDefinitionSymbolsHere();

            if (symbols is not null && line[0].Text == "define")
            {
                symbols = AddBodyUnmergedSymbols(line.Skip(2), symbols);
            }

            AddConditionallyDefined(line[1].Text, symbols);
        }

        foreach (ShaderSyntaxToken token in line)
        {
            if (token.Kind == ShaderSyntaxKind.IdentifierToken)
            {
                AddSkippedIdentifier(token);
            }
        }

        return line;
    }

    /// <summary>
    /// 何も続かないはずの指令の行に、余分なトークンが無いかを見て読み飛ばす。
    /// </summary>
    /// <param name="directive">指令の名前。</param>
    /// <remarks>
    /// <c>#else</c> と <c>#endif</c> には何も続かない。
    /// <c>#endif _FOO</c> のように書いても無視されるため、
    /// どの <c>#if</c> に対応するつもりだったのかが失われる。
    /// コメントは字句解析の段階でトリビアになるので、ここには現れない。
    /// </remarks>
    private void SkipBareDirectiveLine(string directive)
    {
        ImmutableArray<ShaderSyntaxToken> line = ReadDirectiveLine();

        if (!line.IsEmpty)
        {
            Report(ShaderDescriptors.PreprocessorError, line[0].GetLocation(),
                $"#{directive} の後には何も書けません: '{line[0].Text}'。"
                + "コメントにする場合は // を付けてください。");
        }

        foreach (ShaderSyntaxToken token in line)
        {
            if (token.Kind == ShaderSyntaxKind.IdentifierToken)
            {
                AddSkippedIdentifier(token);
            }
        }
    }
}
