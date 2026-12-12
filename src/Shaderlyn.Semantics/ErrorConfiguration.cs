using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Semantics;

/// <summary>前処理で <c>#error</c> に到達した構成。</summary>
/// <param name="BlockKey">展開元のコードブロック (<see cref="AnalyzedProgram.BlockKey"/>)。</param>
/// <param name="EnabledSymbols">有効なシンボル。既定の構成では空。</param>
/// <param name="ErrorDirectives">到達した <c>#error</c> の位置。既定以外の構成では、既定の構成も到達する位置を除く。</param>
/// <param name="IsBaseline">既定の構成か。</param>
/// <param name="BranchCondition">両分岐を並べた場合の <c>#error</c> の条件。その条件の構成だけを除外する。</param>
/// <remarks>
/// 宣言の検査はコンパイルできない構成を除外する (<see cref="ShaderCompilation.IsPossibleIn"/>)。<c>#error</c> への到達は別途報告する (CF0104 / UN0103)。
/// 既定の構文木全体は、解析時と実際のマクロ定義の差で検査がすべて止まるのを防ぐため、除外しない。
/// </remarks>
public sealed record ErrorConfiguration(
    (int Start, string? Kernel) BlockKey,
    ImmutableArray<string> EnabledSymbols,
    ImmutableArray<Location> ErrorDirectives,
    bool IsBaseline,
    SymbolCondition? BranchCondition = null);
