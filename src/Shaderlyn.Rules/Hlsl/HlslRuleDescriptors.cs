using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Rules;

/// <summary>HLSL のコードを対象にするルールの定義。</summary>
/// <remarks>
/// 字句解析・プリプロセス・構文解析が報告するもの (CF0001 / CF0002 / CF0020 / CF0021) は
/// <c>Shaderlyn.Hlsl</c> 側にある。ここにあるのはアナライザが報告するものだけである。
/// </remarks>
internal static class HlslRuleDescriptors
{
    private const string CorrectnessCategory = "Correctness";

    /// <summary>構造体内でセマンティクスが重複している。</summary>
    /// <remarks>構造体の中でしか検査しない。別々の構造体が同じセマンティクスを使うのは正常であり、頂点入力と頂点出力で同じ <c>TEXCOORD0</c> を使うのはむしろ普通である。</remarks>
    public static DiagnosticDescriptor DuplicateSemantic { get; } = new(
        id: "HL0210",
        title: "セマンティクスが重複しています",
        messageFormat: "セマンティクス '{0}' が{1}で重複しています。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "同じ構造体の複数のメンバーに同じセマンティクスが付いています。"
            + "どのメンバーに値が入るかは保証されず、"
            + "シェーダーコンパイラによってはコンパイルエラーになります。"
            + "TEXCOORD の番号の付け間違いで起きることがほとんどです。",
        helpLinkUri: DocumentationLinks.For("HL0210"));

    /// <summary>環境が指定したエントリポイントが存在しない。</summary>
    /// <remarks>
    /// 文の <c>{0}</c> は指定した場所 (<see cref="Semantics.Environments.ShaderEntryPoint.Origin"/>)。
    /// Unity なら <c>#pragma vertex</c> になり、v0.1 までと同じ文になる。
    /// </remarks>
    public static DiagnosticDescriptor EntryPointNotFound { get; } = new(
        id: "CF0301",
        title: "エントリポイントが見つかりません",
        messageFormat: "{0} が指定する関数 '{1}' が見つかりません。{2}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "エントリポイントに指定した名前の関数が定義されていません"
            + " (Unity の場合は #pragma vertex や #pragma fragment、設定ファイルでコンパイル単位を書く環境の場合は units の entry)。"
            + "関数名のスペルミスか、共通コード片の取り込み漏れです。"
            + "このコンパイル単位はコンパイルできず、シェーダー全体が使用できなくなります。",
        helpLinkUri: DocumentationLinks.For("CF0301"));

    /// <summary>システム値のセマンティクスを、そのステージの入力または出力に使用できない。</summary>
    /// <remarks>
    /// 使用できるかは、FXC・DXC・slangc に掛けて作った表 (<c>SystemValueSemantics.g.txt</c>) で決める。
    /// 文の <c>{0}</c> は誤りの説明、<c>{1}</c> は誤りにするコンパイラ。
    /// </remarks>
    public static DiagnosticDescriptor SystemValueSemanticNotAllowed { get; } = new(
        id: "CF0302",
        title: "システム値のセマンティクスをそのステージで使用できません",
        messageFormat: "{0} ({1} がエラーにします)",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "SV_ で始まるセマンティクス (システム値) は、使用できるステージと向き (入力か出力か) が決まっています。"
            + "SV_Depth はピクセルシェーダーの出力、SV_VertexID は頂点シェーダーの入力、SV_DispatchThreadID はコンピュートシェーダーなどの入力にだけ使用できます。"
            + "エントリポイントの仮引数・戻り値と、そこで受け渡す構造体のフィールドを検査します。",
        helpLinkUri: DocumentationLinks.For("CF0302"));

    /// <summary>メッシュシェーダーのエントリポイントに、必要な属性か出力が欠けている。</summary>
    /// <remarks>
    /// <c>[outputtopology]</c> が無いことと、<c>out vertices</c> などが大きさを書いた配列でないことは DXC 1.8 と slangc 2026.19 がエラーにする。
    /// 頂点とインデックスの出力が無いことは slangc だけがエラーにする。文の <c>{0}</c> は誤りの説明、<c>{1}</c> は誤りにするコンパイラ。
    /// </remarks>
    public static DiagnosticDescriptor MeshShaderSignature { get; } = new(
        id: "CF0303",
        title: "メッシュシェーダーのエントリポイントに必要なものが欠けています",
        messageFormat: "{0} ({1} がエラーにします)",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "メッシュシェーダーのエントリポイントには、[outputtopology(\"triangle\")] などの属性と、"
            + "頂点の出力 (out vertices V verts[3] / OutputVertices<V, 3>) とインデックスの出力 (out indices uint3 tris[1] / OutputIndices<uint3, 1>) が必要です。"
            + "out vertices などは、大きさを書いた配列にします。",
        helpLinkUri: DocumentationLinks.For("CF0303"));

    /// <summary>cbuffer の中の関数をエントリポイントにしていて、FXC でコンパイルされる。</summary>
    /// <remarks>
    /// FXC は cbuffer の中の関数をエントリポイントにできる。DXC はできない (HL0304)。
    /// Unity 6.6 と、スタンドアロンの FXC / DXC 1.8 で確かめた (2026-10-16)。
    /// </remarks>
    public static DiagnosticDescriptor EntryPointInConstantBuffer { get; } = new(
        id: "HL0303",
        title: "cbuffer の中の関数をエントリポイントにしています",
        messageFormat: "{0} が指定する関数 '{1}' は cbuffer '{2}' の中にあります。{3} ではコンパイルできますが、DXC ではエントリポイントにできません。関数を cbuffer の外へ出してください。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "cbuffer (CBUFFER_START / CBUFFER_END) の中に関数を書き、それをエントリポイントにしています。"
            + "FXC はこれをコンパイルできますが、DXC はエントリポイントを見つけられません (Unity の DXC はコンパイラが落ちます)。"
            + "DX12 などで DXC に切り替えたときに壊れるので、関数は cbuffer の外に書いてください。"
            + "cbuffer の中に #include を書き、取り込んだファイルに関数があると、こうなります。",
        helpLinkUri: DocumentationLinks.For("HL0303"));

    /// <summary>cbuffer の中の関数をエントリポイントにしていて、DXC でコンパイルされる。</summary>
    public static DiagnosticDescriptor EntryPointInConstantBufferWithDxc { get; } = new(
        id: "HL0304",
        title: "cbuffer の中の関数は DXC でエントリポイントにできません",
        messageFormat: "{0} が指定する関数 '{1}' は cbuffer '{2}' の中にあります。{3} では DXC がエントリポイントを見つけられず、コンパイルできません (Unity ではコンパイラが落ちます)。関数を cbuffer の外へ出してください。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "cbuffer (CBUFFER_START / CBUFFER_END) の中の関数をエントリポイントにしています。"
            + "DXC はこれをエントリポイントとして扱えず、「cannot find entry function」になります。"
            + "Unity では、エラーの行も出ずに「Lost connection with shader compiler process. Suspected crash in DXC.」になります (Unity 6.6 で確認しました)。"
            + "関数は cbuffer の外に書いてください。",
        helpLinkUri: DocumentationLinks.For("HL0304"));

    /// <summary>GetAttributeAtVertex に補間しない入力でない値を渡しているか、EvaluateAttribute* に補間する入力でない値を渡している。</summary>
    public static DiagnosticDescriptor AttributeAtVertexInput { get; } = new(
        id: "HL0355",
        title: "入力を補間するか、頂点ごとに読み取る関数の引数が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "GetAttributeAtVertex は、ピクセルシェーダーの入力のうち nointerpolation を付けたものの、頂点ごとの値を読みます。"
            + "nointerpolation のない入力やグローバル変数を渡すと、DXC はコンパイルの誤り (Attribute ... must have nointerpolation mode) にします。"
            + "入力の宣言に nointerpolation を付けてください。"
            + "EvaluateAttributeCentroid などは逆に、補間するピクセルシェーダーの入力だけを受け付けます。",
        helpLinkUri: DocumentationLinks.For("HL0355"));

    /// <summary>そのステージで使用できない機能に、エントリポイントから届く。</summary>
    public static DiagnosticDescriptor StageRestrictedFeature { get; } = new(
        id: "HL0356",
        title: "そのステージでは使用できない機能を使用しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "discard・clip と、RasterizerOrdered で始まるリソースへの書き込みは、ピクセルシェーダーでしか使用できません。微分 (ddx など) と LOD を指定しないサンプリング (Sample・tex2D など) は、"
            + "頂点・ジオメトリ・ハル・ドメインのシェーダーでは使用できません (FXC はコンピュートシェーダーでも使用できません)。"
            + "FXC は X4532、DXC は「Opcode ... not valid in shader model」でコンパイルの誤りにします。SampleLevel や tex2Dlod で LOD を指定してください。",
        helpLinkUri: DocumentationLinks.For("HL0356"));

    /// <summary>演算子を、その演算子を使用できない型の値に使用している。</summary>
    public static DiagnosticDescriptor OperandTypeNotAvailable { get; } = new(
        id: "HL0501",
        title: "演算子を使用できない型の値に使用しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ビット演算 (&・|・^・~・<<・>>) は浮動小数の値に、算術の複合代入と増減は bool の変数に、% は double の値に、"
            + "/ と % は最小精度の符号付き整数 (min16int・min12int) どうしに使用できません。"
            + "FXC は X3082・X3020・X3684・X3706、DXC は同じ内容の誤りでコンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("HL0501"));

    /// <summary>宣言の場所や型に使用できない修飾子か、一緒に使用できない修飾子の組を付けている。</summary>
    public static DiagnosticDescriptor ModifierNotAllowed { get; } = new(
        id: "HL0401",
        title: "その宣言には使用できない修飾子です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "修飾子には、付けられる宣言の場所 (グローバル変数・局所変数・構造体のフィールド・関数・仮引数・typedef) と型が決まっています。"
            + "たとえば groupshared と uniform は局所変数に、in と out は仮引数の外に、row_major は行列でない型に使用できません。"
            + "nointerpolation と linear のように、一緒に使用できない組もあります。FXC と DXC はコンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("HL0401"));

    /// <summary>宣言の型に合わないレジスタの種類か、誤った register の書き方を指定している。</summary>
    public static DiagnosticDescriptor InvalidRegister { get; } = new(
        id: "HL0212",
        title: "register の指定が誤っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "レジスタの種類は宣言の型で決まります。サンプラーは s、テクスチャと読み取り専用のバッファーは t、書き込みのできる資源は u、cbuffer は b を使用します。"
            + "同じ種類のレジスタを 1 つの宣言に 2 つ指定すること、cbuffer にシェーダーの種類を指定すること、空間の誤った書き方もコンパイルの誤りになります。",
        helpLinkUri: DocumentationLinks.For("HL0212"));

    /// <summary>誤った packoffset を指定している。</summary>
    public static DiagnosticDescriptor InvalidPackOffset { get; } = new(
        id: "HL0213",
        title: "packoffset の指定が誤っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "packoffset は cbuffer と tbuffer の中の変数にだけ、c のレジスタと 1 つの成分で指定できます。"
            + "変数がレジスタの 4 成分の境界をまたぐ位置や、配列・行列・構造体をレジスタの途中から置く位置は使用できません。",
        helpLinkUri: DocumentationLinks.For("HL0213"));

    /// <summary>組み込み関数の、変換を許さない仮引数に、受け付けない型の値を渡している。</summary>
    public static DiagnosticDescriptor IntrinsicArgumentTypeMismatch { get; } = new(
        id: "HL0502",
        title: "組み込み関数の引数の型が一致しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "Interlocked の関数・asuint・WaveActiveBitAnd などの組み込み関数には、暗黙の変換をせずに特定の型の値だけを受け付ける引数があります。"
            + "Interlocked の関数の操作の対象には、ベクトルや行列でなくスカラーの変数を渡す必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0502"));

    /// <summary>ペイロードのアクセス修飾子 (read・write) の指定が誤っている。</summary>
    public static DiagnosticDescriptor InvalidPayloadAccessQualifier { get; } = new(
        id: "HL0402",
        title: "ペイロードのアクセス修飾子の指定が誤っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "レイトレーシングのペイロードのフィールドに付ける read と write には、値を書き込むステージと読み取るステージが揃うように指定する必要があります。"
            + "miss・closesthit・anyhit で読み取る値は caller か anyhit が書き込み、miss と closesthit で書き込む値は caller が読み取る必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0402"));

    /// <summary>数値型の値を、変換できない形の数値型へ明示的に型変換している。</summary>
    public static DiagnosticDescriptor InvalidCastShape { get; } = new(
        id: "HL0503",
        title: "値をその形の型へ型変換できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "明示的な型変換では、ベクトルの成分や行列の行と列を減らすことはできますが、増やすことはできません。"
            + "ベクトルと行列の間は、成分の数が同じ場合と、1 行か 1 列の行列とベクトルの間で成分を減らす場合だけ変換できます。",
        helpLinkUri: DocumentationLinks.For("HL0503"));

    /// <summary>二項演算子の両辺が、形を一致させられないベクトルと行列である。</summary>
    public static DiagnosticDescriptor OperandShapeMismatch { get; } = new(
        id: "HL0504",
        title: "演算子に使用した値の形を一致させられません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "二項演算子は、両辺の形を、成分の少ないほうに一致させてから計算します。"
            + "行列と成分の数が違うベクトルや、どちらの行と列も相手以下にならない行列どうし (float1x2 と float2x1 など) は一致させられません。"
            + "条件演算子 (?:) は、条件と 2 つの値の成分の数を一致させて使用します。",
        helpLinkUri: DocumentationLinks.For("HL0504"));

    public static DiagnosticDescriptor NotWritableTarget { get; } = new(
        id: "HL0505",
        title: "書き込めない先に書き込んでいます",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "const の変数、定数バッファの変数 (関数の外で static を付けずに宣言した変数)、読み取り専用の資源の要素、"
            + "同じ成分を 2 回以上含むスウィズル、演算や関数の呼び出しの結果には書き込めません。",
        helpLinkUri: DocumentationLinks.For("HL0505"));

    public static DiagnosticDescriptor RecursiveCall { get; } = new(
        id: "HL0601",
        title: "関数が自分自身を呼び出しています (再帰)",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "HLSL では、直接または間接に自分自身を呼び出す関数を、エントリポイントから呼び出せません。",
        helpLinkUri: DocumentationLinks.For("HL0601"));

    public static DiagnosticDescriptor InvalidResourceElement { get; } = new(
        id: "HL0403",
        title: "テクスチャやバッファに使用できない要素の型です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "Buffer とテクスチャの要素に使用できるのは、16 バイトまでのスカラーとベクトルです。"
            + "StructuredBuffer を含むどの資源も、サンプラーやテクスチャを要素にできません。",
        helpLinkUri: DocumentationLinks.For("HL0403"));

    public static DiagnosticDescriptor MissingSemantic { get; } = new(
        id: "HL0214",
        title: "エントリポイントの入出力にセマンティクスを付けていません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "エントリポイントの仮引数と戻り値、そこで使用する構造体のフィールドには、どれもセマンティクスが必要です。",
        helpLinkUri: DocumentationLinks.For("HL0214"));

    public static DiagnosticDescriptor InvalidEntryPointSignature { get; } = new(
        id: "HL0701",
        title: "エントリポイントの属性か仮引数が、ステージの条件を満たしていません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "コンピュート・ジオメトリ・ハル・ドメインシェーダーには、ステージごとに必要な属性と、使用できる仮引数の形があります。",
        helpLinkUri: DocumentationLinks.For("HL0701"));

    public static DiagnosticDescriptor NonScalarCondition { get; } = new(
        id: "HL0506",
        title: "条件の値がスカラーではありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "if・while・do・for の条件と switch の値に使用できるのは、スカラーの値だけです。",
        helpLinkUri: DocumentationLinks.For("HL0506"));

    public static DiagnosticDescriptor InvalidArrayValue { get; } = new(
        id: "HL0507",
        title: "配列か添字の使い方が誤っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "配列の値には、演算子・条件演算子・組み込み関数を使用できません。代入できるのは、要素の型と総数が一致する配列だけです。添字は、配列・ベクトル・行列・バッファーなどに使用できます。",
        helpLinkUri: DocumentationLinks.For("HL0507"));

    public static DiagnosticDescriptor InvalidIndex { get; } = new(
        id: "HL0508",
        title: "添字の成分の数が対象と一致しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "テクスチャとバッファの添字には、型ごとに決まった数の成分が必要です。配列・ベクトル・行列の添字はスカラーです。",
        helpLinkUri: DocumentationLinks.For("HL0508"));

    public static DiagnosticDescriptor AmbiguousResource { get; } = new(
        id: "HL0602",
        title: "使用するリソースが 1 つに決まりません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "リソースの変数は、コンパイル時に 1 つのグローバルなリソースに決まる必要があります。実行時の条件でリソースを選ぶことはできません。",
        helpLinkUri: DocumentationLinks.For("HL0602"));

    public static DiagnosticDescriptor RuntimeResourceIndex { get; } = new(
        id: "HL0608",
        title: "リソースの配列の添字がコンパイル時に決まりません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "FXC のシェーダーモデル 5.0 以前では、テクスチャ・サンプラー・バッファの配列の添字は、コンパイル時に決まる必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0608"));

    public static DiagnosticDescriptor InvalidVectorArgument { get; } = new(
        id: "HL0404",
        title: "vector・matrix の型引数が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "vector と matrix の要素にはスカラーの型だけを使用できます。要素の数と、行と列の数は 1 以上 4 以下です。シェーダーモデル 6.9 以降の vector は 1024 以下です。",
        helpLinkUri: DocumentationLinks.For("HL0404"));

    /// <summary>リソースのメソッドに、どの多重定義も受け付けない引数を渡している。</summary>
    public static DiagnosticDescriptor InvalidMethodArgument { get; } = new(
        id: "HL0509",
        title: "メソッドに渡した引数が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "テクスチャ・バッファ・ストリームのメソッドに渡した引数の数か型が、どの多重定義とも一致しません。Texture2D の Load には、ミップマップの番号を含む 3 成分の値が必要です。",
        helpLinkUri: DocumentationLinks.For("HL0509"));

    /// <summary>テクスチャのメソッドのオフセットが、コンパイル時に決まらないか、範囲外である。</summary>
    public static DiagnosticDescriptor InvalidTextureOffset { get; } = new(
        id: "HL0510",
        title: "テクスチャのオフセットが定数でないか、範囲外です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "Sample や Load のオフセットには、コンパイル時に決まる -8 以上 7 以下の値だけを使用できます。DXC のシェーダーモデル 6.7 以降では、どの値も使用できます。",
        helpLinkUri: DocumentationLinks.For("HL0510"));

    public static DiagnosticDescriptor InvalidNodeShader { get; } = new(
        id: "HL0702",
        title: "ノードシェーダーの属性か仮引数が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ワークグラフのノードシェーダーには、[NodeLaunch] に指定した値 (broadcasting・coalescing・thread) ごとに、必要な属性と、使用できる入力の型が決められています。",
        helpLinkUri: DocumentationLinks.For("HL0702"));

    public static DiagnosticDescriptor RestrictedTypePlacement { get; } = new(
        id: "HL0405",
        title: "この場所には使用できない型です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "dx::HitObject、線形代数の行列、成分が 5 つ以上のベクトルは、定数バッファやエントリポイントの入出力などに使用できません。これらをフィールドに持つ構造体も同じです。void の変数と仮引数、リソースの sizeof、構造体の中の typedef も使用できません。",
        helpLinkUri: DocumentationLinks.For("HL0405"));

    public static DiagnosticDescriptor ConstantBufferTooLarge { get; } = new(
        id: "HL0216",
        title: "定数バッファが大きすぎます",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "定数バッファの大きさは 65536 バイト以下にする必要があります。大きな配列は StructuredBuffer か ByteAddressBuffer に移してください。",
        helpLinkUri: DocumentationLinks.For("HL0216"));

    public static DiagnosticDescriptor ObjectNotConvertible { get; } = new(
        id: "HL0512",
        title: "リソース・文字列・関数の名前を、ほかの型に変換できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "テクスチャ・バッファ・サンプラーは、同じ型の変数にだけ代入できます。数値や構造体との間は、明示的な型変換でも変換できません。文字列と関数の名前も同じです。",
        helpLinkUri: DocumentationLinks.For("HL0512"));

    public static DiagnosticDescriptor InvalidArraySize { get; } = new(
        id: "HL0406",
        title: "配列の大きさが正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "配列の大きさには、コンパイル時に決まる正の整数を指定します。大きさを省略できるのは、初期化子を書いた変数の、最初の次元だけです。",
        helpLinkUri: DocumentationLinks.For("HL0406"));

    public static DiagnosticDescriptor InvalidInitializerForm { get; } = new(
        id: "HL0407",
        title: "初期化の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "{ … } は変数の初期化子としてだけ使用できます。構造体と配列のコンストラクターと、float2 v(1, 2); の形の初期化は使用できません。",
        helpLinkUri: DocumentationLinks.For("HL0407"));

    public static DiagnosticDescriptor InvalidBaseType { get; } = new(
        id: "HL0408",
        title: "継承できない型です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "継承できるのは、構造体・クラス・インターフェイスだけです。数値・リソース・enum の型と、自分自身は継承できません。",
        helpLinkUri: DocumentationLinks.For("HL0408"));

    public static DiagnosticDescriptor InvalidStatementAttribute { get; } = new(
        id: "HL0603",
        title: "ループと分岐の属性が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[loop] と [unroll]、[branch] と [flatten] などは、同じ文に一緒に使用できません。",
        helpLinkUri: DocumentationLinks.For("HL0603"));

    public static DiagnosticDescriptor InvalidNumericLiteral { get; } = new(
        id: "HL0409",
        title: "数値リテラルの書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "接尾辞・進数・桁数のいずれかが、コンパイラの受け付けない書き方です。1f は 1.0f と書いてください。",
        helpLinkUri: DocumentationLinks.For("HL0409"));

    public static DiagnosticDescriptor ReservedName { get; } = new(
        id: "HL0410",
        title: "予約語や組み込みの型の名前を、宣言する名前に使用しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "コンパイラの予約語と組み込みの型の名前は、変数・関数・構造体などの名前に使用できません。別の名前に変更してください。",
        helpLinkUri: DocumentationLinks.For("HL0410"));

    public static DiagnosticDescriptor UnknownUnrollCount { get; } = new(
        id: "HL0604",
        title: "回数を特定できないため、[unroll] でループを展開できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "繰り返しの回数がコンパイル時に決まらないループは、[unroll] で展開できません。[unroll(n)] で最大の回数を指定するか、[unroll] を削除してください。",
        helpLinkUri: DocumentationLinks.For("HL0604"));

    public static DiagnosticDescriptor EndlessLoop { get; } = new(
        id: "HL0605",
        title: "ループが終わりません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "条件が常に真で、break も return も存在しないループは、コンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("HL0605"));

    public static DiagnosticDescriptor UnwrittenOutput { get; } = new(
        id: "HL0606",
        title: "出力に値を代入していません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "呼び出される関数の out の仮引数 (FXC) か、エントリポイントのシステム値の出力 (DXC と FXC) に、一度も値を代入しない成分が存在すると、コンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("HL0606"));

    public static DiagnosticDescriptor UninitializedOperand { get; } = new(
        id: "HL0607",
        title: "値を代入していない変数を演算に使用しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "値を一度も代入していない変数を演算に使用し、その結果を出力すると、コンパイルに失敗します。DXC では、浮動小数の演算と UAV への書き込みなどに使用した場合に失敗します。",
        helpLinkUri: DocumentationLinks.For("HL0607"));

    public static DiagnosticDescriptor PrototypeMismatch { get; } = new(
        id: "HL0411",
        title: "関数の宣言どうしが一致しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "同じ関数の宣言 (プロトタイプ) と定義で、戻り値の型か static の有無が異なるか、仮引数の既定値を後の宣言に指定すると、コンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("HL0411"));

    public static DiagnosticDescriptor AmbiguousCall { get; } = new(
        id: "HL0511",
        title: "呼び出す多重定義を 1 つに決められません",
        messageFormat: "'{0}' の呼び出しがあいまいです。{1} の優先順位が同じです{2}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "実引数の型からの変換の優先順位が同じ多重定義が複数あると、コンパイラはどれを呼び出すかを決められません。実引数を、呼び出す多重定義の型へ変換してください。",
        helpLinkUri: DocumentationLinks.For("HL0511"));

    /// <summary>呼んでいる関数の定義が、その構成には存在しない。</summary>
    /// <remarks>
    /// 「定義があるか」ではなく「その構成に定義があるか」を見る。
    /// 定義が <c>#ifdef</c> の中にあると、宣言だけを見れば揃っているように見え、
    /// シンボルを 1 つずつ有効にした木を見ても、どれかには必ず定義がある。
    /// 食い違うのは「呼ぶ側の条件」と「定義がある条件」の組み合わせであり、
    /// これは出現条件を見なければ判定できない。
    /// </remarks>
    public static DiagnosticDescriptor FunctionDefinitionNotFound { get; } = new(
        id: "CF0311",
        title: "関数の定義が見つかりません",
        messageFormat: "関数 '{0}' の定義が{1}存在しません。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "呼んでいる関数の定義が、その構成には存在しません。"
            + "宣言だけを書いて定義を #ifdef の中に置き、"
            + "条件の付け方が呼ぶ側とずれている場合に起きます。"
            + "その構成ではリンクに失敗し、シェーダーが使用できなくなります。",
        helpLinkUri: DocumentationLinks.For("CF0311"));

    /// <summary>使っている変数の宣言が、その構成には存在しない。</summary>
    /// <remarks>
    /// 関数についての <see cref="FunctionDefinitionNotFound"/> と同じことを、グローバル変数について言う。
    /// 宣言が <c>#ifdef</c> の中にだけあると、名前はどこかの構成で宣言されているので、
    /// 「宣言されていない識別子」にはならない。
    /// </remarks>
    public static DiagnosticDescriptor VariableDeclarationNotPresent { get; } = new(
        id: "CF0315",
        title: "変数の宣言がその構成に存在しません",
        messageFormat: "{1}変数 '{0}' の宣言が{2}存在しません。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "使用している変数の宣言が、その構成には存在しません。"
            + "宣言を #ifdef の中に置き、使用する側をその条件の外に書いた場合に起きます。"
            + "その構成ではコンパイルに失敗し、シェーダーが使用できなくなります。",
        helpLinkUri: DocumentationLinks.For("CF0315"));

    /// <summary>既定値のある仮引数の後ろに、既定値の無い仮引数がある。</summary>
    /// <remarks>FXC (X3044)・DXC 1.8・slangc 2026.19 (E30704) がエラーにする。</remarks>
    public static DiagnosticDescriptor MissingDefaultValue { get; } = new(
        id: "CF0316",
        title: "既定値のある仮引数の後ろに、既定値のない仮引数があります",
        messageFormat: "仮引数 '{0}' に既定値がありません。前の仮引数 '{1}' に既定値があるので、後ろの仮引数にもすべて既定値が必要です。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "関数の仮引数に既定値 (= 1.0 など) を書いた場合、その後ろの仮引数にもすべて既定値が必要です。"
            + "呼び出しで省略できるのは後ろの実引数だけだからです。FXC・DXC・slangc はコンパイルエラーにします。",
        helpLinkUri: DocumentationLinks.For("CF0316"));

    /// <summary>参照している構造体のメンバーが、その構成には存在しない。</summary>
    /// <remarks>
    /// メンバーが「あるか」ではなく「その構成にあるか」を見る。
    /// <c>#ifdef</c> で囲まれたメンバーは、条件を外れた場所からは参照できない。
    /// 1 本の木にはメンバーも参照も両方あるので、
    /// 出現条件を見なければ食い違いに気づけない。
    /// </remarks>
    public static DiagnosticDescriptor StructMemberNotPresent { get; } = new(
        id: "CF0313",
        title: "その構成に存在しない構造体メンバー",
        messageFormat: "構造体 '{0}' のメンバー '{1}' は、{2}存在しません。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "参照している構造体のメンバーが、その構成には宣言されていません。"
            + "メンバーを #ifdef で囲んだのに、"
            + "参照する側に同じ条件を付け忘れた場合に起きます。"
            + "その構成ではコンパイルに失敗し、シェーダーが使用できなくなります。",
        helpLinkUri: DocumentationLinks.For("CF0313"));

    /// <summary>実引数を仮引数の型へ変換できない。</summary>
    /// <remarks>
    /// 成分が増える向きの変換だけを見る。
    /// HLSL は成分を減らす変換 (<c>float3</c> → <c>float2</c>) を警告付きで許すが、
    /// 増やす変換は許さない。スカラーからの複製は別で、これは許される。
    /// 確実に誤りと言えるのは増える向きだけである。
    /// </remarks>
    public static DiagnosticDescriptor ArgumentNotConvertible { get; } = new(
        id: "CF0401",
        title: "実引数を仮引数の型へ変換できません",
        messageFormat: "関数 '{0}' の第 {1} 引数に {2} を指定できません (仮引数は {3})。{4}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "渡している値の成分が、仮引数の型より少なくなっています。"
            + "HLSL は成分を減らす変換は許しますが、増やす変換は許しません。"
            + "#ifdef で仮引数の型が切り替わる関数を呼んでいる場合、"
            + "片方の構成でだけ成り立たないことがあります。"
            + "その構成ではコンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("CF0401"));

    /// <summary>引数の個数が、その構成に存在するどの宣言とも合わない。</summary>
    /// <remarks>個数が合う宣言が 1 つも無いということは、その呼び出しは解決できない。定義そのものが無い場合 (CF0311) とは区別する。名前はあるが形が合っていない。</remarks>
    public static DiagnosticDescriptor ArgumentCountMismatch { get; } = new(
        id: "CF0402",
        title: "引数の個数が一致しません",
        messageFormat: "関数 '{0}' に引数を {1} 個渡していますが、{2}。{3}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "呼び出しの引数の個数が、その構成に存在するどの宣言とも合っていません。"
            + "既定値のある仮引数は省略できるものとして数えています。"
            + "その構成ではコンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("CF0402"));

    /// <summary>参照しているメンバーが存在しない。</summary>
    /// <remarks>存在しないことを言い切れる場合だけ報告する。対象がこのシェーダー自身が書いた構造体か、成分の数が分かる数値型のときに限る。取り込んだヘッダの構造体やテクスチャのメソッドには踏み込まない。</remarks>
    public static DiagnosticDescriptor MemberNotFound { get; } = new(
        id: "CF0312",
        title: "存在しないメンバー",
        messageFormat: "{0} に{1}は存在しません。{2}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "参照しているメンバーが存在しません。"
            + "構造体のメンバー名のスペルミスか、"
            + "成分の数を超えたスウィズル (float2 に対する .z など) です。"
            + "位置 (xyzw) と色 (rgba) の成分名を混ぜることもできません。"
            + "いずれもコンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("CF0312"));

    /// <summary><c>out</c> の引数に、書き戻せない式を渡している。</summary>
    /// <remarks> <c>out</c> / <c>inout</c> は呼び出し側の変数へ書き戻す。リテラルや関数の戻り値には書き戻す先が無い。</remarks>
    public static DiagnosticDescriptor ArgumentNotAssignable { get; } = new(
        id: "CF0403",
        title: "out の引数に書き戻せません",
        messageFormat: "関数 '{0}' の第 {1} 引数は {2} です。{2} 引数には変数を指定してください。{3}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "out / inout の仮引数は、呼び出し側の変数へ値を書き戻します。"
            + "リテラルや関数の戻り値のように、書き戻す先が存在しない式は渡せません。"
            + "その構成ではコンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("CF0403"));

    /// <summary>代入や初期化で、値を代入先の型へ変換できない。</summary>
    /// <remarks>判定は引数の受け渡し (CF0401) と同じである。成分が増える向きだけを誤りとする。</remarks>
    public static DiagnosticDescriptor ValueNotConvertible { get; } = new(
        id: "CF0410",
        title: "値を代入先の型へ変換できません",

        // {2} は「どの構成でそうなるか」の注記。構成によらず型が決まる場合は空になる。
        messageFormat: "{1} を {0} に変換できません。{2}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "代入や初期化において、右辺の成分数が左辺より不足しています"
            + "（例: float2 を float3 に代入）。"
            + "HLSL ではスカラー（1成分）から複数成分への拡張（全成分への複製）のみ許されており、"
            + "それ以外の成分不足はコンパイルエラーになります。",
        helpLinkUri: DocumentationLinks.For("CF0410"));

    /// <summary><c>return</c> の値が関数の戻り値の型と合わない。</summary>
    public static DiagnosticDescriptor ReturnNotConvertible { get; } = new(
        id: "CF0411",
        title: "return の値が戻り値の型と一致しません",

        // {3} は「どの構成でそうなるか」の注記。構成によらず型が決まる場合は空になる。
        messageFormat: "関数 '{0}' の戻り値は {1} ですが、{2}。{3}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "return が返している値が、関数の戻り値の型と一致しません。"
            + "成分が不足している、void の関数が値を返している、"
            + "値を返す関数が値なしで return している、のいずれかです。"
            + "いずれもコンパイルに失敗します。",
        helpLinkUri: DocumentationLinks.For("CF0411"));

    /// <summary>構成によっては、渡すときに成分が落ちる。</summary>
    /// <remarks>
    /// <para>
    /// 条件ごとに違う型で宣言した名前だけを見る。
    /// 成分を減らす変換そのものは HLSL が警告付きで通すものであり、
    /// 意図して書く場面も多い。どこでも報告すると、意図した切り捨てに埋もれて読まれなくなる。
    /// </para>
    /// <para>
    /// 条件ごとに宣言を書き分けた場合は事情が違う。
    /// 書いた本人は両方の構成を意識しているのに、
    /// 片方の構成でだけ値が黙って落ちる形になっている。
    /// 「どちらの構成でも同じように動く」という思い込みは、
    /// その構成でのみ現れる不具合として後から出てくる。
    /// </para>
    /// <para>
    /// 通るコードなので警告にとどめる。エラーにすると、
    /// 意図して切り捨てている構成を持つシェーダーがビルドできなくなる。
    /// </para>
    /// </remarks>
    public static DiagnosticDescriptor ConditionalTruncation { get; } = new(
        id: "CF0413",
        title: "一部構成で成分が切り捨てられます",
        messageFormat: "{0}、{1} は {2} です。{3} へ渡すと成分が切り捨てられます。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "同じ名前を条件ごとに違う型で宣言していて、"
            + "一部の構成でだけ成分の落ちる変換になっています。"
            + "HLSL は成分を減らす変換を警告 (X3206) 付きで通すため、コンパイルは成功します。"
            + "書き分けた構成の片方でだけ値が落ちるため、"
            + "その構成でのみ現れる不具合になります。",
        helpLinkUri: DocumentationLinks.For("CF0413"));

    /// <summary>値を返さずに関数を抜ける経路がある。</summary>
    /// <remarks>「抜けない経路がある」ことを言い切れる場合だけ報告する。知らない形の文は「抜ける」に倒して数える。そうしないと、実際には必ず返している関数を誤って指摘することになる。</remarks>
    public static DiagnosticDescriptor MissingReturn { get; } = new(
        id: "CF0501",
        title: "値を返さずに終わる経路があります",
        messageFormat: "関数 '{0}' は {1} を返しますが、値を返さない経路が存在します。{2}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "値を返す関数に、return を経由せずに末尾へ到達する経路があります。",
        helpLinkUri: DocumentationLinks.For("CF0501"));

    /// <summary>波括弧による初期化の要素の個数が合わない。</summary>
    public static DiagnosticDescriptor InitializerCountMismatch { get; } = new(
        id: "CF0412",
        title: "初期化の要素の個数が一致しません",
        messageFormat: "{0} の初期化に要素を {1} 個書いていますが、{2} 個必要です。{3}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "波括弧による初期化で、書いた要素の個数が代入先と合っていません。"
            + "ベクトルや行列では成分の数と、配列では要素の数と一致していなければなりません。"
            + "数えるのは書いた項目の個数ではなく、展開した成分の個数です。"
            + "float4 v = { float2(1, 2), 3, 4 }; は項目 3 個ですが成分 4 個なので正しい書き方です。",
        helpLinkUri: DocumentationLinks.For("CF0412"));

    /// <summary>宣言されていない識別子を使っている。</summary>
    /// <remarks>宣言をすべて把握できているときだけ働く。取り込めなかったヘッダがあると、そこにある宣言が見えないまま「宣言されていない」と言うことになる。</remarks>
    public static DiagnosticDescriptor UndeclaredIdentifier { get; } = new(
        id: "CF0310",
        title: "宣言されていない識別子です",
        messageFormat: "'{0}' は{1}宣言されていません。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "使用している名前が、変数・仮引数・関数・構造体・マクロ・"
            + "シェーダーシンボルのいずれとしても宣言されていません。"
            + "一部の構成でだけ宣言されていない場合は、その構成を添えます。"
            + "スペルミスか、宣言しているヘッダの取り込み漏れです。"
            + "取り込めなかったヘッダがある場合、この検査は行いません。",
        helpLinkUri: DocumentationLinks.For("CF0310"));

    /// <summary>同じ名前を 2 回宣言している。</summary>
    /// <remarks>
    /// <para>
    /// 同時に成り立たない条件で分けて宣言している形は報告しない。
    /// <c>#ifdef</c> の両方の分岐に同じ名前を書くのは普通の書き方であり、
    /// 1 本の木に並べたからといって二重宣言ではない。
    /// 2 つの出現条件を掛け合わせて、成り立つ構成があるときだけ報告する。
    /// </para>
    /// <para>
    /// 関数は形まで見る。
    /// HLSL は多重定義を許すので、名前が同じでも仮引数の型が違えば誤りではない。
    /// 宣言だけ (プロトタイプ) を先に書く形も正しい。
    /// 同じ形の実装が 2 つあるときだけ報告する。
    /// </para>
    /// </remarks>
    public static DiagnosticDescriptor Redeclaration { get; } = new(
        id: "CF0314",
        title: "シンボル宣言の重複",
        messageFormat: "'{0}' は {1} 行目にも宣言されています。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "同じ範囲に同じ名前の宣言が 2 つあります (FXC の X3003)。"
            + "#ifdef で分けて宣言している形は、同時に成り立つ構成があるときだけ報告します。"
            + "関数は仮引数の型まで同じで、どちらも実装を持つ場合だけ報告します。"
            + "関数の中で宣言された名前は、名前の範囲を追っていないため対象にしません。",
        helpLinkUri: DocumentationLinks.For("CF0314"));

    /// <summary>CF0314: DXC が <c>std</c> に用意する型を宣言している。</summary>
    internal static DiagnosticDescriptor BuiltInRedeclaration { get; } = new(
        id: "CF0314",
        title: Redeclaration.Title,
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: Redeclaration.Description,
        helpLinkUri: DocumentationLinks.For("CF0314"));

    /// <summary>数値型コンストラクタの引数の個数が合わない。</summary>
    /// <remarks> <c>float3(1, 2)</c> のように、成分の数と書いた値の数が合わない形。1 つだけ渡す形はスカラーの複製と切り捨てが許されるので別に扱う。</remarks>
    public static DiagnosticDescriptor ConstructorArgumentMismatch { get; } = new(
        id: "CF0404",
        title: "コンストラクタに渡す成分の数が一致しません",
        messageFormat: "{0} のコンストラクタには成分を {1} 個渡してください (渡している成分は {2} 個です)。{3}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "数値型のコンストラクタに渡した値の成分の数が、その型と合っていません。"
            + "入れ子のベクトルは平らにして数えます。"
            + "HLSL では、スカラーを 1 つだけ渡して全成分へ複製することもできません。",
        helpLinkUri: DocumentationLinks.For("CF0404"));

    /// <summary>同じレジスタを 2 つ以上の宣言が使っている。</summary>
    /// <remarks>レジスタの種類 (<c>b</c> / <c>t</c> / <c>s</c> / <c>u</c>) ごとに別の空間である。<c>b0</c> と <c>t0</c> は衝突しない。</remarks>
    public static DiagnosticDescriptor DuplicateRegister { get; } = new(
        id: "HL0211",
        title: "レジスタが重複しています",
        messageFormat: "レジスタ '{0}' は '{1}' でも使用されています。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "同じレジスタを 2 つ以上の宣言が指定しています。"
            + "どちらが使用されるかは保証されず、コンパイルに失敗します。"
            + "レジスタの番号を振り直してください。",
        helpLinkUri: DocumentationLinks.For("HL0211"));

    /// <summary>配列の添字が範囲を超えている。</summary>
    /// <remarks>添字と長さがコンパイル時に決まる場合だけ判定する。</remarks>
    public static DiagnosticDescriptor ArrayIndexOutOfBounds { get; } = new(
        id: "CF0510",
        title: "配列の添字が範囲を超えています",
        messageFormat: "'{0}' の長さは {1} ですが、要素 {2} を指定しています。{3}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "配列・ベクトル・行列の要素の数を超えた添字を指定しています。"
            + "添字は 0 始まりであることに注意してください。",
        helpLinkUri: DocumentationLinks.For("CF0510"));

    /// <summary>整数のリテラルが 32 ビットに収まらない。</summary>
    /// <remarks>字句解析ツールは値を検査しない。リテラルとして読めることだけを保証し、範囲の検査はここへ委ねている。</remarks>
    public static DiagnosticDescriptor LiteralTruncated { get; } = new(
        id: "CF0511",
        title: "整数のリテラルが 32 ビットに収まりません",
        messageFormat: "'{0}' は 32 bit に収まりません。下位 32 bit が使用されます。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "整数のリテラルが 32 ビットで表せる範囲を超えています。"
            + "上位の桁が捨てられ、書いた値とは違う値になります。"
            + "16 進・8 進・10 進のいずれも同じです。",
        helpLinkUri: DocumentationLinks.For("CF0511"));

    /// <summary>配列の仮引数に、形の合わない実引数を渡している。</summary>
    /// <remarks>配列は要素の型と長さの両方が一致していなければならない。成分を減らす変換も、長さの違う配列の受け渡しも許されない。</remarks>
    public static DiagnosticDescriptor ArrayArgumentMismatch { get; } = new(
        id: "CF0405",
        title: "関数の配列型の引数が一致しません",
        messageFormat: "関数 '{0}' の第 {1} 引数は {2} ですが、{3}。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "配列の仮引数に、形の合わない実引数を渡しています。"
            + "配列は要素の型と長さの両方が一致していなければなりません。"
            + "配列でない値を渡すこともできません。",
        helpLinkUri: DocumentationLinks.For("CF0405"));

    /// <summary>HL0345: テンプレートの関数とメソッドの、どの宣言にも当てはまらない呼び出し (HLSL 2021)。</summary>
    /// <remarks>同じ型引数に当たる実引数の型は完全に一致しなければならない。接尾辞の無い数 (<c>1.0</c>) は <c>float</c> とは別の型として推論される。DXC で確かめた。</remarks>
    public static DiagnosticDescriptor TemplateArgumentConflict { get; } = new(
        id: "HL0345",
        title: "テンプレートの関数の呼び出しに、当てはまる宣言が存在しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "template の関数を型引数を書かずに呼ぶと、型引数は実引数の型から決まります (推論)。"
            + "同じ型引数に当たる実引数の型は完全に一致しなければならず、"
            + "float と half、float3 と float のような違いがあると呼び出せません。"
            + "接尾辞が存在しない数 (1.0 / 1) は float / int とは別の型として扱われます。",
        helpLinkUri: DocumentationLinks.For("HL0345"));

    /// <summary>構造体の値に、使えない演算子を使っている。または多重定義できない演算子を定義している。</summary>
    /// <remarks>
    /// 演算子は数値型の値にしか使えない。HLSL 2021 では、構造体の中で定義した演算子だけが構造体の左辺に使える。
    /// 条件演算子は構造体を選べない。<c>++</c> / <c>--</c> / 複合代入 / <c>&lt;&lt;</c> / <c>&gt;&gt;</c> は多重定義できない。
    /// どれも DXC で確かめた。
    /// </remarks>
    public static DiagnosticDescriptor StructOperatorNotAvailable { get; } = new(
        id: "CF0406",
        title: "構造体に使用できない演算子です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "HLSL の演算子は数値型 (スカラー・ベクトル・行列) の値にしか使用できません。"
            + "HLSL 2021 では、構造体の中で operator+ などを定義すると、その構造体を左辺にして使用できます。"
            + "条件演算子 (?:) は構造体の値を選べず、++ / -- / 複合代入 (+= など) / << / >> は多重定義できません。",
        helpLinkUri: DocumentationLinks.For("CF0406"));

    /// <summary><c>for</c> の初期化で宣言した変数を、ループの外で使っている (HLSL 2021 へ移せない)。</summary>
    /// <remarks>FXC と DXC 2021 より前は通るが、DXC 2021 はエラーにする。手元の FXC / DXC 1.8 で確かめた。</remarks>
    public static DiagnosticDescriptor LoopVariableOutsideLoop { get; } = new(
        id: "HL0354",
        title: "HLSL 2021 では for の変数をループの外で使用できません",
        messageFormat: "'{0}' は for 文の初期化で宣言した変数です。HLSL 2021 ではエラーになります。",
        category: "Portability",
        defaultSeverity: DiagnosticSeverity.Info,
        description: "for (int i = 0; ...) の i は、FXC と DXC 2021 より前ではループの後でも参照できますが、HLSL 2021 では C++ と同じくループの中でだけ参照できます。"
            + "DXC の HLSL 2021 へ移すとき (Unity の DXC が 2021 になったときを含む) にエラーになるので、ループの前で宣言してください。",
        helpLinkUri: DocumentationLinks.For("HL0354"));

    /// <summary>HLSL 2021 で、ベクトルや行列に <c>&amp;&amp;</c> / <c>||</c> / <c>?:</c> を使っている。</summary>
    /// <remarks>HLSL 2021 ではこれらが短絡評価になり、スカラーにしか使えない。DXC 1.8 で確かめた。</remarks>
    public static DiagnosticDescriptor VectorLogicalOperator { get; } = new(
        id: "HL0349",
        title: "ベクトルに使用できない演算子です (HLSL 2021)",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "HLSL 2021 の && / || / ?: は短絡評価になり、スカラーにしか使用できません。"
            + "成分ごとに計算する場合は and() / or() / select() を使用してください。FXC と DXC 2021 より前は成分ごとに計算します。",
        helpLinkUri: DocumentationLinks.For("HL0349"));

    /// <summary>構造体の値を増減している (FXC では何もしない)。</summary>
    /// <remarks>
    /// FXC は構造体自身への <c>++</c> / <c>--</c> をエラーにせず、何もしないコードにする。
    /// DXC はどの版でもエラーにする (CF0406)。手元の FXC と、Unity 2022.3〜6.6 の FXC で確かめた。
    /// </remarks>
    public static DiagnosticDescriptor StructIncrementIgnored { get; } = new(
        id: "HL0348",
        title: "構造体の ++ / -- は無視されます",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        description: "FXC は構造体の値への ++ / -- をエラーにせず、何もしません。値は変わらないので、意図した計算になりません。"
            + "DXC ではエラーになります (CF0406)。メンバーごとに増減してください。",
        helpLinkUri: DocumentationLinks.For("HL0348"));

    /// <summary>enum の値を、変換できない型との間でやり取りしている。または使えない演算子を使っている (HLSL 2021)。</summary>
    /// <remarks>
    /// enum の型へ入れられるのは同じ enum の値だけである。<c>enum class</c> の値は数へ暗黙に変換されず、
    /// <c>==</c> / <c>!=</c> (同じ enum どうし) のほかに演算子を使えない。DXC で確かめた。
    /// </remarks>
    public static DiagnosticDescriptor EnumValueMismatch { get; } = new(
        id: "HL0347",
        title: "enum の値の型が一致しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "enum の型の変数や仮引数へ入れられるのは、同じ enum の値 (か、その型へ変換したもの) だけです。"
            + "数や別の enum の値は、型変換 ((Mode)1) を書かないと入れられません。"
            + "enum class の値は数へ暗黙に変換されず、== / != (同じ enum どうし) のほかに演算子を使用できません。"
            + "ふつうの enum の値は数として使用できますが、++ / -- は使用できません。",
        helpLinkUri: DocumentationLinks.For("HL0347"));

    /// <summary>HL0703: コンパイルするシェーダーモデルより新しい機能の使用。</summary>
    public static DiagnosticDescriptor NewerShaderModel { get; } = new(
        id: "HL0703",
        title: "シェーダーモデルが対応していない機能です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "組み込みの関数・メソッド・型には、使用できるシェーダーモデルの下限があります。"
            + "ターゲットのシェーダーモデルを上げるか、その機能を使用しない処理に書き換えてください。",
        helpLinkUri: DocumentationLinks.For("HL0703"));

    /// <summary>HL0215: 入出力の値に使用できない、補間の修飾子。</summary>
    public static DiagnosticDescriptor InvalidInterpolation { get; } = new(
        id: "HL0215",
        title: "この値には補間の修飾子を使用できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "整数の値は補間できないため、linear・centroid・sample・noperspective を付けられません。"
            + "SV_Position など、補間の方法が決まっているシステム値には nointerpolation を付けられません。",
        helpLinkUri: DocumentationLinks.For("HL0215"));

    /// <summary>HL0412: 成り立たない _Static_assert。</summary>
    public static DiagnosticDescriptor FailedStaticAssert { get; } = new(
        id: "HL0412",
        title: "_Static_assert の条件が成り立ちません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "_Static_assert の条件は、0 以外の値になる定数式にする必要があります。"
            + "条件が前提にしている定数か構造体を修正してください。",
        helpLinkUri: DocumentationLinks.For("HL0412"));

    /// <summary>HL0413: 初期値か定義が存在しない const の変数と静的なメンバー。</summary>
    public static DiagnosticDescriptor MissingInitialValue { get; } = new(
        id: "HL0413",
        title: "変数の初期値か定義が存在しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "FXC では、const の局所変数に初期値が、構造体の静的なメンバーに構造体の外での定義が必要です。"
            + "DXC では、ベクトルや配列の静的なメンバーを、構造体の中では初期化できません。",
        helpLinkUri: DocumentationLinks.For("HL0413"));

    /// <summary>HL0414: 使用できない場所の string と、文字列の変数の正しくない初期値。</summary>
    public static DiagnosticDescriptor StringNotAvailable { get; } = new(
        id: "HL0414",
        title: "string をこの場所では使用できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "DXC で string を使用できるのは、グローバル変数だけです。関数の戻り値と配列には使用できません。",
        helpLinkUri: DocumentationLinks.For("HL0414"));

    /// <summary>HL0415: DXR のサブオブジェクトの、正しくない宣言。</summary>
    public static DiagnosticDescriptor InvalidSubobject { get; } = new(
        id: "HL0415",
        title: "サブオブジェクトの宣言が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "GlobalRootSignature・TriangleHitGroup などのサブオブジェクトはグローバルに宣言し、{ } の中に決まった数の値を書く必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0415"));

    /// <summary>HL0416: ビットフィールドの、正しくない宣言。</summary>
    public static DiagnosticDescriptor InvalidBitfield { get; } = new(
        id: "HL0416",
        title: "ビットフィールドの宣言が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ビットフィールドは、構造体のスカラーの整数のメンバーにだけ使用できます。ビット数は、型のビット数以下にする必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0416"));

    /// <summary>HL0513: Interlocked の関数の対象にできない値。</summary>
    public static DiagnosticDescriptor InvalidInterlockedTarget { get; } = new(
        id: "HL0513",
        title: "Interlocked の関数の対象にできない値です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "Interlocked の関数の対象には、groupshared の変数か、RWStructuredBuffer・RWByteAddressBuffer・要素がスカラーの型付きのバッファとテクスチャの要素を使用します。",
        helpLinkUri: DocumentationLinks.For("HL0513"));

    /// <summary>HL0417: HLSL 202x の const のメソッドと const の値の、正しくない使い方。</summary>
    public static DiagnosticDescriptor ConstMethodMisuse { get; } = new(
        id: "HL0417",
        title: "const のメソッドか const の値の使い方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "HLSL 202x では、const の値と定数バッファの値から呼び出せるのは、const のメソッドだけです。const のメソッドの中では、mutable でないメンバーに書き込めません。",
        helpLinkUri: DocumentationLinks.For("HL0417"));

    /// <summary>HL0419: 列挙子の値の誤りと、列挙型の値を使用できない場所。</summary>
    public static DiagnosticDescriptor InvalidEnumUse { get; } = new(
        id: "HL0419",
        title: "列挙型の使い方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "列挙子の値には、コンパイル時に決まる整数を指定します。enum class の値は整数に暗黙に変換されないため、添字と配列の大きさに使用できません。case の値は、switch の値と同じ列挙型にします。",
        helpLinkUri: DocumentationLinks.For("HL0419"));

    /// <summary>HL0610: switch の本体と case の値、break・continue の場所の誤り。</summary>
    public static DiagnosticDescriptor InvalidSwitchStatement { get; } = new(
        id: "HL0610",
        title: "switch・break・continue の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "case の値には、重複しない整数の定数を指定します。break はループか switch の中に、continue はループの中に書きます。FXC では、文を書いた case を break か return で終える必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0610"));

    /// <summary>HL0420: 変数の呼び出しと、値の代わりに使用した関数・型・定数バッファの名前。</summary>
    public static DiagnosticDescriptor InvalidNameUse { get; } = new(
        id: "HL0420",
        title: "変数・関数・型・定数バッファの名前の使い方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "変数は呼び出せません。関数・型・定数バッファの名前は、値として使用できません。",
        helpLinkUri: DocumentationLinks.For("HL0420"));

    /// <summary>HL0611: 型付きの書き込み可能なリソースの要素の、一部の成分だけへの書き込み。</summary>
    public static DiagnosticDescriptor PartialElementWrite { get; } = new(
        id: "HL0611",
        title: "リソースの要素の一部の成分だけを書き込んでいます",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "FXC では、RWTexture2D<float4> や RWBuffer<float4> などの要素に、すべての成分を一度に書き込む必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0611"));

    /// <summary>HL0612: 実行時に決まる添字での、ベクトルと行列の成分への書き込み。</summary>
    public static DiagnosticDescriptor RuntimeComponentWrite { get; } = new(
        id: "HL0612",
        title: "実行時に決まる添字で、ベクトルか行列の成分に書き込んでいます",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "FXC では、ベクトルの成分と行列の行に書き込む添字は、コンパイル時に決まる必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0612"));

    /// <summary>HL0217: ルート署名の文字列の誤り。</summary>
    public static DiagnosticDescriptor InvalidRootSignature { get; } = new(
        id: "HL0217",
        title: "ルート署名の文字列が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[RootSignature(\"…\")] と GlobalRootSignature・LocalRootSignature の文字列は、コンパイラがルート署名の文法に従って解析します。",
        helpLinkUri: DocumentationLinks.For("HL0217"));

    /// <summary>HL0218: ルート署名に含まれないリソースの使用。</summary>
    public static DiagnosticDescriptor ResourceNotInRootSignature { get; } = new(
        id: "HL0218",
        title: "使用するリソースが、ルート署名に含まれていません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "エントリポイントが使用するすべての定数バッファ・リソース・サンプラーを、[RootSignature(\"…\")] で参照できる必要があります。",
        helpLinkUri: DocumentationLinks.For("HL0218"));

    /// <summary>HL0421: ライブラリで使用できない static のグローバル変数。</summary>
    public static DiagnosticDescriptor LibraryStatic { get; } = new(
        id: "HL0421",
        title: "ライブラリで使用できない static のグローバル変数です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ライブラリ (lib_6_x) のエクスポートする関数は、static のリソースを使用できません。static のグローバル変数の初期値では、定義が存在しない関数を呼び出せません。",
        helpLinkUri: DocumentationLinks.For("HL0421"));

    /// <summary>HL0422: テンプレートの引数の数か種類の誤り。</summary>
    public static DiagnosticDescriptor InvalidTemplateArgument { get; } = new(
        id: "HL0422",
        title: "テンプレートの引数が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "テンプレートの引数の数と、型と値の種類は、template<…> の仮引数と一致する必要があります。値には、コンパイル時に決まる整数か列挙子を指定します。",
        helpLinkUri: DocumentationLinks.For("HL0422"));

    /// <summary>HL0423: テンプレートの引数によって決まる型の前の、typename の不足。</summary>
    public static DiagnosticDescriptor MissingTypename { get; } = new(
        id: "HL0423",
        title: "型の名前の前に typename が必要です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "T::type や G<T>::type のように、テンプレートの引数によって決まる型の中の型には、前に typename を付ける必要があります。付けない場合、DXC は値の名前とみなします。",
        helpLinkUri: DocumentationLinks.For("HL0423"));

    /// <summary>HL0424: FXC か DXC が、異常終了するか、命令に変換できずに失敗する書き方。</summary>
    public static DiagnosticDescriptor CompilerFailure { get; } = new(
        id: "HL0424",
        title: "コンパイラがコンパイルに失敗する書き方です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "HLSL の規則には反していませんが、FXC か DXC が、異常終了するか、命令に変換できずに失敗する書き方です。Unity と Unreal Engine では、エンジンに付属する DXC のバージョンに合わせて検査します。",
        helpLinkUri: DocumentationLinks.For("HL0424"));

    /// <summary>HL0613: すべてのスレッドによる、同じ位置への異なる値の書き込み。</summary>
    public static DiagnosticDescriptor SharedWriteRace { get; } = new(
        id: "HL0613",
        title: "すべてのスレッドが、同じ位置に異なる値を書き込みます",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "コンピュートシェーダーの複数のスレッドが、共有するリソースか groupshared の変数の同じ位置に、異なる値を書き込みます。結果が定まらないため、FXC はエラーにします。",
        helpLinkUri: DocumentationLinks.For("HL0613"));

    /// <summary>HL0704: 関数の属性の、正しくない引数と、付けられない場所。</summary>
    public static DiagnosticDescriptor InvalidFunctionAttribute { get; } = new(
        id: "HL0704",
        title: "関数の属性の引数か、属性を付ける場所が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[numthreads]・[domain]・[maxvertexcount]・[clipplanes] などの属性には、決められた数と種類の引数を指定し、関数にだけ付けます。",
        helpLinkUri: DocumentationLinks.For("HL0704"));

    /// <summary>HL0705: ワークグラフのノードのレコードと出力に存在しない、メソッド・メンバー・添字の使用。</summary>
    public static DiagnosticDescriptor InvalidNodeObjectAccess { get; } = new(
        id: "HL0705",
        title: "ノードのレコードか出力に存在しないメンバーを使用しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ワークグラフのノードの入力と出力で使用できるメソッドと添字は、型によって決まっています。レコードのメンバーは、Get() か添字で取得したレコードから参照します。",
        helpLinkUri: DocumentationLinks.For("HL0705"));

    /// <summary>HL0418: auto の、使用できない場所と、型を推論できない値。</summary>
    public static DiagnosticDescriptor InvalidAutoType { get; } = new(
        id: "HL0418",
        title: "auto を使用できない場所か、型を推論できない値です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "auto (HLSL 202x) は、初期値を持つ変数と、関数の戻り値の型にだけ使用できます。文字列、サブオブジェクト、初期化リストなどからは型を推論できません。",
        helpLinkUri: DocumentationLinks.For("HL0418"));

    /// <summary>HL0706: Barrier と RayQuery の、正しくないフラグの組み合わせと、ステージで指定できないフラグ。</summary>
    public static DiagnosticDescriptor InvalidBarrier { get; } = new(
        id: "HL0706",
        title: "Barrier か RayQuery のフラグが正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "Barrier (シェーダーモデル 6.8) に指定できるメモリの種類と同期の範囲の組み合わせは、決まっています。スレッドグループを持たないステージでは、グループの同期とグループの範囲を指定できません。RayQuery に RAY_FLAG_FORCE_OMM_2_STATE を指定するには、RAYQUERY_FLAG_ALLOW_OPACITY_MICROMAPS が必要です。",
        helpLinkUri: DocumentationLinks.For("HL0706"));

    /// <summary>HL0609: 同じバッファのカウンターの、増加と減少の両方の使用。</summary>
    public static DiagnosticDescriptor MixedCounterDirection { get; } = new(
        id: "HL0609",
        title: "カウンターの増加と減少を、同じシェーダーで使用しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "1 つのシェーダーでは、同じ RWStructuredBuffer の IncrementCounter と DecrementCounter のうち、片方だけを使用できます。",
        helpLinkUri: DocumentationLinks.For("HL0609"));
}
