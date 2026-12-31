using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Semantics.Environments;

/// <summary>環境 (Unity、Unreal、独自エンジン) が、解析に与えるもの。言語に依らない部分。</summary>
/// <remarks>
/// <para>
/// 解析は環境の決まりを持たない。 どのシンボルが構成を切り替えるシンボルになるか、どの指令を受け付けるか、
/// コンパイル単位ごとに何を定義するかは、ここから受け取る。
/// </para>
/// <para>
/// 構成の空間は 2 回読む。取り込んだヘッダが宣言するシンボルは、取り込んでみるまで分からないためである。
/// </para>
/// <list type="number">
///   <item><description>展開の前: 単位のトークンから (<see cref="ReadDeclaredVariants"/>)</description></item>
///   <item><description>展開の後: 取り込んだ先を含む展開の結果から (<see cref="ReadVariants"/>)。足すものがあれば、解析が展開し直す</description></item>
/// </list>
/// </remarks>
public interface IShaderEnvironment
{
    /// <summary>環境の名前 (<c>unity</c> など)。</summary>
    string Name { get; }

    /// <summary>単位のコードを、環境の言語で読んで構文木を作る。</summary>
    /// <param name="text">読むコード。</param>
    /// <param name="options">展開の設定 (<see cref="PrepareUnit"/> で作ったもの)。</param>
    /// <param name="timings">段ごとの時間を受け取る先。<see langword="null"/> なら測らない。</param>
    /// <returns>構文木。</returns>
    /// <remarks>
    /// 言語ごとの環境の型が与える。HLSL を使う環境 (<see cref="IHlslEnvironment"/>) は HLSL として読む。入力がどれだけ壊れていても例外を投げないこと。
    /// </remarks>
    ShaderSyntaxTree Parse(SourceText text, PreprocessorOptions options, ISyntaxTimingRecorder? timings);

    /// <summary>環境の言語の型システム (型と組み込み関数)。意味解析とルールは、型の名前や組み込み関数をここから尋ねる。</summary>
    /// <remarks>
    /// HLSL を使う環境 (<see cref="IHlslEnvironment"/>) は HLSL の型 (<see cref="Symbols.HlslTypeSystem"/>) を返す。
    /// </remarks>
    Symbols.ShaderTypeSystem TypeSystem { get; }

    /// <summary>どの単位にも共通するプリプロセッサの設定を重ねる。</summary>
    /// <param name="options">解析の設定から作った設定。</param>
    /// <param name="semantics">解析の設定。</param>
    /// <returns>重ねた設定。</returns>
    /// <remarks>受け付ける指令、先頭に差し込むコード (ヘッダが無い環境のための代わり) などを与える。</remarks>
    PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics);

    /// <summary>単位の展開に使う設定を作る。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="tokens">単位のテキストを字句解析しただけのトークン。</param>
    /// <param name="options">共通の設定に、単位のマクロ (<see cref="ShaderCompilationUnit.ExtraMacros"/>) を重ねたもの。</param>
    /// <param name="filePath">解析しているファイルのパス。</param>
    /// <returns>この単位の展開に使う設定。</returns>
    /// <remarks>
    /// 単位の中身で決まる設定を与える。
    /// Unity なら <c>#pragma target</c> の <c>SHADER_TARGET</c> と、 <c>CGPROGRAM</c> が自動で取り込むヘッダである。
    /// </remarks>
    PreprocessorOptions PrepareUnit(
        ShaderCompilationUnit unit,
        ImmutableArray<ShaderSyntaxToken> tokens,
        PreprocessorOptions options,
        string filePath);

    /// <summary>展開の前に、単位が宣言する構成の空間を読む。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="tokens">単位のテキストを字句解析しただけのトークン。</param>
    /// <returns>構成の空間。</returns>
    /// <remarks>解析では <see cref="PrepareUnit"/> のあとに呼ぶ。単位の設定で決まる、構成を切り替えるシンボル (Unity の <c>UNITY_COMPILER_DXC</c>) を含めるためである。</remarks>
    VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens);

    /// <summary>展開の結果から、構成の空間を読む。取り込んだヘッダの宣言も含む。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="result">展開の結果。</param>
    /// <returns>構成の空間。</returns>
    VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result);

    /// <summary>単位のエントリポイントを読む。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="result">既定の構成で展開した結果。取り込んだヘッダの指令も含む。</param>
    /// <returns>エントリポイント。解析は、この名前の関数があるかを確認する (CF0301)。 指定が無い (取り込まれる断片など) なら空。</returns>
    /// <remarks>
    /// Unity は <c>#pragma vertex</c> などから、設定でコンパイル単位を与える環境は単位の情報(<see cref="ShaderCompilationUnit.EntryPoints"/>) から読む。
    /// </remarks>
    ImmutableArray<ShaderEntryPoint> ReadEntryPoints(ShaderCompilationUnit unit, PreprocessResult result);

    /// <summary>宣言されていない名前が、構成を切り替えるシンボルのつもりで書かれたものらしいかを判定する。</summary>
    /// <param name="name">条件に書かれた名前。</param>
    /// <returns>シンボルらしければ <see langword="true"/>。宣言し忘れとして報告する (CF0201)。</returns>
    /// <remarks>
    /// Unity は「下線で始まる大文字の名前」(<c>_NORMALMAP</c>) という慣習を持つ。
    /// 慣習の無い環境 (<c>_DEBUG</c> などが普通に条件に出る) は常に <see langword="false"/> を返す。
    /// </remarks>
    bool LooksLikeVariantSymbol(string name);

    /// <summary><c>#include</c> のパスが、ビルドのときにエンジンの C++ が生成するファイルかを判定する。</summary>
    /// <param name="path"><c>#include</c> に書かれたパス。</param>
    /// <returns>生成されるファイルなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// Unreal の <c>/Engine/Generated/…</c> (uniform buffer やマテリアルの宣言) がそうである。
    /// エンジンがシェーダーをコンパイルするときにメモリ上で作るもので、エンジンのフォルダーには無いので解決できない。
    /// </para>
    /// <para>
    /// 解決できないことは変わらないが、誤りとしては報告しない (CF0021)。
    /// 中身を知らないので、「宣言が無い」ことを根拠にする検査は行わない (CF0101 で伝える)。
    /// </para>
    /// </remarks>
    bool IsGeneratedInclude(string path);

    /// <summary>解決できない <c>#include</c> のファイルが宣言しうる関数の名前を返す。</summary>
    /// <param name="path"><c>#include</c> に書かれたパス。</param>
    /// <returns>宣言しうる関数の名前。関数を宣言しないなら空。分からなければ <see langword="null"/> (既定)。</returns>
    /// <remarks>
    /// 生成ヘッダの内容がエンジンの C++ で決まる場合は、宣言する名前を限定できる。
    /// 例えば Unreal の uniform buffer ヘッダは関数を含まない。
    /// この情報により、該当する名前の多重定義を欠く可能性がない場合は呼び出しの検査を続けられる (<see cref="ShaderCompilation.MayLackOverloadsOf(string)"/>)。
    /// </remarks>
    ImmutableArray<string>? GetFunctionsDeclaredIn(string path) => null;

    /// <summary>名前が、エンジンがシェーダーごとに定義するマクロかを判定する。</summary>
    /// <param name="name">識別子。</param>
    /// <returns>エンジンが定義するマクロなら <see langword="true"/>。既定は <see langword="false"/>。</returns>
    /// <remarks>
    /// <para>
    /// Unreal のエンジンは、シェーダーをコンパイルするときに C++ からマクロを定義する
    /// (<c>SetDefine(TEXT("THREADGROUP_SIZE"), 64)</c>、パーミュテーションの次元 <c>SHADER_PERMUTATION_BOOL("DIM_X")</c>)。
    /// 値はシェーダーやパーミュテーションごとに変わるので、名前だけが分かる。
    /// </para>
    /// <para>
    /// こうした名前は、シェーダーの中に定義が無くても「宣言されていない」(CF0310) とは言わない。
    /// </para>
    /// </remarks>
    bool IsDefinedByEngine(string name) => false;

    /// <summary>構成 1 つ分の定義済みマクロを、環境が調整する。</summary>
    /// <param name="unit">対象の単位。</param>
    /// <param name="baseline">既定の構成で展開した結果。取り込んだヘッダの指令も含む。</param>
    /// <param name="enabledSymbols">この構成で有効にしたシンボル。</param>
    /// <param name="macros">シンボルを定義したあとのマクロ。</param>
    /// <returns>この構成の展開に使うマクロ。</returns>
    /// <remarks>
    /// キーワードによって変わる環境のマクロを足す。
    /// Unity の <c>#pragma target 4.5 DOTS_INSTANCING_ON</c> は、 <c>DOTS_INSTANCING_ON</c> を有効にした構成だけをシェーダーモデル 4.5 (<c>SHADER_TARGET</c> 45) でコンパイルする。
    /// </remarks>
    ImmutableDictionary<string, string> PrepareVariant(
        ShaderCompilationUnit unit,
        PreprocessResult baseline,
        ImmutableArray<string> enabledSymbols,
        ImmutableDictionary<string, string> macros) => macros;

    /// <summary>関数が、エンジンのシェーダーコンパイラがシェーダーに足す定義を持つかを判定する。</summary>
    /// <param name="name">関数の名前。</param>
    /// <returns>エンジンが定義を足すなら <see langword="true"/>。既定は <see langword="false"/>。</returns>
    /// <remarks>
    /// Unreal の前処理は、どのシェーダーにも <c>ShaderPrintGetChar</c> などの定義を足す (UE 5.5 の <c>ShaderPreprocessor.cpp</c>)。
    ///  ヘッダは宣言だけを書くので、定義が存在しないこと (CF0311) を誤りにしない。
    /// </remarks>
    bool IsFunctionDefinedByEngine(string name) => false;

    /// <summary>有効でない構成でも、シンボルの名前を <c>int</c> の値として使用できるか。既定は <see langword="false"/>。</summary>
    /// <remarks>
    /// Unity は、有効でないキーワードを <c>static const int _A = 0;</c> として宣言する (2022.3・6.3・6.6 で確認)。
    /// ほかの環境では、有効でない構成の名前は宣言されていない。
    /// </remarks>
    internal bool DeclaresDisabledSymbols => false;

    /// <summary>コードのどこにも定義が存在しない名前が、コンパイラやエンジンからもマクロとして定義されないか。</summary>
    /// <remarks>コマンドラインでマクロを定義できる環境では特定できないため、既定は <see langword="false"/>。</remarks>
    internal bool IsNeverPredefined(string name) => false;
}
