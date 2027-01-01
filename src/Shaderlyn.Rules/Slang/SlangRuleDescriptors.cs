using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang にしか無いルール (SG) の定義。</summary>
/// <remarks>どれも slangc 2026.19 が誤りにするもので、slangc に読ませて確かめた。番号は、同じ種類の GLSL のルール (GL) にそろえる。</remarks>
internal static class SlangRuleDescriptors
{
    private const string CorrectnessCategory = "Correctness";

    /// <summary>リテラルの書き方が正しくない。</summary>
    public static DiagnosticDescriptor InvalidLiteral { get; } = new(
        id: "SG0004",
        title: "リテラルの書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "文字や文字列のリテラルに使用できないエスケープ (\\q、桁の不足している \\u など) を書いているか、文字のリテラルの中身がちょうど 1 文字でないか、"
            + "64 ビットの整数に収まらない整数のリテラルを書いています。slangc は字句の誤り (E10001・E10007・E10008・E10009・E10012・E10013) にします。",
        helpLinkUri: DocumentationLinks.For("SG0004"));

    /// <summary>UTF-8 として読めないバイト。</summary>
    public static DiagnosticDescriptor InvalidUtf8 { get; } = new(
        id: "SG0005",
        title: "UTF-8 として認識できないバイトがあります",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ファイルに、UTF-8 として認識できないバイトの並びがあります (Shift_JIS や Latin-1 で保存したファイルなど)。コメントの中も含みます。"
            + "slangc はソースを UTF-8 として扱うため、字句の誤り (E10006) にします。",
        helpLinkUri: DocumentationLinks.For("SG0005"));

    /// <summary>その場所に書けない宣言。</summary>
    public static DiagnosticDescriptor DeclarationNotAllowed { get; } = new(
        id: "SG0101",
        title: "この宣言はここに書けません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "型を書く位置 (仮引数・戻り値・型引数・typealias・as / is など) に構造体を定義しているか、"
            + "その入れ物の中に書けない宣言 (構造体の中の namespace・extension・interface、インターフェイスの中の enum・struct、"
            + "ファイルの直下の __init・associatedtype、関数の中の関数の定義、extension とインターフェイスの中の static でないフィールドなど) を書いているか、"
            + "extension のジェネリックの仮引数に既定値を書いているか、名前が存在しない enum class か、型と extension の中の演算子 (operator() を除く) か、インターフェイスの __init と property の要件の本体か、浮動小数点数の static const の要件か、[COM] のインターフェイスの associatedtype を書いています。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0101"));

    /// <summary>修飾子をその宣言に書けない。</summary>
    public static DiagnosticDescriptor ModifierNotAllowed { get; } = new(
        id: "SG0102",
        title: "この修飾子はここに書けません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "関数の外の static が存在しない const か constexpr の変数、初期値を書いた uniform の変数、局所変数の groupshared、"
            + "構造体のフィールドの __ref / __constref を書いているか、同じ修飾子・1 つしか書けない属性 ([numthreads] など) を 2 度書いているか、"
            + "可視性 (public・internal・private) を 2 つ書いているか、初期値を書いた groupshared、ポインターの coherent / globallycoherent / constexpr、typedef の volatile、"
            + "static の特殊化定数、push constant でもある特殊化定数、標準のモジュールにだけ書ける修飾子 (__magic_type など)、インターフェイスの要件でない関数の [MaybeDifferentiable]、インターフェイスの要件の [TreatAsDifferentiable] を書いています。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0102"));

    /// <summary>レジスタの書き方が正しくないか、種類が資源の型と合わない。</summary>
    public static DiagnosticDescriptor RegisterMismatch { get; } = new(
        id: "SG0103",
        title: "レジスタの書き方か種類が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "register(…) の種類 (t・u・s・b) が、資源の型と合いません。t は読み取り専用の資源 (Texture2D・StructuredBuffer など)、u は書ける資源 (RW…)、"
            + "s はサンプラー、b は定数バッファーです。番号が存在しない register(t)、2 つ目が space でない register(s0, s1)、番号が存在しない space も報告します。slangc はコンパイルの誤り (E31222・E39008・E39009・E39010) にします。",
        helpLinkUri: DocumentationLinks.For("SG0103"));

    /// <summary>形の合わない値どうしの演算子。</summary>
    public static DiagnosticDescriptor WrongOperandTypes { get; } = new(
        id: "SG0301",
        title: "この型には演算子を使用できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "組み込みの演算子 (算術・比較・ビット・シフト・&& / ||) か複合代入を、形 (ベクトルの長さ、行列の行と列) の違う値どうしに使用しています。"
            + "HLSL は短い方に切り詰めますが、Slang は組み込みの演算子が見つからないので、slangc はコンパイルの誤りにします。"
            + "ビット演算とシフト (& | ^ ~ << >>) を浮動小数の値に使用しているものと、演算子を定義していない構造体の値に組み込みの演算子を使用しているもの、?: の 2 つの枝の型が合わないもの、ポインターでない構造体の値への ->、スカラーの値への添字、関数の名前の sizeof、関わりがない具体的な型どうしの is / as、as の右のインターフェイス、制約が存在しないジェネリックの型の値の is (右がインターフェイス) と算術の演算子、並べ方の型でない sizeof の 2 つ目、大きさの違う型どうしの bit_cast とインターフェイスの型への bit_cast も報告します。",
        helpLinkUri: DocumentationLinks.For("SG0301"));

    /// <summary>書き換えられないメソッドの中で、フィールドに書き込んだ。</summary>
    public static DiagnosticDescriptor NotWritable { get; } = new(
        id: "SG0309",
        title: "書き込めない値です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[mutating] を付けていない構造体 (かクラス) のメソッドの中で、自分のフィールドに代入しているか、++ / -- か複合代入で書き換えています。"
            + "Slang のメソッドは既定で自分を書き換えられないので、slangc はコンパイルの誤り (E30011・E30047) にします。"
            + "読み取り専用の資源 (StructuredBuffer・Texture2D など) の要素への書き込み (Interlocked の書き込み先・out の実引数・& を含む) も報告します。Access::Read のポインターの指す先、get だけの property、GLSL の書き方の readonly の buffer と画像への書き込みも報告します。",
        helpLinkUri: DocumentationLinks.For("SG0309"));

    /// <summary>条件がスカラーでない。</summary>
    public static DiagnosticDescriptor ScalarConditionExpected { get; } = new(
        id: "SG0311",
        title: "条件にはスカラーの値が必要です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "if・while・for・do の条件にベクトル・行列・構造体・資源の型の値を書いているか、?: の条件か ! の値に構造体・資源の型の値を書いています。"
            + "条件にできるのはスカラー (bool・int など) だけなので、slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0311"));

    /// <summary>static const の初期値が定数式でない。</summary>
    public static DiagnosticDescriptor StaticConstNotConstant { get; } = new(
        id: "SG0316",
        title: "static const の初期値には定数式が必要です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "関数の外の static const の初期値に、uniform・定数バッファーのメンバー・関数の外の変数の値か、利用者の関数やメソッドの呼び出しを使用しています。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0316"));

    /// <summary>配列にできない型の配列。</summary>
    public static DiagnosticDescriptor ArrayOfNonAddressable { get; } = new(
        id: "SG0403",
        title: "この型の配列は作れません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ParameterBlock・大きさを決めない配列 (x[])・それを含む構造体の配列を宣言しています。それらはアドレスを持たない型なので、配列にできません。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0403"));

    /// <summary>資源を包めない型に資源を入れた。</summary>
    public static DiagnosticDescriptor ResourceInContainer { get; } = new(
        id: "SG0404",
        title: "この型は資源を包めません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "StructuredBuffer (RW・Append・Consume を含む) か Optional の型引数に、資源の型 (テクスチャ・サンプラー・バッファー・ParameterBlock・ConstantBuffer) か、"
            + "それをメンバーに持つ構造体を書いています。slangc はコンパイルの誤り (E38204・E30902) にします。",
        helpLinkUri: DocumentationLinks.For("SG0404"));

    /// <summary>フィールドにできない型。</summary>
    public static DiagnosticDescriptor ReferenceField { get; } = new(
        id: "SG0406",
        title: "この型はフィールドにできません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "構造体のフィールドの型に、参照の型 (Ref<T>・RefParam<T>・BorrowInParam<T>・OutParam<T>・BorrowInOutParam<T>) を書いています。"
            + "参照は値を持たないので、slangc はコンパイルの誤り (E30030) にします。",
        helpLinkUri: DocumentationLinks.For("SG0406"));

    /// <summary>テクスチャの要素にできない型。</summary>
    public static DiagnosticDescriptor InvalidTexelType { get; } = new(
        id: "SG0405",
        title: "テクスチャの要素にできない型です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "テクスチャ (Texture2D・RWTexture2D・Sampler2D など) か型付きバッファー (Buffer・RWBuffer) の要素の型に、行列・構造体・bool・資源の型を書いています。"
            + "要素にできるのは bool でないスカラーとベクトル (ITexelElement) だけなので、slangc はコンパイルの誤り (E38029) にします。",
        helpLinkUri: DocumentationLinks.For("SG0405"));

    /// <summary>[NoDiscard] の関数の戻り値を捨てた。</summary>
    public static DiagnosticDescriptor DiscardedResult { get; } = new(
        id: "SG0338",
        title: "戻り値を使用しなければならない関数です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[NoDiscard] を書いた関数・メソッドの戻り値を捨てています (文として呼ぶ、for の更新の式、括弧・?: の枝・&& と || の右に書いて捨てる)。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0338"));

    /// <summary>取り除かれた宣言を使った。</summary>
    public static DiagnosticDescriptor RemovedDeclaration { get; } = new(
        id: "SG0341",
        title: "取り除かれた宣言を使用しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[RemovedSince(バージョン, \"説明\")] を書いた宣言を使用しています。そのバージョンの言語 (#language slang 2026 など。書かなければ 2025) から取り除かれたので、slangc はコンパイルの誤りにします。"
            + "言語のバージョン 2026 で取り除かれた書き方 (ベクトルを含んで成分が不足している値の作成と並び。float4(v.xy, 1)) も報告します。",
        helpLinkUri: DocumentationLinks.For("SG0341"));

    /// <summary>インターフェイスの適合が循環している。</summary>
    public static DiagnosticDescriptor CyclicConformance { get; } = new(
        id: "SG0342",
        title: "インターフェイスの適合が循環しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "インターフェイスに適合する構造体のフィールドに、たどると同じインターフェイスへ戻るインターフェイス型の値があります。"
            + "動的なディスパッチでは値の大きさが決まらないので、slangc はコンパイルの誤り (E41002・E41003) にします。"
            + "エントリポイントから届くコードで、その構造体の値をインターフェイスの型かジェネリックの型の仮引数へ渡している場合に報告します。",
        helpLinkUri: DocumentationLinks.For("SG0342"));

    /// <summary>アクセスできない宣言を使った。</summary>
    public static DiagnosticDescriptor NotAccessible { get; } = new(
        id: "SG0401",
        title: "その宣言にはアクセスできません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "構造体の private のメンバー (フィールド・メソッド) をその構造体の外から使用しているか、import した別のモジュールの public でない宣言 (書かなければ internal) を使用しています。"
            + "private のメンバーはその構造体 (と中の構造体) の中で、internal の宣言はそのモジュールの中でだけ使用できます。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0401"));

    /// <summary>可視性の書き方が正しくない。</summary>
    public static DiagnosticDescriptor InvalidVisibility { get; } = new(
        id: "SG0402",
        title: "可視性の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "関数の外の宣言を private にしているか (private は型のメンバーにだけ書けます)、public でない構造体のメンバーを public にしているか、"
            + "public の宣言 (関数・変数・typealias・public の構造体の public のメンバー) が public でない型を使用しています。slangc はコンパイルの誤り (E30603・E30601・E30604) にします。",
        helpLinkUri: DocumentationLinks.For("SG0402"));

    /// <summary>定数の初期値が、自分自身に依っている。</summary>
    public static DiagnosticDescriptor CyclicConstant { get; } = new(
        id: "SG0317",
        title: "定数の初期値が自分自身に依っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "static const の初期値が、直接か、ほかの static const を通して自分自身の値を使用しているか、ジェネリックの型の別の特殊化の同じ定数をたどり続けます (Loop<x + 1>::value)。値が決まらないので、slangc はコンパイルの誤り (E39998 など) にします。",
        helpLinkUri: DocumentationLinks.For("SG0317"));

    /// <summary>switch と break / continue の書き方の誤り。</summary>
    public static DiagnosticDescriptor SwitchStatement { get; } = new(
        id: "SG0321",
        title: "switch と break / continue の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "case か default を switch の本体の直下でない場所 (switch の外、case の中の { } の中) に書いているか、"
            + "break をループと switch の外に、continue をループの外に書いているか、1 つの switch に default を 2 つ、同じ値の case を 2 つ書いているか、"
            + "switch の値が整数でも列挙型でもないか、case の値が定数でないか、switch の値の型に変換できません。slangc はコンパイルの誤り (E30003・E30004・E30019・E30602・E30605・E30607・E39999) にします。",
        helpLinkUri: DocumentationLinks.For("SG0321"));

    /// <summary>属性の値が正しくない。</summary>
    public static DiagnosticDescriptor InvalidAttributeValue { get; } = new(
        id: "SG0304",
        title: "属性の値が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[numthreads] に 1 より小さい値を、[WaveSize] に 4 から 128 までの 2 の累乗でない値を、[COM] に GUID でない文字列を、"
            + "[RemovedSince] に -1 から 9999 の外のバージョンを書いているか、[DerivativeGroupLinear] / [DerivativeGroupQuad] の [numthreads] のスレッドの数が合いません。"
            + "属性の引数の数と種類が正しくない場合も報告します。"
            + "slangc はコンパイルの誤り (E31001・E31102・E31103・E31123・E31209・E31211・E31210 など) にします。",
        helpLinkUri: DocumentationLinks.For("SG0304"));

    /// <summary>初期値の無い static const。</summary>
    public static DiagnosticDescriptor StaticConstWithoutInitializer { get; } = new(
        id: "SG0318",
        title: "static const には初期値が必要です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "関数の外か構造体の static const の変数に、初期値を書いていません。slangc はコンパイルの誤り (E31225) にします。"
            + "インターフェイスの要件 (static const int N;) と extern の変数は除きます。",
        helpLinkUri: DocumentationLinks.For("SG0318"));

    /// <summary>その宣言に使えない型。</summary>
    public static DiagnosticDescriptor InvalidDeclarationType { get; } = new(
        id: "SG0407",
        title: "この宣言には使用できない型です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "変数の型に void を、ビットフィールドに整数でない型か型の幅を超える幅を、列挙型の基の型に整数でない型を、"
            + "特殊化定数にスカラーでも列挙型でもない型を使用しているか、構造体がフィールドを通して自分を値として含んでいるか、スレッドの番号 (SV_DispatchThreadID など) の仮引数の型が整数の 1 から 3 個の成分でないか、vector の要素にスカラーでない型を使用しているか、"
            + "エントリポイントの入力と出力に受け渡せない型 (Atomic・DifferentialPair、ほかのステージの OutputVertices やストリーム、5 以上の大きさの行列など) を使用しています。"
            + "slangc はコンパイルの誤り (E30009・E31300・E31301・E32000・E31218・E41001・E38011・E38012・E38024・E38050・E38203・E39028) にします。",
        helpLinkUri: DocumentationLinks.For("SG0407"));

    /// <summary>大きさの決まらない型の使い方の誤り。</summary>
    public static DiagnosticDescriptor UnsizedType { get; } = new(
        id: "SG0308",
        title: "大きさの決まらない型はここに使用できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "大きさを書かない配列 (int a[]) か、それを最後のフィールドに持つ構造体を、使用できない場所に使用しています。"
            + "構造体の最後でないフィールド、ほかの構造体のフィールド、局所変数 (初期値が存在しないもの)、StructuredBuffer の要素、定数バッファーのメンバーには使用できません。"
            + "slangc はコンパイルの誤り (E30070・E30071・E30072・E30031・E31215) にします。",
        helpLinkUri: DocumentationLinks.For("SG0308"));

    /// <summary>static の関数から、static でないメンバーを使っている。</summary>
    public static DiagnosticDescriptor NonStaticMemberFromStatic { get; } = new(
        id: "SG0344",
        title: "static でないメンバーは値から使用してください",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "static のメソッドの中で this か、修飾しない static でないメソッドやフィールドを使用しているか、型の名前から static でないフィールドを使用しています (Color.Red の Color が構造体)。"
            + "static のメソッドと型には、そのメンバーを持つ値がありません。slangc はコンパイルの誤り (E30100・E30120) にします。",
        helpLinkUri: DocumentationLinks.For("SG0344"));

    /// <summary>throw と try の書き方の誤り。</summary>
    public static DiagnosticDescriptor ErrorHandling { get; } = new(
        id: "SG0345",
        title: "throw と try の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "throws を書いていない関数に、catch で受けない throw か try を書いているか、defer の中に catch で受けない throw か try を書いているか、"
            + "関数の throws の列挙型と違う列挙型の値を throw しているか、defer の中から外へ return・break・continue で移動しています。slangc はコンパイルの誤り (E30108・E30110・E30093・E30113・E30114・E30115・E30116) にします。",
        helpLinkUri: DocumentationLinks.For("SG0345"));

    /// <summary>new を書かない class の作成。</summary>
    public static DiagnosticDescriptor ClassWithoutNew { get; } = new(
        id: "SG0346",
        title: "class の値は new で作ってください",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "class の値を、new を書かずに作っています (MyClass()・(MyClass)4)。class は参照の型なので、slangc は new で作るものとしてコンパイルの誤り (E30066) にします。",
        helpLinkUri: DocumentationLinks.For("SG0346"));

    /// <summary>継承と override の書き方の誤り。</summary>
    public static DiagnosticDescriptor InheritanceAndOverride { get; } = new(
        id: "SG0347",
        title: "継承と override の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "構造体が 2 つ以上の構造体を継承しているか、基底の構造体を継承の並びの最初に書いていないか、"
            + "インターフェイスの既定の実装を置き換えるメソッドに override を書いていないか、基底に当たるメソッドが存在しないメソッドに override を書いているか、構造体が class を、class が構造体を、#lang 2026 の構造体が構造体を継承しているか、"
            + "インターフェイスの要件に override を書いているか、継承の並びに組み込みの型か列挙型を書いているか、継承が自分自身に戻っているか、[COM] のインターフェイスを構造体や [COM] でないインターフェイスが継承しています。"
            + "slangc はコンパイルの誤り (E30820・E30853・E30854・E30810〜E30814・E30831・E30312・E31124・E31126 など) にします。",
        helpLinkUri: DocumentationLinks.For("SG0347"));

    /// <summary>property と __subscript の書き方の誤り。</summary>
    public static DiagnosticDescriptor AccessorForm { get; } = new(
        id: "SG0348",
        title: "property と __subscript の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "__subscript に -> で戻り値の型を書いていないか、property の get に仮引数を、set に 2 つ以上の仮引数か property と違う型の仮引数を、"
            + "accessor に型が存在しない仮引数を書いているか、インターフェイスの property や __subscript の accessor の片方だけに既定の実装を書いています。slangc はコンパイルの誤り (E30901・E31112・E31108・E31109・E30621・E30318) にします。",
        helpLinkUri: DocumentationLinks.For("SG0348"));

    /// <summary>ジェネリックの制約を満たさない型引数。</summary>
    public static DiagnosticDescriptor ConstraintNotSatisfied { get; } = new(
        id: "SG0349",
        title: "型引数がジェネリックの制約を満たしません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ジェネリックの関数か型の型の仮引数に、制約 (<T : IFoo>・where T : IFoo) のインターフェイスに適合しない型を渡しています。"
            + "型が適合するのは、継承の並びか extension にそのインターフェイス (かそれを継承したインターフェイス) を書いたときだけです (基底の構造体の適合は受け継ぎません)。"
            + "where T == int・where int(T)・関連型の制約 (where T.Element : I)・__constraint A == This を満たさない型と、どの型か決まらないインターフェイスの型の値による特殊化、"
            + "標準ライブラリのジェネリックの型の制約 (DescriptorHandle<T : IOpaqueDescriptor>) に合わない型引数も報告します。"
            + "slangc はコンパイルの誤り (E38029・E30440・E33180) にします。",
        helpLinkUri: DocumentationLinks.For("SG0349"));

    /// <summary>微分する関数の、繰り返しの回数を決められないループと、展開できない [ForceUnroll] のループ。</summary>
    public static DiagnosticDescriptor LoopNeedsIterationCount { get; } = new(
        id: "SG0350",
        title: "ループの繰り返しの回数を決められません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[Differentiable]・[ForwardDifferentiable]・[BackwardDifferentiable] の関数の中に、繰り返しの回数を決められないループ (while・do、変数を定数と比較して定数ずつ増減する形でない for、"
            + "本体でその変数を書き換える for) を、[MaxIters(n)] も [ForceUnroll] も付けずに書いています。微分のためにループの回数が必要なので、slangc はコンパイルの誤り (E30510) にします。"
            + "[ForceUnroll] のループの回数が決まらないもの (条件で比較する値が uniform やエントリポイントの仮引数、回数が負の数) も、展開できないので誤り (E40020) です。",
        helpLinkUri: DocumentationLinks.For("SG0350"));

    /// <summary>初期化子の並びが型に合わない。</summary>
    public static DiagnosticDescriptor InitializerListMismatch { get; } = new(
        id: "SG0351",
        title: "初期化子の並びがこの型に合いません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "初期化子の並び ({ … }) が、その型に合いません。__init を書いた構造体では並びが __init の呼び出しになるので、要素の数を受け取る __init が必要です。"
            + "__init を持つ構造体を継承した構造体と、資源の型の変数には並びを使用できません。資源の型のフィールドは、並びで埋めなければなりません。"
            + "slangc はコンパイルの誤り (E30513・E39999) にします。",
        helpLinkUri: DocumentationLinks.For("SG0351"));

    /// <summary>コンパイル時の定数でなければならない実引数。</summary>
    public static DiagnosticDescriptor ArgumentMustBeConstant { get; } = new(
        id: "SG0352",
        title: "この実引数はコンパイル時の定数でなければなりません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "テクスチャの Sample・SampleLevel・SampleGrad・Load などの offset の実引数か、ByteAddressBuffer の LoadAligned・Store のアラインメントの実引数に、定数でない値 (定数バッファーのメンバー、uniform、ループの変数、代入し直す局所変数、エントリポイントの仮引数) を使用しています。"
            + "offset は命令に埋め込むので、slangc はコンパイルの誤り (E40012) にします。__floatAsInt の実引数も、浮動小数のリテラルでなければなりません (E30084・E30085)。",
        helpLinkUri: DocumentationLinks.For("SG0352"));

    /// <summary>構文の誤りのあるモジュールの import。</summary>
    public static DiagnosticDescriptor ModuleHasErrors { get; } = new(
        id: "SG0353",
        title: "取り込んだモジュールに誤りがあります",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "import したモジュール (それがたどって取り込んだモジュールを含む) に構文の誤りがあります。slangc はそのモジュールを読み込めないため、import の行もコンパイルの誤り (E39999) にします。",
        helpLinkUri: DocumentationLinks.For("SG0353"));

    /// <summary>空でありうる値の並びの使い方。</summary>
    public static DiagnosticDescriptor PackMayBeEmpty { get; } = new(
        id: "SG0354",
        title: "空でありうる並びには使用できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "where nonempty(T) が存在しない可変長の型の仮引数 (each T) に __first・__last を使用しているか、where nonempty(…) を求める関数へ空でありうる並びか空の型引数を渡しているか、"
            + "nonempty の制約を optional にしているか、countof(…) の制約の書き方 (== と左の countof(…)・この宣言の並び・定数の右辺) が正しくないか、型引数の数と並びの数が合いません。"
            + "nonempty を求める並びが空になる実引数の呼び出しも報告します。"
            + "slangc はコンパイルの誤り (E30411・E30412・E30415・E30440・E30430～E30437) にします。",
        helpLinkUri: DocumentationLinks.For("SG0354"));

    /// <summary>ラムダ式の書き方の誤り。</summary>
    public static DiagnosticDescriptor LambdaForm { get; } = new(
        id: "SG0355",
        title: "ラムダ式の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "戻り値の型を書かないラムダ式が、型の違う値 (整数と浮動小数) を返しているか、コピーできない型 (RayQuery・HitObject) の変数を取り込んでいます。"
            + "slangc はコンパイルの誤り (E30111・E30112) にします。",
        helpLinkUri: DocumentationLinks.For("SG0355"));

    /// <summary>アドレスを取れない値。</summary>
    public static DiagnosticDescriptor AddressNotTakable { get; } = new(
        id: "SG0356",
        title: "この値のアドレスは取れません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "読み取り専用の資源 (StructuredBuffer・Texture など) の要素のアドレスを &x か __getAddress(x) で取っているか、GPU のコンパイル先で局所変数か仮引数のアドレスを __getAddress で取っています。"
            + "slangc はコンパイルの誤り (E30079・E31160) にします。",
        helpLinkUri: DocumentationLinks.For("SG0356"));

    /// <summary>配列の大きさの式の誤り。</summary>
    public static DiagnosticDescriptor InvalidArraySize { get; } = new(
        id: "SG0357",
        title: "配列の大きさが正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "配列の大きさの式が 0 で割っているか、配列の大きさを負の数にしています。slangc はコンパイルの誤り (E30002・E30025) にします。",
        helpLinkUri: DocumentationLinks.For("SG0357"));

    /// <summary>ジェネリックの仮引数の書き方の誤り。</summary>
    public static DiagnosticDescriptor GenericParameterForm { get; } = new(
        id: "SG0358",
        title: "ジェネリックの仮引数の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "値の仮引数 (let N) に型を書いていないか整数・列挙型・bool でない型を書いているか、制約にインターフェイスでない型 (int・構造体) を書いているか、"
            + "制約の型引数が後ろの仮引数を指しているか、extension の型の仮引数が拡張する型に出てこないか、型引数が必要なジェネリックの型 (Buffer・Tuple など) に型引数を書いていないか、型引数の数が合わないか、"
            + "可変長の並びの後ろに仮引数を書いているか、既定の値が後ろの仮引数を指しているか、where の左が仮引数でないか、== の右がインターフェイスか、"
            + "nonempty(…) にこの宣言の可変長の並びでないものを書いているか、インターフェイスか制約が存在しない型の仮引数を extension で広げているか、エントリポイントにジェネリックの仮引数を書いているか、ファイル全体のジェネリックの仮引数 (type_param) をエントリポイントから届くコードで使用しています (slang: generic-entry-points で通す)。"
            + "ジェネリックでない関数への型引数、where の左の __trimFirst(…)、並びに分けられない数の型引数、決まらない既定の値を使用する型引数も報告します。"
            + "slangc はコンパイルの誤り (E30624・E30625・E30401・E30117・E30855・E30408・E30441・E30522・E30122・E30402・E30404・E30413・E30416・E30852・E30850・E38014・E38207・E39999・E30075) にします。",
        helpLinkUri: DocumentationLinks.For("SG0358"));

    /// <summary>インターフェイスの要件を満たしていない。</summary>
    public static DiagnosticDescriptor InterfaceRequirement { get; } = new(
        id: "SG0359",
        title: "インターフェイスの要件を満たしていません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "インターフェイスに適合する型に、インターフェイスの要件 (メソッド・property・__subscript・static const・__init・associatedtype) が存在しないか、要件と型か仮引数の数が合わないメンバーで満たしているか、要件と [mutating]・static・throws・nonempty の制約・仮引数の in と out が合わないか要件より強い制約のメソッドで満たしているか、"
            + "[anyValueSize(N)] を超える大きさの型か、[require(…)] で許されない機能を使用するメソッドで適合しています。"
            + "slangc はコンパイルの誤り (E38100・E38105・E38106・E38029・E38108・E41019・E36110) にします。",
        helpLinkUri: DocumentationLinks.For("SG0359"));

    /// <summary>自分で書いた微分の関数と no_diff の書き方の誤り。</summary>
    public static DiagnosticDescriptor CustomDerivative { get; } = new(
        id: "SG0360",
        title: "微分の関数の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "[ForwardDerivative] / [BackwardDerivative] などで指した微分の関数の仮引数の数か型が、元の関数から決まる形と合わないか、static の関数の微分に static でないメソッドを指しているか、"
            + "no_diff を関数の呼び出しでないものか、微分しない関数の中で使用しているか、微分する関数の中で後ろ向きの微分を呼んでいるか、let の DifferentialPair を後ろ向きの微分に渡しているか、"
            + "微分する仮引数に __constref を書いているか、インターフェイスの要件と微分の関数を当てています。slangc はコンパイルの誤り (E31149・E31150・E31156・E38031・E38033・E38037・E30047・E38034・E38036・E31152・E31153) にします。",
        helpLinkUri: DocumentationLinks.For("SG0360"));

    /// <summary>微分の型と [DerivativeMember] の書き方の誤り。</summary>
    public static DiagnosticDescriptor DifferentialType { get; } = new(
        id: "SG0361",
        title: "微分の型の書き方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "IDifferentiable の型の微分の型 (typealias Differential) が自分でないのに、微分するフィールドに [DerivativeMember] も no_diff も書いていないか、"
            + "[DerivativeMember] に微分の型のフィールドでないものを書いているか、微分しない型のフィールドか関数の外の変数に [DerivativeMember] を書いています。"
            + "extension で IDifferentiable に適合させ、dzero と dadd を書いていない型の、定義の側では微分しないフィールドも報告します。"
            + "slangc はコンパイルの誤り (E30121・E31130・E30310・E31132・E30125) にします。",
        helpLinkUri: DocumentationLinks.For("SG0361"));

    /// <summary>実験中のモジュールの import。</summary>
    public static DiagnosticDescriptor ExperimentalModule { get; } = new(
        id: "SG0362",
        title: "実験中のモジュールを import するには、実験中の機能を有効にしてください",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "実験中のモジュール (slang.neural・slang.numerics・slang.functional・experimental.workgraph など) を import しています。"
            + "slangc は -experimental-feature を渡さない場合は読み込みません (E00104)。-experimental-feature でコンパイルする場合は、設定ファイルの slang: experimental-features を true にしてください。",
        helpLinkUri: DocumentationLinks.For("SG0362"));

    /// <summary>実引数から決まらないジェネリックの型引数。</summary>
    public static DiagnosticDescriptor GenericArgumentNotInferred { get; } = new(
        id: "SG0363",
        title: "ジェネリックの型引数が決まりません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "型引数を書かずにジェネリックの関数を呼んでいて、型の仮引数 (か値の仮引数) が仮引数の並びに出てこず既定の値も存在しないか、違う型 (片方が構造体) か違う大きさの配列が当たるか、"
            + "where countof(T) == N の N のように並びの数からしか決まらないか、関数の型の戻り値の vector<…, N> に数のベクトルでない型を返す関数を渡しているので、決まりません。"
            + "slangc はコンパイルの誤り (E30439・E30442・E39999) にします。f<int>() のように型引数を書いてください。",
        helpLinkUri: DocumentationLinks.For("SG0363"));

    /// <summary>GetAttributeAtVertex に、頂点の入力でない値を渡している。</summary>
    public static DiagnosticDescriptor AttributeAtVertexInput { get; } = new(
        id: "SG0364",
        title: "GetAttributeAtVertex に頂点の入力でない値を渡しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "GetAttributeAtVertex には、フラグメントシェーダーのエントリポイントの入力を直接渡す必要があります。"
            + "局所変数・グローバル変数・ベクトルの成分と、nointerpolation (か pervertex) のないスカラーの入力を渡すと、slangc はコンパイルの誤り (E39027) にします。",
        helpLinkUri: DocumentationLinks.For("SG0364"));

    /// <summary>そのステージで使用できない機能に、エントリポイントから届く。</summary>
    public static DiagnosticDescriptor StageRestrictedFeature { get; } = new(
        id: "SG0365",
        title: "エントリポイントから、そのステージでは使用できない機能に届きます",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "discard と clip はフラグメントシェーダーでしか使用できず、微分 (ddx など) は頂点・ジオメトリ・ハル・ドメインのシェーダーでは使用できません。"
            + "[require(fragment)] のようにステージを書いた関数は、そのステージでしか使用できません。"
            + "エントリポイントから直接か間接にこれらに届くと、slangc はコンパイルの誤り (E36107・E36100) にします。",
        helpLinkUri: DocumentationLinks.For("SG0365"));

    /// <summary>Slang の言語を選ぶ指令 (#language・#version) の誤りと食い違い。</summary>
    public static DiagnosticDescriptor LanguageDirective { get; } = new(
        id: "SG0366",
        title: "#language の指令が誤っているか、ほかの指令と一致しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "#language には Slang のバージョン (2018・2025・2026・legacy・latest) を書きます。"
            + "1 つの翻訳単位 (#include で取り込んだファイルを含む) に、#language と GLSL の #version を両方書いたり、違うバージョンの #language を 2 つ書いたりすると、"
            + "slangc はコンパイルの誤り (E00121・E00126・E15206・E15207・E15208) にします。",
        helpLinkUri: DocumentationLinks.For("SG0366"));

    /// <summary>2 のべき乗でないアラインメント。</summary>
    public static DiagnosticDescriptor InvalidAlignment { get; } = new(
        id: "SG0501",
        title: "ByteAddressBuffer のアラインメントの値が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ByteAddressBuffer の LoadAligned と Store に指定するアラインメントは、2 のべき乗でなければなりません。読み書きする位置は、アラインメントの倍数にします。slangc はコンパイルの誤り (E41301・E41303) にします。",
        helpLinkUri: DocumentationLinks.For("SG0501"));

    /// <summary>メッシュシェーダーの出力の読み取り。</summary>
    public static DiagnosticDescriptor MeshOutputRead { get; } = new(
        id: "SG0502",
        title: "メッシュシェーダーの出力は読み取れません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "メッシュシェーダーの頂点・インデックス・プリミティブの出力は、書き込みだけに使用できます。値を読み取るか、+= や ++ で更新すると、slangc はコンパイルの誤り (E54005) にします。",
        helpLinkUri: DocumentationLinks.For("SG0502"));

    /// <summary>abort に渡せない型の引数。</summary>
    public static DiagnosticDescriptor InvalidAbortArgument { get; } = new(
        id: "SG0503",
        title: "abort の引数に使用できない型です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "abort の書式の後の引数には、スカラーとベクトルを使用できます。構造体・行列・配列を渡すと、slangc はコンパイルの誤り (E55211) にします。",
        helpLinkUri: DocumentationLinks.For("SG0503"));

    /// <summary>where optional の制約と __constraint の誤った使用。</summary>
    public static DiagnosticDescriptor InvalidConstraintUse { get; } = new(
        id: "SG0408",
        title: "制約の対象か使い方が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "where optional の制約が提供するメソッドは、is で確認した後でなければ使用できません (E30403)。__constraint の対象に This は使用できません (E30427)。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0408"));

    /// <summary>エントリポイントから到達する再帰。</summary>
    public static DiagnosticDescriptor Recursion { get; } = new(
        id: "SG0601",
        title: "関数が自分自身を呼び出しています (再帰)",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "エントリポイントから到達する関数が、直接または間接に自分自身を呼び出しています。slangc はコンパイルの誤り (E55201) にします。",
        helpLinkUri: DocumentationLinks.For("SG0601"));

    /// <summary>ジオメトリシェーダーの出力と [maxvertexcount] の不足。</summary>
    public static DiagnosticDescriptor GeometryDeclarationMissing { get; } = new(
        id: "SG0701",
        title: "ジオメトリシェーダーに必要な宣言が存在しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ジオメトリシェーダーには、出力のストリーム (TriangleStream など) の仮引数と [maxvertexcount(N)] が必要です。slangc はコンパイルの誤り (E38045・E38046) にします。",
        helpLinkUri: DocumentationLinks.For("SG0701"));

    /// <summary>値を設定していないインターフェイスの変数と、none の Optional の使用。</summary>
    public static DiagnosticDescriptor UnsetValueUse { get; } = new(
        id: "SG0602",
        title: "値を設定していない変数を使用しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "値を設定していないインターフェイスの変数のメソッドを呼び出しているか (E50101)、常に none である Optional の value を使用しています (E41027)。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0602"));

    /// <summary>両立しない [require(…)]。</summary>
    public static DiagnosticDescriptor CapabilityConflict { get; } = new(
        id: "SG0702",
        title: "[require] の指定が両立しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "同時に満たせない名前を 1 つの [require(…)] に並べているか (E36111)、extension かそのメンバー、基底のインターフェイスの [require(…)] が対象の型の指定と両立しないか (E36100・E36118)、関数の [require(…)] が呼び出す関数に必要な機能と両立しません (E36108・E36117)。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0702"));

    /// <summary>動的ディスパッチで使用できない型と参照。</summary>
    public static DiagnosticDescriptor DynamicDispatchForm { get; } = new(
        id: "SG0409",
        title: "動的ディスパッチで使用できない型か参照です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "動的ディスパッチの値として格納できない型のフィールドがあるか (E41014)、インターフェイスを含む型の値を __ref・__constref の仮引数 (E52010) か ref の accessor (E52012) で参照しているか、[Specialize] のインターフェイスを動的に呼び出しています (E52008)。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0409"));

    /// <summary>関数型の変数の、できない呼び出しと使用。</summary>
    public static DiagnosticDescriptor FunctionValueUse { get; } = new(
        id: "SG0504",
        title: "関数型の変数の使用方法が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "関数型 (functype) の変数を呼び出しているか (E33070)、コンパイル時に関数が決まらない変数の値を使用しています (E55216)。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0504"));

    /// <summary>アトミック操作の対象にできない変数。</summary>
    public static DiagnosticDescriptor InvalidAtomicTarget { get; } = new(
        id: "SG0505",
        title: "アトミック操作の対象にできない変数です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "InterlockedAdd や atomicAdd などの対象に、ほかのスレッドと共有されない変数を渡しています。slangc はコンパイルの誤り (E41403) にします。",
        helpLinkUri: DocumentationLinks.For("SG0505"));

    /// <summary>writeonly のメンバーの読み取り。</summary>
    public static DiagnosticDescriptor WriteOnlyRead { get; } = new(
        id: "SG0506",
        title: "writeonly のバッファの値を読み取っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "GLSL の書き方の buffer のブロックのメンバーか画像で、writeonly を付けたものの値を読み取っています。slangc はコンパイルの誤り (E30119・E30048) にします。",
        helpLinkUri: DocumentationLinks.For("SG0506"));

    /// <summary>実行時の条件によって異なるリソースの使用。</summary>
    public static DiagnosticDescriptor AmbiguousLocalResource { get; } = new(
        id: "SG0603",
        title: "使用するテクスチャやサンプラーが 1 つに決まりません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "実行時の条件によって、異なるテクスチャやサンプラーを指す変数か式を使用しています。slangc は、SPIR-V・GLSL・WGSL のコンパイル先でコンパイルの誤り (E56004) にします。",
        helpLinkUri: DocumentationLinks.For("SG0603"));

    /// <summary>コンパイル先で使用できない機能。</summary>
    public static DiagnosticDescriptor UnsupportedOnTarget { get; } = new(
        id: "SG0703",
        title: "コンパイル先で使用できない機能です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "設定ファイルの slang: target のコンパイル先で使用できない関数か型に、エントリポイントから到達します。slangc はコンパイルの誤り (E36107) にします。",
        helpLinkUri: DocumentationLinks.For("SG0703"));

    /// <summary>条件の中の代入。</summary>
    public static DiagnosticDescriptor AssignmentInCondition { get; } = new(
        id: "SG0343",
        title: "条件に代入は書けません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "if・while・for・do の条件に、括弧で包まない代入 (if (a = 0)) を書いています。'==' の書き間違いを防ぐため、slangc はコンパイルの誤り (E30057) にします。"
            + "代入した値を条件に使用する場合は、括弧で包んでください (if ((a = 0)))。",
        helpLinkUri: DocumentationLinks.For("SG0343"));

    /// <summary><c>dyn interface</c> の制約の違反。</summary>
    public static DiagnosticDescriptor DynInterface { get; } = new(
        id: "SG0410",
        title: "dyn interface の制約に違反しています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "dyn interface に書けないメンバー (E33072〜E33077) か、dyn interface を継承できない型 (E33078〜E33082) です。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0410"));

    /// <summary>ワークグラフの属性と <c>Barrier</c> の引数の誤り。</summary>
    public static DiagnosticDescriptor WorkGraph { get; } = new(
        id: "SG0704",
        title: "ワークグラフの属性か Barrier の引数が誤っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ノードシェーダーの属性の組み合わせか引数 (E31001・E31113・E31115・E31118・E31119・E31127・E31128・E31202・E33071・E39999)、Barrier の引数 (E31116・E31117・E40012) が誤っています。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0704"));

    /// <summary><c>spirv_asm</c> の命令の誤り。</summary>
    public static DiagnosticDescriptor SpirvAssembly { get; } = new(
        id: "SG0507",
        title: "spirv_asm の命令が誤っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "spirv_asm の命令の書き方が誤っているか (E20001・E20003・E29100・E29105・E29117・E29118)、定義していない ID (E29114) か、最後の命令以外で result (E29101) を使用しています。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0507"));

    /// <summary>コンパイル先で使用できない宣言。</summary>
    public static DiagnosticDescriptor UnsupportedDeclaration { get; } = new(
        id: "SG0411",
        title: "コンパイル先で使用できない宣言です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "設定ファイルの slang: target のコンパイル先で使用できない型か書き込みがあるか (E39020・E41404・E55215・E56101・E56103・E56104・E56105・E56106・E56108・E56109)、エントリポイントの入出力 (E38051・E39032) か、そのコンパイル先では使用できないと宣言された関数 (E55204) を使用しています。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0411"));

    /// <summary><c>layout</c> の修飾子の誤り。</summary>
    public static DiagnosticDescriptor LayoutQualifier { get; } = new(
        id: "SG0412",
        title: "layout の修飾子が誤っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "slangc が受け付けない layout の名前か、値の過不足 (E20001・E20002・E20016・E31216・E31217)、atomic_uint の宣言の誤り (E00127・E00128) です。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0412"));

    /// <summary>微分を使用するコンピュートシェーダーの指定の誤り。</summary>
    public static DiagnosticDescriptor ComputeDerivative { get; } = new(
        id: "SG0705",
        title: "微分を使用するコンピュートシェーダーの指定が誤っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "ddx・ddy・Sample など、微分を使用する関数を呼び出すコンピュートシェーダーの [numthreads] の X と Y が 2 の倍数でないか (E31210)、[DerivativeGroupQuad] と [DerivativeGroupLinear] の両方を指定しています (E31212)。slangc はコンパイルの誤りにします。",
        helpLinkUri: DocumentationLinks.For("SG0705"));

    /// <summary>整数の 0 での割り算。</summary>
    public static DiagnosticDescriptor DivisionByZero { get; } = new(
        id: "SG0604",
        title: "整数を 0 で割っています",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "整数の割り算か剰余の割る数が、定数の 0 です。slangc はコンパイルの誤り (E30002) にします。",
        helpLinkUri: DocumentationLinks.For("SG0604"));

    /// <summary>成り立たない static_assert。</summary>
    public static DiagnosticDescriptor FailedStaticAssert { get; } = new(
        id: "SG0413",
        title: "static_assert の条件が成り立ちません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "static_assert の条件が成り立たないか、定数式ではないか、関数の外に書いています。slangc はコンパイルの誤り (E41400・E41402・E20001) にします。",
        helpLinkUri: DocumentationLinks.For("SG0413"));

    /// <summary>型の宣言の後ろの、セミコロンか改行の不足。</summary>
    public static DiagnosticDescriptor MissingDeclarationTerminator { get; } = new(
        id: "SG0104",
        title: "型の宣言の後ろにセミコロンも改行も存在しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "struct・class・enum の宣言の後ろの ; は、改行で代用できます。同じ行に次のコードが続く場合は必要です。slangc はコンパイルの誤り (E20001) にします。",
        helpLinkUri: DocumentationLinks.For("SG0104"));

    /// <summary>本体が存在しない関数の呼び出し。</summary>
    public static DiagnosticDescriptor FunctionWithoutBody { get; } = new(
        id: "SG0508",
        title: "呼び出す関数の本体が存在しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "宣言だけで本体が存在しない関数を呼び出しています。slangc はコンパイルの誤り (E45001) にします。",
        helpLinkUri: DocumentationLinks.For("SG0508"));

    /// <summary>組み込みの関数・メソッド・添字が受け付けない引数。</summary>
    public static DiagnosticDescriptor LibraryArgumentMismatch { get; } = new(
        id: "SG0509",
        title: "組み込みの関数やメソッドが受け付けない引数です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "組み込みの関数、テクスチャやバッファのメソッド、添字のどの多重定義も、渡している引数を受け付けません。slangc はコンパイルの誤り (E39999・E30019・E30013) にします。",
        helpLinkUri: DocumentationLinks.For("SG0509"));

    /// <summary>配列・<c>Optional</c>・ポインターなどの、できない変換。</summary>
    public static DiagnosticDescriptor ValueNotConvertible { get; } = new(
        id: "SG0510",
        title: "配列・Optional・ポインターなどの値を変換できません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "配列と数の間、長さか要素の型が異なる配列の間、Optional と別の型の間、none・nullptr と数や構造体の間、数とポインターか String の間は変換できません。構造体・配列・行列を作成する値も、要素の型に変換できる必要があります。"
            + "slangc はコンパイルの誤り (E30019) にします。",
        helpLinkUri: DocumentationLinks.For("SG0510"));

    /// <summary>初期値が存在しない <c>var</c> と <c>let</c>。</summary>
    public static DiagnosticDescriptor InferredVariableWithoutInitializer { get; } = new(
        id: "SG0414",
        title: "var と let の変数には初期値か型が必要です",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "var と let の変数の型は、初期値から決まります。初期値も型も書いていない場合、slangc はコンパイルの誤り (E30620) にします。",
        helpLinkUri: DocumentationLinks.For("SG0414"));

    /// <summary>型の作成に渡す引数の数。</summary>
    public static DiagnosticDescriptor ConstructionArgumentCount { get; } = new(
        id: "SG0511",
        title: "型の作成に渡す引数の数が正しくありません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "数値の型の作成に引数が存在しないか、構造体の作成にフィールドより多くの引数を渡しています。slangc はコンパイルの誤り (E39999) にします。",
        helpLinkUri: DocumentationLinks.For("SG0511"));

    /// <summary>メモリの修飾子が仮引数と一致しない実引数。</summary>
    public static DiagnosticDescriptor MemoryQualifierMismatch { get; } = new(
        id: "SG0512",
        title: "メモリの修飾子が仮引数と一致しません",
        messageFormat: "{0}",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "globallycoherent・readonly・writeonly などを付けた変数を、同じ修飾子を付けていない仮引数に渡しています。slangc はコンパイルの誤り (E30048) にします。",
        helpLinkUri: DocumentationLinks.For("SG0512"));

    /// <summary>入力の変数を直接渡す必要がある、GLSL の補間の関数の引数。</summary>
    public static DiagnosticDescriptor InputVariableRequired { get; } = new(
        id: "SG0513",
        title: "補間の関数に、入力の変数でない値を渡しています",
        messageFormat: "{0} の最初の引数には、関数の外の in の変数を直接指定してください。成分・配列の要素・局所変数・仮引数は指定できません。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "interpolateAtCentroid・interpolateAtSample・interpolateAtOffset の最初の引数が、関数の外の in の変数ではありません。slangc はコンパイルの誤り (E31208) にします。",
        helpLinkUri: DocumentationLinks.For("SG0513"));

    /// <summary>複数の名前空間から取り込んだ、同じ名前の宣言の使用。</summary>
    public static DiagnosticDescriptor AmbiguousNamespaceMember { get; } = new(
        id: "SG0415",
        title: "名前の指す宣言が 1 つに決まりません",
        messageFormat: "{0} は{1}と{2}の両方に宣言されているため、どちらを指すか決まりません。名前空間を指定するか、一方の名前を変更してください。",
        category: CorrectnessCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        description: "using namespace で取り込んだ名前空間などの同じ範囲に、同じ名前の宣言が 2 つ以上あります。slangc はコンパイルの誤り (E39999) にします。",
        helpLinkUri: DocumentationLinks.For("SG0415"));
}
