# 照合用の公式コンパイラ

各言語の公式コンパイラでシェーダーを検査し、その結果を Shaderlyn と照合します。
コンパイラとテスト用コーパスはリポジトリに含めません。各自で用意し、必要に応じてコンパイラの場所を環境変数に指定してください。

## 使い方

```sh
node tools/corpus/fetch.mjs --only=glsl,godot,hlsl,slang,wgsl   # コーパスを .work/corpus/ に取る
SHADERLYN_GLSLANG=<glslang の場所> node tools/oracles/check.mjs glsl .work/corpus/SaschaWillems-Vulkan/shaders/glsl --failures
```

| 環境変数 | コンパイラ | 環境変数が未設定の場合に探す名前 |
| --- | --- | --- |
| `SHADERLYN_GLSLANG` | glslang | PATH から `glslang` を探す |
| `SHADERLYN_SLANGC` | slangc | PATH から `slangc` を探す |
| `SHADERLYN_NAGA` | naga | PATH から `naga` を探す |
| `SHADERLYN_GODOT` | Godot (コンソール版の実行ファイル) | PATH から `godot` を探す |
| `SHADERLYN_DXC` | DXC | PATH から `dxc` を探す |
| `SHADERLYN_FXC` | FXC | PATH から `fxc` を探す |
| `SHADERLYN_UNITY` | Unity Editor (`unity/unity.mjs` だけが使用) | 探さない (指定が必要) |
| `SHADERLYN_SCW` | Unreal Engine の `ShaderCompileWorker.exe` (`unreal/unreal.mjs` だけが使用) | 探さない (指定が必要) |

`check.mjs` はファイルごとに `ok` / `error` / `skip` のいずれかを1行で表示し、最後に状態ごとの件数を集計します。`--failures` を指定すると、`error` のファイルだけを表示します。

| 言語 | コンパイラ | 検査方法 |
| --- | --- | --- |
| `glsl` | glslang | Vulkan 1.3 向けに SPIR-V を生成します (`-V --target-env vulkan1.3`)。ステージは拡張子から判断します。ステージを特定できない `.glsl` ファイルは検査しません |
| `slang` | slangc | モジュールとしてコンパイルするため、エントリポイントが存在しないファイルも意味解析できます |
| `wgsl` | naga | WGSL を検証します |
| `godot` | Godot | 起動してバージョンを表示します。シェーダーの検査は `record.mjs` で行います (下記) |

## GLSL を glslang と行ごとに比較する

`compare-glsl.mjs` は GLSL シェーダーを glslang と Shaderlyn で検査し、指摘の行を比較します。
Shaderlyn の CLI は Release 構成でビルドして使用します。

```sh
dotnet build src/Shaderlyn.Cli.App -c Release
```

別の場所にある CLI を使用する場合は、`SHADERLYN_CLI` にそのパスを指定します。

```sh
# glslang の Test を、付属の正解 (baseResults) と比較する (glslang は動かさない)
node tools/oracles/compare-glsl.mjs .work/corpus/glslang/Test --baseline=.work/corpus/glslang/Test/baseResults --gtests=.work/corpus/glslang/gtests
# glslang を動かして比較する (OpenGL の意味。Vulkan の意味なら --vulkan)
SHADERLYN_GLSLANG=<glslang の場所> node tools/oracles/compare-glsl.mjs .work/corpus/ogl-samples/data
# 拡張子がステージを表さないシェーダー集
SHADERLYN_GLSLANG=<glslang の場所> node tools/oracles/compare-glsl.mjs .work/corpus/LearnOpenGL/src --stage-map=vs:vert,fs:frag,gs:geom
```

- **誤報告:** glslang がコンパイルを通すファイルに、Shaderlyn がエラーを報告すること
- **見落とし:** glslang がエラーを報告した行に、Shaderlyn のエラーが存在しないこと。行番号が存在しないエラーは、Shaderlyn がそのファイルにエラーを1つ以上報告していれば一致とします

`--details` を指定すると、一致しない箇所を 1 件ずつ表示します。`--json=<パス>` を指定すると、ファイルごとの結果を JSON で出力します。
glslang の Test のうち、単一ファイルのコンパイル結果ではないもの (`-E` の出力、複数ファイルをつないだ結果、HLSL として解析させた結果) は比較しません。

## Godot・Slang・WGSL・HLSL をコンパイラと行ごとに比較する

`record.mjs` でコンパイラの誤りの行を JSON に記録し、`compare.mjs` で Shaderlyn の指摘と比較します。
記録した正解はコンパイラのバージョンに固定されるので、コンパイラを上げたら記録し直してください。

```sh
SHADERLYN_GODOT=<Godot の場所> node tools/oracles/record.mjs godot .work/corpus/godot-shaders --out=.work/v0.3.4/oracle/godot/godot-shaders.json
node tools/oracles/compare.mjs .work/v0.3.4/oracle/godot/*.json --details
```

| 言語 | 記録の仕方 |
| --- | --- |
| `godot` | Godot をヘッドレスで起動し、シェーダーのコードを `Shader` に渡して、コンパイラの誤り (`SHADER ERROR`) を集めます。Godot は最初の誤りで止まるので、誤りはファイルごとに 1 つです。元のプロジェクトは開かず、`project.godot` の下のシェーダーと取り込まれる断片だけを作業用のプロジェクトに写して解析します (`res://` の取り込みはそのまま解決できます) |

| `dxc` | DXC の試験の RUN 行 (`// RUN: %dxc …`) の引数で DXC に掛けます。`-verify`・出力のファイルの引数・パイプの後ろは除きます。DXIL の検証を止める `-Vd` と、最適化と検証の前で止める `-fcgl` も、対応する設定が Shaderlyn に存在しないため除きます (検証の誤りも記録します)。プリプロセッサだけを動かす RUN 行 (`-P`) など、ファイルをコンパイルしない RUN 行は使用しません。RUN 行の無いファイルは、`SHADERLYN_HLSL_ARGS` の引数 (`-T lib_6_6` など) で掛けます |
| `fxc` | FXC の結果の注記 (`fxc-error {{…}}`) を持つ DXC の試験を、DXC の `utils/hct/VerifierHelper.py` と同じ手順で FXC に掛けます。試験の RUN 行にステージを持つターゲットがあればそのエントリポイントをシェーダーモデル 5.1 で、無ければ末尾に空の `cs_5_1` のエントリポイントを加えて掛けます。最初の誤りの文をコメントにして掛け直すことを繰り返し、出た誤りをすべて記録します。そのほかのファイルは、RUN 行のシェーダーモデル 5 までのターゲットで掛けます |

Unity は `record.mjs` ではなく `unity/unity.mjs` で記録します。Unity Editor をバッチモードで起動し、シェーダーをプロジェクトに写して、DX11・DX12・Vulkan のすべてのパスとキーワードの組み合わせをコンパイルします。
`compare.mjs` は、記録したプロジェクトの設定とパッケージで解析し、Unity の警告を誤報告と分けて数えます。

```sh
SHADERLYN_UNITY=<Unity.exe の場所> node tools/oracles/unity/unity.mjs <シェーダーのフォルダー> --project=<専用のプロジェクト> --out=.work/oracle/unity/6.3.json
node tools/oracles/compare.mjs .work/oracle/unity/6.3.json --details
```

- プロジェクトの `Assets/ShaderlynOracle` を作り直すため、専用のプロジェクトを使用してください。エディターは、プロジェクトと同じバージョンを指定します
- コンピュートシェーダーは DX11 と DX12 だけを記録します
- シェーダーのコンパイラのプロセスが異常終了すると後ろの結果がずれるため、そこで止めて、次のファイルから起動し直します
- サンプラーの名前や頂点の入力の誤り (UN0302〜UN0304) と DXIL の検証の誤りは、Unity が宣言の行を出さないため、Shaderlyn がそのファイルにエラーを 1 つ以上報告していれば一致とします

Unreal Engine は `unreal/unreal.mjs` で記録します。`record.mjs` で記録した DXC・FXC の試験を `.usf` に写し、エンジンに付属する `ShaderCompileWorker` で直接コンパイルします (Windows だけ)。

```sh
SHADERLYN_SCW=<エンジン>/Binaries/Win64/ShaderCompileWorker.exe node tools/oracles/unreal/unreal.mjs .work/oracle/hlsl/dxc-tests.json --cases=.work/unreal/dxc --out=.work/oracle/unreal/dxc-sm6.json
node tools/oracles/compare.mjs .work/oracle/unreal/dxc-sm6.json --details
```

- `--format` でシェーダーフォーマットを指定します。既定の `PCD3D_SM6` は DXC、`PCD3D_SM5` は FXC でコンパイルします。`SF_VULKAN_SM6` は、DXC で SPIR-V を出力します
- 直接のコンパイルは前処理済みのコードを受け取るので、`#include` と `-D`・`-I` を使用する試験は除きます。UE 5 が使用しないハルシェーダーとドメインシェーダー、ライブラリの試験も除きます
- `ShaderCompileWorker` は、終了コードでも標準出力でも誤りを伝えません。デバッグ出力 (`OutputDebugString`) を集めるため、記録中は DebugView などの同じ出力を読み取るツールを終了してください
- エンジンはコメントと空行を取り除いてからコンパイルするので、報告された行を元のファイルの行に戻して記録します

`--unreal-generate` が C++ から求めたマクロの値は、`unreal/defines.mjs` で、エンジンが実際に定義した値と比較します。
`r.DumpShaderDebugInfo=1` でグローバルシェーダーをコンパイルすると (`-run=CookGlobalShaders`)、エンジンはシェーダーごとに、定義したすべてのマクロを出力します。

```sh
node tools/oracles/unreal/defines.mjs <ShaderDebugInfo>/PCD3D_SM6/Global Generated --engine=<エンジン> --details
```

UE 5.5.4 の結果 (2026-12-29): シェーダー 1,246 種類 (7,909 件) の 84,201 か所の定義で、値の違うものと、コンパイルされるのにコンパイルされないと判定したクラスは 0 です。
値を求めていないものは、C++ の構造体の大きさ、構造体を返す関数、初期値の後で変わる変数から決まる定義と、クラスの宣言を特定できないシェーダー (186 種類) の定義です。

Godot には誤りの試験の集まりが存在しないので、誤りを報告する所ごとに最小の例を作って使用します (`godot-errors/make.mjs`)。

```sh
node tools/oracles/godot-errors/make.mjs
SHADERLYN_GODOT=<Godot の場所> node tools/oracles/record.mjs godot .work/v0.3.4/godot-errors/cases --out=.work/v0.3.4/oracle/godot/errors.json
```

この記録の仕方では、次のものはエディタと違う結果になります。

- `shader_type` が存在しないか正しくないファイルは、誤りになりません (Godot がコンパイラに掛けないため)
- プリプロセッサの誤りは、その文ではなく「`#` は知らない文字」という誤りになります (Godot がプリプロセッサの失敗を伝えず、元のコードのまま再解析するため)。行は指令の行なので、行ごとに比較することはできます

`compare.mjs` は、コンパイラが誤りにしないファイルに出たエラーと警告を「誤報告」、コンパイラの誤りの行に Shaderlyn のエラーが存在しないものを「見落とし」、
コンパイラの最初の誤りより前の行に出たエラーを「先走り」(誤報告の疑い) として数えます。

Slang では、コンパイラの警告と、試験のファイルにある 2 つ目以降の指示の行 (`//TEST:`・`//DIAGNOSTIC_TEST:`) の引数で出た誤りと警告も記録します。
次のものは誤報告に含めず、件数を別に表示します。

- コンパイラも同じ行に警告を出した、Shaderlyn の警告
- 2 つ目以降の指示の行の引数で、コンパイラが誤りか警告を出した行への指摘

正解の誤り (見落としを数える対象) は、これまでどおり最初の指示の行の引数で出たものだけです。
位置のない誤りと、組み込みのヘッダ (`hlsl.meta.slang` など) の行に出る誤りは、行を比較できないため、Shaderlyn がそのファイルにエラーを 1 つ以上報告していれば一致とします。

`--use-args` を付けると、正解に記録したコンパイラの引数のうち設定ファイルに当たるもの (Slang の `-target`・`-experimental-feature`・`-specialize` と `-entry f<T>`・`-unscoped-enum`・`-allow-glsl`・`-lang glsl`・`-D`・`-I`、
HLSL の `-T`・`-E`・`-HV`・`-enable-16bit-types`・`-enable-payload-qualifiers`・`-disable-payload-qualifiers`・`-Gec`・`-D`・`-I`。FXC で記録したものは `hlsl: compiler: fxc`) を、
ファイルごとの一時の設定ファイルにして Shaderlyn に渡します。コマンドラインの指定によって出る誤りも、同じ指定で比較できます。付けなければ、どのファイルも `--no-config` で解析します。
HLSL では、環境変数 `SHADERLYN_HLSL_GENERATED` に `shaderlyn --dxc-generate` で書き出したフォルダーを渡すと、DXC で記録したものに `hlsl: generated` を付けます (DXC に組み込まれたヘッダを解決します)。

```sh
node tools/oracles/compare.mjs .work/v0.3.4/oracle/slang/tests.json --use-args
```

> 手元の .NET SDK が 10.0.401 のままだと、Native AOT の脆弱性の勧告 (NU1903) で Release のビルドが止まります。
> SDK を 10.0.403 以降に上げるか、`dotnet build src/Shaderlyn.Cli.App -c Release -p:PublishAot=false` でビルドしてください。

## 記録した道具 (2026-10-17)

結果を再現できるよう、使用したツールのバージョンを記録します。バージョンを上げたら、ここも更新してください。

| ツール | バージョン | 入手先 |
| --- | --- | --- |
| glslang | 16.6.0 | [KhronosGroup/glslang のリリース](https://github.com/KhronosGroup/glslang/releases/tag/16.6.0) |
| slangc | 2026.19 | [shader-slang/slang のリリース](https://github.com/shader-slang/slang/releases/tag/v2026.19) |
| naga | 30.0.1 | crates.io の naga-cli (`cargo install naga-cli --locked`) |
| Godot | 4.7.2-stable | [godotengine/godot のリリース](https://github.com/godotengine/godot/releases/tag/4.7.2-stable) |
| DXC | 1.10.2611 | [microsoft/DirectXShaderCompiler のリリース](https://github.com/microsoft/DirectXShaderCompiler/releases/tag/v1.10.2611) |
| FXC | 10.1 | Windows SDK 10.0.26100 |
| Unity | 2022.3.62f2・6000.3.26f1・6000.6.4f1 | Unity Hub |
| Unreal Engine | 5.5.4 | Epic Games Launcher |

## コーパスでの結果 (2026-12-29)

### まとめて比較し直す

`regress.mjs` は、一覧に書いた比較を 1 つずつ実行し、前回の件数と比較します。誤報告・見落とし・先走りのどれかが増えるか、比較したファイルの数が変わると、増えた行を表示して終了コード 1 で終了します。
リリースの前に実行してください。

```sh
node tools/oracles/regress.mjs .work/oracle/regress.json            # すべて
node tools/oracles/regress.mjs .work/oracle/regress.json --only=hlsl  # 名前に hlsl を含むものだけ
node tools/oracles/regress.mjs .work/oracle/regress.json --update     # 今回の件数を一覧に書き込む
```

一覧は、記録した正解の場所に合わせて作ります。`counts` は `--update` が書き込みます。

```json
{
  "comparisons": [
    { "name": "slang-tests", "args": [".work/oracle/slang/tests.json", "--use-args"] },
    { "name": "glsl-ogl-samples", "tool": "compare-glsl.mjs", "args": [".work/corpus/ogl-samples/data"], "env": { "SHADERLYN_GLSLANG": "<glslang の場所>" } }
  ]
}
```

### 結果

`tools/corpus/fetch.mjs` で取得したコーパスを、Release の CLI でコンパイラと比較した結果です。
誤報告・見落とし・先走りの数え方は上の各節のとおりです。GLSL の見落としは行の数、ほかはファイルの誤りの行の数です。
正解は、WGSL と Godot は 2026 年 11 月、Slang と HLSL は 2026-12-22、Unity と Unreal Engine は 2026-12-29 に記録したものです。GLSL は、比較のたびに glslang を実行します (glslang の Test は付属の正解を使用します)。どの行も 2026-12-29 に比較した結果です。

| 言語 | コンパイラ | コーパス | ファイル | コンパイラの誤り | 誤報告 | 見落とし | 先走り |
| --- | --- | --- | --- | --- | --- | --- | --- |
| GLSL | glslang 16.6.0 | glslang の Test (baseResults) | 1,056 | 301 ファイル | 0 | 25 行 (11 ファイル) | — |
| GLSL | glslang 16.6.0 | SaschaWillems/Vulkan・Vulkan-Samples (`--vulkan`) | 523 | 0 | 0 | 0 | — |
| GLSL | glslang 16.6.0 | ogl-samples | 749 | 101 ファイル | 0 | 0 | — |
| GLSL | glslang 16.6.0 | opengl-es-sdk-for-android・LearnOpenGL | 393 | 0 | 0 | 0 | — |
| WGSL | naga 30.0.1 | 誤りの試験・naga・wgpu・webgpu-samples・Bevy | 565 | 248 | 0 | 0 | 14 |
| Godot | Godot 4.7.2 | 誤りの例・godot-demo-projects・godot-shaders | 618 | 414 | 0 | 0 | 0 |
| Slang | slangc 2026.19 | slang の tests (`--use-args`) | 4,453 | 965 | 0 | 245 | 13 |
| Slang | slangc 2026.19 | slang の tests/diagnostics (`--use-args`) | 568 | 448 | 0 | 91 | 3 |
| Slang | slangc 2026.19 | slang の examples (`--use-args`) | 48 | 5 | 0 | 4 | 0 |
| Slang | slangc 2026.19 | SaschaWillems/Vulkan (`--use-args`) | 176 | 3 | 0 | 0 | 0 |
| Slang | slangc 2026.19 | Falcor (`--use-args`) | 441 | 189 | 0 | 650 | 0 |
| HLSL | DXC 1.10.2611 | DXC の試験 (CodeGenSPIRV を除く。`--use-args`) | 2,980 | 575 | 0 | 615 | 81 |
| HLSL | DXC 1.10.2611 | DirectX-Graphics-Samples (`-T lib_6_6`) | 359 | 31 | 0 | 36 | 0 |
| HLSL | FXC 10.1 | DXC の試験の FXC の注記を持つもの (`--use-args`) | 85 | 57 | 0 | 538 | 1 |
| Unity | Unity 2022.3 | Shaderlyn のテスト用のシェーダー・ShaderProbePack | 260 | 163 | 2 | 10 | 5 |
| Unity | Unity 6.3 | 同上 | 260 | 164 | 1 | 10 | 5 |
| Unity | Unity 6.6 | 同上 | 260 | 168 | 1 | 10 | 5 |
| Unity | Unity 6.3 | DXC の試験を `.shader` と `.compute` に書き換えたもの | 1,473 | 655 | 1 | 545 | 89 |
| Unreal Engine | UE 5.5.4 (SM6) | DXC の試験を `.usf` に写したもの | 1,824 | 284 | 0 | 223 | 36 |
| Unreal Engine | UE 5.5.4 (Vulkan SM6) | DXC の試験を `.usf` に写したもの | 1,824 | 429 | 121 | 768 | 31 |
| Unreal Engine | UE 5.5.4 (SM5) | DXC の試験の FXC の注記を持つものを `.usf` に写したもの | 50 | 35 | 116 | 131 | 311 |

残っているものの理由:

- GLSL の glslang の Test の見落としは、前の行の誤りの巻き添えと、前処理の誤りを報告する行の違いです (docs/guide/environments/glsl.md の「glslang と違う所」)。
  通るファイルの警告 2 件は、値を返さない経路 (CF0501) です
- GLSL の比較では、Shaderlyn に `glsl: compiler: glslang` を渡します。拡張 (`GL_GOOGLE_include_directive` / `GL_ARB_shading_language_include`) を
  有効にしていない `#include` は glslangValidator だけが誤りにし、glslc は通すためです (ogl-samples の 21 ファイル)
- WGSL の先走りは、naga が最初の誤りで止まった後ろの、本当の誤りです
- Slang の Falcor は、取り込みの場所に `Source/Falcor`・`Source`・`Source/Modules` を渡して記録しました (`SHADERLYN_SLANG_ARGS="-I <Falcor>/Source/Falcor -I <Falcor>/Source -I <Falcor>/Source/Modules"`)。
  Falcor のアプリケーションが定義するマクロは渡していないので、slangc もそれによる誤りを報告します。Shaderlyn も同じ条件で比較します
- Slang の Falcor の見落としは、ほとんどが、アプリケーションが渡すマクロ (`SCENE_GEOMETRY_TYPES`・`SAMPLE_GENERATOR_TYPE`・`GROUP_SIZE` など) と、実行時に作成するモジュールが存在しないことによるものです。
  Shaderlyn は、定義されていないマクロの `#if` を両方の場合で解析するため、マクロの定義を必要とするファイルを誤りにしません
- Slang の tests の見落とし 245 件の内訳は、次のとおりです (tests/diagnostics の 91 件を含みます)
  - コマンドラインの指定によるもの (55 件): `-trace-coverage` や `-profile` など、設定ファイルに対応する項目がない引数の試験です
  - 存在しないモジュールとマクロ (25 件): neural の試験が、試験の実行環境で定義するマクロとモジュールを必要とします
  - 言語サーバーの試験 (21 件): 書きかけのコードです。slangc は後ろの行にも誤りを出します
  - slangc の内部の失敗と、後段のコンパイラの誤り (20 件): glslang や nvrtc の失敗など、Slang のコードの誤りとは限らないものです
  - 前処理の結果の行の違い (17 件): マクロの展開や `#line` により、slangc が別の行か別の名前のファイルに誤りを出します
  - 取り込んだモジュールの中の誤り (8 件): `import` した側の行にも誤りが出ます
  - ジェネリック・多重定義・型引数の並びの検査 (31 件)
    - 型引数によって決まるメンバーの有無と式の型 (10 件): `extension` で追加したメンバー、既定の型引数、外側と同じ名前の型引数です
    - 候補の曖昧さと型引数の推論の失敗 (6 件)
    - `countof`・`expand`・`__shapeConcat` で使用する、型引数の並びの大きさの計算 (5 件)
    - `-specialize` の型引数の数と、エントリポイントの不足 (2 件)
    - そのほか (8 件): 継承とフィールドの循環、特殊化定数の型変換などです
  - コンパイル先と能力による誤り (20 件)
    - CUDA・OptiX・LLVM・CPU だけの制限 (7 件)
    - 組み込み関数と宣言が必要とする能力の比較 (7 件): 存在しない能力の名前は、書き間違いと判断できるものだけを報告します ([SG0304](../../docs/rules/SG0304.md))
    - コード生成で扱えない型と値 (6 件): 関数型の値、`abort` の書式、構造体の中のリソースなどの一部の形です
  - 自動微分 (7 件): ジェネリックな関数の `CoopVec` の微分、取り込んだモジュールの微分の関数の公開範囲、CUDA・Torch 向けの宣言の誤りなどです。呼び出しでない `__apply(f)` の 1 件は、`-experimental-feature` を指定した場合だけ誤りになるため報告しません
  - `static_assert` の失敗 (6 件): 標準ライブラリの中の検査と、特殊化した後の値が必要なものです
  - リンク時に解決する宣言 (3 件): 値のない `extern static const` (E45001) は、別のモジュールとリンクして値を決めるための書き方です。1 つのファイルの解析では誤りと判断できないため、検査しません
  - そのほか (32 件)
    - 型変換と初期化子 (7 件): ポインターの型変換の曖昧さ、合成されたメソッドの戻り値の型などです
    - 存在しない名前と、参照できない宣言 (7 件): 名前が後のモジュールや標準ライブラリの公開範囲によって決まるものです
    - GLSL の書き方の修飾子 (7 件): メモリの修飾子、入力の変数を必要とする組み込み関数などです
    - 最適化した後の値が必要なもの (3 件): ループの展開の上限と `constexpr` です
    - ベクトルとバッファの要素の型 (3 件)
    - 1 件ずつ異なる検査 (5 件): アトミック操作の対象、特殊化定数の型、`spirv_asm` の構文などです
- HLSL の先走りは、値を返さない経路 (CF0501) を関数の名前の行に報告すること (DXC は閉じ括弧の行) と、意味の誤りがあるファイルで DXC がエントリポイントの不足 (CF0301) を報告しないこと、展開できないループ (HL0604) を DXC がループの属性でなく展開に失敗した命令の行に報告すること、DXC が最初の誤りで検査を終えるファイルで、その前の行の誤った Barrier (HL0706) も報告することなどによる差です
- HLSL の DXC の試験の見落とし 615 件の内訳は、次のとおりです
  - `_Static_assert`・`__decltype` の中の式 (158 件): 式の型を確認するための、試験用の書き方です。1 行に複数の誤りがあり、DXC の組み込みの型の名前を使用します
  - 警告だけのもの (53 件): `-Werror` などで誤りになった、`[-W…]` の付いた警告です
  - 検証器のバージョンによる失敗 (25 件): 試験が指定した検証器のバージョンが古いことによるものです。コードの誤りではありません
  - 構文の誤りを含むファイル (81 件): Shaderlyn も構文の誤りを報告します。宣言を特定できないため、同じファイルのほかの検査を省略します
  - 同じファイルに Shaderlyn も誤りを報告するもの (183 件): 1 つの誤りを報告する行の違いと、1 つの宣言に複数の誤りを並べた試験です
  - Shaderlyn が誤りを報告しないファイル (54 ファイル、115 件)
    - `-default-linkage external` でエクスポートされる関数のリソースと再帰 (15 ファイル): 設定ファイルに対応する項目がありません
    - `<dx/linalg.h>` の行列の型と、`__builtin_LinAlgMatrix` の属性 (7 ファイル)
    - ループを展開した後の値と、繰り返しごとに変わる条件で選択したリソース (8 ファイル)
    - `-rootsig-define`・`-exports`・`-spirv`・ペイロードの修飾子の有無など、設定ファイルに対応する項目がない引数の試験と、SPIR-V 向けの検査 (13 ファイル)
    - テンプレートを特殊化した後の型と、条件を満たさないテンプレートの候補 (3 ファイル)
    - DXIL の検証だけで分かる値と、1 件ずつ異なる検査 (8 ファイル)
- HLSL の FXC の試験と DirectX-Graphics-Samples の見落とし 574 件の内訳は、次のとおりです
  - C++ のキーワードと構文を並べた試験 (400 件): Shaderlyn もファイルの誤りを報告します。FXC は、構文の誤りの後ろの行にも続けて誤りを出します
  - 前の行の誤りの巻き添え (64 件): 誤りのある宣言の名前を、後ろの行で使用した箇所です
  - 警告だけのもの (36 件) と、`_Static_assert`・`__decltype` の中の式 (9 件)
  - そのほか (65 件): DXC だけの構文を使用した行、別の名前の宣言の誤りの巻き添え、FXC と DXC で候補の数が違う多重定義の選択などです
- Unity の誤報告は、次の 3 件です
  - エントリポイントの `#pragma` が存在しないパス ([UN0301](../../docs/rules/UN0301.md))。Unity はエラーを表示せずに SubShader を使用できなくするため、意図して報告しています
  - 2022.3 のレイトレーシングのパス。Unity のスクリプトからコンパイル結果を取得できず、エラーを記録できません
  - DXC の試験のうち、シェーダーモデル 6.5 が必要なパス。Unity はエラーを返さず、使用できないシェーダーとして扱います。ほとんど同じ内容の別の試験では、エラーになります
- Unity の先走りは、ほとんどが UN0302〜UN0304 です。Unity は、ほかのエラーが存在するとこれらを検査しません。残りは、HLSL の先走りと同じ理由です
- Unity の見落とし 545 件 (DXC の試験を書き換えたもの) の内訳は、次のとおりです
  - 1 つの誤りから続けて出る「64-bit atomic operations」の行 (208 件): Shaderlyn も同じファイルに誤りを報告します
  - 同じファイルに Shaderlyn も誤りを報告する、ほかの行 (195 件): 誤りを報告する行の違いと、`<dx/linalg.h>` の行列の型の検査などです
  - Shaderlyn が誤りを報告しないファイル (83 ファイル、142 件)
    - Vulkan 向けのコードの生成と検証の誤り (54 件): DXC の変換の制限と不具合です
    - Unity が値を設定できない変数 (28 件): 値が出力に影響することを確認できない変数と、構造体・定数バッファの中のサンプラーとテクスチャです
    - DXIL の検証の誤りと、そのほか (60 件)
- Unity の見落とし 10 件 (3 つのバージョンに共通) は、次のとおりです
  - 前の行の誤りの巻き添えと、報告する行の違い (4 件)
  - 比較に使用したプロジェクトに URP のパッケージが存在しないことによるもの (1 件)
  - 取り込まれるファイルの中の誤り (3 件): Shaderlyn は、原因の行 (無効な `#pragma once` と、UTF-16 のファイルを取り込む `#include`) に報告します
  - `interface` 型の変数を使用する行 (1 件): 変数の宣言に報告します
  - `#pragma use_dxc` を書いたパスの、テンプレートの関数を呼び出す行 (1 件): テンプレートの宣言に報告します
- Unreal Engine (SM6) の見落とし 223 件の内訳は、次のとおりです
  - 同じファイルに Shaderlyn も誤りを報告する、ほかの行 (180 件): 誤りを報告する行の違いと、付属する DXC に存在しない構文 (`__builtin_LinAlgMatrix` など) から続けて出る誤りです
  - Shaderlyn が誤りを報告しないファイル (20 ファイル、43 件)
    - DXC の内部の誤りと、DXIL の検証の誤り (11 ファイル)
    - `TextureBuffer` の配列 (3 ファイル): エンジンのコンパイラが異常終了します
    - ループの展開と、複雑な分岐を経由するリソースの選択 (3 ファイル): HLSL の見落としと同じ理由です
    - `sizeof` に渡した `enum` と、`__builtin_LinAlgMatrix` の型と、値が定数になる変数を渡した `EvaluateAttributeAtSample` (1 ファイルずつ)
- Unreal Engine (Vulkan SM6) の誤報告と見落としは、Direct3D 12 を前提に検査することによる差です。Direct3D 12 だけで失敗するシェーダーが 73 個、Vulkan だけで失敗するシェーダーが 218 個あります
  ([Vulkan (SM6) との違い](../../docs/guide/environments/unreal.md#vulkan-sm6-との違い))
- Unreal Engine (SM5) の誤報告は、4 ファイルの、FXC でエラーになるコードです。エンジンは、FXC が失敗すると DXC を経由してコンパイルし直すため、`int64_t` などを使用したシェーダーも成功する場合があります。
  FXC でコンパイルできないことを伝えるため、意図して報告しています
- Unreal Engine (SM5) の見落としと先走りは、どちらのコンパイラでも失敗したファイルで、エンジンが DXC の誤りを表示することによる差です。Shaderlyn は FXC の誤りを報告します
- FXC でエントリポイントを指定せずに記録した試験は、Shaderlyn にも、末尾に同じ空のエントリポイントを加えたファイルを解析させます
- DirectX-Graphics-Samples は、エントリポイントとターゲットがファイルごとに異なるので、すべてをライブラリ (`SHADERLYN_HLSL_ARGS="-T lib_6_6"`) として記録しました
