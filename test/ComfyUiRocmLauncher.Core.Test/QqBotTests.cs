using System.Net;
using System.Text.Json.Nodes;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;
using QqComfyBot.Comfy;
using QqComfyBot.Config;
using QqComfyBot.Pipeline;
using QqComfyBot.Qq;

namespace ComfyUiRocmLauncher.Core.Test;

public sealed class QqBotTests : IDisposable
{
    private const string Template = """
        {
          "1":{"class_type":"CLIPTextEncode","inputs":{"text":"original"},"_meta":{"title":"Positive"}},
          "2":{"class_type":"KSampler","inputs":{"seed":0}},
          "3":{"class_type":"EmptyLatentImage","inputs":{"batch_size":4}}
        }
        """;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "songyue-bot-" + Guid.NewGuid().ToString("N"));

    private QqBotWorkspace Workspace => new(_root);

    private static WorkflowDefinition Definition(string command = "draw", bool enabled = true) => new()
    {
        Command = command, DisplayName = "Draw", Enabled = enabled, TemplateJson = Template,
        Patches = QqBotWorkspace.DetectPatches(Template),
    };

    [Theory]
    [InlineData("", "http://127.0.0.1:8188")]
    [InlineData("https://explicit.example:8443/", "https://explicit.example:8443")]
    public void ExplicitAddressTakesPriorityOverTheCurrentSession(string address, string expected)
    {
        var options = new QqBotPreferences { ComfyBaseUrl = address };
        var runtime = QqBotWorkspace.RuntimeSettings(options, "", "http://127.0.0.1:8188");
        Assert.Equal(expected, runtime.Comfy.BaseUrl);
    }

    [Fact]
    public void ImportAndRemoveUsePrivateCopiesAndKeepOriginalFiles()
    {
        Assert.Empty(Workspace.Load().All);
        Workspace.SaveWorkflow(null, Definition(), copyTemplate: true);
        Assert.Throws<InvalidOperationException>(() => Workspace.SaveWorkflow(null, Definition("DRAW"), copyTemplate: true));
        var workflow = Assert.Single(Workspace.Load().All);
        Assert.StartsWith(Path.Combine(_root, "workflows"), workflow.TemplatePath);
        Assert.Equal(Template, File.ReadAllText(workflow.TemplatePath));
        Workspace.RemoveWorkflow("draw");
        Assert.Empty(Workspace.Load().All);
        Assert.True(File.Exists(workflow.TemplatePath));
    }

    [Fact]
    public void ParserHonorsPrefixMentionsAndEnabledWorkflows()
    {
        Workspace.SaveWorkflow(null, Definition(), true);
        Workspace.SaveWorkflow(null, Definition("disabled", false), true);
        var registry = Workspace.Load();
        Assert.True(CommandParser.Parse("draw unrelated", registry, "/").Ignored);
        Assert.True(CommandParser.Parse("/help", registry, "/").IsHelp);
        Assert.Null(CommandParser.Parse("/disabled a cat", registry, "/").Workflow);
        Assert.DoesNotContain("disabled", CommandParser.BuildHelpText(registry, "/"));
        var parsed = CommandParser.Parse("<@!abc123> /draw 一只猫", registry, "/");
        Assert.Equal("draw", parsed.Workflow?.Command);
        var json = JsonNode.Parse(registry.BuildPrompt(parsed.Workflow!, new WorkflowInputs { Prompt = parsed.Prompt, Seed = 123 }))!;
        Assert.Equal("一只猫", json["1"]!["inputs"]!["text"]!.GetValue<string>());
        Assert.Equal(123, json["2"]!["inputs"]!["seed"]!.GetValue<long>());
        Assert.Equal(1, json["3"]!["inputs"]!["batch_size"]!.GetValue<int>());
    }

    [Fact]
    public async Task LocalPipelineAcknowledgesBeforeSubmittingAndKeepsImageInsideWorkspace()
    {
        Workspace.SaveWorkflow(null, Definition(), true);
        var channel = new ReplyRecorder();
        using var http = new HttpClient(new Stub(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/prompt":
                    Assert.Equal(["ack"], channel.Events);
                    var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                    Assert.Equal("test cat", body["prompt"]!["1"]!["inputs"]!["text"]!.GetValue<string>());
                    return Json("""{"prompt_id":"job-1"}""");
                case "/history/job-1":
                    return Json("""{"job-1":{"outputs":{"7":{"images":[{"filename":"../elsewhere.png"}]}}}}""");
                case "/view":
                    Assert.Contains("filename=..%2Felsewhere.png", request.RequestUri.Query);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
                default: throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }
        }));
        var settings = new BotSettings { Comfy = new ComfySettings { PollIntervalMs = 1 }, Pipeline = new PipelineSettings { MaxWaiting = 0 } };
        var pipeline = new BotPipeline(settings, Workspace.Load(), new JobQueue(settings.Pipeline), new ComfyClient(http, settings.Comfy, _root), channel);
        using var run = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var worker = pipeline.WorkerLoopAsync(run.Token);
        try
        {
            await pipeline.SimulateAsync("/draw test cat", run.Token);
            Assert.Equal(["ack", "image"], channel.Events);
            var image = Assert.Single(Directory.GetFiles(Workspace.OutputDirectory));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(image));
            Assert.Equal(Workspace.OutputDirectory, Path.GetDirectoryName(image));
        }
        finally { await run.CancelAsync(); await worker; }
    }

    private static RenderJob Job(string command, int seconds, int age = 0, ChatKind kind = ChatKind.Group,
        DateTimeOffset? now = null) => new()
    {
        Kind = kind, ConversationOpenId = "room", MessageId = Guid.NewGuid().ToString("N"),
        ReceivedAt = (now ?? DateTimeOffset.UtcNow).AddSeconds(-age),
        Workflow = new WorkflowDefinition { Command = command, EstimatedSeconds = seconds },
        Prompt = "test", Seed = 1,
    };

    [Fact]
    public async Task MessageAgeReducesTheReplyBudgetBeforeAnyGpuWork()
    {
        Workspace.SaveWorkflow(null, Definition(), true);
        var settings = new BotSettings();
        var channel = new ReplyRecorder();
        var queue = new JobQueue(settings.Pipeline);
        using var http = new HttpClient(new Stub((_, _) => throw new InvalidOperationException("unexpected request")));
        var pipeline = new BotPipeline(settings, Workspace.Load(), queue, new ComfyClient(http, settings.Comfy, _root), channel);
        var received = DateTimeOffset.UtcNow.AddSeconds(-250);
        var message = new ChatMessage("id", ChatKind.Group, "room", "user", "/draw cat", received);
        await pipeline.HandleMessageAsync(message, CancellationToken.None);
        Assert.Contains("剩余回复时间不足", Assert.Single(channel.Events));
        Assert.Equal(0, queue.WaitingCount);

        await pipeline.HandleMessageAsync(message with { Kind = ChatKind.C2C }, CancellationToken.None);
        Assert.Equal("ack", channel.Events.Last());
        Assert.Equal(1, queue.WaitingCount);
    }

    [Fact]
    public async Task QueueEstimatesUseEachWorkflowAndTheActualSwitchOrder()
    {
        var clock = new ManualTimeProvider();
        var queue = new JobQueue(new PipelineSettings { MaxWaiting = 2, WorkflowSwitchSeconds = 25 }, clock);
        var first = Job("a", 60, now: clock.GetUtcNow());
        var different = Job("b", 90, now: clock.GetUtcNow());
        var preferred = Job("a", 30, now: clock.GetUtcNow());
        Assert.Equal(60, queue.Enqueue(first).EstimatedSeconds);
        var next = queue.Enqueue(different);
        Assert.Equal(2, next.Position);
        Assert.Equal(175, next.EstimatedSeconds);
        var priority = queue.Enqueue(preferred);
        Assert.Equal(3, priority.Position);
        Assert.Equal(230, priority.EstimatedSeconds);
        Assert.NotNull(queue.Enqueue(Job("a", 1, now: clock.GetUtcNow())).Rejection);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        foreach (var expected in new[] { first, different, preferred })
        {
            var dequeued = await queue.DequeueAsync(timeout.Token);
            Assert.Same(expected, dequeued);
            queue.StartRunning(dequeued);
            queue.Complete();
        }
        Assert.Equal(0, queue.WaitingCount);
    }

    [Fact]
    public async Task FasterNewJobsCannotConsumeAnEarlierMessagesRemainingWindow()
    {
        var clock = new ManualTimeProvider();
        var queue = new JobQueue(new PipelineSettings(), clock);
        Assert.Null(queue.Enqueue(Job("a", 105, now: clock.GetUtcNow())).Rejection);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var running = await queue.DequeueAsync(timeout.Token);
        queue.StartRunning(running);
        try
        {
            // 第一张还需约 105s，切换占 25s，下一张 95s，群聊可用预算为 240s。
            var waiting = queue.Enqueue(Job("b", 95, now: clock.GetUtcNow()));
            Assert.Null(waiting.Rejection);
            Assert.NotNull(queue.Enqueue(Job("a", 45, now: clock.GetUtcNow())).Rejection);
            Assert.Equal(1, queue.WaitingCount);
        }
        finally { queue.Complete(); }
    }

    [Fact]
    public async Task ClaimedJobDoesNotCountDownBeforeAcknowledgement()
    {
        var clock = new ManualTimeProvider();
        var queue = new JobQueue(new PipelineSettings { MaxWaiting = 2, WorkflowSwitchSeconds = 25 }, clock);
        Assert.Null(queue.Enqueue(Job("a", 60, now: clock.GetUtcNow())).Rejection);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var claimed = await queue.DequeueAsync(timeout.Token);

        // 回执仍在发送：执行槽已占用，但 60 秒生成估时不能从出队时刻开始消耗。
        clock.Advance(TimeSpan.FromMilliseconds(1200));
        var next = queue.Enqueue(Job("b", 90, now: clock.GetUtcNow()));
        Assert.Null(next.Rejection);
        Assert.Equal(2, next.Position);
        Assert.Equal(175, next.EstimatedSeconds);

        queue.StartRunning(claimed);
        queue.Complete();
    }

    [Fact]
    public async Task TrialReportsItsOwnFailureAndDoesNotWaitForOtherJobs()
    {
        Workspace.SaveWorkflow(null, Definition(), true);
        var settings = new BotSettings();
        using var http = new HttpClient(new Stub((_, _) => Task.FromResult(Json("{}"))));
        var pipeline = new BotPipeline(settings, Workspace.Load(), new JobQueue(settings.Pipeline),
            new ComfyClient(http, settings.Comfy, _root), new ReplyRecorder());
        using var run = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var worker = pipeline.WorkerLoopAsync(run.Token);
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.SimulateAsync("/draw cat", run.Token));
            Assert.Contains("prompt_id", error.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.SimulateAsync("no prefix", run.Token));
            await pipeline.SimulateAsync("/help", run.Token);
        }
        finally { await run.CancelAsync(); await worker; }
    }

    [Fact]
    public async Task TokenFailureDoesNotExposeRawResponse()
    {
        using var http = new HttpClient(new Stub((request, _) =>
        {
            Assert.Equal("bots.qq.com", request.RequestUri!.Host);
            return Task.FromResult(Json("""{"code":100016,"message":"do-not-log-this"}"""));
        }));
        var tokens = new TokenProvider(http, new QqSettings { AppId = "100", AppSecret = "dummy-fixture" });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => tokens.GetAsync());
        Assert.Contains("100016", exception.Message);
        Assert.DoesNotContain("do-not-log-this", exception.Message);
    }

    [Fact]
    public void MissingCustomEndpointFollowsLauncherAndConfigOnlyStoresCipher()
    {
        var cfg = new AppConfig { ExtraArgs = "--port 9001", QqBot = new QqBotPreferences { AppId = "100", AppSecretCipher = "opaque" } };
        var store = new ConfigService(_root);
        store.Save(cfg);
        var loaded = store.Load();
        Assert.Equal("opaque", loaded.QqBot.AppSecretCipher);
        Assert.Equal("http://127.0.0.1:9001", QqBotWorkspace.RuntimeSettings(loaded.QqBot, "fixture secret", ArgsBuilder.DeriveBrowserUrl(loaded.Args, loaded.ExtraArgs)).Comfy.BaseUrl);
        Assert.DoesNotContain("fixture secret", File.ReadAllText(Path.Combine(_root, "config.json")));
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    public void Dispose() => PathHelpers.TryDeleteDirectory(_root);

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class ReplyRecorder : IReplyChannel
    {
        public List<string> Events { get; } = new();
        public Task SendTextAsync(MessageTarget target, string text, CancellationToken ct)
        {
            Events.Add(text.StartsWith("收到") ? "ack" : text);
            return Task.CompletedTask;
        }
        public Task SendImageAsync(MessageTarget target, ComfyImage image, CancellationToken ct)
        {
            Events.Add("image");
            return Task.CompletedTask;
        }
    }
}
