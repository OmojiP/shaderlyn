# CLI の使用方法

`shaderlyn` コマンドのインストール、実行、出力の読み方、オプションをまとめたページです。

どの環境でも同じ使用方法をまとめています。Unity のプロジェクトの指定や Unreal のエンジンのフォルダーなど、環境ごとの使用方法は [環境ごとの使用方法](environments.md) にあります。

設定：[configuration.md](configuration.md)

---

## 目次

1. [インストール](#1-インストール)
2. [基本的な実行](#2-基本的な実行)
3. [出力の読み方](#3-出力の読み方)
4. [終了コード](#4-終了コード)
5. [解析の設定](#5-解析の設定)
6. [ベースライン](#6-ベースライン)
7. [キャッシュ](#7-キャッシュ)
8. [修正を適用する](#8-修正を適用する)
9. [解析の中身を見る](#9-解析の中身を見る)
10. [オプション一覧](#10-オプション一覧)

---

## 1. インストール

### 方法 A: 配布バイナリを使用する

[リリースページ](https://github.com/OmojiP/shaderlyn/releases) から、使用する環境のアーカイブを取得して展開します。

| 環境                  | アーカイブ                     |
| --------------------- | ------------------------------ |
| Windows (x64)         | `shaderlyn-win-x64.zip`        |
| Windows (arm64)       | `shaderlyn-win-arm64.zip`      |
| macOS (Apple Silicon) | `shaderlyn-osx-arm64.tar.gz`   |
| macOS (Intel)         | `shaderlyn-osx-x64.tar.gz`     |
| Linux (x64)           | `shaderlyn-linux-x64.tar.gz`   |
| Linux (arm64)         | `shaderlyn-linux-arm64.tar.gz` |

配布バイナリは組み込みルールのみ動作します。

自作ルールを追加して使用したい場合は、NuGet パッケージ `Shaderlyn.Cli` を参照した自分用の CLI を作ります。
このリポジトリを clone する必要はありません（[自作ルールの作り方](../custom-rules/tutorial.md#5-自作ルール入りの-cli-を作る)）。

### 方法 B: ソースからビルドする

[.NET 10 SDK](https://dotnet.microsoft.com/download) が必要です。

リポジトリをクローン

```bash
git clone https://github.com/OmojiP/shaderlyn.git
cd shaderlyn
```

dotnet run で実行する

```
dotnet build --configuration Release
dotnet run --project src/Shaderlyn.Cli.App -- <引数>
```

単一の実行ファイルを作る場合

```bash
dotnet publish src/Shaderlyn.Cli.App/Shaderlyn.Cli.App.csproj \
  --configuration Release --runtime win-x64 --output ./bin
```

`--runtime` は `win-x64` / `win-arm64` / `osx-arm64` / `osx-x64` / `linux-x64` / `linux-arm64` から指定

### パスを通す

`shaderlyn` でツールを呼び出せるようにする場合、実行ファイルを置いたフォルダーを `PATH` に追加します。

### 確認

```bash
shaderlyn --version
```

---

## 2. 基本的な実行

ファイル、フォルダーを指定して解析します

```bash
# 単一ファイル
shaderlyn Shaders/Lit.shader

# フォルダー配下のシェーダーを解析
shaderlyn Shaders

# 複数パス指定
shaderlyn Shaders Packages/com.mycompany.shaders
```

フォルダーを指定したときに探すファイルは、環境で決まります。Unity は `.shader` / `.compute`、汎用の HLSL は `.hlsl`、Unreal は `.usf`、GLSL は `.vert` / `.frag` などです
([環境の選び方](environments.md#環境の選び方))。環境は設定ファイルの `environment` か `--environment` で選び、どちらも存在しなければ Unity です。

取り込まれる前提のヘッダ (Unity の `.hlsl` / `.cginc`、汎用の HLSL の `.hlsli`、Unreal の `.ush` など) は、単体では成立しない断片であることがあるため、フォルダーの指定では探しません。
それらのファイルは、取り込んでいるシェーダーの解析の中で、取り込む側の文脈で検査されます。指摘はヘッダの位置に報告されます。
同じヘッダを取り込むシェーダーが複数あっても 1 件にまとまります。

---

## 3. 出力の読み方

```
Assets/Shaders/Lit.shader(24:18): warning SL1021: 'Cull' に指定された値 'Sideways' は不正です。指定できる値: Back, Front, Off
 24 |             Cull Sideways
    |                  ^^^^^^^^
```

| 部分                               | 意味                                   |
| ---------------------------------- | -------------------------------------- |
| `Assets/Shaders/Lit.shader(24:18)` | ファイル、行、桁（いずれも 1 始まり）  |
| `warning`                          | 重要度                                 |
| `SL1021`                           | ルール ID                              |
| 続く文                             | 何が問題か                             |
| 下の 2 行                          | 該当箇所のコードと、指摘範囲を示す下線 |

※ `text` 形式では、解決後の絶対パスが出力されます（ここでは読みやすさのために短く記載しています）。
多くのターミナルとエディタがこの書式をファイル位置として認識し、クリックで該当行へ飛べます。
相対パスが必要な場合は、`--format json` などの形式と `--base-path` を指定してください。

### 重要度

| 重要度    | 意味                                                           |
| --------- | -------------------------------------------------------------- |
| `error`   | ほぼ確実に壊れている。シェーダーがコンパイルできない場合を含む |
| `warning` | 意図と違う動作になる可能性が高い                               |
| `info`    | 知らせるだけ。修正するかどうかは設計次第                        |

### ルールの詳細

ルール ID がそのままドキュメントの名前です。

`docs/rules/XXX.md`

実装されている全ルールは `--list-rules` で一覧できます。

### 出力形式

`--format` で切り替えます。`-o` / `--output` を付けるとファイルへ書きます。

| 形式       | 用途                               |
| -------- | -------------------------------- |
| `text`   | 人が読む（既定）。該当行のコードと下線が付きます         |
| `github` | GitHub Actions 用。PR にインライン注釈が出ます |
| `sarif`  | GitHub Code Scanning へのアップロード用   |
| `json`   | 独自の集計や別ツールへの受け渡し                 |

#### `--format text`

```
D:\...\Shader.shader(68:17): error CF0310: 'a' は !_A && _C のとき宣言されていません。
 68 |                 a = 5;
    |                 ^

1 ファイルを解析: エラー 1 件, 警告 0 件, 情報 0 件
```

#### `--format github`

```                    
::error file=D%3A\...\Shader.shader,line=68,col=17,endLine=68,endColumn=18,title=CF0310%3A 宣言されていない識別子です::CF0310: 'a' は !_A && _C のとき宣言されていません。
1 ファイルを解析: エラー 1 件, 警告 0 件, 情報 0 件
```

#### `--format sarif`

```
{
  "$schema": "https://raw.githubusercontent.com/oasis-tcs/sarif-spec/master/Schemata/sarif-schema-2.1.0.json",
  "version": "2.1.0",
  "runs": [
    {
      "tool": {
		...
      },
      "results": [
        {
          "ruleId": "CF0310",
          "level": "error",
          "message": {
            "text": "'a' は !_A && _C のとき宣言されていません。"
          },
          "locations": [
            {
              "physicalLocation": {
                "artifactLocation": {
                  "uri": "D:\...\Shader.shader"
                },
                "region": {
                  "startLine": 68,
                  "startColumn": 17,
                  "endLine": 68,
                  "endColumn": 18
                }
              }
            }
          ],
          "partialFingerprints": {
            "shaderlyn/v1": "..."
          }
        }
      ]
    }
  ]
}
```

#### `--format json`

```
{
  "summary": {
    "analyzedFiles": 1,
    "errors": 1,
    "warnings": 0,
    "infos": 0
  },
  "diagnostics": [
    {
      "id": "CF0310",
      "severity": "error",
      "category": "Correctness",
      "title": "宣言されていない識別子です",
      "message": "'a' は !_A && _C のとき宣言されていません。",
      "file": "D:\...\Shader.shader",
      "line": 68,
      "column": 17,
      "endLine": 68,
      "endColumn": 18,
      "fingerprint": "...",
      "helpUri": "https://github.com/OmojiP/shaderlyn/blob/main/docs/rules/CF0310.md"
    }
  ]
}
```

#### `--output` 

```bash
shaderlyn Shaders --format json --output result.json
```

SARIF をリポジトリ外のフォルダーから作る場合は、`--base-path` にリポジトリのルートを渡してください。
パスが絶対パスのままだと、GitHub がファイルに対応づけられず、アップロードしても何も表示されません。

```bash
shaderlyn /path/to/repo/Assets --format sarif --output result.sarif \
  --base-path /path/to/repo
```

---

## 4. 終了コード

| コード | 意味                                                     |
| ------ | -------------------------------------------------------- |
| `0`    | 閾値以上の指摘なし                                       |
| `1`    | 閾値以上の指摘あり                                       |
| `2`    | ツールの実行に失敗 |

0と1の閾値は `--error-on` で決めます（既定 `warning`）。

```bash
# エラーだけで失敗させる（警告は表示するが終了コードは 0）
shaderlyn Shaders --error-on error

# 情報レベルの指摘でも失敗させる
shaderlyn Shaders --error-on info
```

出力する指摘は `--min-severity` で絞れます。絞っても終了コードは変わりません（出力しなかった指摘も含めて `--error-on` で決めます）。
出力の形式ごとに変える場合は、設定ファイルの [`report: min-severity`](configuration.md#report) に書きます。

```bash
# エラーだけを表示する（警告があれば終了コードは 1 のまま）
shaderlyn Shaders --min-severity error
```

### ヘッダの指摘がどこから来たか（`--include-trace`）

共通のヘッダ (`.hlsl`) 内の指摘は、ヘッダの位置に報告します。どのシェーダーのどの Pass から、
どの `#include` をたどって取り込んだかを、指摘に添えます。同じ指摘が複数のシェーダーや Pass で報告された場合は 1 件にまとめ、経路を並べます。

```
Assets/Shaders/Lib/Inner.hlsl(1:36): error CF0310: 'undefinedTint' はどこにも宣言されていません。
    取り込み元: Assets/Shaders/A.shader(11:22) Pass "Forward" → Assets/Shaders/Common.hlsl(1:10)
    ほかに 3 本の経路があります (--include-trace all ですべて出します)。
```

| 値 | 表示内容 |
| --- | --- |
| `first`（既定） | 最初の 1 本と、ほかの本数 |
| `all` | すべての経路 |
| `none` | 表示しない |

- 名前を付けていない Pass は `HLSLPROGRAM (18 行目)`、コンピュートシェーダーは `カーネル CSMain` のように表示します
- `json` は `includedFrom` に、`sarif` は `relatedLocations` に、`none` でなければすべての経路を書きます。
  `github` (注釈) は位置を 1 つしか持てないので、本文に追加します
- VS Code (言語サーバー) では、指摘の「関連する場所」として、取り込んだシェーダーの `#include` の行へ飛べます
- 設定ファイルの [`report: include-trace`](configuration.md#report) にも書けます。コマンドラインの指定が優先します

---

## 5. 解析の設定

どの環境でも使用する設定です。Unity のプロジェクトと Unity Editor、Unreal のエンジンのフォルダーのような環境ごとの設定は、[環境ごとの使用方法](environments.md) の各ページにあります。

### 環境を選ぶ

設定ファイルの `environment` で選ぶのが普通です。`--environment` を指定すると、設定ファイルより優先します ([環境の選び方](environments.md#環境の選び方))。

```bash
shaderlyn Shaders --environment hlsl
```

### `#include` の追加探索パス

環境の規則 (Unity のプロジェクトとパッケージ、Unreal の仮想パスなど) で解決できない場所にヘッダを置いている場合に、`--include-path` で指定します。
複数回指定できます。設定ファイルの場合は `include-paths` に書きます。

```bash
shaderlyn Shaders --include-path ../SharedShaderLibrary
```

### `#include` で読み込む範囲

- コマンドラインで渡した解析対象
- 設定ファイルを置いたフォルダー
- `--include-path` で渡したパス
- 環境の設定で指定した場所 (Unity の `--unity-project` とその `Assets` と `--unity-editor` の同梱ヘッダ、Unreal の `unreal: engine` / `project` / `virtual-paths` など)

範囲の外を指した場合、そのファイルは読み込まず、[CF0021](../rules/CF0021.md) の文に「読み込んでよい範囲の外にあるため読み込みません」と添えます。
意図した取り込みであれば `--include-path` を追加してください。

### 定義済みマクロ

`--define` で、どのシェーダーにも定義するマクロを渡します。複数回指定できます。設定ファイルの場合は `defines` に書きます。

```bash
shaderlyn Shaders --define PLATFORM_PC=1
```

### シンボルの展開数

`#ifdef` で分かれるコードは、どの構成の分岐も 1 本の構文木に並べて解析します。
1 つの文の中で分かれる構成が多すぎる場合（256 通りを超える場合）だけ、残りの構成を別に展開して解析します。
この件数には上限があり（既定 8）、超えた構成は調べられないまま `CF0102` として報告されます。

上限は `--max-symbol-variants` で変更できます。

```bash
shaderlyn Shaders --max-symbol-variants 16
```

解析時間は別に展開する構成の数に比例して伸びます。

解析の仕組み： [条件付きコンパイルの扱い](conditional-compilation.md)

### 設定ファイル

同じオプションを毎回書く代わりに、リポジトリのルートの `.shaderlyn.yaml` に書けます。
CLI は解析するファイルごとに、そのファイルから上のフォルダーへ辿って一番近いファイルを使用します。

- `--config <パス>` で明示的に指定できます
- `--no-config` で探さないようにできます

[設定ファイルの詳細](configuration.md) 

---

## 6. ベースライン

既存プロジェクトで、今ある指摘を記録しておき、新しく混入したものだけを報告させます。

```bash
# 現在の指摘を記録する
shaderlyn Shaders --write-baseline .shaderlyn-baseline.json
143 件の指摘をベースラインへ記録しました: .shaderlyn-baseline.json

# 記録と照合して実行する
shaderlyn Shaders --baseline .shaderlyn-baseline.json
```

- 指摘が出ている行の内容を正規化した fingerprint で照合
- ベースラインファイルを読み込めない場合は終了コード `2` 
- パスはベースラインファイルからの相対で記録される

---

## 7. キャッシュ

`--cache` を付けると、前回結果を記録します。
変更のないファイルを解析しないため、２回目以降が高速になります。

```bash
shaderlyn Shaders --cache .shaderlyn-cache.json
```

- キャッシュには絶対パスが記録されるため、`.gitignore` へ追加してください
- 書き込めないパス (権限がない、フォルダーを指している、ドライブが存在しない、`NUL` などのデバイス名) の場合は、解析の前に理由を標準エラーへ出力します。
  解析はそのまま続け、終了コードも変わりません (キャッシュが保存されないだけです)。

```
キャッシュを書き出せません (C:/Windows/System32/cache.json): アクセスする権限がありません。 解析は続けますが、キャッシュは残りません。
```

> 解析の内訳を確認するには `--timings` を指定します。構文解析・展開・ルールにかかった時間が標準エラーへ出力されます。

---

## 8. 修正を適用する

修正の方法が 1 つに決まる指摘は、ルールが修正を添えています (エディタではクイックフィックスとして出ます)。
`--fix` で、その修正をまとめてファイルに書き込めます。

```bash
# 書き込まずに、適用する修正を差分で確認する
shaderlyn Shaders --fix-dry-run

# 書き込む。書き込んだ後のファイルを解析し直して、残った指摘を報告する
shaderlyn Shaders --fix

# 修正するルールを絞る (カンマで区切るか、複数回指定する)
shaderlyn Shaders --fix --fix-rule SG0102,GD0101
```

```
--- a/Shaders/a.slang
+++ b/Shaders/a.slang
@@ -1,2 +1,2 @@
-const float k = 1.0;
+static const float k = 1.0;
 float f() { return k; }
```

適用した数とルールごとの内訳は、標準エラーへ出力します (標準出力は報告か差分に使用します)。

```
修正を適用しました: 3 件 (2 ファイル。GD0101: 1, SG0102: 2)
```

- 適用するのは、ルールが既定の候補としている修正です。
  既定の候補でない修正は、`--fix-rule` でそのルールを指定し、かつ候補が 1 つだけの場合に適用します (SL1003 の型の修正など。その変数を使用する式も変わることがあるため、既定の候補ではありません)。
  候補が 2 つ以上ある修正は適用しません。エディタのクイックフィックスで選んでください
- 書き換えるのは解析の対象のファイルだけです。取り込んだヘッダ (パッケージや Unity 同梱のものを含む) は書き換えません。
  ヘッダを修正する場合は、そのヘッダも解析の対象に指定してください
- ファイルの BOM・エンコーディング・改行の書き方は変えません
- 同じ位置を書き換える修正が 2 つある場合は、前のものだけを適用します。もう一度実行すると、残りを適用できることがあります
- ベースラインに記録済みの指摘と、抑制コメントで抑制した指摘は修正しません
- 解析の後にファイルが変わった場合と、UTF-8 として認識できないバイトがある場合は、そのファイルを書き換えません
- `--fix-dry-run` は、適用する修正があれば終了コード `1`、存在しなければ `0` を返します。CI で「修正し忘れ」を検出するのに使用できます
- `--fix` の終了コードは、修正した後の指摘で決まります (`--error-on` に従います)
- `--write-baseline`・`--inspect`・`--env` とは同時に指定できません

`--format json` と `--format sarif` は、修正を持つ指摘に修正を書き出します (JSON は `fixes`、SARIF は `fixes`)。
行と桁は 1 始まりで、挿入は開始と終了が同じ位置になります。

```
"fixes": [
  {
    "title": "static を付ける",
    "preferred": true,
    "edits": [
      { "line": 1, "column": 1, "endLine": 1, "endColumn": 1, "text": "static " }
    ]
  }
]
```

---

## 9. 解析の中身を見る

### 解析の環境を確認する（`--env`）

指摘が報告されないときは、まずヘッダを読み込めているか確認します。
`--env` を付けると、解析はせずに、解析が使用する環境を表示します。
下は Unity の環境の例です。表示する項目は環境で変わります (Unreal なら仮想パスの割り当てなど)。

```bash
shaderlyn Assets --unity-project . --env

Shaderlyn {バージョン} の解析環境 (解析はしていません)

■ 解析対象
  D:\...\Assets\ (フォルダー)
  見つかったシェーダー: 1 件 (.shader / .compute)

■ 設定ファイル (.shaderlyn.yaml)
  探し始めた場所: D:\...\Assets\ (ここから上のフォルダーへ辿ります)
  見つかりませんでした。既定の設定で解析します。
  環境: Unity (既定)
  プロファイル: urp (既定)

■ Unity プロジェクト
  --unity-project: F:\src\ShaderAnalyzerTest\
  Assets: あり
  Packages: あり
  Library\PackageCache: あり
  ProjectSettings\ProjectVersion.txt: あり

■ Unity Editor
  データフォルダー: C:\Program Files\Unity\Hub\Editor\6000.0.60f1\Editor\Data
  決め方: ...
  CGIncludes: あり
  探したインストール先: C:\Program Files\Unity\Hub\Editor
  インストール済み: 6000.0.60f1

■ シェーダーのコンパイラ
  Unity のバージョン: 6000.3.0f1 (Unity 2023.2〜6.3 の規則、Unity プロジェクト)
  グラフィックス API: dx12, dx11 (Unity プロジェクト)
  Shader Compiler Backend: FXC (既定)
  既定は FXC です。#pragma use_dxc、DXC が必要な #pragma require、UNITY_DEVICE_SUPPORTS_NATIVE_16BIT などの構成で
  DXC (HLSL 2018) になります。DXC になるパスは DX11 では使用できません。

■ #include を探す順序
  1. #include を書いているファイルからの相対
  2. /.../
  3. /.../
  4. Packages/<名前>/... はパッケージの置き場所から: /.../
  5. ヘッダの中の #include は、ここまでで見つからなければ、解析しているシェーダーからの相対

■ パッケージの解決先
  ...

■ 解析対象に書かれた #include (直接書かれたものだけ。#if の条件は見ていません)
  解決できた: 1 / 1

■ 定義済みマクロ (展開に使用する値)
  A=1
  B=2
  C=3
```

| 項目                     | 内容                                                                                   |
| ------------------------ | -------------------------------------------------------------------------------------- |
| 解析対象                 | 指定したパスと、見つかったシェーダーの数                                               |
| 設定ファイル             | 探し始めた場所、見つかった `.shaderlyn.yaml`、その中の誤り、有効なプロファイル     |
| Unity プロジェクト       | `Library/PackageCache` などがあるか。未指定の場合は、解析対象の上にあるプロジェクトを示す |
| Unity Editor             | 使用するデータフォルダーと、その決め方（`ProjectVersion.txt` と一致したか、代用したか）   |
| シェーダーのコンパイラ   | Unity のバージョンとその解釈の区分、対象のグラフィックス API、Shader Compiler Backend、それぞれをどこから決めたか（設定ファイルの `unity:`・Unity プロジェクト・既定）。バージョンを特定できなければ、バージョンで変わる判定はどのバージョンの結果も並べる |
| `#include` を探す順序    | 解析と同じ順序。存在しないフォルダーには ⚠ が付く                                           |
| パッケージの解決先       | 解析対象が `Packages/` で参照するパッケージと `manifest.json` の依存が、どこにあったか |
| 解析対象に書かれた `#include` | 解決できた数と、解決できなかった行                                                |
| 定義済みマクロ           | 展開に使用する値                                                                           |

### 解析の中身を HTML に保存する（`--inspect`）

指摘が報告される理由、または報告されない理由が不明な場合は、`--inspect` で解析の中身を HTML に保存できます。
外部ファイルを参照しない 1 枚の HTML なので、そのまま添付して共有できます。

```bash
shaderlyn Assets/Shaders/Lit.shader --unity-project . --inspect inspect.html
```

| タブ             | 内容                                                     |
| ---------------- | -------------------------------------------------------- |
| ShaderLab 構文木 | ShaderLab としてどう解析されたか                         |
| HLSL             | 埋め込みコードがどう解析されたか（このファイルの宣言のみ） |
| uniform          | 認識された宣言と型                                       |
| 式の型           | 式ごとに、型がどう判定されたか                           |
| マクロ           | 展開の時点で定義されていたマクロ                         |
| Properties       | 認識されたプロパティ                                     |
| トークン         | マクロ展開前のトークン列                                 |
| include          | 解決できた／できなかったヘッダ                           |
| 診断             | そのファイルへの指摘                                     |

---

## 10. オプション一覧

```
shaderlyn <パス...> [オプション]
```

### 基本

| オプション              | 説明                                                              |
| ----------------------- | ----------------------------------------------------------------- |
| `--format <形式>`       | 出力形式: `text`（既定）/ `json` / `sarif` / `github`             |
| `--error-on <重要度>`   | この重要度以上で終了コードを `1` にする: `info` / `warning`（既定）/ `error` |
| `--min-severity <重要度>` | この重要度以上の指摘だけを出力する: `info`（既定）/ `warning` / `error`。終了コードは出力しなかった指摘も含めて `--error-on` で決める。設定ファイルの `report: min-severity` より優先 |
| `--include-trace <範囲>` | ヘッダの中の指摘に、取り込んだ経路を添える: `first`（既定）/ `all` / `none`（[4 章](#ヘッダの指摘がどこから来たか--include-trace)） |
| `-o`, `--output <パス>` | 出力先ファイル。省略時は標準出力                                  |
| `--base-path <パス>`    | 出力するパスを相対化する基点。省略時は現在のフォルダー          |
| `--annotate`            | 主たる出力とは別に、GitHub の注釈も標準出力へ書く                 |
| `--fix`                 | 修正をファイルに書き込み、書き込んだ後のファイルを解析し直して報告する（[8 章](#8-修正を適用する)） |
| `--fix-dry-run`         | 書き込まずに、適用する修正を差分で表示する。適用する修正があれば終了コード `1` |
| `--fix-rule <ID[,ID…]>` | 修正するルールを絞る。複数回指定できる |
| `--timings`             | 解析の内訳（構文解析・展開・ルール）を標準エラーへ出力する            |
| `--env`                 | 解析はせずに、環境・設定ファイル・取り込みの解決先 (Unity の場合はパッケージ、Unreal の場合は仮想パス) を表示する（[9 章](#9-解析の中身を見る)） |
| `--inspect <パス>`      | 解析の中身を HTML に保存する（[9 章](#9-解析の中身を見る)）       |
| `--list-rules`          | 実装されている全ルールを一覧表示                                  |
| `--version`             | バージョンを表示                                                  |
| `-h`, `--help`          | ヘルプを表示                                                      |

### 解析の設定

| オプション                        | 説明                                                               |
| --------------------------------- | ------------------------------------------------------------------ |
| `--environment <名前>`            | 解析する環境: `unity`（既定）/ `hlsl` / `unreal` / `glsl` / `godot` / `slang` / `wgsl`。設定ファイルの `environment` より優先（[環境ごとの使用方法](environments.md)） |
| `--include-path <パス>`           | `#include` の追加探索パス。複数回指定できます。ここで許した場所だけが読み込みの対象になります（[5 章](#include-の追加探索パス)） |
| `--define <名前[=値]>`            | 定義済みマクロ。複数回指定できます                                 |
| `--max-symbol-variants <数>`     | シンボルを 1 つずつ有効にして解析する上限（既定 8）。0 で無効    |

### Unity の環境

| オプション                        | 説明                                                               |
| --------------------------------- | ------------------------------------------------------------------ |
| `--unity-project <パス>`          | Unity プロジェクトのルート。パッケージのヘッダの解決に使用します（[Unity](environments/unity.md#プロジェクトを指定する)） |
| `--unity-editor <パス>`           | Unity Editor のデータフォルダー。省略時は自動で推定（[Unity](environments/unity.md#unity-editor-の場所)） |
| `--profile <名前>`                | レンダーパイプライン: `urp`（既定）/ `brp` / `hdrp`（[Unity](environments/unity.md#レンダーパイプライン)） |
| `--unity-generate <フォルダー>`   | 解析はせずに、Library と Unity Editor から解析に必要なヘッダとライセンスの表示をこのフォルダーに出力する。`unity: generated` に指定すると解析に使用する（[Unity](environments/unity.md#library-と-unity-editor-が存在しないマシンで解析する)） |
| `--yes`                           | `--unity-generate` の確認を表示せずに「はい」と答える。CI など入力を受け付けられない環境で使用する |

`--unity-project` / `--unity-editor` / `--profile` は、ほかの環境で指定するとエラーになります。

### 汎用の HLSL の環境

| オプション                        | 説明                                                               |
| --------------------------------- | ------------------------------------------------------------------ |
| `--dxc-generate <フォルダー>` | 解析はせずに、DXC に組み込まれたヘッダ (`<dx/linalg.h>` など) を、設定ファイルの `hlsl: dxc` の DXC (無ければ PATH の dxc) から取り出してこのフォルダーに出力する。`hlsl: generated` に指定すると解析に使用する（[汎用の HLSL](environments/hlsl.md#dxc-に組み込まれたヘッダ)） |

### Unreal Engine の環境

| オプション                        | 説明                                                               |
| --------------------------------- | ------------------------------------------------------------------ |
| `--unreal-generate <フォルダー>` | 解析はせずに、設定ファイルの `unreal: engine` / `project` の C++ から、ビルド時に生成される uniform buffer の宣言などをこのフォルダーに保存する。`unreal: generated` に指定すると解析に使用する（[Unreal Engine](environments/unreal.md#c-から生成されるファイルを作る)） |

### 設定ファイルとベースライン

| オプション                | 説明                                                               |
| ------------------------- | ------------------------------------------------------------------ |
| `--config <パス>`         | 設定ファイル。省略時は上へ辿って `.shaderlyn.yaml` を探します |
| `--no-config`             | 設定ファイルを探しません                                           |
| `--baseline <パス>`       | ベースラインに記録済みの指摘を除外します                           |
| `--write-baseline <パス>` | 現在の指摘をベースラインとして保存します                         |
| `--cache <パス>`          | 解析結果のキャッシュ。変わっていないファイルを飛ばします           |

---

## 関連

- [設定ファイルの詳細](configuration.md)
- [実装済みのルール](../rules/README.md) / [ルールごとの説明](../rules/)
- [自作ルールの作り方](../custom-rules/tutorial.md)
- [トラブルシューティング](troubleshooting.md)
