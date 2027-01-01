# Slang

Slang のファイル (`.slang`) は、設定ファイルが存在しなくても、ほかの環境の設定ファイルの下にあっても、Slang として解析します。VS Code 拡張も同じです。

**C 系の言語に共通のルール (`CF` で始まるもの) のうち Slang で確認したものと、Slang 固有のルール (`SG` で始まるもの。[一覧](../../rules/README.md#slang)) で検査します。**
SG のルールは、slangc 2026.19 がエラーにするものを、slangc と同じ行で報告します。

- 構文は HLSL の構文に、Slang の `import` / `module`、`func`・`let`・`var`、ジェネリック (`<T : IFoo>`、`where`)、`interface`・`extension`・`typealias`・`associatedtype`・`property`・`__init`・`__subscript`、
  ポインター (`T*`)、`is` / `as`、ラムダ式、`try` / `catch` / `throw` / `defer`、GLSL の書き方 (`layout(…)`) を追加したものとして扱います
- 型は HLSL 2021 の型の決まりに、Slang の標準ライブラリの名前 (slang 2026.19 のソースから作った表) を追加したもので判断します。型を書かない `let` / `var` は、初期値の型として検査します
- 変数・仮引数・戻り値・フィールドの型、構造体の基底、ジェネリックの制約 (`<T : IFoo>`・`where T : IFoo`)、`throws` の型に書いた、どこにも宣言されていない型の名前を [CF0310](../../rules/CF0310.md) にします。
  名前空間と型で修飾した名前 (`ns::T`・`Outer.Inner`) も、その中に宣言が存在しなければ報告します。型引数で修飾した名前 (`T.Differential`) は対象外です
- 列挙子は、`[UnscopedEnum]` を付けた列挙型のものだけを修飾せずに書けるものとします (`Fruit.Apple`)。slangc に `-unscoped-enum` を渡す場合は、[`slang: unscoped-enums`](../configuration.md#slang) を `true` にしてください
- GLSL の関数・型・変数の名前 (`mix`・`vec3`・`gl_FragCoord` など) は、`import glsl;` か `#version` を書いたファイルでだけ使用できるものとします ([CF0310](../../rules/CF0310.md))。slangc に `-allow-glsl` か `-lang glsl` を渡す場合は、[`slang: allow-glsl`](../configuration.md#slang) を `true` にしてください
- 実験中のモジュール (`slang.neural` など) の import は、slangc の既定と同じく誤り ([SG0362](../../rules/SG0362.md)) にします。slangc に `-experimental-feature` を渡す場合は、[`slang: experimental-features`](../configuration.md#slang) を `true` にしてください
- ジェネリックのエントリポイントは、型引数を決めない slangc と同じく誤り ([SG0358](../../rules/SG0358.md)) にします。slangc の `-specialize` か `-entry main<Foo>`、Slang の API (`specialize`) で型引数を決める場合は、[`slang: generic-entry-points`](../configuration.md#slang) を `true` にしてください
- slangc に合わせて、変数の初期値の中では、宣言しているその変数はまだ参照できません (`int e = e;` の右の `e` は外側の `e`)。`for` の初期化の変数は、ループの外では参照できません。`if (let a = x)` の `a` は、then の側でだけ参照できます
- `import a.b;` のモジュール (`a/b.slang`) を、ファイルのフォルダーと [`include-paths`](../configuration.md) から探し、その宣言を使用します。
  見つからないモジュールは [CF0021](../../rules/CF0021.md) になります。slangc に入っている標準のモジュール (`slang.neural` など) は探しません
- slangc に合わせて、構造体の空の `{ }`、64 ビットに広がる整数のリテラル、局所変数で仮引数を隠すことは報告しません。
  値を返さない経路 ([CF0501](../../rules/CF0501.md)) と、ベクトルを含んで成分が不足している値の作成 (`float4(v.xy, 1)`) は警告にします
- 成分を減らす暗黙の変換 (`float3 t = v;` の `v` が `float4`、行列からベクトル) は、HLSL と違って slangc が誤りにするので、
  [CF0410](../../rules/CF0410.md)・[CF0401](../../rules/CF0401.md)・[CF0411](../../rules/CF0411.md) にします
- 関数の重複は [CF0314](../../rules/CF0314.md)、本体が存在しない関数の呼び出しは [SG0508](../../rules/SG0508.md) で報告します

slang の試験 (`tests/` の slangc が誤りにするものと通すもの)・slang の例・SaschaWillems の Vulkan の例・Falcor の Slang で、slangc と同じ誤りを同じ行で報告し、
slangc が通すファイルに誤りを報告しないことを確認しています。

### まだ見つけられないもの

slangc の誤りのうち、次のものはまだ報告しません。

- ジェネリックとインターフェイスの型の検査のうち、型引数の推論、インターフェイスの要件、多重定義の選び方、存在型の型引数 (制約を満たさない型引数は SG0349 で報告します)
- 自動微分の検査のうち、ジェネリックな関数とメソッドの微分、型を特定できない値の微分 (微分する値の書き込み先、微分できない関数の `fwd_diff`・`bwd_diff`、微分の関数の形は [SG0360](../../rules/SG0360.md) で報告します)
- コンパイル先の能力 (capability) による誤りのうち、[SG0411](../../rules/SG0411.md)・[SG0702](../../rules/SG0702.md)・[SG0703](../../rules/SG0703.md) の対象ではないものと、動的なディスパッチ (`-conformance`) による誤り。コマンドラインで選ぶエントリポイントとステージは、`units:` に書けば検査します
- コード生成と最適化の段の誤り (コンパイル先が扱えない命令、ループの展開など)
- 解析するファイル自身を `implementing` / `__include` で分けたモジュールの可視性 (取り込んだモジュールを分けて書いたものは見ます)
- 構文の誤りを含む文から、その関数の終わりまでの誤り (ほかの関数は検査します。構文の誤りが関数の外にあるときは、宣言が存在しないことを根拠にする検査を止めます。[CF0101](../../rules/CF0101.md))
- 値のない `extern static const` (E45001)。別のモジュールとリンクして値を決めるための書き方なので、1 つのファイルの解析では報告しません
- そのほかの個別の意味の検査 (多重定義の選び方、型の不一致の一部など)

slang の試験との比較の結果と、見落としとして数えない誤りの理由は、[tools/oracles/README.md](../../../tools/oracles/README.md) にあります。

VS Code 拡張の説明 (ホバー)・定義へ移動・補完・引数の案内は、`import` したモジュールの関数と構造体、標準ライブラリの型 (`CoopVec` など) も使用します。

## 設定ファイルの例

```yaml
version: 1
environment: slang
include-paths:
  - shaders/modules   # import するモジュールを探すフォルダー
symbols:
  - name: USE_FOG     # #ifdef USE_FOG の両方の分岐を解析する
```

コンパイル先は [`slang: target`](../configuration.md#slang) に書きます (CPU と CUDA では、資源をバッファーに入れられるなど、決まりが違います)。
構成を切り替えるシンボルは GLSL と同じく `symbols:` に書きます。
`[shader("…")]` を書かずに slangc の `-entry` と `-stage` でエントリポイントを選ぶ場合は、`units:` に `entry` と `stage` を書きます ([units](../configuration.md#units))。
テンプレートとサンプルは [samples/environments/slang](../../../samples/environments/slang/) にあります。
