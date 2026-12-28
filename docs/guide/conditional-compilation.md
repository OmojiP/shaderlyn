# 条件付きコンパイルの解析

`#ifdef` や `#if` で切り替わるコードを、shaderlyn がどのように解析するかを、入力から順に説明します。各段階での扱いや、解析できない箇所があるときの報告も取り上げます。まず概要を知りたい場合は「分岐の解析方法」と「解析の流れ」を、実装の詳細を知りたい場合は末尾の「付録」を参照してください。

`#pragma` で宣言されたシンボルが関わる分岐は、両側を検査します。すべての構成を 1 本の構文木に残し、1 度の解析で調べます。1 つの文の中で分かれる構成が多すぎる場合だけ、対象の構成を変えて別に解析します。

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

条件付きのコードは、方法 A で解析します。1 つの文や宣言の中で分かれる構成が上限を超えた場合だけ、方法 B で補います（[3.6](#36-1-本の木に残せない形)）。

| 方法 | やること | 段階 |
| --- | --- | --- |
| 方法 A（両方の分岐を並べる） | どの分岐のトークンも並べ、1 回の構文解析で 1 本の木にする。文の途中で分かれる場合は、その文を構成ごとに複製して並べる。ノードごとに「どの条件のもとで存在するか」を付ける | [3](#3-プリプロセス)・[4](#4-構文解析)・[6](#6-条件の索引) |
| 方法 B（構成ごとに解析する） | そのシンボルを有効にした構成を別に展開して構文解析し、既定の構成の木と突き合わせる | [5](#5-構成ごとの展開方法-b)・[6](#6-条件の索引) |

方法 B で作る構成を、このページではバリアントと呼びます。
バリアントは 1 つ作るごとに解析の時間が伸び、上限（既定 8）に届くと残りは調べずに [CF0102](../rules/CF0102.md) になります。
どちらの方法を使用するかは、プリプロセス時に判定します。

## 解析の流れ

コードブロック（`HLSLPROGRAM` や `.compute` のカーネル）ごとに、次の順で処理します。

| 段階 | 入力 → 出力 | 条件の扱い |
| --- | --- | --- |
| [1. 字句解析](#1-字句解析) | テキスト → トークン列 | この段階では条件として扱わない |
| [2. シンボルの宣言を解析する](#2-シンボルの宣言を解析する) | `#pragma` のトークン → シンボルと、その間の制約 | どの名前がシンボルかが決まる |
| [3. プリプロセス](#3-プリプロセス) | トークン列 → 指令が存在しないトークン列と、条件の範囲の表 | どの構成の分岐も並べる（方法 A）。条件は範囲の表に残る |
| [4. 構文解析](#4-構文解析) | トークン列 → 構文木 1 本 | パーサーは条件を扱わない |
| [5. 構成ごとの展開](#5-構成ごとの展開方法-b) | 1 本の木に残せなかったシンボル → バリアントごとに 3〜4 をやり直す | どの構成を作るか、上限に届いたかを決める。通常は作らない |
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
| 5 | バリアントは作らない（すべての構成が木にある） |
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
- `_` が存在しない `#pragma multi_compile MODE_A MODE_B` がヘッダにあれば、
  既定の構成でも `MODE_A` を定義します。拾わないと、どちらも無効という実在しない構成を解析することになります

## 3. プリプロセス

`#include` を取り込み、マクロを展開し、`#if` を評価して、構文解析に渡すトークン列を作ります。
**宣言したシンボルのどの構成のトークンも、1 つのトークン列に入れます。**
取り込んだヘッダがシンボルを宣言していた場合（[ヘッダに置いた `#pragma`](#ヘッダに置いた-pragma)）は、そのシンボルを追加してやり直します。

処理は 2 段階です。

1. **指令とマクロを、条件付きで処理する。** ファイルを先頭から 1 度だけ読み、どの構成で何が出力されるかを正確に求めます。
   マクロの定義も条件付きで記録し、使用した位置の構成で有効な定義を使用します（3.1〜3.3、3.5）
2. **文や宣言の途中で分かれるところを、構成ごとの文に複製する。** 1 の結果は、文の途中で分かれていることがあります。
   パーサーが 1 本の木を作れるように、その文だけを構成の数だけ並べます（3.4）

この段階の出力は 3 つです。

| 出力 | 内容 |
| --- | --- |
| トークン列 | 指令を取り除き、どの構成の分岐も含めたもの |
| 条件の範囲の表 | 「何番目から何番目のトークンは、どの条件のものか」。段階 6 でノードに対応させる |
| マクロ表 | **既定の構成で最後に有効だった定義だけ**（補完とホバーに使用する）。既定の構成とは、宣言したシンボルが無効で、`_` が存在しない行は先頭が有効な構成 |

### 3.1 条件式を解析する

条件式は、「どのシンボルが有効なときに成り立つか」として解析します。

| 書き方 | 扱い |
| --- | --- |
| `#ifdef X` / `#ifndef X`、`#if defined(X)` / `#if defined X` | X が定義されている構成を、マクロの定義の記録から求める。X は宣言されたシンボルでも、`#ifdef` の中で定義したマクロでもよい |
| `#if X`、`#if X == 1`、`#if X > 0`、`#if defined(_A) + defined(_B) == 1` | 構成ごとに式の値を求める。宣言されたシンボルは、有効な構成では 1、無効な構成では 0 になる |
| `!`、`&&`、`\|\|`、括弧 | 条件どうしを組み合わせる |
| `#if X == 2`、`#if defined(_X) && defined(_Y)`（同じ行） | どの構成でも成り立たない。[CF0203](../rules/CF0203.md) を報告し、中は解析しない |
| `#if UNITY_VERSION >= 600000` | 宣言されたシンボルではないので、1 通りの値で解く |

`#ifdef _A`、`#if _A`、`#if _A == 1` は同じ条件になります。Unity は有効なシンボルを値 1 のマクロとして定義するためです。

```hlsl
#ifdef _A
#define QUALITY 2
#else
#define QUALITY 0
#endif

#if QUALITY > 1      // _A のとき成り立つ
```

**どの構成でも成り立たない条件は [CF0203](../rules/CF0203.md)（情報）として報告します。**
宣言されたシンボルと定数だけでできた条件について、シンボルの有効・無効の組をすべて試し、どれでも偽なら成り立たないと判断します。
同じ `#pragma` 行のシンボルを両方求める組や、`_` が存在しない `multi_compile` の行をすべて否定する組は、実在しないので試しません。
`SHADER_API_*` のような環境のマクロを含む条件は、別のプラットフォームで成り立つことがあるので判断しません。

`SHADER_API_*` や `UNITY_VERSION` のような環境のマクロは、1 通りの値を仮に選んで解きます（`--define` で変えられます）。

**Unity の `SHADER_STAGE_VERTEX` や `SHADER_STAGE_FRAGMENT` は、宣言されたシンボルと同じように両方の分岐を検査します。**
Unity はコードブロックをステージごとにコンパイルし、そのステージのマクロだけを定義するためです。

- ステージは `#pragma vertex` / `fragment` / `geometry` / `hull` / `domain` / `raytracing` から決めます（`#pragma surface` は頂点とフラグメント、`#pragma raytracing` は `SHADER_STAGE_RAY_TRACING`）。どれか 1 つが必ず有効になります
- ステージが 1 つだけのコードブロックでは、そのステージのマクロを常に定義します
- `multi_compile_fragment` や `shader_feature_local_raytracing` のようにステージを限る宣言のシンボルは、ほかのステージでは有効にしません
- エントリポイントの検査（[HL0356](../rules/HL0356.md)・[CF0302](../rules/CF0302.md)）は、そのステージの構成に存在するコードだけを見ます
- コンピュートシェーダーのカーネルでは、これまでどおり `SHADER_STAGE_COMPUTE` を定義します

**Unity の色空間・XR・グラフィックス API のマクロも、両方の分岐を検査します。**
どれもプロジェクトの設定で決まり、同じシェーダーがどの設定のプロジェクトでも使用されうるためです。

- `UNITY_COLORSPACE_GAMMA` は、色空間がガンマのときに定義されます。エントリポイントを指定したコード（コンピュートシェーダーとレイトレーシングを含む）で、定義された構成と定義されない構成の両方を解析します
- `STEREO_INSTANCING_ON`（シングルパスインスタンシング）と `STEREO_MULTIVIEW_ON`（マルチビュー）は、XR で有効になるキーワードです。頂点とフラグメントのコードで、どちらかを有効にした構成と、どちらも無効な構成を解析します。2 つが同時に有効になる構成は解析しません
- インスタンシングは Windows・macOS・Android の DX11・DX12・Vulkan・Metal の構成でだけ、マルチビューは Windows と Android の OpenGL 系と Vulkan の構成でだけ有効にします。対応する構成が存在しなければ、定義しません
- `SHADER_API_*` は、プロジェクトのグラフィックス API（[設定](configuration.md#unity) の `graphics-apis`）が 2 つ以上ある場合に、エントリポイントを指定したコードで、API ごとの構成を解析します。どれか 1 つが必ず有効になります。DX11 と DX12 はどちらも `SHADER_API_D3D11` です。
  API が 1 つの場合は、その API のマクロを定義します
- `SHADER_API_DX12` は、Unity 6.6 の DX12 の構成で定義します。`SHADER_API_DX11` は、Unity 6.6 の DX11 の構成で定義します。DX11 と DX12 の両方がある場合は、定義された構成と定義されない構成の両方を解析し、DX11 と DX12 の構成を見分けます。バージョンが不明な場合も両方を解析します
- 解析するプラットフォーム（[設定](configuration.md#unity) の `platforms`）に同じ API が 2 つ以上ある場合（Windows と Android の Vulkan など）は、`UNITY_PLATFORM_*` もプラットフォームごとの構成を解析します。
  `SHADER_API_MOBILE` やライトマップの符号化など、プラットフォーム・API・設定で決まるほかのマクロは、そのプラットフォームと API の構成で定義します（[プラットフォームと設定のマクロ](environments/unity.md#プラットフォームと設定のマクロ)）。
  tier によって変わるマクロ（モバイルの `UNITY_PBS_USE_BRDF2`・`UNITY_PBS_USE_BRDF3` など）は、定義された構成と定義されない構成の両方を解析します
- `#pragma only_renderers` / `exclude_renderers` で外した API の構成は解析しません。取り込んだファイルの中の指定も含みます (2022.3 は `#include`、2023.2 以降は `#include_with_pragmas` で取り込んだファイル)。API の構成のコードは、その API のコンパイラで検査します（[シェーダーのコンパイラ](environments/unity.md#シェーダーのコンパイラ)）
- `UNITY_COMPILER_DXC` は、DXC でコンパイルされる構成で定義します（[シェーダーのコンパイラ](environments/unity.md#シェーダーのコンパイラ)）。
  同じ構成が DXC と FXC の両方でコンパイルされる場合（バージョンが不明で、バージョンによってコンパイラが変わる場合など）は、定義された構成と定義されない構成の両方を解析します。
  `UNITY_COMPILER_HLSL` は定義しません（HLSLPROGRAM では Unity が定義しません。CGPROGRAM では `HLSLSupport.cginc` が定義します）
- `SHADER_TARGET` は、`#pragma target`・`#pragma require`・ステージの指定が要求する機能で決まります（Unity 2022.3・6.3・6.6 で確認）
  - `#pragma target` の `2.0` は 20、`3.0` は 30、`3.5`・`4.0` は 35、`4.5`・`4.6`・`5.0` は 45 です。指定が存在しない場合と、ほかの値（`4.1`・`6.0` など）では 25 です
  - `#pragma require compute` では 45 以上、`#pragma geometry` では 40 以上、`#pragma hull`・`domain` では 46 以上（`#pragma target` が `4.5`・`5.0` の場合は 50）になります
  - コンピュートシェーダーでは定義しません。include ファイルを単体で解析する場合は 45 として扱います
- `SHADER_REQUIRE_*`（`SHADER_REQUIRE_COMPUTE` など）は、要求している機能ごとに定義します。コンピュートシェーダーでは定義しません
- `SHADER_AVAILABLE_*` は、要求している機能と、その API が対応する機能ごとに定義します。`SHADER_AVAILABLE_COMPUTE`・`SHADER_AVAILABLE_RANDOMWRITE`・`SHADER_AVAILABLE_MSAATEX` は、`#pragma target` が 4.5 以上の構成（`4.6` は `SHADER_AVAILABLE_MSAATEX` だけ）と、Vulkan・Metal・Unity 6.6 以降の DX12 の構成で定義します
- キーワードを指定した `#pragma target 4.5 キーワード` と `#pragma require 機能 : キーワード` は、そのキーワードが有効な構成でだけ、これらのマクロに反映します
- 同じ名前を `multi_compile` などで宣言している場合は、その宣言に従います

### 3.2 両方の分岐を並べる（方法 A）

分岐の中身が文や宣言の単位で閉じていれば、どの分岐もそのまま並べ、分岐ごとに条件を付けます。

```hlsl
#ifdef _A
    return Helper();     // ← この中のコードも、ルールがそのまま検査する
#else
    return 0;
#endif
```

複合条件も同じです。条件は「`_A` かつ `_B`」という形のまま保持されるので、組み合わせを試す必要がありません。

```hlsl
#if defined(_A) && defined(_B)
    return Helper();     // ← 中のコードは検査される
#endif
```

どの構成でも有効にならない分岐は並べません。同じ `#pragma` 行のシンボル（同時に有効にならないもの）を、外側と内側で求める入れ子が、その例です。

この方法で済んだコードは、バリアントを作りません。`--max-symbol-variants 0` を指定しても
挙動は変わらず、`CF0102` も出ません。

### 3.3 条件で中身が変わるマクロ

マクロの定義は、条件ごとに記録します。`#undef` も、それが有効な構成でだけ定義を取り除きます。
コードでマクロを使用した位置の構成で定義が 1 つに決まる場合は、その定義で展開します。

```hlsl
#ifdef _A
#define SCALE 2
#else
#define SCALE 1
#endif

#ifdef _A
    v *= SCALE;      // _A の中なので、2 に展開する
#endif
```

定義が 1 つに決まらない場合は、**定義ごとに展開し、そのマクロを使用する文を構成ごとに並べます**。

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

定義の書き方と使用方法による制限はありません。次の形も同じように扱います。

- 関数形式マクロ。引数の中や、別のマクロの本体を通して使用したもの
- `#elif`・入れ子の `#if`・別々の `#ifdef` での書き分け、`#undef` してからの再定義
- 定義を書き分けた分岐に、関数や変数の宣言、`#include` もある形
- 取り込んだヘッダで定義したマクロ（Unity や外部パッケージのヘッダも含む）
- 1 つの文で、条件によって中身が変わるマクロをいくつも使用する形。定義の組み合わせのうち、実在する構成の分だけ並べる

**構成によって整数の値だけが変わるマクロは、複製しません。** 1 つのリテラルとして残し、値が関わる検査（[CF0405](../rules/CF0405.md) など）は構成ごとの値で判定します。
型の引数や配列の長さのように、値によって型が変わる位置で使用したものは複製します。この扱いは HLSL だけです。

複製した文は同じ行に並びますが、どれがどの構成のものかは区別されています。
エディタのホバーは構成ごとの型と展開結果を並べて示し（`CTYPE` の上の場合は「`_A` のとき `float3`」「`!_A` のとき `float4`」）、
`--inspect` の HLSL タブは複製のそれぞれに `#if _A` / `#if !_A` を付けます。

### 3.4 文の途中で分かれる `#if`

分岐の中身が文の途中で切れている場合も、**その文や宣言を構成ごとに複製して並べます**。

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

複製するのは、どの構成でも文や宣言の境目になる位置までの、最小の範囲です。
`if` の頭だけを分ける形では `if` 文の全体を、仮引数や戻り値の型を分ける形では関数の全体を複製します。

```hlsl
#ifdef _A
    if (x > 1)
#else
    if (x > 0)
#endif
    {
        v = 2;       // どちらの複製にも入る
    }
```

本体のように、どの複製にも入るコードの誤りは、条件を付けずに 1 件だけ報告します。

分岐がどれもコンマで区切った初期化の要素の場合（`float4 c = { 1, 2, 3` / `#ifdef _A` / `, 4` / `#endif` / `};`）は、複製せずに並べ、要素の数を構成ごとに数えます。
この例は `_A` が存在しない構成で要素が 3 個しかないので、[CF0412](../rules/CF0412.md) が `!_A のとき` として報告します。

`#error` に到達する構成は、コンパイルされません。その構成でだけ文が途中で終わる場合は、その構成の複製を作りません。

### 3.5 `#include` の切り替え

`#include` を切り替えている領域も、両方のヘッダをそれぞれの条件のもとで取り込んで並べます。
ヘッダが定義したマクロは条件付きで記録されるので、コードで使用していれば 3.3 と同じように扱います。

```hlsl
#ifdef _A
#include "a.hlsl"       // #define VALUE_TYPE float3
#else
#include "b.hlsl"       // #define VALUE_TYPE float4
#endif

VALUE_TYPE v = Shade(); // float3 v (_A) と float4 v (!_A) を並べる
```

インクルードガードや `#pragma once` のあるヘッダを、`#ifdef _A` の中で取り込み、その後ろでもう一度取り込んだ場合、
2 度目の取り込みは `!_A` の構成でだけ中身が有効になります。このときは、ヘッダを残りの構成のもとで展開し直し、`!_A` の条件を付けて加えます。
1 度目の中身を流用しないのは、取り込んだ位置で有効なマクロが違えば、展開の結果も違うためです。

### 3.6 1 本の木に残せない形

すべての構成を 1 本の木に残せないのは、**1 つの文や宣言の中で分かれる構成が多すぎる場合だけ**です。

| `--inspect` に表示される理由 | 上限 |
| --- | --- |
| 1 つの文や宣言で分かれる構成の組み合わせが、上限を超えている | 1 つの文や宣言につき、複製 256 通りか、複製したトークンの合計 40 万個 |
| 1 回のマクロの使用で分かれる構成の組み合わせが、上限を超えている | 1 回の使用につき 256 通り |

たとえば、1 つの文の中に互いに独立な `#ifdef` が 9 個以上あると、組み合わせが 512 通り以上になり、上限を超えます。
別々の文にある `#ifdef` は、いくつあっても組み合わせになりません。

上限を超えた場合は、上限に収まるまで、その文で分かれるシンボルを 1 つずつ固定します。固定したシンボルは方法 B の対象になります。
理由は、`--inspect` の「シンボルの扱い」タブに表示されます。

## 4. 構文解析

パーサーは段階 3 のトークン列だけを受け取り、1 本の木を作ります。**条件のことは何も知りません。**
並べた分岐は、条件を外してそのまま続けて解析します。

文の途中で分かれる部分を、段階 3 で文ごとに複製しておくのはこのためです。
`float m` / `#ifdef _A` / `= 1` / `#else` / `= 2` / `#endif` / `;` をそのまま並べると、パーサーには
`float m = 1 = 2 ;` が届き、文になりません。
文ごと分けていれば `float m = 1 ; float m = 2 ;` になり、同じ名前の宣言が 2 つ並ぶだけで木は壊れません。
2 つが同時に存在しないことは、段階 6 の条件で分かります。

## 5. 構成ごとの展開（方法 B）

[3.6](#36-1-本の木に残せない形) の上限を超えた場合に、固定したシンボルを有効にした構成で 3〜4 をやり直します。
固定していないシンボルの分岐は、どの木でも、すべて並べます。

### 5.1 対象になるシンボル

上限を超えた文や宣言を分けているシンボルのうち、**上限に収めるために固定したものだけ**です。
1 つの文の中に独立な `#ifdef` が 10 個ある場合は、2 個を固定すれば残りの 8 個の組み合わせが 256 通りに収まるので、対象は 2 個です。

固定するシンボルは、構成が最も減るものを選びます。同じ程度に減る場合は、文の中で多くの条件に現れるものを選びます。

### 5.2 作る構成

既定の木は、対象のシンボルがどれも無効な構成を表します。
これに加えて、対象のシンボルを 1 つずつ有効にした構成と、**2 つ以上を同時に有効にした構成**を作ります。
対象が `_A` と `_B` の場合は、`_A`、`_B`、`_A+_B`（`--inspect` での表示）の 3 つです。
ほかのシンボルはどの木にも残っているので、4 本の木を合わせると、すべての構成を調べたことになります。

- 値を持つシンボル（Unreal のパーミュテーションの次元など）は、値ごとに 1 つの構成を作ります
- 同じ `#pragma` 行のシンボルのように、同時に有効にならない組は作りません
- `_` が存在しない `#pragma multi_compile MODE_A MODE_B` はどちらかが必ず有効なので、既定の構成で先頭の `MODE_A` を定義して解析します。
  `#ifdef MODE_A ... #else` の `#else` は、`MODE_B` を有効にした構成で検査します

### 5.3 上限と CF0102

バリアントの数には上限があります（既定 8、`--max-symbol-variants`）。

```bash
shaderlyn Assets/Shaders --unity-project . --max-symbol-variants 16
```

- **上限が適用されるのは方法 B の対象だけです。** 1 本の木に残したシンボルは、いくつあっても上限を消費しません
- 上限に達して作らなかった構成は [CF0102](../rules/CF0102.md) として報告されます。「調べていない経路が残っている」という意味で、シェーダーの誤りではありません
- 1 つの文にある独立な `#ifdef` が 11 個までの場合は、既定の上限のままですべての構成を調べます
- `0` を指定すると方法 B を行いません。対象のシンボルはすべて `CF0102` になります
- 解析時間は展開する構成の数に比例して伸びます
- 上限の指定は解析キャッシュの鍵に含まれます。値を変えると、キャッシュは使用されずに解析し直されます

上限に達したときは、1 つずつの構成を優先し、同時に有効にするシンボルの少ない構成から順に残します。

`CF0102` が出た場合、`--inspect` の「シンボルの扱い」タブで、上限に達したシンボルとその条件を確認できます。上限の変更方法は[CLI の使用方法](cli-usage.md#シンボルの展開数)を参照してください。

### 5.4 条件に書かれていない組み合わせ

**別々の `#ifdef` が同時に有効なときだけ起きる誤りも調べます。** どの構成も 1 本の木にあり、型を求めるときに構成を仮定するためです（段階 7）。

```hlsl
#pragma multi_compile _ _A
#pragma multi_compile _ _B

#ifdef _A
float2 Get(float x)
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
    if (x > 0)
#endif
    {
        return 1;
    }
    return 0;
}
```

`_A && _B` はどの条件にも書かれていませんが、[CF0312](../rules/CF0312.md) が「`_A && _B` のとき、この式は float2 です」として報告します。

## 6. 条件の索引

段階 3 の範囲の表と、段階 5 のバリアントを使用して、木のノードごとに「どの条件のもとで存在するか」を求めます。
ルールは [`GetConditionMap()`](../custom-rules/api-reference.md#conditionmap-shaderlynsemanticsconditional) で参照します。

### 6.1 範囲からノードへ

方法 A で並べた範囲は、ソース上の位置に直し、その中に収まるノードに条件を付けます。
入れ子の条件は論理積で重なります。

3.3 と 3.4 で複製した文は、どの複製もソース上の同じ位置にあるため、位置では見分けられません。
複製ごとに別のトークンを持たせてあり、ノードの先頭と末尾のトークンがどの複製のものかで条件を付けます。

### 6.2 バリアントにしか存在しないコードも検査する

バリアントを作った場合は、既定の構成の木とバリアントの木を突き合わせ、片方にしか存在しないノードに条件を付けます。
バリアントの木にしか存在しないノードは「既定の構成の木のどこに追加するか」と一緒に記録され、
ルールは追加したノードも走査します。そこで宣言された名前も、既定の構成から参照できます。

マクロの展開で生まれたコードも、**そのマクロをこのファイルが書いているなら**報告します。
位置は呼び出し位置ではなく**本体**を指します。そこが修正する場所であり、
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

バリアントを作っても、木の対応が取れないことがあります。
同じ場所が構成によって**別の種類の文**になる場合です。

```hlsl
// _LIMIT1 から _LIMIT9 は、有効なときだけ「if (v < 1)」のような文の頭になるマクロ LIMIT1 から LIMIT9 を切り替える
#ifdef _BLOCK
#define BODY { v = 1; }
#else
#define BODY v = 2;
#endif

if (v > 0)
    LIMIT1 LIMIT2 LIMIT3 LIMIT4 LIMIT5 LIMIT6 LIMIT7 LIMIT8 LIMIT9 BODY
```

1 つの文で 10 個のシンボルのマクロを使用しているので、組み合わせは 1024 通りになり、複製の上限（256 通り）を超えます。
上限に収めるために固定したシンボルの構成は別の木で解析しますが、`if` の本体が、一方ではブロック、もう一方では式文になります。
この箇所は [CF0103](../rules/CF0103.md) として報告されます。

出現条件を根拠にするルール（[CF0311](../rules/CF0311.md) / [CF0313](../rules/CF0313.md) /
[CF0401](../rules/CF0401.md)）は、誤った指摘を避けるため、この箇所では何も報告しません。

同じ場所が別の形になるだけの場合は、両方を「その構成でだけ存在するもの」として残すので、報告しません。
分けられるのは文と宣言で、しかもその単位自身のトークンが構成で変わっている場合です。
上の例で変わっているのは本体の文の種類で、`if` 文自身のトークンは変わりません。

## 7. 名前と型

名前の宣言が構成によって変わる場合は、構成を仮定して、その構成で参照できる宣言だけから型を決めます。
仮定するのは、その式に関わる宣言の条件に出てくるシンボルの組み合わせです。

[解析の流れ](#解析の流れ) の例では、`return d.x;` の `d` は `_A` を仮定すると `float3 d`、`!_A` を仮定すると `float4 d` だけを参照できるので、
それぞれ `float3` と `float4` になります。`d.x` はどちらでも `float` です。

別々の `#ifdef` の組み合わせも、この仮定で調べます（[5.4](#54-条件に書かれていない組み合わせ)）。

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
| シンボルの扱い | 宣言したシンボルごとに、方法 A で並べたか、方法 B で展開したか（作った構成）、上限で展開しなかったか、条件に現れないか。方法 B になった理由 |

理由と該当するコードの形は、[3.6](#36-1-本の木に残せない形) に示しています。

## 解析方法が分かれる例

| コードの形 | 段階 | 方法 | 上限を消費 | 中のコードをルールが検査 |
| --- | --- | --- | --- | --- |
| 文・宣言の単位で閉じている | [3.2](#32-両方の分岐を並べる方法-a) | A | しない | する |
| 複合条件（`&&` / `\|\|`）、値の比較（`#if _A == 1`） | [3.1](#31-条件式を解析する) | A | しない | する |
| 条件で中身が変わるマクロを使用する | [3.3](#33-条件で中身が変わるマクロ) | A（文を複製する） | しない | する（利用者が書いたマクロの場合は中身も） |
| 文の途中・型名だけ・仮引数・戻り値の型・`if` の頭だけで分かれる | [3.4](#34-文の途中で分かれる-if) | A（文や関数を複製する） | しない | する |
| `#include` を切り替えている | [3.5](#35-include-の切り替え) | A | しない | する |
| 1 つの文や宣言で分かれる構成が 256 通りを超える | [3.6](#36-1-本の木に残せない形) | B | する | する |
| 突き合わせに失敗した | [6.3](#63-突き合わせに失敗した場合cf0103) | B | する | 条件を根拠にするルールは報告しない（[CF0103](../rules/CF0103.md)） |
| 上限に達した | [5.3](#53-上限と-cf0102) | — | — | 既定の構成にある分だけ（[CF0102](../rules/CF0102.md)） |

## 既知の限界

実装上そうなっている点を、意図の有無にかかわらず並べます。どれも実際に解析させて確認しています。

| # | 段階 | 内容 |
| --- | --- | --- |
| 1 | 5 | **複製の上限を超えた文では、構成の一部を調べないことがある。** 既定の上限では、1 つの文に独立な `#ifdef` が 12 個以上ある場合にあたる。`CF0102` で報告するが、調べていない組が多くても、同時に有効にする組についての報告は 1 件だけである（[5.3](#53-上限と-cf0102)） |
| 2 | 6 | **Unity や外部パッケージのヘッダのマクロの本体は報告しない。** このファイルと利用者のヘッダが書いたマクロの本体は、本体の位置に報告する |
| 3 | 8 | **「存在しないこと」を根拠にするルール（SL1001 / SL1004 / URP0001 / CF0301 / CF0310）は、Unity や外部パッケージのヘッダの無効な分岐に現れた名前を、解析されなかった場所にあるものとして扱う。** 解析しているファイルと利用者が書いたヘッダの分岐は位置で見分け、どの構成でも解析されなかった場所の名前だけを数える。Unity や外部パッケージのヘッダは見分けないので、その無効な分岐にある名前と同じ名前の誤りは見逃す |
| 4 | 3 | **`#if X == 2` のように 1 以外の値との比較を含む条件は成立しない。** Unity は有効なシンボルを 1 として定義するため、実機でも成立しない。宣言されたシンボルと定数だけでできた条件なら [CF0203](../rules/CF0203.md) として報告する。環境のマクロや別のマクロを含む条件は報告しない |
| 5 | 3 | **`dynamic_branch` のシンボルは、条件で参照されなければ構成の違いを作らない。** 実行時分岐 (`if (_A)`) として書かれた場合、その両側は元から解析されている |
| 6 | 5 | **上限に達したときに作らない構成は、シンボルの数と名前の順で決まる。** 重要度は見ない |
| 7 | 8 | **`CF0102` は、同じシンボルを見ている条件のうち最初の 1 か所にしか出ない。** 2 つ目以降の `#ifdef` の中も解析されていないが、そこには指摘が出ない |
| 8 | 5 | **`_` が存在しない `shader_feature` の行は、「どれも存在しない」構成もあるものとして扱う。** Unity 2019.4 の説明ではそうなっているが、Unity 6 の説明でははっきりしない。違っていれば、実在しない構成の中を検査して誤りを報告する |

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
（[ShaderCompilationBuilder.Build](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)、[CollectBlockSymbols](../../src/Shaderlyn.Semantics/Programs/ShaderCompilationBuilder.cs)）。
CLI から対象を変える手段はありません（`--keep-both-branches` は廃止しました）。
`SemanticsOptions.BothBranchSymbols` は残っており、次の 2 か所が使用します。

| 利用箇所 | 用途 |
| --- | --- |
| 言語サーバー（[AnalysisSession.cs](../../src/Shaderlyn.LanguageServer/AnalysisSession.cs)） | エディタで「選んだ構成で表示」するとき、空にして構成を固定する |
| テスト | 構成を固定した解析や、方法 B の経路を実行する |

#### 構成の集合の判定

分岐の条件・マクロの定義の条件・出力の条件は、どれも `Presence` で表します。
`Presence` は式のまま持ち、判定が必要になったときに、`ConfigurationSpace` が二分決定図（BDD）で正確に判定します。
宣言の制約（同時に有効にならない組、どれか 1 つが必ず有効な組）も判定に含めるので、実在しない構成の分岐や定義は、どこにも現れません。

- 制約 (同時に有効にならない、どれか 1 つが必ず有効) で互いに関係しないシンボルは、別々に計算する。関係のないシンボルの制約で判定が遅くならない
- 報告やホバーに示す条件は、`ToCondition` が短い形にする。冗長な項の存在しない積和形を求め、書かれた条件と同じ集合であれば書かれた形を優先する
- 値を持つシンボル（`QUALITY` が 0 / 1 / 2 をとる）は、`QUALITY==2` のような値ごとの名前で表し、ちょうど 1 つが有効という制約を加える

#### マクロの定義と展開

- マクロ表は、名前ごとに `#define` / `#undef` を古い順に記録する。ある構成で有効な定義は、その構成に当てはまる最後の記録である。宣言されたシンボルも、有効な構成で 1 に定義したマクロとして同じ表に入れる
- 展開は、構成の範囲を 1 つ決めて行う（[MacroExpander](../../src/Shaderlyn.CFamily/Preprocessing/MacroExpander.cs)）。展開の途中で、その範囲では定義が決まらないマクロを使用した場合は、範囲を定義ごとに分けて最初から展開する。分ける数は 1 回の使用につき 256 までで、超えた場合は固定するシンボルを選んで `DeclinedBothBranchSymbols` に記録する
- どの定義も整数のマクロは、分けずに 1 つのリテラルとして残す（`ShaderSyntaxToken.ConstantChoices`）。トークンの連結や文字列化で使用した場合は分ける。型の引数のように値で型が変わる位置で使用した名前は、木を作った後に見つけ、その名前を除いて前処理し直す（`ConstantMacrosNotInOneTree`）
- 構成によって定義されているかが変わるシンボルの名前を、コードにそのまま書いた場合は、名前のまま残す。構成が決まる分岐の中では 1 に展開する。
  Unity の環境では、残した名前の型を `int` とする（Unity は、有効でないキーワードを `static const int _A = 0;` として宣言する）。ほかの環境では、有効でない構成で宣言されていない名前として [CF0310](../rules/CF0310.md) で報告する

#### 取り込み

- `#pragma once` を書いたファイルは、取り込んだ構成を記録し、残りの構成でだけ取り込む（[ShaderPreprocessor.Includes.cs](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessor.Includes.cs)）。インクルードガードは、ガードのマクロの定義が条件付きで記録されるので、特別な扱いは必要ない
- 条件の外で取り込んだヘッダの展開結果は、[IncludeCache](../../src/Shaderlyn.CFamily/Preprocessing/IncludeCache.cs) で使い回す。展開で参照したマクロの定義がすべて同じ場合だけ使用する。利用者のヘッダは、編集した内容がすぐ反映されるように使い回さない

#### 文や宣言の複製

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
プリプロセッサからパーサーを呼び出すことはありません。

### 付録 5: 構成ごとの展開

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

### 付録 6: 条件の索引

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

#### 出現条件（`SymbolCondition`）

[SymbolCondition](../../src/Shaderlyn.Core/Syntax/SymbolCondition.cs) はシンボルの真偽の論理積の論理和（積和形）です。
特別な値に `Always`（既定値）、`Never`、`Unknown`（表しきれなかった）があり、`And` / `Or` / `Negate` で組み立てます。
`IEquatable<SymbolCondition>` を実装しているので、辞書のキーにできます。

[ConditionMap.GetCondition](../../src/Shaderlyn.Semantics/Conditional/ConditionMap.cs) は次の順で組み立てます。

1. 突き合わせできなかった領域の中の場合は `Unknown` を返す（「不明」を「常に」にしない）
2. バリアントとの突き合わせから出た条件を、**親を辿りながら**論理積で重ねる
3. 方法 A で並べた領域の条件を論理積で重ねる
4. 複製した文の中の場合は、その複製の条件を論理積で重ねる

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
| [CF0203](../rules/CF0203.md) | `#if` / `#elif` の条件のうち、宣言されたシンボルと定数だけでできていて、宣言の制約で成り立つシンボルの組のどれでも偽になるもの。このファイルに書かれた条件だけ。判定はプリプロセッサが行い（[NoteIfNeverTrue](../../src/Shaderlyn.CFamily/Preprocessing/ShaderPreprocessor.Conditionals.cs)）、その分岐のためのバリアントは作らない | [ReportNeverTrue](../../src/Shaderlyn.Rules/Hlsl/ShaderSymbolAnalyzer.cs) |
| [CF0102](../rules/CF0102.md) | `UnexploredSymbols` のシンボルごとに 1 件。位置はそのシンボルを参照する最初の条件（このファイルに書かれたもの）。見つからない場合はファイルの先頭。`UnexploredSymbolCombinations` の組ごとにも 1 件。位置はその組でしか経由しない分岐を始めた指令 | [UnexploredSymbolAnalyzer.cs](../../src/Shaderlyn.Rules/Semantics/UnexploredSymbolAnalyzer.cs) |
| [CF0314](../rules/CF0314.md) | 2 つの宣言の出現条件を掛け合わせて成り立つとき。ただし、その条件を満たすバリアントを展開していれば、その木に両方があるときだけ | [RedeclarationAnalyzer.Collides](../../src/Shaderlyn.Rules/Hlsl/RedeclarationAnalyzer.cs) |
| [CF0103](../rules/CF0103.md) | `UnmergedLocations` の各位置 | [UnresolvedConditionAnalyzer.Analyze](../../src/Shaderlyn.Rules/Semantics/UnresolvedConditionAnalyzer.cs) |
| [CF0412](../rules/CF0412.md) | 代入先のメンバーと書いた要素の出現条件の真偽がどれも決まるまでシンボルの値を決めて構成を分け、その構成にあるものだけを数えて比較する。宣言が存在しない構成と、その木が表さない構成（`GetTreeConfiguration`）は仮定しない | [ValueConversionAnalyzer.CheckInitializerList](../../src/Shaderlyn.Rules/Hlsl/ValueConversionAnalyzer.cs) |
| CF0311 ほか | 条件が `Unknown` の箇所では報告しない | [CallSignatureAnalyzer.AnalyzeCall](../../src/Shaderlyn.Rules/Hlsl/CallSignatureAnalyzer.cs) |

#### エディタ（VS Code 拡張）

エディタでは、構成を選んで表示できます。

| 項目 | 内容 | コード |
| --- | --- | --- |
| `shaderlyn/conditionSymbols` | 切り替え候補になる名前の一覧を返す。`declared` はその名前が構成を切り替えるシンボルとして宣言されたか (Unity は `#pragma`、ほかの環境は設定ファイルの `symbols:`。v0.1 の `declaredByPragma` も同じ値で返す)。値を持つシンボルは値ごとの名前 (`QUALITY==2`) で並び、`variable` と `value` が付く。同時には有効にならない組は、各シンボルの `groups` (属するすべての組の番号) と、結果の `groups` (組ごとの `requiresOne`) で表す。`group` / `requiresOne` は最初の組だけを表す (古い拡張のため) | [OnConditionSymbolsAsync](../../src/Shaderlyn.LanguageServer/ShaderLanguageServer.cs)、[ConditionSymbol](../../src/Shaderlyn.LanguageServer/ConditionSymbols.cs) |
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

- [CLI の使用方法](cli-usage.md#シンボルの展開数) — `--max-symbol-variants`
- [CF0102](../rules/CF0102.md) — 調べていないシンボルの経路がある
- [CF0103](../rules/CF0103.md) — 条件を追えなかった箇所がある
- [ルール API リファレンス](../custom-rules/api-reference.md) — `GetConditionMap()` と `SymbolCondition`
- [解析の流れ](../internals/architecture.md) — 開発者向け。ShaderLab を含めた解析全体の中での位置づけ
- [設計判断「条件付きコンパイル」](../internals/design-decisions.md#条件付きコンパイル) — 判断の理由と採らなかった案
