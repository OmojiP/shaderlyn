using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>C 系シェーダー言語の指令を処理し、すべての構成の結果を 1 つのトークン列にまとめる。</summary>
/// <remarks>
/// 2 段階で処理する。初めに、指令とマクロを構成の条件付きで正確に処理する (このクラス)。
/// 次に、並べたままでは構文として読めない文や宣言を、構成ごとに複製する (<see cref="UnitNormalizer"/>)。
/// どの構成のトークンも、出力から条件で取り出せる。
/// </remarks>
internal sealed partial class ShaderPreprocessor
{
    private readonly PreprocessorOptions _options;
    private readonly ConfigurationSpace _space;
    private readonly MacroTable _table;
    private readonly MacroExpander _expander;
    private readonly ConditionReader _conditions;
    private readonly PreprocessRecords _records = new();

    /// <summary>今の位置を通る構成。</summary>
    private Presence _path = Presence.Always;

    private SourceText? _root;
    private readonly Dictionary<string, bool> _userFiles = new(StringComparer.Ordinal);

    /// <summary>設定からプリプロセッサを作る。</summary>
    /// <param name="options">設定。<see langword="null"/> なら既定の設定。</param>
    public ShaderPreprocessor(PreprocessorOptions? options = null)
    {
        options ??= PreprocessorOptions.Default;
        _options = options;
        _space = new ConfigurationSpace(WithValueGroups(options), symbol => options.BothBranchSymbols.Contains(symbol) ? null : IsPredefined(symbol));
        _table = new MacroTable(_space);
        _expander = new MacroExpander(_table, _space, options, IsUserFile, HoldsByDefault, _records.Diagnostics.Add)
        {
            OnConstantMacro = _records.ConstantMacros.Add,
            OnFallbackMacro = _records.FallbackMacroUses.Add,
            OnValueSymbol = _records.ValueSymbols.Add,
            OnTooManyChoices = _records.SymbolsToFix.Add,
            OnConditionName = _records.ConditionalIdentifiers.Add,
        };
        _conditions = new ConditionReader(_expander, _space, options);
    }

    /// <summary>ソーステキストを前処理する。</summary>
    /// <param name="text">対象のソーステキスト。</param>
    /// <returns>展開済みのトークン列と、処理の記録。</returns>
    public PreprocessResult Preprocess(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);

        _root = text;
        DefineInitialMacros();
        StartTracking();

        NodeBuilder output = new();

        foreach (SourceText? source in (SourceText?[])[_options.Prelude, _options.LeadingText, text])
        {
            if (source is not null)
            {
                ProcessFile(source, output);
            }
        }

        return CreateResult(output.ToSequence());
    }

    private PreprocessResult CreateResult(NodeSequence nodes)
    {
        RemoveUnconditionalRedefinitions();
        AddWholeRecords();
        UnitNormalizer normalizer = new(_space, CompiledConfigurations());
        ConditionalOutput output = ConditionalOutput.Create(normalizer.Normalize(nodes), _space);

        ImmutableArray<BothBranchDecline> declines =
        [
            .. _options.BothBranchDeclines
                .Concat(DeclinesOf(_records.SymbolsToFix, BothBranchDeclineReason.CallsConfigurationDependentMacro))
                .Concat(DeclinesOf(normalizer.SymbolsToFix, BothBranchDeclineReason.RegionNotSelfContained))
                .DistinctBy(decline => decline.Symbol, StringComparer.Ordinal)
                .OrderBy(decline => decline.Symbol, StringComparer.Ordinal),
        ];
        ImmutableArray<string> declined = [.. declines.Select(decline => decline.Symbol)];
        (ImmutableArray<PragmaDirective> pragmas, ImmutableArray<PragmaDirective> ignoredPragmas) = PartitionPragmas();

        return new PreprocessResult(
            output.Tokens,
            [.. _records.Diagnostics.Distinct()],
            pragmas,
            [.. _records.ResolvedIncludes.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)],
            [.. _records.UnresolvedIncludes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            FinalMacros(),
            [.. _records.SkippedIdentifiers.Select(t => t.Text).Distinct(StringComparer.Ordinal)],
            [.. _records.ConditionalIdentifiers],
            [.. _records.Includes],
            output.Regions,
            declined)
        {
            InactiveRegions = [.. _records.InactiveRegions],
            UserHeaderInactiveRegions = [.. _records.UserHeaderInactiveRegions],
            FallbackMacroUses = [.. _records.FallbackMacroUses],
            IgnoredPragmas = ignoredPragmas,
            RecordedDirectives = output.Directives,
            UndefinedConditionIdentifiers = [.. _records.UndefinedConditionIdentifiers],
            BothBranchDeclines = declines,
            RequiredSymbolCombinations = _requiredCombinations,
            SkippedIncludedIdentifiers = [.. _records.SkippedIdentifiers.Where(t => !IsInRootSource(t) && !IsUserFile(t.Source.FilePath)).Select(t => t.Text).Distinct(StringComparer.Ordinal)],
            SkippedRootIdentifiers = [.. _records.SkippedIdentifiers.Where(IsInRootSource)],
            SkippedUserHeaderIdentifiers = [.. _records.SkippedIdentifiers.Where(t => !IsInRootSource(t) && IsUserFile(t.Source.FilePath))],
            MergedSymbols = [.. _options.BothBranchSymbols.Except(declined).Order(StringComparer.Ordinal)],
            ValueConstantSymbols = [.. _records.ValueSymbols.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            ConstantMacros = [.. _records.ConstantMacros.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            HoistedUnits = normalizer.CopiedUnits,
            WrittenDefinitions = [.. _records.WrittenDefinitions],
            NeverTrueConditions = [.. _records.NeverTrueConditions],
            ReachedErrorDirectives = [.. _records.ReachedErrorDirectives.Distinct()],
            ConditionalErrorDirectives = [.. _records.ConditionalErrorDirectives.Distinct()],
        };
    }

    private IEnumerable<BothBranchDecline> DeclinesOf(IEnumerable<string> symbols, BothBranchDeclineReason reason)
        => symbols.Select(symbol => new BothBranchDecline(symbol, reason, _root!.FilePath));

    /// <summary>値を持つシンボルは必ず 1 つの値になるという制約を加える。</summary>
    private static SymbolConstraints WithValueGroups(PreprocessorOptions options)
    {
        SymbolConstraints constraints = options.SymbolConstraints;
        string[][] missing =
        [
            .. options.ValueSymbols
                .Select(pair => pair.Value.Select(value => VariantValues.Atom(pair.Key, value)).ToArray())
                .Where(group => !constraints.RequiredGroups.Any(known => known.All(group.Contains))),
        ];

        return missing.Length == 0
            ? constraints
            : new SymbolConstraints(
                constraints.ExclusivePairs.Concat(missing.SelectMany(group => group.SelectMany((first, i) => group.Skip(i + 1).Select(second => (first, second))))),
                constraints.RequiredGroups.Select(group => (IReadOnlyList<string>)group).Concat(missing));
    }

    /// <summary>設定で与えられたマクロと、宣言されたシンボルを登録する。</summary>
    /// <remarks>値を固定したシンボルは普通のマクロとして登録する。取り込みの展開結果の照合に、固定した値の違いが入る。</remarks>
    private void DefineInitialMacros()
    {
        foreach ((string name, string value) in _options.PredefinedMacros)
        {
            _table.Set(name, Presence.Always, CreateDefinition(name, value, isSymbolValue: false));
        }

        foreach (string symbol in _options.BothBranchSymbols.Order(StringComparer.Ordinal))
        {
            if (!VariantValues.TryParseAtom(symbol, out _, out _))
            {
                _table.Set(symbol, Presence.Always, null);
                _table.Set(symbol, Presence.Of(symbol), CreateDefinition(symbol, "1", isSymbolValue: true));
            }
        }

        foreach ((string name, ImmutableArray<int> values) in _options.ValueSymbols)
        {
            int[] kept = [.. values.Where(value => _options.BothBranchSymbols.Contains(VariantValues.Atom(name, value)))];

            if (kept.Length > 0)
            {
                _table.Set(name, Presence.Always, null);
            }

            foreach (int value in kept)
            {
                _table.Set(name, Presence.Of(VariantValues.Atom(name, value)), CreateDefinition(name, value.ToString(CultureInfo.InvariantCulture), isSymbolValue: true));
            }
        }
    }

    private MacroDefinition CreateDefinition(string name, string value, bool isSymbolValue)
    {
        SourceText text = SourceText.From($"#define {name} {value}", "<定義済みマクロ>");
        ImmutableArray<ShaderSyntaxToken> tokens = new ShaderLexer(text).Lex(out _);
        ShaderSyntaxToken nameToken = tokens.Length > 2 ? tokens[2] : new ShaderSyntaxToken(ShaderSyntaxKind.IdentifierToken, text, new TextSpan(0, 0), name);

        IEnumerable<ShaderSyntaxToken> body = tokens.Skip(3).Where(t => t.Kind != ShaderSyntaxKind.EndOfFileToken);

        // 値を持つシンボルのリテラルには、値の出どころを付ける。
        if (isSymbolValue && _options.ValueSymbols.ContainsKey(name))
        {
            body = body.Select(t => t.Kind == ShaderSyntaxKind.NumericLiteralToken ? t.WithValueSymbol(name) : t);
        }

        return new MacroDefinition(name, nameToken, isFunctionLike: false, [], isVariadic: false, [.. body])
        {
            IsSymbolValue = isSymbolValue,
            IsCallSiteText = !isSymbolValue && _options.CallSiteMacros.Contains(name),
        };
    }

    /// <summary>シンボルが、既定の構成で成り立つかを判定する。定義されていない値は、条件式と同じく 0 として扱う。</summary>
    private bool IsPredefined(string symbol)
        => !VariantValues.TryParseAtom(symbol, out string? name, out int value)
            ? _options.PredefinedMacros.ContainsKey(symbol)
            : _options.PredefinedMacros.TryGetValue(name, out string? text)
                ? int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int defined) && defined == value
                : value == 0;

    /// <summary>既定の構成が、構成の集合に含まれるかを判定する。</summary>
    private bool HoldsByDefault(Presence presence) => presence.Kind switch
    {
        PresenceKind.Always => true,
        PresenceKind.Never => false,
        PresenceKind.Symbol => IsPredefined(presence.Symbol!),
        PresenceKind.Not => !HoldsByDefault(presence.Left!),
        PresenceKind.And => HoldsByDefault(presence.Left!) && HoldsByDefault(presence.Right!),
        _ => HoldsByDefault(presence.Left!) || HoldsByDefault(presence.Right!),
    };

    /// <summary>処理を終えたときの、既定の構成のマクロを返す。補完やホバーに使用する。</summary>
    private ImmutableDictionary<string, MacroDefinition> FinalMacros()
    {
        ImmutableDictionary<string, MacroDefinition>.Builder macros = ImmutableDictionary.CreateBuilder<string, MacroDefinition>(StringComparer.Ordinal);

        foreach (string name in _table.Names)
        {
            if (!name.StartsWith(OnceMarkerPrefix, StringComparison.Ordinal)
                && _table.HistoryOf(name).LastOrDefault(c => HoldsByDefault(c.When)).Definition is { } definition)
            {
                macros[name] = definition;
            }
        }

        return macros.ToImmutable();
    }

    /// <summary><c>#error</c> に到達せず、コンパイルできる構成を返す。</summary>
    private Presence CompiledConfigurations()
    {
        Presence compiled = _records.ErrorPaths.Aggregate(Presence.Always, (all, path) => _space.And(all, path.Not()));
        return compiled.Kind == PresenceKind.Never ? Presence.Always : compiled;
    }

    private ImmutableArray<SymbolCombination> _requiredCombinations = [];

    /// <summary>並べずに固定したシンボルがある場合に、固定したシンボルの分岐にも関わる記録を加える。</summary>
    /// <remarks>固定したシンボルの分岐はこの木に入らないので、宣言されたシンボルをすべて並べて処理し直した結果から取得する。</remarks>
    private void AddWholeRecords()
    {
        if (_options.DeclaredSymbols.IsEmpty || _options.DeclaredSymbols.All(_options.BothBranchSymbols.Contains))
        {
            return;
        }

        ShaderPreprocessor whole = new(_options with { BothBranchSymbols = _options.DeclaredSymbols.Union(_options.BothBranchSymbols), IncludeCache = null });
        whole.CollectBranches(_root!);
        whole.RemoveUnconditionalRedefinitions();

        // 同時に有効なときだけ起きる再定義は、この木では見つからない。
        _records.Diagnostics.AddRange(whole._records.Diagnostics
            .Where(d => d.Id == ShaderDescriptors.MacroRedefinition.Id && !_records.Diagnostics.Exists(known => known.Id == d.Id && known.Location.Span == d.Location.Span)));

        Dictionary<string, SymbolCombination> combinations = new(StringComparer.Ordinal);

        foreach ((ShaderSyntaxToken directive, Presence path) in whole._records.Branches)
        {
            foreach (ImmutableArray<string> combination in _options.SymbolConstraints.EnumerateRequiredCombinations(whole._space.ToCondition(path)))
            {
                ImmutableArray<string> sorted = [.. combination.Order(StringComparer.Ordinal)];
                combinations.TryAdd(string.Join('\0', sorted), new SymbolCombination(sorted, directive.GetLocation()));
            }
        }

        _requiredCombinations = [.. combinations.Values];
    }

    private void CollectBranches(SourceText text)
    {
        _root = text;
        DefineInitialMacros();

        foreach (SourceText? source in (SourceText?[])[_options.Prelude, _options.LeadingText, text])
        {
            if (source is not null)
            {
                ProcessFile(source, new NodeBuilder());
            }
        }
    }

    /// <summary>トークンが、解析しているファイルに書かれたものかを判定する。</summary>
    private bool IsInRootSource(ShaderSyntaxToken token)
        => ReferenceEquals(token.Source, _root) || ReferenceEquals(token.Source, _options.LeadingText);

    /// <summary>トークンが、解析しているファイルと同じパスのファイルに書かれたものかを判定する。</summary>
    private bool IsInRootFile(ShaderSyntaxToken token)
        => string.Equals(token.Source.FilePath, _root?.FilePath, StringComparison.Ordinal);

    /// <summary>利用者が直せるファイル (解析しているファイルと、利用者のヘッダ) かを判定する。</summary>
    private bool IsUserFile(string path)
    {
        if (string.Equals(path, _root?.FilePath, StringComparison.Ordinal))
        {
            return true;
        }

        if (_options.IsUserInclude is not { } isUserInclude)
        {
            return false;
        }

        if (!_userFiles.TryGetValue(path, out bool user))
        {
            user = isUserInclude(path);
            _userFiles[path] = user;
        }

        return user;
    }

    private void Report(DiagnosticDescriptor descriptor, Location location, params object?[] arguments)
        => _records.Diagnostics.Add(Diagnostic.Create(descriptor, location, arguments));

    private void ReportError(ShaderSyntaxToken at, string message) => Report(ShaderDescriptors.PreprocessorError, at.GetLocation(), message);
}
