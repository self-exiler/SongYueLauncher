using QqComfyBot;
using QqComfyBot.Comfy;
using QqComfyBot.Config;
using QqComfyBot.Pipeline;
using QqComfyBot.Qq;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>和 ComfyUI 可同时运行，但机器人启停、重启不会重入。</summary>
public sealed class QqBotService(string root)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private BotHost? _host;
    private CancellationTokenSource? _starting;
    private DateTimeOffset _lastStart;

    public QqBotWorkspace Workspace { get; } = new(root);
    public BotState State => _host?.State ?? BotState.Stopped;
    public string StatusText => _host?.StatusText ?? (_starting is null ? "未启动" : "正在启动…");
    public bool IsActive => _starting is not null || State is BotState.Starting or BotState.Running or BotState.Stopping;
    public int WaitingCount => _host?.WaitingCount ?? 0;
    public int EnabledCommandCount => _host?.EnabledCommandCount ?? 0;

    public async Task StartAsync(BotSettings settings, bool restart, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        using var start = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            if (!restart && IsActive) return;
            _starting = start;
            ValidateCredentials(settings);
            var registry = Workspace.Load();
            if (!registry.Enabled.Any()) throw new InvalidOperationException("请先启用至少一个 QQ 出图工作流。");

            await StopCoreAsync().ConfigureAwait(false);
            // QQ 网关查询有频率限制，连点重启也至少间隔 8 秒。
            var wait = _lastStart.AddSeconds(8) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, start.Token).ConfigureAwait(false);
            start.Token.ThrowIfCancellationRequested();

            var host = new BotHost(Workspace.DirectoryPath, settings, registry);
            _host = host;
            _lastStart = DateTimeOffset.UtcNow;
            await host.StartAsync().ConfigureAwait(false);
            if (host.State == BotState.Failed) throw new InvalidOperationException(host.LastError ?? "启动机器人失败。");
        }
        finally { _starting = null; _gate.Release(); }
    }

    public async Task StopAsync()
    {
        try { if (_starting is { } start) await start.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (_host is not { } host) return;
        await host.DisposeAsync().ConfigureAwait(false);
        _host = null;
    }

    public async Task SimulateAsync(BotSettings settings, string message, CancellationToken ct)
    {
        var registry = Workspace.Load();
        var command = CommandParser.Parse(message, registry, settings.Pipeline.CommandPrefix);
        if (command.Ignored) throw new InvalidOperationException("试跑指令没有匹配已设置的前缀。");
        if (command.Error is { } error) throw new InvalidOperationException(error);
        Log.Configure(Workspace.DirectoryPath);
        using var http = BotHost.CreateComfyHttpClient();
        var pipeline = new BotPipeline(settings, registry, new JobQueue(), new ComfyClient(http, settings.Comfy, Workspace.DirectoryPath),
            new LocalReplyChannel());
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var worker = pipeline.WorkerLoopAsync(run.Token);
        try { await pipeline.SimulateAsync(message, ct).ConfigureAwait(false); }
        finally
        {
            await run.CancelAsync().ConfigureAwait(false);
            await worker.ConfigureAwait(false);
        }
    }

    private static void ValidateCredentials(BotSettings settings)
    {
        if (settings.Qq.AppId.Length == 0 || settings.Qq.AppId.Any(c => !char.IsAsciiDigit(c)) ||
            string.IsNullOrWhiteSpace(settings.Qq.AppSecret))
            throw new InvalidOperationException("请填写数字 AppID 和 AppSecret。");
    }

    private sealed class LocalReplyChannel : IReplyChannel
    {
        public Task SendTextAsync(MessageTarget target, string text, CancellationToken ct)
        {
            Log.Info("local", text);
            return Task.CompletedTask;
        }

        public Task SendImageAsync(MessageTarget target, ComfyImage image, CancellationToken ct)
        {
            Log.Info("local", $"试跑图片：{image.FileName}（{image.Bytes / 1024} KB）");
            return Task.CompletedTask;
        }
    }
}
