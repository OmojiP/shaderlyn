using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>
/// プリプロセッサの実行時設定。
/// </summary>
/// <remarks>
/// <para>
/// <b>単一構成での展開である。</b>
/// <c>#pragma multi_compile</c> が生む組み合わせをすべて解析するのではなく、
/// <see cref="PredefinedMacros"/> で与えられた 1 つの構成だけを展開する。
/// 組み合わせはすぐに数百・数千になる。キーワードの分岐は <see cref="BothBranchSymbols"/> で両方を並べ、
/// 並べられなかった分は呼び出し側がキーワードを有効にした構成として展開し直す。
/// </para>
/// </remarks>
public sealed record PreprocessorOptions
{
    /// <summary>include の入れ子の上限。</summary>
    /// <remarks>
    /// 循環 include は個別に検出するが、それとは別に深さの上限を設ける。
    /// 循環していなくても病的に深い include 連鎖があれば解析が終わらなくなるためである。
    /// </remarks>
    public const int DefaultMaxIncludeDepth = 64;

    /// <summary>マクロ展開の上限段数。</summary>
    /// <remarks>
    /// 相互再帰するマクロを完全に検出するのは難しいため、
    /// 段数の上限で最終的な歯止めをかける。
    /// </remarks>
    public const int DefaultMaxExpansionDepth = 128;

    /// <summary>既定の設定。</summary>
    public static PreprocessorOptions Default { get; } = new();

    /// <summary>解析開始時に定義済みとするマクロ。名前から値への対応。</summary>
    public ImmutableDictionary<string, string> PredefinedMacros { get; init; } =
        ImmutableDictionary<string, string>.Empty;

    /// <summary>
    /// 定義済みか否かを決めつけず、両方の分岐を残すシンボル。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ここに入れたシンボルの <c>#ifdef</c> は、どちらの分岐も捨てない。</b>
    /// 両方の分岐のトークンを 1 本の列に並べ、
    /// どちらの条件のもとにあるかを <c>ConditionalRegions</c> に記録する。
    /// シェーダーのシンボルは C# からも切り替えられるため、
    /// どちらの経路もいつか通るコードである。
    /// </para>
    /// <para>
    /// <b>並べてよい形かは領域ごとに判定する。</b>
    /// ここに入れても、その領域がマクロを切り替えていたり
    /// 構文の単位で閉じていなければ、今までどおり片方だけを残す
    /// (<see cref="ConditionalRegionScanner"/>)。
    /// </para>
    /// <para>
    /// 既定は空である。空の場合の挙動は、この設定が無かったときと 1 か所も変わらない。
    /// </para>
    /// </remarks>
    public ImmutableHashSet<string> BothBranchSymbols { get; init; } =
        ImmutableHashSet<string>.Empty;

    /// <summary>
    /// 条件の中で、構成によって値が変わるものとして読むシンボル。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>同時に定義されている必要がある組を知るために使う</b>
    /// (<c>RequiredSymbolCombinations</c>)。
    /// <c>#ifdef _A</c> の中の <c>#ifdef _B</c> は、<c>_A</c> と <c>_B</c> の両方を有効にした構成でしか通らない。
    /// 外側を読み飛ばした場所でも、入れ子の条件を読んで組を記録する。
    /// </para>
    /// <para>
    /// <see cref="BothBranchSymbols"/> と分けているのは、並べるかどうかと関係なく組が要るためである。
    /// 並べない設定で展開しても、組の記録は変わらない。
    /// </para>
    /// <para>
    /// 解析しているファイル自身の条件にだけ効き、取り込んだファイルの展開結果は変えない。
    /// そのため <see cref="FingerprintForCache"/> には入れない。
    /// 既定は空で、組を記録しない。
    /// </para>
    /// </remarks>
    public ImmutableHashSet<string> DeclaredSymbols { get; init; } =
        ImmutableHashSet<string>.Empty;

    /// <summary>
    /// 取り込んだファイルに書かれた条件でも、構成によって値が変わるものとして読むシンボル。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ヘッダ自身が <c>#pragma multi_compile</c> で宣言したシンボルのためにある。</b>
    /// 共通の関数を <c>Common.hlsl</c> に切り出し、そこに宣言も置く書き方では、
    /// 解析しているファイルにそのシンボルの条件が 1 つも書かれていない。
    /// ヘッダの条件を読まなければ、そのシンボルで切り替わる宣言は既定の構成の側しか見えず、
    /// もう一方でしか宣言されていない関数の呼び出しを「どこにも無い」ことにしてしまう。
    /// </para>
    /// <para>
    /// <b>解析しているファイルが宣言したシンボルは入れない。</b>
    /// URP のシェーダーは 40 を超えるシンボルを宣言し、その条件はほとんどがヘッダ側に書かれている。
    /// すべてを読むと、構成として作る候補が 1 ブロックあたり数十件になり、
    /// 上限で落ちた分が <c>CF0102</c> として並ぶ。
    /// 解析しているファイルが宣言したシンボルは、そのファイルに書かれた条件から構成を決める
    /// (<see cref="DeclaredSymbols"/>)。
    /// </para>
    /// <para>
    /// ここに入れたシンボルは取り込んだファイルの展開結果を変えるので、
    /// <see cref="FingerprintForCache"/> にも入れる。既定は空で、ヘッダの条件は読まない。
    /// </para>
    /// </remarks>
    public ImmutableHashSet<string> IncludedDeclaredSymbols { get; init; } =
        ImmutableHashSet<string>.Empty;

    /// <summary>
    /// 構成によって定義が変わるシンボル。<c>#pragma multi_compile</c> などで宣言されたもの。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>条件が構成によって変わるかどうかを決めるのに使う。</b>
    /// この名前か、構成によって定義が変わるマクロを参照する条件は、構成によって結果が変わる。
    /// それ以外の条件 (インクルードガード、<c>SHADER_API_*</c>、<c>SHADER_TARGET</c>) は
    /// 単一構成での値がそのまま全構成の値である。
    /// </para>
    /// <para>
    /// <see cref="DeclaredSymbols"/>・<see cref="BothBranchSymbols"/>・<see cref="IncludedDeclaredSymbols"/> も
    /// あわせて構成によって変わるものとして扱う。ここに置くのは、それらから外れたシンボルのためである
    /// (構成ごとの展開では <see cref="DeclaredSymbols"/> を空にし、
    /// コードで使われたマクロのシンボルは <see cref="BothBranchSymbols"/> から外す)。
    /// </para>
    /// </remarks>
    public ImmutableHashSet<string> ConfigurationSymbols { get; init; } =
        ImmutableHashSet<string>.Empty;

    /// <summary>
    /// シンボルの宣言から分かる、構成の制約。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>決して成り立たない分岐は、並べず、組としても記録しない。</b>
    /// <c>#pragma multi_compile _ _X _Y</c> の <c>_X</c> と <c>_Y</c> は同時に有効にならないので、
    /// <c>#ifdef _X</c> の中の <c>#ifdef _Y</c> はどの構成でも通らない。
    /// <c>#pragma multi_compile MODE_A MODE_B</c> ではどちらかが必ず有効なので、
    /// <c>#if !defined(MODE_A) &amp;&amp; !defined(MODE_B)</c> の中も通らない。
    /// そこを検査すると、出荷されないコードの誤りを報告することになる。
    /// </para>
    /// <para>
    /// どれか 1 つが必ず有効な行の既定の構成は、ここではなく <see cref="PredefinedMacros"/> で与える。
    /// 既定は空で、制約を置かない。
    /// </para>
    /// </remarks>
    public SymbolConstraints SymbolConstraints { get; init; } = SymbolConstraints.Empty;

    /// <summary>
    /// 条件によって中身が変わるマクロをコードで使っている文を、定義ごとに複製するかどうか。
    /// </summary>
    /// <remarks>
    /// <para>
    /// SuperC の条件の巻き上げ (hoisting) を、文・宣言の単位で行うものである
    /// (Gazzillo &amp; Grimm, PLDI 2012)。
    /// <c>#ifdef _A</c> で <c>#define CTYPE float3</c>、<c>#else</c> で <c>float4</c> と定義したマクロを
    /// <c>CTYPE color = ...;</c> と使っている場合、その文を定義ごとに展開し直し、
    /// それぞれに条件を付けて 1 本のトークン列に並べる。
    /// 文の途中で分かれる <c>#if</c> (<c>float m</c> / <c>#ifdef _A</c> / <c>= 1</c> / <c>#else</c> / <c>= 2</c> / <c>#endif</c> / <c>;</c>) も、
    /// 同じく分岐ごとに文を複製して並べる。<c>{ }</c> のブロックを含む文は複製しない。
    /// </para>
    /// <para>
    /// 文の切れ目の候補は字句で出し、採否は構文解析 (<see cref="ShaderLanguageOptions.IsCompleteUnits"/>) が決める。
    /// どの候補でも文として読めなければ複製しない。文の範囲を取り違えると構文木が壊れるためである。
    /// </para>
    /// <para>
    /// この型の既定値は無効である。セマンティックモデルを組むときは
    /// <c>SemanticsOptions.HoistConditionalMacros</c> (既定で有効) の値が入る。
    /// 有効でも、並べる相手がいないとき (<see cref="BothBranchSymbols"/> が空のとき) は複製しない。
    /// </para>
    /// </remarks>
    public bool HoistConditionalMacros { get; init; }

    /// <summary>
    /// <c>#pragma once</c> を効かせるかどうか。既定は有効 (DXC / FXC と同じ)。
    /// </summary>
    /// <remarks>
    /// Unity は <c>#pragma once</c> を効かせない (2022.3 / 6.3 / 6.6 で、<c>#include</c> でも <c>#include_with_pragmas</c> でも
    /// 2 度目の取り込みが再定義のエラーになることを確かめた)。Unity の環境では無効にし、実際と同じく 2 度取り込む。
    /// </remarks>
    public bool HonorPragmaOnce { get; init; } = true;

    /// <summary>
    /// 取り込んだファイルの <c>#pragma</c> を呼び出し側へ伝える取り込みの指令。<see langword="null"/> (既定) なら、どの取り込みも伝える。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unity 2023.2 以降は、<c>#include_with_pragmas</c> で取り込んだファイルの <c>#pragma</c> だけを使い、
    /// <c>#include</c> で取り込んだファイルの <c>#pragma</c> は無視する ("unknown pragma ignored")。
    /// 伝えるかどうかは、解析しているファイルからその指令だけでたどれるかで決まる
    /// (<c>#include_with_pragmas</c> の先の <c>#include</c> の先も、<c>#include</c> の先の <c>#include_with_pragmas</c> の先も伝えない)。
    /// 2022.3 は、どの取り込みの <c>#pragma</c> も使う。2022.3 / 2023.2〜6.6 で確かめた。
    /// </para>
    /// <para>
    /// 伝えない <c>#pragma</c> は <see cref="PreprocessResult.Pragmas"/> に入れず、<see cref="PreprocessResult.IgnoredPragmas"/> に入れる。
    /// </para>
    /// </remarks>
    public ImmutableHashSet<string>? PragmaIncludeDirectives { get; init; }

    /// <summary>
    /// 取り込みを切り替えている分岐も、両方の分岐を並べるかどうか。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>両方のヘッダを、それぞれの条件のもとで処理する。</b>
    /// SuperC も、条件の中の <c>#include</c> はその条件のもとでヘッダを処理する
    /// (Gazzillo &amp; Grimm, PLDI 2012)。
    /// </para>
    /// <para>
    /// ヘッダが定義したマクロも、並べた分岐の定義として覚える。
    /// それがコードとして展開されたら、そのシンボルを並べずに展開し直す
    /// (<c>MergedMacroConflicts</c>)。
    /// </para>
    /// <para>
    /// この型の既定値は無効である。セマンティックモデルを組むときは
    /// <c>SemanticsOptions.MergeSwitchedIncludes</c> (既定で有効) の値が入る。
    /// </para>
    /// </remarks>
    public bool MergeSwitchedIncludes { get; init; }

    /// <summary>
    /// <c>#if</c> / <c>#elif</c> の式で評価した、定義されていないマクロを記録するか
    /// (<see cref="PreprocessResult.UndefinedConditionIdentifiers"/>)。既定は記録しない。
    /// </summary>
    /// <remarks>
    /// GLSL ES では、<c>#if</c> の式に定義されていないマクロを書くと誤りである (glslang の「undefined macro in expression not allowed in es profile」)。
    /// C と HLSL と、ES でない GLSL では 0 として読む。
    /// </remarks>
    public bool RecordUndefinedConditionIdentifiers { get; init; }

    /// <summary>GLSL (glslang の Pp.cpp) の規則で前処理するか。既定は C の規則。</summary>
    /// <remarks>
    /// <para>
    /// <c>#if</c> / <c>#elif</c> の式を、GLSL は <c>int</c> (32 ビット) で計算する。C は <c>intmax_t</c> (64 ビット) である。
    /// <c>#if (-2147483648 / -1) != 0</c> は C では真、GLSL では偽である (glslang は INT_MIN / -1 を 0 にする)。
    /// </para>
    /// <para>
    /// 評価できなかった式は、誤りを伝えたうえで通る分岐とする (<c>CPPif</c> は誤りのとき読み飛ばさない)。C の規則では通らない分岐とする。
    /// </para>
    /// <para>
    /// 行の頭の <c>##</c> も指令の始まりとして読み、誤りにする (glslang の字句解析は <c>#</c> を 1 つずつ読む)。C では <c>##</c> の演算子である。
    /// <c>#define</c> と <c>#undef</c> は、名前と一緒に <see cref="PreprocessResult.RecordedDirectives"/> に覚える (GLSL の予約された名前の検査に使う)。
    /// </para>
    /// </remarks>
    public bool GlslRules { get; init; }

    /// <summary>
    /// 行末に <c>\</c> を書いた <c>//</c> のコメントを、次の行へ続けるか。既定は続ける。
    /// </summary>
    /// <remarks>行の継続の無い GLSL のバージョンでは、コメントは行の終わりで終わる (<see cref="ShaderLexer.CommentLineContinuation"/>)。</remarks>
    public bool CommentLineContinuation { get; init; } = true;

    /// <summary>閉じていない複数行コメントを誤りとして報告するか。既定は報告する (<see cref="ShaderLexer.ReportsUnterminatedComment"/>)。</summary>
    public bool ReportsUnterminatedComment { get; init; } = true;

    /// <summary>複数行コメントを入れ子にできるか (WGSL)。既定はできない (<see cref="ShaderLexer.NestedBlockComments"/>)。</summary>
    public bool NestedBlockComments { get; init; }

    /// <summary>
    /// 並べてよい領域の位置。<see langword="null"/> なら展開しながら決める。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>バリアントは、既定の構成が並べた領域だけを並べる。</b>
    /// 並べてよいかはマクロの状態にも依存するため (<c>CallsConfigurationDependentMacro</c>)、
    /// 構成が違えば判断も変わりうる。変わると、既定の木とバリアントの違いが
    /// 「そのシンボルで変わる部分」だけではなくなり、突き合わせが無関係な条件を付ける。
    /// </para>
    /// <para>
    /// <b>取り込んだヘッダの領域も含める。</b>
    /// 並べるかの判断はマクロの状態で決まるので、ヘッダの中でも構成ごとに食い違いうる。
    /// 既定の構成が並べなかった領域をバリアントが並べると、その中身はバリアントの木にしか無いことになり、
    /// 有効にしたキーワードとは関係の無い条件が付く。
    /// </para>
    /// <para>
    /// 位置は <c>#if</c> 系の指令名のトークンの、ファイルと開始位置である
    /// (<c>PreprocessResult.MergedRegions</c>)。
    /// </para>
    /// </remarks>
    public MergedRegionSet? MergeOnlyRegions { get; init; }

    /// <summary>include を解決する仕組み。<see langword="null"/> の場合、include は解決されない。</summary>
    public IIncludeResolver? IncludeResolver { get; init; }

    /// <summary>
    /// 取り込みを書いたファイルから引けなかったときに、代わりに「取り込みを書いたファイル」として引き直すファイル。
    /// <see langword="null"/> なら引き直さない。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unity は、ヘッダの中の <c>#include "..."</c> をそのヘッダから引けなければ、解析しているシェーダー (<c>.shader</c>) から引き直す
    /// (6.6 で確かめた。間にある別のヘッダからは引かない。両方にあればヘッダから引いたほうを使う)。
    /// シェーダーからの相対で書いた取り込みが、ヘッダの中でも通る。
    /// </para>
    /// <para>
    /// 引き直した結果は解析しているファイルの場所で変わるので、引き直したときは、囲んでいる取り込みの展開結果を覚えない。
    /// 引き直すのは引けなかったときだけなので、<see cref="FingerprintForCache"/> には入れない。
    /// </para>
    /// </remarks>
    public string? FallbackIncludingFilePath { get; init; }

    /// <summary>
    /// 対象ファイルより先に処理するコード。<see langword="null"/> の場合は何も処理しない。
    /// </summary>
    /// <remarks>
    /// <para>
    /// C コンパイラの <c>-include</c> に相当する。
    /// <b>Unity をインストールしていない環境でも解析を成立させるための仕組みである。</b>
    /// <c>TEXTURE2D(_BaseMap)</c> や <c>CBUFFER_START(UnityPerMaterial)</c> は
    /// 展開されなければ宣言として成立せず、uniform を 1 つも取り出せない。
    /// </para>
    /// <para>
    /// 先頭に差し込むコードで定義したマクロは、後から本物のヘッダが同じ名前を定義すれば上書きされる。
    /// つまり<b>実物があるときは必ず実物が勝つ</b>ので、
    /// 先頭に差し込むコードは「実物が無かった場合の代替」としてのみ働く。
    /// </para>
    /// </remarks>
    public SourceText? Prelude { get; init; }

    /// <summary>
    /// 定義されていない名前を展開するときにだけ使用するマクロの定義 (<c>#define</c> の行だけを書いたコード)。<see langword="null"/> の場合は使用しない。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Prelude"/> と同じく、ヘッダを取り込めない環境でも宣言を取り出すための代替である。
    /// <b>マクロ表には入れない。</b><c>#ifdef</c> や <c>defined</c> からは定義されていないように見え、展開するときに定義が無い場合だけ使用する。
    /// </para>
    /// <para>
    /// 先頭に差し込むコードで定義すると、実物のヘッダが <c>#if !defined(UNITY_VERTEX_INPUT_INSTANCE_ID)</c> のように確かめてから定義する名前は、
    /// 代替の定義が残った。Unity の UnityInstancing.hlsl では、構造体のメンバーの <c>UNITY_VERTEX_INPUT_INSTANCE_ID</c> が空のまま、
    /// 無条件に定義し直す <c>UNITY_TRANSFER_INSTANCE_ID</c> は <c>instanceID</c> を参照し、インスタンシングを有効にした構成で CF0312 と報告していた。
    /// </para>
    /// </remarks>
    public SourceText? FallbackMacros { get; init; }

    /// <summary>
    /// 対象ファイルより先に、対象ファイルの一部として読むコード。<see langword="null"/> の場合は何も読まない。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unity の <c>HLSLINCLUDE</c> / <c>CGINCLUDE</c> のためにある。Unity はファイルの中の共通コード片をすべてファイルの順につなぎ、
    /// どのコードブロックの前にも置く (Pass より後に書いたものも、別の SubShader のものも)。
    /// 位置を保ったままマスクしたテキストでは、Pass より後の共通コード片がコードブロックの後ろに並んでしまうので、別に読む。
    /// </para>
    /// <para>
    /// <see cref="Prelude"/> と違い、利用者が書いたコードである。対象ファイルのコードとして扱い、指摘も報告する。
    /// 読む順は <see cref="Prelude"/>、これ、対象ファイルである。
    /// </para>
    /// </remarks>
    public SourceText? LeadingText { get; init; }

    /// <summary>
    /// 字句解析の結果を共有するキャッシュ。<see langword="null"/> の場合は毎回字句解析する。
    /// </summary>
    /// <remarks>
    /// 同じヘッダを何度も取り込む場合、解析時間が大きく変わる。
    /// 詳細は <see cref="TokenCache"/> を参照。
    /// </remarks>
    public TokenCache? TokenCache { get; init; }

    /// <summary>
    /// 取り込みの展開結果を共有するキャッシュ。<see langword="null"/> の場合は毎回展開する。
    /// </summary>
    /// <remarks>
    /// 同じヘッダを同じマクロの状態で取り込んだ場合に使い回す。
    /// 詳細は <see cref="IncludeCache"/> を参照。
    /// </remarks>
    public IncludeCache? IncludeCache { get; init; }

    /// <summary>include の入れ子の上限。</summary>
    public int MaxIncludeDepth { get; init; } = DefaultMaxIncludeDepth;

    /// <summary>マクロ展開の上限段数。</summary>
    public int MaxExpansionDepth { get; init; } = DefaultMaxExpansionDepth;

    /// <summary>
    /// 解決できなかった include を診断として報告するかどうか。
    /// </summary>
    /// <remarks>
    /// 既定で無効にしている。Unity をインストールしていない環境では
    /// パッケージ配下のヘッダが軒並み解決できず、報告すると出力が埋まってしまう。
    /// 解決できなかったことは <c>UnresolvedIncludes</c> から取得でき、
    /// 必要な層が必要な粒度で報告できる。
    /// </remarks>
    public bool ReportUnresolvedIncludes { get; init; }

    /// <summary>
    /// 取り込んだファイルが、利用者が書いて直せるファイルかを、そのパスから判定する。
    /// <see langword="null"/> なら、解析しているファイルだけを利用者のファイルとする。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 利用者のファイルで書いたマクロの本体と実引数には、書かれた位置を残す
    /// (<see cref="ShaderSyntaxToken.MacroDefinitionSpan"/> / <see cref="ShaderSyntaxToken.MacroArgumentSpan"/>)。
    /// 報告の位置と、報告してよいかの判定に使う。
    /// </para>
    /// <para>
    /// 共通の <c>.hlsl</c> を取り込むのはよくある書き方であり、その中身も利用者が直せるコードである。
    /// 直せないのは Unity や外部パッケージのヘッダで、どれがそうかは呼び出し側が知っている。
    /// </para>
    /// </remarks>
    public Func<string, bool>? IsUserInclude { get; init; }

    /// <summary>
    /// <c>#include</c> と同じく、ファイルを取り込む指令として扱う名前。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 環境が独自に足す指令のためにある。Unity の <c>#include_with_pragmas</c> は、
    /// 取り込んだ先の <c>#pragma</c> も呼び出し側へ伝える点が <c>#include</c> と違うが、
    /// 展開の観点では同じである。<c>#pragma</c> はもともとすべて集めている。
    /// </para>
    /// <para>
    /// 既定は空で、<c>#include</c> だけを取り込みとする。ここに無い名前の指令は、知らない指令として報告する。
    /// </para>
    /// </remarks>
    public ImmutableHashSet<string> AdditionalIncludeDirectives { get; init; } =
        ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    /// <summary>
    /// 値を持つシンボルと、その値の範囲 (<see cref="VariantSpace.ValueSymbols"/>)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>条件の中の比較を、値の条件 (<see cref="VariantValues.Atom"/>) の論理和として読む。</b>
    /// <c>QUALITY</c> が 0 / 1 / 2 をとるなら、<c>#if QUALITY &gt;= 1</c> は <c>QUALITY==1 ∨ QUALITY==2</c> である。
    /// 値の条件が、記号として残す名前 (<see cref="BothBranchSymbols"/> など) に入っていれば記号として、入っていなければ値を解いて読む。
    /// </para>
    /// <para>
    /// 値を持つシンボルは、どの構成でも定義されている (<c>defined(QUALITY)</c> は常に真)。
    /// 既定は空で、値を持つシンボルは無い (Unity)。
    /// </para>
    /// </remarks>
    public ImmutableDictionary<string, ImmutableArray<int>> ValueSymbols { get; init; } =
        ImmutableDictionary<string, ImmutableArray<int>>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>
    /// 構成によって整数の値が違うマクロ (条件ごとの定数のマクロ) を、使用する文を複製せずに 1 つのリテラルとして残すかどうか。
    /// </summary>
    /// <remarks>
    /// 残したリテラルには、定義の条件と値の組を付ける (<see cref="ShaderSyntaxToken.ConstantChoices"/>)。値を見る判定は、意味解析が構成ごとに行う。
    /// 値を構成ごとに判定できない言語 (HLSL 以外) では使用しない。
    /// </remarks>
    internal bool ConstantMacros { get; init; }

    /// <summary>
    /// 条件ごとの定数のマクロとして残さない名前。型の引数などの、値によって型が変わる位置で使用した名前である (前処理し直すときに渡す)。
    /// </summary>
    internal ImmutableHashSet<string> ExcludedConstantMacros { get; init; } = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    /// <summary>
    /// 展開したコードの言語 (HLSL など) の設定。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 展開そのものはほぼ言語に依らない。言語に依るのは、巻き上げで複製した断片が文として読めるかの判定と、
    /// 使えない指令を報告するときの、どこで使えないかを伝える名前だけである。
    /// 構文解析とルールも、展開と同じ設定からこれを読む。
    /// </para>
    /// <para>
    /// <see langword="null"/> なら、巻き上げをしない。
    /// </para>
    /// </remarks>
    public ShaderLanguageOptions? Language { get; init; }

    /// <summary>使えない構文を報告するとき (HL0003) に入れる、どこで使えないかを伝える名前。</summary>
    /// <returns>名前。言語が無ければ空。</returns>
    internal string DescribeUnavailable() => Language?.DescribeUnavailable() ?? string.Empty;

    /// <summary>
    /// 使えない指令として報告する名前。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 環境が受け付けない指令のためにある。Unity のシェーダーのコンパイルは <c>#line</c> をエラーにする
    /// ("syntax error: unexpected token 'line'")。DXC はそのまま受け付ける。
    /// </para>
    /// <para>
    /// 既定は空で、どれも報告しない。<c>#line</c> は形だけを検査し、行番号は付け替えない。
    /// </para>
    /// </remarks>
    public ImmutableHashSet<string> UnsupportedDirectives { get; init; } =
        ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    /// <summary>
    /// 展開のしかたを変える設定をまとめた指紋。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>取り込みの展開結果を使い回してよいかの鍵の一部である
    /// (<see cref="IncludeCache"/>)。</b>
    /// 同じヘッダでも、両方の分岐を残すシンボルが違えば結果は変わる。
    /// </para>
    /// <para>
    /// 定義済みマクロと <c>Prelude</c> はマクロ表に入るので、
    /// マクロ表のハッシュ側で見ている。ここでは見ない。
    /// 解決器は指紋に入れず、キャッシュを解析 1 回分の寿命にすることで揃えている。
    /// ただし、単位ごとに中身を変える解決器は、その違いを指紋に出す (<see cref="IIncludeResolver.CacheFingerprint"/>)。
    /// </para>
    /// </remarks>
    public int FingerprintForCache
    {
        get
        {
            HashCode hash = default;

            hash.Add(MaxIncludeDepth);
            hash.Add(CommentLineContinuation);
            hash.Add(ReportsUnterminatedComment);
            hash.Add(NestedBlockComments);

            // 単位ごとに取り込みの中身が変わる (Unreal の GeneratedUniformBuffers.ush)。
            // 入れないと、その取り込みを含むヘッダ (Common.ush) の展開結果を、別の単位の中身のまま使い回す。
            hash.Add(IncludeResolver?.CacheFingerprint, StringComparer.Ordinal);

            // 言語で、巻き上げた断片が文として読めるかの判定 (IsCompleteUnits) と、
            // 使えない指令の報告の文 (DescribeUnavailable、HL0003) が変わる。
            // 言語の設定そのものは入れない。コンパイラと HLSL のバージョンの並びを作るたびに別の値になり、使い回しが当たらなくなる。
            hash.Add(Language?.GetType());

            // FXC と DXC で、関数形式マクロの実引数の区切り方が違う (ShaderLanguageOptions.ExpandsMacroArgumentsBeforeSplitting)。
            hash.Add(Language?.ExpandsMacroArgumentsBeforeSplitting);
            hash.Add(DescribeUnavailable(), StringComparer.Ordinal);
            hash.Add(ReportUnresolvedIncludes);

            // 代替のマクロはマクロ表に入らないので、ここで見る。定義されていない名前の展開が変わる。
            hash.Add(FallbackMacros);

            // 利用者のファイルかどうかで、マクロの本体と実引数に残す位置が変わる。
            hash.Add(IsUserInclude);
            hash.Add(BothBranchSymbols.Count);

            foreach (string keyword in BothBranchSymbols.OrderBy(k => k, StringComparer.Ordinal))
            {
                hash.Add(keyword, StringComparer.Ordinal);
            }

            // 構成によって変わる条件かどうかで、並べるかどうかが変わる。
            hash.Add(ConfigurationSymbols.Count);

            foreach (string symbol in ConfigurationSymbols.OrderBy(k => k, StringComparer.Ordinal))
            {
                hash.Add(symbol, StringComparer.Ordinal);
            }

            // 成り立たない分岐は並べないので、制約が違えばヘッダの展開結果も変わる。
            foreach ((string first, string second) in SymbolConstraints.ExclusivePairs
                         .OrderBy(p => p.First, StringComparer.Ordinal)
                         .ThenBy(p => p.Second, StringComparer.Ordinal))
            {
                hash.Add(first, StringComparer.Ordinal);
                hash.Add(second, StringComparer.Ordinal);
            }

            foreach (ImmutableArray<string> group in SymbolConstraints.RequiredGroups)
            {
                hash.Add(group.Length);

                foreach (string symbol in group)
                {
                    hash.Add(symbol, StringComparer.Ordinal);
                }
            }

            // ヘッダの条件を記号として読むかどうかで、そのヘッダの展開結果が変わる。
            hash.Add(IncludedDeclaredSymbols.Count);

            foreach (string symbol in IncludedDeclaredSymbols.OrderBy(s => s, StringComparer.Ordinal))
            {
                hash.Add(symbol, StringComparer.Ordinal);
            }

            // 並べてよい領域が決められていれば、ヘッダの中の判断もそれに従う。
            hash.Add(MergeOnlyRegions?.ContentHash ?? 0);

            // 値を持つシンボルが違えば、ヘッダの条件の読み方が変わる。
            foreach ((string name, ImmutableArray<int> values) in ValueSymbols.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                hash.Add(name, StringComparer.Ordinal);

                foreach (int value in values)
                {
                    hash.Add(value);
                }
            }

            // 条件ごとの定数のマクロとして残すかどうかで、ヘッダの展開結果 (複製するか、リテラルに残すか) が変わる。
            hash.Add(ConstantMacros);

            foreach (string macro in ExcludedConstantMacros.Order(StringComparer.Ordinal))
            {
                hash.Add(macro, StringComparer.Ordinal);
            }

            // 取り込みとして扱う指令と、報告する指令が違えば、ヘッダの展開結果と診断が変わる。
            foreach (ImmutableHashSet<string> directives in (ImmutableHashSet<string>[])[AdditionalIncludeDirectives, UnsupportedDirectives])
            {
                hash.Add(directives.Count);

                foreach (string directive in directives.Order(StringComparer.Ordinal))
                {
                    hash.Add(directive, StringComparer.Ordinal);
                }
            }

            return hash.ToHashCode();
        }
    }
}

/// <summary>
/// <c>#pragma</c> 指令 1 件。
/// </summary>
/// <param name="Tokens">指令の内容 (<c>#pragma</c> 自体を除く)。</param>
/// <param name="NameToken">最初のトークン。<c>vertex</c> や <c>multi_compile</c> にあたる。</param>
/// <remarks>
/// プリプロセッサは <c>#pragma</c> を解釈せず、そのまま記録する。
/// 意味はコンパイラごとに異なり、Unity 固有の指令
/// (<c>vertex</c> / <c>fragment</c> / <c>target</c> / <c>multi_compile</c>) も多い。
/// これらはルールが必要とするため、捨てずに残す必要がある。
/// </remarks>
public readonly record struct PragmaDirective(
    ImmutableArray<ShaderSyntaxToken> Tokens,
    ShaderSyntaxToken NameToken)
{
    /// <summary>指令名 (<c>vertex</c>、<c>multi_compile</c> など)。</summary>
    public string Name => NameToken.Text;

    /// <summary>指令名を除いた引数のトークン。</summary>
    public IEnumerable<ShaderSyntaxToken> Arguments => Tokens.Skip(1);
}

/// <summary>
/// 展開の順番を覚えておく指令 (GLSL の <c>#version</c> と <c>#extension</c>)。
/// </summary>
/// <param name="Directive">指令の名前のトークン (<c>extension</c> など)。</param>
/// <param name="Tokens">指令の名前の後ろのトークン。</param>
/// <param name="OutputIndex">この指令の後に出力したトークンの、出力の中での最初の位置。指令より前に出力したトークンは、これより前にある。</param>
/// <remarks>
/// GLSL の <c>#extension</c> は、書いた位置より後ろのコードにだけ効く (glslang)。
/// 構文木のトークンを出力の中の位置と比べれば、そのトークンの時点で有効な拡張が分かる。
/// </remarks>
public readonly record struct RecordedDirective(
    ShaderSyntaxToken Directive,
    ImmutableArray<ShaderSyntaxToken> Tokens,
    int OutputIndex);

/// <summary>
/// <c>#if</c> / <c>#elif</c> の式で評価した、定義されていないマクロ 1 つ。
/// </summary>
/// <param name="Directive">指令の名前のトークン (<c>if</c> / <c>elif</c>)。</param>
/// <param name="Name">マクロの名前。</param>
public readonly record struct UndefinedConditionIdentifier(ShaderSyntaxToken Directive, string Name);

/// <summary>
/// 条件付きで出力へ入れたトークンの範囲。
/// </summary>
/// <param name="Start">出力トークン列での開始位置。</param>
/// <param name="Length">トークンの数。</param>
/// <param name="Condition">この範囲が存在する条件。</param>
/// <remarks>
/// <c>BothBranchSymbols</c> に入れたシンボルの <c>#ifdef</c> では、
/// どちらの分岐も捨てずに並べる。
/// どちらの条件のもとにあるかはここに残す。
/// </remarks>
public readonly record struct ConditionalTokenRange(
    int Start,
    int Length,
    SymbolCondition Condition)
{
    /// <summary>
    /// 条件で中身が変わるマクロを使う文を、定義ごとに複製した範囲かどうか (条件の巻き上げ)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>巻き上げた範囲は、位置で条件を引いてはならない。</b>
    /// 複製はどれも同じ位置から作られるので、ソース上の範囲に直すと
    /// <c>_A</c> の複製と <c>!_A</c> の複製が同じ場所に重なる。
    /// </para>
    /// <para>
    /// 複製ごとに別のトークンのインスタンスを持たせてあるので、トークンで引く。
    /// </para>
    /// </remarks>
    public bool IsHoisted { get; init; }
}

/// <summary>
/// 現れた <c>#include</c> 1 件分。
/// </summary>
/// <param name="Path">書かれていたパス。</param>
/// <param name="Location">パスが書かれている位置。<c>"..."</c> や <c>&lt;...&gt;</c> の全体を指す。</param>
/// <param name="ResolvedFilePath">解決できたファイルの実際のパス。解決できなかった場合は <see langword="null"/>。</param>
/// <remarks>
/// <para>
/// <b>書かれたパスと、実際に読んだファイルは別物である。</b>
/// <c>Packages/com.unity.render-pipelines.universal/...</c> は実在するフォルダーではなく、
/// パッケージの実体は <c>Library/PackageCache</c> の下にある。
/// 「どこへ飛べばよいか」に答えるには、解決後のパスが要る。
/// </para>
/// <para>
/// 位置も要る。どの <c>#include</c> の話かを行で示せなければ、
/// 利用者は自分のファイルのどこを直せばよいか分からない。
/// </para>
/// </remarks>
public readonly record struct IncludeReference(
    string Path,
    Location Location,
    string? ResolvedFilePath)
{
    /// <summary>解決できたかどうか。</summary>
    public bool IsResolved => ResolvedFilePath is not null;

    /// <summary>
    /// 解決できなかったが、読んでよい範囲の外にファイルがあった場合、そのパス。無ければ <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 「見つからない」と「あるが読まなかった」では直し方が違う。後者は探索パスを足せば読める。
    /// </remarks>
    public string? OutsideBoundaryPath { get; init; }

    /// <summary>取り込んだファイルを UTF-16 として読んだかどうか (BOM の有無によらない)。</summary>
    /// <remarks>Unity は UTF-16 のファイルを読めない (UN0001)。DXC は読める。</remarks>
    public bool IsUtf16 { get; init; }

    /// <summary>
    /// 書いたファイルから引けず、解析しているファイルからの相対で引き直して見つけたか
    /// (<see cref="PreprocessorOptions.FallbackIncludingFilePath"/>)。
    /// </summary>
    /// <remarks>Unity では通るが、別のシェーダーから取り込むと見つからなくなる (UN0102)。</remarks>
    public bool IsResolvedFromFallback { get; init; }

    /// <summary>取り込みに使った指令の名前 (<c>include</c>、Unity の <c>include_with_pragmas</c>)。</summary>
    public string Directive { get; init; } = "include";
}

/// <summary>
/// 条件が外れて読み飛ばした分岐 1 つ分。
/// </summary>
/// <param name="Location">
/// 分岐を始めた指令の名前の終わりから、分岐を閉じた指令の名前の始まりまで。
/// 指令の行そのものは非活性ではないので、行で表すときは始まりの次の行から数える。
/// </param>
/// <param name="ConditionSymbols">この <c>#if</c> の連なりの条件に書かれた名前。</param>
/// <remarks>
/// <para>
/// <b>解析しているファイルに書かれた分岐だけを残す。</b>
/// 取り込んだヘッダの分岐はエディタに表示する先が無く、
/// URP のヘッダには数千の分岐がある。
/// </para>
/// <para>
/// <b>外側が非活性なら、内側の分岐は残さない。</b>
/// 外側の範囲がそれを丸ごと含んでいる。
/// </para>
/// <para>
/// 条件の名前を持つのは、この構成で外れたことが「どの構成でも外れる」ことを意味しない場合があるためである。
/// 展開しなかったシンボルで守られた分岐は、別の構成では通る。
/// </para>
/// </remarks>
public readonly record struct InactiveRegion(Location Location, ImmutableArray<string> ConditionSymbols);

/// <summary>
/// 構成によって結果が変わる <c>#if</c> の連なり 1 つの範囲。
/// </summary>
/// <param name="FilePath">指令が書かれたファイルのパス。</param>
/// <param name="Start"><c>#if</c> 系の指令名のトークンの開始位置。</param>
/// <param name="End"><c>#endif</c> の指令名のトークンの終了位置。</param>
/// <param name="Symbols">連なりの条件が見ているキーワード。条件付きで覚えたマクロを通して見ているものも含む。</param>
/// <param name="DependsOnMacros">
/// 条件が、どのキーワードで変わるのか分からないマクロ (構成で変わる分岐の中で定義されたもの) を見ているかどうか。
/// </param>
/// <remarks>
/// <b>木の違いを、どのキーワードが起こしたのかを知るために持つ。</b>
/// 互いに関係しないキーワードを 1 つの構成でまとめて有効にしたとき、
/// 既定の木との違いがどのキーワードの領域の中にあるかで、そのキーワードの条件を付ける。
/// 解析しているファイルだけでなく、取り込んだヘッダの連なりも持つ。外側が読み飛ばされた連なりは持たない。
/// </remarks>
public readonly record struct KeywordRegion(
    string FilePath,
    int Start,
    int End,
    ImmutableArray<string> Symbols,
    bool DependsOnMacros);

/// <summary>
/// 両方の分岐を並べた領域 1 つの位置。
/// </summary>
/// <param name="FilePath">指令が書かれたファイルのパス。</param>
/// <param name="Start">指令名のトークンの開始位置。</param>
public readonly record struct MergedRegion(string FilePath, int Start);

/// <summary>
/// 並べてよい領域の集まり。
/// </summary>
/// <remarks>
/// 中身のハッシュを 1 度だけ求めて持つ。取り込みの展開結果を使い回す鍵に入れるが
/// (<see cref="PreprocessorOptions.FingerprintForCache"/>)、鍵は取り込みのたびに作る。
/// </remarks>
public sealed class MergedRegionSet
{
    private readonly FrozenSet<MergedRegion> _regions;

    /// <summary>集まりを作る。</summary>
    /// <param name="regions">並べてよい領域。</param>
    public MergedRegionSet(IEnumerable<MergedRegion> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);

        _regions = regions.ToFrozenSet();

        // 順序によらないように、要素ごとのハッシュを足し合わせる。
        int hash = _regions.Count;

        foreach (MergedRegion region in _regions)
        {
            hash = unchecked(hash + HashCode.Combine(StringComparer.Ordinal.GetHashCode(region.FilePath), region.Start));
        }

        ContentHash = hash;
    }

    /// <summary>中身のハッシュ。</summary>
    public int ContentHash { get; }

    /// <summary>領域の数。</summary>
    public int Count => _regions.Count;

    /// <summary>その位置の領域を並べてよいかを判定する。</summary>
    /// <param name="region">領域の位置。</param>
    /// <returns>並べてよければ <see langword="true"/>。</returns>
    public bool Contains(MergedRegion region) => _regions.Contains(region);
}

/// <summary>
/// 同時に定義されている必要があるシンボルの組。
/// </summary>
/// <param name="Symbols">組のシンボル。名前順に並ぶ。</param>
/// <param name="Location">
/// その組でしか通らない分岐を始めた指令の名前の位置。
/// 同じ組でしか通らない分岐が何か所もあれば、最初の 1 か所。
/// </param>
/// <remarks>
/// 位置を持つのは、その構成を展開しなかったときに、どこが読まれていないのかを指すためである。
/// 組のシンボルの名前だけでは、入れ子の内側と外側のどちらを見ればよいかが分からない。
/// </remarks>
public readonly record struct SymbolCombination(ImmutableArray<string> Symbols, Location Location);

/// <summary>両方の分岐を並べなかった理由。</summary>
public enum BothBranchDeclineReason
{
    /// <summary>既定の構成が並べなかった領域なので、構成ごとの展開でも並べない。</summary>
    OutsideDefaultMergedRegions,

    /// <summary>指令がファイルではなくマクロの展開から来た。</summary>
    NotInFile,

    /// <summary>外側の条件が両方の分岐を並べていない。</summary>
    OuterNotMerged,

    /// <summary>分岐の中身が構文の単位で閉じていない。</summary>
    RegionNotSelfContained,

    /// <summary>分岐の中でコードに使われるマクロを定義している。</summary>
    RegionDefinesMacros,

    /// <summary>分岐ごとに取り込むファイルを切り替えている。</summary>
    RegionSwitchesIncludes,

    /// <summary>分岐が閉じられていない。</summary>
    RegionUnterminated,

    /// <summary>分岐の中で、構成によって定義が変わるマクロを呼んでいる。</summary>
    CallsConfigurationDependentMacro,

    /// <summary>条件式をシンボルの条件として読めない。</summary>
    UnreadableCondition,

    /// <summary>並べなかった <c>#if</c> に続く <c>#elif</c>。</summary>
    FollowsUnmergedBranch,
}

/// <summary>両方の分岐を並べなかった記録 1 件。</summary>
/// <param name="Symbol">並べなかったシンボル。</param>
/// <param name="Reason">理由。</param>
/// <param name="FilePath">その指令が書かれたファイル。</param>
/// <remarks>
/// 並べなかったシンボルは構成ごとに展開し直す (バリアント)。
/// なぜバリアントが要ったのかを後から数えるために残す。挙動には使わない。
/// </remarks>
public readonly record struct BothBranchDecline(string Symbol, BothBranchDeclineReason Reason, string FilePath)
{
    /// <summary>並べなかった条件の指令名 (<c>ifdef</c> など) の、<see cref="FilePath"/> での位置。</summary>
    /// <remarks>
    /// <b>どの <c>#if</c> のせいで構成ごとの展開が要ったのかを、利用者が確かめるのに使う</b> (<c>--inspect</c>)。
    /// 理由だけでは、同じシンボルを見ている条件が何か所もあるとき、直す場所が分からない。
    /// </remarks>
    public TextSpan? DirectiveSpan { get; init; }
}

/// <summary>
/// プリプロセッサの実行結果。
/// </summary>
/// <param name="Tokens">
/// マクロを展開し、指令と非活性領域を取り除いたトークン列。構文解析はこれを入力とする。
/// </param>
/// <param name="Diagnostics">プリプロセッサが検出した問題。</param>
/// <param name="Pragmas">現れた <c>#pragma</c> 指令。</param>
/// <param name="ResolvedIncludes">解決できた include のパス。</param>
/// <param name="UnresolvedIncludes">解決できなかった include のパス。</param>
/// <param name="Macros">処理完了時点で定義されているマクロ。</param>
/// <param name="SkippedIdentifiers">
/// 条件分岐の非活性領域にのみ現れた識別子。
/// </param>
/// <param name="ConditionalIdentifiers">
/// <c>#if</c> / <c>#ifdef</c> の条件で参照された名前。
/// <c>#pragma shader_feature</c> で宣言されていないシンボルを見つけるために使う。
/// </param>
/// <param name="Includes">
/// 現れた <c>#include</c> と、それぞれが解決できたかどうか。
/// 行を指した報告と、取り込み先へ飛ぶ操作に使う。
/// </param>
/// <param name="ConditionalRegions">
/// 条件付きで残したトークンの範囲。
/// <see cref="PreprocessorOptions.BothBranchSymbols"/> を指定しない限り空である。
/// </param>
/// <param name="DeclinedBothBranchSymbols">
/// 両方の分岐を残すつもりだったが、領域の形のせいで残せなかったシンボル。
/// 1 か所でも残せなかったシンボルは、まだ構成ごとの展開が要る。
/// </param>
public readonly record struct PreprocessResult(
    ImmutableArray<ShaderSyntaxToken> Tokens,
    ImmutableArray<Diagnostic> Diagnostics,
    ImmutableArray<PragmaDirective> Pragmas,
    ImmutableArray<string> ResolvedIncludes,
    ImmutableArray<string> UnresolvedIncludes,
    ImmutableDictionary<string, MacroDefinition> Macros,
    ImmutableArray<string> SkippedIdentifiers,
    ImmutableArray<ShaderSyntaxToken> ConditionalIdentifiers,
    ImmutableArray<IncludeReference> Includes,
    ImmutableArray<ConditionalTokenRange> ConditionalRegions,
    ImmutableArray<string> DeclinedBothBranchSymbols)
{
    /// <summary>
    /// 解析しているファイルの中で、条件が外れて読み飛ばした分岐。
    /// </summary>
    /// <remarks>
    /// エディタで、効いていないコードを薄く表示するために使う。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<InactiveRegion> InactiveRegions { get; init; }

    /// <summary>
    /// 取り込みの指令が伝えないので、コンパイルで使われない <c>#pragma</c> (<see cref="PreprocessorOptions.PragmaIncludeDirectives"/>)。
    /// </summary>
    /// <remarks>既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。</remarks>
    public ImmutableArray<PragmaDirective> IgnoredPragmas { get; init; }

    /// <summary>
    /// 展開の順番を覚えた指令 (GLSL の <c>#version</c> と <c>#extension</c>、どの構成でも到達する <c>#error</c>。
    /// <see cref="PreprocessorOptions.GlslRules"/> なら <c>#define</c> と <c>#undef</c> も)。読み飛ばした分岐の中のものは無い。
    /// </summary>
    public ImmutableArray<RecordedDirective> RecordedDirectives { get; init; } = [];

    /// <summary>
    /// <c>#if</c> / <c>#elif</c> の式で評価した、定義されていないマクロ。
    /// <see cref="PreprocessorOptions.RecordUndefinedConditionIdentifiers"/> のときだけ記録する。短絡で評価しない側のものは無い。
    /// </summary>
    public ImmutableArray<UndefinedConditionIdentifier> UndefinedConditionIdentifiers { get; init; } = [];

    /// <summary>
    /// 到達した、読んでいる <c>#error</c> の位置。並べた分岐の中のものは数えない。
    /// </summary>
    /// <remarks>既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。</remarks>
    public ImmutableArray<Location> ReachedErrorDirectives { get; init; }

    /// <summary>
    /// 並べた分岐の中で到達した、読んでいる <c>#error</c> の位置と、その分岐の条件 (宣言されたシンボルで表す)。
    /// </summary>
    /// <remarks>
    /// その条件の構成はコンパイルできない。構成ごとの木を作らずに並べた分岐なので、<see cref="ReachedErrorDirectives"/> とは分けて持つ。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<KeyValuePair<Location, SymbolCondition>> ConditionalErrorDirectives { get; init; }

    /// <summary>
    /// 両方の分岐を並べなかった記録。シンボル・理由・ファイルの組ごとに 1 件。
    /// </summary>
    /// <remarks>
    /// <see cref="DeclinedBothBranchSymbols"/> の理由の内訳である。計測のためにあり、挙動には使わない。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<BothBranchDecline> BothBranchDeclines { get; init; }

    /// <summary>
    /// 取り込んだファイルの非活性領域に現れた識別子。
    /// </summary>
    /// <remarks>
    /// <see cref="SkippedIdentifiers"/> のうち、取り込んだファイルに現れたもの。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<string> SkippedIncludedIdentifiers { get; init; }

    /// <summary>
    /// 解析しているファイル自身の非活性領域に現れた識別子。位置を持つ。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>名前だけでなく位置を持つのは、別の構成がその場所を解析したかを確かめるためである。</b>
    /// <c>#ifdef _A</c> の中は、<c>_A</c> を有効にした構成では読まれている。
    /// そこに宣言があれば、その構成の木に載っている。
    /// 名前だけで「どこかで読み飛ばされた名前は宣言済み」と扱うと、
    /// 既定の構成で使っている未宣言の名前が、別の構成で読み飛ばされただけで見逃される。
    /// </para>
    /// <para>
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </para>
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> SkippedRootIdentifiers { get; init; }

    /// <summary>
    /// 利用者が書いたヘッダの非活性領域に現れた識別子。位置を持つ。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="SkippedRootIdentifiers"/> と同じく、別の構成がその場所を解析したかを確かめるために位置を持つ。
    /// <see cref="SkippedIncludedIdentifiers"/> には含まない。
    /// </para>
    /// <para>
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </para>
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> SkippedUserHeaderIdentifiers { get; init; }

    /// <summary>
    /// 1 つずつ有効にしただけでは通らない、条件に書かれたシンボルの組。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>#if defined(_A) &amp;&amp; defined(_B)</c> のように論理積で守られた領域や、
    /// <c>#ifdef _A</c> の中の <c>#ifdef _B</c> のように入れ子で守られた領域を、
    /// 両方の分岐を並べる形で扱えなかった場合に入る。
    /// その領域の中のコードは、<c>_A</c> だけ・<c>_B</c> だけの構成には現れない。
    /// </para>
    /// <para>
    /// 入れ子は、外側の分岐の条件をすべて掛け合わせて組にする。
    /// 外側を読み飛ばしていても、入れ子の条件は読む。
    /// シンボルとして読むのは <see cref="PreprocessorOptions.DeclaredSymbols"/> にある名前だけである。
    /// </para>
    /// <para>
    /// 解析しているファイルに書かれた条件だけを入れる。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </para>
    /// </remarks>
    public ImmutableArray<SymbolCombination> RequiredSymbolCombinations { get; init; }

    /// <summary>
    /// 並べた分岐で定義したマクロがコードとして展開された、その分岐の条件が見ているシンボル。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>このシンボルを並べた結果は信用できない。</b>
    /// マクロ表は 1 つしかないので、並べた分岐の <c>#define</c> はどの構成でも効く。
    /// 条件の中でしか使われない前提で並べているが、コードとして展開されたらその前提は崩れている。
    /// </para>
    /// <para>
    /// 呼び出し側は、このシンボルを並べる対象から外して展開し直す
    /// (<c>ShaderCompilation.Build</c>)。取り込んだヘッダが使っている場合も、ここで分かる。
    /// </para>
    /// </remarks>
    public ImmutableArray<string> MergedMacroConflicts { get; init; }

    /// <summary>構成によって結果が変わった <c>#if</c> の連なりの範囲。取り込んだヘッダの分も含む。</summary>
    /// <remarks>既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。</remarks>
    public ImmutableArray<KeywordRegion> KeywordRegions { get; init; }

    /// <summary>
    /// 分岐の中でマクロを定義・削除するか、ヘッダを取り込むキーワード。読み飛ばした分岐の分も含む。
    /// 名前がそのままコードに現れたキーワードも含む。
    /// </summary>
    /// <remarks>
    /// 有効にすると、そのキーワードを見ている連なりの外の展開まで変わりうる。
    /// 条件がマクロの本体を通してキーワードを見ている場合 (<c>#define REQUIRE_NORMAL defined(_A)</c> と <c>#if REQUIRE_NORMAL</c>) も、
    /// その中の <c>#define</c> で数える。既定値 (<c>default</c>) のままのこともある。
    /// </remarks>
    public ImmutableArray<string> MacroAffectingSymbols { get; init; }

    /// <summary>
    /// 解析しているファイルに書かれた <c>#define</c> と、その定義に通る条件。読み飛ばした分岐の分も含む。
    /// </summary>
    /// <remarks>
    /// <b>マクロ表 (<see cref="Macros"/>) には、既定の構成で最後に効いた定義しか残らない。</b>
    /// <c>#ifdef _A</c> と <c>#else</c> で書き分けた定義の、もう一方を説明するのに使う (エディタのホバー)。
    /// 定義の <see cref="MacroDefinition.NameToken"/> は書かれた位置を指す。
    /// </remarks>
    internal ImmutableArray<(MacroDefinition Definition, SymbolCondition Condition)> WrittenDefinitions { get; init; } = [];

    /// <summary>
    /// 解析しているファイルに書かれた、どの構成でも成り立たない <c>#if</c> / <c>#elif</c> の条件 (CF0203)。
    /// </summary>
    internal ImmutableArray<NeverTrueCondition> NeverTrueConditions { get; init; } = [];

    /// <summary>両方の分岐を並べた領域の、指令名のトークンの位置。取り込んだヘッダの分も含む。</summary>
    /// <remarks>バリアントに同じ判断をさせるために使う (<see cref="PreprocessorOptions.MergeOnlyRegions"/>)。</remarks>
    public ImmutableArray<MergedRegion> MergedRegions { get; init; }

    /// <summary>
    /// 両方の分岐を並べた条件に現れたシンボル。
    /// </summary>
    /// <remarks>
    /// 中身が <c>#define</c> だけでトークンを出さない分岐も含む。
    /// <see cref="ConditionalRegions"/> には、トークンを出した分岐しか現れない。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<string> MergedSymbols { get; init; }

    /// <summary>
    /// コード (条件式の外) で展開した、値を持つシンボルの名前 (<see cref="PreprocessorOptions.ValueSymbols"/>)。
    /// </summary>
    /// <remarks>
    /// <c>[numthreads(THREADGROUP_SIZE, 1, 1)]</c> のように値をコードで使用すると、木は値ごとに違う。
    /// 条件に現れた値を並べても、ほかの値の構成を表したことにならない。
    /// </remarks>
    internal ImmutableArray<string> CodeValueSymbols { get; init; } = [];

    /// <summary>
    /// 値の出どころが付いたリテラル (<see cref="ShaderSyntaxToken.ValueSymbol"/>) としてコードに出した、値を持つシンボルの名前。
    /// </summary>
    /// <remarks>
    /// 構文と型は値によらない (条件ごとの定数)。値を求める側が構成ごとの値で判定すれば、1 本の木でどの値の構成も表せる。
    /// <c>##</c> でつないだり <c>#</c> で文字列にしたりした名前は、トークンが値によって変わるので <see cref="CodeValueSymbols"/> に入る。
    /// </remarks>
    internal ImmutableArray<string> ValueConstantSymbols { get; init; } = [];

    /// <summary>条件ごとの定数のマクロとしてリテラルに残した (<see cref="ShaderSyntaxToken.ConstantMacro"/>) マクロの名前。</summary>
    internal ImmutableArray<string> ConstantMacros { get; init; } = [];

    /// <summary>
    /// 条件ごとの定数のマクロを展開したリテラルを <c>##</c> でつないだか <c>#</c> で文字列にした、そのマクロの名前。
    /// つないだ結果は値によって別のトークンになるので、構成ごとの値で判定できない。前処理し直すときに条件ごとの定数のマクロから外す。
    /// </summary>
    internal ImmutableArray<string> PastedConstantMacros { get; init; } = [];

    /// <summary>
    /// 条件によって中身が変わるマクロを使う文を、定義ごとに複製した回数。
    /// </summary>
    /// <remarks>
    /// <b>この方式が実際に働いているかを測るためにある。</b>
    /// 指摘の数が変わらないことは「壊れていない」ことを示すが、
    /// 「使われている」ことも「安全である」ことも示さない
    /// (<see cref="HoistGiveUps"/> と合わせて見る)。
    /// </remarks>
    public int HoistedUnits { get; init; }

    /// <summary>文の切れ目を読み直した回数。</summary>
    /// <remarks>
    /// 記号を数えて決めた切れ目が、展開してみると文にならなかった回数である。
    /// 展開前のトークンだけでは切れ目が決まらないことの目安になる。
    /// </remarks>
    public int HoistRetries { get; init; }

    /// <summary>どの切れ目でも文にならず、複製を諦めた回数。</summary>
    /// <remarks>
    /// <b>0 であることは安全の証拠ではない。</b>
    /// 諦めた回数であって、取り違えたまま通した回数ではない。
    /// 取り違えたまま通っていないことは、構文解析で確かめている
    /// (<see cref="ShaderLanguageOptions.IsCompleteUnits"/>)。
    /// </remarks>
    public int HoistGiveUps { get; init; }

    /// <summary>
    /// 指定した名前が、非活性領域を含めてどこかに現れたかどうかを判定する。
    /// </summary>
    /// <param name="name">調べる識別子。</param>
    /// <returns>非活性領域に現れていた場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>これは誤検出を防ぐために不可欠である。</b>
    /// 展開は単一構成でしか行わないため、
    /// <c>#ifdef _NORMALMAP</c> の中で宣言された uniform は
    /// 別の構成を選んだ解析からは「存在しない」ように見える。
    /// </para>
    /// <para>
    /// 「宣言が見つからない」ことを根拠に診断を出すルールは、
    /// 非活性領域に名前が現れていないことも確かめなければならない。
    /// そうしないと、単に別の構成を選んだだけのコードを誤りとして報告してしまう。
    /// </para>
    /// </remarks>
    public bool AppearsInInactiveRegion(string name)
        => !SkippedIdentifiers.IsDefaultOrEmpty && SkippedIdentifiers.Contains(name, StringComparer.Ordinal);
}
