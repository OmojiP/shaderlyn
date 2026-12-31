using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Semantics.Environments;

/// <summary>HLSL を使う環境 (Unity、Unreal、汎用の HLSL、独自エンジン)。</summary>
/// <remarks>
/// 言語に依らない部分 (<see cref="IShaderEnvironment"/>) に、HLSL として読むことを足す。環境を作る人は、この型を実装すれば HLSL の構文解析を書かずに済む。
/// </remarks>
public interface IHlslEnvironment : IShaderEnvironment
{
    /// <inheritdoc/>
    ShaderSyntaxTree IShaderEnvironment.Parse(SourceText text, PreprocessorOptions options, ISyntaxTimingRecorder? timings)
        => HlslSyntaxTree.Parse(text, options, timings);

    /// <inheritdoc/>
    Symbols.ShaderTypeSystem IShaderEnvironment.TypeSystem => Symbols.HlslTypeSystem.Instance;

    /// <summary>環境の DXC が、ワークグラフのノードシェーダー (DXC 1.8 で追加) に対応しているか。対応していない場合は、属性が無視される。</summary>
    bool SupportsNodeShaders => true;

    /// <summary>環境の DXC が、要素が 5 つ以上のベクトル (シェーダーモデル 6.9) に対応しているか。</summary>
    bool SupportsLongVectors => true;

    /// <summary>環境の DXC が、16 バイト以下の構造体と行列を <c>Buffer</c> と <c>RWBuffer</c> の要素に使用できるか。</summary>
    bool SupportsStructuresInTypedBuffers => false;

    /// <summary>環境の DXC が、要素が <c>bool</c> のバッファーとテクスチャを読み書きできるか。</summary>
    bool SupportsBooleanResources => true;

    /// <summary>環境の DXC が、<c>sizeof</c> で列挙型の大きさを取得できるか。</summary>
    bool SupportsSizeOfEnumerations => true;

    /// <summary>環境の DXC が、構造体の外で定義した演算子を使用できるか。</summary>
    bool SupportsNonMemberOperators => false;

    /// <summary>公開されている DXC に存在し、環境の DXC に存在しない名前か。</summary>
    /// <param name="name">関数か定数の名前。名前空間の場合は、その名前 (<c>dx</c> など)。</param>
    /// <returns>存在しないと確認できている場合は <see langword="true"/>。</returns>
    bool LacksBuiltIn(string name) => false;

    /// <summary>DXIL を出力する DXC のバージョン (1.10 → 110)。</summary>
    /// <param name="target">コンパイル先。環境がコンパイル先を区別しない場合は <see langword="null"/>。</param>
    /// <returns>バージョン。DXC で DXIL を出力しない場合は <see langword="null"/>。特定のバージョンだけの誤りを確認していない環境では、最新のバージョン。</returns>
    int? GetDxilCompilerVersion(HlslCompileTarget? target) => 110;

    /// <summary>コンパイル先が使用するシェーダーモデル (5.0 → 50)。</summary>
    /// <param name="program">解析したコード。</param>
    /// <param name="target">コンパイル先。</param>
    /// <returns>シェーダーモデルと、そのモデルになる構成の条件。特定できない場合と、シェーダーモデルの制限を受けないコンパイル先では空。</returns>
    IEnumerable<(int Model, SymbolCondition When)> GetShaderModels(AnalyzedProgram program, HlslCompileTarget target) => [];

    /// <summary>環境が必ずコンパイルするコードで、定義されるマクロがすべて特定できているか。</summary>
    /// <param name="program">解析したコード。</param>
    /// <returns>特定できている場合は、どの構成でも到達する <c>#error</c> を誤りとして報告できる。</returns>
    bool KnowsAllMacros(AnalyzedProgram program) => false;
}
