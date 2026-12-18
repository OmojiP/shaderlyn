using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Semantics;

/// <summary><c>.shader</c> に埋め込まれたコードブロック 1 つ分の解析結果。</summary>
/// <remarks>
/// 1 つの <c>HLSLPROGRAM</c> と、そこへ差し込まれる共通コード片(<c>HLSLINCLUDE</c>) をあわせた 1 回分の解析に対応する。
/// Pass ごとに別の解析単位になるのは、Pass ごとに <c>#pragma</c> や 有効なシンボルが異なり、同じ共通コードでも違う結果になりうるためである。
/// </remarks>
public sealed class AnalyzedProgram
{
    internal AnalyzedProgram(
        Environments.ShaderCompilationUnit unit,
        ShaderSyntaxTree tree,
        DeclarationSet declarations,
        VariantSpace variants)
    {
        Unit = unit;
        CodeSpan = unit.CodeSpan;
        KernelName = unit.Name;
        Text = unit.Text;
        Tree = tree;
        Variants = variants;
        Uniforms = declarations.Uniforms;
        ConstantBuffers = declarations.ConstantBuffers;
        Structs = declarations.Structs;
        FunctionNames = declarations.FunctionNames;
        FunctionSignatures = declarations.FunctionSignatures;
    }

    /// <summary>この木を解析したコンパイル単位。</summary>
    public Environments.ShaderCompilationUnit Unit { get; }

    /// <summary>この木から読んだ構成の空間。取り込んだヘッダの宣言も含む。</summary>
    /// <remarks>
    /// 環境が展開の結果から読んだもの (<see cref="Environments.IShaderEnvironment.ReadVariants"/>)。
    ///  Unity なら、この木に現れた <c>#pragma multi_compile</c> などの宣言である。
    /// </remarks>
    public VariantSpace Variants { get; }

    /// <summary>この単位のエントリポイント。既定の構成の木で読む。バリアントの木では空。</summary>
    /// <remarks>環境が読んだもの (<see cref="Environments.IShaderEnvironment.ReadEntryPoints"/>)。</remarks>
    public ImmutableArray<Environments.ShaderEntryPoint> EntryPoints { get; init; } = [];

    /// <summary>そのステージのエントリポイントをコンパイルする構成の条件を返す。</summary>
    /// <param name="stage">ステージ。</param>
    /// <returns>ステージのシンボル (<see cref="VariantDeclaration.IsStage"/>) を宣言していればその条件。していなければ「常に」。</returns>
    /// <remarks>Unity はステージごとにコンパイルし、そのステージの <c>SHADER_STAGE_*</c> だけを定義する。エントリポイントから届くコードは、この構成に存在するものだけがコンパイルされる。</remarks>
    internal SymbolCondition GetStageCondition(Environments.HlslShaderStage stage)
    {
        string? name = stage switch
        {
            Environments.HlslShaderStage.Vertex => "SHADER_STAGE_VERTEX",
            Environments.HlslShaderStage.Pixel => "SHADER_STAGE_FRAGMENT",
            Environments.HlslShaderStage.Geometry => "SHADER_STAGE_GEOMETRY",
            Environments.HlslShaderStage.Hull => "SHADER_STAGE_HULL",
            Environments.HlslShaderStage.Domain => "SHADER_STAGE_DOMAIN",
            Environments.HlslShaderStage.Library => "SHADER_STAGE_RAY_TRACING",
            _ => null,
        };

        return name is not null && Variants.IsStageSymbol(name) ? SymbolCondition.Symbol(name) : SymbolCondition.Always;
    }

    /// <summary>このブロックが占めるファイル上の範囲。</summary>
    /// <remarks>同じファイルの中でブロックを見分けるための識別子でもある。範囲はどの経路でも必ず決まる。</remarks>
    public TextSpan CodeSpan { get; }

    /// <summary>
    /// 同じ範囲から作られた単位を見分ける名前 (<see cref="Environments.ShaderCompilationUnit.Name"/>)。
    ///  Unity ではコンピュートシェーダーのカーネル名。無ければ <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// Unity はカーネルごとに別々にコンパイルする。<c>#pragma kernel</c> が並べたマクロはそのカーネルのときだけ定義されるので、カーネルごとに 1 つのブロックになる。
    /// 同じファイルの中では、この名前がブロックを見分ける手がかりになる。
    /// </remarks>
    public string? KernelName { get; }

    /// <summary>別々に組み立てられるコードを見分ける鍵。既定の構成とそのバリアントは同じ鍵を持つ。</summary>
    /// <remarks>
    /// <para>
    /// 位置 (<see cref="CodeSpan"/>) だけでは見分けられない。
    /// コンピュートシェーダーはカーネルごとに別々に組み立てられ、どのカーネルも同じ位置から始まる。
    /// 別の Pass や別のカーネルにある同じ名前の宣言は別物であり、まとめて扱うと取り違える。
    /// </para>
    /// <para>
    /// 宣言を集めて突き合わせるルールは、この鍵ごとに分けて集めること。
    /// </para>
    /// </remarks>
    public (int Start, string? Kernel) BlockKey => (CodeSpan.Start, KernelName);

    /// <summary>この解析結果が、どのシンボルを有効にした構成のものか。既定の構成では空。</summary>
    /// <remarks>
    /// <para>
    /// シンボルは C# からも切り替えられるため、
    /// 有効になっていない分岐のコードも「いつか通る」コードである。
    /// どの構成で見つけた指摘かを示せないと、
    /// 利用者は自分のコードのどこを見ればよいか分からない。
    /// </para>
    /// <para>
    /// 2 つ以上になることがある。
    /// <c>#if defined(_A) &amp;&amp; defined(_B)</c> の中は、
    /// どちらか一方だけを有効にした構成では現れない。
    /// 条件に書かれた論理積は、そのまま 1 つの構成として展開する。
    /// </para>
    /// </remarks>
    public ImmutableArray<string> EnabledSymbols { get; init; } = [];

    /// <summary>このバリアントの木で、値を固定して読んだシンボルの条件。既定の構成の木なら「常に」。</summary>
    /// <remarks><see cref="AnalyzedCondition"/> に掛け合わせ、別の値の構成に宣言や使用があると見なすのを防ぐ。</remarks>
    public SymbolCondition FixedCondition { get; init; } = SymbolCondition.Always;

    /// <summary>この木を解析した構成が表す条件。既定の構成なら「常に」。</summary>
    /// <remarks>
    /// <para>
    /// バリアントの木の中の「条件が付いていない」は、「どの構成でも」ではない。
    /// そのシンボルを有効にした構成の中での話である。
    /// <c>#pragma multi_compile_fragment _ _A _B</c> の <c>_A</c> を有効にした木では、
    /// <c>_B</c> は決して有効にならないので <c>#ifndef _B</c> の領域は条件無しで現れる。
    /// </para>
    /// <para>
    /// これを掛け合わせずに宣言側の条件と突き合わせると、
    /// 「<c>_B</c> のとき存在しない」という、その木では起こらない構成の話を報告することになる。
    /// </para>
    /// </remarks>
    public SymbolCondition AnalyzedCondition
    {
        get
        {
            SymbolCondition condition = FixedCondition;

            foreach (string symbol in EnabledSymbols)
            {
                condition = condition.And(SymbolCondition.Symbol(symbol));
            }

            return condition;
        }
    }

    /// <summary>解析に使ったソーステキスト。</summary>
    /// <remarks>元の <c>.shader</c> と同じ長さ・同じ行構成を持ち、解析対象の範囲以外が空白で覆われている。このテキスト上の位置は、そのまま元のファイル上の位置として使える。</remarks>
    public SourceText Text { get; }

    /// <summary>HLSL としての解析結果。</summary>
    public ShaderSyntaxTree Tree { get; }

    /// <summary>このブロックから見える uniform。include されたファイルの分も含む。</summary>
    public ImmutableArray<UniformSymbol> Uniforms { get; }

    /// <summary>このブロックから見える定数バッファ。</summary>
    public ImmutableArray<ConstantBufferSymbol> ConstantBuffers { get; }

    /// <summary>このブロックから見える構造体。include されたファイルの分も含む。</summary>
    public ImmutableArray<StructDeclarationSyntax> Structs { get; }

    /// <summary>このブロックから見える関数の名前。</summary>
    /// <remarks>プロトタイプ宣言だけのものも含む。定義がどこにあるかはリンクの問題であり、名前の存在とは別の話である。</remarks>
    public ImmutableHashSet<string> FunctionNames { get; }

    /// <summary>このブロックから見える関数の、宣言されている形。</summary>
    /// <remarks>同じ名前に複数の形があるのはオーバーロードである。どれが選ばれるかは実引数の型で決まるが、個数で絞った結果がすべて同じ型を返すなら、解決しなくても戻り値の型は分かる。</remarks>
    public ImmutableDictionary<string, ImmutableArray<FunctionSignature>> FunctionSignatures { get; }

    /// <summary>プリプロセスと構文解析で検出した問題。</summary>
    public ImmutableArray<Diagnostic> Diagnostics => Tree.Diagnostics;

    /// <summary>解決できなかった include のパス。</summary>
    public ImmutableArray<string> UnresolvedIncludes => Tree.PreprocessResult.UnresolvedIncludes;

    /// <summary>診断の位置に使う、ブロックの先頭を指す位置。</summary>
    /// <remarks>
    /// <para>
    /// ブロック全体に対する指摘 (「この Pass に〜が足りない」など) の位置に使う。
    /// 開始シンボルを指すので、どのブロックの話かが読み手に伝わる。
    /// </para>
    /// <para>
    /// 位置は環境が単位に持たせる (<see cref="Environments.ShaderCompilationUnit.MarkerSpan"/>)。
    /// 無ければ単位の先頭の 1 文字を指す。HLSL 単体ファイルではファイルの先頭になる。
    /// </para>
    /// </remarks>
    public Location GetBlockLocation()
        => Location.Create(Text, Unit.MarkerSpan ?? new TextSpan(CodeSpan.Start, 1));
}
