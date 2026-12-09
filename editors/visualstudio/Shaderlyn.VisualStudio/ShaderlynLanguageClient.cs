using System.ComponentModel.Composition;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Newtonsoft.Json.Linq;

namespace Shaderlyn.VisualStudio;

// Shaderlyn の言語サーバーを起こし、Visual Studio とつなぐ (Shaderlyn のファイルの種類)。
// ホバーのコードは行内のコードで受け取る (hoverCodeBlocks: false)。Visual Studio はコードブロックに「コードのコピー」の見出しを付け、1 行の宣言でも大きな枠で表示する。
[Export(typeof(ILanguageClient))]
[ContentType(ShaderContentType.Name)]
[RunOnContext(RunningContext.RunOnHost)]
internal sealed class ShaderlynLanguageClient : ShaderlynLanguageClientBase
{
    public override string Name => "Shaderlyn";

    public override object InitializationOptions => new JObject { ["hoverCodeBlocks"] = false };

    protected override string LogName => "lsp";
}

// HLSL Tools のファイルの種類 (HLSL) に、Shaderlyn の指摘とコードアクションだけを出す。
// 補完・ホバーなどは HLSL Tools のものを使う。同じ位置にホバーや補完が 2 つずつ出ないよう、サーバーには languageFeatures: false を渡す。
[Export(typeof(ILanguageClient))]
[ContentType(ShaderContentType.HlslToolsName)]
[RunOnContext(RunningContext.RunOnHost)]
internal sealed class HlslToolsLanguageClient : ShaderlynLanguageClientBase
{
    public override string Name => "Shaderlyn (HLSL Tools)";

    public override object InitializationOptions => new JObject { ["languageFeatures"] = false };

    protected override string LogName => "hlsl-tools";
}

// 言語サーバーを起こす処理の共通部分。
internal abstract class ShaderlynLanguageClientBase : ILanguageClient
{
    // Initializes a new instance of the ShaderlynLanguageClientBase class.
    protected ShaderlynLanguageClientBase()
    {
        // 設定のページで実行ファイルを変えたら、言語サーバーを起動し直す。
        ShaderlynOptions.Changed += (_, _) =>
        {
            ServerProcess.ForgetReportedMissing();
            Task.Run(RestartAsync).FileAndForget("Shaderlyn/Restart");
        };
    }

    public event AsyncEventHandler<EventArgs>? StartAsync;

    public event AsyncEventHandler<EventArgs>? StopAsync;

    public abstract string Name { get; }

    public IEnumerable<string>? ConfigurationSections => null;

    public abstract object InitializationOptions { get; }

    public IEnumerable<string>? FilesToWatch => null;

    public bool ShowNotificationOnInitializeFailed => true;

    // やり取りの記録のファイル名に付ける名前。
    protected abstract string LogName { get; }

    public async Task<Connection?> ActivateAsync(CancellationToken token)
    {
        string? configuredPath = await ShaderlynOptions.GetServerPathAsync().ConfigureAwait(false);

        if (await ServerProcess.StartAsync(configuredPath).ConfigureAwait(false) is not { } process)
        {
            return null;
        }

        (Stream fromServer, Stream toServer) = ServerProcess.Streams(process, LogName);
        return new Connection(fromServer, toServer);
    }

    // 言語サーバーを止めて、起動し直す。
    private async Task RestartAsync()
    {
        if (StopAsync is { } stop)
        {
            await stop.InvokeAsync(this, EventArgs.Empty).ConfigureAwait(false);
        }

        if (StartAsync is { } start)
        {
            await start.InvokeAsync(this, EventArgs.Empty).ConfigureAwait(false);
        }
    }

    public async Task OnLoadedAsync()
    {
        if (StartAsync is { } start)
        {
            await start.InvokeAsync(this, EventArgs.Empty).ConfigureAwait(false);
        }
    }

    public Task OnServerInitializedAsync() => Task.CompletedTask;

    public Task<InitializationFailureContext?> OnServerInitializeFailedAsync(ILanguageClientInitializationInfo initializationState)
        => Task.FromResult<InitializationFailureContext?>(new InitializationFailureContext
        {
            FailureMessage = initializationState.StatusMessage,
        });
}
