# 条件付きコンパイルの実装

shaderlyn の開発者向けに、[条件付きコンパイルの解析](../guide/conditional-compilation.md)の内容を、実装の側から説明します。
見出しの番号は、そのページの段階の番号です。例外や漏れを見つけやすいように、判断とコードの対応を記載しています。

コードへのリンクは、ファイルとメンバーの名前で示します。行番号はコードを変更するたびにずれるので載せていません。
リンク先のファイルでメンバーの名前を検索してください。

段階ごとの入口は次のとおりです。

| 段階 | 入口 |
| --- | --- |
| 1〜4 | [HlslSyntaxTree.Parse](../../src/Shaderlyn.Hlsl/HlslSyntaxTree.cs)（[ShaderPreprocessor.Preprocess](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessor.cs) → [HlslParser](../../src/Shaderlyn.Hlsl/Parsing/HlslParser.cs)）。字句解析はプリプロセッサがファイルを読み込むときに行う（[ShaderLexer](../../src/Shaderlyn.CFamily/Syntax/ShaderLexer.cs)） |
| 2〜5 の繰り返し | [ShaderCompilationBuilder.Build](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs) |
| 6 | [ConditionMapBuilder.Build](../../src/Shaderlyn.Semantics/Conditional/ConditionMapBuilder.cs)。ルールが `GetConditionMap()` を初めて呼んだときに作る |
| 7 | [ExpressionTypeBinder](../../src/Shaderlyn.Semantics/Programs/ExpressionTypeBinder.cs) |

## 2. 環境ごとのシンボル宣言

どの名前を宣言済みシンボルとして扱うかは、環境ごとに異なります ([IShaderEnvironment](../../src/Shaderlyn.Semantics/Environments/IShaderEnvironment.cs))。
解析とルールは、環境が定めた構成空間 ([VariantSpace](../../src/Shaderlyn.Core/Syntax/VariantSpace.cs)) だけを参照します。
Unity の環境では [ShaderSymbols.cs](../../src/Shaderlyn.Unity/ShaderSymbols.cs) の 1 か所だけが判断します。
ほかの環境 (汎用の HLSL・Unreal) は設定ファイルの `symbols:` から作ります。

| 判断 | コード |
| --- | --- |
| 対象の `#pragma`（前方一致） | [ShaderSymbols.DeclaringPragmaPrefixes](../../src/Shaderlyn.Unity/ShaderSymbols.cs)、[IsDeclaringPragmaName](../../src/Shaderlyn.Unity/ShaderSymbols.cs) |
| 引数（その行の識別子トークンすべて） | [ShaderSymbols.EnumerateDeclared](../../src/Shaderlyn.Unity/ShaderSymbols.cs) |
| 除外する引数（下線だけの名前） | [ShaderSymbols.IsNoSymbol](../../src/Shaderlyn.Unity/ShaderSymbols.cs) |

宣言を集める経路は 2 つあります。

| 経路 | 入力 | 使用する場面 | コード |
| --- | --- | --- | --- |
| `ReadVariants(unit, result)` | プリプロセス後の結果 (Unity は `PragmaDirective`) | CF0201 / CF0202、バリアントの候補選び | Unity は [ShaderSymbols.ReadVariantSpace](../../src/Shaderlyn.Unity/ShaderSymbols.cs) |
| `ReadDeclaredVariants(unit, tokens)` | 字句解析しただけのトークン列 | プリプロセスの**前**に「どれがシンボルか」を知る必要があるため | Unity は [ShaderSymbols.ReadVariantSpaceFromTokens](../../src/Shaderlyn.Unity/ShaderSymbols.cs) |

Unity の `ReadDeclaredVariants` は **解析対象のファイル自身の `#pragma` しか見ません**。取り込んだヘッダの宣言は
この時点では解析できていません。
そのため、1 度プリプロセスしたあとに `ReadVariants` で宣言を集め直し、ヘッダが宣言していた場合は
その分も並べる対象と制約に加えて**プリプロセスし直します**
（[ShaderCompilationBuilder.TryAddIncludedSymbols](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。
プリプロセスし直すのは、追加したシンボルの `#ifdef` が実際にある場合だけです。

「使用されている」と見なす経路も 2 つです。

| 経路 | 内容 | コード |
| --- | --- | --- |
| `ConditionalIdentifiers` | 条件で参照された名前のトークン | [PreprocessResult.ConditionalIdentifiers](../../src/Shaderlyn.CFamily/Preprocessing/PreprocessorTypes.cs) |
| `CollectRuntimeReferences(codeTokens)` | コード中に識別子として現れた名前（`dynamic_branch` のため）。`#` で始まる行は飛ばす | [ShaderSymbolAnalyzer.CollectRuntimeReferences](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs) |

## 3. プリプロセス

2 段階の処理です。1 段階目は、指令とマクロを条件付きで正確に処理し、条件付きの出力の木を作ります。
2 段階目は、その木を、文や宣言の単位で並べた形に書き換えます。
1 段階目は構文を知らず、2 段階目は指令とマクロを知りません。

| 役割 | 型 |
| --- | --- |
| 構成の集合を表す式 | [Presence](../../src/Shaderlyn.CFamily/Preprocessing/Presence.cs) |
| 構成の集合どうしの判定（重なるか、含むか、空か）と、表示用の条件への変換 | [ConfigurationSpace](../../src/Shaderlyn.CFamily/Preprocessing/ConfigurationSpace.cs) |
| すべての構成のマクロの定義 | [MacroTable](../../src/Shaderlyn.CFamily/Preprocessing/MacroTable.cs) |
| マクロの展開。結果が構成で変わる場合は、構成ごとの結果に分ける | [MacroExpander](../../src/Shaderlyn.CFamily/Preprocessing/MacroExpander.cs) |
| 条件式から、成り立つ構成を求める | [ConditionReader](../../src/Shaderlyn.CFamily/Preprocessing/ConditionReader.cs) |
| 1 段階目の全体（指令、`#if` の入れ子、取り込み） | [ShaderPreprocessor](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessor.cs) |
| 1 段階目の出力の木（トークン、分岐、複製、指令） | [OutputNodes.cs](../../src/Shaderlyn.CFamily/Preprocessing/OutputNodes.cs) |
| 2 段階目。文の途中で分かれるところを複製する | [UnitNormalizer](../../src/Shaderlyn.CFamily/Preprocessing/UnitNormalizer.cs) |
| トークン列と条件の範囲の表への変換 | [ConditionalOutput](../../src/Shaderlyn.CFamily/Preprocessing/ConditionalOutput.cs) |

並べる対象のシンボル（`PreprocessorOptions.BothBranchSymbols`）は、コードブロックごとに、そのブロックの `#pragma` から自動で拾います
（[ShaderCompilationBuilder.Build](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)、[IShaderEnvironment.ReadDeclaredVariants](../../src/Shaderlyn.Semantics/Environments/IShaderEnvironment.cs)）。
CLI から対象を変える手段はありません（`--keep-both-branches` は廃止しました）。
`SemanticsOptions.BothBranchSymbols` は残っており、次の 2 か所が使用します。

| 利用箇所 | 用途 |
| --- | --- |
| 言語サーバー（[AnalysisSession.cs](../../src/Shaderlyn.LanguageServer/AnalysisSession.cs)） | エディタで「選んだ構成で表示」するとき、空にして構成を固定する |
| テスト | 構成を固定した解析や、方法 B の経路を実行する |

### 構成の集合の判定

分岐の条件・マクロの定義の条件・出力の条件は、どれも `Presence` で表します。
`Presence` は式のまま持ち、判定が必要になったときに、`ConfigurationSpace` が二分決定図（BDD）で正確に判定します。
宣言の制約（同時に有効にならない組、どれか 1 つが必ず有効な組）も判定に含めるので、実在しない構成の分岐や定義は、どこにも現れません。

- 制約 (同時に有効にならない、どれか 1 つが必ず有効) で互いに関係しないシンボルは、別々に計算する。関係のないシンボルの制約で判定が遅くならない
- 報告やホバーに示す条件は、`ToCondition` が短い形にする。冗長な項の存在しない積和形を求め、書かれた条件と同じ集合であれば書かれた形を優先する
- 値を持つシンボル（`QUALITY` が 0 / 1 / 2 をとる）は、`QUALITY==2` のような値ごとの名前で表し、ちょうど 1 つが有効という制約を加える

### マクロの定義と展開

- マクロ表は、名前ごとに `#define` / `#undef` を古い順に記録する。ある構成で有効な定義は、その構成に当てはまる最後の記録である。宣言されたシンボルも、有効な構成で 1 に定義したマクロとして同じ表に入れる
- 展開は、構成の範囲を 1 つ決めて行う（[MacroExpander](../../src/Shaderlyn.CFamily/Preprocessing/MacroExpander.cs)）。展開の途中で、その範囲では定義が決まらないマクロを使用した場合は、範囲を定義ごとに分けて最初から展開する。分ける数は 1 回の使用につき 256 までで、超えた場合は固定するシンボルを選んで `DeclinedBothBranchSymbols` に記録する
- どの定義も整数のマクロは、分けずに 1 つのリテラルとして残す（`ShaderSyntaxToken.ConstantChoices`）。トークンの連結や文字列化で使用した場合は分ける。型の引数のように値で型が変わる位置で使用した名前は、木を作った後に見つけ、その名前を除いて前処理し直す（`ConstantMacrosNotInOneTree`）
- 構成によって定義されているかが変わるシンボルの名前を、コードにそのまま書いた場合は、名前のまま残す。構成が決まる分岐の中では 1 に展開する。
  Unity の環境では、残した名前の型を `int` とする（Unity は、有効でないキーワードを `static const int _A = 0;` として宣言する）。ほかの環境では、有効でない構成で宣言されていない名前として [CF0310](../rules/CF0310.md) で報告する

### 取り込み

- `#pragma once` を書いたファイルは、取り込んだ構成を記録し、残りの構成でだけ取り込む（[ShaderPreprocessor.Includes.cs](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessor.Includes.cs)）。インクルードガードは、ガードのマクロの定義が条件付きで記録されるので、特別な扱いは必要ない
- 条件の外で取り込んだヘッダの展開結果は、[IncludeCache](../../src/Shaderlyn.CFamily/Preprocessing/IncludeCache.cs) で使い回す。展開で参照したマクロの定義がすべて同じ場合だけ使用する。利用者のヘッダは、編集した内容がすぐ反映されるように使い回さない

### 文や宣言の複製

[UnitNormalizer](../../src/Shaderlyn.CFamily/Preprocessing/UnitNormalizer.cs) は、出力の木を先頭から文や宣言の単位に区切ります。

1. どの分岐も単位の境目で始まって終わる `#if` は、そのまま並べる。分岐の中は、同じ手順で整える
2. それ以外は、分岐の中も構成ごとに読み進めて、どの構成でも境目になる最初の位置までを 1 つの単位にする。境目は括弧の深さと、`;`・`}`・`else` で判断する（[UnitScanState](../../src/Shaderlyn.CFamily/Preprocessing/UnitScanState.cs)）
3. 単位の中で分かれるところがブロックの中だけで完結していれば、複製せずに、ブロックの中身を同じ手順で整える
4. それ以外は、最初の分岐で構成を分けて単位を複製し、それぞれを同じ手順で整える

複製はどれも同じ位置から作られます。位置から条件を取得すると `_A` の複製と `!_A` の複製が重なるため、複製ごとにトークンを別のインスタンスにし（`ShaderSyntaxToken.Duplicate`）、範囲に印を付けます（`ConditionalTokenRange.IsHoisted`）。
1 回のマクロの使用から分かれた結果も、どれも呼び出しの位置を持つので、複製として扱います。

上限は、1 つの単位につき、複製 256 通りか、複製したトークンの合計 40 万個です。超えた場合は固定するシンボルを選び（[ConfigurationSpace.ChooseToFix](../../src/Shaderlyn.CFamily/Preprocessing/ConfigurationSpace.cs)）、`DeclinedBothBranchSymbols` と、理由を添えた [BothBranchDecline](../../src/Shaderlyn.CFamily/Preprocessing/PreprocessorTypes.cs) に記録します。
[ShaderCompilationBuilder.ParseAllConfigurations](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs) は、記録されたシンボルを `BothBranchSymbols` から除いて処理し直します。上限を超えたままの結果は使用しません。

| 理由 | `--inspect` の表示 |
| --- | --- |
| `RegionNotSelfContained` | 1 つの文や宣言で分かれる構成の組み合わせが、上限を超えている |
| `CallsConfigurationDependentMacro` | 1 回のマクロの使用で分かれる構成の組み合わせが、上限を超えている |

表示の対応は [AnalysisInspectorSymbols.cs](../../src/Shaderlyn.Cli/Inspection/AnalysisInspectorSymbols.cs) にあります。

### 構成を決めるもの

1 つの構成は、次の 4 つで決まります。どれを落としても、実在しない構成を解析することになります。

| 決めるもの | 内容 | 適用する場所 |
| --- | --- | --- |
| 環境 | `SHADER_API_*`、`UNITY_VERSION` など。1 通りだけを仮に選ぶ | Unity は [UnityOptions.DefaultPredefinedMacros](../../src/Shaderlyn.Unity/UnityOptions.cs)、ほかの環境は環境の `ConfigurePreprocessor`、`--define`（[ValueOptions](../../src/Shaderlyn.Cli/CommandLineOptions.cs)） |
| カーネルのマクロ | `#pragma kernel KMain USE_X` がそのカーネルだけに与えるもの | [ProgramBlockExtractor](../../src/Shaderlyn.Unity/ProgramBlockExtractor.cs) の `ExtraMacros`、[WithExtraMacros](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs) |
| シンボル | その構成で有効にするシェーダーキーワード | [ConfigurationMacros](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs) |
| 宣言から分かる制約 | 同じ行のシンボルは同時に有効にならない。`_` が存在しない `multi_compile` はどれか 1 つが必ず有効 | [SymbolConstraints](../../src/Shaderlyn.Core/Syntax/SymbolConstraints.cs) |

既定の構成もバリアントも、この 4 つを同じ順で重ねて作ります（`ConfigurationMacros`）。
どれか 1 つでも別々に扱うと、片方の経路にだけ穴が空きます。実際、カーネルのマクロをバリアントに渡し忘れていた不具合がありました。

有効にした値の条件と、ほかの名前の今の値の条件が宣言の制約で同時に成り立たなければ、ほかの名前を両立する値に替えます（[ResolveExcludedValues](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。Unreal の TSRDecimateHistory.usf の `DIM_16BIT_VALU` は `PLATFORM_SUPPORTS_REAL_TYPES` が 0 なら 1 にならない（`exclude`）。替えないと `DIM_16BIT_VALU == 1` の木が実在しない構成になり、その木の構成の条件が「決して成り立たない」になって、値ごとに複製した宣言の別の側を参照していました（CF0410）。

## 4. 構文解析

[HlslParser](../../src/Shaderlyn.Hlsl/Parsing/HlslParser.cs) は `PreprocessResult.Tokens` だけを受け取ります。条件の範囲の表は渡しません。
プリプロセッサからパーサーを呼び出すことはありません。

## 5. 構成ごとの展開

`SelectConfigurations`（[ShaderCompilationBuilder.cs](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）が構成の一覧を作ります。既定の設定で対象になるのは、複製の上限を超えたために固定したシンボルだけです。

1. 固定したシンボルを 1 つずつ有効にした構成
2. 固定したシンボルを 2 つ以上同時に有効にした構成。少ない組から順に作る。組の数は指数的に増えるので、上限を超えた分は 1 つだけ候補に残し、`CF0102` で報告する

`SemanticsOptions.BothBranchSymbols` でシンボルの一部だけを並べる場合は、並べなかったシンボルについて、次の構成も作ります。

- **シンボル 1 つの構成。** 解析対象のファイル自身に書かれた条件が参照しているシンボルと、取り込んだヘッダ自身が宣言してヘッダの条件が参照しているシンボル
- **同時に定義されていないと有効にならない組の構成**（[RequiredConfigurations](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。`#if defined(_A) && defined(_B)` や、入れ子の `#ifdef` の内側のように、1 つずつ有効にしただけでは有効にならない分岐のために作る。組は、宣言されたシンボルをすべて並べて処理した結果から集める（`PreprocessResult.RequiredSymbolCombinations`）

構成には、1 本の木に残したシンボルを含めません。どの構成の木にも、そのシンボルの分岐が残っているためです。
同じ優先度の構成は名前順に並べるので、実行のたびに変わりません。上限に達したときは後ろから落とします。

有効にした構成でだけ、別のシンボルが上限を超えることがあります。その場合は、そのシンボルも固定して、既定の木から作り直します。

上限は [SemanticsOptions.DefaultMaxSymbolVariants](../../src/Shaderlyn.Semantics/SemanticsOptions.cs)（既定 8）と
[CommandLineOptions.ReadMaxSymbolVariants](../../src/Shaderlyn.Cli/CommandLineOptions.cs) で決まり、キャッシュの鍵にも入ります（[AnalysisCacheKey.AppendOptions](../../src/Shaderlyn.Cli/Caching/AnalysisCacheKey.cs)）。
超過分は、1 つずつの構成は `UnexploredSymbols`、組の構成は `UnexploredSymbolCombinations` に入ります
（[ShaderCompilation.UnexploredSymbols](../../src/Shaderlyn.Semantics/ShaderCompilation.cs)、[UnexploredSymbolCombinations](../../src/Shaderlyn.Semantics/ShaderCompilation.cs)）。

バリアントは、既定の構成と同じシンボルを並べて展開し、有効にしたシンボル（と、それと同時には有効にならないシンボル）だけを固定します（[Expand](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。並べずに展開すると、既定の木で並べた別のシンボルの分岐までバリアントから消え、突き合わせがその分岐に無関係なシンボルの否定を付けます。

## 6. 条件の索引

[ConditionalMerge.Merge](../../src/Shaderlyn.Semantics/Conditional/ConditionalMerge.cs) が既定の構成の木とバリアントの木を比較し、
[ConditionMapBuilder.Build](../../src/Shaderlyn.Semantics/Conditional/ConditionMapBuilder.cs) が結果を索引にまとめます。

| 結果 | 内容 | コード |
| --- | --- | --- |
| `ConditionalNodes` | ノードとその出現条件 | [ConditionalNode](../../src/Shaderlyn.Semantics/Conditional/ConditionalMerge.cs) |
| `NodeInsertions` | バリアントの木にしか存在しないノードと、既定の木での挿入先（親） | [NodeInsertion](../../src/Shaderlyn.Semantics/Conditional/ConditionalMerge.cs) |
| `UnmergedLocations` | 対応が取れなかった箇所。[CF0103](../rules/CF0103.md) として報告 | [ConditionMap.UnmergedLocations](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs) |

条件の索引は、バリアントが並べた範囲も集めます (`CollectEmittedRegions`)。バリアントにしか存在しないノードが、その木で並べた分岐の中にあることがあります。

複製した文については、

- 範囲を位置に変換せず、トークンから条件を検索する。ノードの先頭と末尾のトークンが同じ複製のものの場合は、その複製の条件が付く（`ConditionMap.GetHoistedCondition`）
- 突き合わせの結果は、一方の木では複製してあり、もう一方の木では同じ位置に複製していない文があるところでだけ使用しない（[FindAmbiguousCopies](../../src/Shaderlyn.Semantics/Conditional/ConditionMapBuilder.cs)）。そこでは 1 つの文がどの複製と対応するかが位置から決まらず、取り違えると `multi_compile _A _B` で `float4 d` に `!_B` が付いていた。それ以外の位置では使用する。捨てると、`#ifdef _B` の中で複製した文から `_B` の条件が消え、[CF0314](../rules/CF0314.md) を誤って報告していた

### 出現条件（`SymbolCondition`）

[SymbolCondition](../../src/Shaderlyn.Core/Syntax/SymbolCondition.cs) はシンボルの真偽の論理積の論理和（積和形）です。
特別な値に `Always`（既定値）、`Never`、`Unknown`（表しきれなかった）があり、`And` / `Or` / `Negate` で組み立てます。
`IEquatable<SymbolCondition>` を実装しているので、辞書のキーにできます。

[ConditionMap.GetCondition](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs) は次の順で組み立てます。

1. 突き合わせできなかった領域の中の場合は `Unknown` を返す（「不明」を「常に」にしない）
2. バリアントとの突き合わせから出た条件を、**親を辿りながら**論理積で重ねる
3. 方法 A で並べた領域の条件を論理積で重ねる
4. 複製した文の中の場合は、その複製の条件を論理積で重ねる

`IsAlwaysPresent`（[IsAlwaysPresent](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs)）は `GetCondition(node).IsAlways` です。

## 7. 名前と型

構成を仮定するのは [ExpressionTypeBinder.EnumerateAssumptions](../../src/Shaderlyn.Semantics/Programs/ExpressionTypeBinder.cs) で、
仮定ごとの型は [GetEvaluatorFor](../../src/Shaderlyn.Semantics/Programs/ExpressionTypeBinder.cs) が返す評価器で求めます。
同じ名前の**関数**を条件ごとに違う型で返す場合も同じように扱います。引数の個数で絞っても型が割れる名前を先に集めておき（`VaryingFunctions`）、仮定ごとに参照できる宣言だけへ絞ります。

## 8. ルールとエディタ

### ルールから参照できるもの

ルールの書き方は [ルール API リファレンス](../custom-rules/api-reference.md) にあります。ここでは実装の場所だけを示します。

| API | 内容 | コード |
| --- | --- | --- |
| `Programs` | 既定の構成のコードブロックごとの解析結果 | [ShaderCompilation.cs](../../src/Shaderlyn.Semantics/ShaderCompilation.cs) |
| `SymbolVariants` | バリアントの解析結果（`EnabledSymbols` に有効にしたシンボル名。論理積の構成では 2 つ以上） | [SymbolVariants](../../src/Shaderlyn.Semantics/ShaderCompilation.cs) |
| `UnexploredSymbols` | 上限に達して、1 つだけ有効にする構成を作らなかったシンボル | [UnexploredSymbols](../../src/Shaderlyn.Semantics/ShaderCompilation.cs) |
| `UnexploredSymbolCombinations` | 上限に達して、同時に有効にする構成を作らなかった組と、その組でしか有効にならない分岐を始めた指令の位置 | [UnexploredSymbolCombinations](../../src/Shaderlyn.Semantics/ShaderCompilation.cs) |
| `GetConditionMap()` | 出現条件の索引 | [ConditionMap.cs](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs) |
| `GetInsertedChildren(node)` | そのノードの子として追加するノード | [GetInsertedChildren](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs) |
| `EnumerateOwnNodes(program)` | 走査用。宣言とその子孫に加え、**追加するノードとその子孫**も返す | [EnumerateOwnNodes](../../src/Shaderlyn.Semantics/ShaderCompilation.cs)、[EnumerateInserted](../../src/Shaderlyn.Semantics/ShaderCompilation.cs) |

`EnumerateOwnNodes` が返す追加ノードには、`IsReportable` を満たすものだけが含まれます。
利用者のファイル (このファイルと、利用者が書いて取り込んだヘッダ) に直接書かれたノードと、
**それらのファイルが書いたマクロの本体から来たノード**です（`ShaderSyntaxToken.MacroDefinitionSpan` / `MacroDefinitionSource`）。
Unity や外部パッケージのヘッダのノードと、それらのマクロが作ったノードは除きます。

「存在しないこと」を根拠にするルールが使用する、解析されなかった場所の名前は
[ShaderCompilation.UnanalyzedIdentifiers](../../src/Shaderlyn.Semantics/ShaderCompilation.cs) にあります
（ファイル自身の分は `SkippedRootIdentifiers`、利用者が書いたヘッダの分は `SkippedUserHeaderIdentifiers`、どちらも位置で持ち、別の構成の木がその位置を解析していれば外す。Unity や外部パッケージのヘッダの分は名前だけの `SkippedIncludedIdentifiers`）。

### シンボルに関わるルール

| ID | 判定の仕方 | コード |
| --- | --- | --- |
| [CF0201](../rules/CF0201.md) | `ConditionalIdentifiers` のうち、宣言に存在せず、下線+大文字の命名に合い、マクロでもなく、このファイルに書かれたもの。取り込まれる前提の断片 (`.hlsl` など) では報告しない | [ShaderSymbolAnalyzer.ReportUndeclared](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs)、[IShaderEnvironment.LooksLikeVariantSymbol](../../src/Shaderlyn.Semantics/Environments/IShaderEnvironment.cs) |
| [CF0202](../rules/CF0202.md) | 宣言のうち、条件でも実行時の参照でも現れないもの。宣言がこのファイルにある場合だけ | [ReportUnused](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs) |
| [CF0203](../rules/CF0203.md) | `#if` / `#elif` の条件のうち、宣言されたシンボルと定数だけでできていて、宣言の制約で成り立つシンボルの組のどれでも偽になるもの。このファイルに書かれた条件だけ。判定はプリプロセッサが行い（[NoteIfNeverTrue](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessor.Conditionals.cs)）、その分岐のためのバリアントは作らない | [ReportNeverTrue](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs) |
| [CF0102](../rules/CF0102.md) | `UnexploredSymbols` のシンボルごとに 1 件。位置はそのシンボルを参照する最初の条件（このファイルに書かれたもの）。見つからない場合はファイルの先頭。`UnexploredSymbolCombinations` の組ごとにも 1 件。位置はその組でしか経由しない分岐を始めた指令 | [UnexploredSymbolAnalyzer.cs](../../src/Shaderlyn.Rules/Semantics/UnexploredSymbolAnalyzer.cs) |
| [CF0314](../rules/CF0314.md) | 2 つの宣言の出現条件を掛け合わせて成り立つとき。ただし、その条件を満たすバリアントを展開していれば、その木に両方があるときだけ | [RedeclarationAnalyzer.Collides](../../src/Shaderlyn.Rules/Hlsl/RedeclarationAnalyzer.cs) |
| [CF0103](../rules/CF0103.md) | `UnmergedLocations` の各位置 | [UnresolvedConditionAnalyzer.Analyze](../../src/Shaderlyn.Rules/Semantics/UnresolvedConditionAnalyzer.cs) |
| [CF0412](../rules/CF0412.md) | 代入先のメンバーと書いた要素の出現条件の真偽がどれも決まるまでシンボルの値を決めて構成を分け、その構成にあるものだけを数えて比較する。宣言が存在しない構成と、その木が表さない構成（`GetTreeConfiguration`）は仮定しない | [ValueConversionAnalyzer.CheckInitializerList](../../src/Shaderlyn.Rules/Hlsl/ValueConversionAnalyzer.cs) |
| CF0311 ほか | 条件が `Unknown` の箇所では報告しない | [CallSignatureAnalyzer.AnalyzeCall](../../src/Shaderlyn.Rules/Hlsl/CallSignatureAnalyzer.cs) |

### エディタ（VS Code 拡張）

エディタでは、構成を選んで表示できます。

| 項目 | 内容 | コード |
| --- | --- | --- |
| `shaderlyn/conditionSymbols` | 切り替え候補になる名前の一覧を返す。`declared` はその名前が構成を切り替えるシンボルとして宣言されたか (Unity は `#pragma`、ほかの環境は設定ファイルの `symbols:`。v0.1 の `declaredByPragma` も同じ値で返す)。値を持つシンボルは値ごとの名前 (`QUALITY==2`) で並び、`variable` と `value` が付く。同時には有効にならない組は、各シンボルの `groups` (属するすべての組の番号) と、結果の `groups` (組ごとの `requiresOne`) で表す。`group` / `requiresOne` は最初の組だけを表す (古い拡張のため) | [OnConditionSymbolsAsync](../../src/Shaderlyn.LanguageServer/ShaderLanguageServer.cs)、[ConditionSymbol](../../src/Shaderlyn.LanguageServer/ConditionSymbols.cs) |
| `shaderlyn/setDefinedSymbols` | 選んだ名前を定義済みとして解析し直す | [OnSetDefinedSymbolsAsync](../../src/Shaderlyn.LanguageServer/ShaderLanguageServer.cs) |
| `shaderlyn/inactiveRegions` | 無効な領域の通知 | [PublishInactiveRegionsAsync](../../src/Shaderlyn.LanguageServer/ShaderLanguageServer.cs) |
| ホバー | 同じ位置の複製を構成ごとに並べる（[HoverBuilder](../../src/Shaderlyn.LanguageServer/HoverBuilder.cs)）。マクロの上では呼び出し位置の展開結果を構成ごとに、`#define` の行ではその行の定義と条件を示す（[HoverMacros](../../src/Shaderlyn.LanguageServer/HoverMacros.cs)、`PreprocessResult.WrittenDefinitions`） | |

### `--inspect`

| タブ | 書き出す処理 |
| --- | --- |
| HLSL | [AnalysisInspector.WritePrograms](../../src/Shaderlyn.Cli/Inspection/AnalysisInspector.cs)。ノードごとに `GetCondition` を取得し、親と異なる場合は出力する |
| シンボルの扱い | [AnalysisInspector.WriteSymbolStates](../../src/Shaderlyn.Cli/Inspection/AnalysisInspectorSymbols.cs)。扱いは、展開した構成 → 上限で展開しなかった → 既定の構成で有効 → 並べなかったが構成は作っていない → 方法 A → 条件に現れない、の順に決める |

## 検証

| テスト | 比較する対象 | コード |
| --- | --- | --- |
| 展開結果がどの構成でも正しい | 1 つのトークン列から構成ごとに取り出したトークンと、その構成だけを固定して前処理した結果。手で書いた形に加え、`#if`・マクロ・取り込みを組み合わせて自動で生成したコードでも比較する | [MergedTreeOracleTests](../../tests/Shaderlyn.Tests/MergedTreeOracleTests.cs) |
| 並べても並べなくても同じ | 方法 A を使用する既定の解析と、方法 A を使用しない解析。近似どうしの比較なので、両方に同じ穴があれば見つからない | [BothBranchConsistencyTests](../../tests/Shaderlyn.Tests/BothBranchConsistencyTests.cs) |
| すべての構成との突き合わせ | 既定の解析と、Unity が作る構成をすべて列挙して 1 つずつ解析した結果の和。後者が正解になる | [ConfigurationOracleTests](../../tests/Shaderlyn.Tests/ConfigurationOracleTests.cs) |
| 書き方ごとの方法 | コードの形ごとに、方法 A で扱うか、どの構成を作るか | [VariantShapeTests](../../tests/Shaderlyn.Tests/VariantShapeTests.cs) |

**すべての構成との突き合わせ**は次のように行います。

- 構成は、実装（`ShaderSymbols`）を使用せずにテストの側で列挙する。`_` が存在しない `multi_compile` はどれか 1 つ、それ以外は「無し」も含む。実装と同じ解析をすると、解析の誤りが両方に入って見えなくなる
- 1 つの構成は、構成を固定した解析（`SemanticsOptions.FixedSymbolConfiguration`、方法 A も方法 B も使用しない）で解析する。構成を固定すると、シンボルで外れた分岐の名前を「参照できないだけかもしれない」と扱わない
- 比較対象はルールと位置に限り、メッセージは含めない。「どこまで調べたか」の報告（CF0101 / CF0102 / CF0103 / TOOL0004）と、構成をまたいで「どこにも存在しない」ことを判断するルール（SL1001 / SL1002 / SL1004 / CF0201 / CF0202）は対象外
- 既定の解析が条件付きで報告する CF0311 / CF0313 / CF0315 は、構成を固定した解析の CF0310 / CF0312 と同じ種類の誤りとして比較する
- 見逃すと分かっているシェーダーは、理由を添えて `KnownGaps` に登録する。直ったら外す（外し忘れるとテストが落ちる）

## 関連

- [解析の流れ](architecture.md) — ShaderLab を含めた解析全体の中での位置づけ
- [設計判断「条件付きコンパイル」](design-decisions.md#条件付きコンパイル) — 判断の理由と採らなかった案
