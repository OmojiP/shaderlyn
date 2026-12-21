using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>1 本の木からある構成の分を取り出したトークンと、その構成に固定して前処理したトークンを比較する。</summary>
/// <remarks>
/// 診断だけを比較すると、木に入らなかったコードに気付けない。
/// 条件の付け方を実装と共有すると誤りも共有するので、トークンの取り出しはここで独自に行う。
/// </remarks>
internal static class MergedTreeOracle
{
    /// <summary>値を持つシンボルの名前。</summary>
    public const string ValueName = "Q";

    private static readonly string[] s_keywords = ["_A", "_B", "_C"];
    private static readonly int[] s_values = [0, 1, 2];

    private static readonly VariantSpace s_space = CreateSpace();

    /// <summary><c>_A</c>・<c>_B</c>・<c>_C</c> の有無と <c>Q</c> の値の、すべての組み合わせ。</summary>
    private static readonly ImmutableArray<ImmutableDictionary<string, string>> s_configurations =
    [
        .. from value in s_values
           from bits in Enumerable.Range(0, 1 << s_keywords.Length)
           select s_keywords
               .Where((_, i) => (bits & (1 << i)) != 0)
               .Select(name => KeyValuePair.Create(name, "1"))
               .Append(KeyValuePair.Create(ValueName, value.ToString(CultureInfo.InvariantCulture)))
               .ToImmutableDictionary(StringComparer.Ordinal),
    ];

    /// <summary>既定の解析を行う。</summary>
    /// <param name="code">対象のコード。</param>
    /// <param name="headers">取り込めるヘッダ。</param>
    /// <returns>解析結果。</returns>
    /// <param name="cache">取り込みの展開結果。使い回す場合は、ヘッダを利用者のファイルとして扱わない。</param>
    public static ShaderCompilation Compile(string code, IReadOnlyDictionary<string, string>? headers = null, IncludeCache? cache = null)
        => Compile(code, headers, s_space, new SemanticsOptions { MaxSymbolVariants = 64, IncludeCache = cache });

    /// <summary>1 度解析して、取り込みの展開結果を保持したキャッシュを作る。</summary>
    /// <param name="code">対象のコード。</param>
    /// <param name="headers">取り込めるヘッダ。</param>
    /// <returns>キャッシュ。</returns>
    public static IncludeCache CreateFilledCache(string code, IReadOnlyDictionary<string, string> headers)
    {
        IncludeCache cache = new();
        Compile(code, headers, cache);
        return cache;
    }

    /// <summary>キーワードごとに書き分けたマクロを 1 つの文で使用するコードを解析する。</summary>
    /// <param name="count">キーワードの数。組み合わせは 2 のこの数乗になる。</param>
    /// <param name="maxVariants">構成ごとの木の数の上限。</param>
    /// <returns>解析結果と診断。</returns>
    public static (ShaderCompilation Compilation, IEnumerable<Diagnostic> Diagnostics) CompileManyKeywords(int count, int maxVariants)
    {
        (string code, string[] names) = CreateManyKeywords(count);
        VariantSpace space = names.Aggregate(VariantSpace.Empty, (all, name) => all.Union(new VariantSpace(
            [new VariantDeclaration(name, VariantSymbolKind.Compiled, null)],
            [new VariantGroup([name], RequiresOne: false)])));
        ShaderCompilation compilation = Compile(code, null, space, new SemanticsOptions { MaxSymbolVariants = maxVariants });

        return (compilation, new Core.Analysis.AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()));
    }

    private static (string Code, string[] Names) CreateManyKeywords(int count)
    {
        string[] names = [.. Enumerable.Range(0, count).Select(i => $"_K{i}")];

        return (
            string.Concat(names.Select((name, i) => $"#ifdef {name}\n#define V{i} p.x\n#else\n#define V{i} p.yx\n#endif\n"))
            + $"float F(float2 p) {{ return {string.Join(" + ", names.Select((_, i) => $"V{i}"))}; }}\n",
            names);
    }

    /// <summary><see cref="CompileManyKeywords"/> のコードの、その構成を表す木から取り出しても一致しない構成を集める。</summary>
    /// <param name="compilation">解析結果。</param>
    /// <param name="count">キーワードの数。</param>
    /// <returns>一致しない構成で有効なキーワード。</returns>
    public static IEnumerable<string> FindMismatchesOfManyKeywords(ShaderCompilation compilation, int count)
    {
        (string code, string[] names) = CreateManyKeywords(count);
        string[] divided = [.. compilation.SymbolVariants.SelectMany(v => v.EnabledSymbols).Distinct(StringComparer.Ordinal)];

        for (int bits = 0; bits < 1 << count; bits++)
        {
            ImmutableDictionary<string, string> configuration = names
                .Where((_, i) => (bits & (1 << i)) != 0)
                .ToImmutableDictionary(name => name, _ => "1", StringComparer.Ordinal);
            AnalyzedProgram? tree = compilation.Programs.Concat(compilation.SymbolVariants)
                .FirstOrDefault(p => divided.All(name => p.EnabledSymbols.Contains(name) == configuration.ContainsKey(name)));

            if (tree is null
                || !Extract(tree.Tree.PreprocessResult, configuration).SequenceEqual(Preprocess(code, null, configuration).Tokens.Select(t => t.Text)))
            {
                yield return string.Join(' ', configuration.Keys.Order(StringComparer.Ordinal));
            }
        }
    }

    /// <summary>構成ごとに、どの木から取り出しても固定した前処理と一致しないものを集める。</summary>
    /// <param name="code">対象のコード。</param>
    /// <param name="headers">取り込めるヘッダ。</param>
    /// <returns>一致しない構成の説明。すべて一致すれば空。</returns>
    public static List<string> FindMismatches(string code, IReadOnlyDictionary<string, string>? headers = null)
        => FindMismatches(Compile(code, headers), code, headers);

    /// <inheritdoc cref="FindMismatches(string, IReadOnlyDictionary{string, string}?)"/>
    /// <param name="compilation">既定の解析の結果。</param>
    public static List<string> FindMismatches(ShaderCompilation compilation, string code, IReadOnlyDictionary<string, string>? headers)
    {
        List<string> mismatches = [];

        foreach (ImmutableDictionary<string, string> configuration in s_configurations)
        {
            PreprocessResult result = Preprocess(code, headers, configuration);

            // #error に到達する構成はコンパイルできないので、比較しない。
            if (!result.ReachedErrorDirectives.IsDefaultOrEmpty)
            {
                continue;
            }

            string expected = string.Join(' ', result.Tokens.Select(t => t.Text));
            string? actual = null;

            foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
            {
                if (program.EnabledSymbols.IsDefaultOrEmpty || program.EnabledSymbols.All(s => Holds(configuration, s)))
                {
                    string text = string.Join(' ', Extract(program.Tree.PreprocessResult, configuration));
                    actual ??= text;

                    if (text == expected)
                    {
                        actual = text;
                        break;
                    }
                }
            }

            if (actual != expected)
            {
                string name = string.Join(' ', configuration.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
                mismatches.Add($"[{name}]\n  固定: {expected}\n  木:   {actual}");
            }
        }

        mismatches.AddRange(FindFalseSyntaxErrors(compilation, code, headers));
        return mismatches;
    }

    /// <summary>構成を固定した解析では起きない、構文の誤りを集める。並べ方や複製の範囲が正しくないと起きる。</summary>
    private static IEnumerable<string> FindFalseSyntaxErrors(ShaderCompilation compilation, string code, IReadOnlyDictionary<string, string>? headers)
    {
        Diagnostic[] errors = [.. compilation.Programs.Concat(compilation.SymbolVariants).SelectMany(p => p.Tree.Diagnostics).Where(d => d.Id == "CF0001")];

        if (errors.Length == 0 || HasSyntaxError(code, headers))
        {
            return [];
        }

        return errors.Select(e => $"誤った構文エラー: {e}");
    }

    /// <summary>構成を固定した解析のどれかで、構文の誤りが起きるかを判定する。</summary>
    public static bool HasSyntaxError(string code, IReadOnlyDictionary<string, string>? headers)
        => s_configurations.Any(c => CompileFixed(code, headers, c).Programs[0].Tree.Diagnostics.Any(d => d.Id == "CF0001"));

    /// <summary>構成を固定して前処理する。</summary>
    /// <param name="code">対象のコード。</param>
    /// <param name="headers">取り込めるヘッダ。</param>
    /// <param name="configuration">定義するマクロ。</param>
    /// <returns>前処理の結果。</returns>
    private static PreprocessResult Preprocess(string code, IReadOnlyDictionary<string, string>? headers, ImmutableDictionary<string, string> configuration)
        => CompileFixed(code, headers, configuration).Programs[0].Tree.PreprocessResult;

    private static ShaderCompilation CompileFixed(string code, IReadOnlyDictionary<string, string>? headers, ImmutableDictionary<string, string> configuration)
        => Compile(
            code,
            headers,
            VariantSpace.Empty,
            new SemanticsOptions { PredefinedMacros = configuration, BothBranchSymbols = [], MaxSymbolVariants = 0, FixedSymbolConfiguration = true });

    private static ShaderCompilation Compile(string code, IReadOnlyDictionary<string, string>? headers, VariantSpace space, SemanticsOptions options)
    {
        SourceText text = SourceText.From(code, "test.hlsl");

        return ShaderCompilation.Create(
            text,
            [HlslEnvironment.WholeFile(text)],
            text,
            new HlslEnvironment(new HlslEnvironmentOptions { Variants = space }),
            ShaderSourceInfo.None,
            options with
            {
                IncludeResolver = new InMemoryIncludeResolver(new Dictionary<string, string>(headers ?? ImmutableDictionary<string, string>.Empty)),
                IsUserInclude = _ => options.IncludeCache is null,
            });
    }

    /// <summary>木から、構成で有効なトークンの文字列を取り出す。</summary>
    /// <param name="result">木の前処理の結果。</param>
    /// <param name="configuration">対象の構成。</param>
    /// <returns>有効なトークンの文字列。</returns>
    private static IEnumerable<string> Extract(PreprocessResult result, ImmutableDictionary<string, string> configuration)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = result.Tokens;
        bool[] excluded = new bool[tokens.Length];

        foreach (ConditionalTokenRange range in result.ConditionalRegions)
        {
            if (range.Condition.IsUnknown || range.Condition.IsSatisfiedBy(s => Holds(configuration, s)))
            {
                continue;
            }

            Array.Fill(excluded, true, range.Start, range.Length);
        }

        for (int i = 0; i < tokens.Length; i++)
        {
            if (!excluded[i])
            {
                yield return TextIn(tokens[i], configuration);
            }
        }
    }

    /// <summary>構成での、トークンの文字列。</summary>
    /// <param name="token">対象のトークン。</param>
    /// <param name="configuration">対象の構成。</param>
    /// <returns>値が構成で変わる定数なら、その構成の値。それ以外は書かれた文字列。</returns>
    private static string TextIn(ShaderSyntaxToken token, ImmutableDictionary<string, string> configuration)
    {
        if (token.ValueSymbol is { } symbol && configuration.TryGetValue(symbol, out string? value))
        {
            return value;
        }

        if (token.ConstantMacro is not null)
        {
            foreach ((SymbolCondition condition, long constant) in token.ConstantChoices)
            {
                if (condition.IsSatisfiedBy(s => Holds(configuration, s)))
                {
                    return constant.ToString(CultureInfo.InvariantCulture);
                }
            }
        }

        // コードに書いたキーワードの名前は、文を複製せずに名前のまま残す。
        return s_keywords.Contains(token.Text) && configuration.ContainsKey(token.Text) ? "1" : token.Text;
    }

    private static bool Holds(ImmutableDictionary<string, string> configuration, string symbol)
        => VariantValues.TryParseAtom(symbol, out string? name, out int value)
            ? configuration.TryGetValue(name, out string? text) && text == value.ToString(CultureInfo.InvariantCulture)
            : configuration.ContainsKey(symbol);

    private static VariantSpace CreateSpace()
        => s_keywords.Aggregate(
            VariantSpace.ForValues(ValueName, s_values),
            (space, name) => space.Union(new VariantSpace(
                [new VariantDeclaration(name, VariantSymbolKind.Compiled, null)],
                [new VariantGroup([name], RequiresOne: false)])));
}
