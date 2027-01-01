using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>単一構成を展開するプリプロセッサの設定。</summary>
/// <remarks>
/// <see cref="BothBranchSymbols"/> の分岐は同じトークン列に出力できる。
/// 同時に展開できなかった分岐は、呼び出し側が別の構成で展開する。
/// </remarks>
public sealed record PreprocessorOptions
{
    /// <summary>include の入れ子の上限。</summary>
    /// <remarks>循環 include は個別に検出するが、それとは別に深さの上限を設ける。循環していなくても病的に深い include 連鎖があれば解析が終わらなくなるためである。</remarks>
    public const int DefaultMaxIncludeDepth = 64;

    /// <summary>マクロ展開の上限段数。</summary>
    /// <remarks>相互再帰するマクロを完全に検出するのは難しいため、段数の上限で最終的な歯止めをかける。</remarks>
    public const int DefaultMaxExpansionDepth = 128;

    /// <summary>既定の設定。</summary>
    public static PreprocessorOptions Default { get; } = new();

    /// <summary>解析開始時に定義済みとするマクロ。名前から値への対応。</summary>
    public ImmutableDictionary<string, string> PredefinedMacros { get; init; } =
        ImmutableDictionary<string, string>.Empty;

    /// <summary>設定で与えたマクロのうち、展開したコードを、呼び出し位置に書かれたものとして報告するマクロ。</summary>
    /// <remarks>コンパイラの <c>-D</c> にあたる。定義の位置がないため、呼び出し位置を報告する。</remarks>
    internal ImmutableHashSet<string> CallSiteMacros { get; init; } = ImmutableHashSet<string>.Empty;

    /// <summary>すべての構成を 1 つのトークン列に残すシンボル。</summary>
    /// <remarks>
    /// 分岐の条件は <c>ConditionalRegions</c> に記録する。文の途中で分かれる部分は、文や宣言の全体を構成ごとに複製する。
    /// ここに含まないシンボルは、<see cref="PredefinedMacros"/> の値に固定する。既定は空。
    /// </remarks>
    public ImmutableHashSet<string> BothBranchSymbols { get; init; } =
        ImmutableHashSet<string>.Empty;

    /// <summary>分かれる構成が多すぎるために <see cref="BothBranchSymbols"/> から除いたシンボルと、その理由。結果にそのまま残す。</summary>
    internal ImmutableArray<BothBranchDecline> BothBranchDeclines { get; init; } = [];

    /// <summary>入力ファイル内の条件で、構成によって値が変わるシンボル。</summary>
    /// <remarks>
    /// 値を固定したシンボルについて、同時に有効にしないと通らない組を <c>RequiredSymbolCombinations</c> に記録する。既定は空。
    /// </remarks>
    public ImmutableHashSet<string> DeclaredSymbols { get; init; } =
        ImmutableHashSet<string>.Empty;

    /// <summary>成立しない分岐の展開や記録を省くためのシンボル制約。</summary>
    /// <remarks>排他グループの既定値は <see cref="PredefinedMacros"/> で指定する。既定は制約なし。</remarks>
    public SymbolConstraints SymbolConstraints { get; init; } = SymbolConstraints.Empty;

    /// <summary><c>#pragma once</c> を効かせるかどうか。既定は有効 (DXC / FXC と同じ)。</summary>
    /// <remarks>
    /// Unity は <c>#pragma once</c> を効かせない (2022.3 / 6.3 / 6.6 で、<c>#include</c> でも <c>#include_with_pragmas</c> でも 2 度目の取り込みが再定義のエラーになることを確かめた)。
    /// Unity の環境では無効にし、実際と同じく 2 度取り込む。
    /// </remarks>
    public bool HonorPragmaOnce { get; init; } = true;

    /// <summary>取り込んだファイルの <c>#pragma</c> を呼び出し側へ伝える取り込みの指令。<see langword="null"/> (既定) なら、どの取り込みも伝える。</summary>
    /// <remarks>
    /// Unity 2023.2 以降では、起点から <c>#include_with_pragmas</c> だけをたどって到達したファイルの <c>#pragma</c> を反映する。
    /// 2022.3 では通常の <c>#include</c> も対象。
    /// 反映しないものは <see cref="PreprocessResult.IgnoredPragmas"/> に記録する。
    /// </remarks>
    public ImmutableHashSet<string>? PragmaIncludeDirectives { get; init; }

    /// <summary>
    /// <c>#if</c> / <c>#elif</c> の式で評価した、定義されていないマクロを記録するか(<see cref="PreprocessResult.UndefinedConditionIdentifiers"/>)。
    /// 既定は記録しない。
    /// </summary>
    /// <remarks>
    /// GLSL ES では、<c>#if</c> の式に定義されていないマクロを書くと誤りである (glslang の「undefined macro in expression not allowed in es profile」)。
    /// C と HLSL と、ES でない GLSL では 0 として読む。
    /// </remarks>
    public bool RecordUndefinedConditionIdentifiers { get; init; }

    /// <summary>GLSL (glslang の Pp.cpp) の規則で前処理するか。既定は C の規則。</summary>
    /// <remarks>
    /// GLSL の条件式は 32 ビット、C の規則では 64 ビットで評価する。
    /// 評価に失敗した式は診断し、GLSL では分岐を有効、C の規則では無効とする。
    /// GLSL では行頭の <c>##</c> は指令として診断し、<c>#define</c>・<c>#undef</c> は予約名の検査用に記録する。
    /// </remarks>
    public bool GlslRules { get; init; }

    /// <summary>Unity のプリプロセッサの規則で前処理するか。既定は C の規則。</summary>
    /// <remarks>
    /// Unity は、コンパイラに渡す前に自前のプリプロセッサで展開する。2022.3・6.3・6.6 のコンパイル結果に基づく。
    /// 指令の余分な記述と、引数が存在しない指令は、通らない分岐の中でもエラーにする。可変長のマクロと、条件式の <c>?</c>・<c>%</c>・単項の <c>+</c> には対応しない。
    /// 2 つ目の <c>#else</c> と、名前として扱えない <c>#define</c> はエラーにせずに無視する。
    /// </remarks>
    public bool UnityRules { get; init; }

    /// <summary>行末に <c>\</c> を書いた <c>//</c> のコメントを、次の行へ続けるか。既定は続ける。</summary>
    /// <remarks>行の継続の無い GLSL のバージョンでは、コメントは行の終わりで終わる (<see cref="ShaderLexer.CommentLineContinuation"/>)。</remarks>
    public bool CommentLineContinuation { get; init; } = true;

    /// <summary>閉じていない複数行コメントを誤りとして報告するか。既定は報告する (<see cref="ShaderLexer.ReportsUnterminatedComment"/>)。</summary>
    public bool ReportsUnterminatedComment { get; init; } = true;

    /// <summary>複数行コメントを入れ子にできるか (WGSL)。既定はできない (<see cref="ShaderLexer.NestedBlockComments"/>)。</summary>
    public bool NestedBlockComments { get; init; }

    /// <summary>include を解決する仕組み。<see langword="null"/> の場合、include は解決されない。</summary>
    public IIncludeResolver? IncludeResolver { get; init; }

    /// <summary>取り込みを書いたファイルから引けなかったときに、代わりに「取り込みを書いたファイル」として引き直すファイル。<see langword="null"/> なら引き直さない。</summary>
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

    /// <summary>対象ファイルより先に処理するコード。<see langword="null"/> の場合は何も処理しない。</summary>
    /// <remarks>
    /// <para>
    /// C コンパイラの <c>-include</c> に相当する。
    /// Unity をインストールしていない環境でも解析を成立させるための仕組みである。
    /// <c>TEXTURE2D(_BaseMap)</c> や <c>CBUFFER_START(UnityPerMaterial)</c> は
    /// 展開されなければ宣言として成立せず、uniform を 1 つも取り出せない。
    /// </para>
    /// <para>
    /// 先頭に差し込むコードで定義したマクロは、後から本物のヘッダが同じ名前を定義すれば上書きされる。
    /// つまり実物があるときは必ず実物が勝つので、
    /// 先頭に差し込むコードは「実物が無かった場合の代替」としてのみ働く。
    /// </para>
    /// </remarks>
    public SourceText? Prelude { get; init; }

    /// <summary>未定義のマクロを展開するときだけ使用する <c>#define</c> 群。<see langword="null"/> なら使用しない。</summary>
    /// <remarks>
    /// マクロ表に登録しないため、<c>defined</c> や <c>#ifdef</c> の結果は変わらない。
    /// 先に登録すると、UnityInstancing.hlsl のように未定義の場合だけ実定義を登録するヘッダを妨げる (CF0312)。
    /// </remarks>
    public SourceText? FallbackMacros { get; init; }

    /// <summary>対象ファイルより先に、対象ファイルの一部として読むコード。<see langword="null"/> の場合は何も読まない。</summary>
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

    /// <summary>字句解析の結果を共有するキャッシュ。<see langword="null"/> の場合は毎回字句解析する。</summary>
    /// <remarks>同じヘッダを何度も取り込む場合、解析時間が大きく変わる。詳細は <see cref="TokenCache"/> を参照。</remarks>
    public TokenCache? TokenCache { get; init; }

    /// <summary>取り込みの展開結果を共有するキャッシュ。<see langword="null"/> の場合は毎回展開する。</summary>
    /// <remarks>同じヘッダを同じマクロの状態で取り込んだ場合に使い回す。詳細は <see cref="IncludeCache"/> を参照。</remarks>
    public IncludeCache? IncludeCache { get; init; }

    /// <summary>include の入れ子の上限。</summary>
    public int MaxIncludeDepth { get; init; } = DefaultMaxIncludeDepth;

    /// <summary>マクロ展開の上限段数。</summary>
    public int MaxExpansionDepth { get; init; } = DefaultMaxExpansionDepth;

    /// <summary>解決できなかった include を診断として報告するかどうか。</summary>
    /// <remarks>
    /// 既定で無効にしている。Unity をインストールしていない環境ではパッケージ配下のヘッダが軒並み解決できず、報告すると出力が埋まってしまう。
    /// 解決できなかったことは <c>UnresolvedIncludes</c> から取得でき、必要な層が必要な粒度で報告できる。
    /// </remarks>
    public bool ReportUnresolvedIncludes { get; init; }

    /// <summary>取り込んだファイルが、利用者が書いて直せるファイルかを、そのパスから判定する。<see langword="null"/> なら、解析しているファイルだけを利用者のファイルとする。</summary>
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

    /// <summary><c>#include</c> と同じく、ファイルを取り込む指令として扱う名前。</summary>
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

    /// <summary>値を持つシンボルと、その値の範囲 (<see cref="VariantSpace.ValueSymbols"/>)。</summary>
    /// <remarks>
    /// <para>
    /// 条件の中の比較を、値の条件 (<see cref="VariantValues.Atom"/>) の論理和として読む。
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
    /// 展開で言語に依るのは、言語に固有の指令と、使用できない指令を報告するときの名前だけである。
    /// 構文解析とルールも、同じ設定を参照する。
    /// </remarks>
    public ShaderLanguageOptions? Language { get; init; }

    /// <summary>使えない構文を報告するとき (HL0003) に入れる、どこで使えないかを伝える名前。</summary>
    /// <returns>名前。言語が無ければ空。</returns>
    internal string DescribeUnavailable() => Language?.DescribeUnavailable() ?? string.Empty;

    /// <summary>使えない指令として報告する名前。</summary>
    /// <remarks>
    /// 環境が受け付けない指令のためにある。既定は空で、どれも報告しない。
    /// </remarks>
    public ImmutableHashSet<string> UnsupportedDirectives { get; init; } =
        ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    /// <summary>環境の前処理が、行頭で <c>#define</c> に置き換えるマクロの名前。存在しない場合は <see langword="null"/>。</summary>
    internal string? DefineAlias { get; init; }

    /// <summary>取り込みキャッシュで展開設定を識別するハッシュ。</summary>
    /// <remarks>
    /// 既定のマクロと <see cref="Prelude"/> はマクロ表のハッシュで識別する。
    /// 取り込み先が解析単位で変わる解決器は <see cref="IIncludeResolver.CacheFingerprint"/> で区別する。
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

            // 言語で、使えない指令の報告の文 (DescribeUnavailable、HL0003) が変わる。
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

            hash.Add(UnityRules);
            hash.Add(DefineAlias, StringComparer.Ordinal);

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

/// <summary><c>#pragma</c> 指令 1 件。</summary>
/// <param name="Tokens">指令の内容 (<c>#pragma</c> 自体を除く)。</param>
/// <param name="NameToken">最初のトークン。<c>vertex</c> や <c>multi_compile</c> にあたる。</param>
/// <remarks>
/// プリプロセッサは <c>#pragma</c> を解釈せず、そのまま記録する。
/// 意味はコンパイラごとに異なり、Unity 固有の指令(<c>vertex</c> / <c>fragment</c> / <c>target</c> / <c>multi_compile</c>) も多い。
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

/// <summary>展開の順番を覚えておく指令 (GLSL の <c>#version</c> と <c>#extension</c>)。</summary>
/// <param name="Directive">指令の名前のトークン (<c>extension</c> など)。</param>
/// <param name="Tokens">指令の名前の後ろのトークン。</param>
/// <param name="OutputIndex">この指令の後に出力したトークンの、出力の中での最初の位置。指令より前に出力したトークンは、これより前にある。</param>
/// <remarks>
/// GLSL の <c>#extension</c> は、書いた位置より後ろのコードにだけ効く (glslang)。 構文木のトークンを出力の中の位置と比べれば、そのトークンの時点で有効な拡張が分かる。
/// </remarks>
public readonly record struct RecordedDirective(
    ShaderSyntaxToken Directive,
    ImmutableArray<ShaderSyntaxToken> Tokens,
    int OutputIndex);

/// <summary><c>#if</c> / <c>#elif</c> の式で評価した、定義されていないマクロ 1 つ。</summary>
/// <param name="Directive">指令の名前のトークン (<c>if</c> / <c>elif</c>)。</param>
/// <param name="Name">マクロの名前。</param>
public readonly record struct UndefinedConditionIdentifier(ShaderSyntaxToken Directive, string Name);

/// <summary>条件付きで出力へ入れたトークンの範囲。</summary>
/// <param name="Start">出力トークン列での開始位置。</param>
/// <param name="Length">トークンの数。</param>
/// <param name="Condition">この範囲が存在する条件。</param>
/// <remarks><c>BothBranchSymbols</c> に入れたシンボルの <c>#ifdef</c> では、どちらの分岐も捨てずに並べる。どちらの条件のもとにあるかはここに残す。</remarks>
public readonly record struct ConditionalTokenRange(
    int Start,
    int Length,
    SymbolCondition Condition)
{
    /// <summary>構成ごとに複製した文や宣言の範囲か。</summary>
    /// <remarks>複製はどれも同じ位置を持つので、条件は位置ではなくトークンのインスタンスで取得する。</remarks>
    public bool IsHoisted { get; init; }
}

/// <summary>現れた <c>#include</c> 1 件分。</summary>
/// <param name="Path">書かれていたパス。</param>
/// <param name="Location">パスが書かれている位置。<c>"..."</c> や <c>&lt;...&gt;</c> の全体を指す。</param>
/// <param name="ResolvedFilePath">解決できたファイルの実際のパス。解決できなかった場合は <see langword="null"/>。</param>
/// <remarks>
/// <para>
/// 書かれたパスと、実際に読んだファイルは別物である。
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

    /// <summary>解決できなかったが、読んでよい範囲の外にファイルがあった場合、そのパス。無ければ <see langword="null"/>。</summary>
    /// <remarks>「見つからない」と「あるが読まなかった」では直し方が違う。後者は探索パスを足せば読める。</remarks>
    public string? OutsideBoundaryPath { get; init; }

    /// <summary>取り込んだファイルを UTF-16 として読んだかどうか (BOM の有無によらない)。</summary>
    /// <remarks>Unity は UTF-16 のファイルを読めない (UN0001)。DXC は読める。</remarks>
    public bool IsUtf16 { get; init; }

    /// <summary>
    /// 書いたファイルから引けず、解析しているファイルからの相対で引き直して見つけたか(<see cref="PreprocessorOptions.FallbackIncludingFilePath"/>)。
    /// </summary>
    /// <remarks>Unity では通るが、別のシェーダーから取り込むと見つからなくなる (UN0102)。</remarks>
    public bool IsResolvedFromFallback { get; init; }

    /// <summary>取り込みに使った指令の名前 (<c>include</c>、Unity の <c>include_with_pragmas</c>)。</summary>
    public string Directive { get; init; } = "include";
}

/// <summary>条件が外れて読み飛ばした分岐 1 つ分。</summary>
/// <param name="Location">分岐を始めた指令の名前の終わりから、分岐を閉じた指令の名前の始まりまで。指令の行そのものは非活性ではないので、行で表すときは始まりの次の行から数える。</param>
/// <param name="ConditionSymbols">この <c>#if</c> の連なりの条件に書かれた名前。</param>
/// <remarks>
/// <para>
/// 解析しているファイルに書かれた分岐だけを残す。
/// 取り込んだヘッダの分岐はエディタに表示する先が無く、
/// URP のヘッダには数千の分岐がある。
/// </para>
/// <para>
/// 外側が非活性なら、内側の分岐は残さない。
/// 外側の範囲がそれを丸ごと含んでいる。
/// </para>
/// <para>
/// 条件の名前を持つのは、この構成で外れたことが「どの構成でも外れる」ことを意味しない場合があるためである。
/// 展開しなかったシンボルで守られた分岐は、別の構成では通る。
/// </para>
/// </remarks>
public readonly record struct InactiveRegion(Location Location, ImmutableArray<string> ConditionSymbols);

/// <summary>同時に定義されている必要があるシンボルの組。</summary>
/// <param name="Symbols">組のシンボル。名前順に並ぶ。</param>
/// <param name="Location">その組でしか通らない分岐を始めた指令の名前の位置。同じ組でしか通らない分岐が何か所もあれば、最初の 1 か所。</param>
/// <remarks>位置を持つのは、その構成を展開しなかったときに、どこが読まれていないのかを指すためである。組のシンボルの名前だけでは、入れ子の内側と外側のどちらを見ればよいかが分からない。</remarks>
public readonly record struct SymbolCombination(ImmutableArray<string> Symbols, Location Location);

/// <summary>シンボルの構成を 1 つのトークン列に残せない理由。</summary>
public enum BothBranchDeclineReason
{
    /// <summary>1 つの文や宣言を構成ごとに複製すると、上限を超える。</summary>
    RegionNotSelfContained,

    /// <summary>1 回のマクロの使用を定義ごとに分けると、上限を超える。</summary>
    CallsConfigurationDependentMacro,
}

/// <summary>分かれる構成が多すぎて、1 つのトークン列に残せないシンボル。</summary>
/// <param name="Symbol">シンボル。</param>
/// <param name="Reason">理由。</param>
/// <param name="FilePath">解析しているファイル。</param>
/// <remarks>シンボルの値を固定し、有効にした構成は別の木で解析する。</remarks>
public readonly record struct BothBranchDecline(string Symbol, BothBranchDeclineReason Reason, string FilePath);

/// <summary>プリプロセッサの実行結果。</summary>
/// <param name="Tokens">マクロを展開し、指令と非活性領域を取り除いたトークン列。構文解析はこれを入力とする。</param>
/// <param name="Diagnostics">プリプロセッサが検出した問題。</param>
/// <param name="Pragmas">現れた <c>#pragma</c> 指令。</param>
/// <param name="ResolvedIncludes">解決できた include のパス。</param>
/// <param name="UnresolvedIncludes">解決できなかった include のパス。</param>
/// <param name="Macros">処理完了時点で定義されているマクロ。</param>
/// <param name="SkippedIdentifiers">条件分岐の非活性領域にのみ現れた識別子。</param>
/// <param name="ConditionalIdentifiers">
/// <c>#if</c> / <c>#ifdef</c> の条件で参照された名前。<c>#pragma shader_feature</c> で宣言されていないシンボルを見つけるために使う。
/// </param>
/// <param name="Includes">現れた <c>#include</c> と、それぞれが解決できたかどうか。行を指した報告と、取り込み先へ飛ぶ操作に使う。</param>
/// <param name="ConditionalRegions">
/// 条件付きで残したトークンの範囲。<see cref="PreprocessorOptions.BothBranchSymbols"/> を指定しない限り空である。
/// </param>
/// <param name="DeclinedBothBranchSymbols">
/// 分かれる構成が多すぎて、1 つのトークン列に残せないシンボル。<see cref="PreprocessorOptions.BothBranchSymbols"/> から除いて処理し直す必要がある。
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
    /// <summary>解析しているファイルの中で、条件が外れて読み飛ばした分岐。</summary>
    /// <remarks>エディタで、効いていないコードを薄く表示するために使う。既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。</remarks>
    public ImmutableArray<InactiveRegion> InactiveRegions { get; init; }

    /// <summary>利用者が書いたヘッダの中で、条件が外れて読み飛ばした分岐。</summary>
    internal ImmutableArray<InactiveRegion> UserHeaderInactiveRegions { get; init; } = [];

    /// <summary>定義が存在せず、代替の定義 (<see cref="PreprocessorOptions.FallbackMacros"/>) で展開した名前。</summary>
    internal ImmutableArray<ShaderSyntaxToken> FallbackMacroUses { get; init; } = [];

    /// <summary>
    /// 取り込みの指令が伝えないので、コンパイルで使われない <c>#pragma</c> (<see cref="PreprocessorOptions.PragmaIncludeDirectives"/>)。
    /// </summary>
    /// <remarks>既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。</remarks>
    public ImmutableArray<PragmaDirective> IgnoredPragmas { get; init; }

    /// <summary>
    /// 展開の順番を覚えた指令 (GLSL の <c>#version</c> と <c>#extension</c>、どの構成でも到達する <c>#error</c>。
    ///  <see cref="PreprocessorOptions.GlslRules"/> なら <c>#define</c> と <c>#undef</c> も)。読み飛ばした分岐の中のものは無い。
    /// </summary>
    public ImmutableArray<RecordedDirective> RecordedDirectives { get; init; } = [];

    /// <summary>
    /// <c>#if</c> / <c>#elif</c> の式で評価した、定義されていないマクロ。
    /// <see cref="PreprocessorOptions.RecordUndefinedConditionIdentifiers"/> のときだけ記録する。短絡で評価しない側のものは無い。
    /// </summary>
    public ImmutableArray<UndefinedConditionIdentifier> UndefinedConditionIdentifiers { get; init; } = [];

    /// <summary>到達した、読んでいる <c>#error</c> の位置。並べた分岐の中のものは数えない。</summary>
    /// <remarks>既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。</remarks>
    public ImmutableArray<Location> ReachedErrorDirectives { get; init; }

    /// <summary>並べた分岐の中で到達した、読んでいる <c>#error</c> の位置と、その分岐の条件 (宣言されたシンボルで表す)。</summary>
    /// <remarks>
    /// その条件の構成はコンパイルできない。構成ごとの木を作らずに並べた分岐なので、<see cref="ReachedErrorDirectives"/> とは分けて持つ。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<KeyValuePair<Location, SymbolCondition>> ConditionalErrorDirectives { get; init; }

    /// <summary>1 つのトークン列に残せないシンボルと、その理由。</summary>
    /// <remarks>
    /// <see cref="DeclinedBothBranchSymbols"/> の理由の内訳。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<BothBranchDecline> BothBranchDeclines { get; init; }

    /// <summary>取り込んだファイルの非活性領域に現れた識別子。</summary>
    /// <remarks>
    /// <see cref="SkippedIdentifiers"/> のうち、取り込んだファイルに現れたもの。
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<string> SkippedIncludedIdentifiers { get; init; }

    /// <summary>解析しているファイル自身の非活性領域に現れた識別子。位置を持つ。</summary>
    /// <remarks>
    /// <para>
    /// 名前だけでなく位置を持つのは、別の構成がその場所を解析したかを確認するためである。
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

    /// <summary>利用者が書いたヘッダの非活性領域に現れた識別子。位置を持つ。</summary>
    /// <remarks>
    /// <para>
    /// <see cref="SkippedRootIdentifiers"/> と同じく、別の構成がその場所を解析したかを確認するために位置を持つ。
    /// <see cref="SkippedIncludedIdentifiers"/> には含まない。
    /// </para>
    /// <para>
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </para>
    /// </remarks>
    public ImmutableArray<ShaderSyntaxToken> SkippedUserHeaderIdentifiers { get; init; }

    /// <summary>1 つずつ有効にしただけでは通らない、条件に書かれたシンボルの組。</summary>
    /// <remarks>
    /// <see cref="PreprocessorOptions.DeclaredSymbols"/> に、<see cref="PreprocessorOptions.BothBranchSymbols"/> に含まないシンボルがある場合だけ記録する。
    /// 結果は <c>default</c> の場合もある。
    /// </remarks>
    public ImmutableArray<SymbolCombination> RequiredSymbolCombinations { get; init; }

    /// <summary>解析しているファイルに書かれた <c>#define</c> と、その定義に通る条件。読み飛ばした分岐の分も含む。</summary>
    /// <remarks>
    /// マクロ表 (<see cref="Macros"/>) には、既定の構成で最後に効いた定義しか残らない。
    /// <c>#ifdef _A</c> と <c>#else</c> で書き分けた定義の、もう一方を説明するのに使う (エディタのホバー)。
    /// 定義の <see cref="MacroDefinition.NameToken"/> は書かれた位置を指す。
    /// </remarks>
    internal ImmutableArray<(MacroDefinition Definition, SymbolCondition Condition)> WrittenDefinitions { get; init; } = [];

    /// <summary>解析しているファイルに書かれた、どの構成でも成り立たない <c>#if</c> / <c>#elif</c> の条件 (CF0203)。</summary>
    internal ImmutableArray<NeverTrueCondition> NeverTrueConditions { get; init; } = [];

    /// <summary>すべての構成を残したシンボル。</summary>
    /// <remarks>
    /// 既定値 (<c>default</c>) のままのこともあるので、<c>IsDefaultOrEmpty</c> で確かめること。
    /// </remarks>
    public ImmutableArray<string> MergedSymbols { get; init; }

    /// <summary>
    /// 値の出どころが付いたリテラル (<see cref="ShaderSyntaxToken.ValueSymbol"/>) としてコードに出した、値を持つシンボルの名前。
    /// </summary>
    /// <remarks>
    /// 構文と型は値によらない (条件ごとの定数)。値を求める側が構成ごとの値で判定すれば、1 本の木でどの値の構成も表せる。
    /// </remarks>
    internal ImmutableArray<string> ValueConstantSymbols { get; init; } = [];

    /// <summary>条件ごとの定数のマクロとしてリテラルに残した (<see cref="ShaderSyntaxToken.ConstantMacro"/>) マクロの名前。</summary>
    internal ImmutableArray<string> ConstantMacros { get; init; } = [];

    /// <summary>構成ごとに複製した文と宣言の数。</summary>
    public int HoistedUnits { get; init; }

    /// <summary>指定した名前が、非活性領域を含めてどこかに現れたかどうかを判定する。</summary>
    /// <param name="name">調べる識別子。</param>
    /// <returns>非活性領域に現れていた場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// これは誤検出を防ぐために不可欠である。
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
