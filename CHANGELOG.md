# 変更履歴

形式は [Keep a Changelog](https://keepachangelog.com/ja/1.1.0/) に従い、
バージョンの付け方は [セマンティックバージョニング](https://semver.org/lang/ja/) に従う。
CLI、VS Code 拡張、NuGet パッケージは、同じタグで同じバージョンをリリースする。
0.x の間は、パッチバージョンでも公開 API・CLI のオプション・ルール ID を変更することがある。
そうした変更は「変更」「削除」の項目の先頭に **破壊的変更:** と書いて示す。

利用者から見て何が変わるかを書く。実装の変更は、それが挙動か API を変える場合にだけ載せる。

## [未リリース]

### 追加

- HLSL: `--dxc-generate <フォルダー>` で、DXC 1.10 以降に組み込まれたヘッダ (`<dx/linalg.h>`・`<enable_if>`・`<vector_utils>` など) を、利用者の DXC から取り出して出力する。
  設定ファイルの `hlsl: generated` にそのフォルダーを指定すると、取り込みを解決して解析する。DXC の場所は `hlsl: dxc` に書く (省略すると PATH の dxc)
- HLSL: シェーダーモデル 6.9・6.10 の書き方に対応する。`reordercoherent`、`__builtin_LinAlgMatrix [[__LinAlgMatrix_Attributes(…)]]` の型と `dx::__builtin_LinAlg_*`、
  `MaybeReorderThread`、オパシティマイクロマップとクラスターのジオメトリの定数 (`RAY_FLAG_FORCE_OMM_2_STATE`・`CLUSTER_ID_INVALID` など)、`REORDER_SCOPE`
- HLSL: `units:` の `target` に、リンクするまでシェーダーモデルを決めないライブラリ `lib_6_x` を書ける
- HLSL: `hlsl: version: 202x` (DXC 1.10 の確定前の次のバージョン) に対応する。可変長テンプレート (`typename... T`・`args...`・`sizeof...`)、const のメソッド、`mutable`、
  条件式の `__has_feature` / `__has_extension` を読み、`__HLSL_VERSION` を 2029 として定義する
- HL0501: 演算子を使用できない型の値に使用した式。浮動小数のビット演算、bool の変数への算術の複合代入と増減、`double` の `%`、
  最小精度の符号付き整数 (`min16int`・`min12int`) の `/`・`%`、サンプラー・テクスチャ・バッファの値への演算子と、それらを条件にした条件演算子を報告する
  (FXC の X3082・X3020・X3022・X3684・X3706 と、DXC の同じ内容の誤り。[HL0501](docs/rules/HL0501.md))
- HL0401: 宣言の場所や型に使用できない修飾子と、一緒に使用できない修飾子の組 (局所変数の `groupshared`、構造体のフィールドの `const`、仮引数の外の `in`・`out`、
  行列でない型の `row_major`、`nointerpolation` と `linear` など)。DXC と FXC で決まりが違うものは、コンパイルするコンパイラのどれかが誤りにする場合に報告する ([HL0401](docs/rules/HL0401.md))
- HL0212: 宣言の型に合わない種類のレジスタ (サンプラーの `c`、書き込みのできる資源の `t` など) と、誤った `register` の書き方 (cbuffer へのシェーダーの種類の指定、
  同じ種類のレジスタの重複、誤った空間、FXC のシェーダーモデル 5.1 より前での空間など。[HL0212](docs/rules/HL0212.md))
- HL0213: 誤った `packoffset` (cbuffer・tbuffer の外の変数、4 成分の境界をまたぐ位置、`c` 以外のレジスタ、重なり、FXC での指定の有無の混在など。[HL0213](docs/rules/HL0213.md))
- HL0502: 組み込み関数の、暗黙の変換をせずに特定の型だけを受け付ける引数に、ほかの型の値を渡している呼び出し (Interlocked の関数の `float` やベクトルの対象、
  `asuint` の `double`、`WaveActiveBitAnd` の `int`、`fma` の `float` など)。引数の型の表は DXC の組み込み関数の表から作る ([HL0502](docs/rules/HL0502.md))
- HL0402: レイトレーシングのペイロードのアクセス修飾子 (`: read(…)`・`: write(…)`) の誤り。値を書き込むステージか読み取るステージが存在しない組み合わせ、
  同じ修飾子の重複、caller・anyhit・closesthit・miss 以外のステージ ([HL0402](docs/rules/HL0402.md))
- HL0503: ベクトルや行列の値を、変換できない形の型へ明示的に型変換している式 (`(float4)uv`・`(float2)m2x2` など)。
  規則は DXC と FXC で、成分が 1 から 4 のすべての形の組を確認したもの ([HL0503](docs/rules/HL0503.md))
- HL0504: 二項演算子の両辺が、形を揃えられないベクトルと行列である式 (`float2 + float2x2`・`float1x2 + float2x1` など。[HL0504](docs/rules/HL0504.md))
- HL0505: 書き込めない先への代入・複合代入・増減と、それらを `out` / `inout` の仮引数に渡す呼び出し。`const` の変数、定数バッファの変数、
  読み取り専用の資源の要素 (`StructuredBuffer`・`Texture2D` など)、成分が重複するスウィズル、演算の結果を対象にする。
  Unity と Unreal の FXC は定数バッファの変数への書き込みを受け付けるため、その場合は DXC でもコンパイルするコードだけを報告する ([HL0505](docs/rules/HL0505.md))
- HL0601: エントリポイントから到達する関数の再帰。ほかの関数を経由する呼び出しと構造体のメソッドを含む ([HL0601](docs/rules/HL0601.md))
- HL0403: テクスチャやバッファの、使用できない要素の型 (`Buffer` の構造体・行列・16 バイトを超えるベクトル、`StructuredBuffer` のサンプラーなど。[HL0403](docs/rules/HL0403.md))
- HL0214: エントリポイントの仮引数・戻り値と、そこで使用する構造体のフィールドの、セマンティクスの付け忘れ ([HL0214](docs/rules/HL0214.md))
- HL0701: コンピュート・ジオメトリ・ハル・ドメインシェーダーの、属性と仮引数の誤り。`[numthreads]` などの不足と範囲外の値、
  `triangle` などの入力の配列の大きさ、値を返せないステージの戻り値など ([HL0701](docs/rules/HL0701.md))
- HL0506: スカラーでない値を、`if`・`while`・`do`・`for` の条件か `switch` の値に使用している文 (`if (color > 0)` など。[HL0506](docs/rules/HL0506.md))
- HL0507: 配列の値の誤った使用 (要素の型か総数が一致しない代入、演算子・条件演算子・組み込み関数での使用、`.x` などのメンバー) と、スカラーか構造体に付けた添字 (`v[0][0]` など。[HL0507](docs/rules/HL0507.md))
- HL0508: 成分の数がテクスチャやバッファの次元と一致しない添字 (`RWTexture2D` に `uint3` の `SV_DispatchThreadID` を指定するなど) と、添字・`.mips`・`.sample` を使用できない型での使用 ([HL0508](docs/rules/HL0508.md))
- HL0602: 実行時の条件によって異なるグローバルなリソースを指す変数や式の使用と、リソースを代入していない変数の使用 ([HL0602](docs/rules/HL0602.md))
- HL0404: `vector`・`matrix` に指定した、使用できない要素の型と範囲外の要素の数 ([HL0404](docs/rules/HL0404.md))
- HL0509: テクスチャ・バッファ・ストリームのメソッドに渡した、数か型がどの多重定義とも一致しない引数と、要素の型によって使用できないメソッド ([HL0509](docs/rules/HL0509.md))
- HL0356: ステージが決まっている組み込み関数の、ほかのステージでの使用も報告する。グループの同期・`groupshared` の変数の読み取り・`QuadReadAcrossX` など・
  レイトレーシングの関数 (`TraceRay`・`ReportHit`・`WorldRayOrigin` など)・`SetMeshOutputCounts`・`DispatchMesh` を対象にする。
  レイトレーシングのシェーダーでの微分と、LOD を指定しないサンプリングも報告する
- HL0607: DXC でコンパイルする場合も、値を代入していない変数の演算と、UAV への書き込みを報告する。FXC では、`if` の条件・UAV への書き込み・関数の引数での使用も報告する
- HLSL: 構造体のメソッドと名前空間の関数を、エントリポイントから到達する関数に含める。HL0605・HL0607・HL0609・HL0613 などが、これらの関数の中も検査する
- HLSL: 関数の仮引数に、どの呼び出しも同じ定数を渡す場合は、その値を使用して範囲外の添字 (CF0510) と終わらないループ (HL0605) を検査する
- HLSL: 条件が定数の分岐では、実行される側のコードを検査し、実行されない側だけを除く。HL0211・HL0703・HL0609・HL0613 などが対象になる
- HL0211: 定数の実引数によって必ず `return` する関数の、その後のコードだけで参照するリソースを報告しない
- HL0607: エントリポイントから呼び出される関数の中の変数と、代入する前に読み取った `out` の仮引数も報告する
- HLSL: 設定 `hlsl: default-linkage` で、ライブラリの既定のリンケージ (DXC の `-default-linkage`) を指定できる。`external` の場合は、`export` を付けていない関数も、
  リソースの受け渡し・ステージで使用できない関数・再帰などの検査の対象にする。`lib_6_x` の再帰は、設定によらず報告する
- HL0701: パッチ定数関数の入力に使用できないセマンティクスと、対応する入力か出力がハルシェーダーに存在しない `InputPatch`・`OutputPatch` も報告する。
  FXC では、`out` の仮引数で値を返すハルシェーダーと、`InputPatch` の仮引数も戻り値も存在しないハルシェーダーを報告する
- HL0701: ライブラリの、名前空間の中の `export` の関数と、呼び出しているが定義の存在しない関数でのリソースの受け渡しも報告する (DXC)
- HL0214: ライブラリの `[shader]` を付けていない関数のうち、`[patchconstantfunc]`・`[domain]` などの属性から DXC がステージを決めるものも検査する
- HLSL: `[Shader("compute")]`・`[NumThreads(…)]` のように大文字を含む属性の名前も認識する。FXC の `[Unroll]` は、FXC と同じく無視する
- HL0604: `GetDimensions` で受け取った大きさで回数が決まるループの `[unroll]` も報告する
- HL0601: 構造体の外で定義したメソッドの再帰も報告する
- HL0605: 変数が条件から遠ざかるループ (`for (int i = 0; i < 10; i--)` など) も報告する (DXC)
- HL0602: グローバルな配列の、異なる要素を選択するコードも報告する (FXC)
- HL0412: 実引数の型から決まるテンプレートの引数を使用した条件も検査する
- SG0604: ベクトルの成分・配列の要素と、ループの最初の繰り返しで 0 になる値での割り算も報告する
- SG0413: 実引数の型から決まる型引数と、`sizeof(T)` を使用した条件も検査する
- SG0601: `property`・`__subscript`・演算子・`extension` のメソッドの再帰も報告する
- SG0602: メソッドと名前空間の関数の中の、`none` の `Optional` の `value` も報告する
- SG0507: `Op` で始まる、存在しない命令の名前も報告する
- SG0510: `Tuple` の値の変換も検査する
- Slang: `let x = 1, y = 2;` のように、1 つの `let`・`var` で 2 つ以上の変数を宣言したコードを、構文の誤りとして報告する (CF0001)
- HL0605: 変数の値が変わらない `for`、`uint` の変数の `i >= 0`、値の変わらない入力を条件にしたループも報告する
- HLSL: 構造体の値を含む波括弧の初期化子の、成分の数の不一致も報告する。`Load<S>(offset)` で読み取った構造体と配列の、誤った使用も報告する
- HL0604: `[unroll]` を付けていない外側のループの変数で回数が変わる、内側のループの `[unroll]` も報告する (DXC)
- HL0356: `[patchconstantfunc]` に指定した関数も、ハルシェーダーとして検査する
- CF0510: 定数バッファのベクトルと配列に、範囲を超える値を持つ変数を添字として使用した式も報告する (DXC)
- HL0211: DXC と FXC のシェーダーモデル 5.1 で、リソースの配列が使用する番号の範囲と、空間を指定した宣言の重なりも報告する。DXC では、大きさを指定しない配列と、ほかの宣言の衝突も報告する
- HL0701: パッチ定数関数の `InputPatch`・`OutputPatch` の要素の型の不一致と、メッシュシェーダーのペイロードと出力の大きさの合計の超過も報告する。
  `[patchconstantfunc]` に指定した関数が多重定義されている場合と、大きさを式で指定した `groupshared` の配列も検査する
- HL0355: 関数の仮引数を `GetAttributeAtVertex`・`EvaluateAttribute*` に渡しているコードも、呼び出し元が渡す値をたどって検査する
- CF0310 (HLSL): `Settings::_Tint` のように、定数バッファか変数の名前で修飾した式も報告する
- HL0510: 実行時に決まる条件によって異なる値になる変数を使用したオフセットも報告する
- HL0703: シェーダーモデル 6.10 以降での、ノードシェーダーとノードの入出力の型の使用も報告する (DXC)
- HL0405: ライブラリの `export` の関数で受け渡す、ノードの入出力の型も報告する。HL0401: 関数に付けた `static` と `export` の組も報告する (DXC)
- CF0406: 構造体で定義した演算子の仮引数の型に、右辺の値を変換できない式も報告する (DXC)
- HL0610: `switch`・`break`・`continue` の誤り。重複する `case`、定数でない `case` の値、ループなどの外の `break`・`continue`、
  FXC での `break` の付け忘れと `switch` の中の `continue`、DXC での変数の初期化を飛び越す `case` を報告する ([HL0610](docs/rules/HL0610.md))
- HL0420: 変数の呼び出しと、値の代わりに使用した関数・型・定数バッファの名前 (`color * Brightness`、`Settings._Tint` など。[HL0420](docs/rules/HL0420.md))
- HL0512: 片方だけがリソースの条件演算子も報告する
- HL0408: インターフェイスのメソッドの、実装の不足 (FXC) と戻り値の型の不一致も報告する
- HL0403・HL0406・HL0513: FXC が受け付けない構造体の要素、`asuint` などを使用した配列の大きさ、定数バッファの変数を対象にした `InterlockedAdd` も報告する
- HL0419: 列挙子に指定した整数の定数でない値と、違う列挙型の `case`、`enum class` の値の添字などの、列挙型の誤った使用 (DXC。[HL0419](docs/rules/HL0419.md))
- HL0609: 1 つのエントリポイントでの、同じ `RWStructuredBuffer` への `IncrementCounter` と `DecrementCounter` の両方の使用 ([HL0609](docs/rules/HL0609.md))
- HL0706: `RAYQUERY_FLAG_ALLOW_OPACITY_MICROMAPS` を指定していない `RayQuery` での `RAY_FLAG_FORCE_OMM_2_STATE` の使用と、`Barrier` に渡した、メモリの種類と同期の範囲の誤った組み合わせ、コンパイル時に決まらない値、ステージで指定できない値 (DXC。[HL0706](docs/rules/HL0706.md))
- HL0418: `auto` の、初期値の不足・型を決められない初期値・使用できない場所での使用 ([HL0418](docs/rules/HL0418.md))
- HL0417: `const` の `RayQuery` と `dx::HitObject` の値からの、状態を変更するメソッドの呼び出しも報告する
- HL0508: 2 つ目の添字を付けていない `.mips[i]` と `.sample[i]` の値の使用も報告する
- HL0401: `vector<…>`・`matrix<…>` に付けた `snorm`・`unorm` の誤りも報告する
- CF0312・HL0509: `RayQuery` と `dx::HitObject` の、存在しないメソッドと、受け付けない引数も報告する
- HL0703: `RayQuery` と `dx::HitObject` の、シェーダーモデル 6.10 で追加されたメソッドも報告する
- HL0510: テクスチャの `Sample`・`Load` などに渡したオフセットのうち、コンパイル時に決まらない値と、-8 以上 7 以下でない値 ([HL0510](docs/rules/HL0510.md))
- HL0702: ワークグラフのノードシェーダーの、`[NodeLaunch]` と組み合わせられない属性と入力・グリッドの大きさ・入力と出力の属性・`SV_DispatchGrid` の誤り ([HL0702](docs/rules/HL0702.md))
- HL0511: 優先順位が同じ多重定義が複数あり、呼び出す関数を 1 つに決められない呼び出し (FXC の X3067、DXC の `call to … is ambiguous`)。
  `f(half)` と `f(float)` に対する `f(0.5)` や、FXC での、プロトタイプと定義で `const` の有無が違う関数の呼び出しなど。優先順位の規則は FXC と DXC で測定したもの ([HL0511](docs/rules/HL0511.md))
- CF0405: 配列を宣言していないシェーダーでも、配列の仮引数に配列でない値を渡す呼び出しを報告する (HLSL)
- HL0403: ノードシェーダーのレコードに指定した、構造体でない型と、フィールドを持たない構造体も報告する
- CF0510: ベクトル・行列・多次元の配列・構造体の配列のフィールドの、範囲を超えた添字と、負の添字も報告する (HLSL)。
  添字には定数どうしの計算・`static const` の変数・列挙子を使用でき、FXC では書き換えていない変数と、回数の決まったループの変数の値も確認する
- HLSL: typedef で名前を付けた配列 (`typedef float Pair[2];`) を、元の配列として検査する。1 つの typedef に複数の名前を書いたもの (`typedef int A[2], B;`) にも対応する
- HL0503: 行列から、成分の少ない配列や構造体への明示的な型変換も報告する (FXC)
- CF0312: テクスチャ・バッファ・サンプラー・数値に存在しないメソッドの呼び出しと、括弧を付けずに書いたメソッドの名前 (HLSL)
- HL0505: `GetDimensions` などのメソッドが結果を書き込む引数に渡した、`const` の変数・定数バッファの変数・読み取り専用のリソースの要素
- HLSL: 宣言されていない型の名前 (`Float3 color;`・`ulong count;`・`Buffer<Foo>` など) を CF0310 で報告する。これまでは変数と関数の名前だけを確認していた。
  使用する位置より後ろで宣言した構造体、名前空間を指定していない型、コンパイラに存在しない型 (FXC の `RayDesc` など) も対象にする
- HLSL: `int64_t`・`float32_t`・`float16_t` などを使用できない設定 (`enable-16bit-types` の指定がない場合など) での使用を、汎用の HLSL と Unreal でも HL0003 で報告する
- HL0403: `RWTexture2D`・`StructuredBuffer`・`ConstantBuffer` などの、省略できない要素の型の省略も報告する
- HL0403: リソースをフィールドに持つ構造体を、`StructuredBuffer`・ノードシェーダーのレコード・`ConstantBuffer` の配列の要素に指定した場合と、`groupshared` の変数に指定した場合 (FXC) も報告する
- HL0505: グローバルなテクスチャ・バッファ・サンプラーへの代入を、DXC でも報告する
- HL0701: `[shader("…")]` の誤った値と、値の異なる `[shader]`・`[WaveSize]` の重複も報告する (DXC)
- HL0405: `dx::HitObject`・線形代数の行列・成分が 5 つ以上のベクトルを、定数バッファ、エントリポイントの入出力、`groupshared` の変数などの使用できない場所で使用しているコード (DXC。[HL0405](docs/rules/HL0405.md))
- HL0216: 大きさの上限 (65536 バイト) を超える `cbuffer`・`ConstantBuffer<T>`・グローバル変数。FXC では使用しない `cbuffer` も報告する ([HL0216](docs/rules/HL0216.md))
- HL0512: テクスチャ・バッファ・サンプラー・文字列・関数の名前の、変換できない型への代入・初期化・型変換と、実引数・戻り値での使用。
  要素の型が違うリソース (`Texture2D<float4>` と `Texture2D<float>` など) の間の代入も報告する ([HL0512](docs/rules/HL0512.md))
- HL0406: 配列の大きさの誤り。定数ではない変数 (定数バッファの変数や仮引数) を使用した大きさ、負の値、範囲外の値と、省略できない場所での省略を報告する ([HL0406](docs/rules/HL0406.md))
- HL0407: HLSL では使用できない初期化の書き方。構造体と配列のコンストラクター、変数の初期化子以外の `{ … }`、`float2 v(1, 2);`、`float3()`、
  構造体のフィールドの既定の値を報告する ([HL0407](docs/rules/HL0407.md))
- HL0408: 数値・リソース・`enum` の型か、自分自身を継承している構造体と、継承元の誤った組み合わせ ([HL0408](docs/rules/HL0408.md))
- HL0603: ループと分岐の属性の、一緒に使用できない組み合わせ (`[loop][unroll]`・`[branch][flatten]` など) と、誤った引数 ([HL0603](docs/rules/HL0603.md))
- HL0701: `[WaveSize]` の誤った値とシェーダーモデル、コンパイルするステージでは使用できない属性 (ピクセルシェーダーの `[numthreads]` など)、FXC での属性の重複と大文字・小文字の違いも報告する ([HL0701](docs/rules/HL0701.md))
- HL0402: シェーダーモデル 6.7 以上で必須になる、ペイロードの `[raypayload]` とアクセス修飾子の不足も報告する。設定 `hlsl: payload-qualifiers` で、必須にするかを指定できる ([HL0402](docs/rules/HL0402.md))
- HL0003: 入れ子の型引数を閉じる `>>` (`Buffer<vector<float, 4>>`) を報告する。HLSL 202x より前の DXC と FXC は受け付けない ([HL0003](docs/rules/HL0003.md))
- CF0302: システム値の型を、DXC と FXC のすべてのステージと型の組を確認した結果で検査する。最小精度の型・`half`・`bool` と、`SV_ClipDistance` の配列も対象にする ([CF0302](docs/rules/CF0302.md))
- HL0701: ピクセルシェーダーの出力に使用できないセマンティクス、`SV_DepthGreaterEqual` などに必要な `centroid` の付け忘れ、テッセレーションの係数の不足と大きさ、
  入出力に使用した `double` と 64 ビットの整数も報告する ([HL0701](docs/rules/HL0701.md))
- HL0356: ピクセルシェーダー以外での、`RasterizerOrdered` で始まるリソースの読み取りも報告する ([HL0356](docs/rules/HL0356.md))
- HL0403: `ConstantBuffer`・`TextureBuffer` の要素に指定した、構造体でない型 (`ConstantBuffer<float4>` など) も報告する。
  FXC では、`typedef` で名前を付けた構造体と、フィールドの存在しない構造体も報告する ([HL0403](docs/rules/HL0403.md))
- HL0608: `cbuffer` の中のリソースの配列と、リソースを持つ構造体の配列の、実行時に決まる添字も報告する (DXC と FXC。[HL0608](docs/rules/HL0608.md))
- HL0411: DXC でコンパイルする、エントリポイントの多重定義も報告する ([HL0411](docs/rules/HL0411.md))
- SG0301: 制約が宣言していないジェネリックの型の値の演算 (`T : IComparable` の `x + x`、`T : IFloat` の `x += y`、`vector<T, 3>` の演算など) と、
  `sin` などの組み込み関数に渡した値、`Optional`・`Tuple`・列挙型の値に使用できない演算子を報告する。列挙型と `bool` を枝に指定した `?:` の誤報告も修正した
- SG0510: 条件に指定したジェネリックの型の値、`T(0)` で作成できないジェネリックの型、インターフェイスの値から構造体への型変換、数値に代入したリソースの配列を報告する。
  スカラーと行列の間の暗黙の変換は、要素の型に合わせて検査する
- SG0511・CF0412: 継承した構造体とジェネリックの構造体に渡した、多すぎる引数と初期化子も報告する
- SG0363: 成分の数を推論するベクトルと配列の仮引数に渡した、構造体とリソースも報告する
- SG0413: 定数バッファーの値と、入力の値で初期化した局所変数を条件に使用した `static_assert` も報告する
- SG0360: 代入し直した局所変数、`out` の仮引数、`IDifferentiable` の構造体の値、リソースの配列と `ParameterBlock` の中のバッファへの書き込みも、微分を失う代入として報告する
- CF0412 (Slang): 仮引数の既定の値に書いた、多すぎる初期化子も報告する
- CF0406 (Slang): 入れ子の名前空間に存在しない名前と、`Tuple` の値に使用したスウィズルも報告する
- HL0406 (Slang): 配列の大きさに使用したベクトル・`,`・整数の `&&` も報告する
- Slang: 構造体の中で宣言した別名と同じ名前のジェネリックの型の仮引数を、別名の型として扱う誤りを修正した
- HL0420: 構造体の `static` のメソッドの中と `S::f()` の形での、`static` でないメンバーの使用も報告する。FXC では、変数・派生した構造体・別名からの `static` のメンバーの参照も報告する
- HL0613: 複数のスレッドが同じ要素に異なる値を書き込むコードの判定を、FXC の判定に合わせて広げた。`groupshared` の変数と、スレッドの番号から計算した添字・値も対象にする
- HL0701: `[shader("…")]` で宣言したステージに必要な属性が存在しない関数を、エントリポイントでない場合も報告する (DXC 1.8 以降)
- HL0704: ライブラリ以外の `[noinline]` の関数で受け渡せない仮引数と戻り値も報告する (DXC)
- HL0702: `OutputComplete` を呼び出した後のレコードの使用、使用していないノードの仮引数、レコードの `SV_DispatchGrid` の重複と型の誤りも報告する
- HL0401・HL0402・HL0403・HL0406・HL0414・HL0507: 別名を付けた名前のない `class`、誤った引数の `read`・`write`、リソースを含む構造体のレコード、大きさの省略と代入の式、
  名前空間の中の `string`、配列の `.Length` (DXC) も報告する
- HL0412・HL0422: `__is_same`・`__decltype` による型の比較の失敗、1 つに決まらない可変長のテンプレートの呼び出し、線形代数の行列の変換で一致しない要素の型も報告する
- HL0003: 構造体の中の `cbuffer`、変数を宣言しない名前のない構造体、関数ポインターの `typedef` も報告する
- CF0406・HL0501: 名前のない構造体、メンバーの並びが違う構造体、数値と構造体の間の変換も報告する
- UN0304: コンピュートシェーダーと Vulkan も対象にする。`Texture1D`・`tbuffer`・64 ビットの変数・構造体の変数・`ConstantBuffer` の配列などを、Unity のバージョンとコンパイラごとに確認する
- UN0305: コンピュートシェーダーと Vulkan も対象にする。DXC が SPIR-V に変換できない書き方と、Unity に付属する DXC に存在しない組み込み関数を報告する
- UE0004: 使用しているテンプレートの関数の中も検査する
- HL0502: `select`・`and`・`or` に渡した、リソースと構造体の値も報告する
- Unreal Engine: 前処理が `#define` に置き換える `COMPILER_DEFINE` を認識する
- Unreal Engine: 構造体の外で定義した演算子を報告する。付属する DXC がコンパイルの途中で異常終了するため
- HL0211: `cbuffer` と `tbuffer` どうしのレジスタの重複も報告する
- HL0424: 構造体に変換したリソースの直接の使用、`and`・`or` に渡した浮動小数の値、`S s = { (S)0 };` の形の初期化を報告する
- CF0510: 大きさを省略した配列 (`float4 v[] = { … };`)、リソースの配列、定数を渡した関数の戻り値の添字も検査する
- UN0305: DXC が異常終了する書き方 (メンバーの型が異なる構造体への型変換、継承した構造体の `{ }` による初期化など) を追加する
- HL0407: テンプレートの構造体のコンストラクターと、名前のないビットフィールドを持つ構造体の初期化子の成分の数を検査する
- GLSL (CF0403・CF0406・CF0501 など): 配列と構造体の値の、代入・初期化・`return`・比較・条件演算子での型の不一致も報告する
- Slang: 次の検査を追加した
  - 能力とコンパイル先: CUDA の協調行列の大きさと要素の型、NVAPI の `HitObject::Invoke`、`String` を使用できないコンパイル先 (SG0411)
  - 型と変換: 入れ子の型・ポインターのアドレス空間・`CoopVec` の作成・複数の `__init` を経由する変換、`__shapeConcat` で連結できない並び
  - ジェネリック: 仮引数から決められない型引数と、1 つに決まらない多重定義
  - そのほか: 循環する継承、特殊化が終わらない再帰、終わる回数が決まらない `[ForceUnroll]`、標準ライブラリの `internal` の関数の呼び出し、微分できない値を渡す自動微分、行を続ける `\` の後ろの空白
- HL0411: 構造体と名前空間の外に書いた関数の定義 (`float S::f(int x) { … }`) と一致する宣言が、中に存在しない場合も報告する
- HL0003: FXC で使用できない、構造体の中の名前を付けた構造体も報告する
- HL0419: 列挙型の値に対するメンバー・成分・添字の参照も報告する (DXC)
- CF0310 (HLSL): 構造体の中で宣言した型と列挙子を、構造体の外で修飾せずに使用している箇所と、宣言が存在しない `struct T x;` も報告する
- CF0312 (HLSL): テンプレートの型引数で決まる型の、存在しない成分も報告する
- HL0704: レイトレーシングのエントリポイントに付けた `[RootSignature]` も報告する ([HL0704](docs/rules/HL0704.md))
- CF0401: `groupshared` の仮引数に渡した、`groupshared` でない値と型の異なる値も報告する ([CF0401](docs/rules/CF0401.md))
- HL0405: `void` の変数・仮引数・フィールド、使用できない `sizeof`、構造体の中の `typedef`、`TraceRay` などに渡した構造体でない値も報告する ([HL0405](docs/rules/HL0405.md))
- HL0504: 条件演算子 (`?:`) の条件と値の成分の数が一致しない式も報告する ([HL0504](docs/rules/HL0504.md))
- HL0404: `vector`・`matrix` の要素の数に指定した、コンパイル時に決まらない変数も報告する ([HL0404](docs/rules/HL0404.md))
- HL0407: 大きさを省略した配列の、初期化子の成分の過不足も報告する ([HL0407](docs/rules/HL0407.md))
- HL0512: ノードシェーダーのレコードと出力を、型の異なる変数に代入しているコードも報告する ([HL0512](docs/rules/HL0512.md))
- HL0401: `export` か `[noinline]` を付けた関数の、`groupshared` の仮引数も報告する ([HL0401](docs/rules/HL0401.md))
- HL0405・HL0408: 整数でない型を基にした列挙型と、`RayDesc` などの組み込みの型の継承も報告する
- CF0312・HL0417 など: `ConstantBuffer<T>`・`TextureBuffer<T>` の変数から参照した `T` のメンバーとメソッドも検査する。`RayDesc` などの組み込みの構造体のメンバーも対象にする
- HL0409: 浮動小数の接尾辞 `f16`・`f32`・`f64` の誤りも報告する ([HL0409](docs/rules/HL0409.md))
- HL0403: ノードシェーダーのレコードに指定した `vector`・`matrix`・列挙型も報告する
- CF0410 など: 型引数を付けた `ByteAddressBuffer` の `Load<T>` の値の型も検査する
- HL0405: ライブラリの `export` の関数の仮引数と戻り値に使用したリソースも報告する ([HL0405](docs/rules/HL0405.md))
- HL0405: `ReportHit`・`DispatchMesh` などに渡す構造体、パッチ定数関数の仮引数と戻り値、`Load`・`Store` の型引数、`typedef`・`using` で付けた別名も検査する。
  成分が 5 つ以上のベクトルのスウィズルも報告する
- HL0703: シェーダーモデル 6.10 で追加された線形代数の関数 (`dx::__builtin_LinAlg_…`) も報告する
- HLSL: `using Name = Type;` で付けた別名を、`typedef` と同じく元の型として検査する
- HLSL: `defines` と `--define` で指定したマクロを展開したコードの誤りを、マクロを使用した位置に報告する。`##` で連結した名前の誤りも、マクロを呼び出した位置に報告する
- HL0356: `#if` の条件によって使用する箇所では、報告する構成をメッセージに表示する
- HL0509: `Load<string>`・`Load<dx::HitObject>` など、使用できない型引数も報告する ([HL0509](docs/rules/HL0509.md))
- CF0310: `dx::` も `using namespace dx` も付けていない `HitObject::…` と `MaybeReorderThread` の呼び出しを報告する (HLSL)
- HL0410: 予約語や組み込みの型の名前を使用した、変数・仮引数・関数・構造体などの名前 (`float point`・`int new`、FXC での `sampler`・`texture`・`pass` など。[HL0410](docs/rules/HL0410.md))
- HL0604: 繰り返しの回数がコンパイル時に決まらないループの `[unroll]` (`[unroll] for (uint i = 0; i < _Count; i++)` など)。FXC では、1024 回以上のループの `[unroll]` も報告する ([HL0604](docs/rules/HL0604.md))
- HL0605: 条件が常に真で、`break` も `return` も存在しないループ ([HL0605](docs/rules/HL0605.md))
- HL0606: 値を代入していない成分が存在する、`out` の仮引数 (FXC) と、エントリポイントのシステム値の出力 (`SV_Position`・`SV_Depth` など。DXC と FXC。[HL0606](docs/rules/HL0606.md))
- HL0607: FXC でコンパイルするエントリポイントの、値を代入していない変数の演算 (`float3 color; color += light;` など) ([HL0607](docs/rules/HL0607.md))
- HL0411: 同じ関数の宣言と定義で一致しない、戻り値の型・`static` の有無・仮引数の既定値 ([HL0411](docs/rules/HL0411.md))
- HL0608: 実行時に決まる値を使用した、テクスチャ・サンプラー・バッファの配列の添字 (FXC のシェーダーモデル 5.0 以前の X3512。[HL0608](docs/rules/HL0608.md))
- HL0703: ターゲットのシェーダーモデルが対応していない、組み込みの関数・メソッド・型 ([HL0703](docs/rules/HL0703.md))
- HL0215: 整数の値に付けた `centroid`・`linear` など、値に使用できない補間の修飾子 ([HL0215](docs/rules/HL0215.md))
- HL0412: DXC でコンパイルするコードの、条件が成り立たないか、条件が定数式でない `_Static_assert` ([HL0412](docs/rules/HL0412.md))
- HL0413: 初期値のない `const` の局所変数 (FXC) と、定義が存在しないか、構造体の中では初期化できない静的なメンバー ([HL0413](docs/rules/HL0413.md))
- HL0414: `string` を使用できない場所 (関数の戻り値、DXC では仮引数・局所変数・構造体のメンバー・配列など) での使用と、`string` の変数の正しくない初期値 ([HL0414](docs/rules/HL0414.md))
- HL0415: DXR のサブオブジェクト (`GlobalRootSignature`・`TriangleHitGroup` など) の、値の数と種類、宣言する場所の誤り ([HL0415](docs/rules/HL0415.md))
- HL0416: ビットフィールドの、型のビット数を超えるビット数、整数でない型、構造体のメンバー以外での指定 ([HL0416](docs/rules/HL0416.md))
- HL0513: `InterlockedAdd` などの対象に、局所変数・`static` の変数・仮引数か、`RWTexture2D<uint2>` などの成分を指定した呼び出し ([HL0513](docs/rules/HL0513.md))
- HL0417: HLSL 202x の、`const` の値からの `const` でないメソッドの呼び出しと、`const` のメソッドの中での書き込み ([HL0417](docs/rules/HL0417.md))
- HL0704: `[numthreads]`・`[domain]`・`[maxvertexcount]`・`[clipplanes]` などの属性の、正しくない数と種類の引数と、変数・文・構造体などに付けた関数の属性 ([HL0704](docs/rules/HL0704.md))
- HL0705: ワークグラフのノードのレコードと出力の型に存在しない、メソッド・メンバー・添字の使用と、`[NodeTrackRWInputSharing]` を付けていないレコードの `FinishedCrossGroupSharing` の呼び出し ([HL0705](docs/rules/HL0705.md))
- HL0505: 読み取り専用のノードのレコード (`ThreadNodeInputRecord` など) のメンバーへの書き込みも報告する
- HL0702: `[NodeTrackRWInputSharing]` を付けたレコードを `RWDispatchNodeInputRecord` 以外の入力に使用した場合も報告する。1 つの仮引数に複数の誤りがある場合は、すべて報告する
- HL0603: 回数に文字列を指定した `[unroll("2")]` も報告する (DXC)
- HL0003: HLSL 2021 以前での `const` のメソッド・`mutable`・可変個の型引数、DXC での `namespace A::B` と `cbuffer` の中の `typedef` など、HLSL 202x で取り除かれた `shared`・`uniform`・`interface` なども報告する
- HL0404・HL0403: 要素の型に指定した `string` と、`static const` の変数で指定した範囲外の要素の数も報告する
- HL0512: 数値から `string` への変換と、`auto` か数値の変数に代入した `ResourceDescriptorHeap[i]` も報告する
- HL0401: `row_major` と `column_major` の組、型引数と型変換の修飾子 (`vector<row_major float, 2>` など)、typedef の別名と一致しない修飾子、型名の後ろに書いた修飾子 (`float4 row_major m`)、`precise const` の関数 (FXC) も報告する
- HL0003: FXC での `_Static_assert` と、HLSL 202x より前の `static_assert` も報告する
- HL0501 / HL0512: `ConstantBuffer<T>`・`TextureBuffer<T>` の値への演算子と、`T` 以外の型への変換も報告する
- HL0601: `S::f` と書いて呼び出す静的なメソッド、名前空間の関数、テンプレートの関数の再帰も報告する
- HL0701: ノード以外のエントリポイントに付けたノードの属性 (DXC)、属性の重複 (FXC)、メッシュシェーダーの `primitives` に付けた `centroid`・`sample` も報告する
- HL0003: FXC が宣言しない組み込み関数 (`WaveActiveSum`・`TraceRay`・`select` など) と型 (`FeedbackTexture2D`・シェーダーモデル 5.0 以前の `ConstantBuffer<T>` など) も報告する
- HL0356: `GetRenderTargetSampleCount`・`GetRenderTargetSamplePosition` のピクセルシェーダー以外での使用と、DXC のコンピュートシェーダーの微分に必要な `[numthreads]` の条件
- CF0302: セマンティクス (`SV_Barycentrics`・`SV_ViewID`・`SV_ShadingRate` など) に対応していない、DXC のシェーダーモデル
- HL0602: 書き込みのメソッド (`Store` など) に渡した値、`static` の変数、配列の仮引数、レイトレーシングのシェーダーでの、1 つに決まらないリソースの使用
- HL0409: コンパイラが受け付けない数値リテラル (`1f`・`1.0lf`・`09` と、FXC での `0b11`・`1ull` など。[HL0409](docs/rules/HL0409.md))
- HL0210: エントリポイントの、別々の仮引数・戻り値・基底の構造体での重複と、番号を省略した場合・配列・行列の番号の重なりも報告する。FXC でも、型の違う入力の重複と、1 つのレジスターに収まらない出力の重複はエラーにする (X3536・X4503・X4574)
- HL0701: レイトレーシングのエントリポイントの仮引数の数・修飾子・型と戻り値、コンパイルするステージと一致しない `[shader("…")]`、エントリポイント以外の関数の `inout` のないストリーム、
  `export` の関数で受け渡すリソース (DXC) と、`SV_Coverage` と `SV_InnerCoverage` の両方の使用も報告する
- HL0355 / HL0356: `EvaluateAttributeCentroid`・`EvaluateAttributeAtSample`・`EvaluateAttributeSnapped` に渡した補間する入力でない値と、ピクセルシェーダー以外での使用
- HL0401: 局所変数と typedef に付けたセマンティクスと、局所変数に付けた `register` (FXC)
- HL0502: `AddUint64` に渡した、成分が 1 つか 3 つの値 (DXC)、組み込み関数に渡した文字列、Interlocked の関数に渡したビットフィールド (DXC)
- HL0502: 組み込み関数が受け付けない形の引数 (`cross` の 2 成分のベクトル、`transpose` のベクトル、`max` に渡したベクトルと行列の組など) と、リソース・構造体・配列
- HL0510: 条件演算子で選択したベクトルと、展開されないループの変数を使用したオフセット
- HL0512: 数値を初期化するリスト (`float2 v = { tex, 1 };`) に書いたテクスチャ・バッファ・サンプラー (DXC)
- CF0314: 列挙型と列挙子の名前の重複も報告する (HLSL。[CF0314](docs/rules/CF0314.md))
- CF0314: `cbuffer` のメンバー・構造体のフィールドとメソッド・typedef の名前の重複と、変数と関数の同じ名前 (HLSL)。FXC では、構造体と同じ名前の変数・関数も報告する
- CF0401 / CF0402 / CF0403 / HL0505: 構造体のメソッド (`s.f(x)`・`S::f(x)`) と名前空間の関数 (`n::f(x)`) に渡した引数も検査する (HLSL)
- CF0401: `out` / `inout` のベクトルか行列の仮引数に渡した、スカラーの変数 (FXC)
- CF0501: FXC だけでコンパイルする場合に、呼び出されるメソッドと名前空間の関数の、値を返さない経路も報告する
- HL0401: 符号なしの型に付けた `unsigned` (`unsigned uint`。FXC)、同じ修飾子の重複、型の直前に書いていない `snorm`・`unorm`・`unsigned` (FXC)
- CF0401 / CF0403: `out` / `inout` のスカラーの仮引数に渡したベクトルと行列、符号を反転した値、`x++` の結果、`true`・`false` (HLSL)
- HL0505 などの式の型を使用する検査: `InputPatch`・`OutputPatch` の要素の型も求める
- HL0701: メッシュシェーダーと増幅シェーダーの誤り (`SetMeshOutputCounts`・`DispatchMesh` の不足・重複・条件の中の呼び出し、出力の配列の大きさとインデックスの型、
  出力の読み取り、ペイロードと出力の大きさの上限など)、`groupshared` の配列の大きさの合計、ハルシェーダーとパッチ定数関数の `InputPatch`・`OutputPatch` の誤りも報告する
- HL0210: メッシュシェーダーの頂点の出力と、プリミティブの出力の中での重複も、エラーとして報告する
- HL0701: ジオメトリシェーダーの、種類の一致しない入力 (`line` と `lineadj` など)、`point` などを付けていない頂点の入力、出力する頂点の成分の合計が 1024 を超える `[maxvertexcount]`、
  出力ストリームの不足と `PointStream` 以外の複数のストリーム (DXC) も報告する。値を返さない関数に付けたセマンティクス (`void main() : SV_Target`) も報告する
- HL0356: ピクセルシェーダー以外での、`RasterizerOrderedTexture2D` などへの書き込みも報告する
- HLSL: 前方宣言だけの構造体 (`struct S;`) を変数・仮引数・要素の型などに使用した箇所を CF0310 で報告する (DXC)。FXC は前方宣言を受け付けないため、HL0003 で報告する
- HLSL: 可変長引数 (`void f(int a, ...)`) を、DXC でも CF0001 で報告する
- HL0401: 整数でない型の `unsigned` (`unsigned float2`) と、`signed` も報告する
- HLSL: 構造体が関わる暗黙の変換 (CF0401・CF0410・CF0411) を、FXC と HLSL 2018 以前の DXC でも検査する。`out`・`inout` の構造体の仮引数も対象にする
- HLSL: 数値型のコンストラクタに値を 1 つだけ渡し、成分の数が一致しないもの (`float3(1)`・`float2(color)`) と、配列や構造体を渡して一致しないものを CF0404 で報告する
- HL0503: 構造体と配列の明示的な型変換で、値の成分の数が不足しているものも報告する
- HLSL: 設定ファイルの `hlsl:` に `backwards-compatibility` を追加する。`true` で互換モード (DXC の `-Gec`、FXC の `/Gec`) でコンパイルするものとして扱い、定数バッファの変数への書き込みを報告しない
- HLSL: 括弧を伴う注釈を `register`・`packoffset` とペイロードのアクセス修飾子 (`read`・`write`) だけに限り、ほかの注釈の括弧 (`registers(u3)`・`REGISTER(t0)` など) と括弧を付けていない `register` を構文の誤り (CF0001) にする
- SG0102: 組み込みの属性を、付けられない対象に付けたコード (構造体の `[numthreads]`、`if` の `[unroll]` など) も報告する (slangc の E31002)
- CF0310 (Slang): `[numthreads(COUNT, 1, 1)]` などの、属性の引数の宣言されていない名前も報告する
- SG0309: `set` を持つ property と `__subscript` を経由した、uniform・`const` の値と、`[mutating]` でないメソッドの中の自分への書き込みも報告する (slangc の E30011・E40017)
- SG0352: `constexpr` を付けていない仮引数を使用したテクスチャのオフセットも報告する (slangc の E40013)
- SG0510・SG0414・SG0511: Slang の配列・`Optional`・ポインターなどの変換、初期値が存在しない `var`・`let`、型の作成に渡す引数の数の誤り
  ([SG0510](docs/rules/SG0510.md)・[SG0414](docs/rules/SG0414.md)・[SG0511](docs/rules/SG0511.md))
- SG0359: `property`・`__subscript`・`static const`・`__init`・`associatedtype` の要件と、要件と仮引数の数・仮引数の型・戻り値の型・ジェネリックの仮引数の数が合わないメソッド。
  `extension T : IFoo` と列挙型の適合も検査する ([SG0359](docs/rules/SG0359.md))
- SG0347: 継承の並びに書いた組み込みの型・列挙型と、自分自身に戻る継承。SG0101: `const` を書いていないか、浮動小数点数の型の、インターフェイスの値の要件。
  CF0310: 宣言が存在しない型の `extension`
- CF0310 (HLSL・Slang): 別の構造体のフィールドかメソッドとしてだけ宣言された名前を、修飾せずに使用している箇所 ([CF0310](docs/rules/CF0310.md))
- Slang: `extension`・`property`・`__subscript` の本体を、関数の本体と同じように検査する。`extension` は、同じファイルのジェネリックでない構造体を拡張するものが対象
- CF0410・CF0411 (Slang): 構造体のメソッドの中の代入・初期化・戻り値の型
- CF0401〜CF0403・SG0309・HL0347 (Slang): 構造体のメソッドと名前空間の関数の呼び出しの、実引数の数と型。`this.` を省いた呼び出しと、型の名前を通した呼び出しも対象
- SG0510: Slang の構造体・配列・行列の作成 (`S(a, b)`) と初期化子 (`{ a, b }`) に指定した、変換できない型の要素、`__init` が受け付けない型の引数、ジェネリックの構造体のフィールド (`Box<int>` の `value`) と
  `ConstantBuffer<S>` の値の代入、ベクトルや構造体の添字。引数の数が `__init` の仮引数の数と一致しない作成は SG0511、配列のメンバー (`values.length`) と `ConstantBuffer<S>` に存在しないメンバーは CF0312 が報告する
- SG0509: Slang の組み込み関数の、成分の型と構造体も検査する (`countbits` の `float`、`sin` の `bool`・列挙型・構造体、`min(float3, float2)`、`select` の一致しない型)。`ddx` などの微分と `WaveActiveSum` などの引数も検査する
- Slang: 利用者が定義した演算子のどれも受け付けない型の演算 (SG0301)、`property`・`__subscript`・`AppendStructuredBuffer`・`ConsumeStructuredBuffer` の値の型 (SG0510)、
  変数に代入したラムダ式と `fwd_diff(f)`・`bwd_diff(f)` の引数の数 (CF0402) と型 (SG0510)、`Optional`・`Tuple` に存在しないメンバー (CF0312) も検査する
- SG0509: `StructuredBuffer.Load` と `ByteAddressBuffer` の `Load`・`Store` の引数の数と位置の型、`printf` の最初の引数も検査する
- SG0345: `defer` の中から外へ移動する `return`・`break`・`continue` も報告する
- SG0413: const でない関数の外の変数を条件に使用した `static_assert` も報告する
- SG0413: 変数の作成で呼び出される `__init` の中の `static_assert` と、`T` に別の型を指定した呼び出しがある `static_assert(T is float)` も報告する
- SG0510: 関数の型と `IFunc` の仮引数に渡した、仮引数の数か型が一致しないラムダ式、変換できない `Optional` どうしの代入、構造体から `Optional<インターフェイス>` への代入も報告する
- CF0412・SG0510 (Slang): 実引数に書いた並び (`f({ a, b })`) の、要素の数と型も検査する
- SG0301 (Slang): `select` の列挙型の値と、ほかの型の値の組み合わせも報告する
- SG0341: 実引数の型が、取り除かれた多重定義の仮引数の型と一致する呼び出しも報告する
- SG0510: 型引数が一致しないジェネリックのインターフェイス (`IProcessor<float>`) への代入と、`groupshared` の変数のアドレスの `int*` への代入も報告する
- SG0102・SG0407: `static` のない `extern const`・`export const`、`static` の push constant、配列の特殊化定数も報告する
- SG0702: `[require(…)]` に指定したシェーダーモデル・SPIR-V・GLSL のバージョンの不足、使用する型と `public` のインターフェイスの要件との不一致、
  `__target_switch` の `case` の不一致も報告する
- SG0101 (Slang): `where` の制約に書いた構造体の定義も報告する
- SG0604: ジェネリックの関数の中の、配列の要素数の計算での 0 での割り算も報告する
- SG0309: Slang の関数が返した値への代入 (`f(x) = 1`) も報告する
- CF0410・CF0412: HLSL と Slang の、関数の外の変数の初期化子 (Slang ではフィールドも) と、仮引数の既定値の型と要素の数も検査する (`static const float3 c = float2(1, 0);`)
- CF0501 (Slang): ループと `switch` を含む経路も判定する。`slang: target` が `spirv`・`glsl`・`wgsl` の場合は、エントリポイントから呼び出す関数を、slangc と同じくエラーとして報告する
- CF0510 (Slang): 長さを定数の名前で書いた配列、長さを省略した配列、多次元の配列、フィールドの配列の範囲外の添字も報告する
- CF0510 (Slang): 生成するコードに含まれることを特定できない添字 (呼び出されない関数の中、使用しない値の読み取り) を、エラーから情報に変更する。slangc がコンパイルするため
- CF0410・SG0301・SG0509 (Slang): `ConstantBuffer<T>`・`ParameterBlock<T>` の値のメンバーを含む式も検査する (`mul(camera.viewProjection, camera.position)`)
- CF0410 (Slang): 条件がベクトルの条件演算子の結果を、ベクトルとして検査する (`float a = normal > 0 ? 1 : 0;`)。条件と枝の成分の数の不一致は SG0301 が報告する
- SG0509 (Slang): `InterlockedAdd` などの、元の値を受け取る引数に渡した、書き換えられない値と型の異なる変数も報告する
- CF0312 (Slang): テクスチャやバッファの配列に、添字を付けずに書いたメンバーも報告する (`textures.Sample(…)`)
- CF0310 (Slang): `import glsl;` と `#version` を書いていないファイルで使用した、GLSL だけの名前 (`mix`・`vec3`・`texture`・`gl_FragCoord` など) も報告する。
  slangc に `-allow-glsl` か `-lang glsl` を渡す場合は、設定ファイルに `slang: allow-glsl: true` を指定する
- CF0310・CF0312・CF0411・SG0309 (Slang): 数値の型などを拡張する `extension` のメソッドの本体も検査する (`extension float3 { float sum() { return x + this.w; } }`)。
  宣言されていない名前、`this` に存在しない成分、戻り値の型、`[mutating]` のないメソッドでの `this` への書き込みを報告する
- CF0310 (Slang): `where` の左側の宣言されていない型の名前 (`where U : IFloat`) と、宣言されていない名前空間の `using` も報告する
- CF0312 (Slang): 関数が返した `Tuple` と `Optional` の、存在しないメンバーも報告する (`f()._2`)
- SG0363: 形の異なる値を同じ型の仮引数に渡した呼び出し (`pick(uv, normal)`) と、配列の大きさやベクトルの成分の数を決められない値を渡した呼び出しも報告する
- SG0509: GLSL の書き方を有効にした場合だけ使用できる引数の数の呼び出しも報告する (`atan(y, x)`)
- Slang: `typedef` で宣言した配列の別名 (`typedef float Weights[4];`) を、配列として検査する (CF0410・CF0412・CF0510)
- CF0312 (Slang): 型の名前を通して参照した、存在しない static のメンバー (`Light.Max`・`float.epsilon`)、数値に存在しないメソッド (`x.saturated()`)、
  インターフェイスを制約とする型の値の、存在しないメンバーも報告する。インターフェイスのメソッドと、数値の型を拡張する `extension` のメソッドの引数の数は CF0402 が報告する
- SG0301 (Slang): `bool` の変数の算術の複合代入と増減 (`flag += 1`・`flag++`)、列挙型の変数の算術の複合代入も報告する
- HL0347 (Slang): 列挙型の値どうしのビット演算と条件演算子の結果を、基の型でない数値に代入したコードも報告する
- SG0510 (Slang): 多次元の配列の行と、次元の数か長さの異なる配列の代入も報告する
- Slang: `typealias` で宣言した別名を、元の型として検査する
- SG0358: ジェネリックでない構造体と数値の型に書いた型引数 (`Light<int>`) と、種類が異なる型引数 (値の仮引数に指定した型と、型の仮引数に指定した値) も報告する
- SG0510: ジェネリックの型の値と数値の間の代入・型変換、型引数を書いた呼び出し (`f<int>(x)`) の実引数、構造体から数値と別の構造体への型変換
- SG0301: ジェネリックの型の値と数値の演算、構造体とスカラーの値の添字、関数でない値の呼び出し
- SG0344: 型の名前を通した、`static` でないメソッドの呼び出し
- HL0503・CF0404: Slang で受け付けられない、ベクトルの成分を減らす型変換も報告する (`(float3)color4`・`float3(color4)` など)
- HL0347 (Slang): 列挙型の値の計算の結果を、列挙型に代入したコードも報告する
- SG0304: Slang の組み込みの属性の、引数の数と種類の誤りも報告する (`[ForceInline(1)]`・`[shader(compute)]`・`[format("r32ff")]`・`[require("spirv")]` など)
- SG0321: 整数の定数にできない `case` の値 (関数の呼び出し、`static const float` の変数など) と、`switch` の値と型が異なる列挙型の値も報告する
- SG0352・HL0406 (Slang): 整数の定数にできない式を使用した型引数と配列の大きさも報告する
- HL0420: Slang のファイルも検査する
- SG0304・SG0404: `[anyValueSize]` の上限を超える値と、`Optional` の仮引数に資源の型を指定した `none` の呼び出しも報告する

- HL0611: FXC でコンパイルするコードの、`RWTexture2D<float4>`・`RWBuffer<float4>` などの要素の、一部の成分だけへの書き込み (`_Result[id.xy].a = 1`。[HL0611](docs/rules/HL0611.md))
- HL0612: FXC でコンパイルするコードの、実行時に決まる添字での、ベクトルと行列の成分への書き込み (`color[_Channel] = 1`。[HL0612](docs/rules/HL0612.md))
- HL0701: 入出力のレジスタの数の上限 (32 個)、`SV_ClipDistance` と `SV_CullDistance` の上限、存在しないシステム値、番号を付けられないシステム値の番号、2 つ以上の深度の出力、行列の `SV_Target` (DXC) も報告する
- HL0513: 型変換した値や計算した値を対象にした、`InterlockedAdd` などの呼び出しも報告する
- HL0503: 配列や構造体から、それより成分の少ない行列への明示的な型変換も報告する (FXC)
- HL0406: `uint1`・`uint2` などのベクトルを使用した配列の大きさも報告する
- HL0409: `1#INF` など、コンパイラが受け付けない無限大と非数の書き方も報告する
- HLSL: `RWTexture1D`・`RWTexture2D<unorm float4>`・リソースの配列・構造体のリソースのフィールドの要素の型も求め、式の型を使用する検査の対象にする
- HL0607: 整数の演算の結果を UAV に書き込むコード (DXC)、整数の `%`・`&`・`|`・`^`・`<<`・`>>`・`~` での使用 (FXC)、2 回以上コピーした値、`buffer[i] += x` と `buffer[i].x = y` の形の書き込みも報告する
- HL0512: リソースの配列と数値の間の型変換と、メンバーが 2 つ以上存在する構造体へのリソースの型変換も報告する
- HL0701: エントリポイント以外の関数と構造体のフィールドの、番号が 7 を超える `SV_Target` も報告する (DXC)
- HL0401: 構造体の定義に付けた修飾子 (`static struct Data { … };` など) も検査する
- HL0411: 名前空間の関数と、構造体の外に書いたメソッドの定義も、宣言と比較する
- HL0511: リテラルを渡す呼び出しの、`out`・`inout` の有無だけが違う多重定義も報告する (FXC)
- HL0702: 同じ仮引数に付けた、値の異なる `[MaxRecords]`・`[MaxRecordsSharedWith]` の重複も報告する
- CF0001 (HLSL): `struct static Data { … }` のように、`struct` と名前の間に余分な単語が存在する定義も報告する
- HL0217: `[RootSignature("…")]` と `GlobalRootSignature`・`LocalRootSignature` の、ルート署名の文字列の誤り (書き方、値の範囲、レジスタの重複など。[HL0217](docs/rules/HL0217.md))
- HL0218: エントリポイントが使用する定数バッファ・リソース・サンプラーのうち、`[RootSignature("…")]` で参照できないもの ([HL0218](docs/rules/HL0218.md))
- HL0421: ライブラリ (`lib_6_x`) で使用できない `static` のグローバル変数。`export` を付けた関数が使用する `static` のリソースと、定義の存在しない関数を呼び出す初期値 ([HL0421](docs/rules/HL0421.md))
- HL0613: コンピュートシェーダーのすべてのスレッドが、共有するリソースか `groupshared` の変数の同じ位置に、異なる値を書き込むコード (FXC の X3694・X3695。[HL0613](docs/rules/HL0613.md))
- CF0310 (HLSL): 名前空間の中の関数・変数・列挙子を、修飾せずに外から使用する式と、名前空間に存在しない名前の使用 (`M::Unknown`) も報告する。`using namespace` と `using M::X` は、書いた範囲だけで有効になる
- HL0510: 実行時に回数が決まるループの変数に、展開されるループの変数を加えたオフセットと、`while`・`do` のループの変数を使用したオフセットも報告する
- HL0355: 条件によって異なる値を代入した変数を渡す `EvaluateAttribute*` も報告する
- HL0602: 範囲が決まっている変数と、ほかの変数の比較によるリソースの選択も報告する
- HL0356: ライブラリの `export` を付けた関数から間接に呼び出す `IgnoreHit`・`GetGroupWaveIndex` なども報告する
- HL0212: ピクセルシェーダーの `SV_Target` と同じ番号を指定した、書き込み可能なリソース (`register(u0)` など) も報告する (FXC のシェーダーモデル 5.0 以前)
- HL0704: `[RootSignature]` の引数の数と種類の誤りも報告する (DXC)
- HL0211: サンプラーの配列、`InterlockedAdd` などの対象、`IncrementCounter` を使用するバッファも検査する
- HL0211: エントリポイントごとに、実行されるコードが参照するリソースだけを比較する。別のエントリポイントや、定数の条件で実行されない分岐だけで参照するリソースの組は報告しない
- SG0304: `[require(…)]` と `__requireCapability` に書いた、存在しない能力の名前も報告する
- SG0366: `#language 202c` のファイルの `import glsl;` も報告する
- SG0502: メッシュシェーダーの出力の要素に対するメソッドの呼び出しも報告する
- SG0503: 条件によって変わる `abort` の書式も報告する
- SG0415: 同じ名前の宣言を 2 つ以上参照でき、どちらを指すか決まらない使用 ([SG0415](docs/rules/SG0415.md))
- SG0512: `globallycoherent`・`readonly` などを付けた変数を、同じ修飾子を付けていない仮引数に渡す呼び出し ([SG0512](docs/rules/SG0512.md))
- SG0513: GLSL の書き方の `interpolateAtCentroid` などに、`in` の変数でない値を渡す呼び出し ([SG0513](docs/rules/SG0513.md))
- CF0314: Slang の列挙型・型の別名・名前空間と、名前空間・構造体・ブロックの中の宣言の重複も報告する
- CF0312: ジェネリックの既定の型引数に書いた、存在しないメンバー (`T.nope`) と、入れ子のジェネリックの型・メソッドの戻り値・配列の要素を通したメンバーも報告する
- SG0102: 書けない場所の `coherent`・`volatile`・`readonly`・`writeonly`・`restrict` も報告する (slangc の E31201・E31206)
- SG0407: 構造体を要素とする `vector` と、初期値のない `vector` の読み取り、エントリポイントから呼び出す関数の中の使用も報告する
- SG0411: `slang: target: torch` を指定できるようにし、本体が存在しない `[TorchEntryPoint]` の関数を報告する
- SG0301: 利用者のインターフェイスだけを制約とするジェネリックの型の値どうしの、組み込みの演算子の使用も報告する
- SG0511: `DifferentialPair` の空の `{}` による初期化も報告する
- 列挙型の `extension` の中で、列挙子を修飾せずに使用した場合に CF0310 を報告しない
- SG0360: 微分する値の `groupshared`・`static` の変数と構造化バッファへの書き込み (slangc の E41031)、微分できない関数の `fwd_diff`・`bwd_diff` (E30027)、後ろ向きに微分する関数の `abort` (E55212)、
  微分しないジェネリックな関数の呼び出し (E41022)、特定できない型引数を持つ微分の関数 (E31151)、`__func_extension` と `__apply` の書式 (E30126・E30127・E30129・E30130) も報告する
- SG0361: コンパイラが作成する `S.Differential` の、存在しないフィールドと、多すぎる引数も報告する (E30027・E39999)
- SG0601: `fwd_diff(f)`・`bwd_diff(f)` で微分する関数の再帰も報告する
- SG0409: `[Specialize]` のインターフェイスの動的ディスパッチ (E52008) と、`String` の `reinterpret` (E41014) も報告する
- SG0409: インターフェイスの値のメソッドに渡した、具体的な型が一致しない `This`・関連型の値と、関連型の値の数値の型への変換も報告する (slangc の E30019)
- SG0603: ジェネリックな構造体のメンバーが返す、リソースの `Optional` の `none` の使用も報告する (slangc の E56004)
- SG0702: `Buffer`・`RWBuffer` を使用できないコンパイル先を許す `[require(…)]` も報告する (slangc の E36108)
- SG0504: 条件演算子で選んだ関数を直接渡す呼び出しと、`groupshared` の関数型の変数を渡す呼び出しも報告する (slangc の E55216)
- SG0703: SPIR-V・C++・CUDA 以外のコンパイル先での、アドレスを取得する `&` も報告する (slangc の E36107)
- SG0411: CUDA の `ReportHit` に渡せない属性も報告する (slangc の E55217・E55218)
- Slang: 設定ファイルの `slang: capabilities` で、コンパイル先に追加する能力 (slangc の `-capability`) を指定できる
- SG0413: `ResourceDescriptorHeap` の 1 つの添字から作成できない、組み合わせたサンプラーとハンドルも報告する (slangc の E41400)
- SG0702: 呼び出す関数に必要な SPIR-V の機能がない `[require(…)]` と、両立しない機能を `case` に書いた `__target_switch` も報告する (slangc の E36104・E36120)
- SG0702: `__target_switch`・`__stage_switch` の `case` に書けない名前も報告する (slangc の E29110・E29115・E31100・E36109)
- SG0349: メソッド・名前空間の関数・`__generic<…>` の関数の呼び出し、構造体の型の仮引数を渡した型、型の別名、型引数を持つ型 (`Box<int>`)・配列・ポインター、可変長の型の仮引数でも、型引数の制約を検査する。
  `where T : IA, IB` の 2 つ目以降の制約と、外側の宣言の型の仮引数に必要な標準ライブラリの制約 (`IFloat` など) も検査する (slangc の E38029)
- SG0349: 前の型の仮引数やその関連型を指す既定の型引数 (`U : IStrong = T.DataType`) の制約も検査する (slangc の E38029)
- SG0349: 仮引数の型が `Foo<A, B>` の関数でも、変数の型引数から制約を検査する (slangc の E30442・E38029)
- CF0312 (Slang): 型引数が制約 (`where A : IFoo`・`where int(A)`・`extension<each T>` など) を満たさない `extension` のメンバーも報告する (slangc の E30027)
- HL0511 (Slang): 初期化子の並びを渡す、多重定義した関数の呼び出しも報告する (slangc の E39999)
- SG0510: 局所変数を取り込むラムダ式を `functype` の仮引数に渡す呼び出しも報告する (slangc の E30019)
- SG0354: 構造体の型の並びを受け取るメソッド (`void f(expand each T v)`) の、引数の数の不一致も報告する (slangc の E39999)
- CF0410・CF0401・CF0411 (Slang): `extension` のある構造体でも、`extension` が `__init` を追加しない場合は、異なる構造体への変換を報告する (slangc の E30019)
- SG0703: 微分の関数を経由した使用と、`String` の `getLength` も報告する
- SG0411: 複数のシェーダーレコード (SPIR-V・GLSL)、メッシュシェーダーの出力の一部への書き込みと成分への `Interlocked` (Metal)、形式 `rgba16f` のテクスチャ (WGSL)、8・16 ビットの整数 (WGSL) と `double` (WGSL・Metal) も報告する
- SG0509: `WTexture2D` などの書き込み専用のテクスチャの添字も報告する (E30013)
- SG0349: `slang.numerics` のインターフェイスの制約と、型の仮引数どうしの変換の制約 (`where To(From)`) も検査する
- SG0351: 言語のバージョンが 2026 以降の、既定の値が存在しないインターフェイスのフィールドを持つ構造体の `{}` も報告する
- SG0354: 構造体の空の型引数、`__first(args)`、`where countof(T) == N` と一致しない並びの数も報告する
- SG0510: `BFloat16`・`FloatE4M3`・`FloatE5M2` とほかの数値の型の暗黙の変換も報告する
- HL0347: Slang の列挙型の値の仮引数に渡した、数値とほかの列挙型の値も報告する
- SG0304: `[shader]` のないハルシェーダーの `[outputtopology]` も検査する
- SG0360: `no_diff` の `out`・`inout` の仮引数への微分する値の書き込みと、`no_diff` の値だけを渡した微分する関数の結果の書き込み (E41031)、宣言が存在しない関数の `__func_extension fwd_diff(f)` (E30015)、
  微分するポインターの出力と微分する値を持つ関数の呼び出し (E30118)、多重定義を指す `[PrimalSubstituteOf]`・`[BackwardDerivativeOf]` (E31148・E31158) も報告する
- SG0349・SG0509: `DifferentialPair` の型引数に書いた整数の `CoopVec`・配列と `IDifferentiable` でない構造体、`diffPair` に渡す整数のベクトルと `bool` も報告する
- Slang: `__generic<…>` の後ろに書いた関数の属性も解析する
- SL0001: Unity が `Parse error` にする ShaderLab の書き方をすべて報告する。命令の値に書けない数値 (`Cull 0`)、不足している引数 (`Blend One`)、既定値の指数表記 (`1e-5`)、
  属性に使用できない文字 (`[Header(日本語)]`)、存在しない命令と型、書ける順序の誤りなど。Unity 2022.3・6.3・6.6 の結果に合わせた
- **破壊的変更:** `UnityPreprocessorDirectives.UnsupportedDirectives` を削除した。Unity のプリプロセッサの規則は `PreprocessorOptions.UnityRules` で指定する
- Unity: Unity のプリプロセッサがエラーにする書き方を報告する (2022.3・6.3・6.6 で測定)
  - `#ifdef A || B` のような余分な記述 (CF0003) は、警告ではなくエラーにした。通らない分岐の中のものも報告する
  - 可変長のマクロ、条件式の `?`・`%`・単項の `+`、`#include` のパスの後ろの記述、引数が存在しない指令を CF0002 で報告する
- UN0302: 名前から設定を決められないサンプラーを報告する。`sampler` とテクスチャの名前を組み合わせた名前か、フィルターとラップを含む名前 (`sampler_LinearClamp` など) でなければ、Unity はエラーにする
- UN0303: Unity が認識しない、頂点シェーダーの入力のセマンティクス (`TEXCOORD8`・`COLOR1`・`BINORMAL` など) を報告する
- UN0304: Unity が値を設定できない、構造体の変数・`Texture1D`・`tbuffer` を報告する。Vulkan では、`double` の変数と 0 以外のレジスタースペースも報告する
- Unreal Engine: 設定ファイルの `unreal: shader-platform` に `VULKAN_SM6` を指定すると、PC の Vulkan 向けのシェーダーとして解析する。
  マクロ・エンジンの設定・`--unreal-generate` の結果を Vulkan に合わせ、Direct3D 12 だけの誤りを報告しない ([シェーダープラットフォーム](docs/guide/environments/unreal.md#シェーダープラットフォーム))
- UE0005: Vulkan 向けにコンパイルできない書き方を報告する。`ResourceDescriptorHeap`・`WaveMatch`、リソースと数値の両方を含む構造体の変数、実行時の値によるリソースの選択など ([UE0005](docs/rules/UE0005.md))
- UE0006: UE 5.5 の Direct3D 12 向けのコンパイルで、エンジンが異常終了する書き方を報告する。リソースの配列 (`Texture2D Layers[4]`) など ([UE0006](docs/rules/UE0006.md))
- UN0305: Unity に付属するコンパイラが対応していない機能を報告する。`#pragma require` を書かない `WaveActiveSum`、整数の行列、`GatherCmpGreen` など、Vulkan 向けのコンパイルでエラーになるものが中心
- UE0004: Unreal Engine に付属する DXC に存在しない名前を報告する。5.5 の `isnormal`・`auto`・`RAYQUERY_FLAG_NONE`・`dx::HitObject` などと、Direct3D 向けのコードの `vk::` ([UE0004](docs/rules/UE0004.md))
- CF0406・HL0403: Unreal Engine では、付属する DXC が受け付ける、`Buffer` の要素の 16 バイト以下の構造体・行列を報告しない
- HL0404: Unreal Engine 5.5 では、要素が 5 つ以上のベクトルをシェーダーモデルに関わらず報告する
- HL0403: Unity 6.3 以前では、`Buffer` の要素の 16 バイト以下の行列も報告しない
- HL0410: シェーダーモデル 6.6 以降の DXC での、`ResourceDescriptorHeap`・`SamplerDescriptorHeap` と同じ名前の変数と関数も報告する
- HL0703: Unity のシェーダーも検査する。DX11 と DX12 のシェーダーモデルを、`#pragma target` と `#pragma require` から求める
- HL0703: シェーダーモデルが対応していないシステム値 (`SV_Barycentrics`・`SV_ViewID`・`SV_ShadingRate` など) も報告する (DXC)
- CF0412: 関数の中で宣言した構造体の初期化も検査する
- CF0412: `struct { … } s;` の形で宣言したメンバーを数えず、正しい初期化を誤りとして報告していたのを修正した
- HL0003: `[[vk::binding(1, 0)]]` のような二重角括弧の属性を、FXC でコンパイルする場合に報告する
- HL0403: Unity 6.3 以前では、`Buffer` の要素の構造体を報告しない。付属する DXC が受け付ける
- Unity: `#pragma require framebufferfetch` を書いたパスを、DX11・DX12・Vulkan のコンパイル先から除く。Unity はこの API でコンパイルしない
- UN0101: `#pragma once` を書いたファイルを実際に 2 度取り込んでいて、関数か構造体が再定義になる場合はエラーにした
- HL0404: Unity では、`vector<float, 8>` のような要素が 5 つ以上のベクトルを DXC でも報告する。Unity に付属する DXC は対応していない
- Unity: レイトレーシングのパスを、DX12 の構成だけで解析する。これまでは、コンパイルされない DX11・Vulkan などの構成の誤りも報告していた
- Unity: `shader_feature_raytracing` など、対象のステージがそのパスに存在しないキーワードは、定義されないものとして解析する
- Unity: 同じキーワードを `shader_feature_vertex` と `shader_feature_fragment` のように複数のステージ向けに宣言した場合に、キーワードが有効な構成を解析していなかった問題を修正
- CF0203: `HLSLINCLUDE` に書いた条件が一部のパスでだけ成立しない場合は、報告しないようにした
- CF0311: 組み込み関数と同じ名前の関数を一部の構成でだけ定義しているとき、ほかの構成の呼び出しを報告していたのを修正した (Unity 6.6 の URP で `use_dxc` と `tex2D` を使用した場合など)
- Unity: `#line` を HL0003 で報告していたのを修正した。Unity は受け付ける
- HLSL: FXC と DXC が受け付ける書き方をエラーとして報告していたのを修正した
  - `#else` と `#endif` の後ろの記述 (`#endif FOO`) は、無視されることを CF0003 の警告で伝える
  - 通らない分岐の中の閉じていない引用符 (`#if 0` の中の `don't` など) は報告しない (Slang・GLSL も)
  - `#if 'a' == 97` のような、条件式の文字の定数を解析する
- CF0002: 条件式が存在しない `#if`・`#elif`、名前が存在しないマクロの仮引数 (`#define P(a,) a`)、FXC が対応していない書き方 (可変長のマクロなど) を報告する
- Slang・GLSL: `#ifdef A B` (CF0003) を、コンパイラと同じくエラーにした
- HL0410: FXC の予約語 `decl` (大文字と小文字を区別しない)・`String` と、`RasterizerOrderedTexture1D` などの型の名前を追加した
- SG0411: `spirv` で、構造化バッファの要素のアドレスとほかのメモリのアドレスの両方を格納するポインター (E58003) も報告する
- SG0308: 大きさを決めない配列を渡した関数の中の `getCount()` も報告する (E56002)
- SG0409: `[Specialize]` のインターフェイスの仮引数に、具体的な型が 2 つ以上になる値を渡す呼び出しも報告する (E52008)
- SG0703: `NativeString` の `getLength()` を使用できないコンパイル先も報告する (E36107)
- SG0411: `spirv`・`glsl` で大きすぎる `SV_TessFactor`・`SV_InsideTessFactor` の配列 (E30024) も報告する
- SG0344: 型の名前からの添字の accessor の呼び出し (`Table::__subscript::get(0)`) も報告する
- CF0410: Slang の `groupshared` の変数のアドレスを、`Ptr<T>` とジェネリックの `T*` の変数に代入するコードも報告する
- Unreal Engine: `defines` か `symbols` でマテリアルのブレンドモード (`MATERIALBLENDING_*`) を選ぶと、既定の `MATERIALBLENDING_SOLID=1` を定義しないようにした
- SG0501: `ByteAddressBuffer` の `LoadAligned`・`Store` の、2 のべき乗でないアラインメントと、アラインメントの倍数でない位置 (slangc の E41301・E41303。[SG0501](docs/rules/SG0501.md))
- SG0502: メッシュシェーダーの出力の値の読み取り。`+=`・`++` による更新と、関数の引数を含む (slangc の E54005。[SG0502](docs/rules/SG0502.md))
- SG0503: `abort` の引数に渡した構造体・行列・配列・文字列・ポインター・リソースなど (slangc の E55211。[SG0503](docs/rules/SG0503.md))
- SG0408: `where optional` の制約のメソッドを `is` で確認しない呼び出しと、`__constraint` の対象の `This` (slangc の E30403・E30427。[SG0408](docs/rules/SG0408.md))
- SG0601: Slang の再帰。エントリポイントから到達し、取り除かれない呼び出しだけを報告する (slangc の E55201。[SG0601](docs/rules/SG0601.md))
- SG0701: ジオメトリシェーダーの出力のストリームと `[maxvertexcount]` の不足 (slangc の E38045・E38046。[SG0701](docs/rules/SG0701.md))
- SG0602: 値を設定していないインターフェイスの変数のメソッドの呼び出しと、`none` の `Optional` の `value` の使用 (slangc の E50101・E41027。[SG0602](docs/rules/SG0602.md))
- SG0702: 両立しない `[require(…)]`。`extension` とそのメンバーの指定と対象の型の指定、基底のインターフェイスの指定、関数の指定と呼び出す関数の指定を比較する。
  1 つの `[require(…)]` に同時に満たせない名前を並べたものも報告する (slangc の E36100・E36108・E36111・E36117・E36118。[SG0702](docs/rules/SG0702.md))
- SG0409: Slang の動的ディスパッチで使用できない型と参照。`createDynamicObject` で使用する `export struct` の、テクスチャや `Atomic` などのフィールドと、
  インターフェイスを含む型の `__ref`・`__constref` の仮引数、`ref` の accessor を報告する (slangc の E41014・E52010・E52012。[SG0409](docs/rules/SG0409.md))
- SG0504: Slang の関数型 (`functype`) の変数の呼び出しと、コンパイル時に関数が決まらない変数の使用 (slangc の E33070・E55216。[SG0504](docs/rules/SG0504.md))
- SG0505: Slang のアトミック操作の関数 (`InterlockedAdd`・`atomicAdd` など) の対象に渡した、共有されない変数 (slangc の E41403。[SG0505](docs/rules/SG0505.md))
- SG0506: Slang の GLSL の書き方の、`writeonly` のバッファと画像の値の読み取り (slangc の E30119・E30048。[SG0506](docs/rules/SG0506.md))
- SG0603: Slang の、実行時の条件によって異なるテクスチャやサンプラーを指す変数と式の使用 (slangc の E56004。[SG0603](docs/rules/SG0603.md))
- SG0703: 設定ファイルの `slang: target` のコンパイル先で使用できない関数・型・テクスチャのメソッドに到達するエントリポイント (slangc の E36107・E41400。[SG0703](docs/rules/SG0703.md))
- SG0410: `dyn interface` に書けないメンバーと、`dyn interface` を継承できない型 (slangc の E33072〜E33082。[SG0410](docs/rules/SG0410.md))
- SG0704: ワークグラフのノードの属性の組み合わせと引数、`Barrier` の引数の誤り (slangc の E31113・E31115〜E31119・E31127・E31128 など。[SG0704](docs/rules/SG0704.md))
- SG0507: `spirv_asm` の命令の書き方の誤りと、定義していない ID の使用 (slangc の E29100・E29101・E29105・E29114・E29117・E29118 など。[SG0507](docs/rules/SG0507.md))
- SG0411: 設定ファイルの `slang: target` のコンパイル先で使用できない型の宣言と、エントリポイントの入出力 (slangc の E38051・E39032・E41404・E55204・E55215・E56101・E56105・E56108・E56109。[SG0411](docs/rules/SG0411.md))
- SG0412: `layout(…)` の名前と値の誤り、`atomic_uint` の宣言の誤り (slangc の E00127・E00128・E20001・E20016・E31216・E31217 など。[SG0412](docs/rules/SG0412.md))
- SG0705: 微分を使用するコンピュートシェーダーの `[numthreads]` の大きさと、微分の方式の指定の誤り (slangc の E31210・E31212。[SG0705](docs/rules/SG0705.md))
- SG0604: 整数の 0 での割り算と剰余 (slangc の E30002。[SG0604](docs/rules/SG0604.md))
- SG0413: 成り立たない `static_assert` と、関数の外に書いた `static_assert` (slangc の E41400・E41402・E20001。[SG0413](docs/rules/SG0413.md))
- SG0104: `struct`・`class`・`enum` の宣言と同じ行に、`;` を書かずに続けたコード (slangc の E20001。[SG0104](docs/rules/SG0104.md))
- SG0508: 本体が存在しない関数の呼び出し (slangc の E45001。[SG0508](docs/rules/SG0508.md))
- SG0509: 組み込みの関数・テクスチャとバッファのメソッド・添字が受け付けない引数 (slangc の E39999・E30019・E30013。[SG0509](docs/rules/SG0509.md))
- CF0402 (Slang): 組み込みの関数と、型引数を書いたジェネリックの関数の、引数の個数の誤り (slangc の E39999)
- CF0310 (Slang): 型引数・`typedef`・`typealias` に書いた、宣言されていない型 (slangc の E30015)
- CF0312 (Slang): テクスチャ・バッファ・サンプラーの存在しないメソッドと、列挙型の存在しない列挙子 (slangc の E30027)
- CF0314 (Slang): 関数・変数・型の、種類の違う宣言の間の重複と、`cbuffer` の名前の重複 (slangc の E30200)
- HL0512 (Slang): リソース・文字列・関数の名前の、変換できない型への変換 (slangc の E30019)
- HL0406 (Slang): 定数でない変数を使用した配列の大きさ (slangc の E39999)
- SG0301: リソース・配列・文字列・関数の名前を対象にした演算と、構造体の値への `++`・`--` (slangc の E39999)
- SG0309: リソースのグローバル変数への代入 (slangc の E30011)
- CF0410 / CF0401 / CF0411 (Slang): 適合しない型の値からインターフェイスへの変換と、インターフェイスの値から具体的な型への変換 (slangc の E30019)
- CF0302 (Slang): 配列の値と、ジオメトリシェーダーの頂点ごとの入力の配列に付けた `SV_Position` などのセマンティクス (slangc の E30701・E30702)
- CF0302 (Slang): 存在しない名前の `SV_` のセマンティクス (slangc の E49999)
- CF0312 (Slang): `extension` と `property` を持つ構造体の、存在しないメンバー。型引数が一致せず適用されない `extension` のメンバーも報告する (slangc の E30027)
- SG0309: 定数バッファの変数・`uniform`・`const`・`let` の変数への書き込みと `out` / `inout` の実引数への受け渡し、成分が重複するスウィズルへの書き込み (slangc の E30011・E30047)
- SG0401: 型の名前からの private の静的なメンバーの使用 (`S.f()`。slangc の E30600)
- Slang: 設定ファイルの `slang: version` で、言語のバージョン (slangc の `-std`) を指定できるようにした。`#language` を書いたファイルでは、その指定を優先する ([設定ファイル](docs/guide/configuration.md#slang))
- SG0309: GLSL の書き方の `readonly` のバッファと画像への書き込みも報告する
- SG0304 (Slang): ハルシェーダーとドメインシェーダーの `[outputtopology]` の正しくない値と、`[raypayload]` の構造体の、アクセス修飾子のないフィールド (slangc の E50061・E40000)
- SG0407 (Slang): エントリポイントの戻り値の配列・資源と、入力と出力のインターフェイス (slangc の E38012・E38011・E39028)
- SG0359: インターフェイスの要件と `in`・`out`・`inout` が一致しないメソッド (slangc の E38108)
- SG0308: 大きさを決めない配列の `getCount` (slangc の E56002)
- SG0304 (Slang): 2 つ以上のステージを指定した `[shader("compute_fragment")]` と、メッシュシェーダーの `[outputtopology]` の正しくない値 (slangc の E36116・E50060)
- SG0407 (Slang): スカラーでない型を要素にした `vector` (slangc の E38203)
- HLSL: テンプレートの中のコードを、使用している引数を当てはめて検査する。メソッドと名前空間の関数、特殊化、既定の引数、引数の推論、`enable_if` などの条件も解決する。
  CF0310・CF0312・CF0406・CF0410・CF0411・HL0401・HL0403・HL0404・HL0406・HL0412・HL0417・HL0501 が対象になる ([テンプレートの検査](docs/guide/environments/hlsl.md#テンプレートの検査))
- HL0422: テンプレートの引数の誤り。引数の数、型と値の種類、コンパイル時に決まらない値、テンプレートでない型に指定した引数 ([HL0422](docs/rules/HL0422.md))
- HL0423: テンプレートの仮引数によって決まる型の前の、`typename` の不足 ([HL0423](docs/rules/HL0423.md))
- HL0424: DXC か FXC が異常終了するか、不正な出力を作る書き方 (`this` の値全体のコピー、64 ビットの積の範囲の比較、最小精度の整数のバッファーへの書き込み、リソースへの代入式の値の計算など)。
  Unity と Unreal Engine では、エンジンに付属する DXC のバージョンに合わせて検査する ([HL0424](docs/rules/HL0424.md))
- HL0345: 引数を書いた呼び出し、メソッド、同じ名前の宣言が複数ある関数の、どの宣言にも当てはまらない呼び出しも報告する ([HL0345](docs/rules/HL0345.md))
- HLSL: シェーダーモデル 6.10 の線形代数の行列 (`<dx/linalg.h>` の `Matrix` と `__builtin_LinAlgMatrix`) を検査する。使用できない要素の型と大きさ (HL0422)、
  属性の引数 (HL0704)、演算子と条件での使用 (HL0501・HL0506)、`groupshared` の配列の型と大きさ・アラインメント・用途と範囲 (CF0401・HL0509) を報告する
- HL0403: `vk::SampledTexture2D` などの要素の型と、`typedef` で名前を付けた構造体の要素も検査する (DXC の SPIR-V)
- CF0312: `S::Missing` のような、構造体に存在しない静的なメンバーの参照も報告する (HLSL)

### 変更

- 解析時間を短縮した。Unreal Engine 5.5 のエンジンのシェーダー (`Engine/Shaders` の `.usf` 522 個) の解析は、8 コアの PC で 13〜14 分から約 4 分になる
- **破壊的変更:** `ShaderSyntaxNode` の `WireChildren` (protected) を削除した

### 修正

- HLSL: 本体を持つ構造体と列挙型の `typedef` を正しく解析するようにした。`typedef struct { … } A, B[2];`・`typedef struct D : B { … } A;`・`typedef enum E { … } A;` などの誤報告を修正した
- CF0001 (HLSL): 組み込みの型を返す関数の、`::` で始まる修飾 (`float ::S::f() { … }`) を報告しないようにした
- SG0363: 式か数値の既定値を持つ型の仮引数 (`int f<let N : int = 0>(int a)`) を省略した呼び出しを、報告しないようにした
- CF0312・CF0404・HL0507 (HLSL): ベクトルの条件でスカラーの値を選択する条件演算子 (`(uv > 0 ? 1 : 0).xy`) の型を、ベクトルとして扱うようにした
- CF0310 (HLSL): 名前空間の中の `cbuffer` のメンバーを `N::x` と参照する式を、報告しないようにした。
  DXC では、名前空間の最初の宣言より前にある `cbuffer` のメンバーだけを報告しない
- UN0103: どの構成でも到達する `#error` を、Unity のバージョンが特定でき、すべての include を解決できた場合はエラーにした。これまでは CF0104 (情報) で伝えていた
- SL1021: 既定の重要度を警告からエラーに変更した。Unity は不正な値を構文エラーにし、シェーダーを読み込まない
- Unreal: `--unreal-generate` が値を求めるマクロを増やした。引数のない関数、クラスの中の定数、整数の演算、`FMath` の式、
  `FAutoConsoleVariableRef` の変数、ターゲットプラットフォームの設定 (`USE_DBUFFER` など) から決まる値を求める。生成したファイルは再生成が必要
- Unreal: エディタが生成した `AutogenShaderHeaders.ush` が存在する場合は、エンジンと同じく `GBUFFER_REFACTOR=1` を定義する
- Unreal: PC でコンパイルされる `FResolveSingleSamplePS` を、コンパイルされないシェーダーと判定していたのを修正した
- Unreal: ワークグラフのシェーダーを、エンジンと同じくシェーダーモデル 6.8 で検査する。6.6 として検査し、`DispatchNodeInputRecord` などを誤って HL0703 で報告していた
- Slang: 型・関数・変数・名前空間の名前が、`using namespace` で取り込んだ別の名前空間の種類の異なる宣言と同じ場合に、CF0410・CF0312・HL0420・SG0511・SG0358 で誤って報告していた
- HL0702: Unity 6.5 以前では報告しないようにした。付属する DXC がノードシェーダーに対応しておらず、属性を無視する
- SL0001: 引用符のないタグ (`Tags { LightMode = Always }`)、`Color (1,1,1,1)`、`[Header(a (b))]` など、Unity が受け付ける書き方を報告しないようにした
- Slang: 呼び出しの多い関数を含むファイルと、大きなモジュールを `import` するファイルの解析に、数十秒から数分かかる問題を修正した
- SG0504: コンパイル先が `hlsl` の場合に、関数型の `static` の変数を報告しないようにした
- Slang: `units:` の `entry` で指定したレイトレーシングの関数を、エントリポイントとして扱うようにした
- SG0348: `__subscript` という名前のメソッド (`static int __subscript()`) を報告しないようにした
- SG0360: 整数の仮引数だけを受け取る関数に、整数へ変換した値を渡す呼び出しを報告しないようにした (`h(int(x))`)
- SG0404: リソースの `Optional` を戻り値の型とする関数のうち、`none` を返さないものを報告しないようにした
- SG0603: 選択した `RaytracingAccelerationStructure` を `RayQuery` で使用する場合に、`RayQuery` の変数でなく、選択した変数の行に報告するようにした
- HL0420 (Slang): 条件演算子で選んだ関数を、関数型の変数に代入する式を報告しないようにした
- CF0314 (Slang): 配列の長さだけが異なる仮引数を持つ関数を、重複した定義として報告しないようにした
- HL0511: `const` の変数など、書き込めない値を渡す呼び出しで、`out`・`inout` の多重定義とのあいまいな呼び出しとして報告しないようにした
- HL0607: 成分の指定で型を変換した値 (`float4(uint(x), 0, 0, 0)`) の UAV への書き込みを、DXC の誤りとして報告しないようにした
- SG0363: ジェネリックの関数と同じ名前の仮引数 (`functype(int)->float f`) の呼び出しを報告しないようにした
- CF0405 (Slang): 要素の型がジェネリックの仮引数である配列 (`f<T>(T a[2])`) に渡した配列を報告しないようにした
- CF0410 (Slang): `#version` を書いたファイルの、ベクトルどうしの `==` と `!=` の結果を `bool` として扱い、報告しないようにした (`import glsl;` を書いた場合と同じ)
- CF0404 (Slang): 行ごとに複製するスカラーからの行列の作成 (`float3x3(1, 2)`) を報告しないようにし、行の数か長さが一致しないベクトルからの作成 (`float3x3(row0, row1)`) は、警告ではなく誤りとして報告するようにした
- SG0509: 構造体を要素とする `AppendStructuredBuffer<S>` の `Append` を報告しないようにした
- CF0412 (Slang): 1 つの大きい行列による行列の初期化 (`float3x3 m = { world4x4 }`) を報告しないようにした
- CF0404 (Slang): 1 つのベクトルか行列から行列を作成する書き方 (`float3x3(normal)` など) を報告しないようにした
- HL0347 (Slang): 列挙型の値から `bool` と、基の型のベクトルへの変換を報告しないようにした
- HL0512 (Slang): 関数と同じ名前のフィールドの使用を報告しないようにした
- SG0102 (Slang): 引数が 2 つの `[vk::location(0, 1)]` を付けた資源を報告しないようにした
- Slang: 型引数の中の `==` と `!=` を解析する (`f<N == 1>()`)
- SG0352: 回数が定数で決まるループの変数を使用したテクスチャのオフセットを、報告しないようにした
- HL0356: 値が必ず 0 以上になる `clip` を、ピクセルシェーダー以外で報告しないようにした
- HL0406: リテラルを渡した `asuint` を使用した配列の大きさを、DXC で報告しないようにした
- HLSL: 成分の数が違う 2 つの値の条件演算子を、少ない方の成分の数の型として扱うようにした
- SG0347: インターフェイスの既定の実装と、仮引数の `in`・`out` か型が異なる同じ名前のメソッドに、`override` を求めないようにした (slangc は別のメソッドとして扱う)
- CF0510: `uint` の変数に入れた負の値を大きな正の値として扱い、実行されない `if` の中の添字を報告しないようにした (FXC)
- HL0603: 1 回も繰り返さないループの、負の回数の `[unroll]` を DXC で報告しないようにした
- HL0607: 後の `if` の中で値を代入する変数を、FXC で報告しないようにした
- CF0001: 型の名前の前に `enum` を付けた宣言 (`enum Mode m;`) と、列挙型の宣言に続けて書いた変数 (`enum Mode { … } m;`) を、構文の誤りと報告していたのを修正した (HLSL)
- CF0402: 仮引数が存在しないことを表す `void f(void)` の関数を `f()` で呼び出すと、引数が 1 個必要だと報告していたのを修正した
- CF0401: 整数の `out` の仮引数に浮動小数の変数を渡した呼び出しは、関数が定数の 0 だけを書き込む場合は報告しない (DXC)
- HL0356: 微分とサンプリングの結果を、`out` の仮引数か戻り値で受け取った呼び出し元が使用しない場合は報告しない
- CF0001: DXC だけでコンパイルする場合の名前のない宣言 (`float4 ;`) と、FXC でコンパイルする場合の `namespace A::B { }` を、構文の誤りと報告しない
- HL0505: HLSL 202x の、`const` の値を通した `mutable` のメンバーへの書き込みを報告しない
- HLSL: 型名の後ろに `const`・`static` を書いた宣言 (`float const x`) を、予約語の名前の誤り (HL0410) か構文の誤り (CF0001) として報告しない (DXC)
- HLSL: テンプレートの関数が、本体の中で自分の名前を型引数付きで呼び出すコード (`f<N - 1>()`) を、構文の誤り (CF0001) として報告しない
- HL0701: `SetMeshOutputCounts` の呼び出しと出力への書き込みが、同じ条件の中にあるメッシュシェーダーを報告しない
- HL0356: 結果を使用しない微分とサンプリング、条件が定数の分岐の中の `discard`、FXC でコンパイルするコンピュートシェーダーの微分を報告しない
- HL0356: FXC でコンパイルする場合に、入力に依存しない値 (定数バッファの変数など) の微分を誤って報告する不具合
- `buffer.Load<>(0)` のような空の型引数を、構文エラー (CF0001) か誤った型引数 (HL0509) と報告していたのを修正した (HLSL)
- `f<Box<float>>(x)` のように `>>` で閉じた型引数を、比較の式として解析していたのを修正した (HLSL 202x)
- `struct A : Base, IFoo` のように、継承元を 2 つ以上書いた構造体を、構文エラー (CF0001) と報告していたのを修正した (HLSL)
- CF0510: DXC が受け付ける配列の範囲外の添字 (`if (false)` の中や `return` の後ろ、`points[5].x` のように要素のメンバーを使用する式など) を報告していたのを修正した
- CF0405: `float[4]` の仮引数に `float2[2]` を渡すなど、スカラーに分解した並びが一致する配列と構造体を、一致しないと報告していたのを修正した (HLSL)
- CF0412: `static` のメンバーを持つ構造体の波括弧の初期化で、必要な要素の数に `static` のメンバーを含めていたのを修正した (HLSL)
- CF0314: DXC だけでコンパイルする場合に、`for` の変数と同じ名前の変数をループの後ろで宣言したコードを、重複と報告していたのを修正した。
  FXC だけでコンパイルする場合に、typedef の別名と元の型だけが違う関数の定義を、重複と報告していたのを修正した (HLSL)
- CF0316: DXC だけでコンパイルする場合に、前の宣言で既定値を指定している仮引数を報告していたのを修正した
- CF0314: `f(float)` と `f(inout float)` のように、値を渡す向きだけが違う関数の定義を、重複と報告していたのを修正した (HLSL)。
  FXC だけでコンパイルする場合は、`const` などの修飾子が違う関数の定義も報告しない
- HLSL: 値を返さない経路 (CF0501) を、`switch` の `default` の不足、`break` で抜けるループ、条件が偽になるループでも報告する。これまではループと `switch` を判定していなかった
- HLSL: `if (true) return …;` や `if (N > 3) return …;` のように条件が定数の場合に、値を返さない経路が存在する (CF0501) と報告していたのを修正した
- HLSL: 値の変換 (CF0410・CF0411・CF0412・CF0413) と値を返さない経路 (CF0501) を、構造体のメソッドと、名前空間・`template` の中の関数でも検査する。これまでは関数の外に直接書いた関数だけを検査していた
- HLSL: メソッドの中で名前だけで参照したフィールドの型を特定できず、誤りを報告しないことがあったのを修正した
- HLSL: DXC が受け付ける、`void` の関数で `void` の式を返す `return f(x);` を CF0411 で報告していたのを修正した。FXC では誤りなので報告する
- Unreal: マテリアルのシェーダーに、エンジンと同じく `MATERIAL_LWC_ENABLED`・`WSVECTOR_IS_TILEOFFSET`・`WSVECTOR_IS_DOUBLEFLOAT` を定義する。これまでは `WorldSpaceMath.ush` の関数が存在しないものとして解析していた
- HLSL: 添字の中のカンマ演算子 (`buffer[x, y]`) を構文の誤り (CF0001) として報告していたのを修正した
- HLSL: DXC が受け付ける、条件に書いた変数の宣言 (`if (float q = f(x))`・`while (…)`・`switch (…)`) を構文の誤り (CF0001) として報告していたのを修正した
- HLSL: 形の違うベクトルや行列どうしの演算 (`float4 + float2` など) の型を、DXC と同じく成分の少ないほうの形として扱う。
  これまでは型を特定できないものとして扱っていたため、結果を成分の多い変数に代入する誤り (CF0410) などを報告していなかった
- HLSL: `unsigned int`・`unsigned int2`・`unsigned int2x2` を、DXC と同じく `uint`・`uint2`・`uint2x2` として扱う。これまでは宣言した変数を `int` として扱っていた
- Unity: `SHADER_TARGET` を、Unity と同じく `#pragma target`・`#pragma require`・ステージの指定から決める (Unity 2022.3・6.3・6.6 で測定)。
  `#pragma target` が存在しない場合は 25、`4.0` は 35、`4.6`・`5.0` は 45、`#pragma geometry` は 40 以上、`#pragma hull`・`domain` は 46 以上になる。
  これまでは指定の値をそのまま使用し、存在しない場合は 45 としていた。コンピュートシェーダーでは、Unity と同じく定義しない
- Unity: すべての `SHADER_AVAILABLE_*`・`SHADER_REQUIRE_*` と、`SHADER_TARGET_AVAILABLE`、6.6 の DX11 の `SHADER_API_DX11` を定義する。
  これまで定義していた `SHADER_AVAILABLE_COMPUTE`・`SHADER_AVAILABLE_RANDOMWRITE`・`SHADER_AVAILABLE_MSAATEX` は、6.6 の DX11 の構成で `#pragma target` が 4.5 未満のときは定義しない (0.3.7 は定義していた)
- Slang: SG0342 (インターフェイスの適合の循環) を、slangc と同じく、エントリポイントから到達するコードで使用される適合だけで判定する。
  これまでは、宣言しただけで使用しない構造体 (アプリケーションから適合を指定するものなど) も報告していた
- HLSL: DXC 1.10 の試験と比較して見つかった、DXC が受け付けるコードの誤報告を修正する。
  - 構文: `typedef struct { … } S;`、型の前の `struct` (`struct B b;`)、構造体の外の静的なメンバーの定義 (`float4 S::data = 0.25f;`) とテンプレートのメソッドの定義 (`C<T> C<T>::cast()`)、
    名前の無いビットフィールド (`int : 8;`)、配列を返すライブラリの関数 (`int getA() [2]`)、`center` の修飾子と、`sample`・`precise` などの名前の変数、
    effect の構文の `technique`、`typename`、`RayQuery<…>()`、`Buf.template Load<T>()`、型を引数にした `sizeof`、`hlsl::is_same<T, U>::value` のような修飾したテンプレートの名前
  - CF0314: 別の構造体のメソッドの定義 (`c_f2::get` と `c_f3::get`) と、配列の長さだけが違う多重定義を、重複と報告しない
  - CF0401 / CF0410 / CF0411: 成分の数が同じ行列とベクトルの変換 (`float2x2` と `float4`)、1 行か 1 列の行列とベクトルの変換、成分が 1 つのベクトル (`int1`) の変換と、
    スカラーの変数を `out float2` に渡すことを、DXC と同じく受け付ける
  - CF0401: 組み込み関数と同じ名前の関数を定義していても (`int abs(Struct s)`)、組み込み関数の呼び出し (`abs(-1)`) を報告しない
  - CF0403: 基底の構造体への型変換 (`(Base)derived`) を `out` / `inout` の引数に渡すことを報告しない
  - CF0412: 名前の無いビットフィールドを持つ構造体の初期化子の要素の数を判定しない
  - CF0501: 値を返す `return` の無い `auto` の関数を報告しない (戻り値の型は `void`)
  - CF0511: DXC では、64 ビットの型へ渡すリテラル (`uint64_t x = 0x100000000ULL;`) とリテラルどうしの演算を報告しない
  - CF0310: `AddUint64` などの組み込み関数と、サブオブジェクトのフラグ (`STATE_OBJECT_FLAG_ALLOW_STATE_OBJECT_ADDITIONS` など) を、宣言されていない名前と報告しない
  - HL0003: 利用者が定義した `tex2D` などの関数の呼び出しを、DX9 の組み込み関数と報告しない
  - CF0403 / HL0505: 基底の型を変えない型変換 (`(float2)v = uv`、`f((float4)v)`) への書き込みを報告しない
  - HL0210: `static` のフィールドを重複と数えない。仮引数のセマンティクスで上書きされるフィールドの重複を、エラーではなく警告にする
  - HL0701: `[maxvertexcount(0)]` を報告しない (FXC では誤りになるため報告する)
  - HL0211: 空間だけを指定したレジスタ (`register(space1)`) を重複と報告しない
  - 構文: effect の構文の注釈 (`Texture2D t < string Name = "t"; >;`)、並べた文字列のリテラル (`"a" "b"`)、大きさを書いた浮動小数の接尾辞 (`1.0f32`)、重ねた `const` (`int f() const const`)
- 汎用の HLSL・Unreal: 関数の外に構文の誤りがあるファイルでも、その誤りを含む宣言より前の位置では、宣言が存在しないことを根拠にする検査 (CF0310 など) を行う
- HLSL・Unity: FXC だけでコンパイルする場合は、CF0510 (範囲外の添字) と CF0501 (値を返さない経路) を、エントリポイントから到達する関数の中だけで報告する (FXC と同じ)。
  DXC の HLSL 2016 だけでコンパイルする場合は、CF0510 を警告にする (DXC と同じ)
- SG0349: 関数の実引数から決まるスカラーの型引数 (`IFloat` の仮引数へ渡した `int`、`IArithmetic` の仮引数へ渡した `bool` など) を報告しない (slangc は、制約に適合する型に変換する)
- SG0359: `static` でない要件を `static` のメソッドで満たしている箇所を報告しない
- CF0004: 取り込んだファイルの `#if`・`#else` の両方で再定義するマクロを、どの構成でも起きる再定義と同じく報告しないようにした
- HLSL: `typename A::B<T>::Type x` のように、修飾したテンプレートの型で宣言した変数を、宣言されていない識別子 (CF0310) か構文の誤り (CF0001) としていたのを修正した
- HLSL: `typename G<T>::Type(x)` のような、テンプレートの中の型による変換と、畳み込みの式 (`(args + ...)`) を、構文の誤り (CF0001) としていたのを修正した
- HL0345: HLSL 202x で、接尾辞のないリテラルと `float` の変数を渡す呼び出し (`MaxOf(1.0, k)`) を報告しないようにした。202x では、リテラルの型は `float` か `int` になる

## [0.3.7] - 2026-12-21

### 追加

- Unity: 設定ファイルの `unity: platforms` で、解析するプラットフォーム (`windows`・`macos`・`android`・`ios`。既定はすべて) を選べるようにした。
  `graphics-apis` はプラットフォームごとにも書ける (`graphics-apis: { android: [vulkan] }`)。書かない場合はプロジェクトの設定、それも存在しない場合は Unity の既定の API を使用する。
  プラットフォームと API の組ごとに、`SHADER_API_MOBILE`・`UNITY_PLATFORM_ANDROID` などのマクロを定義する ([Unity](docs/guide/environments/unity.md#プラットフォームと設定のマクロ))
- Unity: `defines` / `--define` で `SHADER_API_VULKAN` などの API や、`UNITY_PLATFORM_ANDROID`・`SHADER_API_MOBILE` などのプラットフォームのマクロを定義した場合は、
  その組だけを解析し、その組の環境のマクロ (`UNITY_PLATFORM_OSX` など) を定義する。`SHADER_API_D3D11` を外したかどうかで扱いは変わらない
- Unity: プロジェクトの設定 (ライトマップと法線マップの符号化、tier の設定、Vulkan の pretransform) で決まるマクロ (`UNITY_LIGHTMAP_FULL_HDR`・`UNITY_PBS_USE_BRDF1` など) を、
  `ProjectSettings.asset` と `GraphicsSettings.asset` から読み取って定義する。2022.3・2023.2・6.3・6.4・6.5・6.6 で測定した対応に合わせた。読み込んだ設定は `--env` に表示する
- `#if _A` のように宣言したシンボルの名前をコードに書いた箇所を検査する。
  Unity は有効でないキーワードを `static const int _A = 0;` として宣言するので、`(b * _A).z` のような式も `int` として型を検査する。
  汎用の HLSL・Unreal Engine では、有効でない構成でシンボルの名前を使用した箇所を CF0310 にする。シンボルと同じ名前の変数・引数・関数は、有効な構成で `float 1 = 2;` になるので CF0001 にする
- Unreal Engine: エントリポイントの名前をマクロとして定義し、`#ifdef LightGridInjectionCS` のように分けたコードも解析する

### 変更

- 条件付きコンパイルの解析を作り直し、すべての構成を 1 本の構文木に残して 1 度に解析するようにした。
  これまでは 1 本の木に並べられない `#if` があると構成ごとに解析し、シンボルが多いと一部の構成を解析しなかった (CF0102)。
  今は、1 つの文や宣言の中で分かれる構成が 256 通りを超える場合だけ、構成ごとに解析する。URP・HDRP・Unreal Engine のシェーダーは、すべての構成を 1 本の木で解析できる。
  2 つ以上のキーワードを同時に有効にしたときだけ起きる誤りも見つかる ([条件付きコンパイル](docs/guide/conditional-compilation.md))
- 構成によって型が変わる値 (条件ごとに違う型で宣言した構造体のフィールドや関数の外の変数) を、構成ごとの型で検査する。
  型が構成で決まらないために判定を省略していたルールも、構成ごとに判定する。補完と定義へ移動も、構成ごとの型を使用する
- 構成の一部でだけ起きる誤り (マクロの誤りを含む) のメッセージに、その構成の条件を添える
- 値を持つシンボル (`symbols:` の値や Unreal Engine のパーミュテーション) をコードで使用する場合も、値ごとに木を作らずに 1 本の木で解析する
- Unity: 次のマクロを、構成ごとに定義する (どの構成の分岐も検査する)
  - `SHADER_STAGE_*`: コードブロックのステージごと。`#pragma raytracing` のパスは `SHADER_STAGE_RAY_TRACING`
  - `UNITY_COLORSPACE_GAMMA` (色空間) と `STEREO_INSTANCING_ON`・`STEREO_MULTIVIEW_ON` (XR。Windows・macOS・Android の対応する API の構成)
  - `SHADER_API_*`: プロジェクトのグラフィックス API (`graphics-apis`、プロジェクトの設定、既定は DX11 と DX12) ごと。
    `#pragma only_renderers` / `exclude_renderers` で外した API は使用できないものとして扱う
  - `SHADER_API_DX12` (Unity 6.6 の DX12)、`UNITY_PLATFORM_*`、`UNITY_COMPILER_DXC` (DXC でコンパイルされる構成)
- Unity: `UNITY_COMPILER_HLSL` を既定で定義しないようにした。Unity は HLSLPROGRAM で定義しない (CGPROGRAM では `HLSLSupport.cginc` が定義する)
- Unity: `#pragma raytracing` のパスを、DX12 の DXC でコンパイルされるものとして検査する
- Unity: `SHADER_AVAILABLE_COMPUTE`・`SHADER_AVAILABLE_RANDOMWRITE`・`SHADER_AVAILABLE_MSAATEX` を、`SHADER_TARGET` が 45 以上の構成と Vulkan・Metal の構成で定義する。
  Unity 6.6 からは DX11・DX12 の構成でも `SHADER_TARGET` に関係なく定義する
- Unity: ヘッダを取り込めない場合のための既定のマクロは、ヘッダが定義しない名前にだけ使用する。
  ヘッダが `#if !defined(…)` で確認してから定義するマクロ (`UNITY_VERTEX_INPUT_INSTANCE_ID` など) に既定の空の定義が残り、インスタンシングの構成で CF0312 と報告していた
- HLSL の多重定義を、引数の変換の優先順位から選ぶ (`PositivePow(x, 2.2)` など)。FXC と DXC で約 870 通りの呼び出しを測定した結果に合わせた
- 型を求められる式を増やした (`~`・`++`・`--`、`asuint16` などの関数、`RAY_FLAG_*` などの定数)
- HL0356: 仮引数を条件にした分岐のうち、定数の実引数で実行されない側の使用は報告しない
- Unreal Engine: `--unreal-generate` の生成物の形式を変えた。**0.3.6 までの生成物は、`--unreal-generate` で生成し直す必要がある**。
  頂点ファクトリごとのコンパイルの環境、エンジンが必ず定義するが値が決まらないマクロの既定の値、コンパイルされないパーミュテーションの組の判定を修正した

### 修正

- Unity: プロファイルを指定しない場合に、プロジェクトの `Packages/manifest.json` に HDRP があり URP が存在しなければ `hdrp` にする。
  これまでは HDRP のプロジェクトでも `urp` になり、HDRP のヘッダを取り込まないシェーダーに URP の規則を当てはめていた
- Unity: 取り込んだファイルの `#pragma only_renderers` / `exclude_renderers` で外した API の構成も解析しない
  (2022.3 は `#include`、2023.2 以降は `#include_with_pragmas` で取り込んだファイル)。これまではコンパイラの判定だけに使用していた
- URP0001〜URP0003: SubShader の `RenderPipeline` のタグが `HDRenderPipeline` だけのシェーダーには、URP の規則を適用しない。
  SRP Core のヘッダだけを取り込む HDRP のシェーダー (`BlitCubeTextureFace.shader` など) に、URP の規則を当てはめていた
- FXC で、関数形式マクロの実引数の中のマクロを展開してから実引数を区切るようにした (FXC と同じ)
- 文の途中で取り込むファイルを切り替える形で、誤って CF0001 を報告していた

### 削除

- **破壊的変更:** 公開 API から、作り直す前の前処理の型とオプションを削除した。
  `IncludeCache`・`IncludeCacheKey`・`IncludeExpansion`・`IncludeReadSet`・`FirstInclusion`・`MergedRegion`・`MergedRegionSet`・`KeywordRegion`・`BothBranchDecline`、
  `PreprocessResult` の `HoistGiveUps` など、`PreprocessorOptions` の `ConfigurationSymbols`・`IncludedDeclaredSymbols`・`HoistConditionalMacros`・`MergeSwitchedIncludes`、
  `SemanticsOptions` の `HoistConditionalMacros`・`MergeSwitchedIncludes`・`PackIndependentSymbols`、`AnalyzedProgram` の `PackedMerge`・`IsPacked`・`MacroConflictSymbols`、
  `ShaderCompilation.MaxConfigurationSymbols`。
  `ShaderLanguageOptions.IsCompleteUnits` は `ExpandsMacroArgumentsBeforeSplitting` に置き換え、`BothBranchDeclineReason` の値は 2 つにした

## [0.3.6] - 2026-11-25

### 追加

- Slang: 設定ファイルの `units:` で、エントリポイントの名前 (`entry`) とステージ (`stage`。slangc の `-entry` と `-stage`) を指定できるようにした。
  `[shader("…")]` を書かないエントリポイントも、システム値のセマンティクス (CF0302) とステージで使用できない機能 (SG0365) を検査する ([設定ファイル](docs/guide/configuration.md#units))
- SG0366: Slang の `#language` の指令の誤り (知らないバージョン・言語の名前、バージョンを書いていない) と、1 つの翻訳単位に `#language` と GLSL の `#version`、
  または違うバージョンの `#language` を書いたもの (slangc の E15206・E15207・E15208・E00121・E00126。[SG0366](docs/rules/SG0366.md))
- HL0356 / SG0365: エントリポイントから、そのステージでは使用できない機能に届くもの。
  HLSL は、ピクセルシェーダー以外の `discard`・`clip` と、頂点・ジオメトリ・ハル・ドメインのシェーダーの微分 (`ddx` など) と LOD を指定しないサンプリング
  (`Sample`・`tex2D` など。FXC はコンピュートシェーダーも) を、使用した箇所に報告する (FXC の X4532、DXC の「Opcode … not valid」)。
  Slang は、フラグメントシェーダー以外の `discard`・`clip` と、頂点シェーダーなどの微分を、slangc と同じくエントリポイントの名前に報告する (slangc の E36107・E36100)。
  コンパイラで条件が違うので、HLSL と Slang で規則を分けた ([HL0356](docs/rules/HL0356.md)・[SG0365](docs/rules/SG0365.md))
- HL0355 / SG0364: `GetAttributeAtVertex` に、補間しない頂点の入力でない値を渡したもの。
  HLSL (DXC) は `nointerpolation` を付けていない入力とグローバル変数、Slang は局所変数・グローバル変数・ベクトルの成分と `nointerpolation` を付けていないスカラーの入力
  (DXC の「must have nointerpolation mode」、slangc の E39027。[HL0355](docs/rules/HL0355.md)・[SG0364](docs/rules/SG0364.md))
- GLSL: 設定ファイルの `glsl: compiler` (`glslang` / `glslc`)。`glslang` のときは、拡張 (`GL_GOOGLE_include_directive` / `GL_ARB_shading_language_include`) を有効にする前の `#include` を GL0003 にする
  (glslangValidator の「required extension not requested」)。glslc はファイルの最初でこの拡張を有効にするので、`glslc` と省略したときは、
  `#extension GL_GOOGLE_include_directive : disable` で無効にした後ろの `#include` だけを報告する ([設定ファイル](docs/guide/configuration.md#glsl))
- Windows の arm64 向けの CLI (`shaderlyn-win-arm64.zip`) と VS Code 拡張 (`shaderlyn-vscode-win32-arm64.vsix`)。
  Visual Studio 拡張と Rider プラグインも、arm64 の Windows では arm64 の言語サーバーを起動する (これまでは x64 の言語サーバーをエミュレーションで動かしていたので、Windows 10 の arm64 では動かなかった)

- Unreal Engine: 設定ファイルに `unreal: engine` / `unreal: project` を書いていない場合、解析するファイルからエンジンとプロジェクトを探す。
  エンジンの中のファイル (`Engine/Shaders/…` とエンジンのプラグインの `Engine/Plugins/…/Shaders/…`) ならそのエンジン、上のフォルダーに `.uproject` があればそのプロジェクトと、
  `EngineAssociation` のエンジン (プロジェクトを含むエンジンの木、インストールしたエンジン、ソースからビルドして登録したエンジン) を使用する。
  `.uproject` は、CLI は止めずに上へたどり、エディタはワークスペースのルートまでたどる。同じフォルダーに `.uproject` が複数あれば使用しない。
  どう決めたかは `--env` に表示する ([Unreal Engine](docs/guide/environments/unreal.md#エンジンとプロジェクトの場所))

### 変更

- 言語サーバー: 保存したときに、取り込んだファイルが変わっていなければ、取り込みの読み込み結果と展開結果を捨てずに再利用するようにした。
  これまでは保存のたびにすべてのヘッダを再度読み込んでいた (URP の `Lit.shader` で、保存のあとの指摘が出るまで 5〜7 秒から 1.5 秒)。
  取り込んだファイルを保存した場合、エディタの外で書き換えた場合、解決できなかった取り込みがある場合は、これまでどおり再度読み込む
- 言語サーバー: 指摘・無効な範囲・ホバー・定義へ移動・補完・引数の案内・参照・名前の変更で、同じセマンティックモデルを使用するようにした
  (これまでは別々に組み立てていた)。モデルの組み立ては、メッセージの受け取りと別に行う。組み立ての間も編集の通知を受け取り、入力のたびの指摘が遅れない。
  URP の `Lit.shader` で、開いてから指摘・無効な範囲・ホバーが出るまで 10〜12 秒から 5.5 秒、
  変更のない保存のあとが 5〜7 秒から 0.1 秒、続けて入力したときのホバーが 5.3 秒から 1.8 秒。
  応答の順序は、要求の順と変わることがある。組み立てを始める前に次の編集が届いたバージョンへの要求には、空の結果を返す
- CF0401: 要素の構造体が違うバッファー (`StructuredBuffer<B>` や `ConstantBuffer<B>` の変数) を、`StructuredBuffer<A>` などの仮引数に渡す呼び出しもエラーにする
  (slangc の E30019、DXC の「no matching function」)。HLSL 2021 と Slang が対象で、FXC は誤りにしないので HLSL 2018 では見ない
- CF0302: システム値のセマンティクスを、受け取れない型の値に付けた箇所もエラーにする (`uint2 id : SV_VertexID`・`float id : SV_ViewID` など。
  slangc の E30701、DXC・FXC の型の誤り)。受け取れる型は FXC・DXC・slangc に掛けて作った表で決め、表に存在しない型は見ない
- CF0302: ピクセルシェーダーの深度の出力 (`SV_Depth`・`SV_DepthGreaterEqual`・`SV_DepthLessEqual`) を 2 つ以上書いた箇所もエラーにする
  (DXC の検証の誤り、slangc の E30705。FXC は誤りにしないので見ない)
- SG0309: コピーできない型 (`[__NonCopyableType]`) の `in` の仮引数への `[mutating]` のメソッドの呼び出しもエラーにする (slangc の E30067)
- Slang: `class` の型のシェーダーの仮引数 (関数の外の static でない変数) を SG0101 (slangc の E39031)、
  資源と定数バッファーの `[[vk::location]]` を SG0102 (E39021)、`ParameterBlock` の `[[vk::binding(b, s)]]` の 0 でない b (エントリポイントの仮引数を含む) を SG0304 (E39015)、
  循環する `import` を CF0020 (E38200) にする。public の構造体の public の `property` が public でない型を使用している箇所も SG0402 にする (E30604)
- CF0401: 構造体のメソッドの呼び出し (`w.poke(1.0, t)`) の実引数も、関数と同じく検査する (slangc の E30019・E39999)。HLSL 2021 と Slang が対象
- CF0314 (Slang): 同じコンパイル先の `__target_intrinsic` を書いた、同じ形の関数の 2 つ目 (slangc の E30201)
- CF0303 の誤報告: 大文字で書いた `[OutputTopology("triangle")]` を認識せず、メッシュシェーダーの属性が存在しないと報告していた (DXC と slangc は属性の名前の大文字と小文字を区別しない)
- CF0314 (Slang) の誤報告: モジュールの `extern` の宣言 (`public extern static const int n;`) を、取り込んだ側の `export` の定義との重複として報告していた
- CF0314 (Slang) の誤報告: 定義を取り込めていないマクロを前に書いたメソッド (`SETTER_DECL void set(…)`) を、同じ名前 `void` のフィールドの重複として報告していた (Falcor)
- SG0102 (Slang): レイトレーシングのエントリポイントの仮引数の向き。`miss`・`callable` の `in` の仮引数 (E39018) と、`intersection` の `out`・`inout` の仮引数 (E39017)
- Slang: 利用者が定義した属性 (`[__AttributeUsage(…)] struct MyStructAttribute`) を、`_AttributeTargets` と違う宣言に書いた箇所を SG0102 (slangc の E31002)、
  実引数の数がフィールドと合わない箇所と、文字列と数を取り違えた実引数を SG0304 (E31001・E39999・E30019) にする
- SG0301 (Slang): 微分する関数の中の、ベクトルか行列を条件にした `?:` (slangc の E30055。`select` を使用する)
- SG0360 (Slang): `[PrimalSubstituteOf(f)]` を書いた関数の微分の属性が f より弱いもの (`[Differentiable]` の f を、微分しない関数で置き換える。slangc の E31158)
- SG0360 (Slang): 公開する関数の `[ForwardDerivative(g)]`・`[BackwardDerivative(g)]` の g が、`__exported import` でなく取り込んだモジュールの関数であるもの (slangc の E31162)
- Slang: 文字列で書いた `import "helper";` を、slangc と同じく `helper.slang` の取り込みとして扱う。これまでは拡張子を省いた名前を取り込みに結び付けず、
  取り込んだモジュールから参照できない名前の検査 (CF0310) でそのモジュールの宣言をすべて参照できるものとしていた
- SG0349 (Slang): 微分しない組み込みの型 (整数・`bool` とそのベクトル・行列) を型引数にした `DifferentialPair` (`DifferentialPair<int>`) と、組み込みの数の型を型引数にした `DifferentialPtrPair` (slangc の E38029)
- SG0359 (Slang): 微分の属性を書いたインターフェイスの要件を、弱い微分の属性のメソッドで満たしている箇所
  (`IDifferentiable` の `[Differentiable]` でない `dzero`・`dadd`、`[ForwardDifferentiable]` の要件を微分しないメソッドで満たす。slangc の E38110・E38105)
- SG0407 (Slang): `[CudaKernel]` の関数の void でない戻り値 (slangc の E31213) と、微分する `[CudaKernel]` の関数の微分する仮引数 (E31214)
- SG0361 (Slang): `IDifferentiable` と `IDifferentiablePtrType` の両方に適合させた型 (slangc の E30311)
- SG0361 (Slang): 微分の型の微分が、その型自身でないもの (`typealias Differential = D;` の D の微分が別の型。slangc の E30096)
- SG0358 (Slang): 利用者のジェネリックの型の、型の仮引数に値を書いた箇所 (`Check<2 + 2>`。slangc の E30060)
- CF0310 (Slang): 微分の属性 (`[BackwardDerivative(__d_g)]` など) に書いた、`__` で始まる宣言されていない関数の名前もエラーにする。
  これまでは `__` で始まる名前をコンパイラの組み込みとみなして見ていなかった。標準ライブラリの関数の名前は通す
- Slang の `property` の名前に演算子 (`property int operator& { … }`) を書いた箇所を構文の誤り (CF0001) にする (slangc の E20020)
- CF0314 (Slang): `import` したモジュールと同じ名前の大域の変数をファイルでも宣言している場合、その名前の使用をエラーにする
  (slangc の E39999「ambiguous reference」)。局所変数・仮引数で隠した使用は報告しない
- SG0352 (Slang): `constexpr` の仮引数 (`int f(constexpr int c)`) への、定数でない実引数 (呼ぶ側の constexpr でない仮引数・uniform・代入し直す局所変数など。slangc の E40013)
- SG0304 (Slang): レイペイロードのフィールドのアクセス修飾子 (`: read(…) : write(…)`) の、存在しないステージ名 (slangc の E40001)
- SG0350 (Slang): 展開できない `[ForceUnroll]` のループ (回数が負の数か、条件で比較する値が uniform・エントリポイントの仮引数・展開しない外側のループの変数など。slangc の E40020)。
  微分する関数の中かどうかによらない。題名を「ループの繰り返しの回数を決められません」にした
- SG0360 (Slang): 微分する関数の戻り値に流れ込む、微分しない (か前向きにだけ微分する) 関数の呼び出し (slangc の E41022)。
  実引数がリテラルだけのもの、`no_diff` を書いたもの、結果を比較にだけ使用するものは報告しない
- SG0365 (Slang): ステージを 1 つだけ書いた `[require(fragment)]` などの関数に、別のステージのエントリポイントから届くもの (slangc の E36107)
- SG0402 (Slang): `extension` の本体の `public` のメソッドも検査する。可視性を書かない `extension` の中の `public` のメソッド (slangc の E30601) と、
  `public` のメソッドが public でない型を使用するもの (E30604)
- GL0001: `subroutine` を、glslang と同じくエラーにする (glslang 16.6.0 はサブルーチンを実装していない。「feature not yet implemented」)
- GLSL: ogl-samples を glslang と比較して見つけた見落としを報告する。glslang 16.6.0 が対応していない拡張の `require` (GL0003)、
  `layout(override_coverage)` のない `gl_SampleMask` と、`viewport_relative` のない `gl_Layer` の再宣言、名前が存在しない `gl_PerVertex` に入れた `gl_ViewportMask` などの NV の変数 (GL0406)、
  構造体の頂点シェーダーの入力 (GL0403)、1.50 以前の名前のある `gl_PerVertex` の再宣言 (GL0001)
- SG0361 (Slang): `extension` で `IDifferentiable` に適合させ、`dzero`・`dadd` を書いていない型の、定義の側では微分しない型の仮引数を使用するフィールド (slangc の E30125)

### 修正

- Rider プラグイン: アイコンを付けた。これまでは JetBrains Marketplace と Rider のプラグインの一覧に、アイコンが表示されなかった
- Visual Studio 拡張: Visual Studio Marketplace の短い説明を英語だけにした。日本語の部分が「?」に化けていた。
  アイコンを 128×128 にした。これまでは 90×90 で、VS Code 拡張のページより小さく表示されていた
- VS Code 拡張・Visual Studio 拡張・Rider プラグインの説明を揃えた。短い説明は同じ英語の文にし、README は英語 (`README.md`) と日本語 (`README.ja.md`) に分けて、先頭から互いに移れるようにした。
  Visual Studio Marketplace の概要は、拡張機能の英語の README と同じ内容にした

## [0.3.5] - 2026-11-22

### 追加

- Visual Studio 拡張 (Visual Studio 2022 17.14 以降と Visual Studio 2026)。VS Code 拡張と同じ言語サーバーで、指摘・クイックフィックス・ホバー・補完・
  定義へ移動・参照・名前の変更が働く。HLSL Tools が受け持つファイル (`.hlsl` など) では、指摘とクイックフィックスだけを出して HLSL Tools の機能と併用する。
  言語サーバーの実行ファイルは「ツール」→「オプション」→「Shaderlyn」で指定できる。Visual Studio Marketplace で公開する
  ([editors/visualstudio/README.md](editors/visualstudio/README.md))
- Rider プラグイン (Rider 2026.3 以降)。指摘とクイックフィックスを出す。ホバーや補完は Rider 自身のシェーダーの支援が働く。
  言語サーバーの実行ファイルは「Settings」→「Tools」→「Shaderlyn」で指定できる。JetBrains Marketplace で公開する (審査の後)。
  リリースページには、OS と CPU の組ごとの zip を置く ([editors/rider/README.md](editors/rider/README.md))
- エディタのクイックフィックス (コードアクション) に、修正の方法が 1 つに決まる修正を追加した。
  SG0102 (関数の外の `const` に `static` を付ける)、SG0347 (`override` を付ける)、GD0101 (整数の varying に `flat` を付ける)、
  WG0001 (`enable f16;` などを追加する)、UN0002 (重なった BOM を消す)、
  SG0346 (class の作成に `new` を付ける)、HL0349 (HLSL 2021 のベクトルへの `&&`・`||`・`?:` を `and()`・`or()`・`select()` に書き換える)、
  GL0001 (必要な拡張が 1 つに決まる場合に `#extension … : enable` を追加する)、
  URP0001 (マテリアルの定数バッファの外の uniform の宣言を、バッファの中へ移す。バッファが 1 つで、移しても意味が変わらない場合だけ)。
  SL1003 (プロパティと HLSL の型の食い違い) は、HLSL の型の成分の数をプロパティに合わせる修正を候補として出す
  (その変数を使用する式も変わることがあるので、既定の候補にはしない)
- ルール CF0302: システム値のセマンティクス (`SV_Depth` など) を、そのステージで使用できない向きに付けている箇所をエラーにする
  (頂点シェーダーの出力の `SV_Depth`、コンピュートシェーダーの `out` の `SV_DispatchThreadID`、メッシュシェーダーの `out vertices` の `SV_PrimitiveID` など)。
  エントリポイントの仮引数・戻り値と、そこで受け渡す構造体のフィールドを検査する。HLSL (Unity・汎用・Unreal) と Slang が対象。
  使用できるかは FXC・DXC・slangc に掛けて作った表で決め、ファイルをコンパイルするコンパイラの表を使用する ([CF0302](docs/rules/CF0302.md))
- ルール CF0316: 既定値のある仮引数の後ろに、既定値のない仮引数がある関数をエラーにする (FXC・DXC・slangc がエラーにする) ([CF0316](docs/rules/CF0316.md))
- ルール CF0303: メッシュシェーダーのエントリポイントに、`[outputtopology]` の属性、大きさを書いた `out vertices` などの配列、
  頂点とインデックスの出力が欠けている箇所をエラーにする ([CF0303](docs/rules/CF0303.md))
- CLI: `--fix` で修正をファイルに書き込み、書き込んだ後のファイルを解析し直して報告する。`--fix-dry-run` は書き込まずに差分を表示する。
  `--fix-rule <ID>` で修正するルールを絞れる。適用するのは既定の候補の修正で、指定したルールは候補が 1 つだけの修正 (SL1003 など) も適用する。
  解析の対象のファイルだけを書き換え、BOM・エンコーディング・改行の書き方は変えない ([CLI の使用方法](docs/guide/cli-usage.md#8-修正を適用する))
- CLI: JSON と SARIF の出力に、指摘の修正を書き出す (JSON は `fixes`、SARIF は `result.fixes`)
- 言語サーバー: 初期化の設定 (`initializationOptions`) に `languageFeatures: false` を渡すと、指摘とコードアクションだけを提供する
  (ホバー・補完・定義へ移動・参照・名前の変更・シグネチャを提供しない)。エディタ自身がシェーダーの補完などを持つ場合に、重ならないようにする
- 言語サーバー: 初期化の設定に `hoverCodeBlocks: false` を渡すと、ホバーのコードをコードブロックでなく行内のコードで返す。
  Visual Studio はコードブロックに「コードのコピー」の見出しを付け、1 行の宣言でも大きな枠で表示するため
- 自作ルール向け: GLSL・Godot・Slang・WGSL のファイルにもルールを当てられる (`ShaderRuleAnalyzer.Languages`。既定は HLSL だけで、今までと同じ)。
  `ShaderCompilation.Language` で解析した言語を参照できる。`ShaderRuleVerifier` は拡張子で言語と環境を決め (`.usf`・`.ush` は Unreal Engine)、
  `WithEnvironment("hlsl")` で汎用の HLSL、`WithEnvironment("unreal")` で Unreal Engine として確認できる。
  実例集に、GLSL・Godot・Slang・WGSL・Unreal Engine の例を追加した。`samples/Shaderlyn.Cookbook` には言語ごとのフォルダーに置いている
  ([実例集](docs/custom-rules/cookbook.md#unity-以外の言語と環境))
- 自作ルール向け: 指摘の範囲の外も書き換えられる修正 (`DiagnosticFix`・`TextReplacement`・`Diagnostic.WithFix`・`Diagnostic.Fixes`)。
  マクロの展開から来たトークンの位置には修正を添えない

### 変更

- **破壊的変更:** 自作ルール向け: `ShaderEntryPoint` に、エントリポイントのステージ (`Stage`。Unity の `#pragma vertex`・設定ファイルの `target`・Unreal の登録から決まる) を加えた。
  コンストラクターの引数と、分解 (`Deconstruct`) の値の数が 4 つになった
- 環境を決めていない場合 (設定ファイルの `environment` も `--environment` もない場合)、Unreal Engine の `.usf`・`.ush` を Unreal Engine の環境で解析する。
  CLI でフォルダーを指定すると、今まで飛ばしていた `.usf` を解析する (`.ush` は今までどおり単体では解析しない)。
  エンジンの場所 (`unreal: engine`) を書いていないと、`/Engine/...` の取り込みを解決できずにエラー (TOOL0004) になる。
  ファイルの直接指定とエディタでは、Unity の環境の代わりに Unreal Engine の環境で解析する。
  環境を決めていれば、今までどおりその環境で解析する ([環境の選び方](docs/guide/environments.md#環境の選び方))
- 自作ルール向け: `ShaderRuleVerifier` は、`.mesh` を GLSL でなく Unity の環境で解析する。
  設定ファイルを置かずに CLI でファイルを直接指定した場合と同じにするため (`.mesh` は Unity のメッシュのアセットと同じ拡張子)。
  GLSL として確認する場合は `WithEnvironment("glsl")` を指定する
- 解析で確保するメモリーを減らした (コーパス 9 つで 4〜23%。指摘は変わらない)。
  字句解析の作業用の領域を使い回し、生文字列の終わりの検索と数の接尾辞の比較で部分文字列を作らないようにした。
  深い入れ子のスコープの構築と、生文字列の多いファイルの字句解析で、確保が入力の大きさの 2 乗で増えていたのを直した。
  ファイルを並列に解析するとき、同じヘッダの字句解析が重なっていたのをやめた
- VS Code 拡張: 依存のパッケージ (`vscode-languageclient` など) を 1 つの JavaScript にまとめて配布する。拡張に入るファイルが約 325 から約 10 になり、読み込みが速くなる。
  まとめたパッケージのライセンスは、拡張の `out/THIRD-PARTY-NOTICES-npm.txt` に入れる
- GitHub Action: SARIF のアップロードに `github/codeql-action/upload-sarif@v4` を使用する (v3 は Node.js 20 で動き、GitHub が Node.js 20 のアクションを廃止するため)。
  セルフホストランナーは 2.327.1 以降が必要 ([CI に組み込む](docs/guide/ci-setup.md#3-2-マシンをランナーに登録する))
- SG0407: Slang のエントリポイントの入力と出力に受け渡せない型 (`Atomic`・`DifferentialPair`、ほかのステージの `OutputVertices` やストリーム、
  要素が `uint`・`uint2`・`uint3` でない `OutputIndices`、行か列が 5 以上の行列など) も報告する
- ルールの題名・指摘のメッセージ・ホバーの「…が要ります」「…が要る」を、「…が必要です」「…が必要」にそろえた。
  題名が変わったルール: GD0317・GL0317・GL0318・GL0402・SG0311・SG0316・SG0318・SG0350・WG0317。
  メッセージの文字列で指摘を照合している場合は、照合する文字列を変更する必要がある
- 指摘のメッセージとルールの説明の「直す」を、「修正する」「書き換える」にそろえた
  (CF0101 の「… を修正すると、ファイル全体が検査されるようになります」、UN0102 の「… に書き換えてください」)。
  メッセージの文字列で指摘を照合している場合は、照合する文字列を変更する必要がある
- ルールの題名・指摘のメッセージ・ルールの説明・ホバー・CLI の出力の口語を、書き言葉にそろえた
  (「読めません」→「解析できません」「読み込めません」「読み取れません」、「見える」→「参照できる」、「効かない」→「無効になる」「反映されない」、
  「定義し直す」→「再定義する」、「足りない」→「不足している」、「噛み合わない」「食い違う」→「一致しない」、「〜なら」→「〜場合は」、「確かめる」→「確認する」、「使えません」「使います」→「使用できません」「使用します」、「無い」→「存在しない」など)。
  題名が変わったルール: CF0004・GD0001・GD0002・GD0301・GD0312・GD0403・GD0405・GL0001・GL0002・GL0301・GL0310・GL0323・GL0325・GL0403・GL0405・GL0406・
  HL0003・SG0005・SG0301・SG0308・SG0338・SG0341・SG0344・SG0354・SG0407・UE0001・UE0002・UN0001・UN0101・UN0203・WG0001・WG0002・WG0301・WG0338・WG0403。
  ほかにも多くのルールで指摘のメッセージの言い回しが変わる。
  メッセージの文字列で指摘を照合している場合は、照合する文字列を変更する必要がある
- エディタ: SL1010・SL1012 (タグの名前と値の綴りの誤り) の修正を、既定の候補から外した。綴りの近さから選んだ候補で、書き手の意図と同じとは限らないため。
  クイックフィックスの題名は「… に直す」から「… に修正する」に変えた

### 修正

- 言語サーバー: ホバーと補完の説明で、エディタが申告した形式 (`contentFormat`・`documentationFormat`) を見るようにした。
  Markdown を申告しないエディタ (Visual Studio 2022 など) には、プレーンテキストで送る。これまでは常に Markdown で送り、`` ` `` や `**` がそのまま表示されていた
- 言語サーバー: 応える処理のない `diagnosticProvider` (指摘を要求で返す機能) を提供すると通知していたのをやめた。
  指摘は `textDocument/publishDiagnostics` の通知で送る。提供すると通知していると、要求で指摘を取りに来るエディタ (Visual Studio など) には `null` が返り、指摘が表示されなかった
- 言語サーバー: 文書の同期 (`textDocumentSync`) を、数値ではなく開く・閉じる・保存の通知を明示した形で通知する。
  数値だけでは、Visual Studio がファイルを開いた・閉じたの通知を送らず、指摘が出なかった
- VS Code 拡張: 同梱の `brace-expansion` を 2.1.8 に更新した。2.1.4 には、細工したパターンで CPU を使い切らせる脆弱性
  (GHSA-q2hr-2g5m-vwhr・GHSA-qhr7-859c-m2p7・GHSA-6j4f-fj2g-mc7p) があった。拡張がこのパッケージに渡すのは拡張自身が書いたパターンだけなので、影響はないと考えられる

## [0.3.4] - 2026-11-19

Godot シェーダー言語・Slang・WGSL を読めるようにした。Godot 4.7.2・slangc 2026.19・naga 30 がエラーにする箇所を、それぞれのコンパイラと同じ行で報告する
(Godot シェーダー言語の GD、Slang の SG、WGSL の WG のルールを追加した)。どの言語も、コンパイラが通すファイルではエラーを報告しない。

### 追加

- Godot: `.gdshader` / `.gdshaderinc` を Godot シェーダー言語として読み、構文の誤りを報告する (CF0001)。
  `shader_type` / `render_mode` / `stencil_mode` / `group_uniforms`、uniform のヒント (`: source_color, hint_range(0.0, 1.0)`)、
  `instance uniform` / `global uniform`、`varying` と補間・精度の修飾子を読む。閉じていない `/* … ` は、Godot と同じく誤りにしない。
  Godot の文法で書けない形も構文の誤りとして報告する (関数の外の const でない変数、配列の配列、関数の中のサンプラーの変数、`flat uniform`、
  `global` / `instance` の後の `uniform` 抜け、`const` の戻り値、`const out` の仮引数、式の中の文字列、2 つ目の `shader_type` など)。
  プリプロセッサは Godot の規則で、マクロの定義し直しと `#ifdef A B` を誤りにし、`#define F(a b)`、マクロの本体の先頭と末尾の `##`、条件の無い `#if`、
  Godot が知らない `#pragma`、到達する `#error` を報告する (CF0002)
- Godot: 宣言・型・呼び出しを検査する (CF0310 / CF0312 / CF0314 / CF0401 / CF0402 / CF0410 など、GLSL と同じ C 系の共通のルール)。
  組み込みの変数と定数 (`ALBEDO`、`TIME`、`PI` など) は、シェーダーの種類 (`shader_type`) ごとに Godot 4.7.2 の表を参照する。
  Godot は暗黙の変換をしない (`float a = 1;` は誤り) が、関数の呼び出しの実引数に書いた整数のリテラル (`f(0)`、`vec2(1, 2)`) は仮引数の型へ変換して渡す。Godot と同じに扱う。
  32 ビットに収まらない整数のリテラルは、Godot が報告しないため報告しない (CF0511)
- Godot シェーダー言語にしか無いルール (GD) を追加した。Godot 4.7.2 がエラーにする箇所を同じ行で報告する
  - GD0301: 演算子を使えない型の組に使った (`float + int`、`-mat4`、ベクトルの `<` など。Godot の `_validate_operator` と同じ型の組)
  - GD0302: 組み込み関数と値の作成に、実引数の型に合う形が無い (`sin(vec2, float)`、`vec2(int, float)`)。組み込み関数の表は Godot のソースから作る
  - GD0311: `if`・`while`・`do`・`for`・`?:` の条件が bool でない
  - GD0002: そのステージでは使えない (`vertex` の中と、`vertex` から呼ぶ関数の中の `dFdx`・`texture_sdf`・`discard`、`particles`・`fog` の `dFdx` と `discard`)。
    varying のステージ (`vertex` と `fragment` でだけ書き込める、`vertex` で書き込んだものは `fragment` で書き換えられない、`bool` は `fragment` で書き込んでから使う、`vertex` から呼ぶ関数の中の `fragment` の varying、out の仮引数への受け渡し)
  - GD0322: ステージ関数の形が正しくない (仮引数がある、戻り値が `void` でない)
  - GD0101: 修飾子を書けないところに書いた (サンプラー・行列・配列の `instance uniform`、配列の `global uniform`、`particles`・`sky`・`fog` の `varying`、`flat` の無い整数の `varying` など)
  - GD0102: `render_mode`・`stencil_mode` が正しくない (そのシェーダーの種類に無い、2 度書いた、`blend_mix` と `blend_add` のように同じモードの別の選択肢、ステンシルの参照値)
  - GD0103: uniform のヒントか既定値が正しくない (`float` の `source_color`、2 つ目のヒントやフィルター、`instance_index` の範囲、既定値の型など)
  - GD0403: その宣言には使えない型 (構造体と `void` の uniform、サンプラーと構造体の `varying`、サンプラーと `void` の構造体のメンバー)
  - GD0321: `switch` と `break` / `continue` の書き方が正しくない (`int` / `uint` でない `switch` の式、型の違う `case` の値、同じ `case` の値、2 つ目の `default`、
    `switch` の外の `case`、ループの外の `break`、`switch` の中の `continue`)
  - GD0309: 書き込めない値に書き込んだ (uniform、`const` の変数と仮引数、`TIME`、`fragment` の `VERTEX` のようにその関数で書き込めない組み込み、関数の呼び出しの結果、`v.xx`)
  - GD0307: 添字が正しくない (範囲の外のリテラル、`int` / `uint` でない添字、`float` や構造体の添字)
  - GD0306: `out` / `inout` の仮引数に渡せない値 (uniform、`const` の変数、式、ベクトルの添字 `v[0]`、書き込めない組み込み。組み込み関数の `out` の仮引数も)
  - GD0405: 組み込みの名前を宣言し直した (局所変数の `TIME`、`const` の `PI`、uniform の `ALBEDO`、関数の `sin`、仮引数の `ALBEDO` など)
  - GD0308: 配列の大きさが正しくない (0・負の数・浮動小数点数・変数の大きさ、uniform・varying・仮引数・戻り値・構造体のメンバーで大きさを省いた)
  - GD0319: 配列の大きさが合わない (`{ … }` と `float[](…)` の要素の数、大きさの違う配列の代入と仮引数への受け渡し)
  - GD0317: `const` の初期値に定数でないもの (uniform、`const` でない変数、利用者の関数の呼び出し) を書いた
  - GD0312: 関数の名前を値として使った (`float a = f;`)
  - GD0332: 関数が自分自身を呼んでいる (再帰)
  - GD0333: 定数の整数のベクトルを 0 の成分で割っている (`ivec2(4) / ivec2(0)`)
  - GD0334: 利用者の関数の同じサンプラーの仮引数に、設定 (フィルター・繰り返し・ヒント) の違うテクスチャを渡した。`sky` の `RADIANCE` を関数に渡した
  - GD0001: そのレンダラーでは使えない (Compatibility の `textureGather`・`dFdxFine` など high-end の組み込み関数、Mobile と Compatibility の `hint_normal_roughness_texture`)
  - GD0104: varying が多すぎる (行列は列の数、配列は要素の数で数え、組み込みの varying と合わせて 32 まで。Forward+ と Mobile では `spatial` が 15、`canvas_item` が 9 を先に使う)
- Godot: レンダラーを設定ファイルの `godot: renderer` (`forward_plus` / `mobile` / `gl_compatibility`) か、`project.godot` の `rendering/renderer/rendering_method` から決める。
  プリプロセッサの `CURRENT_RENDERER` と `RENDERER_FORWARD_PLUS` / `RENDERER_MOBILE` / `RENDERER_COMPATIBILITY` を定義する (これまでは定義しておらず、`#if CURRENT_RENDERER == RENDERER_COMPATIBILITY` が常に真になっていた)
- Godot: `#include "res://..."` を、`project.godot` のあるフォルダー (設定ファイルの `godot: project` でも決められる) から解決する。プロジェクトの中なら、`../` で上がる相対パスも読む
- VS Code 拡張: Godot のシェーダー (`.gdshader` / `.gdshaderinc`) を解析する。説明 (ホバー表示)・定義への移動・補完・引数の案内は、Godot の型と組み込み関数、
  カーソルのあるステージ関数で使える組み込みの変数 (`ALBEDO`・`TIME` など) で答える。uniform の説明にはヒントを添える。
  `shader_type` の種類、`render_mode` / `stencil_mode` のモード (`blend_mix` など、そのシェーダーの種類のもの)、uniform のヒント・フィルター・繰り返しも補完する
- Godot: 構造体の演算子は GD0301 だけで報告する (CF0406 は Godot では働かせない。Godot は構造体の `==`・`!=`・`?:` を通す)
- Slang: `.slang` を Slang として読み、構文の誤りを報告する (CF0001 / CF0002)。HLSL の構文に、Slang の `import` / `module`、`func`・`let`・`var`、
  ジェネリック (`<T : IFoo>`、`where`、`f<float>(x)`)、`interface`・`extension`・`typealias`・`associatedtype`・`property`・`__init`・`__subscript`、
  `;` を省いた構造体と列挙型、ポインター (`T*`・`*p`・`p->x`)、`Type<T>.Member` の型、`is` / `as`、ラムダ式、`try` / `catch` / `throw` / `defer`、
  `[vk::binding(0)]` と `,` で並べた属性、GLSL の書き方 (`layout(…)`・`precision`)、`#language`、`#if __has_feature(…)`、型の位置の `__first(T)` と `functype(int) -> int`、
  `$for`、引数の無い添字 (`x[]`)、`type_param` と `__extension` を読む
- Slang: 宣言・型・呼び出しを C 系の共通のルールで検査する (CF0310・CF0312・CF0314・CF0401・CF0402・CF0410・CF0411・CF0412 など)。
  `import` するモジュール (`import a.b;` は `a/b.slang`) を、ファイルのフォルダーと `include-paths` から探し、その宣言を使う。
  slangc に入っている標準のモジュール (`slang.neural` など) と、標準ライブラリの名前 (slang 2026.19 のソースから作った表) を知っている。
  見つからないモジュールは CF0021 で報告する (Markdown に書いたモジュール `a.slang.md` は、見つかったものとして宣言を読まない)。
  slangc と違う所は、slangc に合わせた。
  - 報告しない: 構造体の空の `{ }` と足りない `{ }`、64 ビットに広がる整数のリテラル、void の関数から void の式を返すこと、局所変数で仮引数を隠すこと
  - 警告にする: 値を返さない経路 (CF0501)、ベクトルを含んで成分の足りない値の作成 (CF0404 の `float4(v.xy, 1)`)
  - 誤りにする: 成分を減らす暗黙の変換 (`float3 t = float4(…)`・行列からベクトル。CF0410・CF0401・CF0411)、`out` / `inout` の仮引数に要素の型の違う値を渡すこと
    (double を out float に。同じ大きさの int と uint は通す。CF0401)、宣言されていない型の名前 (CF0310)、
    修飾せずに書いた列挙子 (`[UnscopedEnum]` の無い列挙型の `Apple`。CF0310)、構造体のフィールドと仮引数の重複 (CF0314)、別名の名前の無い `typedef int;` (CF0001)
  - 名前の範囲: 変数の初期値の中では、宣言しているその変数はまだ見えない (`int e = e;`)。`for` の初期化の変数は、ループの外で見えない
  - 型を書かない `let` / `var` は初期値の型、`ConstantBuffer<float4x4>` の値は float4x4 として検査する。`import glsl;` を書いたファイルでは、
    ベクトルどうしの `==` / `!=` を 1 つの bool、行列どうしの `*` を行列の積とする。列挙子を点で書いた形 (`Color.Green`) も列挙型の値として検査する (HL0347)
  - 構造体のメンバー (CF0312) は、`extension` (修飾した名前の `extension Container.Nested` を含む) や `property` でメンバーが追加されうる型を除いて検査する。
    関数の重複 (CF0314) は、ジェネリックの制約とコンパイル先を読むまで検査しない
- Slang にしか無いルール (SG) を追加した。slangc 2026.19 がエラーにする箇所を、slangc と同じ行で報告する
  - SG0004: リテラルの書き方 (使えないエスケープ、桁の足りない `\u` / `\U`、1 文字でない文字のリテラル、文字列の `\x` の範囲、64 ビットに収まらない整数)。SG0005: UTF-8 として読めないバイト
  - SG0101: その場所に書けない宣言 (型を書く位置の構造体の定義、構造体とインターフェイスの中の namespace など、関数の中の関数、extension とインターフェイスの中の static でないフィールド、
    extension のジェネリックの仮引数の既定値、名前の無い enum class、ファイルの直下と extension の中の仮引数の無い `__init`、型と extension の中の演算子、
    インターフェイスの `__init` と property の要件の本体、`[COM]` のインターフェイスの associatedtype)
  - SG0103 (タイトルを「レジスタの書き方か種類が正しくありません」にした): 番号の無い `register(t)`、2 つ目が space でない `register(s0, s1)`、番号の無い `space`
  - SG0102: 書けない修飾子と、1 つしか書けない属性の繰り返し (初期値の groupshared、ポインターの coherent、typedef の volatile、特殊化定数の static、
    `[UnscopedEnum]` の enum class、`export import`、`[[vk::offset]]` と `dyn` の置き場所、標準のモジュールにだけ書ける修飾子、`[MaybeDifferentiable]` / `[TreatAsDifferentiable]` の置き場所など)。
    SG0103: 資源の型と合わないレジスタ
  - SG0301: 形の違う値どうしの組み込みの演算子 (`float3 + float4`)、浮動小数のビット演算とシフト、演算子を定義していない構造体の値への演算子、型の合わない `?:` の枝、
    ポインターでない値の `->`、スカラーの添字、関数の名前の `sizeof`、関わりの無い具体的な型どうしの `is` / `as`、`as` の右のインターフェイス、制約の無いジェネリックの型の値の `is` と算術の演算子、`sizeof(T, L)` の並べ方の型、大きさの違う型どうしとインターフェイスの型への `bit_cast`
  - SG0304: 属性の値 (`[numthreads]`・`[WaveSize]`・`[COM]`・`[RemovedSince]`、微分のグループのスレッドの数、`[shader("…")]` のステージの名前)。SG0308: 大きさの決まらない型 (最後でないフィールド、局所変数、StructuredBuffer の要素など)
  - SG0309: `[mutating]` でないメソッドの中のフィールドへの書き込み、読むだけの資源の要素への書き込み、`Access::Read` のポインターの指す先と、get だけの property への書き込み
  - SG0311: スカラーでない条件 (if・while などのベクトル・構造体。`?:` と `!` の構造体)
  - SG0316: 定数式でない static const の初期値。SG0317: 自分自身に依る定数 (ジェネリックの型の別の特殊化をたどり続けるものを含む)。SG0318: 初期値の無い static const
  - SG0321: switch と break / continue の書き方 (switch の本体の外の case / default、ループの外の break / continue、2 つ目の default、値の重なる case、整数でない switch の値、定数でない変数の case の値)
  - SG0338: `[NoDiscard]` の関数の戻り値を捨てる式と、void を返す関数の `[NoDiscard]`
  - SG0341: `[RemovedSince]` で取り除かれた宣言の使用と、2026 の言語で取り除かれた書き方 (ベクトルを含んで成分の足りない値の作成と並び)
  - SG0342: インターフェイスの適合の循環 (インターフェイスの側は、適合する型がどれも輪に入るときだけ)。SG0343: 条件の中の括弧で包まない代入
  - SG0344: static のメソッドの中の this と static でないメンバー、型の名前からの static でないフィールド。SG0345: throw と try の使用条件 (throws の無い関数、defer の中、throws と違う型、throws を書いたエントリポイント)
  - SG0346: new を書かない class の作成。SG0347: 構造体の多重継承と override の書き忘れ・当たるメソッドの無い override・構造体と class の間の継承・
    `#lang 2026` の構造体の継承・インターフェイスの要件の override・`[COM]` のインターフェイスの継承。
    SG0348: property と `__subscript` の書き方 (インターフェイスの accessor の片方だけの既定の実装を含む)
  - SG0349: ジェネリックの制約を満たさない型引数 (基底の構造体の適合は受け継がない。どの型にも当たる extension の制約と、標準ライブラリの数の型・ベクトル・行列と、適合を全部表に書けた型 (`RWBuffer`・`ParameterBlock`・`Optional` など) の適合をたどる。
    外の関数の型の仮引数、制約に合わない既定の型引数、型引数の制約のある別名、`where T == int`・`where int(T)`・`where __hasDiffTypeInfo(T)`、関連型の制約 (`where T.Element : I`)、`__constraint A == This`、
    関連型を型引数にしたジェネリックのインターフェイス、違う構造体どうしの等しさの制約、見えないモジュールの extension を含む。`#lang slang 2025` の、どの型か決まらないインターフェイスの型の値による特殊化と、
    ByteAddressBuffer の `Load<IFoo>`、標準ライブラリのジェネリックの型の制約 (`DescriptorHandle<T : IOpaqueDescriptor>`) とジェネリックのインターフェイス (`IArray<T>`) の制約を含む)。SG0363: 実引数からも既定の値からも決まらない型引数 (`where countof(T) == N` の N と、関数の型の戻り値の大きさに数のベクトルでない型を返す関数を渡すものを含む) と、違う型 (片方が構造体) か違う大きさの配列が当たる型引数。SG0350: 微分する関数の、繰り返しの回数を決められないループ
  - SG0351: 型に合わない初期化子の並び (`__init` の仮引数の数、`__init` を持つ構造体を継承した構造体、資源の型)。SG0352: 定数でなければならない実引数 (テクスチャの offset と `Load` の offset、ByteAddressBuffer の揃え、`__floatAsInt`。エントリポイントの仮引数から作った値を含む)
  - SG0353: 構文の誤りのあるモジュールの import。SG0354: 空でありうる可変長の並び (`__first`・`where nonempty`・並びが空になる実引数) と `countof(…)` の制約の書き方
  - SG0355: ラムダ式の書き方 (型の違う値を返す、コピーできない値の取り込み)。SG0356: アドレスを取れない値 (読むだけの資源の要素、GPU の局所変数) の `&` と `__getAddress`。SG0357: 配列の大きさ (0 で割る式・負の数)
  - SG0358: ジェネリックの仮引数の書き方 (値の仮引数の型、制約に書けない型、後ろの仮引数を指す制約と既定の値、可変長の並びの後ろの仮引数、型引数の数、
    where の左の型と == の右の型、nonempty(…) の対象、インターフェイスの extension、ジェネリックのエントリポイント、エントリポイントから届くコードで使うファイル全体のジェネリックの仮引数 (`type_param`・`__generic_value_param`)、ジェネリックでない関数への型引数、where の左の `__trimFirst(…)`、並びに分けられない数の型引数、決まらない既定の値)。
    SG0359: インターフェイスの要件の書き忘れ (継承したインターフェイスの要件を含む) と、`[mutating]`・static・throws・nonempty の制約の食い違いと要件より強い制約、`[anyValueSize(N)]` を超える型、`[require(…)]` で許されない機能
  - SG0360: 微分の関数の書き方 (`[ForwardDerivative]`・`[BackwardDerivative]` で指した関数の仮引数の数と型、static のメソッドの微分の static、呼び出しでない値と微分しない関数の中の `no_diff`、
    微分する関数の中の後ろ向きの微分、let の DifferentialPair を渡す後ろ向きの微分、微分する仮引数の `__constref`、インターフェイスの要件と微分の関数)
  - SG0362: 実験中のモジュール (`slang.neural`・`slang.numerics`・`slang.functional`・`experimental.workgraph`) の import (`slang: experimental-features` で通す)
  - SG0361: 微分の型の書き方 (自分でない微分の型の、`[DerivativeMember]` も `no_diff` も無い微分するフィールド、微分の型に無いフィールドと微分しない型と関数の外の変数の `[DerivativeMember]`)
  - SG0401: private のメンバー (extension の private のメソッドと private の `__subscript` を含む) の外からの使用と、別のモジュールの public でない宣言の使用
    (`__include` と `implementing` で分けて書いたモジュールを含む。public の構造体のメンバーと中の型の既定は、宣言したモジュールの言語のバージョンで決める。public の名前空間の public でないメンバーも見る)
  - SG0402: 可視性の書き方 (関数の外の private、public でない構造体の public のメンバー、public の宣言が public でない型を使うもの)
  - SG0403: 配列にできない型の配列。SG0404: 資源を包めない型 (StructuredBuffer・Optional の資源)。SG0405: テクスチャの要素にできない型。SG0406: フィールドにできない参照の型
  - SG0407: 宣言に使えない型 (void の変数、ビットフィールドの型と幅、整数でない列挙型の基の型、スカラーでない特殊化定数、自分を値として含む構造体、整数の 1 から 3 個の成分でないスレッドの番号の仮引数)
- Slang: C 系の共通のルールを広げた。同じ形の関数の 2 つ目の本体・列挙子の重複・重複した仮引数と列挙子の使用 (CF0314)、throws の型とジェネリックの制約の型の名前・
  微分の属性の関数の名前・then の側にだけ見える `if (let a = x)` の a (CF0310)、多重定義のどれも受け取らない構造体の実引数 (CF0401。ジェネリックの多重定義とメソッドは型の仮引数の制約まで見る。インターフェイスの型の out・inout の仮引数への具体的な型の値も)、
  型引数の違うジェネリックの型どうし (構造体のフィールドを含む)・次元の違うテクスチャ・入れ子の型への数・ポインターの型とアクセスとアドレス空間・ジェネリックの型の値から具体的な型への変換・
  SamplerDescriptorHeap と ResourceDescriptorHeap の取り違え (CF0410)、負の数と定数の式の添字 (CF0510)。数の接尾辞は slangc と同じ形だけを通す (CF0001)
- Slang: 設定ファイルの `slang: target` でコンパイル先 (`spirv`・`cpp` など) を書けるようにした。CPU・CUDA と Metal では、資源をバッファーに格納することを報告しない。
  `slang: unscoped-enums` (slangc の `-unscoped-enum`) で、どの列挙型の列挙子も修飾せずに書けるものとする。
  `slang: experimental-features` (slangc の `-experimental-feature`) で実験中のモジュールを import できるものとし、`slang: generic-entry-points` でジェネリックのエントリポイントを API で特殊化するものとして通す
- VS Code 拡張: Slang (`.slang`) を解析する。説明・定義へ移動・補完は、`import` したモジュールの関数と構造体、標準ライブラリの型 (`CoopVec` など) を使う
- WGSL: `.wgsl` を WGSL として読み、構文の誤りを報告する (CF0001)。属性 (`@group(0)`・`@vertex`)、`fn` と `->`、`var<storage, read_write>`・`let`・`const`・`override`、
  構造体、`alias`、型引数を書いた型 (`vec3<f32>`・`array<f32, 4>`・`ptr<function, f32>`) と短い名前 (`vec3f`)、`enable`・`requires`・`diagnostic`、`const_assert`、
  `loop` と `continuing`・`break if`、`case` の値を並べた `switch`、`_ =`、入れ子のコメントを読む。型引数を囲む `<` と比較演算子の `<` は、WGSL の仕様と同じ手順で見分ける。
  宣言・型・呼び出しを検査する (CF0310・CF0402・CF0410 など、C 系の共通のルール)。型を書かない数は抽象的な数として扱い、具体的な型への変換だけを暗黙に行う
  (`i32` と `f32` の間は変換しない)。型を書かない `let` / `var` / `override` は初期値の型を具体的にしたもの、`const` は初期値の型として検査する。
  関数の外の名前は、宣言より前でも使える。組み込み関数の名前は naga 30 のものを知っている
- WGSL にしか無いルール (WG) を追加した。naga 30 (wgpu の WGSL のコンパイラ) がエラーにする箇所を、naga と同じ行で報告する
  - WG0001: enable していない拡張の機能 (f16・binding_array・光線の照会・メッシュシェーダー・@blend_src・@builtin(clip_distances) など)。WG0003: 無い拡張の名前
  - WG0002: ステージで使えない操作 (頂点・計算シェーダーの discard と微分、頂点・フラグメントシェーダーの workgroupBarrier など。呼ぶ関数の中も)
  - WG0101: 属性の置き場所 (@must_use、同じ属性の繰り返し、構造体のメンバーに書けない属性)。WG0338: @must_use の関数の戻り値を使わない呼び出し
  - WG0103: メモリの配置 (@align・@size、var<uniform> の配列の要素の間隔)。WG0339: 2147483647 バイトを超える型
  - WG0301: bool のスカラーでない値の && と ||。WG0302: 組み込み関数と値の作成の実引数の型 (cross の vec4、vec2f(u32)、select の型の違いなど)
  - WG0303: 定数式でない subgroupBroadcast の番号。WG0317: const の初期値と const_assert の実行時の値
  - WG0307: 範囲の外・負・整数でない添字。WG0308: 0 以下か整数でない配列の大きさ。WG0315: 型に収まらない数。WG0336: シフトの量と const の初期値のあふれ
  - WG0309: 書き込めない値への書き込み (let・仮引数・var<uniform>・読み取りだけの var<storage>・スウィズル)。WG0330: ベクトルの成分のアドレス
  - WG0311: bool でない条件。WG0337: 成り立たない const_assert。WG0332: 再帰の呼び出し
  - WG0322: エントリポイントの入出力 (@location / @builtin、頂点の @builtin(position)、@blend_src、clip_distances)
  - WG0324: 型の引数 (vec2<vec2f>、mat3x3<i32>、texture_2d<bool>、無い形式・アドレス空間・アクセス)。WG0403: その場所では使えない型
- WGSL: キーワード・予約語・__ で始まる語の名前、文として書けない式、continuing の外の break if、型も初期値も無い var、
  初期値の無い let / const、128 段以上の入れ子を構文の誤りとして報告する (CF0001)。構造体のメンバーの名前の重複を報告する (CF0314)
- VS Code 拡張: WGSL (`.wgsl`) を解析する。説明・定義へ移動・補完は WGSL の型と組み込み関数で答える
- 環境ごとの説明のページ (Godot・Slang・WGSL) と、設定ファイルのテンプレート (samples/environments/godot・slang・wgsl) を追加した
- `PreprocessorOptions.NestedBlockComments` / `ShaderLexer.NestedBlockComments`: 複数行コメントを入れ子にできるか (WGSL。既定はできない)
- 16 進数の浮動小数のリテラル (`0x1p-24`)、整数のスウィズル (`0.xx`)、`1#INF`、生の文字列 (`R"(…)"`) を字句として読む
- `TypeSyntax.PointerTokens` / `IsPointer` (ポインターの `*`)、`TypeSyntax.NestedTypeTokens` (`Type<T>.Member` の `.Member`)、
  `ShaderLanguageOptions.IsLanguageDirective` (言語に固有のプリプロセッサの指令)、`FunctionDeclarationSyntax` / `StructDeclarationSyntax` の
  `GenericParameterTokens` / `GenericPackNames` (Slang のジェネリックの仮引数)、`CallCompatibility.IsVariadic` (可変長の仮引数)、
  `EnumDeclarationSyntax.MembersNeedQualification` / `QualifiedByDefault` (列挙子に型の名前の修飾が必要か)、
  `ShaderLanguageOptions.HasFeature` (`#if __has_feature(…)`) / `AllowsBareLineDirective` (行番号の無い `#line`)、
  `SourceText.InvalidUtf8Offsets` (UTF-8 として読めなかったバイトの位置) を追加した
- Godot: メンバーの無い構造体と、`for` の最初の変数の宣言でない式を報告する (CF0001)
- Godot: 関数の外の `const`・uniform・`varying` と同じ名前の局所変数と、構造体のメンバーの名前の重複を報告する (CF0314。Godot は名前の隠しを許さない)
- Godot: 構文の誤りを Godot と同じ行で報告する。閉じていない `[` と `(` は `;` や波括弧の行で、`shader_type` の `;` 抜けは名前の行で、ファイルの終わりで閉じていないものはファイルの終わりの行で報告する。`do { } (true);` の `while` 抜けを報告する (CF0001)
- Godot: 関数の前方宣言、大きさを書かない局所の配列の `{ … }` でない初期値と初期値の無いものを報告する (CF0001)。配列の `{ … }` の要素の型の違いを報告する (CF0410)
- Godot: 組み込みの変数は、使う位置で使えるものだけを認める (CF0310)。ステージ関数の中ではその関数のものが、利用者の関数の中ではどの関数でも使えるもの (`TIME` など) と定数が、
  関数の外では定数 (`PI` など) だけが使える。後ろで定義した関数の呼び出しも報告する (Godot には前方宣言が無い)。
  ステージ関数の中でだけ使える組み込み関数 (`canvas_item` の `texture_sdf`、`particles` の `emit_subparticle` など) を読む
- `PreprocessorOptions.ReportsUnterminatedComment` / `ShaderLexer.ReportsUnterminatedComment`: 閉じていない複数行コメントを誤りとして報告するか (既定は報告する)

### 変更

- 環境を決めずに (設定ファイルの `environment` も `--environment` も無しに) 直接指定した `.gdshader`・`.vert` などを、Unity の `.shader` ではなく拡張子の言語で読む

### 修正

- 関数の中に定義した構造体のメソッドの `return` を、外の関数の戻り値の型と比較していた (CF0411。HLSL 2021 の局所の構造体も)
- `ConstantBuffer<float4x4>` の値と添字 (`m[3]`) の型を、行列と行のベクトルとして読む (これまでは `ConstantBuffer` の型のまま、または行列のままで、変換の検査に使えなかった)
- Slang: `operator?:` と `__prefix` / `__postfix` を付けた演算子の宣言、`no_diff f(x);` の文を読む (これまでは構文の誤りにしていた)
- Slang: 取り込んだモジュールが (`__exported` でなく) 取り込んだモジュールの宣言と、using していない名前空間の中の宣言を修飾せずに使うもの、名前空間に無いメンバー (`ns.f()`) を、宣言されていない名前 (CF0310) にする (これまでは、どちらも参照できるものとしていた)
- Slang: ファイルの終わりで足りないもの (`;`・`}`) を、slangc と同じくファイルの終わりの位置 (最後の改行の後ろ) で伝える (これまでは最後のトークンの直後だった)
- Slang: 型引数を書いたメソッドの呼び出し (`buf.LoadAligned<float>(0, 16)`) を、型引数が名前と数だけなら呼び出しとして読む (これまでは読み飛ばしており、実引数を検査しなかった)。extension で多重定義を追加しうる型のメソッドの引数の数は見ない (CF0402)
- HLSL (Unity・汎用の HLSL) と Slang: 構文の誤りが関数の本体の中だけにあるファイルでも、ほかの関数と、同じ関数の構文の誤りより前の文で、宣言が無いことを根拠にする検査 (CF0310 など) を続ける (これまではファイル全体で止めていた)。
  検査を見送ったことを伝える CF0101 の文は「… の CF0001 を直すと、ファイル全体が検査されるようになります」にした
- GLSL と Slang: 設定ファイルの `defines` と `--define` の値を書かない `NAME` を、glslang・slangc と同じく空のマクロにする (これまでは HLSL と同じく 1 にしていた)
- 式が必要な位置の `}` と `;` (`return x + }`) を読み進めずに構文の誤りにする (これまでは `}` を読み飛ばし、後ろの宣言を関数の本体に飲み込んでいた)
- `x.;` (`.` の後ろにメンバーの名前が無い式) を構文の誤り (CF0001) にする (これまでは何も報告しなかった。HLSL・GLSL も同じ)
- Slang: `;` の無い `throw`、property と `__subscript` の accessor の本体の中の構文の誤りと accessor でない語、ジェネリックの仮引数の位置の名前でないもの (`<1>`) と、制約の位置の `struct` を構文の誤り (CF0001) にする
- Slang: `unsigned int x;` を構文の誤り (CF0001) にする (slangc と同じく `unsigned`・`signed` は修飾子でなく名前として扱う。これまでは読み飛ばしていた)
- Slang: ラムダ式の本体の式 (`() => Array<int, 2>()`) を式として解析する (これまでは型引数の `,` で本体を切り、構文の誤り (CF0001) にしていた)
- Slang: `__generic_value_param N : int;` (ファイル全体の値のジェネリックの仮引数) を宣言として認識する (これまでは修飾子として扱い、構文の誤り (CF0001) にしていた)
- Slang: 言語仕様と利用者の手引きにある次の構文を解析する (これまでは構文の誤り (CF0001) にしていた)。
  `func f(x : in out int)` (`:` の後ろの修飾子)、文の先頭で型名から値を作り、その値にメンバーアクセスや添字アクセスを続ける構文 (`Texture2D(h).GetDimensions(…);`)、
  `__ignored_block { … }`・`__transparent_block { … }`・`__file_decl { … }`、`try ++i;` (投げる演算子の `try`)
- Slang: `__prefix` と `__postfix` の同じ演算子 (`operator++`) を、宣言の重複 (CF0314) にしない

## [0.3.3] - 2026-11-05

GLSL の検査結果を glslang 16.6.0 に合わせた。GLSL 固有のルール (GL0001 など) を追加し、glslang がエラーにする箇所を同じ行で報告する。
glslang のテスト用シェーダーのうち、glslang がエラーにしないファイルでは、Shaderlyn もエラーを報告しない。

### 追加

- GLSL 固有のルール (GL) を追加した。glslang 16.6.0 がエラーにする箇所を検査し、同じ行で報告する
  - GL0001: その `#version`・拡張・SPIR-V のバージョンでは使えない (配列の大きさに書いた組み込みの定数、uniform のブロックの `std430` を含む)。今は、拡張によって追加される組み込みの関数と変数 (`subgroupAdd`、`gl_SubgroupSize` など) を、
    その拡張を有効にせずに使ったものと、サブグループの関数に必要な拡張と SPIR-V のバージョン。`#extension` は書いた位置より後ろにだけ効く (glslang と同じ)。
    実引数の型で必要な拡張が変わる組み込み関数 (float の `atomicAdd`、サンプラーを伴わない `textureSize`、`textureGather` など)、`textureSamples` に必要なバージョン、
    保存用の拡張だけで 16 ビット・8 ビットの型を uniform と buffer の外で使うこと、
    ステージの入力と出力の変数の宣言 (`in` / `out`、整数の入出力、頂点シェーダーの入力の配列、ES の構造体の入出力など)、
    定数でない添字で参照するサンプラー・ブロック・フラグメントシェーダーの出力の配列、
    ES のジオメトリとテッセレーションのシェーダーの `gl_PointSize`、`samplerExternalOES` に必要な拡張、
    組み込みの関数と変数を、それが無い版とプロファイルで使うこと (1.20 の `trunc`、ES の `gl_ClipDistance`、ES の 3.00 以降の OpenGL 向けの `texture2D(…)` など)、
    組み込みのブロックのメンバーを、それが無い版とプロファイルで使うこと (ES の `gl_in[i].gl_ClipDistance` など)、
    大きさの決まっていないサンプラーとブロックの配列を定数でない添字で参照すること (`GL_EXT_nonuniform_qualifier`)、
    配列を作る式 (`float[3](…)`)・初期値のある配列の変数・配列を返す関数・配列の `.length()` (デスクトップの 1.20・ES の 3.00 から。配列を含む構造体と、関数の中で宣言した構造体も見る)、
    配列の配列を返す関数、ES のブロックのインスタンスの配列の配列、ES の関数の中の関数の宣言、
    マクロの本体のトークンの連結 (`##`) と文字列化 (`#`) (デスクトップの 1.30 から。ES では書けない)、浮動小数点数の接尾辞 `f` (デスクトップの 1.20・ES の 3.00 から)、
    入出力のブロック (デスクトップの 1.50 から。ES の頂点シェーダーの出力とフラグメントシェーダーの入力は 3.20 か `GL_EXT_shader_io_blocks` から)、
    構造体の宣言と同時に宣言したステージの入出力 (`varying struct S { … } s;`)、組み込みのブロックの宣言し直し (デスクトップの 4.10・ES の 3.20 から。拡張でも使える)、
    uniform のブロック (デスクトップの 1.40・ES の 3.00 から)、波括弧の初期化子 (デスクトップの 4.20 から。ES では書けない)、空の `{}` (`GL_EXT_null_initializer`)、
    関数の外の余分な `;` (デスクトップの 4.60 から。ES では書けない)、
    関数の中の `const` の変数を定数でない式で初期化すること (デスクトップの 4.20 から)、ES で関数の外の変数を定数でない式で初期化すること (`GL_EXT_shader_non_constant_global_initializers`)、
    型 (`double`、`int16_t`、`coopmat` など)・修飾子 (`flat`、`precise` など)・整数の演算子・接尾辞の付いたリテラル・`layout(…)` の名前に必要なバージョンと拡張も検査する
  - GL0002: そのステージでは使えない (フラグメントシェーダーでない `discard`・`terminateInvocation`・`demote`、頂点シェーダーの `shared`、テッセレーションの評価シェーダーの `barrier()`、フラグメントシェーダーの `gl_VertexIndex`、頂点シェーダーの入力のブロック、計算シェーダーの関数の外の `in` / `out` の変数など)
  - GL0003: プリプロセッサの指令の誤り。ES で、`#if` / `#elif` の式に定義されていないマクロを書いた (短絡で評価しない側は除く。glslang と同じ)。
    `#extension` の形の誤り (`:` や振る舞いが無い、`require` / `enable` / `warn` / `disable` でない振る舞い、後ろの余分な記述、`all` の `require` / `enable`)。
    到達した `#error` (glslang はコンパイルを止める。HLSL と同じ CF0104 の情報では伝えない)。
    予約された名前の `#define` / `#undef` (`GL_` で始まる名前、`defined`、ES の `__LINE__` など)、`#pragma optimize` / `#pragma debug` と SPIR-V を作るときの `#pragma STDGL` の形、
    無いバージョンの `#version` (`#version 435`) と、SPIR-V を作るときに使えないバージョンとプロファイル (ES の 3.10 より前、互換のプロファイル、Vulkan 向けの 1.40 より前、OpenGL 向けの 3.30 より前)、
    1024 文字を越える名前と数のリテラル、ファイルの最初でない `#version` と 2 つ目の `#version`、ES の 3.00 からの、前にコメントや空の行がある `#version`
  - GL0325: 協調行列の使い方が正しくない (要素が `bfloat16_t` と 8 ビットの浮動小数の協調行列の、代入のほかの演算子、型の違う協調行列どうしの演算、協調行列でない値との `+` / `-` / `/`、要素と違う型のスカラーとの `*`、NV の協調行列どうしの `*`、`[ ][ ]`、成分の選択、値の作成の実引数)。
    型の違う協調行列と協調行列でない値の代入は CF0410 で報告する
  - GL0324: 型の引数が正しくない (協調行列・協調ベクトル・長いベクトル・テンソルの型の引数の数・要素の型・定数でない値、`float<16>` のように型の引数を取らない型)
  - GL0323: 同じ形の関数の宣言どうしの食い違い (仮引数の記憶域 `in` / `out` / `inout`、仮引数の精度、戻り値の型)
  - GL0322: `main` の定義の形が正しくない (仮引数がある、戻り値が `void` でない)
  - GL0321: `switch` の組み立てと `break` / `continue` の置き場所が正しくない。`switch` の波括弧の中にそのまま書いていない `case` / `default`、同じ値の `case` と 2 つ目の `default`、
    最初のラベルより前の文、最後のラベルの後に文が無いもの (ES の 3.00 まで・3.20 から、デスクトップの 4.30 まで・4.60 から)、ループと `switch` の外の `break`、ループの外の `continue`
  - GL0101: 修飾子をここに書けない。関数の中の `in` / `out`、型の無い宣言にだけ書ける layout (`triangles`、`local_size_x` など) を変数に書いたもの、
    記憶域や型と合わない layout (`uniform` でない宣言の `offset`、ブロックのメンバーの `std140` など)。
    仮引数の補助・補間の修飾子・layout・`invariant`、ブロックでない `buffer` の変数、`{}` でない `shared` の変数の初期値、ブロックの `invariant`、
    テッセレーションの制御シェーダーの `patch in` と評価シェーダーの `patch out`、`bool` を含む構造体の入力と出力、
    ブロックと違う記憶域のメンバー (`uniform U { in float a; }`)、uniform と buffer のブロックのメンバーの補助・補間の修飾子、2 つの記憶域の修飾子 (`in uniform`)、
    gl_FragCoord でない変数の `origin_upper_left` と gl_FragDepth でない変数の `depth_less` など、構造体の定義の型の無い宣言にだけ書ける layout、
    Vulkan 向けの、ブロックの外の数の型の uniform の変数 (`uniform vec4 v;`)、構造体の定義の layout (型の無い宣言にだけ書けるもの、記憶域の無い変数の `location`、変数の `component`)、ブロックと構造体のメンバーの `nonuniformEXT`、ブロックの行列と構造体のメンバーの `component`、ブロックの数の型のメンバーの `binding`、使った後の入力と出力に追加する `invariant`、宣言の無い名前に追加する `invariant`。
    修飾子の組み合わせと順 (補助・補間の修飾子の重複、`patch` と補間の修飾子、4.20・ES の 3.10 より前の順、頂点シェーダーの入力の `flat` など)。
    フラグメントシェーダーの出力の修飾子と型 (`flat out`、`out mat2x3` など)、`flat` の無い整数の入力、
    構造体のメンバーの layout などの修飾子、ブロックの補間の修飾子、イメージでない変数のメモリの修飾子、出力でない変数の `invariant`、関数の戻り値の `const` などの記憶域の修飾子。
    仮引数でない変数の `in` 以外の記憶域の `nonuniformEXT`、既にある名前に `invariant` と `precise` 以外の修飾子を追加する宣言 (`centroid gl_Position;`、`layout(std140) inst;`)
  - GL0102: layout に無い名前を書いた (そのステージに無い名前を含む)
  - GL0103: layout の値が正しくない (負の数 (`4294967295` のように int で負になる数も)、上限を越える数、2 のべき乗でない `align`、リテラルでない値、前の宣言と違うプリミティブ、`location` の重なり、変換フィードバックの `xfb_offset` の重なりと揃え (最初の成分の大きさ、double を含めば 8 の倍数) と `xfb_stride` の食い違い、ブロックと違うメンバーの `xfb_buffer` と `stream`、
    std140 / std430 のブロックのメンバーの揃わない `offset` と前のメンバーに重なる `offset`、同じ binding で重なる `atomic_uint` の `offset` など)
  - GL0104: layout に必要な指定が無い (SPIR-V を作るときの入力と出力の `location`、ブロックの `binding`、`atomic_uint` の `binding` など)
  - GL0201: ES で、精度を決めていない型 (フラグメントシェーダーの `float` など) を宣言している
  - GL0301: 演算子を使えない型の組に使った (`vec3 + vec4`、`float + bool`、`mat4 * vec3`、ベクトルの `<` など)。暗黙の変換は glslang と同じに扱う。配列そのもの・サンプラー・イメージ・`atomic_uint`・`void` の値への演算子と、`?:` の 2 つの枝の型が合わないものも報告する。サンプラーとイメージ (とそれを含む構造体) への代入と、それを含む構造体の `==` / `!=`、文字列への演算子 (`"o" + "k"`) も報告する
  - GL0302: 組み込み関数に、実引数の型に合う形が無い (`sampler2D` の `texture` に `vec3` を渡すなど)。そのバージョンにだけ無い引数の数 (ES の 3.00 の `textureSize(s)`) も報告する。添字を付けない配列を、配列を取らない組み込み関数に渡したもの (`sin(a)`、`interpolateAtCentroid(inArray)`) と、文字列のリテラルを渡したもの (`length("abc")`) も報告する
  - GL0303 / GL0304: 組み込み関数の、定数でなければならない実引数 (テクセルのオフセット、サブグループのクラスターの大きさなど) に定数でない式を渡した / 値が範囲の外。`const` の変数と `const` の配列の要素 (`offsets[2]`) の値も見る
  - GL0305: テッセレーションの制御シェーダーの `barrier()` と `beginInvocationInterlockARB()` / `endInvocationInterlockARB()` を、main の外・流れを分ける文の中・return の後で呼んだ。interlock の関数を 2 回以上呼んだ。サンプラーの値の作成 (`sampler2D(t, s)`) を、利用者の関数の実引数・`?:` の枝・カンマの演算子の項に書いた
  - GL0306: `interpolateAt*` の第 1 引数に入力の変数でない値を、アトミックの関数と協調行列の読み書きの関数に buffer のブロックでも shared の変数でもない値を渡した。イメージのアトミックの関数に、形式が r32i / r32ui (ES の浮動小数点数は r32f) でないイメージを渡した
  - GL0307: 定数の添字が負の数か、配列の大きさ・ベクトルの成分の数・行列の列の数以上。組み込みの配列 (`gl_FragData`、`gl_BoundingBox`、`gl_SampleMask`、テッセレーションの制御シェーダーの `gl_out`) と、外側の大きさを省いて初期化した配列も見る
  - GL0308: 大きさの決まっていない配列 (buffer のブロックの最後のメンバーを除く) を、定数でない添字で参照した・`length()` を使った。
    ジオメトリシェーダーの `gl_in` などとテッセレーションの制御シェーダーの `gl_out` などを、`layout(triangles) in;` / `layout(vertices = N) out;` で大きさが決まる前に使ったものも報告する
  - GL0309: 書き込めない値 (`const`、uniform、ステージの入力、`readonly` の buffer、変数でない値、入力と定数の組み込みの変数、`early_fragment_tests` を宣言した後の `gl_FragDepth`、`gl_FragColor` と一緒に使う `gl_FragData` など) に、代入・`++` / `--`・out の実引数で書き込んだ
  - GL0310: `writeonly` の buffer のブロックの値を読んだ
  - GL0311: `if`・`while`・`do`・`for`・`?:` の条件が `bool` のスカラーでない (`int`、`bvec2` など)
  - GL0312: 関数の中の変数か仮引数に隠された関数を呼んだ (`float sin; sin(1.0);` など)
  - GL0313: メモリの修飾子 (`coherent`・`readonly`・`writeonly` など) を持つイメージを、その修飾子の無い仮引数 (`imageLoad` の `writeonly` など) に渡した。利用者の関数に、イメージの形式の違うイメージを渡した
  - GL0314: スコープとセマンティクスを取るアトミックとバリアの関数 (`GL_KHR_memory_scope_semantics`) の、セマンティクスの組み合わせが正しくない (ストアの `gl_SemanticsAcquire` など)。スコープとセマンティクスの実引数が定数でないもの (GL0303) も報告する
  - GL0315: 整数のリテラル (接尾辞が無いか `u`) が 32 ビットに収まらない、桁の無い 16 進数のリテラル (`0x`) (`5000000000`、`0x1FFFFFFFF`)、8 進数のリテラルに 8 と 9 を書いた (`08`)
  - GL0316: 添字・`switch` の条件・`case` のラベルが整数のスカラーでない (`v[1.0]`、`switch (f)` など)
  - GL0317: 配列の大きさ、関数の外の `const` の変数と uniform の変数の初期値、`case` のラベルが定数の式でない (uniform の変数、定数でない式で初期化した `const` の変数、コンマの演算子など)。
    `const struct S { … } s = …;` の初期値と、uniform の変数の初期値に使った専用化の定数も報告する
  - GL0318: `const` の変数に初期値が無い (`const int a;`)
  - GL0319: 配列を作る式の実引数の数が合わない (`int[]()`、`mat3[2](m, m, m)`)
  - GL0320: 利用者の関数の呼び出しに、暗黙の変換で合う多重定義が 2 つ以上あり、どれを呼ぶか決まらない (glslang と同じ選び方。4.00 からは変換の良さを比較する)
  - GL0401: 予約された名前 (`gl_` で始まる名前、ES の 3.00 より前の `__` を含む名前) の変数・仮引数・ブロックのメンバーを宣言した。コア プロファイルの `gl_Color` のように、その構成に無い組み込みの変数の宣言し直しと、そのバージョンと拡張でキーワードの語 (4.00 の `precise`) の名前も含む
  - GL0402: 配列の大きさを書かなければならない所 (関数の戻り値と仮引数、構造体のメンバー、配列の配列の内側の次元、ES の初期化子の無い変数とブロック) で省いた
  - GL0403: その宣言には使えない型 (uniform でない変数のサンプラーとイメージと `atomic_uint`、それを含む構造体、`void` の変数と名前のある仮引数、精度の文の `uint`・ベクトル・配列・構造体など、入れ子の構造体の定義、ブロックのメンバーのサンプラー、配列でないジオメトリ・テッセレーションのシェーダーの入力、`out` / `inout` のサンプラー・イメージ・`atomic_uint` の仮引数、`highp` でない `atomic_uint` の精度の文、ES の精度の修飾子を付けた `bool` の変数、構造体の定義と一緒に宣言した、サンプラーを含む構造体の uniform でない変数、shared の変数とブロックのメンバーの協調行列、入力と出力の `bfloat16_t`・8 ビットの浮動小数・マイクロスケーリングの型 (とそれを含む構造体)、
    shared の変数とブロックのメンバーの 8 ビットより小さい型 (`floate2m1_t` など)、ほかの仮引数と並べた `void`)
  - GL0404: テッセレーションのシェーダーの入力の配列の大きさが `gl_MaxPatchVertices` でない
  - GL0405: ES で組み込み関数を宣言し直した。同じ形の関数と、ES の 3.00 以降は同じ名前の関数と関数の外の変数
  - GL0406: 組み込みの変数とブロックの宣言し直しが正しくない。型・記憶域・修飾子の変更、使った後の宣言し直し、`gl_FragCoord` の layout と `gl_FragDepth` の depth の食い違い、
    配列の大きさの変更、`gl_PerVertex` の 2 度目の宣言し直し・余分なメンバー・メンバーの型と配列かどうかの変更・含めなかったメンバーの使用など (glslang と同じ)
- GL のルールは、上に加えて次のものも報告する
  - GL0104 (layout に必要な指定が無い) は、OpenGL 向けの SPIR-V を作るときの location の無いブロックの外の uniform、テッセレーションの制御シェーダーの `layout(vertices = …) out;`、評価シェーダーの入力のプリミティブ、
    ジオメトリシェーダーの入力と出力のプリミティブと `max_vertices` が無いもの (glslang のリンクの誤り。`main` の位置で報告する) と、計算シェーダーでワークグループの大きさ (`layout(local_size_x = …) in;`) を宣言する前の `gl_WorkGroupSize` も報告する
  - GL0001 は、文の属性 (`[[unroll]]` など。`GL_EXT_control_flow_attributes` が必要) も検査する。GL0304 は、正の数でない `[[dependency_length(…)]]` も報告する
  - GL0302 (組み込み関数に合う形が無い) は、長いベクトル (`GL_EXT_long_vector` の `vector<T, N>`) を渡す呼び出しも見る。長いベクトルは暗黙に変換しないので、
    要素の型と要素の数が違う長いベクトルどうし、要素と違う型の変数 (`max(vector<uint, 5>, int)`)、その型の多重定義の無い関数 (`sin(vector<double, 5>)`) を報告する。
    GL0307 (添字が範囲の外) は、長いベクトルの定数の添字も見る
  - GL0303 (定数でなければならない実引数) は、マイクロスケーリングの型 (`floate2m1_t` など) の値の作成の、定数でない実引数も報告する。
    GL0302 は、`bool` と `bfloat16_t`・8 ビットの浮動小数の型の間の値の作成も報告する
  - テンソル (`GL_ARM_tensors`) の組み込み関数: `tensorSizeARM` の定数でない・階数以上の次元 (GL0303 / GL0304)、
    `tensorReadARM` / `tensorWriteARM` の階数と違う数の座標、要素と違う型のデータ、範囲の外の値の誤り (GL0306 / GL0303) を報告する。
    仮引数の型の引数の無いテンソル (GL0324) と、拡張の必要な要素の型 (`bfloat16_t` など。GL0001) も報告する
  - バッファの参照 (`layout(buffer_reference)` の型): `==` / `!=`、参照どうしの `+` と `+=` / `-=`、参照を整数から減算するもの、
    大きさの決まっていない配列を含むブロックの参照の加減算と `[ ]`、別の参照の型への代入 (GL0301)、参照の `[ ]` に必要な拡張 (GL0001)、`const` の参照の変数 (GL0101) を報告する
  - GL0001 は、保存用の拡張 (`GL_EXT_shader_16bit_storage` など) だけで、16 ビット・8 ビットの型の配列の値の作成、それを含む構造体の値の作成、
    ブロックのメンバーの配列の代入をしたものも報告する
  - レイトレーシング: 任意ヒットでないシェーダーの `terminateRayEXT` / `ignoreIntersectionEXT` (GL0002)、ペイロードと呼び出しのデータの location の重なり (GL0103)、
    宣言の無い location の `traceRayEXT` / `executeCallableEXT` (GL0306)、記憶域の修飾子を付けた `hitObjectEXT` / `hitObjectNV` とそれを含む構造体の変数 (GL0403) を報告する
  - 協調行列の組み込み関数 `coopMatTransposeEXT`・`coopMatReduceEXT`・`coopMatPerElementEXT` (と NV のもの) の実引数の協調行列の形・スコープ・用途、
    定数でない・範囲の外の `reduceMask`、渡す関数の仮引数と戻り値の型と `const in` を報告する (GL0325)
  - GLSL の `::` (GL0001)、2 度宣言した uniform への代入 (GL0309)、大きさの決まっていない配列への代入 (CF0410)、`gl_out.length()` で大きさを書いた出力の配列の大きさ (GL0103)、
    関数の名前への型の変換 `(func) x` (GL0301) を報告する
  - 定数の式で、組み込みの整数の定数 (`gl_MaxSamples` など) を glslang の既定の資源の値として畳む (`gl_SampleMask[(gl_MaxSamples + 31) / 32]` を GL0307 にする)
  - 階数を書かない `tensorARM` を階数 1 として扱い、要素の型を書いたテンソルの仮引数に違う形のテンソルを渡したものを報告する (GL0304 / CF0401)
  - 数の型の値の作成に渡した構造体 (`mat4(s)`) を報告する (GL0302)
  - `GL_EXT_post_depth_coverage` の `early_fragment_tests` の無い `post_depth_coverage` (GL0104)、ブロックの中と外に混ぜた shared の変数 (GL0101)、
    括弧を付けずに残った関数形式マクロの名前 (GLSL。CF0310) を報告する
  - 定数でない `tensorReadARM` / `tensorWriteARM` のテンソルの演算子の指定 (GL0303) を報告する。何行にもまたがる組み込み関数の呼び出しの実引数の誤りは、glslang と同じく閉じ括弧の行で報告する
  - アトミックの関数の 1 つ目の実引数への書き込み (メッシュシェーダーの `taskPayloadSharedEXT` など。GL0309)、バッファの参照の型の入力と出力 (GL0101)、
    定数の名前 (特殊化の定数は既定の値) で大きさを書いた配列の範囲の外の定数の添字 (GL0307) を報告する
  - バッファの参照の先のブロックの大きさを書かない配列の `length()` (GL0308)、別の参照の型の値での初期化と構造体への型の変換 `(S) x` (GL0301)、
    `uvec2` から参照の型への変換に必要 `GL_EXT_buffer_reference_uvec2` (GL0001) を報告する
  - `tileImageEXT` の変数と出力の location の重なりと、location を分け合う型の違い (GL0103)、`traceRayMotionNV` のペイロードの location (GL0306) を報告する
  - 大きさを書かない `atomic_uint` の配列 (GL0402)、初期値を書いた `rayQueryEXT` の変数 (GL0403)、関数の属性 `[[inline]]` と `[[noinline]]` の食い違い (GL0323)、
    ES と 4.20 以前の `textureOffset` の `sampler2DArrayShadow` (GL0001)、`descriptor_heap` の組み合わせたサンプラーと配列でない変数 (GL0101) を報告する
  - 変換フィードバックの `xfb_offset` を書いた大きさを書かない配列 (GL0103) と、要素ごとに location が必要な配列のブロックのメンバーの `location` (GL0101) を報告する
  - 特殊化の定数で大きさを決めた配列の初期値・代入・比較 (GL0403 / GL0301)、大きさを書かない配列の、大きさの決まっていない配列と空の初期化子での初期化 (GL0403) を報告する
  - `gl_TexCoord`・`gl_ClipDistance`・`gl_CullDistance` の宣言し直しの大きさの上限と、`gl_Color` などの配列への宣言し直しを報告する (GL0406)
  - 加速構造 (`accelerationStructureEXT`) とテンソル (`tensorARM`) の、uniform でない変数を報告する (GL0403)
  - `readonly` のテンソルへの `tensorWriteARM` と、`writeonly` のテンソルからの `tensorReadARM` を報告する (GL0306)
  - `GL_KHR_compute_shader_derivatives` を有効にしたのに `derivative_group_quadsKHR` / `derivative_group_linearKHR` の無いもの、微分の関数より前に derivative_group の無いもの、
    derivative_group_quads の 2 の倍数でない local_size_x / local_size_y と derivative_group_linear の 4 の倍数でないワークグループの大きさを報告する (GL0104)。
    タスクとメッシュのシェーダーの微分の関数に `GL_KHR_compute_shader_derivatives` が無いことも報告する (GL0001)
  - `tileImageEXT` の変数の `set`・`binding`・`input_attachment_index` (GL0101) と、`location` の無いもの (GL0104) を報告する
  - メッシュシェーダーの `perviewNV` の出力の、ビューの次元が無いもの・大きさが `gl_MaxMeshViewCountNV` でないもの (GL0403)、内側の次元の大きさを省いたもの (GL0402) を報告する
  - ジオメトリシェーダーの入力の配列とテッセレーションの制御シェーダーの出力の配列の大きさが、入力のプリミティブの頂点の数・`vertices` と違うものを報告する (GL0103)
  - `coopMatLoadTensorNV` の復号の関数の仮引数 (`const in`、バッファの参照、`uint32_t` の配列) と戻り値、`coopMatPerElementNV` の実引数の数、
    `coopMatMulAdd` の協調行列の形と用途を報告する (GL0325)。渡す関数の仮引数は `const` だけでもよいものとした
  - 協調ベクトル (`coopvecNV`) の定数でなければならない実引数と、`coopVecLoadNV` / `coopVecStoreNV` の関数の中の変数 (GL0306)、
    `coopVecOuterProductAccumulateNV` の要素の型の違う協調ベクトル (GL0302)、範囲の外の定数の添字 (GL0307)、成分の選択 (CF0312) を報告する
  - アトミックの関数の 1 つ目の実引数は `inout` なので、両方の向きに変換できる型だけを合うものとする (`atomicAdd(intVar, 1.0)` を GL0302 にする)
  - `saturatedConvertEXT` の実引数の数・型・形の誤りを報告する (GL0302)
  - 64 ビットの整数の添字、`length64()`、協調行列と協調ベクトルの読み書きの関数への 64 ビットの整数の実引数に、
    `GL_EXT_shader_64bit_indexing` が無いことを報告する (GL0001)
  - `debugPrintfEXT` と `abortEXT` の 1 つ目の実引数が文字列のリテラルでないもの、`abortEXT` の不透明な型・大きさの決まっていない配列・bool を含む集まり・文字列の実引数 (GL0306)、
    文字列のリテラルの誤ったエスケープ (`\x` の後に桁が無い、`\8` など。GL0315)、数の型の値の作成の文字列 (GL0302) を報告する
  - GL0306 (実引数に渡せない値) は、サンプラーの作成 (`sampler2D(t, s)`) の実引数も見る。1 つ目は次元と値の型が合う配列でないテクスチャ、2 つ目は `sampler` か `samplerShadow`。
    実引数が 1 つの書き方は `GL_ARB_bindless_texture` が必要 (GL0001)
- 設定ファイルの `glsl: auto-map-locations` / `glsl: auto-map-bindings`。`location` と `binding` をコンパイラに決めさせているなら (glslang の `--auto-map-locations` / `--auto-map-bindings`)、
  `true` にすると GL0104 を報告しない
- 設定ファイルの `glsl:` の節。`target` に GLSL をどこ向けにコンパイルするか (glslang の `--target-env`。`vulkan` / `vulkan1.0` ～ `vulkan1.4` / `opengl`)、
  `spirv` に作る SPIR-V のバージョン (`1.0` ～ `1.6`) を書く。Vulkan 向けなら glslang の `-V` と同じく `VULKAN` を 100 に定義し、組み込みの関数と変数を Vulkan のものを参照する
- GLSL: glslang 16.6.0 が読む書き方を、拡張のものも含めてすべて読む。次の書き方を構文の誤り (CF0001) にしていた
  - `^^`、16 ビットの整数の接尾辞 `s` / `us` (0.3.1 の既知の問題)、8 ビットの浮動小数点数の接尾辞 (`1.0fe2m1` など)
  - 型の引数を取る型 (`coopmat<…>`、`vector<float, 5>`、`coopvecNV<…>`、テンソル)、`GL_EXT_spirv_intrinsics` (`spirv_instruction(…)`、`spirv_type(…)` など)、
    関数の後ろの属性 (`void main() [[maximally_reconverges]]`)、ディスクリプターヒープのブロック
  - 型の名前で始まる式の文 (`vec4(x);`)、型の側に配列を書いた構造体の変数 (`S[10] s;`)、`while` の条件の中の宣言、カンマ演算子 (`a = 1, b = 2;`)
  - glslang の文法にあって表に無かった型と修飾子 (`f16sampler2D`、`hitObjectEXT`、`nontemporal`、`shadercallcoherent` など)
- GLSL: 語がキーワードかを、glslang と同じく `#version` と有効にした拡張で決める。後のバージョンでキーワードになった語 (4.00 より前の `sample` など) を名前に使える。
  予約語 (`class` など) を名前に使うと CF0001
- GLSL: glslang と同じマクロを定義する。glslang が読める拡張の名前のマクロ (`GL_EXT_ray_tracing` など) と、デスクトップのステージのマクロ (`GL_FRAGMENT_SHADER` など)
- `PreprocessorOptions.GlslRules`: GLSL (glslang) の規則で前処理する (`#if` を 32 ビットで計算する、行の頭の `##` を誤りにするなど)。GLSL の構文木は自動で使う
- 自作ルール向け: `AnalyzerOptions.GetConfiguredSeverity` (設定で指定した重要度)。重要度を明示していない診断は、
  `Diagnostic.WithSeverity` で差し替えた重要度を既定として使い、設定ファイルの指定があればそれが勝つ。
  `ShaderSyntaxKind.CaretCaretToken` (`^^`)、`ConditionDeclarationExpressionSyntax`、`StructDeclarationSyntax.NameOverride`、
  `ShaderLiteral.GetSuffix`、`PreprocessResult.RecordedDirectives`

### 変更

- HL0210 (セマンティクスの重複) は、DXC でコンパイルするエントリポイントの入出力に届く構造体 (メンバーの構造体を含む) ではエラーにする。DXC はコンパイルを止める (FXC は警告で通す)。設定ファイルの `rules:` に HL0210 の重要度を書けば、それに従う
- SL1030 (プロパティの名前が `_` で始まらない) の既定の重要度を、警告から情報にした。命名の慣習で、Unity の動きは変わらないため
- UN0301 (シェーダーステージの指定が無い) の既定の重要度を、警告からエラーにした。Unity は警告を報告してその Pass をコンパイルから外し、SubShader ごと使えなくなるため。
  `#pragma vertex` と `#pragma fragment` の片方だけのもの (サーフェスシェーダーとレイトレーシングを除く) も報告する
- GLSL の暗黙の変換を glslang と同じにした。有効にした拡張 (`GL_ARB_gpu_shader5`、`GL_NV_gpu_shader5` など) で増える変換を通す。
  明示的な幅の算術型 (`int16_t` など) の変換は、これまでは同じ型でなくても通していたが、glslang と同じく拡張が必要なものは誤り (CF0410) にする
- ES で、`#extension GL_EXT_shader_implicit_conversions : disable` の後ろの暗黙の変換を報告する (CF0410。拡張を有効にしているかを位置ごとに見る)
- CF0004 (マクロを中身を変えて定義し直す) は、GLSL のファイルではエラーにする。glslang はコンパイルの誤りにするため。
  GLSL では、トークンの間の空白の有無の違い (`#define m (a)` と `#define m ( a)`) も中身の違いとする (glslang と同じ)
  設定ファイルの `rules:` に CF0004 の重要度を書けば、それに従う
- CF0501 (値を返さない経路がある) は、GLSL のファイルでは警告にする。glslang はコンパイルを通すため (返る値は決まらない)。
  設定ファイルの `rules:` に CF0501 の重要度を書けば、それに従う
- CF0406 (構造体に使えない演算子) は、GLSL では GLSL の規則で判断する。`==` / `!=` / `?:` は使え、`layout(buffer_reference)` の型はアドレスの加減算ができる
- CF0314 (宣言の重複) は、GLSL では関数の外の変数と同じ名前の関数 (宣言だけのものを含む) も報告する。glslang と同じく、GLSL の 1.10 では報告しない
- CF0314 (宣言の重複) は、GLSL ではブロックの名前も見る。記憶域が同じブロックの名前どうし、ブロックの名前と変数、ブロックのインスタンスの名前、名前の無いブロックのメンバーと関数の外の変数を報告する
- CF0410 (値を代入先の型へ変換できない) は、GLSL では配列の大きさの違う代入と初期化 (`float a5[5] = a4;`、`int b[3] = int[](3, 2);`、要素の数の違う波括弧の初期化子) と、大きさを書かない配列への代入も報告する。関数の外の変数の初期値 (`int a = true;` など) も検査する
- CF0310 (宣言されていない名前) は、GLSL では宣言の型の名前 (`vec5 c;`。組み込みの型でも、宣言した構造体とブロックでもないもの。1.40 の `sampler2DMS` のように、そのバージョンと拡張では型のキーワードでないものも) と、次のものも報告する。
  波括弧を書かない `if` / `else` / `while` / `for` の本体で宣言した変数をその外で使ったもの (`if (c) int j = 1; int k = j;`。glslang と同じく、本体がそれだけで範囲になる)、
  インスタンスの名前の無いブロックの名前を式に書いたもの (`uniform Block { … }; Block;`)、
  拡張で決まる語を、その拡張の `#extension` より前で書いたもの (`terminateInvocation` など)、
  関数の外の変数を、その宣言より前で使ったもの (「この位置より前に宣言されていません」。組み込みの変数の宣言し直しは除く)
- CF0404 (値の作成に渡す成分の数が合わない) は、GLSL では閉じ括弧の位置で報告する。glslang と同じ行になる
- CF0401 (実引数を仮引数の型へ変換できない) は、GLSL では構造体の仮引数に別の型の値を渡したもの (`f(1.0)` の仮引数が構造体) と、数値の仮引数に構造体を渡したものも報告する
- CF0405 (配列の実引数が合わない) は、GLSL では配列を配列でない仮引数に渡したもの (`f(a)` の仮引数が `float`) と、大きさを書かずに宣言した配列 (`float a[];`) を配列の仮引数に渡したものも報告する
- GLSL: 行の継続の無いバージョン (ES の 3.00 より前とデスクトップの 4.20 より前) では、行末に `\` を書いた `//` のコメントを行の終わりで終える (glslang と同じ)。
  文字列のリテラルの中の行の継続も報告する (GL0001)
- 組み込み関数の戻り値の型を、暗黙の変換で選んだ多重定義から求めるとき、長いベクトルの `vector` の形を数の型の実引数に合わせない
  (`abs(uintVar)` を `float` と求め、`uint u = abs(uintVar);` を CF0410 にする)
- GLSL の `#if` の、マクロの展開で出てきた `defined` と実引数の括弧の無い関数形式マクロ、65 段を越える `#if` の入れ子を報告する (CF0002)。
  閉じていない `#if` は、glslang と同じくファイルの終わりで 1 度だけ報告する
- GLSL の行の途中の `#` (CF0002) と `1.#INF` の書き方 (GL0315)、構造体の定義と一緒に宣言した変数の初期化子の要素の数と要素の構造体の型、
  配列の値の作成の、暗黙に変換できない要素 (`vec4[2](vec4(0.0), mat2(1.0))`) を報告する (CF0410)
- `gl_EnableOpacityMicromapEXT` の宣言し直しの形 (GL0406) と、構造体の定義と一緒に宣言した変数の名前の重複 (CF0314) を報告する
- GLSL のマクロの `##` で、名前と演算子の記号でないものの連結、1 つの演算子にならない演算子の連結、1024 文字を越える連結を報告する (CF0002)
- 配列の値の作成の、内側の次元と形の違う実引数 (CF0410)、形の違う配列どうしの `==` / `!=` (GL0301)、内側の次元の大きさを書かない配列の初期化子の、大きさのそろわない要素 (CF0410) を報告する
- GLSL の配列の成分の選択とメンバー (`a.y`。CF0312)、配列への単項の演算子 (`a--`、`!a`、`~a`。GL0301)、0 以下の配列の大きさ (GL0403) を報告する
- GLSL で、マクロの実引数を展開して出てきた関数形式マクロの呼び出しの括弧が実引数の中で閉じないものを報告する (CF0002。glslang の「End of input in macro」)
- 大きさを書かない配列を、要素の型や内側の次元の違う形で宣言し直したものを報告する (CF0314)
- CF0412 (初期化子の要素の数が合わない) は、GLSL では波括弧を平らにせずに数える。行列は列ごと (`mat2 m = { {1.0, 0.0}, {0.0, 1.0} };`)、構造体はメンバーごとに書かなければならない
- CF0411 (戻り値の型が合わない) は、GLSL では値を返す `return` が 1 つも無い関数 (glslang の誤り。値を返さない経路の CF0501 は GLSL では警告) と、
  サンプラー・イメージ・`atomic_uint` などを別の型として返すもの (`uint f() { return counter; }`) も報告する
- CF0312 (存在しないメンバー) は、GLSL では length() でないメソッドの呼び出し (`a.method()`)、サンプラーとイメージの変数のメンバーと成分 (`s.rr`)、括弧を付けない配列の `length` (`f.length`) と、実引数を書いた `length(…)` も報告する
- CF0312 (存在しないメンバー) は、GLSL では `.length()` を配列でもベクトルでも行列でもない値に使ったもの (`bool b; b.length()`、`m43[3][1].length()`) も報告する
- CF0402 (引数の数が合わない) は、GLSL では仮引数の既定値を数えない。GLSL には既定値が無く、glslang は引数を省いた呼び出しを誤りにする
- CF0001 (構文エラー) は、GLSL の仮引数の既定値 (`void f(int x = 2)`) も報告する。この誤りでは、宣言が無いことを根拠にする検査を止めない
- GLSL: 解析しているファイルに構文エラーがあっても、最初の構文エラーより前の位置は、宣言が無いことを根拠にする検査 (CF0310、CF0401 / CF0402 など) を行う。
  GLSL では使う位置より前に宣言しなければならないため。CF0101 の文は「… より後ろの位置で、宣言が無いことを根拠にする検査 … を行っていません」になる
- GLSL: 語が拡張でキーワードか予約語になるかを、`#extension` を書いた位置より後ろでだけ有効として決める (glslang と同じ。`#extension` より前の `sample` は ES の 3.10 では予約語)
- GLSL: そのバージョンで使えない予約語 (CF0001) があっても、宣言が無いことを根拠にする検査 (CF0310 など) を止めない。glslang は予約語を報告した後も読み進める
- GLSL: 構造体の宣言の前の修飾子 (`const struct S { … } s = …;` の `const`) を構文木に残す。これまでは読み捨てていた
- CF0002 (プリプロセッサの指令の誤り) は、`#line` の形も検査する。行番号の後ろには、ファイル名の文字列か、GLSL の文字列の番号の式を 1 つだけ書ける。
  式はマクロを展開してから読む (`#line L1 + L2`)。後ろに余分な記述があるもの (`#line 10 5 extra`) と、式を評価できないもの (0 による除算など) を報告する。行番号は今までどおり付け替えない
- GLSL: 名前の無い宣言 (`layout(binding = 0, offset = 4) uniform atomic_uint;`、`flat out int;`) を構文エラー (CF0001) にしていた。glslang と同じく型の無い宣言として読む。
  GLSL の文の属性 (`[[unroll]]`) を読み飛ばさずに構文木に残す
- GLSL: `__FILE__` を、ファイル名の文字列でなく文字列の番号の 0 に展開する (glslang と同じ)
- GLSL: `#if` / `#elif` の式を glslang と同じく `int` (32 ビット) で計算する (`-2147483648 / -1` は 0)。評価できない式 (閉じていない括弧など) は、誤りを伝えたうえで通る分岐とする。
  行の頭の `##` を、指令の誤り (CF0002) とする (glslang と同じ。C では `##` の演算子)
- `#if` で、マクロの展開から出た `defined` を演算子として読む (`#define DEF defined` と `#if DEF MAC`)。clang と glslang と同じ。これまでは後ろのマクロを展開して偽にしていた
- GLSL: 設定ファイルの `glsl: target` が `opengl` で `spirv` を書いたとき (glslang の `-G`)、組み込みの関数と変数を OpenGL 向けの SPIR-V の一覧から取得する (`gl_DepthRange` が無いなど)

### 修正

- Unity: `unity: generated` を指定し、プロジェクト (`--unity-project` / `unity: project`) を指定しないと、書き出したパッケージ (`Packages/com.unity.render-pipelines.universal/...` など) を読み込まず、
  取り込みの誤り (CF0021) と CF0101 になっていた。Editor のヘッダは読めていた
- GLSL: glslang がエラーにしない書き方を誤りにしていた。glslang の Test (glslang がエラーにしない 755 ファイル) で、誤りを報告したファイルが 148 から 0 になった
  - `for` の初期化の変数がループの外へ漏れるとしていた。GLSL では漏れない
  - 宣言の初期値の中で、宣言している名前が見えるとしていた (`vec4 p = vec4(p, 1.0);` の右の `p` は外側の `p`)
  - 関数の中で構造体の宣言と同時に宣言した変数 (`struct S { … } s;`) を、宣言されていない名前 (CF0310) にしていた
  - 組み込みの宣言し直し (`layout(origin_upper_left) in vec4 gl_FragCoord;`) と、大きさを書かない配列の宣言し直しを、宣言の重複 (CF0314) にしていた
  - ジオメトリシェーダーの入力と出力の同じ名前のブロック (`in block { … } In[]; out block { … } Out;`) を、宣言の重複 (CF0314) と存在しないメンバー (CF0312) にしていた
  - 実引数の数が決まらない組み込み (`abortEXT`、`coopMatPerElementNV` など) に、引数の数の誤り (CF0402) を報告していた
  - `spirv_instruction` を付けた関数の宣言に、定義が無い (CF0311) と言っていた
  - 64 ビットの整数のリテラル (`1ul`) に、32 ビットに収まらない (CF0511) と言っていた
- CF0101 の文が、GLSL のファイルでも「HLSL を解析できませんでした」と言っていた
- `#if` / `#elif` の式の `__LINE__` / `__FILE__` を展開せず、0 として読んでいた
- GLSL: `gl_HitTEXT` / `gl_HitTNV` を、intersection と miss のシェーダーでも使えるとしていた。glslang は any-hit と closest-hit のシェーダーにだけ宣言する

## [0.3.2] - 2026-11-02

Unity のプロジェクトを、`Library` と Unity Editor の無いマシン (GitHub のホストランナーなど) でも解析できるようにした (`--unity-generate`)。
Unity 6.3.26f1 以降の URP の標準のシェーダーに出ていた誤ったエラーと、マクロの `##` の不具合を修正した。
GLSL を glslang と同じに検査する作業は 0.3.3 に移した。

### 追加

- `--unity-generate <フォルダー>`: 解析に使用するファイルとライセンス表示を書き出す
  - Unity のプロジェクトの `Library/PackageCache` と Unity Editor から、解析に使用するファイルとライセンスの表示を書き出す。
  - 設定ファイルの `unity: generated` に出力先のフォルダーを指定すると、`Library` や Unity Editor がないマシン (GitHub のホストランナーなど) でも、パッケージのヘッダーを取り込むシェーダーを解析できる。
  - 書き出す前に、パッケージとライセンスの一覧を表示して確認する (`[y/n]`)。入力を待てない環境 (CI など) では `--yes` が必要
  - プロジェクトと同じバージョンの Unity Editor からファイルをコピーする。見つからない場合は処理を中止する (`--unity-editor` で指定できる)
  - 書き出した後に Unity のバージョン・`packages-lock.json`・`Library/PackageCache` のパッケージが変わったら、解析開始時に通知する (CLI は標準エラー、VS Code 拡張は通知)
  - `--env` に、書き出したファイルを使用しているか表示する

### 修正

- オブジェクト形式のマクロ (`#define NAME value ## 1`) の本体の `##` を連結していなかった。C の規則どおり連結する
- `##` の右の実引数が数字で始まる字句 (`1D` など) のとき、数字だけを連結していた (`image ## 1D` が `image1 D` になっていた)。
  C の規則どおり、空白を挟まずに続く名前と数字まで 1 つの字句として連結する
- Unity: キーワードを添えた `#pragma target` (URP の `DOTS.hlsl` の `#pragma target 4.5 DOTS_INSTANCING_ON`) のキーワードの構成を、
  既定の `#pragma target` のシェーダーモデルで読むことがあった。Unity 6.6 の URP の Lit・SimpleLit・ComplexLit・BakedLit・Unlit・Particles などに、
  `UnityInstancing.hlsl` の `#error` (シェーダーモデル 4.5 以上が必要) に到達したと判定し (UN0103)、計 23 件の誤ったエラーを報告していた。
  そのキーワードの両方の分岐を 1 本の木に並べると、分岐の中の `#if SHADER_TARGET < 45` を既定の値で読んでいた。
  こうしたキーワードは並べずに、そのキーワードを有効にした構成を、そのシェーダーモデルで展開する
- `--help` の見出しが「Unity ShaderLab / HLSL 静的解析ツール」のままで、フォルダーを渡したときに探すファイルの説明が Unity のものだけだった。
  今の対象 (Unity・汎用の HLSL・Unreal Engine・GLSL など) に合わせた

## [0.3.1] - 2026-10-29

GLSL のファイルの宣言・型・呼び出しを検査し、VS Code 拡張の説明・定義へ移動・補完・引数の案内を GLSL でも使えるようにした (0.3.0 で予告したもの)。
そのために、C 系の言語に共通のルールの ID を `CF` で振り直した。
Unreal Engine 5.5 のエンジンを解析したときに残っていた誤報告 (0.3.0 の既知の問題) を修正した。

**破壊的変更を含む** (下の「変更」)。ルールの ID を抑制コメント・設定ファイル・ベースラインに書いていれば書き換える。
対応表と置き換えのスクリプトは [0.3.0 から 0.3.1 へ移行する](docs/guide/migration-0.3.1.md) にある。

### 追加

- GLSL のファイルの宣言・型・呼び出しを、C 系の言語に共通のルール (CF) で検査する (宣言されていない名前、型の変換、引数の数、コンストラクタ、存在しないメンバー、値を返さない経路など)。
  HLSL 固有のルール (HL) は適用しない
  - 型は GLSL の決まりで判断する。暗黙の変換は `#version` で変わり (ES と 1.10 には無い)、成分の数の違う値は変換しない。行列を含む `*` は行列の積
  - 組み込み関数と変数は、glslang 16.6.0 を元に作った一覧を参照し、ファイルのステージと `#version` で使えるものとして判定する (頂点シェーダーの `gl_FragCoord` は宣言されていない名前になる)
  - インターフェースブロック (`uniform UBO { … } ubo;` と、インスタンスの名前の無いもの)、`layout(buffer_reference)` のブロック、型の側に書いた配列 (`float[3] a`) を読む
  - `#version` を読み、glslang と同じマクロ (`__VERSION__`、`GL_ES`、`GL_core_profile` など) を定義する。
    これまでは定義していなかったため、`#if __VERSION__ >= 300` などで分かれる分岐の片方を解析できていなかった
  - 設定ファイルの `symbols:` を構成の軸にする (HLSL と同じ書き方)。`#ifdef` の両方の分岐の構文を読む
  - 取り込まれる断片 (`.glsl`) を単体で解析するときは、取り込む側の宣言が分からない。そのため、宣言が無いことを根拠にする検査を見送り、その旨を CF0101 (情報) で報告する
  - Vulkan (SaschaWillems・Vulkan-Samples) と GLSL ES (ARM OpenGL ES SDK) のシェーダー、約 790 ファイルで誤りと警告が出ないことを確認した
- VS Code 拡張の説明 (ホバー表示)、定義への移動、補完、引数の案内が、GLSL のファイルでも使える (0.3.0 で予告したもの)。
  型と組み込みは GLSL のもので答える。組み込み関数の説明と引数の案内には、glslang の表の多重定義を、書いた実引数の型に合うものから並べる。
  補完候補には、ファイルのステージとバージョンで使える組み込み関数と変数 (`gl_FragCoord` など) を表示し、HLSL の型や関数は含めない。`#` の後には `#version` / `#extension` も表示する
- `--inspect` を GLSL のファイルにも使える (構成ごとの展開と構文木を見られる)
- 補完候補に、構造体の宣言と同時に宣言した変数 (`struct Light { … } light;`、GLSL の `uniform UBO { … } ubo;`) を追加
- 設定ファイルの `rules:` に存在しないルール ID を書くと、その行に TOOL0003 (警告) を表示する
- 自作ルール向け: `StructDeclarationSyntax.Modifiers` (キーワードの前の修飾子。GLSL のインスタンスの名前を持つインターフェースブロックを構造体の宣言として表すときに使う)

### 変更

- **破壊的変更:** C 系の言語に共通のルール 33 個の ID を、新しい接頭辞 `CF` で振り直した (`HL0310` → `CF0310`、`HL0340` → `CF0401` など)。
  GLSL などにも同じ検査を適用するためである。HLSL にしか無いルール (HL0003、HL0210 など 10 個) は変わらない。
  0.3.0 の ID は使えないので、抑制コメント・設定ファイル・ベースラインを書き換える。
  対応表と置き換えのスクリプトは [0.3.0 から 0.3.1 へ移行する](docs/guide/migration-0.3.1.md) にある
- 自作ルール向け: `VariableDeclaratorSyntax` と `ParameterSyntax` の `IsArray` / `ArrayDimensions` / `TryGetArrayLength` は、型の側に書いた配列 (GLSL の `float[3] a`) も含む。
  `ArrayRankTokens` は今までどおり名前の後ろに書いたものだけを持つ。HLSL の木では何も変わらない

### 修正

- CF0311 (関数の定義が無い) を、エントリポイントから届かない関数内の呼び出しにも報告していた。
  コンパイラは使われない関数を捨てるので、DXC でも FXC でもエラーにならない (どちらも、エントリポイントから届く呼び出しだけをエラーにする)。
  UE 5.5 の `Substrate/SubstrateSubsurface.ush` の 2 件 (0.3.0 の既知の問題) がこれだった。パーミュテーションの値ごとの構成でも同じに扱う。
  エントリポイントが分からない単位では今までどおり報告する
- 呼び出しの検査 (CF0401 / CF0402 / CF0403 / CF0405) の報告の条件が、最初に見つけた木 (Pass や値ごとの構成) の分だけになっていた。
  実引数の型が値ごとに変わるとき、合わない構成のうち 1 つの値の分しか書かなかった。木をまたいで条件の和をとって 1 件にする。
  照合した宣言との食い違いの種類が異なる場合は、別々に報告する
- `--inspect` が、取り込む側で定義したマクロを、取り込んだファイル内のマクロ実引数に書かれた宣言で異常終了していた
  (Unreal Engine の `LargeWorldCoordinates.ush` の `#define FBoolType bool` と、`LWCOperations.ush` の `LWC_COMPARE_OP(…, FBoolType)`。
  エンジンのマテリアルのシェーダーの多くがこれを取り込む)。こうしたトークンの指摘の位置は、マクロの呼び出し位置にする
- Unreal Engine: `--unreal-generate` が、エンジンがどのシェーダーにも定義するマクロ (`GlobalBeginCompileShader`) のうち、
  `SHADING_PATH_DEFERRED`・`FORWARD_SHADING_FORCES_SKYLIGHT_CUBEMAPS_BLENDING`・`USES_BASE_PASS_VELOCITY` などを定義していなかった。
  `COMPILER_DXC` は 0 にしていた (PC の Direct3D 12 では 1)。`BasePassPixelShader.usf` など 5 つのファイルで、
  `#error` に到達するために構成を捨てていた (CF0104)。次を修正した
  - エンジンの C++ の `enum EShadingPath` と `namespace ERHIFeatureLevel { enum Type … }` を読み、`GetShadingPath` と `GetMaxSupportedFeatureLevel` の答えと比較できるようにする
  - シェーダーの登録の無いファイル (`RenderUtils.cpp`) の、プラットフォームを問う関数も読む。
    プラットフォームごとの ini の値 (`FShaderPlatformCachedIniValue`) を、コンソール変数として読む
- Unreal Engine: `--unreal-generate` が `ShouldCompilePermutation` の、条件の決まらない分岐の中の `return` を無視していた。
  `if (MaterialDomain == MD_PostProcess) { return …; } return false;` を必ず false と読み、ポストプロセスのマテリアルのシェーダー
  (`FPostProcessMaterialPS` / `VS`) をコンパイルされないものとして扱い、解析していなかった。
  逆に、どの道も false を返すクラス (`FTrivialMaterialCHS`) は、コンパイルされないものとして扱う
- Unreal Engine: `--unreal-generate` が、名前空間に書いた `ModifyCompilationEnvironment`
  (`DecalRendering::ModifyCompilationEnvironment`) を追っていなかった。デカールのクラスに `IS_DECAL` を定義せず、
  `DeferredDecal.usf` の `FDeferredDecalAmbientOcclusionPS` / `FDeferredDecalMobilePS` の `MainPS` が見つからないと報告していた (0.3.0 の既知の問題)
- Unreal Engine: マテリアルのシェーダーで、どの `MATERIALBLENDING_*` も定義していなかった。エンジンはマテリアルのブレンドモードから必ず 1 つを定義する。
  既定のマテリアルと同じ不透明 (`MATERIALBLENDING_SOLID=1`) にする。`MobileBasePassPixelShader.usf` の `FrameBufferBlendOp` に
  値を返さない経路があると報告し (0.3.0 の既知の問題)、`PathTracingMaterialHitShader.usf` の `#error Unknown material blending mode` に到達していた

### 既知の問題

- GLSL に固有の検査 (`#version` の無いファイル、その `#version` や拡張で使えない関数・型、`layout(location / binding)` の重複、そのステージで使えない組み込み) は、まだ行わない。0.3.3 で対応予定
- GLSL の 16 ビットの整数のリテラルの接尾辞 (`GL_EXT_shader_explicit_arithmetic_types` の `3s` / `3us`) を読めず、構文の誤り (CF0001) と報告する。0.3.3 で修正予定

## [0.3.0] - 2026-10-25

エンジンとプロジェクトの C++ から読み取ったシェーダー登録、パーミュテーション、プロジェクト設定を使って、Unreal Engine のシェーダーを検査できるようにした。
`--unreal-generate` がマテリアルの `Material.ush` / `VertexFactory.ush` の代わりも作るので、マテリアルのシェーダーも宣言を検査する。
`#error` に到達する構成を伝える HL0009 / UN0103 と、自作ルール向けに構成を扱う API を追加した。
GLSL のファイルの構文の誤りを指摘する (宣言・型の検査は 0.3.1 で対応する)。

**破壊的変更を含む** (下の「変更」)。自作ルールや独自環境を使う場合は、構文木や環境の型名と名前空間を書き換える。
ツールとして使うだけなら書き換えは必要ない。手順は [0.2.1 から 0.3.0 へ移行する](docs/guide/migration-0.3.0.md) にある。

### 追加

- `#error` に到達する構成を伝える HL0009 (情報) と、Unity のキーワードの構成で `#error` に到達することを伝える UN0103 (エラー) を追加した。
  Unity は宣言したキーワードの構成をすべてコンパイルするため、`#error` に到達する構成があるとシェーダーを使えない (Unity 6.6 では、`multi_compile` の場合にシェーダー全体がピンクになった)。
  公開 API に `ShaderCompilation.ErrorConfigurations` / `GetErrorConfigurationCondition`、`ErrorConfiguration`、
  `PreprocessResult.ConditionalErrorDirectives`、`IShaderEnvironment.PrepareVariant` を追加した
- 設定ファイルの `rules:` で、キーを `/` で囲むとルール ID の正規表現として重要度を指定できる (`/SL.*/: error`)。
  ID の全体と一致したものだけに効き、ID をそのまま書いた設定が優先する。公開 API に `RuleSeverityPattern` と
  `AnalyzerOptions` の引数 `severityPatterns`、`ShaderlynConfiguration.RuleSeverityPatterns` を追加した
- CLI も、解析するファイルごとに一番近い設定ファイルを使う (VS Code 拡張と同じ)。フォルダーごとに置いた設定ファイルは、その配下のファイルにだけ適用される。
  HLSL 以外の言語のファイルは、`environment` に関わらず拡張子の環境で解析する (Unity のプロジェクトにある `.wgsl` は WGSL として読む)。
  `--config` を指定すれば、今までどおりすべてのファイルにその設定ファイルを使う
- GLSL の環境 `glsl` を追加した。`.vert` / `.frag` / `.comp` などと `.glsl` を、設定ファイルが無くても GLSL として解析し、
  構文の誤り (HL0001)・プリプロセッサ指令の誤り・解決できない `#include` (HL0321) を指摘する。VS Code 拡張でも同じく指摘する。
  宣言・型・呼び出しの検査と、VS Code 拡張の説明・定義へ移動・補完は 0.3.1 で対応する予定
  ([GLSL](docs/guide/environments/glsl.md))
- 環境 `godot` / `slang` / `wgsl` を追加した (開発中)。拡張子でファイルを集めるが、まだ何も指摘しない
- 自作ルール向けに、構成を扱う API を追加した ([API リファレンス](docs/custom-rules/api-reference.md))
  - `ShaderNodeAnalysisContext.ReportWhen`: 構成の条件が付く報告。ノードの条件と木の構成を掛け、ありえない構成と `#error` に到達する構成を除き、
    同じ位置の報告は Pass と構成をまたいで条件の和をとって 1 件にする。メッセージの `{0}` に「構成：○○ のとき、」が入る。
    `ShaderRuleAnalyzer` を使わないアナライザ向けに、同じことをする `ConditionalReports` も追加した
  - `RegisterNodeAction` の `NodeActionOptions`: エントリポイントから届く関数の中だけ (`ReachableFromEntryPoints`)、
    ある構成で存在しうるノードだけ (`When`。`SymbolCondition` か `"defined(_A) && QUALITY >= 2"` のような `#if` の書き方の文字列) で呼ぶ
  - `ShaderCompilation.EnumerateCallees`: 呼ばれる関数を、深さとそこへ至る構成を付けてたどる
  - `ShaderCompilation.TryGetIdentifierUndeclaredCondition`: 識別子が指すグローバル変数が宣言されていない構成を求める (HL0315 と同じ判断)
  - `ExpressionTypeBinder.GetTypesByConfiguration`: 式の型を構成ごとに求める
  - `ShaderCompilation.IsRepeatedDeclaration` と、繰り返しも返す `EnumerateRuleDeclarations(bool)` / `EnumerateRuleNodes(bool)` (下の「変更」)
  - 実例集の「コンパイル条件分岐（シンボル）に応じた関数制限」をこの API で書き直した。`#ifdef` の外の呼び出しも、その構成で実行されるので報告する
- AI のコーディングエージェントに自作ルールを書いてもらうための Skill (`skills/shaderlyn-custom-rule/SKILL.md`) を追加した。
  組み込みルールで対応できるかを先に確認し、ソースを文字列検索せず、構文木とセマンティックモデルで判定するよう案内する
- Unreal Engine: `--unreal-generate` が、エンジンとプロジェクトの C++ から次の情報を読み取り、ファイルに出力する。
  解析は、設定の `units:` に書いていない `.usf` を、登録されたエントリポイントとステージごとに解析する
  ([Unreal Engine の環境](docs/guide/environments/unreal.md#c-から生成されるファイルを作る))
  - **シェーダーの登録** (`IMPLEMENT_GLOBAL_SHADER` など)。登録を包んだ独自のマクロ (`IMPLEMENT_SHADOW_PROJECTION_PIXEL_SHADER(…)` など) も展開し、
    `typedef` / `using` の別名で登録したクラスは、テンプレートの引数を書いたクラスとして読む
    (UE 5.5 のエンジンで、読めなかった登録が 253 個から 96 個になった)。読み取れなかった登録のマクロは、名前と件数を通知する
  - **シェーダークラスが定義するマクロ** (`ModifyCompilationEnvironment` の `SetDefine` / `SetDefineIfUnset`)。コンパイル単位には、ステージのマクロ (`PIXELSHADER=1` など)、
    クラスで値が 1 つに決まるマクロ (Lumen の `LUMEN_HARDWARE_INLINE_RAYTRACING` など)、
    シェーダープラットフォームのマクロ (PC の Direct3D 12 の `SM6_PROFILE` など。`DataDrivenPlatformInfo.ini` から決まるものを含む) を定義する。
    C++ とシェーダーが共有するヘッダ (`Engine/Shaders/Shared`) の整数の `#define` も使う (`NANITE_RASTER_BIN_INIT` など)
  - **パーミュテーション。** 設定 `unreal: permutations: true` で構成の軸にする (既定は `false`)。値の組ごとに
    `ShouldCompilePermutation` / `RemapPermutation` / `ModifyCompilationEnvironment` を読み、コンパイルされない組を除き、
    組で値の変わる定義とフラグ (`CFLAG_AllowRealTypes` など) と、同時には現れない値の組を書き出す。
    `CFLAG_AllowRealTypes` が付く構成では、16 ビット型を有効にして解析する
  - **プロジェクトの設定 (コンソール変数)。** C++ の既定値 (`TAutoConsoleVariable` の宣言) は、エンジンとプロジェクトの ini (`DefaultEngine.ini` など) で上書きされる。
    `GlobalBeginCompileShader` を実行して、エンジンがどのシェーダーにも定義するマクロ (`SUBSTRATE_ENABLED`、`USE_HAIR_TRIANGLE_STRIP` など) を求め、単位に定義する。
    必要なマクロを定義していなかったため、`Substrate.ush` の `#ifndef SUBSTRATE_ENABLED` 内で `SUBSTRATE_ENABLED` が 1 に定義され、`#error` に到達する構成として解析されていた
  - **マテリアルの `Material.ush` と `VertexFactory.ush` の代替ファイル。** マテリアルのシェーダーも宣言を検査する (これまでは UE0002 を報告して検査していなかった)。
    `Material.ush` は、エンジンの `MaterialTemplate.ush` にある差し込み箇所を、マテリアルごとの情報を入れずに埋めたもの。
    `VertexFactory.ush` は、C++ の頂点ファクトリの登録 (`IMPLEMENT_VERTEX_FACTORY_TYPE` など) から作り、`SHADERLYN_VERTEX_FACTORY` の値で選んで取り込む。
    シェーダーのクラスの `ShouldCompilePermutation` を頂点ファクトリごとに実行し、コンパイルされる頂点ファクトリだけを読む。
    頂点ファクトリの `ModifyCompilationEnvironment` が定義するマクロ (`PARTICLE_SPRITE_FACTORY` など) は、
    エンジンのコマンドラインと同じく、どのファイルよりも先に定義する (`ShaderlynVertexFactoryDefines.ush` を単位の先頭で取り込む)。
    `unreal: permutations: true` なら頂点ファクトリを構成の軸にする。そうでなければクラスごとに 1 つを選び、選んだものが違うクラスは別の単位にする
  - C++ の解析方法: プラットフォームを判定する関数 (`IsMobilePlatform`、`FDataDrivenShaderPlatformInfo::GetSupportsPrimitiveShaders`、
    `FSceneInterface::GetShadingPath` など) には PC の Direct3D 12 (SM6) の設定で答える。RHI のヘッダの、設定を返すだけの関数
    (`RHISupportsRenderTargetWriteMask` など) は本体の式を読む。`Substrate::IsSubstrateEnabled()` やクラスの `bool` を返す関数 (`IsSupported`) も実行する。
    列挙のメンバーを 1 つずつマクロにするループ (`SetDefine(XToString(static_cast<EX>(i)), i)`) と、
    頂点ファクトリの型を比較する式 (`Parameters.VertexFactoryType->GetFName() == FName(TEXT("…"))`) を読む。
    評価できないメンバーの呼び出し (関数の中の static な変数の `CVar.Get(…)` など) は、その部分だけを値の分からないものにして式の残りを読む
  - 公開 API に `UnrealShaderClass` の `Varying` / `Exclusions` / `NeverCompiled`、`UnrealConsoleVariables`、`UnrealShaderClasses.ReadGlobalDefines`、
    `UnrealMaterialGenerator`、`UnrealVertexFactories`、`ShaderCompilationUnit.Enable16BitTypes`、`ShaderCompilation.IsPossibleIn`、
    `ShaderlynConfiguration.UnrealPermutations`、`HlslEnvironmentOptions.SelectUnitPrelude` を追加した
- Unreal Engine: 登録したクラスがどれも、どのパーミュテーションでも PC の Direct3D 12 (SM6) ではコンパイルされないファイル
  (モバイルだけ、コンソールだけのシェーダー) は解析せず、そのことを UE0003 で伝える。パーミュテーションを軸にしない設定でも働く。
  公開 API に `ShaderCompilationUnit.NotCompiledReason`、`ShaderCompilation.NotCompiledUnits` を追加した
- Unreal Engine: `--unreal-generate` が、読んだ ini の中身のハッシュと C++ のファイルの一覧・更新日時・大きさを記録する
  (`ShaderlynGenerationStamp.tsv`)。解析を始めるときに比較し、生成した後に ini や C++ が変わっていたら、作り直すよう伝える
  (CLI は標準エラー、VS Code 拡張は通知)。UE 5.5 のエンジンで、確認するのに約 2 秒かかる。
  公開 API に `UnrealGenerationStamp` と `UnrealGenerationStaleness` を追加した

### 変更

- **破壊的変更:** 字句解析・プリプロセッサ・構文木の大部分 (式・文・関数・構造体・変数の節) を、C 系の言語に共通の新しいパッケージ `Shaderlyn.CFamily` へ移した。
  HLSL に限らない型は名前から `Hlsl` を外し (`HlslSyntaxToken` → `ShaderSyntaxToken`、`HlslSyntaxNode` → `ShaderSyntaxNode`、`HlslExpressionSyntax` → `ExpressionSyntax` など)、
  ノードは `Shaderlyn.CFamily.Syntax`、`Shaderlyn.Hlsl.Preprocessing` の型は `Shaderlyn.CFamily.Preprocessing` へ移した。
  HLSL にだけある節 (`ConstantBufferDeclarationSyntax` / `NamespaceDeclarationSyntax`) は `Shaderlyn.Hlsl.Syntax` に残る。
  解析済みのコードは `ShaderSyntaxTree` になり、`HlslSyntaxTree` に残る HLSL の解析メソッドは `HlslSyntaxTree.Parse` のみになった。
  木の HLSL に固有の値 (`CompileTargets` など) は `tree.Hlsl()` から読む。
  `PreprocessorOptions` の HLSL のコンパイラとバージョンの設定 (`Dialects`・`LanguageVersion` など) は `HlslLanguageOptions` へ移し、
  `PreprocessorOptions.Language` に指定して渡す。
  書き換えの手順は [0.2.1 から 0.3.0 へ移行する](docs/guide/migration-0.3.0.md) にある
- **破壊的変更:** 自作ルールの基底クラスの名前から `Hlsl` を外した。`HlslRuleAnalyzer` → `ShaderRuleAnalyzer`、
  `InitializeHlsl` → `InitializeShader`、`HlslAnalysisContext` → `ShaderAnalysisContext`、
  `HlslNodeAnalysisContext<TNode>` → `ShaderNodeAnalysisContext<TNode>`。名前空間と使い方は変わらない
- **破壊的変更:** 環境のインターフェースを、言語に依らない `IShaderEnvironment` と、HLSL を使う環境の `IHlslEnvironment` に分けた。
  `HlslCompilationUnit` → `ShaderCompilationUnit`、`HlslEntryPoint` → `ShaderEntryPoint`。
  `compilation.Environment` と `HostEnvironment` は `IShaderEnvironment` を受け取る。`IHlslEnvironment` の実装は、型の名前の書き換えだけで動く
- **破壊的変更:** 型の分類と形の名前から `Hlsl` を外した (`HlslTypeClass` → `ShaderTypeClass`、`HlslNumericShape` → `ShaderNumericShape`、
  `HlslNumericKind` → `ShaderNumericKind`)。言語の型システム (型と組み込み関数) を尋ねる `compilation.TypeSystem` (`ShaderTypeSystem`) を追加した。
  HLSL の表 (`HlslTypeClassifier` など) はそのまま使える
- **破壊的変更:** マクロを中身を変えて定義し直していることを、HL0002 (プリプロセッサ指令の誤り、エラー) から
  新しい HL0008 (警告) に分けた。DXC も FXC も警告にするだけで、後の定義を使ってコンパイルを続けるため。
  設定で HL0002 の重要度を変えていた場合、定義し直しには HL0008 で指定してください
- プリプロセスと構文解析の警告 (HL0004 / HL0008) があっても、そのブロックの「宣言が無い」ことを根拠にする検査を止めない (HL0005 にならない)。
  止めるのは解析の結果を信用できなくするエラーだけにした
- 構成の条件が付く組み込みのルールの報告 (HL0311 / HL0313 / HL0350 / HL0353 / HL0360 など) を、木 (Pass と構成) をまたいで条件の和をとって 1 件にする。
  報告に含まれる条件は最初の木が表す構成だけで、ほかの木が表す構成は反映されていなかった
- 1 つのファイルを複数の単位 (Pass、カーネル、設定の `units:`、Unreal の登録) で解析するとき、
  前の単位と同じ文脈 (ターゲット、コンパイラと HLSL のバージョン、コンパイル先、有効なシンボル) で、
  同じ位置から同じトークンの並びに展開した宣言は、最初の単位でだけ検査する。構成ごとの木 (バリアント) の宣言も、既定の木と同じものは既定の木でだけ検査する。
  参照する名前の宣言やマクロが違う宣言は、それぞれで検査する。指摘は変わらない。
  UE 5.5 のエンジン (526 ファイル) では、登録単位の解析時間が 386 秒から 266 秒に、パーミュテーションを有効にした場合は 553 秒から 334 秒に短縮された
- URP0002 (定数バッファの中のテクスチャとサンプラ) の既定の重要度を、警告から情報に下げた。
  コンパイラが定数バッファの外へ出力するため、動作も SRP Batcher との互換も変わらない (Unity 2022.3〜6.6 の URP で、各 API について確認した)。
  Unity 2022.3 の DXC で Metal 向けにコンパイルするときだけはエラーになるので、そのコンパイル先があればエラーとして報告する
- DXC の HLSL 2021 で `select` / `and` / `or` を呼んだとき、呼び出しの解決 (`ResolveCall`) が、宣言されていない関数ではなく組み込み関数として扱う。
  使えるかどうかをコンパイラと HLSL のバージョンで判定するようになった (`IsKnownFunction` に木を渡す)。HLSL 2021 より前と FXC では、今までどおり宣言されていない関数である

### 修正

- 値を持つシンボル (設定の `values:`、Unreal のパーミュテーション) の誤検出を修正した
  - 値に名前を付けたマクロとの比較 (`#if QUALITY == QUALITY_LOW`) と、左右を入れ替えた比較 (`#if SIZE_UINT1 == ELEMENT_SIZE`) を値の条件として読む。
    `#elif` の連なりの分岐ごとの定義を「定義し直し」(HL0002) と報告していた
  - 値ごとの構成の木で、ほかの値を持つシンボルを既定の値で読んだことを木の構成に入れず、その木の宣言をほかの値の構成のものとしても見ていた (HL0315)。
    この木の構成 (`ShaderCompilation.GetTreeConfiguration`) を、二重の宣言 (HL0314)、宣言の無い構成 (HL0315)、実引数の型 (HL0340 など) の検査でも使う
  - 値ごとの構成の木で、有効にした値の分岐の `#define` を使わず、定義の無い名前を「宣言されていない」(HL0310) と報告していた
  - 単位ごとに値が違うと (1 から 4 の単位と 1 から 3 の単位)、どの値でもない構成があることになり、`#else` の宣言が無いと報告していた (HL0310)。
    また、同じ名前の別の値 (`QUALITY == 1` と `QUALITY == 2`) を、値を宣言した単位が違うと同時に成り立ちうると見て、
    成り立たない構成を `#error` に到達すると報告していた (HL0009)
  - 値ごとの条件式を 1 つでも列挙できなかった場合は、そのシンボルのほかの値の構成も作る。列挙できなかった `#if`・`#elif` の連なりでは、ほかの値の分岐がどの木にも含まれなかった
  - 関数の本体を値ごとの `#if` で書き分けると (`void MainCS(…)` の後に `#if X == 0 { … } #endif #if X == 1 { … } #endif`)、
    本体を 2 つ並べて構文の誤り (HL0001) にしていた。`{` で始まる分岐は、前のコードが `;` か `{` で終わるか、関数の中で `}` で終わるときだけ並べる
  - 既定の値では読まない `#if` の中で別の値の軸で書き分けた宣言を、二重の宣言 (HL0314) と報告していた。
    また、そうした uniform に代入すると、最初の宣言の型で成分が落ちる (HL0353) と報告していた。同じ木の中で型が 1 つに決まらない uniform は、構成ごとの型で判断する
  - マクロの定義を条件ごとに複製した関数 (`#if` で書き分けた `RADIX` を使う `void F(inout float2 L[2][RADIX])`) を、
    呼び出しの候補として 1 つしか残さず、ほかの構成の呼び出しを「配列の長さが合わない」(HL0344) と報告していた (Unreal の GPUFastFourierTransform.usf)
- `#error` に到達する構成は、宣言の有無を見る検査 (HL0315 など) で考えない (その構成はコンパイルできない)。
  どの構成でも到達するもの (解析のマクロの状態が実際と違うためのことが多い) では、検査を止めない。
  `#if defined(_A)` / `#error` / `#else` の中でだけ宣言した名前を、`_A` の構成で宣言が無いと報告していた。
  解析した構成で `#error` に到達する関数を、値を返さない経路がある (HL0360) と報告していた
  (`#if METHOD == 1 return …; #elif METHOD == 2 return …; #else #error … #endif`)
- HL0311 / HL0313 が、木が表す構成を掛けず、`#error` に到達する構成も除かずに「その構成に無い」と報告していた。
  HL0360 は、構成ごとの木で見つけた「値を返さない経路」を、条件を付けずに (どの構成でもあるように) 報告していた
- HL0313: ある木で条件の付かない構造体のメンバーを、後から読んだ木の条件で上書きしていた
  (UE 5.5 の `LocalVertexFactory.ush` の `FVertexFactoryInput.Position` を、1 つの頂点ファクトリでは無いと報告していた)
- 条件の中で `#if` などの無いヘッダを取り込むと、同じ条件の中のヘッダより後ろのコードが条件を持たず、
  ヘッダの構造体のメンバーを「その条件でないときは無い」(HL0313) と報告していた
- 取り込みの展開結果を使い回したヘッダの宣言を、既定の木と構成ごとの木で別の宣言と見て、片方の構成にしか無いと報告することがあった (HL0313)
- 構成を 1 つに固定した解析 (VS Code 拡張の「選んだ構成で表示」) で、必ずどれかが有効な組 (`multi_compile MODE_A MODE_B`) を使うシェーダーの
  宣言の無い名前 (HL0310 など) を報告していなかった。固定したシンボルを、木の構成で無効として扱っていた
- 先頭がマクロの宣言 (Unity の CGPROGRAM の `fixed4 col = UNITY_ACCESS_INSTANCED_PROP(Props, _Color);`) で、
  構成によって初期化子が変わると、構成をまたいだ検査をしていない (HL0007) と伝え、
  `INSTANCING_ON` のとき変数の宣言が無い (HL0315) と誤って報告していた
- 条件で中身が変わるマクロを使う文を複製するかを、常に FXC として判定していた。DXC の HLSL 2021 の構文 (ビットフィールドなど) を含む文は、
  複製できずに構成ごとの展開で扱っていた (HL0007 になることがあった)
- 構成によって関数の外の変数にも仮引数にもなる名前を、仮引数として使った箇所で「宣言されていない」(HL0310) と報告していた
- ヘッダの `#ifndef X` の中の `#define X` (既定の値を与える書き方) を、ファイルが構成ごとに `X` を定義していると「定義し直し」(HL0002) と報告していた
- `#if` の条件を読めない連なり (`#if CONFIG_DOF_ALPHA` / `#elif DIM_RGB`) の分岐ごとの定義を「定義し直し」(HL0002) と報告していた
- 構文の読み違いを修正した
  - `globallycoherent` を付けた型への型変換 (`(globallycoherent RWByteAddressBuffer)x`) と、仮引数の型の前の `struct` (`F(struct P p)`) を構文の誤り (HL0001) にしていた
  - HLSL 2021 の template の呼び出しで、型でない引数に式を書いた形 (`Setup< SAMPLES, !TWO_SIDED >(x)`) を構文の誤り (HL0001) にしていた
  - 型でない引数の式を書いた型の静的メンバー (`TLayout<T, X * Y>::RowSize`) を読めず、構文の誤りにしていた
  - 組み込みの型の値の作成 `vector<T, N>(x)` / `matrix<T, R, C>(…)` を比較の連なりとして読み、構文の誤りや引数の数の誤り (HL0341) にしていた
  - プラグマ演算子 `_Pragma("…")` をコードに残し、構文の誤り (HL0001) にしていた。`#pragma` と同じくコードに残さない
    (Unreal Engine の `SHADER_PUSH_WARNINGS_STATE`)
  - `#error` / `#warning` の文の中のアポストロフィ (`doesn't`) を、閉じていない文字のリテラル (HL0001) と報告していた
  - `##` で数字に続けて書いた名前を連結した形 (`Name##1x`) を、`Name1` と `x` に分けていた (C では `1x` が 1 つのトークン)
  - `__LINE__` と `__FILE__` を展開せず、宣言されていない名前 (HL0310) にしていた
- DXR 1.1 の `RayQuery` の状態の定数 (`COMMITTED_TRIANGLE_HIT` など) を「宣言されていない」(HL0310) と報告していた
- Unity: 2023.2 以降で、`#include` で取り込んだファイルの `#pragma` (`multi_compile`、`vertex` など) を使っていた。
  Unity は `#include_with_pragmas` の連なりで取り込んだファイルの `#pragma` だけを使う
  (`#include` の先の `#pragma` は「unknown pragma ignored」になる。2022.3 / 2023.2〜6.6 で確認した)。
  Unity 2022.3 では、どのファイルから取り込んだ `#pragma` も使う。Unity のバージョンが不明な場合も、従来どおり同じ扱いにする。
  プリプロセッサの設定 `PragmaIncludeDirectives` を追加し、使わない `#pragma` は `PreprocessResult.IgnoredPragmas` に格納する
- Unity: キーワードを付けた `#pragma target 4.5 DOTS_INSTANCING_ON` を、そのキーワードの構成の `SHADER_TARGET` に使う。
  URP の DOTS_INSTANCING_ON の構成を `SHADER_TARGET` 3.5 で読み、`UnityInstancing.hlsl` の `#error` に到達していた
- Unreal Engine: すべての uniform buffer を取り込んでいたので、シェーダーが自分で宣言した同じ名前 (uniform buffer のリソースを平らにした名前) と重なり、
  二重の宣言 (HL0314) と報告していた (HairStrandsTangent.usf の `HairStrandsVF_CullingIndexBuffer`)。
  エンジンと同じく、単位のファイルから取り込みをすべてたどり、本文に `名前.` か `名前 .` を書いた uniform buffer だけを取り込む。
  取り込みの展開結果を、取り込む uniform buffer の違う単位どうしでは使い回せないので、UE 5.5 のエンジンで解析が 1 割ほど長くなる
- Unreal Engine: プラットフォームの設定 (`DataDrivenPlatformInfo.ini`) に書いていない項目を、エンジンの既定値ではなく常に 0 にしていた。
  既定が有効な `bSupportsVertexShaderSRVs` / `bSupportsClipDistance` から作る `PLATFORM_SUPPORTS_VERTEX_SHADER_SRVS` /
  `PLATFORM_SUPPORTS_CLIP_DISTANCE` が PC で 0 になり、`InstanceCullingOcclusionQuery.usf` などを `#error` に到達する構成で読んでいた
- Unreal Engine: `--unreal-generate` が、ポインタで宣言した局所変数 (`static IConsoleVariable* CVar = …;`) を宣言として読まず、
  前のブロックで同じ名前で宣言した別のコンソール変数の値を使っていた。`GlobalBeginCompileShader` が定義する `PROJECT_SUPPORTS_LUMEN` などを、
  別のコンソール変数の値 (0) で決めていた
- Unreal Engine: 最初のエントリ関数とステージが同じで、登録の文字列が違う単位 (`closesthit=A` と `closesthit=A intersection=B`) を、
  クラスの名前で見分けていなかった。同じ単位の構成として比較し、別の頂点ファクトリの宣言と重なると報告していた (HL0314)

### 既知の問題

- GLSL は構文の誤りだけを指摘する。宣言・型・呼び出しの検査は 0.3.1 で対応予定

次の誤報告は 0.3.1 で修正予定。UE 5.5 のエンジンを生成ファイルありで解析したときに残るものである。
マテリアルの設定 (ブレンドの方式・ドメイン・デカールの設定) と Substrate の構成を C++ から決められないことによる。

- `DeferredDecal.usf`: `FDeferredDecalAmbientOcclusionPS` / `FDeferredDecalMobilePS` の `MainPS` が見つからない (HL0301)
- `MobileBasePassPixelShader.usf`: `FrameBufferBlendOp` に値を返さない経路がある (HL0360)。どの `MATERIALBLENDING_*` も定義していない構成を読んでいる
- `Substrate/SubstrateSubsurface.ush`: `PackColorLinearToGamma2AlphaLinear` / `UnpackColorGamma2ToLinearAlphaLinear` の定義が無い (HL0311)
- `VolumetricFogVoxelization.usf` (`unreal: permutations: true` のときだけ): 一部の頂点ファクトリで `FVertexFactoryInput.VertexId` が無い (HL0313)。
  実際には、ボリュームのマテリアルとその頂点ファクトリの組み合わせはコンパイルされない
  (0.3.1 で調べ直したところ、誤報告ではなかった。ボリュームのマテリアルに Geometry Cache などの使用のフラグが立つと、エンジンはこの組み合わせをコンパイルし、失敗する)

## [0.2.1] - 2026-10-16

Unreal Engine のシェーダーを、エンジンとプロジェクトの C++ から作った宣言で検査できるようにした (`--unreal-generate`)。
Unity では、共通コード片 (`HLSLINCLUDE`)・ヘッダの中の `#include`・ファイルの先頭の見えない文字・cbuffer の中のエントリポイントの扱いを、Unity 6.6 で確認した振る舞いに合わせた。
ヘッダの中の指摘には、どのシェーダーのどの Pass から取り込んだかを添える。

**パッチバージョンだが、破壊的変更を含む** (ルール ID の付け替え。下の「変更」)。前の ID は使えないので、抑制コメント・設定ファイル・ベースラインを書き換える。
手順は [0.2.0 から 0.2.1 へ移行する](docs/guide/migration-0.2.1.md) にある。

### 追加

- 共通のヘッダの中の指摘に、どのシェーダーのどの Pass から、どの `#include` をたどって取り込んだかを添える
  (`取り込み元: A.shader(11:22) Pass "Forward" → Common.hlsl(1:10)`)。同じ指摘が複数のシェーダーで報告された場合は 1 件にまとめて経路を並べる。
  `--include-trace first|all|none` (設定ファイルは `report: include-trace`) で表示する範囲を選ぶ。既定では最初の経路と、残りの経路数を表示する。
  `json` では `includedFrom`、`sarif` では `relatedLocations` に記録し、VS Code では関連箇所としてシェーダーの `#include` 行へ移動できる。
  キャッシュ形式が変わるため、0.2.0 のキャッシュは使わずに解析し直す
- Unreal Engine: `--unreal-generate <フォルダー>` で、エンジンとプロジェクトの C++ から、ビルドのときに生成される取り込み
  (uniform buffer の宣言 `/Engine/Generated/UniformBuffers/…`・`GeneratedUniformBuffers.ush`・`GeneratedInstancedStereo.ush`) を書き出す。
  設定ファイルの `unreal: generated` にそのフォルダーを書くと、`/Engine/Generated` に割り当てて解析する。
  C++ がシェーダーに定義するマクロ (`SetDefine`、`SET_SHADER_DEFINE`、パーミュテーションの次元) の名前も書き出し、HL0310 にしない。
  UE 5.5 のエンジンのシェーダーでは、宣言の検査を行えるシェーダーが 522 個中 8 個から 460 個に増える
  ([C++ から生成されるファイルを作る](docs/guide/environments/unreal.md#c-から生成されるファイルを作る))
- Unreal Engine: エディタがプロジェクトの `Intermediate/ShaderAutogen/<プラットフォーム>` に書き出す
  `/Engine/Generated/ShaderAutogen/AutogenShaderHeaders.ush` を読む
- `sizeof` を組み込みの名前として扱う (HL0310 にしない)
- Unreal Engine の環境だけのルール [UE0001](docs/rules/UE0001.md) (エンジンが生成するファイルが無いので宣言の検査を見送った。`--unreal-generate` を案内する) と
  [UE0002](docs/rules/UE0002.md) (マテリアルごとに生成される `Material.ush` / `VertexFactory.ush` の中身が分からないので見送った)。
  UE0002 は利用者には修正できないので、要らなければ `rules:` で `UE0002: none` にできる
- [HL0303](docs/rules/HL0303.md) (警告) / [HL0304](docs/rules/HL0304.md) (エラー): cbuffer の中の関数をエントリポイントにしている。
  cbuffer の中に `#include` を書き、取り込んだファイルに関数があるとこうなる。FXC はコンパイルでき、DXC はエントリポイントを見つけられない
  (Unity の DXC は「Lost connection with shader compiler process」で落ちる)。FXC でだけコンパイルされるなら HL0303、DXC でコンパイルされるなら HL0304
- [UN0002](docs/rules/UN0002.md) (警告): `.shader` の先頭に BOM が重なっている。Unity は読めるので、構文エラー (SL0001) ではなくこの警告で伝える

### 変更

- **破壊的変更:** ルールの ID を、接頭辞の意味 (`HL` は C 系に共通、`SL` は ShaderLab、`UN` は Unity に固有) に合わせて付け替える
  ([ルール一覧](docs/rules/README.md))。書き換えの手順は [0.2.0 から 0.2.1 へ移行する](docs/guide/migration-0.2.1.md) にある。
  - どの環境でも報告する解析状況の通知: SL0002 / SL0003 / SL0004 → HL0005 / HL0006 / HL0007
  - Unity に固有の振る舞い (接頭辞 UN、上 2 桁で分類): ファイルの読み込み UN00xx (SL1056 → UN0001)、
    プリプロセッサと取り込み UN01xx (SL1055 → UN0101)、コンパイラの選び方 UN02xx (SL1050 → UN0201、SL1051 → UN0202、
    SL1053 → UN0203、SL1054 → UN0204、SL1052 → UN0205)、ステージ UN03xx (HL0302 → UN0301)。0.2.1 で追加した UN0002 / UN0102 も同じ分類に置く
  - 前の ID は使えない。抑制コメント・設定ファイルの `rules:`・ベースライン (`--write-baseline` で作り直せる)、
    ID で絞り込んでいる CI の設定やスクリプトは、今の ID に書き換える
- Unreal Engine: 言語のバージョンを、エンジンの設定 (`DataDrivenPlatformInfo.ini` の `EnablesHLSL2021ByDefault`) に合わせてシェーダーごとに決める。
  UE 5.5 の PC は、グローバルシェーダーを HLSL 2021、マテリアルのシェーダー (`Material.ush` を取り込むもの) を 2018 で読む。
  2018 で読むシェーダーでも template などの 2021 の宣言は誤りにしない (C++ が個別に 2021 にすることがある)。
  `hlsl: version` を書けば、今までどおりすべてそのバージョンで読む。エンジンのシェーダーの HL0003 (template) 110 件が無くなる
- Unreal Engine: マテリアルのシェーダーに、エンジンと同じく `IS_MATERIAL_SHADER=1` を定義する
- Unreal Engine: 欠けているのがエンジンが生成するファイルだけのとき、SL0002 (0.2.1 からは HL0005) ではなく UE0001 / UE0002 で伝える。
  抑制コメントやベースラインに SL0002 を書いていた場合は、UE0001 / UE0002 に書き換える

### 修正

- Unity: 共通コード片 (`HLSLINCLUDE` / `CGINCLUDE`) の扱いを Unity 6.6 に合わせる。Unity はファイルの中の同じ種類の共通コード片をすべて
  ファイルの順につなぎ、どのコードブロックの前にも置く (Pass より後に書いたものも、別の SubShader や Pass の中のものも)。
  以前は、囲むブロックのものだけを書いた位置のまま並べていた。Pass より後の共通コード片のマクロが効かず「宣言されていない」(HL0310) と誤って報告し、
  別の SubShader の共通コード片の関数も見なかった。逆に `CGINCLUDE` を `HLSLPROGRAM` に含めていた (Unity では含めない) ので、その誤りを見逃していた
- Unity: ほかのヘッダを引けていて、Unity 同梱のヘッダ (`UnityCG.cginc` など) だけを引けないとき、HL0321 に修正方法が無かった。
  Editor が見つからなければ `--unity-editor` の指定を案内する
- Unity 6.3.26f1 以降 (6.4 / 6.5 / 6.6 も) の Editor は、同梱のヘッダ (`UnityCG.cginc` など) を `Data/Resources/CGIncludes` に置いている。
  `Data/CGIncludes` しか見ていなかったので、CGPROGRAM のシェーダーが TOOL0004 になり、Editor の推定もできなかった
- `.shader` の先頭のノーブレークスペース (U+00A0) を空白として読んでいた。Unity は構文エラーにするので、SL0001 で報告する
- cbuffer の中の関数をエントリポイントにしていると、関数が見つからない (HL0301) と報告していた
- `--cache` に書き込めないパスを指定すると、解析終了後に、書き込めない理由 (`UnauthorizedAccess_IODenied_Path` など) を表示していた。
  解析の前に、権限が無い・フォルダーを指している・ドライブが無いなどの理由を伝える。置き換えに失敗した一時ファイル (`.tmp`) を消し、
  `NUL` などのデバイス名も書けないと伝える。ファイル・設定ファイル・ベースラインを読めないときの理由も同じように伝える
- 同じヘッダを複数の Pass が取り込み、キーワードを宣言する Pass と宣言しない Pass が混ざっていると、
  宣言しない Pass でも、ヘッダの `#if` の分岐にそのキーワードの条件を付けていた。
  「構成：A のとき 'a' は宣言されていません」(HL0310) や「値を返さない経路が存在します」(HL0360) を誤って報告していた
- Unity: ヘッダの中の `#include "..."` を、そのヘッダから引けなければ、解析しているシェーダーからの相対で再検索する (Unity 6.6 と同じ)。
  シェーダーからの相対で書いた取り込みを、解決できない (HL0321) と誤って報告していた。
  再検索して見つけたときは、解析は続けたうえで、別のフォルダーのシェーダーからは見つからなくなることを [UN0102](docs/rules/UN0102.md) (警告) で伝える。
  修正方法 (ヘッダからの相対パス) を添え、VS Code ではそのまま置き換えられる
- 取り込みの展開結果を使い回すとき、入れ子で使い回した取り込みの「解決できなかった取り込み」などが、外側の取り込みの記録から抜けていた。
  ファイルを並べて解析すると、解決できない取り込みが消えて宣言が揃っていると判断し、宣言の検査を誤って行うことがあった。
  結果が解析順 (並列実行) によって変わり、Unreal Engine のエンジンシェーダーで HL0310 が 43 件報告されていた

## [0.2.0] - 2026-10-14

Unity 以外の環境 (DXC で直接コンパイルする HLSL、Unreal Engine、独自エンジン) を解析できるようにした。
そのために Unity 固有の部分を `Shaderlyn.Unity` パッケージへ分けたので、自作ルールの一部は書き換えが必要 (下の「破壊的変更」)。
書き換えの手順は [0.1 から 0.2 へ移行する](docs/guide/migration-0.2.md) にある。
Unity のシェーダーの解析結果は 0.1.1 と変わらない (Unity 同梱のシェーダーと fixtures の全診断を比較して確認した)。

### 追加

- 設定ファイルの `environment` (コマンドラインは `--environment`) で解析する環境を選ぶ。
  `unity` (既定) / `hlsl` / `unreal` ([Unity 以外の環境で使う](docs/guide/environments.md))
- 汎用の HLSL 環境 (`environment: hlsl`)。コンパイル単位を設定ファイルの `units:` (`files` / `entry` / `target` / `defines` / `symbols`) に、
  構成の軸を `symbols:` (`name` / `values` / `one-of` / `at-most-one`) に書く。
  ターゲットから DXC が定義するマクロ (`__SHADER_TARGET_STAGE` など) を決める。言語のバージョンは `hlsl: version` (既定 2021)
- Unreal Engine の環境 (`environment: unreal`、`Shaderlyn.Unreal` パッケージ)。`.usf` / `.ush` を解析する。
  仮想パス (`/Engine/…` / `/Project/…` / `/Plugin/…`) を設定ファイルの `unreal:` (`engine` / `project` / `virtual-paths`) から解決する。
  ビルドのときに生成される取り込み (`/Engine/Generated/…`) は誤りにせず、宣言が無いことを根拠にする検査を止めて SL0002 で伝える。
  uniform buffer の宣言 (`GeneratedUniformBuffers.ush` / `UniformBuffers/…`) は関数を宣言せず、
  `GeneratedInstancedStereo.ush` が宣言する関数は 3 つに決まっているので、それらだけが欠けているなら呼び出しの引数 (HL0340 / HL0341) は検査する
  (環境の `IHlslEnvironment.GetFunctionsDeclaredIn`、`ShaderCompilation.MayLackOverloadsOf`)
- 値を持つシンボル (`QUALITY ∈ {0, 1, 2}`)。`#if QUALITY == 2` / `#if QUALITY >= 1` / `#if QUALITY` を値ごとに読み分け、
  指摘に `QUALITY == 2 のとき` を添える。1 つを除くすべての値のときは `QUALITY != 0 のとき` と短く書く
- HLSL 2021 の構文 (`template`・`enum class`・演算子の多重定義・メンバー関数・ビットフィールド) を、汎用の HLSL 環境では構文エラーにしない
- シェーダーモデル 6.1〜6.9 の組み込み関数 (メッシュシェーダー、`WaveMatch` / `WaveMultiPrefix*`、`QuadAny` / `QuadAll`、`Barrier` など)、
  ディスクリプタヒープ (`ResourceDescriptorHeap` / `SamplerDescriptorHeap`)、`RayQuery` / `FeedbackTexture2D` / `RasterizerOrdered*` の型、
  メッシュシェーダーの引数の修飾子 (`vertices` / `indices` / `primitives` / `payload`)。`select` / `and` / `or` は HLSL 2021 のときだけ組み込み関数とする
- 独自エンジンの環境を書いて追加する口 (`IHlslEnvironment`、`HostEnvironment`、`Program.RunAsync` と `ShaderLanguageServer` の多重定義)。
  実例集に例がある ([独自エンジンの環境](docs/custom-rules/cookbook.md#独自エンジンの環境))
- VS Code 拡張: 呼び出しの案内 (引数の形) に HLSL 2021 の template 関数も含める (`template<T, U> T Mix(T a, U b, float t)`)
- VS Code 拡張: `.hlsli` / `.usf` / `.ush` も開く。構成の選択で、値を持つシンボルは `QUALITY = 2` のように値を選ぶ
- `--env` に環境とその設定 (汎用の HLSL なら構成の軸とコンパイル単位、Unreal なら仮想パスの割り当て) を表示する
- 設定ファイルの `hlsl: compiler` (`dxc` / `fxc`)。`hlsl: version` は `2016` / `2017` も受け付ける。
- SL1056: Unity は UTF-16 のファイルを読めない (BOM があっても。2022.3 / 6.3 / 6.6 で確認した)。
  UTF-16 で保存した `.shader` はファイルの先頭に、取り込むヘッダは `#include` の行に報告する。
  ファイルは BOM の無い UTF-16 も見分けて読み (`SourceText.Load` / `FromBytes` / `IsUtf16`)、Unity 以外の環境ではそのまま解析する
- 出力する指摘を重要度で絞る `--min-severity` と、設定ファイルの `report: min-severity`。設定ファイルでは出力の形式
  (`text` / `json` / `sarif` / `github`) ごとに変えられる。終了コードは絞る前のすべての指摘で `--error-on` に従って決める
- Unity の環境で、パスごと・API ごとに FXC と DXC (HLSL 2018) のどちらでコンパイルされるかを判定する
  (`#pragma use_dxc` / `never_use_dxc` / DXC が必要な `require`、`UNITY_DEVICE_SUPPORTS_*` のキーワード、Unity 6.6 の Shader Compiler Backend)。
  Unity 2022.3〜6.6 の実測に合わせ、バージョンで変わる規則も扱う。DXC になるパスでは `enum` などを HL0003 にしない。
- HL0003 が、パスの届く API のどれかで使えない構文と型を、API とコンパイラを添えて報告する
  (`enum は dx11 (FXC) では使えません` など)。FXC での `int64_t` / `float32_t` / `float16_t` などの型、
  `-enable-16bit-types` の無い DXC での 16 ビットの型も報告する。構成のキーワード (`UNITY_DEVICE_SUPPORTS_NATIVE_16BIT` など) を踏まえる。
  interface 型のグローバル変数 (DXC と、シェーダーモデル 5.0 より前の FXC でエラー)、単体の DXC での `sampler2D` / `tex2D` などの DX9 の書き方、
  DXC でのエントリ関数の `uniform` 引数も報告する。
- HL0354 (情報): `for` の初期化の変数をループの外で使っている (FXC と HLSL 2021 より前は通るが、HLSL 2021 へ移すとエラーになる)。
- HL0349: HLSL 2021 でベクトルや行列に `&&` / `||` / `?:` を使っている (`and()` / `or()` / `select()` を案内する)。
- 設定ファイルの `hlsl: enable-16bit-types` を、`compiler: fxc`・HLSL 2018 より前・シェーダーモデル 6.2 より前の `target` と組み合わせたら TOOL0003 で報告する。
- HL0348: FXC で構造体の値を `++` / `--` している (エラーにならず何もしない)。DXC に届くなら HL0346 で API を添えて報告する。
- SL1055: Unity では効かない `#pragma once` (Unity 2022.3 / 6.3 / 6.6 で、2 度目の取り込みが再定義のエラーになることを確認した)。
  Unity の環境のプリプロセッサも `#pragma once` を効かせず、実際と同じく 2 度取り込む
- SL1050 / SL1051 / SL1053 / SL1054: `#pragma use_dxc` / `never_use_dxc` / `require` が、対象の API や Unity のバージョンでは意図どおりに効かない。
  修正方法の種類で ID を分けた: 無視される指定 (SL1050)、DX11 で使えなくなる指定 (SL1053)、バージョンで結果が変わる組み合わせ (SL1054)、注意 (SL1051)。
  文は「何が起きているか。何でコンパイルされるか。どう修正するか。」の 3 文で書く
  (無視される API 名、DX11 で使えなくなる指定、バージョンで結果が逆になる組み合わせ、2023.2 以降で無視される include ファイルの中の指定、6.6 で非推奨の `d3d11` など)。
- SL1052: 16 ビットの型を有効にしたパス (`require native16bit`、`UNITY_DEVICE_SUPPORTS_NATIVE_16BIT` の構成) の定数バッファに `half` などがある
  (Unity が 32 ビットで書き込んだ値を正しく読めない。白が DX12 で (0, 1.875, 0, 1.875) になる)。
- 設定ファイルの `unity: version` / `unity: graphics-apis` / `unity: shader-compiler-backend`。
  設定がない場合は Unity プロジェクトの `ProjectVersion.txt`・`ProjectSettings.asset`・ビルドプロファイルから読み取り、`--env` に表示する。
  使える構文はコンパイラと版で決まる (`HlslDialect` / `HlslLanguageFeatures`。手元の FXC と DXC 1.8 で確認した表)
- 設定ファイルの `hlsl: enable-16bit-types` (DXC の `-enable-16bit-types`)。`true` で `__HLSL_ENABLE_16_BIT=1` を定義する
- DirectX 12 のシェーダーの書き方を読む: `export` 修飾子、引数の属性とワークグラフの型 (`[MaxRecords(2)] NodeOutput<T>`)、
  文字列の中の行の継続 (ルートシグネチャのマクロ)、`using namespace dx;`、`1.#INF`、括弧の中のカンマ演算子、`struct [raypayload]`
- HLSL 2021 の `enum` / `enum class` を読み、列挙子を宣言された名前として扱う (`Mode m = Opaque;`、`Filter::Linear`)。
  名前空間で修飾した型への型変換 (`(AnalyticPrimitive::Enum) x`) も読む。構文木は `EnumDeclarationSyntax`
- HLSL 2021 の演算子の多重定義 (`Complex operator+(Complex other)`、`operator[]`、`operator()`) を関数として読み、本体も検査する。
  `(a + b).re` のように演算の結果を使う式は、演算子の戻り値の型として読む。構文木は `FunctionDeclarationSyntax` (`IsOperator` / `OperatorTokens`)
- HLSL 2021 の構造体のメソッドの呼び出し (`s.Get()`) を検査する。無いメソッドを HL0312、引数の個数の違いを HL0341 で報告し、
  戻り値の型を読む (`s.Get().q`)。`operator[]` (`s[0]`) と `operator()` (`s(0.5)`) の戻り値の型も読む。基底から継承したメソッドも検索する
- HLSL 2021 の `template` の関数と構造体を読み、本体も検査する。型引数 (`T`) を含む型は分からない型として扱い、それを根拠に指摘しない。
  型引数を書いた呼び出し (`Twice<float4>(x)`、`buffer.Load<float4>(i)`) を読む。型引数を書かない呼び出しは、DXC と同じ規則で実引数から型引数を推論する。
  戻り値が型引数そのものなら、書いた型か推論した型に置き換える (`Twice(p).q` を HL0312)
- HLSL 2021 の template の構造体 (`Box<float4> b`) のメンバーを検査する。無いメンバーとメソッドを HL0312 で報告し、
  型引数そのものの型のフィールドやメソッドの戻り値 (`T v;`) を、宣言の型引数 (`float4`) に置き換えて読む。
  型引数を付けた基底 (`struct Derived : Box<T>`) も読む
- 新しいルール HL0346 (構造体に使えない演算子)。演算子を定義していない構造体への演算 (`a + b`、`-a`、`a == b`)、
  右辺だけが構造体の演算 (`2 * a`)、条件演算子で構造体を選ぶ式 (`k > 0 ? a : b`)、複合代入と増減 (`a += b`、`a++`)、
  多重定義できない演算子の定義 (`operator++`、`operator+=`、`operator<<`)、構造体の外の演算子の定義 (DXC 1.8 はエラー) を報告する
- 新しいルール HL0347 (enum の値の型が合わない)。数や別の enum の値を enum へ代入する式 (`Mode m = 1`)、
  enum class の値を数として使う式 (`int x = Mode::A`)、enum class への演算子 (`Mode::A + 1`、`m == 1`)、enum の増減を報告する。
  無い列挙子 (`Mode::C`) は HL0312 で報告する
- HLSL 2021 で、構造体が関わる暗黙の変換を検査する。別の構造体の値 (`P p = q`)、数と構造体の間 (`P p = 0`、`float f = p`) を、
  初期化・代入は HL0350、実引数は HL0340、return は HL0351 で報告する。派生した構造体を基底型へ変換するのは正しい
- HLSL 2021 の `class` / `interface` を構造体と同じに読み、メンバー・メソッド・継承を検査する。
  `template` の明示的な特殊化 (`template<> float Twice<float>(float x)`、`template<> struct Box<float>`) も読み、本体を検査する
- HLSL 2021 の構造体のメソッドの中の `this` を読む (`this.x`)
- 新しいルール HL0345 (template の型引数を実引数から決められない)。`MaxOf(k, h)` (`float` と `half`) や `MaxOf(1.0, k)` (接尾辞の無い数と `float`) を報告する。
  template の関数の引数の個数が合わない呼び出しは HL0341 で報告する。
  `vector<T, N>` の仮引数からも推論し、形の合わない実引数 (`float4` を `vector<T, 3>` へ) も報告する。戻り値の `vector<T, N>` も置き換える
  構文木は `TemplateDeclarationSyntax`、`InvocationExpressionSyntax.TypeArgumentTokens`
- 汎用の HLSL 環境で、ライブラリ (`lib_6_x`) とターゲットの分からない単位では、宣言だけの関数 (HL0311) を報告しない。
  定義はリンクするほかのライブラリにありうる (`HlslCompilationUnit.AllowsExternalDefinitions`)
- GitHub Action に入力 `environment` を追加した
- 環境ごとの設定ファイルのテンプレートと、試すためのシェーダー ([samples/environments](samples/environments/))。
  汎用の HLSL には HLSL 2021 の構文を使うシェーダーと、DXR のライブラリ (`lib_6_6`) の単位がある

### 変更

- Unreal Engine の環境で、`hlsl: version: 2021` のときに `COMPILER_SUPPORTS_HLSL2021=1` を、常に `HAS_INVERTED_Z_BUFFER=1` を定義する (エンジンと同じ)。
  `--env` では「既定のマクロ」を「定義するマクロ」として、実際に使う値を表示する。
- SL1011 の文で、Queue に付けられるオフセットを「('Geometry+1' のようにオフセットを指定可能 [queue name] [offset] )」と書く。
- 指摘の文とタイトルを見直した。「ありません」は「存在しません」、「合いません」は「一致しません」に揃え、構成の条件は「構成：_A のとき」、HL0003 の環境は「環境：dx11 (FXC)」と書く。
  ファイルの終わりに必要なものは「ファイルの末尾には '}' が必要です。」と表す。ID と位置は変えていない (ベースラインはそのまま使える)。
- **破壊的変更:** Unity 固有の型を `Shaderlyn.Unity` パッケージ (名前空間 `Shaderlyn.Unity`) へ移した。
  `PropertySymbol` / `ShaderPropertyKind` / `PropertyTypeCompatibility` / `ShaderSymbols` / `ComputeKernels` / `ProgramBlockExtractor` /
  `UnityPackageIncludeResolver` / `UnityShaderStubs`、レンダーパイプラインのプロファイル (`Shaderlyn.Unity.Profiles`)。
  `SymbolGroup` は無くなり、構成の空間 (`VariantSpace` / `VariantGroup`、`Shaderlyn.Core.Syntax`) になった
- **破壊的変更:** `ShaderCompilation.Create(text, tree, options)` と `CreateForHlsl(text, options)` は
  `UnityCompilation.Create` / `UnityCompilation.CreateForHlsl` になった。`ShaderCompilation.Create` はコンパイル単位と環境を受け取る形になった
- **破壊的変更:** `ShaderCompilation` の `Properties` / `ShaderLabTree` / `ShaderName` / `Profile` / `IsStandaloneHlsl` / `IsReferencedFromShaderLab` /
  `IsDeclaredButNeverUsed` / `CountIdentifierOccurrences` / `GetMaterialConstantBuffers` は `compilation.GetUnity()` (`UnityShaderModel`) へ、
  `AnalyzedProgram` の `Block` / `IncludeBlocks` / `Pass` / `PassName` は `program.GetUnityBlock()` (`UnityProgramBlock`) へ移した
- **破壊的変更:** `SemanticsOptions` の `Profile` / `UseFallbackMacros` / `DefaultPredefinedMacros` は `UnityOptions` へ移した。
  `SemanticsOptions.PredefinedMacros` は `null` で「環境の既定」を表す
- **破壊的変更:** 構文木を読む方言を `PreprocessorOptions.Dialects` (`HlslDialect` の並び) で持つ。既定は FXC (以前の既定は HLSL 2018)。
  `LanguageVersion` は DXC 1 つの略記として残した。`HlslIntrinsics.IsKnownFunction` は言語のバージョンの代わりに `HlslLanguageFeatures` を受け取る。
  `HlslLanguageVersion` の値はバージョンの数そのもの (`Hlsl2018 = 2018`) になり、`Hlsl2016` / `Hlsl2017` を追加した
- **破壊的変更:** 設定ファイルの `profile` は `unity:` の節に書く。節の外の `profile` も読むが、TOOL0003 で移すよう伝える。
  既定の `--error-on warning` ではこの警告で終了コードが 1 になるので、上げる前に移すこと
- **破壊的変更:** `--profile` / `--unity-project` / `--unity-editor` を Unity 以外の環境で指定するとエラーにする
- 言語サーバー: 設定ファイルを、開いたファイルから上へたどって探す (CLI と同じ)。これまではワークスペースのルートにしか設定ファイルを置けなかった。
  設定ファイルを書き換えると、次の解析から反映される (ウィンドウの再読み込みは不要)
- Unity の環境でも `.hlsli` / `.usf` / `.ush` を HLSL として読む。これまでは、ファイル名を指定して解析すると ShaderLab として読み、SL0001 を報告していた
- 言語サーバー: `shaderlyn/conditionSymbols` の各シンボルに `declared` と、値を持つシンボルの `variable` / `value` を追加した。
  `declaredByPragma` は同じ値で残してある
- HL0301 の文の `#pragma {0}` を `{0}` にした。Unity では従来と同じ文になり、汎用の HLSL 環境では `設定ファイルの entry が指定する…` と表示する
- HL0003 の題を「この環境では使えない構文です」にした。文は Unity では今までどおり「… は Unity のシェーダーでは使えません」、
  汎用の HLSL・Unreal の HLSL 2018 では「… は HLSL 2018 では使えません」になる
- SL0002 の文の主語を環境で変える。ファイル全体の木を持たない環境では「宣言が無いことを根拠にする検査」と言う
- 言語サーバー: `shaderlyn/conditionSymbols` の各シンボルに、属するすべての組の番号 `groups` を、結果に組ごとの `requiresOne` を追加した

### 修正

- Linux / macOS で、区切りに `\` を使った `#include` (`..\Lib\Lib.hlsl`) を解決できず HL0321 にしていた。Unity と同じく `/` と同じに読む。
- 利用者が書いたヘッダの関数が構成によって本体を変える (`#if` の中に局所変数がある) と、既定の構成の木に無い局所変数を
  宣言されていない (HL0310) と報告していた (HDRP の SubpixelMorphologicalAntialiasing.hlsl の `leftRight` など)。
- 同じ位置の指摘を重ねないための記録が、ファイルを区別していなかった。取り込んだヘッダと解析しているファイルの同じ文字位置の指摘を
  同じものとみなし、後の方を報告しないことがあった (HL0310 / HL0340 / HL0341 / HL0312 ほか)。
- VS Code 拡張: 取り込んだヘッダを書き換えて保存しても、ヘッダの中の指摘の行が書き換える前のままだった
  (ヘッダの読み込み結果を使い回していた)。保存したときにヘッダを読み直し、開いているシェーダーをすべて解析し直す。
- 定義されていない関数形式のマクロ (`DECLARE_TEX(_Main);` / 引数の並びの `FACE_PARAM(face)`) で、
  「宣言する名前が必要ですが '(' がありました」などの構文エラー (HL0001) が同じ位置に複数報告されていた。
  そのマクロが定義されていないことを伝える 1 件にする。構文エラーは同じ位置で 1 件だけ報告する。
- ファイルの先頭の見えない文字 (ゼロ幅空白など) や、BOM の無い UTF-16 で保存したファイルの SL0001 で、何が書かれているかを伝える。
- `#if` / `#elif` の分岐の中の関数の本体に `#if` があると、その関数に分岐の条件が付かず (「常に」)、
  分岐ごとの同じ名前の関数を重複した宣言 (HL0314) と報告していた。マクロを書き分けた分岐にコードもあり入れ子の `#if` もある領域も、これで並べる。
- 構造体のメソッドから同じ構造体のメソッドを `this.` 無しで呼ぶ書き方と、仮引数の関数オブジェクトを呼ぶ書き方 (`template<typename F> void R(F WritePixel) { WritePixel(...); }`) を、
  同じ名前の大域の関数の呼び出しとして HL0340 / HL0341 と報告していた。
- 取り込みを解決できていないシェーダーで、見えている多重定義だけと照らして HL0340 / HL0341 を報告していた (見えていない多重定義があるかもしれない)。
- 配列の次元 (`float a[4]` と `float a[2][4]`) や型引数 (`V<float, 3>` と `V<float, 1>`) だけが違う多重定義を、重複した宣言 (HL0314) と報告していた。
- `a < b, c > (d)` を、`a` が template として宣言されていなくても型引数付きの呼び出しと読み、引数の個数を誤って報告していた (HLSL 2021)。
- 条件付きで中身を変えて定義し直したマクロについて、HL0002 が条件付きの文と条件のない文で同じ位置に 2 件報告されていた。条件付きの 1 件にまとめる。
- `#pragma once` を扱っていなかった。Unreal Engine のヘッダを何度も展開し、宣言の重複 (HL0314)・再定義 (HL0002)・循環 (HL0320) を誤って報告し、
  エンジンのシェーダー 1 件に 5 分かかっていた (BasePassPixelShader.usf が 299 秒から 2 秒、エンジンの 522 件が 2 分半で終わる)。
- 別のファイルの関数の局所変数を、開き波括弧のファイルの中の位置がたまたま同じだと、同じ範囲の重複した宣言 (HL0314) と報告していた。
  別のファイルの宣言と重なるときは、行番号にファイル名を添える (`'X' は Common.ush の 2140 行目にも宣言されています`)。
- 同じマクロの展開から作られた多重定義 (`DEFINE_FOR_ALL(DEFINE_MIN)` が作る `min2(float2x2, …)` と `min2(float3x2, …)`) を 1 つにまとめ、
  ほかの多重定義を呼ぶ正しい呼び出しを HL0340 と報告していた。
- マクロを変えて同じヘッダを何度も取り込み、同じ位置から別の名前の関数を作ると (Unreal Engine の DoubleFloat.ush)、2 つ目からの名前を HL0310 と報告していた。
- `_Static_assert(式, "文")` / `static_assert(...)`、2 進数のリテラル (`0b1010`)、大域の名前 (`::Func(...)`)、型引数を書いた型の静的メンバー
  (`TVec<float, 2>::Const(1.0)`) を構文エラー (HL0001) にしていた。どれも DXC が受け付ける (`GenericNameExpressionSyntax` を追加した)。
- 左辺の型が分からない式と構造体の演算を、HL0346 と報告していた (左辺の構造体の演算子が使われるかもしれない)。
- 1 つの文で条件によって中身が変わるマクロを 2 つ以上使うと、1 つだけを複製し、もう一方は構成ごとに展開していた。
  名前と数値のように同じ位置が別の種類の式になると SL0004 になっていた。定義の組み合わせ (8 通りまで) ごとに複製する。
- マクロを書き分けた分岐にコードもある領域を並べず構成ごとに展開していた。`#undef` や入れ子の `#if` が無ければ並べ、マクロを使用箇所の文は複製する。
- 利用者が書いて取り込んだヘッダで `#ifdef _A` などで書き分けたマクロの本体やコードの誤りを報告していなかった。
  既定の構成で読み飛ばしたヘッダの分岐の名前を、名前だけで「解析されなかった場所にある名前」としていたため、`_A` の構成で見つけても宣言済みと見なしていた。
  利用者のヘッダも位置で見分け、`'missingA' は 構成：_A のとき宣言されていません` のように報告する。
- 利用者が書いたヘッダの中で条件を追えなかった箇所を SL0004 で報告していなかった (Unity やパッケージのヘッダーでは従来どおり報告しない)。
- 利用者が書いたヘッダで書き分けたマクロ、`#undef` してから定義し直したマクロ、入れ子の `#if` で書き分けたマクロを使う文を、
  定義ごとに複製せず構成ごとに展開していた。文の種類が構成によって変わる箇所を SL0004 で報告し、構成をまたいだ検査を行っていなかった。
  `#undef` は、それまでの定義の条件を縮めるものとして扱う。
- `#if … #elif … #else` や、別々の `#ifdef` (`#ifdef _A` / `#ifdef _B` / `#if !defined(_A) && !defined(_B)`) で 3 通りに書き分けたマクロを使う文を、定義ごとに複製せず構成ごとに展開していた。
  `if (v > 0) BODY` の `BODY` が構成によってブロックにも文にもなる形を SL0004 で報告し、構成をまたいだ検査を行っていなかった。
  `#define` だけが並ぶ領域なら、定義が 4 通りまでは複製して 1 本の木に並べる ([条件で中身が変わるマクロ](docs/guide/conditional-compilation.md#33-条件で中身が変わるマクロ))。
- 条件で中身が変わるマクロで文が終わり、その後ろに `#ifdef` や外側のブロックの `}` が続くと、使う文を複製できず SL0004 を報告していた (`if (v > 0) BODY` の次の行が `#ifdef _C`)。
- 名前のない `#define` / `#undef` / `#ifdef` の HL0002 が、ファイルではなく「<不明>」を指していた。
- カーネルの無い `.compute` に、HL0302 で `#pragma vertex / #pragma fragment` を求めていた (`#pragma kernel` を求める)。
- `sampler2D s = sampler_state { ... };` の `sampler_state` を、宣言されていない名前 (HL0310) と報告していた。
- `_` の無い `multi_compile UNITY_DEVICE_SUPPORTS_WAVE_32` のように常に有効なデバイスのキーワードでも、キーワードが無効な構成 (FXC) があるものとして HL0003 を報告していた。
- `UNITY_DEVICE_SUPPORTS_NATIVE_16BIT` などコンパイラを切り替えるキーワードを、条件に書いていないというだけで HL0331 と報告していた。
- `--unity-project` を付けずに解析すると、`../Lib/Lib.hlsl`・`Assets/...`・`Packages/...` の `#include` を、理由を言わずに HL0321 と報告していた。
  Unity プロジェクトとして解析するなら --unity-project を指定するよう、見つけたプロジェクトを添えて伝える (プロジェクトは推定しない)。範囲の外のファイルは、そのことを伝える。
  設定ファイルを置いたフォルダーは読み取り可能な範囲に含めた。
- 解析対象をフォルダーを付けずに渡すと (`shaderlyn Main.shader`)、同じフォルダーのヘッダも引けなかった。
- 読んでよい範囲の外にあるファイルを、ただ「解決できない」と報告していた。範囲の外なので読まないことと修正方法を HL0321 の文に添える。
- SL1050 が、利用者のヘッダに書いた `#pragma use_dxc` をコードブロックに書いたものとして扱っていた。
- `uint64_t2(...)` / `float16_t4(...)` のような明示のビット幅の型の作成を、宣言されていない関数 (HL0310) と報告していた。
- `select` / `and` / `or` を HLSL 2021 だけの組み込み関数として扱い、DXC の 2018 などで HL0310 を報告していた (DXC 1.8 はどの版でも受け付ける)。
- HLSL 2021 だけでコンパイルするとき、`for` の初期化の変数をループの外で使えば HL0310 で報告する (以前は FXC と同じく見えるものとして扱った)。
- `Texture2D<float3>` の `GatherRed` などの型を、要素の型 (`float3`) と判定していた。成分を 4 つ集めたベクトル (`float4`) である。
  型の食い違い (HL0350) を誤って報告していた
- 構造体と同じ名前の変数 (`ConstantBuffer<Constants> Constants`) を二重宣言 (HL0314) と報告していた。DXC は受け付ける
- VS Code 拡張の構成の選択: 1 つのシンボルが 2 つの組 (`#pragma` の行、設定ファイルの `at-most-one` など) に入っていると、
  2 つの組を 1 つにまとめていた。どちらの組でも一緒にならないシンボル (`[A, B]` と `[B, C]` の `A` と `C`) を同時に選べなかった。
  組の並びが逆だと、同時に有効にならないシンボルを選べた
- 設定ファイルで、値を 1 つだけ書くキー (`environment` / `profile` / `version` / ルールの `severity` など) に並びやキーと値の対を書くと、
  何も伝えずに無視していた。TOOL0003 で報告する
- HLSL 2021 の構造体の継承 (`struct D : B`) で、基底のメンバー (`d.x`) を無いメンバー (HL0312) と報告していた。
  波括弧の初期化 (`D d = { ... }`) も基底のフィールドを数えずに HL0352 と報告していた。基底は `StructDeclarationSyntax.BaseType` / `BaseTypeName`
- `class` / `interface` を HLSL 2018 (Unity を含む) で HL0003 と報告していた。FXC でも DXC のどの版でも使える (Unity でも使える)
- `enum` を DXC の HLSL 2018 (`hlsl: version: 2018`、Unreal の既定) で HL0003 と報告していた。DXC は 2017 から使える
- 構造体の前方宣言 (`struct Light;`、HLSL 2021 の `class ObjModelLoader;`) を構文の誤り (HL0001) と報告していた
- 構造体の宣言に続けて宣言した変数 (`struct Light { ... } g_light;`) を、宣言されていない名前 (HL0310) と報告していた
- `--env` が、Unity 以外の環境でも `Packages/<名前>/... は解決できません` と書いていた
- 山括弧の中にカンマのある型への型変換 (`(vector<float, 3>) x`) を読めず、構文の誤り (HL0001) と報告していた

## [0.1.1] - 2026-10-04

0.1.0 では見逃していた誤りを報告するようになったため、同じコードでも指摘が増えることがある。
CI で `--error-on` を使っている場合は、上げる前に手元で確認すること。

### 追加

- [HL0332](docs/rules/CF0203.md): どの構成でも成り立たない条件 (`#if _DETAIL == 2` など) を報告する
- `--inspect` に「シンボルの扱い」タブ。シンボルごとに、両方の分岐を並べたか構成ごとに展開したかと、その原因の `#if` を示す

### 変更

- 文の途中で分かれる `#if` と、条件で中身が変わるマクロを使う文を、分岐・定義ごとに文を複製して検査する。
  構成ごとの展開が減り、別々の `#if` が同時に有効なときだけ起きる誤り (`_A && _B` のときの [HL0312](docs/rules/CF0312.md) など) も報告する
- 報告とホバーに示す条件を、宣言の制約を使って短くする。
  `#pragma multi_compile _A _B` のもとでは `!_B` を `_A` と、`!_A && _B` を `_B` と示す
- [HL0352](docs/rules/CF0412.md): 構成ごとに要素とメンバーを数えて比較する。
  条件の付いた要素やメンバーが片側にしか無い初期化も報告し、食い違う構成をメッセージに添える
- VS Code 拡張: 補完の候補を、カーソルの位置で書けるものに絞る。
  `#` の後ろでは指令の名前、`#pragma` の後ろでは pragma の名前、`#if` / `#ifdef` ではシンボルとマクロを出し、
  コメント・文字列の中と ShaderLab の部分では HLSL の候補を出力しない

### 修正

- 条件で中身が変わるマクロ (`#ifdef _A` / `#define CTYPE float3` / `#else` / `#define CTYPE float4`) を使った宣言で、
  ホバーが片方の構成の型しか示さなかった

## [0.1.0] - 2026-10-02

最初の公開バージョン。

### 追加

- Unity の ShaderLab、埋め込み HLSL、HLSL 単体のファイル (`.compute` / `.hlsl` / `.cginc` / `.hlslinc`) の静的解析
- 52 のルール。ShaderLab、Properties と HLSL の対応、HLSL、URP 固有の検査がある ([ルール一覧](docs/rules/README.md))
- `#ifdef` で分かれるコードは、どちらの分岐も検査する ([条件付きコンパイルの扱い](docs/guide/conditional-compilation.md))
- 利用者が書いて取り込んだヘッダ (共通の `.hlsl` など) も、取り込むシェーダーの文脈で検査する。
  Unity と外部パッケージのヘッダーは対象にしない
- 出力形式 `text` / `json` / `sarif` / `github`
- GitHub Action。PR へのインライン注釈と Code Scanning へのアップロード ([CI に組み込む](docs/guide/ci-setup.md))
- 設定ファイル `.shaderlyn.yaml` による重要度の変更、無効化、ルールのオプション ([設定](docs/guide/configuration.md))
- 抑制コメント、ベースライン (`--baseline` / `--write-baseline`)、実行をまたぐキャッシュ (`--cache`)
- 調査用の出力: 解析内容を HTML で確認する `--inspect`、解析に使う環境を表示する `--env`、処理段階ごとの所要時間を表示する `--timings`
- VS Code 拡張。言語サーバーを同梱し、VS Code Marketplace で公開する (vsix もリリースに添付する)。
  指摘、ホバー、補完、定義へ移動、キーワードの構成を選んだ表示 ([VS Code 拡張](editors/vscode/README.md))
- C# で自作ルールを書くための NuGet パッケージ (`Shaderlyn.Semantics` / `Shaderlyn.Testing` / `Shaderlyn.Cli` / `Shaderlyn.LanguageServer`) と、
  写して使えるルールの実例集 ([自作ルールの作り方](docs/custom-rules/tutorial.md))
- Native AOT の単一バイナリ (5 プラットフォーム)

[未リリース]: https://github.com/OmojiP/shaderlyn/compare/v0.3.7...HEAD
[0.3.7]: https://github.com/OmojiP/shaderlyn/compare/v0.3.6...v0.3.7
[0.3.6]: https://github.com/OmojiP/shaderlyn/compare/v0.3.5...v0.3.6
[0.3.5]: https://github.com/OmojiP/shaderlyn/compare/v0.3.4...v0.3.5
[0.3.4]: https://github.com/OmojiP/shaderlyn/compare/v0.3.3...v0.3.4
[0.3.3]: https://github.com/OmojiP/shaderlyn/compare/v0.3.2...v0.3.3
[0.3.2]: https://github.com/OmojiP/shaderlyn/compare/v0.3.1...v0.3.2
[0.3.1]: https://github.com/OmojiP/shaderlyn/compare/v0.3.0...v0.3.1
[0.3.0]: https://github.com/OmojiP/shaderlyn/compare/v0.2.1...v0.3.0
[0.2.1]: https://github.com/OmojiP/shaderlyn/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/OmojiP/shaderlyn/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/OmojiP/shaderlyn/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/OmojiP/shaderlyn/releases/tag/v0.1.0
