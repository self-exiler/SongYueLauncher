using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class LaunchServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crl-launch-" + Guid.NewGuid().ToString("N"));
    private readonly AppStateMachine _machine = new();
    private readonly LogService _log;
    private readonly LaunchService _launch;

    public LaunchServiceTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "main.py"), "");
        _log = new LogService(Path.Combine(_root, "logs"));
        _launch = new LaunchService(_log, _machine);
    }

    private static int GetUnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private AppConfig Config()
    {
        var config = new AppConfig
        {
            ComfyUiDir = _root,
            PythonExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            ExtraArgs = "/c ping -n 30 127.0.0.1",
        };
        config.Args.Enable("port", true);
        config.Args.SetValue("port", GetUnusedPort().ToString());
        return config;
    }

    [Fact]
    public async Task PreCancelledStartDoesNotValidateOrSpawn()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _launch.StartAsync(new AppConfig(), TimeSpan.Zero, cancellation.Token));
        Assert.Equal(LaunchState.Idle, _machine.State);
        Assert.Empty(_log.Snapshot());
    }

    [Fact]
    public async Task EnvironmentTaskPreventsStartingEvenWhenLaunchStateIsIdle()
    {
        _machine.ReportEnvBusy(true);
        Assert.False(await _launch.StartAsync(new AppConfig(), TimeSpan.Zero));
        Assert.Equal(LaunchState.BusyEnv, _machine.State);
    }

    [Fact]
    public async Task StopDuringPreparationWaitsForStartToUnwindBeforeReturningIdle()
    {
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _log.LineAppended += line =>
        {
            if (!line.Contains("校验 python.exe")) return;
            preparing.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
        };
        var start = Task.Run(() => _launch.StartAsync(Config(), TimeSpan.Zero));
        Task? stop = null;
        try
        {
            await preparing.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop = _launch.StopAsync();
            Assert.False(stop.IsCompleted);
            Assert.Equal(LaunchState.Stopping, _machine.State);
            Assert.False(await _launch.StartAsync(Config(), TimeSpan.Zero));
        }
        finally
        {
            release.Set();
            if (stop is not null) await stop;
            await _launch.StopAsync();
        }
        Assert.False(await start);
        Assert.Equal(LaunchState.Idle, _machine.State);
        Assert.DoesNotContain(_log.Snapshot(), line => line.StartsWith("[启动器] spawn:"));
    }

    [Fact]
    public async Task CancellationDuringReadinessStopsProcessInsteadOfMarkingItRunning()
    {
        using var cancellation = new CancellationTokenSource();
        _launch.OutputReceived += _ => cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _launch.StartAsync(Config(), TimeSpan.FromSeconds(30), cancellation.Token));
            Assert.Equal(LaunchState.Idle, _machine.State);
        }
        finally { await _launch.StopAsync(); }
    }

    [Fact]
    public async Task ConcurrentStopsShareCleanupAndFinishIdle()
    {
        await _launch.StartAsync(Config(), TimeSpan.Zero);
        await Task.WhenAll(_launch.StopAsync(), _launch.StopAsync());
        Assert.Equal(LaunchState.Idle, _machine.State);
    }

    [Fact]
    public async Task UnrelatedListenerDoesNotSignalReadiness()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var config = Config();
        config.ExtraArgs = $"--port={((IPEndPoint)listener.LocalEndpoint).Port} " + config.ExtraArgs;
        try
        {
            Assert.False(await _launch.StartAsync(config, TimeSpan.FromSeconds(2)));
            Assert.Equal(LaunchState.Running, _machine.State);
        }
        finally { await _launch.StopAsync(); }
    }

    [Fact]
    public async Task ComfyUiSystemStatsResponseSignalsReadiness()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var response = "{\"system\":{},\"devices\":[]}";
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }
            var bytes = System.Text.Encoding.UTF8.GetBytes(response);
            var header = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(header));
            await stream.WriteAsync(bytes);
        });
        var config = Config();
        config.ExtraArgs = $"--port={((IPEndPoint)listener.LocalEndpoint).Port} " + config.ExtraArgs;
        try
        {
            Assert.True(await _launch.StartAsync(config, TimeSpan.FromSeconds(3)));
            Assert.Equal(LaunchState.Running, _machine.State);
        }
        finally
        {
            await _launch.StopAsync();
            listener.Stop();
            try { await server; } catch (SocketException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartUsesOriginalInputsWhenConfigurationChangesDuringStarting(bool extraPortOverride)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var readyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var closedSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closedSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var closedPort = ((IPEndPoint)closedSocket.LocalEndPoint!).Port;
        var config = Config();
        config.PythonExe = TestCommand.ExecutablePath;
        config.Args.Enable("port", true);
        config.Args.SetValue("port", (extraPortOverride ? closedPort : readyPort).ToString());
        config.Args.Enable("fast", true);
        config.Args.SetMulti("fast", ["autotune"]);
        config.Args.Enable("feature-flag", true);
        config.Args.SetLines("feature-flag", ["original=1"]);
        config.Args.Enable("user-directory", true);
        config.Args.SetValue("user-directory", "launch-user");
        config.ExtraArgs = extraPortOverride ? $"--port={readyPort}" : string.Empty;
        config.CustomEnvVars["CRL_TEST_LAUNCH_ENV"] = "original";
        config.CustomEnvVars["CRL_TEST_READY_SIGNAL"] = "1";
        var triton = config.CustomEnvVars["TRITON_CACHE_DIR"] = Path.Combine(_root, "original-triton");
        var tunable = config.CustomEnvVars["PYTORCH_TUNABLEOP_CACHE_DIR"] = Path.Combine(_root, "original-tunable");
        const string mirror = "https://original.example";
        config.EnvUpdate.GithubMirror = mirror;
        config.LogRetainCount = 2;
        config.LogRetainTotalMB = 2;
        var manager = Path.Combine(_root, "launch-user", "__manager");
        Directory.CreateDirectory(manager);
        Directory.CreateDirectory(_log.LogDirectory);
        var previousLog = Path.Combine(_log.LogDirectory, "comfyui_previous.log");
        File.WriteAllText(previousLog, "retain this log");
        var expectedArguments = ArgsBuilder.Build(config.Args, CliArgsCatalog.Instance, config.ExtraArgs);
        var output = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _launch.OutputReceived += line =>
        {
            if (line.StartsWith("test-launch:")) output.TrySetResult(line["test-launch:".Length..]);
        };
        _machine.StateChanged += state =>
        {
            if (state != LaunchState.Starting) return;
            config.ComfyUiDir = Path.Combine(_root, "edited-comfy");
            config.PythonExe = Path.Combine(_root, "edited-python.exe");
            config.Args.SetValue("port", closedPort.ToString());
            config.Args.Enable("user-directory", false);
            config.Args.Multi["fast"][0] = "edited";
            config.Args.Lines["feature-flag"][0] = "edited=1";
            config.ExtraArgs = $"--port={closedPort}";
            config.CustomEnvVars["CRL_TEST_LAUNCH_ENV"] = "edited";
            config.CustomEnvVars["TRITON_CACHE_DIR"] = Path.Combine(_root, "edited-triton");
            config.CustomEnvVars["PYTORCH_TUNABLEOP_CACHE_DIR"] = Path.Combine(_root, "edited-tunable");
            config.EnvUpdate.GithubMirror = "https://edited.example";
            config.LogRetainCount = 0;
            config.LogRetainTotalMB = 0;
        };
        try
        {
            Assert.True(await _launch.StartAsync(config, TimeSpan.FromSeconds(3)));
            Assert.Equal(LaunchState.Running, _machine.State);
            // TCP 就绪端口由本测试提供；就绪不代表子进程的 .NET 运行时已冷启动并写出首行。
            Assert.Equal($"http://127.0.0.1:{readyPort}", _launch.GetBrowserUrl(config));

            string payload;
            try { payload = await output.Task.WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (TimeoutException ex)
            {
                throw new TimeoutException("Test apphost did not report its launch inputs.\n" +
                    string.Join(Environment.NewLine, _log.Snapshot()), ex);
            }
            using var captured = JsonDocument.Parse(payload);
            var launch = captured.RootElement;
            Assert.Equal(_root, launch.GetProperty("WorkingDirectory").GetString());
            Assert.Equal(expectedArguments, launch.GetProperty("Arguments").EnumerateArray().Select(arg => arg.GetString()));
            Assert.Equal("original", launch.GetProperty("CustomEnv").GetString());
            Assert.Equal(MirrorPolicy.GithubEndpoint(mirror), launch.GetProperty("GithubEndpoint").GetString());
            Assert.Equal(triton, launch.GetProperty("TritonCacheDir").GetString());
            Assert.Equal(tunable, launch.GetProperty("TunableCacheDir").GetString());
            Assert.True(Directory.Exists(triton));
            Assert.True(Directory.Exists(tunable));
            Assert.True(File.Exists(previousLog));
            Assert.Contains(mirror + "/" + ComfyManagerChannelService.UpstreamChannelRoot,
                File.ReadAllText(Path.Combine(manager, "channels.list")));
            Assert.Contains(_log.Snapshot(), line => line.StartsWith($"[启动器] spawn: {TestCommand.ExecutablePath} "));
        }
        finally { await _launch.StopAsync(); }
        Assert.Equal($"http://127.0.0.1:{closedPort}", _launch.GetBrowserUrl(config));
    }

    [Fact]
    public async Task StopDuringReadinessCancelsStartWithoutReportingRunning()
    {
        var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launch.OutputReceived += _ => output.TrySetResult();
        var start = _launch.StartAsync(Config(), TimeSpan.FromSeconds(30));
        try
        {
            await output.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await _launch.StopAsync();
            Assert.False(await start);
            Assert.Equal(LaunchState.Idle, _machine.State);
            Assert.DoesNotContain(_log.Snapshot(), line => line.Contains("状态置为运行中"));
        }
        finally { await _launch.StopAsync(); }
    }

    public void Dispose()
    {
        _log.EndSession();
        PathHelpers.TryDeleteDirectory(_root);
    }
}
