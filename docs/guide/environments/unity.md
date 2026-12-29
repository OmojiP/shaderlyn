# Unity

既定の環境です。設定ファイルが存在しないか、`environment` を書いていなければ、Unity の環境で解析します
(GLSL・Godot・Slang・WGSL と Unreal Engine の `.usf` / `.ush` は、拡張子で環境を決めます。[環境の選び方](../environments.md#環境の選び方))。
ShaderLab (`.shader`) とコンピュートシェーダー (`.compute`) を、プロジェクトのパッケージと Unity Editor のヘッダを読み込んで解析します。

ほかの環境と共通の使用方法 (出力・終了コード・ベースラインなど) は [CLI の使用方法](../cli-usage.md)、設定ファイルのキーは [設定](../configuration.md#unity) にあります。

## 目次

- [解析するファイル](#解析するファイル)
- [プロジェクトを指定する](#プロジェクトを指定する)
- [Unity Editor の場所](#unity-editor-の場所)
- [Library と Unity Editor が存在しないマシンで解析する](#library-と-unity-editor-が存在しないマシンで解析する)
- [`#include` の解決](#include-の解決)
- [ステージ・色空間・XR・API](#ステージ色空間xrapi)
- [プラットフォームと設定のマクロ](#プラットフォームと設定のマクロ)
- [レンダーパイプライン](#レンダーパイプライン)
- [シェーダーのコンパイラ](#シェーダーのコンパイラ)
- [Unity だけのルール](#unity-だけのルール)
- [Unity のコンパイル結果との比較](#unity-のコンパイル結果との比較)
- [設定ファイルの例](#設定ファイルの例)

## 解析するファイル

フォルダーを指定すると、`.shader` と `.compute` を探します。

```bash
shaderlyn Assets/Shaders --unity-project .
```

`.hlsl` や `.cginc` は単体では成立しない断片であることがあるため、フォルダー指定では解析しません。
それらのファイルは、取り込んでいるシェーダーの解析の中で、取り込む側の文脈で検査されます。指摘はヘッダの位置に報告されます。
同じヘッダを取り込むシェーダーが複数あっても 1 件にまとまります。
Unity と外部パッケージのヘッダ (`Library/PackageCache` と Unity Editor に同梱のもの) は、修正できないので報告しません。

### 解析対象は自分のシェーダーに絞る

Unityプロジェクト全体を解析する場合、Assets 以下を指定してください。

プロジェクトルートを指定すると Unity 同梱のシェーダーやパッケージを解析してしまいます。

```bash
# Good
shaderlyn Assets/Shaders --unity-project .

# Bad（Unity のパッケージまで解析してしまう）
shaderlyn . --unity-project .
```

## プロジェクトを指定する

Unity が用意する関数などのヘッダーを探すときに、Unity プロジェクトのルートを `--unity-project` で指定します (設定ファイルの場合は `unity: project`)。

```bash
shaderlyn Assets --unity-project .
```

指定しない場合は、そのマシンにインストール済みの Unity Editor からヘッダを探します。プロジェクトは推定しません。
そのため `Assets/...` と `Packages/...` の `#include`、解析対象のフォルダーより上を指す `../...` の `#include` は解決できません。
これらは [CF0021](../../rules/CF0021.md) のメッセージで、解決できない理由と、解析対象の上位で見つけた Unity プロジェクトを添えて報告します。
`--env` には、見つけたプロジェクトと解決できない項目も表示されます。

見つからない場合、次のエラーが発生します。

```
Assets/Shaders/Lit.shader(9:9): error TOOL0004: 取り込むヘッダを 1 つも解決できません ('Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl')。
    Unity プロジェクトとして解析する場合は --unity-project "C:\Work\MyGame" を指定してください。
```

## Unity Editor の場所

通常は指定不要です。プロジェクトの `ProjectSettings/ProjectVersion.txt` のバージョンを、Unity Hub の既定のインストール先
(Windows は `C:\Program Files\Unity\Hub\Editor`) から探します。

Unity Hub でインストール先を変えた場合 (別のドライブなど) は見つからないので、`--unity-editor` で Editor のデータフォルダーを指定してください
(設定ファイルの場合は `unity: editor`)。見つからないと、`UnityCG.cginc` などの同梱ヘッダを解決できず、
[CF0021](../../rules/CF0021.md) か [TOOL0004](../../rules/TOOL0004.md) に `--unity-editor` を指定するよう添えます。
Unity 6.3.26f1 以降の Editor は、同梱のヘッダを `Editor/Data/Resources/CGIncludes` に置いています。指定するのはどちらでも `Editor/Data` です。

```bash
# Windows
shaderlyn Assets --unity-project . --unity-editor "C:\Program Files\Unity\Hub\Editor\6000.0.30f1\Editor\Data"

# macOS
shaderlyn Assets --unity-project . --unity-editor "/Applications/Unity/Hub/Editor/6000.0.30f1/Unity.app/Contents"

# Linux
shaderlyn Assets --unity-project . --unity-editor "$HOME/Unity/Hub/Editor/6000.0.30f1/Editor/Data"
```

## Library と Unity Editor が存在しないマシンで解析する

GitHub のホストランナーのように、プロジェクトの `Library` も Unity Editor も存在しないマシンでは、パッケージのヘッダ
(`Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl` など) と `UnityCG.cginc` を読み込めません。
`--unity-generate` で、解析に必要なヘッダだけをあらかじめ生成してリポジトリに含めると、そうしたマシンでも解析できます。

```bash
shaderlyn --unity-project . --unity-generate .shaderlyn/unity
```

```text
次のパッケージのシェーダーのファイルを書き出します。
  Unity Companion License (5 個):
    com.unity.render-pipelines.core
    com.unity.render-pipelines.universal
    …
  Unity Editor のヘッダ (CGIncludes。C:\Program Files\Unity\Hub\Editor\6000.3.26f1\Editor\Data)
合わせてファイル 475 個 (3.9 MB)。
書き出したファイルをリポジトリに含める場合は、各パッケージのライセンスを確認してください。公開リポジトリには含めないでください。
書き出しますか? [y/n]
```

- 生成するのは、パッケージの取り込まれうるファイル (`.hlsl` / `.cginc` / `.hlsli` など)・`package.json`・ライセンスの表示 (`LICENSE.md` など) と、Unity Editor のヘッダだけです。
  URP のプロジェクトで 4 MB ほどです (`Library/PackageCache` そのものは 1 GB を超えます)
- 生成前にパッケージとライセンスの一覧を表示して確認します。`n` を入力すると何も書き込みません。入力を受け付けられない環境 (CI など) では `--yes` を指定してください。
- プロジェクトと同じバージョンの Unity Editor から複製します。見つからなければ止まるので、そのバージョンをインストールするか `--unity-editor` で指定してください
- 生成先には、空のフォルダーか、以前 `--unity-generate` で生成したフォルダーを指定します。既存のファイルは削除してから再生成します。

生成したフォルダーを、設定ファイルの `unity: generated` に指定します。

```yaml
version: 1
unity:
  generated: .shaderlyn/unity
```

- `Library/PackageCache` と、プロジェクトと同じバージョンの Unity Editor が利用できる場合は、これまでどおりそれらを読み込みます。利用できない場合は、書き出したファイルを読み込みます
- 生成したファイル (Unity のファイルの写し) については指摘を報告しません
- どちらを参照しているかは `--env` の「Unity Editor」に表示されます
- **Unity のバージョンまたはパッケージを更新した場合は、書き出し直してください。** 書き出した後に `ProjectVersion.txt`・`packages-lock.json`・`Library/PackageCache` のパッケージが変わると、
  解析を始めるときに標準エラーに伝えます (VS Code 拡張では通知)。解析は止めません。
  この確認には、比較対象のプロジェクトの指定 (`--unity-project` か `unity: project`) が必要です。指定しなくても書き出したファイルは読み込みますが、プロジェクトとの一致は確認しません
  ```text
  --unity-generate で書き出したファイル (…/.shaderlyn/unity) が、プロジェクトと合っていません。Unity のバージョンが変わりました (書き出したとき 6000.3.26f1、今 6000.3.30f1)。--unity-generate で書き出し直してください。
  ```

> **ライセンスについて:** 書き出したファイルは Unity のパッケージと Unity Editor のファイルの写しです。
> Unity のパッケージの多くは Unity Companion License で、Unity のコンテンツを作るための利用に限って写しと配布を認め、写しにライセンスの表示を添えることを求めます
> (`--unity-generate` は `LICENSE.md` などを一緒に写します)。Asset Store などから入れたパッケージは、それぞれのライセンスに従います。
> 書き出したファイルは private リポジトリで保管し、各パッケージのライセンスを確認してください。

## `#include` の解決

`#include` は、Unity と同じ規則で解決します。`#include` を書いたファイルからの相対パス、ヘッダの中ではシェーダーからの相対パス ([UN0102](../../rules/UN0102.md) の警告付き)、`Assets/...` と `Packages/...` の形式、Editor の同梱ヘッダです。

この規則で解決できない場所にヘッダを置いている場合は、`--include-path` を指定します ([CLI の使用方法「`#include` の追加探索パス」](../cli-usage.md#include-の追加探索パス))。
多くの場合、`--unity-project` だけで解決できるため、指定は不要です。

```bash
shaderlyn Assets --unity-project . --include-path ../SharedShaderLibrary
```

Unity では `#pragma once` が無効です (2022.3 / 6.3 / 6.6 で確認した)。Shaderlyn も Unity の環境では有効にせず、書いてあれば [UN0101](../../rules/UN0101.md) で伝えます。

## ステージ・色空間・XR・API

Unity はコードブロックをステージ（頂点・フラグメント・レイトレーシングなど）ごとにコンパイルし、そのステージの `SHADER_STAGE_*` だけを定義します。
Shaderlyn も `#ifdef SHADER_STAGE_FRAGMENT` の両方の分岐を検査し、`multi_compile_fragment` などのシンボルはそのステージでだけ有効にします。
色空間がガンマのときの `UNITY_COLORSPACE_GAMMA` と、XR の `STEREO_INSTANCING_ON`・`STEREO_MULTIVIEW_ON` も、両方の分岐を検査します。
プロジェクトのグラフィックス API が 2 つ以上ある場合は、`SHADER_API_*` の分岐も API ごとに検査します。
`UNITY_COMPILER_DXC` は、DXC でコンパイルされる構成で定義します ([シェーダーのコンパイラ](#シェーダーのコンパイラ))。
`--define` で `SHADER_API_VULKAN` や `UNITY_PLATFORM_ANDROID`・`SHADER_API_MOBILE` などを定義した場合は、その API やプラットフォームの組だけを解析します。
詳しくは [条件付きコンパイル](../conditional-compilation.md#31-条件式を解析する) を参照してください。

## プラットフォームと設定のマクロ

Unity は、プラットフォーム・グラフィックス API・プロジェクトの設定によって、シェーダーに定義するマクロを変えます。
Shaderlyn は、解析するプラットフォーム (`unity: platforms`、既定はすべて) と API の組ごとに、次のマクロを定義します。
組が 2 つ以上ある場合は、どの組の分岐も検査します。

```yaml
unity:
  platforms: [windows, android, ios]
  graphics-apis:
    android: [vulkan]     # 書かなければプロジェクトの設定、それも存在しなければ Unity の既定
```

| マクロ | 定義される組 |
| --- | --- |
| `SHADER_API_D3D11` (DX11・DX12)・`SHADER_API_VULKAN`・`SHADER_API_METAL`・`SHADER_API_GLCORE`・`SHADER_API_GLES3` | API ごと。Unity 6.6 の DX12 は `SHADER_API_DX12`、DX11 は `SHADER_API_DX11` も |
| `SHADER_API_DESKTOP` / `SHADER_API_MOBILE` | Windows・macOS / Android・iOS |
| `UNITY_PLATFORM_WINDOWS` / `UNITY_PLATFORM_OSX` / `UNITY_PLATFORM_ANDROID` / `UNITY_PLATFORM_IOS` | プラットフォームごと |
| `SHADER_API_GLES30` | Android の GLES3 |
| `UNITY_NO_CUBEMAP_ARRAY` | Android |
| `UNITY_FRAMEBUFFER_FETCH_AVAILABLE` | Metal と、Android の GLES3 |
| `UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK` | macOS の Metal |
| `UNITY_PLATFORM_SUPPORTS_DEPTH_FETCH` | Metal 以外 (Unity 6 から) |
| `UNITY_NO_RGBM` | モバイル |
| `UNITY_ENABLE_REFLECTION_BUFFERS` | すべて |

設定によって変わるマクロは次のとおりです。

| 設定 | マクロ |
| --- | --- |
| ライトマップの符号化 (Player Settings) | Low: モバイルは `UNITY_LIGHTMAP_DLDR_ENCODING`、デスクトップは `UNITY_LIGHTMAP_RGBM_ENCODING`。Normal: `UNITY_LIGHTMAP_RGBM_ENCODING`。High: `UNITY_LIGHTMAP_FULL_HDR` |
| 法線マップの符号化 (モバイルだけ) | XYZ: `UNITY_NO_DXT5nm`。DXT5nm: `UNITY_ASTC_NORMALMAP_ENCODING` |
| Vulkan の pretransform | Android の Vulkan で `UNITY_PRETRANSFORM_TO_DISPLAY_ORIENTATION` |
| tier の Standard シェーダーの品質 | Low / Medium / High: `UNITY_PBS_USE_BRDF3` / `UNITY_PBS_USE_BRDF2` / `UNITY_PBS_USE_BRDF1` (2022.3 の Android の Low は `UNITY_NO_FULL_STANDARD_SHADER` も) |
| tier の機能 | カスケードシャドウが無効: `UNITY_NO_SCREENSPACE_SHADOWS`。反射プローブのボックス投影・合成: `UNITY_SPECCUBE_BOX_PROJECTION`・`UNITY_SPECCUBE_BLENDING`。詳細の法線マップ: `UNITY_ENABLE_DETAIL_NORMALMAP`。ライトプローブプロキシボリューム: `UNITY_LIGHT_PROBE_PROXY_VOLUME`。半透明の影のディザ: `UNITY_USE_DITHER_MASK_FOR_ALPHABLENDED_SHADOWS` |

- 設定はプロジェクトの `ProjectSettings.asset` と `GraphicsSettings.asset` から読み込みます。書かれていない設定は Unity の既定にします。
  デスクトップはライトマップが High、tier はどれも機能がすべて有効で品質が High です。
  モバイルはライトマップが Low、法線マップが XYZ、tier は機能がすべて無効で、品質は tier 1 が Low、tier 2・3 が Medium です
- tier によって値が変わるマクロ (モバイルの BRDF の品質など) は、どの tier の分岐も検査します。
  BRDF の品質以外のマクロは、tier の設定にない組み合わせ (tier 1 の品質と tier 2 の機能など) も検査します。
  別の tier の設定でも誤りがないかを確認できますが、tier の設定どうしの関係を前提にしたコードでは誤検出になることがあります
- XR の方式 (`STEREO_INSTANCING_ON`・`STEREO_MULTIVIEW_ON`) は、Windows・macOS・Android の構成でだけ有効にします。
  Unity 6.3 で XR を有効にしてビルドすると、Windows と macOS では XR の構成が作られ、iOS (ARKit) では作られませんでした
- 読み込んだプラットフォームと設定は `--env` に表示されます
- WebGL・WebGPU・Linux・visionOS と家庭用ゲーム機は、まだ解析するプラットフォームに選べません。Android の XR のマルチビューは、Unity での測定がまだです
- この対応は、ShaderProbePack で 2022.3・2023.2・6.3・6.4・6.5・6.6 を測定して確認しています。
  2022.3〜6.4 のエディターは、ライトマップの符号化に作業中のプラットフォームの設定を使用しました。
  ビルドでは対象のプラットフォームに切り替えてコンパイルするので、Shaderlyn はプラットフォームごとの設定を使用します

## レンダーパイプライン

既定は `urp` で、`urp` / `brp` / `hdrp` から選べます。指定しない場合でも、プロジェクトの `Packages/manifest.json` に HDRP があり URP が存在しなければ `hdrp` にします。

対応の度合いはパイプラインで違います。

| プロファイル | 対応 |
| --- | --- |
| `urp` | すべてのルール (URP0001〜URP0003 を含む) |
| `brp` | 共通のルールだけ。BRP だけのルールは追加しません (BRP は Unity 6.5 で非推奨になり、6.7 まで使用できます) |
| `hdrp` | 共通のルールと SRP Batcher の検査 (URP0001 / URP0002) だけ |

どのプロファイルでも、報告された誤検出は修正します。

```bash
shaderlyn Assets --unity-project . --profile brp
```

## シェーダーのコンパイラ

Unity は既定で FXC を使用し、パス (コンピュートシェーダーはカーネル) ごと・API ごとに DXC (HLSL 2018) へ切り替えます。
コンパイラと言語のバージョンで使用できる構文は [汎用の HLSL「コンパイラと言語のバージョン」](hlsl.md#コンパイラと言語のバージョン) の表のとおりです。
Unity の DXC は `sampler2D` / `tex2D` を受け付けます。Shaderlyn の判定条件は Unity のバージョンごとに異なります。

| | 2022.3 | 2023.2〜6.3 | 6.4〜6.5 | 6.6〜 |
| --- | --- | --- | --- | --- |
| include ファイルの中の `use_dxc` / `require` | 有効 | 無視 | 無視 | 無視 |
| `use_dxc` (API なし) | DX11 も DXC (DX11 で使用できない) | 同左 | 同左 | DX12 / Vulkan / Metal が DXC、DX11 は FXC |
| `use_dxc d3d11` | DX12 と DX11 が DXC | 同左 | 同左 | DX12 が DXC (非推奨) |
| `use_dxc dx12` | 無視 | 無視 | 無視 | DX12 が DXC |
| `use_dxc d3d12` | 無視 | 無視 | 無視 | 無視 |
| DXC が必要な `require` (12 個) | DXC (DX11 で使用できない) | 同左 | 同左 | 同左 |
| `require inlineraytracing` | 知らない値 (FXC) | コンパイルされない | DXC | DXC |
| `never_use_dxc` と DXC が必要な `require` | FXC | FXC | FXC | DXC |
| `UNITY_DEVICE_SUPPORTS_NATIVE_16BIT` が有効な構成 | DXC | DXC | DXC | DXC |
| `UNITY_DEVICE_SUPPORTS_INLINE_RAY_TRACING` が有効な構成 | FXC | DXC | DXC | DXC |
| `UNITY_DEVICE_SUPPORTS_WAVE_*` が有効な構成 | コンピュートシェーダーだけ DXC | 同左 | 同左 | 同左 |
| Shader Compiler Backend を DXC | ― | ― | ― | その API は DXC (`never_use_dxc` が優先される) |
| `#pragma raytracing` のパス | DXC | DXC | DXC | DXC |
| GLES3 | いつも FXC | DX12・Vulkan・Metal と同じ (`use_dxc gles3` も有効) | 同左 | `use_dxc` で DXC。DXC が必要な `require` とキーワードの構成はコンパイルされない |
| OpenGL Core | いつも FXC | 同左 | 同左 | FXC。DXC が必要な `require` とキーワードの構成はコンパイルされない |

- Unity のバージョン・対象の API・Shader Compiler Backend は、`--unity-project` のプロジェクトから取得します。設定ファイルで上書きできます
  ([設定](../configuration.md#unity))。読み込んだ内容は `--env` に表示されます
- バージョンが不明なときは、どのバージョンの結果も並べます。バージョンで変わる指摘 (UN0201 / UN0203 の一部と UN0202) は出しません
- DXC でコンパイルされるパスは DX11 では使用できません。使用できない API でのエラーは利用者に表示されないので、そこでは構文を報告しません
- レイトレーシングのパスは、`never_use_dxc` を書いても DXC でコンパイルされ、Vulkan と Metal ではコンパイルされません (6.3 と 6.6 で確認)。
  DX12 でだけ使用できるものとして扱います
- `#pragma only_renderers` / `exclude_renderers` で外した API では、そのパスはコンパイルされないので、使用できないものとして扱います。
  名前などの扱いは次のとおりです (2022.3〜6.6 で確認)
  - `d3d11` は DX11 と DX12 を指します。`dx12` は 6.6 から DX12 だけを指し、6.5 以前は認識されません。`d3d12` はどのバージョンでも認識されません
  - Unity が認識しない名前だけを書いた `only_renderers` は無視されます
  - `only_renderers` を複数行書いた場合は最後の行が、`exclude_renderers` はすべての行が有効になります
  - include ファイルの中の指定は、2022.3 では `#include` で取り込んだ場合も、2023.2 以降は `#include_with_pragmas` で取り込んだ場合だけ有効になります
- DXC でコンパイルされる構成では `UNITY_COMPILER_DXC` を定義します。同じ構成が DXC と FXC の両方でコンパイルされる場合 (6.6 で DX12 だけを DXC にしたプロジェクトなど) は、両方の分岐を検査します
- この判定は、ShaderProbePack で実測した 2022.3〜6.6 (10 プロジェクト、DX11 / DX12 / Vulkan) の 5980 の組み合わせと一致することを確認しています

## Unity だけのルール

ShaderLab のルール (`SL`)、Unity のルール (`UN`)、URP のルール (`URP`) は、Unity の環境でだけ報告します ([ルールの一覧](../../rules/README.md))。
宣言されていないシンボル ([CF0201](../../rules/CF0201.md)) は、下線で始まる大文字の名前 (`_NORMALMAP`) を報告します。

構成を切り替えるシンボルは `#pragma multi_compile` / `shader_feature` / `dynamic_branch` から、エントリポイントは `#pragma vertex` / `fragment` / `kernel` などから取得します。
設定ファイルの `symbols:` と `units:` は使用しません。

HLSL として正しくても Unity でエラーになるコードは、次のルールで報告します。

- [UN0302](../../rules/UN0302.md): Unity が認識しないサンプラーの名前
- [UN0303](../../rules/UN0303.md): Unity が認識しない、頂点シェーダーの入力のセマンティクス
- [UN0304](../../rules/UN0304.md): Unity が値を設定できない変数 (構造体、`Texture1D`、`tbuffer` など)
- [UN0305](../../rules/UN0305.md): Unity に付属するコンパイラが対応していない機能 (Vulkan の `Wave…` など)
- [HL0703](../../rules/HL0703.md): `#pragma target` と `#pragma require` で決まるシェーダーモデルが対応していない機能

## Unity のコンパイル結果との比較

2022.3・6.3・6.6 の Unity Editor で、DX11・DX12・Vulkan 向けにコンパイルした結果と比較しています。
比較の方法と結果は [tools/oracles/README.md](../../../tools/oracles/README.md) にあります。

### まだ見つけられないもの

Unity でエラーになるもののうち、次のものはまだ報告しません。

- DXC が Vulkan 向けに生成したコード (SPIR-V) の検証の誤り。`firstbitlow` に 64 ビットの値を渡した場合など、DXC の変換の不具合によるものです
- 構造体と定数バッファの中に宣言したサンプラーの名前と、`Texture1D`
- コンピュートシェーダーの Vulkan だけの誤り。比較に使用した記録は DX11・DX12 だけです
- 解析する構成の上限 (`--max-symbol-variants`) を超えて、解析しなかったキーワードの組み合わせだけで起きる誤り ([CF0102](../../rules/CF0102.md))
- Metal・OpenGL・コンソール機のコンパイラだけの誤り

## 設定ファイルの例

```yaml
version: 1
environment: unity        # 省略してもよい
unity:
  profile: urp
  project: .
  # generated: .shaderlyn/unity   # Library と Unity Editor が存在しないマシンで解析するとき
```

テンプレートが [samples/environments/unity](../../../samples/environments/unity/) にあります。
