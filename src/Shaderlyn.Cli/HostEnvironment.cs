using System.Collections.Immutable;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Cli;

/// <summary>自作 CLI や言語サーバーが登録する独自エンジンの解析環境。</summary>
/// <remarks>
/// <see cref="IHlslEnvironment"/> がエントリポイント・構成・定義済みマクロ・生成ヘッダを提供する。
/// 設定の <c>units:</c> と <c>symbols:</c> もコンパイル単位に反映し、該当する単位がなければファイル全体を一単位とする。
/// Native AOT では環境をホスト生成時に渡す。
/// </remarks>
/// <param name="Name">設定ファイルとコマンドラインで指定する名前。組み込みの環境名は使用できない。</param>
/// <param name="DisplayName">画面に出す名前。</param>
/// <param name="DefaultExtensions">フォルダーを指定したときに探す拡張子 (<c>.fx</c> など、<c>.</c> から書く)。</param>
/// <param name="CreateEnvironment">意味解析に渡す環境を作る。解析を始めるときに 1 回呼ぶ。</param>
public sealed record HostEnvironment(
    string Name,
    string DisplayName,
    ImmutableArray<string> DefaultExtensions,
    Func<IShaderEnvironment> CreateEnvironment)
{
    /// <summary> HLSL ではない言語の環境が、ファイルを解析単位にする口。設定されていれば <see cref="CreateEnvironment"/> は使わない。</summary>
    /// <remarks>
    /// <para>
    /// Godot のシェーダー言語のように、HLSL の字句解析・型を使えない言語を足すための口である。
    /// 解析単位 (<see cref="Core.Analysis.AnalysisTarget"/>) を返せば、CLI の実行・抑制コメント・ベースライン・出力・キャッシュはそのまま働く。
    /// </para>
    /// <para>
    /// 今は内部の口である (テストが作り物の言語で通り道を確かめている)。公開の形は、その言語を入れるときに決める。
    /// </para>
    /// </remarks>
    internal Func<Environments.IAnalysisEnvironment>? CreateAnalysisEnvironment { get; init; }
}
