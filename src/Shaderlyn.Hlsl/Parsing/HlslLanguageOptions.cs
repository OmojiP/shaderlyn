using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Hlsl.Parsing;

/// <summary>
/// HLSL の言語の設定 (<see cref="PreprocessorOptions.Language"/>)。コンパイラと HLSL のバージョン、コンパイル先を持つ。
/// </summary>
/// <remarks>
/// 展開そのものには関わらない。構文解析 (<see cref="HlslSyntaxTree.Parse"/>) とルールが読む。
/// 展開と構文解析の設定を 1 つにまとめて渡しているので、プリプロセッサの設定に入れて渡す。
/// </remarks>
public sealed record HlslLanguageOptions : ShaderLanguageOptions
{
    /// <summary>既定の設定。FXC (Unity の既定のコンパイラ) で読む。</summary>
    public static HlslLanguageOptions Default { get; } = new();

    /// <summary>
    /// このコードをコンパイルするコンパイラと HLSL のバージョン。既定は FXC (Unity の既定のコンパイラ)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>1 つのコードが複数のコンパイラや HLSL のバージョンでコンパイルされることがある。</b>
    /// パーサーは、どれかのコンパイラと HLSL のバージョンが受け付ける構文を読む (<see cref="HlslLanguageFeatures.Any"/>)。
    /// どのコンパイラと HLSL のバージョンも受け付けない構文を HL0003 として報告する。
    /// </para>
    /// </remarks>
    public ImmutableArray<HlslDialect> Dialects { get; init; } = [HlslDialect.Fxc];

    /// <summary>
    /// DXC の言語のバージョン。設定すると、その HLSL のバージョンの DXC 1 つにする (<see cref="Dialects"/> の略記)。
    /// </summary>
    /// <remarks>
    /// 読むと、並べたもののうち最も新しい DXC の HLSL のバージョンを返す。DXC が無ければ <see cref="HlslLanguageVersion.Hlsl2018"/>。
    /// </remarks>
    public HlslLanguageVersion LanguageVersion
    {
        get => Dialects.Where(d => d.Compiler == HlslCompiler.Dxc).Select(d => d.LanguageVersion).Max() ?? HlslLanguageVersion.Hlsl2018;
        init => Dialects = [HlslDialect.Dxc(value)];
    }

    /// <summary>並べたコンパイラと HLSL のバージョンの<b>どれかで</b>使える構文と型。パーサーはこれで読む。</summary>
    public HlslLanguageFeatures Features => HlslLanguageFeatures.Any(Dialects);

    /// <summary>
    /// コンパイル先 (API と、コンパイラと HLSL のバージョンの組)。環境が分かるときだけ並べる。空なら分からない。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 設定すると、コンパイラと HLSL のバージョン (<see cref="Dialects"/>) をコンパイル先のものにする。
    /// 使える API のコンパイル先があれば、そのコンパイラと HLSL のバージョンだけにする。使えない API でのエラーは利用者に見えない。
    /// </para>
    /// <para>
    /// Unity の環境が、パスごとの <c>#pragma use_dxc</c> などから決める。
    /// </para>
    /// </remarks>
    public ImmutableArray<HlslCompileTarget> CompileTargets
    {
        get;
        init
        {
            field = value.IsDefault ? [] : value;

            if (field.IsEmpty)
            {
                return;
            }

            IEnumerable<HlslCompileTarget> usable = field.Any(t => t.IsUsable) ? field.Where(t => t.IsUsable) : field;
            Dialects = [.. usable.Select(t => t.Dialect).Distinct()];
        }
    } = [];

    /// <summary>
    /// 使えない構文を報告するとき (HL0003) に、どこで使えないかを伝える名前 (<c>Unity のシェーダー</c>)。
    /// </summary>
    /// <remarks>
    /// <see langword="null"/> ならコンパイラと HLSL のバージョンで言う (<c>FXC</c> / <c>HLSL 2018</c>)。
    /// 環境が与える。Unity の環境は、Unity のコンパイルでエラーになることを伝える。
    /// </remarks>
    public string? DialectName { get; init; }

    /// <summary>HL0003 の文に入れる、どこで使えないかを伝える名前。<see cref="DialectName"/> が無ければコンパイラと HLSL のバージョンで言う。</summary>
    /// <returns>名前。</returns>
    public override string DescribeUnavailable() => DialectName ?? HlslLanguageFeatures.Describe(Dialects);

    /// <inheritdoc/>
    public override bool IsCompleteUnits(ImmutableArray<ShaderSyntaxToken> tokens) => HlslParser.IsCompleteUnits(tokens, Features);

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// コンパイラが FXC だけの場合に、FXC の規則で実引数を区切る。DXC は C の規則 (展開する前に区切る) で、
    /// 同じコードでも結果が逆になる (<c>#define C , y</c> の <c>TWO(x C)</c> は FXC では 2 個、DXC では 1 個)。
    /// FXC と DXC の両方でコンパイルされる場合は、今までどおり C の規則で区切る。
    /// </para>
    /// <para>
    /// Unity の EntityLighting.hlsl の <c>SAMPLE_TEXTURE2D_LIGHTMAP(tex, smp, coord LIGHTMAP_SLICE_ARG_USE)</c> は、
    /// DOTS インスタンシングの構成で <c>LIGHTMAP_SLICE_ARG_USE</c> が <c>, slice</c> になり、4 個の仮引数の <c>SAMPLE_TEXTURE2D_ARRAY</c> を呼ぶ。
    /// C の規則で区切ると実引数が 3 個になり、FXC が通すコードを CF0002 と報告していた。
    /// </para>
    /// </remarks>
    public override bool ExpandsMacroArgumentsBeforeSplitting
        => !Dialects.IsDefaultOrEmpty && Dialects.All(d => d.Compiler == HlslCompiler.Fxc);
}

/// <summary>
/// プリプロセッサの設定と構文木から、HLSL の言語の設定を読み書きする。
/// </summary>
public static class HlslLanguageExtensions
{
    /// <summary>HLSL の言語の設定を返す。設定が無ければ既定 (<see cref="HlslLanguageOptions.Default"/>)。</summary>
    /// <param name="options">プリプロセッサの設定。</param>
    /// <returns>HLSL の言語の設定。</returns>
    public static HlslLanguageOptions Hlsl(this PreprocessorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Language as HlslLanguageOptions ?? HlslLanguageOptions.Default;
    }

    /// <summary>HLSL の言語の設定を変えた設定を返す。</summary>
    /// <param name="options">プリプロセッサの設定。</param>
    /// <param name="change">今の HLSL の言語の設定から、新しい設定を作る。</param>
    /// <returns>変えた設定。</returns>
    public static PreprocessorOptions WithHlsl(this PreprocessorOptions options, Func<HlslLanguageOptions, HlslLanguageOptions> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return options with { Language = change(options.Hlsl()) };
    }

    /// <summary>
    /// 木を読んだ HLSL の言語の設定 (コンパイラと HLSL のバージョン・コンパイル先・使える構文) を返す。
    /// </summary>
    /// <param name="tree">構文木。</param>
    /// <returns>HLSL の言語の設定。HLSL の木でなければ既定 (<see cref="HlslLanguageOptions.Default"/>)。</returns>
    public static HlslLanguageOptions Hlsl(this ShaderSyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return tree.Language as HlslLanguageOptions ?? HlslLanguageOptions.Default;
    }
}
