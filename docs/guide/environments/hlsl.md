# 汎用の HLSL (DXC)

`environment: hlsl` で、DXC で直接コンパイルする HLSL (DirectX 12 のエンジンなど) を解析します。フォルダーを指定すると `.hlsl` を探します。
`.hlsli` は取り込まれる断片なので、明示的に指定した場合に限り解析します。

ほかの環境と共通の使用方法は [CLI の使用方法](../cli-usage.md)、設定ファイルのキーは [設定](../configuration.md#hlsl) にあります。

## 設定ファイル

コンパイル単位 (どのファイルを、どのエントリポイント・ターゲットでコンパイルするか) と、構成を切り替えるシンボル (`-D` の組み合わせ) を設定ファイルに書きます。

```yaml
version: 1
environment: hlsl

hlsl:
  version: 2021            # DXC の -HV。既定は 2021

symbols:
  - name: QUALITY          # -D QUALITY=0 / 1 / 2 でコンパイルし分ける
    values: [0, 1, 2]
  - name: USE_FOG          # 定義するか・しないか

units:
  - files: Shaders/**/*.hlsl
    entry: MainVS
    target: vs_6_6
  - files: Shaders/**/*.hlsl
    entry: MainPS
    target: ps_6_6
```

- 1 つのファイルに複数の単位を当てられます。上の例では、頂点シェーダーとピクセルシェーダーを 1 つのファイルに書き、2 回解析します
- `entry` の関数が存在しなければ CF0301 になります。報告はファイルの先頭に表示されます
- `target` から、DXC が定義するマクロ (`__SHADER_TARGET_STAGE` / `__SHADER_TARGET_MAJOR` / `__SHADER_TARGET_MINOR`) を決めます。
  `__HLSL_VERSION` と `__SHADER_STAGE_*` はどの単位でも定義します
- 値を持つシンボルは `#if QUALITY == 2` / `#if QUALITY >= 1` / `#if QUALITY` を値ごとに区別して解析し、指摘に `QUALITY == 2 のとき` を添えます
- シェーダーモデル 6.x の組み込み関数 (メッシュシェーダー、wave、`Barrier` など) と、ディスクリプタヒープ (`ResourceDescriptorHeap`) を知っています。
  `select` / `and` / `or` は DXC の組み込み関数です (DXC 1.8 ではすべての HLSL バージョンで使用できます。DXC 1.6 では HLSL 2021 に限り使用できます)

テンプレートとサンプルが [samples/environments/hlsl](../../../samples/environments/hlsl/) にあります。

## DXC に組み込まれたヘッダ

DXC 1.10 以降は、`<dx/linalg.h>`・`<enable_if>`・`<type_traits>`・`<vector_utils>`・`<vk/spirv.h>` などのヘッダを組み込んでいて、`-I` を指定しなくても `#include` できます。
Shaderlyn はこのヘッダを持たないので、利用者の DXC から取り出して使用します。

```yaml
hlsl:
  dxc: C:/tools/dxc          # DXC のフォルダー (省略すると PATH の dxc)
  generated: .shaderlyn/dxc  # 取り出したヘッダのフォルダー
```

```sh
shaderlyn --dxc-generate .shaderlyn/dxc
```

- 取り出したヘッダは、DXC の組み込みのヘッダと前処理の結果が一致するかを、その DXC で確認します。一致しなければ出力しません
- `hlsl: generated` のフォルダーは、取り込みを探す場所の最後に加えます。DXC と同じく、`include-paths` に同じ名前のファイルがあれば、そちらを使用します
- DXC を更新した場合は、もう一度実行してください。ヘッダの内容が現在の DXC と一致しない場合は、解析を始めるときに通知します (CLI は標準エラー、VS Code 拡張は通知)

## コンパイラと言語のバージョン

使用できる構文と型は、コードをコンパイルするコンパイラ (FXC / DXC) と、DXC の言語のバージョン (`-HV`) で決まります。
Shaderlyn はこの組ごとの表を持ち、使用できない構文を [HL0003](../../rules/HL0003.md) などで報告します。
表はローカル環境の FXC (Windows SDK 10.0.26100) と DXC 1.6・1.8・1.10 で確認したものです。

| | FXC | DXC 2016 | 2017 | 2018 | 2021 |
| --- | --- | --- | --- | --- | --- |
| `template` / 演算子の多重定義 / ビットフィールド | × | × | × | × | ○ |
| `enum` / `enum class` | × | × | ○ | ○ | ○ |
| `int64_t` | × | ○ | ○ | ○ | ○ |
| `float32_t` などの明示のビット幅の型 | × | × | × | ○ | ○ |
| `float16_t` など (`-enable-16bit-types`) | × | × | × | ○ | ○ |
| ベクトルへの `&&` / `?:` | ○ | ○ | ○ | ○ | × ([HL0349](../../rules/HL0349.md)) |
| `for` の変数をループの外で使用する | ○ | ○ | ○ | ○ | × |
| `and()` / `or()` / `select()` | × | ○ | ○ | ○ | ○ |
| 構造体の `++` | 何もしない ([HL0348](../../rules/HL0348.md)) | × | × | × | × |
| `sampler2D` / `tex2D` (DX9 の書き方) | ○ | × | × | × | × |

コンパイラは `hlsl: compiler`、言語のバージョンは `hlsl: version` で決めます (既定は DXC の 2021)。
`hlsl: version: 202x` (DXC 1.10 の `-HV 202x`) では、2021 の構文に加えて、可変長テンプレート (`typename... T`・`args...`・`sizeof...`)、const のメソッド、`mutable` を使用できます。
Unity がパスごとにどちらを使用するかは [Unity「シェーダーのコンパイラ」](unity.md#シェーダーのコンパイラ) にあります。

## テンプレートの検査

HLSL 2021 のテンプレートの中のコードは、使用している引数を当てはめて検査します。
指摘には、`Box<Texture2D> を使用しています` のように、使用している引数を示します。

| 誤り | ルール |
| --- | --- |
| 引数の数と種類 | [HL0422](../../rules/HL0422.md) |
| 当てはまる宣言が存在しない呼び出し | [HL0345](../../rules/HL0345.md) |
| `typename` の不足 | [HL0423](../../rules/HL0423.md) |
| テクスチャとバッファの要素の型、`vector` と `matrix` の型引数、配列の大きさ | [HL0403](../../rules/HL0403.md)・[HL0404](../../rules/HL0404.md)・[HL0406](../../rules/HL0406.md) |
| 値の変換と `return` の値 | [CF0410](../../rules/CF0410.md)・[CF0411](../../rules/CF0411.md) |
| 演算子を使用できない型 | [HL0501](../../rules/HL0501.md)・[CF0406](../../rules/CF0406.md) |
| 存在しないメンバーと、前方宣言だけの型 | [CF0312](../../rules/CF0312.md)・[CF0310](../../rules/CF0310.md) |
| `_Static_assert` の条件 | [HL0412](../../rules/HL0412.md) |

構造体のメソッドの中は、DXC と同じく、呼び出しているメソッドだけを検査します。

## まだ見つけられないもの

コンパイラの誤りのうち、次のものはまだ報告しません。

- ループを展開した後に分かる誤りの一部。`while` や、回数が関数の引数で決まるループの範囲外の添字 (回数を特定できる `for` は [CF0510](../../rules/CF0510.md) で報告します) と、複雑な条件で終わるループの変数によるオフセットなどです
- 繰り返しごとに変わる条件によってループの中で選択したリソースの使用 (そのほかの条件による選択は [HL0602](../../rules/HL0602.md) で報告します)
- 可変長テンプレートの、引数を展開した後のコードの誤り
- `<dx/linalg.h>` の行列の読み書きに指定した、使用できないレイアウトと、初期化していない行列の使用
- ループの中で書き換えた値を渡した `EvaluateAttributeCentroid` などの呼び出し ([HL0355](../../rules/HL0355.md) は、直接渡した値と、1 つの条件で書き換えた値を検査します)
- FXC の書き込みの競合のうち、ビット演算やシフトで求めた値と、常に成り立つ条件の中の書き込み ([HL0613](../../rules/HL0613.md))
- `GetDimensions` だけで使用するリソースの、ルート署名との照合と、`-rootsig-define` で指定したルート署名の内容
- 構文の誤りを含むファイルでの、宣言が存在しないことなどを根拠にする検査

DXC の試験とサンプルとの比較の結果と、見落としとして数えない誤りの理由は、[tools/oracles/README.md](../../../tools/oracles/README.md) にあります。

## 独自エンジン

独自の書き方を持たないエンジン (`-D` を変えて DXC でコンパイルするだけ) は、この環境で対応できます。
エンジン独自の `#pragma` で構成を宣言するなど、独自の書き方を持つエンジンは、[環境ごとの使用方法「独自エンジン」](../environments.md#独自エンジン) を見てください。
