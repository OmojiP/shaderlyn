# Unreal Engine

`environment: unreal` で、Unreal Engine の `.usf` / `.ush` を解析します。フォルダーを指定すると `.usf` を探します。エンジン本体が存在しなくても動きます。
`environment` を書いていない場合も、`.usf` / `.ush` は Unreal Engine の環境で解析します ([環境の選び方](../environments.md#環境の選び方))。
`/Engine/...` と `/Project/...` の取り込みは、設定ファイルに場所を書かなくても、解析するファイルから見つけたエンジンとプロジェクトで解決します ([エンジンとプロジェクトの場所](#エンジンとプロジェクトの場所))。

ほかの環境と共通の使用方法は [CLI の使用方法](../cli-usage.md)、設定ファイルのキーは [設定](../configuration.md#unreal) にあります。

## 目次

- [エンジンとプロジェクトの場所](#エンジンとプロジェクトの場所)
- [設定ファイル](#設定ファイル)
- [生成ファイルが存在しない場合](#生成ファイルが存在しない場合)
- [解析時の前提](#解析時の前提)
- [C++ から生成されるファイルを作る](#c-から生成されるファイルを作る)
- [エンジンのコンパイル結果との比較](#エンジンのコンパイル結果との比較)

## エンジンとプロジェクトの場所

設定ファイルに `unreal: engine` / `unreal: project` を書いていない場合は、解析するファイルから探します。書いた場合は、書いたほうを使用します。

1. **ファイルがエンジンの中にある場合:** エンジンの `Engine` フォルダーの中のファイル (`Engine/Shaders/…` と、エンジンのプラグインの `Engine/Plugins/…/Shaders/…`) の場合は、その `Engine` をエンジンにします。
   `Engine/Build/Build.version` と `Engine/Shaders/Public/Platform.ush` があるフォルダーだけを、エンジンとみなします。プロジェクトは探しません。
2. **上のフォルダーに `.uproject` がある場合:** そのフォルダーをプロジェクトにし、`.uproject` の `EngineAssociation` からエンジンを決めます。
   - 空の場合: プロジェクトを含むエンジンの木 (エンジンのソースの中のプロジェクト)
   - `5.5` のようなバージョンの場合: その PC にインストールしたエンジン (Epic Games Launcher の記録とレジストリ。Linux・macOS は `Install.ini`)
   - `{GUID}` の場合: ソースからビルドして登録したエンジン (Windows はレジストリ、Linux・macOS は `Install.ini`)

   同じフォルダーに `.uproject` が複数ある場合は、どれか決められないので使用しません。

`.uproject` を探すときは、CLI では止めずに上のフォルダーへたどり、エディタ (言語サーバー) ではワークスペースのルートまでたどります。
エンジンの中のファイルかどうかは、取り違えが起きないので、エディタでもワークスペースのルートより上まで見ます (エンジンのプラグインのフォルダーを開いた場合など)。
どう決めたかは `--env` に表示します。インストールしたエンジンで決まる場合は PC によって結果が変わるので、CI では `unreal: engine` を書くことを勧めます。

## 設定ファイル

```yaml
version: 1
environment: unreal

unreal:
  engine: C:/Program Files/Epic Games/UE_5.4/Engine   # /Engine を Engine/Shaders に割り当てる
  project: .                                          # /Project を Shaders に割り当てる
  virtual-paths:
    /Plugin/MyPlugin: Plugins/MyPlugin/Shaders

symbols:
  - name: PERMUTATION_HIGH_QUALITY    # SHADER_PERMUTATION_BOOL は 0 か 1 で定義される
    values: [0, 1]

units:
  - files: Shaders/**/*.usf
    entry: MainPS
    target: ps_6_6
```

- **パーミュテーションは、既定では C++ から読みません。** `SHADER_PERMUTATION_BOOL` / `SHADER_PERMUTATION_INT` に合わせて `symbols:` に書いてください。
  `unreal: permutations: true` にすると、`--unreal-generate` が C++ から読み取ったパーミュテーションを、構成を切り替えるシンボルにします ([下記](#c-から生成されるファイルを作る))
- コンパイラと言語のバージョンは、汎用の HLSL と同じ表に従います ([汎用の HLSL「コンパイラと言語のバージョン」](hlsl.md#コンパイラと言語のバージョン))

テンプレートとサンプルが [samples/environments/unreal](../../../samples/environments/unreal/) にあります。

## 生成ファイルが存在しない場合

ビルド時にエンジンが生成するファイル (`/Engine/Generated/…`) は、生成していないと解決できません。該当する `#include` はエラーとして報告しませんが、
uniform buffer などの宣言も読み取れないため、宣言の有無を調べる検査 (CF0301 / CF0310 など) を行いません。この状態は UE0001 (情報) で知らせます。
型の誤りなど、取り込んだ先の宣言を必要としない検査は行います。

関数呼び出しの引数を調べる検査 (CF0401 / CF0402) は、欠けているファイルに関数宣言が含まれないと分かっている場合に行います。たとえば、欠けているのが uniform buffer の宣言 (`GeneratedUniformBuffers.ush` / `UniformBuffers/…`) だけの場合は、検査します。

- `GeneratedInstancedStereo.ush` は `GetPrimaryView` など 3 つの関数だけを宣言するため、これらの関数呼び出しは検査しません
- `Material.ush` / `VertexFactory.ush` を取り込むシェーダーでは、関数の宣言が欠けている可能性があるため、引数の検査を行いません

uniform buffer の宣言や `Material.ush` / `VertexFactory.ush` の代わりとなるファイルは、エンジンの C++ とシェーダーから作れます ([下記](#c-から生成されるファイルを作る))。

## 解析時の前提
- エディタがプロジェクトの `Intermediate/ShaderAutogen/<プラットフォーム>` に生成する GBuffer の取り込み
  (`/Engine/Generated/ShaderAutogen/AutogenShaderHeaders.ush`) は、そのフォルダーがあれば読み込み、エンジンと同じく `GBUFFER_REFACTOR=1` を定義します。
  エディタで一度プロジェクトを開くと作られます。存在しない場合は、`GBUFFER_REFACTOR=0` の分岐を解析します
- マテリアルのシェーダーには、エンジンと同じく `IS_MATERIAL_SHADER=1` を定義します
- シェーダーコンパイラのマクロは、[シェーダープラットフォーム](#シェーダープラットフォーム)に合わせて定義します。既定の Direct3D 12 では `COMPILER_HLSL=1` / `COMPILER_DXC=1` / `SM6_PROFILE=1` です。
  ほかのプラットフォームに合わせるときは `defines` で上書きしてください
- **言語のバージョンは、エンジンの設定に合わせてシェーダーごとに決めます。** エンジンはプラットフォームの設定
  (`Engine/Config/<プラットフォーム>/DataDrivenPlatformInfo.ini` の `EnablesHLSL2021ByDefault`) で決めており、
  Shaderlyn もそれを参照します (既定は PC の `PCD3D_SM6`)。UE 5.5 の PC は `1` で、次のようになります。

  | シェーダー | 言語のバージョン |
  | --- | --- |
  | グローバルシェーダー | HLSL 2021 (`COMPILER_SUPPORTS_HLSL2021=1` を定義する) |
  | マテリアルのシェーダー (`/Engine/Generated/Material.ush` を、ヘッダを経由しても取り込むもの) | HLSL 2018 |

  シェーダーの C++ が `CFLAG_HLSL2021` で個別に 2021 にすることがある (Nanite・Lumen・パストレーシングなど) ので、
  2018 で解析するシェーダーでも、template・演算子の多重定義・ビットフィールドは誤りにしません。
  `hlsl: version` を書くと、すべてのシェーダーをそのバージョンで解析します。エンジンのフォルダーが存在しないときの既定は 2018 です。
  `--env` に、どう決めたかを表示します
- `#pragma once` を扱います。エンジンのヘッダは、インクルードガードではなく `#pragma once` で二重の取り込みを防いでいます
- エンジンは、シェーダーごとにエントリポイントの名前をマクロとして定義します。`#ifdef LightGridInjectionCS` のように
  エントリポイントの名前で分けたコードは、そのエントリポイントの単位で解析します (レイトレーシングのヒットグループを除く)。
- エンジンの C++ がコンパイルのときに定義するマクロのうち、PC で値の決まる `HAS_INVERTED_Z_BUFFER=1` は既定で定義します。
  値を C++ から求められないもの（`UE_LWC_RENDER_TILE_SIZE_*`、作業色空間の行列 `WORKING_COLOR_SPACE_*` など）と、
  パーミュテーションの `DIM_*` は定義しません。使用している場合は `defines` / `symbols:` に書いてください。
  C++ から生成されるファイルがあれば、これらの名前は値を特定できない状態でも「宣言されている」ものとして扱います (CF0310 にしません)
- マテリアルから生成される `/Engine/Generated/Material.ush` が定義するマクロ（`INPUT_POSITION_QUALIFIERS`、`OPTIONAL_IsFrontFace` など）は、
  そのままでは分かりません。マテリアルのシェーダー（`BasePassPixelShader.usf` など）では、これらを使用する行が構文エラー (CF0001) になります。
  C++ から生成されるファイルを作れば、その `Material.ush` が定義します ([下記](#c-から生成されるファイルを作る))

> 既定のマクロは、シェーダープラットフォームごとの、PC を想定した値です。プロジェクトのプラットフォームやエンジンのバージョンと合わないところがあれば、
> `defines` で上書きしてください。仮想パスは `virtual-paths` で追加できます。`--env` で、適用中の割り当てとマクロを確認できます。

## C++ から生成されるファイルを作る

エンジンは、C++ に書いた uniform buffer の構造体 (`BEGIN_GLOBAL_SHADER_PARAMETER_STRUCT` など) から、
シェーダーをコンパイルする直前に `/Engine/Generated/` の宣言をメモリ上で作ります。Shaderlyn は同じ C++ を解析し、これらの宣言をファイルに出力できます。

```sh
shaderlyn --config .shaderlyn.yaml --unreal-generate Intermediate/Shaderlyn/Generated
```

設定ファイルの `unreal: engine` と `project` で指定した `Source` / `Plugins` 以下の C++ を解析します (UE 5.5 のエンジンで 2 分ほどかかります)。
生成先のフォルダーを `unreal: generated` に指定すると、`/Engine/Generated` に割り当てて解析します。

```yaml
unreal:
  engine: C:/Program Files/Epic Games/UE_5.5/Engine
  project: .
  generated: Intermediate/Shaderlyn/Generated
```

| 生成するファイル | 内容 |
| --- | --- |
| `UniformBuffers/<名前>.ush`、`GeneratedUniformBuffers.ush` | uniform buffer の宣言。`View.ViewSizeAndInvSize` と `View_ViewSizeAndInvSize` のどちらの書き方でも解決できます。`Scene` も含みます |
| `GeneratedInstancedStereo.ush` | `ViewState` と `GetPrimaryView` などの宣言 |
| `ShaderlynEngineDefines.txt` | エンジンの C++ がシェーダーに定義するマクロの名前 (`SetDefine`、`SET_SHADER_DEFINE`、パーミュテーションの次元)。値は不明なため、名前だけを「宣言されている」ものとして扱います |
| `ShaderlynShaderRegistrations.tsv` | シェーダーの登録 (`IMPLEMENT_GLOBAL_SHADER` など。登録を包んだ独自のマクロも展開して解析します)。`.usf` ごとのエントリポイントとステージ |
| `ShaderlynShaderClasses.tsv` | シェーダーのクラスが定義するマクロとパーミュテーション、どの組もコンパイルされないクラス、エンジンがどのシェーダーにも定義するマクロ (`SUBSTRATE_ENABLED` など) |
| `Material.ush`、`UniformBuffers/Material.ush` | マテリアルの代わり。エンジンの `MaterialTemplate.ush` の、マテリアルごとに埋まる穴を、何もしない中身で埋めたもの (下記) |
| `VertexFactory.ush` | 頂点ファクトリ (`IMPLEMENT_VERTEX_FACTORY_TYPE`) の `.ush` を、`SHADERLYN_VERTEX_FACTORY` の値で選んで取り込むもの |
| `ShaderlynVertexFactoryDefines.ush` | 頂点ファクトリの `ModifyCompilationEnvironment` が定義するマクロを、`SHADERLYN_VERTEX_FACTORY` の値で選んで定義するもの |
| `ShaderlynGenerationStamp.tsv` | 読み込んだ ini の中身のハッシュと、C++ のファイルの一覧・更新日時・大きさ。生成した後に変わったかを確認するのに使用します |

- **プロジェクトの設定 (コンソール変数) を読み込みます。** エンジンはプロジェクトの設定から、どのシェーダーにもマクロを定義し (`GlobalBeginCompileShader`)、
  シェーダーのクラスもそれを見てコンパイルするかを決めます (`Substrate::IsSubstrateEnabled()` など)。
  値は C++ に書いた既定値 (`TAutoConsoleVariable` の宣言) を、エンジンとプロジェクトの ini (`DefaultEngine.ini` の `[/Script/Engine.RendererSettings]` など) が上書きします。
  プロジェクトの設定を変更した場合は再生成してください
- プラットフォームを問う関数 (`IsMobilePlatform`、`FDataDrivenShaderPlatformInfo::GetSupportsPrimitiveShaders` など) には、設定した[シェーダープラットフォーム](#シェーダープラットフォーム)として答えます。
  どのパーミュテーションでもコンパイルされないクラスだけが登録したファイルは解析せず、UE0003 で伝えます
- **マテリアルのシェーダーも、宣言を検査します。** エンジンは `Material.ush` を、マテリアルごとに `MaterialTemplate.ush` の穴 (`%{num_material_texcoords}` など) を埋めて作ります。
  Shaderlyn は、どのマテリアルでもない代わりを作ります。数を表す穴は `0`、値を返す関数は `0` を返すもの、
  `FPixelMaterialInputs` のメンバーは C++ のマテリアルの属性の一覧から埋め、ほかは空にします。
  マテリアルのノードが書くコード (カスタムノードなど) は不明なため、それに関わる誤りは見つけられません。
  作った `Material.ush` の中は、利用者のコードとしては検査しません
- **頂点ファクトリは、シェーダーのクラスに合わせて選びます。** メッシュに描くマテリアルのシェーダー (`FMeshMaterialShader` の派生) は、
  頂点ファクトリごとにコンパイルされます。`ShouldCompilePermutation` を頂点ファクトリごとに実行し、コンパイルされる頂点ファクトリだけを解析します
  (`HairStrandsMaterialVS.usf` は髪の頂点ファクトリでだけ解析します)。頂点ファクトリの `ModifyCompilationEnvironment` が定義するマクロ
  (`PARTICLE_SPRITE_FACTORY` など) も、エンジンのコマンドラインと同じく、どのファイルよりも先に定義します。`unreal: permutations: true` にした場合は、頂点ファクトリを、構成を切り替えるシンボル (`SHADERLYN_VERTEX_FACTORY`) にし、
  そうでなければ 1 つ (コンパイルされる場合は `FLocalVertexFactory`、されなければ、コンパイルされるものの最初) を選んで解析します
- C++ で値が決まらないマクロでも、1 つの変数を別々の定数と比較して決めるもの (`Mode == EMode::A ? 1 : 0` の形。
  `MOBILE_TRANSLUCENT_COLOR_TRANSMITTANCE_DUAL_SRC_BLENDING` と `MOBILE_TRANSLUCENT_COLOR_TRANSMITTANCE_PROGRAMMABLE_BLENDING` など) は、同時には有効にしません
- **仮想テクスチャのサンプル数は、既定のマテリアルと同じ 0 にします** (`NUM_VIRTUALTEXTURE_SAMPLES=0`、`NUM_VIRTUALTEXTURE_FEEDBACK_REQUESTS=0`)。
  エンジンはマテリアルごとにサンプル数を定義します。仮想テクスチャを使用するマテリアルでだけ有効になる分岐は解析しません
- **マテリアルのブレンドモードは、既定のマテリアルと同じ不透明にします** (`MATERIALBLENDING_SOLID=1`)。
  エンジンは、マテリアルのブレンドモードに合わせて `MATERIALBLENDING_*` を定義します。半透明などのマテリアルでだけ有効になる分岐は、既定では解析しません。
  ほかのブレンドモードで解析する場合は、`defines` か `symbols` に書いてください。その場合は、不透明の既定値を定義しません

  ```yaml
  # 1 つのブレンドモードで解析する (Alpha Composite と Alpha Holdout では、MATERIALBLENDING_TRANSLUCENT=1 も定義する)
  defines: [MATERIALBLENDING_TRANSLUCENT=1]
  ```

  ```yaml
  # まとめて解析する
  symbols:
    - one-of: [MATERIALBLENDING_SOLID, MATERIALBLENDING_MASKED, MATERIALBLENDING_TRANSLUCENT, MATERIALBLENDING_ADDITIVE, MATERIALBLENDING_MODULATE]
  ```

  UE 5.5 のエンジンのシェーダーを Modulate か Alpha Holdout で解析すると、パストレーシングのシェーダーに HL0412 が報告されます。
  この 2 つは Unlit のシェーディングモデルが必要なので、`MATERIAL_SHADINGMODEL_UNLIT=1` も定義してください
- 生成ファイルが存在しない場合、マテリアルのシェーダーでは従来どおり宣言の検査を行いません (UE0002。不要な場合は `rules:` で `UE0002: none` に設定します)
- マテリアルの「使用する対象」のフラグ (Used with Geometry Cache など) は C++ から決められないので、`unreal: permutations: true` では、どのフラグも立ちうるものとして頂点ファクトリを選びます。
  UE 5.5 のエンジンでは `VolumetricFogVoxelization.usf` に CF0313 が報告されます。ボリュームのマテリアルに Geometry Cache・Beam/Trail・ランドスケープ・スケルタルメッシュ (APEX クロスを含む) のフラグが立つと、
  エンジンがコンパイルして失敗する組み合わせで、エンジンのコードにある不一致です
- 宣言の型は、エンジンと同じ規則で C++ の型から決めます (`FVector4f` → `float4` など)。認識できない型は `float4` として扱い、`--unreal-generate` の出力に記載します
- 生成したファイルは、エンジンかプロジェクトの C++ や ini を変更した場合に再生成してください。バージョン管理に含める必要はありません。
  **再生成が必要な場合は、解析開始時に通知します** (CLI は標準エラー、VS Code 拡張は通知)。
  ini は内容を、C++ は更新日時とファイルサイズを比較します。C++ ファイルの一覧を読み込むため、UE 5.5 のエンジンでは解析時間が 2 秒ほど長くなります
  ```text
  前回の --unreal-generate から変更が検出されました。
  ini が変更されました (DefaultEngine.ini)。
  C++ ファイルが変更されました (変更 3 件、追加 1 件)。
  変更を解析に反映する場合は --unreal-generate をやり直してください。
  ```

UE 5.5 のエンジンのシェーダー (`Engine/Shaders` の `.usf` 522 個) では、宣言の検査を行えるものが 8 個から 460 個に増えます。
522 個の解析にかかる時間は、8 コアの PC で約 5 分です。Direct3D 12 と Vulkan の[両方を指定した場合](#複数のシェーダープラットフォームを指定する)は、約 10 分です。

## シェーダープラットフォーム

既定では、PC の Direct3D 12 (`PCD3D_SM6`) でコンパイルした場合の誤りを報告します。
PC の Vulkan 向けのシェーダーは、設定ファイルで `VULKAN_SM6` を指定して解析します。

```yaml
environment: unreal
unreal:
  shader-platform: VULKAN_SM6
```

指定したシェーダープラットフォームで、次の内容が決まります。

- 定義するマクロ (`COMPILER_VULKAN`・`VULKAN_PROFILE_SM6` など) と、エンジンの `DataDrivenPlatformInfo.ini` から参照する設定
- `--unreal-generate` で C++ を解析するときの、プラットフォームを問う関数の答え。変更した場合は再生成してください。
  生成したときと異なる場合は、解析を始めるときに知らせます
- 報告する誤り

どちらも DXC でコンパイルしますが、Vulkan 向けでは SPIR-V を出力するため、結果が異なる場合があります。
1,824 個の同じシェーダーを UE 5.5.4 でそれぞれのプラットフォーム向けにコンパイルした結果では、Direct3D 12 だけで失敗したものが 83 個、Vulkan だけで失敗したものが 227 個でした。

- Direct3D 12 だけでエラーになるもの: DXIL の検証の誤り (メッシュシェーダーの出力の大きさ、ルートシグネチャ、レジスタの重複など) と、`vk::` の名前空間、エンジンが異常終了するリソースの配列です。
  `VULKAN_SM6` では報告しません。異常終了する書き方は、`PCD3D_SM6` の場合に [UE0006](../../rules/UE0006.md) で報告します
- Vulkan だけでエラーになるもの: `ResourceDescriptorHeap`・`EvaluateAttributeAtSample`・`WaveMatch` など、SPIR-V に変換できない書き方です。
  `VULKAN_SM6` の場合に [UE0005](../../rules/UE0005.md) で報告します

### 複数のシェーダープラットフォームを指定する

Direct3D 12 と Vulkan の両方に対応するプロジェクトでは、並べて指定すると、1 回の実行でそれぞれのプラットフォームとして解析します。

```yaml
unreal:
  shader-platform: [PCD3D_SM6, VULKAN_SM6]
```

- 同じ指摘は 1 件にまとめます。片方のプラットフォームだけの指摘には、メッセージの末尾に `(VULKAN_SM6 の場合)` のように付けます
- 成り立たない条件 ([CF0202](../../rules/CF0202.md)・[CF0203](../../rules/CF0203.md)) は、どのプラットフォームでも成り立たない場合だけ報告します
- `--unreal-generate` は、`generated` のフォルダーの中に `PCD3D_SM6` と `VULKAN_SM6` のフォルダーを作成し、それぞれに生成します。1 つだけの指定から変更した場合は、再生成してください
- エディターでは、ホバーや補完などの指摘以外の機能は、先頭に書いたプラットフォームの内容を表示します
- プラットフォームごとに解析するため、解析と生成にかかる時間は、指定した数にほぼ比例して増えます

## エンジンのコンパイル結果との比較

UE 5.5.4 の `ShaderCompileWorker` で、PC の Direct3D 12 (`PCD3D_SM6`)・Direct3D 11 (`PCD3D_SM5`)・Vulkan (`VULKAN_SM6`) 向けにコンパイルした結果と比較しています。
比較の方法と結果は [tools/oracles/README.md](../../../tools/oracles/README.md) にあります。

エンジンに付属する DXC は、公開されている DXC と次の点が違います。Shaderlyn はこの違いに合わせて検査します。

| 書き方 | 付属する DXC (5.5) |
| --- | --- |
| `isnormal`・`auto`・`dx::`・`RAYQUERY_FLAG_…` など | 使用できません ([UE0004](../../rules/UE0004.md)) |
| 要素が 5 つ以上の `vector` | 使用できません ([HL0404](../../rules/HL0404.md)) |
| 構造体の外で定義した演算子 | 使用できます ([CF0406](../../rules/CF0406.md)) |
| `Buffer` の要素の、16 バイト以下の構造体と行列 | 使用できます ([HL0403](../../rules/HL0403.md)) |

使用できない書き方は、確認した 5.5 だけで報告します。使用できる書き方は、ほかのバージョンでも報告しません。

### Direct3D 11 (SM5)

SM5 (`hlsl: compiler: fxc`) では、FXC の誤りを報告します。エンジンは、FXC が失敗すると DXC を経由してコンパイルし直すため、Shaderlyn が報告したコードのコンパイルが成功する場合があります。

### まだ見つけられないもの

エンジンでエラーになるもののうち、次のものはまだ報告しません。

- DXC の内部の誤りと、DXIL の検証の誤りの一部
- ループを展開した後の値と、複雑な分岐を経由するリソースの選択が必要な誤り ([HLSL の「まだ見つけられないもの」](hlsl.md#まだ見つけられないもの))
- マテリアルのノードが生成するコードと、有効にしていないパーミュテーションだけで起きる誤り
- 不透明でないブレンドモードや、既定と違うシェーディングモデル・ドメインのマテリアルだけで起きる誤り。`defines` か `symbols` で切り替えると検査します ([解析時の前提](#解析時の前提))
- C++ から値を求められないマクロ (構造体の大きさから決まるもの、値が途中で変わる変数から決まるものなど) の値で決まる誤り
- Metal・コンソール機・モバイルのコンパイラだけの誤り
