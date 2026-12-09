using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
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

// 入力からセマンティックモデルを組み立てる。
// 組み立てと、組み立て終えたものへの問い合わせを分ける。ShaderCompilation はルールが使う型で、「このシェーダーについて何が分かっているか」に答えるのが仕事である。
// 一方ここにあるのは、展開・構成ごとの解析・宣言の集約といった、1 度だけ行う手順である。同じ型に置くと、公開されている面が実際より広く見える。
// .shader と HLSL 単体ファイルで違うのは、Build へ渡すブロックの取り出し方だけである。以降の道が分かれていないので、片方だけ検査が抜けることがない。
internal static class ShaderCompilationBuilder
{
    // 取り出したコードブロックからセマンティックモデルを組み立てる。
    // text は解析対象のソーステキスト。
    // units は解析するコンパイル単位。
    // codeText は利用者が書いた HLSL だけを残したテキスト。
    // environment は環境。構成の空間の読み方と、単位ごとの設定を与える。
    // source は環境が解析したファイルそのものの情報 (ファイル全体の構文木と、その診断)。
    // .shader と HLSL 単体ファイルで違うのは、ここへ渡す単位の取り出し方だけである。以降の道が分かれていないので、片方だけ検査が抜けることがない。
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
                environment, unit, blockOptions, options.SyntaxTimings, out ImmutableArray<string> macroConflicts);

            VariantSpace treeVariants = environment.ReadVariants(unit, tree.PreprocessResult);

            // 取り込んだヘッダの宣言は、取り込んでみるまで分からない。
            // ヘッダが宣言していたなら、その分も並べる対象にして展開し直す。
            if (TryAddIncludedSymbols(tree, treeVariants, ref blockSymbols, ref constraints))
            {
                includedSymbols = blockSymbols.Except(ownSymbols);
                blockOptions = BlockOptions(baseOptions, blockSymbols, constraints, options, includedSymbols);

                tree = ParseWithoutMergedMacroConflicts(
                    environment, unit, blockOptions, options.SyntaxTimings, out macroConflicts);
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
                SelectVariantSymbols(tree, treeVariants, text, defaults, includedSymbols, macroConflicts);

            PreprocessorOptions variantOptions = blockOptions with
            {
                PredefinedMacros = baseOptions.PredefinedMacros,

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

    // 解析したコードブロックから集めた索引。
    // 1 つの .shader の中身は、何度も別々に解析される。Pass ごとに共通コード片を差し込んで展開し直し、さらにシンボル構成ごとに展開し直す。どの解析結果からも同じ索引へ積み上げる必要がある。
    // 積み上げ先をまとめて 1 つの型にしておかないと、構築の手続きが 7 つの入れ物を抱えたまま長くなり、どれをどこで更新しているのかが読めなくなる。
    private sealed class DeclarationIndex
    {
        // 名前ごとの uniform 宣言。
        public Dictionary<string, List<UniformSymbol>> UniformsByName { get; } = new(StringComparer.Ordinal);

        // 名前ごとの宣言の数。
        public Dictionary<string, int> DeclarationCounts { get; } = new(StringComparer.Ordinal);

        // 解析したコードに現れない場所に現れた識別子。「見つからない」を根拠にする検査を見送る根拠になる。
        // UnanalyzedIdentifiers に、呼び出されなかったマクロの本体に現れた名前を足したもの。Complete を呼ぶまでは揃っていない。
        public HashSet<string> InactiveIdentifiers => _all.Inactive;

        // どの構成でも解析されなかった非活性領域に現れた識別子。
        // Complete を呼ぶまでは揃っていない。
        public HashSet<string> UnanalyzedIdentifiers => _all.Unanalyzed;

        // コードブロックごとの、解析したコードに現れない場所に現れた識別子 (InactiveIdentifiers のブロック版)。
        // 別々にコンパイルされるブロック (Pass、カーネル) の読み飛ばしを混ぜないためにある。ある Pass の非活性領域に名前があっても、別の Pass の構成でその名前が現れることにはならない。
        // Complete を呼ぶまでは揃っていない。
        public Dictionary<(int Start, string? Kernel), HashSet<string>> InactiveIdentifiersByBlock { get; } = [];

        // シェーダー全体の読み飛ばし。
        private readonly SkippedNames _all = new();

        // コードブロックごとの読み飛ばし。
        private readonly Dictionary<(int Start, string? Kernel), SkippedNames> _byBlock = [];

        // 現れた #include のパス。解決の成否は問わない。
        public SortedSet<string> IncludePaths { get; } = new(StringComparer.OrdinalIgnoreCase);

        // 解決できなかった #include のパス。
        public SortedSet<string> UnresolvedIncludes { get; } = new(StringComparer.Ordinal);

        // 解析結果 1 つ分を索引へ取り込む。
        // tree は解析して得た構文木。
        // declarations はその構成で見つかった宣言。
        // block はその木のコードブロックの鍵 (AnalyzedProgram.BlockKey)。
        // variants はその木から読んだ構成の空間。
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

        // すべての構成を取り込んだあとで、どの構成でも解析されなかった場所の名前を確定する。
        // filePath は解析しているファイルのパス。
        // fixedConfiguration はシンボルの構成を 1 つに固定した解析かどうか (SemanticsOptions.FixedSymbolConfiguration)。
        // ある構成で読み飛ばした場所でも、別の構成が解析していれば「見えていない」ではない。#ifdef _A の中は、_A を有効にした構成の木に載っている。そこにある宣言や参照は、その構成の索引に入っている。
        // 名前だけで「どこかで読み飛ばされた名前」を見送りの根拠にすると、その構成で実際に使われていない uniform まで「使われているかもしれない」ことになる。
        // 別の構成の展開結果に同じ位置のトークンがあれば、その構成が解析している。マクロ展開で生まれたトークンは呼び出し位置を持つので数えない。ファイルはパスで見分ける。
        // コードブロックごとに別のマスクしたテキストを解析するが、どれも元のファイルと同じ長さ・同じ位置を持つ。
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

    // 解析した木のどれにも現れず、読み飛ばした場所やマクロの本体にだけ現れた名前を集める。
    // シェーダー全体の分と、コードブロックごとの分を同じ手順で作る (DeclarationIndex)。
    private sealed class SkippedNames
    {
        // 取り込んだ解析結果。読み飛ばした位置を、別の構成が解析したかを確認するのに使う。
        private readonly List<(ShaderSyntaxTree Tree, VariantSpace Variants)> _trees = [];

        // 解析しているファイル自身と、利用者が書いたヘッダの非活性領域に現れた識別子。ファイルと開始位置から名前を引く。
        private readonly Dictionary<(string File, int Start), string> _skippedRootIdentifiers = [];

        // どの構成でも解析されなかった非活性領域に現れた識別子。
        public HashSet<string> Unanalyzed { get; } = new(StringComparer.Ordinal);

        // Unanalyzed に、呼び出されなかったマクロの本体に現れた名前を足したもの。
        public HashSet<string> Inactive { get; } = new(StringComparer.Ordinal);

        // 解析結果 1 つ分を取り込む。
        // tree は解析して得た構文木。
        // variants はその木から読んだ構成の空間。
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

        // すべての構成を取り込んだあとで、どの構成でも解析されなかった場所の名前を確定する。
        // filePath は解析しているファイルのパス。
        // fixedConfiguration はシンボルの構成を 1 つに固定した解析かどうか。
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

        // シンボルだけで外れた分岐の名前を、見えていない名前から外す。
        // filePath は解析しているファイルのパス。
        // 構成を固定した解析では、その分岐はこの構成でコンパイルされないコードである。外れた範囲は、条件に書かれた名前がすべて宣言されたシンボルであるものに限る。
        // 環境の条件 (SHADER_API_*) が混ざる範囲は、構成を固定しても値が分からない。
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

    // 利用者のヘッダかを決める手続きから、import で取り込んだモジュール (Slang) のファイルを除く。
    // isUserInclude は元の手続き。
    // programs はプログラム。取り込みの記録から、モジュールのファイルを引く。
    // モジュールのファイルを除いた手続き。モジュールが無ければ元のまま。
    // モジュールは、それぞれ単独で解析するファイルである。取り込む側の解析で、モジュールの中に指摘を出さない(関数の本体は読んでいないので、戻り値の無い経路などを誤って報告する)。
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

    // 追加で展開するシンボルを選ぶ。
    // tree は既定の構成での解析結果。
    // variants はその木から読んだ構成の空間。
    // text は解析対象のソーステキスト。
    // defaults は既定の構成で定義するシンボル。1 つだけ有効にした構成は既定の構成と同じなので作らない。
    // includedSymbols は取り込んだヘッダ自身が宣言したシンボル。
    // macroConflicts は並べた分岐のマクロが使われたために、並べる対象から外して展開し直したシンボル。並べる対象でないシンボルの条件は、並べられなかったとも記録されないので、ここから拾う。
    // 展開するシンボル。優先する順に並べる。上限は PlanExpansions が当てる。
    // そのファイル自身が条件で見ているシンボルだけを対象にする。Unity 同梱の URP シェーダーは 40 を超えるシンボルを宣言することがあり、すべてを展開すると現実的な時間で終わらない。
    // 一方、そのファイルの条件が見ていないシンボルを有効にしても、そのファイルのコードは 1 行も変わらない。
    // 宣言されていないシンボルは対象にしない。宣言が無ければ切り替えようがなく、その分岐は決して通らない(それ自体は CF0201 が報告する)。
    // 並び順を名前で固定するのは、上限に達したときにどれが選ばれるかを実行のたびに変えないためである。
    // ヘッダでしか条件に現れないキーワードも、そこで並べられなければ構成を作る。.shader で宣言して共通の .hlsl の機能だけを切り替える運用では、解析しているファイルに条件が 1 つも無い。
    // 上限に達したときに落ちるのは、これらからにする。
    // 条件に書かれた論理積は、そのまま 1 つの構成として作る。#if defined(_A) && defined(_B) の中は、どちらか一方だけの構成には現れない。
    // 組み合わせをすべて作れば構成は 2ⁿ になるが、書かれている組だけなら書いた数で収まる。
    private static ImmutableArray<ImmutableArray<string>> SelectVariantSymbols(
        ShaderSyntaxTree tree,
        VariantSpace variants,
        SourceText text,
        HashSet<string> defaults,
        ImmutableHashSet<string> includedSymbols,
        ImmutableArray<string> macroConflicts)
    {
        PreprocessResult result = tree.PreprocessResult;

        HashSet<string> declared = [.. variants.Symbols];

        // 両方の分岐を 1 つの木に残せたシンボルは、バリアントとして展開し直す必要が無い。
        // 残せたかどうかは展開してみないと分からないので、展開の結果を見て判断する。
        HashSet<string> alreadyMerged = CollectMergedSymbols(result);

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

    // 展開する構成の計画。
    // Configurations は展開する構成。1 件が 1 回の展開で、同時に有効にするシンボルを並べる。
    // IsPacked はその構成が、互いに関係しないキーワードをまとめたものかどうか。Configurations と同じ順に並ぶ。
    // Unexplored は上限に収まらなかった候補。
    private sealed record ExpansionPlan(
        ImmutableArray<ImmutableArray<string>> Configurations,
        ImmutableArray<bool> IsPacked,
        ImmutableArray<ImmutableArray<string>> Unexplored);

    // 1 つのまとめに入れるキーワードの上限。
    // 1 つでも違いのキーワードを決められなければ、まとめ全体を 1 つずつ展開し直す。大きくしすぎると、1 つの誤算で展開し直す数が増える。
    private const int MaxPackSize = 8;

    // 候補を、上限までの展開の回数に割り当てる。
    // candidates は候補。優先する順に並ぶ。
    // tree は既定の構成の木。
    // constraints は宣言から分かる構成の制約。
    // 展開の計画。
    // 互いに関係しないキーワードは、1 回の展開にまとめる。まとめたキーワードは、1 つずつ展開したときとは違う文脈 (ほかのキーワードも有効) で解析されるが、どの組み合わせも実在する構成である。
    // 違いがどのキーワードのものかは、展開のあとで確かめる(VerifyPacked)。
    // まとめるのは 1 つずつの候補のうち、分岐の中でマクロを定義・削除せず、ヘッダも取り込まないものだけである(PreprocessResult.MacroAffectingSymbols)。
    // そうしたキーワードは、有効にすると連なりの外の展開まで変わるので、違いがどのキーワードのものかを連なりから言えない。
    // 同じまとめに入れないもの:同時には有効にならないもの (同じ宣言の行)、条件に論理積で書かれた組 (その組の構成を別に作る)。
    // 既にあるまとめに入るなら、上限を越えた候補でもまとめに入れる。展開の回数は増えない。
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

    // トップレベルの宣言ごとに、その中にある連なりが見ているキーワードを集める。
    // root は既定の構成の木の根。
    // regions は構成によって結果が変わる連なり。
    // 2 つ以上のキーワードが集まった宣言ごとのキーワード。
    // ヘッダ込みで宣言も連なりも数千になるので、ファイルごとに開始位置で並べて二分探索する。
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

    // 2 つの名前を、順序によらない組にする。
    // a は1 つ目。
    // b は2 つ目。
    // 名前順に並べた組。
    private static (string, string) OrderedPair(string a, string b)
        => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    // まとめた構成の木を既定の木と突き合わせ、違いのそれぞれにキーワードを決める。
    // baseline は既定の構成の木。
    // packed はまとめた構成で展開した結果。
    // baselineRegions は既定の構成の、構成によって結果が変わる連なり。
    // constraints は宣言から分かる構成の制約。
    // filePath は解析しているファイルのパス。
    // isUserFile は利用者が書いたヘッダかを答える処理 (SemanticsOptions.IsUserInclude)。そのヘッダの文・宣言も選択肢にする。
    // 突き合わせた結果。1 つでも決められない違いがあれば null。
    // 違いのノードを囲む連なりが、まとめたキーワードのうち 1 つだけを見ていれば、そのキーワードの違いとする(KeywordRegionIndex)。
    // 既定の木にしか無いノードは既定の木の連なりで、まとめた木にしか無いノードはまとめた木の連なりで見る。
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

    // まとめたキーワードの違いどうしが、互いの解析を変えられない位置にあるかを判定する。
    // merged は違いごとにキーワードを決めた突き合わせの結果。
    // どの 2 つのキーワードの違いも分かれていれば true。
    // まとめてよいのは、1 つずつ展開したときと解析の結果が変わらないキーワードだけである。まとめた木で _A の違いを解析するとき、_B も有効になっている。
    // _B の違いが _A の違いの解析に関われば、「_A だけのときに壊れるコード」が_B に隠されて見えなくなる (_A の中で使う名前を _B が宣言する、同じ関数の中で _B が return を足す、など)。
    // そこで次のどちらかがあれば、まとめを捨てて 1 つずつ展開し直す。
    // 2 つのキーワードの違いが、同じトップレベルの宣言 (関数・構造体・cbuffer など) の中にある
    // 一方の違いが宣言する名前が、もう一方の違いに現れる
    // これを満たせば、あるキーワードの違いの解析に使われるものは、ほかのキーワードの違いの外にあり、どちらの木でも同じである。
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

    // まとめたキーワード 1 つの違いが占める範囲と、宣言する名前・現れる名前。
    private sealed class MemberFootprint
    {
        private readonly List<(string File, int Start, int End)> _topLevel = [];
        private readonly HashSet<string> _declared = new(StringComparer.Ordinal);
        private readonly HashSet<string> _identifiers = new(StringComparer.Ordinal);

        // 違いの部分木 1 つを足す。
        // node は部分木の根。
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

        // もう一方のキーワードの違いと関わり合うかを判定する。
        // other はもう一方。
        // 関わり合えば true。
        public bool Interferes(MemberFootprint other)
            => _topLevel.Any(a => other._topLevel.Any(
                   b => string.Equals(a.File, b.File, StringComparison.Ordinal) && a.Start < b.End && b.Start < a.End))
               || _declared.Overlaps(other._identifiers)
               || other._declared.Overlaps(_identifiers);
    }

    // 条件に書かれた論理積のうち、構成として作るものを選ぶ。
    // result は展開の結果。
    // declared は宣言されているシンボル。
    // alreadyMerged は両方の分岐を 1 つの木に残せたシンボル。
    // defaults は既定の構成で定義するシンボル。
    // singles は1 つずつの構成として作るシンボル。
    // constraints は宣言から分かる構成の制約。
    // filePath は解析しているファイル。ここに書かれた条件の組を先に置く。
    // 構成として作る組。並び順は決定的である。
    // 組の中のシンボルは、すべて宣言されていなければならない。宣言の無いシンボルは切り替えようがない (それ自体は CF0201 が報告する)。
    // 両方の分岐を並べたシンボルが混ざっていてもよい。
    // 並べた #ifdef _A の中の、並べられなかった #ifdef _B は、既定の構成では _B が無いので読み飛ばされ、_B の構成では _A が無いので読み飛ばされる。
    // 組の全部を並べたなら、その領域は既定の構成の木に載っているので作らない。
    // 同じ宣言に並べたシンボルどうしの組は作らない。#pragma multi_compile _ _X _Y の _X と _Y は同時に有効にならない。
    // 取り込んだヘッダの宣言も見る (展開の途中では、このブロック自身の宣言しか見ていない)。
    // 既定の構成で定義するシンボルは組から除く。
    // #pragma multi_compile MODE_A MODE_B の MODE_A は既定の構成で定義してあるので、MODE_A と _X の組は _X だけの構成と同じである。
    // 1 つだけの組も、1 つずつの構成に無ければ作る。
    // #ifdef MODE_A ... #else の #else は MODE_B を有効にしないと通らないが、条件に MODE_B が書かれていなければ、1 つずつの構成の候補には入らない(SymbolConstraints.EnumerateRequiredCombinations)。
    // このファイルに書かれた条件の組を先に置く。取り込んだヘッダに書かれた条件の組も作るが、上限に達したときに落ちるのはヘッダ側からにする。
    // 並び順は、組の中身を並べた文字列で固定する。上限に達したときにどれが落ちるかを、実行のたびに変えない。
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

    // 組から、既定の構成で定義するシンボルを除く。
    // combination は対象の組。
    // defaults は既定の構成で定義するシンボル。
    // 除いた組。
    private static ImmutableArray<string> WithoutDefaults(ImmutableArray<string> combination, HashSet<string> defaults)
        => combination.Any(defaults.Contains) ? [.. combination.Where(s => !defaults.Contains(s))] : combination;

    // すべてのシンボルが定義されている、という条件を作る。
    // symbols は対象のシンボル。
    // 作った条件。
    private static SymbolCondition RequireAll(ImmutableArray<string> symbols)
        => symbols.Aggregate(SymbolCondition.Always, (condition, symbol) => condition.And(SymbolCondition.Symbol(symbol)));

    // 取り込んだヘッダが宣言したシンボルを、並べる対象に足す。
    // tree は1 度目の展開の結果。
    // variants は1 度目の展開の結果から読んだ構成の空間。取り込んだヘッダの宣言も含む。
    // blockSymbols は並べる対象のシンボル。足した結果を書き戻す。
    // constraints は宣言から分かる構成の制約。ヘッダの宣言も見たものを書き戻す。
    // 足したものがあり、展開し直す価値があるかどうか。
    // ヘッダの #pragma は、取り込んでみるまで分からない。共通の関数を Common.hlsl に切り出し、そこに #pragma multi_compile も置く書き方は珍しくない。
    // このブロックのテキストを読むだけでは、その宣言が見えない。見えないまま展開すると、ヘッダの #ifdef は既定の構成の側しか読まれず、もう一方の側にあるコードは一度も検査されない。
    // 条件で見ていないシンボルを足しても、コードは 1 行も変わらない。展開をもう 1 度行うのは、ヘッダが宣言したシンボルの #ifdef が実際にある場合だけにする。
    // Unity 同梱のヘッダはほとんど宣言を持たないので、ふだんはここで止まる。
    // 制約も宣言から拾い直す。同じ行に並べたシンボルを同時に定義された形で並べてしまうと、実在しない構成のコードを検査することになる。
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

    // コードブロックを展開する設定を作る。
    // baseOptions はこのブロックのマクロを重ねた設定。
    // blockSymbols は並べる対象のシンボル。
    // constraints は宣言から分かる構成の制約。
    // includedSymbols は取り込んだヘッダ自身が宣言したシンボル。
    // 作った設定。
    // _ の無い multi_compile の行は、既定の構成でも先頭のシンボルを定義する。「どれも無い」構成は実在しない。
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
        };

    // 設定のシンボルだけを差し替えた複製を返す。
    // options は元の設定。
    // kept は両方の分岐を残すシンボル。
    // 差し替えた設定。
    // 項目を書き写さない。設定が 1 つ増えたときに、ここだけ古いままになるのを避ける。
    private static PreprocessorOptions WithBothBranchSymbols(
        PreprocessorOptions options,
        ImmutableHashSet<string> kept)
        => options with { BothBranchSymbols = kept };

    // このブロックだけで定義されるマクロを重ねた複製を返す。
    // options は元の設定。
    // extra は重ねるマクロ。無い場合は null。
    // 重ねた設定。重ねるものが無ければ元の設定。
    // #pragma kernel がカーネルごとに並べたマクロがここへ来る。ブロック側が勝つ。 カーネルの指定はそのカーネルをコンパイルするときの事実であり、コマンドラインの既定より具体的である。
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

    // 両方の分岐を 1 つの木に残せたシンボルを集める。
    // result は展開の結果。
    // 残せたシンボルの名前。
    // 残せたかどうかは展開してみないと分からない。設定で指定していても、その領域がマクロを切り替えていたり構文の単位で閉じていなければ、今までどおり片方だけが残る。
    // 1 つのシンボルが複数の領域を守っていることがある。1 か所でも残せなかったなら、そのシンボルはまだ構成ごとの展開が要る。残せた場所があるからといって外すと、残せなかった場所の宣言が見えなくなる。
    private static HashSet<string> CollectMergedSymbols(PreprocessResult result)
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

        return merged;
    }

    // 1 つの構成で展開した結果 1 件分。
    // EnabledSymbols は有効にしたシンボル。
    // Tree は展開して得た構文木。
    // Declarations はその構成で見つかった宣言。
    private readonly record struct SymbolExpansion(
        ImmutableArray<string> EnabledSymbols,
        ShaderSyntaxTree Tree,
        DeclarationSet Declarations);

    // 構成ごとに展開する。
    // environment は環境。単位のコードを読む言語を与える。
    // unit は展開する単位。
    // baseline は既定の構成で展開した結果 (環境が構成ごとのマクロを決めるのに使う)。
    // configurations は展開する構成。1 件が 1 つの構成で、同時に有効にするシンボルを並べる。
    // options はプリプロセッサの設定。
    // constraints は宣言から分かる構成の制約。どれか 1 つが必ず有効な行の既定を決めるのに使う。
    // syntaxTimings は段ごとの時間を受け取る先。測らない場合は null。
    // 展開した結果。configurations と同じ順序で並ぶ。
    // 展開はシンボルごとに独立している。どの構成も同じ入力を読み、互いの結果を参照しない。1 件あたり 100ms を超えることもあり、エディタでは保存から指摘が出るまでの間隔にそのまま乗る。
    // 取り込む順序は変えない。結果を添字の位置へ書き戻し、呼び出し側は順番に取り出す。uniform の一覧や出現回数は取り込んだ順に積み上がるため、実行のたびに順序が変わると、同じ入力から違う報告が出る。
    // 1 件しかないときは並列にしない。仕事より段取りのほうが高くつく。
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

    // 構成 1 つ分の定義済みマクロを作る。
    // predefined は構成に関わらず定義するマクロ。
    // enabledSymbols は有効にするシンボル。
    // constraints は宣言から分かる構成の制約。
    // 作ったマクロ。
    // どれか 1 つが必ず有効な行は、どれも有効にしていなければ先頭を定義する。
    // #pragma multi_compile MODE_A MODE_B で MODE_B を有効にした構成は MODE_A を定義せず、どちらも選んでいない構成は MODE_A を定義する。
    // 定義しないと、Unity がコンパイルしない「どちらも無い」構成を解析することになる。どれを選んでも実在する構成の 1 つなので、宣言に書かれた先頭を選ぶ。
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

    // 有効にした値の条件と同時には成り立たない、別の名前の今の値を、両立する値に替える。
    // macros は構成のマクロ。
    // enabledSymbols は有効にしたシンボル。
    // constraints は宣言から分かる構成の制約。
    // 替えたマクロ。
    // 値の条件どうしの制約は、片方の値を決めるともう片方の値も決めることがある。
    // Unreal の TSRDecimateHistory.usf の DIM_16BIT_VALU は、CFLAG_AllowRealTypes (PLATFORM_SUPPORTS_REAL_TYPES) が 0 なら 1 にならない (exclude)。
    // DIM_16BIT_VALU==1 の構成を既定の値 0 のまま解析すると、実在しない構成になる。
    // その木の構成の条件が「決して成り立たない」になり、中の宣言と使用の条件を照らせず、値ごとに複製した宣言の別の側を参照して、型を変換できないと報告していた (CF0410)。
    // 替える値は、制約に現れる同じ名前の値の条件から選ぶ。有効にしたどのシンボルとも同時に成り立たないものは選ばない。選べなければ替えない (今までどおり)。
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

    // バリアントの木で、両方の分岐を並べられずに既定の値で読んだシンボルの条件を求める (AnalyzedProgram.FixedCondition)。
    // tree はバリアントの木。
    // baseline は既定の構成の木。バリアントは、既定の木が並べた領域だけを並べる。既定の木が並べなかったシンボルは、バリアントでも既定の値で読む。
    // enabled は有効にしたシンボル。
    // options はバリアントを展開した設定 (有効にする前の定義済みマクロを持つ)。
    // constraints は宣言から分かる構成の制約。
    // macroConflicts は分岐のマクロがコードで使われたために、並べなかったシンボル。
    // declared はこのコードブロックのシンボル。並べる対象に入っていないものも、既定の値で読む。
    // 条件。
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

    // 並べた分岐の中で到達した #error を、その分岐の条件の構成として記録する。
    // errorConfigurations は記録先。
    // block はコードブロック。
    // enabled は木の構成で有効にしたシンボル。既定の木なら空。
    // result は木の展開の結果。
    // baseline は既定の木の展開の結果。構成ごとの木なら、既定の木も到達したものは記録しない。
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

    // 構成ごとの木が到達した #error のうち、既定の木の到達しないもの。
    // variant は構成ごとの木の展開の結果。
    // baseline は既定の木の展開の結果。
    // 位置。
    private static ImmutableArray<Location> NewErrors(PreprocessResult variant, PreprocessResult baseline)
        =>
        [
            .. variant.ReachedErrorDirectives.Where(location => baseline.ReachedErrorDirectives.IsDefaultOrEmpty
                                                               || !baseline.ReachedErrorDirectives.Any(b => b.FilePath == location.FilePath && b.Span == location.Span)),
        ];

    // 構成ごとの木が、既定の木の到達しない #error に到達したかを判定する。
    // variant は構成ごとの木の展開の結果。
    // baseline は既定の木の展開の結果。
    // 届いたなら true。
    private static bool ReachesNewError(PreprocessResult variant, PreprocessResult baseline)
        => !variant.ReachedErrorDirectives.IsDefaultOrEmpty
           && variant.ReachedErrorDirectives.Any(location => baseline.ReachedErrorDirectives.IsDefaultOrEmpty
                                                             || !baseline.ReachedErrorDirectives.Any(b => b.FilePath == location.FilePath && b.Span == location.Span));

    // 値の条件から、名前を取り出す。
    // symbols はシンボル。値の条件でないものは飛ばす。
    private static IEnumerable<string> ValueNames(IEnumerable<string> symbols)
        => symbols.Select(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : null).OfType<string>();

    // シンボルを有効にするマクロを定義する。
    // macros は元のマクロ。
    // symbol はシンボル。値の条件 (QUALITY==2) なら、その値で定義する。
    // 定義したマクロ。
    // Unity と同じく、値を持たないシンボルは値 1 のマクロとして定義する。
    private static ImmutableDictionary<string, string> Define(ImmutableDictionary<string, string> macros, string symbol)
        => VariantValues.TryParseAtom(symbol, out string? name, out int value)
            ? macros.SetItem(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : macros.SetItem(symbol, "1");

    // シンボルの値がマクロで決まっているかを判定する。
    // macros はマクロ。
    // symbol はシンボル。値の条件なら、その名前が定義されているかを見る。
    // 決まっていれば true。
    private static bool IsDefinedBy(ImmutableDictionary<string, string> macros, string symbol)
        => VariantValues.TryParseAtom(symbol, out string? name, out _)
            ? macros.ContainsKey(name)
            : macros.ContainsKey(symbol);

    // 並べた分岐のマクロがコードとして展開されたら、そのシンボルを並べずに展開し直す。
    // environment は環境。単位のコードを読む言語を与える。
    // unit は対象の単位。
    // options はプリプロセッサの設定。
    // syntaxTimings は段ごとの時間を受け取る先。測らない場合は null。
    // removed は並べる対象から外したシンボル。名前順に並ぶ。
    // 展開して得た構文木。
    // 並べてよいかは、展開してみるまで分からない。分岐の中の #define は、条件の中でしか使われていなければ並べてよい。
    // コードの中で使われていないことは、このファイルのトークンを見れば分かるが、取り込むヘッダが使うかどうかは並べるかを決める時点では分からない。
    // 先回りして諦めるのではなく、展開してから事実で判断する。実際に展開されたシンボルだけを並べる対象から外し、そのブロックを展開し直す(PreprocessResult.MergedMacroConflicts)。
    // 有効にすると環境のマクロが変わるシンボルも並べない (IShaderEnvironment.PrepareVariant)。
    // Unity の #pragma target 4.5 DOTS_INSTANCING_ON は、DOTS_INSTANCING_ON の構成だけを SHADER_TARGET 45 でコンパイルする。
    // 並べると、その分岐の中の #if (SHADER_TARGET < 45) を既定の構成の値 (#pragma target 2.0 なら 20) で読み、URP の UnityInstancing.hlsl の「4.5 以上が要る」#error に到達したことにしていた (Unity 6.6 の URP の Lit など)。
    // 並べなければ、そのシンボルを有効にした構成を、環境が調整したマクロで展開し直す。これも、指令 (#pragma target) は取り込んだヘッダにも書けるので、展開してから判断する。
    // 値を持つシンボルは、値の一部だけを外さない。外す場合は、その名前の値をすべて外す (WithWholeValueAxes)。
    // 繰り返しは、外したシンボルが増えなくなるまで。並べる対象は毎回減るので必ず終わる。
    private static ShaderSyntaxTree ParseWithoutMergedMacroConflicts(
        IShaderEnvironment environment,
        ShaderCompilationUnit unit,
        PreprocessorOptions options,
        ISyntaxTimingRecorder? syntaxTimings,
        out ImmutableArray<string> removed)
    {
        ImmutableHashSet<string> original = options.BothBranchSymbols;
        ShaderSyntaxTree tree = environment.Parse(unit.Text, options, syntaxTimings);

        while (true)
        {
            ImmutableArray<string> conflicts = tree.PreprocessResult.MergedMacroConflicts.IsDefault ? [] : tree.PreprocessResult.MergedMacroConflicts;
            ImmutableHashSet<string> kept = options.BothBranchSymbols
                .Except(WithWholeValueAxes(conflicts, options.BothBranchSymbols))
                .Except(SymbolsChangingEnvironmentMacros(environment, unit, tree.PreprocessResult, options));

            if (kept.Count == options.BothBranchSymbols.Count)
            {
                break;
            }

            options = options with { BothBranchSymbols = kept };
            tree = environment.Parse(unit.Text, options, syntaxTimings);
        }

        removed = [.. original.Except(options.BothBranchSymbols).Order(StringComparer.Ordinal)];
        return tree;
    }

    // 並べるシンボルのうち、それだけを有効にすると環境が定義済みのマクロを変えるもの (IShaderEnvironment.PrepareVariant)。
    // environment は環境。
    // unit は対象の単位。
    // baseline は既定の構成で展開した結果。
    // options は展開に使った設定。
    // そういうシンボル。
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

    // 並べ直しで外すシンボルに、同じ名前の値の条件をすべて加える。
    // conflicts は並べ直しで外すシンボル。
    // merged は今並べているシンボル。
    // 加えたシンボル。
    // 値の一部だけを外すと、残った値の条件を解析できない。外した値 (既定の構成の値を含む) は、その木では決まった値で展開される。
    // 残った値の条件は並べる対象のままなので、#if Q == 0 のような外した値の条件を、残った値のために並べられなかったと記録し、残った値の構成を作っていた。
    // Unreal 向けに生成する ShaderlynVertexFactoryDefines.ush は、頂点ファクトリの値ごとに書き分けたマクロの使用で、定義がある値 (0〜15) だけを並べ直す。
    // MeshDecals.usf では、定義が存在しない値 (16〜20) の構成を作り、上限 (CF0102) に届いていた。
    private static IEnumerable<string> WithWholeValueAxes(ImmutableArray<string> conflicts, ImmutableHashSet<string> merged)
    {
        HashSet<string> names = new(
            conflicts.Select(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) ? name : null).OfType<string>(),
            StringComparer.Ordinal);

        return names.Count == 0
            ? conflicts
            : conflicts.Concat(merged.Where(symbol => VariantValues.TryParseAtom(symbol, out string? name, out _) && names.Contains(name)));
    }

    // 既定の構成で定義するシンボルを求める。
    // predefined は構成に関わらず定義するマクロ。
    // constraints は宣言から分かる構成の制約。
    // 既定の構成で定義するシンボル。
    // これを 1 つだけ有効にした構成は、既定の構成と同じである。バリアントとして作り直す必要がない。
    private static HashSet<string> DefaultSymbols(
        ImmutableDictionary<string, string> predefined,
        SymbolConstraints constraints)
        => [.. constraints.RequiredGroups.Where(g => !g.Any(symbol => IsDefinedBy(predefined, symbol))).Select(g => g[0])];

    // 指定した構成で展開する。
    // environment は環境。単位のコードを読む言語を与える。
    // unit は展開する単位。
    // baseline は既定の構成で展開した結果 (環境が構成ごとのマクロを決めるのに使う)。
    // enabledSymbols は有効にするシンボル。
    // options はプリプロセッサの設定。
    // constraints は宣言から分かる構成の制約。どれか 1 つが必ず有効な行の既定を決めるのに使う。
    // syntaxTimings は段ごとの時間を受け取る先。測らない場合は null。
    // 展開した結果。
    // 2 つ以上を同時に有効にするのは、論理積で守られた領域のためである。Unity がシンボルを値 1 のマクロとして定義するのに合わせる。
    // 有効にしたシンボル以外は、既定の構成と同じく両方の分岐を並べる。突き合わせは「既定の木にあってバリアントに無いものは、そのシンボルのときは無い」と読む。
    // 並べずに展開すると、既定の木で並べた別のシンボルの分岐までバリアントから消え、無関係なシンボルの否定がその分岐の条件に付く。
    // 有効にしたシンボルと同時には有効にならないシンボルも並べない。この構成では無いと決まっている。並べると、#ifdef _X の中の #ifdef _Y が _Y の構成で通ってしまう。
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

    // マクロ定義の本体に現れた識別子を集める。
    // macros は処理完了時点で定義されているマクロ。
    // identifiers は集計先。
    // 呼び出されなかったマクロの中身は、展開後のコードに一切現れない。
    // URP はテクスチャの参照をマクロ定義の中だけに書くことがあり(#define SAMPLE_METALLICSPECULAR(uv) SAMPLE_TEXTURE2D(_MetallicGlossMap, ...))、これを見ないと正しく使われているテクスチャを「使われていない」と報告してしまう。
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
