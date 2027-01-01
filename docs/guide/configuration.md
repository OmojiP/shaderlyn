# 設定

`.shaderlyn.yaml` に、プロジェクト全体の解析の設定（重要度の変更、探索パス、定義済みマクロなど）を書くためのページです。

設定ファイル以外の設定も後ろにまとめています。

# 設定ファイル `.shaderlyn.yaml`

解析するファイルごとに、そのファイルから上位のフォルダーをたどり、最も近い設定ファイルを使用します (VS Code 拡張も同じです)。
フォルダーごとに設定ファイルを置くと、そのフォルダー以下のファイルにのみ適用されます。

`--config <パス>` で明示的に指定することも、`--no-config` で探索を止めることもできます。

## 例

Unity の例です。汎用の HLSL・Unreal の例は、環境ごとのテンプレート ([samples/environments](../../samples/environments/)) にあります。

```yaml
version: 1

unity:
  profile: urp
  project: .         # Unity プロジェクトのルート。--unity-project と同じ

include-paths:
  - Assets/ShaderLibrary

defines:
  - _NORMALMAP
  - SHADER_API_D3D11=1

rules:
  SL1001: error      # 対応する宣言が存在しないプロパティはエラー扱いにする
  SL1004: none       # 未使用プロパティの指摘は使用しない
  COOK0030:
    severity: warning
    options: { maxParameters: 4 }   # options を読み取る自作ルールへの設定
```

## キーの一覧

| キー            | 内容                                                            |
| --------------- | --------------------------------------------------------------- |
| `version`       | 設定ファイルのバージョン。現在は `1`                                    |
| `environment`   | 解析する環境。`unity` (既定) / `hlsl` (DXC で直接コンパイルする汎用の HLSL) / `unreal` / `glsl` / `godot` / `slang` / `wgsl` |
| `unity`         | Unity の環境の設定 ([下記](#unity))                             |
| `unreal`        | Unreal Engine の環境の設定 ([下記](#unreal))                    |
| `hlsl`          | 汎用の HLSL 環境の設定 ([下記](#hlsl))                          |
| `glsl`          | GLSL の設定 ([下記](#glsl))                                     |
| `godot`         | Godot の設定 ([下記](#godot))                                   |
| `slang`         | Slang の設定 ([下記](#slang))                                   |
| `symbols`       | 構成を切り替えるシンボル。汎用の HLSL 環境で使用する ([下記](#symbols)) |
| `units`         | コンパイル単位。汎用の HLSL 環境で使用する ([下記](#units))         |
| `include-paths` | `#include` の追加探索パス。設定ファイルからの相対で解決されます。ここに書いたパスと、設定ファイルを置いたフォルダーは、`#include` で読み込んでよい範囲に入ります ([`#include` で読み込む範囲](cli-usage.md#include-で読み込む範囲)) |
| `defines`       | 定義済みマクロ。`NAME` または `NAME=VALUE`。値を書かない `NAME` は、HLSL では `1`、GLSL と Slang では空のマクロです (DXC・glslang・slangc の `-D` と同じ) |
| `rules`         | ルール ID ごとの重要度とオプション                              |
| `report`        | 出力する指摘の重要度。出力形式ごとに変更できます ([下記](#report)) |

## unity

Unity の環境だけで使用する設定です。

| キー      | 内容                                                                                          |
| --------- | --------------------------------------------------------------------------------------------- |
| `profile` | レンダーパイプライン: `urp` / `brp` / `hdrp`。`--profile` の指定が優先されます。書いていない場合は、プロジェクトの `Packages/manifest.json` に HDRP があり URP が存在しなければ `hdrp`、それ以外は `urp` |
| `project` | Unity プロジェクトのルート。設定ファイルからの相対で解決されます。`--unity-project` の指定が優先されます |
| `editor`  | Unity Editor のデータフォルダー。`--unity-editor` の指定が優先されます                            |
| `generated` | `--unity-generate` で生成したファイルのフォルダー。設定ファイルからの相対で解決されます。プロジェクトの `Library/PackageCache` と、プロジェクトと同じバージョンの Unity Editor が見つからないときに、代わりにここから読み込みます。`project` を指定しなくても読み込みます ([CI で Library を使用せずに解析する](environments/unity.md#library-と-unity-editor-が存在しないマシンで解析する)) |
| `version` | Unity のバージョン (`6.3` / `6000.3.0f1` / `2022.3` など)。書いていない場合は、プロジェクトの `ProjectSettings/ProjectVersion.txt` から取得します |
| `platforms` | シェーダーをビルドするプラットフォームの並び: `windows` / `macos` / `android` / `ios`。書いていない場合は、すべてのプラットフォームを解析します。`[windows]` のように絞ると、ほかのプラットフォームだけのマクロ (`SHADER_API_MOBILE` など) の分岐は検査しません。解析時間は、Windows だけの場合の 1.2〜1.8 倍です (URP・HDRP で測定) ([プラットフォームと設定のマクロ](environments/unity.md#プラットフォームと設定のマクロ)) |
| `graphics-apis` | シェーダーをコンパイルするグラフィックス API の並び: `dx11` / `dx12` / `vulkan` / `metal` / `gles3` / `glcore`。並びは Windows の API です (`metal` は macOS として扱います)。`android: [vulkan]` のように、プラットフォームごとにも指定できます。書いていない場合は、プロジェクトのそのプラットフォーム向けの設定から取得し、それも存在しなければ Unity の既定 (Windows は `[dx11, dx12]`、Android は `[vulkan, gles3]`、macOS と iOS は `[metal]`)。`SHADER_API_VULKAN` や `UNITY_PLATFORM_ANDROID`・`SHADER_API_MOBILE` などを `defines` / `--define` で定義した場合は、その API やプラットフォームの組だけを解析します。2 つ以上の API の `SHADER_API_*` の分岐は、API ごとに検査します ([条件付きコンパイル](conditional-compilation.md#31-条件式を解析する)) |
| `shader-compiler-backend` | Shader Compiler Backend (Unity 6.6 から): `fxc` / `dxc`。`dxc` は DX11 以外の API を DXC にします。書いていない場合は、プロジェクトのビルドプロファイルから取得します |

### シェーダーのコンパイラ

Unity は既定で FXC を使用し、次の場合にパス (コンピュートシェーダーはカーネル) を DXC (HLSL 2018) でコンパイルします。
Shaderlyn はパスごと・API ごとにどちらでコンパイルされるかを決め、使用できる構文をそれで判断します。

- `#pragma use_dxc` (API を書けばその API だけ)
- DXC が必要な `#pragma require` (`int64` / `native16bit` / ウェーブの命令など 12 個。`inlineraytracing` は 6.4 から)
- `multi_compile` の `UNITY_DEVICE_SUPPORTS_NATIVE_16BIT` / `UNITY_DEVICE_SUPPORTS_INLINE_RAY_TRACING` が有効な構成
  (コンピュートシェーダーでは `UNITY_DEVICE_SUPPORTS_WAVE_*` も)
- Unity 6.6 で Shader Compiler Backend を DXC にした API

判定は Unity のバージョンで変わります (`use_dxc dx12` は 6.6 から適用される、6.5 以前の `use_dxc` は DX11 も DXC にするなど)。
バージョンが不明なときは、どのバージョンの結果も並べます。
読み込んだ設定は `--env` の「シェーダーのコンパイラ」に表示されます。

`#pragma` はコードブロックと `HLSLINCLUDE` に直接書いたものを解析します。
include ファイル内の `use_dxc` / `require` は Unity 2022.3 だけで有効なため、2022.3 (またはバージョンが不明な場合) に限って読み込みます。
その場合 `#if` は評価せず、書かれた `#include` をすべてたどります。

ShaderProbePack で実測した 2022.3〜6.6 (10 プロジェクト、DX11 / DX12 / Vulkan) の 5980 の組み合わせと判定が一致することを確認しています。

節の外に記述した `profile` (v0.1 の書き方) も読み込みますが、`unity:` の下へ移すよう警告 (`TOOL0003`) を表示します。
既定の `--error-on warning` では、この警告でも終了コードが `1` になります（[0.1 から 0.2 へ移行する](migration-0.2.md#設定ファイル)）。
両方に記述した場合は `unity:` の下の値を使用します。

ほかの環境では `unity:` の節を読みません。`--profile` / `--unity-project` / `--unity-editor` をほかの環境で指定するとエラーになります。

## hlsl

`environment: hlsl` で使用する設定です。

| キー      | 内容                                                                 |
| --------- | -------------------------------------------------------------------- |
| `compiler` | コンパイラ: `dxc` (既定) / `fxc`。`fxc` のときは `version` を使用せず、DXC のマクロも定義しません |
| `version` | HLSL の言語のバージョン (DXC の `-HV`): `2016` / `2017` / `2018` / `2021` (既定) / `202x`。`202x` は DXC 1.10 の確定前の次のバージョンで、`__HLSL_VERSION` を 2029 として定義します。DXC 1.8 は `2015` をコンパイルできないので受け付けません |
| `dxc` | DXC の場所。DXC のフォルダー・dxc の実行ファイル・dxcompiler のどれかを書きます。`--dxc-generate` が組み込みのヘッダを取り出す元にします。省略すると PATH の dxc を使用します |
| `generated` | `--dxc-generate` で DXC の組み込みのヘッダを書き出したフォルダー。取り込みを探す場所の最後に加えます |
| `enable-16bit-types` | 16 ビットの型を使用する (DXC の `-enable-16bit-types`)。`true` で `__HLSL_ENABLE_16_BIT=1` を定義します。既定は `false`。`compiler: fxc`、`version` が `2018` より前、`units:` の `target` がシェーダーモデル 6.2 より前のときは使用できず、`TOOL0003` を報告します (DXC が受け付けないため) |
| `payload-qualifiers` | レイトレーシングのペイロードに `[raypayload]` とアクセス修飾子を必須にする (DXC の `-enable-payload-qualifiers`)。`false` は `-disable-payload-qualifiers` に当たります。省略すると、DXC と同じく、シェーダーモデル 6.7 以上で必須にします ([HL0402](../rules/HL0402.md)) |
| `default-linkage` | ライブラリ (`lib_6_x`) の既定のリンケージ (DXC の `-default-linkage`): `internal` (既定) / `external`。`external` では、`export` を付けていない関数も外部へ公開するものとして検査します。`static`・`inline` の関数とテンプレートは除きます。`target` が `lib_6_x` そのものの場合は、DXC と同じく常に `external` です |
| `backwards-compatibility` | 互換モード (DXC の `-Gec`、FXC の `/Gec`) でコンパイルする。`true` で、定数バッファの変数への書き込みを報告しません ([HL0505](../rules/HL0505.md))。既定は `false` |

使用できる構文はコンパイラと HLSL のバージョンで決まります ([HL0003 の表](../rules/HL0003.md#対象の環境))。

汎用の HLSL 環境は、DXC が定義するマクロ (`__HLSL_VERSION`、`__SHADER_TARGET_STAGE`、`__SHADER_TARGET_MAJOR`、
`__SHADER_TARGET_MINOR`、`__SHADER_STAGE_PIXEL` などのステージの番号、`__hlsl_dx_compiler`) を定義します。
ターゲットで決まるものは `units:` の `target` から決めます。同じ名前を `defines` で定義した場合は、`defines` の値が優先されます。

フォルダーを指定した場合は `.hlsl` を探します。`.hlsli` は取り込まれる断片なので、明示的に指定した場合に限り解析します。

## glsl

GLSL のファイルで使用する設定です。

| キー | 内容 |
| ---- | ---- |
| `compiler` | コンパイラ: `glslang` (glslangValidator) / `glslc` (shaderc) |
| `target` | コンパイル先。`vulkan` / `vulkan1.0` ～ `vulkan1.4` / `opengl` を指定します (glslang の `--target-env`) |
| `spirv` | 生成する SPIR-V のバージョン (`1.0` ～ `1.6`) |
| `auto-map-locations` | コンパイラに入力・出力の `location` を割り当てさせるかどうか |
| `auto-map-bindings` | コンパイラに uniform・buffer の `binding` を割り当てさせるかどうか |

`compiler` を省略すると、`glslc` と同じに扱います。今は、コンパイラで結果が変わるのは `#include` だけです。glslc はファイルの最初で `GL_GOOGLE_include_directive` を有効にするので、`glslc` と省略したときは拡張を書かない `#include` も誤りにしません。
`glslang` を指定すると、glslangValidator と同じく、`GL_GOOGLE_include_directive` か `GL_ARB_shading_language_include` を有効にする前の `#include` を [GL0003](../rules/GL0003.md) にします。
どのコンパイラでも、`#extension GL_GOOGLE_include_directive : disable` で無効にした後ろの `#include` は誤りです。

`target` を省略すると、コンパイル先は不明として扱います。そのため、Vulkan と OpenGL のどちらかでしか使用できない書き方も誤りにしません。

`spirv` を省略すると、`target` に指定した Vulkan のバージョンから決めます。対応は `vulkan1.0` が `1.0`、`vulkan1.1` が `1.3`、`vulkan1.2` が `1.5`、`vulkan1.3` と `vulkan1.4` が `1.6` です (glslang と同じ)。`target: opengl` と `spirv` を併記すると、OpenGL 向けの SPIR-V を生成します (glslang の `-G`)。

`auto-map-locations` と `auto-map-bindings` は、既定では `false` です。`true` にすると、SPIR-V を作るときにそれぞれ `location` と `binding` を省略しても [GL0104](../rules/GL0104.md) を報告しません。

対応するオプションは次のとおりです。

| 設定 | glslang | glslc |
| --- | --- | --- |
| `auto-map-locations` | `--auto-map-locations` | `-fauto-map-locations` |
| `auto-map-bindings` | `--auto-map-bindings` | `-fauto-bind-uniforms` |

`target` が Vulkan の場合は、glslang の `-V` と同じく `VULKAN` を `100` に定義し、組み込みの関数と変数を Vulkan のものから取得します。
`opengl` に `spirv` を付けると `GL_SPIRV` を `100` に定義します。
`target: vulkan` だけではバージョンを特定できないので、SPIR-V のバージョンで決まる検査をしません。

```yaml
glsl:
  target: vulkan1.3   # glslang -V --target-env vulkan1.3 でコンパイルする
```

## godot

Godot のシェーダー (`.gdshader` / `.gdshaderinc`) で使用する設定です。

| キー | 内容 |
| ---- | ---- |
| `project` | Godot のプロジェクトのフォルダー (`project.godot` のあるフォルダー)。設定ファイルからの相対で解決されます |
| `renderer` | レンダラー。`forward_plus` / `mobile` / `gl_compatibility` を指定します (Godot のプロジェクトの設定 `rendering/renderer/rendering_method` と同じ名前) |

`project` を省略すると、解析するファイルから上へ辿って最初に見つけた `project.godot` のフォルダーを使用します。
このフォルダーが `res://` の根になり、`#include "res://shaders/common.gdshaderinc"` をここから探します。プロジェクトの中のファイルは、`../` で上がる相対パスでも取り込めます。

`renderer` を省略すると、`project.godot` の `rendering/renderer/rendering_method` を使用します。それも存在しなければ Godot の既定の Forward+ です。
レンダラーは次のものを変えます。

- プリプロセッサの `CURRENT_RENDERER` の値 (`RENDERER_FORWARD_PLUS` は 2、`RENDERER_MOBILE` は 1、`RENDERER_COMPATIBILITY` は 0)
- Compatibility で使用できない high-end の組み込み関数と、Forward+ でだけ使用できる `hint_normal_roughness_texture` ([GD0001](../rules/GD0001.md))
- varying の数の上限 ([GD0104](../rules/GD0104.md))

`project.godot` の `rendering_method.mobile` と `rendering_method.web` (書き出し先ごとの設定) は読みません。書き出し先のレンダラーで検査したいときは `renderer` を指定してください。

```yaml
godot:
  renderer: gl_compatibility   # Web 向けに Compatibility で検査する
```

## slang

Slang のファイル (`.slang`) で使用する設定です。

| キー | 内容 |
| ---- | ---- |
| `target` | コンパイル先。`spirv` / `glsl` / `hlsl` / `dxil` / `metal` / `wgsl` / `cuda` / `ptx` / `cpp` / `torch` を指定します (slangc の `-target`) |
| `version` | 言語のバージョン。`2018` / `2025` / `2026` / `202a` / `202b` / `202c` / `legacy` / `latest` を指定します (slangc の `-std`)。既定は `2018` です。`#language` を書いたファイルでは、その指定を優先します |
| `unscoped-enums` | `true` の場合は、どの列挙型の列挙子も型の名前で修飾せずに書けるものとします (slangc の `-unscoped-enum`)。既定は `false` で、`[UnscopedEnum]` を付けた列挙型だけです |
| `allow-glsl` | `true` の場合は、GLSL の関数・型・変数の名前 (`mix`・`vec3`・`gl_FragCoord` など) を、`import glsl;` と `#version` を書かないファイルでも使用できるものとします (slangc の `-allow-glsl` と `-lang glsl`)。既定は `false` で、その名前を [CF0310](../rules/CF0310.md) にします |
| `experimental-features` | `true` の場合は、実験中のモジュール (`slang.neural`・`slang.numerics`・`slang.functional`・`experimental.workgraph`) を import できるものとします (slangc の `-experimental-feature`)。既定は `false` で、その import を [SG0362](../rules/SG0362.md) にします |
| `generic-entry-points` | `true` の場合は、ジェネリックのエントリポイント (`void main<T>(…)`) を、型引数を決めるもの (slangc の `-specialize` か `-entry main<Foo>`、Slang の API の `specialize`) として通します。ファイル全体のジェネリックの仮引数 (`type_param`) の型引数も、同じく決めるものとします。既定は `false` で、型引数を決めない slangc と同じく [SG0358](../rules/SG0358.md) にします |
| `capabilities` | コンパイル先に追加する能力の並び (slangc の `-capability`)。`spvDescriptorHeapEXT` と `spvBindlessTextureNV` を指定すると、`ResourceDescriptorHeap` の要素のうち、その能力では変換できないものを [SG0413](../rules/SG0413.md) にします。ほかの名前は、検査に影響しません |

`target` を省略すると、GPU のコンパイル先 (SPIR-V や HLSL) とみなします。
`cpp` / `cuda` / `ptx` を指定すると、GPU のコンパイル先でだけ誤りになる書き方 (`StructuredBuffer` に資源を含む構造体を格納するなど。[SG0404](../rules/SG0404.md)) を報告しません。`metal` も、`StructuredBuffer` に資源を含む構造体を格納することを報告しません (slangc と同じ)。
`target` を指定すると、そのコンパイル先で使用できない組み込みの関数と型、`[require(…)]` の関数の使用も報告します ([SG0703](../rules/SG0703.md))。

```yaml
slang:
  target: cuda          # slangc -target cuda でコンパイルする
  version: 2026         # slangc -std 2026 でコンパイルする
  unscoped-enums: true  # slangc -unscoped-enum でコンパイルする
  allow-glsl: true      # slangc -allow-glsl でコンパイルする
  experimental-features: true  # slangc -experimental-feature でコンパイルする
  generic-entry-points: true   # エントリポイントの型引数を slangc -specialize か Slang の API で決める
  capabilities:                # slangc -capability spvDescriptorHeapEXT でコンパイルする
    - spvDescriptorHeapEXT
```

`[shader("…")]` を書かずに、slangc の `-entry` と `-stage` でエントリポイントを選ぶ場合は、[units](#units) に `entry` と `stage` を書きます。
ステージの分かるエントリポイントでは、システム値のセマンティクス ([CF0302](../rules/CF0302.md)) や、そのステージで使用できない機能 ([SG0365](../rules/SG0365.md)) を検査します。

```yaml
units:
  - files: shaders/**/*.slang
    entry: computeMain   # slangc -entry computeMain
    stage: compute       # slangc -stage compute
```

## unreal

`environment: unreal` で使用する設定です。コンパイル単位と構成を切り替えるシンボル (パーミュテーション) は、汎用の HLSL と同じく `units:` と `symbols:` に書きます。
コンパイラと言語のバージョンは `hlsl: compiler` / `hlsl: version` で変えられます (Unreal の既定は DXC で、バージョンはエンジンの設定に従います)。

| キー            | 内容                                                                                   |
| --------------- | -------------------------------------------------------------------------------------- |
| `engine`        | エンジンのフォルダー (`…/UE_5.4/Engine`)。`/Engine` を `Shaders` の下に割り当てます。書かなければ、解析するファイルから探します ([エンジンとプロジェクトの場所](environments/unreal.md#エンジンとプロジェクトの場所)) |
| `project`       | プロジェクトのフォルダー。`/Project` を `Shaders` の下に割り当てます。書かなければ、上のフォルダーの `.uproject` から探します |
| `generated`     | `--unreal-generate` で C++ から作ったフォルダー。`/Engine/Generated` に割り当てます ([環境ごとの使用方法](environments/unreal.md#c-から生成されるファイルを作る)) |
| `virtual-paths` | そのほかの仮想パスの割り当て (`/Plugin/MyPlugin: Plugins/MyPlugin/Shaders`)            |
| `shader-platform` | 解析するシェーダープラットフォーム。`PCD3D_SM6` (PC の Direct3D 12。既定) か `VULKAN_SM6` (PC の Vulkan)。`[PCD3D_SM6, VULKAN_SM6]` のように複数を指定できます ([シェーダープラットフォーム](environments/unreal.md#シェーダープラットフォーム)) |
| `permutations`  | `true` で、`generated` に生成したパーミュテーションの組を、構成を切り替えるシンボルにします (既定は `false`) |

```yaml
environment: unreal
unreal:
  engine: C:/Program Files/Epic Games/UE_5.4/Engine
  project: .
  virtual-paths:
    /Plugin/MyPlugin: Plugins/MyPlugin/Shaders
symbols:
  - name: PERMUTATION_HIGH_QUALITY   # SHADER_PERMUTATION_BOOL は 0 か 1 で定義される
    values: [0, 1]
units:
  - files: Shaders/**/*.usf
    entry: MainPS
    target: ps_6_6
```

- フォルダーを指定した場合は `.usf` を探します。`.ush` は明示的に指定した場合に限り解析します
- ビルドのときにエンジンが生成するファイル (`/Engine/Generated/…`) は、`generated` が存在しなければ解決できません。その `#include` は誤りとして報告しませんが、
  中身 (uniform buffer などの宣言) が不明なため、宣言が存在しないことを根拠にする検査 (CF0301 / CF0310 など) は行いません (UE0001 / UE0002 で伝えます)。
  欠けているのが uniform buffer の宣言だけの場合は、呼び出しの引数の検査 (CF0401 / CF0402) は行います ([Unreal Engine「生成ファイルが存在しない場合」](environments/unreal.md#生成ファイルが存在しない場合))
- シェーダーコンパイラが定義するマクロは、`shader-platform` に合わせて定義します。Direct3D 12 では `COMPILER_HLSL=1` / `COMPILER_DXC=1` / `SM6_PROFILE=1`、
  Vulkan では `COMPILER_VULKAN=1` / `COMPILER_HLSLCC=1` / `VULKAN_PROFILE_SM6=1` などです。
  `shader-platform` を変更した場合は、`--unreal-generate` で `generated` を再生成してください。
  プロジェクトのプラットフォームと合わないときは `defines` で上書きしてください
- パーミュテーションは、既定では C++ から読みません。`SHADER_PERMUTATION_BOOL` / `SHADER_PERMUTATION_INT` に合わせて `symbols:` に書いてください
- `permutations: true` にすると、`--unreal-generate` が C++ から読み取ったパーミュテーションを、構成を切り替えるシンボルにします。
  生成のときは、値の組ごとに `ShouldCompilePermutation` / `RemapPermutation` / `ModifyCompilationEnvironment` を解析し、
  コンパイルされない組を除きます。組で値の変わる定義 (`SetDefine`) とフラグ (`CFLAG_AllowRealTypes` など) は、構成を切り替えるシンボルにして、同時には現れない値の組を記録します。
  プラットフォームを問う関数は `shader-platform` のプラットフォームとして答えます。複数を指定した場合は、プラットフォームごとに生成します。解析できなかった式があれば、その組は除きません。
  エントリポイントとステージが同じでも、定義するものが違うクラスは別のコンパイル単位にします

## symbols

構成を切り替えるシンボルを宣言します。Unity の `#pragma multi_compile` に当たるもので、宣言したシンボルの構成ごとにコードを解析します。
Unity の環境では使用しません (`#pragma` から取得します)。

```yaml
symbols:
  - name: QUALITY
    values: [0, 1, 2]          # 値を持つシンボル。先頭が既定の値
  - name: USE_FOG              # values を省略すると「定義されているか・いないか」
  - one-of: [MODE_A, MODE_B]   # 同時には有効にならず、どれか 1 つは有効
  - at-most-one: [FX_A, FX_B]  # 同時には有効にならない
```

値を持つシンボルは、`#if QUALITY == 2` / `#if QUALITY >= 1` / `#if QUALITY` を値ごとに区別して解析します。
指摘には `QUALITY == 2 のとき` のように、その値を添えます。

## units

コンパイル単位を書きます。1 つのファイルに複数の単位を当てられます (頂点シェーダーとピクセルシェーダーを 1 つのファイルに書く場合など)。
どの単位にも当てはまらないファイルは、ファイル全体を 1 つの単位にし、`symbols:` のすべてを、構成を切り替えるシンボルにして解析します。

```yaml
units:
  - files: Shaders/**/*.hlsl   # 設定ファイルからの相対の glob
    entry: MainPS              # この名前の関数が存在しなければ CF0301
    target: ps_6_6             # DXC の -T と同じ書き方
    defines: [USE_FOO=1]       # この単位でだけ定義するマクロ
    symbols: [QUALITY]         # この単位で使用する、構成を切り替えるシンボル。省略するとすべて
```

Slang のファイルでは、`entry` と `stage` (slangc の `-stage` と同じ名前。`vertex` / `fragment` / `compute` / `geometry` / `hull` / `domain` / `mesh` / `amplification` など) だけを参照します。
ファイル全体を 1 つの単位にすることは変わらず、当てはまる単位のエントリポイントをすべて持ちます。レイトレーシングのステージは、まだ検査に使用しません。

## rules

2 通りの書き方があります。重要度は `none` / `info` / `warning` / `error` のいずれかで、
`none` はそのルールを無効にします。

```yaml
rules:
  SL1003: error

  COOK0030:
    severity: warning
    options: { maxParameters: 4 }
```

どのルールにも存在しない ID を書くと、その行に TOOL0003 (警告) を表示します。その設定は適用されません。
ID の一覧は `shaderlyn --list-rules` で表示できます (自作のルールも含みます)。

### 正規表現でまとめて指定する

キーを `/` で囲むと、ルール ID の正規表現になります。接頭辞ごとにまとめて重要度を変えるときに使用します。

```yaml
rules:
  /SL.*/: error          # ShaderLab の指摘はすべて error
  SL1003: warning        # ID をそのまま書いた設定は、正規表現より優先します
  "/(CF|UN)03[0-9]{2}/": none
```

- ID の**全体**と一致した場合にだけ適用されます。`/SL/` は `SL0001` に当たりません (`/SL.*/` と書きます)。大文字と小文字は区別しません
- ID をそのまま書いた設定が優先されます。複数の正規表現が一致する場合は、後に書いたものが適用されます
- `:` や空白、`#`、`{` などを含む式は `"…"` で囲んでください
- 指定できるのは重要度だけです (`options` は指定できません)

### options

`options` はルールごとの設定値で、閾値の変更などに利用できます。

オプションを自作ルールで使用する方法：[ルールの実例集](../custom-rules/cookbook.md#設定ファイルの-options-から閾値を受け取る)

> 現在、組み込みルールにはオプションを使用するものはありません。

どのオプション名を読み取るかはルールの説明に書かれています。

## report

`min-severity` に書いた重要度以上の指摘だけを出力します。`info` / `warning` / `error` のいずれかです。
すべての形式に同じ値を書くことも、形式 (`text` / `json` / `sarif` / `github`) ごとに書くこともできます。
形式別に設定した場合、設定を省略した形式ではすべての指摘を出力します。

```yaml
report:
  min-severity: warning      # すべての形式

report:
  min-severity:              # 形式ごと
    text: error              # ローカルではエラーだけを表示
    sarif: info              # Code Scanning にはすべて送る
```

- 絞り込む対象は出力だけです。終了コードは、出力しなかった指摘も含めて `--error-on` で決まります。
  表示を絞ったことで CI の合否は変わりません
- テキストの最後の行に、出力しなかった件数を「(重要度で絞り、ほかに 3 件を出力していません)」のように添えます
- 設定ファイルの誤り (`TOOL0003` など) は絞りません
- `--annotate` で出力する注釈には `github` の値を使用します
- ベースラインの出力 (`--write-baseline`) では、絞り込まずにすべての指摘を記録します
- コマンドラインの `--min-severity` は、どの形式でもこの設定より優先します

`include-trace` は、共通のヘッダの中の指摘に、どのシェーダーのどの Pass から取り込んだかの経路をどこまで添えるかです。
`first` (既定。最初の 1 本と、ほかの本数) / `all` / `none` のいずれかです
([ヘッダの指摘がどこから来たか](cli-usage.md#ヘッダの指摘がどこから来たか--include-trace))。
コマンドラインの `--include-trace` が優先します。

```yaml
report:
  include-trace: all
```

## 設定の誤りの報告

設定ファイルに書かれた認識できないキーは `TOOL0003` として報告されます。

```
.shaderlyn.yaml(8:1): warning TOOL0003: 設定に指定できないキー 'banned-symbol' があります。
```

次のものも報告されます。

- 字下げにタブを使用している
- 同じキーが 2 回書かれている
- 閉じられていない括弧や引用符
- 解釈できない重要度の綴り
- このツールより新しい `version`
- `symbols:` / `units:` の書き誤り (解析できない `target`、宣言していないシンボルの名前など)
- Unity の環境で `symbols:` / `units:` を書いている

問題があっても読み込みは失敗せず、読み込めた範囲は適用されます。

## コマンドラインとの優先順位

コマンドラインの指定は設定ファイルより優先されます。

# 設定ファイル以外の設定

## 抑制コメント

設定ファイルではなくコードに書く抑制もあります。意図してそう書いている箇所だけを抑制するときに使用します。

| 書き方                                                 | 効果                         |
| ------------------------------------------------------ | ---------------------------- |
| `// shaderlyn-disable-next-line ID`                    | 次の 1 行だけ                |
| `// shaderlyn-disable-line ID`                         | その行だけ（行末に書く）     |
| `// shaderlyn-disable ID` … `// shaderlyn-enable ID`   | 挟んだ範囲                   |
| `// shaderlyn-disable-file ID`                         | ファイル全体（どこでもよい） |

```hlsl
// shaderlyn-disable-next-line SL1003 移行中のため (#1234)
half _Color;

Cull Sideways // shaderlyn-disable-line SL1021

// shaderlyn-disable SL1020
...
// shaderlyn-enable SL1020

// shaderlyn-disable-file UN0301
```

ルール ID を省略するとすべてのルールが対象になります。ID はカンマまたは空白で区切って複数書けます。
ID の後ろのコメントは解析されません。

抑制は ShaderLab、埋め込み HLSL、`#include` したヘッダのいずれでも同じように書けます。

## ベースライン

既存プロジェクトへ導入するときに、今ある指摘を凍結して新しく混入したものだけを報告させる仕組みです。
設定ファイルではなくコマンドラインで指定します。手順は [CLI の使用方法 6. ベースライン](cli-usage.md#6-ベースライン) にあります。

---

## 関連

- [CLI の使用方法](cli-usage.md) — コマンドラインでの指定
- [ルール](../rules/README.md) — 重要度を変えるルールの ID
- [トラブルシューティング「設定ファイル」](troubleshooting.md#設定ファイル)
