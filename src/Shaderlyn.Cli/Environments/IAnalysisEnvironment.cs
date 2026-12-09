using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;

namespace Shaderlyn.Cli.Environments;

// 1 ファイルを解析単位にした結果。
// Target はアナライザに渡す解析単位。
// IncludePaths は解析中に取り込んだファイルのパス。結果のキャッシュの鍵に使う。
// Compilation はHLSL のセマンティックモデル。意味解析をしなかった場合と、HLSL ではない言語の環境では null。
internal sealed record PreparedFile(
    AnalysisTarget Target,
    ImmutableArray<string> IncludePaths,
    ShaderCompilation? Compilation);

// 解析する環境 (Unity、Unreal、独自エンジン)。
// CLI と言語サーバーは、ファイルをこの口を通して解析単位にする。どの言語として読むか、どう単位に切り出すか、どの定義済みマクロで展開するかは、環境が決める。
// 返すのは言語に依らない解析単位 (AnalysisTarget) である。HLSL ではない言語 (Godot のシェーダー言語) の環境を足すときも、この口のまま入る。
// 今は内部の口である。独自エンジンのホストに公開する形は、そのとき要るものに合わせて決める。
internal interface IAnalysisEnvironment
{
    // 設定ファイルとコマンドラインで指定する名前 (unity など)。
    string Name { get; }

    // 画面に出す名前。
    string DisplayName { get; }

    // フォルダーを指定したときに探す拡張子。
    ImmutableArray<string> DefaultExtensions { get; }

    // 意味解析に渡す HLSL の環境。HLSL ではない言語の環境では null。
    // 言語サーバーが、解析せずに宣言されたシンボルを読むのに使う。
    Semantics.Environments.IShaderEnvironment? ShaderEnvironment { get; }

    // 1 ファイルを解析単位にする。
    // text は解析するファイル。
    // semantics は意味解析の設定。null なら構文だけを見る。
    // timings は段ごとの時間を受け取る先。null なら測らない。
    // 解析単位。
    PreparedFile Prepare(SourceText text, SemanticsOptions? semantics, AnalysisTimings? timings);
}
