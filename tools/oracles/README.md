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
- `--apis` に `vulkan` を含めると、コンピュートシェーダーは Vulkan のエディターを追加で起動して記録します
- Unity 6.3 の DXC は、`StructuredBuffer` の要素に `matrix` を直接指定したコンピュートシェーダーを SPIR-V へ変換すると、終了しません。DXC の試験の 1 件をこの理由で記録から除きました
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
HLSL の `-T`・`-E`・`-HV`・`-enable-16bit-types`・`-enable-payload-qualifiers`・`-disable-payload-qualifiers`・`-default-linkage`・`-Gec`・`-D`・`-I`。FXC で記録したものは `hlsl: compiler: fxc`) を、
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

## コーパスでの結果 (2027-01-01)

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
正解は、WGSL と Godot は 2026 年 11 月、Slang と HLSL は 2026-12-22、Unity と Unreal Engine は 2026-12-29 に記録したものです。GLSL は、比較のたびに glslang を実行します (glslang の Test は付属の正解を使用します)。どの行も 2027-01-01 に比較した結果です。

### 見落としとして数えない誤り

コンパイラの誤りには、Shaderlyn が報告する必要のないものがあります。たとえば、1 つの誤りからコンパイラが続けて出す行や、コマンドラインの指定そのものの誤りです。
これらを JSON の一覧に書いて `--exclusions=` に指定すると、見落としと誤報告に数えずに、理由ごとの件数を表示します。`compare.mjs` と `compare-glsl.mjs` で使用できます。

```json
{
  "reasons": { "cause": "同じ原因の誤りを、別の行で報告しているもの" },
  "entries": [
    { "file": "Test/a.frag", "line": 12, "message": "undeclared", "reason": "cause", "reportedAt": "CF0302:10" }
  ]
}
```

- `file` はパスの末尾、`message` はコンパイラの文に含まれる文字列です。位置のない誤りでは `line` を省略します
- `reportedAt` には、Shaderlyn が同じ原因を報告するルール ID と行を書きます。その指摘が出なくなると、除外せずに見落としとして数えます
- `kind` に `falsePositive` を書いた項目は、誤報告を除きます
- 一度も使用しなかった項目は、比較のあとに表示します

| 言語 | コンパイラ | コーパス | ファイル | コンパイラの誤り | 誤報告 | 見落とし | 数えない誤り | 先走り |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| GLSL | glslang 16.6.0 | glslang の Test (baseResults) | 1,056 | 301 ファイル | 0 | 0 | 25 行 | — |
| GLSL | glslang 16.6.0 | SaschaWillems/Vulkan・Vulkan-Samples (`--vulkan`) | 523 | 0 | 0 | 0 | 0 | — |
| GLSL | glslang 16.6.0 | ogl-samples | 749 | 101 ファイル | 0 | 0 | 0 | — |
| GLSL | glslang 16.6.0 | opengl-es-sdk-for-android・LearnOpenGL | 393 | 0 | 0 | 0 | 0 | — |
| WGSL | naga 30.0.1 | 誤りの試験・naga・wgpu・webgpu-samples・Bevy | 565 | 248 | 0 | 0 | 0 | 14 |
| Godot | Godot 4.7.2 | 誤りの例・godot-demo-projects・godot-shaders | 618 | 414 | 0 | 0 | 0 | 0 |
| Slang | slangc 2026.19 | slang の tests (`--use-args`) | 4,453 | 965 | 0 | 0 | 171 | 14 |
| Slang | slangc 2026.19 | slang の tests/diagnostics (`--use-args`) | 568 | 448 | 0 | 0 | 70 | 4 |
| Slang | slangc 2026.19 | slang の examples (`--use-args`) | 48 | 5 | 0 | 0 | 4 | 0 |
| Slang | slangc 2026.19 | SaschaWillems/Vulkan (`--use-args`) | 176 | 3 | 0 | 0 | 0 | 0 |
| Slang | slangc 2026.19 | Falcor (`--use-args`) | 441 | 189 | 0 | 0 | 650 | 0 |
| HLSL | DXC 1.10.2611 | DXC の試験 (CodeGenSPIRV を除く。`--use-args`) | 2,980 | 586 | 0 | 0 | 219 | 94 |
| HLSL | DXC 1.10.2611 | DirectX-Graphics-Samples (`-T lib_6_6`) | 359 | 31 | 0 | 0 | 0 | 0 |
| HLSL | FXC 10.1 | DXC の試験の FXC の注記を持つもの (`--use-args`) | 85 | 57 | 0 | 0 | 465 | 1 |
| Unity | Unity 2022.3 | Shaderlyn のテスト用のシェーダー・ShaderProbePack | 260 | 163 | 0 | 0 | 9 | 5 |
| Unity | Unity 6.3 | 同上 | 260 | 164 | 0 | 0 | 9 | 5 |
| Unity | Unity 6.6 | 同上 | 260 | 168 | 0 | 0 | 9 | 5 |
| Unity | Unity 6.3 | DXC の試験を `.shader` と `.compute` に書き換えたもの | 1,473 | 682 | 0 | 0 | 265 | 103 |
| Unreal Engine | UE 5.5.4 (SM6) | DXC の試験を `.usf` に写したもの | 1,824 | 284 | 0 | 0 | 83 | 37 |
| Unreal Engine | UE 5.5.4 (Vulkan SM6) | DXC の試験を `.usf` に写したもの | 1,824 | 429 | 0 | 0 | 785 | 35 |
| Unreal Engine | UE 5.5.4 (SM5) | DXC の試験の FXC の注記を持つものを `.usf` に写したもの | 50 | 35 | 0 | 0 | 328 | 4 |

数えない誤りの理由は、次のとおりです。

- 同じ原因の誤りを別の行で報告しているもの: 構文の誤りの後ろに続く行、誤りのある宣言を使用した行、1 つの誤りを報告する行の違いなどです。
  報告した箇所を修正したコードをコンパイルし、残りの行の誤りがなくなるか、Shaderlyn も残りを報告することを確認しました。HLSL と Unity のほとんどがこの理由です
- コマンドラインの指定の誤りと、対応する設定が Shaderlyn に存在しないオプションによるもの
- 警告を誤りにする指定 (`-Werror` など) によるもの
- 試験が指定した検証器のバージョンが古いことによるもの
- アプリケーションが渡すマクロか、別のモジュールが必要なもの: Falcor の 650 件がすべてこの理由です。
  `SAMPLE_GENERATOR_TYPE`・`SCENE_GEOMETRY_TYPES`・`GROUP_SIZE` などのマクロを定義しないと、`#error` か、未定義の名前の誤りになります
- slangc が呼び出す別のコンパイラの失敗と、試験用の機能だけで発生するコンパイラの内部エラー
- `#error` など、利用者が意図して止めるもの: Shaderlyn は情報 (CF0104) として報告します
- Unreal Engine で、エントリポイントから使用しない関数の誤り: エンジンは、使用しない関数を取り除いてからコンパイルします
- Unreal Engine の Vulkan (SM6) だけの誤り (584 件) と、Direct3D 12 だけの誤り (誤報告 127 件): 対象のプラットフォームを選択する設定が存在せず、Direct3D 12 を前提に検査するためです
  ([Vulkan (SM6) との違い](../../docs/guide/environments/unreal.md#vulkan-sm6-との違い))
- Unreal Engine の `ShaderCompileWorker` が、エラーを出力せずに終了するもの (誤報告 7 件): 記録には誤りが残りませんが、コンパイルには失敗しています

比較の条件と、先走りの理由は、次のとおりです。

- GLSL の誤りのないファイルに出る警告 2 件は、値を返さない経路 (CF0501) です
- GLSL の比較では、Shaderlyn に `glsl: compiler: glslang` を渡します。拡張 (`GL_GOOGLE_include_directive` / `GL_ARB_shading_language_include`) を
  有効にしていない `#include` は glslangValidator だけが誤りにし、glslc は通すためです (ogl-samples の 21 ファイル)
- WGSL の先走りは、naga が最初の誤りで止まった後ろの、本当の誤りです
- Slang の Falcor は、取り込みの場所に `Source/Falcor`・`Source`・`Source/Modules` を渡して記録しました (`SHADERLYN_SLANG_ARGS="-I <Falcor>/Source/Falcor -I <Falcor>/Source -I <Falcor>/Source/Modules"`)。
  Falcor のアプリケーションが定義するマクロは渡していないので、slangc もそれによる誤りを報告します。Shaderlyn も同じ条件で比較します
- HLSL の先走りは、値を返さない経路 (CF0501) を関数の名前の行に報告すること (DXC は閉じ括弧の行) と、意味の誤りがあるファイルで DXC がエントリポイントの不足 (CF0301) を報告しないこと、展開できないループ (HL0604) を DXC がループの属性でなく展開に失敗した命令の行に報告すること、DXC が最初の誤りで検査を終えるファイルで、その前の行の誤った Barrier (HL0706) も報告することなどによる差です
- Unity の先走りは、ほとんどが UN0302〜UN0304 です。Unity は、ほかのエラーが存在するとこれらを検査しません。残りは、HLSL の先走りと同じ理由です
- FXC でエントリポイントを指定せずに記録した試験は、Shaderlyn にも、末尾に同じ空のエントリポイントを加えたファイルを解析させます
- DirectX-Graphics-Samples は、エントリポイントとターゲットがファイルごとに異なるので、すべてをライブラリ (`SHADERLYN_HLSL_ARGS="-T lib_6_6"`) として記録しました
