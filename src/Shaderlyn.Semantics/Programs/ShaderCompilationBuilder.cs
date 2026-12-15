using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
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
internal static class ShaderCompilationBuilder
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

            // どの #ifdef で両方の分岐を残すかは、展開しながら決める。
            // そのため「どれがシンボルか」は展開が始まる前に分かっていなければならない。
            // 宣言されたシンボルは、並べるかどうかと関係なく、組の記録にも使う。
            VariantSpace declared = environment.ReadDeclaredVariants(unit, unitTokens);
            ImmutableHashSet<string> blockSymbols = declared.Symbols;
            SymbolConstraints constraints = declared.Constraints;

            // どの構成も、この単位のマクロ (Unity なら #pragma kernel の指定) を重ねて展開する。
            // 落とすと、そのカーネルでは決して通らない分岐を読み、誤りとして報告する。
            // 単位の中身で決まる設定 (Unity なら #pragma target、CGPROGRAM が取り込むヘッダ) は環境が与える。
            PreprocessorOptions baseOptions = environment.PrepareUnit(
                unit, unitTokens, WithExtraMacros(preprocessorOptions, unit.ExtraMacros), text.FilePath);

            // このブロック自身が宣言したシンボル。ヘッダが宣言したものと区別するために覚えておく。
            ImmutableHashSet<string> ownSymbols = blockSymbols;
            ImmutableHashSet<string> includedSymbols = [];

            PreprocessorOptions blockOptions = BlockOptions(baseOptions, blockSymbols, constraints, options, []);

            ShaderSyntaxTree tree = ParseWithoutMergedMacroConflicts(
                environment, unit, ref blockOptions, options.SyntaxTimings, out ImmutableArray<string> macroConflicts, out SourceText? prelude);

            VariantSpace treeVariants = environment.ReadVariants(unit, tree.PreprocessResult);

            // 取り込んだヘッダの宣言は、取り込んでみるまで分からない。
            // ヘッダが宣言していたなら、その分も並べる対象にして展開し直す。
            if (TryAddIncludedSymbols(tree, treeVariants, ref blockSymbols, ref constraints))
            {
                includedSymbols = blockSymbols.Except(ownSymbols);
                blockOptions = BlockOptions(baseOptions, blockSymbols, constraints, options, includedSymbols);

                tree = ParseWithoutMergedMacroConflicts(
                    environment, unit, ref blockOptions, options.SyntaxTimings, out macroConflicts, out prelude);
                treeVariants = environment.ReadVariants(unit, tree.PreprocessResult);
            }

            DeclarationSet declarations = UniformCollector.Collect(tree.Root, environment.TypeSystem);

            AnalyzedProgram program = new(unit, tree, declarations, treeVariants)
            {
                MacroConflictSymbols = macroConflicts,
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

            // シンボルは C# からも切り替えられる。
            // 有効になっていない分岐のコードも「いつか通る」コードなので、
            // このファイル自身が条件で見ているシンボルは 1 つずつ有効にして展開し直す。
            HashSet<string> defaults = DefaultSymbols(baseOptions.PredefinedMacros, constraints);
            ImmutableArray<ImmutableArray<string>> candidates =
                SelectVariantSymbols(tree, treeVariants, text, defaults, includedSymbols, macroConflicts, options.ValueConstantsInOneTree);

            PreprocessorOptions variantOptions = blockOptions with
            {
                PredefinedMacros = baseOptions.PredefinedMacros,

                // 環境のマクロをキーワードの条件で定義し分けた先頭のコード (EnvironmentPrelude) も同じにする。
                // 使用しないと、並べたままのキーワード (DOTS_INSTANCING_ON) の SHADER_TARGET を既定の値で読み、
                // 並べた分岐の #if SHADER_TARGET < 45 / #error に、その構成で到達したと報告していた (URP の粒子のシェーダー)。
                Prelude = prelude,

                // 宣言したキーワードは既定の構成と同じにしておく。条件付きで覚えるマクロの条件はこれで書く
                // (#if !defined(_B) の中の #define WNB を、#ifdef WNB で「!_B のとき」と読む)。
                // 空にすると、バリアントだけがその分岐を並べず、関係の無いキーワードの否定が条件に付く。

                // 既定の構成で、並べた分岐のマクロがコードで使われたために外したシンボルは、ここでも並べない。
                // 並べると、そのマクロの定義が分岐の数だけ実行され、最後の定義がどの構成でも効いてしまう
                // (ヘッダの #if !defined(ENABLE_ALPHA) で書き分けた CTYPE が float4 になる)。
                BothBranchSymbols = blockOptions.BothBranchSymbols.Except(macroConflicts),

                // 既定の構成が並べた領域だけを並べる。判断が食い違うと、
                // 既定の木との違いが「そのシンボルで変わる部分」だけではなくなる。
                MergeOnlyRegions = new MergedRegionSet(tree.PreprocessResult.MergedRegions),
            };

            ExpansionPlan plan = PlanExpansions(candidates, tree, constraints, options);

            List<(SymbolExpansion Expansion, ConditionalMergeResult? Packed)> accepted = [];
            List<string> unpacked = [];
            int failedPacks = 0;
            KeywordRegionIndex baselineRegions = new(tree.PreprocessResult.KeywordRegions);

            SymbolExpansion[] expanded = ExpandSymbols(
                environment,
                unit, tree.PreprocessResult, plan.Configurations, variantOptions, constraints, options.SyntaxTimings);

            for (int i = 0; i < expanded.Length; i++)
            {
                if (!plan.IsPacked[i])
                {
                    accepted.Add((expanded[i], null));
                    continue;
                }

                // まとめた構成は、違いのそれぞれがどのキーワードのものか言えたときだけ使う。
                if (VerifyPacked(tree, expanded[i], baselineRegions, constraints, text.FilePath, options.IsUserInclude) is { } packed)
                {
                    accepted.Add((expanded[i], packed));
                }
                else
                {
                    failedPacks++;
                    unpacked.AddRange(expanded[i].EnabledSymbols);
                }
            }

            // 使えなかったまとめは、1 つずつ展開し直す。まとめに使った回数は上限に数えない。
            int budget = Math.Max(0, options.MaxSymbolVariants) - (plan.Configurations.Length - failedPacks);
            ImmutableArray<ImmutableArray<string>> retried = [.. unpacked.Take(Math.Max(0, budget)).Select(s => ImmutableArray.Create(s))];

            foreach (SymbolExpansion single in ExpandSymbols(
                         environment,
                         unit, tree.PreprocessResult, retried, variantOptions, constraints, options.SyntaxTimings))
            {
                accepted.Add((single, null));
            }

            // 組は組のまま覚える。組の中のシンボルは、1 つずつなら調べていることがある。
            // 位置は展開の記録から引く。どこが読まれていないのかを指すのに要る。
            foreach (ImmutableArray<string> skipped in plan.Unexplored.Concat(unpacked.Skip(retried.Length).Select(s => ImmutableArray.Create(s))))
            {
                if (skipped.Length == 1)
                {
                    unexploredSymbols.Add(skipped[0]);
                }
                else
                {
                    unexploredCombinations.TryAdd(
                        string.Join(',', skipped),
                        tree.PreprocessResult.RequiredSymbolCombinations.First(
                            c => WithoutDefaults(c.Symbols, defaults).SequenceEqual(skipped)));
                }
            }

            foreach (((ImmutableArray<string> enabled, ShaderSyntaxTree variantTree, DeclarationSet variantDeclarations), ConditionalMergeResult? packedMerge)
                     in accepted)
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
                    PackedMerge = packedMerge,
                    FixedCondition = FixedCondition(variantTree, tree, enabled, variantOptions, constraints, macroConflicts, blockSymbols),
                });
            }
        }

        index.Complete(text.FilePath, options.FixedSymbolConfiguration);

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
        /// シンボルの構成を 1 つに固定した解析かどうか (<see cref="SemanticsOptions.FixedSymbolConfiguration"/>)。
        /// </param>
        /// <remarks>
        /// 別構成で同じファイルの同じ位置に展開後のトークンがあれば、解析済みとする。
        /// マクロ展開で生じたトークンは呼び出し位置を持つため除く。
        /// 位置で比較し、無関係な同名変数の診断まで抑制されるのを防ぐ。
        /// </remarks>
        public void Complete(string filePath, bool fixedConfiguration)
        {
            _all.Complete(filePath, fixedConfiguration);

            foreach (((int Start, string? Kernel) block, SkippedNames names) in _byBlock)
            {
                names.Complete(filePath, fixedConfiguration);
                InactiveIdentifiersByBlock[block] = names.Inactive;
            }
        }
    }

    /// <summary>解析した木のどれにも現れず、読み飛ばした場所やマクロの本体にだけ現れた名前を集める。</summary>
    /// <remarks>シェーダー全体の分と、コードブロックごとの分を同じ手順で作る (<see cref="DeclarationIndex"/>)。</remarks>
    private sealed class SkippedNames
    {
        /// <summary>取り込んだ解析結果。読み飛ばした位置を、別の構成が解析したかを確認するのに使う。</summary>
        private readonly List<(ShaderSyntaxTree Tree, VariantSpace Variants)> _trees = [];

        /// <summary>解析しているファイル自身と、利用者が書いたヘッダの非活性領域に現れた識別子。ファイルと開始位置から名前を引く。</summary>
        private readonly Dictionary<(string File, int Start), string> _skippedRootIdentifiers = [];

        /// <summary>どの構成でも解析されなかった非活性領域に現れた識別子。</summary>
        public HashSet<string> Unanalyzed { get; } = new(StringComparer.Ordinal);

        /// <summary><see cref="Unanalyzed"/> に、呼び出されなかったマクロの本体に現れた名前を足したもの。</summary>
        public HashSet<string> Inactive { get; } = new(StringComparer.Ordinal);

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
                foreach (ShaderSyntaxToken token in result.SkippedRootIdentifiers)
                {
                    _skippedRootIdentifiers[(token.Source.FilePath, token.Span.Start)] = token.Text;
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

            CollectMacroBodyIdentifiers(result.Macros, Inactive);
        }

        /// <summary>すべての構成を取り込んだあとで、どの構成でも解析されなかった場所の名前を確定する。</summary>
        /// <param name="filePath">解析しているファイルのパス。</param>
        /// <param name="fixedConfiguration">シンボルの構成を 1 つに固定した解析かどうか。</param>
        public void Complete(string filePath, bool fixedConfiguration)
        {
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

    /// <summary>
    /// 追加で展開するシンボルを選ぶ。
    /// </summary>
    /// <param name="tree">既定の構成での解析結果。</param>
    /// <param name="variants">その木から読んだ構成の空間。</param>
    /// <param name="text">解析対象のソーステキスト。</param>
    /// <param name="defaults">既定の構成で定義するシンボル。1 つだけ有効にした構成は既定の構成と同じなので作らない。</param>
    /// <param name="includedSymbols">取り込んだヘッダ自身が宣言したシンボル。</param>
    /// <param name="macroConflicts">
    /// 並べた分岐のマクロが使われたために、並べる対象から外して展開し直したシンボル。
    /// 並べる対象でないシンボルの条件は、並べられなかったとも記録されないので、ここから拾う。
    /// </param>
    /// <param name="valueConstantsInOneTree">値の出どころだけで使用したシンボルを、1 本の木で解析するか (<see cref="SemanticsOptions.ValueConstantsInOneTree"/>)。</param>
    /// <returns>展開するシンボル。優先する順に並べる。上限は <see cref="PlanExpansions"/> が当てる。</returns>
    /// <remarks>
    /// 宣言済みで条件に現れるシンボルと、マクロの競合で統合対象から除いたシンボルを候補にする。
    /// 入力ファイルの条件を取り込み先より優先し、明示された論理積は組のまま候補にする。
    /// 展開数の上限に達した場合も選択が変わらないよう、同じ優先度では名前順に並べる。
    /// </remarks>
    private static ImmutableArray<ImmutableArray<string>> SelectVariantSymbols(
        ShaderSyntaxTree tree,
        VariantSpace variants,
        SourceText text,
        HashSet<string> defaults,
        ImmutableHashSet<string> includedSymbols,
        ImmutableArray<string> macroConflicts,
        bool valueConstantsInOneTree)
    {
        PreprocessResult result = tree.PreprocessResult;

        HashSet<string> declared = [.. variants.Symbols];

        // 両方の分岐を 1 つの木に残せたシンボルは、バリアントとして展開し直す必要が無い。
        // 残せたかどうかは展開してみないと分からないので、展開の結果を見て判断する。
        HashSet<string> alreadyMerged = CollectMergedSymbols(
            result, variants.ValueSymbols, macroConflicts, valueConstantsInOneTree ? CollectOneTreeValueConstants(tree) : []);

        SortedSet<string> singles = new(StringComparer.Ordinal);
        SortedSet<string> fromIncluded = new(StringComparer.Ordinal);

        // 値を持つシンボルは、条件には名前 (QUALITY) で書かれる。候補は値の条件 (QUALITY==2) である。
        ImmutableDictionary<string, ImmutableArray<int>> valueSymbols = variants.ValueSymbols;

        foreach (ShaderSyntaxToken token in result.ConditionalIdentifiers)
        {
            IEnumerable<string> symbols = valueSymbols.TryGetValue(token.Text, out ImmutableArray<int> values)
                ? values.Select(value => VariantValues.Atom(token.Text, value))
                : [token.Text];

            foreach (string symbol in symbols)
            {
                if (!declared.Contains(symbol)
                    || alreadyMerged.Contains(symbol)
                    || defaults.Contains(symbol)
                    || token.IsFromMacroExpansion)
                {
                    continue;
                }

                // このファイルが自分で書いた条件を先に置く。
                // ヘッダの条件は、そのヘッダ自身が宣言したシンボルのものだけを、後ろに置く。
                // このファイルが宣言したシンボルの条件はヘッダ側に大量にあり、
                // 全部を候補にすると 1 ブロックで数十件になる (PreprocessorOptions.IncludedDeclaredSymbols)。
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
        // 組は、その中のどれか 1 つを有効にした構成では通らない領域のためにある。
        List<ImmutableArray<string>> candidates = [.. singles.Select(s => ImmutableArray.Create(s))];

        candidates.AddRange(SelectVariantCombinations(
            result,
            declared,
            alreadyMerged,
            defaults,
            [.. singles, .. fromIncluded],
            variants.Constraints,
            text.FilePath));

        candidates.AddRange(fromIncluded.Select(s => ImmutableArray.Create(s)));

        // このファイルが宣言したキーワードでも、条件がヘッダにしか無いことがある。
        // .shader で宣言して、共通の .hlsl の機能だけを切り替える書き方である。
        // ヘッダでその分岐を並べられなかったなら、有効にした構成を作らないと、その側はどの木にも載らない。
        // 並べ直しで外したシンボルも同じである。並べる対象でなくなったので、ヘッダの条件は並べられなかったとも記録されない。
        // 値の条件を並べられなかったなら、その名前のどの値も構成にする。
        // 並べられなかった連なりは既定の値の側しか読んでいないが、記録に残る値の条件は既定の値 (== 0) のことがある
        // (Unreal の DistanceFieldLightingShared.ush の OFFSET_DATA_STRUCT)。
        // 並べ直しで外した値の条件 (QUALITY==1) は、条件に書かれた名前 (QUALITY) で探す。値の条件のままで探すと見つからず、
        // その値の構成を作らなかった (Unreal の TSRRejectShading.usf の DIM_ALPHA_CHANNEL==1)。
        // ただし、VariantSpace.DefaultOnConflictNames の名前 (Unreal の頂点ファクトリ) は、並べ直しで外しても構成にしない。どの値も並べ直しになり、構成の上限をこの名前だけで使い切る。
        SortedSet<string> declinedInHeaders = new(
            result.DeclinedBothBranchSymbols
                .SelectMany(s => VariantValues.TryParseAtom(s, out string? name, out _) && valueSymbols.TryGetValue(name, out ImmutableArray<int> values)
                    ? values.Select(value => VariantValues.Atom(name, value))
                    : [s])
                .Concat(macroConflicts.Where(IsConflictCandidate))
                .Where(s => declared.Contains(s) && !defaults.Contains(s)),
            StringComparer.Ordinal);

        declinedInHeaders.ExceptWith(singles);
        declinedInHeaders.ExceptWith(fromIncluded);

        // 組の構成ですでに有効になるシンボルは後ろに置く。上限に達したときは、どの構成でも有効にならないシンボルを先に作る
        // (TSRRejectShading.usf は DIM_ALPHA_CHANNEL==1 を DIM_HISTORY_RESURRECTION==1 との組で解析している。名前の順で先に作ると、
        // PLATFORM_SUPPORTS_REAL_TYPES を上限で押し出し、その 245 行をどの構成でも解析しなかった)。
        HashSet<string> inCombinations = [.. candidates.Where(c => c.Length > 1).SelectMany(c => c)];
        candidates.AddRange(declinedInHeaders.OrderBy(inCombinations.Contains).Select(s => ImmutableArray.Create(s)));

        return [.. candidates];

        bool IsConflictCandidate(string symbol)
            => VariantValues.TryParseAtom(symbol, out string? name, out _)
                ? !variants.DefaultOnConflictNames.Contains(name) && result.ConditionalIdentifiers.Any(t => t.Text == name)
                : result.ConditionalIdentifiers.Any(t => t.Text == symbol);
    }

    /// <summary>展開する構成の計画。</summary>
    /// <param name="Configurations">展開する構成。1 件が 1 回の展開で、同時に有効にするシンボルを並べる。</param>
    /// <param name="IsPacked">その構成が、互いに関係しないキーワードをまとめたものかどうか。<see cref="Configurations"/> と同じ順に並ぶ。</param>
    /// <param name="Unexplored">上限に収まらなかった候補。</param>
    private sealed record ExpansionPlan(
        ImmutableArray<ImmutableArray<string>> Configurations,
        ImmutableArray<bool> IsPacked,
        ImmutableArray<ImmutableArray<string>> Unexplored);

    /// <summary>1 つのまとめに入れるキーワードの上限。</summary>
    /// <remarks> 1 つでも違いのキーワードを決められなければ、まとめ全体を 1 つずつ展開し直す。大きくしすぎると、1 つの誤算で展開し直す数が増える。</remarks>
    private const int MaxPackSize = 8;

    /// <summary>優先順で渡されたバリアント候補を、上限内の展開に割り当てる。</summary>
    /// <remarks>
    /// 単独候補のうち、分岐でマクロや取り込みを変えないキーワードをまとめる。
    /// 排他の組や、条件式に論理積で現れた組はまとめない。生成された違いの帰属は <see cref="VerifyPacked"/> で確認する。
    /// 既存の展開にまとめられる候補は、展開数が上限に達した後も追加できる。
    /// </remarks>
    private static ExpansionPlan PlanExpansions(
        ImmutableArray<ImmutableArray<string>> candidates,
        ShaderSyntaxTree tree,
        SymbolConstraints constraints,
        SemanticsOptions options)
    {
        PreprocessResult result = tree.PreprocessResult;
        int limit = Math.Max(0, options.MaxSymbolVariants);

        HashSet<string> affecting = result.MacroAffectingSymbols.IsDefault
            ? []
            : [.. result.MacroAffectingSymbols];

        ImmutableArray<ImmutableArray<string>> combinations = result.RequiredSymbolCombinations.IsDefault
            ? []
            : [.. result.RequiredSymbolCombinations.Select(c => c.Symbols)];

        // 1 つの連なりが一緒に見ているキーワードは、同じまとめに入れない。その連なりの中の違いは、どちらのものとも言えない
        // (HDRP の ATTRIBUTES_NEED_TEXCOORD1 は _ALPHATEST_ON と _DEPTHOFFSET_ON の両方で定義が変わる)。
        HashSet<(string, string)> together = [];

        if (!result.KeywordRegions.IsDefaultOrEmpty)
        {
            foreach (KeywordRegion region in result.KeywordRegions)
            {
                for (int i = 0; i < region.Symbols.Length; i++)
                {
                    for (int j = i + 1; j < region.Symbols.Length; j++)
                    {
                        together.Add(OrderedPair(region.Symbols[i], region.Symbols[j]));
                    }
                }
            }

            // 同じトップレベルの宣言の中に連なりがあるキーワードも同じまとめに入れない。
            // 展開してから確かめるが (AreSeparated)、先に分けておけば捨てるまとめが減る。
            foreach (HashSet<string> symbols in GroupRegionSymbolsByDeclaration(tree.Root, result.KeywordRegions))
            {
                foreach (string a in symbols)
                {
                    foreach (string b in symbols)
                    {
                        if (string.CompareOrdinal(a, b) < 0)
                        {
                            together.Add((a, b));
                        }
                    }
                }
            }
        }

        bool Compatible(string a, string b)
            => !constraints.AreExclusive(a, b)
               && !together.Contains(OrderedPair(a, b))
               && !combinations.Any(c => c.Contains(a) && c.Contains(b));

        // まずまとめられるキーワードをまとめる。まとめは 1 回の展開で何個ものキーワードを調べるので、先に割り当てる。
        List<List<string>> packs = [];
        List<ImmutableArray<string>> others = [];

        foreach (ImmutableArray<string> candidate in candidates)
        {
            // どれか 1 つが必ず有効な行のキーワードは、有効にすると先頭のキーワードが外れる。
            // その違いは、有効にしたキーワードの連なりの外に出る。
            bool canPack = options.PackIndependentSymbols
                           && candidate.Length == 1
                           && !affecting.Contains(candidate[0])
                           && !constraints.RequiredGroups.Any(group => group.Contains(candidate[0]));

            if (!canPack)
            {
                others.Add(candidate);
                continue;
            }

            List<string>? pack = packs.FirstOrDefault(
                p => p.Count < MaxPackSize && p.All(member => Compatible(member, candidate[0])));

            if (pack is null)
            {
                packs.Add([candidate[0]]);
            }
            else
            {
                pack.Add(candidate[0]);
            }
        }

        // 1 つしか入らなかったまとめは、ふつうの 1 つずつの構成に戻す。優先の順は元の候補の順に揃える。
        HashSet<string> alone = [.. packs.Where(p => p.Count == 1).Select(p => p[0])];
        List<ImmutableArray<string>> ordered =
        [
            .. packs.Where(p => p.Count > 1).Select(p => p.ToImmutableArray()),
            .. candidates.Where(c => others.Contains(c) || (c.Length == 1 && alone.Contains(c[0]))),
        ];

        int taken = Math.Min(limit, ordered.Count);

        return new ExpansionPlan(
            [.. ordered.Take(taken)],
            [.. ordered.Take(taken).Select((c, i) => i < packs.Count(p => p.Count > 1))],
            [.. ordered.Skip(taken).SelectMany(c => c.Length > 1 && IsPack(c) ? c.Select(s => ImmutableArray.Create(s)) : [c])]);

        // まとめかどうか (論理積の組ではないか)。
        bool IsPack(ImmutableArray<string> configuration)
            => packs.Any(p => p.Count > 1 && p.SequenceEqual(configuration));
    }

    /// <summary>トップレベルの宣言ごとに、その中にある連なりが見ているキーワードを集める。</summary>
    /// <param name="root">既定の構成の木の根。</param>
    /// <param name="regions">構成によって結果が変わる連なり。</param>
    /// <returns>2 つ以上のキーワードが集まった宣言ごとのキーワード。</returns>
    /// <remarks>ヘッダ込みで宣言も連なりも数千になるので、ファイルごとに開始位置で並べて二分探索する。</remarks>
    private static IEnumerable<HashSet<string>> GroupRegionSymbolsByDeclaration(
        CompilationUnitSyntax root,
        ImmutableArray<KeywordRegion> regions)
    {
        Dictionary<string, List<(int Start, int End, int Index)>> declarations = new(StringComparer.Ordinal);
        int index = 0;

        foreach (DeclarationSyntax declaration in root.Declarations)
        {
            string file = declaration.Source?.FilePath ?? string.Empty;

            if (!declarations.TryGetValue(file, out List<(int Start, int End, int Index)>? list))
            {
                list = [];
                declarations[file] = list;
            }

            list.Add((declaration.Span.Start, declaration.Span.End, index++));
        }

        foreach (List<(int Start, int End, int Index)> list in declarations.Values)
        {
            list.Sort((x, y) => x.Start.CompareTo(y.Start));
        }

        Dictionary<int, HashSet<string>> byDeclaration = [];

        foreach (KeywordRegion region in regions)
        {
            if (region.Symbols.IsEmpty
                || !declarations.TryGetValue(region.FilePath, out List<(int Start, int End, int Index)>? list))
            {
                continue;
            }

            // 連なりより前で始まる最後の宣言から見る。宣言どうしは重ならない。
            int low = 0;
            int high = list.Count - 1;
            int first = list.Count;

            while (low <= high)
            {
                int middle = (low + high) / 2;

                if (list[middle].End > region.Start)
                {
                    first = middle;
                    high = middle - 1;
                }
                else
                {
                    low = middle + 1;
                }
            }

            for (int i = first; i < list.Count && list[i].Start < region.End; i++)
            {
                if (!byDeclaration.TryGetValue(list[i].Index, out HashSet<string>? symbols))
                {
                    symbols = new HashSet<string>(StringComparer.Ordinal);
                    byDeclaration[list[i].Index] = symbols;
                }

                symbols.UnionWith(region.Symbols);
            }
        }

        return byDeclaration.Values.Where(s => s.Count > 1);
    }

    /// <summary>2 つの名前を、順序によらない組にする。</summary>
    /// <param name="a">1 つ目。</param>
    /// <param name="b">2 つ目。</param>
    /// <returns>名前順に並べた組。</returns>
    private static (string, string) OrderedPair(string a, string b)
        => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    /// <summary>まとめた構成の木を既定の木と突き合わせ、違いのそれぞれにキーワードを決める。</summary>
    /// <param name="baseline">既定の構成の木。</param>
    /// <param name="packed">まとめた構成で展開した結果。</param>
    /// <param name="baselineRegions">既定の構成の、構成によって結果が変わる連なり。</param>
    /// <param name="constraints">宣言から分かる構成の制約。</param>
    /// <param name="filePath">解析しているファイルのパス。</param>
    /// <param name="isUserFile">利用者が書いたヘッダかを答える処理 (<see cref="SemanticsOptions.IsUserInclude"/>)。そのヘッダの文・宣言も選択肢にする。</param>
    /// <returns>突き合わせた結果。1 つでも決められない違いがあれば <see langword="null"/>。</returns>
    /// <remarks>
    /// 違いのノードを囲む連なりが、まとめたキーワードのうち 1 つだけを見ていれば、そのキーワードの違いとする
    /// (<see cref="KeywordRegionIndex"/>)。既定の木にしか無いノードは既定の木の連なりで、
    /// まとめた木にしか無いノードはまとめた木の連なりで見る。
    /// </remarks>
    private static ConditionalMergeResult? VerifyPacked(
        ShaderSyntaxTree baseline,
        SymbolExpansion packed,
        KeywordRegionIndex baselineRegions,
        SymbolConstraints constraints,
        string filePath,
        Func<string, bool>? isUserFile)
    {
        KeywordRegionIndex packedRegions = new(packed.Tree.PreprocessResult.KeywordRegions);
        ImmutableArray<string> members = packed.EnabledSymbols;

        // 有効にしたキーワードと同時には有効にならないキーワードは、その構成では並べずに外れる。その連なりも有効にしたキーワードのものに数える。
        string? MemberOf(string symbol)
            => members.Contains(symbol) ? symbol : members.FirstOrDefault(member => constraints.AreExclusive(member, symbol));

        ConditionalMergeResult merged = ConditionalMerge.Merge(
            baseline.Root,
            packed.Tree.Root,
            members,
            filePath,
            (node, fromVariant) => (fromVariant ? packedRegions : baselineRegions).Attribute(node, MemberOf),
            isUserFile);

        return merged.IsComplete && merged.UnattributedLocations.IsEmpty && AreSeparated(merged) ? merged : null;
    }

    /// <summary>まとめたキーワードの違いどうしが、互いの解析を変えられない位置にあるかを判定する。</summary>
    /// <param name="merged">違いごとにキーワードを決めた突き合わせの結果。</param>
    /// <returns>どの 2 つのキーワードの違いも分かれていれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 同じトップレベル宣言内の差分、または一方の差分で宣言した名前が他方に現れる場合は、個別に再展開する。
    /// まとめた構成だけで成立する名前解決などが、単独の構成の診断を隠すため。
    /// </remarks>
    private static bool AreSeparated(ConditionalMergeResult merged)
    {
        Dictionary<string, MemberFootprint> footprints = new(StringComparer.Ordinal);

        foreach (ConditionalNode conditional in merged.ConditionalNodes)
        {
            if (conditional.Condition.EnumerateSymbols().SingleOrDefault() is not { } member)
            {
                return false;
            }

            if (!footprints.TryGetValue(member, out MemberFootprint? footprint))
            {
                footprint = new MemberFootprint();
                footprints[member] = footprint;
            }

            footprint.Add(conditional.Node);
        }

        List<MemberFootprint> all = [.. footprints.Values];

        for (int i = 0; i < all.Count; i++)
        {
            for (int j = i + 1; j < all.Count; j++)
            {
                if (all[i].Interferes(all[j]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>まとめたキーワード 1 つの違いが占める範囲と、宣言する名前・現れる名前。</summary>
    private sealed class MemberFootprint
    {
        private readonly List<(string File, int Start, int End)> _topLevel = [];
        private readonly HashSet<string> _declared = new(StringComparer.Ordinal);
        private readonly HashSet<string> _identifiers = new(StringComparer.Ordinal);

        /// <summary>違いの部分木 1 つを足す。</summary>
        /// <param name="node">部分木の根。</param>
        public void Add(ShaderSyntaxNode node)
        {
            ShaderSyntaxNode top = node;

            while (top.Parent is ShaderSyntaxNode parent and not CompilationUnitSyntax)
            {
                top = parent;
            }

            _topLevel.Add((top.Source?.FilePath ?? string.Empty, top.Span.Start, top.Span.End));

            foreach (ShaderSyntaxToken token in node.DescendantTokens())
            {
                if (token.Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    _identifiers.Add(token.Text);
                }
            }

            foreach (SyntaxNode descendant in node.DescendantNodesAndSelf())
            {
                string? name = descendant switch
                {
                    VariableDeclaratorSyntax variable => variable.Name,
                    ParameterSyntax parameter => parameter.Name,
                    FunctionDeclarationSyntax function => function.Name,
                    StructDeclarationSyntax structure => structure.Name,
                    ConstantBufferDeclarationSyntax buffer => buffer.Name,
                    InterfaceBlockDeclarationSyntax block => block.Name,
                    TypedefDeclarationSyntax typedef => typedef.Tokens.LastOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken)?.Text,
                    _ => null,
                };

                if (!string.IsNullOrEmpty(name))
                {
                    _declared.Add(name);
                }
            }
        }

        /// <summary>もう一方のキーワードの違いと関わり合うかを判定する。</summary>
        /// <param name="other">もう一方。</param>
        /// <returns>関わり合えば <see langword="true"/>。</returns>
        public bool Interferes(MemberFootprint other)
            => _topLevel.Any(a => other._topLevel.Any(
                   b => string.Equals(a.File, b.File, StringComparison.Ordinal) && a.Start < b.End && b.Start < a.End))
               || _declared.Overlaps(other._identifiers)
               || other._declared.Overlaps(_identifiers);
    }

    /// <summary>条件式の論理積を満たすため、追加で展開するシンボルの組を選ぶ。</summary>
    /// <remarks>
    /// 未宣言または成立不能な組を除き、既定で定義するシンボルを取り除く。
    /// 全シンボルの分岐を同じ木に残せた組や、単独のバリアントで扱える組は省く。
    /// 入力ファイルの条件を取り込み先より優先し、同じ優先度ではシンボル名で順序を固定する。
    /// </remarks>
    private static IEnumerable<ImmutableArray<string>> SelectVariantCombinations(
        PreprocessResult result,
        HashSet<string> declared,
        HashSet<string> alreadyMerged,
        HashSet<string> defaults,
        HashSet<string> singles,
        SymbolConstraints constraints,
        string filePath)
    {
        if (result.RequiredSymbolCombinations.IsDefaultOrEmpty)
        {
            return [];
        }

        return result.RequiredSymbolCombinations
            .Where(c => c.Symbols.All(declared.Contains) && constraints.IsPossible(RequireAll(c.Symbols)))
            .Select(c => (Symbols: WithoutDefaults(c.Symbols, defaults), c.Location))
            .Where(c => (c.Symbols.Length > 1 || (c.Symbols.Length == 1 && !singles.Contains(c.Symbols[0])))
                        && !c.Symbols.All(alreadyMerged.Contains))
            .DistinctBy(c => string.Join(',', c.Symbols), StringComparer.Ordinal)
            .OrderBy(c => string.Equals(c.Location.FilePath, filePath, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(c => string.Join(',', c.Symbols), StringComparer.Ordinal)
            .Select(c => c.Symbols);
    }

    /// <summary>組から、既定の構成で定義するシンボルを除く。</summary>
    /// <param name="combination">対象の組。</param>
    /// <param name="defaults">既定の構成で定義するシンボル。</param>
    /// <returns>除いた組。</returns>
    private static ImmutableArray<string> WithoutDefaults(ImmutableArray<string> combination, HashSet<string> defaults)
        => combination.Any(defaults.Contains) ? [.. combination.Where(s => !defaults.Contains(s))] : combination;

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
    /// <param name="includedSymbols">取り込んだヘッダ自身が宣言したシンボル。</param>
    /// <returns>作った設定。</returns>
    /// <remarks> <c>_</c> の無い <c>multi_compile</c> の行は、既定の構成でも先頭のシンボルを定義する。「どれも無い」構成は実在しない。</remarks>
    private static PreprocessorOptions BlockOptions(
        PreprocessorOptions baseOptions,
        ImmutableHashSet<string> blockSymbols,
        SymbolConstraints constraints,
        SemanticsOptions options,
        ImmutableHashSet<string> includedSymbols)
        => WithBothBranchSymbols(
            baseOptions with { PredefinedMacros = ConfigurationMacros(baseOptions.PredefinedMacros, [], constraints) },
            options.BothBranchSymbols ?? blockSymbols) with
        {
            DeclaredSymbols = blockSymbols,

            // 値を持つシンボルは、条件には名前 (QUALITY) で書かれる。名前も構成によって変わるものとして読む。
            ConfigurationSymbols = blockSymbols.Union(VariantValues.Collect(blockSymbols).Keys),
            ValueSymbols = VariantValues.Collect(blockSymbols),
            IncludedDeclaredSymbols = includedSymbols,
            SymbolConstraints = constraints,
            HoistConditionalMacros = options.HoistConditionalMacros,
            MergeSwitchedIncludes = options.MergeSwitchedIncludes,

            // 条件ごとに値の違うマクロも、値の出どころだけで使用したシンボルと同じく 1 本の木で解析する。
            // HLSL でない場合と、値によって型が変わる位置で使用した場合は、展開してから外す (ParseWithoutMergedMacroConflicts)。
            ConstantMacros = options.ValueConstantsInOneTree,
        };

    /// <summary>設定のシンボルだけを差し替えた複製を返す。</summary>
    /// <param name="options">元の設定。</param>
    /// <param name="kept">両方の分岐を残すシンボル。</param>
    /// <returns>差し替えた設定。</returns>
    /// <remarks>項目を書き写さない。設定が 1 つ増えたときに、ここだけ古いままになるのを避ける。</remarks>
    private static PreprocessorOptions WithBothBranchSymbols(
        PreprocessorOptions options,
        ImmutableHashSet<string> kept)
        => options with { BothBranchSymbols = kept };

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

    /// <summary>両方の分岐を 1 つの木に残せたシンボルを集める。</summary>
    /// <param name="result">展開の結果。</param>
    /// <param name="valueSymbols">値を持つシンボルと、その値。</param>
    /// <param name="macroConflicts">並べ直しで外したシンボル。</param>
    /// <returns>残せたシンボルの名前。</returns>
    /// <remarks>
    /// <para>
    /// 残せたかどうかは展開してみないと分からない。
    /// 設定で指定していても、その領域がマクロを切り替えていたり
    /// 構文の単位で閉じていなければ、今までどおり片方だけが残る。
    /// </para>
    /// <para>
    /// 1 つのシンボルが複数の領域を守っていることがある。
    /// 1 か所でも残せなかったなら、そのシンボルはまだ構成ごとの展開が要る。
    /// 残せた場所があるからといって外すと、残せなかった場所の宣言が見えなくなる。
    /// </para>
    /// </remarks>
    /// <param name="oneTreeConstants">1 本の木で解析する、値の出どころだけで使用したシンボル (<see cref="CollectOneTreeValueConstants"/>)。</param>
    private static HashSet<string> CollectMergedSymbols(
        PreprocessResult result,
        ImmutableDictionary<string, ImmutableArray<int>> valueSymbols,
        ImmutableArray<string> macroConflicts,
        HashSet<string> oneTreeConstants)
    {
        HashSet<string> merged = new(StringComparer.Ordinal);

        foreach (ConditionalTokenRange range in result.ConditionalRegions)
        {
            foreach (string symbol in range.Condition.EnumerateSymbols())
            {
                merged.Add(symbol);
            }
        }

        // 中身が #define だけの分岐は、並べても範囲に現れない。
        if (!result.MergedSymbols.IsDefaultOrEmpty)
        {
            merged.UnionWith(result.MergedSymbols);
        }

        merged.ExceptWith(result.DeclinedBothBranchSymbols);

        // 値の条件が 1 つでも並べられなかったなら、その名前のほかの値の条件も並べられていない。
        // 並べられなかった #if PROBE_IRRADIANCE_FORMAT == 0 / #elif == 1 の連なりは、既定の値 (0) の側しか読んでいない。
        // ほかの場所で == 1 を並べていても、== 1 を有効にした構成を作らないと、この連なりの == 1 の側はどの木にも載らず、
        // そこで使う宣言を「== 1 のときは無い」(CF0315) と報告していた (Unreal の LumenScreenProbeFiltering.usf)。
        HashSet<string> declinedNames =
        [
            .. result.DeclinedBothBranchSymbols.Select(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : null).OfType<string>(),
        ];

        merged.RemoveWhere(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) && declinedNames.Contains(name));

        // 値の条件を並べた領域は、条件に書かれていない値の構成も表す。値の条件は宣言した値の全体で読むので、
        // #if X == 0 / #else の #else の側は X==1 ∨ X==2 … の構成である。書かれた値 (X==0) だけを並べたと数えると、
        // ほかの値は候補に残り、並べなかった領域が 1 つも無くても値ごとに展開し直していた (Unreal の FXAAShader.usf の DIM_ALPHA_CHANNEL==1)。
        // ただし、名前をコードで展開した場合 ([numthreads(THREADGROUP_SIZE, 1, 1)]) は、木が値ごとに違うので数えない。
        // 並べ直しで外した名前も、その名前のどの値も並べていない。
        HashSet<string> codeValues = result.CodeValueSymbols.IsDefault ? [] : [.. result.CodeValueSymbols];

        // 値の出どころが付いたリテラル (条件ごとの定数) だけで使用した名前は、1 本の木にできる位置だけで使用していれば 1 本の木で解析する。
        // そうでなければ、今までどおり値ごとの木を作る (CollectOneTreeValueConstants)。
        codeValues.UnionWith((result.ValueConstantSymbols.IsDefault ? [] : result.ValueConstantSymbols).Where(s => !oneTreeConstants.Contains(s)));
        HashSet<string> conflictNames =
        [
            .. (macroConflicts.IsDefault ? [] : macroConflicts).Select(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : symbol),
        ];

        foreach ((string name, ImmutableArray<int> values) in valueSymbols)
        {
            if (declinedNames.Contains(name) || codeValues.Contains(name) || conflictNames.Contains(name))
            {
                continue;
            }

            // 並べなかった記録も並べ直しも無く、コードで展開してもいない (または 1 本の木で解析する) 名前は、条件が構成によらないもの (#ifndef X) だけでも、
            // すべての値を並べたと数える。並べなかった領域は必ず記録される (DeclineBothBranchSymbolsIn)。どの値でも木は同じである。
            // 以前は値の条件を 1 つでも並べた場合に限り、Unreal の LumenReflectionTracing.usf の #ifndef THREADGROUP_SIZE / #define THREADGROUP_SIZE 1 だけで
            // THREADGROUP_SIZE の値ごとの木を作っていた。
            merged.UnionWith(values.Select(value => VariantValues.Atom(name, value)));
        }

        return merged;
    }

    /// <summary>
    /// 値の出どころだけで使用したシンボル (<see cref="PreprocessResult.ValueConstantSymbols"/>) のうち、1 本の木で解析できるものを集める。
    /// </summary>
    /// <param name="tree">既定の構成の木。</param>
    /// <returns>1 本の木で解析するシンボル。</returns>
    /// <remarks>
    /// <para>
    /// <b>値を見る判定がすべて構成ごとの値で行える位置で使用したシンボルだけを、1 本の木にする。</b>
    /// 値の出どころが付いたリテラルの値を求める判定は、構成ごとの値を求める手段 (ExpressionTypeBinder.GetLiteralValues・GetArrayLengths) を使用する
    /// (ConstantValueAccessTests が確認する)。次の位置で使用したら、値によって型や解析が変わるので、値ごとの木を作る。
    /// </para>
    /// <list type="bullet">
    /// <item>型の引数 (<c>vector&lt;float, N&gt;</c>・<c>Texture2DMS&lt;float4, N&gt;</c>)。型の名前が値で変わる。</item>
    /// <item>条件ごとに複数回宣言した構造体のフィールドの長さ。フィールドの型を宣言どうしで比較する (ExpressionTypeBinder)。</item>
    /// <item>HLSL でない言語。GLSL などの定数の評価は、構成ごとの値に移していない。</item>
    /// </list>
    /// </remarks>
    private static HashSet<string> CollectOneTreeValueConstants(ShaderSyntaxTree tree)
    {
        PreprocessResult result = tree.PreprocessResult;

        if (result.ValueConstantSymbols.IsDefaultOrEmpty || tree.Language is not Hlsl.Parsing.HlslLanguageOptions)
        {
            return [];
        }

        HashSet<string> constants = [.. result.ValueConstantSymbols];
        ShaderSyntaxNode[] nodes = [.. tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>()];

        foreach (TypeSyntax type in nodes.OfType<TypeSyntax>())
        {
            foreach (ShaderSyntaxToken token in type.TemplateArguments)
            {
                if (token.ValueSymbol is { } symbol)
                {
                    constants.Remove(symbol);
                }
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
                if (token.ValueSymbol is { } symbol)
                {
                    constants.Remove(symbol);
                }
            }
        }

        return constants;
    }

    /// <summary>
    /// 条件ごとに値の違うマクロ (<see cref="PreprocessResult.ConstantMacros"/>) のうち、値によって型や解析が変わる位置で使用したものを集める。
    /// </summary>
    /// <param name="tree">展開した木。</param>
    /// <returns>1 本の木で解析できないマクロの名前。</returns>
    /// <remarks>
    /// 位置は、値の出どころだけで使用したシンボルと同じ (<see cref="CollectOneTreeValueConstants"/>)。
    /// 型の引数と、条件ごとに複数回宣言した構造体のフィールドの長さ。<c>##</c> でつないだか <c>#</c> で文字列にしたマクロも外す
    /// (<see cref="PreprocessResult.PastedConstantMacros"/>)。
    /// </remarks>
    private static HashSet<string> ConstantMacrosNotInOneTree(ShaderSyntaxTree tree)
    {
        HashSet<string> excluded = new(StringComparer.Ordinal);

        if (!tree.PreprocessResult.PastedConstantMacros.IsDefaultOrEmpty)
        {
            excluded.UnionWith(tree.PreprocessResult.PastedConstantMacros);
        }
        ShaderSyntaxNode[] nodes = [.. tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>()];

        foreach (TypeSyntax type in nodes.OfType<TypeSyntax>())
        {
            foreach (ShaderSyntaxToken token in type.TemplateArguments)
            {
                if (token.ConstantMacro is { } macro)
                {
                    excluded.Add(macro);
                }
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
                if (token.ConstantMacro is { } macro)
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

    /// <summary>バリアントの木で、両方の分岐を並べられずに既定の値で読んだシンボルの条件を求める (<see cref="AnalyzedProgram.FixedCondition"/>)。</summary>
    /// <param name="tree">バリアントの木。</param>
    /// <param name="baseline">既定の構成の木。バリアントは、既定の木が並べた領域だけを並べる。既定の木が並べなかったシンボルは、バリアントでも既定の値で読む。</param>
    /// <param name="enabled">有効にしたシンボル。</param>
    /// <param name="options">バリアントを展開した設定 (有効にする前の定義済みマクロを持つ)。</param>
    /// <param name="constraints">宣言から分かる構成の制約。</param>
    /// <param name="macroConflicts">分岐のマクロがコードで使われたために、並べなかったシンボル。</param>
    /// <param name="declared">このコードブロックのシンボル。並べる対象に入っていないものも、既定の値で読む。</param>
    /// <returns>条件。</returns>
    private static SymbolCondition FixedCondition(
        ShaderSyntaxTree tree,
        ShaderSyntaxTree baseline,
        ImmutableArray<string> enabled,
        PreprocessorOptions options,
        SymbolConstraints constraints,
        ImmutableArray<string> macroConflicts,
        ImmutableHashSet<string> declared)
    {
        ImmutableDictionary<string, string> macros = ConfigurationMacros(options.PredefinedMacros, enabled, constraints);
        SymbolCondition condition = SymbolCondition.Always;
        ImmutableArray<string> merged = tree.PreprocessResult.MergedSymbols.IsDefault ? [] : tree.PreprocessResult.MergedSymbols;

        ImmutableArray<string> treeDeclined = tree.PreprocessResult.DeclinedBothBranchSymbols.IsDefault ? [] : tree.PreprocessResult.DeclinedBothBranchSymbols;
        ImmutableArray<string> baselineDeclined = baseline.PreprocessResult.DeclinedBothBranchSymbols.IsDefault ? [] : baseline.PreprocessResult.DeclinedBothBranchSymbols;

        // この木で値の条件を 1 つでも並べた値の名前。その名前は今の値に決まっていない (#if DEBUG は DEBUG==1 だけを並べる)。
        // ただし、どこかで値の条件を並べられなかった名前は、そこを今の値で読んでいるので入れない (CollectMergedSymbols)。
        HashSet<string> declinedValueNames = [.. ValueNames(treeDeclined.Concat(baselineDeclined))];
        HashSet<string> mergedValueNames = [.. ValueNames(merged).Where(name => !declinedValueNames.Contains(name))];

        IEnumerable<string> declined = treeDeclined
            .Concat(baselineDeclined)
            .Concat(macroConflicts.IsDefault ? [] : macroConflicts)
            .Concat(declared.Where(symbol => !options.BothBranchSymbols.Contains(symbol)))

            // 値を持つシンボルは、どの木でも値の 1 つを定義して読む (ConfigurationMacros)。#if X == 1 はその値で決まり、
            // 並べた記録にも並べられなかった記録にも残らない。ほかの値は、その値を有効にしたバリアントで読む。
            // この木で並べなかった値の条件は、この木で定義した値で決まっている。
            .Concat(declared.Where(symbol => VariantValues.TryParseAtom(symbol, out _, out _) && !merged.Contains(symbol)))
            .Distinct(StringComparer.Ordinal);

        foreach (string symbol in declined)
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

    /// <summary>
    /// 並べた分岐のマクロがコードとして展開されたら、そのシンボルを並べずに展開し直す。
    /// </summary>
    /// <param name="environment">環境。単位のコードを読む言語を与える。</param>
    /// <param name="unit">対象の単位。</param>
    /// <param name="blockOptions">プリプロセッサの設定。外した条件ごとの定数のマクロを書き戻す。</param>
    /// <param name="syntaxTimings">段ごとの時間を受け取る先。測らない場合は <see langword="null"/>。</param>
    /// <param name="removed">並べる対象から外したシンボル。名前順に並ぶ。</param>
    /// <param name="prelude">展開に使用した先頭のコード。環境のマクロを定義し分けたもの (<see cref="EnvironmentPrelude"/>) を含む。値ごとの木の展開にも使用する。</param>
    /// <returns>展開して得た構文木。</returns>
    /// <remarks>
    /// <para>
    /// <b>並べてよいかは、展開してみるまで分からない。</b>
    /// 分岐の中の <c>#define</c> は、条件の中でしか使われていなければ並べてよい。
    /// コードの中で使われていないことは、このファイルのトークンを見れば分かるが、
    /// 取り込むヘッダが使うかどうかは並べるかを決める時点では分からない。
    /// </para>
    /// <para>
    /// 先回りして諦めるのではなく、展開してから事実で判断する。
    /// 実際に展開されたシンボルだけを並べる対象から外し、そのブロックを展開し直す
    /// (<see cref="PreprocessResult.MergedMacroConflicts"/>)。
    /// </para>
    /// <para>
    /// <b>有効にすると環境のマクロが変わるシンボルも並べない</b> (<see cref="IShaderEnvironment.PrepareVariant"/>)。
    /// Unity の <c>#pragma target 4.5 DOTS_INSTANCING_ON</c> は、<c>DOTS_INSTANCING_ON</c> の構成だけを <c>SHADER_TARGET</c> 45 でコンパイルする。
    /// 並べると、その分岐の中の <c>#if (SHADER_TARGET &lt; 45)</c> を既定の構成の値 (<c>#pragma target 2.0</c> なら 20) で読み、
    /// URP の <c>UnityInstancing.hlsl</c> の「4.5 以上が要る」<c>#error</c> に到達したことにしていた (Unity 6.6 の URP の Lit など)。
    /// 並べなければ、そのシンボルを有効にした構成を、環境が調整したマクロで展開し直す。
    /// これも、指令 (<c>#pragma target</c>) は取り込んだヘッダにも書けるので、展開してから判断する。
    /// </para>
    /// <para>
    /// <b>値を持つシンボルは、値の一部だけを外さない。外す場合は、その名前の値をすべて外す</b> (<see cref="WithWholeValueAxes"/>)。
    /// </para>
    /// <para>
    /// <b>条件ごとに値の違うマクロ (<see cref="PreprocessorOptions.ConstantMacros"/>) を、値によって型が変わる位置で使用したら、そのマクロを外して展開し直す</b>
    /// (<see cref="ConstantMacrosNotInOneTree"/>)。外したマクロは <paramref name="blockOptions"/> に書き戻す。構成ごとの展開も同じマクロを外す。
    /// </para>
    /// <para>
    /// 繰り返しは、外したシンボルとマクロが増えなくなるまで。並べる対象は毎回減り、外すマクロは毎回増えるので必ず終わる。
    /// </para>
    /// </remarks>
    private static ShaderSyntaxTree ParseWithoutMergedMacroConflicts(
        IShaderEnvironment environment,
        ShaderCompilationUnit unit,
        ref PreprocessorOptions blockOptions,
        ISyntaxTimingRecorder? syntaxTimings,
        out ImmutableArray<string> removed,
        out SourceText? prelude)
    {
        PreprocessorOptions options = blockOptions;
        ImmutableHashSet<string> original = options.BothBranchSymbols;
        SourceText? basePrelude = options.Prelude;
        ShaderSyntaxTree tree = environment.Parse(unit.Text, options, syntaxTimings);

        // 環境のマクロをキーワードの条件で定義し分けたシンボル (EnvironmentPrelude)。
        HashSet<string> conditional = new(StringComparer.Ordinal);

        while (true)
        {
            if (options.ConstantMacros && (!tree.PreprocessResult.ConstantMacros.IsDefaultOrEmpty || !tree.PreprocessResult.PastedConstantMacros.IsDefaultOrEmpty))
            {
                if (tree.Language is not Hlsl.Parsing.HlslLanguageOptions)
                {
                    options = options with { ConstantMacros = false };
                    blockOptions = blockOptions with { ConstantMacros = false };
                    tree = environment.Parse(unit.Text, options, syntaxTimings);
                    continue;
                }

                if (ConstantMacrosNotInOneTree(tree) is { Count: > 0 } excluded)
                {
                    options = options with { ExcludedConstantMacros = options.ExcludedConstantMacros.Union(excluded) };
                    blockOptions = blockOptions with { ExcludedConstantMacros = options.ExcludedConstantMacros };
                    tree = environment.Parse(unit.Text, options, syntaxTimings);
                    continue;
                }
            }

            ImmutableArray<string> conflicts = tree.PreprocessResult.MergedMacroConflicts.IsDefault ? [] : tree.PreprocessResult.MergedMacroConflicts;
            ImmutableArray<string> changing =
            [
                .. SymbolsChangingEnvironmentMacros(environment, unit, tree.PreprocessResult, options)
                    .Where(symbol => !conditional.Contains(symbol)),
            ];

            // 環境のマクロを、キーワードの条件で定義し分けて読めるなら、そのシンボルも並べる。
            bool rewrote = false;

            if (!changing.IsEmpty
                && EnvironmentPrelude(environment, unit, tree.PreprocessResult, options, [.. conditional, .. changing], basePrelude) is { } text)
            {
                conditional.UnionWith(changing);
                changing = [];
                options = options with { Prelude = text };
                rewrote = true;
            }

            ImmutableHashSet<string> kept = options.BothBranchSymbols
                .Except(WithWholeValueAxes(conflicts, options.BothBranchSymbols))
                .Except(changing);

            if (kept.Count == options.BothBranchSymbols.Count && !rewrote)
            {
                break;
            }

            options = options with { BothBranchSymbols = kept };
            tree = environment.Parse(unit.Text, options, syntaxTimings);
        }

        removed = [.. original.Except(options.BothBranchSymbols).Order(StringComparer.Ordinal)];
        prelude = options.Prelude;
        return tree;
    }

    /// <summary>
    /// 有効にすると環境が定義済みのマクロを変えるシンボルについて、そのマクロをシンボルの条件で定義し分けるコードを作る。
    /// </summary>
    /// <param name="environment">環境。</param>
    /// <param name="unit">対象の単位。</param>
    /// <param name="baseline">既定の構成で展開した結果。</param>
    /// <param name="options">展開に使った設定。</param>
    /// <param name="symbols">環境のマクロを変えるシンボル。</param>
    /// <param name="basePrelude">もとの先頭のコード。後ろに続ける。</param>
    /// <returns>先頭のコード。定義し分けられなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// Unity の <c>#pragma target 4.5 DOTS_INSTANCING_ON</c> は、<c>DOTS_INSTANCING_ON</c> の構成だけ <c>SHADER_TARGET</c> を 45 にする。
    /// 次のコードを対象のコードより前に読めば、<c>#if SHADER_TARGET &gt;= 45</c> を <c>DOTS_INSTANCING_ON</c> の条件として読め、
    /// そのシンボルも 1 本の木に並べられる。
    /// </para>
    /// <code>
    /// #undef SHADER_TARGET
    /// #if defined(DOTS_INSTANCING_ON) || defined(_WRITE_RENDERING_LAYERS)
    /// #define SHADER_TARGET 45
    /// #else
    /// #define SHADER_TARGET 35
    /// #endif
    /// </code>
    /// <para>
    /// 値の違うシンボルは、値の大きい順に <c>#elif</c> で並べる (大きい値が勝つ)。すべてのシンボルを同時に有効にしたときの値が
    /// これと一致しなければ、定義し分けない (今までどおり、そのシンボルを並べずに構成ごとに展開する)。
    /// 整数でない値、マクロを削除するもの、値を持つシンボル (<c>QUALITY==1</c>) も定義し分けない。
    /// </para>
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

    /// <summary>並べ直しで外すシンボルに、同じ名前の値の条件をすべて加える。</summary>
    /// <param name="conflicts">並べ直しで外すシンボル。</param>
    /// <param name="merged">今並べているシンボル。</param>
    /// <returns>加えたシンボル。</returns>
    /// <remarks>
    /// 一部の値だけを除くと、除外値の分岐を残りの値のために並べられなかったと記録し、不要な構成を展開する。
    /// 同じ値の軸はまとめて除外する。
    /// </remarks>
    private static IEnumerable<string> WithWholeValueAxes(ImmutableArray<string> conflicts, ImmutableHashSet<string> merged)
    {
        HashSet<string> names = new(
            conflicts.Select(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : null).OfType<string>(),
            StringComparer.Ordinal);

        return names.Count == 0
            ? conflicts
            : conflicts.Concat(merged.Where(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) && names.Contains(name)));
    }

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
                if (token.Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    identifiers.Add(token.Text);
                }
            }
        }
    }
}
