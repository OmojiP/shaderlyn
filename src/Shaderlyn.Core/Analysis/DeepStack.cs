using System.Runtime.ExceptionServices;

namespace Shaderlyn.Core.Analysis;

/// <summary>深い再帰を伴う解析を、大きなスタックを確保した専用スレッドで実行する。</summary>
/// <remarks>自動生成シェーダーの長い式を再帰で処理すると、既定のスタックを使い切ってプロセスが終了する場合がある。</remarks>
internal static class DeepStack
{
    /// <summary>解析スレッドが予約するスタックサイズ。</summary>
    /// <remarks>加算式の計測では既定のスタックで約 2,000 項、32 MB で 60,000 項を処理できた。</remarks>
    public const int StackSizeBytes = 32 * 1024 * 1024;

    /// <summary>専用スレッドで処理を実行し、完了を待って結果を返す。</summary>
    /// <remarks>処理の例外は、元のスタックトレースを保持して呼び出し元に再送出する。</remarks>
    public static T Run<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);

        T result = default!;
        ExceptionDispatchInfo? failure = null;

        Thread worker = new(
            () =>
            {
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
            },
            StackSizeBytes)
        {
            IsBackground = true,
        };

        worker.Start();
        worker.Join();

        failure?.Throw();
        return result;
    }
}
