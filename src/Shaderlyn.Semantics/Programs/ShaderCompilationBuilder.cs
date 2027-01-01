using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Glsl.Syntax;
using Shaderlyn.Hlsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;
using Shaderlyn.Slang;

namespace Shaderlyn.Semantics;

/// <summary>入力からセマンティックモデルを組み立てる。</summary>
/// <remarks>
/// <para>
/// 組み立てと、組み立て終えたものへの問い合わせを分ける。
/// <see cref="ShaderCompilation"/> はルールが使う型で、
/// 「このシェーダーについて何が分かっているか」に答えるのが仕事である。
/// 一方ここにあるのは、展開・構成ごとの解析・宣言の集約といった、
/// 1 度だけ行う手順である。同じ型に置くと、公開されている面が実際より広く見える。
/// </para>
/// <para>
/// <c>.shader</c> と HLSL 単体ファイルで違うのは、
/// <see cref="Build"/> へ渡すブロックの取り出し方だけである。
/// 以降の道が分かれていないので、片方だけ検査が抜けることがない。
/// </para>
/// </remarks>
internal static partial class ShaderCompilationBuilder
{
    /// <summary>取り出したコードブロックからセマンティックモデルを組み立てる。</summary>
    /// <param name="text">解析対象のソーステキスト。</param>
    /// <param name="units">解析するコンパイル単位。</param>
    /// <param name="codeText">利用者が書いた HLSL だけを残したテキスト。</param>
    /// <param name="options">実行時設定。</param>
    /// <param name="environment">環境。構成の空間の読み方と、単位ごとの設定を与える。</param>
    /// <param name="source">環境が解析したファイルそのものの情報 (ファイル全体の構文木と、その診断)。</param>
    /// <returns>構築されたセマンティックモデル。</returns>
    /// <remarks> <c>.shader</c> と HLSL 単体ファイルで違うのは、ここへ渡す単位の取り出し方だけである。以降の道が分かれていないので、片方だけ検査が抜けることがない。</remarks>
    internal static ShaderCompilation Build(
        SourceText text,
        ImmutableArray<ShaderCompilationUnit> units,
        SourceText codeText,
        SemanticsOptions? options,
        IShaderEnvironment environment,
        ShaderSourceInfo source)
    {
        options ??= SemanticsOptions.Default;

        PreprocessorOptions preprocessorOptions = environment.ConfigurePreprocessor(
            new PreprocessorOptions
            {
                IncludeResolver = options.IncludeResolver,
                PredefinedMacros = options.PredefinedMacros ?? ImmutableDictionary<string, string>.Empty,
                TokenCache = options.TokenCache,
                IncludeCache = options.IncludeCache,
                IsUserInclude = options.IsUserInclude,
            },
            options);

        ImmutableArray<AnalyzedProgram>.Builder programs = ImmutableArray.CreateBuilder<AnalyzedProgram>();
        ImmutableArray<AnalyzedProgram>.Builder variants = ImmutableArray.CreateBuilder<AnalyzedProgram>();
        SortedSet<string> unexploredSymbols = new(StringComparer.Ordinal);
        SortedDictionary<string, SymbolCombination> unexploredCombinations = new(StringComparer.Ordinal);

        DeclarationIndex index = new();
        ImmutableArray<ShaderCompilationUnit>.Builder notCompiled = ImmutableArray.CreateBuilder<ShaderCompilationUnit>();
        ImmutableArray<ErrorConfiguration>.Builder errorConfigurations = ImmutableArray.CreateBuilder<ErrorConfiguration>();

        foreach (ShaderCompilationUnit unit in units)
        {
            // このプラットフォームではコンパイルされない単位は読まない。読んでも、実在しない構成の話になる。
            if (unit.NotCompiledReason is not null)
            {
                notCompiled.Add(unit);
                continue;
            }

            // 字句解析の結果は共有しているので、展開の前に読むのは実質ただである
            // (このあとの展開が同じトークン列を使う)。
            ImmutableArray<ShaderSyntaxToken> unitTokens = options.TokenCache is { } cache
                ? cache.GetOrLex(unit.Text, out _)
                : new ShaderLexer(unit.Text).Lex(out _);

            // どの構成も、この単位のマクロ (Unity なら #pragma kernel の指定) を重ねて展開する。
            // 落とすと、そのカーネルでは決して通らない分岐を読み、誤りとして報告する。
            // 単位の中身で決まる設定 (Unity なら #pragma target、CGPROGRAM が取り込むヘッダ) は環境が与える。
            // 構成を切り替えるシンボルが単位の設定で決まることがある (Unity の UNITY_COMPILER_DXC) ので、宣言より先に読む。
            PreprocessorOptions baseOptions = environment.PrepareUnit(
                unit, unitTokens, WithExtraMacros(preprocessorOptions, unit.ExtraMacros), text.FilePath);

            // どの #ifdef で両方の分岐を残すかは、展開しながら決める。
            // そのため「どれがシンボルか」は展開が始まる前に分かっていなければならない。
            // 宣言されたシンボルは、並べるかどうかと関係なく、組の記録にも使う。
            VariantSpace declared = environment.ReadDeclaredVariants(unit, unitTokens);
            ImmutableHashSet<string> blockSymbols = declared.Symbols;
            SymbolConstraints constraints = declared.Constraints;
            ImmutableHashSet<string> environmentSymbols = [.. declared.Declarations.Where(d => d.IsEnvironment).Select(d => d.Name)];

            // このブロック自身が宣言したシンボル。ヘッダが宣言したものと区別するために覚えておく。
            ImmutableHashSet<string> ownSymbols = blockSymbols;
            ImmutableHashSet<string> includedSymbols = [];

            PreprocessorOptions blockOptions = BlockOptions(baseOptions, blockSymbols, constraints, options, environmentSymbols);

            ShaderSyntaxTree tree = ParseAllConfigurations(environment, unit, ref blockOptions, options.SyntaxTimings);

            VariantSpace treeVariants = environment.ReadVariants(unit, tree.PreprocessResult);

            // 取り込んだヘッダの宣言は、取り込んでみるまで分からない。
            // ヘッダが宣言していたなら、その分も並べる対象にして展開し直す。
            if (TryAddIncludedSymbols(tree, treeVariants, ref blockSymbols, ref constraints))
            {
                includedSymbols = blockSymbols.Except(ownSymbols);
                blockOptions = BlockOptions(baseOptions, blockSymbols, constraints, options, environmentSymbols);

                tree = ParseAllConfigurations(environment, unit, ref blockOptions, options.SyntaxTimings);
                treeVariants = environment.ReadVariants(unit, tree.PreprocessResult);
            }

            // 1 つの木に残せないシンボルは値を固定し、有効にした構成を別の木で解析する。
            HashSet<string> defaults = DefaultSymbols(baseOptions.PredefinedMacros, constraints);
            int limit = Math.Max(0, options.MaxSymbolVariants);
            ImmutableArray<SymbolCombination> candidates;
            PreprocessorOptions variantOptions;
            SymbolExpansion[] expanded;

            while (true)
            {
                ImmutableHashSet<string> divided = (options.BothBranchSymbols ?? blockSymbols).Except(blockOptions.BothBranchSymbols);
                candidates = SelectConfigurations(tree, treeVariants, text, defaults, includedSymbols, divided, limit);
                variantOptions = blockOptions with { PredefinedMacros = baseOptions.PredefinedMacros };
                expanded = ExpandSymbols(
                    environment, unit, tree.PreprocessResult, [.. candidates.Take(limit).Select(c => c.Symbols)], variantOptions, constraints, options.SyntaxTimings);

                // 固定したシンボルを有効にした構成でだけ、別のシンボルの構成が多すぎることがある。
                if (Array.Find(expanded, e => HasUnfixedDecline(e.Tree.PreprocessResult, blockOptions)).Tree is not { } exceeding)
                {
                    break;
                }

                blockOptions = FixDeclined(blockOptions, exceeding.PreprocessResult);
                tree = ParseAllConfigurations(environment, unit, ref blockOptions, options.SyntaxTimings);
                treeVariants = environment.ReadVariants(unit, tree.PreprocessResult);
            }

            DeclarationSet declarations = UniformCollector.Collect(tree.Root, environment.TypeSystem);

            AnalyzedProgram program = new(unit, tree, declarations, treeVariants)
            {
                EntryPoints = environment.ReadEntryPoints(unit, tree.PreprocessResult),
            };

            programs.Add(program);
            index.Absorb(tree, declarations, program.BlockKey, treeVariants);

            // 既定の構成が #error に到達した。その構成 (既定の木が表す構成) はコンパイルできない。
            if (!tree.PreprocessResult.ReachedErrorDirectives.IsDefaultOrEmpty)
            {
                errorConfigurations.Add(new ErrorConfiguration(program.BlockKey, [], tree.PreprocessResult.ReachedErrorDirectives, IsBaseline: true));
            }

            // 並べた分岐の中の #error は、その分岐の条件の構成だけがコンパイルできない (Unity の #if defined(_KEYWORD) / #error)。
            AddBranchErrors(errorConfigurations, program.BlockKey, [], tree.PreprocessResult, baseline: null);

            // 組は組のまま記録する。組の中のシンボルは、1 つずつなら解析していることがある。
            foreach (SymbolCombination skipped in candidates.Skip(limit))
            {
                if (skipped.Symbols.Length == 1)
                {
                    unexploredSymbols.Add(skipped.Symbols[0]);
                }
                else
                {
                    unexploredCombinations.TryAdd(string.Join(',', skipped.Symbols), skipped);
                }
            }

            foreach ((ImmutableArray<string> enabled, ShaderSyntaxTree variantTree, DeclarationSet variantDeclarations) in expanded)
            {
                // 既定の木の到達しない #error に到達した構成はコンパイルできない。エンジンもその構成をコンパイルしない (Unreal の ShouldCompilePermutation)。
                // その木を使うと、#else / #error で止めた値の木で宣言が足りないと報告していた (Unreal の SSDInjest.usf)。
                // 既定の木も到達する #error は、ここでは数えない (既定の構成として別に記録する)。
                // 使わない構成は ErrorConfigurations に記録し、到達したことを伝える (CF0104 / UN0103)。ほかの木が表す構成からも外れる (ShaderCompilation.GetTreeConfiguration)。
                // 外さないと、既定の木がその構成も表すことになり、既定の値の側にしか無い宣言を「その構成では無い」と報告していた
                // (Unreal の PostProcessHistogram.usf。BILATERAL_GRID == 1 の木は、値の分からないマクロのために #error に到達する)。
                if (ReachesNewError(variantTree.PreprocessResult, tree.PreprocessResult))
                {
                    errorConfigurations.Add(new ErrorConfiguration(
                        program.BlockKey, enabled, NewErrors(variantTree.PreprocessResult, tree.PreprocessResult), IsBaseline: false));
                    continue;
                }

                AddBranchErrors(errorConfigurations, program.BlockKey, enabled, variantTree.PreprocessResult, tree.PreprocessResult);

                VariantSpace variantSpace = environment.ReadVariants(unit, variantTree.PreprocessResult);
                index.Absorb(variantTree, variantDeclarations, program.BlockKey, variantSpace);

                variants.Add(new AnalyzedProgram(unit, variantTree, variantDeclarations, variantSpace)
                {
                    EnabledSymbols = enabled,
                    FixedCondition = FixedCondition(variantTree, enabled, variantOptions, constraints, blockSymbols),
                });
            }
        }

        index.Complete(text.FilePath, options.FixedSymbolConfiguration, environment.IsNeverPredefined);

        ImmutableArray<ShaderSyntaxToken> codeTokens = new ShaderLexer(codeText).Lex(out _);

        return new ShaderCompilation(
            text,
            source,
            environment,
            programs.ToImmutable(),
            index.UniformsByName,
            index.DeclarationCounts,
            index.InactiveIdentifiers,
            index.UnanalyzedIdentifiers,
            [.. index.IncludePaths],
            [.. index.UnresolvedIncludes],
            codeText,
            codeTokens,
            variants.ToImmutable(),
            [.. unexploredSymbols],
            [.. unexploredCombinations.Values])
        {
            IsUserInclude = ExcludeImportedModules(options.IsUserInclude, programs),
            DescribeUnresolvedInclude = options.DescribeUnresolvedInclude,
            IsFixedSymbolConfiguration = options.FixedSymbolConfiguration,
            NotCompiledUnits = notCompiled.ToImmutable(),
            ErrorConfigurations = errorConfigurations.ToImmutable(),
            InactiveIdentifiersByBlock = index.InactiveIdentifiersByBlock.ToFrozenDictionary(
                pair => pair.Key,
                pair => pair.Value.ToFrozenSet(StringComparer.Ordinal)),
        };
    }

    /// <summary>解析したコードブロックから集めた索引。</summary>
    /// <remarks>
    /// <para>
    /// 1 つの <c>.shader</c> の中身は、何度も別々に解析される。
    /// Pass ごとに共通コード片を差し込んで展開し直し、
    /// さらにシンボル構成ごとに展開し直す。
    /// どの解析結果からも同じ索引へ積み上げる必要がある。
    /// </para>
    /// <para>
    /// 積み上げ先をまとめて 1 つの型にしておかないと、
    /// 構築の手続きが 7 つの入れ物を抱えたまま長くなり、
    /// どれをどこで更新しているのかが読めなくなる。
    /// </para>
    /// </remarks>
    private sealed class DeclarationIndex
    {
        /// <summary>名前ごとの uniform 宣言。</summary>
        public Dictionary<string, List<UniformSymbol>> UniformsByName { get; } = new(StringComparer.Ordinal);

        /// <summary>名前ごとの宣言の数。</summary>
        public Dictionary<string, int> DeclarationCounts { get; } = new(StringComparer.Ordinal);

        /// <summary>解析したコードに現れない場所に現れた識別子。「見つからない」を根拠にする検査を見送る根拠になる。</summary>
        /// <remarks>
        /// <see cref="UnanalyzedIdentifiers"/> に、呼び出されなかったマクロの本体に現れた名前を足したもの。
        /// <see cref="Complete"/> を呼ぶまでは揃っていない。
        /// </remarks>
        public HashSet<string> InactiveIdentifiers => _all.Inactive;

        /// <summary>どの構成でも解析されなかった非活性領域に現れた識別子。</summary>
        /// <remarks><see cref="Complete"/> を呼ぶまでは揃っていない。</remarks>
        public HashSet<string> UnanalyzedIdentifiers => _all.Unanalyzed;

        /// <summary>コードブロックごとの、解析したコードに現れない場所に現れた識別子 (<see cref="InactiveIdentifiers"/> のブロック版)。</summary>
        /// <remarks>
        /// 別々にコンパイルされるブロック (Pass、カーネル) の読み飛ばしを混ぜないためにある。
        /// ある Pass の非活性領域に名前があっても、別の Pass の構成でその名前が現れることにはならない。
        /// <see cref="Complete"/> を呼ぶまでは揃っていない。
        /// </remarks>
        public Dictionary<(int Start, string? Kernel), HashSet<string>> InactiveIdentifiersByBlock { get; } = [];

        /// <summary>シェーダー全体の読み飛ばし。</summary>
        private readonly SkippedNames _all = new();

        /// <summary>コードブロックごとの読み飛ばし。</summary>
        private readonly Dictionary<(int Start, string? Kernel), SkippedNames> _byBlock = [];

        /// <summary>現れた <c>#include</c> のパス。解決の成否は問わない。</summary>
        public SortedSet<string> IncludePaths { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>解決できなかった <c>#include</c> のパス。</summary>
        public SortedSet<string> UnresolvedIncludes { get; } = new(StringComparer.Ordinal);

        /// <summary>解析結果 1 つ分を索引へ取り込む。</summary>
        /// <param name="tree">解析して得た構文木。</param>
        /// <param name="declarations">その構成で見つかった宣言。</param>
        /// <param name="block">その木のコードブロックの鍵 (<see cref="AnalyzedProgram.BlockKey"/>)。</param>
        /// <param name="variants">その木から読んだ構成の空間。</param>
        public void Absorb(ShaderSyntaxTree tree, DeclarationSet declarations, (int Start, string? Kernel) block, VariantSpace variants)
        {
            foreach (UniformSymbol uniform in declarations.Uniforms)
            {
                // 同名の uniform が複数のブロックに現れるのは普通である
                // (共通コード片が各 Pass へ差し込まれるため)。すべて保持する。
                if (!UniformsByName.TryGetValue(uniform.Name, out List<UniformSymbol>? group))
                {
                    group = UniformsByName[uniform.Name] = [];
                }

                group.Add(uniform);
                DeclarationCounts[uniform.Name] = DeclarationCounts.GetValueOrDefault(uniform.Name) + 1;
            }

            _all.Add(tree, variants);

            if (!_byBlock.TryGetValue(block, out SkippedNames? forBlock))
            {
                forBlock = new SkippedNames();
                _byBlock[block] = forBlock;
            }

            forBlock.Add(tree, variants);

            IncludePaths.UnionWith(tree.PreprocessResult.ResolvedIncludes);
            IncludePaths.UnionWith(tree.PreprocessResult.UnresolvedIncludes);
            UnresolvedIncludes.UnionWith(tree.PreprocessResult.UnresolvedIncludes);
        }

        /// <summary>すべての構成を取り込んだあとで、どの構成でも解析されなかった場所の名前を確定する。</summary>
        /// <param name="filePath">解析しているファイルのパス。</param>
        /// <param name="fixedConfiguration">
        /// <param name="isNeverPredefined">コードに定義が存在しない名前が、環境からも定義されないか。</param>
        /// シンボルの構成を 1 つに固定した解析かどうか (<see cref="SemanticsOptions.FixedSymbolConfiguration"/>)。
        /// </param>
        /// <remarks>
        /// 別構成で同じファイルの同じ位置に展開後のトークンがあれば、解析済みとする。
        /// マクロ展開で生じたトークンは呼び出し位置を持つため除く。
        /// 位置で比較し、無関係な同名変数の診断まで抑制されるのを防ぐ。
        /// </remarks>
        public void Complete(string filePath, bool fixedConfiguration, Func<string, bool> isNeverPredefined)
        {
            _all.Complete(filePath, fixedConfiguration, isNeverPredefined);

            foreach (((int Start, string? Kernel) block, SkippedNames names) in _byBlock)
            {
                names.Complete(filePath, fixedConfiguration, isNeverPredefined);
                InactiveIdentifiersByBlock[block] = names.Inactive;
            }
        }
    }

    /// <summary>解析した木のどれにも現れず、読み飛ばした場所やマクロの本体にだけ現れた名前を集める。</summary>
    /// <remarks>シェーダー全体の分と、コードブロックごとの分を同じ手順で作る (<see cref="DeclarationIndex"/>)。</remarks>
    private sealed partial class SkippedNames
    {
        /// <summary>取り込んだ解析結果。読み飛ばした位置を、別の構成が解析したかを確認するのに使う。</summary>
        private readonly List<(ShaderSyntaxTree Tree, VariantSpace Variants)> _trees = [];

        /// <summary>解析しているファイル自身と、利用者が書いたヘッダの非活性領域に現れた識別子。ファイルと開始位置から名前を引く。</summary>
        private readonly Dictionary<(string File, int Start), string> _skippedRootIdentifiers = [];

        /// <summary>どの構成でも解析されなかった非活性領域に現れた識別子。</summary>
        public HashSet<string> Unanalyzed { get; } = new(StringComparer.Ordinal);

        /// <summary><see cref="Unanalyzed"/> に、呼び出されなかったマクロの本体に現れた名前を足したもの。</summary>
        public HashSet<string> Inactive { get; } = new(StringComparer.Ordinal);

        /// <summary>非活性領域に書かれた <c>#define</c> の名前。別の条件では定義されることがある。</summary>
        private readonly HashSet<string> _skippedDefinitions = new(StringComparer.Ordinal);

        /// <summary>解析結果 1 つ分を取り込む。</summary>
        /// <param name="tree">解析して得た構文木。</param>
        /// <param name="variants">その木から読んだ構成の空間。</param>
        public void Add(ShaderSyntaxTree tree, VariantSpace variants)
        {
            _trees.Add((tree, variants));

            // 取り込んだファイルの読み飛ばしは、取り込み結果の使い回しが名前しか持たないので、名前のまま数える。
            // 解析しているファイル自身のものは位置で持ち、Complete で別の構成が解析したかを確かめる。
            PreprocessResult result = tree.PreprocessResult;

            if (!result.SkippedIncludedIdentifiers.IsDefaultOrEmpty)
            {
                Unanalyzed.UnionWith(result.SkippedIncludedIdentifiers);
            }

            // 受け付ける構文だが、まだ構文木にしない宣言 (HLSL 2021 の template など) の名前。
            // 読み飛ばした分岐の名前と同じく、宣言が無いと言い切る根拠にしない。
            Unanalyzed.UnionWith(tree.UnanalyzedIdentifiers.Select(token => token.Text));

            if (!result.SkippedRootIdentifiers.IsDefaultOrEmpty)
            {
                // 列挙型の名前で修飾する列挙子は、修飾しない名前の宣言にならない。
                IReadOnlyList<(int Start, int End)> qualified = tree.Language is SlangLanguageOptions slang ? ScopedEnumerators(tree.Text.ToString(), slang.UnscopedEnums) : [];

                foreach (ShaderSyntaxToken token in result.SkippedRootIdentifiers)
                {
                    if (!qualified.Any(q => q.Start <= token.Span.Start && token.Span.Start < q.End))
                    {
                        _skippedRootIdentifiers[(token.Source.FilePath, token.Span.Start)] = token.Text;
                    }
                }
            }

            // 利用者が書いたヘッダも位置で持つ。#ifdef _A の中で定義したマクロの本体は、_A の木で検査されている。
            if (!result.SkippedUserHeaderIdentifiers.IsDefaultOrEmpty)
            {
                foreach (ShaderSyntaxToken token in result.SkippedUserHeaderIdentifiers)
                {
                    _skippedRootIdentifiers[(token.Source.FilePath, token.Span.Start)] = token.Text;
                }
            }

            CollectSkippedDefinitions(result.SkippedRootIdentifiers);
            CollectSkippedDefinitions(result.SkippedUserHeaderIdentifiers);
            CollectMacroBodyIdentifiers(result.Macros, Inactive);
        }

        private void CollectSkippedDefinitions(ImmutableArray<ShaderSyntaxToken> skipped)
        {
            for (int i = 0; !skipped.IsDefault && i + 1 < skipped.Length; i++)
            {
                if (skipped[i].Text == "define")
                {
                    _skippedDefinitions.Add(skipped[i + 1].Text);
                }
            }
        }

        /// <summary>Slang の、列挙型の名前で修飾する必要がある列挙子の範囲。</summary>
        private static List<(int Start, int End)> ScopedEnumerators(string text, bool unscoped)
            => [.. ScopedEnum().Matches(text)
                .Where(m => m.Groups["class"].Success || !(unscoped || m.Groups["attribute"].Success))
                .Select(m => (m.Groups["body"].Index, m.Groups["body"].Index + m.Groups["body"].Length))];

        [GeneratedRegex(@"(?<attribute>\[\s*UnscopedEnum\s*\]\s*)?\benum\s+(?<class>class\s+)?\w+\s*(:\s*\w+\s*)?\{(?<body>[^{}]*)\}", RegexOptions.CultureInvariant)]
        private static partial Regex ScopedEnum();

        /// <summary>すべての構成を取り込んだあとで、どの構成でも解析されなかった場所の名前を確定する。</summary>
        /// <param name="filePath">解析しているファイルのパス。</param>
        /// <param name="fixedConfiguration">シンボルの構成を 1 つに固定した解析かどうか。</param>
        /// <param name="isNeverPredefined">コードに定義が存在しない名前が、環境からも定義されないか。</param>
        public void Complete(string filePath, bool fixedConfiguration, Func<string, bool> isNeverPredefined)
        {
            ForgetUncompiledRegions(isNeverPredefined);

            if (fixedConfiguration)
            {
                ForgetSymbolExcludedRegions(filePath);
            }

            if (_skippedRootIdentifiers.Count > 0)
            {
                foreach ((ShaderSyntaxTree tree, _) in _trees)
                {
                    // その構成で処理した #define の名前も、解析された位置である。
                    // #ifdef _B の中の #define EXTRA 1 は、_B の木で定義されている。
                    // 名前はコードのトークンとしては現れないので、これを数えないと
                    // 「どの構成でも解析しなかった領域の名前」として、どこで使っても宣言済みになる。
                    foreach (MacroDefinition macro in tree.PreprocessResult.Macros.Values)
                    {
                        if (!macro.NameToken.IsFromMacroExpansion)
                        {
                            _skippedRootIdentifiers.Remove((macro.NameToken.Source.FilePath, macro.NameToken.Span.Start));
                        }
                    }

                    foreach (ShaderSyntaxToken token in tree.PreprocessResult.Tokens)
                    {
                        // 利用者が書いたマクロの本体から来たトークンも、
                        // 本体の位置が解析されたことを表す。展開されて初めて中身が検査される。
                        if (token.MacroDefinitionSpan is { } definition)
                        {
                            if (token.MacroDefinitionSource is { } source)
                            {
                                _skippedRootIdentifiers.Remove((source.FilePath, definition.Start));
                            }

                            continue;
                        }

                        if (!token.IsFromMacroExpansion)
                        {
                            _skippedRootIdentifiers.Remove((token.Source.FilePath, token.Span.Start));
                        }
                    }

                    if (_skippedRootIdentifiers.Count == 0)
                    {
                        break;
                    }
                }

                Unanalyzed.UnionWith(_skippedRootIdentifiers.Values);
            }

            Inactive.UnionWith(Unanalyzed);
        }

        /// <summary>どの構成でもコンパイルされない分岐の名前を、解析しなかった名前から除く。</summary>
        /// <remarks>
        /// 条件に名前が存在しない分岐 (<c>#if 0</c>) と、条件の名前がどれもマクロとして定義されることのない分岐が対象。
        /// </remarks>
        private void ForgetUncompiledRegions(Func<string, bool> isNeverPredefined)
        {
            if (_skippedRootIdentifiers.Count == 0)
            {
                return;
            }

            bool knowsDefinitions = _trees.All(t => t.Tree.PreprocessResult.UnresolvedIncludes.IsDefaultOrEmpty);
            Dictionary<string, bool> known = new(StringComparer.Ordinal);
            HashSet<string> included = [.. _trees.SelectMany(t => t.Tree.PreprocessResult.SkippedIncludedIdentifiers is { IsDefault: false } names ? names : [])];
            HashSet<Location> forgotten = [];

            foreach ((ShaderSyntaxTree tree, _) in _trees)
            {
                PreprocessResult result = tree.PreprocessResult;

                foreach (InactiveRegion region in result.InactiveRegions.IsDefault ? result.UserHeaderInactiveRegions : result.InactiveRegions.Concat(result.UserHeaderInactiveRegions))
                {
                    if (!region.ConditionSymbols.IsDefault && region.ConditionSymbols.All(IsNeverDefined) && forgotten.Add(region.Location))
                    {
                        foreach ((string File, int Start) key in _skippedRootIdentifiers.Keys
                                     .Where(key => region.Location.Span.Contains(key.Start) && string.Equals(key.File, region.Location.FilePath, StringComparison.Ordinal))
                                     .ToList())
                        {
                            _skippedRootIdentifiers.Remove(key);
                        }
                    }
                }
            }

            bool IsNeverDefined(string name)
            {
                if (!known.TryGetValue(name, out bool never))
                {
                    known[name] = never = knowsDefinitions
                        && isNeverPredefined(name)
                        && !_skippedDefinitions.Contains(name)
                        && !included.Contains(name)
                        && _trees.All(t => !t.Variants.IsDeclared(name) && !t.Tree.PreprocessResult.Macros.ContainsKey(name));
                }

                return never;
            }
        }

        /// <summary>シンボルだけで外れた分岐の名前を、見えていない名前から外す。</summary>
        /// <param name="filePath">解析しているファイルのパス。</param>
        /// <remarks>
        /// 構成を固定した解析では、その分岐はこの構成でコンパイルされないコードである。
        /// 外れた範囲は、条件に書かれた名前がすべて宣言されたシンボルであるものに限る。
        /// 環境の条件 (<c>SHADER_API_*</c>) が混ざる範囲は、構成を固定しても値が分からない。
        /// </remarks>
        private void ForgetSymbolExcludedRegions(string filePath)
        {
            foreach ((ShaderSyntaxTree tree, VariantSpace variants) in _trees)
            {
                PreprocessResult result = tree.PreprocessResult;

                if (result.InactiveRegions.IsDefaultOrEmpty)
                {
                    continue;
                }

                ImmutableHashSet<string> declared = variants.Symbols;

                foreach (InactiveRegion region in result.InactiveRegions)
                {
                    if (region.ConditionSymbols.IsDefaultOrEmpty
                        || !region.ConditionSymbols.All(declared.Contains)
                        || !string.Equals(region.Location.FilePath, filePath, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    TextSpan span = region.Location.Span;

                    foreach ((string File, int Start) key in _skippedRootIdentifiers.Keys
                                 .Where(key => string.Equals(key.File, filePath, StringComparison.Ordinal) && span.Contains(key.Start))
                                 .ToList())
                    {
                        _skippedRootIdentifiers.Remove(key);
                    }
                }
            }
        }
    }

    /// <summary>利用者のヘッダかを決める手続きから、import で取り込んだモジュール (Slang) のファイルを除く。</summary>
    /// <param name="isUserInclude">元の手続き。</param>
    /// <param name="programs">プログラム。取り込みの記録から、モジュールのファイルを引く。</param>
    /// <returns>モジュールのファイルを除いた手続き。モジュールが無ければ元のまま。</returns>
    /// <remarks>モジュールは、それぞれ単独で解析するファイルである。取り込む側の解析で、モジュールの中に指摘を出さない(関数の本体は読んでいないので、戻り値の無い経路などを誤って報告する)。</remarks>
    private static Func<string, bool>? ExcludeImportedModules(Func<string, bool>? isUserInclude, ImmutableArray<AnalyzedProgram>.Builder programs)
    {
        HashSet<string> modules = new(
            programs.SelectMany(p => p.Tree.PreprocessResult.Includes)
                .Where(i => i.Directive == "import" && i.ResolvedFilePath is not null)
                .Select(i => i.ResolvedFilePath!),
            StringComparer.OrdinalIgnoreCase);

        return isUserInclude is null || modules.Count == 0
            ? isUserInclude
            : path => !modules.Contains(path) && !modules.Contains(Path.GetFullPath(path)) && isUserInclude(path);
    }

    /// <summary>1 つの木に残していないシンボルについて、別の木で解析する構成を選ぶ。</summary>
    /// <param name="tree">既定の構成での解析結果。</param>
    /// <param name="variants">その木から読んだ構成の空間。</param>
    /// <param name="text">解析対象のソーステキスト。</param>
    /// <param name="defaults">既定の構成で定義するシンボル。1 つだけ有効にした構成は既定の構成と同じなので作らない。</param>
    /// <param name="includedSymbols">取り込んだヘッダ自身が宣言したシンボル。</param>
    /// <param name="divided">構成が多すぎるために、1 つの木に残さず固定したシンボル。</param>
    /// <param name="limit">解析する構成の数の上限。</param>
    /// <returns>優先する順に並べた構成。上限を超えた分は、解析しなかった構成として報告する。</returns>
    /// <remarks>
    /// 1 つの木に残したシンボルは、どの構成の木でも残るので、構成には含めない。
    /// 実行のたびに変わらないよう、同じ優先度では名前順に並べる。
    /// </remarks>
    private static ImmutableArray<SymbolCombination> SelectConfigurations(
        ShaderSyntaxTree tree,
        VariantSpace variants,
        SourceText text,
        HashSet<string> defaults,
        ImmutableHashSet<string> includedSymbols,
        ImmutableHashSet<string> divided,
        int limit)
    {
        PreprocessResult result = tree.PreprocessResult;
        HashSet<string> merged = [.. result.MergedSymbols.IsDefault ? [] : result.MergedSymbols];
        bool IsCandidate(string symbol) => variants.Symbols.Contains(symbol) && !merged.Contains(symbol) && !defaults.Contains(symbol);

        SortedSet<string> singles = new(divided.Where(IsCandidate), StringComparer.Ordinal);
        SortedSet<string> fromIncluded = new(StringComparer.Ordinal);

        foreach (ShaderSyntaxToken token in result.ConditionalIdentifiers.Where(t => !t.IsFromMacroExpansion))
        {
            // 値を持つシンボルは、条件には名前 (QUALITY) で書かれる。候補は値の条件 (QUALITY==2) である。
            IEnumerable<string> symbols = variants.ValueSymbols.TryGetValue(token.Text, out ImmutableArray<int> values)
                ? values.Select(value => VariantValues.Atom(token.Text, value))
                : [token.Text];

            // ヘッダの条件は、そのヘッダ自身が宣言したシンボルのものだけを後ろに置く。
            // このファイルが宣言したシンボルの条件はヘッダ側に大量にあり、全部を候補にすると 1 ブロックで数十件になる。
            foreach (string symbol in symbols.Where(IsCandidate))
            {
                if (string.Equals(token.Source.FilePath, text.FilePath, StringComparison.Ordinal))
                {
                    singles.Add(symbol);
                }
                else if (includedSymbols.Contains(symbol))
                {
                    fromIncluded.Add(symbol);
                }
            }
        }

        fromIncluded.ExceptWith(singles);

        // 1 つずつの構成を先に置く。上限に達したときに落ちるのは組のほうになる。
        List<SymbolCombination> candidates =
        [
            .. singles.Select(symbol => Locate([symbol])),
            .. RequiredConfigurations(result, variants, merged, defaults, text.FilePath).Where(c => c.Symbols.Length > 1 || !singles.Contains(c.Symbols[0])),
            .. fromIncluded.Select(symbol => Locate([symbol])),
        ];

        // 固定したシンボルは 1 つの文の中で一緒に使用しているので、条件に書かれていない組も解析する。
        // 組の数は指数的に増えるので、解析しない組は 1 つだけ報告する。
        int remaining = Math.Max(1, limit + 1 - candidates.Count);
        candidates.AddRange(CombinationsOf([.. divided.Where(IsCandidate).Order(StringComparer.Ordinal)])
            .Where(symbols => variants.Constraints.IsPossible(RequireAll(symbols)))
            .Take(remaining)
            .Select(Locate));

        return [.. candidates.DistinctBy(c => string.Join(',', c.Symbols), StringComparer.Ordinal)];

        // このファイルの最後の条件の位置を付ける。条件がヘッダにしか存在しなければ、宣言の位置を付ける。
        SymbolCombination Locate(ImmutableArray<string> symbols) => new(
            symbols,
            variants.Declarations
                .Where(d => symbols.Contains(d.Name))
                .Select(d => d.Location)
                .OfType<Location>()
                .Concat(result.ConditionalIdentifiers.Where(t => symbols.Contains(t.Text)).Select(t => t.GetLocation()))
                .LastOrDefault(location => string.Equals(location.FilePath, text.FilePath, StringComparison.Ordinal)) ?? Location.Create(text, new TextSpan(0, 0)));
    }

    /// <summary>シンボルを 2 つ以上含む組を、小さい組から順に列挙する。</summary>
    private static IEnumerable<ImmutableArray<string>> CombinationsOf(ImmutableArray<string> symbols)
    {
        return Enumerable.Range(2, Math.Max(0, symbols.Length - 1)).SelectMany(size => Choose(0, size));

        IEnumerable<ImmutableArray<string>> Choose(int start, int size)
            => size == 0
                ? [[]]
                : Enumerable.Range(start, Math.Max(0, symbols.Length - start - size + 1))
                    .SelectMany(first => Choose(first + 1, size - 1).Select(rest => rest.Insert(0, symbols[first])));
    }

    /// <summary>条件に書かれた論理積を満たすための構成を選ぶ。</summary>
    /// <remarks>入力ファイルの条件を取り込み先より優先し、同じ優先度ではシンボル名で順序を固定する。</remarks>
    private static IEnumerable<SymbolCombination> RequiredConfigurations(
        PreprocessResult result,
        VariantSpace variants,
        HashSet<string> merged,
        HashSet<string> defaults,
        string filePath)
        => (result.RequiredSymbolCombinations.IsDefault ? [] : result.RequiredSymbolCombinations)
            .Where(c => c.Symbols.All(variants.Symbols.Contains) && variants.Constraints.IsPossible(RequireAll(c.Symbols)))
            .Select(c => c with { Symbols = [.. c.Symbols.Where(symbol => !merged.Contains(symbol) && !defaults.Contains(symbol))] })
            .Where(c => !c.Symbols.IsEmpty)
            .OrderBy(c => string.Equals(c.Location.FilePath, filePath, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(c => string.Join(',', c.Symbols), StringComparer.Ordinal);

    /// <summary>すべてのシンボルが定義されている、という条件を作る。</summary>
    /// <param name="symbols">対象のシンボル。</param>
    /// <returns>作った条件。</returns>
    private static SymbolCondition RequireAll(ImmutableArray<string> symbols)
        => symbols.Aggregate(SymbolCondition.Always, (condition, symbol) => condition.And(SymbolCondition.Symbol(symbol)));

    /// <summary>取り込んだヘッダが宣言したシンボルを、並べる対象に足す。</summary>
    /// <param name="tree">1 度目の展開の結果。</param>
    /// <param name="variants">1 度目の展開の結果から読んだ構成の空間。取り込んだヘッダの宣言も含む。</param>
    /// <param name="blockSymbols">並べる対象のシンボル。足した結果を書き戻す。</param>
    /// <param name="constraints">宣言から分かる構成の制約。ヘッダの宣言も見たものを書き戻す。</param>
    /// <returns>足したものがあり、展開し直す価値があるかどうか。</returns>
    /// <remarks>
    /// ヘッダの <c>#pragma</c> は初回の前処理で判明する。
    /// そこで宣言したシンボルが実際に条件で参照される場合だけ再展開する。
    /// 宣言の排他制約も再取得し、実在しない構成を避ける。
    /// </remarks>
    private static bool TryAddIncludedSymbols(
        ShaderSyntaxTree tree,
        VariantSpace variants,
        ref ImmutableHashSet<string> blockSymbols,
        ref SymbolConstraints constraints)
    {
        PreprocessResult result = tree.PreprocessResult;
        ImmutableHashSet<string> known = blockSymbols;
        ImmutableHashSet<string> declared = variants.Symbols;

        if (declared.All(known.Contains))
        {
            return false;
        }

        if (!result.ConditionalIdentifiers.Any(t => declared.Contains(t.Text) && !known.Contains(t.Text)))
        {
            return false;
        }

        blockSymbols = known.Union(declared);
        constraints = variants.Constraints;
        return true;
    }

    /// <summary>コードブロックを展開する設定を作る。</summary>
    /// <param name="baseOptions">このブロックのマクロを重ねた設定。</param>
    /// <param name="blockSymbols">並べる対象のシンボル。</param>
    /// <param name="constraints">宣言から分かる構成の制約。</param>
    /// <param name="options">実行時設定。</param>
    /// <param name="environmentSymbols">Unity がコンパイルのときに定義するシンボル (<see cref="VariantDeclaration.IsEnvironment"/>)。キーワードではないので、指定によらず両方の分岐を並べる。</param>
    /// <returns>作った設定。</returns>
    /// <remarks> <c>_</c> の無い <c>multi_compile</c> の行は、既定の構成でも先頭のシンボルを定義する。「どれも無い」構成は実在しない。</remarks>
    private static PreprocessorOptions BlockOptions(
        PreprocessorOptions baseOptions,
        ImmutableHashSet<string> blockSymbols,
        SymbolConstraints constraints,
        SemanticsOptions options,
        ImmutableHashSet<string> environmentSymbols)
        => baseOptions with
        {
            PredefinedMacros = ConfigurationMacros(baseOptions.PredefinedMacros, [], constraints),
            BothBranchSymbols = options.BothBranchSymbols?.Union(environmentSymbols) ?? blockSymbols,
            DeclaredSymbols = blockSymbols,

            ValueSymbols = VariantValues.Collect(blockSymbols),
            SymbolConstraints = constraints,

            // HLSL でない場合と、値によって型が変わる位置で使用した名前は、展開してから外す (ParseAllConfigurations)。
            ConstantMacros = true,
        };

    /// <summary>このブロックだけで定義されるマクロを重ねた複製を返す。</summary>
    /// <param name="options">元の設定。</param>
    /// <param name="extra">重ねるマクロ。無い場合は <see langword="null"/>。</param>
    /// <returns>重ねた設定。重ねるものが無ければ元の設定。</returns>
    /// <remarks>
    /// <c>#pragma kernel</c> がカーネルごとに並べたマクロがここへ来る。
    /// ブロック側が勝つ。 カーネルの指定は
    /// そのカーネルをコンパイルするときの事実であり、
    /// コマンドラインの既定より具体的である。
    /// </remarks>
    private static PreprocessorOptions WithExtraMacros(
        PreprocessorOptions options,
        ImmutableDictionary<string, string>? extra)
    {
        if (extra is not { Count: > 0 })
        {
            return options;
        }

        ImmutableDictionary<string, string> macros = options.PredefinedMacros;

        foreach ((string name, string value) in extra)
        {
            macros = macros.SetItem(name, value);
        }

        return options with { PredefinedMacros = macros };
    }

    /// <summary>構成ごとの値を持つリテラルとして残したマクロとシンボルのうち、値によって型が変わる位置で使用したものを集める。</summary>
    /// <param name="tree">展開した木。</param>
    /// <returns>値ごとに文を複製する必要がある名前。</returns>
    /// <remarks>型の引数と、テンプレートの宣言の中と、条件ごとに複数回宣言した構造体のフィールドの長さを対象とする。</remarks>
    private static HashSet<string> ConstantMacrosNotInOneTree(ShaderSyntaxTree tree)
    {
        HashSet<string> excluded = new(StringComparer.Ordinal);

        ShaderSyntaxNode[] nodes = [.. tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>()];

        foreach (TypeSyntax type in nodes.OfType<TypeSyntax>())
        {
            foreach (ShaderSyntaxToken token in type.TemplateArguments)
            {
                if ((token.ConstantMacro ?? token.ValueSymbol) is { } macro)
                {
                    excluded.Add(macro);
                }
            }
        }

        foreach (ShaderSyntaxToken token in nodes.OfType<TemplateDeclarationSyntax>().SelectMany(t => t.DescendantTokens()))
        {
            if ((token.ConstantMacro ?? token.ValueSymbol) is { } macro)
            {
                excluded.Add(macro);
            }
        }

        HashSet<string> repeated =
        [
            .. nodes.OfType<StructDeclarationSyntax>().GroupBy(s => s.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key),
        ];

        foreach (StructDeclarationSyntax structure in nodes.OfType<StructDeclarationSyntax>().Where(s => repeated.Contains(s.Name)))
        {
            foreach (ShaderSyntaxToken token in structure.Fields.SelectMany(f => f.Variables).SelectMany(v => v.AllArrayRanks))
            {
                if ((token.ConstantMacro ?? token.ValueSymbol) is { } macro)
                {
                    excluded.Add(macro);
                }
            }
        }

        return excluded;
    }

    /// <summary>1 つの構成で展開した結果 1 件分。</summary>
    /// <param name="EnabledSymbols">有効にしたシンボル。</param>
    /// <param name="Tree">展開して得た構文木。</param>
    /// <param name="Declarations">その構成で見つかった宣言。</param>
    private readonly record struct SymbolExpansion(
        ImmutableArray<string> EnabledSymbols,
        ShaderSyntaxTree Tree,
        DeclarationSet Declarations);

    /// <summary>構成ごとに独立して展開し、候補と同じ順序で結果を返す。</summary>
    /// <remarks>複数の構成は並行に処理する。宣言の索引や診断が処理順に左右されないよう、結果は入力の添字へ書き戻す。</remarks>
    private static SymbolExpansion[] ExpandSymbols(
        IShaderEnvironment environment,
        ShaderCompilationUnit unit,
        PreprocessResult baseline,
        ImmutableArray<ImmutableArray<string>> configurations,
        PreprocessorOptions options,
        SymbolConstraints constraints,
        ISyntaxTimingRecorder? syntaxTimings)
    {
        SymbolExpansion[] results = new SymbolExpansion[configurations.Length];

        if (configurations.Length == 0)
        {
            return results;
        }

        if (configurations.Length == 1)
        {
            results[0] = Expand(environment, unit, baseline, configurations[0], options, constraints, syntaxTimings);
            return results;
        }

        Parallel.For(
            0,
            configurations.Length,
            i => results[i] = Expand(environment, unit, baseline, configurations[i], options, constraints, syntaxTimings));

        return results;
    }

    /// <summary>構成 1 つ分の定義済みマクロを作る。</summary>
    /// <param name="predefined">構成に関わらず定義するマクロ。</param>
    /// <param name="enabledSymbols">有効にするシンボル。</param>
    /// <param name="constraints">宣言から分かる構成の制約。</param>
    /// <returns>作ったマクロ。</returns>
    /// <remarks>
    /// どれか 1 つが必ず有効な行は、どれも有効にしていなければ先頭を定義する。
    /// <c>#pragma multi_compile MODE_A MODE_B</c> で <c>MODE_B</c> を有効にした構成は <c>MODE_A</c> を定義せず、
    /// どちらも選んでいない構成は <c>MODE_A</c> を定義する。
    /// 定義しないと、Unity がコンパイルしない「どちらも無い」構成を解析することになる。
    /// どれを選んでも実在する構成の 1 つなので、宣言に書かれた先頭を選ぶ。
    /// </remarks>
    private static ImmutableDictionary<string, string> ConfigurationMacros(
        ImmutableDictionary<string, string> predefined,
        ImmutableArray<string> enabledSymbols,
        SymbolConstraints constraints)
    {
        ImmutableDictionary<string, string> macros = predefined;

        foreach (string symbol in enabledSymbols)
        {
            macros = Define(macros, symbol);
        }

        foreach (ImmutableArray<string> group in constraints.RequiredGroups)
        {
            if (!group.Any(symbol => IsDefinedBy(macros, symbol)))
            {
                macros = Define(macros, group[0]);
            }
        }

        return ResolveExcludedValues(macros, enabledSymbols, constraints);
    }

    /// <summary>有効にした値の条件と同時には成り立たない、別の名前の今の値を、両立する値に替える。</summary>
    /// <param name="macros">構成のマクロ。</param>
    /// <param name="enabledSymbols">有効にしたシンボル。</param>
    /// <param name="constraints">宣言から分かる構成の制約。</param>
    /// <returns>替えたマクロ。</returns>
    /// <remarks>
    /// 制約から同じ名前の候補値を列挙し、有効化したシンボルすべてと両立する値だけを選ぶ。
    /// 候補がなければ元の値を返す。
    /// 既定値と両立しないままだと、実在しない構成で型や宣言を検査してしまう。
    /// </remarks>
    private static ImmutableDictionary<string, string> ResolveExcludedValues(
        ImmutableDictionary<string, string> macros,
        ImmutableArray<string> enabledSymbols,
        SymbolConstraints constraints)
    {
        if (enabledSymbols.IsDefaultOrEmpty || constraints.IsEmpty)
        {
            return macros;
        }

        HashSet<string> enabledNames = [.. enabledSymbols.Select(s => VariantValues.TryParseAtom(s, out string? n, out _) ? n : s)];

        foreach (string symbol in enabledSymbols)
        {
            foreach ((string first, string second) in constraints.ExclusivePairs)
            {
                string? other = first == symbol ? second : second == symbol ? first : null;

                if (other is null
                    || !VariantValues.TryParseAtom(other, out string? name, out int value)
                    || enabledNames.Contains(name)
                    || !macros.TryGetValue(name, out string? current)
                    || current != value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                {
                    continue;
                }

                string? replacement = constraints.ExclusivePairs
                    .SelectMany(p => new[] { p.First, p.Second })
                    .Where(atom => VariantValues.TryParseAtom(atom, out string? n, out int v) && n == name && v != value)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .FirstOrDefault(atom => !enabledSymbols.Any(e => constraints.AreExclusive(e, atom)));

                if (replacement is not null)
                {
                    macros = Define(macros, replacement);
                }
            }
        }

        return macros;
    }

    /// <summary>構成ごとの木で、値を固定して読んだシンボルの条件を求める (<see cref="AnalyzedProgram.FixedCondition"/>)。</summary>
    /// <param name="tree">構成ごとの木。</param>
    /// <param name="enabled">有効にしたシンボル。</param>
    /// <param name="options">木を展開した設定 (有効にする前の定義済みマクロを持つ)。</param>
    /// <param name="constraints">宣言から分かる構成の制約。</param>
    /// <param name="declared">このコードブロックのシンボル。</param>
    /// <returns>条件。</returns>
    private static SymbolCondition FixedCondition(
        ShaderSyntaxTree tree,
        ImmutableArray<string> enabled,
        PreprocessorOptions options,
        SymbolConstraints constraints,
        ImmutableHashSet<string> declared)
    {
        ImmutableDictionary<string, string> macros = ConfigurationMacros(options.PredefinedMacros, enabled, constraints);
        SymbolCondition condition = SymbolCondition.Always;
        ImmutableArray<string> merged = tree.PreprocessResult.MergedSymbols.IsDefault ? [] : tree.PreprocessResult.MergedSymbols;

        // この木で値の条件を 1 つでも並べた値の名前。その名前は今の値に決まっていない (#if DEBUG は DEBUG==1 だけを並べる)。
        HashSet<string> mergedValueNames = [.. ValueNames(merged)];

        foreach (string symbol in declared.Except(merged))
        {
            if (enabled.Contains(symbol))
            {
                continue;
            }

            if (VariantValues.TryParseAtom(symbol, out string? name, out int value))
            {
                bool isValue = macros.TryGetValue(name, out string? defined)
                               && defined == value.ToString(System.Globalization.CultureInfo.InvariantCulture);

                // 並べなかった値の条件でも、ほかの値の条件を並べた名前なら、今の値の条件が成り立つとは限らない。
                // #if DEBUG の DEBUG==1 を並べた木は、DEBUG==0 のときの中身も持つ。
                // 成り立つと決めると、DEBUG==1 の側の宣言を使う文を「DEBUG == 0 では無い」と報告していた
                // (Unreal の HairStrandsEnvironmentLighting.usf で CF0313)。成り立たないほうは決めてよい。
                if (isValue && mergedValueNames.Contains(name))
                {
                    continue;
                }

                condition = condition.And(SymbolCondition.Symbol(symbol, isValue));
            }
            else if (options.ValueSymbols.TryGetValue(symbol, out ImmutableArray<int> values))
            {
                // 値を持つシンボルの名前。この木で読んだ値の条件が成り立つ (値の条件を並べていなければ)。
                if (!mergedValueNames.Contains(symbol)
                    && macros.TryGetValue(symbol, out string? defined)
                    && int.TryParse(defined, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int current)
                    && values.Contains(current))
                {
                    condition = condition.And(SymbolCondition.Symbol(VariantValues.Atom(symbol, current)));
                }
            }
            else if (!enabled.Any(e => constraints.AreExclusive(e, symbol)))
            {
                condition = condition.And(SymbolCondition.Symbol(symbol, macros.ContainsKey(symbol)));
            }
        }

        return constraints.Apply(condition);
    }

    /// <summary>並べた分岐の中で到達した <c>#error</c> を、その分岐の条件の構成として記録する。</summary>
    /// <param name="errorConfigurations">記録先。</param>
    /// <param name="block">コードブロック。</param>
    /// <param name="enabled">木の構成で有効にしたシンボル。既定の木なら空。</param>
    /// <param name="result">木の展開の結果。</param>
    /// <param name="baseline">既定の木の展開の結果。構成ごとの木なら、既定の木も到達したものは記録しない。</param>
    private static void AddBranchErrors(
        ImmutableArray<ErrorConfiguration>.Builder errorConfigurations,
        (int Start, string? Kernel) block,
        ImmutableArray<string> enabled,
        PreprocessResult result,
        PreprocessResult? baseline)
    {
        if (result.ConditionalErrorDirectives.IsDefaultOrEmpty)
        {
            return;
        }

        foreach ((Location location, SymbolCondition condition) in result.ConditionalErrorDirectives)
        {
            if (baseline is { } reference
                && !reference.ConditionalErrorDirectives.IsDefaultOrEmpty
                && reference.ConditionalErrorDirectives.Any(b => b.Key.FilePath == location.FilePath && b.Key.Span == location.Span))
            {
                continue;
            }

            errorConfigurations.Add(new ErrorConfiguration(block, enabled, [location], IsBaseline: enabled.IsEmpty, condition));
        }
    }

    /// <summary>構成ごとの木が到達した <c>#error</c> のうち、既定の木の到達しないもの。</summary>
    /// <param name="variant">構成ごとの木の展開の結果。</param>
    /// <param name="baseline">既定の木の展開の結果。</param>
    /// <returns>位置。</returns>
    private static ImmutableArray<Location> NewErrors(PreprocessResult variant, PreprocessResult baseline)
        =>
        [
            .. variant.ReachedErrorDirectives.Where(location => baseline.ReachedErrorDirectives.IsDefaultOrEmpty
                                                               || !baseline.ReachedErrorDirectives.Any(b => b.FilePath == location.FilePath && b.Span == location.Span)),
        ];

    /// <summary>構成ごとの木が、既定の木の到達しない <c>#error</c> に到達したかを判定する。</summary>
    /// <param name="variant">構成ごとの木の展開の結果。</param>
    /// <param name="baseline">既定の木の展開の結果。</param>
    /// <returns>届いたなら <see langword="true"/>。</returns>
    private static bool ReachesNewError(PreprocessResult variant, PreprocessResult baseline)
        => !variant.ReachedErrorDirectives.IsDefaultOrEmpty
           && variant.ReachedErrorDirectives.Any(location => baseline.ReachedErrorDirectives.IsDefaultOrEmpty
                                                             || !baseline.ReachedErrorDirectives.Any(b => b.FilePath == location.FilePath && b.Span == location.Span));

    /// <summary>値の条件から、名前を取り出す。</summary>
    /// <param name="symbols">シンボル。値の条件でないものは飛ばす。</param>
    /// <returns>名前。</returns>
    private static IEnumerable<string> ValueNames(IEnumerable<string> symbols)
        => symbols.Select(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : null).OfType<string>();

    /// <summary>シンボルを有効にするマクロを定義する。</summary>
    /// <param name="macros">元のマクロ。</param>
    /// <param name="symbol">シンボル。値の条件 (<c>QUALITY==2</c>) なら、その値で定義する。</param>
    /// <returns>定義したマクロ。</returns>
    /// <remarks>Unity と同じく、値を持たないシンボルは値 1 のマクロとして定義する。</remarks>
    private static ImmutableDictionary<string, string> Define(ImmutableDictionary<string, string> macros, string symbol)
        => VariantValues.TryParseAtom(symbol, out string? name, out int value)
            ? macros.SetItem(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : macros.SetItem(symbol, "1");

    /// <summary>シンボルの値がマクロで決まっているかを判定する。</summary>
    /// <param name="macros">マクロ。</param>
    /// <param name="symbol">シンボル。値の条件なら、その名前が定義されているかを見る。</param>
    /// <returns>決まっていれば <see langword="true"/>。</returns>
    private static bool IsDefinedBy(ImmutableDictionary<string, string> macros, string symbol)
        => VariantValues.TryParseAtom(symbol, out string? name, out _)
            ? macros.ContainsKey(name)
            : macros.ContainsKey(symbol);

    /// <summary>すべての構成を 1 つの木に展開する。</summary>
    /// <param name="environment">環境。単位のコードを読む言語を与える。</param>
    /// <param name="unit">対象の単位。</param>
    /// <param name="options">プリプロセッサの設定。展開して分かった設定を書き戻す。構成ごとの木の展開にも使用する。</param>
    /// <param name="syntaxTimings">段ごとの時間を受け取る先。測らない場合は <see langword="null"/>。</param>
    /// <returns>展開して得た構文木。</returns>
    /// <remarks>
    /// 次の 3 つは展開してから分かるので、設定を変えて展開し直す。
    /// 1 つの文で分かれる構成が多すぎる場合は、シンボルの値を固定する。
    /// 値によって型が変わる位置で使用した定数のマクロは、値ごとに文を複製する。
    /// キーワードによって変わる環境のマクロは、キーワードの条件で定義し分ける。
    /// </remarks>
    private static ShaderSyntaxTree ParseAllConfigurations(
        IShaderEnvironment environment,
        ShaderCompilationUnit unit,
        ref PreprocessorOptions options,
        ISyntaxTimingRecorder? syntaxTimings)
    {
        SourceText? basePrelude = options.Prelude;
        HashSet<string> conditional = new(StringComparer.Ordinal);

        while (true)
        {
            ShaderSyntaxTree tree = environment.Parse(unit.Text, options, syntaxTimings);
            PreprocessResult result = tree.PreprocessResult;

            if (HasUnfixedDecline(result, options))
            {
                options = FixDeclined(options, result);
                continue;
            }

            if (options.ConstantMacros && (!result.ConstantMacros.IsDefaultOrEmpty || !result.ValueConstantSymbols.IsDefaultOrEmpty))
            {
                if (tree.Language is not Hlsl.Parsing.HlslLanguageOptions)
                {
                    options = options with { ConstantMacros = false };
                    continue;
                }

                if (ConstantMacrosNotInOneTree(tree) is { } excluded && !excluded.IsSubsetOf(options.ExcludedConstantMacros))
                {
                    options = options with { ExcludedConstantMacros = options.ExcludedConstantMacros.Union(excluded) };
                    continue;
                }
            }

            ImmutableArray<string> changing =
            [
                .. SymbolsChangingEnvironmentMacros(environment, unit, result, options).Where(symbol => !conditional.Contains(symbol)),
            ];

            if (changing.IsEmpty)
            {
                return tree;
            }

            if (EnvironmentPrelude(environment, unit, result, options, [.. conditional, .. changing], basePrelude) is { } prelude)
            {
                conditional.UnionWith(changing);
                options = options with { Prelude = prelude };
            }
            else
            {
                // 定義し分けられない場合は、そのキーワードを有効にした構成を別の木で解析する。
                options = options with { BothBranchSymbols = options.BothBranchSymbols.Except(changing) };
            }
        }
    }

    /// <summary>1 つの木に残せないシンボルを、まだ残す対象にしているかを判定する。</summary>
    private static bool HasUnfixedDecline(PreprocessResult result, PreprocessorOptions options)
        => !result.BothBranchDeclines.IsDefault && result.BothBranchDeclines.Any(decline => options.BothBranchSymbols.Contains(decline.Symbol));

    /// <summary>1 つの木に残せないシンボルを、残す対象から除く。値を持つシンボルは、どの値も除く。</summary>
    private static PreprocessorOptions FixDeclined(PreprocessorOptions options, PreprocessResult result)
    {
        BothBranchDecline[] declines =
        [
            .. result.BothBranchDeclines
                .SelectMany(decline => VariantValues.TryParseAtom(decline.Symbol, out string? name, out _) && options.ValueSymbols.TryGetValue(name, out ImmutableArray<int> values)
                    ? values.Select(value => decline with { Symbol = VariantValues.Atom(name, value) })
                    : [decline])
                .Where(decline => options.BothBranchSymbols.Contains(decline.Symbol)),
        ];

        return options with
        {
            BothBranchSymbols = options.BothBranchSymbols.Except(declines.Select(decline => decline.Symbol)),
            BothBranchDeclines = options.BothBranchDeclines.AddRange(declines),
        };
    }

    /// <summary>
    /// 有効にすると環境が定義済みのマクロを変えるシンボルについて、そのマクロをシンボルの条件で定義し分けるコードを作る。
    /// </summary>
    /// <param name="environment">環境。</param>
    /// <param name="unit">対象の単位。</param>
    /// <param name="baseline">既定の構成で展開した結果。</param>
    /// <param name="options">展開に使った設定。</param>
    /// <param name="symbols">環境のマクロを変えるシンボル。</param>
    /// <param name="basePrelude">もとの、Shaderlyn がシェーダーのコードの前に差し込むマクロを定義するコード。後ろに続ける。</param>
    /// <returns>Shaderlyn がシェーダーのコードの前に差し込むマクロを定義するコード。定義し分けられなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 値の降順に <c>#elif</c> を並べ、同時に有効な条件では最大値を選ぶ。
    /// 全シンボルを有効にした実際の値がこの規則に合わない場合は構成別に展開する。
    /// 非整数値・削除・値を持つシンボルも対象外。
    /// </remarks>
    private static SourceText? EnvironmentPrelude(
        IShaderEnvironment environment,
        ShaderCompilationUnit unit,
        PreprocessResult baseline,
        PreprocessorOptions options,
        ImmutableArray<string> symbols,
        SourceText? basePrelude)
    {
        ImmutableDictionary<string, string> macros = options.PredefinedMacros;
        SortedDictionary<string, Dictionary<int, List<string>>> changes = new(StringComparer.Ordinal);

        foreach (string symbol in symbols.Order(StringComparer.Ordinal))
        {
            if (VariantValues.TryParseAtom(symbol, out _, out _))
            {
                return null;
            }

            ImmutableDictionary<string, string> adjusted = environment.PrepareVariant(unit, baseline, [symbol], macros);

            if (macros.Keys.Any(name => !adjusted.ContainsKey(name)))
            {
                return null;
            }

            foreach ((string name, string value) in adjusted)
            {
                if (macros.TryGetValue(name, out string? before) && before == value)
                {
                    continue;
                }

                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number))
                {
                    return null;
                }

                if (!changes.TryGetValue(name, out Dictionary<int, List<string>>? byValue))
                {
                    byValue = [];
                    changes[name] = byValue;
                }

                if (!byValue.TryGetValue(number, out List<string>? list))
                {
                    list = [];
                    byValue[number] = list;
                }

                list.Add(symbol);
            }
        }

        if (changes.Count == 0)
        {
            return null;
        }

        ImmutableDictionary<string, string> all = environment.PrepareVariant(unit, baseline, symbols, macros);
        StringBuilder text = new();

        foreach ((string name, Dictionary<int, List<string>> byValue) in changes)
        {
            List<KeyValuePair<int, List<string>>> ordered = [.. byValue.OrderByDescending(pair => pair.Key)];

            if (!all.TryGetValue(name, out string? combined) || combined != ordered[0].Key.ToString(CultureInfo.InvariantCulture))
            {
                return null;
            }

            text.Append("#undef ").Append(name).Append('\n');

            for (int i = 0; i < ordered.Count; i++)
            {
                text.Append(i == 0 ? "#if " : "#elif ")
                    .Append(string.Join(" || ", ordered[i].Value.Select(symbol => "defined(" + symbol + ")")))
                    .Append("\n#define ").Append(name).Append(' ').Append(ordered[i].Key.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }

            if (macros.TryGetValue(name, out string? baseValue))
            {
                text.Append("#else\n#define ").Append(name).Append(' ').Append(baseValue).Append('\n');
            }

            text.Append("#endif\n");
        }

        text.Append(basePrelude?.ToString() ?? string.Empty);
        return SourceText.From(text.ToString(), basePrelude?.FilePath ?? "<shaderlyn environment>");
    }

    /// <summary>
    /// 並べるシンボルのうち、それだけを有効にすると環境が定義済みのマクロを変えるもの (<see cref="IShaderEnvironment.PrepareVariant"/>)。
    /// </summary>
    /// <param name="environment">環境。</param>
    /// <param name="unit">対象の単位。</param>
    /// <param name="baseline">既定の構成で展開した結果。</param>
    /// <param name="options">展開に使った設定。</param>
    /// <returns>そういうシンボル。</returns>
    private static IEnumerable<string> SymbolsChangingEnvironmentMacros(
        IShaderEnvironment environment,
        ShaderCompilationUnit unit,
        PreprocessResult baseline,
        PreprocessorOptions options)
        => options.BothBranchSymbols.Where(symbol =>
        {
            ImmutableDictionary<string, string> adjusted = environment.PrepareVariant(unit, baseline, [symbol], options.PredefinedMacros);
            return !ReferenceEquals(adjusted, options.PredefinedMacros)
                   && (adjusted.Count != options.PredefinedMacros.Count
                       || adjusted.Any(pair => !options.PredefinedMacros.TryGetValue(pair.Key, out string? value) || value != pair.Value));
        });

    /// <summary>既定の構成で定義するシンボルを求める。</summary>
    /// <param name="predefined">構成に関わらず定義するマクロ。</param>
    /// <param name="constraints">宣言から分かる構成の制約。</param>
    /// <returns>既定の構成で定義するシンボル。</returns>
    /// <remarks>これを 1 つだけ有効にした構成は、既定の構成と同じである。バリアントとして作り直す必要がない。</remarks>
    private static HashSet<string> DefaultSymbols(
        ImmutableDictionary<string, string> predefined,
        SymbolConstraints constraints)
        => [.. constraints.RequiredGroups.Where(g => !g.Any(symbol => IsDefinedBy(predefined, symbol))).Select(g => g[0])];

    /// <summary>有効にするシンボルを指定して、コードを一つの構成で展開する。</summary>
    /// <remarks>
    /// 無関係な条件がノードに付かないよう、既定の木で統合した分岐は可能な限り残す。
    /// 有効にしたシンボルおよびそれと排他になるシンボルは片側に確定する。
    /// </remarks>
    private static SymbolExpansion Expand(
        IShaderEnvironment environment,
        ShaderCompilationUnit unit,
        PreprocessResult baseline,
        ImmutableArray<string> enabledSymbols,
        PreprocessorOptions options,
        SymbolConstraints constraints,
        ISyntaxTimingRecorder? syntaxTimings)
    {
        // 既定の構成と同じシンボルを並べ、有効にしたシンボルだけを固定する。
        // 並べずに展開すると、既定の木と違うのは有効にしたシンボルの分岐だけではなくなる。
        // 既定の木で並べた分岐がまるごと「このシンボルのときは無い」と読まれてしまう。
        PreprocessorOptions variantOptions = options with
        {
            // 構成で変わる環境のマクロ (Unity の #pragma target 4.5 DOTS_INSTANCING_ON の SHADER_TARGET) は、環境が足す。
            PredefinedMacros = environment.PrepareVariant(
                unit, baseline, enabledSymbols, ConfigurationMacros(options.PredefinedMacros, enabledSymbols, constraints)),
            BothBranchSymbols = options.BothBranchSymbols
                .Except(enabledSymbols)
                .Except(options.BothBranchSymbols.Where(s => enabledSymbols.Any(e => constraints.AreExclusive(s, e)))),
        };

        ShaderSyntaxTree tree = environment.Parse(unit.Text, variantOptions, syntaxTimings);

        return new SymbolExpansion(enabledSymbols, tree, UniformCollector.Collect(tree.Root, environment.TypeSystem));
    }

    /// <summary>マクロ定義の本体に現れた識別子を集める。</summary>
    /// <param name="macros">処理完了時点で定義されているマクロ。</param>
    /// <param name="identifiers">集計先。</param>
    /// <remarks>
    /// 呼び出されなかったマクロの中身は、展開後のコードに一切現れない。
    /// URP はテクスチャの参照をマクロ定義の中だけに書くことがあり
    /// (<c>#define SAMPLE_METALLICSPECULAR(uv) SAMPLE_TEXTURE2D(_MetallicGlossMap, ...)</c>)、
    /// これを見ないと正しく使われているテクスチャを「使われていない」と報告してしまう。
    /// </remarks>
    private static void CollectMacroBodyIdentifiers(
        ImmutableDictionary<string, MacroDefinition> macros,
        HashSet<string> identifiers)
    {
        foreach (MacroDefinition macro in macros.Values)
        {
            foreach (ShaderSyntaxToken token in macro.Body)
            {
                // 自分の名前に展開するマクロ (#define MainCS MainCS) は、別の場所に宣言がある根拠にならない。
                if (token.Kind == ShaderSyntaxKind.IdentifierToken && token.Text != macro.Name)
                {
                    identifiers.Add(token.Text);
                }
            }
        }
    }
}
