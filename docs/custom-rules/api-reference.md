# ルール public API リファレンス

## すべてのアナライザが守ること

- 報告するルールを `SupportedDiagnostics` に載せてください。漏れると [TOOL0005](../rules/TOOL0005.md) が出ます
- メッセージの穴の数と、渡す引数の数を合わせてください。合わないと [TOOL0006](../rules/TOOL0006.md) が出ます
- アナライザに状態を持たせないでください。インスタンスは全ファイルで共有され、複数のファイルが並列に解析されます。
  ファイル単位の状態は [`RegisterAnalysisStartAction`](#analysiscontext) で作ります

## 目次

- [アナライザ](#アナライザ)
- [アクションを登録する](#アクションを登録する)
- [アクションが受け取る値](#アクションが受け取る値)
- [診断](#診断)
- [構文木](#構文木)
  - [ShaderLab のノード型](#shaderlab-のノード型)
  - [HLSL のノード型](#hlsl-のノード型)
  - [構文に関する情報を取得する](#構文に関する情報を取得する)
- [セマンティックモデル](#セマンティックモデル)
- [環境](#環境)
- [テスト](#テスト)

### 型の索引

ノード型 (`PassSyntax` など) は [ShaderLab のノード型](#shaderlab-のノード型) と [HLSL のノード型](#hlsl-のノード型) の表にあります。

| 型・メンバー | 節 |
| --- | --- |
| [`AnalysisContext`](#analysiscontext) | アクションを登録する |
| [`AnalysisStartContext`](#analysisstartcontext) | アクションを登録する |
| [`AnalysisTarget`](#analysistarget) | セマンティックモデル |
| [`AnalyzedProgram`](#analyzedprogram) | セマンティックモデル |
| [`AnalyzerOptions`](#analyzeroptions) | セマンティックモデル |
| [`CallCompatibility`](#callcompatibility-shaderlynsemanticsprograms) | セマンティックモデル |
| [`ConditionalTokenRange`](#conditionaltokenrange-shaderlyncfamilypreprocessing) | セマンティックモデル |
| [`ConditionMap`](#conditionmap-shaderlynsemanticsconditional) | セマンティックモデル |
| [`Diagnostic`](#diagnostic) | 診断 |
| [`DiagnosticAnalyzer`](#diagnosticanalyzer-shaderlyncoreanalysis) | アナライザ |
| [`DiagnosticDescriptor`](#diagnosticdescriptor-shaderlyncorediagnostics) | 診断 |
| [`DiagnosticSeverity`](#diagnosticseverity) | 診断 |
| [`HlslIntrinsics`](#hlslintrinsics--hlsl-の組み込み関数を知る) | 構文木 |
| [`HlslTypeClassifier`](#hlsltypeclassifier--hlsl-の型名を解析する) | 構文木 |
| [`Location`](#location-と-textspan) | 診断 |
| [`ResolveCall`](#resolvecall) | セマンティックモデル |
| [`ResolveName`](#resolvename) | セマンティックモデル |
| [`ShaderAnalysisContext`](#shaderanalysiscontext) | アクションを登録する |
| [`ShaderCompilation`](#shadercompilation-shaderlynsemantics) | セマンティックモデル |
| [`ShaderLiteral`](#shaderliteral--リテラルの値と型) | 構文木 |
| [`ShaderRuleAnalyzer`](#shaderruleanalyzer-shaderlynsemanticsanalysis) | アナライザ |
| [`ShaderRuleVerifier`](#shaderruleverifier-shaderlyntesting) | テスト |
| [`ShaderSyntaxFacts`](#shadersyntaxfacts--構文の規則) | 構文木 |
| [`ShaderTypeSystem`](#shadertypesystem--型システム) | 構文木 |
| [`SymbolCondition`](#symbolcondition-shaderlyncoresyntax) | セマンティックモデル |
| [`TextSpan`](#location-と-textspan) | 診断 |

---

## アナライザ

### `DiagnosticAnalyzer` (`Shaderlyn.Core.Analysis`)

すべてのルールの基底クラスです。

| メンバー                                                             |                                                 |
| -------------------------------------------------------------------- | ----------------------------------------------- |
| `abstract ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics` | 報告しうるルールの一覧                          |
| `abstract void Initialize(AnalysisContext context)`                  | 関心の登録。ドライバの生成時に 1 回だけ呼ばれる |

`Initialize` で登録したアクションが、以降すべてのファイルに適用されます。

### `ShaderRuleAnalyzer` (`Shaderlyn.Semantics.Analysis`)

埋め込み HLSL のノードを見るアナライザの基底クラスです。

| メンバー                                                    |                           |
| ----------------------------------------------------------- | ------------------------- |
| `abstract void InitializeShader(ShaderAnalysisContext context)` | HLSL ノードへの関心の登録 |
| `virtual ShaderLanguages Languages` | 当てる言語。既定は `ShaderLanguages.Hlsl` (Unity・汎用の HLSL・Unreal Engine・独自エンジン)。`Glsl`・`Godot`・`Slang`・`Wgsl`・`All` を組み合わせて指定できる ([実例集](cookbook.md#unity-以外の言語と環境)) |
| `sealed override void Initialize(...)`                      | 上書き不可                |

この基底クラスが引き受けることは次のとおりです。

- セマンティックモデルが存在しない場合は何も報告しない
- 利用者が書いたコードだけを歩きます。そのシェーダーと、利用者が書いて取り込んだヘッダ (共通の `.hlsl` など) です。
  Unity や外部パッケージのヘッダの中身は歩きません ([報告してよいノードか](#報告してよいノードか))
- **既定の構成の木に加えて、シンボルを有効にした構成 (バリアント) の木も歩きます。**
  ノードは、それが属する木の文脈で渡ります (`c.Program`)。
  形は同じでも構成によって型が変わるコード (マクロの中身を `#ifdef` で切り替えている場合など) も、
  その構成の型で検査できます
- 同じ位置のコードは、`Pass` と構成の数だけ渡ります (`HLSLINCLUDE` のコードは各 `Pass` の木に現れる)。
  **同じルール・同じ範囲・同じ引数の報告は 1 度にまとめます。** 文面が変わる報告はそれぞれ残ります。
  渡ってきた回数を数えて集計する場合は、重複を自分で除いてください

そのノードが存在する条件は `c.Condition` で分かります (その木を解析した構成も掛け合わせてあります)。

---

## アクションを登録する

### `AnalysisContext`

名前空間は `Shaderlyn.Core.Analysis` です。`Initialize` の引数です。

| メソッド                                                        |                          |
| --------------------------------------------------------------- | ------------------------ |
| `RegisterNodeAction<TNode>(Action<NodeAnalysisContext<TNode>>)` | ノード型ごとのアクション |
| `RegisterSyntaxTreeAction(Action<SyntaxTreeAnalysisContext>)`   | ファイル全体に 1 回      |
| `RegisterAnalysisStartAction(Action<AnalysisStartContext>)`     | ファイル単位の状態を作る |

`TNode` には [ShaderLab のノード型](#shaderlab-のノード型)を指定します。
基底型を指定すると、その派生型すべてで発火します。

アクションを何個登録しても、構文木の走査は 1 回のままです。

### `ShaderAnalysisContext`

名前空間は `Shaderlyn.Semantics.Analysis` です。`InitializeShader` の引数です。

| メソッド                                                            |                          |
| ------------------------------------------------------------------- | ------------------------ |
| `RegisterNodeAction<TNode>(Action<ShaderNodeAnalysisContext<TNode>>)` | ノード型ごとのアクション |
| `RegisterNodeAction<TNode>(Action<ShaderNodeAnalysisContext<TNode>>, NodeActionOptions)` | どのノードで呼ぶかを指定したアクション |

`TNode` には [HLSL のノード型](#hlsl-のノード型)を指定します。

#### `NodeActionOptions`

| プロパティ                  |                                                                                                    |
| --------------------------- | -------------------------------------------------------------------------------------------------- |
| `ReachableFromEntryPoints`  | エントリポイントから呼び出しをたどって届く関数の中のノードだけで呼ぶ。関数の外のノードでは今までどおり呼ぶ。エントリポイントを特定できない木では、すべての関数で呼ぶ |
| `When`                      | その構成で存在しうるノードだけで呼ぶ。その中の `ReportWhen` には、この条件も掛かる                    |

`When` には `SymbolCondition` か、`#if` と同じ書き方の文字列を渡せます。

```csharp
context.RegisterNodeAction<InvocationExpressionSyntax>(Check, new NodeActionOptions
{
    ReachableFromEntryPoints = true,
    When = "defined(SHADER_API_MOBILE) && !defined(_A) && QUALITY >= 2",
});

// SymbolCondition で書いてもよい
When = SymbolCondition.Symbol("SHADER_API_MOBILE").And(SymbolCondition.Symbol("_A", isDefined: false)),
```

- 文字列で書けるのは `defined(X)` / `defined X` / `X`、値を持つシンボルと整数の比較 (`==` `!=` `<` `<=` `>` `>=`)、`!` `&&` `||` と括弧です
- 値を持つシンボル (`QUALITY`) は、その単位の値の一覧で解釈します (`QUALITY >= 2` は `QUALITY == 2 || QUALITY == 3`)。`X` だけの場合は `X != 0` です
- 書き方の誤りは、登録するときに `FormatException` になります。値を持たないシンボルを数と比較すると、解析するときに `FormatException` になります (TOOL0001)

### `AnalysisStartContext`

ファイル 1 つ分のスコープです。ここで作った変数は、そのファイルの解析中だけ生きています。

| メンバー                                                |                                                    |
| ------------------------------------------------------- | -------------------------------------------------- |
| `Unit` / `Options` / `CancellationToken`                | 解析中のファイルと設定                             |
| `RegisterNodeAction<TNode>(...)`                        | このファイルにのみ有効なノードアクション           |
| `RegisterAnalysisEndAction(Action<AnalysisEndContext>)` | 走査完了後に呼ばれる。集めた情報で報告するのはここ |

---

## アクションが受け取る値

登録したアクションには、対象のノードと、報告するためのメソッドを持つ値が渡ります。
型はアクションの種類ごとに違いますが (`NodeAnalysisContext<TNode>` /
`SyntaxTreeAnalysisContext` / `AnalysisEndContext` / `ShaderNodeAnalysisContext<TNode>`)、
次のメンバーは共通です。

| メンバー                                      |                                                       |
| --------------------------------------------- | ----------------------------------------------------- |
| `Node`                                        | 検査対象のノード (ノードアクションのみ)               |
| `Unit`                                        | 解析中のファイル。[`AnalysisTarget`](#analysistarget) |
| `Options`                                     | 実行時設定。[`AnalyzerOptions`](#analyzeroptions)     |
| `CancellationToken`                           | キャンセル用トークン                                  |
| `ReportDiagnostic(descriptor, args...)`       | ノード全体を指して報告 (ノードアクションのみ)         |
| `ReportDiagnostic(descriptor, span, args...)` | 範囲を指定して報告                                    |
| `ReportDiagnostic(diagnostic)`                | 作り込んだ診断をそのまま報告                          |

`ShaderNodeAnalysisContext<TNode>` はこれに加えて次を持ちます。

| メンバー      |                                                                                                                    |
| ------------- | ------------------------------------------------------------------------------------------------------------------ |
| `Compilation` | 対象シェーダーのセマンティックモデル。[`ShaderCompilation`](#shadercompilation-shaderlynsemantics)。`null` にはならない |
| `Program`     | そのノードが属するコードブロック。[`AnalyzedProgram`](#analyzedprogram)。既定の構成の木か、バリアントの木のどちらか。型を求めるときは `Compilation.GetExpressionTypeBinder(Program)` を使用する |
| `Condition`   | そのノードが存在する条件 (`SymbolCondition`)。`Compilation.GetEffectiveCondition(Node, Program)` と同じ。`IsUnknown` なら報告の根拠にしない |
| `ReportWhen(when, descriptor, args...)` / `ReportWhen(when, descriptor, span, args...)` | 構成の条件が付く報告。メッセージの `{0}` に「構成：○○ のとき、」(どの構成でもなら空) が入り、`args` は `{1}` 以降に入る。下記 |

#### `ReportWhen`

構成の条件が付く報告を、正しい順序で条件を掛けて出します。

```csharp
// メッセージの書式: "{0}関数 '{1}' は使用できません。"
c.ReportWhen(SymbolCondition.Symbol(keyword), Rule, c.Node.Target.Span, function);
// → 「構成：_A のとき、関数 'tex2Dlod' は使用できません。」
```

1. 報告する構成 = ノードの条件 × その木が表す構成 (`GetTreeConfiguration`) × `when` × `NodeActionOptions.When`
2. ありえない構成と、`#error` に到達する構成を除きます (`IsPossibleIn`)。残らなければ報告しません
3. 条件を追えなかったときは報告しません
4. 同じ位置・同じ引数の報告は、Pass と構成をまたいで条件の和をとって 1 件にし、解析の終わりに出します
5. 読める形に短くします (`Simplify`)

`ReportDiagnostic` で木ごとに報告すると、同じ位置の報告は最初の木のものだけが残り、ほかの木の構成の分が条件から落ちます。
条件をメッセージに表示する場合は `ReportWhen` を使用してください。

`ShaderRuleAnalyzer` を使用しないアナライザは、同じことを `ConditionalReports` (`Shaderlyn.Semantics.Analysis`) で行えます。
`Add(program, node, when, descriptor, location, args...)` で集め、`Build()` で診断にします。
メッセージの引数を条件から作る場合は `Add(program, node, when, descriptor, location, key, condition => [...])` を使用します (`key` は条件以外の引数で、同じ鍵の報告をまとめます)。
両方の分岐を並べた木の中で、木の構成の外の構成について述べる報告 (「この構成では型が違う」) は、`withTreeConfiguration: false` で木の構成を掛けずに追加します。

---

## 診断

### `DiagnosticDescriptor` (`Shaderlyn.Core.Diagnostics`)

```csharp
new DiagnosticDescriptor(
    id: "MY0001",
    title: "短い表題",
    messageFormat: "'{0}' は使用できません。",
    category: "Usage",
    defaultSeverity: DiagnosticSeverity.Warning,
    description: "なぜ駄目で、どう修正するか。",
    helpLinkUri: "https://example.com/MY0001");
```

| 引数              |                                                     |
| ----------------- | --------------------------------------------------- |
| `id`              | 英大文字の接頭辞 + 4 桁。この書式でないと例外になる |
| `title`           | 一覧表示に使用する短い説明                              |
| `messageFormat`   | `string.Format` の書式                              |
| `category`        | `Correctness` / `Usage` / `Naming` など             |
| `defaultSeverity` | `Info` / `Warning` / `Error`。`None` は指定できない |
| `description`     | 指摘を受けた人が読む説明                            |
| `helpLinkUri`     | 詳細ページの URL                                    |

| プロパティ                     |                                           |
| ------------------------------ | ----------------------------------------- |
| `IdPrefix`                     | ID の英字部分                             |
| `RequiredMessageArgumentCount` | 書式が必要とする引数の数。`{{` は数えない |

### `DiagnosticSeverity`

値は `None` / `Info` / `Warning` / `Error` です。
`None` は「無効」を表し、設定ファイルでの無効化に使用します。

### `Diagnostic`

| メンバー                                      |                                                       |
| --------------------------------------------- | ----------------------------------------------------- |
| `Id` / `Descriptor` / `Severity` / `Location` | 基本                                                  |
| `GetMessage()`                                | 引数を埋めた最終的なメッセージ                        |
| `MessageArgumentCount`                        | 渡された引数の数                                      |
| `WithSuggestedReplacement(text)`              | 置き換え候補を添える。エディタが 1 回の操作で適用する |
| `WithFix(fix)` / `Fixes`                      | 修正 (`DiagnosticFix`) を添える・取得する。指摘の範囲の外も書き換えられる |
| `WithSeverity(...)` / `WithLocation(...)`     | 差し替えた複製を返す                                  |

`Diagnostic.Create(descriptor, location, args...)` でも作れます。

### `DiagnosticFix` と `TextReplacement`

指摘の修正 1 つです。エディタはコードアクション (クイックフィックス) として出します。

| メンバー | |
| --- | --- |
| `Title` | 操作の名前 (「static を付ける」など)。エディタのメニューに出る |
| `Replacements` | 置き換え (`TextReplacement(span, newText)`) の並び。位置は指摘と同じファイルの中。互いに重ならないこと |
| `IsPreferred` | 既定の候補として扱ってよいか。修正した後に指摘が消え、意味が書き手の意図から変わらないものだけを `true` にする |
| `DiagnosticFix.Insert(title, position, text)` / `DiagnosticFix.Replace(title, span, text)` | 置き換え 1 つの修正を作る |

```csharp
context.ReportDiagnostic(
    Diagnostic.Create(MyRules.MissingStatic, location, name)
        .WithFix(DiagnosticFix.Insert("static を付ける", constToken.Span.Start, "static ")));
```

マクロの展開から来たトークン (`IsFromMacroExpansion`) の位置は、マクロの使用箇所か定義を指します。そこを書き換えるとほかのコードが壊れるので、修正を添えないでください。

### `Location` と `TextSpan`

`Location.Create(sourceText, span)` で作ります。
`Location.LineSpan` で行と桁を取得できます。

`TextSpan.Contains(position)` は終端位置を含まず、`TextSpan.IntersectsWith(position)` は含みます。
エディタのカーソルのように、語の直後の位置も「語の上」と扱いたいときは `IntersectsWith` を使用します。

---

## 構文木

### 共通 (`Shaderlyn.Core.Syntax`)

`SyntaxNode` に共通のメンバーです。

| メンバー                   |                         |
| -------------------------- | ----------------------- |
| `Span`                     | ファイル上の範囲        |
| `Parent`                   | 親ノード。根では `null` |
| `ChildNodes()`             | 子ノード                |
| `DescendantNodesAndSelf()` | 自分を含む子孫すべて    |

HLSL のノードは加えて `Source` を持ち、そのノードがどのファイル由来かを返します。
取り込んだヘッダのノードでは、そのヘッダのテキストになります。

どの型のノードがどこに現れるかは、`--inspect` で構文木を見ると確認できます。

```bash
shaderlyn Assets/Shaders/Lit.shader --unity-project . --inspect tree.html
```

### ShaderLab のノード型

名前空間は `Shaderlyn.ShaderLab.Syntax` です。すべて `ShaderLabSyntaxNode` の派生型です。

`ShaderLabSyntaxNode` の直下:

| 型                               | 何を指すか                           |
| -------------------------------- | ------------------------------------ |
| `ShaderLabCompilationUnitSyntax` | ファイルの根                         |
| `ShaderDeclarationSyntax`        | `Shader "名前" { ... }`              |
| `BlockSyntax`                    | `{ ... }`                            |
| `PropertyDeclarationSyntax`      | `Properties` の中の 1 件             |
| `PropertyTypeSyntax`             | プロパティの型。`2D` / `Range(0, 1)` |
| `PropertyAttributeSyntax`        | プロパティに付く `[HDR]` などの属性  |
| `TagSyntax`                      | `"RenderType" = "Opaque"` の 1 件    |
| `ShaderLabStatementSyntax`       | ブロックの中に並ぶものの基底 (抽象)  |
| `CommandArgumentSyntax`          | 命令の引数の基底 (抽象)              |
| `PropertyDefaultValueSyntax`     | プロパティの既定値の基底 (抽象)      |

`ShaderLabStatementSyntax` の派生:

| 型                      | 何を指すか                                             |
| ----------------------- | ------------------------------------------------------ |
| `SubShaderSyntax`       | `SubShader { ... }`                                    |
| `PassSyntax`            | `Pass { ... }`                                         |
| `CategorySyntax`        | `Category { ... }`                                     |
| `PropertiesBlockSyntax` | `Properties { ... }`                                   |
| `TagsBlockSyntax`       | `Tags { ... }`                                         |
| `StencilBlockSyntax`    | `Stencil { ... }`                                      |
| `CommandSyntax`         | `Cull Back` のような命令                               |
| `GrabPassSyntax`        | `GrabPass { ... }`                                     |
| `ProgramBlockSyntax`    | `HLSLPROGRAM` / `CGPROGRAM` / `HLSLINCLUDE` のブロック |
| `SkippedTokensSyntax`   | 構文解析が解析を省略したトークン                       |

`CommandArgumentSyntax` の派生:

| 型                                | 何を指すか                 |
| --------------------------------- | -------------------------- |
| `LiteralArgumentSyntax`           | そのまま書かれた値。`Back` |
| `PropertyReferenceArgumentSyntax` | プロパティ参照。`[_Cull]`  |
| `ArgumentSeparatorSyntax`         | 引数の区切り               |

`PropertyDefaultValueSyntax` の派生:

| 型                          | 何を指すか               |
| --------------------------- | ------------------------ |
| `ScalarDefaultValueSyntax`  | 数値。`0.5`              |
| `VectorDefaultValueSyntax`  | ベクトル。`(1, 1, 1, 1)` |
| `TextureDefaultValueSyntax` | テクスチャ。`"white" {}` |

### HLSL のノード型

名前空間は `Shaderlyn.CFamily.Syntax` です (C 系の言語に共通の節)。HLSL にだけある節 (`ConstantBufferDeclarationSyntax` / `NamespaceDeclarationSyntax`) は `Shaderlyn.Hlsl.Syntax` にあります。すべて `ShaderSyntaxNode` の派生型です。

`ShaderSyntaxNode` の直下:

| 型                          | 何を指すか                                                |
| --------------------------- | --------------------------------------------------------- |
| `CompilationUnitSyntax`     | コードブロックの根                                        |
| `TypeSyntax`                | 型の記述。`Name` / `ModifierTokens` / `TemplateArguments`。型の側に書いた配列 (GLSL の `vec4[3] x`) は `ArrayRanks` |
| `ParameterSyntax`           | 仮引数                                                    |
| `VariableDeclaratorSyntax`  | 宣言された変数 1 つ分の名前と初期化子                     |
| `SemanticSyntax`            | `: SV_Target` のセマンティクス                            |
| `AttributeSyntax`           | `[loop]` `[branch]` などの属性                            |
| `DeclarationSyntax`         | 宣言の基底 (抽象)                                         |
| `ExpressionSyntax`          | 式の基底 (抽象)                                           |
| `StatementSyntax`           | 文の基底 (抽象)                                           |

`DeclarationSyntax` の派生:

| 型                                | 何を指すか                                                           |
| --------------------------------- | -------------------------------------------------------------------- |
| `FunctionDeclarationSyntax`       | 関数。`Name` / `ReturnType` / `Parameters` / `Body` / `IsDefinition`。演算子の多重定義 (HLSL 2021) は `IsOperator` が真で、`Name` が `operator+` のようになる。明示的な特殊化の型引数は `SpecializationTokens` |
| `VariableDeclarationSyntax`       | 変数・uniform。`Type` / `Variables`                                  |
| `StructDeclarationSyntax`         | 構造体。`Name` / `Members` / `Fields`。継承 (HLSL 2021 の `struct D : B`) は `BaseType` / `BaseTypeName`。HLSL 2021 の `class` / `interface` もこの形 (`Keyword` で区別)。明示的な特殊化の型引数は `SpecializationTokens`。GLSL のインスタンスの名前を持つインターフェースブロックの `Name` は、修飾子と合わせた名前 (`in block`。`NameOverride`) |
| `ConstantBufferDeclarationSyntax` | `cbuffer`。`CBUFFER_START` の展開結果もこの形                        |
| `NamespaceDeclarationSyntax`      | `namespace X { ... }`                                                |
| `EnumDeclarationSyntax`           | `enum` / `enum class` (HLSL 2021)。`Name` / `IsScoped` / `Members` (`EnumMemberSyntax`。`Name` / `Value`) |
| `TemplateDeclarationSyntax`       | `template<typename T>` (HLSL 2021)。`ParameterNames` (`T`) / `Declaration` (続く関数か構造体)。明示的な特殊化 (`template<>`) は `ParameterNames` が空 |
| `TypedefDeclarationSyntax`        | `typedef`                                                            |
| `IncompleteDeclarationSyntax`     | 宣言として解析しきれなかったトークン                                 |

`ExpressionSyntax` の派生:

| 型                                | 何を指すか                         |
| --------------------------------- | ---------------------------------- |
| `InvocationExpressionSyntax`      | 呼び出し。`Target` / `Arguments`。型引数を書いた呼び出し (HLSL 2021 の `Twice<float4>(x)`) は `HasTypeArguments` / `TypeArgumentTokens` |
| `IdentifierExpressionSyntax`      | 名前の参照。`Name`                 |
| `GenericNameExpressionSyntax`     | 型引数を書いた型の名前 (`TVec<float, 2>::Const(1.0)` の `::` の左、HLSL 2021)。`Name`、`TypeArguments`。型は求めない |
| `MemberAccessExpressionSyntax`    | `a.b`                              |
| `ElementAccessExpressionSyntax`   | `a[i]`                             |
| `LiteralExpressionSyntax`         | リテラル                           |
| `BinaryExpressionSyntax`          | `a + b`                            |
| `AssignmentExpressionSyntax`      | `a = b` / `a += b`                 |
| `PrefixUnaryExpressionSyntax`     | `-a` / `++a`                       |
| `PostfixUnaryExpressionSyntax`    | `a++`                              |
| `ConditionalExpressionSyntax`     | `a ? b : c`                        |
| `CastExpressionSyntax`            | `(float)a`                         |
| `ParenthesizedExpressionSyntax`   | `( a )`                            |
| `InitializerListExpressionSyntax` | `{ 1, 2 }`                         |
| `ArrayTypeExpressionSyntax`       | 配列の型を名前として書いた式 (GLSL の配列のコンストラクタ `float[](0.1, 0.2)` の呼び出し先)。`ElementType` / `ArrayRanks`。HLSL の木には現れない |
| `ConditionDeclarationExpressionSyntax` | `while` と `for` の条件に書いた変数の宣言 (GLSL の `while (bool b = x < 45)`)。`Declaration`。HLSL の木には現れない |
| `IncompleteExpressionSyntax`      | 式として解析しきれなかったトークン |

`StatementSyntax` の派生:

| 型                                | 何を指すか                         |
| --------------------------------- | ---------------------------------- |
| `BlockStatementSyntax`            | `{ ... }`                          |
| `ExpressionStatementSyntax`       | 式を評価する文                     |
| `LocalDeclarationStatementSyntax` | 局所変数の宣言                     |
| `IfStatementSyntax`               | `if`                               |
| `ForStatementSyntax`              | `for`                              |
| `WhileStatementSyntax`            | `while`                            |
| `DoWhileStatementSyntax`          | `do ... while`                     |
| `SwitchStatementSyntax`           | `switch`                           |
| `SwitchLabelStatementSyntax`      | `case` / `default`                 |
| `ReturnStatementSyntax`           | `return`                           |
| `JumpStatementSyntax`             | `break` / `continue` / `discard`   |
| `EmptyStatementSyntax`            | `;` だけの文                       |
| `IncompleteStatementSyntax`       | 文として解析しきれなかったトークン |

### 構文に関する情報を取得する

#### `ShaderLiteral` — リテラルの値と型

名前空間は `Shaderlyn.CFamily.Syntax` です。16 進・8 進・接尾辞を区別して解析します。

| メンバー                         |                                                           |
| -------------------------------- | --------------------------------------------------------- |
| `GetTypeName(token)`             | `int` / `uint` / `float` / `half` / `double`              |
| `TryGetInt64(token, out value)`  | 整数としての値                                            |
| `TryGetDouble(token, out value)` | 数としての値。閾値との比較はこちら                        |
| `GetKind(token)`                 | `Decimal` / `Hexadecimal` / `Octal` / `Floating` / `None` |
| `GetDigits(token)`               | 接尾辞を除いた表記                                        |

```csharp
if (ShaderLiteral.TryGetInt64(literal.Token, out long index)) { ... }
```

#### `ShaderSyntaxFacts` — 構文の規則

名前空間は `Shaderlyn.CFamily.Syntax` です。

| メンバー                                                    |                                          |
| ----------------------------------------------------------- | ---------------------------------------- |
| `TryGetArrayLength(rankTokens, out length)`                 | 角括弧の並びが表す要素の総数。多次元は積 |
| `IsAssignmentOperator(kind)` / `IsCompoundAssignment(kind)` | 代入演算子かどうか                       |
| `GetCompoundAssignmentOperand(kind)`                        | `%=` が行う演算 (`%`)                    |
| `GetKeyword(statement)`                                     | その文を始めるキーワードのトークン       |

配列の長さは宣言子と仮引数から直接も取得できます。

```csharp
if (variable.TryGetArrayLength(out int length)) { ... }   // VariableDeclaratorSyntax
if (parameter.TryGetArrayLength(out int length)) { ... }  // ParameterSyntax
```

#### `ShaderTypeSystem` — 型システム

名前空間は `Shaderlyn.Semantics.Symbols` です。解析した言語の型システム (型と組み込み関数) です。`compilation.TypeSystem` で取得できます。
**言語に依らないルールは、型の名前・変換・組み込み関数をここから尋ねてください。** HLSL の `float3` も GLSL の `vec3` も、同じ形 (`float` の 3 成分のベクトル) として扱えます。

| メンバー                                                                   |                                                      |
| -------------------------------------------------------------------------- | ---------------------------------------------------- |
| `Classify(typeName)`                                                       | `ShaderTypeClass` への分類                           |
| `TryDescribeNumeric(typeName, out shape)`                                  | 基底名・行・列への分解 (`ShaderNumericShape`)        |
| `Compose(shape)` / `ComposeNumeric(baseName, components)`                  | 分解の逆。その言語での型の名前を作る                 |
| `IsConvertible(valueType, targetType, exact)` / `IsTruncating(...)`        | 組み込みルールと同じ判定で、暗黙の変換の可否         |
| `IsKnownFunction(name, tree)` / `IsKnownConstant(name)`                    | 組み込み関数・定数かどうか。言語のバージョン (HLSL の場合はコンパイラと HLSL のバージョン) は木から取得する |
| `IsTextureSamplingFunction(name)` / `GetTextureMethodReturnType(name)`     | テクスチャを読み取る関数・メソッドかどうか、何を返すか   |
| `ComponentNameSets`                                                        | ベクトルの成分名の組 (HLSL は `xyzw` と `rgba`)      |

```csharp
// float4x4 → BaseName "float", Rows 4, Columns 4
compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape);
```

下の `HlslTypeClassifier`・`HlslConversion`・`HlslIntrinsics` は、HLSL の表そのものです。
HLSL 固有の決まり (定数バッファの詰め方など) を見るルールで使用します。

#### `HlslTypeClassifier` — HLSL の型名を解析する

名前空間は `Shaderlyn.Semantics.Symbols` です。

| メンバー                                                  |                          |
| --------------------------------------------------------- | ------------------------ |
| `Classify(typeName)`                                      | `ShaderTypeClass` への分類 |
| `TryDescribeNumeric(typeName, out shape)`                 | 基底名・行・列への分解   |
| `Compose(shape)` / `ComposeNumeric(baseName, components)` | 分解の逆                 |
| `GetWiderBaseName(left, right)`                           | 広いほうの基底型         |

```csharp
// float4x4 → BaseName "float", Rows 4, Columns 4
HlslTypeClassifier.TryDescribeNumeric(type.Name, out ShaderNumericShape shape);
```

`HlslConversion.IsConvertible(valueType, targetType, exact)` が、
組み込みルールと同じ判定で暗黙の変換の可否を答えます。

#### `HlslIntrinsics` — HLSL の組み込み関数を知る

名前空間は `Shaderlyn.Semantics.Symbols` です。

| メンバー                           |                                        |
| ---------------------------------- | -------------------------------------- |
| `IsKnownFunction(name)`            | 組み込み関数かどうか                   |
| `IsTextureSamplingFunction(name)`  | テクスチャを読み取る関数・メソッドかどうか |
| `GetTextureMethodReturnType(name)` | `Sample` などが何を返すか              |

---

## セマンティックモデル

### `AnalysisTarget`

名前空間は `Shaderlyn.Core.Analysis` です。解析中のファイル 1 つを表します。

| メンバー             |                                               |
| -------------------- | --------------------------------------------- |
| `Text`               | 対象ファイルのソーステキスト                  |
| `Root`               | 構文木の根。パースに至らなかった場合は `null` |
| `FilePath`           | 対象ファイルのパス                            |
| `GetModel<TModel>()` | 対応するモデル。見つからない場合は `null`      |

### `ShaderCompilation` (`Shaderlyn.Semantics`)

`GetModel<ShaderCompilation>()` で取り出せる、シェーダー 1 つ分のセマンティックモデルです。

| メンバー                           |                                             |
| ---------------------------------- | ------------------------------------------- |
| `Programs`                         | コードブロックごとの解析結果                |
| `SymbolVariants`                  | シンボルを 1 つ有効にした構成での解析結果 |
| `TryGetUniform(name, out _)`       | uniform を取得する                              |
| `HasCompleteDependencies`          | `#include` をすべて解決できたか             |
| `MayLackOverloadsOf(name)`         | その名前の関数の多重定義を参照できていないかもしれないか (解決できない取り込みが宣言しうる関数で判定する) |
| `AppearsOutsideAnalyzedCode(name)` | 名前が、どの構成でも解析されなかった領域かマクロ定義の本体に現れるか (シェーダー全体) |
| `AppearsOutsideAnalyzedCode(name, program)` | 同じことを、そのコードブロック (Pass・カーネル) の中だけで判定する。**Pass ごとに判定する検査はこちらを使用する。** 別の Pass で解析を省略したことで、この Pass の検査を見送らない |
| `UnanalyzedIdentifiers`            | どの構成でも解析されなかった領域に現れた名前 |
| `AllDeclaredNames`                 | すべての木 (取り込んだヘッダを含む) で宣言された変数・仮引数・関数・構造体・定数バッファの名前 |
| `LocalOnlyDeclaredNames`           | そのうち、関数の中の変数と仮引数としてしか宣言されていない名前。位置によって参照できたりできなかったりするので、`ResolveName` で確認する |
| `HeaderDeclaredNames`              | そのうち、取り込んだヘッダの宣言に現れた名前。このファイルに書いた宣言は Pass ごとに違うので、`AnalyzedProgram.BlockKey` ごとに集めること |
| `EnumerateRuleNodes()`             | **検査のために歩くノード（これを使用する）。** 既定の構成と各バリアントの木にある、そのシェーダーが自分で書いたノードを、属する木とともに返す |
| `EnumerateRuleDeclarations()`      | 同じく、トップレベルの宣言を属する木とともに返す |
| `GetEffectiveCondition(node, program)` | そのノードが存在する条件。その木を解析した構成も掛け合わせる |
| `TryEnumerateConfigurations(nodes, program, out configurations)` | ノードの条件に現れるシンボルの実在する組み合わせと、それぞれで存在するノード。**数えたり合計したりするルールはこれで構成ごとに数える**（[下の節](#数えるルールは構成ごとに数える)） |
| `GetTreeConfiguration(program)` | その木が実際に表す構成のうち、木の中の出現条件では表されない部分。既定の木の場合は「バリアントになったシンボルはどれも無効」。**複数の木の結果を条件で突き合わせるルールは、ノードの出現条件にこれを掛ける。** 掛けないと、どの木も解析していない組み合わせについてまで結論を導く |
| `GetHeaderDeclaredNames(block)` | そのコードブロック (Pass・カーネル) が取り込んだヘッダの宣言に現れた名前。別の Pass が取り込んだヘッダの名前は含まない |
| `EnumerateOwnNodes(program)`       | 1 本の木として示すためのノード。バリアントにしか存在しないノードを既定の木の子として返す（検査には使用しない） |
| `Language`                         | 解析した言語 (`ShaderLanguages`)。複数の言語に当てるルールが、言語ごとに判断を分けるときに使用する |
| `IsReportable(node)`               | **そのノードを報告してよいか（これを使用する）** |
| `IsReportable(token)`              | そのトークンを報告してよいか。ノードの一部だけを報告するときに使用する |
| `IsUserFile(path)`                 | そのファイルが利用者のファイル (このファイルと、利用者が書いて取り込んだヘッダ) か |
| `IsWrittenHere(node)`              | そのノードが、このファイルに直接書かれているか。エディタの操作のための判定で、報告の判定には使用しない |
| `IsFromOwnMacro(node)`             | そのノードが、利用者のファイルが書いたマクロの本体から来たか |
| `CodeTokens`                       | このファイルのコードの、マクロ展開前のトークン |
| `UserIncludeCodeTokens`            | 利用者が書いて取り込んだヘッダの、マクロ展開前のトークン。位置はヘッダを指す |
| `GetConditionMap()`                | ノードがどのシンボル構成で存在するか      |
| `ResolveCall(invocation, program)` | その呼び出しでどの関数が呼ばれるか          |
| `GetFunctionDeclarations(name)`    | その名前で宣言されている関数すべて          |
| `HasFunctionDeclarations`          | 関数の宣言が 1 つでもあるか                 |
| `GetExpressionTypeBinder(program)` | 式の型を求める `ExpressionTypeBinder`       |
| `Environment`                      | このモデルを作った環境 (`IShaderEnvironment`。[環境](#環境)) |
| `Source`                           | 環境が解析した、ファイルそのものの情報 (Unity の場合は ShaderLab の木) |

Unity の情報 (`Properties`・ShaderLab の木・レンダーパイプラインのプロファイル・単体ファイルか) は `Shaderlyn.Unity` の
`compilation.GetUnity()` (`UnityShaderModel`) から取得します。Unity 以外の環境で作ったモデルでは `null` です。

| `UnityShaderModel` のメンバー      |                                             |
| ---------------------------------- | ------------------------------------------- |
| `Properties`                       | `Properties` ブロックの宣言                 |
| `Tree`                             | ShaderLab の構文木                          |
| `Profile`                          | レンダーパイプラインのプロファイル          |
| `IsStandaloneHlsl`                 | `.compute` などの単体ファイルか             |
| `IsReferencedFromShaderLab(name)`  | その名前が ShaderLab から参照されているか   |

#### 報告してよいノードか

**指摘を報告する前に `IsReportable(node)` を確認してください。** Unity や外部パッケージのヘッダのコードや、
それらのマクロが作ったコードを指摘しても、利用者には修正できません。

```csharp
if (!context.Compilation.IsReportable(node))
{
    return;
}
```

`IsReportable` は次の 2 つを通します。「利用者のファイル」は、このファイルと、利用者が書いて取り込んだヘッダ (共通の `.hlsl` など) です (`IsUserFile`)。
CLI と言語サーバーでは、Unity と外部パッケージのヘッダ (プロジェクトの `Library` の下と Unity Editor に同梱のもの) 以外が利用者のファイルです。

| 通すもの | 報告の位置 |
| --- | --- |
| 利用者のファイルに直接書かれたコード | そのコードの位置。ヘッダのコードの場合はヘッダを指す |
| 利用者のファイルが書いたマクロの本体から来たコード（`IsFromOwnMacro`） | **マクロの本体の位置** |

1 つ目には、次のものも入ります。

- **マクロの実引数に書いたコード。** `SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv)` の `uv` や
  `HEADER_ID(uv.z)` の `uv.z` は、利用者が呼び出し位置に書いたものです。報告は実引数を書いた位置に出ます
  (`ShaderSyntaxToken.MacroArgumentSpan`)
- **先頭だけがヘッダのマクロのノード。** `fixed4 frag(v2f i) : SV_Target { ... }` の `fixed4` は `HLSLSupport.cginc` のマクロですが、
  `frag` 以降は利用者が書いたコードです

ヘッダのマクロの本体が作った部分は入りません。実引数を包んでいても同じです。
`#define HEADER_ID(x) (x)` の括弧や、`UNITY_SETUP_INSTANCE_ID(v)` が作る `v.instanceID` の `.instanceID` がそうです。
ノードの一部だけを報告するルールは、報告する部分 (メンバー名のトークンなど) についても `IsReportable(token)` を確認してください。

**利用者のヘッダのコードは、取り込むシェーダーの文脈で渡ってきます。**
`ShaderRuleAnalyzer` の `ReportDiagnostic(descriptor, span, ...)` は範囲をノードのファイルに付けるので、ヘッダのノードの場合はヘッダの位置に出ます。
`DiagnosticAnalyzer` を直接継承したルールで範囲だけを渡すと、解析しているファイルの位置になります。
ヘッダのノードを報告するときは `Diagnostic.Create(descriptor, node.GetLocation(), ...)` で位置ごと渡してください。
`IsWrittenHere` はエディタの操作 (ホバーや定義へ移動) のための判定で、利用者のヘッダを含みません。報告の判定には使用しないでください。

2 つ目は `node.GetLocation()` が自動でマクロの本体を指すので、ルール側で何かする必要はありません。
同じマクロを何度使用しても、報告は本体の 1 か所にまとまります。

```hlsl
#define HELPER_DECL half4 helper() { return undeclared; }
                                  // ^^^^^^^^^^ ここに報告される
HELPER_DECL
```

実引数として渡したトークンには本体の印を付けません。そちらは呼び出し位置に書かれたものだからです。

#### 検査のために歩く

**検査のためにノードを走査する場合は `EnumerateRuleNodes()` を使用してください。**
既定の構成の木とバリアントの木を、それぞれの文脈で歩きます。組み込みルールもこの形です。

```csharp
HashSet<(string FilePath, int Start)> reported = [];

foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
{
    if (node is not InvocationExpressionSyntax invocation || !compilation.IsReportable(invocation))
    {
        continue;
    }

    // 型はそのノードが属する木から求める。構成によって型が変わるコードも、その構成の型になる。
    ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

    // 条件にはその木を解析した構成を掛け合わせてある。
    SymbolCondition present = compilation.GetEffectiveCondition(invocation, program);

    // 同じ位置は Pass と構成の数だけ現れるので、報告はファイルと位置で 1 度にまとめる。
    // 利用者のヘッダのコードも歩くので、位置だけでは別のファイルの同じ位置とぶつかる。
    ...
}
```

並べた分岐のうち、その木では有効にしていないシンボルを要するものは、
そのシンボルを有効にしたバリアントの木があれば、そちらでだけ渡ります。
既定の木の宣言は既定の構成のマクロで展開してあるので、
`#if !defined(ENABLE_ALPHA)` で書き分けた `CTYPE color` は既定の木では `float3` です。
`#ifdef ENABLE_ALPHA` の中の `color.w` は、`ENABLE_ALPHA` を有効にした木で `float4` として検査されます。

`EnumerateOwnNodes(program)` は、バリアントにしか存在しないノードを既定の木の子として返します。
そのノードの属さない構成の文脈で型を求めることになるので、検査には使用しません。

**バリアントの木の中で、条件が付いていないことは「どの構成でも」を意味しません。**
そのシンボルを有効にした構成の中での話です。
`#pragma multi_compile_fragment _ _A _B` のように同時に有効にならないシンボルがあると、
`_A` を有効にした木では `#ifndef _B` の領域が条件無しで現れます。
`GetEffectiveCondition` はこれを踏まえて、その木を解析した構成 (`AnalyzedCondition`) を掛け合わせます。

#### 数えるルールは構成ごとに数える

両方の分岐を並べた木には、同時には存在しないノードが並んでいます。
`#ifdef _A` と `#else` にサンプリングを 1 回ずつ書けば木には 2 回ありますが、どの構成でも 1 回です。
**ノードを数えたり合計したりするルール（回数・文の数・大きさの上限など）は、木のノードをそのまま数えないでください。**
`TryEnumerateConfigurations` で構成ごとに存在するノードを絞り、その最大を上限と比較します。

```csharp
List<StatementSyntax> statements = [.. body.DescendantNodesAndSelf().OfType<StatementSyntax>()];

// 条件が不明なノードがある、シンボルが多すぎる (MaxConfigurationSymbols を超える) 場合は数えない
if (!compilation.TryEnumerateConfigurations(statements, program, out var configurations) || configurations.IsEmpty)
{
    return;
}

int count = configurations.Max(configuration => statements.Count(configuration.Contains));
```

実在しない組み合わせ（同じ `#pragma` 行のシンボルを同時に有効にするなど）は含まれません。
クックブックの `SampleBudgetAnalyzer`・`FunctionLengthLimitAnalyzer`・`ConstantBufferSizeLimitAnalyzer` がこの形です。

#### 構成ごとの結論を導くときの注意

「ある構成で宣言が存在しない」「ある構成で return しない」のように、**構成を名指しして報告するルール**は次の 2 点に気を付けてください。

- **ノードの出現条件は、既定の木を基準にしたものです。** シンボルを有効にしたバリアントの木 (シンボルをまとめて有効にした木を含む) の中では、
  その木に実際にあるノードにも合わない条件が付くことがあります。構成ごとの判定は既定の木で行い、
  バリアントの木はその木を 1 つの構成として扱ってください (組み込みの CF0310 / CF0401〜0342 / CF0501 がこの形です)
- **その木が表す構成を掛けてください** (`GetTreeConfiguration(program)`)。既定の木の `AnalyzedCondition` は「常に」ですが、
  実際にはバリアントになったシンボルをどれも無効にした構成です。掛けないと、どの木も解析していない組み合わせについてまで報告します

| `AnalyzedProgram` のメンバー |                                  |
| --------------------------- | -------------------------------- |
| `EnabledSymbols`            | その木で有効にしたシンボル       |
| `AnalyzedCondition`         | それを条件として表したもの。既定の構成の場合は「常に」 |
| `BlockKey`                  | 別々に組み立てられるコード (Pass、コンピュートシェーダーのカーネル) を見分ける鍵。既定の構成とそのバリアントは同じ鍵を持つ。宣言を集めて突き合わせる場合は、この鍵ごとに分ける |

式の型は `GetExpressionTypeBinder(program)` が返すものから求めます。
`ExpressionTypeBinder` を自分で `new` した場合、宣言と構造体のフィールドを毎回集め直します。

| `ExpressionTypeBinder` のメンバー |                                                                   |
| --------------------------------- | ----------------------------------------------------------------- |
| `GetEvaluatorFor(node)`           | そのノードを囲む関数の中で式の型を求める `ExpressionTypeEvaluator` |
| `CountComponents(expression)`     | 式の数値の成分の個数 (`float3` の場合は 3)。型が不明な場合は `null` |
| `ResolveName(identifier)`         | 識別子がその位置で指す宣言 (下の「`ResolveName`」)                 |

識別子の位置から外側の波括弧を順にたどり、名前を検索します。
同じ関数の中でも、内側の波括弧で再宣言した名前はその中と外で別の変数として扱われます。
関数の外では uniform を取得し、存在しなければ `static` / `groupshared` の変数を取得します。

### `ResolveName`

識別子がその位置で指す変数の宣言を特定します。型を求める仕組みと同じ解決です。
名前だけで宣言を探すと、別の関数の同じ名前の局所変数と取り違えます。

```csharp
if (c.Node is IdentifierExpressionSyntax identifier)
{
    NameResolution resolution = c.Compilation.GetExpressionTypeBinder(c.Program).ResolveName(identifier);

    if (resolution.Kind == DeclaredNameKind.Global && resolution.TryGetArrayLength(out int length))
    {
        // 関数の外の配列。候補がどれも同じ長さだった
    }
}
```

| `NameResolution.Kind` |                                                             |
| --------------------- | ----------------------------------------------------------- |
| `Local`               | 関数の中の変数か仮引数                                      |
| `Global`              | 関数の外の変数 (uniform、`static` / `groupshared`、定数バッファのメンバー) |
| `NotFound`            | どちらにも宣言が存在しない。別の構成でだけ宣言されている名前もこれになる |
| `Undecidable`         | 決められない。報告の根拠にしない                            |

`Candidates` は指しうる宣言 (`DeclaredName`) の並びで、条件によって別の宣言を指すなら複数になります。
`DeclaredName` は宣言子 (`Declarator`)、型 (`Type`)、その位置から参照できる条件 (`Condition`) を持ちます。
次の場合は `Undecidable` になります。

- 関数の中に、波括弧が存在しない `if (x) float a;` のような範囲の決まらない宣言がある
- 前の文の中で、波括弧を挟まずに入れ子になった `for` の初期化が同じ名前を宣言している
  (`for (...) for (int j = 0; ...) ...;` の後の `j`)。fxc が内部エラーになる形です

`for` の初期化の変数は、囲む波括弧の中ではループの後でも参照できます (Unity でコンパイルできる解釈)。

### `ResolveCall`

その呼び出しでどの関数が呼ばれるかを特定します。
多重定義された関数では、名前だけでは呼ばれる宣言が決まりません。
`ResolveCall` は出現条件で候補を絞り、実引数の型で 1 つを選びます。

```csharp
OverloadResolution resolution = c.Compilation.ResolveCall(c.Node, c.Program);

if (resolution.IsResolved)
{
    // resolution.Declaration     … 呼ばれる関数の宣言
    // resolution.ParameterTypes  … その仮引数の型名
}
```

| メンバー         |                                           |
| ---------------- | ----------------------------------------- |
| `Status`         | どこまで解決できたか (下表)               |
| `Declaration`    | 呼ばれる関数の宣言。決まらなければ `null` |
| `ParameterTypes` | 解決先の仮引数の型名                      |
| `Candidates`     | 名前と出現条件で絞った候補                |
| `ArgumentTypes`  | 実引数の型。不明なものは `null`   |
| `IsResolved`     | 1 つに決まったかどうか                    |

| `Status`                | 意味                                   |
| ----------------------- | -------------------------------------- |
| `Resolved`              | 宣言が 1 つに決まった                  |
| `Intrinsic`             | 組み込み関数だった。宣言は存在しない         |
| `NotDeclared`           | その構成に、その名前の宣言が存在しない       |
| `ArgumentCountMismatch` | その個数を受け付ける宣言が存在しない         |
| `NoMatch`               | 個数は合うが、実引数を渡せる宣言が存在しない |
| `Ambiguous`             | 渡せる宣言が複数あり、決め手がない     |
| `Unknown`               | 判断できない                           |

これは HLSL のオーバーロード解決の近似です。
実際のコンパイラは変換の費用で候補を順位づけますが、ここでは
渡せる候補のうち実引数の型と厳密に一致する位置が最も多いものを選び、
並んだ場合は `Ambiguous` を返します。

`obj.Method(...)` の形は解決しません。メソッドは宣言として書かれていないためです。
テクスチャのメソッド (`Sample` など) は `Intrinsic`、それ以外は `Unknown` になります。

### `EnumerateCallees`

関数から呼ばれる関数を、呼び出しをたどって列挙します。再帰と深さの打ち切りは API が持ちます。

```csharp
foreach (CalledFunction callee in c.Compilation.EnumerateCallees(c.Node, c.Program, maxDepth: 8))
{
    // callee.Function … 呼ばれる関数の宣言
    // callee.Call     … それを呼んでいる呼び出し
    // callee.When     … そこへ至る構成 (呼び出しの位置の条件と、宣言の条件の積)
    // callee.Depth    … 深さ。直接呼ぶ関数が 1
}
```

- 同じ関数は、最初に (浅いところで) 見つけた 1 件だけを返します
- 多重定義が 1 つに決まらなければ、候補をすべてたどります。組み込み関数と、宣言の見つからない呼び出しはたどりません
- `When` には木が表す構成を掛けていません。報告には `ReportWhen` を使用してください

### `TryGetIdentifierUndeclaredCondition`

識別子が指すグローバル変数が宣言されていない構成があるかを調べ、あればその構成を返します。組み込みのルール CF0315 と同じ判断です。

```csharp
if (c.Compilation.TryGetIdentifierUndeclaredCondition(c.Node, c.Program, out SymbolCondition undeclared))
{
    // undeclared … 識別子を使用していて、宣言が存在しない構成 (どの構成でも存在しない場合は Always)
}
```

- 対象はグローバル変数 (定数バッファのメンバーを含む) です。局所変数・仮引数を指す名前と、どの木でもグローバル変数として宣言されていない名前 (CF0310 の範囲) は `false` です
- 使用する側の条件 (位置の条件 × 木の構成) と、宣言がある条件 (その木の同じ名前の宣言の条件の和) を比較し、ありえない構成と `#error` に到達する構成を除きます
- 条件を追えなかったとき、どの構成でも解析しなかった領域に名前があるとき、依存関係が解決できていないときは `false` です

### `GetTypesByConfiguration`

`ExpressionTypeBinder` (`Compilation.GetExpressionTypeBinder(Program)`) のメソッドで、式の型を構成ごとに求めます。

```csharp
foreach (ConditionalType type in binder.GetTypesByConfiguration(expression))
{
    // type.When … 構成、type.Type … その構成での型
}
// #ifdef _A float3 color; #else float4 color; #endif の color の場合は (_A, float3) と (!_A, float4)
```

`Evaluate` は型が構成で割れる名前を不明 (`null`) にします。型が不明な構成は結果に含みません。`When` には木が表す構成を掛けていません。

### `CallCompatibility` (`Shaderlyn.Semantics.Programs`)

呼び出しが宣言に合うかを、自分で 1 つずつ確認するための判定です。
`ResolveCall` と組み込みルール (CF0401〜CF0403) も同じ判定を使用しています。

| メンバー                                   |                                                              |
| ------------------------------------------ | ------------------------------------------------------------ |
| `AcceptsArgumentCount(parameters, count)`  | 実引数の個数が仮引数に収まるか。既定値のある仮引数は省ける   |
| `IsWriteback(parameter)`                   | `out` / `inout` の仮引数か                                   |
| `IsWritebackModifier(modifier)`            | 語が `out` / `inout` か                                      |
| `IsAssignable(expression)`                 | 書き戻せる式か。リテラルや演算の結果などは `false`           |
| `IsPresentWith(conditions, declaration, call)` | 呼び出しの構成にその宣言が存在しうるか。条件が不明な場合は `true` |

### `ConditionMap` (`Shaderlyn.Semantics.Conditional`)

`GetConditionMap()` が返す、ノードがどのシンボル構成で存在するかの索引です。
`#ifdef _NORMALMAP` の中に書いたメンバーは、木から消えるのではなく「`_NORMALMAP` のときだけ存在する」ノードとして木に載ります。

| メンバー                       |                                                                          |
| ------------------------------ | ------------------------------------------------------------------------ |
| `IsAlwaysPresent(node)`        | どの構成でも存在するか (`GetCondition(node).IsAlways` と同じ)           |
| `GetCondition(node)`           | そのノードが存在する条件 (`SymbolCondition`)。入れ子の条件は掛け合わさる |
| `IsPossible(condition)`        | その条件が成り立つ構成があるか。同じ `#pragma` 行のシンボルは同時に有効にならないこと、`_` が存在しない `multi_compile` の行はどれか 1 つが必ず有効なことも考える |
| `EnumerateConditional()`       | 条件が付いているノードの一覧                                             |
| `UnmergedLocations`            | 条件を追えなかった箇所。`CF0103` として報告される                        |
| `IsComplete`                   | 条件を追えなかった箇所が 1 つも存在しないか                                    |

**構成によって起きる誤りは、起きる構成を添えて報告してください。** 組み込みルールはこの形で書いています。
シンボルの構成はどれもいずれ実行されるコードなので、1 つの構成でしか起きない誤りも修正すべき誤りです。
黙っていると、そのシンボルを有効にしたときだけ現れる不具合になります。

判定は条件の演算で書きます。たとえば「呼んでいる関数の定義が存在しない構成があるか」(CF0311) は、
「呼ぶ位置の条件 ∧ ¬定義がある条件」が成り立ちうるかです。

```csharp
SymbolCondition call = conditions.GetCondition(invocation);
SymbolCondition defined = conditions.GetCondition(definition);

if (call.IsUnknown || defined.IsUnknown)
{
    return;   // 追えなかった条件を根拠にしない
}

SymbolCondition missing = call.And(defined.Negate());

if (conditions.IsPossible(missing))
{
    // メッセージに構成を添える。ToString() は "!_NORMALMAP" のような形を返す
    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, name, missing.IsAlways ? "どの構成でも" : $"{missing} のとき"));
}
```

どの構成でも存在するものだけを相手にしたい場合 (「存在しないこと」を根拠にする判断で、条件付きの宣言を数えたくないときなど) は
`IsAlwaysPresent` が使用できます。

### `SymbolCondition` (`Shaderlyn.Core.Syntax`)

シンボルの真偽の組み合わせで表した条件です。

| メンバー                          |                                                               |
| --------------------------------- | ------------------------------------------------------------- |
| `Always` / `Never` / `Unknown`    | 常に成り立つ / 決して成り立たない / 追えなかった              |
| `IsAlways` / `IsNever` / `IsUnknown` | 上のどれにあたるか                                         |
| `Symbol(name, isDefined)`         | シンボル 1 つの条件 (`isDefined: false` で `!name`)           |
| `And(other)` / `Or(other)` / `Negate()` | 組み合わせる                                            |
| `EnumerateSymbols()`              | 条件に出てくるシンボルの名前                                  |

「この 2 つは同時に成り立つか」は `ConditionMap.IsPossible(a.And(b))` で判定します。
`a.And(b).IsNever` では不十分です。条件の代数は、`#pragma multi_compile _ _X _Y` の `_X` と `_Y` が
同時に有効にならないことを知らないため、`_X && _Y` を成り立つ条件として扱います。

**`Unknown` を見たら報告しないでください。**
条件を追えなかったものを「常に」や「決して」と取り違えると、
成り立たない構成についての指摘を報告することになります。
実例は [実例集の「コンパイル条件分岐に応じた関数制限」](cookbook.md#5-コンパイル条件分岐シンボルに応じた関数制限) にあります。

### `AnalyzedProgram`

コードブロック 1 つ分の解析結果です。

| メンバー                                                        |                                  |
| --------------------------------------------------------------- | -------------------------------- |
| `Tree`                                                          | そのブロックの HLSL 構文木       |
| `Uniforms` / `Structs` / `FunctionNames` / `FunctionSignatures` | そのブロックから参照できる宣言   |
| `KernelName`                                                    | 同じ範囲から作った単位を見分ける名前 (`.compute` のカーネル名) |
| `EnabledSymbols`                                                | どのシンボルを有効にした構成か。既定の構成では空 |
| `Variants`                                                      | その木から環境が読み取った構成の空間 (`VariantSpace`) |
| `EntryPoints`                                                   | 環境が読み取ったエントリポイント (既定の構成の木だけ) |
| `Unit`                                                          | 解析したコンパイル単位 (`ShaderCompilationUnit`) |

囲む `Pass` と ShaderLab のブロックは、Unity の環境の場合は `program.GetUnityBlock()` (`UnityProgramBlock`) の `Pass` / `PassName` / `Block` から取得します。

### `ConditionalTokenRange` (`Shaderlyn.CFamily.Preprocessing`)

プリプロセッサが条件付きで出力したトークンの範囲です。`program.Tree.PreprocessResult.ConditionalRegions` で列挙できます。
位置は展開後のトークン列 (`PreprocessResult.Tokens`) の添字で表します。

| メンバー    |                                                                                       |
| ----------- | ------------------------------------------------------------------------------------- |
| `Start`     | 範囲の先頭の、展開後のトークン列での位置                                              |
| `Length`    | 範囲に含まれるトークンの数                                                            |
| `Condition` | その範囲が存在する条件 (`SymbolCondition`)                                            |
| `IsHoisted` | 条件で中身が変わるマクロを使用する文を、定義ごとに複製した範囲か (条件の巻き上げ)         |

`IsHoisted` が `true` の範囲は、同じ文を定義の数だけ並べたものです。

```hlsl
#ifdef _A
#define CTYPE float3
#else
#define CTYPE float4
#endif

CTYPE d = 1.0;   // float3 d = 1.0; (_A) と float4 d = 1.0; (!_A) の 2 つの範囲になる
```

**巻き上げた範囲は、ソース上の位置で見分けられません。**
複製はどれも同じ位置 (`CTYPE d = 1.0;` の位置) を持つため、`Location` や `TextSpan` に変換すると `_A` の複製と `!_A` の複製が重なります。
複製ごとにトークンは別のインスタンスなので、見分けるにはトークンそのもので比較してください。

ノードがどの条件で存在するかを知りたいだけの場合は、この範囲を参照せずに `ConditionMap.GetCondition(node)` を使用してください。
巻き上げた範囲の条件も、そこに含まれています。

### `AnalyzerOptions`

| メンバー                                    |                                      |
| ------------------------------------------- | ------------------------------------ |
| `GetEffectiveSeverity(descriptor)`          | 設定を適用した実効重要度             |
| `IsEnabled(descriptor)`                     | 有効かどうか                         |
| `TryGetOption(ruleId, name, out value)`     | 設定ファイルからルールごとの設定を取得する |
| `GetIntOption(ruleId, name, defaultValue)`  | 同上。数値として取得する                 |
| `WithExtension<T>(x)` / `GetExtension<T>()` | 型をキーにした任意の設定の受け渡し   |

重要度の上書きはドライバが一律に適用します。ルール側で設定を読み取る必要はありません。

---

## 環境

ルールを書くだけの場合は、ここは読まなくてかまいません。独自エンジンの決まりを解析に教えるときに使用します。
例は [ルールの実例集「独自エンジンの環境」](cookbook.md#独自エンジンの環境) にあります。

### `IHlslEnvironment` / `IShaderEnvironment` (`Shaderlyn.Semantics.Environments`)

エンジンの決まり (構成の軸、エントリポイント、定義済みマクロ、生成される取り込み) を解析に教えます。
言語に依らないインターフェースは `IShaderEnvironment` にあり、HLSL を使用する環境は `IHlslEnvironment` (`IShaderEnvironment` に HLSL として解析することを追加したもの) を実装します。
組み込みの実装は `UnityHlslEnvironment` (`Shaderlyn.Unity`) と `HlslEnvironment` (汎用の HLSL。Unreal は `UnrealOptions.CreateEnvironment` で作る) です。
セマンティックモデルを作った環境は `compilation.Environment` で取得できます。

| メンバー | 役目 |
| --- | --- |
| `ConfigurePreprocessor` / `PrepareUnit` | 共通の設定と、単位ごとの設定 (言語のバージョン、マクロ) |
| `Parse` | 単位のコードを環境の言語で解析する。`IHlslEnvironment` は HLSL として解析する (実装しなくてよい) |
| `ReadDeclaredVariants` / `ReadVariants` | 構成の空間 (`VariantSpace`)。展開の前と後に読み取る |
| `ReadEntryPoints` | エントリポイント (`ShaderEntryPoint`)。CF0301 が見る |
| `LooksLikeVariantSymbol` | 宣言されていない名前を、構成の軸の宣言し忘れとして報告するか (CF0201) |
| `IsGeneratedInclude` | ビルドのときに生成される取り込みか (CF0021 にしない) |
| `GetFunctionsDeclaredIn` | 解決できない取り込みが宣言しうる関数の名前。関数を宣言しない場合は空、不明な場合は `null` (既定)。CF0401 / CF0402 が見る |

### `ShaderCompilation.Create`

コンパイル単位 (`ShaderCompilationUnit`) の並びと環境からセマンティックモデルを作ります。
ファイル全体を 1 つの単位にする場合は `HlslEnvironment.WholeFile(text)` を使用します。

### `VariantSpace` / `VariantValues` (`Shaderlyn.Core.Syntax`)

構成の空間です。宣言 (`VariantDeclaration`) と、同時には有効にならない組 (`VariantGroup`) を持ちます。
値を持つシンボルは `VariantSpace.ForValues("QUALITY", [0, 1, 2])` で作ります。
値ごとの条件式 (`QUALITY == 2` など) のうち、ちょうど 1 つだけを有効にする組を作ります。条件は `QUALITY == 2` の形で表示します。
`WithDefaultOnConflict("QUALITY")` を指定すると、その名前の値の分岐を並べ直しで外したときに、ほかの値の構成を作らず、既定の値 (先頭の値) の側だけを解析します (`DefaultOnConflictNames`)。
値ごとに取り込むファイルが違い、1 つの木に並べられない軸に使用します (Unreal の頂点ファクトリ)。

### `HostEnvironment` (`Shaderlyn.Cli`)

自前の CLI (`Program.RunAsync`) と言語サーバー (`ShaderLanguageServer`) に環境を追加します。
名前・表示名・フォルダーを指定したときに探す拡張子・環境を作る関数を持ちます。

## テスト

### `ShaderRuleVerifier` (`Shaderlyn.Testing`)

| メンバー                                   |                                                                |
| ------------------------------------------ | -------------------------------------------------------------- |
| `new ShaderRuleVerifier(params analyzers)` | 検査するアナライザ。渡したものだけが走る                       |
| `AddInclude(path, content)`                | `#include` で取り込めるファイル。ディスクから読み込まない      |
| `WithOptions(options)`                     | 設定ファイル相当の設定                                         |
| `WithPredefinedMacros(macros)`             | 定義済みマクロ                                                 |
| `WithEnvironment(environment)`             | 環境 (`unity` / `hlsl` / `unreal` / `glsl` / `godot` / `slang` / `wgsl`)。指定しなければ拡張子で決める |
| `Analyze(source, filePath)`                | 解析して指摘を返す。拡張子で ShaderLab / HLSL 単体と、GLSL (`.vert` など)・Godot (`.gdshader`)・Slang (`.slang`)・WGSL (`.wgsl`)・Unreal Engine (`.usf`・`.ush`) を切り替える |
| `static Describe(diagnostics)`             | 落ちたときに何が出ていたかを示す                               |

返るのは抑制コメントを適用したあとの指摘です。利用者の目に入るものと同じです。

---

## 関連

- [自作ルールの作り方](tutorial.md) — 手順と、書くときの原則
- [ルールの実例集](cookbook.md) — 写して書き換えれば動く例
- [条件付きコンパイルの扱い](../guide/conditional-compilation.md) — 出現条件がどう作られるか
- [設定ファイル](../guide/configuration.md)
