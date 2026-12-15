using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Analysis;

namespace Shaderlyn.Semantics;

/// <summary>意味解析の実行時設定。</summary>
/// <remarks>
/// <para>
/// 設定ファイルの書式からは独立している。
/// <c>.shaderlyn.yaml</c> の読み込みは CLI 層の責務であり、
/// 読み込み結果をこの型へ詰め替えて渡す。
/// </para>
/// <para>
/// record にしてあるのは、一部だけを差し替えた複製を <c>with</c> で作るためである。
/// エディタでは、ファイルごとに定義済みマクロを足した設定を作る。
/// 項目を 1 つずつ書き写すと、項目が増えたときにそこだけ古いままになる。
/// </para>
/// </remarks>
public sealed record SemanticsOptions
{
    /// <summary>既定の設定。</summary>
    public static SemanticsOptions Default { get; } = new();

    /// <summary><c>#include</c> を解決する仕組み。<see langword="null"/> の場合、include は解決されない。</summary>
    /// <remarks>
    /// 解決できない include があると uniform の一覧が不完全になる。
    /// その場合に何が起きるかは <see cref="ShaderCompilation.HasCompleteDependencies"/> を参照。
    /// </remarks>
    public IIncludeResolver? IncludeResolver { get; init; }

    /// <summary>解析開始時に定義済みとするマクロ。<see langword="null"/> (既定) なら環境の既定を使う。</summary>
    /// <remarks>Unity の環境は、D3D11 向けの代表的な構成 (<c>SHADER_API_D3D11</c> など) を既定にする。指定した場合は、環境の既定に重ねずにそのまま使う。</remarks>
    public ImmutableDictionary<string, string>? PredefinedMacros { get; init; }

    /// <summary>条件分岐の両側を、同じ構文木に残す対象のシンボル。</summary>
    /// <remarks>
    /// <see langword="null"/> (既定) は各ブロックの宣言から自動選択し、空集合は統合を無効にする。指定した場合はそのシンボルだけを対象とする。
    /// 同じ木に残せない領域は、構成ごとの展開で解析する。
    /// </remarks>
    public ImmutableHashSet<string>? BothBranchSymbols { get; init; }

    /// <summary>
    /// 取り込んだファイルが、利用者が書いて直せるファイルかを、そのパスから判定する。<see langword="null"/> (既定) なら、解析しているファイルだけを利用者のファイルとする。
    /// </summary>
    /// <remarks>
    /// 利用者のヘッダは、取り込み側の文脈で関数本体まで検査し、指摘の対象にする。
    /// 種類の判定は探索パスを把握する呼び出し側が行う (<see cref="ShaderCompilation.IsReportable(CFamily.Syntax.ShaderSyntaxNode)"/>)。
    /// </remarks>
    public Func<string, bool>? IsUserInclude { get; init; }

    /// <summary>
    /// 解決できなかった <c>#include</c> について、理由と直し方を述べる文を作る。
    /// <see langword="null"/> (既定) か、 返した文が <see langword="null"/> なら、ルールが既定の文を使う。
    /// </summary>
    /// <remarks>
    /// 理由を知っているのは、探索パスと読んでよい範囲を組み立てた呼び出し側である。
    /// CLI は、<c>--unity-project</c> を付けていないために引けない <c>Assets/...</c> などに、見つけたプロジェクトを添える。
    /// </remarks>
    public Func<IncludeReference, string?>? DescribeUnresolvedInclude { get; init; }

    /// <summary>字句解析の結果を共有するキャッシュ。</summary>
    /// <remarks>複数のファイルを解析する場合は必ず指定すること。指定しないと、同じ URP のヘッダ群を Pass ごと・ファイルごとに字句解析し直すことになる。</remarks>
    public TokenCache? TokenCache { get; init; }

    /// <summary>取り込みの展開結果を共有するキャッシュ。</summary>
    /// <remarks>複数のファイルを解析する場合は必ず指定すること。指定しないと、同じヘッダを同じ状態で Pass ごと・ファイルごとに展開し直すことになる。</remarks>
    public IncludeCache? IncludeCache { get; init; }

    /// <summary>構文木を作る段ごとの時間を受け取る先。<see langword="null"/> の場合は測らない。</summary>
    /// <remarks>展開・構文解析・親の設定のどれが重いかで、次に直す場所が変わる。</remarks>
    public ISyntaxTimingRecorder? SyntaxTimings { get; init; }

    /// <summary>1 つのコードブロックについて、追加で展開するシンボル構成の上限。</summary>
    /// <remarks>
    /// 探索対象のシンボルを絞っても、構成の展開回数には上限が必要。
    /// 上限により未解析となった経路は CF0102 で報告する。
    /// </remarks>
    public int MaxSymbolVariants { get; init; } = DefaultMaxSymbolVariants;

    /// <summary>シンボルの構成を <see cref="PredefinedMacros"/> で 1 つに固定して解析するかどうか。</summary>
    /// <remarks>
    /// シンボルだけで外れた分岐は固定構成の解析対象から外す。
    /// 環境の条件による分岐は、固定しても値を確定できないため、宣言が存在しないことを根拠とする検査を引き続き見送る。
    /// 単一構成を展開するには <see cref="BothBranchSymbols"/> を空、<see cref="MaxSymbolVariants"/> を 0 にする。
    /// </remarks>
    public bool FixedSymbolConfiguration { get; init; }

    /// <summary>条件によって中身が変わるマクロを使っている文と、文の途中で分かれる <c>#if</c> を含む文を、定義・分岐ごとに複製するかどうか。既定は有効。</summary>
    /// <remarks>
    /// SuperC の条件の巻き上げを文・宣言の単位で行う(<see cref="PreprocessorOptions.HoistConditionalMacros"/>)。
    ///  無効にすると、その形は構成ごとの展開で扱う。
    /// </remarks>
    public bool HoistConditionalMacros { get; init; } = true;

    /// <summary>
    /// 値を持つシンボルをコードで使用したファイルを、値ごとの木に分けずに 1 本の木で解析するかどうか (条件ごとの定数)。既定は有効。
    /// </summary>
    /// <remarks>
    /// 値の出どころが付いたリテラル (<c>ShaderSyntaxToken.ValueSymbol</c>) の値は、値を求める側が構成ごとに判定する
    /// (<see cref="Programs.ExpressionTypeBinder"/> の GetLiteralValues)。1 本の木と値ごとの木の指摘を比較するために、切り替えられるようにしてある
    /// (Unreal 5.5 のすべてのファイルで、どちらでも指摘が一致することを確認した)。
    /// </remarks>
    internal bool ValueConstantsInOneTree { get; init; } = true;

    /// <summary>
    /// 取り込みを切り替えている分岐も、両方の分岐を並べるかどうか。既定は有効。
    /// </summary>
    /// <remarks>
    /// 両方のヘッダを、それぞれの条件のもとで処理する(<see cref="PreprocessorOptions.MergeSwitchedIncludes"/>)。
    ///  無効にすると、その形は構成ごとの展開で扱う。
    /// </remarks>
    public bool MergeSwitchedIncludes { get; init; } = true;

    /// <summary>互いに関係しないキーワードを、1 つの構成でまとめて有効にして展開するかどうか。既定は有効。</summary>
    /// <remarks>
    /// マクロ定義や取り込みを切り替えず、差分が別々のトップレベル宣言にあり、名前の依存もないキーワードをまとめる。
    /// 各差分を一つのキーワードに帰属できない場合は個別に再展開する。
    /// 展開回数を減らし <see cref="MaxSymbolVariants"/> に達しにくくするための設定。
    /// </remarks>
    public bool PackIndependentSymbols { get; init; } = true;

    /// <summary><see cref="MaxSymbolVariants"/> の既定値。</summary>
    /// <remarks>URP 同梱の 70 件では、条件でシンボルを見ているシェーダーのほとんどが 3 個以下だった。8 はその裾を十分に覆う。</remarks>
    public const int DefaultMaxSymbolVariants = 8;
}
