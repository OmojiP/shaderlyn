using System.Runtime.ExceptionServices;

namespace Shaderlyn.Core.Analysis;

// 深い再帰を伴う処理を、大きなスタックを持つスレッドで実行する。
// 構文木を歩く処理は、木の深さだけ再帰する。1 + 1 + 1 ... のように長い式は、左へ伸びる二項式の連なりになる。既定のスタック (1 MB) では 5000 項ほどで足りなくなる。
// スタックが尽きると、捕まえる手立てが無い。.NET の StackOverflowException は try で受け取れず、その場でプロセスが終了する。
// CLI なら解析結果が 1 件も残らず、言語サーバーなら常駐しているプロセスごと落ちる。
// 敵対的な入力に限った話ではない。自動生成したシェーダーの定数式は、この長さに届く。
// 再帰している場所は 1 つではない。構文木を歩く処理、式の型を求める処理、構成ごとの木を突き合わせる処理がそれぞれ再帰する。1 か所ずつ書き換えるより、実行するスタックを広げるほうが確実である。
// 予約するだけなので、実際に使った分しか物理メモリは消費しない。並列に解析していても、スレッドあたりの予約が増えるだけである。
internal static class DeepStack
{
    // 解析 1 件に与えるスタックの大きさ。
    // 既定の 32 倍である。実測では 1 + 1 + ... を 2000 項までしか扱えなかったものが、この大きさでは 6 万項でも通る。
    public const int StackSizeBytes = 32 * 1024 * 1024;

    // 大きなスタックを持つスレッドで実行し、結果を返す。
    // T は戻り値の型。
    // work は実行する処理。
    // work の戻り値。
    // 例外は呼び出し元へそのまま投げ直す。スタックトレースは失われない。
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
