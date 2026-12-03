# 条件付きコンパイルの解析

`#ifdef` や `#if` で切り替わるコードを、shaderlyn がどのように解析するかを、入力から順に説明します。各段階での扱いや、解析できない箇所があるときの報告も取り上げます。まず概要を知りたい場合は「分岐の解析方法」と「解析の流れ」を、実装の詳細を知りたい場合は末尾の「付録」を参照してください。

`#pragma` で宣言されたシンボルが関わる分岐は、両側を検査します。構文として一緒に扱える分岐はまとめて解析し、そうでない領域は対象の構成を変えて解析します。どちらの方法になるかはコードの形によって決まります。

`CF0102` は上限などにより調べていない構成があるとき、`CF0103` は構成間の対応を特定できないときに報告されます。詳細はそれぞれ[5.3](#53-上限と-cf0102)と[6.3](#63-突き合わせに失敗した場合cf0103)を参照してください。

末尾の[付録](#付録-実装の詳細)には、同じ流れを実装側から説明しています。本文の例は解析結果を確認したものです。

## 目次

- [なぜ両方の分岐を調べるのか](#なぜ両方の分岐を調べるのか)
- [分岐の解析方法](#分岐の解析方法)
- [解析の流れ](#解析の流れ)
- [1. 字句解析](#1-字句解析)
- [2. シンボルの宣言を解析する](#2-シンボルの宣言を解析する)
- [3. プリプロセス](#3-プリプロセス)
- [4. 構文解析](#4-構文解析)
- [5. 構成ごとの展開（方法 B）](#5-構成ごとの展開方法-b)
- [6. 条件の索引](#6-条件の索引)
- [7. 名前と型](#7-名前と型)
- [8. ルールとエディタ](#8-ルールとエディタ)
- [解析方法が分かれる例](#解析方法が分かれる例)
- [既知の限界](#既知の限界)
- [付録: 実装の詳細](#付録-実装の詳細)

---

## なぜ両方の分岐を調べるのか

Unity はシェーダーキーワードの組み合わせごとにシェーダーをコンパイルします。
ある組み合わせで無効な `#ifdef` の中身は、別の組み合わせでは有効になります。
既定の 1 通りの構成だけを解析すると、それ以外の構成でしか有効にならないコードの誤りを見逃します。

shaderlyn は、`#pragma` で宣言されたシンボルが見ている分岐を、**どちらの側も検査します**。

## 分岐の解析方法

条件付きのコードは、領域の形に応じて次の 2 通りで解析します。

| 方法 | やること | 段階 |
| --- | --- | --- |
| 方法 A（両方の分岐を並べる） | 両方の分岐のトークンを並べ、1 回の構文解析で 1 本の木にする。ノードごとに「どの条件のもとで存在するか」を付ける | [3](#3-プリプロセス)・[4](#4-構文解析)・[6](#6-条件の索引) |
| 方法 B（構成ごとに解析する） | そのシンボルを有効にした構成を別に展開して構文解析し、既定の構成の木と突き合わせる | [5](#5-構成ごとの展開方法-b)・[6](#6-条件の索引) |

方法 B で作る構成を、このページではバリアントと呼びます。
バリアントは 1 つ作るごとに解析の時間が伸び、上限（既定 8）に届くと残りは調べずに [CF0102](../rules/CF0102.md) になります。
また、方法 B の領域どうしの組み合わせは、条件に書かれたものしか調べません（[5.4](#54-条件に書かれていない組み合わせ)）。
どの領域にどちらの方法を使用するかは、プリプロセス時に判定します。

## 解析の流れ

コードブロック（`HLSLPROGRAM` や `.compute` のカーネル）ごとに、次の順で処理します。

| 段階 | 入力 → 出力 | 条件の扱い |
| --- | --- | --- |
| [1. 字句解析](#1-字句解析) | テキスト → トークン列 | この段階では条件として扱わない |
| [2. シンボルの宣言を解析する](#2-シンボルの宣言を解析する) | `#pragma` のトークン → シンボルと、その間の制約 | どの名前がシンボルかが決まる |
| [3. プリプロセス](#3-プリプロセス) | トークン列 → 指令が存在しないトークン列と、条件の範囲の表 | 領域ごとに、両方の分岐を並べるか（方法 A）を決める。条件は範囲の表に残る |
| [4. 構文解析](#4-構文解析) | トークン列 → 構文木 1 本 | パーサーは条件を扱わない |
| [5. 構成ごとの展開](#5-構成ごとの展開方法-b) | 並べなかったシンボル → バリアントごとに 3〜4 をやり直す | どの構成を作るか、上限に届いたかを決める |
| [6. 条件の索引](#6-条件の索引) | 範囲の表とバリアント → ノードごとの条件 | 範囲とノードを対応させる。バリアントと突き合わせる |
| [7. 名前と型](#7-名前と型) | 木と条件 → 構成ごとの型 | 構成を仮定して型を決める |
| [8. ルールとエディタ](#8-ルールとエディタ) | ここまでの結果 → 指摘、ホバー、`--inspect` | 条件を添えて報告する。条件が不明な場合は報告しない |

取り込んだヘッダがシンボルを宣言していた場合は、そのシンボルを追加して 2〜3 をやり直します（[ヘッダに置いた `#pragma`](#ヘッダに置いた-pragma)）。

**構文解析の時点では、マクロも `#if` もトークン列に残っていません。** 条件は「トークン列のどこからどこまでが、どの条件のものか」という表として横に持ち、木ができてからノードに付けます。
次のコードを例に、各段階の出力を示します。

```hlsl
#pragma multi_compile _ _A

#ifdef _A
#define CTYPE float3
#else
#define CTYPE float4
#endif

float Shade()
{
    CTYPE d = 1;
#ifdef _A
    d.x = 2;
#endif
    return d.x;
}
```

| 段階 | 出力 |
| --- | --- |
| 1 | `#` `pragma` `multi_compile` … `#` `ifdef` `_A` … のトークン列。指令もトークンとして並ぶ |
| 2 | シンボル `_A` |
| 3 | トークン列 `float Shade ( ) { float3 d = 1 ; float4 d = 1 ; d . x = 2 ; return d . x ; }`<br>範囲の表: 5〜9 番目は `_A`（複製）、10〜14 番目は `!_A`（複製）、15〜20 番目は `_A`<br>マクロ表の `CTYPE` は既定の構成の `float4` だけ |
| 4 | 関数の中に文が 4 つ並んだ木。`float3 d` と `float4 d` が並んでいても、パーサーはその違いを考慮しない |
| 5 | バリアントは作らない（どの領域も方法 A で済んだ） |
| 6 | `float3 d = 1;` は `_A`、`float4 d = 1;` は `!_A`、`d.x = 2;` は `_A`、`return d.x;` は条件なし |
| 7 | `return` の `d` は、`_A` のとき `float3`、`!_A` のとき `float4` |
| 8 | ルールは構成ごとに検査する。ホバーは構成ごとの型を並べ、`--inspect` は複製のそれぞれに `#if _A` / `#if !_A` を付ける |

## 1. 字句解析

テキストをトークン列に分けます。`#ifdef _A` は `#`・`ifdef`・`_A` の 3 つのトークンで、この段階では条件として読みません。

`.shader` では、ShaderLab の部分を伏せたテキストからコードブロックを取り出してから分けます（[解析の流れ](../internals/architecture.md)）。

## 2. シンボルの宣言を解析する

名前が `shader_feature` / `multi_compile` / `dynamic_branch` の**いずれかで始まる** `#pragma` を、シンボル（Unity の用語ではシェーダーキーワード）の宣言として扱います。
`shader_feature_local`、`multi_compile_local_fragment`、`multi_compile_instancing` も含みます。

```hlsl
#pragma multi_compile _ _A _B        // _A と _B を宣言する
#pragma shader_feature_local _DETAIL // _DETAIL を宣言する
```

- その行の識別子すべてをシンボルとして扱います。下線だけの名前（`_`、`__` …）は「シンボル無しの構成」を表すので除きます
- 同じ行のシンボルは同時に有効になりません。`_` が存在しない `multi_compile` の行は、どれか 1 つが必ず有効です。この制約は、構成を作るとき（段階 5）とルールが条件を掛け合わせるとき（段階 8）に使用します
- `#pragma dynamic_branch` のシンボルは、`if (_A)` のように実行時の分岐で使用します。条件で使用していなくても、コードに現れていれば「使用されている」と見なします

宣言したシンボルをどこでも使用していなければ [CF0202](../rules/CF0202.md)、宣言していない名前を条件で見ていれば [CF0201](../rules/CF0201.md) が出ます。
宣言していない名前の分岐は決して有効にならないので、構成は作りません。

### ヘッダに置いた `#pragma`

共通の関数を `Common.hlsl` に切り出し、`#pragma multi_compile` もそこに置く書き方があります。
この場合、シェーダー側には宣言が 1 つも書かれていません。

```hlsl
// Common.hlsl
#pragma multi_compile _ _HEADER_QUALITY

#ifdef _HEADER_QUALITY
float3 Shade(float3 n) { return n * 2; }
#endif
```

ヘッダの `#pragma` は、**取り込んでみるまで分かりません**。
そのため、1 度プリプロセスしてから宣言を集め直し、ヘッダが宣言していたら、その分も含めてプリプロセスし直します。
ヘッダの宣言は、シェーダー自身が書いた `#pragma` とまったく同じに扱われます。

- `#ifdef _HEADER_QUALITY` は両方の分岐を 1 本の木に並べます（方法 A）。
  `Shade` を呼ぶと [CF0311](../rules/CF0311.md)（`!_HEADER_QUALITY` のとき定義がありません）が出ます
- 並べられない形は、構成として作り直します（方法 B）。
  ヘッダに書かれた `#if` も、**そのヘッダ自身が宣言したシンボル**については条件として扱います
- `_` が存在しない `#pragma multi_compile MODE_A MODE_B` がヘッダにあれば、
  既定の構成でも `MODE_A` を定義します。拾わないと、どちらも無効という実在しない構成を解析することになります

## 3. プリプロセス

`#include` を取り込み、マクロを展開し、`#if` を評価して、構文解析に渡すトークン列を作ります。
既定の構成（宣言したシンボルが無効で、`_` が存在しない行は先頭が有効）で行います。
取り込んだヘッダがシンボルを宣言していた場合（[ヘッダに置いた `#pragma`](#ヘッダに置いた-pragma)）と、
並べた分岐で定義したマクロがコードで使用されていた場合（[3.5](#35-include-の切り替え)）は、やり直します。

シンボルを見ている `#if` の領域ごとに、**両方の分岐をトークン列に並べられるか**を判断します。
並べられれば方法 A、並べられなければ既定の構成の分岐だけを出力し、そのシンボルを方法 B の候補にします（段階 5）。

この段階の出力は 3 つです。

| 出力 | 内容 |
| --- | --- |
| トークン列 | 指令を取り除き、並べた分岐は両方とも含めたもの |
| 条件の範囲の表 | 「何番目から何番目のトークンは、どの条件のものか」。段階 6 でノードに対応させる |
| マクロ表 | **既定の構成で最後に有効だった定義だけ**。別の構成の定義は、条件付きで別に覚えている（3.3） |

### 3.1 条件式を解析する

次の形の条件は、「どのシンボルが有効なときに有効になるか」として解析します。

| 書き方 | 扱い |
| --- | --- |
| `#ifdef X` / `#ifndef X` | シンボルの条件として解析する |
| `#if defined(X)` / `#if defined X` | シンボルの条件として解析する（括弧は省略可） |
| `#if X` | X が宣言されたシンボルの場合は、シンボルの条件として解析する |
| `#if !X`、`#if A && B`、`#if A \|\| B`、`#if (A)` | シンボルの条件として解析する |
| `#if X == 1`、`#if X != 0`、`#if X > 0` | 値として解く。X が宣言されたシンボルの場合は、その構成を作って検査する（方法 B） |
| `#if X == 2`、`#if defined(_X) && defined(_Y)`（同じ行） | どの構成でも成り立たない。[CF0203](../rules/CF0203.md) を報告し、構成は作らない |
| `#if SHADER_API_D3D11` | 宣言されたシンボルではないので、値として解く |

`#ifdef _A`、`#if _A`、`#if defined(_A)` の 3 つは同じに扱います。Unity は有効なシンボルを値 1 のマクロとして定義するため、
URP 自身も `#if _ALPHATEST_ON` の形を使用しています。

**値として比較する書き方は、方法 A で並べられません。** `#if _A == 1` と `#if _A` は有効になる構成が同じですが、
前者はシンボルの条件として解析できないので、`_A` を有効にした構成を別に作ります。

**どの構成でも成り立たない条件は [CF0203](../rules/CF0203.md)（情報）として報告します。**
宣言されたシンボルと定数だけでできた条件について、シンボルの有効・無効の組をすべて試し、どれでも偽なら成り立たないと判断します。
同じ `#pragma` 行のシンボルを両方求める組や、`_` が存在しない `multi_compile` の行をすべて否定する組は、実在しないので試しません。
`SHADER_API_*` のような環境のマクロを含む条件は、別のプラットフォームで成り立つことがあるので判断しません。

`SHADER_API_*` や `UNITY_VERSION` のような環境のマクロは、1 通りの値を仮に選んで解きます（`--define` で変えられます）。

### 3.2 両方の分岐を並べる（方法 A）

`#ifdef` の領域が文や宣言の単位で閉じていれば、両方の中身をトークン列として並べます。

```hlsl
#ifdef _A
    return Helper();     // ← この中のコードも、ルールがそのまま検査する
#else
    return 0;
#endif
```

**複合条件もこの方法で扱えます。** 条件は「`_A` かつ `_B`」という形のまま保持されるので、
組み合わせを試す必要がありません。

```hlsl
#if defined(_A) && defined(_B)
    return Helper();     // ← 中のコードは検査される
#endif
```

この方法で済んだ領域は、バリアントを作りません。`--max-symbol-variants 0` を指定しても
挙動は変わらず、`CF0102` も出ません。

並べるのは、各分岐で括弧（`{} () []`）が釣り合い、最後のトークンが `;` か `}` で終わる領域です（空の分岐も可）。
こう決めている理由は [4. 構文解析](#4-構文解析) にあります。
入れ子の `#if` は、外側も並べているときだけ並べます。
同じ `#pragma` 行のシンボル（同時に有効にならないもの）のように、外側と合わせて決して有効にならない分岐は並べません。

`#define` を切り替えている領域は、そのマクロを**条件の中でしか使用していなければ**並べます。
`#ifdef _A` の中で `#define USE_A 1` と書き、`#ifdef USE_A` でしか参照しない場合は、
`USE_A` は「`_A` が有効な条件」として解析できるので、並べても展開結果は変わりません。

### 3.3 条件で中身が変わるマクロ（条件の巻き上げ）

マクロの中身を条件で切り替え、それをコードの中で使用している場合は、
**そのマクロを使用する文を、定義ごとに展開し直して並べます**。

```hlsl
#ifdef _A
#define CTYPE float3
#else
#define CTYPE float4
#endif

CTYPE color = Load(uv);
```

展開すると、こうなります（それぞれに条件が付きます）。

```hlsl
float3 color = Load(uv);   // _A
float4 color = Load(uv);   // !_A
```

**複製するのは、条件がノードの存在にしか付けられないためです。**
段階 6 で付ける条件は「そのノードがどの構成で存在するか」で、1 つの宣言の型を構成ごとに変えることはできません。
また、マクロはこの段階で展開されて消えるので、ここで 1 通りにしか展開しなければ、もう一方の定義は木に届きません。
定義ごとに別の文として出力しておけば、3.2 と同じ形になり、そのまま方法 A で扱えます。

関数形式マクロも同じで、引数ごと展開し直します。
`#if … #elif … #else` で 3 通り以上に書き分けた形と、入れ子の `#if` で書き分けた形も複製します。
`#elif` の分岐の定義には、それまでの分岐がすべて偽で、自分の条件が真という条件が付きます。
入れ子の `#if` の定義には、外側と内側の条件を掛け合わせた条件が付きます。
`#undef` してから再定義する形も複製します。条件 C の下の `#undef` は、それまでの定義の条件を「元の条件かつ C でない」に縮めます
（`#define BODY v = 3;` の後で `#ifdef _A` / `#undef BODY` / `#define BODY { v = 1; }` と書くと、前の定義は `!_A` のときのものになります）。
利用者が書いて取り込んだヘッダ（共通の `.hlsl` など）の定義も、ヘッダで並べた分岐の条件付きで覚えて複製します。
Unity や外部パッケージのヘッダの定義は複製しません。
別々の `#ifdef` で同じ名前を定義する形（`#ifdef _A` で 1 つ、`#ifdef _B` でもう 1 つ）も複製します。
どの定義も当てはまらない構成のために、定義が存在しない側も作ります（`#else` で全構成を覆っていれば作りません）。
複製は、定義が存在しない側も含めて 16 通りまでです。
1 つの文で条件によって中身が変わるマクロを 2 つ以上使用している場合は、定義の組み合わせごとに複製します
（`VTYPE n = SCALE * v;` の `VTYPE` が `_NORMALMAP` で、`SCALE` が `_DETAIL` で変わる場合は 4 通り）。
組み合わせの条件は各定義の条件の論理積で、宣言の制約で成り立たない組み合わせは作りません。
マクロは 3 つまで、組み合わせは 16 通りまでです。

定義を書き分けた分岐に `#define` 以外のコード（関数や変数の宣言）もある領域は、両方の分岐を並べたうえで、
マクロを使用する文を定義ごとに複製します。複製できない使用方法（別のマクロの本体や並べた分岐の中での展開、複製を諦めた文）が見つかれば、
そのシンボルを並べずに展開し直します。
定義が 1 つしか存在しないマクロ（`#ifdef _A` の中だけで定義する）は複製しません。

**複製する範囲は構文解析が決めます。** 記号の数え方では、
`#define BEGIN struct Foo {` のようにマクロが括弧を作る場合に切れ目を取り違えます。
定義ごとに展開したものが文・宣言として解析できなければ、次の切れ目で解析し直します。
どれも解析できなければ複製せず、1 つの構成の値で展開します。
マクロ自身が文を閉じる場合（`if (v > 0) BODY` の後ろに `#ifdef` や外側のブロックの `}` が続く）は、
その手前も切れ目の候補にします。

別のマクロの本体を通して使用している場合（`#define COLOR_TYPE CTYPE` を `COLOR_TYPE color = 1;` と使用する）も、
使用する位置で、本体が参照している `CTYPE` の定義ごとに複製します。本体は 8 段までたどります。

次の場合、マクロの複製では扱えず、そのシンボルは方法 B の対象になります。

| コードの形 | 方法 B になる理由 |
| --- | --- |
| 定義を書き分けた分岐にコードもあり、さらに `#undef` か `#include` もある | 並べた分岐の `#undef` は後ろの分岐のマクロ表を変える。`#include` の中身は並べるかを決める時点では解析していない |
| 定義が 17 通り以上になる（どの定義も当てはまらない構成の分を含む） | 同じ文が何本も並ぶ |
| `#elif` の条件をシンボルの条件として解析できない | その分岐の定義の条件が不明 |
| マクロを使用する文の中に `#if` がある | 複製すると指令を 2 度処理することになる |
| 1 つの文で、条件によって中身が変わるマクロを 4 つ以上使用する、または組み合わせが 17 通り以上になる | 同じ文が何本も並ぶ |

複製した文は同じ行に並びますが、どれがどの構成のものかは区別されています。
エディタのホバーは構成ごとの型と展開結果を並べて示し（`CTYPE` の上の場合は「`_A` のとき `float3`」「`!_A` のとき `float4`」）、
`--inspect` の HLSL タブは複製のそれぞれに `#if _A` / `#if !_A` を付けます。

### 3.4 文の途中で分かれる `#if`（条件の巻き上げ）

分岐の中身が文の途中で切れていて、両方を並べると文にならない領域も、3.3 と同じ考え方で扱います。
**`#if` の手前から文の終わりまでを、分岐ごとに複製して並べます。**

```hlsl
float m
#ifdef _A
    = 1
#else
    = 2
#endif
    ;
```

これは次の 2 文になります（それぞれに条件が付きます）。

```hlsl
float m = 1;   // _A
float m = 2;   // !_A
```

型名だけを分ける形（`#ifdef _A` / `float2` / `#else` / `float4` / `#endif` / `v = 0;`）や、
初期化の要素を条件に応じて追加する形（`float4 c = { 1, 2, 3` / `#ifdef _A` / `, 4` / `#endif` / `};`）も同じです。
後者は `_A` が存在しない構成で要素が 3 個しかないので、[CF0412](../rules/CF0412.md) が `!_A のとき` として報告します。
`#elif` の分岐は、それまでの分岐の否定と自分の条件を掛け合わせた条件で複製します。
`#else` が存在しなければ、どの分岐も有効にならない構成のために、分岐の中身を入れない文も作ります。

この形はバリアントを作りません。別々の `#if` が同時に有効なときだけ起きる誤りも、
型を求めるときに構成を仮定して調べます（[7. 名前と型](#7-名前と型)）。

次の場合は複製せず、方法 B になります。

| コードの形 | 方法 B になる理由 |
| --- | --- |
| 複製する単位に `{ }` のブロックが入る（仮引数を条件に応じて追加する関数、戻り値の型だけを分ける関数、`if` の頭だけを分ける） | 関数や `if` の本体まで複製すると、どの構成にもあるコードまで条件付きになり、同じ誤りが構成ごとに報告される |
| 分岐の中に、`#elif` / `#else` / `#endif` 以外の指令がある | 複製すると指令を何度も処理することになる |
| 分岐が 5 つ以上になる（`#else` が存在しないときの、どの分岐も有効にならない分を含む） | 同じ文が何本も並ぶ |
| 条件をシンボルの条件として解析できない、外側の `#if` を並べていない、分岐の中で構成によって定義が変わるマクロを使用している | 3.6 の表の同じ理由を参照 |

複製する文の中で、条件で中身が変わるマクロ（3.3）を使用していても、そのマクロは複製しません。
1 つの単位で複製するのは 1 回までなので、そのマクロのシンボルは方法 B になります。

### 3.5 `#include` の切り替え

`#include` を切り替えている領域も、両方のヘッダをそれぞれの条件のもとで取り込んで並べます。

ただし、ヘッダが定義したマクロをコードの中で使用していた場合は、その展開はどちらか 1 つの構成のものになります。
その時点でそのシンボルを並べる対象から外し、ブロックをプリプロセスし直します（方法 B）。
シェーダー内の `#ifdef` で定義したマクロは、3.3 の複製の対象になります。

次の例では `VALUE_TYPE` を `a.hlsl` / `b.hlsl` が定義しているため、方法 B になります。

```hlsl
#ifdef _A
#include "a.hlsl"       // #define VALUE_TYPE float3
#else
#include "b.hlsl"       // #define VALUE_TYPE float4
#endif

VALUE_TYPE v = Shade();
```

次の例では、ヘッダは関数だけを定義し、`VALUE_TYPE` は別の `#ifdef` で切り替えています。この形は方法 A で扱います。

```hlsl
#ifdef _A
#include "a.hlsl"
#else
#include "b.hlsl"
#endif

#ifdef _A
#define VALUE_TYPE float3
#else
#define VALUE_TYPE float4
#endif

VALUE_TYPE v = Shade();
```

取り込みとコードで使用するマクロの定義が同じ分岐にあると、取り込みの切り替えとしては並べられず、方法 B になります。

### 3.6 並べられない領域

並べられなかった理由は、`--inspect` の「シンボルの扱い」タブに、原因の `#if` の位置とともに出ます。

| `--inspect` に表示される理由 | 該当するコードの形 |
| --- | --- |
| 分岐の中身が文・宣言の単位で閉じていない | 3.4 の複製で扱えない形（仮引数を条件に応じて追加する、戻り値の型だけを分ける、`if` の頭だけを分ける） |
| 分岐の中で、コードで使用するマクロを定義している | 3.3 の表に示した形 |
| 分岐で取り込むファイルを切り替えている | 取り込みと、コードで使用するマクロの定義を同じ分岐に書く |
| `#endif` が存在しない | `#endif` の書き忘れ（[CF0002](../rules/CF0002.md) も出る） |
| 分岐の中で、構成によって定義が変わるマクロを使用している | `#ifdef _B` の中で、`_A` で中身が変わるマクロを使用する。`_A` の分岐を並べずに書き分けたマクロは、使用する側の条件に `_A` が現れるときだけ該当する |
| 条件式をシンボルの条件として解析できない | `#if _A == 1`、`#if defined(_A) + 1 > 1` |
| 外側の `#if` を並べていない | 並べられない `#if` の中に `#if` を書く |
| 並べなかった `#if` に続く `#elif` | 最初の分岐が並べられない `#if … #elif … #endif` |
| 並べた分岐で定義したマクロを、コードで使用している | 取り込んだヘッダが定義したマクロをコードで使用する（3.5） |

次の例では、左と右で解析方法が異なります。左は方法 B、右は方法 A です。
文の途中で分かれる形（`float m` / `#ifdef _A` / `= 1` / `#else` / `= 2` / `#endif` / `;`）は、3.4 の複製で方法 A になります。

```hlsl
// 仮引数の一部が条件付き                 // 関数全体が条件付き
float Helper(float a                      #ifdef _A
#ifdef _A                                 float Helper(float a, float b) { return a; }
    , float b                             #else
#endif                                    float Helper(float a) { return a; }
    ) { return a; }                       #endif
```

```hlsl
// _B の中で、_A で変わる V を使用する        // V の宣言が条件の外にある
#ifdef _B                                 float v = V;
    return V;                             #ifdef _B
#else                                         return v;
    return 0;                             #else
#endif                                        return 0;
                                          #endif
```

ほかに、指令がマクロの展開から出てきた場合と、既定の構成が並べなかった領域をバリアントで展開した場合にも理由が付きます。
これらも「シンボルの扱い」タブに表示されます。

## 4. 構文解析

パーサーは段階 3 のトークン列だけを受け取り、1 本の木を作ります。**条件のことは何も知りません。**
並べた分岐は、条件を外してそのまま続けて解析します。

方法 A で並べる領域を「各分岐が文・宣言として閉じている」ものに限るのはこのためです。
`float m` / `#ifdef _A` / `= 1` / `#else` / `= 2` / `#endif` / `;` を並べると、パーサーには
`float m = 1 = 2 ;` が届き、文になりません。
文ごと分けていれば `float m = 1 ; float m = 2 ;` になり、同じ名前の宣言が 2 つ並ぶだけで木は壊れません。
2 つが同時に存在しないことは、段階 6 の条件で分かります。
文の途中で分かれる領域は、段階 3 で分岐ごとに文を複製してから渡すので（3.4）、パーサーにはこの形で届きます。

## 5. 構成ごとの展開（方法 B）

段階 3 で並べられなかったシンボルについて、そのシンボルを有効にした構成で 3〜4 をやり直します。

### 5.1 対象になるシンボル

展開の対象になるのは、次をすべて満たすシンボルだけです。

- `#pragma` で宣言されている（宣言が存在しない分岐は決して有効にならないので、[CF0201](../rules/CF0201.md) の担当）
- 解析しているファイル自身の `#if` が見ている。
  ただし**取り込んだヘッダに書かれた `#if` も、条件によっては対象**です（5.2）
- マクロ展開の結果として現れた名前ではない
- 方法 A で並べられていない

### 5.2 作る構成

| 構成 | 内容 | `--inspect` の表示 |
| --- | --- | --- |
| シンボル 1 つ | 候補のシンボルを 1 つだけ有効にしたもの | `_A` |
| 同時に定義されていないと有効にならない組 | `#if defined(_A) && defined(_B)` の中や、`#ifdef _A` の中の `#ifdef _B` のように、1 つずつ有効にしただけでは有効にならない分岐のための組 | `_A+_B` |
| まとめた構成 | 互いに関係しないシンボル（別の関数で分かれているなど）を 1 回の展開で同時に有効にしたもの。1 つずつ展開したときと結果が変わらないことを確認して使用する | `{_A,_B}` |

**すべての組み合わせは作りません。** 総当たりだと構成の数が 2ⁿ になります。
**条件に書かれた組だけ**を作るので、増えるのは書いた数だけです。
入れ子は、外側の条件と掛け合わせた組になります。外側の分岐の解析を省略していても、内側の条件は解析します。

```hlsl
#pragma multi_compile _ _A
#pragma multi_compile _ _B

float F(float x)
{
#if defined(_A) && defined(_B)
    if (Missing() > 0)   // ← _A と _B を同時に有効にした構成で検査される
#else
    if (x > 0)
#endif
    {                    // ← if の頭だけを分けているので、方法 B へ回る (3.4)
        return 1;
    }
    return 0;
}
```

`_A` だけ、`_B` だけの構成ではこの分岐が有効にならないため、論理積を 1 つの構成として作ります。
`CF0310`（`'Missing' は _A && _B のとき宣言されていません`）が報告されます。

組を作るのは、その中のシンボルがすべて宣言されている場合だけです。
否定の項（`!_A`）は定義しないことで満たせるので、組には入れません。論理和（`||`）は、どれか 1 つの構成で十分です。
同じ `#pragma` 行に並べたシンボル（`#pragma multi_compile _ _X _Y` の `_X` と `_Y`）は同時に有効にならないので、その組は作りません。

`_` が存在しない `#pragma multi_compile MODE_A MODE_B` はどちらかが必ず有効なので、既定の構成で先頭の `MODE_A` を定義して解析します。
`#ifdef MODE_A ... #else` の `#else` は、`MODE_B` を有効にした構成で検査します。

**取り込んだヘッダに書かれた条件**は、次のものだけを 1 つずつの構成にします。

- そのヘッダ自身が宣言したシンボル（[ヘッダに置いた `#pragma`](#ヘッダに置いた-pragma)）
- このファイルが宣言したシンボルのうち、ヘッダの中で両方の分岐を並べられなかったもの。
  ヘッダの `#ifdef` もまず並べてみて、並べられなかったシンボルだけ構成を作ります

シェーダー自身が宣言したシンボルの、ヘッダに書かれた条件を**すべて**構成の候補にはしません。
URP のシェーダーは 40 を超えるシンボルを宣言し、その条件はほとんどがヘッダ側に書かれています。
すべてを候補にすると 1 ブロックあたり数十件になり、上限で落ちた分が `CF0102` として並びます。

### 5.3 上限と CF0102

バリアントの数には上限があります（既定 8、`--max-symbol-variants`）。

```bash
shaderlyn Assets/Shaders --unity-project . --max-symbol-variants 16
```

- **上限が適用されるのは方法 B の対象だけです。** 方法 A で並べられたシンボルは、いくつあっても上限を消費しません
- まとめた構成（`{_A,_B}`）は、まとめたシンボルの数にかかわらず 1 つ分です
- 上限に達して展開しなかったシンボルと組は [CF0102](../rules/CF0102.md) として報告されます。「調べていない経路が残っている」という意味で、シェーダーの誤りではありません
- `0` を指定すると方法 B を行いません。方法 A で扱えない `#ifdef` のシンボルはすべて `CF0102` になります。
  バリアントにしか存在しない宣言は参照できなくなるので、「宣言が見つからない」ことを根拠にするルールは、その名前については報告を見送ります
- 解析時間は展開する構成の数に比例して伸びます
- 上限の指定は解析キャッシュの鍵に含まれます。値を変えると、キャッシュは使用されずに解析し直されます

上限に達したときは、次の順に残します。落とすのは後ろからです。

1. まとめた構成（1 回で何個ものシンボルを調べるので先に割り当てる）
2. このファイルに書かれた条件が見ているシンボル（1 つずつの構成）
3. 条件に書かれた組（論理積・入れ子）
4. 取り込んだヘッダに書かれた条件から作った構成

まとめに入れないのは、`_` が存在しない行のシンボル、分岐の中でマクロを定義したり取り込みを切り替えたりするシンボル、
同じ関数・構造体などの中で変わるシンボルどうし、条件の組に一緒に書かれたシンボルどうしです。

落とした組は、組のまま `CF0102` として報告されます。

`CF0102` が出た場合、`--inspect` の「シンボルの扱い」タブで、上限に達したシンボルとその条件を確認できます。上限の変更方法は[CLI の使用方法](cli-usage.md#シンボルの展開数)を参照してください。方法 B になる条件は[解析方法が分かれる例](#解析方法が分かれる例)にまとめています。

### 5.4 条件に書かれていない組み合わせ

方法 B で作るのは「1 つずつの構成」と「条件に書かれた組」だけです。
**方法 B の領域どうしが、同時に有効なときだけ壊れるコードは調べません。**

```hlsl
#pragma multi_compile _ _A
#pragma multi_compile _ _B

#ifdef _A
float2 Get(float x)      // 戻り値の型だけを分けているので方法 B (3.4)
#else
float4 Get(float x)
#endif
{
    return x;
}

float F(float x)
{
#ifdef _B
    if (Get(x).z > 0)    // _A と _B が同時に有効なときだけ、float2 に z は存在しない
#else
    if (x > 0)           // if の頭だけを分けているので方法 B (3.4)
#endif
    {
        return 1;
    }
    return 0;
}
```

`_A` だけの構成でも `_B` だけの構成でも誤りは存在せず、「`_A` かつ `_B`」はどの条件にも書かれていないため、この組は構成として作られません。
**このことは報告されません。** `_A` も `_B` も展開しており、上限にも達していないためです。

**方法 A で扱う領域どうしの組み合わせは調べます。** 型を求めるときに構成を仮定するためです（段階 7）。
文の途中で分かれる形（3.4）もこれにあたり、`#ifdef _A` / `float2` / `#else` / `float4` / `#endif` / `v = 0;` と
`float r` / `#ifdef _B` / `= v.z` / … のように書いた場合は、`_A && _B` のときの `v.z` が [CF0312](../rules/CF0312.md) として報告されます。
方法 B の領域どうしでも、条件に `#if defined(_A) && defined(_B)` と書かれていたり、
`#ifdef _A` の中に `#ifdef _B` が入れ子になっていたりすれば、その組を構成として作って調べます（5.2）。

## 6. 条件の索引

段階 3 の範囲の表と、段階 5 のバリアントを使用して、木のノードごとに「どの条件のもとで存在するか」を求めます。
ルールは [`GetConditionMap()`](../custom-rules/api-reference.md#conditionmap-shaderlynsemanticsconditional) で参照します。

### 6.1 範囲からノードへ

方法 A で並べた範囲は、ソース上の位置に直し、その中に収まるノードに条件を付けます。
入れ子の条件は論理積で重なります。

3.3 で複製した文は、どの複製もソース上の同じ位置にあるため、位置では見分けられません。
複製ごとに別のトークンを持たせてあり、ノードの先頭と末尾のトークンがどの複製のものかで条件を付けます。

### 6.2 バリアントにしか存在しないコードも検査する

既定の構成の木とバリアントの木を突き合わせ、片方にしか存在しないノードに条件を付けます。
バリアントの木にしか存在しないノードは「既定の構成の木のどこに追加するか」と一緒に記録され、
ルールは追加したノードも走査します。方法 B で拾った分岐の中のコードも検査します。

```hlsl
#ifdef _A
    if (Missing() > 0)   // ← この行の中も検査される (_A のとき 'Missing' は宣言されていません)
#else
    if (x > 0)
#endif
    {
        return 1;
    }
```

そこで宣言された名前も、既定の構成から参照できます。

マクロの展開で生まれたコードも、**そのマクロをこのファイルが書いているなら**報告します。
位置は呼び出し位置ではなく<b>本体</b>を指します。そこが修正する場所であり、
同じマクロを何度使用しても報告は 1 か所にまとまります。

```hlsl
#ifdef _A
#define HELPER_DECL float Helper() { return Undefined(); }   // ← ここに報告する
#else
#define HELPER_DECL
#endif
HELPER_DECL
```

**Unity や外部パッケージのヘッダのマクロの中身は報告しません。** 利用者には修正できないためです。
利用者が書いて取り込んだヘッダ (共通の `.hlsl` など) のマクロは、このファイルのマクロと同じく本体の位置に報告します。
実引数として渡したトークンは呼び出し位置に書かれたものなので、そちらの位置で報告します。

### 6.3 突き合わせに失敗した場合（CF0103）

方法 B で展開しても、木の対応が取れないことがあります。
同じ場所が構成によって**別の種類の文**になる場合です。

```hlsl
#pragma multi_compile _ _MODE_A _MODE_B _MODE_C _MODE_D _MODE_E _MODE_F _MODE_G _MODE_H _MODE_I _MODE_J _MODE_K _MODE_L _MODE_M _MODE_N _MODE_O _MODE_P

#if defined(_MODE_A)
#define BODY { v = 1; }
#elif defined(_MODE_B)
#define BODY v = 2;
// … _MODE_C から _MODE_P まで、同じ形で v = 3; から v = 16; を定義する
#else
#define BODY v = 17;            // 定義が 17 通りあるので、3.3 の複製で補えず方法 B になる
#endif

if (v > 0)
    BODY
```

`if` の本体が、一方ではブロック、もう一方では式文になります。
この箇所は [CF0103](../rules/CF0103.md) として報告されます。

出現条件を根拠にするルール（[CF0311](../rules/CF0311.md) / [CF0313](../rules/CF0313.md) /
[CF0401](../rules/CF0401.md)）は、誤った指摘を避けるため、この箇所では何も報告しません。

**同じ場所が別の形になるだけの場合は、報告しません。** 両方を「その構成でだけ立つもの」として残すためです。
次の形は方法 B になりますが、`CF0103` にはならず、どちらの形も検査されます。

```hlsl
#define VALUE half(Missing())   // ← !SHADER_DEBUG のときとして検査される
#ifdef SHADER_DEBUG
#undef VALUE
#define VALUE 1
float _DebugScale;              // コードと #undef が同じ分岐にあるので、3.3 の複製で補えず方法 B になる
#endif
half4 frag() : SV_Target { half v = VALUE; return v; }
```

分けられるのは文と宣言で、しかもその単位自身のトークンが構成で変わっている場合です。
上の `if` の例では、変わっているのは本体の文の種類で、`if` 文自身のトークンは変わりません。
`if` 文ごと分けると、どの構成にもあるコード（本体）まで条件付きになってしまうため、そうはしません。

なお、`#if` が文の単位をまたいでいても、構成ごとの木が同じ形に収まるなら突き合わせは成功します。
次の形も `CF0103` になりません。

```hlsl
#ifdef _TOP
    if (a < b)
#else
    y = c - y;
    if (y < d)
#endif
    {
        // ここは既定の構成の木にあるので、中のコードは検査される
    }
```

## 7. 名前と型

名前の宣言が構成によって変わる場合は、構成を仮定して、その構成で参照できる宣言だけから型を決めます。
仮定するのは、その式に関わる宣言の条件に出てくるシンボルの組み合わせです。

[解析の流れ](#解析の流れ) の例では、`return d.x;` の `d` は `_A` を仮定すると `float3 d`、`!_A` を仮定すると `float4 d` だけを参照できるので、
それぞれ `float3` と `float4` になります。`d.x` はどちらでも `float` です。

方法 A で並べた領域どうしの場合は、別々の `#ifdef` の組み合わせもこの仮定で調べます（[5.4](#54-条件に書かれていない組み合わせ)）。

## 8. ルールとエディタ

- **条件を添えて報告します。** 1 つの構成でしか起きない誤りも修正すべき誤りなので報告し、メッセージに構成を添えます（`'Helper' は _A のとき宣言されていません。`）
- **条件が不明な箇所では報告しません。** `CF0103` の箇所がそれです
- **エディタのホバー**は、構成によって変わる型や、マクロの展開結果を構成ごとに並べます。
  `#define` の行の上では、その行の定義と、それが使用される条件を示します
- **`--inspect`** は、解析の中身を 1 つの HTML に書き出します

`--inspect` で条件付きコンパイルについて見られるものは次のとおりです。

| タブ | 内容 |
| --- | --- |
| HLSL | このファイルに書かれた宣言の木。条件付きのノードに `#if 条件` が付く。複製した文にも、それぞれの条件が付く |
| シンボルの扱い | 宣言したシンボルごとに、方法 A で並べたか、方法 B で展開したか（作った構成）、上限で展開しなかったか、条件に現れないか。方法 B になった理由と、原因の `#if` の位置 |

「シンボルの扱い」タブで理由の行を選ぶと、原因の `#if` がソースで示されます。
[3.6 並べられない領域](#36-並べられない領域)に、理由と該当するコードの形を示しています。

## 解析方法が分かれる例

| コードの形 | 段階 | 方法 | 上限を消費 | 中のコードをルールが検査 |
| --- | --- | --- | --- | --- |
| 文・宣言の単位で閉じている | [3.2](#32-両方の分岐を並べる方法-a) | A | しない | する |
| 複合条件（`&&` / `\|\|`）で閉じている | [3.2](#32-両方の分岐を並べる方法-a) | A | しない | する |
| `#define` を切り替えている（条件でしか使用しないマクロ） | [3.2](#32-両方の分岐を並べる方法-a) | A | しない | する |
| `#define` を切り替えている（コードで使用するマクロ。3.3 の形） | [3.3](#33-条件で中身が変わるマクロ条件の巻き上げ) | A | しない | する（利用者が書いたマクロなら中身も） |
| `#include` を切り替えている（ヘッダのマクロをコードで使用しない） | [3.5](#35-include-の切り替え) | A | しない | する |
| 値として比較する（`#if _A == 1`） | [3.1](#31-条件式を解析する) | B | する | する |
| 文の途中・型名だけ・初期化の要素で分かれる | [3.4](#34-文の途中で分かれる-if条件の巻き上げ) | A | しない | する |
| 仮引数・戻り値の型・`if` の頭だけで分かれる（関数や `if` の本体を含む） | [3.4](#34-文の途中で分かれる-if条件の巻き上げ) | B | する | する |
| 条件で中身が変わるマクロを、3.3 で補えない形で使用する | [3.3](#33-条件で中身が変わるマクロ条件の巻き上げ) | B | する | する |
| ヘッダが定義したマクロをコードで使用する | [3.5](#35-include-の切り替え) | B | する | する |
| 構成で中身が変わるマクロを、別のシンボルの `#ifdef` の中で使用する | [3.6](#36-並べられない領域) | B | する | する |
| 突き合わせに失敗した | [6.3](#63-突き合わせに失敗した場合cf0103) | B | する | 条件を根拠にするルールは報告しない（[CF0103](../rules/CF0103.md)） |
| 上限に達した | [5.3](#53-上限と-cf0102) | — | — | 既定の構成にある分だけ（[CF0102](../rules/CF0102.md)） |

表は、現在の解析処理がコードの形をどう扱うかをまとめたものです。個々の例と判定理由は[3.3](#33-条件で中身が変わるマクロ条件の巻き上げ)、[3.4](#34-文の途中で分かれる-if条件の巻き上げ)、[3.6](#36-並べられない領域)に示します。

## 既知の限界

実装上そうなっている点を、意図の有無にかかわらず並べます。どれも実際に解析させて確認しています。

| # | 段階 | 内容 |
| --- | --- | --- |
| 1 | 5 | **方法 B の領域どうしの、条件に書かれていない組み合わせは試さない。** 方法 B の `#ifdef _A` と `#ifdef _B` が同時に有効なときだけ壊れるコードは、どの構成でも検査されず、`CF0102` も出ない（[実例](#54-条件に書かれていない組み合わせ)）。方法 A で並べた領域どうしの組み合わせは型を求めて調べる。論理積と入れ子の条件は組として作る |
| 2 | 6 | **Unity や外部パッケージのヘッダのマクロの本体は報告しない。** このファイルと利用者のヘッダが書いたマクロの本体は、本体の位置に報告する |
| 3 | 5 | **シェーダー自身が宣言したシンボルについて、ヘッダに書かれた条件をすべて構成の候補にはしない。** まず両方の分岐を並べ、並べられなかったシンボルだけ構成を作る（[5.2](#52-作る構成)） |
| 4 | 8 | **「存在しないこと」を根拠にするルール（SL1001 / SL1004 / URP0001 / CF0301 / CF0310）は、Unity や外部パッケージのヘッダの無効な分岐に現れた名前を、解析されなかった場所にあるものとして扱う。** 解析しているファイルと利用者が書いたヘッダの分岐は位置で見分け、どの構成でも解析されなかった場所の名前だけを数える。Unity や外部パッケージのヘッダは見分けないので、その無効な分岐にある名前と同じ名前の誤りは見逃す |
| 5 | 3 | **`#if X == 2` のように 1 以外の値との比較を含む条件は成立しない。** Unity は有効なシンボルを 1 として定義するため、実機でも成立しない。宣言されたシンボルと定数だけでできた条件なら [CF0203](../rules/CF0203.md) として報告する。環境のマクロや別のマクロを含む条件は報告しない |
| 6 | 5 | **`dynamic_branch` のシンボルは、条件で参照されなければバリアントを作らない。** 実行時分岐 (`if (_A)`) として書かれた場合、その両側は元から解析されている |
| 7 | 5 | **上限に達したときに落ちるシンボルは名前順で決まる。** 重要度は見ない |
| 8 | 8 | **`CF0102` は、同じシンボルを見ている条件のうち最初の 1 か所にしか出ない。** 2 つ目以降の `#ifdef` の中も解析されていないが、そこには指摘が出ない |
| 9 | 5 | **`_` が存在しない `shader_feature` の行は、「どれも存在しない」構成もあるものとして扱う。** Unity 2019.4 の説明ではそうなっているが、Unity 6 の説明でははっきりしない。違っていれば、実在しない構成の中を検査して誤りを報告する |
| 10 | 3 | **条件で中身が変わるマクロの複製には上限と例外がある。** 定義が 17 通り以上になる場合、1 つの文で 4 つ以上のマクロを使用するか組み合わせが 17 通り以上になる場合、定義を書き分けた分岐にコードがあり `#undef` か `#include` もある場合は、そのシンボルは方法 B になる。Unity や外部パッケージのヘッダの定義も複製しない |

1 は報告もされない「調べていないのに報告しない」形で、「見送ったことは報告する」という原則から外れる唯一の項目です。

利用者が書いたヘッダについての残りの限界（ヘッダだけを開いたときの解析など）は
[設計判断「残っている課題」](../internals/design-decisions.md#残っている課題) にあります。

---

## 付録: 実装の詳細

ここから先は開発者向けです。穴の洗い出しのために、上の内容を実装の側から、同じ段階の番号で書き出しています。

コードへのリンクは、ファイルとメンバーの名前で示します。行番号はコードを変更するたびにずれるので載せていません。
リンク先のファイルでメンバーの名前を検索してください。

段階ごとの入口は次のとおりです。

| 段階 | 入口 |
| --- | --- |
| 1〜4 | [HlslSyntaxTree.Parse](../../src/Shaderlyn.Hlsl/HlslSyntaxTree.cs)（[ShaderPreprocessor.Preprocess](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessor.cs) → [HlslParser](../../src/Shaderlyn.Hlsl/Parsing/HlslParser.cs)）。字句解析はプリプロセッサがファイルを読み込むときに行う（[ShaderLexer](../../src/Shaderlyn.CFamily/Syntax/ShaderLexer.cs)） |
| 2〜5 の繰り返し | [ShaderCompilationBuilder.Build](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs) |
| 6 | [ConditionMapBuilder.Build](../../src/Shaderlyn.Semantics/Conditional/ConditionMapBuilder.cs)。ルールが `GetConditionMap()` を初めて呼んだときに作る |
| 7 | [ExpressionTypeBinder](../../src/Shaderlyn.Semantics/Programs/ExpressionTypeBinder.cs) |

### 付録 2: 環境ごとのシンボル宣言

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

### 付録 3: プリプロセス

#### 条件式の解析

[ShaderPreprocessorDirectives.cs](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) が条件式を `SymbolCondition` へ変換します。
入口は [TryReadDefinedCondition](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) で、
解析は、`||`、`&&`、単項演算子 (`!`)、基本条件の順に進みます。基本条件とは、`defined(X)`、宣言済みシンボルの判定、値を持つシンボルの比較など、`||` や `&&` でさらに分けられない単位です。

| 書き方 | コード |
| --- | --- |
| `#ifdef X` / `#ifndef X` | [EvaluateDefinedLine](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs) |
| `#if defined(X)` / `#if defined X` | [ReadDefinedAtom](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) |
| `#if X`（宣言されたシンボルのときだけ） | [ReadSymbolAtom](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) |
| `!`、`&&`、`\|\|`、括弧 | [ReadOrExpression](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs)、[ReadUnaryExpression](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) |
| `#if X == 1` など値として解く形 | 上記が `null` を返す。X が宣言されたシンボルの場合は [ReadSymbolAtom](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) が参照として記録する |

「宣言されたシンボル」の判定には `BothBranchSymbols`（次の節）を使用します。変換できない形は
[DeclineBothBranchSymbolsIn](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) を通り、
その構成での値を解いて片方の分岐だけを残します（理由は `UnreadableCondition`）。

参照の記録（`RecordConditionalIdentifier`、[定義](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs)）の呼び出しは 4 か所です。

| 呼び出し元 | 形 |
| --- | --- |
| [ReadSymbolAtom](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) | `#if` の条件式に単独の識別子として現れた名前（宣言されたシンボルでなくても記録する） |
| [ReadDefinedAtom](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs) | `defined(X)` を条件に変換するとき |
| [EvaluateDefinedLine](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs) | `#ifdef X` / `#ifndef X` |
| [ResolveDefinedOperators](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs) | `defined` を値として解くとき |

#### 方法 A の実装

並べる対象のシンボル（`BothBranchSymbols`）は、コードブロックごとに、そのブロックの `#pragma` から自動で拾います
（[ShaderCompilation.Build](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)、[CollectBlockSymbols](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。
CLI から対象を変える手段はありません（`--keep-both-branches` は廃止しました）。
`SemanticsOptions.BothBranchSymbols` は残っており、次の 2 か所が使用します。

| 利用箇所 | 用途 |
| --- | --- |
| 言語サーバー（[AnalysisSession.cs](../../src/Shaderlyn.LanguageServer/AnalysisSession.cs)） | エディタで「選んだ構成で表示」するとき、空にして構成を固定する |
| テスト | 方法 B の経路を確実に通す。[BothBranchConsistencyTests](../../tests/Shaderlyn.Tests/BothBranchConsistencyTests.cs) は既定と空の両方で解析し、指摘が同じことを確認する |

並べてよい形かは [ConditionalRegionScanner.cs](../../src/Shaderlyn.CFamily/Preprocessing/ConditionalRegionScanner.cs) が領域を先読みして判定します
（[Scan](../../src/Shaderlyn.CFamily/Preprocessing/ConditionalRegionScanner.cs)、
[ClassifyBranch](../../src/Shaderlyn.CFamily/Preprocessing/ConditionalRegionScanner.cs)、
判定の種類は [ConditionalRegionLayout](../../src/Shaderlyn.CFamily/Preprocessing/ConditionalRegionScanner.cs)）。

| 判定 | 条件 |
| --- | --- |
| `Mergeable` | 各分岐で括弧（`{} () []`）が釣り合い、最後のトークンが `;` か `}`。空の分岐も可 |
| `NotSelfContained` | 上を満たさない（文の途中、仮引数の並び、`,` で終わるなど）。複製する単位にブロックが入らなければ、分岐ごとに文を複製して並べる（次の節） |
| `DefinesMacros` | 領域の中に `#define` / `#undef` がある。定義した名前が条件の中でしか使用されていなければ並べる（[CanMerge](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs)）。領域の条件が、並べた分岐で定義した、構成によって定義が変わるマクロを見る場合も並べる（下の補足） |
| `SwitchesIncludes` | 領域の中に `#include` がある。領域の中の `#define` については `DefinesMacros` と同じ条件で並べる（`MergeSwitchedIncludes`）。領域の終わりは中身を調べずに求める（[FindRegionEnd](../../src/Shaderlyn.CFamily/Preprocessing/ConditionalRegionScanner.cs)）。求めずに返していたときは、領域の後ろの `#define` まで中身として解析し、並べられるものを並べていなかった |
| `Unterminated` | `#endif` が存在しない |

補足として、

- 内側の `#if` は同じ規則で先に判定し、`Mergeable` でなければ外側もその理由で返す
- 指令の行そのものは数えない（出力に含まれないため）
- 入れ子は「**外側も並べているとき**」にだけ並べる（[ChooseKeptCondition](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs)）
- バリアントは、既定の構成が並べた領域だけを並べる（`PreprocessorOptions.MergeOnlyRegions`）。並べてよいかはマクロの状態にも依存するので、構成ごとに判断が変わると、既定の木との違いが「そのシンボルで変わる部分」だけではなくなる。領域は指令の（ファイル, 位置）で持ち、取り込んだヘッダの領域も含める。取り込みの記録にも残すので、再利用したヘッダの分も欠けない
- バリアントは宣言したキーワード (`DeclaredSymbols`) を既定の構成と同じにして展開する。条件付きで覚えるマクロの条件 (`#if !defined(_B)` の中の `#define WNB`) はこれで書くので、空にするとバリアントだけが `#ifdef WNB` を並べず、関係がないキーワードの否定が条件に付く (HDRP の Lit.shader の `WRITE_NORMAL_BUFFER`)
- 並べなかった条件が、並べた分岐で定義したマクロを参照していたら、その分岐のシンボルは並べずに展開し直す (`NoteMergedMacroConditionUse`)。並べた `#define` はどの構成でも有効なので、その場の定義の有無で分岐を選ぶと、定義が存在しない構成でも定義のある側を解析する
- `#define` / `#undef` がある領域（`DefinesMacros`）は、コードで使用するマクロを書き分けていても、領域の条件が、並べた分岐で定義した、構成によって定義が変わるマクロを見るなら並べる（[ReadsConfigurationDependentMergedMacro](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs)）。並べなければ、条件を読んだ時点で、定義の条件のシンボルを並べ直す（上の `NoteMergedMacroConditionUse`）ので、並べても悪くならない。並べると、中の定義は並べた分岐の条件付きで記録され、使用する文を定義ごとに複製する。複製できない使用は、今までどおり並べ直す。URP の GBufferCommon.hlsl の `#if defined(GBUFFER_FEATURE_DEPTH)`（`_RENDER_PASS_ENABLED` から派生）の領域は、2 度定義する `GBUFFER_IDX_R_RENDERING_LAYERS` を同じ領域の `#define` の本体で使用するので並べず、`_RENDER_PASS_ENABLED` を並べ直していた
- 並べ直しで並べる対象から外したキーワードは、条件がヘッダにしか存在しなくても構成の候補に含める。並べる対象でないキーワードの条件は、並べられなかったとも記録されない
- 並べずに展開しているキーワードは、その構成では値が決まっている。条件付きで覚えたマクロの条件にそうしたキーワードが現れたら、その値で置き換えてから並べるかを決める（`SymbolCondition.Assume`）。置き換えずに並べると、そのキーワードのときだけの分岐の `#define` がこの構成に漏れる（HDRP の Lit.shader の `_HEIGHTMAP` → `_CONSERVATIVE_DEPTH_OFFSET` → `SV_POSITION_QUALIFIERS`）。条件の巻き上げも、その構成で経由しない定義は複製しない
- 並べた分岐で定義したマクロがコードとして展開されたら、そのシンボルを並べずにブロックを展開し直す（`PreprocessResult.MergedMacroConflicts`、[ParseWithoutMergedMacroConflicts](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。取り込んだヘッダが使用している場合も、取り込みの記録に残した名前から分かる
- 構成によって定義が変わるマクロを使用する領域でも、そのマクロを並べなかった領域の中だけで定義・削除していて、その領域の条件のシンボルが、使用する領域と囲む並べた領域の条件に現れなければ並べる（[IsDecidedByUnmergedRegions](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs)）。並べなかった領域は構成ごとにどれか 1 つの分岐を選ぶので、そのマクロは構成の中では 1 通りに決まる。並べた分岐の中の定義、本体が構成によって変わる名前を参照する定義（同じく並べなかった領域の中だけで定義したマクロは除く）が 1 つでもあれば、この扱いにしない。以前はこの場合も並べず、Unity の `unity_SHBr`（インスタンシングの領域で定義する）を使用する領域のシンボルを方法 B にしていた
- ヘッダの定義の記録（`_headerDefinitions`）の条件は、並べた分岐の条件だけで書く。並べなかった領域が選んだ定義は、記録の上では区別できない。そのため、マクロを定義・削除した位置を囲む並べなかった領域の条件のシンボルを、マクロごとに覚える（`_unmergedChoiceSymbols`、[NoteUnmergedChoice](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDefines.cs)）。そのシンボルが使用する位置の条件に現れれば、記録から「定義が 1 つに決まる」「どの構成でも同じ」と判断しない（[DependsOnUnmergedChoice](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDefines.cs)）。呼ぶ領域も、複製で補えるとはせずに並べない（[ChoiceOverlaps](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs)）。URP の GlobalIllumination.hlsl は、`DEBUG_DISPLAY` の中で取り込まれ、並べない `#elif defined(DYNAMICLIGHTMAP_ON)` などで `SAMPLE_GI` の引数の数を変える。記録には既定の分岐の 3 個の引数の定義しか残らないのに、Debugging3D.hlsl の `#elif defined(DYNAMICLIGHTMAP_ON)` で 4 個の引数で呼ぶ領域を並べていた。次のものは数えない
  - 巻き上げのために定義を記録する領域（`RecordsDefinitions`）と、解析しているファイルの定義。どちらも、並べなかった領域の条件まで含めて記録する
  - `#ifndef NAME` の中の `#define NAME`（既定の値を与える書き方）。選択は `NAME` が定義されているかだけで決まる
  - どの構成でも通らない分岐（インクルードガードで 2 度目の取り込みを飛ばした中など）の定義と、定義した位置の並べた分岐の条件で値が決まるシンボル
- 並べた分岐の中で使用したマクロの定義が、その分岐の条件の下で 1 つに決まり、マクロ表の定義と同じなら並べ直さない（[NoteMergedMacroUse](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDefines.cs)）。文を複製している最中の展開と同じ判断である。以前は URP の Lighting.hlsl の `#ifdef _ADDITIONAL_LIGHTS_VERTEX`（Core.hlsl が `_CLUSTER_LIGHT_LOOP` のときに `#undef` するので `!_CLUSTER_LIGHT_LOOP` も成り立つ）の中の `LIGHT_LOOP_BEGIN` で、RealtimeLights.hlsl を最初に取り込んだ `DEBUG_DISPLAY` を並べ直していた。並べ直すと既定の木に `DEBUG_DISPLAY` の中身が存在しなくなり、`DEBUG_DISPLAY` の構成も中の領域を並べられない（`MergeOnlyRegions`）

並べられなかった領域に現れたシンボルは `DeclinedBothBranchSymbols` に記録され、方法 B の候補になります
（[DeclineBothBranchSymbolsIn](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs)、
[CollectMergedSymbols](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。
1 つの領域でも並べられなければ、そのシンボルは他の領域で並べられていても候補に入ります。

#### 条件の巻き上げ

[ShaderPreprocessorHoisting.cs](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs) が行います。

- 定義は、解析を省略する分岐のものも条件付きで覚える（[RecordConditionalDefinition](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDefines.cs)）。`#undef` は、解析を省略する分岐のものも含めて、それまでの定義の条件を「元の条件 ∧ ¬（`#undef` の経路の条件）」に縮める（[ForgetConditionalDefinitions](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDefines.cs)）。条件を特定できないか「常に」の場合は記録を捨てる。縮めずに残すと、`#undef` してから再定義した中身を「`#undef` せずに再定義した」（CF0002）と誤って報告する
- 利用者が書いたヘッダの定義は、並べた分岐の条件（`CurrentCondition`）付きで覚える。ヘッダの条件は解析しているファイルのシンボルを経路の条件として扱わないので、経路の条件は使用できない。解析を省略した分岐の定義は覚えない。複製している最中の展開は、並べた分岐のマクロをコードで使用したこと（`MergedMacroConflicts`）に数えない（[NoteMergedMacroUse](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDefines.cs)）。利用者が書いたヘッダは取り込み結果を覚えず、再利用もしない（条件付きの定義が展開結果に入らないため、`IsUserHeaderInclude`）
- 複製するのは、条件付きの定義が 2 つ以上あり、中身が違い、条件が分かっていて、分岐の数（定義が存在しない分岐を含む）が 16 以下のマクロ（[GetHoistableDefinitions](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs)）
- 文に書かれた名前が、条件で中身が変わるマクロでなくても、その本体を 8 段までたどって条件で中身が変わるマクロをちょうど 1 つ参照していれば、そのマクロの定義ごとに複製する（[FindHoistableThroughMacros](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs)）。たどった結果はマクロの定義ごとに覚え、マクロ表か条件付きの定義が変わったら捨てる
- 1 つの文に条件で中身の変わるマクロが 2 つ以上あれば、定義の組み合わせごとに複製する（[CombineWithOtherMacros](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs)）。マクロは 3 つまで、組み合わせは 16 通りまで。超えるときは、きっかけのマクロだけを複製する。文の中のマクロの本体もたどって探す（[CollectHoistableMacros](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs)）。条件で中身の変わるマクロは、マクロ表の定義だけでなく、どの定義の本体もたどる。マクロ表の定義の本体だけをたどると、URP の `LIGHT_LOOP_BEGIN`（`_CLUSTER_LIGHT_LOOP` の側の本体だけが `CLUSTER_LIGHT_LOOP_SUBTRACTIVE_LIGHT_CHECK` を使用する）の複製の中の展開で並べ直していた
- 定義を書き分けた分岐にコードもある領域は、`#undef` / `#include` が存在しなければ並べる（[CanMergeWithHoisting](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs)）。マクロを使用する文は複製し、複製できない展開は `MergedMacroConflicts` で並べ直す
- 並べた分岐を入れ子の `#if` が区切ったときは、分岐全体の範囲も分岐の条件付きで記録する（[CloseBranchRange](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDirectives.cs)）。条件の付く範囲は入れ子の前・中・後に分かれ、ノードに条件を付けるのは 1 つの範囲の内側にあるときだけなので、本体に `#if` を持つ関数には条件が付かなかった（「常に」になり、分岐ごとの同じ名前の関数を CF0314 と報告していた）
- 文の切れ目の候補（[EnumerateUnitEnds](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs)）は、括弧の釣り合った `;` と `}` の後ろに加え、指令の手前と、外側のブロックを閉じる `}` の手前も含む。マクロ自身が文を閉じる形（`if (v > 0) BODY` の後ろに `#ifdef` が続く、`{ … BODY }`）では、展開前のトークンに `;` も `}` も存在しないためである
- 複製は、どれも同じ位置から作られる。位置から条件を取得すると `_A` の複製と `!_A` の複製が重なり、両方「常に」になる。そのため複製ごとにトークンを別のインスタンスにし（`ShaderSyntaxToken.Duplicate`）、範囲に印を付ける（`ConditionalTokenRange.IsHoisted`）
- `#define` しか存在しない領域（`#define` / `#undef` / `#if` / `#ifdef` / `#ifndef` / `#elif` / `#else` / `#endif` だけ、[FindHoistableDefinitions](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs)）を `RegionDefinesMacros` で並べなかった場合、そこで定義したマクロのコードでの展開がすべて巻き上げによる場合は、展開を終えた時点でそのシンボルを並べたものとして数え直す（[RestoreHoistedDeclines](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs)）。同じ領域の `#elif` のシンボル（`FollowsUnmergedBranch`）、`#if` の行で再解析して並べなかったシンボル、入れ子の `#if` のシンボル（`OuterNotMerged`、[FindEnclosingHoistableMacros](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs)）も、同じく数え直しの対象にする。その領域で求めた同時に有効にする組も、数え直さなかったときだけ記録する。巻き上げ以外の展開は [NoteUnhoistedExpansion](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorHoisting.cs) が数える（複製を諦めた箇所、複製しなかった位置での別のマクロの本体やヘッダの中での展開、同じ文で別のマクロを複製している最中の展開）
- 文の途中で分かれる `#if`（`NotSelfContained`）は、`#if` の手前の文の始まりから、`#endif` の後ろの文の切れ目までを、分岐ごとに複製する（[TryHoistRegion](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorRegionHoisting.cs)）。複製する単位に、初期化のもの（`=` `,` `{` の直後）でない `{` があれば複製しない。分岐の中に `#elif` / `#else` / `#endif` 以外の指令があるとき、`#elif` の条件を解析できないとき、分岐が 5 つ以上になるときも複製しない。並べるかの判断（`FindDeclineReason`）と同じく、外側の並べていない条件と、構成によって定義が変わるマクロの呼び出しも見る
- 文の切れ目の目印（`NoteUnitBoundary`）は、初期化の波括弧を切れ目にしない。切れ目にすると、波括弧の内側からしか複製できない
- 領域の終わりは、中身を調べ終える前に戻る経路（`#else` / `#elif` で閉じていないと分かった場合、入れ子が並べられない場合、`#include`）でも求める（[ConditionalRegionScanner.Scan](../../src/Shaderlyn.CFamily/Preprocessing/ConditionalRegionScanner.cs)）。複製は領域の後ろから文の切れ目を探す
- 複製した文の後は、目印を次の文の始まりに置き、括弧の深さを数え直す（`MoveUnitAnchorPastUnit`）

#### 並べなかった理由の記録

[BothBranchDecline](../../src/Shaderlyn.CFamily/Preprocessing/PreprocessorTypes.cs) に、シンボル・理由（`BothBranchDeclineReason`）・ファイル・指令の位置（`DirectiveSpan`）を残します（[AddDeclinedSymbol](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorDefines.cs)）。
挙動には使用せず、`--inspect` の「シンボルの扱い」タブと、Unity 同梱シェーダーでの計測（[UnityCorpusTests](../../tests/Shaderlyn.Tests/UnityCorpusTests.cs)）が参照します。

| 理由 | `--inspect` の表示 |
| --- | --- |
| `RegionNotSelfContained` | 分岐の中身が文・宣言の単位で閉じていない |
| `RegionDefinesMacros` | 分岐の中で、コードで使用するマクロを定義している (定義ごとの複製で補えなかった) |
| `RegionSwitchesIncludes` | 分岐で取り込むファイルを切り替えている |
| `RegionUnterminated` | #endif が存在しない |
| `CallsConfigurationDependentMacro` | 分岐の中で、構成によって定義が変わるマクロを使用している |
| `UnreadableCondition` | 条件式をシンボルの条件として解析できない (値として解いた) |
| `OuterNotMerged` | 外側の #if を並べていない |
| `FollowsUnmergedBranch` | 並べなかった #if に続く #elif |
| `NotInFile` | 指令がマクロの展開から出てきた |
| `OutsideDefaultMergedRegions` | 既定の構成が並べなかった領域 |
| （`MacroConflictSymbols`） | 並べた分岐で定義したマクロを、コードで使用している (取り込むファイルの切り替えなど) |

表示の対応は [AnalysisInspectorSymbols.cs](../../src/Shaderlyn.Cli/Inspection/AnalysisInspectorSymbols.cs) にあります。

#### 構成を決めるもの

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

### 付録 4: 構文解析

[HlslParser](../../src/Shaderlyn.Hlsl/Parsing/HlslParser.cs) は `PreprocessResult.Tokens` だけを受け取ります。条件の範囲の表は渡しません。
条件の巻き上げは、複製した断片が文として閉じているかを、同じパーサーの [IsCompleteUnits](../../src/Shaderlyn.Hlsl/Parsing/HlslParser.cs) に判断させます。
括弧の数と末尾の記号だけでは `float v = ;` を誤りとして検出できないためです。

### 付録 5: 構成ごとの展開

`SelectVariantSymbols`（[ShaderCompilationBuilder.cs](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）が構成の一覧を作ります。

**(a) シンボル 1 つの構成。** 次を**すべて**満たす名前を選びます。

- `#pragma` で宣言されている
- 方法 A で並べられていない
- マクロ展開の結果として現れた名前ではない
- **解析対象のファイル自身**に書かれた条件が参照している（取り込んだヘッダの条件は (c) で扱う）

**(b) 同時に定義されていないと有効にならない組の構成**（[SelectVariantCombinations](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。

- 組の元は、両方の分岐を並べなかった分岐ごとに、**外側の分岐の条件をすべて掛け合わせて**拾う（[RecordRequiredCombinations](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorConditionals.cs)、[EnumerateRequiredCombinations](../../src/Shaderlyn.Core/Syntax/SymbolCondition.cs)）。外側の解析を省略していても、入れ子の条件は解析する
- 条件の中でシンボルとして扱うのは、ブロックが宣言しているシンボルだけ（`PreprocessorOptions.DeclaredSymbols`）。並べる対象（`BothBranchSymbols`）とは別に渡すので、並べない設定で展開しても組は変わらない
- 組の中のシンボルは**すべて宣言されている**必要がある。方法 A で並べたシンボルが混ざってもよい（並べた `#ifdef _A` の中の、並べなかった `#ifdef _B` は、`_A` の構成でも `_B` の構成でも有効にならない）。すべて並べたシンボルなら既定の構成の木に載っているので作らない
- 同じ行どうしの組を作らないこと、方法 A で外側と合わせて成り立たない分岐を並べないことは、[SymbolConstraints](../../src/Shaderlyn.Core/Syntax/SymbolConstraints.cs)（`PreprocessorOptions.SymbolConstraints`）で判断する。ルールが条件を掛け合わせて「成り立つか」を見るときも `ConditionMap.IsPossible` を通す。全 Pass をまとめた索引では、どの Pass でも同じ行に並んでいる組だけを排他とする
- 報告やホバーに示す条件は、制約から決まる部分を省いて短くする（`ConditionMap.Simplify` → [SymbolConstraints.Reduce](../../src/Shaderlyn.Core/Syntax/SymbolConstraints.cs)）。同時に有効にならないシンボルがあればその否定を省き、`_` が存在しない `multi_compile` の行で 1 つを除いて否定していれば残りの 1 つと書く。`multi_compile _A _B` / `multi_compile _C _D` のもとの `(_A && !_C && _D) || (!_B && !_C && _D)` は `_A && _D` になる
- `_` が存在しない `multi_compile` の行は、既定の構成とどのバリアントも、その行のシンボルを 1 つも有効にしていなければ先頭を定義する（[ConfigurationMacros](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。先頭だけを有効にした構成は既定の構成と同じなので作らない。先頭が存在しないことを求める分岐には、同じ行の別のシンボルを有効にした構成を作る（[SymbolConstraints.EnumerateRequiredCombinations](../../src/Shaderlyn.Core/Syntax/SymbolConstraints.cs)）。`shader_feature` は対象にしない（[既知の限界](#既知の限界) 9、[ShaderSymbols.IsRequiredSet](../../src/Shaderlyn.Unity/ShaderSymbols.cs)）

**(c) ヘッダの条件の構成。** 取り込んだヘッダに書かれた条件は、次のものだけを 1 つずつの構成にします。

- そのヘッダ自身が宣言したシンボル（`IncludedDeclaredSymbols`）
- このファイルが宣言したシンボルのうち、ヘッダの中で両方の分岐を並べられなかったもの（`declinedInHeaders`）。
  並べられなかった側はどの木にも載らないので、そのシンボルを有効にした構成を作る

**並び順は (a)、(b)、(c) の順にします。** 上限に達したときは後ろから落とします。
(a) は名前順、(b) は中身を並べた文字列の順で、実行のたびに変わりません。

互いに関係しないキーワードは 1 回の展開にまとめます（`PackIndependentSymbols`）。違いがどのキーワードのものかは、重なる `#if` の連なり (`KeywordRegions`) で決め、決められなければ 1 つずつ展開し直します。まとめた構成は上限を 1 つ分だけ使用します。

上限は [SemanticsOptions.DefaultMaxSymbolVariants](../../src/Shaderlyn.Semantics/SemanticsOptions.cs)（既定 8）と
[CommandLineOptions.ReadMaxSymbolVariants](../../src/Shaderlyn.Cli/CommandLineOptions.cs) で決まり、キャッシュの鍵にも入ります（[AnalysisCacheKey.AppendOptions](../../src/Shaderlyn.Cli/Caching/AnalysisCacheKey.cs)）。
超過分は、1 つずつの構成は `UnexploredSymbols`、組の構成は `UnexploredSymbolCombinations` に入ります
（[ShaderCompilation.UnexploredSymbols](../../src/Shaderlyn.Semantics/ShaderCompilation.cs)、[UnexploredSymbolCombinations](../../src/Shaderlyn.Semantics/ShaderCompilation.cs)）。

バリアントは、既定の構成と同じシンボルを並べて展開し、有効にしたシンボル（と、それと同時には有効にならないシンボル）だけを固定します（[Expand](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。並べずに展開すると、既定の木で並べた別のシンボルの分岐までバリアントから消え、突き合わせがその分岐に無関係なシンボルの否定を付けます。

### 付録 6: 条件の索引

[ConditionalMerge.Merge](../../src/Shaderlyn.Semantics/Conditional/ConditionalMerge.cs) が既定の構成の木とバリアントの木を比較し、
[ConditionMapBuilder.Build](../../src/Shaderlyn.Semantics/Conditional/ConditionMapBuilder.cs) が結果を索引にまとめます。

| 結果 | 内容 | コード |
| --- | --- | --- |
| `ConditionalNodes` | ノードとその出現条件 | [ConditionalNode](../../src/Shaderlyn.Semantics/Conditional/ConditionalMerge.cs) |
| `NodeInsertions` | バリアントの木にしか存在しないノードと、既定の木での挿入先（親） | [NodeInsertion](../../src/Shaderlyn.Semantics/Conditional/ConditionalMerge.cs) |
| `UnmergedLocations` | 対応が取れなかった箇所。[CF0103](../rules/CF0103.md) として報告 | [ConditionMap.UnmergedLocations](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs) |

条件の索引は、バリアントが並べた範囲も集めます (`CollectEmittedRegions`)。バリアントにしか存在しないノードが、その木で並べた分岐の中にあることがあります。

巻き上げで複製した文については、

- 範囲を位置に変換せず、トークンから条件を検索する。ノードの先頭と末尾のトークンが同じ複製のものの場合は、その複製の条件が付く（`ConditionMap.GetHoistedCondition`）
- 突き合わせの結果は、一方の木では複製してあり、もう一方の木では同じ位置に複製していない文があるところでだけ使用しない（[FindAmbiguousCopies](../../src/Shaderlyn.Semantics/Conditional/ConditionMapBuilder.cs)）。そこでは 1 つの文がどの複製と対応するかが位置から決まらず、取り違えると `multi_compile _A _B` で `float4 d` に `!_B` が付いていた。それ以外の位置では使用する。捨てると、`#ifdef _B` の中で複製した文から `_B` の条件が消え、[CF0314](../rules/CF0314.md) を誤って報告していた

#### 出現条件（`SymbolCondition`）

[SymbolCondition](../../src/Shaderlyn.Core/Syntax/SymbolCondition.cs) はシンボルの真偽の論理積の論理和（積和形）です。
特別な値に `Always`（既定値）、`Never`、`Unknown`（表しきれなかった）があり、`And` / `Or` / `Negate` で組み立てます。
`IEquatable<SymbolCondition>` を実装しているので、辞書のキーにできます。

[ConditionMap.GetCondition](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs) は次の順で組み立てます。

1. 突き合わせできなかった領域の中の場合は `Unknown` を返す（「不明」を「常に」にしない）
2. バリアントとの突き合わせから出た条件を、**親を辿りながら**論理積で重ねる
3. 方法 A で並べた領域の条件を論理積で重ねる
4. 条件の巻き上げで複製した文の中の場合は、その複製の条件を論理積で重ねる

`IsAlwaysPresent`（[IsAlwaysPresent](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs)）は `GetCondition(node).IsAlways` です。

### 付録 7: 名前と型

構成を仮定するのは [ExpressionTypeBinder.EnumerateAssumptions](../../src/Shaderlyn.Semantics/Programs/ExpressionTypeBinder.cs) で、
仮定ごとの型は [GetEvaluatorFor](../../src/Shaderlyn.Semantics/Programs/ExpressionTypeBinder.cs) が返す評価器で求めます。
同じ名前の**関数**を条件ごとに違う型で返す場合も同じように扱います。引数の個数で絞っても型が割れる名前を先に集めておき（`VaryingFunctions`）、仮定ごとに参照できる宣言だけへ絞ります。

### 付録 8: ルールとエディタ

#### ルールから参照できるもの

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

#### シンボルに関わるルール

| ID | 判定の仕方 | コード |
| --- | --- | --- |
| [CF0201](../rules/CF0201.md) | `ConditionalIdentifiers` のうち、宣言に存在せず、下線+大文字の命名に合い、マクロでもなく、このファイルに書かれたもの。取り込まれる前提の断片 (`.hlsl` など) では報告しない | [ShaderSymbolAnalyzer.ReportUndeclared](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs)、[IsMaterialSymbol](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs) |
| [CF0202](../rules/CF0202.md) | 宣言のうち、条件でも実行時の参照でも現れないもの。宣言がこのファイルにある場合だけ | [ReportUnused](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs) |
| [CF0203](../rules/CF0203.md) | `#if` / `#elif` の条件のうち、宣言されたシンボルと定数だけでできていて、宣言の制約で成り立つシンボルの組のどれでも偽になるもの。このファイルに書かれた条件だけ。判定はプリプロセッサが行い（[NoteIfNeverTrue](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessorNeverTrue.cs)）、その分岐のためのバリアントは作らない | [ReportNeverTrue](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs) |
| [CF0102](../rules/CF0102.md) | `UnexploredSymbols` のシンボルごとに 1 件。位置はそのシンボルを参照する最初の条件（このファイルに書かれたもの）。見つからない場合はファイルの先頭。`UnexploredSymbolCombinations` の組ごとにも 1 件。位置はその組でしか経由しない分岐を始めた指令 | [UnexploredSymbolAnalyzer.cs](../../src/Shaderlyn.Rules/Semantics/UnexploredSymbolAnalyzer.cs) |
| [CF0314](../rules/CF0314.md) | 2 つの宣言の出現条件を掛け合わせて成り立つとき。ただし、その条件を満たすバリアントを展開していれば、その木に両方があるときだけ | [RedeclarationAnalyzer.Collides](../../src/Shaderlyn.Rules/Hlsl/RedeclarationAnalyzer.cs) |
| [CF0103](../rules/CF0103.md) | `UnmergedLocations` の各位置 | [UnresolvedConditionAnalyzer.Analyze](../../src/Shaderlyn.Rules/Semantics/UnresolvedConditionAnalyzer.cs) |
| [CF0412](../rules/CF0412.md) | 代入先のメンバーと書いた要素の出現条件に現れるシンボル（12 個まで）の組を仮定し、その構成にあるものだけを数えて比較する。宣言が存在しない構成と、その木が表さない構成（`GetTreeConfiguration`）は仮定しない | [ValueConversionAnalyzer.CheckInitializerList](../../src/Shaderlyn.Rules/Hlsl/ValueConversionAnalyzer.cs) |
| CF0311 ほか | 条件が `Unknown` の箇所では報告しない | [CallSignatureAnalyzer.AnalyzeCall](../../src/Shaderlyn.Rules/Hlsl/CallSignatureAnalyzer.cs) |

#### エディタ（VS Code 拡張）

エディタでは、構成を選んで表示できます。

| 項目 | 内容 | コード |
| --- | --- | --- |
| `shaderlyn/conditionSymbols` | 切り替え候補になる名前の一覧を返す。`declared` はその名前が構成の軸として宣言されたシンボルか (Unity は `#pragma`、ほかの環境は設定ファイルの `symbols:`。v0.1 の `declaredByPragma` も同じ値で返す)。値を持つシンボルは値ごとの名前 (`QUALITY==2`) で並び、`variable` と `value` が付く。同時には有効にならない組は、各シンボルの `groups` (属するすべての組の番号) と、結果の `groups` (組ごとの `requiresOne`) で表す。`group` / `requiresOne` は最初の組だけを表す (古い拡張のため) | [OnConditionSymbolsAsync](../../src/Shaderlyn.LanguageServer/ShaderLanguageServer.cs)、[ConditionSymbol](../../src/Shaderlyn.LanguageServer/ConditionSymbols.cs) |
| `shaderlyn/setDefinedSymbols` | 選んだ名前を定義済みとして解析し直す | [OnSetDefinedSymbolsAsync](../../src/Shaderlyn.LanguageServer/ShaderLanguageServer.cs) |
| `shaderlyn/inactiveRegions` | 無効な領域の通知 | [PublishInactiveRegionsAsync](../../src/Shaderlyn.LanguageServer/ShaderLanguageServer.cs) |
| ホバー | 同じ位置の複製を構成ごとに並べる（[HoverBuilder](../../src/Shaderlyn.LanguageServer/HoverBuilder.cs)）。マクロの上では呼び出し位置の展開結果を構成ごとに、`#define` の行ではその行の定義と条件を示す（[HoverMacros](../../src/Shaderlyn.LanguageServer/HoverMacros.cs)、`PreprocessResult.WrittenDefinitions`） | |

#### `--inspect`

| タブ | 書き出す処理 |
| --- | --- |
| HLSL | [AnalysisInspector.WritePrograms](../../src/Shaderlyn.Cli/Inspection/AnalysisInspector.cs)。ノードごとに `GetCondition` を取得し、親と異なる場合は出力する |
| シンボルの扱い | [AnalysisInspector.WriteSymbolStates](../../src/Shaderlyn.Cli/Inspection/AnalysisInspectorSymbols.cs)。扱いは、展開した構成 → 上限で展開しなかった → 既定の構成で有効 → 並べなかったが構成は作っていない → 方法 A → 条件に現れない、の順に決める |

### 検証

| テスト | 比較する対象 | コード |
| --- | --- | --- |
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

- [CLI の使用方法](cli-usage.md#シンボルの展開数) — `--max-symbol-variants`
- [CF0102](../rules/CF0102.md) — 調べていないシンボルの経路がある
- [CF0103](../rules/CF0103.md) — 条件を追えなかった箇所がある
- [ルール API リファレンス](../custom-rules/api-reference.md) — `GetConditionMap()` と `SymbolCondition`
- [解析の流れ](../internals/architecture.md) — 開発者向け。ShaderLab を含めた解析全体の中での位置づけ
- [設計判断「条件付きコンパイル」](../internals/design-decisions.md#条件付きコンパイル) — 判断の理由と採らなかった案
