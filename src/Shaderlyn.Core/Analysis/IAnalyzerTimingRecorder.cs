namespace Shaderlyn.Core.Analysis;

// アナライザ 1 つ分の実行時間を受け取る先。
// どのルールが重いかは、測らなければ分からない。「展開が重いはずだ」と見込んで直しにかかると、外れたときに丸ごと無駄になる。
// 受け取る側は複数のスレッドから同時に呼ばれる。
internal interface IAnalyzerTimingRecorder
{
    // 実行時間を記録する。
    // analyzer はアナライザの名前。
    // elapsedTicks はかかった時間 (Stopwatch の刻み)。
    void Record(string analyzer, long elapsedTicks);
}
